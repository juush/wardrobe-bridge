using System.Numerics;
using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// Pure geometry tests for the status bar's segmented control (Security/StatusBarCapsule.cs):
/// the home-screen capsule joining the ✖ (close) and ➖ (minimise) controls into one rounded
/// container. Asserts the layout invariants the draw site relies on — the right segment IS the
/// old centre pill's rect (so the header flow does not move), the left square abuts flush, the
/// hit zones are a disjoint cover of the capsule, and per-segment ink centring lands the glyph
/// on the SEGMENT centre (not the capsule centre).
/// </summary>
public class StatusBarCapsuleTests
{
    private static StatusBarCapsule.Layout Sample() => new(new Vector2(200f, 100f), new Vector2(260f, 125f));

    // ---- Layout -------------------------------------------------------------------------

    [Fact]
    public void height_equals_the_centre_pill_height()
    {
        var l = Sample();
        Assert.Equal(25f, l.Height);
        Assert.Equal(12.5f, l.Radius);
    }

    [Fact]
    public void right_segment_is_exactly_the_centre_rect()
    {
        var l = Sample();
        Assert.Equal(l.CentreMin, l.RightMin);
        Assert.Equal(l.CentreMax, l.RightMax);
    }

    [Fact]
    public void left_segment_is_a_square_flush_with_the_right()
    {
        var l = Sample();
        // Side = height, top aligned with the centre rect, right edge = centreMin.X.
        Assert.Equal(new Vector2(200f - 25f, 100f), l.LeftMin);
        Assert.Equal(new Vector2(200f, 125f), l.LeftMax);
        Assert.Equal(l.Height, l.LeftMax.X - l.LeftMin.X);
        Assert.Equal(l.Height, l.LeftMax.Y - l.LeftMin.Y);
        // Flush join: no gap, no overlap.
        Assert.Equal(l.LeftMax.X, l.RightMin.X);
    }

    [Fact]
    public void capsule_spans_left_edge_to_centre_right_edge()
    {
        var l = Sample();
        Assert.Equal(l.LeftMin, l.CapsuleMin);
        Assert.Equal(l.RightMax, l.CapsuleMax);
    }

    [Fact]
    public void divider_sits_on_the_shared_edge_inset_by_the_radius()
    {
        var l = Sample();
        Assert.Equal(l.CentreMin.X, l.DividerX);
        // Thin 1px-wide rect.
        Assert.Equal(1f, l.DividerMax.X - l.DividerMin.X);
        // Vertically inset by a quarter of the height on both ends, non-degenerate.
        Assert.Equal(l.CentreMin.Y + l.Height * 0.25f, l.DividerMin.Y);
        Assert.Equal(l.CentreMax.Y - l.Height * 0.25f, l.DividerMax.Y);
        Assert.True(l.DividerMax.Y > l.DividerMin.Y);
    }

    // ---- HasLeft (home-only ✖) ----------------------------------------------------------

    [Fact]
    public void left_segment_is_home_only()
    {
        Assert.True(StatusBarCapsule.HasLeft(hasApp: false));
        Assert.False(StatusBarCapsule.HasLeft(hasApp: true));
    }

    // ---- Hit testing --------------------------------------------------------------------

    [Fact]
    public void points_inside_each_segment_hit_that_segment()
    {
        var l = Sample();
        Assert.Equal(StatusBarCapsule.Segment.Left,
            StatusBarCapsule.HitSegment(l, new Vector2(185f, 112f))); // left square centre
        Assert.Equal(StatusBarCapsule.Segment.Right,
            StatusBarCapsule.HitSegment(l, new Vector2(230f, 112f))); // right rect centre
    }

    [Fact]
    public void shared_edge_point_belongs_to_the_right_segment_only()
    {
        var l = Sample();
        var onDivider = new Vector2(l.DividerX, 112f);
        Assert.Equal(StatusBarCapsule.Segment.Right, StatusBarCapsule.HitSegment(l, onDivider));
    }

    [Fact]
    public void points_outside_the_capsule_hit_nothing()
    {
        var l = Sample();
        Assert.Equal(StatusBarCapsule.Segment.None, StatusBarCapsule.HitSegment(l, new Vector2(160f, 112f)));
        Assert.Equal(StatusBarCapsule.Segment.None, StatusBarCapsule.HitSegment(l, new Vector2(300f, 112f)));
        Assert.Equal(StatusBarCapsule.Segment.None, StatusBarCapsule.HitSegment(l, new Vector2(185f, 60f)));
        Assert.Equal(StatusBarCapsule.Segment.None, StatusBarCapsule.HitSegment(l, new Vector2(185f, 200f)));
    }

    [Fact]
    public void hit_zones_are_a_disjoint_cover_of_the_capsule_interior()
    {
        // Sweep horizontally through the middle: every x inside the capsule hits exactly one
        // segment, switching exactly once at the divider.
        var l = Sample();
        var midY = (l.CentreMin.Y + l.CentreMax.Y) * 0.5f;
        var switches = 0;
        var prev = StatusBarCapsule.HitSegment(l, new Vector2(l.CapsuleMin.X + 0.01f, midY));
        for (var x = l.CapsuleMin.X + 0.01f; x <= l.CapsuleMax.X; x += 0.5f)
        {
            var s = StatusBarCapsule.HitSegment(l, new Vector2(x, midY));
            Assert.NotEqual(StatusBarCapsule.Segment.None, s);
            if (s != prev) switches++;
            prev = s;
        }
        Assert.Equal(1, switches);
        Assert.Equal(StatusBarCapsule.Segment.Right, prev);
    }

    // ---- Glyph origin / ink centring ----------------------------------------------------

    [Fact]
    public void glyph_origin_centres_the_ink_on_each_segment_individually()
    {
        var l = Sample();
        // A realistic ink box: the U+2716 atlas box (Noto Emoji UPM 2048, yMin -275, yMax 1675)
        // scaled to a 20px draw size, as TryGlyphInk would hand over.
        var ratio = PillInk.GlyphBox.Ratio(18f, 20f);
        var ink = new PillInk.GlyphBox(10f, -275f / 2048f * 18f, 166f, 1675f / 2048f * 18f).Scaled(ratio);

        var leftOrigin = StatusBarCapsule.GlyphOrigin(l, StatusBarCapsule.Segment.Left, ink, fallback: default);
        Assert.True(PillInk.IsCentred(l.LeftMin, l.LeftMax, ink, leftOrigin));

        var rightOrigin = StatusBarCapsule.GlyphOrigin(l, StatusBarCapsule.Segment.Right, ink, fallback: default);
        Assert.True(PillInk.IsCentred(l.RightMin, l.RightMax, ink, rightOrigin));

        // The two origins must DIFFER: each glyph centres on its own segment, not the capsule.
        Assert.NotEqual(leftOrigin, rightOrigin);
    }

    [Fact]
    public void degenerate_ink_falls_back_per_segment()
    {
        var l = Sample();
        var fallback = new Vector2(1f, 2f);
        var bad = new PillInk.GlyphBox(0f, 0f, 0f, 0f);
        Assert.Equal(fallback, StatusBarCapsule.GlyphOrigin(l, StatusBarCapsule.Segment.Left, bad, fallback));
        Assert.Equal(fallback, StatusBarCapsule.GlyphOrigin(l, StatusBarCapsule.Segment.Right, bad, fallback));
        Assert.Equal(fallback, StatusBarCapsule.GlyphOrigin(l, StatusBarCapsule.Segment.None, bad, fallback));
    }

    // ---- Scale invariance ---------------------------------------------------------------

    [Fact]
    public void layout_scales_linearly_with_the_bar_scale()
    {
        // The draw site scales pill metrics by `scale`; a layout built at 1.3x from a centre
        // rect that grew accordingly must be the 1.0x layout scaled about that rect's origin.
        var small = new StatusBarCapsule.Layout(new Vector2(200f, 100f), new Vector2(260f, 125f));
        var big = new StatusBarCapsule.Layout(new Vector2(200f, 100f), new Vector2(265f, 132.5f));
        Assert.Equal(small.Height * 1.3f, big.Height, 3f);
        Assert.Equal(small.LeftMin.X - (big.Height - small.Height), big.LeftMin.X, 3f);
        // Divider inset stays a quarter-height on both ends after scaling.
        Assert.Equal(big.CentreMin.Y + big.Height * 0.25f, big.DividerMin.Y, 3f);
    }
}
