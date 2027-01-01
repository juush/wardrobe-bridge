using System.Numerics;

namespace WardrobeBridge.Security;

/// <summary>
/// Pure click-routing rules for the status bar's slide-out notifications panel. The panel is a
/// foreground-draw-list OVERLAY (no ImGui window, no widgets) painted on top of the already-open
/// tablet, so without an explicit hit test every click on it fell through to whatever sat
/// underneath: the tablet shell's "click outside the app window closes the app" check, and the
/// app's own widgets. These rules decide which layer owns a left click, and the bar publishes
/// the answer on NotificationsProvider for the shell's click handlers (which run before the bar
/// in the frame) to honour.
///
/// The rules are the user's spec: clicks INSIDE the open panel are swallowed (dismiss the panel
/// and nothing else), clicks on the chip toggle it, clicks anywhere else dismiss it and behave
/// as they always did (including the shell's close-the-app strip).
/// </summary>
public static class NotifyPanelHit
{
    /// <summary>The layer that owns a left click this frame.</summary>
    public enum Target
    {
        /// <summary>Nothing of the bar's: the click belongs to the app/shell underneath.</summary>
        Underneath,
        /// <summary>The notifications chip: toggles the panel open or closed.</summary>
        Chip,
        /// <summary>The open panel: swallowed — the panel dismisses, the app does not react.</summary>
        Panel,
        /// <summary>Anywhere else while the panel is open: dismisses the panel only.</summary>
        Outside,
    }

    /// <summary>Inclusive point-in-rect, matching the shell's own hit tests (mouse on the edge
    /// counts as inside — a panel must be hard to accidentally click through).</summary>
    public static bool InRect(Vector2 p, Vector2 min, Vector2 max)
        => p.X >= min.X && p.X <= max.X && p.Y >= min.Y && p.Y <= max.Y;

    /// <summary>
    /// Where a left click at <paramref name="mouse"/> lands. <paramref name="panelVisible"/> is
    /// the slide amount &gt; 0 (the panel is on screen, even partially), <paramref name="hasChip"/>
    /// is false when the chip was not drawn this frame (no providers), and
    /// <paramref name="hasPanelRect"/> is false before the panel has ever been laid out (its rect
    /// still at the origin — a click must never be swallowed by a zero rect).
    /// The chip is tested BEFORE the panel: the two overlap where the chip sits over the panel
    /// header, and the chip's click must still toggle (it closes the panel, never dismisses
    /// twice or swallows).
    /// </summary>
    public static Target Resolve(bool panelOpen, bool panelVisible, bool hasPanelRect,
        Vector2 mouse, Vector2 chipMin, Vector2 chipMax, bool hasChip,
        Vector2 panelMin, Vector2 panelMax)
    {
        if (hasChip && InRect(mouse, chipMin, chipMax))
            return Target.Chip;

        if (panelOpen && panelVisible && hasPanelRect && InRect(mouse, panelMin, panelMax))
            return Target.Panel;

        if (panelOpen)
            return Target.Outside;

        return Target.Underneath;
    }

    /// <summary>
    /// True when a click on the panel must be swallowed by the shell — the app/screen widgets
    /// under the panel, the shell's outside-the-card close, the profile card's backdrop dismiss
    /// and the drag handlers all consult <see cref="SwallowsClick"/> rather than re-deriving
    /// geometry. Only a panel-owned click is swallowed; an outside dismiss is NOT (it is the
    /// normal click-through the app has always got from the strip around the notification bar).
    /// </summary>
    public static bool SwallowsClick(Target target) => target == Target.Panel;

    /// <summary>
    /// Where the notifications panel DOCKS: the full screen height at the screen's right edge,
    /// ~1/4 of the screen width (at least 180 units), inset 6 units from the right edge — the
    /// same numbers <see cref="StatusBar.DrawNotificationsPanel"/> eases the panel to. The shell
    /// computes its "click outside the app window closes the app" test BEFORE the bar draws in
    /// the frame, so this deterministic docked rect (not the animated mid-slide one) is the
    /// stable safe zone it subtracts while the panel is open.
    /// </summary>
    public static (Vector2 Min, Vector2 Max) DockedRect(bool hasBounds, Vector2 boundsMin, Vector2 boundsMax,
        float width, float scale)
    {
        var screenW = hasBounds ? boundsMax.X - boundsMin.X : width;
        var panelW = MathF.Max(180f * scale, screenW * 0.25f);
        var restMinX = boundsMax.X - panelW - 6f * scale;
        return (new Vector2(restMinX, boundsMin.Y), new Vector2(boundsMax.X, boundsMax.Y));
    }

    /// <summary>
    /// True when a point must NOT reach the shell's "click outside the app window closes the
    /// app" rule, although it lies in the strip around the app card:
    /// <list type="bullet">
    /// <item>the notifications CHIP — always (the chip sits in the status bar above the card,
    /// i.e. in the strip; clicking it toggles the panel and must never close the app);</item>
    /// <item>the notifications panel's docked rect while the panel is OPEN
    /// (<c>panelOpen</c>) — the panel spans the full screen height over the right edge, so it
    /// covers part of the strip and part of the app card; a click on it dismisses the panel and
    /// nothing else.</item>
    /// </list>
    /// Every other strip click keeps closing the app exactly as before; a closed panel leaves
    /// the strip untouched. This is the user's rule: the notification corner is a safe zone
    /// above the close trigger, the close rule itself is unchanged.
    /// </summary>
    public static bool IsSafeFromOutsideClose(bool panelOpen, Vector2 mouse,
        Vector2 panelMin, Vector2 panelMax, Vector2 chipMin, Vector2 chipMax, bool hasChip)
    {
        if (hasChip && InRect(mouse, chipMin, chipMax))
            return true;
        return panelOpen && InRect(mouse, panelMin, panelMax);
    }
}
