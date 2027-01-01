using System.Numerics;
using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// Click routing for the status bar's slide-out notifications panel. The panel is a foreground
/// draw-list overlay with no ImGui window, so every click on it used to fall through to the
/// tablet shell (which closed the open app) and to the app's widgets. These tests pin the
/// user's rules: a click ON the open panel is swallowed and dismisses the panel only, a click on
/// the chip still toggles, anything else dismisses the panel and behaves as before, and a closed
/// panel leaves every click to the app.
///
/// The geometry is the real panel layout: docked to the screen's right edge, ~1/4 screen wide,
/// full screen height, and the chip sitting at the top-right over the panel's header.
/// </summary>
public class NotifyPanelHitTests
{
    private static readonly Vector2 ChipMin = new(700f, 4f);
    private static readonly Vector2 ChipMax = new(740f, 29f);
    private static readonly Vector2 PanelMin = new(555f, 30f);
    private static readonly Vector2 PanelMax = new(760f, 520f);

    /// <summary>A point well inside the panel, far from the chip and from every edge.</summary>
    private static readonly Vector2 MidPanel = new(650f, 300f);
    /// <summary>A point on the strip left of the panel: the tablet's "outside the app window" area.</summary>
    private static readonly Vector2 LeftStrip = new(200f, 300f);
    private static readonly Vector2 MidChip = new(720f, 16f);

    private static NotifyPanelHit.Target Resolve(Vector2 mouse, bool panelOpen = true) =>
        NotifyPanelHit.Resolve(panelOpen, panelVisible: panelOpen, hasPanelRect: true,
            mouse, ChipMin, ChipMax, hasChip: true, PanelMin, PanelMax);

    [Fact]
    public void A_click_inside_the_open_panel_is_swallowed()
    {
        var target = Resolve(MidPanel);
        Assert.Equal(NotifyPanelHit.Target.Panel, target);
        Assert.True(NotifyPanelHit.SwallowsClick(target));
    }

    [Fact]
    public void The_panel_edges_are_swallowed_too()
    {
        // Inclusive rect: the mouse exactly on the panel's left/right/top/bottom edge must not
        // leak through onto the app (the panel's own rounded corner is still the panel).
        foreach (var p in new[] { PanelMin, new Vector2(PanelMax.X, PanelMin.Y), PanelMax, new Vector2(PanelMin.X, PanelMax.Y) })
        {
            var target = Resolve(p);
            Assert.Equal(NotifyPanelHit.Target.Panel, target);
            Assert.True(NotifyPanelHit.SwallowsClick(target));
        }
    }

    [Fact]
    public void The_chip_over_the_panel_keeps_its_toggle()
    {
        // The chip sits above the panel header in draw order and overlaps the panel rect; it
        // must be resolved as the chip (toggle), not swallowed as the panel.
        Assert.Equal(NotifyPanelHit.Target.Chip, Resolve(MidChip));
        Assert.Equal(NotifyPanelHit.Target.Chip, Resolve(ChipMin));
        Assert.Equal(NotifyPanelHit.Target.Chip, Resolve(ChipMax));
        Assert.False(NotifyPanelHit.SwallowsClick(NotifyPanelHit.Target.Chip));
    }

    [Fact]
    public void A_click_outside_the_open_panel_dismisses_it_but_is_not_swallowed()
    {
        // The left strip / app area: the panel dismisses, the click is NOT swallowed — the app
        // and the shell's outside-the-card close behave exactly as they do without a panel.
        var target = Resolve(LeftStrip);
        Assert.Equal(NotifyPanelHit.Target.Outside, target);
        Assert.False(NotifyPanelHit.SwallowsClick(target));
    }

    [Fact]
    public void A_closed_panel_leaves_every_click_to_the_app()
    {
        Assert.Equal(NotifyPanelHit.Target.Underneath, Resolve(MidPanel, panelOpen: false));
        Assert.Equal(NotifyPanelHit.Target.Underneath, Resolve(LeftStrip, panelOpen: false));
    }

    [Fact]
    public void The_chip_still_toggles_while_the_panel_is_closed()
    {
        Assert.Equal(NotifyPanelHit.Target.Chip, Resolve(MidChip, panelOpen: false));
    }

    [Fact]
    public void An_unlaid_out_panel_never_swallows_a_click()
    {
        // Before the panel has been positioned this frame its rect is still at the origin: a
        // click at the origin must not be eaten by a zero rect.
        var target = NotifyPanelHit.Resolve(panelOpen: true, panelVisible: true, hasPanelRect: false,
            mouse: Vector2.Zero, ChipMin, ChipMax, hasChip: true, Vector2.Zero, Vector2.Zero);
        Assert.Equal(NotifyPanelHit.Target.Outside, target);
    }

    [Fact]
    public void A_panel_closed_but_still_sliding_out_never_swallows_a_click()
    {
        // BubbleOpen=false with the panel still fading out: the click dismisses nothing (it is
        // already dismissing) and belongs to the app underneath.
        var target = NotifyPanelHit.Resolve(panelOpen: false, panelVisible: true, hasPanelRect: true,
            mouse: MidPanel, ChipMin, ChipMax, hasChip: true, PanelMin, PanelMax);
        Assert.Equal(NotifyPanelHit.Target.Underneath, target);
    }

    [Fact]
    public void A_sliding_in_panel_that_is_open_swallows_its_clicks()
    {
        // BubbleOpen=true while the panel is still easing in: the panel is on screen and owns the
        // click (swallow the panel rect, dismiss on outside).
        Assert.Equal(NotifyPanelHit.Target.Panel,
            NotifyPanelHit.Resolve(panelOpen: true, panelVisible: true, hasPanelRect: true,
                MidPanel, ChipMin, ChipMax, hasChip: true, PanelMin, PanelMax));
    }

    [Fact]
    public void A_strip_click_off_the_panel_is_not_swallowed()
    {
        // Anything that is not a panel click keeps the old behaviour: the strip closes the app.
        Assert.False(NotifyPanelHit.SwallowsClick(Resolve(LeftStrip)));
    }

    [Fact]
    public void Every_combination_resolves_to_a_defined_target()
    {
        foreach (var open in new[] { true, false })
        foreach (var visible in new[] { true, false })
        foreach (var rect in new[] { true, false })
        foreach (var hasChip in new[] { true, false })
        {
            foreach (var mouse in new[] { MidPanel, MidChip, LeftStrip, Vector2.Zero })
            {
                var target = NotifyPanelHit.Resolve(open, visible, rect, mouse, ChipMin, ChipMax, hasChip, PanelMin, PanelMax);
                Assert.True(Enum.IsDefined(target), $"({open},{visible},{rect},{hasChip},{mouse}) -> {target}");
            }
        }
    }

    // ---- Safe zones for the shell's "click outside the app window closes the app" rule --------
    //
    // The status bar sits ABOVE the app card: its chip row lies inside the shell's outside-the-
    // card strip. Without a safe zone, clicking the notifications chip to open the panel fired
    // CloseApp in the same frame (the persistent bug). The chip is always safe; the panel's
    // DOCKED rect is safe while the panel is open (BubbleOpen), so the shell's close test never
    // depends on the one-frame-behind swallow relay or on the slide animation.

    [Fact]
    public void The_notifications_chip_is_safe_from_the_outside_close_rule()
    {
        // Chip click while the panel is CLOSED (the click that opens it): the chip is in the
        // strip above the app card, and its click must toggle the panel — never CloseApp.
        Assert.True(NotifyPanelHit.IsSafeFromOutsideClose(panelOpen: false, MidChip,
            PanelMin, PanelMax, ChipMin, ChipMax, hasChip: true));
        Assert.True(NotifyPanelHit.IsSafeFromOutsideClose(panelOpen: true, MidChip,
            PanelMin, PanelMax, ChipMin, ChipMax, hasChip: true));
        // Inclusive edges: the chip's own rect is fully safe.
        Assert.True(NotifyPanelHit.IsSafeFromOutsideClose(false, ChipMin, PanelMin, PanelMax, ChipMin, ChipMax, true));
        Assert.True(NotifyPanelHit.IsSafeFromOutsideClose(false, ChipMax, PanelMin, PanelMax, ChipMin, ChipMax, true));
    }

    [Fact]
    public void The_open_panels_docked_rect_is_safe_from_the_outside_close_rule()
    {
        // A click on the panel (which spans the full screen height over the right edge, part of
        // it in the strip around the app card) dismisses the panel and must not CloseApp.
        Assert.True(NotifyPanelHit.IsSafeFromOutsideClose(panelOpen: true, MidPanel,
            PanelMin, PanelMax, ChipMin, ChipMax, hasChip: true));
        Assert.True(NotifyPanelHit.IsSafeFromOutsideClose(true, PanelMin, PanelMin, PanelMax, ChipMin, ChipMax, true));
        Assert.True(NotifyPanelHit.IsSafeFromOutsideClose(true, PanelMax, PanelMin, PanelMax, ChipMin, ChipMax, true));
    }

    [Fact]
    public void A_closed_panel_leaves_the_strip_close_untouched()
    {
        // Panel closed: the docked rect is NOT a safe zone (the close rule behaves exactly as
        // before), only the chip is.
        Assert.False(NotifyPanelHit.IsSafeFromOutsideClose(panelOpen: false, MidPanel,
            PanelMin, PanelMax, ChipMin, ChipMax, hasChip: true));
        Assert.False(NotifyPanelHit.IsSafeFromOutsideClose(false, LeftStrip,
            PanelMin, PanelMax, ChipMin, ChipMax, hasChip: true));
    }

    [Fact]
    public void A_strip_click_off_the_chip_and_panel_still_closes_the_app()
    {
        // Anything outside the chip and the open panel keeps the user's close rule.
        Assert.False(NotifyPanelHit.IsSafeFromOutsideClose(panelOpen: true, LeftStrip,
            PanelMin, PanelMax, ChipMin, ChipMax, hasChip: true));
        Assert.False(NotifyPanelHit.IsSafeFromOutsideClose(true, new Vector2(PanelMin.X - 1f, 300f),
            PanelMin, PanelMax, ChipMin, ChipMax, hasChip: true));
    }

    [Fact]
    public void No_chip_drawn_means_no_chip_safe_zone()
    {
        Assert.False(NotifyPanelHit.IsSafeFromOutsideClose(false, MidChip,
            PanelMin, PanelMax, Vector2.Zero, Vector2.Zero, hasChip: false));
    }

    [Fact]
    public void The_docked_rect_is_the_panels_rest_geometry()
    {
        // Full screen height, docked to the right edge, ~1/4 screen wide (min 180*scale), inset
        // 6*scale from the right — the same numbers StatusBar.DrawNotificationsPanel eases to.
        var min = new Vector2(20f, 30f);
        var max = new Vector2(980f, 700f); // 960 wide
        var (dMin, dMax) = NotifyPanelHit.DockedRect(hasBounds: true, min, max, width: 900f, scale: 1f);
        Assert.Equal(980f - 240f - 6f, dMin.X, 3);
        Assert.Equal(min.Y, dMin.Y, 3);
        Assert.Equal(max.X, dMax.X, 3);
        Assert.Equal(max.Y, dMax.Y, 3);
        // Narrow screens: the 180*scale floor wins over the 25% width.
        var (nMin, _) = NotifyPanelHit.DockedRect(true, new Vector2(0f, 0f), new Vector2(400f, 600f), 400f, 1f);
        Assert.Equal(400f - 180f - 6f, nMin.X, 3);
        // No bounds: falls back to the passed width for the 25% measure (max(180*scale, 25%)).
        var (uMin, _) = NotifyPanelHit.DockedRect(false, new Vector2(0f, 0f), new Vector2(0f, 0f), 800f, 2f);
        Assert.Equal(0f - 360f - 12f, uMin.X, 3);
    }
}
