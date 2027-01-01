namespace WardrobeBridge.Security;

/// <summary>
/// Which of the tablet's three visible states Draw() must paint this frame. Pure and testable
/// because the precedence is not obvious from the flags alone and getting it wrong is silent:
/// the state is drawn from <c>_config.TabletOpen</c> / <c>_config.TabletMinimized</c> plus the
/// zoom phase, and a mis-ordered branch reads as "minimise does nothing" — the flag flips, the
/// shrink completes, and the full tablet simply stays on screen.
///
/// Invariants that make the ordering safe:
///  - A shrink in flight always paints the tablet in the animating rect; the flag-driven state
///    (mini device) only takes over once the zoom reports Done, so the window never pops from
///    full tablet to mini mid-shrink.
///  - The mini device outranks a grow in flight. Every un-minimise trigger clears
///    <c>TabletMinimized</c> before it starts the grow, so a grow can never compete with a live
///    minimised flag; an Idle frame with the flag still set is the steady state the shrink's
///    Done frame hands over to.
/// </summary>
public enum TabletDrawMode
{
    /// <summary>Nothing to paint: the tablet is closed and not animating.</summary>
    Nothing,
    /// <summary>The collapsed mini device (phone or tablet shaped).</summary>
    MiniDevice,
    /// <summary>The full tablet window, steady state.</summary>
    Tablet,
    /// <summary>The tablet window mid-transition, placed at the zoom's animating rect.</summary>
    TabletZoom,
}

public static class TabletDraw
{
    /// <summary>
    /// The state to paint for this frame.
    /// <paramref name="zooming"/> is true while a zoom phase (growing or shrinking) is active;
    /// <paramref name="zoomDone"/> is the zoom's Done flag, ignored when not zooming (a Done
    /// zoom is consumed by the caller as it becomes Idle, so this method only needs to know the
    /// transition is still running).
    /// </summary>
    public static TabletDrawMode Decide(bool open, bool minimized, bool zooming, bool zoomDone)
    {
        var active = zooming && !zoomDone;

        if (active)
        {
            // Still animating: the shrink paints the tablet folding into the mini's rect and
            // the grow paints it unfolding from it. If the tablet was closed there is nothing
            // to animate (the close cases return early before this point, matching the caller).
            if (!open)
                return TabletDrawMode.Nothing;

            // Minimised outranks a grow in flight: every un-minimise trigger clears the flag
            // BEFORE it starts growing, so a grow can never compete with a live minimised flag.
            // If a trigger ever forgets, the flag is the user's actual state, so the mini
            // device must win rather than the tablet growing while the flag says collapsed.
            return minimized ? TabletDrawMode.MiniDevice : TabletDrawMode.TabletZoom;
        }

        if (!open)
            return TabletDrawMode.Nothing;

        // Idle: the steady state the shrink's Done frame hands over to. Minimised stays the
        // mini device (a restored config or the frame after a shrink completed); otherwise the
        // full tablet.
        return minimized ? TabletDrawMode.MiniDevice : TabletDrawMode.Tablet;
    }
}
