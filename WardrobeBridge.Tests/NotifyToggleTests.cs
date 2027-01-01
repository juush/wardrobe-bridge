using System.Numerics;
using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// The notifications panel's "Alerts" switch: its pure behaviour (badge suppressed, new pushes
/// parked, parked rows revealed when re-enabled) and its click routing (the switch is swallowed
/// like the panel, fires, and does NOT dismiss the panel; every other panel click still does).
/// </summary>
public class NotifyToggleTests
{
    private static readonly Vector2 ChipMin = new(700f, 4f);
    private static readonly Vector2 ChipMax = new(740f, 29f);
    private static readonly Vector2 PanelMin = new(555f, 30f);
    private static readonly Vector2 PanelMax = new(760f, 520f);

    /// <summary>The panel's "Alerts" switch pill: inside the header, well clear of the chip.</summary>
    private static readonly Vector2 ToggleMin = new(567f, 52f);
    private static readonly Vector2 ToggleMax = new(596f, 68f);

    private static readonly Vector2 MidPanel = new(650f, 300f);
    private static readonly Vector2 MidToggle = new(581f, 60f);

    // ---- switch behaviour rules ----------------------------------------------------------

    [Fact]
    public void Alerts_are_on_by_default()
    {
        Assert.True(NotifyAlerts.DefaultEnabled);
        Assert.Equal("Alerts", NotifyAlerts.Label);
    }

    [Fact]
    public void Badge_and_chip_label_only_when_alerts_are_on()
    {
        Assert.True(NotifyAlerts.ShowsBadge(true));
        Assert.False(NotifyAlerts.ShowsBadge(false));
        Assert.Equal("3", NotifyAlerts.ChipLabel(true, 3));
        Assert.Equal("", NotifyAlerts.ChipLabel(false, 3));
    }

    [Fact]
    public void New_rows_are_admitted_only_while_alerts_are_on()
    {
        Assert.True(NotifyAlerts.AdmitsNew(true));
        Assert.False(NotifyAlerts.AdmitsNew(false));
    }

    // ---- click routing ------------------------------------------------------------------

    private static NotifyPanelHit.Target Resolve(Vector2 mouse)
        => NotifyPanelHit.Resolve(panelOpen: true, panelVisible: true, hasPanelRect: true,
            mouse, ChipMin, ChipMax, hasChip: true, PanelMin, PanelMax,
            hasToggleRect: true, ToggleMin, ToggleMax);

    [Fact]
    public void A_click_on_the_switch_is_its_own_target_and_is_swallowed_but_does_not_dismiss()
    {
        var target = Resolve(MidToggle);
        Assert.Equal(NotifyPanelHit.Target.Toggle, target);
        Assert.True(NotifyPanelHit.SwallowsClick(target));   // the app underneath must not react
        Assert.False(NotifyPanelHit.DismissesPanel(target)); // …and the panel stays open
    }

    [Fact]
    public void The_switch_edges_count_as_the_switch()
    {
        foreach (var p in new[] { ToggleMin, new Vector2(ToggleMax.X, ToggleMin.Y), ToggleMax, new Vector2(ToggleMin.X, ToggleMax.Y) })
            Assert.Equal(NotifyPanelHit.Target.Toggle, Resolve(p));
    }

    [Fact]
    public void Any_other_panel_click_still_dismisses_the_panel()
    {
        var target = Resolve(MidPanel);
        Assert.Equal(NotifyPanelHit.Target.Panel, target);
        Assert.True(NotifyPanelHit.SwallowsClick(target));
        Assert.True(NotifyPanelHit.DismissesPanel(target));
    }

    [Fact]
    public void The_notification_chip_still_wins_over_the_switch()
    {
        // The chip sits in the bar above the panel header; it keeps priority over everything.
        var chipCentre = (ChipMin + ChipMax) * 0.5f;
        Assert.Equal(NotifyPanelHit.Target.Chip, Resolve(chipCentre));
    }

    [Fact]
    public void A_switch_rect_that_was_not_drawn_leaves_the_panel_click_alone()
    {
        // Without a laid-out switch rect (hasToggleRect false) a click there is a plain panel
        // click: it must still dismiss the panel (never become a phantom toggle).
        var target = NotifyPanelHit.Resolve(panelOpen: true, panelVisible: true, hasPanelRect: true,
            MidToggle, ChipMin, ChipMax, hasChip: true, PanelMin, PanelMax);
        Assert.Equal(NotifyPanelHit.Target.Panel, target);
    }

    [Fact]
    public void A_closed_panel_never_resolves_to_the_switch()
    {
        var target = NotifyPanelHit.Resolve(panelOpen: false, panelVisible: true, hasPanelRect: true,
            MidToggle, ChipMin, ChipMax, hasChip: true, PanelMin, PanelMax,
            hasToggleRect: true, ToggleMin, ToggleMax);
        Assert.Equal(NotifyPanelHit.Target.Underneath, target);
    }

    [Fact]
    public void The_switch_is_safe_from_the_outside_close_rule()
    {
        Assert.True(NotifyPanelHit.IsSafeFromOutsideClose(panelOpen: true, MidToggle,
            PanelMin, PanelMax, ChipMin, ChipMax, hasChip: true,
            hasToggleRect: true, ToggleMin, ToggleMax));
    }

    [Fact]
    public void The_panel_resolution_with_and_without_a_toggle_is_total()
    {
        foreach (var open in new[] { true, false })
        foreach (var hasToggle in new[] { true, false })
        foreach (var mouse in new[] { MidPanel, MidToggle, (ChipMin + ChipMax) * 0.5f, new Vector2(200f, 300f) })
        {
            var target = NotifyPanelHit.Resolve(open, panelVisible: true, hasPanelRect: true,
                mouse, ChipMin, ChipMax, hasChip: true, PanelMin, PanelMax,
                hasToggleRect: hasToggle, ToggleMin, ToggleMax);
            Assert.True(Enum.IsDefined(target), $"({open},{hasToggle},{mouse}) -> {target}");
        }
    }

    // ---- profile-picture bubble ----------------------------------------------------------

    /// <summary>The panel's avatar bubble: top-right, the ProfileAvatarCache.BubbleRect geometry
    /// (12*scale from the panel right = 760, inside the header) — clear of both the chip and the switch.</summary>
    private static readonly Vector2 AvMin = new(720f, 40f);
    private static readonly Vector2 AvMax = new(748f, 68f);
    private static readonly Vector2 MidAvatar = new(734f, 54f);

    private static NotifyPanelHit.Target ResolveAv(Vector2 mouse, bool hasAvatar = true)
        => NotifyPanelHit.Resolve(panelOpen: true, panelVisible: true, hasPanelRect: true,
            mouse, ChipMin, ChipMax, hasChip: true, PanelMin, PanelMax,
            hasToggleRect: true, ToggleMin, ToggleMax,
            hasAvatarRect: hasAvatar, AvMin, AvMax);

    [Fact]
    public void A_click_on_the_avatar_bubble_is_its_own_target_and_opens_the_profile_card()
    {
        var target = ResolveAv(MidAvatar);
        Assert.Equal(NotifyPanelHit.Target.Avatar, target);
        Assert.True(NotifyPanelHit.SwallowsClick(target));   // the app underneath must not react
        Assert.False(NotifyPanelHit.DismissesPanel(target)); // …and the panel stays open
    }

    [Fact]
    public void An_avatar_rect_that_was_not_drawn_leaves_a_plain_panel_click()
    {
        var target = ResolveAv(MidAvatar, hasAvatar: false);
        Assert.Equal(NotifyPanelHit.Target.Panel, target);
    }

    [Fact]
    public void The_chip_wins_over_the_avatar_bubble()
    {
        Assert.Equal(NotifyPanelHit.Target.Chip, ResolveAv((ChipMin + ChipMax) * 0.5f));
    }

    [Fact]
    public void The_avatar_bubble_sits_clear_of_the_switch_and_chip()
    {
        // Declared geometry sanity: no overlap with the toggle rect or the chip.
        Assert.False(AvMin.X < ToggleMax.X && AvMax.X > ToggleMin.X && AvMin.Y < ToggleMax.Y && AvMax.Y > ToggleMin.Y);
        Assert.False(AvMin.X < ChipMax.X && AvMax.X > ChipMin.X && AvMin.Y < ChipMax.Y && AvMax.Y > ChipMin.Y);
    }

    // ---- notification rows -----------------------------------------------------------------

    /// <summary>Two notification rows filling the panel's body, index-aligned (as DrawNotificationsPanel
    /// records them): the row rects span the panel width, stacked from the header down.</summary>
    private static readonly Vector2 Row0Min = new(560f, 80f);
    private static readonly Vector2 Row0Max = new(755f, 130f);
    private static readonly Vector2 Row1Min = new(560f, 130f);
    private static readonly Vector2 Row1Max = new(755f, 180f);

    private static NotifyPanelHit.Target ResolveRows(Vector2 mouse, bool hasRows = true)
    {
        var mins = hasRows ? new[] { Row0Min, Row1Min } : Array.Empty<Vector2>();
        var maxs = hasRows ? new[] { Row0Max, Row1Max } : Array.Empty<Vector2>();
        return NotifyPanelHit.Resolve(panelOpen: true, panelVisible: true, hasPanelRect: true,
            mouse, ChipMin, ChipMax, hasChip: true, PanelMin, PanelMax,
            hasToggleRect: true, ToggleMin, ToggleMax,
            hasAvatarRect: true, AvMin, AvMax,
            mins, maxs);
    }

    [Fact]
    public void A_click_on_a_notification_row_is_its_own_target_and_fires_but_does_not_dismiss()
    {
        var target = ResolveRows(new(650f, 100f));
        Assert.Equal(NotifyPanelHit.Target.Row, target);
        Assert.True(NotifyPanelHit.SwallowsClick(target));   // the app underneath must not react
        Assert.False(NotifyPanelHit.DismissesPanel(target)); // …and the panel stays open
    }

    [Fact]
    public void RowIndex_names_the_row_the_click_lands_on()
    {
        var mins = new[] { Row0Min, Row1Min };
        var maxs = new[] { Row0Max, Row1Max };
        Assert.Equal(0, NotifyPanelHit.RowIndex(new(650f, 100f), mins, maxs));
        Assert.Equal(1, NotifyPanelHit.RowIndex(new(650f, 150f), mins, maxs));
        // Adjacent rows share an edge; a point on row 0's bottom edge still hits row 0.
        Assert.Equal(0, NotifyPanelHit.RowIndex(new(650f, 129.5f), mins, maxs));
        // Outside both rows but inside the panel: a plain panel click.
        Assert.Equal(-1, NotifyPanelHit.RowIndex(new(650f, 400f), mins, maxs));
        // Misaligned lists: rows past the shorter list's end are never hittable.
        Assert.Equal(-1, NotifyPanelHit.RowIndex(new(650f, 150f), mins, new[] { Row0Max }));
    }

    [Fact]
    public void A_row_rect_that_was_not_recorded_leaves_a_plain_panel_click()
    {
        Assert.Equal(NotifyPanelHit.Target.Panel, ResolveRows(new(650f, 100f), hasRows: false));
    }

    [Fact]
    public void Rows_are_tested_after_the_specials_but_before_the_panel()
    {
        // Precedence stays total: chip > toggle > avatar > row > panel > outside.
        Assert.Equal(NotifyPanelHit.Target.Row, ResolveRows(new(650f, 100f)));
        Assert.Equal(NotifyPanelHit.Target.Avatar, ResolveRows(MidAvatar));
        Assert.Equal(NotifyPanelHit.Target.Toggle, ResolveRows(MidToggle));
    }

    [Fact]
    public void The_row_routing_composes_through_the_header_route_to_the_same_target()
    {
        var mins = new[] { Row0Min, Row1Min };
        var maxs = new[] { Row0Max, Row1Max };
        var target = HeaderClickRouting.Resolve(
            panelOpen: true, panelVisible: true, hasPanelRect: true,
            new(650f, 100f), ChipMin, ChipMax, hasChip: true, PanelMin, PanelMax,
            slots: Array.Empty<AppHeader.Slot>(), visibleCount: 0,
            hasToggleRect: true, ToggleMin, ToggleMax,
            hasAvatarRect: true, AvMin, AvMax, mins, maxs);
        Assert.Equal(HeaderClickRouting.Target.Row, target);
        Assert.True(HeaderClickRouting.SwallowsClick(target));
        Assert.Equal(1, HeaderClickRouting.ResolveRow(target, new(650f, 150f), mins, maxs));
        Assert.Equal(-1, HeaderClickRouting.ResolveRow(HeaderClickRouting.Target.Panel, new(650f, 100f), mins, maxs));
    }

    [Fact]
    public void The_toggle_pill_geometry_sits_inside_the_panel_header()
    {
        // [pill] [label]: the pill is height*1.75 wide at the left pad; the label widens the
        // hit rect to the right by a gap plus the measured width.
        var (min, max) = NotifyPanelHit.ToggleRect(PanelMin, y: 52f, scale: 1f, pad: 12f, labelWidth: 30f);
        Assert.Equal(PanelMin.X + 12f, min.X, 3);
        Assert.Equal(52f, min.Y, 3);
        Assert.Equal(16f * 1.75f + 8f + 30f, max.X - min.X, 3);
        Assert.Equal(16f, max.Y - min.Y, 3);
        // No label: the hit rect is the pill alone.
        var (min2, max2) = NotifyPanelHit.ToggleRect(PanelMin, y: 52f, scale: 1f, pad: 12f, labelWidth: 0f);
        Assert.Equal(16f * 1.75f, max2.X - min2.X, 3);
    }
}
