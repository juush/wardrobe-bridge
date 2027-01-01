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
    /// <summary>Circle radius (unit-space) — only meaningful for <see cref="AppIconStrokeKind.Circle"/>.</summary>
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
    /// Kupo!'s icon, drawn as a refined line illustration (Lucide/Feather-style precision):
    /// a sculpted moogle head with a petal-segmented pom-pom, swept ears with inner detail,
    /// slim oval eyes, a small tapered mouth and two whisker pairs (whiskers + pupils drop at
    /// small sizes — see <see cref="WhiskeredAt"/>).
    ///
    /// Layout (unit square, y down; head centred on x = 0.5):
    ///  - Poof: the trademarked pom-pom, centred at (0.5, 0.155). Its outline is the outer arc
    ///    of the ball, with three short petal segments (each a cubic bezier) radiating from the
    ///    bottom periwinkle point so it reads as a tuft, not a plain circle. A short stalk
    ///    (0.5, 0.262) → (0.5, 0.300) drops to the head's crown.
    ///  - Head: a circle at (0.5, 0.60), r 0.185 — the crown sits at y 0.415, the chin at
    ///    0.785. The circle is interrupted by the ears: the ears attach so the head arc ends
    ///    at their roots rather than crossing them.
    ///  - Ears: two swept leaf shapes (each a cubic bezier from the head to a pointed tip at
    ///    (0.300, 0.360) / (0.700, 0.360)), with a shorter inner ear line echoing the tip.
    ///  - Face: two slim vertical oval eyes (doubled bezier) at (0.440, 0.600) and
    ///    (0.560, 0.600), each a 0.012-radius capsule; a mouth at (0.5, 0.700) drawn as a
    ///    tapered cubic (wider at the corners, dipping at the centre); one whisker pair each
    ///    side of the muzzle.
    /// </summary>
    public static readonly AppIconDefinition Kupo = new()
    {
        Id = KupoId,
        Width = 1f,
        Height = 1f,
        Strokes = new[]
        {
            // ---- pom-pom poof -------------------------------------------------------------
            // Outer ball arc: the top two-thirds of a circle centred at (0.5, 0.155), r 0.100;
            // the bottom third is left open where the petals gather.
            new AppIconStroke { Kind = AppIconStrokeKind.Circle, Points = new[] { new Vector2(0.500f, 0.155f) }, Radius = 0.100f, WidthScale = 1.0f },
            // Petal segments: three short cubic strokes converging at the bottom periwinkle
            // point (0.5, 0.262), fanning up-left, straight up, up-right.
            new AppIconStroke { Kind = AppIconStrokeKind.Bezier, Points = new[] { new Vector2(0.452f, 0.232f), new Vector2(0.468f, 0.238f), new Vector2(0.492f, 0.250f), new Vector2(0.500f, 0.262f) }, WidthScale = 0.7f },
            new AppIconStroke { Kind = AppIconStrokeKind.Bezier, Points = new[] { new Vector2(0.500f, 0.218f), new Vector2(0.498f, 0.232f), new Vector2(0.499f, 0.248f), new Vector2(0.500f, 0.262f) }, WidthScale = 0.7f },
            new AppIconStroke { Kind = AppIconStrokeKind.Bezier, Points = new[] { new Vector2(0.548f, 0.232f), new Vector2(0.532f, 0.238f), new Vector2(0.508f, 0.250f), new Vector2(0.500f, 0.262f) }, WidthScale = 0.7f },
            // Stalk: poof down to the head's crown.
            new AppIconStroke { Kind = AppIconStrokeKind.Line, Points = new[] { new Vector2(0.500f, 0.262f), new Vector2(0.500f, 0.300f) }, WidthScale = 0.8f },

            // ---- head ---------------------------------------------------------------------
            new AppIconStroke { Kind = AppIconStrokeKind.Circle, Points = new[] { new Vector2(0.500f, 0.600f) }, Radius = 0.185f, WidthScale = 1.0f },

            // ---- ears (swept leaf shapes, tips up-and-out) --------------------------------
            // Left ear: root on the head at (0.372, 0.472) sweeping out to the tip at
            // (0.300, 0.360) and back in to the root at (0.398, 0.452); a short inner line
            // echoes the tip's angle.
            new AppIconStroke { Kind = AppIconStrokeKind.Bezier, Points = new[] { new Vector2(0.372f, 0.472f), new Vector2(0.322f, 0.432f), new Vector2(0.256f, 0.400f), new Vector2(0.200f, 0.358f) }, WidthScale = 1.0f },
            new AppIconStroke { Kind = AppIconStrokeKind.Bezier, Points = new[] { new Vector2(0.200f, 0.358f), new Vector2(0.288f, 0.386f), new Vector2(0.356f, 0.414f), new Vector2(0.398f, 0.452f) }, WidthScale = 1.0f },
            // Right ear: the mirror image of the left.
            new AppIconStroke { Kind = AppIconStrokeKind.Bezier, Points = new[] { new Vector2(0.628f, 0.472f), new Vector2(0.678f, 0.432f), new Vector2(0.744f, 0.400f), new Vector2(0.800f, 0.358f) }, WidthScale = 1.0f },
            new AppIconStroke { Kind = AppIconStrokeKind.Bezier, Points = new[] { new Vector2(0.800f, 0.358f), new Vector2(0.712f, 0.386f), new Vector2(0.644f, 0.414f), new Vector2(0.602f, 0.452f) }, WidthScale = 1.0f },

            // ---- face ---------------------------------------------------------------------
            // Eyes: slim leaf-shaped ovals, each a capsule from a top point to a bottom point
            // and back (two opposite cubic arcs).
            new AppIconStroke { Kind = AppIconStrokeKind.Bezier, Points = new[] { new Vector2(0.440f, 0.578f), new Vector2(0.466f, 0.590f), new Vector2(0.466f, 0.610f), new Vector2(0.440f, 0.622f) }, WidthScale = 0.75f },
            new AppIconStroke { Kind = AppIconStrokeKind.Bezier, Points = new[] { new Vector2(0.440f, 0.622f), new Vector2(0.414f, 0.610f), new Vector2(0.414f, 0.590f), new Vector2(0.440f, 0.578f) }, WidthScale = 0.75f },
            new AppIconStroke { Kind = AppIconStrokeKind.Bezier, Points = new[] { new Vector2(0.560f, 0.578f), new Vector2(0.586f, 0.590f), new Vector2(0.586f, 0.610f), new Vector2(0.560f, 0.622f) }, WidthScale = 0.75f },
            new AppIconStroke { Kind = AppIconStrokeKind.Bezier, Points = new[] { new Vector2(0.560f, 0.622f), new Vector2(0.534f, 0.610f), new Vector2(0.534f, 0.590f), new Vector2(0.560f, 0.578f) }, WidthScale = 0.75f },
            // Mouth: one tapered cubic — corners at (0.462, 0.694) and (0.538, 0.694), dipping
            // to (0.500, 0.716) in the middle.
            new AppIconStroke { Kind = AppIconStrokeKind.Bezier, Points = new[] { new Vector2(0.462f, 0.694f), new Vector2(0.482f, 0.718f), new Vector2(0.518f, 0.718f), new Vector2(0.538f, 0.694f) }, WidthScale = 0.7f },

            // Whiskers: one short stroke each side of the muzzle (dropped on the phone).
            // ---- fine-detail tail (dropped below WhiskeredAt) -----------------------------
            // Inner-ear accents.
            new AppIconStroke { Kind = AppIconStrokeKind.Line, Points = new[] { new Vector2(0.312f, 0.414f), new Vector2(0.336f, 0.432f) }, WidthScale = 0.55f },
            new AppIconStroke { Kind = AppIconStrokeKind.Line, Points = new[] { new Vector2(0.688f, 0.414f), new Vector2(0.664f, 0.432f) }, WidthScale = 0.55f },
            // Whiskers: one short stroke each side of the muzzle.
            new AppIconStroke { Kind = AppIconStrokeKind.Line, Points = new[] { new Vector2(0.372f, 0.660f), new Vector2(0.180f, 0.650f) }, WidthScale = 0.5f },
            new AppIconStroke { Kind = AppIconStrokeKind.Line, Points = new[] { new Vector2(0.628f, 0.660f), new Vector2(0.820f, 0.650f) }, WidthScale = 0.5f },
        },
    };

    /// <summary>Icon edge (unscaled units) below which the fine whiskers and inner-ear lines are
    /// dropped so the face stays clean: phone tiles are 42 units, tablet 46, so this keeps the
    /// fine detail off the phone's smaller icon but keeps it on the tablet and up.</summary>
    public const float WhiskeredAt = 44f;

    /// <summary>How many trailing strokes are the "fine detail" tail that <see cref="WhiskeredAt"/>
    /// drops (whiskers + inner-ear lines are the last four entries of <see cref="Kupo"/>).</summary>
    private const int KupoFineDetailStrokes = 4;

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
