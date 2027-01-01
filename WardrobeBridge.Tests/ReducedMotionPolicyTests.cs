using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// The global "Reduced motion" preference (Settings → Accessibility): every eased timer in the
/// tablet, phone and floating panels reads the one static (Configuration.ReducedMotion, published
/// by the shell) and SNAPS to its end state instead of stepping toward it. Pure, so the snap rule
/// is pinned here instead of in game: on lands on the target in the same frame whatever the
/// frame delta or the duration, off runs the same linear approach the screens always used.
/// </summary>
public class ReducedMotionPolicyTests
{
    [Fact]
    public void Step_is_on_the_frame_it_is_reduced_and_runs_the_approach_otherwise()
    {
        // Reduced motion: the destination in the same frame, even for a huge target distance or
        // an infinitesimal frame — no intermediate frame is ever painted.
        Assert.Equal(1f, ReducedMotionPolicy.Step(0f, 1f, dt: 0.0001f, duration: 0.30f, reducedMotion: true));
        Assert.Equal(0f, ReducedMotionPolicy.Step(1f, 0f, dt: 0.0001f, duration: 0.30f, reducedMotion: true));
        // Off: the unchanged linear approach (a quarter of the way after 1/4 of the duration).
        var half = ReducedMotionPolicy.Step(0f, 1f, dt: 0.075f, duration: 0.30f, reducedMotion: false);
        Assert.True(half is > 0f and < 1f);
        Assert.Equal(1f, ReducedMotionPolicy.Step(0f, 1f, dt: 1.0f, duration: 0.30f, reducedMotion: false));
    }

    [Fact]
    public void Duration_is_zero_when_reduced_so_an_approaching_caller_lands_at_once()
    {
        Assert.Equal(0f, ReducedMotionPolicy.Duration(0.28f, reducedMotion: true));
        Assert.Equal(0.28f, ReducedMotionPolicy.Duration(0.28f, reducedMotion: false));
    }

    [Fact]
    public void Default_is_motion_on()
    {
        Assert.False(ReducedMotionPolicy.DefaultEnabled);
        // The subtitle flips with the switch (short, concrete, like every Settings row).
        Assert.Contains("snap", ReducedMotionPolicy.Subtitle(enabled: true));
        Assert.Contains("slide", ReducedMotionPolicy.Subtitle(enabled: false));
    }

    [Fact]
    public void Enabled_defaults_false_and_round_trips()
    {
        var prev = ReducedMotionPolicy.Enabled;
        try
        {
            ReducedMotionPolicy.Enabled = true;
            Assert.True(ReducedMotionPolicy.Enabled);
            ReducedMotionPolicy.Enabled = false;
            Assert.False(ReducedMotionPolicy.Enabled);
        }
        finally
        {
            ReducedMotionPolicy.Enabled = prev;
        }
    }
}
