using System.Numerics;
using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// Geometry tests for the reusable segmented control (Security/SegmentedControl.cs): equal
/// contiguous segments, exhaustive-disjoint hit mapping, dividers on the joints inset by a
/// quarter height, and a highlight inset that clears the capsule's rounded outer ends.
/// </summary>
public class SegmentedControlTests
{
    private static SegmentedControl.Layout Two() => new(new Vector2(100f, 50f), new Vector2(300f, 80f), 2);

    private static SegmentedControl.Layout Three() => new(new Vector2(0f, 0f), new Vector2(300f, 30f), 3);

    [Fact]
    public void segments_are_equal_shares_spanning_the_capsule()
    {
        var l = Two();
        var (a0, a1) = l.Segment(0);
        var (b0, b1) = l.Segment(1);
        Assert.Equal(100f, a0.X);
        Assert.Equal(200f, a1.X);  // first segment ends at the midpoint
        Assert.Equal(200f, b0.X);  // second starts flush
        Assert.Equal(300f, b1.X);
        Assert.Equal(l.Height, a1.Y - a0.Y);
    }

    [Fact]
    public void hit_maps_every_pixel_to_exactly_one_segment()
    {
        var l = Two();
        Assert.Equal(0, l.Hit(new Vector2(150f, 65f)));
        Assert.Equal(1, l.Hit(new Vector2(250f, 65f)));
        // Joint belongs to the right segment (floor at the boundary).
        Assert.Equal(1, l.Hit(new Vector2(200f, 65f)));
        // Edges inclusive; outside exclusive.
        Assert.Equal(0, l.Hit(new Vector2(100f, 65f)));
        Assert.Equal(1, l.Hit(new Vector2(300f, 65f)));
        Assert.Equal(-1, l.Hit(new Vector2(99f, 65f)));
        Assert.Equal(-1, l.Hit(new Vector2(301f, 65f)));
        Assert.Equal(-1, l.Hit(new Vector2(150f, 49f)));
        Assert.Equal(-1, l.Hit(new Vector2(150f, 81f)));
    }

    [Fact]
    public void three_segments_hit_and_sweep_cleanly()
    {
        var l = Three();
        Assert.Equal(0, l.Hit(new Vector2(50f, 15f)));
        Assert.Equal(1, l.Hit(new Vector2(150f, 15f)));
        Assert.Equal(2, l.Hit(new Vector2(250f, 15f)));
        // Horizontal sweep: no None inside, monotonic switch points at the joints.
        var prev = -1;
        for (var x = 0f; x <= 300f; x += 0.5f)
        {
            var s = l.Hit(new Vector2(x, 15f));
            Assert.True(s >= 0);
            Assert.True(s >= prev);
            prev = s;
        }
    }

    [Fact]
    public void dividers_sit_on_the_joints_inset_by_quarter_height()
    {
        var l = Three();
        var (d0min, d0max) = l.Divider(0);
        Assert.Equal(100f, d0min.X);
        Assert.Equal(1f, d0max.X - d0min.X);
        Assert.Equal(30f * SegmentedControl.DividerInset, d0min.Y - l.Min.Y, 3f);
        Assert.Equal(30f * SegmentedControl.DividerInset, l.Max.Y - d0max.Y, 3f);
        var (d1min, _) = l.Divider(1);
        Assert.Equal(200f, d1min.X);
        // Two segments have exactly one joint: an out-of-range joint index CLAMPS to the last
        // valid joint (safe contract — the draw site loops over Count-1 anyway).
        var l2 = Two();
        var (dmin, _) = l2.Divider(1); // would-be joint 1 clamps to joint 0
        Assert.Equal(l2.Min.X + l2.SegmentWidth, dmin.X);
    }

    [Fact]
    public void highlight_insets_clear_the_rounded_outer_ends()
    {
        var l = Two();
        var (h0min, h0max) = l.Highlight(0);
        // Segment 0 is the outer-left: highlight inset horizontally on the left, divider-width on the right.
        Assert.Equal(l.Min.Y + l.Height * SegmentedControl.HighlightInset, h0min.Y, 3f);
        Assert.Equal(l.Segment(0).Item1.X + l.Height * SegmentedControl.HighlightInset, h0min.X, 3f);
        Assert.Equal(200f + SegmentedControl.DividerWidth, h0max.X, 3f);
        var (h1min, h1max) = l.Highlight(1);
        // Outer-right mirrored.
        Assert.Equal(l.Segment(1).Item2.X - l.Height * SegmentedControl.HighlightInset, h1max.X, 3f);
        // Middle segment of three: divider-width insets both sides, no outer inset.
        var l3 = Three();
        var (hm0, hm1) = l3.Highlight(1);
        Assert.Equal(100f + SegmentedControl.DividerWidth, hm0.X, 3f);
        Assert.Equal(200f - SegmentedControl.DividerWidth, hm1.X, 3f);
    }
}
