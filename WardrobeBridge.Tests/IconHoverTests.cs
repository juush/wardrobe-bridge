using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>Home-screen app-icon hover lift: the eased hover timer converges, reduced motion
/// snaps straight to the target, the scale stays in [1, MaxScale], and the shadow layers are
/// monotonic and fade with the hover progress.</summary>
public class IconHoverTests
{
    [Fact]
    public void Step_eases_toward_target_and_converges()
    {
        var t = 0f;
        var frames = 0;
        while (t < 1f && frames < 1000)
        {
            t = IconHover.Step(t, 1f, 1f / 60f, reducedMotion: false);
            frames++;
        }
        Assert.Equal(1f, t);
        // 0.16 s at 60 fps ≈ 10 frames, not instant.
        Assert.InRange(frames, 5, 20);
    }

    [Fact]
    public void Step_eases_back_to_zero()
    {
        var t = 1f;
        for (var i = 0; i < 60; i++)
            t = IconHover.Step(t, 0f, 1f / 60f, reducedMotion: false);
        Assert.Equal(0f, t);
    }

    [Fact]
    public void Step_snaps_to_target_under_reduced_motion()
    {
        Assert.Equal(1f, IconHover.Step(0f, 1f, 1f / 600f, reducedMotion: true));
        Assert.Equal(0f, IconHover.Step(1f, 0f, 1f / 600f, reducedMotion: true));
    }

    [Fact]
    public void Step_never_overshoots()
    {
        Assert.Equal(1f, IconHover.Step(0.99f, 1f, 10f, reducedMotion: false));
        Assert.Equal(0f, IconHover.Step(0.01f, 0f, 10f, reducedMotion: false));
    }

    [Fact]
    public void Scale_is_one_at_rest_and_max_at_full_hover()
    {
        Assert.Equal(1f, IconHover.Scale(0f), 5);
        Assert.Equal(IconHover.MaxScale, IconHover.Scale(1f), 5);
    }

    [Fact]
    public void Scale_stays_within_bounds_and_is_monotonic()
    {
        var prev = IconHover.Scale(0f);
        for (var i = 1; i <= 100; i++)
        {
            var s = IconHover.Scale(i / 100f);
            Assert.InRange(s, 1f, IconHover.MaxScale);
            Assert.True(s >= prev);
            prev = s;
        }
        // Clamped outside the unit interval.
        Assert.Equal(1f, IconHover.Scale(-1f), 5);
        Assert.Equal(IconHover.MaxScale, IconHover.Scale(2f), 5);
    }

    [Fact]
    public void Scale_is_subtle()
    {
        Assert.InRange(IconHover.MaxScale, 1.03f, 1.06f);
    }

    [Fact]
    public void Shadow_alpha_is_zero_at_rest_and_monotonic_across_layers()
    {
        for (var layer = 0; layer < IconHover.ShadowLayers; layer++)
            Assert.Equal(0f, IconHover.ShadowLayerAlpha(0f, layer));

        var prev = -1f;
        for (var layer = 0; layer < IconHover.ShadowLayers; layer++)
        {
            var a = IconHover.ShadowLayerAlpha(1f, layer);
            Assert.True(a > 0f);
            Assert.True(a <= IconHover.ShadowMaxAlpha + 1e-6f);
            Assert.True(a >= prev);   // stronger toward the inside
            prev = a;
        }
    }

    [Fact]
    public void Shadow_alpha_ramps_with_hover_progress()
    {
        var prev = 0f;
        for (var i = 1; i <= 20; i++)
        {
            var a = IconHover.ShadowLayerAlpha(i / 20f, IconHover.ShadowLayers - 1);
            Assert.True(a >= prev);
            prev = a;
        }
    }

    [Fact]
    public void Shadow_spread_nests_outside_to_inside()
    {
        Assert.Equal(IconHover.ShadowSpread, IconHover.ShadowLayerSpread(0), 5);
        var prev = IconHover.ShadowLayerSpread(0);
        for (var layer = 1; layer < IconHover.ShadowLayers; layer++)
        {
            var s = IconHover.ShadowLayerSpread(layer);
            Assert.True(s <= prev);
            Assert.True(s >= 0f);
            prev = s;
        }
    }
}
