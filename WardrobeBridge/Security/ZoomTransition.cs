using System.Numerics;

namespace WardrobeBridge.Security;

/// <summary>
/// Rect, content alpha and completion for the tablet's open/close zoom: the window eases between
/// the small device's rect and the full tablet rect (opening grows small → full, minimising and
/// closing shrink full → small). Pure value math (no ImGui, no Dalamud) so the easing, the exact
/// endpoints and the reduced-motion shortcut are unit-testable without the game.
///
/// The caller owns the clock: it passes the elapsed milliseconds since the transition started,
/// the duration, the direction and the reduced-motion preference; it gets back the rect to hand
/// to SetNextWindowPos/SetNextWindowSize, the alpha the content fades with, and whether this
/// frame is the last one (so it can swap the flag-drawn state without a visible pop).
/// </summary>
public static class ZoomTransition
{
    /// <summary>Transition length in milliseconds: long enough to read as a zoom, short enough that
    /// opening the tablet never feels laggy.</summary>
    public const float DurationMs = 200f;

    /// <summary>How much of the eased progress the shape owns alone before the content fades:
    /// the first 35% of a grow (the last 35% of a shrink) is the frame moving, the rest fades
    /// the full-size content in/out. Keeps the two effects from fighting each other.</summary>
    public const float FadeStart = 0.35f;

    /// <summary>One frame's result: the window rect, the content alpha, and whether the
    /// transition is over.</summary>
    public readonly record struct Result(Vector2 Min, Vector2 Max, float ContentAlpha, bool Done)
    {
        /// <summary>Window size for SetNextWindowSize: max − min.</summary>
        public Vector2 Size => Max - Min;
    }

    /// <summary>Ease-out cubic on clamped t (0..1): fast at the start, settling at the end.
    /// Clamped so an overrun can never overshoot the full rect.</summary>
    public static float Ease(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        var inv = 1f - t;
        return 1f - inv * inv * inv;
    }

    /// <summary>Progress along the move (0 = small end, 1 = full end). Growing runs the ease
    /// forward; shrinking runs it backwards, so both directions use the same curve.</summary>
    public static float Progress(float elapsedMs, float durationMs, bool growing)
    {
        var t = durationMs <= 0f ? 1f : Math.Clamp(elapsedMs / durationMs, 0f, 1f);
        var eased = Ease(t);
        return growing ? eased : 1f - eased;
    }

    /// <summary>Rect lerp at the given progress. Endpoint-exact: 1 returns <paramref name="full"/>
    /// unchanged, so the settled window keeps the exact size the layout was tuned for.</summary>
    public static (Vector2 Min, Vector2 Max) LerpRect((Vector2 Min, Vector2 Max) small, (Vector2 Min, Vector2 Max) full, float progress)
    {
        progress = Math.Clamp(progress, 0f, 1f);
        return (Vector2.Lerp(small.Min, full.Min, progress), Vector2.Lerp(small.Max, full.Max, progress));
    }

    /// <summary>Content alpha for the visibility progress (0..1 of the content becoming visible):
    /// stays at 0 for the first <see cref="FadeStart"/> of the move while the frame zooms, then
    /// smooth-steps to 1. Called with the same progress in both directions (growing passes the
    /// eased t, shrinking passes 1 − eased t), so the text never jumps in or out.</summary>
    public static float ContentAlpha(float visibility)
    {
        visibility = Math.Clamp(visibility, 0f, 1f);
        var fade = (visibility - FadeStart) / (1f - FadeStart);
        fade = Math.Clamp(fade, 0f, 1f);
        return fade * fade * (3f - 2f * fade); // smoothstep: no visible corner at either end
    }

    /// <summary>
    /// One frame of the zoom. <paramref name="growing"/> true = opening (small → full);
    /// false = minimising/closing (full → small).
    ///
    /// Reduced motion: a snap, not a zoom — the window is already at its destination rect with
    /// the content fully visible and <c>Done</c> true on the first call, so the caller switches to
    /// its final state immediately with no slide or scale.
    /// </summary>
    public static Result Evaluate((Vector2 Min, Vector2 Max) small, (Vector2 Min, Vector2 Max) full, bool growing, float elapsedMs, float durationMs, bool reducedMotion)
    {
        if (reducedMotion || durationMs <= 0f)
        {
            var at = growing ? full : small;
            // Content is visible at the destination either way: the caller is about to draw the
            // state it asked for, so the fade must not hide it for a frame.
            return new Result(at.Min, at.Max, 1f, Done: true);
        }

        var t = Math.Clamp(elapsedMs / durationMs, 0f, 1f);
        var eased = Ease(t);
        var progress = growing ? eased : 1f - eased;
        var (min, max) = LerpRect(small, full, progress);
        var alpha = ContentAlpha(progress);
        return new Result(min, max, alpha, Done: t >= 1f);
    }
}
