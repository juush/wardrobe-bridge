using System.Numerics;

namespace WardrobeBridge.Security;

/// <summary>
/// Pure geometry for the status bar's CLOSE (✕) pill — the tablet-window close control that
/// sits IMMEDIATELY LEFT of the centre pill (the pill that reads "minimize" on the home screen
/// and the app's name while an app is open).
///
/// The two controls are semantically distinct:
///  * MINIMISE (the centre pill) collapses the tablet to the mini device — the tablet stays
///    "open" (<c>Configuration.TabletOpen</c> stays true, <c>TabletMinimized</c> flips true) and
///    the mini device is the way back.
///  * CLOSE (this ✕ pill) closes the tablet window completely (<c>TabletOpen</c> false, shrinking
///    to nothing, mirroring the drawer's "x") — the tablet window and the mini device are both
///    gone; only the plugin keeps running (the HTTP bridge stays up).
///
/// The geometry is here so the bar's draw and the tests agree on where the hit zone is: the
/// close pill is a square pill in the same pill family as the centre pill (same height, same
/// corner radius, the same gap the header action pills use), right-aligned against the centre
/// pill's left edge.
///
/// This file is PURE (no ImGui, no Dalamud, no colours).
/// </summary>
public static class TabletClosePill
{
    /// <summary>The glyph drawn inside the close pill: HEAVY MULTIPLICATION X U+2716 (✖) — inside
    /// the font atlas's merged 0x2600-0x27BF range, so it renders as a real glyph rather than the
    /// missing-glyph "?" box. U+2716 comes from the Noto Emoji face (the atlas merges Noto Emoji
    /// before Noto Sans Symbols 2), the same face the centre pill's ➖ (U+2796) comes from, so the
    /// close and minimise glyphs read as a matched-weight pair. (U+2715 ✕ only exists in Noto
    /// Sans Symbols 2 — the light stroke that looked mismatched against the minus.)</summary>
    public const string Glyph = "✖";

    /// <summary>The hover tooltip text ("Close the tablet" — distinct from the centre pill's
    /// minimize).</summary>
    public const string Tooltip = "Close tablet";

    /// <summary>The gap between the close pill and the centre pill, in unscaled units — the
    /// same gap the header action pills use (StatusBar draws them with <c>gap = 6 * scale</c>).</summary>
    public const float Gap = 6f;

    /// <summary>
    /// Where the close pill sits: a square (side = the centre pill's height) immediately LEFT of
    /// the centre pill's left edge, vertically centred on the bar (the same vertical rule as the
    /// centre pill, so the two read as one pill family). <paramref name="centreMin"/> is the
    /// centre pill's top-left corner, <paramref name="centreHeight"/> its height, and
    /// <paramref name="scale"/> the bar scale the pill gap scales with.
    /// </summary>
    public static (Vector2 Min, Vector2 Max) Rect(Vector2 centreMin, float centreHeight, float scale)
    {
        var side = centreHeight;
        var max = new Vector2(centreMin.X - Gap * scale, centreMin.Y + side);
        var min = new Vector2(max.X - side, centreMin.Y);
        return (min, max);
    }

    /// <summary>True when <paramref name="point"/> lies inside the close pill's rect (inclusive
    /// edges — the same rule as <see cref="NotifyPanelHit.InRect"/>).</summary>
    public static bool Hit(Vector2 point, Vector2 min, Vector2 max)
        => point.X >= min.X && point.X <= max.X && point.Y >= min.Y && point.Y <= max.Y;
}
