using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// The "what's new" card's version logic: which assembly version string the plugin compares
/// against the config, and when the card should show. A regression here means either a card that
/// never appears or one that nags on every load — both game-only symptoms — so the pure helpers
/// are pinned here.
/// </summary>
public class WhatsNewTests
{
    [Fact]
    public void Assembly_version_normalises_to_major_minor_patch()
    {
        Assert.Equal("0.1.58", WhatsNew.CurrentVersion(new Version(0, 1, 58)));
        Assert.Equal("0.1.58", WhatsNew.CurrentVersion(new Version(0, 1, 58, 0)));
    }

    [Fact]
    public void Four_part_versions_keep_their_revision()
    {
        Assert.Equal("0.1.58.3", WhatsNew.CurrentVersion(new Version(0, 1, 58, 3)));
    }

    [Fact]
    public void Missing_assembly_version_is_null()
    {
        Assert.Null(WhatsNew.CurrentVersion(null));
    }

    [Fact]
    public void Card_shows_when_the_running_version_was_not_seen()
    {
        Assert.True(WhatsNew.ShouldShow("0.1.58", null));
        Assert.True(WhatsNew.ShouldShow("0.1.58", ""));
        Assert.True(WhatsNew.ShouldShow("0.1.58", "0.1.57"));
    }

    [Fact]
    public void Card_stays_hidden_for_a_seen_version()
    {
        Assert.False(WhatsNew.ShouldShow("0.1.58", "0.1.58"));
    }

    [Fact]
    public void Unknown_current_version_never_shows_the_card()
    {
        Assert.False(WhatsNew.ShouldShow(null, null));
        Assert.False(WhatsNew.ShouldShow("", "0.1.57"));
        Assert.False(WhatsNew.ShouldShow("   ", null));
    }

    [Fact]
    public void Seen_version_compare_ignores_stray_whitespace()
    {
        Assert.False(WhatsNew.ShouldShow(" 0.1.58 ", "0.1.58"));
        Assert.True(WhatsNew.ShouldShow(" 0.1.59 ", "0.1.58"));
    }
}
