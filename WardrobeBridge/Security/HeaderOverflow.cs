using System.Numerics;

namespace WardrobeBridge.Security;

/// <summary>
/// The status bar's header-action OVERFLOW: when an open app contributes more actions than fit
/// in the strip beside the app-name pill (the phone shape is the common case — Messages with a
/// conversation open already carries back, +, pop out and up to three sync/transfer pills), the
/// bar paints a "•••" pill as the LAST fitting slot and moves the tail into a foreground
/// draw-list popup anchored under the bar's right edge.
///
/// This file is PURE (no ImGui, no Dalamud, no colours): the fitting rule, the popup geometry
/// and the click rules live here so the bar and the tests agree on where everything is. The
/// popup follows the notifications panel's pattern: drawn on the foreground draw list with NO
/// ImGui window, so the bar owns its clicks explicitly — composing with
/// <see cref="HeaderClickRouting"/> (the notifications chip keeps priority; the open panel
/// swallows and dismisses) and publishing the popup rect to the notifications provider's
/// OutsideCloseSafe zone so a click on a popup row never falls through to the shell's "click
/// outside the app window closes the app" strip. Reduced motion snaps the popup open/closed.
/// </summary>
public static class HeaderOverflow
{
    /// <summary>The overflow pill's glyph (drawn inside the pill, themed by the bar).</summary>
    public const string Glyph = "•••";

    /// <summary>The overflow pill's tooltip.</summary>
    public const string Tooltip = "More actions";

    /// <summary>
    /// How many leading actions of <paramref name="slots"/> can be drawn as ordinary pills while
    /// still leaving room for the overflow pill when something would otherwise be dropped.
    ///
    /// Rules:
    /// <list type="bullet">
    /// <item>Nothing is hidden while every slot fits inside <paramref name="barRightX"/>
    /// (the plain <see cref="AppHeader.FittingCount"/> answer) — no overflow pill at all;</item>
    /// <item>when a tail would not fit, the pill replaces the tail only when at least one
    /// RIGHT-side action plus the pill fit. If even that does not fit (a bar narrower than one
    /// pill), the plain prefix is kept and no overflow is offered — a "•••" opening an empty
    /// popup would be dead.</item>
    /// </list>
    /// The LEFT back slot is laid out left of the centre pill: its Max.X is always &lt; centre,
    /// so it is counted by the plain prefix too and never affects the right flow.
    /// </summary>
    /// <param name="overflowPillWidth">The measured width of the overflow pill (same pill
    /// metrics as the actions, so the strip stays one family).</param>
    /// <param name="gap">The inter-pill gap the layout already uses.</param>
    /// <returns>The count of leading actions to draw as pills; slots after it are hidden (into
    /// the overflow popup) when the count is &lt; slots.Count.</returns>
    public static int FittingWithOverflow(IReadOnlyList<AppHeader.Slot> slots, float barRightX,
        float overflowPillWidth, float gap)
    {
        if (slots.Count == 0) return 0;
        var plain = AppHeader.FittingCount(slots, barRightX);
        if (plain >= slots.Count) return plain; // everything fits — no overflow pill

        // Find the last RIGHT-side slot inside the plain prefix (the pill anchors to it).
        var lastRight = plain - 1;
        while (lastRight >= 0 && slots[lastRight].Side != AppHeader.SlotSide.Right)
            lastRight--;
        if (lastRight < 0) return plain; // no right flow to anchor the pill — plain prefix only

        // Drop trailing right-side slots until the pill fits after the remaining prefix. The
        // left (back) slot is laid out left of the centre pill: always kept, never dropped.
        for (var candidate = lastRight; candidate >= 0; candidate--)
        {
            if (slots[candidate].Side != AppHeader.SlotSide.Right) continue;
            var pillRight = slots[candidate].Max.X + gap + overflowPillWidth;
            if (pillRight <= barRightX)
                return candidate + 1;
        }
        // Even the first right slot + pill does not fit: no pill, keep the plain prefix.
        return plain;
    }

    /// <summary>
    /// The overflow popup's geometry: a rounded panel anchored under the bar's RIGHT edge
    /// (right edge flush with the screen bounds, left edge clamped inside them), one
    /// fixed-height row per hidden action, stacked in the hidden actions' resolved order.
    /// Mirrors the notifications panel's numbers (10·scale inner pad, 6·scale row gap) so the
    /// two overlays read as one family. An empty tail lays out nothing.
    /// </summary>
    public static OverflowLayout LayoutPopup(int hiddenCount, Vector2 boundsMin, Vector2 boundsMax,
        float barBottomY, float scale, float rowWidth, float rowHeight)
    {
        if (hiddenCount <= 0)
            return new OverflowLayout(default, default, Array.Empty<Rect>(), false);
        var pad = 10f * scale;
        var gap = 6f * scale;
        var panelW = rowWidth + pad * 2f;
        var panelH = pad * 2f + hiddenCount * rowHeight + (hiddenCount - 1) * gap;
        var maxX = boundsMax.X;
        var minX = MathF.Max(boundsMin.X, maxX - panelW);
        var min = new Vector2(minX, barBottomY + 4f * scale);
        var max = min + new Vector2(panelW, panelH);
        var rows = new Rect[hiddenCount];
        for (var i = 0; i < hiddenCount; i++)
        {
            var rowMin = new Vector2(min.X + pad, min.Y + pad + i * (rowHeight + gap));
            rows[i] = new Rect(rowMin, rowMin + new Vector2(rowWidth, rowHeight));
        }
        return new OverflowLayout(min, max, rows, true);
    }

    /// <summary>Index of the overflow popup row containing <paramref name="mouse"/> (inclusive
    /// edges, same rule as <see cref="NotifyPanelHit.InRect"/>), or -1 when none.</summary>
    public static int RowIndex(Vector2 mouse, OverflowLayout layout)
    {
        if (!layout.HasRows) return -1;
        for (var i = 0; i < layout.Rows.Count; i++)
            if (NotifyPanelHit.InRect(mouse, layout.Rows[i].Min, layout.Rows[i].Max))
                return i;
        return -1;
    }

    /// <summary>
    /// The overflow popup's click decision, COMPOSING with the notifications panel's rules
    /// (<see cref="HeaderClickRouting"/>):
    /// <list type="number">
    /// <item>the notifications chip and the open panel keep priority (the chip toggles, the
    /// panel dismisses, the panel's own widgets fire) — unchanged from
    /// <see cref="HeaderClickRouting"/>;</item>
    /// <item>a click on the overflow PILL toggles the popup open (its own completed click
    /// opens it; a press while the panel is open is handled by the panel's dismiss rule
    /// first);</item>
    /// <item>with the popup OPEN, a click on a popup ROW fires that row's action (swallowed —
    /// the app underneath never sees it; the popup closes);</item>
    /// <item>with the popup OPEN, a click anywhere else (the pill included) dismisses the popup
    /// only — an outside dismiss, the normal click-through the app always gets (same rule as
    /// the notifications panel's outside dismiss);</item>
    /// <item>otherwise: <see cref="HeaderClickRouting"/>'s answer for the plain pills/underneath,
    /// unchanged.</item>
    /// </list>
    /// </summary>
    public static OverflowTarget Resolve(
        bool popupOpen,
        bool panelOpen, bool panelVisible, bool hasPanelRect,
        Vector2 mouse, Vector2 chipMin, Vector2 chipMax, bool hasChip,
        Vector2 panelMin, Vector2 panelMax,
        IReadOnlyList<AppHeader.Slot> slots, int visibleCount,
        bool hasOverflowPill, Vector2 overflowPillMin, Vector2 overflowPillMax,
        OverflowLayout popup,
        bool hasToggleRect, Vector2 toggleMin, Vector2 toggleMax,
        bool hasAvatarRect, Vector2 avatarMin, Vector2 avatarMax,
        IReadOnlyList<Vector2>? rowMins, IReadOnlyList<Vector2>? rowMaxs,
        bool hasCogRect = false, Vector2 cogMin = default, Vector2 cogMax = default)
    {
        var panelTarget = HeaderClickRouting.Resolve(panelOpen, panelVisible, hasPanelRect,
            mouse, chipMin, chipMax, hasChip, panelMin, panelMax,
            slots, visibleCount, hasToggleRect, toggleMin, toggleMax,
            hasAvatarRect, avatarMin, avatarMax, rowMins, rowMaxs,
            hasCogRect, cogMin, cogMax);
        if (panelTarget != HeaderClickRouting.Target.Underneath)
            return new OverflowTarget(OverflowTarget.Kind.Panel, panelTarget, -1);

        if (popupOpen)
        {
            var row = RowIndex(mouse, popup);
            if (row >= 0)
                return new OverflowTarget(OverflowTarget.Kind.Row, HeaderClickRouting.Target.Underneath, row);
            return new OverflowTarget(OverflowTarget.Kind.Dismiss, HeaderClickRouting.Target.Underneath, -1);
        }

        if (hasOverflowPill && NotifyPanelHit.InRect(mouse, overflowPillMin, overflowPillMax))
            return new OverflowTarget(OverflowTarget.Kind.Toggle, HeaderClickRouting.Target.Underneath, -1);

        return new OverflowTarget(OverflowTarget.Kind.None, HeaderClickRouting.Target.Underneath, -1);
    }
}

/// <summary>An inclusive rect for the overflow popup's geometry (pure; no ImGui types).</summary>
public readonly record struct Rect(Vector2 Min, Vector2 Max)
{
    public float Width => Max.X - Min.X;
    public float Height => Max.Y - Min.Y;
}

/// <summary>The overflow popup's laid-out geometry: panel rect, row rects in hidden-tail order,
/// and whether anything was laid out at all.</summary>
public readonly record struct OverflowLayout(Vector2 Min, Vector2 Max, IReadOnlyList<Rect> Rows, bool HasRows);

/// <summary>
/// Where a click lands once the overflow popup is composed in. <see cref="Kind"/> is the
/// overflow decision; <see cref="Panel"/> carries the notifications-panel target it composed
/// with (meaningful when <see cref="Kind.Panel"/> — chips, the open panel and its widgets keep
/// their existing rules); <see cref="Row"/> is the hidden-tail row index for
/// <see cref="Kind.Row"/> (≥ 0 there only).
/// </summary>
public readonly record struct OverflowTarget(OverflowTarget.Kind TargetKind, HeaderClickRouting.Target Panel, int Row)
{
    public enum Kind
    {
        /// <summary>Nothing of the bar's: the plain pill/underneath rules apply.</summary>
        None,
        /// <summary>The notifications panel (chip, panel, panel widgets) owns the click —
        /// <see cref="Panel"/> is the <see cref="HeaderClickRouting"/> target.</summary>
        Panel,
        /// <summary>The overflow pill: toggle the popup open.</summary>
        Toggle,
        /// <summary>A popup row: fire that hidden action (swallowed, popup closes).</summary>
        Row,
        /// <summary>A click outside the open popup: dismiss the popup only (click-through).</summary>
        Dismiss,
    }

    /// <summary>True when the click must be swallowed so the app/shell underneath never
    /// reacts: a popup ROW click is the bar's own, and the notifications-panel widgets keep
    /// their existing swallow rule (<see cref="HeaderClickRouting.SwallowsClick"/>). The pill
    /// toggle and the outside dismiss are NOT swallowed (the shell guards the pill through
    /// LastHeaderSlots; the dismiss is the normal click-through).</summary>
    public bool SwallowsClick => TargetKind switch
    {
        Kind.Row => true,
        Kind.Panel => HeaderClickRouting.SwallowsClick(Panel),
        _ => false,
    };
}
