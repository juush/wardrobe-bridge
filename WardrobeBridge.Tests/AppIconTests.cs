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

    // ---- helpers: the head is the segmented circle (centre 0.5, 0.60, r 0.30) --------------
    private static (Vector2 Centre, float Radius) HeadCircle()
        => (new Vector2(0.5f, 0.6f), 0.30f);

    /// <summary>The head arcs: the cubic beziers whose midpoint lies on the head circle.</summary>
    private static AppIconStroke[] HeadArcs()
    {
        var (hc, hr) = HeadCircle();
        return AppIcon.Kupo.Strokes
            .Where(s => s.Kind == AppIconStrokeKind.Bezier
                && s.PointCount == 4
                && MathF.Abs(Vector2.Distance(BezierMidpoint(s), hc) - hr) < 0.02f)
            .ToArray();
    }

    private static Vector2 BezierMidpoint(AppIconStroke s)
    {
        var p0 = s.Points[0];
        var p1 = s.Points[1];
        var p2 = s.Points[2];
        var p3 = s.Points[3];
        return (p0 + p1 * 3f + p2 * 3f + p3) * 0.125f;
    }

    private static (Vector2 Min, Vector2 Max) HeadBounds()
    {
        var min = new Vector2(float.MaxValue);
        var max = new Vector2(float.MinValue);
        foreach (var a in HeadArcs())
        {
            var (m, x) = a.Bounds();
            min = Vector2.Min(min, m);
            max = Vector2.Max(max, x);
        }
        return (min, max);
    }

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
    public void Poof_is_a_filled_dot_at_top_right_of_centre()
    {
        var strokes = AppIcon.Kupo.Strokes;
        var poof = strokes[0];
        Assert.Equal(AppIconStrokeKind.Dot, poof.Kind); // filled, not a stroked ring
        Assert.True(poof.Radius > 0.05f, "poof should be a visible ball");
        var c = poof.Points[0];
        Assert.InRange(c.X, 0.50f, 0.62f); // top-right of centre
        Assert.InRange(c.Y, 0.05f, 0.25f);
        // The ball and its stem must sit above the head's crown.
        var (headMin, _) = HeadBounds();
        Assert.True(poof.Bounds().Max.Y < headMin.Y, "poof must sit above the head");
    }

    [Fact]
    public void Poof_has_a_bent_antenna_stem_to_the_head_rim()
    {
        var strokes = AppIcon.Kupo.Strokes;
        var poof = strokes[0];
        var stem = strokes[1];
        Assert.Equal(AppIconStrokeKind.QuadBezier, stem.Kind);
        var (headMin, _) = HeadBounds();
        // The stem starts at the ball's edge, ends on the head's rim (the crown region), and
        // bows sideways (a bent stem, not a straight drop).
        Assert.InRange(Vector2.Distance(stem.Points[0], poof.Points[0]), poof.Radius - 0.02f, poof.Radius + 0.02f);
        Assert.InRange(stem.Points[^1].Y, headMin.Y - 0.02f, headMin.Y + 0.02f);
        Assert.True(MathF.Abs(stem.Points[1].X - stem.Points[0].X) > 0.02f, "stem should bend sideways");
    }

    [Fact]
    public void Head_is_segmented_into_multiple_arcs_with_gaps()
    {
        var arcs = HeadArcs();
        Assert.True(arcs.Length >= 4, $"head must be segmented: {arcs.Length} arcs");
        // Every arc is a cubic bezier of the head circle (centre, radius) — check its midpoint
        // lies on the circle and count the gaps between consecutive arc endpoints.
        var (hc, hr) = HeadCircle();
        foreach (var a in arcs)
        {
            var mid = BezierMidpoint(a);
            Assert.InRange(Vector2.Distance(mid, hc), hr - 0.02f, hr + 0.02f);
        }
        // Gaps: the distance between one arc's end and the next arc's start around the circle
        // (an angular sweep gap of ~0.02-0.05 rad per break).
        var gaps = 0;
        for (var i = 0; i < arcs.Length; i++)
        {
            var end = arcs[i].Points[^1];
            var next = arcs[(i + 1) % arcs.Length].Points[0];
            if (Vector2.Distance(end, next) > 0.01f)
                gaps++;
        }
        Assert.True(gaps >= 3, $"head should show visible gaps: {gaps}");
    }

    [Fact]
    public void Head_outline_uses_deliberate_gaps_not_one_continuous_circle()
    {
        // No single stroke in the definition may be the whole head: the largest head arc's
        // angular sweep must be well under 360 degrees.
        var (hc, _) = HeadCircle();
        foreach (var a in HeadArcs())
        {
            var start = a.Points[0] - hc;
            var end = a.Points[^1] - hc;
            var sweep = MathF.Abs(MathF.Atan2(start.X * end.Y - start.Y * end.X, Vector2.Dot(start, end)));
            Assert.True(sweep < 2.0f, $"arc sweep {sweep:F2} rad — too close to a full circle");
        }
    }

    [Fact]
    public void Happy_closed_eyes_are_downward_opening_arcs()
    {
        var strokes = AppIcon.Kupo.Strokes;
        // The eyes are the two quadratics in the eye band (y ~0.48..0.57), symmetric about 0.5.
        var eyes = strokes
            .Where(s => s.Kind == AppIconStrokeKind.QuadBezier
                && s.Bounds().Min.Y > 0.40f && s.Bounds().Max.Y < 0.60f)
            .ToArray();
        Assert.Equal(2, eyes.Length);
        foreach (var e in eyes)
        {
            // Downward-opening (∩): the control point sits ABOVE the endpoints (smaller y).
            Assert.True(e.Points[1].Y < e.Points[0].Y, "eye should open downward (∩)");
            Assert.True(e.Points[1].Y < e.Points[^1].Y, "eye should open downward (∩)");
            // A closed happy eye: a curve, not a dot.
            Assert.Equal(3, e.PointCount);
        }
        // One eye each side of centre.
        Assert.Contains(eyes, e => e.Points[0].X < 0.5f);
        Assert.Contains(eyes, e => e.Points[0].X > 0.5f);
    }

    [Fact]
    public void Ears_are_open_triangles_rooted_on_the_head_rim_with_tips_clear()
    {
        var strokes = AppIcon.Kupo.Strokes;
        var (hc, hr) = HeadCircle();
        // Ears are the 4 straight Line strokes in the upper outer boxes.
        var ears = strokes
            .Where(s => s.Kind == AppIconStrokeKind.Line
                && s.Bounds().Max.Y < 0.50f
                && (s.Bounds().Max.X < 0.50f || s.Bounds().Min.X > 0.50f))
            .ToArray();
        Assert.Equal(4, ears.Length);
        foreach (var e in ears)
        {
            var d0 = Vector2.Distance(e.Points[0], hc);
            var d1 = Vector2.Distance(e.Points[^1], hc);
            var rootDist = MathF.Min(d0, d1);
            var tipDist = MathF.Max(d0, d1);
            Assert.InRange(rootDist, hr - 0.02f, hr + 0.05f); // rooted on the head's rim
            Assert.True(tipDist > hr + 0.05f, "ear tip must clear the head");
        }
        // Two ear tips: one on each side, both high in the box.
        var tips = ears.SelectMany(e => e.Points).Where(p => Vector2.Distance(p, hc) > hr + 0.1f).ToArray();
        Assert.True(tips.Any(t => t.X < 0.30f), "left ear tip missing");
        Assert.True(tips.Any(t => t.X > 0.70f), "right ear tip missing");
        Assert.All(tips, t => Assert.True(t.Y < 0.20f, "ear tips should flare up"));
    }

    [Fact]
    public void Whiskers_extend_past_the_head_circle_on_both_sides()
    {
        var strokes = AppIcon.Kupo.Strokes;
        var (hc, hr) = HeadCircle();
        var whiskers = strokes
            .Where(s => s.Kind == AppIconStrokeKind.Line
                && s.WidthScale <= 0.6f
                && s.Bounds().Min.Y > 0.50f && s.Bounds().Max.Y < 0.80f)
            .ToArray();
        Assert.True(whiskers.Length >= 6, $"expected 3 whiskers per side, got {whiskers.Length}");
        // Each whisker's outer tip lies outside the head circle (beyond its radius).
        foreach (var w in whiskers)
        {
            var d0 = Vector2.Distance(w.Points[0], hc);
            var d1 = Vector2.Distance(w.Points[^1], hc);
            Assert.True(MathF.Max(d0, d1) > hr + 0.05f, "whisker tip must reach past the head");
        }
        // The fan reaches near the box edge on both sides.
        Assert.True(whiskers.Any(w => w.Bounds().Min.X < 0.10f), "left whiskers should reach near the box edge");
        Assert.True(whiskers.Any(w => w.Bounds().Max.X > 0.90f), "right whiskers should reach near the box edge");
    }

    [Fact]
    public void Whiskers_and_mouth_are_dropped_on_the_smaller_phone_icon_and_kept_on_the_tablet()
    {
        var tablet = AppIcon.StrokesFor(AppIcon.Kupo, 46f);
        var phone = AppIcon.StrokesFor(AppIcon.Kupo, 42f);
        Assert.Equal(AppIcon.Kupo.Strokes.Length, tablet.Count);
        Assert.True(phone.Count < tablet.Count, "phone should drop the fine-detail tail");
        Assert.True(phone.Count >= 14, "the face must survive without the fine-detail tail");
        // The tail is the face detail (nose, mouth, whiskers), never the head arcs, the ears,
        // the poof or the stem.
        var kept = AppIcon.Kupo.Strokes.Take(phone.Count).ToArray();
        var dropped = AppIcon.Kupo.Strokes.Skip(phone.Count).ToArray();
        Assert.Equal(9, dropped.Length); // nose + 2 mouth curls + 6 whiskers
        Assert.All(kept, s => Assert.NotEqual(0.5f, s.WidthScale)); // no whisker-weight strokes kept
        Assert.Contains(kept, s => s.Kind == AppIconStrokeKind.Dot); // poof survives
        Assert.Equal(6, kept.Count(s => s.Kind == AppIconStrokeKind.Bezier)); // head arcs survive
        Assert.Equal(4, kept.Count(s => s.Kind == AppIconStrokeKind.Line && s.WidthScale >= 1f)); // ears survive
        Assert.DoesNotContain(dropped, s => s.Kind == AppIconStrokeKind.Dot || s.Kind == AppIconStrokeKind.Bezier);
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
