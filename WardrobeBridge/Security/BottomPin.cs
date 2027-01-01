using System;

namespace WardrobeBridge.Security;

/// <summary>
/// Pure decision rules for the chat view's bottom-follow ("stick to the newest message")
/// behaviour. The chat is a plain ImGui scroll child whose Y is driven by us (SetScrollY), so
/// "auto-scroll to the bottom" has to be a decision made every frame from the scroll position
/// and the user's input — not a one-shot set.
///
/// The bug these rules exist to fix: the pin was unconditional. A fresh-open pin (a few frames
/// of forced bottom to cover a recreated child whose SetScrollY does not stick) was armed on
/// every draw by a "peer changed" test that never fires again, but the *latch* was re-measured
/// as "am I near the bottom?" AFTER the pin had already put the view there — so the latch could
/// never fall, and a mouse wheel upward was overwritten in the same frame by the next SetScrollY.
/// The chat was hard-locked to the bottom (the popped-out float, which never re-arms the pin and
/// therefore only ever re-measured, was the worst case).
///
/// The rules, split so they are unit-testable without ImGui:
///  - <see cref="WheelUp"/>: the user scrolled the history up this frame. A wheel-up ALWAYS
///    unlocks the follow — it outranks the pin, the latch and the fresh-open pin alike.
///  - <see cref="WheelDown"/>: the user scrolled down; the follow re-attaches only once the
///    view actually reaches the bottom (the latch test below does that), so this only serves
///    to stop a wheel-down from being misread as an up-scroll.
///  - <see cref="StickThisFrame"/>: whether this frame should write SetScrollY(bottom). An
///    armed fresh-open pin (frames left &gt; 0) pins unconditionally; otherwise the latch
///    decides, and the latch is only re-measured on settled frames so the transient geometry of
///    an arrival animation can never read as "the user scrolled up".
///  - <see cref="MeasureLatch"/>: the re-measurement itself (near-bottom test), only allowed on
///    settled frames and only when nothing is forcing the view.
/// </summary>
public static class BottomPin
{
    /// <summary>Distances in pixels: within this of the bottom counts as "at the bottom".</summary>
    public const float NearBottomSlack = 2f;

    /// <summary>True when the frame's vertical wheel input scrolled the history UP (content
    /// moves down / the view moves toward older messages). ImGui's Io.MouseWheel is positive
    /// when the wheel is rolled away from the user (up), which is exactly an up-scroll.</summary>
    public static bool WheelUp(float wheelDelta) => wheelDelta > 0f;

    /// <summary>True when the frame's vertical wheel input scrolled DOWN (toward the newest
    /// message).</summary>
    public static bool WheelDown(float wheelDelta) => wheelDelta < 0f;

    /// <summary>Whether this frame pins the scroll to the bottom.
    /// <paramref name="armedFrames"/> is the remaining fresh-open pin frames (see
    /// <see cref="ArmFrames"/>); <paramref name="latch"/> is the persisted follow state;
    /// <paramref name="wheelDelta"/> is this frame's vertical wheel input (0 when none).
    /// A wheel-up wins over everything: the user's scroll must never be fought.</summary>
    public static bool StickThisFrame(int armedFrames, bool latch, float wheelDelta)
    {
        if (WheelUp(wheelDelta))
            return false;
        if (armedFrames > 0)
            return true;
        return latch;
    }

    /// <summary>Whether the latch may be re-measured from the live scroll position this frame.
    /// Only on a settled frame (no arrival animation in flight: the geometry is transient and
    /// would misread as "scrolled up"), never while a fresh-open pin is forcing the view, and
    /// never on a frame the user is scrolling (their input decides the latch, not the pixel
    /// position it lands on mid-wheel).</summary>
    public static bool MeasureLatch(bool pinned, bool settled, float wheelDelta)
        => !pinned && settled && Math.Abs(wheelDelta) < 1e-6f;

    /// <summary>The latched follow state after a frame: a wheel-up always unlocks; otherwise the
    /// latch is kept unless it was allowed to re-measure this frame (then the live
    /// near-bottom test decides).</summary>
    public static bool NextLatch(bool latch, bool mayMeasure, bool nearBottom, float wheelDelta)
    {
        if (WheelUp(wheelDelta))
            return false;
        if (mayMeasure)
            return nearBottom;
        return latch;
    }

    /// <summary>Near-bottom test on the live scroll position: within <see cref="NearBottomSlack"/>
    /// of the scroll maximum. A negative max (content shorter than the view) counts as at the
    /// bottom.</summary>
    public static bool NearBottom(float scrollY, float scrollMaxY, float scale = 1f)
        => scrollY >= scrollMaxY - NearBottomSlack * (scale <= 0f ? 1f : scale);

    /// <summary>How many frames a fresh-open / new-arrival pin stays armed. Coverage for a
    /// freshly (re)created chat child whose SetScrollY does not stick on the first frame; the
    /// pin is consumed one frame per drawn frame.</summary>
    public const int ArmFrames = 4;

    /// <summary>True when an arrival (a new message id) should re-arm the pin: only when the
    /// conversation's newest visible id actually changed since the last frame. A steady-state
    /// redraw must never re-arm, or the pin would fight the user's scroll forever.</summary>
    public static bool ShouldArmOnArrival(string? lastSeenNewestId, string? newestId)
        => !string.Equals(lastSeenNewestId, newestId, StringComparison.Ordinal);
}
