namespace WardrobeBridge.Security;

using System.Collections.Generic;
using System.Numerics;

/// <summary>
/// Pure occlusion rule for the tablet's drag hit-test: a click that lands inside another
/// floating window's rect belongs to that window and must never start the tablet drag —
/// the part of the tablet under the window is behind it, so pressing there is a press on
/// the window (including its border), not on the tablet. No ImGui here so the rule is
/// unit-testable; callers translate window rects into the same screen space the tablet
/// reads the cursor in (ImGui coordinates).
/// </summary>
public static class DragOcclusion
{
    /// <summary>
    /// True when <paramref name="mouse"/> lies inside any occluder rect. Edges are
    /// inclusive — matching <see cref="NotifyPanelHit.InRect"/>, so a window's 1 px
    /// border still owns the click and a drag started on the window's edge cannot leak
    /// into the tablet's bezel strips. Degenerate (zero-area) rects occlude nothing.
    /// </summary>
    public static bool Blocked(Vector2 mouse, IReadOnlyList<(Vector2 Min, Vector2 Max)> occluders)
    {
        if (occluders is null)
        {
            return false;
        }

        for (var i = 0; i < occluders.Count; i++)
        {
            var (min, max) = occluders[i];
            if (InRect(mouse, min, max))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Convenience single-rect overload.</summary>
    public static bool Blocked(Vector2 mouse, Vector2 min, Vector2 max) =>
        InRect(mouse, min, max);

    /// <summary>Inclusive-edge point-in-rect, same convention as NotifyPanelHit.</summary>
    public static bool InRect(Vector2 p, Vector2 min, Vector2 max)
    {
        if (max.X <= min.X || max.Y <= min.Y)
        {
            return false;
        }

        return p.X >= min.X && p.X <= max.X && p.Y >= min.Y && p.Y <= max.Y;
    }
}
