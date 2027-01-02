using WardrobeBridge.Security;
using Xunit;
using Platform = WardrobeBridge.Security.MediaComponentPlan.Platform;

namespace WardrobeBridge.Tests;

/// <summary>
/// Pure YouTube link grammar (YtLink) + the music-tab track plan (YtMusicPlan): selector,
/// print fields + parser, container/plan matrix and the stderr classifier. Pure — no host.
/// </summary>
public class YtLinkTests
{
    // ---- link grammar -----------------------------------------------------------------------

    [Theory]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ")]
    [InlineData("https://youtube.com/watch?v=dQw4w9WgXcQ")]
    [InlineData("https://m.youtube.com/watch?v=dQw4w9WgXcQ")]
    [InlineData("https://music.youtube.com/watch?v=dQw4w9WgXcQ")]
    [InlineData("https://music.youtube.com/watch?v=dQw4w9WgXcQ&list=RDAMVM")]
    [InlineData("https://youtu.be/dQw4w9WgXcQ")]
    [InlineData("https://youtu.be/dQw4w9WgXcQ?t=42")]
    [InlineData("https://www.youtube.com/shorts/dQw4w9WgXcQ")]
    [InlineData("https://www.youtube.com/embed/dQw4w9WgXcQ")]
    [InlineData("https://www.youtube.com/live/dQw4w9WgXcQ")]
    [InlineData("  https://www.youtube.com/watch?v=dQw4w9WgXcQ  ")]
    public void Parses_a_video_id_and_canonicalises_the_watch_url(string input)
    {
        var parsed = YtLink.Parse(input);
        Assert.True(parsed.IsYoutube);
        Assert.Equal("dQw4w9WgXcQ", parsed.VideoId);
        Assert.Equal("https://www.youtube.com/watch?v=dQw4w9WgXcQ", parsed.NormalizedUrl);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not a url")]
    [InlineData("dQw4w9WgXcQ")] // a bare id is not a link
    [InlineData("https://www.youtube.com/watch?v=short")] // id not 11 chars
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXc!")] // bad char
    [InlineData("https://www.youtube.com/watch")] // no v= param
    [InlineData("https://vimeo.com/12345678901")]
    [InlineData("https://www.youtube.com.evil.example/watch?v=dQw4w9WgXcQ")]
    [InlineData("https://user:pw@www.youtube.com/watch?v=dQw4w9WgXcQ")] // credentials
    [InlineData("http://www.youtube.com:8080/watch?v=dQw4w9WgXcQ")] // non-default port
    public void Rejects_non_youtube_or_malformed_input(string? input)
    {
        var parsed = YtLink.Parse(input);
        Assert.False(parsed.IsYoutube);
        Assert.Equal(string.Empty, parsed.VideoId);
        Assert.Equal(string.Empty, parsed.NormalizedUrl);
    }

    // ---- plan ------------------------------------------------------------------------------

    private static YtMusicPlan.Result Plan(string? protocol, string? acodec, string? ext,
        Platform platform = Platform.WindowsNative, bool mf = true, bool ytdlp = true, bool isLink = true)
        => YtMusicPlan.Plan(new YtMusicPlan.Facts(isLink, protocol, acodec, ext, platform, mf, ytdlp));

    [Fact]
    public void Itag_140_m4a_is_direct_m4a_and_playable_with_mf()
    {
        var result = Plan("https", "mp4a.40.2", "m4a");
        Assert.True(result.Playable);
        Assert.Equal(YtError.None, result.Error);
        Assert.Equal(MusicContainer.DirectM4a, result.Container);
        Assert.Equal(MusicOrigin.YouTube, result.Origin);
    }

    [Fact]
    public void Direct_mp4_and_playlist_and_mp3_routes()
    {
        Assert.Equal(MusicContainer.DirectMp4, Plan("https", "mp4a.40.2", "mp4").Container);
        Assert.Equal(MusicContainer.FMp4Playlist, Plan("m3u8_native", "mp4a.40.2", "mp4").Container);
        Assert.Equal(MusicContainer.Mp3Stream, Plan("https", "mp3", "mp3").Container);
    }

    [Theory]
    [InlineData(Platform.WindowsNative, true, YtError.None)]
    [InlineData(Platform.WindowsUnderWine, true, YtError.None)]
    [InlineData(Platform.WindowsUnderWine, false, YtError.DecodeUnavailable)]
    [InlineData(Platform.LinuxNative, true, YtError.DecodeUnavailable)]
    [InlineData(Platform.Unknown, false, YtError.DecodeUnavailable)]
    public void Mf_gate_matches_the_twitch_taxonomy(Platform platform, bool mf, YtError expected)
    {
        var result = Plan("https", "mp4a.40.2", "m4a", platform, mf);
        Assert.Equal(expected, result.Error);
        Assert.Equal(expected == YtError.None, result.Playable);
    }

    [Fact]
    public void Not_a_link_is_NotYoutubeUrl()
    {
        var result = Plan("https", "mp4a.40.2", "m4a", isLink: false);
        Assert.Equal(YtError.NotYoutubeUrl, result.Error);
        Assert.False(result.Playable);
    }

    [Fact]
    public void YtDlp_missing_beats_the_decode_gate()
    {
        var result = Plan("https", "mp4a.40.2", "m4a", ytdlp: false);
        Assert.Equal(YtError.YtDlpMissing, result.Error);
    }

    [Fact]
    public void Unknown_container_is_unsupported()
    {
        var result = Plan("https", "opus", "webm");
        Assert.Equal(YtError.DecodeUnsupported, result.Error);
        Assert.Equal(MusicContainer.Unknown, result.Container);
    }

    [Fact]
    public void Base_flags_do_not_pass_no_js_runtime_and_pin_the_selector()
    {
        var cmd = YtMusicPlan.Command();
        Assert.DoesNotContain("--no-js-runtime", cmd.Flags);
        Assert.Contains("--no-playlist", cmd.Flags);
        Assert.Contains("--skip-download", cmd.Flags);
        Assert.Contains(YtMusicPlan.Selector, cmd.Flags);
        Assert.Equal("140/bestaudio[ext=m4a]/bestaudio", YtMusicPlan.Selector);
        Assert.Equal(7, cmd.Fields.Count);
        Assert.False(YtMusicPlan.NoJsRuntime);
    }

    // ---- parse -----------------------------------------------------------------------------

    private const string SevenLines =
        "https://rr1---sn.googlevideo.com/videoplayback?itag=140\n" +
        "mp4a.40.2\n" +
        "m4a\n" +
        "213\n" +
        "Never Gonna Give You Up\n" +
        "Rick Astley\n" +
        "dQw4w9WgXcQ\n";

    [Fact]
    public void Parse_reads_all_seven_fields()
    {
        var resolved = YtMusicPlan.Parse(SevenLines);
        Assert.NotNull(resolved);
        Assert.True(resolved!.IsUsable);
        Assert.Equal("https://rr1---sn.googlevideo.com/videoplayback?itag=140", resolved.Url);
        Assert.Equal("mp4a.40.2", resolved.Acodec);
        Assert.Equal("m4a", resolved.Ext);
        Assert.Equal(213, resolved.DurationSeconds);
        Assert.Equal("Never Gonna Give You Up", resolved.Title);
        Assert.Equal("Rick Astley", resolved.Uploader);
        Assert.Equal("dQw4w9WgXcQ", resolved.VideoId);
    }

    [Fact]
    public void Parse_handles_wrapped_title_and_NA_fields()
    {
        var output =
            "https://x/y.m4a\n" +
            "mp4a.40.2\n" +
            "m4a\n" +
            "NA\n" +
            "Line one\n" +
            "Line two\n" +
            "Uploader\n" +
            "abcdefghijk\n";
        var resolved = YtMusicPlan.Parse(output);
        Assert.NotNull(resolved);
        Assert.Equal("Line one Line two", resolved!.Title);
        Assert.Null(resolved.DurationSeconds);
        Assert.Equal("Uploader", resolved.Uploader);
        Assert.Equal("abcdefghijk", resolved.VideoId);
    }

    [Fact]
    public void Parse_rejects_empty_or_url_less_output()
    {
        Assert.Null(YtMusicPlan.Parse(null));
        Assert.Null(YtMusicPlan.Parse(""));
        Assert.Null(YtMusicPlan.Parse("NA\nmp4a\nm4a\n1\nt\nu\ni\n"));
        Assert.Null(YtMusicPlan.Parse("https://x\nmp4a\nm4a\n")); // too short
    }

    // ---- stderr classifier -----------------------------------------------------------------

    [Theory]
    [InlineData("ERROR: [youtube] x: Sign in to confirm you're not a bot", YtError.BotCheck)]
    [InlineData("ERROR: [youtube] x: This video is age-restricted", YtError.Restricted)]
    [InlineData("ERROR: [youtube] x: Video unavailable", YtError.Unavailable)]
    [InlineData("ERROR: no such file or directory: yt-dlp", YtError.YtDlpMissing)]
    [InlineData("ERROR: [youtube] some other unexpected parser failure", YtError.ExtractorBroken)]
    public void Classify_stderr_maps_the_youtube_refusals(string stderr, YtError expected)
    {
        Assert.Equal(expected, YtMusicPlan.ClassifyStderr(stderr));
    }

    [Fact]
    public void Error_copy_is_nonempty_for_every_error()
    {
        foreach (var error in Enum.GetValues<YtError>())
        {
            if (error == YtError.None) Assert.Equal(string.Empty, YtMusicPlan.ErrorCopy(error));
            else Assert.False(string.IsNullOrWhiteSpace(YtMusicPlan.ErrorCopy(error)), error.ToString());
        }
    }
}
