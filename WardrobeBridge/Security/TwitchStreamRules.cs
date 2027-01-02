using System.Net;
using System.Net.Http;

namespace WardrobeBridge.Security;

/// <summary>
/// Pure rules for the Twitch decode pipeline: the MPEG-TS demuxer that turns live .ts segments
/// into ADTS AAC, the ADTS frame reader, the fMP4-init-concatenation rule for VOD segments, the
/// bounded-buffer arithmetic and the "what did this failure mean" mapping. No Dalamud, no IO, no
/// ImGui — WardrobeBridge.Tests pins the demuxer over synthetic TS packets and the buffer maths.
/// </summary>
public static class TwitchTs
{
    public const int PacketLength = 188;
    private const byte SyncByte = 0x47;
    private const int PatPid = 0;
    private const int NoPid = -1;
    private const byte PatTableId = 0x00;
    private const byte PmtTableId = 0x02;
    private const int PesHeaderLength = 9;

    // ISO/IEC 13818-1 stream_type values.
    private const byte StreamTypeMpeg1Audio = 0x03;
    private const byte StreamTypeMpeg2Audio = 0x04;
    private const byte StreamTypeAdtsAac = 0x0F;
    private const byte StreamTypeLatmAac = 0x11;
    private const byte StreamTypeAc3 = 0x81;
    private const byte StreamTypeEac3 = 0x87;
    private const int MaxOutputBytes = 4 * 1024 * 1024;

    /// <summary>A running demuxer for one HLS variant: learns the PMT/audio PID from the
    /// PAT/PMT packets it sees and emits the elementary audio stream (ADTS AAC, or MPEG audio)
    /// into <see cref="Output"/>. Reset it per stream; the PAT/PMT may arrive in any segment.</summary>
    public sealed class Demuxer
    {
        private int _pmtPid = NoPid;
        private int _audioPid = NoPid;
        private bool _inPes;
        private int _pesRemaining = -1;   // payload bytes still owed for the current PES (-1 = unbounded)
        private readonly List<byte> _buffer = new(64 * 1024);

        /// <summary>The audio elementary stream (ADTS / MPEG frames) accumulated so far.</summary>
        public byte[] Output => _buffer.ToArray();

        /// <summary>The codec the PMT announced (AacAdts when the pinned Twitch format matched).</summary>
        public TwitchDecoder Codec { get; private set; } = TwitchDecoder.Unknown;

        /// <summary>True when the PMT named a codec this build cannot decode (AC-3, E-AC-3,
        /// LATM AAC) — the caller maps that to DecodeUnsupported.</summary>
        public bool HasUnsupportedAudio { get; private set; }

        /// <summary>True once the PMT audio PID is known.</summary>
        public bool HasAudio => _audioPid != NoPid;

        public void Reset()
        {
            _pmtPid = NoPid;
            _audioPid = NoPid;
            _inPes = false;
            _pesRemaining = -1;
            Codec = TwitchDecoder.Unknown;
            HasUnsupportedAudio = false;
            _buffer.Clear();
        }

        /// <summary>Demux one segment's bytes. Packets are 188 bytes from the first sync byte;
        /// anything shorter at the tail (a truncated segment) is dropped.</summary>
        public void Demux(ReadOnlySpan<byte> data)
        {
            var offset = FindSync(data, 0);
            while (offset >= 0 && offset + PacketLength <= data.Length)
            {
                if (data[offset] != SyncByte)
                {
                    offset = FindSync(data, offset + 1);
                    continue;
                }

                ProcessPacket(data.Slice(offset, PacketLength));
                offset += PacketLength;
            }
        }

        private static int FindSync(ReadOnlySpan<byte> data, int from)
        {
            for (var offset = from; offset + PacketLength <= data.Length; offset++)
            {
                if (data[offset] != SyncByte) continue;
                var next = offset + PacketLength;
                if (next >= data.Length || data[next] == SyncByte) return offset;
            }
            return -1;
        }

        private void ProcessPacket(ReadOnlySpan<byte> packet)
        {
            var unitStart = (packet[1] & 0x40) != 0;
            var pid = ((packet[1] & 0x1F) << 8) | packet[2];
            // byte 3 = transport_scrambling_control(7..6) | adaptation_field_control(5..4) |
            // continuity_counter(3..0). 0b01 = payload only, 0b11 = adaptation field + payload,
            // 0b10 = adaptation field only.
            var adaptation = (packet[3] >> 4) & 0x03;
            if ((adaptation & 0x01) == 0) return; // no payload

            var payloadStart = 4;
            if ((adaptation & 0x02) != 0)
            {
                // adaptation_field_length is the byte count AFTER the length byte itself, so a
                // packet whose adaptation field swallows the whole packet (or overruns it on
                // garbage data — e.g. a stray 0x47 inside an fMP4 segment) has no payload. Drop
                // that packet instead of slicing out of range.
                payloadStart += 1 + packet[4];
            }
            if (payloadStart >= packet.Length) return;

            var payload = packet[payloadStart..];
            if (pid == PatPid) { ParsePat(payload, unitStart); return; }
            if (pid == _pmtPid) { ParsePmt(payload, unitStart); return; }
            if (pid != _audioPid) return;

            if (unitStart)
            {
                // A new PES: parse its header, then append as much of this packet's payload as the
                // PES declares. A PES whose declared length is exhausted here ends (the rest of
                // the packet is TS padding); a PES that continues leaves the budget for the
                // continuation packets. An unbounded PES (length 0, video) takes the whole packet.
                _inPes = TryStripPesHeader(payload, out var body, out var payloadLength);
                _pesRemaining = payloadLength;
                if (_inPes) Append(body);
                return;
            }
            if (!_inPes) return;
            Append(payload);
        }

        private void Append(ReadOnlySpan<byte> payload)
        {
            var take = payload.Length;
            if (_pesRemaining >= 0) take = Math.Min(take, _pesRemaining);
            take = Math.Min(take, Math.Max(0, MaxOutputBytes - _buffer.Count)); // bounded: a runaway stream is never grown unbounded
            for (var i = 0; i < take; i++) _buffer.Add(payload[i]);
            if (_pesRemaining >= 0) _pesRemaining = Math.Max(0, _pesRemaining - take);
            // A PES whose declared payload is complete is closed; the rest of the packet (TS
            // stuffing) is not audio. An unbounded PES (length 0 / -1) stays open until the next
            // unit start — do NOT reset it to -1 here or the stuffing would flow in as payload.
            if (_pesRemaining == 0) _inPes = false;
        }

        private static ReadOnlySpan<byte> SectionOf(ReadOnlySpan<byte> payload, bool unitStart)
        {
            if (!unitStart || payload.IsEmpty) return ReadOnlySpan<byte>.Empty;
            var pointer = payload[0];
            return 1 + pointer < payload.Length ? payload[(1 + pointer)..] : ReadOnlySpan<byte>.Empty;
        }

        private static int SectionEnd(ReadOnlySpan<byte> section)
        {
            if (section.Length < 3) return 0;
            var sectionLength = ((section[1] & 0x0F) << 8) | section[2];
            return Math.Min(section.Length, 3 + sectionLength - 4);
        }

        private void ParsePat(ReadOnlySpan<byte> payload, bool unitStart)
        {
            var section = SectionOf(payload, unitStart);
            if (section.Length < 8 || section[0] != PatTableId) return;
            var end = SectionEnd(section);
            for (var entry = 8; entry + 4 <= end; entry += 4)
            {
                var programNumber = (section[entry] << 8) | section[entry + 1];
                if (programNumber == 0) continue;
                _pmtPid = ((section[entry + 2] & 0x1F) << 8) | section[entry + 3];
                return;
            }
        }

        private void ParsePmt(ReadOnlySpan<byte> payload, bool unitStart)
        {
            var section = SectionOf(payload, unitStart);
            if (section.Length < 12 || section[0] != PmtTableId) return;
            var end = SectionEnd(section);
            var programInfoLength = ((section[10] & 0x0F) << 8) | section[11];
            var unsupported = false;
            for (var entry = 12 + programInfoLength; entry + 5 <= end;)
            {
                var streamType = section[entry];
                var elementaryPid = ((section[entry + 1] & 0x1F) << 8) | section[entry + 2];
                var infoLength = ((section[entry + 3] & 0x0F) << 8) | section[entry + 4];
                entry += 5 + infoLength;

                var codec = CodecOf(streamType);
                if (codec != TwitchDecoder.Unknown)
                {
                    if (elementaryPid != _audioPid)
                    {
                        _audioPid = elementaryPid;
                        _inPes = false;
                        _pesRemaining = -1;
                    }
                    Codec = codec;
                    HasUnsupportedAudio = false;
                    return;
                }

                unsupported |= streamType is StreamTypeLatmAac or StreamTypeAc3 or StreamTypeEac3;
            }

            HasUnsupportedAudio = unsupported;
        }

        private static TwitchDecoder CodecOf(byte streamType) => streamType switch
        {
            StreamTypeAdtsAac => TwitchDecoder.AacAdts,
            StreamTypeMpeg1Audio or StreamTypeMpeg2Audio => TwitchDecoder.Mp3,
            _ => TwitchDecoder.Unknown,
        };

        private static bool TryStripPesHeader(ReadOnlySpan<byte> payload, out ReadOnlySpan<byte> body, out int payloadLength)
        {
            body = ReadOnlySpan<byte>.Empty;
            payloadLength = -1;
            if (payload.Length < PesHeaderLength || payload[0] != 0 || payload[1] != 0 || payload[2] != 1)
                return false;
            var pesPacketLength = (payload[4] << 8) | payload[5];
            var headerDataLength = payload[8];
            var start = PesHeaderLength + headerDataLength;
            if (start > payload.Length) return false;
            body = payload[start..];
            // PES_packet_length counts the bytes AFTER the six-byte prefix (00 00 01 sid len len):
            // the rest of the 9-byte header (3 bytes) + headerDataLength + the payload. 0 =
            // unbounded (video). So payload = 6 + field - (9 + headerDataLength) = field -
            // (3 + headerDataLength). The TS padding after the PES is excluded by that count —
            // which is what keeps the packet tail out of the ADTS stream.
            payloadLength = pesPacketLength == 0 ? -1 : Math.Max(0, pesPacketLength - (3 + headerDataLength));
            return true;
        }
    }

    /// <summary>One ADTS frame: its length in bytes, sample rate and channels from the header.</summary>
    public readonly record struct AdtsFrame(int Length, int SampleRate, int Channels);

    /// <summary>Read the first valid ADTS frame in <paramref name="data"/>: skip bytes until the
    /// 0xFFF sync with a valid header. A frame length field smaller than the header (7) is
    /// rejected. Tolerates a partial trailing frame (returns false).</summary>
    public static bool TryReadAdtsFrame(ReadOnlySpan<byte> data, out AdtsFrame frame)
    {
        frame = default;
        var i = FindAdtsSync(data);
        if (i < 0 || i + 7 > data.Length) return false;
        var header = data.Slice(i, 7);
        var length = ((header[3] & 0x03) << 11) | (header[4] << 3) | ((header[5] & 0xE0) >> 5);
        if (length < 7 || i + length > data.Length) return false;
        var sampleRateIndex = (header[2] >> 2) & 0x0F;
        var sampleRate = SampleRates[sampleRateIndex];
        var channels = ((header[2] & 0x01) << 2) | ((header[3] & 0xC0) >> 6);
        if (channels == 0) return false;
        frame = new AdtsFrame(length, sampleRate, channels);
        return true;
    }

    /// <summary>Split a buffer of ADTS AAC into complete frames, skipping a leading ID3v2 tag
    /// and any garbage between frames, and return the byte offset of the first consumed byte
    /// after the last complete frame (so a caller can carry a partial trailing frame over to the
    /// next read). <paramref name="frames"/> is the list of complete frames (each a slice of
    /// <paramref name="data"/>).</summary>
    public static int SplitAdtsFrames(ReadOnlySpan<byte> data, List<AdtsFrame> frames)
    {
        var pos = SkipId3v2(data);
        while (pos < data.Length)
        {
            var remaining = data[pos..];
            var found = FindAdtsSync(remaining);
            if (found < 0)
            {
                // No sync in the remainder: keep at most the 6 bytes that could hold half a
                // header (0xFFF sync prefix) so a header split across reads still completes.
                return Math.Max(pos, data.Length - 6);
            }
            pos += found;
            if (!TryReadAdtsFrame(data[pos..], out var frame)) return pos;
            if (frame.Length > data.Length - pos) return pos; // partial frame: wait for more
            frames.Add(frame);
            pos += frame.Length;
        }
        return pos;
    }

    /// <summary>Index of the first plausibly valid ADTS header (0xFFF sync, layer bits 0,
    /// non-reserved sample rate index, non-zero channels), or -1. A frame whose second sync is
    /// checked too: when there is a second frame inside the buffer the next header must also
    /// validate, so a stray 0xFF byte in the bitstream can't pose as the start of audio.</summary>
    public static int FindAdtsSync(ReadOnlySpan<byte> data)
    {
        for (var i = 0; i + 7 <= data.Length; i++)
        {
            if (LooksLikeAdtsHeader(data[i..])) return i;
        }
        return -1;
    }

    private static bool LooksLikeAdtsHeader(ReadOnlySpan<byte> b)
    {
        if (b.Length < 7) return false;
        if (b[0] != 0xFF || (b[1] & 0xF0) != 0xF0) return false;
        if ((b[1] & 0x06) != 0) return false; // layer must be 0 for AAC
        if (((b[2] >> 2) & 0x0F) >= 13) return false;
        var channels = ((b[2] & 0x01) << 2) | ((b[3] & 0xC0) >> 6);
        return channels != 0;
    }

    private static readonly int[] SampleRates =
    [
        96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050,
        16000, 12000, 11025, 8000, 7350, 0, 0, 0,
    ];

    /// <summary>Strip a leading ID3v2 tag (some AAC streams carry one) and return the offset of
    /// the first byte after it (0 when there is no tag).</summary>
    public static int SkipId3v2(ReadOnlySpan<byte> data) => TwitchStreamSniff.SkipId3v2(data);
}

/// <summary>
/// Pure buffering rules for the Twitch decode pipeline. The decoded PCM is float32 stereo at
/// 48 kHz (8 bytes per frame); the decoder side is allowed to run at most
/// <see cref="TwitchCore.MaxBufferedPcmBytes"/> ahead of the sink. A bounded ring buffer keeps the
/// producer from running away when the output stalls (paused/stopped player) and lets the sink
/// block until more audio arrives.
/// </summary>
public static class TwitchBuffer
{
    public const int BytesPerFrame = TwitchCore.BytesPerFrame;

    /// <summary>How many bytes of PCM may be buffered ahead of the sink (the TwitchCore cap,
    /// rounded down to whole frames so a truncation is never mid-sample).</summary>
    public static int MaxBufferedBytes =>
        TwitchCore.MaxBufferedPcmBytes / BytesPerFrame * BytesPerFrame;

    /// <summary>The capacity in milliseconds at 48 kHz stereo float32 for a byte cap — used for
    /// the log line and the "stalled" diagnostic.</summary>
    public static int MillisecondsForBytes(int bytes)
    {
        if (bytes <= 0) return 0;
        var frames = bytes / BytesPerFrame;
        return (int)((long)frames * 1000 / TwitchCore.SampleRate);
    }

    /// <summary>How many bytes the producer may still write before hitting the cap: 0 means the
    /// buffer is full and the producer must wait.</summary>
    public static int FreeSpace(int bufferedBytes, int capacityBytes)
    {
        if (capacityBytes <= 0) return 0;
        var free = capacityBytes - Math.Max(0, bufferedBytes);
        return free < 0 ? 0 : free;
    }

    /// <summary>True when the buffer holds a whole frame worth of readable data.</summary>
    public static bool CanRead(int bufferedBytes) => bufferedBytes >= BytesPerFrame;
}

/// <summary>
/// Pure rules for the resolved-link → decoder stage: which path a resolved Twitch link takes
/// (direct MP4 clip, HLS VOD fMP4, HLS live TS, bare MP3) and the error a given decode failure
/// maps to. Kept out of the service so the decision is testable without touching the network or
/// Media Foundation.
/// </summary>
public static class TwitchStreamRules
{
    /// <summary>The shape of the transport after resolution.</summary>
    public enum Transport
    {
        /// <summary>A single direct file (a clip MP4).</summary>
        Direct = 0,
        /// <summary>An HLS media playlist whose segments are MP4/fMP4 (a VOD).</summary>
        HlsVod = 1,
        /// <summary>An HLS media playlist whose segments are MPEG-TS (a live channel).</summary>
        HlsLive = 2,
        /// <summary>A bare progressive MP3 byte stream.</summary>
        Mp3Stream = 3,
        /// <summary>A direct MPEG-TS file: demux to ADTS then decode (a local .ts source).</summary>
        DirectTs = 4,
    }

    /// <summary>The transport implied by a source-neutral <see cref="MusicPlaybackPlan"/>: the
    /// same route the Twitch facts produce, expressed as the pipeline's own enum so the stream
    /// can run on a plan alone (a YouTube track or a local file never touches TwitchTarget).
    /// A plan with an unknown container falls back to Direct (the sniffer is the final word on
    /// the direct path).</summary>
    public static Transport TransportForPlan(MusicPlaybackPlan plan) => plan.Container switch
    {
        MusicContainer.Mp3Stream => Transport.Mp3Stream,
        MusicContainer.TsPlaylist => Transport.HlsLive,
        MusicContainer.FMp4Playlist => Transport.HlsVod,
        MusicContainer.DirectM4a => Transport.Direct,
        MusicContainer.DirectMp4 => Transport.Direct,
        MusicContainer.DirectTs => Transport.DirectTs,
        _ => Transport.Direct,
    };

    /// <summary>Pick the transport from the resolved facts and the target shape.</summary>
    public static Transport TransportFor(TwitchTarget target, TwitchResolved resolved)
    {
        var url = resolved.Url ?? string.Empty;
        var ext = resolved.Ext ?? string.Empty;
        var protocol = resolved.Protocol ?? string.Empty;
        var isPlaylist = url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase)
            || protocol.Contains("m3u8", StringComparison.OrdinalIgnoreCase);

        if (ext.Equals("mp3", StringComparison.OrdinalIgnoreCase)
            || (resolved.Acodec ?? string.Empty).Contains("mp3", StringComparison.OrdinalIgnoreCase))
            return Transport.Mp3Stream;

        if (isPlaylist)
            return target.Kind == TwitchTarget.LinkKind.Live ? Transport.HlsLive : Transport.HlsVod;

        // A clip (or any direct https url) is a single file; the sniffer decides how to decode it.
        return Transport.Direct;
    }

    /// <summary>The container a live HLS segment carries. Twitch's live audio_only playlist
    /// moved from MPEG-TS (.ts) to fMP4 (EXT-X-MAP init + .mp4 fragments); the pipeline
    /// decides per segment which demux route to take.</summary>
    public enum LiveSegmentContainer
    {
        /// <summary>MPEG-TS: demux PAT/PMT→PES → ADTS AAC → temp .aac → decode.</summary>
        MpegTs = 0,
        /// <summary>fMP4 fragments: init segment + fragment → temp .mp4 → decode.</summary>
        Mp4Fragments = 1,
    }

    /// <summary>Pick the demux route for one live segment. The playlist's EXT-X-MAP wins (an
    /// init segment means fMP4 — the live channel's current shape). Without an init, the first
    /// bytes decide via the sniffer (ftyp/styp/moof/sidx → fMP4; a 0x47 TS sync → TS). An
    /// empty/garbage head falls back to TS, the historical live shape.</summary>
    public static LiveSegmentContainer ContainerFor(TwitchHlsSegment segment, ReadOnlySpan<byte> head)
    {
        if (segment.InitUri is not null) return LiveSegmentContainer.Mp4Fragments;
        return TwitchStreamSniff.SniffBytes(head) == TwitchDecoder.Mp4Aac
            ? LiveSegmentContainer.Mp4Fragments
            : LiveSegmentContainer.MpegTs;
    }

    /// <summary>The buffer size to request when downloading a whole clip / segment into a temp
    /// file: the expected content length clamped to [0, <paramref name="capBytes"/>]. A server
    /// that omits the length gets the cap; the download loop enforces it per read.</summary>
    public static long ExpectedDownloadBytes(long? contentLength, long capBytes)
    {
        if (capBytes <= 0) return 0;
        if (contentLength is not { } len || len <= 0) return capBytes;
        return Math.Min(len, capBytes);
    }

    /// <summary>True when a download has grown past the cap and must be aborted. The cap is a hard
    /// stop (a malicious or mis-sized response can never buffer unbounded).</summary>
    public static bool OverCap(long receivedBytes, long capBytes) => capBytes > 0 && receivedBytes > capBytes;

    /// <summary>The user-facing copy for the service state line: the decode-side errors use the
    /// same taxonomy as the resolver, so the row shows one consistent sentence per failure.</summary>
    public static string ErrorCopy(TwitchError error) => TwitchPlaybackPlan.ErrorCopy(error);

    /// <summary>Map a Media Foundation HRESULT to the taxonomy: a decoder/transform failure or an
    /// unavailable MF stack is DecodeUnavailable (the build can't decode AAC here); a container
    /// the source reader rejects as unsupported is DecodeUnsupported. Anything else is
    /// DecodeUnavailable (the safest truthful answer: this host could not decode it).</summary>
    public static TwitchError ClassifyDecodeFailure(int hresult)
    {
        // MF_E_TOPO_CODEC_NOT_FOUND (0xC00D5212) and MF_E_NO_MORE_TYPES (0xC00D36B9) mean the
        // container/codec isn't supported; MF_E_INVALID_STREAM_DATA etc. mean decode failed.
        const int CodecNotFound = unchecked((int)0xC00D5212);
        const int NoMoreTypes = unchecked((int)0xC00D36B9);
        const int Unsupported = unchecked((int)0xC00D36C4); // MF_E_UNSUPPORTED_BYTESTREAM_TYPE
        return hresult is CodecNotFound or NoMoreTypes or Unsupported
            ? TwitchError.DecodeUnsupported
            : TwitchError.DecodeUnavailable;
    }

    /// <summary>Classify an unexpected pump exception honestly instead of blaming the decoder:
    /// an HttpRequestException carrying an HTTP status maps by status (403/401 → MediaRefused,
    /// the CDN declined or the resolved URL expired), everything else stays DecodeUnavailable.</summary>
    public static TwitchError ClassifyUnexpected(Exception e)
    {
        if (e is HttpRequestException hre
            && hre.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            return TwitchError.MediaRefused;
        return TwitchError.DecodeUnavailable;
    }
}
