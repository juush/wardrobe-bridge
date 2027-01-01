using System.Numerics;
using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// The tablet open/close zoom: ease-out cubic between the small device rect and the full tablet
/// rect, endpoint-exact so the settled window keeps its exact size, monotone so the frame only
/// ever moves one way, a content fade that never precedes the shape, and the reduced-motion snap.
/// Pure numbers so a regression (overshoot, reversed shrink, fade before the frame is big enough)
/// fails here instead of in game.
/// </summary>
public class ZoomTransitionTests
{
    // Design-scale rects: the full tablet is 760×520 × 1.3, the mini phone 72×124 × 1.3.
    private static readonly (Vector2 Min, Vector2 Max) Small = (new Vector2(200f, 300f), new Vector2(200f + 93.6f, 300f + 161.2f));
    private static readonly (Vector2 Min, Vector2 Max) Full = (new Vector2(100f, 80f), new Vector2(100f + 988f, 80f + 676f));

    [Fact]
    public void Ease_starts_at_zero_and_ends_at_one()
    {
        Assert.Equal(0f, ZoomTransition.Ease(0f));
        Assert.Equal(1f, ZoomTransition.Ease(1f));
    }

    [Fact]
    public void Ease_is_monotone_and_clamped()
    {
        var prev = -1f;
        for (var i = 0; i <= 100; i++)
        {
            var v = ZoomTransition.Ease(i / 100f);
            Assert.True(v >= prev, $"ease={v} < previous {prev} at i={i}");
            Assert.InRange(v, 0f, 1f);
            prev = v;
        }
        Assert.Equal(0f, ZoomTransition.Ease(-5f));
        Assert.Equal(1f, ZoomTransition.Ease(5f));
    }

    [Fact]
    public void Ease_is_ease_out_cubic_fast_then_settling()
    {
        // At the halfway point an ease-out cubic is already well past halfway (1 - 0.125).
        Assert.Equal(0.875f, ZoomTransition.Ease(0.5f), 3);
        Assert.True(ZoomTransition.Ease(0.1f) > 0.1f);
    }

    [Fact]
    public void LerpRect_at_one_is_the_full_rect_exactly()
    {
        var (min, max) = ZoomTransition.LerpRect(Small, Full, 1f);
        Assert.Equal(Full.Min, min);
        Assert.Equal(Full.Max, max);
        Assert.Equal(Full.Min.X, min.X, 0);
        Assert.Equal(Full.Max.Y, max.Y, 0);
    }

    [Fact]
    public void LerpRect_at_zero_is_the_small_rect_exactly()
    {
        var (min, max) = ZoomTransition.LerpRect(Small, Full, 0f);
        Assert.Equal(Small.Min, min);
        Assert.Equal(Small.Max, max);
    }

    [Fact]
    public void Growing_at_start_is_the_small_rect_and_hidden_content()
    {
        var r = ZoomTransition.Evaluate(Small, Full, growing: true, elapsedMs: 0f, ZoomTransition.DurationMs, reducedMotion: false);
        Assert.Equal(Small.Min, r.Min);
        Assert.Equal(Small.Max, r.Max);
        Assert.Equal(0f, r.ContentAlpha);
        Assert.False(r.Done);
    }

    [Fact]
    public void Growing_at_the_end_is_the_full_rect_and_done()
    {
        var r = ZoomTransition.Evaluate(Small, Full, growing: true, elapsedMs: ZoomTransition.DurationMs, ZoomTransition.DurationMs, reducedMotion: false);
        Assert.Equal(Full.Min, r.Min);
        Assert.Equal(Full.Max, r.Max);
        Assert.Equal(1f, r.ContentAlpha);
        Assert.True(r.Done);
    }

    [Fact]
    public void Growing_is_monotone_and_only_reads_the_full_rect_at_the_end()
    {
        var prevW = 0f;
        var prevArea = -1f;
        for (var ms = 0f; ms <= ZoomTransition.DurationMs; ms += 5f)
        {
            var r = ZoomTransition.Evaluate(Small, Full, growing: true, ms, ZoomTransition.DurationMs, reducedMotion: false);
            var area = r.Size.X * r.Size.Y;
            Assert.True(r.Size.X >= prevW, $"width shrank at {ms}ms");
            Assert.True(area >= prevArea, $"area shrank at {ms}ms");
            Assert.True(r.Min.X >= Full.Min.X - 0.001f && r.Max.X <= Full.Max.X + 0.001f, $"x overshot at {ms}ms");
            Assert.True(r.Min.Y >= Full.Min.Y - 0.001f && r.Max.Y <= Full.Max.Y + 0.001f, $"y overshot at {ms}ms");
            prevW = r.Size.X;
            prevArea = area;
        }
    }

    [Fact]
    public void Shrinking_starts_at_the_full_rect_and_ends_at_the_small_rect()
    {
        var start = ZoomTransition.Evaluate(Small, Full, growing: false, elapsedMs: 0f, ZoomTransition.DurationMs, reducedMotion: false);
        Assert.Equal(Full.Min, start.Min);
        Assert.Equal(Full.Max, start.Max);
        // The content is what is leaving: fully visible at the start of the shrink.
        Assert.Equal(1f, start.ContentAlpha);
        Assert.False(start.Done);

        var end = ZoomTransition.Evaluate(Small, Full, growing: false, elapsedMs: ZoomTransition.DurationMs, ZoomTransition.DurationMs, reducedMotion: false);
        Assert.Equal(Small.Min, end.Min);
        Assert.Equal(Small.Max, end.Max);
        Assert.Equal(0f, end.ContentAlpha);
        Assert.True(end.Done);
    }

    [Fact]
    public void Shrinking_is_monotone_toward_the_small_rect()
    {
        var prevArea = float.MaxValue;
        for (var ms = 0f; ms <= ZoomTransition.DurationMs; ms += 5f)
        {
            var r = ZoomTransition.Evaluate(Small, Full, growing: false, ms, ZoomTransition.DurationMs, reducedMotion: false);
            var area = r.Size.X * r.Size.Y;
            Assert.True(area <= prevArea + 0.001f, $"area grew at {ms}ms while shrinking");
            var smallSize = Small.Max - Small.Min;
            Assert.True(r.Size.X >= smallSize.X - 0.001f && r.Size.Y >= smallSize.Y - 0.001f, $"undershot the small rect at {ms}ms");
            prevArea = area;
        }
    }

    [Fact]
    public void Content_alpha_stays_hidden_while_the_frame_is_still_small()
    {
        // The first 35% of the move is the shape alone: content must still be invisible there.
        Assert.Equal(0f, ZoomTransition.ContentAlpha(0f));
        Assert.Equal(0f, ZoomTransition.ContentAlpha(ZoomTransition.FadeStart));
        Assert.Equal(0f, ZoomTransition.ContentAlpha(0.2f));
        // By the full-rect end the content is fully on.
        Assert.Equal(1f, ZoomTransition.ContentAlpha(1f));
    }

    [Fact]
    public void Content_alpha_is_monotone_between_its_bounds()
    {
        var prev = -1f;
        for (var i = 0; i <= 100; i++)
        {
            var a = ZoomTransition.ContentAlpha(i / 100f);
            Assert.True(a >= prev, $"alpha dropped at {i}%");
            Assert.InRange(a, 0f, 1f);
            prev = a;
        }
    }

    [Fact]
    public void Midpoint_grow_has_moved_most_of_the_way_but_content_is_only_half_faded()
    {
        var r = ZoomTransition.Evaluate(Small, Full, growing: true, ZoomTransition.DurationMs * 0.5f, ZoomTransition.DurationMs, reducedMotion: false);
        // ease(0.5) = 0.875 -> the rect is 87.5% of the way to full.
        Assert.Equal(Small.Min.X + (Full.Min.X - Small.Min.X) * 0.875f, r.Min.X, 3);
        Assert.InRange(r.ContentAlpha, 0.5f, 1f);
        Assert.False(r.Done);
    }

    [Fact]
    public void Reduced_motion_snaps_straight_to_the_destination_on_the_first_frame()
    {
        var grow = ZoomTransition.Evaluate(Small, Full, growing: true, elapsedMs: 0f, ZoomTransition.DurationMs, reducedMotion: true);
        Assert.Equal(Full.Min, grow.Min);
        Assert.Equal(Full.Max, grow.Max);
        Assert.Equal(1f, grow.ContentAlpha);
        Assert.True(grow.Done);

        var shrink = ZoomTransition.Evaluate(Small, Full, growing: false, elapsedMs: 0f, ZoomTransition.DurationMs, reducedMotion: true);
        Assert.Equal(Small.Min, shrink.Min);
        Assert.Equal(Small.Max, shrink.Max);
        Assert.Equal(1f, shrink.ContentAlpha);
        Assert.True(shrink.Done);
    }

    [Fact]
    public void Zero_duration_is_a_snap_like_reduced_motion()
    {
        var r = ZoomTransition.Evaluate(Small, Full, growing: true, elapsedMs: 0f, durationMs: 0f, reducedMotion: false);
        Assert.Equal(Full.Min, r.Min);
        Assert.Equal(Full.Max, r.Max);
        Assert.True(r.Done);
    }

    [Fact]
    public void An_overrun_clamps_to_the_destination_exactly()
    {
        var grow = ZoomTransition.Evaluate(Small, Full, growing: true, elapsedMs: ZoomTransition.DurationMs * 10f, ZoomTransition.DurationMs, reducedMotion: false);
        Assert.Equal(Full.Min, grow.Min);
        Assert.Equal(Full.Max, grow.Max);
        Assert.Equal(1f, grow.ContentAlpha);
        Assert.True(grow.Done);

        var shrink = ZoomTransition.Evaluate(Small, Full, growing: false, elapsedMs: ZoomTransition.DurationMs * 10f, ZoomTransition.DurationMs, reducedMotion: false);
        Assert.Equal(Small.Min, shrink.Min);
        Assert.Equal(Small.Max, shrink.Max);
        Assert.Equal(0f, shrink.ContentAlpha);
        Assert.True(shrink.Done);
    }

    [Fact]
    public void Size_is_max_minus_min()
    {
        var r = new ZoomTransition.Result(new Vector2(10f, 20f), new Vector2(50f, 80f), 1f, true);
        Assert.Equal(new Vector2(40f, 60f), r.Size);
    }
}
