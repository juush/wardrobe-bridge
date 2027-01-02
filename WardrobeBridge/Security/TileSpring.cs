using System.Numerics;

namespace WardrobeBridge.Security;

/// <summary>
/// Pure spring follower for the home screen's draggable tiles: the tile's DRAWN position trails
/// its logical (snapped) cell position with a slightly underdamped spring, so every cell change
/// during a drag reads as the tile gliding through water — a quick glide with one small
/// overshoot and settle — instead of a teleport.
///
/// The effect is purely visual, exactly like <see cref="IconHover"/>'s lift: the tile's
/// hit/click rect, hover detection and drop target all stay on the LOGICAL cell position; only
/// the drawn tile/icon/label ride the spring.
///
/// Tuning: a semilogarithmic feel — stiff enough that the tile keeps up with a fast drag
/// (never lags behind the cursor), underdamped enough (zeta ≈ 0.75) that the settle wobbles
/// once. A rate limit keeps a long-distance snap (drag across the whole grid, or a jump after
/// a resize) from stretching the tile into a rubber band: the follower chases at most
/// <see cref="MaxChaseSpeed"/> px/s.
///
/// Reduced motion (<see cref="ReducedMotionPolicy.Enabled"/>): the position SNAPS to the target
/// on the same frame — no glide, no wobble, same convention as every other eased element.
///
/// This file is PURE (no ImGui, no Dalamud, no colours) so the spring math is unit-testable.
/// </summary>
public static class TileSpring
{
    /// <summary>Spring stiffness (rad/s)^2 — the undamped natural frequency squared. Higher =
    /// snappier. ~38 gives a settle time around 250 ms, in the same feel family as the tablet's
    /// 200 ms zoom.</summary>
    public const float Stiffness = 38f;

    /// <summary>Damping ratio: 1 = critically damped (no overshoot), smaller = bouncier. 0.78
    /// gives exactly one small overshoot — the "through water" jiggle — without a lingering
    /// bounce.</summary>
    public const float Damping = 0.78f;

    /// <summary>Maximum chase speed (px/s at scale 1): beyond this the follower saturates, so
    /// distant snaps glide at constant speed rather than accelerating wildly.</summary>
    public const float MaxChaseSpeed = 2400f;

    /// <summary>
    /// One frame of the spring on one axis. <paramref name="pos"/> is the drawn position,
    /// <paramref name="vel"/> the carried velocity (call sites persist both per tile), and
    /// <paramref name="target"/> the logical snapped position. Semi-implicit Euler with
    /// sub-stepping (max 8 ms per step) so a long frame still integrates stably.
    ///
    /// Reduced motion: returns the target with zero velocity — the tile is exactly where it
    /// logically belongs, this frame, every frame. A non-positive <paramref name="dt"/> is a
    /// stalled clock: hold position and velocity (integrating zero time must change nothing).
    /// </summary>
    public static (float Pos, float Vel) Step(float pos, float vel, float target, float dt, bool reducedMotion)
    {
        if (reducedMotion)
            return (target, 0f);
        if (dt <= 0f)
            return (pos, vel);
        dt = MathF.Min(dt, 0.1f); // clamp absurd frames (alt-tab, breakpoint) before substepping

        var omega2 = Stiffness;
        var twoZetaOmega = 2f * Damping * MathF.Sqrt(Stiffness);
        var maxSpeed = MaxChaseSpeed;

        var remaining = dt;
        while (remaining > 0f)
        {
            var h = MathF.Min(remaining, 8f / 1000f);
            remaining -= h;
            // Spring acceleration toward the target + damping, then integrate velocity first
            // (semi-implicit Euler — stable for stiff springs), then position.
            var accel = omega2 * (target - pos) - twoZetaOmega * vel;
            vel += accel * h;
            vel = Math.Clamp(vel, -maxSpeed, maxSpeed);
            pos += vel * h;
        }
        return (pos, vel);
    }

    /// <summary>
    /// Vector convenience over <see cref="Step(float, float, float, float, bool)"/>: both axes
    /// share one reduced-motion decision but integrate independently.
    /// </summary>
    public static (Vector2 Pos, Vector2 Vel) Step(Vector2 pos, Vector2 vel, Vector2 target, float dt, bool reducedMotion)
    {
        if (reducedMotion || dt <= 0f)
            return (target, Vector2.Zero);
        var (px, vx) = Step(pos.X, vel.X, target.X, dt, reducedMotion: false);
        var (py, vy) = Step(pos.Y, vel.Y, target.Y, dt, reducedMotion: false);
        return (new Vector2(px, py), new Vector2(vx, vy));
    }

    /// <summary>True when the follower has effectively settled (within 0.5 px on both axes and
    /// near-zero velocity) — the draw site can then adopt the exact logical position and stop
    /// carrying float state, keeping the resting grid pixel-perfect.</summary>
    public static bool Settled(Vector2 pos, Vector2 vel, Vector2 target)
        => MathF.Abs(pos.X - target.X) < 0.5f && MathF.Abs(pos.Y - target.Y) < 0.5f
           && MathF.Abs(vel.X) < 4f && MathF.Abs(vel.Y) < 4f;

    /// <summary>Peak lean: how far the tile may stretch along its travel, as a fraction of the
    /// resting size (0.22 = up to 22% longer and correspondingly thinner — a cartoon water
    /// drag, not a liquid metal blob). Small by design; the effect reads, it never distorts
    /// legibility.</summary>
    public const float MaxStretch = 0.22f;

    /// <summary>Travelling speed (px/s at scale 1) that reaches full stretch. Below it the
    /// stretch scales linearly, above it it clamps.</summary>
    public const float StretchSpeed = 900f;

    /// <summary>
    /// The tile's squashing transform for its current velocity: how much to STRETCH along the
    /// travel direction and the direction unit vector. Volume-preserving (stretch s ⇒ compress
    /// 1/s in the perpendicular axis), so the tile reads as elastic rather than inflated.
    ///
    /// Returns (stretch ≥ 1, dirX, dirY); dir is the zero vector when at rest (stretch 1),
    /// meaning "draw undeformed".
    /// </summary>
    public static (float Stretch, Vector2 Dir) Squash(Vector2 vel, float scale)
    {
        var speed = vel.Length() / MathF.Max(scale, 0.0001f);
        if (speed < 1f)
            return (1f, Vector2.Zero);
        var t = MathF.Min(speed / StretchSpeed, 1f);
        var stretch = 1f + MaxStretch * t;
        return (stretch, vel / (vel.Length()));
    }

    /// <summary>
    /// Applies the squash transform to an offset from the tile's centre: a point at rest
    /// offset <paramref name="rest"/> (from centre) is drawn stretched along
    /// <paramref name="dir"/> by <paramref name="stretch"/> and compressed by 1/stretch
    /// across it. Returns the DEFORMED offset (still relative to centre).
    /// </summary>
    public static Vector2 Deform(Vector2 rest, Vector2 dir, float stretch)
    {
        if (stretch <= 1f || dir == Vector2.Zero)
            return rest;
        var along = Vector2.Dot(rest, dir);
        var across = rest - along * dir;
        return across / stretch + dir * (along * stretch);
    }
}
