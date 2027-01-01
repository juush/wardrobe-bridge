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
}
