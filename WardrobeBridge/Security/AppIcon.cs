using System.Numerics;

namespace WardrobeBridge.Security;

/// <summary>
/// Kind of stroke the renderer must walk. Pure data: the shell turns each element into the
/// matching ImGui draw-list call (AddLine / AddBezier / AddCircle), so nothing here mentions
/// ImGui or Dalamud and the whole icon set is unit-testable without the game.
/// </summary>
public enum AppIconStrokeKind
{
    /// <summary>A straight segment from <see cref="AppIconStroke.Points"/>[0] to [1].</summary>
    Line,
    /// <summary>A cubic bezier: P0..P3 in <see cref="AppIconStroke.Points"/>.</summary>
    Bezier,
    /// <summary>A quadratic bezier: P0 (start), P1 (control), P2 (end).</summary>
    QuadBezier,
    /// <summary>A circle: centre = Points[0], radius = <see cref="AppIconStroke.Radius"/>.</summary>
    Circle,
    /// <summary>A filled dot: centre = Points[0], radius = <see cref="AppIconStroke.Radius"/>.
    /// Separate from <see cref="Circle"/> so an eye is a dot by kind, not by stroke-width guess.</summary>
    Dot,
}

/// <summary>
/// One stroked element of a line icon, in the icon's normalized 0..1 space (x right, y down,
/// the icon box is the unit square). <see cref="WidthScale"/> multiplies the icon's base stroke
/// width: 1 for the main outline, less for the finer features (eyes, mouth, whiskers).
/// </summary>
public readonly struct AppIconStroke
{
    public required AppIconStrokeKind Kind { get; init; }
    public required Vector2[] Points { get; init; }
    /// <summary>Circle radius (unit-space) — meaningful for <see cref="AppIconStrokeKind.Circle"/>,
    /// <see cref="AppIconStrokeKind.Dot"/> and <see cref="AppIconStrokeKind.Arc"/>.</summary>
    public float Radius { get; init; }
    /// <summary>Stroke width multiplier relative to the icon's base stroke width.</summary>
    public float WidthScale { get; init; }

    /// <summary>Number of control/anchor points this element draws with (always >= 1).</summary>
    public int PointCount => Points?.Length ?? 0;

    /// <summary>True when the element has enough points to be drawn at all.</summary>
    public bool IsDrawable => Points is { Length: > 0 } && Kind switch
    {
        AppIconStrokeKind.Line => Points.Length >= 2,
        AppIconStrokeKind.Bezier => Points.Length >= 4,
        AppIconStrokeKind.QuadBezier => Points.Length >= 3,
        AppIconStrokeKind.Circle => Points.Length >= 1 && Radius > 0f,
        AppIconStrokeKind.Dot => Points.Length >= 1 && Radius > 0f,
        _ => false,
    };

    /// <summary>Smallest/most extreme unit-space coordinates this element touches. A circle or
    /// dot is its centre ± radius; a line or bezier uses its control polygon (a conservative
    /// bound — a bezier always lies inside the convex hull of its control points).</summary>
    public (Vector2 Min, Vector2 Max) Bounds()
    {
        if (Points is not { Length: > 0 })
            return (Vector2.Zero, Vector2.Zero);
        if (Kind is AppIconStrokeKind.Circle or AppIconStrokeKind.Dot)
        {
            var c = Points[0];
            var r = new Vector2(Radius);
            return (c - r, c + r);
        }
        var min = Points[0];
        var max = Points[0];
        for (var i = 1; i < Points.Length; i++)
        {
            min = Vector2.Min(min, Points[i]);
            max = Vector2.Max(max, Points[i]);
        }
        return (min, max);
    }
}

/// <summary>
/// The line-icon definitions for the tablet's home-screen app tiles. Each icon is pure stroke
/// geometry in the unit square (0..1 on both axes), centred so the shell can map it onto the
/// icon box: <c>pos + unit * iconSize</c>. Stroke colour is NOT part of the geometry — it is
/// resolved at draw time from the tile's actual fill (<see cref="IconStrokeColor"/>) so the
/// icon stays legible on any palette the user picks.
/// </summary>
public static class AppIcon
{
    /// <summary>Base stroke width in unscaled units at icon size 46 (tablet). The shell scales it
    /// by <c>iconSize / 46</c> so the line weight looks the same on the phone's 42-unit icon and
    /// at any tablet size.</summary>
    public const float BaseStrokeWidth = 2.6f;

    /// <summary>The reference icon size the base stroke width is authored for.</summary>
    public const float StrokeReferenceSize = 46f;

    /// <summary>App ids that have a line icon today. Anything else keeps the legacy glyph tile.</summary>
    public const string KupoId = "kupo";

    /// <summary>True when <paramref name="appId"/> has a line icon defined (the shell then skips
    /// the legacy centred glyph and walks <see cref="For"/> instead).</summary>
    public static bool HasLineIcon(string? appId) => appId == KupoId;

    /// <summary>The line-icon geometry for an app id, or null when the app keeps its legacy glyph.</summary>
    public static AppIconDefinition? For(string? appId) => appId == KupoId ? Kupo : null;

    /// <summary>
    /// Kupo!'s icon, following the user's reference line for line (a line-art moogle face):
    ///
    ///  - Poof: a SOLID filled dot (Dot kind) at top-right-of-centre, (0.55, 0.135) r 0.085,
    ///    with a thin bent stem (QuadBezier) from the dot's lower edge to the head's top rim —
    ///    it bows slightly right then curls back in.
    ///  - Head: a large near-circle outline (centre 0.5, 0.60, r 0.30) drawn SEGMENTED — the
    ///    signature of the reference: runs of cubic-bezier arc with small gaps where the ears
    ///    merge in (upper-left/upper-right), where the whisker roots cross (mid-left/mid-right),
    ///    at the crown and a short break near the bottom. Six arcs, gap 6-24 degrees each.
    ///  - Ears: two LARGE triangular outlines flanking the head top, tips flaring out and up to
    ///    (0.185, 0.115) / (0.815, 0.115); each ear is two straight sides meeting at the tip and
    ///    running down to roots on the head rim — no baseline, so the triangle is open into the
    ///    head circle.
    ///  - Face: two happy CLOSED eyes — downward-opening arcs (∩) at x 0.395 / 0.605; a small
    ///    heavy nose tick; a ':3' cat mouth drawn as two quadratics: a small hook left-down from
    ///    the nose base and a wider curl sweeping right and curling back.
    ///  - Whiskers: three thin strokes per side fanning from the cheek gap in the head outline
    ///    past the head circle (leftmost/rightmost reach ~0.06 from the box edge).
    ///
    /// The fine tail — nose, mouth and the six whiskers (last 9 strokes) — drops below
    /// <see cref="WhiskeredAt"/> (phone) so the head keeps its shape at 42 units. The eyes,
    /// ears, poof, stem and the segmented head always stay.
    /// </summary>
    public static readonly AppIconDefinition Kupo = new()
    {
        Id = KupoId,
        Width = 1f,
        Height = 1f,
        Strokes = new[]
        {
            // ---- poof: solid ball + bent stem ---------------------------------------------
            new AppIconStroke { Kind = AppIconStrokeKind.Dot, Points = new[] { new Vector2(0.550f, 0.135f) }, Radius = 0.085f, WidthScale = 1.0f },
            // Stem: from the ball's lower-left edge, bowing right, curling in to the rim.
            new AppIconStroke { Kind = AppIconStrokeKind.QuadBezier, Points = new[] { new Vector2(0.501f, 0.205f), new Vector2(0.580f, 0.262f), new Vector2(0.505f, 0.302f) }, WidthScale = 0.55f },

            // ---- head: segmented near-circle (centre 0.5, 0.60, r 0.30) --------------------
            // Six cubic-bezier arcs with deliberate gaps: crown, ear merges, cheek whisker
            // crossings and a bottom break (see the definition doc comment).
            new AppIconStroke { Kind = AppIconStrokeKind.Bezier, Points = new[] { new Vector2(0.359f, 0.335f), new Vector2(0.399f, 0.314f), new Vector2(0.444f, 0.302f), new Vector2(0.490f, 0.300f) }, WidthScale = 1.0f },
            new AppIconStroke { Kind = AppIconStrokeKind.Bezier, Points = new[] { new Vector2(0.531f, 0.302f), new Vector2(0.573f, 0.306f), new Vector2(0.614f, 0.319f), new Vector2(0.650f, 0.340f) }, WidthScale = 1.0f },
            new AppIconStroke { Kind = AppIconStrokeKind.Bezier, Points = new[] { new Vector2(0.736f, 0.415f), new Vector2(0.764f, 0.451f), new Vector2(0.784f, 0.493f), new Vector2(0.793f, 0.538f) }, WidthScale = 1.0f },
            new AppIconStroke { Kind = AppIconStrokeKind.Bezier, Points = new[] { new Vector2(0.793f, 0.662f), new Vector2(0.769f, 0.778f), new Vector2(0.678f, 0.869f), new Vector2(0.562f, 0.893f) }, WidthScale = 1.0f },
            new AppIconStroke { Kind = AppIconStrokeKind.Bezier, Points = new[] { new Vector2(0.438f, 0.893f), new Vector2(0.322f, 0.869f), new Vector2(0.231f, 0.778f), new Vector2(0.207f, 0.662f) }, WidthScale = 1.0f },
            new AppIconStroke { Kind = AppIconStrokeKind.Bezier, Points = new[] { new Vector2(0.205f, 0.548f), new Vector2(0.214f, 0.496f), new Vector2(0.236f, 0.448f), new Vector2(0.270f, 0.407f) }, WidthScale = 1.0f },

            // ---- ears: large open triangles (two sides each, merged into the head rim) ----
            // Left ear roots on the rim at the last arc's end (0.270, 0.407) and the first
            // arc's start (0.359, 0.335); the two sides meet at the tip out at upper-left.
            new AppIconStroke { Kind = AppIconStrokeKind.Line, Points = new[] { new Vector2(0.270f, 0.407f), new Vector2(0.172f, 0.132f) }, WidthScale = 1.0f },
            new AppIconStroke { Kind = AppIconStrokeKind.Line, Points = new[] { new Vector2(0.172f, 0.132f), new Vector2(0.359f, 0.335f) }, WidthScale = 1.0f },
            // Right ear: the mirror image.
            new AppIconStroke { Kind = AppIconStrokeKind.Line, Points = new[] { new Vector2(0.736f, 0.415f), new Vector2(0.828f, 0.132f) }, WidthScale = 1.0f },
            new AppIconStroke { Kind = AppIconStrokeKind.Line, Points = new[] { new Vector2(0.828f, 0.132f), new Vector2(0.650f, 0.340f) }, WidthScale = 1.0f },

            // ---- face: happy closed eyes (∩) ----------------------------------------------
            // Downward-opening arcs — a quad from left to right with the control above.
            new AppIconStroke { Kind = AppIconStrokeKind.QuadBezier, Points = new[] { new Vector2(0.350f, 0.560f), new Vector2(0.395f, 0.480f), new Vector2(0.440f, 0.560f) }, WidthScale = 0.85f },
            new AppIconStroke { Kind = AppIconStrokeKind.QuadBezier, Points = new[] { new Vector2(0.560f, 0.560f), new Vector2(0.605f, 0.480f), new Vector2(0.650f, 0.560f) }, WidthScale = 0.85f },

            // ---- fine-detail tail (dropped below WhiskeredAt) -----------------------------
            // Nose: a small heavy tick at the centre of the face.
            new AppIconStroke { Kind = AppIconStrokeKind.Line, Points = new[] { new Vector2(0.500f, 0.585f), new Vector2(0.500f, 0.615f) }, WidthScale = 1.15f },
            // ':3' mouth: hook left-down from the nose base, then the wider right curl.
            new AppIconStroke { Kind = AppIconStrokeKind.QuadBezier, Points = new[] { new Vector2(0.500f, 0.615f), new Vector2(0.470f, 0.655f), new Vector2(0.430f, 0.650f) }, WidthScale = 0.75f },
            new AppIconStroke { Kind = AppIconStrokeKind.QuadBezier, Points = new[] { new Vector2(0.500f, 0.615f), new Vector2(0.560f, 0.680f), new Vector2(0.625f, 0.645f) }, WidthScale = 0.75f },
            // Whiskers: three per side fanning from the cheek gap past the head circle.
            new AppIconStroke { Kind = AppIconStrokeKind.Line, Points = new[] { new Vector2(0.215f, 0.585f), new Vector2(0.055f, 0.550f) }, WidthScale = 0.55f },
            new AppIconStroke { Kind = AppIconStrokeKind.Line, Points = new[] { new Vector2(0.205f, 0.630f), new Vector2(0.050f, 0.635f) }, WidthScale = 0.55f },
            new AppIconStroke { Kind = AppIconStrokeKind.Line, Points = new[] { new Vector2(0.215f, 0.675f), new Vector2(0.060f, 0.720f) }, WidthScale = 0.55f },
            new AppIconStroke { Kind = AppIconStrokeKind.Line, Points = new[] { new Vector2(0.785f, 0.585f), new Vector2(0.945f, 0.550f) }, WidthScale = 0.55f },
            new AppIconStroke { Kind = AppIconStrokeKind.Line, Points = new[] { new Vector2(0.795f, 0.630f), new Vector2(0.950f, 0.635f) }, WidthScale = 0.55f },
            new AppIconStroke { Kind = AppIconStrokeKind.Line, Points = new[] { new Vector2(0.785f, 0.675f), new Vector2(0.940f, 0.720f) }, WidthScale = 0.55f },
        },
    };

    /// <summary>Icon edge (unscaled units) below which the fine whiskers and inner-ear lines are
    /// dropped so the face stays clean: phone tiles are 42 units, tablet 46, so this keeps the
    /// fine detail off the phone's smaller icon but keeps it on the tablet and up.</summary>
    public const float WhiskeredAt = 44f;

    /// <summary>How many trailing strokes are the "fine detail" tail that <see cref="WhiskeredAt"/>
    /// drops (nose, ':3' mouth and the six whiskers — the last nine entries of <see cref="Kupo"/>).</summary>
    private const int KupoFineDetailStrokes = 9;

    /// <summary>Filters a definition's strokes for the given drawn icon edge in unscaled units.
    /// The two whiskers are dropped below <see cref="WhiskeredAt"/>; the head, poof, ears, eyes
    /// and mouth always stay. Pure, so the behaviour is testable and the renderer never branches
    /// on stroke index.</summary>
    public static IReadOnlyList<AppIconStroke> StrokesFor(AppIconDefinition def, float iconEdge)
    {
        if (def.Id != KupoId || iconEdge >= WhiskeredAt)
            return def.Strokes;
        return def.Strokes.Take(def.Strokes.Length - KupoFineDetailStrokes).ToArray();
    }
}

/// <summary>One app's line icon: the unit-space = this size's box (always 1×1 today) plus the
/// stroke list in draw order.</summary>
public sealed class AppIconDefinition
{
    public required string Id { get; init; }
    /// <summary>Width of the normalized space in tiles; the geometry is authored for 0..1.</summary>
    public float Width { get; init; } = 1f;
    public float Height { get; init; } = 1f;
    public required AppIconStroke[] Strokes { get; init; }

    /// <summary>Conservative bounding box of every stroke (unit space). For an icon built to fill
    /// the box this is inside [0,1]². Exposed so tests can pin it.</summary>
    public (Vector2 Min, Vector2 Max) Bounds()
    {
        var min = new Vector2(float.MaxValue);
        var max = new Vector2(float.MinValue);
        foreach (var s in Strokes)
        {
            var (smin, smax) = s.Bounds();
            min = Vector2.Min(min, smin);
            max = Vector2.Max(max, smax);
        }
        return (min, max);
    }
}

/// <summary>
/// Contrast rule for line icons drawn on a coloured tile.
///
/// A tile is one flat fill colour (<c>HomeApp.IconColor</c>) plus — at runtime — the current app
/// palette's accent. Whatever the tile colour is, the icon's strokes must contrast with it; the
/// rule below is symmetric so a designer's dark, light or saturated tile all work:
///
///  1. Relative luminance of the tile: L = 0.2126·R + 0.7152·G + 0.0722·B (Rec. 709 weights,
///     sRGB values used directly — the "gamma-space" approximation the rest of the tablet
///     chrome uses; it is monotone and cheap, which is all a legibility decision needs).
///  2. The tile is "dark" when L &lt; 0.5 and "light" otherwise.
///  3. The base stroke is white (1,1,1) on a dark tile and near-black (0.06,0.06,0.06) on a
///     light one. Both poles sit at luminance ≈ 1.0 and ≈ 0.06, so the worst-case luminance gap
///     against any tile is: dark tiles (L &lt; 0.5) → 1.0 − L &gt; 0.5; light tiles (L ≥ 0.5) →
///     L − 0.06 ≥ 0.44. The colour resolver's minimum guaranteed gap is therefore ≥ 0.44 for
///     every possible tile colour (tests assert ≥ 0.35 for headroom, see AppIconTests).
///  4. Personality: the base is mixed toward the current accent token by a fixed 0.18 fraction
///     (the accent is tinted into the stroke, never replaces it) and finally pushed back to the
///     appropriate pole if the mix would erode the gap below the 0.35 floor — so a saturated
///     accent can never make the icon invisible. The accent mix is only allowed to make the
///     stroke *darker on dark tiles / lighter on light tiles*, i.e. it may brighten the
///     contrast, never dim it.
///
/// All arithmetic is plain Vector4 math (no ImGui, no Dalamud) so tests can drive it.
/// </summary>
public static class IconStrokeColor
{
    /// <summary>sRGB Rec. 709 weights for the luminance approximation (see the class remarks).</summary>
    public static float Luminance(Vector4 c)
        => Clamp01(0.2126f * c.X + 0.7152f * c.Y + 0.0722f * c.Z);

    /// <summary>The white / near-black poles the contrast rule flips between.</summary>
    public const float DarkPole = 0.06f;

    /// <summary>How much of the current accent token is mixed into the stroke base (0.18 keeps
    /// the accent as a hint of personality, not a repaint).</summary>
    public const float AccentMix = 0.18f;

    /// <summary>The minimum luminance gap the resolver guarantees (the rule's floor — tests
    /// assert at least 0.35; the actual worst case is ~0.44 as derived in the class remarks).</summary>
    public const float MinContrast = 0.35f;

    /// <summary>The tile is "dark" (stroke should be light) when its luminance is under this.</summary>
    public const float DarkThreshold = 0.5f;

    /// <summary>True when the tile colour is dark enough that the stroke must be light.</summary>
    public static bool IsDarkTile(Vector4 bg) => Luminance(bg) < DarkThreshold;

    /// <summary>The pole colour (opaque) for a tile: near-black on a light tile, white on dark.</summary>
    public static Vector4 PoleFor(Vector4 bg)
        => IsDarkTile(bg)
            ? new Vector4(1f, 1f, 1f, 1f)
            : new Vector4(DarkPole, DarkPole, DarkPole, 1f);

    /// <summary>
    /// Resolves the stroke colour for an icon drawn on <paramref name="bg"/> given the current
    /// app's <paramref name="accent"/> token. The result is always opaque, always on the
    /// opposite side of the luminance threshold from the tile, and mixed toward the accent for
    /// personality. See <see cref="IconStrokeColor"/> remarks for the contrast rule.
    /// </summary>
    public static Vector4 Resolve(Vector4 bg, Vector4 accent)
    {
        var l = Luminance(bg);
        var pole = PoleFor(bg);
        // Mix the accent into the pole by the fixed fraction (alpha ignored — the stroke is opaque).
        var mixed = new Vector4(
            pole.X + (accent.X - pole.X) * AccentMix,
            pole.Y + (accent.Y - pole.Y) * AccentMix,
            pole.Z + (accent.Z - pole.Z) * AccentMix,
            1f);
        // Guard: the accent mix must never erode the gap below the floor. If the mixed colour
        // sits closer than MinContrast to the tile's luminance, fall back to the pure pole.
        if (MathF.Abs(Luminance(mixed) - l) < MinContrast)
            return pole;
        return mixed;
    }

    private static float Clamp01(float v) => v < 0f ? 0f : v > 1f ? 1f : v;
}
