using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// Drop resolution for the home-screen launcher grid: a dropped tile may never share a cell with
/// another tile, so an occupied drop cell resolves to the nearest free cell by distance.
/// </summary>
public class HomeGridTests
{
    private static (int Col, int Row) Resolve(int cols, int rows, IEnumerable<(int Col, int Row)> taken, int dropCol, int dropRow)
    {
        var set = new HashSet<(int, int)>(taken);
        return HomeGrid.Resolve(cols, rows, (c, r) => set.Contains((c, r)), dropCol, dropRow);
    }

    [Fact]
    public void Empty_grid_returns_the_drop_cell()
    {
        Assert.Equal((2, 1), Resolve(4, 3, Array.Empty<(int, int)>(), 2, 1));
    }

    [Fact]
    public void Free_drop_cell_is_kept_even_when_the_grid_is_busy_elsewhere()
    {
        var taken = new[] { (0, 0), (1, 0), (0, 1) };
        Assert.Equal((2, 1), Resolve(3, 2, taken, 2, 1));
    }

    [Fact]
    public void Occupied_drop_cell_resolves_to_the_nearest_free_ring_cell()
    {
        // Drop on the occupied centre of a 3x3 grid: all eight neighbours are one Chebyshev step
        // away and equally far in Euclidean distance, so the tie breaks by row-major order
        // (top-most row first, left-most column first) — the cell directly above the drop.
        Assert.Equal((1, 0), Resolve(3, 3, new[] { (1, 1) }, 1, 1));
        // Block the whole top row: the next ring-1 cell in row-major order is the middle-left one.
        Assert.Equal((0, 1), Resolve(3, 3, new[] { (1, 1), (0, 0), (1, 0), (2, 0) }, 1, 1));
        // Block that too: the middle-right cell is next.
        Assert.Equal((2, 1), Resolve(3, 3, new[] { (1, 1), (0, 0), (1, 0), (2, 0), (0, 1) }, 1, 1));
    }

    [Fact]
    public void Nearest_wins_by_distance_not_row_major_scan_across_rings()
    {
        // 4x1 strip, drop on the occupied cell 0: the old row-major resolver would scan from the
        // start; the nearest free cell is (1, 0), one step right.
        Assert.Equal((1, 0), Resolve(4, 1, new[] { (0, 0) }, 0, 0));
        // 1x5 column, drop on occupied cell 2: the two ring-1 neighbours (one row up, one row
        // down) are equally far apart, so the row-major tiebreak picks the top-most one.
        Assert.Equal((0, 1), Resolve(1, 5, new[] { (0, 2) }, 0, 2));
        // A free ring-2 cell is only reached after EVERY free ring-1 cell is exhausted: with the
        // whole ring 1 around the centre blocked, the first free cell in ring 2 wins by the
        // Euclidean tiebreak (orthogonal before diagonal, then row-major).
        var ring1 = new List<(int Col, int Row)> { (2, 2) };
        for (var r = 1; r <= 3; r++)
            for (var c = 1; c <= 3; c++)
                if ((c, r) != (2, 2)) ring1.Add((c, r));
        // 5x5: ring 2 starts at row 0 / col 0; (2, 0) is 2 rows above the drop, distance 2.
        Assert.Equal((2, 0), Resolve(5, 5, ring1, 2, 2));
    }

    [Fact]
    public void Full_grid_stays_in_place_at_the_clamped_drop_cell()
    {
        var all = new List<(int Col, int Row)>();
        for (var r = 0; r < 2; r++)
            for (var c = 0; c < 2; c++)
                all.Add((c, r));
        Assert.Equal((1, 1), Resolve(2, 2, all, 1, 1));
        // Out-of-range drop cells clamp into the grid first.
        Assert.Equal((1, 0), Resolve(2, 2, all, 9, -4));
    }

    [Fact]
    public void Out_of_range_drop_clamps_to_the_nearest_in_bounds_free_cell()
    {
        // Dropping past the right edge (the tile follows the cursor out of the grid) picks the
        // closest in-bounds cell.
        Assert.Equal((2, 0), Resolve(3, 2, Array.Empty<(int, int)>(), 7, 0));
        // With the clamped cell occupied, the nearest free cell to it is one step up/left; the
        // row-major tiebreak picks the left neighbour.
        Assert.Equal((1, 0), Resolve(3, 2, new[] { (2, 0) }, 7, 0));
    }

    [Fact]
    public void Symmetry_sanity_mirrored_drops_resolve_mirrored()
    {
        // A 5x5 grid with a symmetric obstacle ring: two drops mirrored across the vertical centre
        // line must resolve to mirrored cells.
        var taken = new[]
        {
            (2, 2), (1, 2), (3, 2),
            (2, 1), (2, 3),
        };
        var left = Resolve(5, 5, taken, 0, 2);
        var right = Resolve(5, 5, taken, 4, 2);
        Assert.Equal((0, 2), left);
        Assert.Equal((4, 2), right);
        Assert.Equal(4, left.Col + right.Col);

        // A 1x3 column with the middle blocked: the two remaining cells are equidistant and the
        // tie breaks deterministically (row-major, top first).
        Assert.Equal((0, 0), Resolve(1, 3, new[] { (0, 1) }, 0, 1));
        // Mirrored drop on the other side of the blocked middle in a 3x1 row: left/right mirror.
        var a = Resolve(3, 1, new[] { (1, 0) }, 0, 0);
        var b = Resolve(3, 1, new[] { (1, 0) }, 2, 0);
        Assert.Equal((0, 0), a);
        Assert.Equal((2, 0), b);
    }

    [Fact]
    public void Resolver_never_returns_an_occupied_cell_when_a_free_one_exists()
    {
        // Exhaustive small-grid check: for every drop cell of a 3x3 with the centre blocked the
        // result must be in bounds and free.
        for (var col = 0; col < 3; col++)
        {
            for (var row = 0; row < 3; row++)
            {
                var (c, r) = Resolve(3, 3, new[] { (1, 1) }, col, row);
                Assert.InRange(c, 0, 2);
                Assert.InRange(r, 0, 2);
                Assert.False(c == 1 && r == 1, "resolved onto an occupied cell");
            }
        }
    }

    [Fact]
    public void Id_map_overload_ignores_the_dragged_tile_itself()
    {
        // The dragged tile occupies its old cell; that cell must be considered free for itself.
        var positions = new Dictionary<string, (int Col, int Row)>
        {
            ["penumbra"] = (0, 0),
            ["settings"] = (1, 0),
        };
        // Dragging "settings" back onto its own start keeps it there.
        Assert.Equal((1, 0), HomeGrid.Resolve(3, 2, positions, "settings", 1, 0));
        // Dragging "settings" onto penumbra's cell must resolve off it: the dragged tile is
        // ignored as an obstacle, so its own cell (1, 0) is the ring-1 tiebreak winner.
        var resolved = HomeGrid.Resolve(3, 2, positions, "settings", 0, 0);
        Assert.NotEqual((0, 0), resolved);
        Assert.Equal((1, 0), resolved);
    }
}
