using System.Numerics;

namespace WardrobeBridge.Security;

/// <summary>
/// Pure OPTICAL centring for a single symbol glyph drawn inside a pill — the status bar's
/// close (✖) and minimise (➖) pills.
///
/// The old draw sites centred the glyph inside the pill by removing the TEXT LINE BOX height
/// (<c>ImGui.GetTextLineHeight</c>) and the measured advance width (<c>ImGui.CalcTextSize</c>).
/// Both are wrong for a symbol: the advance includes the glyph's side bearings, and the line box
/// is the font's ascent+descent, not the ink. A Dingbat or emoji-minus glyph therefore sits
/// small and high inside its button.
///
/// The fix: the caller looks the glyph up in the ACTIVE font and passes its INK bounding box
/// (the <c>X0/Y0/X1/Y1</c> of ImGui's ImFontGlyph — the visible ink rect in draw coordinates
/// relative to the text origin). <see cref="Origin"/> returns the text origin that puts the
/// CENTRE of that ink box on the CENTRE of the pill.
///
/// This file is PURE (no ImGui, no Dalamud, no colours) so the geometry is unit-testable.
/// </summary>
public static class PillInk
{
    /// <summary>The rectangle of a glyph's INK relative to the text draw origin: X0/X1 horizontal
    /// bounds, Y0/Y1 vertical bounds (Y grows downward, the same convention as ImGui's
    /// <c>ImFontGlyph::X0/Y0/X1/Y1</c> and the draw list).</summary>
    public readonly record struct GlyphBox(float X0, float Y0, float X1, float Y1)
    {
        /// <summary>True when the box has positive area in both axes — a real ink rect. A
        /// degenerate (empty/inverted/NaN) box cannot be centred and must fall back.</summary>
        public bool IsUsable
            => float.IsFinite(X0) && float.IsFinite(Y0) && float.IsFinite(X1) && float.IsFinite(Y1)
               && X1 > X0 && Y1 > Y0;

        public float InkWidth => X1 - X0;
        public float InkHeight => Y1 - Y0;
        public float InkCentreX => (X0 + X1) * 0.5f;
        public float InkCentreY => (Y0 + Y1) * 0.5f;

        /// <summary>
        /// The SAME ink box at a draw scale: ImGui's <c>ImFontGlyph::X0/Y0/X1/Y1</c> are ATLAS
        /// pixels (the font's baked <c>FontSize</c>), while the draw code renders glyphs at
        /// <c>GetFontSize()</c> (that size times the window font scale). A ratio off 1 means the
        /// box must be scaled before <see cref="Origin"/> computes an origin, or the ink centre is
        /// the atlas-size centre while the glyph is drawn at the active size (it then sits off
        /// centre by <c>(ratio - 1) * InkCentre</c>).</summary>
        public GlyphBox Scaled(float ratio)
            => new(X0 * ratio, Y0 * ratio, X1 * ratio, Y1 * ratio);

        /// <summary>The draw-size ratio for an atlas built at <paramref name="atlasPx"/> drawn at
        /// <paramref name="drawPx"/>; 1 when the atlas size is unknown (never divide by 0).</summary>
        public static float Ratio(float atlasPx, float drawPx)
            => atlasPx > 0f && float.IsFinite(atlasPx) && float.IsFinite(drawPx) ? drawPx / atlasPx : 1f;
    }

    /// <summary>
    /// Where to draw the glyph so its INK is centred on the pill: the returned point is the text
    /// draw origin (the argument to <c>ImDrawList::AddText</c>) — the ink centre lands on the
    /// pill centre, so the leftover margin is equal on both sides in both axes.
    ///
    /// Returns <c>fallback</c> when <paramref name="ink"/> is degenerate (not usable) — the
    /// caller passes its existing line-box/advance centring so a missing or empty glyph keeps the
    /// old behaviour instead of jumping.
    /// </summary>
    public static Vector2 Origin(Vector2 pillMin, Vector2 pillMax, GlyphBox ink, Vector2 fallback)
    {
        if (!ink.IsUsable)
            return fallback;
        var pillCentreX = (pillMin.X + pillMax.X) * 0.5f;
        var pillCentreY = (pillMin.Y + pillMax.Y) * 0.5f;
        return new Vector2(pillCentreX - ink.InkCentreX, pillCentreY - ink.InkCentreY);
    }

    /// <summary>
    /// True when the ink box, drawn at <paramref name="origin"/>, leaves an equal margin on both
    /// sides of the pill in both axes (within <paramref name="tolerance"/>). The invariant the
    /// draw sites rely on — kept here so tests can assert the property, not a magic number.
    /// </summary>
    public static bool IsCentred(Vector2 pillMin, Vector2 pillMax, GlyphBox ink, Vector2 origin, float tolerance = 0.01f)
    {
        if (!ink.IsUsable)
            return false;
        var left = (origin.X + ink.X0) - pillMin.X;
        var right = pillMax.X - (origin.X + ink.X1);
        var top = (origin.Y + ink.Y0) - pillMin.Y;
        var bottom = pillMax.Y - (origin.Y + ink.Y1);
        return MathF.Abs(left - right) <= tolerance && MathF.Abs(top - bottom) <= tolerance;
    }
}
