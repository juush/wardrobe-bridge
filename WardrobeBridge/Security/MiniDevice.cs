namespace WardrobeBridge.Security;

/// <summary>
/// Pure geometry and input rules for the minimised (mini-phone) device: the small phone-shaped
/// widget that replaces the collapsed pill. No ImGui, no Dalamud, so the shell's sizes and the
/// click-vs-drag decision can be unit-tested without the game.
/// </summary>
public static class MiniDevice
{
    /// <summary>Phone body width in unscaled units (multiply by the tablet scale).</summary>
    public const float Width = 72f;

    /// <summary>Phone body height in unscaled units (multiply by the tablet scale).</summary>
    public const float Height = 124f;

    /// <summary>Bezel thickness in unscaled units. Proportional to the big tablet's 16px bezel
    /// on a 760-wide body (~0.021 of the width; 72 * 0.021 ≈ 1.5, rounded to 3 so the dark frame
    /// still reads at miniature size).</summary>
    public const float Bezel = 3f;

    /// <summary>Body corner radius in unscaled units. The tablet's radius is 18 on a 760-wide body
    /// (~0.024 of the width; 72 * 0.024 ≈ 1.7 — too square for a phone, so the mini uses a
    /// phone-like 11, still inside the tablet's 18).</summary>
    public const float Radius = 11f;

    /// <summary>Screen corner radius in unscaled units: the body radius less the bezel (11 - 3),
    /// matching the tablet's bezel-inset radius step, floored at 2.</summary>
    public const float ScreenRadius = Radius - Bezel;

    /// <summary>How far the pointer may travel from the press point before the press counts as a
    /// drag instead of a click, in unscaled units. Multiplied by scale at the call site.</summary>
    public const float DragThreshold = 4f;

    /// <summary>True once the pointer has moved at least <paramref name="thresholdPx"/> from
    /// where it went down. A press that stays under the threshold is a click (restores the
    /// tablet); at or over it, the press becomes a drag (moves the device, never restores).</summary>
    public static bool IsDrag(float movedPx, float thresholdPx) => movedPx >= thresholdPx;

    /// <summary>The size of the phone's screen (the body minus the bezel on each side).</summary>
    public static System.Numerics.Vector2 ScreenSize(System.Numerics.Vector2 bodySize)
        => new(bodySize.X - Bezel * 2f, bodySize.Y - Bezel * 2f);

    /// <summary>The clock readout for the mini screen, matching the status bar's format
    /// ("H:mm" 24-hour, "h:mm tt" 12-hour).</summary>
    public static string FormatClock(System.DateTime now, bool use24Hour)
        => use24Hour ? now.ToString("H:mm") : now.ToString("h:mm tt");
}
