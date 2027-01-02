using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// Pure Twitch video layer: the yt-dlp video-format selector, the SW canvas ladder, the
/// resolved-URL classification and the card's word-based status copy.
/// </summary>
public class TwitchVideoPlanTests
{
    // ---- format selector -------------------------------------------------------------------

    [Fact]
    public void Selector_defaults_to_720_and_mirrors_the_aetherphone_shape()
    {
        var s = TwitchVideoPlan.FormatSelector();
        Assert.Equal(720, TwitchVideoPlan.DefaultMaxHeight);
        Assert.Equal(
            "bestvideo[height<=?720][vcodec^=avc1]+bestaudio/bestvideo[height<=?720][ext=mp4]+bestaudio/best[height<=?720]/best",
            s);
    }

    [Theory]
    [InlineData(360, "bestvideo[height<=?360][vcodec^=avc1]+bestaudio")]
    [InlineData(480, "bestvideo[height<=?480][vcodec^=avc1]+bestaudio")]
    [InlineData(1080, "bestvideo[height<=?1080][vcodec^=avc1]+bestaudio")]
    public void Selector_uses_the_requested_height(int height, string expectedPrefix)
    {
        Assert.StartsWith(expectedPrefix, TwitchVideoPlan.FormatSelector(height));
    }

    [Fact]
    public void Selector_clamps_a_garbage_height_into_a_sane_range()
    {
        Assert.Contains("height<=?144", TwitchVideoPlan.FormatSelector(0));
        Assert.Contains("height<=?2160", TwitchVideoPlan.FormatSelector(99_999));
    }

    // ---- canvas ladder ---------------------------------------------------------------------

    [Theory]
    [InlineData(240, 640, 360)]
    [InlineData(360, 640, 360)]
    [InlineData(361, 854, 480)]
    [InlineData(480, 854, 480)]
    [InlineData(720, 854, 480)]
    [InlineData(1080, 854, 480)]
    public void Canvas_ladder_caps_at_854x480(int sourceHeight, int width, int height)
    {
        Assert.Equal((width, height), TwitchVideoPlan.CanvasFor(sourceHeight));
    }

    [Fact]
    public void Canvas_defaults_to_640x360_when_the_height_is_unknown()
    {
        Assert.Equal((640, 360), TwitchVideoPlan.CanvasFor((int?)null));
        Assert.Equal((640, 360), TwitchVideoPlan.CanvasFor(0));
        Assert.Equal((640, 360), TwitchVideoPlan.CanvasFor(-5));
    }

    [Fact]
    public void Canvas_constants_are_the_pinned_defaults()
    {
        Assert.Equal(640, TwitchVideoPlan.DefaultCanvasWidth);
        Assert.Equal(360, TwitchVideoPlan.DefaultCanvasHeight);
        Assert.Equal(854, TwitchVideoPlan.MaxCanvasWidth);
        Assert.Equal(480, TwitchVideoPlan.MaxCanvasHeight);
    }

    // ---- URL classification ----------------------------------------------------------------

    [Theory]
    [InlineData("https://video-weaver.nyc01.hls.ttvnw.net/v1/playlist/abc.m3u8", TwitchVideoUrlKind.M3u8Variant)]
    [InlineData("https://cdn.example/live/index-dvr.m3u8?token=x", TwitchVideoUrlKind.M3u8Variant)]
    [InlineData("https://clips-media-assets2.twitch.tv/123.mp4", TwitchVideoUrlKind.DirectFile)]
    [InlineData("https://cdn.example/file.m4v", TwitchVideoUrlKind.DirectFile)]
    [InlineData("https://cdn.example/file.webm", TwitchVideoUrlKind.DirectFile)]
    [InlineData("https://cdn.example/seg.ts", TwitchVideoUrlKind.DirectFile)]
    public void Classify_url_recognises_playlists_and_direct_files(string url, TwitchVideoUrlKind expected)
    {
        Assert.Equal(expected, TwitchVideoPlan.ClassifyUrl(url));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("https://www.twitch.tv/somestreamer")]           // a page URL must never reach mpv
    [InlineData("ftp://cdn.example/video.mp4")]                  // not http(s)
    [InlineData("not a url")]
    public void Classify_url_refuses_page_links_and_junk(string? url)
    {
        Assert.Equal(TwitchVideoUrlKind.Unknown, TwitchVideoPlan.ClassifyUrl(url));
    }

    [Fact]
    public void A_master_playlist_is_refined_from_the_text()
    {
        var kind = TwitchVideoPlan.ClassifyUrl("https://cdn.example/master.m3u8");
        Assert.Equal(TwitchVideoUrlKind.M3u8Master,
            TwitchVideoPlan.RefinePlaylist(kind, "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1\nlow.m3u8"));
        Assert.Equal(TwitchVideoUrlKind.M3u8Variant,
            TwitchVideoPlan.RefinePlaylist(kind, "#EXTM3U\n#EXTINF:2,\nseg.ts"));
    }

    [Fact]
    public void Refine_only_touches_playlists()
    {
        Assert.Equal(TwitchVideoUrlKind.DirectFile,
            TwitchVideoPlan.RefinePlaylist(TwitchVideoUrlKind.DirectFile, "#EXTM3U\n#EXT-X-STREAM-INF:x"));
    }

    // ---- status copy -----------------------------------------------------------------------

    [Fact]
    public void Status_lines_are_word_based_and_pinned()
    {
        Assert.Equal("No video", TwitchVideoPlan.StatusLine(TwitchVideoState.Idle));
        Assert.Equal("Resolving video…", TwitchVideoPlan.StatusLine(TwitchVideoState.Resolving));
        Assert.Equal("Loading video…", TwitchVideoPlan.StatusLine(TwitchVideoState.Loading));
        Assert.Equal("Playing", TwitchVideoPlan.StatusLine(TwitchVideoState.Playing));
        Assert.Equal("Video unavailable — playing audio only",
            TwitchVideoPlan.StatusLine(TwitchVideoState.AudioOnly));
        Assert.Equal("Video unavailable", TwitchVideoPlan.StatusLine(TwitchVideoState.Unavailable));
        Assert.Equal("Video failed", TwitchVideoPlan.StatusLine(TwitchVideoState.Failed));
    }

    [Fact]
    public void Audio_only_and_unavailable_show_the_honest_line()
    {
        Assert.True(TwitchVideoPlan.ShowsAudioOnlyLine(TwitchVideoState.AudioOnly));
        Assert.True(TwitchVideoPlan.ShowsAudioOnlyLine(TwitchVideoState.Unavailable));
        Assert.False(TwitchVideoPlan.ShowsAudioOnlyLine(TwitchVideoState.Playing));
    }

    [Fact]
    public void Only_playing_uploads_a_frame()
    {
        Assert.True(TwitchVideoPlan.ShouldUploadFrame(TwitchVideoState.Playing));
        Assert.False(TwitchVideoPlan.ShouldUploadFrame(TwitchVideoState.Loading));
        Assert.False(TwitchVideoPlan.ShouldUploadFrame(TwitchVideoState.AudioOnly));
        Assert.False(TwitchVideoPlan.ShouldUploadFrame(TwitchVideoState.Unavailable));
    }

    [Fact]
    public void Upload_due_caps_at_about_30_fps()
    {
        Assert.True(TwitchVideoPlan.UploadDue(nowMs: 1_000, lastUploadMs: 0));     // first upload
        Assert.True(TwitchVideoPlan.UploadDue(nowMs: 1_033, lastUploadMs: 1_000));  // 33 ms elapsed
        Assert.False(TwitchVideoPlan.UploadDue(nowMs: 1_020, lastUploadMs: 1_000)); // too soon
    }

    // ---- video print field list ------------------------------------------------------------

    [Fact]
    public void Video_fields_extend_the_audio_field_list_with_dimensions()
    {
        Assert.Equal(8, TwitchVideoPlan.VideoFields.Count);
        Assert.Equal("url", TwitchVideoPlan.VideoFields[0] is string s0 && s0.StartsWith("%(url)") ? "url" : "?");
        Assert.Contains("%(width)s", TwitchVideoPlan.VideoFields);
        Assert.Contains("%(height)s", TwitchVideoPlan.VideoFields);
    }
}
