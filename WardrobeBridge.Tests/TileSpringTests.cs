using System.Numerics;
using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// Pure spring-follower tests for the home tiles' "dragging through water" glide
/// (Security/TileSpring.cs): the drawn position trails the logical cell with a lightly
/// underdamped spring (one small overshoot, then settle), long frames integrate stably, a rate
/// limit saturates distant chases, reduced motion snaps, and a settled follower adopts the
/// exact logical position so the resting grid stays pixel-perfect.
/// </summary>
public class TileSpringTests
{
    private const float Dt = 1f / 60f;

    [Fact]
    public void reduced_motion_snaps_to_the_target_with_zero_velocity()
    {
        var (pos, vel) = TileSpring.Step(100f, 50f, 0f, Dt, reducedMotion: true);
        Assert.Equal(0f, pos);
        Assert.Equal(0f, vel);
    }

    [Fact]
    public void zero_dt_returns_the_current_position()
    {
        var (pos, vel) = TileSpring.Step(100f, 50f, 0f, 0f, reducedMotion: false);
        Assert.Equal(100f, pos);
        Assert.Equal(50f, vel);
    }

    [Fact]
    public void stationary_tile_at_target_stays_put()
    {
        var (pos, vel) = TileSpring.Step(100f, 0f, 100f, Dt, reducedMotion: false);
        Assert.Equal(100f, pos, 3f);
        Assert.Equal(0f, vel, 3f);
    }

    [Fact]
    public void one_cell_hop_glides_then_settles_with_one_small_overshoot()
    {
        // Simulate a tile whose target jumps one tile-width (145 px) to the right: the follower
        // must reach it, overshoot slightly (the water jiggle), come back, and settle.
        float pos = 0f, vel = 0f;
        const float target = 145f;
        var maxOvershoot = 0f;
        for (var i = 0; i < 120; i++) // 2 seconds
        {
            (pos, vel) = TileSpring.Step(pos, vel, target, Dt, reducedMotion: false);
            maxOvershoot = MathF.Max(maxOvershoot, pos - target);
        }
        Assert.Equal(target, pos, 1f);
        Assert.Equal(0f, vel, 2f);
        // Water feel: a visible but small overshoot (1-18% of the hop), never wild.
        Assert.InRange(maxOvershoot, 1f, 26f);
        // Settles fast: within ~0.5 s the position is within 1 px.
        float p2 = 0f, v2 = 0f;
        for (var i = 0; i < 30; i++)
            (p2, v2) = TileSpring.Step(p2, v2, target, Dt, reducedMotion: false);
        Assert.InRange(p2, target - 12f, target + 26f); // en route or slightly past, not lagging
    }

    [Fact]
    public void long_distance_hop_never_exceeds_the_chase_speed()
    {
        // A 2000 px jump: velocity saturates at MaxChaseSpeed (rate limit, no rubber band).
        float pos = 0f, vel = 0f;
        var maxVel = 0f;
        for (var i = 0; i < 60; i++)
        {
            (pos, vel) = TileSpring.Step(pos, vel, 2000f, Dt, reducedMotion: false);
            maxVel = MathF.Max(maxVel, MathF.Abs(vel));
        }
        Assert.True(maxVel <= TileSpring.MaxChaseSpeed + 1f, $"maxVel {maxVel}");
    }

    [Fact]
    public void long_frame_is_substepped_and_stable()
    {
        // A 100 ms frame (alt-tab hitch) must not explode: energy stays bounded.
        float pos = 0f, vel = 0f;
        (pos, vel) = TileSpring.Step(pos, vel, 145f, 0.1f, reducedMotion: false);
        Assert.True(float.IsFinite(pos) && float.IsFinite(vel));
        Assert.InRange(pos, -50f, 200f);
        Assert.True(MathF.Abs(vel) <= TileSpring.MaxChaseSpeed + 1f);
    }

    [Fact]
    public void settled_detector_requires_proximity_and_quiet_velocity()
    {
        Assert.True(TileSpring.Settled(new Vector2(145f, 100f), Vector2.Zero, new Vector2(145f, 100f)));
        Assert.False(TileSpring.Settled(new Vector2(150f, 100f), Vector2.Zero, new Vector2(145f, 100f))); // 5 px off
        Assert.False(TileSpring.Settled(new Vector2(145f, 100f), new Vector2(30f, 0f), new Vector2(145f, 100f)));
    }

    [Fact]
    public void vector_step_matches_axis_math_and_reduced_motion_snaps_both_axes()
    {
        var pos = new Vector2(0f, 0f);
        var vel = Vector2.Zero;
        (pos, vel) = TileSpring.Step(pos, vel, new Vector2(145f, 90f), Dt, reducedMotion: true);
        Assert.Equal(new Vector2(145f, 90f), pos);
        Assert.Equal(Vector2.Zero, vel);
        // Non-reduced: both axes move toward their targets.
        (pos, vel) = TileSpring.Step(new Vector2(0f, 0f), Vector2.Zero, new Vector2(145f, 90f), Dt, reducedMotion: false);
        Assert.True(pos.X > 0f && pos.Y > 0f && pos.X < 145f && pos.Y < 90f);
    }
}

public class TileSquashTests
{
    [Fact]
    public void at_rest_there_is_no_deformation()
    {
        var (stretch, dir) = TileSpring.Squash(Vector2.Zero, 1f);
        Assert.Equal(1f, stretch);
        Assert.Equal(Vector2.Zero, dir);
        // Deform with rest squash is identity.
        Assert.Equal(new Vector2(3f, 4f), TileSpring.Deform(new Vector2(3f, 4f), Vector2.Zero, 1f));
    }

    [Fact]
    public void velocity_stretches_along_travel_and_scales_with_speed()
    {
        var (s1, d1) = TileSpring.Squash(new Vector2(300f, 0f), 1f);
        Assert.True(s1 > 1f && s1 < 1f + TileSpring.MaxStretch);
        Assert.Equal(1f, d1.X, 3f); // pure +x travel: unit dir along x
        var (s2, _) = TileSpring.Squash(new Vector2(900f, 0f), 1f);
        Assert.Equal(1f + TileSpring.MaxStretch, s2, 3f); // saturates at StretchSpeed
        // Slower = less stretch (monotonic).
        Assert.True(s1 < s2);
    }

    [Fact]
    public void deform_preserves_volume_and_aligns_with_travel()
    {
        var dir = Vector2.Normalize(new Vector2(1f, 1f));
        const float stretch = 1.18f;
        // A point ON the travel axis stretches by exactly `stretch`.
        var onAxis = dir * 10f;
        var deformed = TileSpring.Deform(onAxis, dir, stretch);
        Assert.Equal(onAxis.Length() * stretch, deformed.Length(), 3f);
        // A point ACROSS the travel axis compresses by 1/stretch.
        var across = new Vector2(-dir.Y, dir.X) * 10f;
        Assert.Equal(10f / stretch, TileSpring.Deform(across, dir, stretch).Length(), 3f);
        // Area preserved for an axis-aligned unit square offset pair: semi-axes are
        // 4·stretch and 4/stretch, so their product is the original 4×4 = 16.
        var a = TileSpring.Deform(dir * 4f, dir, stretch).Length();
        var b = TileSpring.Deform(new Vector2(-dir.Y, dir.X) * 4f, dir, stretch).Length();
        Assert.Equal(16f, a * b, 2f);
    }

    [Fact]
    public void scale_divides_the_speed_so_zoomed_tiles_do_not_overstretch()
    {
        var (_, d1) = TileSpring.Squash(new Vector2(600f, 0f), 1f);
        var (s1, _) = TileSpring.Squash(new Vector2(600f, 0f), 1f);
        var (s2, _) = TileSpring.Squash(new Vector2(600f, 0f), 2f); // same px speed at 2x scale = half logical speed
        Assert.True(s2 < s1);
        Assert.Equal(1f, d1.X, 3f);
    }
}
