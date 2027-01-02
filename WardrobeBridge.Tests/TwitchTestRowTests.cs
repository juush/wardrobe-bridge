using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// The Overture "Twitch (test)" row's pure rules: button labels/gating, the state word, the
/// parse-failure copy and the facts-line formatting. The view itself (Ui/TwitchTestRow.cs) is
/// ImGui and is not unit-tested.
/// </summary>
public class TwitchTestRowTests
{
    private static TwitchTarget Vod => TwitchTarget.Parse("https://www.twitch.tv/videos/2967878539")!;
    private static TwitchTarget Clip => TwitchTarget.Parse("https://clips.twitch.tv/ExpensiveThoughtfulSalamanderJebaited-cWA3Pm0Zq9cil6vQ")!;
    private static TwitchTarget Live => TwitchTarget.Parse("https://www.twitch.tv/kaicenat")!;

    // ---- resolve button -------------------------------------------------------------------

    [Fact]
    public void Resolve_label_is_resolving_while_in_flight_and_resolve_otherwise()
    {
        Assert.Equal("Resolve", TwitchTestRowCore.ResolveButtonLabel(false));
        Assert.Equal("Resolving…", TwitchTestRowCore.ResolveButtonLabel(true));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("x", true)]
    public void Can_resolve_requires_a_non_blank_draft(string? draft, bool expected)
    {
        Assert.Equal(expected, TwitchTestRowCore.CanResolve(draft));
    }

    [Fact]
    public void Normalize_draft_trims_and_empties_blank()
    {
        Assert.Equal(string.Empty, TwitchTestRowCore.NormalizeDraft(null));
        Assert.Equal(string.Empty, TwitchTestRowCore.NormalizeDraft("   "));
        Assert.Equal("https://twitch.tv/x", TwitchTestRowCore.NormalizeDraft("  https://twitch.tv/x  "));
    }

    [Fact]
    public void Not_twitch_copy_is_the_playback_plan_copy()
    {
        Assert.Equal(TwitchPlaybackPlan.ErrorCopy(TwitchError.NotTwitchUrl), TwitchTestRowCore.NotTwitchCopy);
    }

    // ---- play button -----------------------------------------------------------------------

    [Fact]
    public void Play_is_disabled_and_says_not_wired_when_no_host_is_registered()
    {
        Assert.Equal("Play (not wired yet)", TwitchTestRowCore.PlayButtonLabel(wired: false, playing: false));
        Assert.False(TwitchTestRowCore.CanPlay(wired: false, hasResolved: true));
        Assert.NotEmpty(TwitchTestRowCore.NotWiredTooltip);
    }

    [Fact]
    public void Play_label_tracks_wired_state_and_playing()
    {
        Assert.Equal("Play", TwitchTestRowCore.PlayButtonLabel(wired: true, playing: false));
        Assert.Equal("Stop", TwitchTestRowCore.PlayButtonLabel(wired: true, playing: true));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void Can_play_needs_a_host_and_a_resolved_link(bool wired, bool hasResolved)
    {
        Assert.False(TwitchTestRowCore.CanPlay(wired, hasResolved));
    }

    [Fact]
    public void Can_play_with_host_and_resolved()
    {
        Assert.True(TwitchTestRowCore.CanPlay(true, true));
    }

    // ---- state line ------------------------------------------------------------------------

    [Fact]
    public void State_line_is_word_based_with_no_spinner()
    {
        Assert.Equal(TwitchTestRowCore.IdleCopy, TwitchTestRowCore.StateLine(TwitchTestState.Idle, TwitchError.None));
        Assert.Equal("Resolving…", TwitchTestRowCore.StateLine(TwitchTestState.Resolving, TwitchError.None));
        Assert.Equal("Resolved.", TwitchTestRowCore.StateLine(TwitchTestState.Resolved, TwitchError.None));
    }

    [Fact]
    public void Failed_state_line_carries_the_classified_reason()
    {
        var offline = TwitchTestRowCore.StateLine(TwitchTestState.Failed, TwitchError.Offline);
        Assert.Contains(TwitchPlaybackPlan.ErrorCopy(TwitchError.Offline), offline);
        Assert.Contains("Failed", offline);

        var missing = TwitchTestRowCore.StateLine(TwitchTestState.Failed, TwitchError.YtDlpMissing);
        Assert.Contains(TwitchPlaybackPlan.ErrorCopy(TwitchError.YtDlpMissing), missing);

        var unsupported = TwitchTestRowCore.StateLine(TwitchTestState.Failed, TwitchError.DecodeUnsupported);
        Assert.Contains(TwitchPlaybackPlan.ErrorCopy(TwitchError.DecodeUnsupported), unsupported);
    }

    // ---- facts line ------------------------------------------------------------------------

    [Fact]
    public void Describe_resolved_vod_has_kind_codec_ext_duration_title_and_protocol()
    {
        var resolved = new TwitchResolved(
            "https://video-weaver.nyc04.hls.ttvnw.net/v1/pl/abc/index-dvr.m3u8",
            "aac", "mp4", 19467, "🎁AMP SECRET SANTA...", "m3u8_native");

        var line = TwitchTestRowCore.DescribeResolved(Vod, resolved);

        Assert.Contains("kind: vod", line);
        Assert.Contains("codec: aac", line);
        Assert.Contains("ext: mp4", line);
        Assert.Contains("duration: 5h 24m", line);
        Assert.Contains("title: 🎁AMP SECRET SANTA...", line);
        Assert.Contains("protocol: m3u8_native", line);
    }

    [Fact]
    public void Describe_resolved_clip_has_nulls_rendered_as_dashes()
    {
        var resolved = new TwitchResolved(
            "https://clips-media-assets2.twitch.tv/abc.mp4",
            null, "mp4", 16, "clip title", "https");

        var line = TwitchTestRowCore.DescribeResolved(Clip, resolved);

        Assert.Contains("kind: clip", line);
        Assert.Contains("codec: —", line);
        Assert.Contains("ext: mp4", line);
        Assert.Contains("duration: 16s", line);
        Assert.Contains("protocol: https", line);
    }

    [Fact]
    public void Describe_resolved_live_has_live_kind()
    {
        var resolved = new TwitchResolved(
            "https://video-weaver.nyc04.hls.ttvnw.net/v1/pl/abc/index-123.m3u8",
            "aac", "mp4", null, "channel title", "m3u8_native");

        var line = TwitchTestRowCore.DescribeResolved(Live, resolved);

        Assert.Contains("kind: live", line);
        Assert.Contains("duration: —", line);
    }

    [Fact]
    public void Describe_resolved_collapses_a_multi_line_title_and_truncates_long_ones()
    {
        var longTitle = new string('x', 200) + "\nsecond line";
        var resolved = new TwitchResolved("https://a/b.m3u8", "aac", "mp4", 10, longTitle, "m3u8_native");

        var line = TwitchTestRowCore.DescribeResolved(Vod, resolved);

        Assert.DoesNotContain("\n", line);
        Assert.Contains("…", line);
    }

    // ---- duration --------------------------------------------------------------------------

    [Theory]
    [InlineData(0, "0s")]
    [InlineData(16, "16s")]
    [InlineData(59.6, "1m")]
    [InlineData(19467, "5h 24m")]
    [InlineData(3600, "1h")]
    [InlineData(3725, "1h 2m")]
    [InlineData(125, "2m 5s")]
    public void Format_duration(double seconds, string expected)
    {
        Assert.Equal(expected, TwitchTestRowCore.FormatDuration(seconds));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void Format_duration_rejects_bad_values(double seconds)
    {
        Assert.Equal("—", TwitchTestRowCore.FormatDuration(seconds));
    }

    // ---- truncation / collapse -------------------------------------------------------------

    [Fact]
    public void Truncate_adds_an_ellipsis_only_when_over_the_limit()
    {
        Assert.Equal("short", TwitchTestRowCore.Truncate("short", 10));
        Assert.Equal("exactly10", TwitchTestRowCore.Truncate("exactly10", 10));
        var t = TwitchTestRowCore.Truncate("a much longer title here", 5);
        Assert.Equal("a muc…", t);
    }

    [Fact]
    public void Truncate_handles_empty()
    {
        Assert.Equal("—", TwitchTestRowCore.Truncate(null, 10));
        Assert.Equal("—", TwitchTestRowCore.Truncate("", 10));
    }

    [Fact]
    public void Collapse_turns_runs_of_whitespace_into_one_space()
    {
        Assert.Equal("a b c", TwitchTestRowCore.Collapse("a  \n b\t c"));
        Assert.Equal(string.Empty, TwitchTestRowCore.Collapse(null));
        Assert.Equal(string.Empty, TwitchTestRowCore.Collapse("   "));
    }
}
