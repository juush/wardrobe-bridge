using WardrobeBridge.Security;
using Xunit;
using Platform = WardrobeBridge.Security.MediaComponentPlan.Platform;

namespace WardrobeBridge.Tests;

/// <summary>
/// The TV tablet Overture app's Twitch playback plan: the decision table over kind × platform ×
/// media facts → which selector, which decoder, whether live reconnects, and which error stops
/// it. Pure; WardrobeBridge.Tests walks the matrix without a host.
/// </summary>
public class TwitchPlaybackPlanTests
{
    private static TwitchPlaybackPlan.Result Plan(
        TwitchTarget.LinkKind kind, string? protocol, string? acodec, string? ext,
        Platform platform = Platform.WindowsNative, bool mf = true, bool ytdlp = true)
        => TwitchPlaybackPlan.Plan(new TwitchPlaybackPlan.Facts(kind, protocol, acodec, ext, platform, mf, ytdlp));

    // ---- the happy matrix --------------------------------------------------------------------

    [Theory]
    [InlineData("m3u8_native", "mp4a.40.2", "mp4", TwitchDecoder.AacTs, true)]   // live: TS HLS
    [InlineData("m3u8_native", "mp4a.40.2", "mp4", TwitchDecoder.Mp4Aac, false)] // VOD: fMP4 HLS
    public void Hls_protocol_predicts_ts_for_live_and_fmp4_for_vod(
        string protocol, string acodec, string ext, TwitchDecoder expected, bool live)
    {
        var result = Plan(live ? TwitchTarget.LinkKind.Live : TwitchTarget.LinkKind.Vod, protocol, acodec, ext);
        Assert.Equal(TwitchError.None, result.Error);
        Assert.Equal(expected, result.Decoder);
        Assert.Equal(live, result.LiveReconnect);
        Assert.Equal(TwitchPlaybackPlan.Selector.AudioOnly, result.Selector);
        Assert.True(result.Playable);
    }

    [Fact]
    public void Clip_https_mp4_predicts_mp4_aac()
    {
        var result = Plan(TwitchTarget.LinkKind.Clip, "https", "NA", "mp4");
        Assert.Equal(TwitchError.None, result.Error);
        Assert.Equal(TwitchDecoder.Mp4Aac, result.Decoder);
        Assert.False(result.LiveReconnect);
    }

    [Fact]
    public void Mp3_acodec_or_ext_predicts_mp3()
    {
        Assert.Equal(TwitchDecoder.Mp3, Plan(TwitchTarget.LinkKind.Vod, "https", "mp3", "mp3").Decoder);
        Assert.Equal(TwitchDecoder.Mp3, Plan(TwitchTarget.LinkKind.Vod, "https", "NA", "mp3").Decoder);
    }

    // ---- early error gates -------------------------------------------------------------------

    [Fact]
    public void Not_twitch_in_any_platform_is_NotTwitchUrl()
    {
        foreach (var platform in Enum.GetValues<Platform>())
        {
            var result = Plan(TwitchTarget.LinkKind.NotTwitch, null, null, null, platform);
            Assert.Equal(TwitchError.NotTwitchUrl, result.Error);
            Assert.False(result.Playable);
        }
    }

    [Fact]
    public void Missing_ytdlp_stops_the_plan_with_YtDlpMissing()
    {
        var result = Plan(TwitchTarget.LinkKind.Live, "m3u8_native", "mp4a.40.2", "mp4", ytdlp: false);
        Assert.Equal(TwitchError.YtDlpMissing, result.Error);
        Assert.False(result.Playable);
        Assert.False(result.LiveReconnect); // cannot reconnect a stream we never started
    }

    // ---- decode availability -----------------------------------------------------------------

    [Fact]
    public void Wine_without_media_foundation_cannot_decode_aac()
    {
        var result = Plan(TwitchTarget.LinkKind.Vod, "m3u8_native", "mp4a.40.2", "mp4",
            Platform.WindowsUnderWine, mf: false);
        Assert.Equal(TwitchError.DecodeUnavailable, result.Error);
        Assert.Equal(TwitchDecoder.Mp4Aac, result.Decoder);
    }

    [Fact]
    public void Wine_with_media_foundation_decodes_aac()
    {
        var result = Plan(TwitchTarget.LinkKind.Vod, "m3u8_native", "mp4a.40.2", "mp4",
            Platform.WindowsUnderWine, mf: true);
        Assert.Equal(TwitchError.None, result.Error);
        Assert.Equal(TwitchDecoder.Mp4Aac, result.Decoder);
    }

    [Fact]
    public void Linux_native_cannot_decode_aac_even_with_mf_flag()
    {
        var result = Plan(TwitchTarget.LinkKind.Live, "m3u8_native", "mp4a.40.2", "mp4",
            Platform.LinuxNative, mf: true);
        Assert.Equal(TwitchError.DecodeUnavailable, result.Error);
    }

    [Fact]
    public void Mp3_decodes_on_every_platform_without_media_foundation()
    {
        foreach (var platform in Enum.GetValues<Platform>())
        {
            var result = Plan(TwitchTarget.LinkKind.Vod, "https", "mp3", "mp3", platform, mf: false);
            Assert.Equal(TwitchError.None, result.Error);
            Assert.Equal(TwitchDecoder.Mp3, result.Decoder);
        }
    }

    [Fact]
    public void Unknown_media_shape_is_DecodeUnsupported()
    {
        // No protocol, no codec, no ext, and not a clip: nothing tells us what it is.
        var result = Plan(TwitchTarget.LinkKind.Vod, null, null, null);
        Assert.Equal(TwitchError.DecodeUnsupported, result.Error);
        Assert.Equal(TwitchDecoder.Unknown, result.Decoder);
    }

    // ---- pure helpers ------------------------------------------------------------------------

    [Fact]
    public void CanDecode_table()
    {
        Assert.True(TwitchPlaybackPlan.CanDecode(TwitchDecoder.Mp3, Platform.Unknown, false));
        Assert.False(TwitchPlaybackPlan.CanDecode(TwitchDecoder.AacTs, Platform.LinuxNative, true));
        Assert.True(TwitchPlaybackPlan.CanDecode(TwitchDecoder.AacTs, Platform.WindowsNative, true));
        Assert.False(TwitchPlaybackPlan.CanDecode(TwitchDecoder.AacTs, Platform.WindowsNative, false));
        Assert.False(TwitchPlaybackPlan.CanDecode(TwitchDecoder.Unknown, Platform.WindowsNative, true));
    }

    [Fact]
    public void Error_copy_is_present_for_every_error_and_empty_for_none()
    {
        foreach (var error in Enum.GetValues<TwitchError>())
        {
            var copy = TwitchPlaybackPlan.ErrorCopy(error);
            if (error == TwitchError.None) Assert.Equal("", copy);
            else Assert.False(string.IsNullOrWhiteSpace(copy), $"{error} has no copy");
        }
    }

    // ---- stderr classification ---------------------------------------------------------------

    [Theory]
    [InlineData("ERROR: [twitch:stream] x: The channel is not currently live", TwitchError.Offline)]
    [InlineData("ERROR: [twitch:vod] 1: Video 1 does not exist", TwitchError.Offline)]
    [InlineData("ERROR: [twitch:clips] abc: This clip is no longer available", TwitchError.Offline)]
    [InlineData("ERROR: [twitch:vod] 1: This video is subscriber-only", TwitchError.Private)]
    [InlineData("ERROR: [twitch:vod] 1: This video is private", TwitchError.Private)]
    [InlineData("ERROR: [twitch:vod] 1: This video is not available in your region", TwitchError.GeoBlocked)]
    [InlineData("ERROR: [twitch:vod] 1: Unable to extract data", TwitchError.ExtractorBroken)]
    [InlineData("cannot execute /path/yt-dlp_linux: Permission denied", TwitchError.YtDlpMissing)]
    [InlineData("exec format error", TwitchError.YtDlpMissing)]
    [InlineData("", TwitchError.ExtractorBroken)]
    public void Classify_stderr_maps_the_twitch_failure_sentences(string stderr, TwitchError expected)
    {
        Assert.Equal(expected, TwitchPlaybackPlan.ClassifyStderr(stderr));
    }
}
