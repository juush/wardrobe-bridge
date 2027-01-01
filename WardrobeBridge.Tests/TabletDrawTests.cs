using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// The tablet's draw-state precedence: which of the three visible states (full tablet, zooming
/// tablet, mini device) a frame must paint from (TabletOpen, TabletMinimized, zoom phase).
///
/// Regression guard for the 01 Jan 2026 bug where minimise looked dead on both shapes: the zoom
/// rework dropped the "minimised -> DrawMinimizedBar" branch, so the flag flipped, the shrink
/// completed, and the full tablet simply stayed on screen. The ordering below is what was
/// missing, so each case is pinned here rather than trusted to branch order in Draw().
/// </summary>
public class TabletDrawTests
{
    [Fact]
    public void Closed_and_idle_paints_nothing()
    {
        Assert.Equal(TabletDrawMode.Nothing, TabletDraw.Decide(open: false, minimized: false, zooming: false, zoomDone: false));
    }

    [Fact]
    public void Open_and_idle_paints_the_tablet()
    {
        Assert.Equal(TabletDrawMode.Tablet, TabletDraw.Decide(open: true, minimized: false, zooming: false, zoomDone: false));
    }

    [Fact]
    public void Minimised_and_idle_paints_the_mini_device()
    {
        // THE regression: after the shrink's Done frame the flags are Open=true,
        // Minimized=true, Idle — the mini device must be what gets painted, not the tablet.
        Assert.Equal(TabletDrawMode.MiniDevice, TabletDraw.Decide(open: true, minimized: true, zooming: false, zoomDone: false));
    }

    [Fact]
    public void A_running_grow_paints_the_tablet_at_the_animating_rect()
    {
        // A grow in flight paints the tablet mid-transition; the flag-driven state only takes
        // over once Done. (The shrinking case is covered below: the minimised flag is already
        // set when the shrink starts, so the flag outranks the transition.)
        Assert.Equal(TabletDrawMode.TabletZoom, TabletDraw.Decide(open: true, minimized: false, zooming: true, zoomDone: false));
    }

    [Fact]
    public void A_running_shrink_is_drawn_by_the_shrink_phase_not_this_decision()
    {
        // Minimising sets TabletMinimized immediately (the flag is the end state), so the
        // minimised flag is live for the whole shrink. Draw() handles the shrinking phase
        // before consulting Decide, which is why this reports the mini device here: the
        // decision alone can never tell a shrink from a steady minimised tablet.
        Assert.Equal(TabletDrawMode.MiniDevice, TabletDraw.Decide(open: true, minimized: true, zooming: true, zoomDone: false));
    }

    [Fact]
    public void Mini_device_outranks_a_grow_in_flight()
    {
        // Un-minimise triggers clear the flag BEFORE starting the grow, so this combination is
        // not reachable in practice — but if a trigger ever forgets, the mini device must win
        // (the flag is the user's actual state) rather than the tablet growing while hidden.
        Assert.Equal(
            TabletDrawMode.MiniDevice,
            TabletDraw.Decide(open: true, minimized: true, zooming: true, zoomDone: false));
    }

    [Fact]
    public void A_done_zoom_falls_back_to_the_flag_driven_state()
    {
        // Done is consumed by the caller as it goes Idle; passing it here must give the same
        // answer as the steady state the Done frame hands over to.
        Assert.Equal(TabletDrawMode.MiniDevice, TabletDraw.Decide(open: true, minimized: true, zooming: true, zoomDone: true));
        Assert.Equal(TabletDrawMode.Tablet, TabletDraw.Decide(open: true, minimized: false, zooming: true, zoomDone: true));
    }

    [Fact]
    public void A_zoom_with_the_tablet_closed_paints_nothing()
    {
        Assert.Equal(TabletDrawMode.Nothing, TabletDraw.Decide(open: false, minimized: false, zooming: true, zoomDone: false));
    }

    [Fact]
    public void Every_flag_combination_maps_to_a_defined_state()
    {
        foreach (var open in new[] { true, false })
        foreach (var minimized in new[] { true, false })
        foreach (var zooming in new[] { true, false })
        foreach (var done in new[] { true, false })
        {
            var mode = TabletDraw.Decide(open, minimized, zooming, done);
            Assert.True(Enum.IsDefined(mode), $"({open},{minimized},{zooming},{done}) -> {mode}");
        }
    }
}
