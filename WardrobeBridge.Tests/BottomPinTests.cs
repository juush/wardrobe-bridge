using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// Rules for the chat view's bottom-follow: the popped-out float's scroll was hard-locked at
/// the bottom because the pin and the latch were shared with the tablet chat and never yielded
/// to a wheel-up. These tests pin the decision table (pure: no ImGui, no game assemblies).
/// </summary>
public class BottomPinTests
{
    [Fact]
    public void WheelUp_OutranksAnArmedPin()
    {
        // A brand-new child is pinned for a few frames so its first SetScrollY sticks — but as
        // soon as the user wheels up, the pin must yield (this is the reported lock).
        Assert.False(BottomPin.StickThisFrame(armedFrames: 4, latch: true, wheelDelta: 0.1f));
    }

    [Fact]
    public void WheelUp_OutranksTheLatch()
    {
        Assert.False(BottomPin.StickThisFrame(armedFrames: 0, latch: true, wheelDelta: 1f));
    }

    [Fact]
    public void ArmedPin_Sticks_WhenNoWheel()
    {
        Assert.True(BottomPin.StickThisFrame(armedFrames: 1, latch: false, wheelDelta: 0f));
    }

    [Fact]
    public void Latch_Governs_WhenNoPin()
    {
        Assert.True(BottomPin.StickThisFrame(armedFrames: 0, latch: true, wheelDelta: 0f));
        Assert.False(BottomPin.StickThisFrame(armedFrames: 0, latch: false, wheelDelta: 0f));
    }

    [Fact]
    public void WheelDown_DoesNotBlockTheLatch()
    {
        // Scrolling down keeps the follow (it re-attaches when the view reaches the bottom);
        // only an UP scroll unlocks.
        Assert.True(BottomPin.StickThisFrame(armedFrames: 0, latch: true, wheelDelta: -0.5f));
        Assert.False(BottomPin.StickThisFrame(armedFrames: 0, latch: false, wheelDelta: -0.5f));
    }

    [Fact]
    public void WheelUp_UnlocksTheLatch_Permanently()
    {
        Assert.False(BottomPin.NextLatch(latch: true, mayMeasure: false, nearBottom: false, wheelDelta: 0.4f));
        // The next idle frame keeps the unlocked state even though nothing was re-measured.
        Assert.False(BottomPin.NextLatch(latch: false, mayMeasure: false, nearBottom: true, wheelDelta: 0f));
    }

    [Fact]
    public void Latch_SetsBack_WhenTheViewReachesTheBottom()
    {
        // Measured on the live scroll position on a settled, idle frame.
        var mayMeasure = BottomPin.MeasureLatch(pinned: false, settled: true, wheelDelta: 0f);
        Assert.True(mayMeasure);
        Assert.True(BottomPin.NextLatch(latch: false, mayMeasure, nearBottom: BottomPin.NearBottom(200f, 200.5f), wheelDelta: 0f));
        Assert.False(BottomPin.NextLatch(latch: false, mayMeasure, nearBottom: BottomPin.NearBottom(10f, 200f), wheelDelta: 0f));
    }

    [Fact]
    public void Latch_IsNotRemeasured_MidAnimationOrWhileForcingOrScrolling()
    {
        // Mid-arrival the geometry is transient: a "scrolled up" read would unlock the follow
        // wrongly. A pin-forcing frame likewise (the view is at the bottom because we put it
        // there, not because the user is there). And the wheel frame must not re-measure: the
        // pixel position it lands on is mid-wheel.
        Assert.False(BottomPin.MeasureLatch(pinned: false, settled: false, wheelDelta: 0f));
        Assert.False(BottomPin.MeasureLatch(pinned: true, settled: true, wheelDelta: 0f));
        Assert.False(BottomPin.MeasureLatch(pinned: false, settled: true, wheelDelta: 0.2f));
        Assert.False(BottomPin.MeasureLatch(pinned: false, settled: true, wheelDelta: -0.2f));
    }

    [Fact]
    public void Latch_Holds_AcrossGrowth_WhenSettledIsFalse()
    {
        // An arrival frame: settled=false, so the latch is untouched (kept glued).
        var mayMeasure = BottomPin.MeasureLatch(pinned: false, settled: false, wheelDelta: 0f);
        Assert.False(mayMeasure);
        Assert.True(BottomPin.NextLatch(latch: true, mayMeasure, nearBottom: false, wheelDelta: 0f));
    }

    [Fact]
    public void Arrival_OnlyRearmsOnAChangedNewestId()
    {
        // Fresh open (nothing seen) arms.
        Assert.True(BottomPin.ShouldArmOnArrival(null, "m1"));
        // Same newest id: a steady-state redraw — never re-arm (the old lock).
        Assert.False(BottomPin.ShouldArmOnArrival("m1", "m1"));
        // A genuinely new message arms once.
        Assert.True(BottomPin.ShouldArmOnArrival("m1", "m2"));
        // An empty conversation has nothing to arm.
        Assert.False(BottomPin.ShouldArmOnArrival(null, null));
    }

    [Fact]
    public void NearBottom_AllowsAFewPixelsOfSlack()
    {
        Assert.True(BottomPin.NearBottom(200f, 200f));
        Assert.True(BottomPin.NearBottom(198.5f, 200f, 1f));
        Assert.False(BottomPin.NearBottom(150f, 200f));
        // Content shorter than the view (max 0): the view IS the bottom.
        Assert.True(BottomPin.NearBottom(0f, 0f));
        // The slack follows the tablet scale.
        Assert.True(BottomPin.NearBottom(194f, 200f, 3f));
    }

    [Fact]
    public void ArmFrames_IsAShortSettleWindow()
    {
        // The pin must be a handful of frames (a recreated child settles), not a sustained lock.
        Assert.InRange(BottomPin.ArmFrames, 2, 8);
    }
}
