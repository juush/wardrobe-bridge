namespace WardrobeBridge.Security;

/// <summary>
/// Pure logic for the home-screen app-icon hover lift: a 0..1 progress that eases toward the
/// hover target, the scale curve derived from it, and the soft-shadow ramp behind the icon.
///
/// The effect is purely visual — the tile's hit/click rect never changes, a hover on the
/// ORIGINAL rect starts the lift and the icon scales about its own centre.
///
/// Reduced motion (<see cref="ReducedMotionPolicy.Enabled"/>): the progress SNAPS to the target
/// (0 or 1) on the same frame, so the zoom and the shadow jump instantly on hover and back on
/// hover-out — no intermediate frames, no animation loop. This follows the same
/// <see cref="ReducedMotionPolicy.Step"/> rule every other eased element uses.
///
/// This file is PURE (no ImGui, no Dalamud, no colours).
/// </summary>
public static class IconHover
{
    /// <summary>The icon scale at full hover (t = 1): a subtle 5% lift. Never bouncy — the curve
    /// is a smoothstep, so the start and the settle both have zero velocity.</summary>
    public const float MaxScale = 1.05f;

    /// <summary>The hover timer's duration, in seconds: ~0.16 s in, ~0.16 s out. Short enough to
    /// feel responsive, long enough that the lift reads as eased rather than a pop.</summary>
    public const float Duration = 0.16f;

    /// <summary>Number of layered rounded rects the soft shadow is built from (fewer, lower-alphas
    /// passes stacked outward give a soft edge; one hard rect would read as a box).</summary>
    public const int ShadowLayers = 4;

    /// <summary>The shadow's alpha at full hover (t = 1) for the innermost, strongest layer. The
    /// outer layers are progressively fainter (see <see cref="ShadowLayerAlpha"/>).</summary>
    public const float ShadowMaxAlpha = 0.22f;

    /// <summary>How far (in icon-size units) the softest shadow layer reaches beyond the icon's
    /// edge; each layer shrinks from this toward the icon's own box.</summary>
    public const float ShadowSpread = 0.09f;

    /// <summary>The shadow's downward offset at full hover, in icon-size units — the lift under
    /// the icon reads as a soft drop, not a ring around it.</summary>
    public const float ShadowDrop = 0.05f;

    /// <summary>Advance one hover timer toward its target (1 hovered, 0 not). Uses the shared
    /// <see cref="ReducedMotionPolicy.Step"/> rule: <c>dt / Duration</c> per frame normally, and
    /// a snap straight to the target when reduced motion is on.</summary>
    public static float Step(float t, float target, float dt, bool reducedMotion)
        => ReducedMotionPolicy.Step(t, target, dt, Duration, reducedMotion);

    /// <summary>The icon scale for hover progress <paramref name="t"/> (0..1): 1.0 at rest,
    /// <see cref="MaxScale"/> at full hover, eased with a smoothstep (zero velocity at both
    /// ends — the "gentle lift", never a spring). Clamped so the scale always stays in
    /// [1, MaxScale].</summary>
    public static float Scale(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        var eased = t * t * (3f - 2f * t);
        return 1f + (MaxScale - 1f) * eased;
    }

    /// <summary>The alpha of shadow layer <paramref name="layer"/> (0 = outermost/faintest,
    /// <see cref="ShadowLayers"/>-1 = innermost/strongest) at hover progress
    /// <paramref name="t"/>. The ramp across layers is linear (faint outside, stronger inside —
    /// monotonic), and the whole stack fades with <paramref name="t"/> so the shadow grows in
    /// with the lift and disappears on hover-out. Zero at t = 0; never above
    /// <see cref="ShadowMaxAlpha"/>.</summary>
    public static float ShadowLayerAlpha(float t, int layer)
    {
        t = Math.Clamp(t, 0f, 1f);
        if (ShadowLayers <= 0) return 0f;
        var l = Math.Clamp(layer, 0, ShadowLayers - 1);
        var weight = (l + 1f) / ShadowLayers;          // 1/n (faint) .. 1 (strong)
        return ShadowMaxAlpha * weight * t;
    }

    /// <summary>The outward spread of shadow layer <paramref name="layer"/> (in icon-size
    /// units): the outermost layer spreads the most (<see cref="ShadowSpread"/>), shrinking to
    /// zero for the innermost — the layers nest under the icon for a soft falloff. Monotonic
    /// non-increasing with the layer index.</summary>
    public static float ShadowLayerSpread(int layer)
    {
        if (ShadowLayers <= 0) return 0f;
        var l = Math.Clamp(layer, 0, ShadowLayers - 1);
        return ShadowSpread * (1f - (float)l / ShadowLayers);
    }
}
