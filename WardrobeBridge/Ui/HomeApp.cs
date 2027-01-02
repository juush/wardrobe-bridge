using System.Numerics;

namespace WardrobeBridge.Ui;

/// <summary>
/// An app on the tablet's home screen. One tile, one grid cell, draggable and snappable — all
/// apps follow the same rules. State lives here (position, drag bookkeeping); TabletPanel
/// draws them and acts on a click.
/// </summary>
internal sealed class HomeApp
{
    public required string Id { get; init; }
    public required string Label { get; init; }
    public required string Glyph { get; init; }
    /// <summary>Optional raster icon for the tile: the file name (under the plugin config
    /// folder's <c>icons/</c> dir, see <see cref="WardrobeBridge.Security.AppTileIcon"/>) that the
    /// shell extracts from the bundled asset and draws in place of the line icon / glyph. Null
    /// keeps the vector line icon (AppIcon) or the centred glyph — the default for every app
    /// that has not opted into an image.</summary>
    public string? IconImage { get; init; }
    public Vector4 IconColor { get; init; } = TabletChrome.Accent;
    /// <summary>Cell used when no position has been saved yet.</summary>
    public int DefaultCol { get; init; }
    public int DefaultRow { get; init; }

    /// <summary>Current grid cell; -1 = not placed yet.</summary>
    public int Col { get; set; } = -1;
    public int Row { get; set; } = -1;

    // Drag state (per app, shared rules).
    public bool Dragging { get; set; }
    public bool DragMoved { get; set; }
    public int DragStartCol { get; set; }
    public int DragStartRow { get; set; }

    /// <summary>Home-icon hover-lift progress (0..1, Security/IconHover): null until the grid
    /// first draws the tile, then eased toward 1 while hovered and back to 0 on hover-out.
    /// Purely visual — the tile's hit/click rect never changes.</summary>
    public float? HoverT { get; set; }

    /// <summary>The tile's DRAWN position (Security/TileSpring): trails the logical cell
    /// position with a lightly underdamped spring so drag/snap movements glide instead of
    /// teleporting. Null until the grid first draws the tile (initialised to the logical
    /// position — a tile never flies in from nowhere). Purely visual: the hit/click rect stays
    /// on the logical cell.</summary>
    public Vector2? VisualPos { get; set; }

    /// <summary>The drawn position's spring velocity, persisted per tile between frames (see
    /// TileSpring.Step's semi-implicit integration).</summary>
    public Vector2 VisualVel { get; set; }

    /// <summary>Loads the saved cell if it is inside the current grid.</summary>
    public void Init(int cols, int rows)
    {
        if (Col < 0 || Col >= cols || Row < 0 || Row >= rows)
        {
            Col = Math.Clamp(DefaultCol < 0 ? cols / 2 : DefaultCol, 0, cols - 1);
            Row = Math.Clamp(DefaultRow, 0, rows - 1);
        }
    }

    public Vector2 CellPos(int idx, float gridX, float gridY, float tileW, float tileH, float gap)
        => new(gridX + Col * (tileW + gap), gridY + Row * (tileH + gap));
}
