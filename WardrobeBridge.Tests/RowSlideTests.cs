using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

public class RowSlideTests
{
    [Fact]
    public void Begin_then_advance_reaches_done_after_duration()
    {
        var s = new RowSlide();
        s.Begin("A@S", reducedMotion: false);
        Assert.Equal((0f, 0f, 1f), s.StateOf("A@S", 1f)); // not started moving yet (progress 0)
        Assert.False(s.IsDone("A@S"));

        Assert.Empty(s.Advance(0.1f));                    // 0.1s of 0.25s
        var (p, off, alpha) = s.StateOf("A@S", 1f);
        Assert.Equal(0.4f, p, 3);
        Assert.True(off > 0f && off < RowSlide.TravelPx);
        Assert.True(alpha is > 0f and < 1f);

        var done = s.Advance(0.2f);                       // crosses 0.25s
        Assert.Contains("A@S", done);
        Assert.True(s.IsDone("A@S"));
        Assert.Equal((0f, 0f, 1f), s.StateOf("A@S", 1f)); // animation state released
    }

    [Fact]
    public void Slide_moves_LEFT_offset_grows_and_fades_out()
    {
        var s = new RowSlide();
        s.Begin("A@S", false);
        s.Advance(0.125f);                                // halfway
        var (_, off, alpha) = s.StateOf("A@S", 2f);       // scale 2 doubles the travel
        Assert.Equal(RowSlide.TravelPx * 2f * 0.25f, off, 2); // eased t*t at t=0.5 → 0.25
        Assert.Equal(0.75f, alpha, 2);
    }

    [Fact]
    public void Reduced_motion_snaps_straight_to_done()
    {
        var s = new RowSlide();
        s.Begin("A@S", reducedMotion: true);
        Assert.True(s.IsDone("A@S"));
        Assert.Contains("A@S", s.Advance(0f));
        Assert.Equal((0f, 0f, 1f), s.StateOf("A@S", 1f));
    }

    [Fact]
    public void Begin_is_idempotent_and_forget_resets()
    {
        var s = new RowSlide();
        s.Begin("A@S", false);
        s.Begin("A@S", false);
        s.Advance(0.25f);
        Assert.True(s.IsDone("A@S"));
        s.Forget("A@S");
        Assert.False(s.IsDone("A@S"));
        // A new slide can start after the previous one was forgotten.
        s.Begin("A@S", false);
        Assert.False(s.IsDone("A@S"));
    }

    [Fact]
    public void Advance_clamps_overshoot_and_handles_multiple_rows()
    {
        var s = new RowSlide();
        s.Begin("A@S", false);
        s.Begin("B@S", false);
        var done = s.Advance(10f); // way past the duration: both clamp to done, no infinite growth
        // The finishing Advance itself reports them; a second call finds nothing pending.
        Assert.Equal(new[] { "A@S", "B@S" }, done);
        var followUp = s.Advance(0.001f);
        Assert.Empty(followUp);
        Assert.Equal((0f, 0f, 1f), s.StateOf("A@S", 1f));
        Assert.Equal((0f, 0f, 1f), s.StateOf("B@S", 1f));
    }
}
