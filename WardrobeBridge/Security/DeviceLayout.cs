using System.Numerics;

namespace WardrobeBridge.Security;

/// <summary>
/// The two device shapes the tablet UI can take, as a pure value the geometry below understands.
/// Mirrors <c>WardrobeBridge.DeviceShape</c> (same member names and order) so the game-facing
/// enum and this testable copy stay in step; the shell converts with
/// <c>DeviceLayout.Of(Configuration.Shape)</c>.
/// </summary>
public enum DeviceShapeKind
{
    Tablet = 0,
    Phone = 1,
}

/// <summary>
/// Geometry of the two device shapes the tablet UI can take. Pure math (no ImGui, no Dalamud)
/// so the shell's sizes and the home-screen grid can be unit-tested without the game.
/// Tablet keeps the original landscape 760×520 base; Phone is a narrow portrait 342×612 base
/// (roughly 9:16, 10% smaller than the original 380×680). The size slider scales whichever
/// shape is active.
/// </summary>
public static class DeviceLayout
{
    /// <summary>Landscape tablet base size (scaled by the size slider).</summary>
    public static readonly Vector2 TabletBase = new(760f, 520f);

    /// <summary>Portrait phone base size (scaled by the size slider). 0.9 × the original
    /// 380×680 so the phone shape sits 10% smaller on screen; same 9:16-ish ratio.</summary>
    public static readonly Vector2 PhoneBase = new(342f, 612f);

    /// <summary>Maps the plugin config's device shape onto the pure geometry enum (the two enums
    /// share member names and order). Unknown values fall back to Tablet so a future shape can
    /// never zero the window.</summary>
    public static DeviceShapeKind Of(int shape)
        => (DeviceShapeKind)shape == DeviceShapeKind.Phone ? DeviceShapeKind.Phone : DeviceShapeKind.Tablet;

    /// <summary>The tablet's base size for the given shape and scale.</summary>
    public static Vector2 BaseSize(DeviceShapeKind shape, float scale)
    {
        var b = shape == DeviceShapeKind.Phone ? PhoneBase : TabletBase;
        return new Vector2(b.X * scale, b.Y * scale);
    }

    /// <summary>Home-screen tile size. Phone tiles are a little bigger relative to the narrow
    /// portrait screen, so ~4 fit per row (six apps in two rows); tablet keeps its original tile.
    /// </summary>
    public static Vector2 TileSize(DeviceShapeKind shape, float scale)
        => shape == DeviceShapeKind.Phone
            ? new Vector2(72f * scale, 84f * scale)
            : new Vector2(84f * scale, 96f * scale);

    /// <summary>Gap between home-screen tiles.</summary>
    public static float TileGap(DeviceShapeKind shape, float scale)
        => (shape == DeviceShapeKind.Phone ? 12f : 14f) * scale;

    /// <summary>Size of the square app icon inside a tile.</summary>
    public static float IconSize(DeviceShapeKind shape, float scale)
        => (shape == DeviceShapeKind.Phone ? 42f : 46f) * scale;

    /// <summary>How many grid columns fit in the given content width (at least 1).</summary>
    public static int GridCols(DeviceShapeKind shape, float scale, float contentWidth)
    {
        var t = TileSize(shape, scale);
        var gap = TileGap(shape, scale);
        return Math.Max(1, (int)((contentWidth + gap) / (t.X + gap)));
    }

    /// <summary>How many grid rows fit in the given content height (at least 1). Phone caps
    /// rows so the launcher reads as a phone page rather than a stretched tablet grid.</summary>
    public static int GridRows(DeviceShapeKind shape, float scale, float contentHeight)
    {
        var t = TileSize(shape, scale);
        var gap = TileGap(shape, scale);
        var rows = Math.Max(1, (int)((contentHeight + gap) / (t.Y + gap)));
        return shape == DeviceShapeKind.Phone ? Math.Min(rows, PhoneMaxRows) : rows;
    }

    /// <summary>Row cap on the phone launcher: five rows of big tiles already fills the portrait
    /// home page without a scroll, so the grid stops growing past that.</summary>
    public const int PhoneMaxRows = 5;
}
