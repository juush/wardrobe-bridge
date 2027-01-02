using System.Text;
using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// First-bytes sniff for the decoder a Twitch stream needs: MP3 sync, ADTS AAC (0xFFFx),
/// MPEG-TS 0x47 packing, MP4 ftyp, ID3v2 skip, plus the content-type/extension fallbacks. Pure;
/// fixtures are the real header shapes Twitch's audio_only streams produce.
/// </summary>
public class TwitchStreamSniffTests
{
    // MPEG-1 Layer III 320 kbps 44.1 kHz stereo header (the radio's FF FB E0 64) + a second
    // frame header after the 1044-byte frame so the two-frame check sees a clean pair.
    private static byte[] Mp3Head()
    {
        var bytes = new byte[1044 + 4];
        byte[] header = [0xFF, 0xFB, 0xE0, 0x64];
        header.CopyTo(bytes, 0);
        header.CopyTo(bytes, 1044);
        return bytes;
    }

    // One ADTS AAC-LC header, 48 kHz stereo, frame length 100 (0xFF 0xF1 0x4C 0x80 0x0C 0x80 0x00).
    private static readonly byte[] AdtsHeader = [0xFF, 0xF1, 0x4C, 0x80, 0x0C, 0x80, 0x00];

    private static byte[] AdtsTwoFrames()
    {
        var bytes = new byte[100 + 7];
        AdtsHeader.CopyTo(bytes, 0);
        AdtsHeader.CopyTo(bytes, 100);
        return bytes;
    }

    private static byte[] TsHead()
    {
        var bytes = new byte[188 * 3];
        bytes[0] = 0x47;
        bytes[188] = 0x47;
        bytes[376] = 0x47;
        return bytes;
    }

    private static byte[] Mp4Head()
    {
        var bytes = new byte[32];
        // box size 0x00000018 then "ftyp"
        bytes[3] = 0x18;
        Encoding.ASCII.GetBytes("ftyp").CopyTo(bytes, 4);
        return bytes;
    }

    // ---- byte detection ----------------------------------------------------------------------

    [Fact]
    public void Mp3_sync_is_detected()
    {
        Assert.Equal(TwitchDecoder.Mp3, TwitchStreamSniff.SniffBytes(Mp3Head()));
    }

    [Fact]
    public void Adts_sync_is_detected()
    {
        Assert.Equal(TwitchDecoder.AacAdts, TwitchStreamSniff.SniffBytes(AdtsHeader));
        Assert.Equal(TwitchDecoder.AacAdts, TwitchStreamSniff.SniffBytes(AdtsTwoFrames()));
    }

    [Fact]
    public void Mpeg_ts_source_is_detected()
    {
        Assert.Equal(TwitchDecoder.AacTs, TwitchStreamSniff.SniffBytes(TsHead()));
    }

    [Fact]
    public void Mp4_ftyp_is_detected()
    {
        Assert.Equal(TwitchDecoder.Mp4Aac, TwitchStreamSniff.SniffBytes(Mp4Head()));
    }

    [Fact]
    public void Fmp4_segment_boxes_are_detected_as_mp4()
    {
        foreach (var box in new[] { "styp", "moof", "sidx" })
        {
            var bytes = new byte[32];
            bytes[3] = 0x18;
            Encoding.ASCII.GetBytes(box).CopyTo(bytes, 4);
            Assert.Equal(TwitchDecoder.Mp4Aac, TwitchStreamSniff.SniffBytes(bytes));
        }
    }

    [Fact]
    public void Id3v2_prefix_is_skipped_before_detection()
    {
        // 10-byte ID3v2 header, syncsafe size 0 (empty tag), then an ftyp box.
        byte[] id3 = [(byte)'I', (byte)'D', (byte)'3', 4, 0, 0, 0, 0, 0, 0];
        var head = id3.Concat(Mp4Head()).ToArray();
        Assert.Equal(TwitchDecoder.Mp4Aac, TwitchStreamSniff.SniffBytes(head));
    }

    [Fact]
    public void Empty_or_garbage_head_is_unknown()
    {
        Assert.Equal(TwitchDecoder.Unknown, TwitchStreamSniff.SniffBytes(ReadOnlySpan<byte>.Empty));
        Assert.Equal(TwitchDecoder.Unknown, TwitchStreamSniff.SniffBytes([0, 0, 0, 0, 0, 0, 0, 0, 0, 0]));
    }

    [Fact]
    public void A_lone_0x47_not_packed_at_188_is_not_ts()
    {
        var bytes = new byte[256];
        bytes[0] = 0x47;
        Assert.NotEqual(TwitchDecoder.AacTs, TwitchStreamSniff.SniffBytes(bytes));
    }

    [Fact]
    public void A_single_mp3_header_byte_pair_that_is_not_a_real_header_is_not_mp3()
    {
        // 0xFF 0xFF: sync set but layer bits 0b11 and sample-rate index 3 (reserved).
        byte[] fake = [0xFF, 0xFF, 0xFF, 0xFF];
        Assert.NotEqual(TwitchDecoder.Mp3, TwitchStreamSniff.SniffBytes(fake));
    }

    // ---- fallbacks ---------------------------------------------------------------------------

    [Fact]
    public void Sniff_uses_bytes_before_content_type()
    {
        // Announced audio/mpeg but the bytes are MP4: the bytes win.
        Assert.Equal(TwitchDecoder.Mp4Aac,
            TwitchStreamSniff.Sniff(Mp4Head(), "audio/mpeg", "mp3"));
    }

    [Theory]
    [InlineData("audio/mpeg", TwitchDecoder.Mp3)]
    [InlineData("audio/mp3", TwitchDecoder.Mp3)]
    [InlineData("audio/aac", TwitchDecoder.AacAdts)]
    [InlineData("audio/aacp", TwitchDecoder.AacAdts)]
    [InlineData("video/mp2t", TwitchDecoder.AacTs)]
    [InlineData("video/mp4", TwitchDecoder.Mp4Aac)]
    [InlineData("audio/mp4", TwitchDecoder.Mp4Aac)]
    public void Content_type_fallback(string contentType, TwitchDecoder expected)
    {
        Assert.Equal(expected, TwitchStreamSniff.FromContentType(contentType));
    }

    [Theory]
    [InlineData("mp3", TwitchDecoder.Mp3)]
    [InlineData("mp4", TwitchDecoder.Mp4Aac)]
    [InlineData("m4a", TwitchDecoder.Mp4Aac)]
    [InlineData("ts", TwitchDecoder.AacTs)]
    [InlineData("aac", TwitchDecoder.AacAdts)]
    public void Extension_fallback(string ext, TwitchDecoder expected)
    {
        Assert.Equal(expected, TwitchStreamSniff.FromExtension(ext));
    }

    [Fact]
    public void Empty_head_falls_back_to_content_type_then_extension()
    {
        Assert.Equal(TwitchDecoder.Mp3,
            TwitchStreamSniff.Sniff(ReadOnlySpan<byte>.Empty, "audio/mpeg", null));
        Assert.Equal(TwitchDecoder.Mp4Aac,
            TwitchStreamSniff.Sniff(ReadOnlySpan<byte>.Empty, null, "mp4"));
        Assert.Equal(TwitchDecoder.Unknown,
            TwitchStreamSniff.Sniff(ReadOnlySpan<byte>.Empty, null, null));
    }
}
