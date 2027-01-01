using System.Buffers.Binary;
using System.Text;

namespace WardrobeBridge.Security;

/// <summary>
/// Pure (no Dalamud/game references) data model for the baked emoji atlas used by the messenger
/// to draw the astral catalog glyphs (U+1F300+) that ImGui's 16-bit font-atlas ranges cannot
/// carry. The atlas ships as an embedded PNG (`Assets/emoji-atlas.png`) plus a small text
/// manifest (`Assets/emoji-atlas.txt`) generated offline by `tools/emoji_atlas.py`:
///
///     cell=48
///     1F604=0,0
///     1F601=1,0
///     ...
///
/// Each line maps a codepoint (hex, no U+) to the atlas cell (column,row); cell pixels are
/// square. The reader parses the manifest, exposes a codepoint -> cell lookup and the UV rect
/// for a cell; the plugin's EmojiAtlas wraps this with a Dalamud texture. Keeping the parsing
/// and the UV math here means the xUnit suite can drive it directly (no image decoding, no
/// game assemblies).
/// </summary>
public sealed class EmojiAtlasData
{
    /// <summary>A square cell in the atlas: column/row index and the cell pixel size.</summary>
    public readonly record struct Cell(int Column, int Row);

    private readonly Dictionary<int, Cell> _cells;
    private readonly HashSet<int> _astral;

    /// <summary>Atlas cell edge in pixels (the PNG is <c>Columns*Cell</c> x <c>Rows*Cell</c>).</summary>
    public int CellSize { get; }

    /// <summary>Number of columns in the atlas grid (derived from the manifest's max column).</summary>
    public int Columns { get; }

    /// <summary>Number of rows in the atlas grid (derived from the manifest's max row).</summary>
    public int Rows { get; }

    /// <summary>How many codepoint -> cell mappings the manifest carries.</summary>
    public int Count => _cells.Count;

    private EmojiAtlasData(Dictionary<int, Cell> cells, int cellSize, int columns, int rows, HashSet<int> astral)
    {
        _cells = cells;
        CellSize = cellSize;
        Columns = columns;
        Rows = rows;
        _astral = astral;
    }

    /// <summary>An empty atlas: every lookup misses and <see cref="Columns"/>/<see cref="Rows"/>
    /// are zero. Used as the "not loaded / invalid manifest" sentinel so draw paths can fall
    /// back without null checks.</summary>
    public static EmojiAtlasData Empty { get; } = new(new Dictionary<int, Cell>(), 0, 0, 0, new HashSet<int>());

    /// <summary>
    /// Parses a manifest string. Accepts <c>cell=N</c> and <c>HEX=col,row</c> lines; blank lines
    /// and <c>#</c> comments are ignored. Returns <see cref="Empty"/> (never throws) when the
    /// text is missing, has no <c>cell=</c> line, has no valid mapping, or has a bad cell size.
    /// </summary>
    public static EmojiAtlasData Parse(string? manifest)
    {
        if (string.IsNullOrWhiteSpace(manifest))
            return Empty;
        try
        {
            var cells = new Dictionary<int, Cell>();
            var cellSize = 0;
            var maxCol = -1;
            var maxRow = -1;
            foreach (var raw in manifest.Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line[0] == '#')
                    continue;
                var eq = line.IndexOf('=');
                if (eq <= 0)
                    continue;
                var key = line.Substring(0, eq).Trim();
                var value = line.Substring(eq + 1).Trim();
                if (key.Equals("cell", StringComparison.OrdinalIgnoreCase))
                {
                    if (int.TryParse(value, out var c) && c > 0 && c <= 256)
                        cellSize = c;
                    continue;
                }
                if (!int.TryParse(key, System.Globalization.NumberStyles.HexNumber,
                        System.Globalization.CultureInfo.InvariantCulture, out var cp))
                    continue;
                var comma = value.IndexOf(',');
                if (comma <= 0)
                    continue;
                if (!int.TryParse(value.Substring(0, comma).Trim(), out var col) || col < 0)
                    continue;
                if (!int.TryParse(value.Substring(comma + 1).Trim(), out var row) || row < 0)
                    continue;
                cells[cp] = new Cell(col, row);
                if (col > maxCol) maxCol = col;
                if (row > maxRow) maxRow = row;
            }
            if (cellSize == 0 || cells.Count == 0)
                return Empty;
            return new EmojiAtlasData(cells, cellSize, maxCol + 1, maxRow + 1, AstralSetFor(cells.Keys));
        }
        catch
        {
            return Empty;
        }
    }

    /// <summary>True when the atlas carries a cell for <paramref name="codepoint"/>.</summary>
    public bool TryGetCodepoint(int codepoint, out Cell cell) => _cells.TryGetValue(codepoint, out cell);

    /// <summary>
    /// Looks up a glyph string: the first codepoint is used (the catalog glyphs are single
    /// codepoint astral emoji; any variation selector-16 suffix is ignored). Returns false for
    /// null/empty, non-astral codepoints and codepoints the manifest does not carry.
    /// </summary>
    public bool TryGetGlyph(string? glyph, out Cell cell)
    {
        cell = default;
        if (string.IsNullOrEmpty(glyph))
            return false;
        if (!TryReadFirstCodepoint(glyph!, out var cp))
            return false;
        if (!IsAstral(cp))
            return false;
        return _cells.TryGetValue(cp, out cell);
    }

    /// <summary>UV rect (U0,V0,U1,V1) of a cell in the atlas, normalised to the atlas pixel size
    /// (<see cref="Columns"/>*<see cref="CellSize"/> x <see cref="Rows"/>*<see cref="CellSize"/>).</summary>
    public (float U0, float V0, float U1, float V1) UvFor(Cell cell)
    {
        if (CellSize <= 0 || Columns <= 0 || Rows <= 0)
            return (0f, 0f, 0f, 0f);
        var w = Columns * CellSize;
        var h = Rows * CellSize;
        var u0 = cell.Column * CellSize / (float)w;
        var v0 = cell.Row * CellSize / (float)h;
        var u1 = (cell.Column + 1) * CellSize / (float)w;
        var v1 = (cell.Row + 1) * CellSize / (float)h;
        return (u0, v0, u1, v1);
    }

    /// <summary>True when the first codepoint of the string is astral (supplementary plane,
    /// U+10000+) — i.e. a codepoint ImGui's ushort glyph ranges cannot carry and the atlas
    /// exists to draw. A lone BMP char or a high surrogate that isn't followed by a low
    /// surrogate is not astral.</summary>
    public static bool IsAstralGlyph(string? glyph)
        => TryReadFirstCodepoint(glyph, out var cp) && cp > 0xFFFF;

    /// <summary>True when the codepoint is in the supplementary plane (U+10000+), where every
    /// emoji block that needs the atlas lives.</summary>
    public static bool IsAstral(int codepoint) => codepoint > 0xFFFF && codepoint <= 0x10FFFF;

    /// <summary>Reads the first Unicode codepoint of a string as UTF-16 surrogate-aware int.
    /// A high surrogate not followed by a low surrogate is returned as its BMP value (so an
    /// unpaired surrogate never looks astral).</summary>
    public static bool TryReadFirstCodepoint(string? s, out int codepoint)
    {
        codepoint = -1;
        if (string.IsNullOrEmpty(s))
            return false;
        var c0 = s![0];
        if (char.IsHighSurrogate(c0))
        {
            if (s.Length >= 2 && char.IsLowSurrogate(s[1]))
            {
                codepoint = char.ConvertToUtf32(c0, s[1]);
                return true;
            }
            codepoint = c0;
            return true;
        }
        codepoint = c0;
        return true;
    }

    /// <summary>
    /// The catalog entries the atlas can draw: astral glyphs (supplementary plane). Handy for
    /// tests and for a picker that wants to know which cells it can replace with a picture.
    /// </summary>
    public static IReadOnlyList<int> AstralCatalogCodepoints()
    {
        var result = new List<int>();
        foreach (var e in EmojiCatalog.All)
        {
            if (TryReadFirstCodepoint(e.Glyph, out var cp) && IsAstral(cp))
                result.Add(cp);
        }
        return result;
    }

    private static HashSet<int> AstralSetFor(IEnumerable<int> codepoints)
    {
        var set = new HashSet<int>();
        foreach (var cp in codepoints)
            if (IsAstral(cp))
                set.Add(cp);
        return set;
    }

    /// <summary>How many astral codepoints the manifest maps (the cells that can actually be
    /// drawn through the atlas).</summary>
    public int AstralCount => _astral.Count;

    /// <summary>True when the manifest has a cell for the codepoint and it is astral.</summary>
    public bool HasAstral(int codepoint) => _astral.Contains(codepoint);
}
