using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// The Overture music-tab strip's pure rules: button labels/gating, the state word, the
/// parse-failure copy and the facts-line formatting. The view (Ui/MusicRow.cs) is ImGui and is
/// not unit-tested.
/// </summary>
public class MusicRowTests
{
    private static YtTrackResolved Resolved =>
        new("https://x/y.m4a", "mp4a.40.2", "m4a", 213, "Never Gonna Give You Up", "Rick Astley", "dQw4w9WgXcQ");

    [Fact]
    public void Resolve_label_is_resolving_while_in_flight_and_resolve_otherwise()
    {
        Assert.Equal("Resolve", MusicRowCore.ResolveButtonLabel(false));
        Assert.Equal("Resolving…", MusicRowCore.ResolveButtonLabel(true));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("x", true)]
    public void Can_resolve_only_with_a_non_blank_draft(string? draft, bool expected)
    {
        Assert.Equal(expected, MusicRowCore.CanResolve(draft));
    }

    [Fact]
    public void Play_label_gating()
    {
        Assert.Equal("Play (not wired yet)", MusicRowCore.PlayButtonLabel(false, false));
        Assert.Equal("Play", MusicRowCore.PlayButtonLabel(true, false));
        Assert.Equal("Stop", MusicRowCore.PlayButtonLabel(true, true));
        Assert.False(MusicRowCore.CanPlay(false, true));
        Assert.False(MusicRowCore.CanPlay(true, false));
        Assert.True(MusicRowCore.CanPlay(true, true));
    }

    [Fact]
    public void State_line_words()
    {
        Assert.Equal(MusicRowCore.IdleCopy, MusicRowCore.StateLine(MusicRowState.Idle, YtError.None));
        Assert.Equal("Resolving…", MusicRowCore.StateLine(MusicRowState.Resolving, YtError.None));
        Assert.Equal("Resolved.", MusicRowCore.StateLine(MusicRowState.Resolved, YtError.None));
        var failed = MusicRowCore.StateLine(MusicRowState.Failed, YtError.BotCheck);
        Assert.StartsWith("Failed — ", failed);
        Assert.Contains(YtMusicPlan.ErrorCopy(YtError.BotCheck), failed);
    }

    [Fact]
    public void Facts_line_includes_title_uploader_duration_codec_ext()
    {
        var facts = MusicRowCore.DescribeResolved(Resolved);
        Assert.Contains("title: Never Gonna Give You Up", facts);
        Assert.Contains("by: Rick Astley", facts);
        Assert.Contains("duration: 3m 33s", facts);
        Assert.Contains("codec: mp4a.40.2", facts);
        Assert.Contains("ext: m4a", facts);
    }

    [Fact]
    public void Facts_line_tolerates_missing_metadata()
    {
        var facts = MusicRowCore.DescribeResolved(new YtTrackResolved("https://x", null, null, null, "", null, null));
        Assert.Contains("title: —", facts);
        Assert.Contains("duration: —", facts);
        Assert.DoesNotContain("by:", facts);
    }

    [Fact]
    public void Playback_key_prefers_the_resolved_watch_url()
    {
        var link = YtLink.Parse("https://music.youtube.com/watch?v=dQw4w9WgXcQ&list=RD");
        var outcome = new YtMusicResolveOutcome(Resolved, YtError.None, true, false, "");
        Assert.Equal("https://www.youtube.com/watch?v=dQw4w9WgXcQ", MusicRowCore.PlaybackKey(link, outcome));
        Assert.Equal("https://www.youtube.com/watch?v=dQw4w9WgXcQ", MusicRowCore.PlaybackKey(link, null));
        Assert.Equal(string.Empty, MusicRowCore.PlaybackKey(YtLink.NotYoutube, null));
    }

    [Fact]
    public void Normalize_and_truncate_and_duration_helpers()
    {
        Assert.Equal("https://x", MusicRowCore.NormalizeDraft("  https://x  "));
        Assert.Equal(string.Empty, MusicRowCore.NormalizeDraft("   "));
        Assert.Equal("abcdefghijk…", MusicRowCore.Truncate("abcdefghijklmnopqrst", 11));
        Assert.Equal("—", MusicRowCore.Truncate("", 5));
        Assert.Equal("3m 33s", MusicRowCore.FormatDuration(213));
        Assert.Equal("—", MusicRowCore.FormatDuration(null));
    }
}
