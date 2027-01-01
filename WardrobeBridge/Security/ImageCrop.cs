using System.Numerics;

namespace WardrobeBridge.Security;

/// <summary>
/// Pure math for the "crop as geometry" post images: the desktop app stores the original
/// picture and sends the card's 4:3 crop as four normalized fractions (0..1 of the original's
/// width/height; crop_x/crop_y = top-left, crop_w/crop_h = size), omitted/null when the post
/// has no crop. The plugin turns that into an ImGui UV rect so the feed card shows the same
/// region the app's card shows; null = no crop (draw the whole texture cover-fit as before).
/// No ImGui / Dalamud here so the validity rules and the UV mapping are unit-testable.
/// </summary>
public static class ImageCrop
{
    /// <summary>Rounding tolerance for x+w / y+h (mirrors the app migration's check: a crop
    /// that ends at the right/bottom edge can sum to 1.0000001 after float math).</summary>
    public const float EdgeTolerance = 0.0001f;

    /// <summary>
    /// The normalized UV rect (uv0 = top-left, uv1 = bottom-right) for the crop geometry, or
    /// null when any fraction is missing or the geometry is invalid (negative origin, zero or
    /// negative size, or the rect runs past 1 on either axis beyond the rounding tolerance).
    /// All four must be present: null geometry means "no crop".
    /// </summary>
    public static (Vector2 Uv0, Vector2 Uv1)? UvRect(float? cropX, float? cropY, float? cropW, float? cropH)
    {
        if (cropX is not { } x || cropY is not { } y || cropW is not { } w || cropH is not { } h)
            return null;
        if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(w) || !float.IsFinite(h))
            return null;
        if (x < 0f || y < 0f || w <= 0f || h <= 0f)
            return null;
        if (x + w > 1f + EdgeTolerance || y + h > 1f + EdgeTolerance)
            return null;
        // A valid crop is inside the texture; clamp the tiny rounding overshoot so the UVs
        // never sample outside [0,1].
        var u1 = MathF.Min(1f, x + w);
        var v1 = MathF.Min(1f, y + h);
        return (new Vector2(x, y), new Vector2(u1, v1));
    }

    /// <summary>
    /// Cover-fit of a cropped region into a box: the texture sub-rect (w*h pixels of the
    /// original) is scaled up to fill the box without squishing (centered, excess cropped by
    /// the caller's clip rect), exactly like the uncropped cover draw but for the crop's own
    /// aspect. <paramref name="cropPxW"/> / <paramref name="cropPxH"/> are the region's pixel
    /// size in the source texture. Returns the draw position and draw size in screen pixels.
    /// </summary>
    public static (Vector2 Pos, Vector2 Size) CoverFit(Vector2 boxMin, Vector2 boxSize, float cropPxW, float cropPxH)
    {
        if (cropPxW <= 0f || cropPxH <= 0f || boxSize.X <= 0f || boxSize.Y <= 0f)
            return (boxMin, boxSize);
        var scale = MathF.Max(boxSize.X / cropPxW, boxSize.Y / cropPxH);
        var drawSize = new Vector2(cropPxW * scale, cropPxH * scale);
        var drawPos = boxMin + (boxSize - drawSize) * 0.5f;
        return (drawPos, drawSize);
    }
}
