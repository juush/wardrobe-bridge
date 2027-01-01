namespace WardrobeBridge.Security;

/// <summary>
/// Pure home-screen grid logic: where a tile actually lands when it is dropped on an occupied
/// cell. Two tiles may never share a cell, so a drop (or the live snap preview) resolves to the
/// nearest cell that is free for that tile. Kept free of ImGui and Dalamud so
/// WardrobeBridge.Tests can exercise it without the game.
/// </summary>
public static class HomeGrid
{
    /// <summary>
    /// The cell a tile lands on when dropped at <paramref name="dropCol"/>, <paramref name="dropRow"/>.
    /// The drop cell itself wins if it is inside the grid and not occupied by another tile;
    /// otherwise the nearest free cell wins (an empty grid therefore returns the drop cell, and a
    /// full grid returns the drop cell clamped into bounds so the tile stays put).
    /// </summary>
    /// <param name="cols">Grid width in cells (at least 1).</param>
    /// <param name="rows">Grid height in cells (at least 1).</param>
    /// <param name="isTaken">True when the cell is occupied by another tile.</param>
    /// <param name="dropCol">Column the tile was dropped on.</param>
    /// <param name="dropRow">Row the tile was dropped on.</param>
    public static (int Col, int Row) Resolve(int cols, int rows, Func<int, int, bool> isTaken, int dropCol, int dropRow)
    {
        cols = Math.Max(1, cols);
        rows = Math.Max(1, rows);
        var startCol = Math.Clamp(dropCol, 0, cols - 1);
        var startRow = Math.Clamp(dropRow, 0, rows - 1);
        if (!isTaken(startCol, startRow))
            return (startCol, startRow);

        // Ring search: walk every cell inside the Chebyshev square of radius r around the drop
        // cell and return the closest free one. Ties break by smallest Euclidean distance, then
        // row-major order (top-most row first, left-most column first) so the result is stable
        // on every frame of a drag.
        var best = (Col: startCol, Row: startRow);
        var bestDistSq = long.MaxValue;
        var bestRing = int.MaxValue;
        var maxRing = Math.Max(cols, rows);
        for (var r = 1; r <= maxRing; r++)
        {
            var found = false;
            for (var row = startRow - r; row <= startRow + r; row++)
            {
                if (row < 0 || row >= rows) continue;
                for (var col = startCol - r; col <= startCol + r; col++)
                {
                    if (col < 0 || col >= cols) continue;
                    // Only the square's border belongs to this ring (the interior was the
                    // previous rings).
                    if (Math.Max(Math.Abs(col - startCol), Math.Abs(row - startRow)) != r) continue;
                    if (isTaken(col, row)) continue;
                    var dCol = col - startCol;
                    var dRow = row - startRow;
                    var distSq = (long)dCol * dCol + (long)dRow * dRow;
                    if (r < bestRing || (r == bestRing && distSq < bestDistSq))
                    {
                        best = (col, row);
                        bestDistSq = distSq;
                        bestRing = r;
                        found = true;
                    }
                }
            }
            if (found)
                return best;
        }
        // Every cell is occupied: stay where we were dropped (clamped into the grid).
        return best;
    }

    /// <summary>
    /// Convenience overload over a string app-id → cell map. The tile with
    /// <paramref name="selfId"/> is ignored so a dragged tile never blocks itself.
    /// </summary>
    public static (int Col, int Row) Resolve(
        int cols,
        int rows,
        IReadOnlyDictionary<string, (int Col, int Row)> positions,
        string? selfId,
        int dropCol,
        int dropRow)
    {
        return Resolve(cols, rows, (c, r) =>
        {
            foreach (var kv in positions)
            {
                if (selfId is not null && kv.Key == selfId) continue;
                if (kv.Value.Col == c && kv.Value.Row == r) return true;
            }
            return false;
        }, dropCol, dropRow);
    }
}
