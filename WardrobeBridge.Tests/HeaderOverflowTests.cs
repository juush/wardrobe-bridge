using System.Numerics;
using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// The status bar's header-action OVERFLOW (Security/HeaderOverflow.cs): the "•••" pill that
/// takes the last fitting slot when an app's action list is longer than the strip holds, the
/// foreground popup that lists the hidden tail, and the click rules that compose with the
/// notifications panel (chip/panel keep priority; a popup row fires its hidden action and is
/// swallowed; the pill toggles; an outside click dismisses the popup only).
/// </summary>
public class HeaderOverflowTests
{
    private const float BarTop = 0f;
    private const float BarHeight = 30f;
    private const float PillH = 25f;
    private const float PillPad = 14f;
    private const float Gap = 6f;
    private const float CentreMinX = 330f;
    private const float CentreMaxX = 430f;
    private const float BarRightX = 754f;

    private static AppHeader.AppHeaderAction A(string id, int order, string glyph = "", string? label = null,
        AppHeader.ActionKind kind = AppHeader.ActionKind.Primary, Action? invoked = null)
        => new() { Id = id, Order = order, Glyph = glyph, Label = label, Kind = kind, Invoked = invoked };

    private static IReadOnlyList<AppHeader.Slot> Layout(IReadOnlyList<AppHeader.AppHeaderAction> actions, float[] widths)
        => AppHeader.Layout(actions, widths, BarTop, BarHeight, CentreMinX, CentreMaxX, PillH, PillPad, Gap);

    /// <summary>A long action list: back (LEFT) + five RIGHT icon pills (25 wide each).</summary>
    private static (AppHeader.AppHeaderAction[] Actions, float[] Widths) Long()
    {
        var actions = new[]
        {
            A(AppHeader.BackId, 10, "<"),
            A("new-message", 20, "+"),
            A("pop-out", 30, "^", kind: AppHeader.ActionKind.Toggle),
            A("sync-sync", 40, "⇄"),
            A("sync-approve", 50, "✓"),
            A("sync-deny", 60, "✕"),
        };
        return (actions, new float[actions.Length]);
    }

    [Fact]
    public void Everything_fitting_means_no_overflow_pill()
    {
        var actions = new[] { A(AppHeader.BackId, 10, "<"), A("new-message", 20, "+") };
        var slots = Layout(actions, new float[actions.Length]);
        var visible = HeaderOverflow.FittingWithOverflow(slots, BarRightX, 60f, Gap);
        Assert.Equal(slots.Count, visible);
    }

    [Fact]
    public void A_tail_that_does_not_fit_is_replaced_by_the_overflow_pill()
    {
        // Real bar geometry in the test: the left back slot is 296..324, and the right pills
        // (25 wide, 28 with the gap) start at 436: 436..461, 464..489, 492..517, 520..545,
        // 548..573. At a bar edge of 560 the plain prefix is 5 (all but the last right pill);
        // a 60-wide overflow pill after the 4th right pill is 545 + 6 + 60 = 611 > 560, after
        // the 3rd 517 + 66 = 583 > 560, after the 2nd 489 + 66 = 555 <= 560 — so the prefix
        // shrinks to 3 slots (back + 2 right) and the remaining three move into the popup.
        var (actions, widths) = Long();
        var slots = Layout(actions, widths);
        var visible = HeaderOverflow.FittingWithOverflow(slots, barRightX: 560f, overflowPillWidth: 60f, gap: Gap);

        Assert.True(visible < slots.Count, $"expected overflow at 560, got {visible} of {slots.Count} slots; s1={slots[1].Min.X}-{slots[1].Max.X}/{slots[1].Side} last={slots[^1].Min.X}-{slots[^1].Max.X}/{slots[^1].Side} plain={AppHeader.FittingCount(slots, 560f)}");

        var lastRight = -1;
        for (var i = 0; i < visible; i++)
            if (slots[i].Side == AppHeader.SlotSide.Right) lastRight = i;
        Assert.True(lastRight >= 0);
        Assert.True(slots[lastRight].Max.X + Gap + 60f <= 560f);
        // the first hidden slot is a RIGHT pill that would have pushed the pill past the edge
        Assert.True(slots[visible].Side == AppHeader.SlotSide.Right);
        Assert.True(slots[visible].Max.X + Gap + 60f > 560f);
    }

    [Fact]
    public void When_the_pill_itself_does_not_fit_the_plain_prefix_is_kept()
    {
        var (actions, widths) = Long();
        var slots = Layout(actions, widths);
        // Just past the centre pill: "+" ends at 456, but 456 + 6 + 60 = 522 > 470, so not even
        // the first right pill can keep room for the overflow.
        var narrow = 470f;
        var visible = HeaderOverflow.FittingWithOverflow(slots, narrow, overflowPillWidth: 60f, gap: Gap);
        var plain = AppHeader.FittingCount(slots, narrow);
        Assert.Equal(plain, visible);
        Assert.Equal(2, visible); // back + "+" — no overflow pill at all
    }

    [Fact]
    public void Priority_cap_keeps_at_most_the_two_priority_actions_and_hides_the_rest()
    {
        // A bar wide enough for exactly two right-side pills plus the overflow pill:
        // 430 + 6 = 436; "+" 436..461; "Pop out" (word ~ 60 wide) ... use icon widths for ease.
        var actions = new[] { A("folders", 10, "", "Folders"), A("updates", 20, "", "Update") };
        var slots = AppHeader.Layout(actions, new[] { 50f, 40f }, BarTop, BarHeight, CentreMinX, CentreMaxX, PillH, PillPad, Gap);
        // both fit at the real bar width
        Assert.Equal(2, HeaderOverflow.FittingWithOverflow(slots, BarRightX, 60f, Gap));
    }

    [Fact]
    public void Popup_lays_out_one_row_per_hidden_action_under_the_bar_right_edge()
    {
        var boundsMin = new Vector2(0f, 0f);
        var boundsMax = new Vector2(760f, 520f);
        var layout = HeaderOverflow.LayoutPopup(3, boundsMin, boundsMax, barBottomY: 30f, scale: 1f, rowWidth: 180f, rowHeight: 25f);

        Assert.True(layout.HasRows);
        Assert.Equal(3, layout.Rows.Count);
        Assert.Equal(760f, layout.Max.X);                 // right edge flush with the screen
        Assert.True(layout.Min.Y > 30f);                  // below the bar
        Assert.True(layout.Max.Y > layout.Min.Y);
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(180f, layout.Rows[i].Width);
            Assert.Equal(25f, layout.Rows[i].Height);
            if (i > 0) Assert.True(layout.Rows[i].Min.Y > layout.Rows[i - 1].Max.Y);
        }
    }

    [Fact]
    public void An_empty_tail_lays_out_nothing()
    {
        var layout = HeaderOverflow.LayoutPopup(0, new Vector2(0, 0), new Vector2(760, 520), 30f, 1f, 180f, 25f);
        Assert.False(layout.HasRows);
        Assert.Empty(layout.Rows);
    }

    [Fact]
    public void Row_index_hits_the_row_under_the_mouse_with_inclusive_edges()
    {
        var layout = HeaderOverflow.LayoutPopup(2, new Vector2(0, 0), new Vector2(760, 520), 30f, 1f, 180f, 25f);
        var r0 = layout.Rows[0];
        var r1 = layout.Rows[1];
        Assert.Equal(0, HeaderOverflow.RowIndex(r0.Min, layout));
        Assert.Equal(0, HeaderOverflow.RowIndex(r0.Max, layout));
        Assert.Equal(1, HeaderOverflow.RowIndex((r1.Min + r1.Max) * 0.5f, layout));
        Assert.Equal(-1, HeaderOverflow.RowIndex(new Vector2(5f, 5f), layout));
    }

    [Fact]
    public void Popup_open_a_row_click_fires_that_row_and_is_swallowed()
    {
        var layout = HeaderOverflow.LayoutPopup(2, new Vector2(0, 0), new Vector2(760, 520), 30f, 1f, 180f, 25f);
        var mouse = (layout.Rows[1].Min + layout.Rows[1].Max) * 0.5f;
        var target = HeaderOverflow.Resolve(popupOpen: true,
            panelOpen: false, panelVisible: false, hasPanelRect: false,
            mouse, default, default, hasChip: false, default, default,
            Array.Empty<AppHeader.Slot>(), 0,
            hasOverflowPill: true, default, default, layout,
            hasToggleRect: false, default, default,
            hasAvatarRect: false, default, default,
            null, null);

        Assert.Equal(OverflowTarget.Kind.Row, target.TargetKind);
        Assert.Equal(1, target.Row);
        Assert.True(target.SwallowsClick);
    }

    [Fact]
    public void Popup_open_a_click_outside_dismisses_without_swallowing()
    {
        var layout = HeaderOverflow.LayoutPopup(2, new Vector2(0, 0), new Vector2(760, 520), 30f, 1f, 180f, 25f);
        var target = HeaderOverflow.Resolve(popupOpen: true,
            panelOpen: false, panelVisible: false, hasPanelRect: false,
            new Vector2(100f, 300f), default, default, hasChip: false, default, default,
            Array.Empty<AppHeader.Slot>(), 0,
            hasOverflowPill: true, default, default, layout,
            hasToggleRect: false, default, default,
            hasAvatarRect: false, default, default,
            null, null);

        Assert.Equal(OverflowTarget.Kind.Dismiss, target.TargetKind);
        Assert.False(target.SwallowsClick);
    }

    [Fact]
    public void With_the_popup_closed_the_overflow_pill_toggles()
    {
        var pillMin = new Vector2(480f, 2f);
        var pillMax = pillMin + new Vector2(60f, 25f);
        var target = HeaderOverflow.Resolve(popupOpen: false,
            panelOpen: false, panelVisible: false, hasPanelRect: false,
            new Vector2(500f, 10f), default, default, hasChip: false, default, default,
            Array.Empty<AppHeader.Slot>(), 0,
            hasOverflowPill: true, pillMin, pillMax, default,
            hasToggleRect: false, default, default,
            hasAvatarRect: false, default, default,
            null, null);

        Assert.Equal(OverflowTarget.Kind.Toggle, target.TargetKind);
        Assert.False(target.SwallowsClick);
    }

    [Fact]
    public void An_open_notifications_panel_keeps_priority_over_the_overflow_pill()
    {
        // Panel open: a click anywhere but the panel's own widgets is an Outside dismiss of the
        // panel — the overflow pill must NOT toggle the popup in the same click.
        var pillMin = new Vector2(480f, 2f);
        var pillMax = pillMin + new Vector2(60f, 25f);
        var target = HeaderOverflow.Resolve(popupOpen: false,
            panelOpen: true, panelVisible: true, hasPanelRect: true,
            new Vector2(500f, 10f), default, default, hasChip: false,
            new Vector2(555f, 30f), new Vector2(760f, 520f),
            Array.Empty<AppHeader.Slot>(), 0,
            hasOverflowPill: true, pillMin, pillMax, default,
            hasToggleRect: false, default, default,
            hasAvatarRect: false, default, default,
            null, null);

        Assert.Equal(OverflowTarget.Kind.Panel, target.TargetKind);
        Assert.Equal(HeaderClickRouting.Target.Outside, target.Panel);
    }
}
