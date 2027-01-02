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
        // Real phone content rect at the design size: 342 - 2 * 16 bezel - 10 content inset.
        var content = Design * (342f - 2f * 16f) - 10f;
        var cols = DeviceLayout.GridCols(DeviceShapeKind.Phone, Design, content);
        Assert.Equal(4, cols); // the 4-column contract: tiles unchanged (72 * scale), tighter gap
        var tile = DeviceLayout.TileSize(DeviceShapeKind.Phone, Design);
        var gap = DeviceLayout.TileGap(DeviceShapeKind.Phone, Design);
        Assert.True(cols * tile.X + (cols - 1) * gap <= content + 0.01f);
        // Tiles keep their original size: the 4-column fit comes from the gap, not smaller tiles.
        Assert.Equal(new Vector2(72f, 84f) * Design, tile);
    }

    [Fact]
    public void Phone_launcher_needs_4_columns_from_the_design_size_up()
    {
        // The grid must keep 4 columns from the 100% design size (1.3) upward so the layout does
        // not change as the user grows the tablet; below design size 3 columns still fit.
        var tile = DeviceLayout.TileSize(DeviceShapeKind.Phone, 1f);
        var gap = DeviceLayout.TileGap(DeviceShapeKind.Phone, 1f);
        Assert.Equal(new Vector2(72f, 84f), tile);
        Assert.True(gap < 12f, "the phone gap is reduced from the old 12 units");
        var min = 1.3f * 0.6f;
        var max = 1.3f * 1.25f;
        var scalesAtOrAboveDesign = new[] { Design, Design * 1.1f, Design * 1.25f };
        foreach (var scale in scalesAtOrAboveDesign)
        {
            var content = scale * (342f - 2f * 16f) - 10f;
            Assert.Equal(4, DeviceLayout.GridCols(DeviceShapeKind.Phone, scale, content));
        }
        foreach (var scale in new[] { min, Design })
        {
            var content = scale * (342f - 2f * 16f) - 10f;
            Assert.True(DeviceLayout.GridCols(DeviceShapeKind.Phone, scale, content) >= 3,
                $"phone grid keeps at least 3 columns at scale {scale}");
        }
        var contentMax = max * (342f - 2f * 16f) - 10f;
        Assert.True(DeviceLayout.GridCols(DeviceShapeKind.Phone, max, contentMax) >= 3);
    }

    [Fact]
    public void Phone_grid_has_6_rows_at_the_design_size()
    {
        // Content height = 612 - 2 * 16 bezel - 4 top inset - (4 bottom inset + 30 status bar).
        var contentY = Design * 612f - 2f * 16f - 4f - (4f + 30f * Design);
        var rows = DeviceLayout.GridRows(DeviceShapeKind.Phone, Design, contentY);
        Assert.True(rows >= 6, $"phone grid should have at least 6 rows at the design size, got {rows}");
        var tile = DeviceLayout.TileSize(DeviceShapeKind.Phone, Design);
        Assert.Equal(new Vector2(72f, 84f) * Design, tile);
        var gap = DeviceLayout.TileGap(DeviceShapeKind.Phone, Design);
        var sixRows = 6f * tile.Y + 5f * gap;
        Assert.True(sixRows <= contentY - 14f * Design + 0.01f,
            $"six rows ({sixRows}) must fit the content height ({contentY}) below the 14-unit grid top offset");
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
    public void Phone_rows_grow_with_the_content_height_like_the_tablet()
    {
        // Phone rows now derive from the actual content height (no row cap), so tiles can be
        // placed near the bottom of the tall portrait screen. More height = more rows for both
        // shapes, and the phone is never capped below what physically fits.
        var contentY = Design * 612f;
        var phoneTile = DeviceLayout.TileSize(DeviceShapeKind.Phone, Design);
        var phoneGap = DeviceLayout.TileGap(DeviceShapeKind.Phone, Design);
        var fit = Math.Max(1, (int)((contentY + phoneGap) / (phoneTile.Y + phoneGap)));
        Assert.Equal(fit, DeviceLayout.GridRows(DeviceShapeKind.Phone, Design, contentY));
        Assert.True(DeviceLayout.GridRows(DeviceShapeKind.Phone, Design, contentY * 3f)
                    > DeviceLayout.GridRows(DeviceShapeKind.Phone, Design, contentY),
            "the phone grid must keep growing with the height, not stop at a cap");
        // The tablet contract is unchanged: rows still follow its content height with no cap.
        var tabletTile = DeviceLayout.TileSize(DeviceShapeKind.Tablet, Design);
        var tabletGap = DeviceLayout.TileGap(DeviceShapeKind.Tablet, Design);
        Assert.Equal(Math.Max(1, (int)((contentY + tabletGap) / (tabletTile.Y + tabletGap))),
            DeviceLayout.GridRows(DeviceShapeKind.Tablet, Design, contentY));
    }

    [Fact]
    public void Phone_grid_at_the_design_size_has_room_near_the_bottom()
    {
        // The natural phone grid at the 342x612 base: rows from the design-size content height
        // must cover at least the five rows the old cap allowed (and more if they fit).
        var contentY = Design * 612f;
        var rows = DeviceLayout.GridRows(DeviceShapeKind.Phone, Design, contentY);
        Assert.True(rows >= 5, $"phone launcher should fit at least 5 rows at the design size, got {rows}");
        var used = rows * DeviceLayout.TileSize(DeviceShapeKind.Phone, Design).Y
                   + (rows - 1) * DeviceLayout.TileGap(DeviceShapeKind.Phone, Design);
        Assert.True(used <= contentY + 0.01f, $"phone grid of {rows} rows uses {used} of {contentY}");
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
        // The launcher has six tiles (Penumbra, AetherLens, Kupo!, Messages, Minimize and the
        // sixth slot); the phone grid must place all of them without a collision push.
        var contentX = Design * (342f - 2f * 16f);
        var contentY = Design * 612f;
        var cols = DeviceLayout.GridCols(DeviceShapeKind.Phone, Design, contentX);
        var rows = DeviceLayout.GridRows(DeviceShapeKind.Phone, Design, contentY);
        Assert.True(cols * 2 >= 6, $"phone grid is {cols}x{rows}: six apps need two rows");
        Assert.True(cols * rows >= 6);
    }
}
