namespace WardrobeBridge.Tests;

using WardrobeBridge.Security;
using Xunit;

/// <summary>Pure occlusion rule for the tablet drag hit-test (Security/DragOcclusion.cs):
/// a click inside a floating window's rect must never start the tablet bezel drag.
/// Edges are inclusive (a window's 1 px border owns the click, matching
/// NotifyPanelHit.InRect); zero-area rects occlude nothing.</summary>
public class DragOcclusionTests
{
    private static readonly System.Numerics.Vector2 A = new(100, 200);
    private static readonly System.Numerics.Vector2 B = new(300, 400);

    [Fact]
    public void Point_inside_a_single_rect_is_blocked()
    {
        Assert.True(DragOcclusion.Blocked(new(200, 300), new List<(System.Numerics.Vector2, System.Numerics.Vector2)> { (A, B) }));
    }

    [Fact]
    public void Point_on_the_inclusive_edge_is_blocked()
    {
        // Corners and every border own the click, so an edge press on a window cannot leak
        // into the tablet's bezel strips.
        Assert.True(DragOcclusion.Blocked(A, A, B));
        Assert.True(DragOcclusion.Blocked(B, A, B));
        Assert.True(DragOcclusion.Blocked(new(100, 300), A, B));
        Assert.True(DragOcclusion.Blocked(new(300, 300), A, B));
        Assert.True(DragOcclusion.Blocked(new(200, 200), A, B));
        Assert.True(DragOcclusion.Blocked(new(200, 400), A, B));
    }

    [Fact]
    public void Point_outside_all_rects_is_allowed()
    {
        Assert.False(DragOcclusion.Blocked(new(99, 300), new List<(System.Numerics.Vector2, System.Numerics.Vector2)> { (A, B) }));
        Assert.False(DragOcclusion.Blocked(new(301, 300), new List<(System.Numerics.Vector2, System.Numerics.Vector2)> { (A, B) }));
        Assert.False(DragOcclusion.Blocked(new(200, 199), new List<(System.Numerics.Vector2, System.Numerics.Vector2)> { (A, B) }));
        Assert.False(DragOcclusion.Blocked(new(200, 401), new List<(System.Numerics.Vector2, System.Numerics.Vector2)> { (A, B) }));
    }

    [Fact]
    public void Empty_or_null_occluder_list_never_blocks()
    {
        Assert.False(DragOcclusion.Blocked(new(200, 300), new List<(System.Numerics.Vector2, System.Numerics.Vector2)>()));
        Assert.False(DragOcclusion.Blocked(new(200, 300), (System.Collections.Generic.IReadOnlyList<(System.Numerics.Vector2, System.Numerics.Vector2)>)null!));
    }

    [Fact]
    public void Point_in_the_gap_between_stacked_rects_is_allowed()
    {
        var rects = new List<(System.Numerics.Vector2, System.Numerics.Vector2)>
        {
            (new System.Numerics.Vector2(0, 0), new System.Numerics.Vector2(100, 100)),
            (new System.Numerics.Vector2(200, 0), new System.Numerics.Vector2(300, 100)),
        };
        Assert.False(DragOcclusion.Blocked(new(150, 50), rects));
        Assert.True(DragOcclusion.Blocked(new(50, 50), rects));
        Assert.True(DragOcclusion.Blocked(new(250, 50), rects));
    }

    [Fact]
    public void Overlapping_rects_block_like_the_union()
    {
        var rects = new List<(System.Numerics.Vector2, System.Numerics.Vector2)>
        {
            (A, B),
            (new System.Numerics.Vector2(250, 350), new System.Numerics.Vector2(500, 600)),
        };
        Assert.True(DragOcclusion.Blocked(new(260, 360), rects));
        Assert.True(DragOcclusion.Blocked(new(200, 300), rects));
        Assert.False(DragOcclusion.Blocked(new(50, 50), rects));
    }

    [Fact]
    public void Degenerate_zero_area_rect_does_not_block()
    {
        Assert.False(DragOcclusion.Blocked(new(100, 200), A, A));
        Assert.False(DragOcclusion.Blocked(new(100, 200), new(300, 400), A));
    }
}
