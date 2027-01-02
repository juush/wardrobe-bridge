namespace WardrobeBridge.Security;

/// <summary>
/// Sniff the first bytes of a Twitch media stream (plus its content-type and file extension)
/// into the decoder it needs. The bytes win over any label: a server can announce one type
/// while serving another, and a URL's extension says nothing about the body.
///
/// The checks, in order:
/// <list type="number">
/// <item>MPEG audio frame sync (MP3): 0xFF 0xEx/0xFx with a non-reserved layer and a valid
/// bitrate/sample-rate index (reuses the radio frame reader's header rules);</item>
/// <item>ADTS AAC sync: 0xFF 0xF0 mask with the layer bits zero (0xFFF1/0xFFF9/0xFFF)?</item>
/// <item>MPEG-TS: 0x47 at offset 0 and every 188 bytes after it (sync byte packing);</item>
/// <item>MP4/fMP4: the "ftyp" (or "styp"/"moof"/"sidx") box type at offset 4;</item>
/// <item>fallbacks: content-type then extension.</item>
/// </list>
/// A leading ID3v2 tag is skipped before the byte checks (some AAC streams carry one).
/// </summary>
public static class TwitchStreamSniff
{
    /// <summary>The sniff head length: enough for two TS packets (376) plus slack, and for the
    /// MP4 box header. Callers read this many bytes (fewer at end of stream).</summary>
    public const int HeadLength = 512;

    /// <summary>The MPEG-TS packet size.</summary>
    public const int TsPacketLength = 188;
    private const byte TsSyncByte = 0x47;

    /// <summary>Sniff the decoder. <paramref name="head"/> is the first bytes of the body (may be
    /// shorter than the full head); <paramref name="contentType"/> and <paramref name="ext"/>
    /// (without the dot) are the optional labels.</summary>
    public static TwitchDecoder Sniff(ReadOnlySpan<byte> head, string? contentType, string? ext)
    {
        var bytes = SniffBytes(head);
        if (bytes != TwitchDecoder.Unknown) return bytes;

        var announced = FromContentType(contentType);
        if (announced != TwitchDecoder.Unknown) return announced;

        return FromExtension(ext);
    }

    /// <summary>Byte-only detection. Skips a leading ID3v2 tag, then checks MP3, ADTS, TS, MP4.</summary>
    public static TwitchDecoder SniffBytes(ReadOnlySpan<byte> head)
    {
        if (head.Length == 0) return TwitchDecoder.Unknown;

        var offset = SkipId3v2(head);
        var body = offset > 0 && offset < head.Length ? head[offset..] : head;

        if (LooksLikeTransportStream(body)) return TwitchDecoder.AacTs;
        if (LooksLikeMp4(body)) return TwitchDecoder.Mp4Aac;
        if (LooksLikeAdts(body)) return TwitchDecoder.AacAdts;
        if (LooksLikeMp3(body)) return TwitchDecoder.Mp3;
        return TwitchDecoder.Unknown;
    }

    /// <summary>MPEG-TS: the first byte is 0x47 and the next two 188-byte packet starts are too
    /// (a single 0x47 is a coincidence). Needs at least two packets; with only one packet of data
    /// a lone 0x47 at offset 0 counts, matching the sibling demuxer's tolerant check.</summary>
    public static bool LooksLikeTransportStream(ReadOnlySpan<byte> body)
    {
        if (body.Length < TsPacketLength || body[0] != TsSyncByte) return false;
        // A single exact packet (188 bytes) is accepted on the lone sync byte; as soon as there
        // is any more data, the byte 188 positions on must also be a sync (so a stray 0x47 at
        // offset 0 in a longer buffer is not mistaken for TS).
        if (body.Length >= TsPacketLength + 1) return body[TsPacketLength] == TsSyncByte;
        return true;
    }

    /// <summary>MP4 / fMP4: the box type at offset 4 is one of ftyp/styp/moof/sidx. Served clip
    /// MP4s start with ftyp; fMP4 HLS segments start with styp or moof (init segments ftyp).</summary>
    public static bool LooksLikeMp4(ReadOnlySpan<byte> body)
    {
        if (body.Length < 8) return false;
        var box = body.Slice(4, 4);
        return box.SequenceEqual("ftyp"u8)
            || box.SequenceEqual("styp"u8)
            || box.SequenceEqual("moof"u8)
            || box.SequenceEqual("sidx"u8);
    }

    /// <summary>ADTS AAC: 12-bit sync 0xFFF, layer bits 0 (0b00), and a valid sample-rate index
    /// + channel config. Two back-to-back valid headers are required when enough bytes exist to
    /// check a second frame, so a stray 0xFF byte can't pose as AAC.</summary>
    public static bool LooksLikeAdts(ReadOnlySpan<byte> body)
    {
        if (body.Length < 7) return false;
        if (!IsAdtsHeader(body)) return false;
        var length = AdtsFrameLength(body);
        if (length >= 7 && length < body.Length)
        {
            // There is a second frame inside the buffer: it must also be a valid ADTS header.
            if (length + 7 <= body.Length)
                return IsAdtsHeader(body[length..]);
        }
        return true;
    }

    /// <summary>A single ADTS header: 0xFFF sync, layer 0, a non-reserved sample rate, and a
    /// non-zero channel config.</summary>
    private static bool IsAdtsHeader(ReadOnlySpan<byte> body)
    {
        if (body.Length < 7) return false;
        if (body[0] != 0xFF || (body[1] & 0xF0) != 0xF0) return false;
        if ((body[1] & 0x06) != 0) return false; // layer must be 0 for AAC (MP3 has layer != 0)
        var sampleRateIndex = (body[2] >> 2) & 0x0F;
        if (sampleRateIndex >= 13) return false; // 13..15 reserved
        var channels = ((body[2] & 0x01) << 2) | ((body[3] & 0xC0) >> 6);
        return channels != 0;
    }

    /// <summary>The ADTS frame length (13-bit field): (h[3]&3)<<11 | h[4]<<3 | (h[5]&0xE0)>>5.</summary>
    private static int AdtsFrameLength(ReadOnlySpan<byte> body)
        => ((body[3] & 0x03) << 11) | (body[4] << 3) | ((body[5] & 0xE0) >> 5);

    /// <summary>MP3: the 11-bit frame sync with a non-reserved version/layer and a valid
    /// bitrate/sample-rate index — the same strictness as the radio's MpegFrameReader so a
    /// stray 0xFF pair can't pass. Requires a plausible frame length (≥ 4) and, if two frames
    /// fit, a second sync.</summary>
    public static bool LooksLikeMp3(ReadOnlySpan<byte> body)
    {
        if (body.Length < 4) return false;
        if (!IsMp3Header(body)) return false;
        var length = Mp3FrameLength(body);
        if (length < 4) return false;
        if (length + 4 <= body.Length)
            return IsMp3Header(body[length..]);
        return true;
    }

    private static bool IsMp3Header(ReadOnlySpan<byte> h)
    {
        if (h.Length < 4) return false;
        if (h[0] != 0xFF || (h[1] & 0xE0) != 0xE0) return false;
        var version = (h[1] >> 3) & 0x03;
        var layer = (h[1] >> 1) & 0x03;
        if (version == 1 || layer == 0) return false;
        var bitrateIndex = (h[2] >> 4) & 0x0F;
        var sampleRateIndex = (h[2] >> 2) & 0x03;
        if (bitrateIndex == 0 || bitrateIndex == 15) return false; // free/bad
        if (sampleRateIndex == 3) return false; // reserved
        return true;
    }

    /// <summary>MPEG-1 Layer III frame length in bytes (144 * bitrate / sampleRate + padding),
    /// the only layer/version the radio and Twitch use. Returns 0 when not that shape.</summary>
    private static int Mp3FrameLength(ReadOnlySpan<byte> h)
    {
        if (h.Length < 4) return 0;
        var version = (h[1] >> 3) & 0x03;
        var layer = (h[1] >> 1) & 0x03;
        if (layer != 1 || version != 3) return 0;
        ReadOnlySpan<int> bitrates = stackalloc[] { 0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 0 };
        ReadOnlySpan<int> sampleRates = stackalloc[] { 44100, 48000, 32000 };
        var bitrateIndex = (h[2] >> 4) & 0x0F;
        var sampleRateIndex = (h[2] >> 2) & 0x03;
        if (bitrateIndex is 0 or 15 || sampleRateIndex == 3) return 0;
        var bitrate = bitrates[bitrateIndex] * 1000;
        var sampleRate = sampleRates[sampleRateIndex];
        var padding = (h[2] >> 1) & 0x01;
        return 144 * bitrate / sampleRate + padding;
    }

    /// <summary>Content-type fallback: audio/mpeg → Mp3; audio/aac, audio/aacp, audio/x-aac →
    /// AacAdts; video/mp2t or application/octet-stream → Unknown (bytes decide); video/mp4,
    /// audio/mp4, audio/m4a, application/mp4 → Mp4Aac.</summary>
    public static TwitchDecoder FromContentType(string? contentType)
    {
        if (string.IsNullOrEmpty(contentType)) return TwitchDecoder.Unknown;
        var t = contentType!;
        if (t.Contains("mpegurl", StringComparison.OrdinalIgnoreCase)) return TwitchDecoder.Mp4Aac;
        if (t.Contains("mp2t", StringComparison.OrdinalIgnoreCase)) return TwitchDecoder.AacTs;
        if (t.Contains("mpeg", StringComparison.OrdinalIgnoreCase) || t.Contains("mp3", StringComparison.OrdinalIgnoreCase))
            return TwitchDecoder.Mp3;
        if (t.Contains("aac", StringComparison.OrdinalIgnoreCase)) return TwitchDecoder.AacAdts;
        if (t.Contains("mp4", StringComparison.OrdinalIgnoreCase) || t.Contains("m4a", StringComparison.OrdinalIgnoreCase))
            return TwitchDecoder.Mp4Aac;
        return TwitchDecoder.Unknown;
    }

    /// <summary>Extension fallback (no dot, case-insensitive): mp3 → Mp3; ts → AacTs; mp4/m4a/
    /// m4s/mov → Mp4Aac; aac/adts → AacAdts.</summary>
    public static TwitchDecoder FromExtension(string? ext)
    {
        if (string.IsNullOrEmpty(ext)) return TwitchDecoder.Unknown;
        var e = ext!.TrimStart('.').ToLowerInvariant();
        return e switch
        {
            "mp3" => TwitchDecoder.Mp3,
            "ts" => TwitchDecoder.AacTs,
            "mp4" or "m4a" or "m4s" or "mov" => TwitchDecoder.Mp4Aac,
            "aac" or "adts" => TwitchDecoder.AacAdts,
            _ => TwitchDecoder.Unknown,
        };
    }

    /// <summary>The length of a leading ID3v2 tag, or 0 when none. 10-byte header ("ID3"),
    /// syncsafe size (4×7 bits) plus 10, plus an optional 10-byte footer when the footer flag
    /// (0x10) is set.</summary>
    public static int SkipId3v2(ReadOnlySpan<byte> head)
    {
        if (head.Length < 10) return 0;
        if (head[0] != 'I' || head[1] != 'D' || head[2] != '3') return 0;
        if (head[3] == 0xFF || head[4] == 0xFF) return 0; // invalid version bytes
        var size = (head[6] & 0x7F) << 21 | (head[7] & 0x7F) << 14 | (head[8] & 0x7F) << 7 | (head[9] & 0x7F);
        var footer = (head[5] & 0x10) != 0 ? 10 : 0;
        return 10 + size + footer;
    }
}
