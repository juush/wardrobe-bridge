using System.Numerics;
using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// The tablet home-screen line icons: their geometry (pure unit-square stroke data the shell
/// walks with ImGui draw calls) and the stroke-colour contrast rule that keeps an icon legible
/// on whatever tile fill the palette hands it. Both are pure functions, so a broken icon
/// definition or a colour rule that stops contrasting fails here instead of in-game.
/// </summary>
public class AppIconTests
{
    /// <summary>The palette's app accent tokens (mirrored from AppTheme — the pure module must
    /// not reference ImGui/Dalamud, so the test carries its own copies of the token values).</summary>
    public static IEnumerable<(string Name, Vector4 Color)> Accents()
    {
        // AppTheme.Wardrobe / Penumbra / AetherLens accents.
        yield return ("Wardrobe", new Vector4(0.227f, 0.475f, 0.510f, 1f));
        yield return ("Penumbra", new Vector4(0.545f, 0.361f, 0.965f, 1f));
        yield return ("AetherLens", new Vector4(0.835f, 0.294f, 0.576f, 1f));
        // Wardrobe Surface (a typical dark tile colour).
        yield return ("Surface", new Vector4(0.157f, 0.196f, 0.224f, 1f));
    }

    public static IEnumerable<object[]> BackgroundSet()
    {
        // Dark, light, saturated, the 4 accent tiles and the Wardrobe Surface, plus the poles.
        yield return new object[] { "black", new Vector4(0f, 0f, 0f, 1f) };
        yield return new object[] { "near-black", new Vector4(0.05f, 0.05f, 0.06f, 1f) };
        yield return new object[] { "mid-grey", new Vector4(0.5f, 0.5f, 0.5f, 1f) };
        yield return new object[] { "white", new Vector4(1f, 1f, 1f, 1f) };
        yield return new object[] { "light-warm", new Vector4(0.95f, 0.90f, 0.80f, 1f) };
        yield return new object[] { "saturated-red", new Vector4(0.85f, 0.10f, 0.10f, 1f) };
        yield return new object[] { "saturated-green", new Vector4(0.10f, 0.85f, 0.20f, 1f) };
        yield return new object[] { "saturated-blue", new Vector4(0.10f, 0.20f, 0.90f, 1f) };
        foreach (var (name, c) in Accents())
            yield return new object[] { name, c };
    }

    private static readonly Vector4 Accent = new(0.545f, 0.361f, 0.965f, 1f); // Penumbra accent

    [Fact]
    public void Kupo_icon_exists_and_the_switch_agrees()
    {
        Assert.True(AppIcon.HasLineIcon(AppIcon.KupoId));
        Assert.NotNull(AppIcon.For(AppIcon.KupoId));
        // Unknown ids keep the legacy glyph path.
        Assert.False(AppIcon.HasLineIcon("penumbra"));
        Assert.False(AppIcon.HasLineIcon("settings"));
        Assert.Null(AppIcon.For(null));
    }

    [Fact]
    public void Every_stroke_is_drawable_and_has_points()
    {
        var def = AppIcon.Kupo;
        Assert.NotEmpty(def.Strokes);
        foreach (var s in def.Strokes)
        {
            Assert.True(s.PointCount > 0, $"{s.Kind} element has no points");
            Assert.True(s.IsDrawable, $"{s.Kind} element is not drawable");
            Assert.True(s.WidthScale > 0f, $"{s.Kind} element has a non-positive stroke width scale");
        }
    }

    [Fact]
    public void Geometry_stays_inside_the_normalized_unit_box()
    {
        var (min, max) = AppIcon.Kupo.Bounds();
        Assert.True(min.X >= 0f && min.Y >= 0f, $"icon leaves the box on the low side: {min}");
        Assert.True(max.X <= 1f && max.Y <= 1f, $"icon leaves the box on the high side: {max}");
        // It should actually use the box — not a tiny shape lost in a corner.
        Assert.True(max.X - min.X >= 0.5f, "icon too narrow for the tile");
        Assert.True(max.Y - min.Y >= 0.5f, "icon too short for the tile");
    }

    [Fact]
    public void Icon_is_centred_horizontally()
    {
        var (min, max) = AppIcon.Kupo.Bounds();
        Assert.InRange((min.X + max.X) * 0.5f, 0.47f, 0.53f);
    }

    [Fact]
    public void Poof_is_above_the_head_and_the_head_fits()
    {
        // The poof (first circle) must sit above the head circle (its crown above the head's top
        // edge) so the trademarked silhouette reads at small sizes.
        var strokes = AppIcon.Kupo.Strokes;
        var poof = strokes[0];
        Assert.Equal(AppIconStrokeKind.Circle, poof.Kind);
        var (poofMin, poofMax) = poof.Bounds();
        // The head is the only large circle after the poof: find it by radius rather than a
        // brittle index (the poof's petal segments sit between them in draw order).
        var head = strokes
            .Where(s => s.Kind == AppIconStrokeKind.Circle && s.Radius > 0.15f)
            .OrderByDescending(s => s.Radius)
            .First();
        Assert.NotEqual(poof.Radius, head.Radius);
        var (headMin, headMax) = head.Bounds();
        Assert.True(poofMax.Y < headMax.Y, "poof should sit above the head");
        Assert.True(poofMin.Y < headMin.Y, "poof must reach above the head's crown");
        Assert.True(headMax.Y <= 1f && headMin.Y >= 0f, "head must sit inside the unit box");
    }

    [Fact]
    public void Poof_has_petal_segments_not_just_a_ball()
    {
        var strokes = AppIcon.Kupo.Strokes;
        // The poof's petals are the beziers that converge on the periwinkle point at the ball's
        // lower-centre; they sit inside the ball (above the head's crown) and fan left/right.
        var poof = strokes[0];
        Assert.Equal(AppIconStrokeKind.Circle, poof.Kind);
        var petals = strokes
            .Where(s => s.Kind == AppIconStrokeKind.Bezier && s.Bounds().Max.Y < poof.Bounds().Max.Y + 0.01f)
            .ToArray();
        Assert.Equal(4, petals.Length);
        foreach (var p in petals)
        {
            // Every petal ends at the shared convergence point (the last control point).
            var end = p.Points[^1];
            Assert.InRange(end.X, 0.49f, 0.51f);
            Assert.InRange(end.Y, 0.21f, 0.23f);
            // Petal control points stay above the head's crown so the poof never touches it.
            Assert.True(p.Bounds().Max.Y < 0.26f, "petal dips toward the head");
        }
        // The fan is symmetric left/right.
        Assert.True(petals.Any(p => p.Points[0].X < 0.47f));
        Assert.True(petals.Any(p => p.Points[0].X > 0.53f));
    }

    [Fact]
    public void Ears_are_closed_leaves_rooted_on_the_head_rim()
    {
        var strokes = AppIcon.Kupo.Strokes;
        var head = strokes
            .Where(s => s.Kind == AppIconStrokeKind.Circle && s.Radius > 0.15f)
            .OrderByDescending(s => s.Radius)
            .First();
        var (hc, hr) = (head.Points[0], head.Radius);
        // Ear strokes: the four beziers in the upper outer boxes (x < 0.4 or x > 0.6).
        var ears = strokes
            .Where(s => s.Kind == AppIconStrokeKind.Bezier
                && s.Bounds().Max.Y < 0.50f
                && (s.Bounds().Max.X < 0.40f || s.Bounds().Min.X > 0.60f))
            .ToArray();
        Assert.Equal(4, ears.Length);
        foreach (var e in ears)
        {
            // Each ear half runs from the head's rim to the ear tip (either direction): one
            // endpoint is the root on the rim, the other the tip well clear of the head.
            var d0 = Vector2.Distance(e.Points[0], hc);
            var d1 = Vector2.Distance(e.Points[^1], hc);
            var rootDist = MathF.Min(d0, d1);
            var tipDist = MathF.Max(d0, d1);
            Assert.InRange(rootDist, hr - 0.01f, hr + 0.04f); // rooted on the head's rim
            Assert.True(tipDist > hr + 0.05f, "ear tip must clear the head");
        }
    }

    [Fact]
    public void Whiskers_and_inner_ear_lines_are_dropped_on_the_smaller_phone_icon_and_kept_on_the_tablet()
    {
        var tablet = AppIcon.StrokesFor(AppIcon.Kupo, 46f);
        var phone = AppIcon.StrokesFor(AppIcon.Kupo, 42f);
        Assert.Equal(AppIcon.Kupo.Strokes.Length, tablet.Count);
        Assert.Equal(AppIcon.Kupo.Strokes.Length - 4, phone.Count);
        Assert.True(phone.Count >= 14, "the face must survive without the fine-detail tail");
        // The tail strokes are the thin ones (whiskers / inner ears), never the head or poof.
        var dropped = AppIcon.Kupo.Strokes.Skip(phone.Count).ToArray();
        Assert.All(dropped, s => Assert.True(s.WidthScale <= 0.6f, $"{s.Kind} element should be fine detail"));
    }

    [Theory]
    [MemberData(nameof(BackgroundSet))]
    public void Resolved_stroke_contrasts_with_the_tile_background(string name, Vector4 bg)
    {
        foreach (var (accentName, accent) in Accents())
        {
            var stroke = IconStrokeColor.Resolve(bg, accent);
            var gap = MathF.Abs(IconStrokeColor.Luminance(stroke) - IconStrokeColor.Luminance(bg));
            Assert.True(gap >= IconStrokeColor.MinContrast,
                $"{name} tile with {accentName} accent: stroke contrast {gap:F3} < {IconStrokeColor.MinContrast:F2}");
        }
    }

    [Theory]
    [MemberData(nameof(BackgroundSet))]
    public void Resolved_stroke_is_opaque(string name, Vector4 bg)
    {
        var stroke = IconStrokeColor.Resolve(bg, Accent);
        Assert.Equal(1f, stroke.W, 3);
        Assert.False(string.IsNullOrEmpty(name));
    }

    [Fact]
    public void Contrast_rule_is_symmetric_between_very_dark_and_very_light_tiles()
    {
        var black = new Vector4(0f, 0f, 0f, 1f);
        var white = new Vector4(1f, 1f, 1f, 1f);
        Assert.True(IconStrokeColor.IsDarkTile(black));
        Assert.False(IconStrokeColor.IsDarkTile(white));

        var onDark = IconStrokeColor.Resolve(black, Accent);
        var onLight = IconStrokeColor.Resolve(white, Accent);
        var darkGap = MathF.Abs(IconStrokeColor.Luminance(onDark) - IconStrokeColor.Luminance(black));
        var lightGap = MathF.Abs(IconStrokeColor.Luminance(onLight) - IconStrokeColor.Luminance(white));
        Assert.True(darkGap >= IconStrokeColor.MinContrast, $"dark tile contrast {darkGap:F3}");
        Assert.True(lightGap >= IconStrokeColor.MinContrast, $"light tile contrast {lightGap:F3}");
        // The two poles are symmetric within the rule's margin (both are at least 0.35 apart).
        Assert.True(MathF.Abs(darkGap - lightGap) <= 0.2f, $"asymmetric poles: {darkGap:F3} vs {lightGap:F3}");
        // And the strokes land on opposite sides: light on dark, dark on light.
        Assert.True(IconStrokeColor.Luminance(onDark) > IconStrokeColor.Luminance(onLight));
    }

    [Fact]
    public void Saturated_tile_falls_back_to_the_pure_pole_when_accent_would_erode_the_gap()
    {
        // A mid-luminance saturated tile: the accent mix can pull the pole toward the tile; the
        // resolver must still guarantee the floor.
        var bg = new Vector4(0.85f, 0.10f, 0.10f, 1f);
        var accent = new Vector4(0.90f, 0.85f, 0.10f, 1f);
        var stroke = IconStrokeColor.Resolve(bg, accent);
        var gap = MathF.Abs(IconStrokeColor.Luminance(stroke) - IconStrokeColor.Luminance(bg));
        Assert.True(gap >= IconStrokeColor.MinContrast, $"gap {gap:F3}");
    }

    [Fact]
    public void Luminance_uses_rec709_weights()
    {
        Assert.Equal(0.2126f, IconStrokeColor.Luminance(new Vector4(1f, 0f, 0f, 1f)), 4);
        Assert.Equal(0.7152f, IconStrokeColor.Luminance(new Vector4(0f, 1f, 0f, 1f)), 4);
        Assert.Equal(0.0722f, IconStrokeColor.Luminance(new Vector4(0f, 0f, 1f, 1f)), 4);
        Assert.Equal(0f, IconStrokeColor.Luminance(new Vector4(0f, 0f, 0f, 1f)), 4);
        Assert.Equal(1f, IconStrokeColor.Luminance(new Vector4(1f, 1f, 1f, 1f)), 4);
    }
}
