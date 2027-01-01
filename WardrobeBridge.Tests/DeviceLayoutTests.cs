using System.Numerics;
using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// Geometry of the two device shapes (Tablet / Phone): the shell's base size and the home-screen
/// launcher grid. These are the numbers the tablet shell passes to ImGui every frame, so a
/// regression (wrong base size, a phone grid that overflows its portrait width) fails here
/// instead of showing up as a clipped screen in-game.
/// </summary>
public class DeviceLayoutTests
{
    private const float Design = 1.3f; // the size slider's 100% (the design size)

    [Fact]
    public void Tablet_base_is_the_original_landscape_size()
    {
        Assert.Equal(new Vector2(760f, 520f), DeviceLayout.BaseSize(DeviceShapeKind.Tablet, 1f));
        Assert.Equal(new Vector2(760f * Design, 520f * Design), DeviceLayout.BaseSize(DeviceShapeKind.Tablet, Design));
    }

    [Fact]
    public void Phone_base_is_portrait_and_narrower_than_the_tablet()
    {
        var phone = DeviceLayout.BaseSize(DeviceShapeKind.Phone, 1f);
        Assert.Equal(new Vector2(342f, 612f), phone);
        Assert.True(phone.Y > phone.X, "the phone base must be portrait");
        Assert.True(phone.X < DeviceLayout.BaseSize(DeviceShapeKind.Tablet, 1f).X, "the phone base must be narrower than the tablet");
    }

    [Fact]
    public void Base_size_scales_linearly_with_the_size_slider()
    {
        foreach (var shape in new[] { DeviceShapeKind.Tablet, DeviceShapeKind.Phone })
        {
            var one = DeviceLayout.BaseSize(shape, 1f);
            var two = DeviceLayout.BaseSize(shape, 2f);
            Assert.Equal(one.X * 2f, two.X);
            Assert.Equal(one.Y * 2f, two.Y);
        }
    }

    [Fact]
    public void Phone_launcher_columns_fit_the_narrow_screen_at_the_design_size()
    {
        // Phone base is 342 wide (0.9 × the original 380); with the fixed 72-unit tiles that
        // yields 3 columns at the design size (the old 380 base gave 4). Whatever the count,
        // it must fit without overflow.
        var content = Design*(342f - 2f * 16f); // screen width minus the bezel on each side
        var cols = DeviceLayout.GridCols(DeviceShapeKind.Phone, Design, content);
        Assert.True(cols >= 3, $"phone launcher should keep at least 3 columns at design size, got {cols}");
        var tile = DeviceLayout.TileSize(DeviceShapeKind.Phone, Design);
        var gap = DeviceLayout.TileGap(DeviceShapeKind.Phone, Design);
        Assert.True(cols * tile.X + (cols - 1) * gap <= content + 0.01f);
    }

    [Fact]
    public void Tablet_launcher_keeps_its_wider_grid()
    {
        var content = Design*(760f - 2f * 16f);
        Assert.True(DeviceLayout.GridCols(DeviceShapeKind.Tablet, Design, content) >= 6,
            "the landscape tablet should keep its wide launcher grid");
    }

    [Fact]
    public void Phone_launcher_columns_never_overflow_the_narrow_width()
    {
        // The grid is centred on the content width, so a column count that does not fit would
        // push tiles past the screen edge. Check the whole slider range.
        var min = 1.3f * 0.6f;
        var max = 1.3f * 1.25f;
        foreach (var scale in new[] { min, Design, max })
        {
            var content = scale * (342f - 2f * 16f);
            var cols = DeviceLayout.GridCols(DeviceShapeKind.Phone, scale, content);
            var tile = DeviceLayout.TileSize(DeviceShapeKind.Phone, scale);
            var gap = DeviceLayout.TileGap(DeviceShapeKind.Phone, scale);
            var used = cols * tile.X + (cols - 1) * gap;
            Assert.True(used <= content + 0.01f, $"phone grid of {cols} cols uses {used} of {content} at scale {scale}");
        }
    }

    [Fact]
    public void Phone_rows_are_capped_so_the_launcher_stays_a_short_page()
    {
        // A generous height proves the phone grid stops at the cap while the tablet grid keeps
        // growing with the same height (the tablet has no row cap).
        var content = Design * 612f * 3f; // generous: more rows would fit if not capped
        Assert.Equal(DeviceLayout.PhoneMaxRows, DeviceLayout.GridRows(DeviceShapeKind.Phone, Design, content));
        Assert.True(DeviceLayout.GridRows(DeviceShapeKind.Tablet, Design, content) > DeviceLayout.PhoneMaxRows);
    }

    [Fact]
    public void Grid_always_has_at_least_one_cell_and_never_zero_or_negative()
    {
        foreach (var shape in new[] { DeviceShapeKind.Tablet, DeviceShapeKind.Phone })
        {
            Assert.Equal(1, DeviceLayout.GridCols(shape, 1f, 0f));
            Assert.Equal(1, DeviceLayout.GridRows(shape, 1f, 0f));
            Assert.True(DeviceLayout.GridCols(shape, 1f, 1f) >= 1);
            Assert.True(DeviceLayout.GridRows(shape, 1f, 1f) >= 1);
        }
    }

    [Fact]
    public void Tile_and_gap_are_shape_specific_and_positive()
    {
        foreach (var shape in new[] { DeviceShapeKind.Tablet, DeviceShapeKind.Phone })
        {
            var tile = DeviceLayout.TileSize(shape, 1f);
            Assert.True(tile.X > 0f && tile.Y > 0f);
            Assert.True(DeviceLayout.TileGap(shape, 1f) > 0f);
            Assert.True(DeviceLayout.IconSize(shape, 1f) <= tile.X);
            // Tile + icon scale with the slider, like everything else on the tablet.
            Assert.Equal(tile.X * 2f, DeviceLayout.TileSize(shape, 2f).X);
            Assert.Equal(DeviceLayout.TileGap(shape, 1f) * 2f, DeviceLayout.TileGap(shape, 2f));
        }
        Assert.NotEqual(DeviceLayout.TileSize(DeviceShapeKind.Tablet, 1f), DeviceLayout.TileSize(DeviceShapeKind.Phone, 1f));
    }

    [Fact]
    public void Six_default_apps_fit_the_phone_launcher_grid_on_two_rows()
    {
        // The launcher has six tiles (Penumbra, Settings, AetherLens, Kupo!, Messages,
        // Minimize); the phone grid must place all of them without a collision push.
        var contentX = Design * (342f - 2f * 16f);
        var contentY = Design * 612f;
        var cols = DeviceLayout.GridCols(DeviceShapeKind.Phone, Design, contentX);
        var rows = DeviceLayout.GridRows(DeviceShapeKind.Phone, Design, contentY);
        Assert.True(cols * 2 >= 6, $"phone grid is {cols}x{rows}: six apps need two rows");
        Assert.True(cols * rows >= 6);
    }
}
