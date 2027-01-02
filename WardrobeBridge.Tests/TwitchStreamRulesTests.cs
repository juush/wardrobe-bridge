using System.Net;
using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// Pure rules for the Twitch decode pipeline: the MPEG-TS demuxer (PAT/PMT → audio PID → PES
/// payload), the ADTS frame reader/splitter, the bounded-buffer arithmetic and the
/// transport/error mapping. Synthetic packets only — no network, no Media Foundation.
/// </summary>
public class TwitchStreamRulesTests
{
    // ---- TS packet builders -------------------------------------------------------------

    /// <summary>A 188-byte TS packet: sync, payload-unit-start flag, PID, adaptation-field flag
    /// byte, then <paramref name="payload"/> (zero-padded to 184 bytes, the max payload).</summary>
    private static byte[] Packet(int pid, bool unitStart, byte[] payload, int adaptationFlags = 0)
    {
        var packet = new byte[TwitchTs.PacketLength];
        packet[0] = 0x47;
        packet[1] = (byte)((unitStart ? 0x40 : 0) | ((pid >> 8) & 0x1F));
        packet[2] = (byte)(pid & 0xFF);
        // adaptation_field_control: 0b01 = payload only; 0b11 = adaptation field + payload.
        var adaptation = (adaptationFlags & 0x02) != 0 ? 0x03 : 0x01;
        packet[3] = (byte)(adaptation << 4);
        var offset = 4;
        if ((adaptationFlags & 0x02) != 0)
        {
            // adaptation field: a single length byte 0 (no adaptation field body) then payload
            packet[offset] = 0;
            offset = 6;
        }
        // TS stuffing is 0xFF for PSI; for PES payload a real packet is filled with PES bytes.
        // Fill the tail with 0xFF so no 0x47 sync byte appears inside the packet (which would
        // fake packet starts the sync scanner accepts); the demuxer's PES_packet_length budget
        // stops those stuffing bytes from being emitted.
        for (var fill = offset; fill < packet.Length; fill++) packet[fill] = 0xFF;
        var copy = Math.Min(payload.Length, TwitchTs.PacketLength - offset);
        Array.Copy(payload, 0, packet, offset, copy);
        return packet;
    }

    /// <summary>A PAT section naming program 1 → PMT PID <paramref name="pmtPid"/> (table_id
    /// 0x00, section_length 0x0D: 5 header bytes + 4 program-entry bytes + 4 CRC).</summary>
    private static byte[] PatSection(int pmtPid)
    {
        var section = new byte[3 + 12]; // pointer(3) + 12 section bytes: 5 hdr + 4 entry + 3 crc
        section[0] = 0x00;                            // pointer_field
        section[1] = 0x00;                            // table_id PAT
        section[2] = 0x30;                            // section_length hi nibble (bits 7-6)
        section[3] = 0x0D;                            // section_length low byte = 13
        section[4] = 0x00; section[5] = 0x01;         // transport_stream_id
        section[6] = 0xC1;                            // version, current_next
        section[7] = 0x00; section[8] = 0x00;         // section/last numbers
        section[9] = 0x00; section[10] = 0x01;        // program_number 1
        section[11] = (byte)(0xE0 | ((pmtPid >> 8) & 0x1F));
        section[12] = (byte)(pmtPid & 0xFF);
        return section;
    }

    /// <summary>A PMT section naming one audio elementary stream (table_id 0x02,
    /// section_length 0x12: 5 header + 4 program info + 5 entry + 4 CRC).</summary>
    private static byte[] PmtSection(int audioPid, byte streamType)
    {
        var section = new byte[3 + 21]; // pointer(3) + 5 hdr + 4 prog info + 5 entry + ... 
        section[0] = 0x00;                            // pointer_field
        section[1] = 0x02;                            // table_id PMT
        section[2] = 0x30;                            // section_length hi nibble
        section[3] = 0x12;                            // section_length low byte = 18
        section[4] = 0x00; section[5] = 0x01;         // program_number 1
        section[6] = 0xC1;
        section[7] = 0x00; section[8] = 0x00;
        section[9] = 0xE0; section[10] = 0x00;        // PCR PID (0)
        section[11] = 0xF0; section[12] = 0x00;       // program_info_length 0
        section[13] = streamType;
        section[14] = (byte)(0xE0 | ((audioPid >> 8) & 0x1F));
        section[15] = (byte)(audioPid & 0xFF);
        section[16] = 0xF0; section[17] = 0x00;       // ES_info_length 0
        return section;
    }

    /// <summary>A PES packet: 6-byte prefix (00 00 01 + stream id + PES_packet_length) then the
    /// 3-byte optional header (flags 0x80, flags 0, header_data_length 0) and the payload.
    /// PES_packet_length counts the bytes after bytes[5]: 3 header bytes + payload length.</summary>
    private static byte[] Pes(byte[] payload)
    {
        var pes = new byte[9 + payload.Length];
        pes[0] = 0x00; pes[1] = 0x00; pes[2] = 0x01; pes[3] = 0xC0; // stream_id private_1 (audio)
        var length = 3 + payload.Length; // flags+flags+len + payload
        pes[4] = (byte)((length >> 8) & 0xFF);
        pes[5] = (byte)(length & 0xFF);
        pes[6] = 0x80;      // '10' marker + PES scrambling etc.
        pes[7] = 0x00;      // PTS/DTS flags: none
        pes[8] = 0x00;      // PES_header_data_length
        Array.Copy(payload, 0, pes, 9, payload.Length);
        return pes;
    }

    private static byte[] Concat(params byte[][] parts)
    {
        var total = 0;
        foreach (var p in parts) total += p.Length;
        var buf = new byte[total];
        var offset = 0;
        foreach (var p in parts)
        {
            Array.Copy(p, 0, buf, offset, p.Length);
            offset += p.Length;
        }
        return buf;
    }

    // ---- TwitchTs.Demuxer ----------------------------------------------------------------

    [Fact]
    public void Demux_resolves_pat_pmt_audio_pid_and_emits_pes_payload()
    {
        const int audioPid = 256;
        const int pmtPid = 100;
        var audio = new byte[] { 0xFF, 0xF1, 0x4C, 0x80, 0x03, 0x1F, 0xFC };
        var stream = Concat(
            Packet(0, true, PatSection(pmtPid)),
            Packet(pmtPid, true, PmtSection(audioPid, 0x0F)),
            Packet(audioPid, true, Pes(audio)));

        var demux = new TwitchTs.Demuxer();
        demux.Demux(stream);
        Assert.True(demux.HasAudio);
        Assert.Equal(TwitchDecoder.AacAdts, demux.Codec);
        Assert.False(demux.HasUnsupportedAudio);
        Assert.Equal(audio, demux.Output);
    }

    [Fact]
    public void Demux_accumulates_across_segments_and_ignores_other_pids()
    {
        const int audioPid = 257;
        const int pmtPid = 101;
        var first = new byte[] { 1, 2, 3 };
        var second = new byte[] { 4, 5, 6 };
        // A real split PES: the first TS packet's payload is filled to the packet end (184 - 9
        // header bytes = 175 PES body bytes), the next packet carries the tail. PES_packet_length
        // covers 3 header bytes + 175 + 3 = 181. We assert the tail continues past the first
        // packet and the declared length stops before the packet stuffing.
        var body = new byte[175 + 3];
        for (var i = 0; i < 175; i++) body[i] = (byte)(i % 251); // non-sync, non-0x47
        body[175] = 4; body[176] = 5; body[177] = 6;
        var pes = new byte[9 + 175];
        pes[0] = 0x00; pes[1] = 0x00; pes[2] = 0x01; pes[3] = 0xC0;
        var length = 3 + body.Length;
        pes[4] = (byte)(length >> 8); pes[5] = (byte)(length & 0xFF);
        pes[6] = 0x80;
        Array.Copy(body, 0, pes, 9, 175);

        var demux = new TwitchTs.Demuxer();
        demux.Demux(Concat(
            Packet(0, true, PatSection(pmtPid)),
            Packet(pmtPid, true, PmtSection(audioPid, 0x0F)),
            Packet(999, true, new byte[] { 9, 9, 9 }), // video PID: ignored
            Packet(audioPid, true, pes),
            Packet(audioPid, false, new byte[] { 4, 5, 6 })));
        Assert.Equal(body, demux.Output);
    }

    [Fact]
    public void Demux_reports_unsupported_codec_from_pmt()
    {
        var demux = new TwitchTs.Demuxer();
        demux.Demux(Packet(0, true, PatSection(100)));
        demux.Demux(Packet(100, true, PmtSection(256, 0x81))); // AC-3
        Assert.True(demux.HasUnsupportedAudio);
        Assert.False(demux.HasAudio);
        Assert.Equal(TwitchDecoder.Unknown, demux.Codec);
    }

    [Fact]
    public void Demux_requires_unit_start_before_appending_payload()
    {
        const int audioPid = 256;
        var demux = new TwitchTs.Demuxer();
        demux.Demux(Packet(0, true, PatSection(100)));
        demux.Demux(Packet(100, true, PmtSection(audioPid, 0x0F)));
        // A continuation packet with no PES started before it is ignored.
        demux.Demux(Packet(audioPid, false, new byte[] { 7, 7 }));
        Assert.Empty(demux.Output);
    }

    [Fact]
    public void Demux_handles_adaptation_field_and_short_payload()
    {
        const int audioPid = 256;
        var audio = new byte[] { 0xAA, 0xBB };
        var demux = new TwitchTs.Demuxer();
        demux.Demux(Packet(0, true, PatSection(100)));
        demux.Demux(Packet(100, true, PmtSection(audioPid, 0x0F)));
        // adaptation_flags 0x02 = adaptation field present with a zero length byte (payload
        // starts at byte 6: 4-byte TS header + 1 length byte + 1 adaptation byte... the length
        // byte is 0 so the payload begins at offset 5).
        var packet = new byte[188];
        packet[0] = 0x47;
        packet[1] = (byte)(0x40 | ((audioPid >> 8) & 0x1F));
        packet[2] = (byte)(audioPid & 0xFF);
        packet[3] = 0x30; // adaptation field + payload
        packet[4] = 0;    // adaptation field length 0 → payload starts at 5
        var pes = Pes(audio);
        Array.Copy(pes, 0, packet, 5, pes.Length);
        demux.Demux(packet);
        Assert.Equal(audio, demux.Output);
    }

    [Fact]
    public void Demux_drops_packet_whose_adaptation_field_overruns_the_packet()
    {
        // Real fMP4 segment bytes (not TS) contain stray 0x47 bytes that the sync scanner accepts
        // as packet starts; an adaptation_field_length of 213 makes payloadStart 218 > 188 and
        // used to throw ArgumentOutOfRangeException out of the pump (the in-game live failure).
        // The demuxer must drop that garbage packet and keep processing the next real one.
        const int audioPid = 256;
        var audio = new byte[] { 0xAA, 0xBB, 0xCC };
        var garbage = new byte[188];
        garbage[0] = 0x47;
        garbage[1] = 0x40;
        garbage[2] = 0x00;
        garbage[3] = 0x30; // adaptation field + payload
        garbage[4] = 213;  // adaptation field length → payload starts past the packet
        var demux = new TwitchTs.Demuxer();
        demux.Demux(Concat(
            Packet(0, true, PatSection(100)),
            Packet(100, true, PmtSection(audioPid, 0x0F)),
            garbage,
            Packet(audioPid, true, Pes(audio))));
        Assert.Equal(audio, demux.Output);
    }

    [Fact]
    public void Demux_reset_forgets_learned_pids()
    {
        const int audioPid = 256;
        var demux = new TwitchTs.Demuxer();
        demux.Demux(Packet(0, true, PatSection(100)));
        demux.Demux(Packet(100, true, PmtSection(audioPid, 0x0F)));
        demux.Reset();
        Assert.False(demux.HasAudio);
        Assert.Equal(TwitchDecoder.Unknown, demux.Codec);
        Assert.Empty(demux.Output);
    }

    // ---- ADTS ---------------------------------------------------------------------------

    // ADTS AAC-LC 48 kHz stereo, frame length 100: FF F1 4C 80 0C 80 00
    private static readonly byte[] AdtsHeader = [0xFF, 0xF1, 0x4C, 0x80, 0x0C, 0x80, 0x00];

    private static byte[] AdtsFrame(int length)
    {
        var frame = new byte[length];
        Array.Copy(AdtsHeader, frame, 7);
        // length field: bits (h[3]&3)<<11 | h[4]<<3 | (h[5]&0xE0)>>5
        frame[3] = (byte)(0x80 | ((length >> 11) & 0x03));
        frame[4] = (byte)((length >> 3) & 0xFF);
        frame[5] = (byte)(0x80 | ((length & 0x07) << 5));
        return frame;
    }

    [Fact]
    public void TryReadAdtsFrame_reads_length_sample_rate_and_channels()
    {
        var data = AdtsFrame(100);
        Assert.True(TwitchTs.TryReadAdtsFrame(data, out var frame));
        Assert.Equal(100, frame.Length);
        Assert.Equal(48000, frame.SampleRate);
        Assert.Equal(2, frame.Channels);
    }

    [Fact]
    public void TryReadAdtsFrame_rejects_partial_frame()
    {
        var data = AdtsFrame(100);
        Assert.False(TwitchTs.TryReadAdtsFrame(data.AsSpan(0, 50), out _));
    }

    [Fact]
    public void FindAdtsSync_skips_garbage_and_finds_the_header()
    {
        var data = Concat(new byte[] { 0x11, 0x22, 0x33 }, AdtsFrame(100));
        Assert.Equal(3, TwitchTs.FindAdtsSync(data));
        Assert.Equal(-1, TwitchTs.FindAdtsSync(new byte[] { 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77 }));
    }

    [Fact]
    public void SplitAdtsFrames_splits_two_frames_and_leaves_the_partial_tail()
    {
        var two = Concat(AdtsFrame(100), AdtsFrame(100));
        var buf = Concat(two, new byte[] { 0xFF, 0xF1, 0x4C, 0x80 });
        var frames = new List<TwitchTs.AdtsFrame>();
        var consumed = TwitchTs.SplitAdtsFrames(buf, frames);
        Assert.Equal(2, frames.Count);
        Assert.Equal(two.Length, consumed);
    }

    [Fact]
    public void SplitAdtsFrames_skips_leading_id3v2_tag()
    {
        var id3 = new byte[20];
        id3[0] = (byte)'I'; id3[1] = (byte)'D'; id3[2] = (byte)'3'; id3[3] = 3; id3[4] = 0;
        id3[5] = 0; id3[6] = 0; id3[7] = 0; id3[8] = 0; id3[9] = 10; // size 10 → total 20
        var buf = Concat(id3, AdtsFrame(100));
        var frames = new List<TwitchTs.AdtsFrame>();
        var consumed = TwitchTs.SplitAdtsFrames(buf, frames);
        Assert.Single(frames);
        Assert.Equal(buf.Length, consumed);
    }

    // ---- TwitchBuffer -------------------------------------------------------------------

    [Fact]
    public void Buffer_max_buffered_bytes_is_whole_frames()
    {
        Assert.Equal(10 * 1024 * 1024, TwitchBuffer.MaxBufferedBytes);
        Assert.Equal(0, TwitchBuffer.MaxBufferedBytes % TwitchCore.BytesPerFrame);
    }

    [Fact]
    public void Buffer_milliseconds_for_bytes_at_48k_stereo_float()
    {
        // 48000 frames × 8 bytes = 384000 bytes/s → 10 MB ≈ 27.3 s
        Assert.Equal(1000, TwitchBuffer.MillisecondsForBytes(384000));
        Assert.InRange(TwitchBuffer.MillisecondsForBytes(TwitchBuffer.MaxBufferedBytes), 27000, 28000);
        Assert.Equal(0, TwitchBuffer.MillisecondsForBytes(0));
        Assert.Equal(0, TwitchBuffer.MillisecondsForBytes(-5));
    }

    [Fact]
    public void Buffer_free_space_and_can_read()
    {
        Assert.Equal(100, TwitchBuffer.FreeSpace(0, 100));
        Assert.Equal(0, TwitchBuffer.FreeSpace(100, 100));
        Assert.Equal(0, TwitchBuffer.FreeSpace(150, 100));
        Assert.Equal(0, TwitchBuffer.FreeSpace(10, 0));
        Assert.True(TwitchBuffer.CanRead(8));
        Assert.False(TwitchBuffer.CanRead(7));
    }

    // ---- TwitchStreamRules --------------------------------------------------------------

    private static TwitchTarget Vod => TwitchTarget.Parse("https://www.twitch.tv/videos/2967878539");
    private static TwitchTarget Live => TwitchTarget.Parse("https://www.twitch.tv/kaicenat");
    private static TwitchTarget Clip => TwitchTarget.Parse("https://clips.twitch.tv/ExpensiveThoughtfulSalamanderJebaited-cWA3Pm0Zq9cil6vQ");

    [Fact]
    public void TransportFor_picks_the_expected_route()
    {
        var vod = new TwitchResolved("https://cdn/v/index-dvr.m3u8", "aac", "mp4", 90, "t", "m3u8_native");
        var live = new TwitchResolved("https://cdn/live/index.m3u8", "aac", "mp4", null, "t", "m3u8_native");
        var clip = new TwitchResolved("https://cdn/clip/index.mp4", "aac", "mp4", 16, "t", "https");
        var mp3 = new TwitchResolved("https://cdn/a", "mp3", "mp3", 10, "t", "https");

        Assert.Equal(TwitchStreamRules.Transport.HlsVod, TwitchStreamRules.TransportFor(Vod, vod));
        Assert.Equal(TwitchStreamRules.Transport.HlsLive, TwitchStreamRules.TransportFor(Live, live));
        Assert.Equal(TwitchStreamRules.Transport.Direct, TwitchStreamRules.TransportFor(Clip, clip));
        Assert.Equal(TwitchStreamRules.Transport.Mp3Stream, TwitchStreamRules.TransportFor(Vod, mp3));
    }

    [Fact]
    public void ContainerFor_prefers_the_ext_x_map_init_and_sniffs_without_one()
    {
        // Twitch's live audio_only playlist is fMP4 now: EXT-X-MAP init + .mp4 fragments. The
        // init presence is the strong signal even if the fragment head is short.
        var initUri = new Uri("https://seg.example/init.mp4");
        var segUri = new Uri("https://seg.example/1.mp4");
        var fmp4 = new TwitchHlsSegment(segUri, 1, 2.0, false, initUri);
        var ts = new TwitchHlsSegment(new Uri("https://seg.example/1.ts"), 1, 2.0, false, null);

        Assert.Equal(TwitchStreamRules.LiveSegmentContainer.Mp4Fragments,
            TwitchStreamRules.ContainerFor(fmp4, ReadOnlySpan<byte>.Empty));

        // No init: the bytes decide — an ftyp/styp/moof/sidx box head means fMP4, a TS sync
        // packet head means MPEG-TS, and nothing recognisable falls back to the historical TS.
        var mp4Head = new byte[] { 0, 0, 0, 0x1C, (byte)'s', (byte)'t', (byte)'y', (byte)'p' };
        Assert.Equal(TwitchStreamRules.LiveSegmentContainer.Mp4Fragments,
            TwitchStreamRules.ContainerFor(ts, mp4Head));
        var tsHead = new byte[TwitchStreamSniff.HeadLength];
        tsHead[0] = 0x47; tsHead[188] = 0x47;
        Assert.Equal(TwitchStreamRules.LiveSegmentContainer.MpegTs,
            TwitchStreamRules.ContainerFor(ts, tsHead));
        Assert.Equal(TwitchStreamRules.LiveSegmentContainer.MpegTs,
            TwitchStreamRules.ContainerFor(ts, ReadOnlySpan<byte>.Empty));
    }

    [Fact]
    public void ExpectedDownloadBytes_clamps_and_defaults()
    {
        Assert.Equal(500, TwitchStreamRules.ExpectedDownloadBytes(500, 1000));
        Assert.Equal(1000, TwitchStreamRules.ExpectedDownloadBytes(5000, 1000));
        Assert.Equal(1000, TwitchStreamRules.ExpectedDownloadBytes(null, 1000));
        Assert.Equal(1000, TwitchStreamRules.ExpectedDownloadBytes(0, 1000));
        Assert.Equal(0, TwitchStreamRules.ExpectedDownloadBytes(500, 0));
    }

    [Fact]
    public void OverCap_only_when_past_the_cap()
    {
        Assert.False(TwitchStreamRules.OverCap(1000, 1000));
        Assert.True(TwitchStreamRules.OverCap(1001, 1000));
        Assert.False(TwitchStreamRules.OverCap(1001, 0)); // cap 0 = no cap
    }

    [Fact]
    public void ClassifyDecodeFailure_maps_hrresults()
    {
        Assert.Equal(TwitchError.DecodeUnsupported, TwitchStreamRules.ClassifyDecodeFailure(unchecked((int)0xC00D5212)));
        Assert.Equal(TwitchError.DecodeUnsupported, TwitchStreamRules.ClassifyDecodeFailure(unchecked((int)0xC00D36B9)));
        Assert.Equal(TwitchError.DecodeUnsupported, TwitchStreamRules.ClassifyDecodeFailure(unchecked((int)0xC00D36C4)));
        Assert.Equal(TwitchError.DecodeUnavailable, TwitchStreamRules.ClassifyDecodeFailure(unchecked((int)0xC00D36E3)));
        Assert.Equal(TwitchError.DecodeUnavailable, TwitchStreamRules.ClassifyDecodeFailure(0));
    }

    [Fact]
    public void ErrorCopy_matches_the_playback_plan()
    {
        foreach (var error in Enum.GetValues<TwitchError>())
            Assert.Equal(TwitchPlaybackPlan.ErrorCopy(error), TwitchStreamRules.ErrorCopy(error));
    }

    // ---- source-neutral plan → transport -------------------------------------------------------

    [Fact]
    public void plan_routes_match_the_twitch_facts_routes()
    {
        Assert.Equal(TwitchStreamRules.Transport.Mp3Stream,
            TwitchStreamRules.TransportForPlan(new MusicPlaybackPlan("u", MusicContainer.Mp3Stream, MusicOrigin.YouTube)));
        Assert.Equal(TwitchStreamRules.Transport.HlsLive,
            TwitchStreamRules.TransportForPlan(new MusicPlaybackPlan("u", MusicContainer.TsPlaylist, MusicOrigin.Live)));
        Assert.Equal(TwitchStreamRules.Transport.HlsVod,
            TwitchStreamRules.TransportForPlan(new MusicPlaybackPlan("u", MusicContainer.FMp4Playlist, MusicOrigin.Twitch)));
        Assert.Equal(TwitchStreamRules.Transport.Direct,
            TwitchStreamRules.TransportForPlan(new MusicPlaybackPlan("u", MusicContainer.DirectM4a, MusicOrigin.YouTube)));
        Assert.Equal(TwitchStreamRules.Transport.Direct,
            TwitchStreamRules.TransportForPlan(new MusicPlaybackPlan("u", MusicContainer.DirectMp4, MusicOrigin.Twitch)));
        Assert.Equal(TwitchStreamRules.Transport.DirectTs,
            TwitchStreamRules.TransportForPlan(new MusicPlaybackPlan("u", MusicContainer.DirectTs, MusicOrigin.Local)));
    }

    // ---- unexpected pump failures classify honestly ----------------------------------------------

    [Fact]
    public void a_403_from_the_media_server_is_MediaRefused_not_a_decode_blame()
    {
        // The bug the music tab hit: the googlevideo CDN 403'd the download and the generic
        // pump catch blamed "Media Foundation isn't available", which sent the owner hunting
        // for a decoder problem that wasn't there.
        var exception = new HttpRequestException("Response status code does not indicate success: 403 (Forbidden).",
            inner: null, HttpStatusCode.Forbidden);
        Assert.Equal(TwitchError.MediaRefused, TwitchStreamRules.ClassifyUnexpected(exception));
        Assert.Equal(TwitchError.MediaRefused,
            TwitchStreamRules.ClassifyUnexpected(new HttpRequestException("401", null, HttpStatusCode.Unauthorized)));
    }

    [Fact]
    public void unexpected_failures_that_are_not_http_statuses_stay_DecodeUnavailable()
    {
        Assert.Equal(TwitchError.DecodeUnavailable, TwitchStreamRules.ClassifyUnexpected(new InvalidOperationException("boom")));
        Assert.Equal(TwitchError.DecodeUnavailable,
            TwitchStreamRules.ClassifyUnexpected(new HttpRequestException("dns error", null, HttpStatusCode.ServiceUnavailable)));
        Assert.Equal(TwitchError.DecodeUnavailable, TwitchStreamRules.ClassifyUnexpected(new IOException("socket closed")));
    }

    [Fact]
    public void MediaRefused_has_user_copy_on_both_taxonomies()
    {
        Assert.Contains("refused", TwitchPlaybackPlan.ErrorCopy(TwitchError.MediaRefused), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("again", YtMusicPlan.ErrorCopy(YtError.MediaRefused), StringComparison.OrdinalIgnoreCase);
        Assert.Equal((int)TwitchError.MediaRefused, (int)YtError.MediaRefused);
    }
}
