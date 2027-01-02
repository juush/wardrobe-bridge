namespace WardrobeBridge.Ui;

using System.Collections.Generic;
using System.Numerics;

/// <summary>
/// Per-frame registry of the rects owned by floating windows that sit ON TOP of the tablet
/// (chat popout cards, What's New, profile card, image preview). The tablet's drag hit-test
/// consults this list so a press on (or over the edge of) a floating window can never start
/// the tablet drag — that part of the tablet is behind the window. Rects are published each
/// frame by the windows themselves and cleared once per frame before the panels draw, so a
/// rect can lag the window by one frame at most (a single mouse delta) — the same
/// one-frame-behind convention the notification panel hit-test already lives with.
/// </summary>
internal static class FloatingWindowRects
{
    private static readonly List<(Vector2 Min, Vector2 Max)> Rects = new();

    /// <summary>The rects published last frame. Read-only; the caller must not mutate.</summary>
    public static IReadOnlyList<(Vector2 Min, Vector2 Max)> Current => Rects;

    /// <summary>Called once per frame (from UiHost.Draw) before any panel draws.</summary>
    public static void BeginFrame() => Rects.Clear();

    /// <summary>Publish a window's occupied rect for this frame.</summary>
    public static void Add(Vector2 min, Vector2 max)
    {
        // Skip degenerate rects so hidden/zero-size passes never occlude.
        if (max.X <= min.X || max.Y <= min.Y)
        {
            return;
        }

        Rects.Add((min, max));
    }
}
