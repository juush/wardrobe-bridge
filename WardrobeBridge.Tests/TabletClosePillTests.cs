using System.Numerics;
using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// The status bar's close (✕) pill geometry (Security/TabletClosePill.cs): a square pill
/// immediately LEFT of the centre pill, in the same pill family (same height, same gap the
/// header actions use), hit-tested inclusive like every other bar rect. The pill is a distinct
/// control from the centre pill (close the tablet window) — the centre pill minimises.
/// </summary>
public class TabletClosePillTests
{
    private const float Scale = 1.3f;

    [Fact]
    public void The_close_pill_sits_immediately_left_of_the_centre_pill()
    {
        var centreMin = new Vector2(300f, 40f);
        var (min, max) = TabletClosePill.Rect(centreMin, 25f, Scale);

        // Gap is the shared 6*scale header-pill gap, and the pill is a square of the centre
        // pill's height, vertically aligned with the centre pill.
        Assert.Equal(centreMin.X - 6f * Scale, max.X, 3);
        Assert.Equal(centreMin.Y, min.Y);
        Assert.Equal(centreMin.Y + 25f, max.Y);
        Assert.Equal(max.X - 25f, min.X);
    }

    [Fact]
    public void The_close_pill_is_hit_only_inside_its_own_rect()
    {
        var centreMin = new Vector2(300f, 40f);
        var (min, max) = TabletClosePill.Rect(centreMin, 25f, Scale);

        Assert.True(TabletClosePill.Hit(new Vector2((min.X + max.X) * 0.5f, (min.Y + max.Y) * 0.5f), min, max));
        // Inside the gap, outside the pill: not a close hit.
        Assert.False(TabletClosePill.Hit(new Vector2(max.X + 1f, min.Y + 1f), min, max));
        // Inside the centre pill: never a close hit.
        Assert.False(TabletClosePill.Hit(centreMin + new Vector2(1f, 1f), min, max));
    }

    [Fact]
    public void The_two_pills_never_overlap()
    {
        var centreMin = new Vector2(300f, 40f);
        var (min, max) = TabletClosePill.Rect(centreMin, 25f, Scale);

        Assert.True(max.X < centreMin.X, "the close pill must stay strictly left of the centre pill");
        Assert.True(max.Y <= centreMin.Y + 25f && min.Y >= centreMin.Y);
    }

    [Fact]
    public void The_glyph_is_the_atlas_safe_heavy_cross()
    {
        // Spec change (02 Jan 2027): the close pill's glyph moved U+2715 ✕ -> U+2716 ✖.
        // U+2716 is the HEAVY X that the Noto Emoji face carries — the same face the centre
        // pill's ➖ (U+2796) comes from, so the pair reads as matched weight (U+2715 only
        // exists in Noto Sans Symbols 2, the thin stroke that looked mismatched).
        Assert.Equal("✖", TabletClosePill.Glyph);
        Assert.Equal(0x2716, TabletClosePill.Glyph[0]);
        var cp = TabletClosePill.Glyph[0];
        Assert.InRange(cp, (char)0x2600, (char)0x27BF);
    }
}
