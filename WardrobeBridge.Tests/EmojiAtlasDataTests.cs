using System.Text;
using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// Pure-part tests for the baked emoji atlas: manifest parsing, codepoint -> cell lookup, UV
/// math, astral detection and the VS16 strip. No game assemblies, no image decoding.
/// </summary>
public class EmojiAtlasDataTests
{
    private const string SampleManifest =
        """
        ; comment
        cell=48
        1F604=0,0
        1F601=1,0
        1F602=2,0
        2764=0,1
        """;

    [Fact]
    public void Parse_reads_cell_size_and_mappings()
    {
        var data = EmojiAtlasData.Parse(SampleManifest);
        Assert.Equal(48, data.CellSize);
        Assert.Equal(4, data.Count);
        Assert.Equal(3, data.Columns);
        Assert.Equal(2, data.Rows);
    }

    [Fact]
    public void Parse_ignores_comments_and_blank_lines()
    {
        var data = EmojiAtlasData.Parse("\n# hi\ncell=48\n\n1F604=0,0\n");
        Assert.Equal(1, data.Count);
        Assert.True(data.TryGetCodepoint(0x1F604, out var cell));
        Assert.Equal(new EmojiAtlasData.Cell(0, 0), cell);
    }

    [Fact]
    public void Parse_empty_or_garbage_is_the_empty_atlas()
    {
        Assert.Same(EmojiAtlasData.Empty, EmojiAtlasData.Parse(null));
        Assert.Same(EmojiAtlasData.Empty, EmojiAtlasData.Parse(""));
        Assert.Same(EmojiAtlasData.Empty, EmojiAtlasData.Parse("nonsense\nmore nonsense"));
        Assert.Same(EmojiAtlasData.Empty, EmojiAtlasData.Parse("1F604=0,0")); // no cell= line
        Assert.Same(EmojiAtlasData.Empty, EmojiAtlasData.Parse("cell=48\nno mappings")); // no mappings
    }

    [Fact]
    public void Parse_rejects_bad_cell_size_and_bad_rows()
    {
        var zeroCell = EmojiAtlasData.Parse("cell=0\n1F604=0,0");
        Assert.Same(EmojiAtlasData.Empty, zeroCell);
        var hugeCell = EmojiAtlasData.Parse("cell=9999\n1F604=0,0");
        Assert.Same(EmojiAtlasData.Empty, hugeCell);
        // Bad row lines are skipped, the good ones stay.
        var data = EmojiAtlasData.Parse("cell=48\n1F604=x,0\n1F601=1\n1F602=2,0");
        Assert.Equal(1, data.Count);
        Assert.True(data.TryGetCodepoint(0x1F602, out _));
    }

    [Fact]
    public void TryGetGlyph_resolves_astral_glyphs_and_misses_bmp()
    {
        var data = EmojiAtlasData.Parse(SampleManifest);
        Assert.True(data.TryGetGlyph("\U0001F604", out var cell));
        Assert.Equal(new EmojiAtlasData.Cell(0, 0), cell);
        // Variation selector suffix is ignored: lookup keys on the first codepoint.
        Assert.True(data.TryGetGlyph("\U0001F601\uFE0F", out var cell2));
        Assert.Equal(new EmojiAtlasData.Cell(1, 0), cell2);
        // BMP glyph: never drawn through the atlas (even if a manifest listed it).
        Assert.False(data.TryGetGlyph("\u2764", out _));
        // Not in the manifest.
        Assert.False(data.TryGetGlyph("\U0001F525", out _));
        Assert.False(data.TryGetGlyph(null, out _));
        Assert.False(data.TryGetGlyph("", out _));
    }

    [Fact]
    public void Empty_atlas_never_matches_and_has_zero_uvs()
    {
        Assert.False(EmojiAtlasData.Empty.TryGetGlyph("\U0001F604", out _));
        Assert.False(EmojiAtlasData.Empty.TryGetCodepoint(0x1F604, out _));
        var uv = EmojiAtlasData.Empty.UvFor(new EmojiAtlasData.Cell(0, 0));
        Assert.Equal((0f, 0f, 0f, 0f), uv);
        Assert.Equal(0, EmojiAtlasData.Empty.AstralCount);
    }

    [Fact]
    public void UvFor_maps_cells_to_normalised_rects()
    {
        var data = EmojiAtlasData.Parse("cell=48\n1F604=0,0\n1F601=1,0\n1F602=2,0\n1F609=0,1\n1F60A=1,1\n1F44B=2,1");
        // 3 columns x 2 rows at 48px -> 144 x 96.
        var a = data.UvFor(new EmojiAtlasData.Cell(0, 0));
        Assert.Equal(0f, a.U0);
        Assert.Equal(0f, a.V0);
        Assert.Equal(48f / 144f, a.U1, 5);
        Assert.Equal(48f / 96f, a.V1, 5);

        var b = data.UvFor(new EmojiAtlasData.Cell(1, 1));
        Assert.Equal(48f / 144f, b.U0, 5);
        Assert.Equal(48f / 96f, b.V0, 5);
        Assert.Equal(96f / 144f, b.U1, 5);
        Assert.Equal(96f / 96f, b.V1, 5);
    }

    [Fact]
    public void Astral_detection()
    {
        Assert.True(EmojiAtlasData.IsAstral(0x1F604));
        Assert.True(EmojiAtlasData.IsAstral(0x10FFFF));
        Assert.False(EmojiAtlasData.IsAstral(0xFFFF));
        Assert.False(EmojiAtlasData.IsAstral(0x2764));
        Assert.False(EmojiAtlasData.IsAstral(0));
        Assert.True(EmojiAtlasData.IsAstralGlyph("\U0001F604"));
        Assert.False(EmojiAtlasData.IsAstralGlyph("\u2764\uFE0F"));
        Assert.False(EmojiAtlasData.IsAstralGlyph("abc"));
        Assert.False(EmojiAtlasData.IsAstralGlyph(""));
        Assert.False(EmojiAtlasData.IsAstralGlyph(null));
        // An unpaired high surrogate is not astral.
        Assert.False(EmojiAtlasData.IsAstralGlyph("\uD83D"));
    }

    [Fact]
    public void TryReadFirstCodepoint_handles_surrogate_pairs()
    {
        Assert.True(EmojiAtlasData.TryReadFirstCodepoint("\U0001F604", out var cp));
        Assert.Equal(0x1F604, cp);
        Assert.True(EmojiAtlasData.TryReadFirstCodepoint("A", out var a));
        Assert.Equal((int)'A', a);
        Assert.False(EmojiAtlasData.TryReadFirstCodepoint("", out _));
        Assert.False(EmojiAtlasData.TryReadFirstCodepoint(null, out _));
    }

    [Fact]
    public void VS16_strip_and_catalog_display()
    {
        Assert.Equal("\u2764", EmojiCatalog.StripVariationSelectors("\u2764\uFE0F"));
        Assert.Equal("\U0001F6E1", EmojiCatalog.StripVariationSelectors("\U0001F6E1\uFE0F"));
        Assert.Equal("abc", EmojiCatalog.StripVariationSelectors("abc"));
        Assert.Equal("", EmojiCatalog.StripVariationSelectors(null));

        // Every display entry is VS16-free and keeps its shortcode.
        foreach (var e in EmojiCatalog.ForDisplay)
        {
            Assert.Equal(-1, e.Glyph.IndexOf('\uFE0F'));
            Assert.False(string.IsNullOrWhiteSpace(e.Code));
        }
        Assert.Equal(EmojiCatalog.All.Count, EmojiCatalog.ForDisplay.Count);
    }

    [Fact]
    public void Catalog_astral_count_is_what_the_atlas_ships()
    {
        // 27 catalog entries: 4 BMP (heart, star, sparkles, sword) + 23 astral.
        Assert.Equal(27, EmojiCatalog.All.Count);
        var astral = EmojiAtlasData.AstralCatalogCodepoints();
        Assert.Equal(23, astral.Count);
        foreach (var cp in astral)
            Assert.True(EmojiAtlasData.IsAstral(cp));
        // The BMP entries are never in the astral list.
        Assert.DoesNotContain(0x2764, astral);
        Assert.DoesNotContain(0x2B50, astral);
        Assert.DoesNotContain(0x2728, astral);
        Assert.DoesNotContain(0x2694, astral);
    }

    [Fact]
    public void TryMatchGlyph_finds_catalog_entries_after_vs16_strip()
    {
        Assert.True(EmojiCatalog.TryMatchGlyph("\U0001F604", out var smile));
        Assert.Equal("smile", smile.Code);
        // VS16 suffix and surrounding space still match the stripped catalog glyph.
        Assert.True(EmojiCatalog.TryMatchGlyph(" \U0001F6E1\uFE0F ", out var shield));
        Assert.Equal("shield", shield.Code);
        Assert.False(EmojiCatalog.TryMatchGlyph("hello \U0001F604", out _));
        Assert.False(EmojiCatalog.TryMatchGlyph("", out _));
        Assert.False(EmojiCatalog.TryMatchGlyph(null, out _));
    }

    [Fact]
    public void Shipped_manifest_maps_all_astral_catalog_glyphs()
    {
        // The generator writes HexCodepoint=col,row lines; the embedded resource is that text.
        // Guard the shape the runtime parses (no reading of the binary asset here).
        var sb = new StringBuilder("cell=48\n");
        var astral = EmojiAtlasData.AstralCatalogCodepoints();
        for (var i = 0; i < astral.Count; i++)
            sb.Append(astral[i].ToString("X")).Append('=').Append(i).Append(",0\n");
        var data = EmojiAtlasData.Parse(sb.ToString());
        Assert.Equal(astral.Count, data.Count);
        foreach (var cp in astral)
            Assert.True(data.TryGetCodepoint(cp, out _));
        Assert.Equal(astral.Count, data.AstralCount);
    }
}
