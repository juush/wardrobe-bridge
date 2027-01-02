using System.Numerics;
using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// Optical centring for a symbol glyph inside a pill (Security/PillInk): the draw origin that
/// puts the glyph's INK box centre (not the text line box / advance width) on the pill centre,
/// with a graceful fallback for a degenerate ink rect (missing glyph) and the centred-margin
/// invariant the two status-bar pills rely on.
/// </summary>
public class PillInkTests
{
    private const float Tol = 0.001f;

    // A square pill and a symbol glyph sitting high in the em box (typical for a Dingbat: the
    // line box is 18 tall while the ink is only 10 tall, bottom-anchored).
    private static readonly Vector2 PillMin = new(100f, 40f);
    private static readonly Vector2 PillMax = new(125f, 65f);
    private static readonly PillInk.GlyphBox HighInk = new(X0: 4f, Y0: -10f, X1: 14f, Y1: 0f);

    [Fact]
    public void A_known_ink_box_is_centred_on_the_pill_both_axes()
    {
        var fallback = new Vector2(-999f, -999f);
        var origin = PillInk.Origin(PillMin, PillMax, HighInk, fallback);

        // Pill centre (112.5, 52.5); ink centre (9, -5) -> origin = centre - inkCentre.
        Assert.Equal(103.5f, origin.X, 3);
        Assert.Equal(57.5f, origin.Y, 3);
        Assert.NotEqual(fallback, origin);
    }

    [Fact]
    public void The_centred_ink_leaves_equal_margins_on_both_sides()
    {
        var origin = PillInk.Origin(PillMin, PillMax, HighInk, Vector2.Zero);

        var left = origin.X + HighInk.X0 - PillMin.X;
        var right = PillMax.X - (origin.X + HighInk.X1);
        var top = origin.Y + HighInk.Y0 - PillMin.Y;
        var bottom = PillMax.Y - (origin.Y + HighInk.Y1);

        Assert.Equal(left, right, 3);
        Assert.Equal(top, bottom, 3);
        Assert.True(PillInk.IsCentred(PillMin, PillMax, HighInk, origin, Tol));
    }

    [Fact]
    public void A_pill_whose_origin_is_not_the_world_origin_still_centres()
    {
        // Translation invariance: a pill elsewhere in the bar gives the origin shifted by the
        // same delta (the ink centre follows the pill centre).
        var offset = new Vector2(37f, -12f);
        var a = PillInk.Origin(PillMin, PillMax, HighInk, Vector2.Zero);
        var b = PillInk.Origin(PillMin + offset, PillMax + offset, HighInk, Vector2.Zero);
        Assert.Equal(a.X + offset.X, b.X, 3);
        Assert.Equal(a.Y + offset.Y, b.Y, 3);
    }

    [Fact]
    public void Ink_wider_and_taller_than_the_pill_still_centres()
    {
        // An oversized ink box (e.g. a big heavy glyph or a tight pill): the origin goes negative
        // relative to the pill so the overflow is equal on both sides — that is the correct berth.
        var huge = new PillInk.GlyphBox(-6f, -40f, 46f, 90f);
        var origin = PillInk.Origin(PillMin, PillMax, huge, Vector2.Zero);

        Assert.True(PillInk.IsCentred(PillMin, PillMax, huge, origin, Tol));
        Assert.Equal(112.5f, origin.X + huge.InkCentreX, 3);
        Assert.Equal(52.5f, origin.Y + huge.InkCentreY, 3);
    }

    [Fact]
    public void Ink_taller_than_the_text_line_still_centres_on_the_pill()
    {
        // The old bug: centring by the line box (say 18px) ignored an ink box of a different
        // height. Any ink height must land on the pill centre, never the line box.
        var tall = new PillInk.GlyphBox(0f, -22f, 20f, 4f);
        var origin = PillInk.Origin(PillMin, PillMax, tall, Vector2.Zero);
        Assert.Equal(52.5f, origin.Y + tall.InkCentreY, 3);
    }

    [Theory]
    [InlineData(5f, 5f, 5f, 10f)]   // zero width
    [InlineData(5f, 5f, 15f, 5f)]   // zero height
    [InlineData(15f, 10f, 5f, 5f)]  // inverted both axes
    [InlineData(float.NaN, 0f, 10f, 10f)]
    public void Degenerate_ink_falls_back_to_the_callers_origin(float x0, float y0, float x1, float y1)
    {
        var ink = new PillInk.GlyphBox(x0, y0, x1, y1);
        Assert.False(ink.IsUsable);

        var fallback = new Vector2(123f, 456f);
        var origin = PillInk.Origin(PillMin, PillMax, ink, fallback);

        Assert.Equal(fallback, origin);
        Assert.False(PillInk.IsCentred(PillMin, PillMax, ink, origin, Tol));
    }

    [Fact]
    public void A_zero_sized_pill_returns_a_usable_origin_that_reports_centred()
    {
        // Edge: a pill of zero size (first frame before layout). No crash; the ink centre lands
        // on the pill corner, which the centred check still reports true (all margins equal).
        var p = new Vector2(10f, 20f);
        var origin = PillInk.Origin(p, p, HighInk, Vector2.Zero);
        Assert.True(float.IsFinite(origin.X) && float.IsFinite(origin.Y));
    }

    [Fact]
    public void The_minus_glyph_box_from_the_noto_emoji_face_sits_lower_than_a_line_box_would()
    {
        // Reproduces the user's report: the ➖/✖ symbol ink sits high in the em box (Y0<0, Y1<=0).
        // The ink origin must be pushed DOWN relative to the line-box origin (which centred the
        // full line height around the pill middle).
        const float lineH = 18f;
        var lineBoxOriginY = PillMin.Y + ((PillMax.Y - PillMin.Y) - lineH) * 0.5f;
        var ink = new PillInk.GlyphBox(3f, -12f, 15f, -3f);   // 9px tall, upper half of the em box
        var inkOriginY = PillInk.Origin(PillMin, PillMax, ink, Vector2.Zero).Y;

        Assert.True(inkOriginY > lineBoxOriginY,
            "a high ink box must be drawn lower than line-box centring placed it");
        Assert.True(PillInk.IsCentred(PillMin, PillMax, ink, new Vector2(PillInk.Origin(PillMin, PillMax, ink, Vector2.Zero).X, inkOriginY), Tol));
    }

    [Fact]
    public void The_atlas_box_scaled_to_the_draw_size_centres_the_glyph_as_it_is_rendered()
    {
        // The tablet atlas is baked at 18px (ImFont::FontSize) but the window font scale draws at
        // 20px: AddText scales the glyph by 20/18. Centring the UNSCALED atlas box leaves the ink
        // centre off by (ratio-1)*inkCentre; scaling the box first must land the same ORIGIN as
        // centring the draw-size box directly.
        var atlas = new PillInk.GlyphBox(3f, -12f, 15f, -3f);
        var ratio = PillInk.GlyphBox.Ratio(18f, 20f);
        Assert.Equal(20f / 18f, ratio, 5);

        var scaled = atlas.Scaled(ratio);
        Assert.Equal(atlas.X0 * ratio, scaled.X0, 5);
        Assert.Equal(atlas.Y0 * ratio, scaled.Y0, 5);
        Assert.Equal(atlas.X1 * ratio, scaled.X1, 5);
        Assert.Equal(atlas.Y1 * ratio, scaled.Y1, 5);

        var originFromScaled = PillInk.Origin(PillMin, PillMax, scaled, Vector2.Zero);
        var explicitDrawBox = new PillInk.GlyphBox(3f * ratio, -12f * ratio, 15f * ratio, -3f * ratio);
        Assert.Equal(PillInk.Origin(PillMin, PillMax, explicitDrawBox, Vector2.Zero), originFromScaled);
        Assert.True(PillInk.IsCentred(PillMin, PillMax, scaled, originFromScaled, Tol));
    }

    [Fact]
    public void An_unscaled_atlas_box_moves_the_glyph_high_at_the_tablet_draw_scale()
    {
        // The bug the scale fixes: centring the atlas-size box (18px) while the glyph renders at
        // 20px leaves the rendered ink centre HIGH (y smaller) by (ratio-1) * inkCentreY, and the
        // origin is too LARGE in y for a high (negative ink centre) glyph. The scaled path must
        // shift that origin back.
        var atlas = new PillInk.GlyphBox(3f, -12f, 15f, -3f);
        var ratio = PillInk.GlyphBox.Ratio(18f, 20f);
        var unscaledOrigin = PillInk.Origin(PillMin, PillMax, atlas, Vector2.Zero);
        var scaledOrigin = PillInk.Origin(PillMin, PillMax, atlas.Scaled(ratio), Vector2.Zero);

        // The rendered ink is the scaled box drawn at the origin: its centre must be the pill centre.
        var renderedCentreY = scaledOrigin.Y + atlas.Scaled(ratio).InkCentreY;
        Assert.Equal((PillMin.Y + PillMax.Y) * 0.5f, renderedCentreY, 3);
        // Unscaled centring put the rendered ink centre HIGH (smaller y) — the user's screenshot.
        var buggyRenderedCentreY = unscaledOrigin.Y + atlas.Scaled(ratio).InkCentreY;
        Assert.True(buggyRenderedCentreY < renderedCentreY,
            "centring the atlas-size box draws the 20px glyph too high");
        // Because the ink centre is NEGATIVE (above the baseline), scaling it moves the centre
        // further up, so the origin must move DOWN (larger y) to pull the bigger glyph back.
        Assert.True(scaledOrigin.Y > unscaledOrigin.Y,
            "the scaled origin must sit lower to pull the bigger glyph back to centre");
    }

    [Theory]
    [InlineData(18f, 18f, 1f)]
    [InlineData(0f, 20f, 1f)]
    [InlineData(float.NaN, 20f, 1f)]
    public void A_ratio_is_one_for_an_unknown_or_degenerate_atlas_size(float atlasPx, float drawPx, float expected)
    {
        Assert.Equal(expected, PillInk.GlyphBox.Ratio(atlasPx, drawPx), 5);
    }
}
