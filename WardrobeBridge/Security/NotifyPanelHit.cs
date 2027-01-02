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
        /// <summary>The open panel's "Alerts" switch: swallowed like the panel (the app never
        /// reacts), but the click does NOT dismiss the panel — it flips the switch.</summary>
        Toggle,
        /// <summary>The panel's profile-picture bubble (top-right): swallowed like the panel,
        /// does NOT dismiss it — the click opens the user's own profile card instead.</summary>
        Avatar,
        /// <summary>A notification row inside the panel: swallowed like the panel, does NOT
        /// dismiss it — the row's own action fires (e.g. a DM row opens the conversation).
        /// <see cref="RowIndex(Vector2, System.Collections.Generic.IReadOnlyList{System.Numerics.Vector2}, System.Collections.Generic.IReadOnlyList{System.Numerics.Vector2})"/> names the row.</summary>
        Row,
        /// <summary>The panel's device-shape pill tabs ([Tablet | Phone], right-aligned in the
        /// header): swallowed like the panel, does NOT dismiss it — the clicked pill switches
        /// the tablet's shape (Security/NotifyPanelShapeToggle lays out and hit-tests them).</summary>
        ShapeToggle,
        /// <summary>The panel header's settings cog button (left of the avatar bubble):
        /// swallowed like the panel, and the click opens the tablet's Settings screen and
        /// closes the panel (Security/NotifyCog lays out and hit-tests it).</summary>
        Cog,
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
        => Resolve(panelOpen, panelVisible, hasPanelRect, mouse, chipMin, chipMax, hasChip,
            panelMin, panelMax, hasToggleRect: false, toggleMin: default, toggleMax: default);

    /// <summary>
    /// The same resolution WITH the panel's "Alerts" switch rect: the switch is tested before
    /// the panel rect (it lies inside the panel's header, and a click on it belongs to the
    /// switch alone — swallowed like the panel so nothing underneath reacts, but the switch
    /// fires and the panel stays open). <paramref name="hasToggleRect"/> is false when the
    /// switch was not drawn this frame (a click there then remains a plain panel click).
    /// </summary>
    public static Target Resolve(bool panelOpen, bool panelVisible, bool hasPanelRect,
        Vector2 mouse, Vector2 chipMin, Vector2 chipMax, bool hasChip,
        Vector2 panelMin, Vector2 panelMax,
        bool hasToggleRect, Vector2 toggleMin, Vector2 toggleMax)
    {
        if (hasChip && InRect(mouse, chipMin, chipMax))
            return Target.Chip;

        if (panelOpen && panelVisible && hasPanelRect)
        {
            if (hasToggleRect && InRect(mouse, toggleMin, toggleMax))
                return Target.Toggle;
            if (InRect(mouse, panelMin, panelMax))
                return Target.Panel;
        }

        if (panelOpen)
            return Target.Outside;

        return Target.Underneath;
    }

    /// <summary>
    /// The same resolution WITH the panel's profile-picture bubble rect (top-right) and the
    /// notification rows' rects: the bubble and each row are tested after the switch (they never
    /// overlap) and before the panel rect — a click on one belongs to it alone (swallowed like
    /// the panel so nothing underneath reacts, but it fires its own action and the panel stays
    /// open). Rect-alignment note: mins[i]/maxs[i] must be row i's rect; a row past either
    /// list's end is not hittable.
    /// </summary>
    public static Target Resolve(bool panelOpen, bool panelVisible, bool hasPanelRect,
        Vector2 mouse, Vector2 chipMin, Vector2 chipMax, bool hasChip,
        Vector2 panelMin, Vector2 panelMax,
        bool hasToggleRect, Vector2 toggleMin, Vector2 toggleMax,
        bool hasAvatarRect, Vector2 avatarMin, Vector2 avatarMax,
        IReadOnlyList<Vector2>? rowMins = null, IReadOnlyList<Vector2>? rowMaxs = null)
        => Resolve(panelOpen, panelVisible, hasPanelRect, mouse, chipMin, chipMax, hasChip,
            panelMin, panelMax, hasToggleRect, toggleMin, toggleMax,
            hasAvatarRect, avatarMin, avatarMax, rowMins, rowMaxs,
            hasShapeToggleRect: false, shapeToggleMin: default, shapeToggleMax: default);

    /// <summary>
    /// The same resolution WITH the device-shape pill tabs' rect(s): tested after the toggle
    /// switch and before the avatar (the tabs row sits under the switch, right-aligned — it
    /// never overlaps either). A click there is swallowed like the panel, does not dismiss it,
    /// and the shell switches shape.
    /// </summary>
    public static Target Resolve(bool panelOpen, bool panelVisible, bool hasPanelRect,
        Vector2 mouse, Vector2 chipMin, Vector2 chipMax, bool hasChip,
        Vector2 panelMin, Vector2 panelMax,
        bool hasToggleRect, Vector2 toggleMin, Vector2 toggleMax,
        bool hasAvatarRect, Vector2 avatarMin, Vector2 avatarMax,
        IReadOnlyList<Vector2>? rowMins, IReadOnlyList<Vector2>? rowMaxs,
        bool hasShapeToggleRect, Vector2 shapeToggleMin, Vector2 shapeToggleMax)
        => Resolve(panelOpen, panelVisible, hasPanelRect, mouse, chipMin, chipMax, hasChip,
            panelMin, panelMax, hasToggleRect, toggleMin, toggleMax,
            hasAvatarRect, avatarMin, avatarMax, rowMins, rowMaxs,
            hasShapeToggleRect, shapeToggleMin, shapeToggleMax,
            hasCogRect: false, cogMin: default, cogMax: default);

    /// <summary>
    /// The same resolution WITH the panel header's settings cog button rect (left of the avatar
    /// bubble): tested after the toggle switch / shape tabs and before the avatar (it never
    /// overlaps either). A click there is swallowed like the panel, does not dismiss it, and the
    /// shell opens the full Settings screen (closing the panel).
    /// </summary>
    public static Target Resolve(bool panelOpen, bool panelVisible, bool hasPanelRect,
        Vector2 mouse, Vector2 chipMin, Vector2 chipMax, bool hasChip,
        Vector2 panelMin, Vector2 panelMax,
        bool hasToggleRect, Vector2 toggleMin, Vector2 toggleMax,
        bool hasAvatarRect, Vector2 avatarMin, Vector2 avatarMax,
        IReadOnlyList<Vector2>? rowMins, IReadOnlyList<Vector2>? rowMaxs,
        bool hasShapeToggleRect, Vector2 shapeToggleMin, Vector2 shapeToggleMax,
        bool hasCogRect, Vector2 cogMin, Vector2 cogMax)
    {
        var hasRows = rowMins is { Count: > 0 } && rowMaxs is { Count: > 0 };
        return ResolveCore(panelOpen, panelVisible, hasPanelRect, mouse, chipMin, chipMax, hasChip,
            panelMin, panelMax, hasToggleRect, toggleMin, toggleMax,
            hasAvatarRect, avatarMin, avatarMax, hasRows, rowMins, rowMaxs,
            hasShapeToggleRect, shapeToggleMin, shapeToggleMax,
            hasCogRect, cogMin, cogMax);
    }

    private static Target ResolveCore(bool panelOpen, bool panelVisible, bool hasPanelRect,
        Vector2 mouse, Vector2 chipMin, Vector2 chipMax, bool hasChip,
        Vector2 panelMin, Vector2 panelMax,
        bool hasToggleRect, Vector2 toggleMin, Vector2 toggleMax,
        bool hasAvatarRect, Vector2 avatarMin, Vector2 avatarMax,
        bool hasRows, IReadOnlyList<Vector2>? rowMins, IReadOnlyList<Vector2>? rowMaxs,
        bool hasShapeToggleRect = false, Vector2 shapeToggleMin = default, Vector2 shapeToggleMax = default,
        bool hasCogRect = false, Vector2 cogMin = default, Vector2 cogMax = default)
    {
        if (hasChip && InRect(mouse, chipMin, chipMax))
            return Target.Chip;

        if (panelOpen && panelVisible && hasPanelRect)
        {
            if (hasToggleRect && InRect(mouse, toggleMin, toggleMax))
                return Target.Toggle;
            if (hasShapeToggleRect && InRect(mouse, shapeToggleMin, shapeToggleMax))
                return Target.ShapeToggle;
            if (hasCogRect && InRect(mouse, cogMin, cogMax))
                return Target.Cog;
            if (hasAvatarRect && InRect(mouse, avatarMin, avatarMax))
                return Target.Avatar;
            if (hasRows && rowMins is not null && rowMaxs is not null
                       && RowIndex(mouse, rowMins, rowMaxs) >= 0)
                return Target.Row;
            if (InRect(mouse, panelMin, panelMax))
                return Target.Panel;
        }

        if (panelOpen)
            return Target.Outside;

        return Target.Underneath;
    }

    /// <summary>Index of the notification row containing <paramref name="mouse"/> (the same
    /// inclusive geometry as <see cref="InRect"/>), or -1 when none. Caller-supplied rects are
    /// aligned index-for-index (mins[i]/maxs[i] is row i, laid out newest first); rows past the
    /// end of either list are ignored, so a null/default entry never traps a click.</summary>
    public static int RowIndex(Vector2 mouse,
        IReadOnlyList<Vector2> rowMins, IReadOnlyList<Vector2> rowMaxs)
    {
        var count = Math.Min(rowMins.Count, rowMaxs.Count);
        for (var i = 0; i < count; i++)
            if (InRect(mouse, rowMins[i], rowMaxs[i]))
                return i;
        return -1;
    }

    /// <summary>
    /// True when a click on the panel must be swallowed by the shell — the app/screen widgets
    /// under the panel, the shell's outside-the-card close, the profile card's backdrop dismiss
    /// and the drag handlers all consult <see cref="SwallowsClick"/> rather than re-deriving
    /// geometry. The panel and its own switches are swallowed (the app must never react); a
    /// switch click is the bar's (it toggles); an outside dismiss is NOT swallowed (it is the
    /// normal click-through the app has always got from the strip around the notification bar).
    /// </summary>
    public static bool SwallowsClick(Target target)
        => target is Target.Panel or Target.Toggle or Target.Avatar or Target.Row or Target.ShapeToggle or Target.Cog;

    /// <summary>
    /// True when a click on the open panel must dismiss it: the panel itself (and nothing
    /// else). A click on the panel's own switch toggles and leaves the panel open; the cog opens
    /// Settings and leaves the panel to its own close; the profile bubble opens the profile
    /// card and leaves the panel open; a notification row fires its own action and leaves the
    /// panel open.
    /// </summary>
    public static bool DismissesPanel(Target target) => target == Target.Panel;

    /// <summary>
    /// The ALERTS switch's pill geometry in the panel header, laid out LEFT to RIGHT in one
    /// line under the "Notifications" title: [switch pill] [label]. The pill is
    /// <c>height * 1.75</c> wide by <c>height</c> tall, the label sits a small gap beside it.
    /// Returns the whole hit rect (pill + label) — the label is part of the switch's target so
    /// the word is clickable too. <paramref name="panelMin"/> is the docked panel's top-left,
    /// <paramref name="y"/> the top of the switch row, <paramref name="pad"/> the panel's inner
    /// padding, <paramref name="labelWidth"/> the measured label text width (0 when no label).
    /// </summary>
    public static (Vector2 Min, Vector2 Max) ToggleRect(Vector2 panelMin, float y, float scale,
        float pad, float labelWidth, float height = 16f, float gap = 8f)
    {
        var min = new Vector2(panelMin.X + pad, y);
        var pillW = height * scale * 1.75f;
        var labelW = labelWidth <= 0f ? 0f : gap * scale + labelWidth;
        return (min, min + new Vector2(pillW + labelW, height * scale));
    }

    /// <summary>
    /// Where the notifications panel DOCKS: the full screen height at the screen's right edge,
    /// ~1/4 of the screen width (at least 180 units), FLUSH against the screen's right edge —
    /// the same numbers <see cref="StatusBar.DrawNotificationsPanel"/> eases the panel to. The shell
    /// computes its "click outside the app window closes the app" test BEFORE the bar draws in
    /// the frame, so this deterministic docked rect (not the animated mid-slide one) is the
    /// stable safe zone it subtracts while the panel is open.
    /// </summary>
    public static (Vector2 Min, Vector2 Max) DockedRect(bool hasBounds, Vector2 boundsMin, Vector2 boundsMax,
        float width, float scale)
    {
        var screenW = hasBounds ? boundsMax.X - boundsMin.X : width;
        var panelW = MathF.Max(180f * scale, screenW * 0.25f);
        var restMinX = boundsMax.X - panelW;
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

    /// <summary>The <see cref="Target.Toggle"/> rect, if any, as a dismiss-safe zone: the
    /// switch lives inside the panel rect so the rule above already covers it; this overload
    /// exists so a caller can pass the toggle rect directly without reasoning about nesting
    /// (a toggle click dismisses nothing and must never reach the shell's close strip).</summary>
    public static bool IsSafeFromOutsideClose(bool panelOpen, Vector2 mouse,
        Vector2 panelMin, Vector2 panelMax, Vector2 chipMin, Vector2 chipMax, bool hasChip,
        bool hasToggleRect, Vector2 toggleMin, Vector2 toggleMax)
        => IsSafeFromOutsideClose(panelOpen, mouse, panelMin, panelMax, chipMin, chipMax, hasChip)
           || (panelOpen && hasToggleRect && InRect(mouse, toggleMin, toggleMax));
}
