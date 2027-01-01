using System.Numerics;
using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// "Crop as geometry" post images: the four nullable normalized crop fractions the desktop
/// app sends become a UV rect the feed card draws, or null (no crop) when any fraction is
/// missing or invalid. Also the cover-fit of the cropped sub-rect into the card box.
/// </summary>
public class ImageCropTests
{
    [Fact]
    public void Full_frame_crop_is_the_whole_texture()
    {
        var uv = ImageCrop.UvRect(0f, 0f, 1f, 1f);
        Assert.NotNull(uv);
        Assert.Equal(Vector2.Zero, uv!.Value.Uv0);
        Assert.Equal(Vector2.One, uv.Value.Uv1);
    }

    [Fact]
    public void Valid_geometry_maps_to_uv0_corner_and_uv1_far_corner()
    {
        var uv = ImageCrop.UvRect(0.1f, 0.2f, 0.3f, 0.4f);
        Assert.NotNull(uv);
        Assert.Equal(0.1f, uv!.Value.Uv0.X, 4);
        Assert.Equal(0.2f, uv.Value.Uv0.Y, 4);
        Assert.Equal(0.4f, uv.Value.Uv1.X, 4);
        Assert.Equal(0.6f, uv.Value.Uv1.Y, 4);
    }

    [Fact]
    public void Four_to_three_crop_geometry_round_trips()
    {
        // A 4000x3000 original cropped to a 4:3 card at (0.05, 0.1) with size (0.9, 0.8).
        var uv = ImageCrop.UvRect(0.05f, 0.1f, 0.9f, 0.8f);
        Assert.NotNull(uv);
        Assert.Equal(new Vector2(0.05f, 0.1f), uv!.Value.Uv0);
        Assert.Equal(0.95f, uv.Value.Uv1.X, 4);
        Assert.Equal(0.9f, uv.Value.Uv1.Y, 4);
    }

    [Fact]
    public void Crop_touching_the_far_edge_is_valid()
    {
        var uv = ImageCrop.UvRect(0.2f, 0.3f, 0.8f, 0.7f);
        Assert.NotNull(uv);
        Assert.Equal(1f, uv!.Value.Uv1.X, 4);
        Assert.Equal(1f, uv.Value.Uv1.Y, 4);
    }

    [Fact]
    public void Rounding_overshoot_within_tolerance_snaps_to_one()
    {
        // x+w = 1.00005 (float noise from the app) is accepted and clamped to 1.
        var uv = ImageCrop.UvRect(0.2f, 0.3f, 0.80005f, 0.70005f);
        Assert.NotNull(uv);
        Assert.Equal(1f, uv!.Value.Uv1.X, 5);
        Assert.Equal(1f, uv.Value.Uv1.Y, 5);
    }

    [Fact]
    public void Overshoot_past_tolerance_is_invalid()
    {
        Assert.Null(ImageCrop.UvRect(0.5f, 0f, 0.5f + 0.001f, 1f));
        Assert.Null(ImageCrop.UvRect(0f, 0.5f, 1f, 0.5f + 0.001f));
    }

    [Fact]
    public void Any_missing_fraction_means_no_crop()
    {
        Assert.Null(ImageCrop.UvRect(null, 0f, 1f, 1f));
        Assert.Null(ImageCrop.UvRect(0f, null, 1f, 1f));
        Assert.Null(ImageCrop.UvRect(0f, 0f, null, 1f));
        Assert.Null(ImageCrop.UvRect(0f, 0f, 1f, null));
        Assert.Null(ImageCrop.UvRect(null, null, null, null));
    }

    [Fact]
    public void Negative_origin_or_non_positive_size_is_invalid()
    {
        Assert.Null(ImageCrop.UvRect(-0.01f, 0f, 0.5f, 1f));
        Assert.Null(ImageCrop.UvRect(0f, -0.01f, 1f, 0.5f));
        Assert.Null(ImageCrop.UvRect(0f, 0f, 0f, 1f));
        Assert.Null(ImageCrop.UvRect(0f, 0f, 1f, 0f));
        Assert.Null(ImageCrop.UvRect(0f, 0f, -0.5f, 1f));
        Assert.Null(ImageCrop.UvRect(0f, 0f, 1f, -0.5f));
    }

    [Fact]
    public void Non_finite_fractions_are_invalid()
    {
        Assert.Null(ImageCrop.UvRect(float.NaN, 0f, 1f, 1f));
        Assert.Null(ImageCrop.UvRect(0f, 0f, float.PositiveInfinity, 1f));
    }

    [Fact]
    public void Cover_fit_of_a_cropped_region_keeps_its_own_aspect_and_centres()
    {
        // 400x300 crop (4:3) into a 300x300 box: scale = max(0.75, 1) = 1 -> 400x300 drawn from
        // boxMin.X + (300-400)/2 = 10 - 50 = -40, y unchanged, excess cropped by the clip rect.
        var (pos, size) = ImageCrop.CoverFit(new Vector2(10f, 20f), new Vector2(300f, 300f), 400f, 300f);
        Assert.Equal(-40f, pos.X, 3);
        Assert.Equal(20f, pos.Y, 3);
        Assert.Equal(400f, size.X, 3);
        Assert.Equal(300f, size.Y, 3);
    }

    [Fact]
    public void Cover_fit_scales_up_to_fill_never_squishes()
    {
        // 300x400 portrait into 600x300 box: scale = max(2, 0.75) = 2 -> 600x800, centered vertically.
        var (pos, size) = ImageCrop.CoverFit(Vector2.Zero, new Vector2(600f, 300f), 300f, 400f);
        Assert.Equal(600f, size.X, 3);
        Assert.Equal(800f, size.Y, 3);
        Assert.Equal(0f, pos.X, 3);
        Assert.Equal(-250f, pos.Y, 3);
    }

    [Fact]
    public void Cover_fit_degenerate_sizes_are_a_no_op()
    {
        var (pos, size) = ImageCrop.CoverFit(new Vector2(1f, 2f), new Vector2(3f, 4f), 0f, 100f);
        Assert.Equal(new Vector2(1f, 2f), pos);
        Assert.Equal(new Vector2(3f, 4f), size);
        var (pos2, size2) = ImageCrop.CoverFit(new Vector2(1f, 2f), new Vector2(0f, 4f), 100f, 100f);
        Assert.Equal(new Vector2(1f, 2f), pos2);
        Assert.Equal(new Vector2(0f, 4f), size2);
    }
}
