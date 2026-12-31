using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// The tablet merges two BMP symbol faces (Noto Emoji + Noto Sans Symbols 2) into its text
/// face so the messenger's emoji render everywhere. Google Fonts' Noto Emoji TTF only carries
/// the 189 emoji-block codepoints in its BMP tables, which is exactly what produced the "?"
/// boxes for dingbats/hearts it lacked; the cmap gate must reject an under-covered face.
/// </summary>
public class SymbolFontCmapTests
{
    /// <summary>A minimal but valid TrueType sfnt with a cmap format 4 subtable mapping the
    /// given BMP codepoints to non-zero glyph ids.</summary>
    private static byte[] BuildFormat4Face(params int[] codepoints)
    {
        // One segment per codepoint (segments must be sorted) plus the mandatory 0xFFFF sentinel.
        // gid = cp + delta mod 65536; each segment's delta is chosen so its own codepoint maps
        // to glyph 7 (delta = 7 - cp), so every codepoint maps to a non-zero glyph.
        var cps = codepoints.Distinct().OrderBy(c => c).ToList();
        var segCount = cps.Count + 1;
        var endCodes = new List<ushort>(cps.Select(c => (ushort)c));
        var startCodes = new List<ushort>(cps.Select(c => (ushort)c));
        var idDeltas = new List<ushort>(cps.Select(c => (ushort)(0x0007 - c)));
        var idRangeOffsets = new List<ushort>(cps.Select(_ => (ushort)0));
        endCodes.Add(0xFFFF); startCodes.Add(0xFFFF); idDeltas.Add(1); idRangeOffsets.Add(0);

        var sub = new List<byte>();
        void U16(int v) { sub.Add((byte)(v >> 8)); sub.Add((byte)v); }
        U16(4);              // format
        U16(0);              // length (patched below)
        U16(0);              // language
        U16(segCount * 2);   // segCountX2
        U16(0); U16(0); U16(0); // searchRange/entrySelector/rangeShift (unused by the reader)
        foreach (var e in endCodes) U16(e);
        U16(0);              // reservedPad
        foreach (var s in startCodes) U16(s);
        foreach (var d in idDeltas) U16(d);
        foreach (var r in idRangeOffsets) U16(r);
        var len = sub.Count;
        sub[2] = (byte)(len >> 8); sub[3] = (byte)len;

        // cmap table = header (4) + one encoding record (8) + subtable
        var cmap = new List<byte>();
        void CU16(int v) { cmap.Add((byte)(v >> 8)); cmap.Add((byte)v); }
        void CU32(int v) { cmap.Add((byte)(v >> 24)); cmap.Add((byte)(v >> 16)); cmap.Add((byte)(v >> 8)); cmap.Add((byte)v); }
        CU16(0); CU16(1);              // version, numTables
        CU16(3); CU16(1); CU32(12);    // platform 3, encoding 1, offset 12
        cmap.AddRange(sub);

        // sfnt header: 2 tables (cmap + a dummy), 16-byte records.
        var cmapLen = cmap.Count + 4;
        var sfnt = new List<byte>();
        void SU16(int v) { sfnt.Add((byte)(v >> 8)); sfnt.Add((byte)v); }
        void SU32(int v) { sfnt.Add((byte)(v >> 24)); sfnt.Add((byte)(v >> 16)); sfnt.Add((byte)(v >> 8)); sfnt.Add((byte)v); }
        SU32(0x00010000); SU16(2); SU16(0); SU16(0); SU16(0);
        // record 0: cmap at offset 12 + 32 = 44
        sfnt.Add((byte)'c'); sfnt.Add((byte)'m'); sfnt.Add((byte)'a'); sfnt.Add((byte)'p');
        SU32(0); SU32(44); SU32(cmap.Count + 4);
        // record 1: dummy 'name' table
        sfnt.Add((byte)'n'); sfnt.Add((byte)'a'); sfnt.Add((byte)'m'); sfnt.Add((byte)'e');
        SU32(0); SU32(44 + cmap.Count + 4); SU32(4);
        sfnt.AddRange(cmap);
        sfnt.AddRange(new byte[] { 0, 0, 0, 0 });
        return sfnt.ToArray();
    }

    [Fact]
    public void Covers_accepts_a_face_mapping_every_required_codepoint()
    {
        var required = new[] { 0x2661, 0x2606, 0x2727, 0x2B50 };
        var font = BuildFormat4Face(0x2606, 0x2661, 0x2727, 0x2B50, 0x0041);
        Assert.True(SymbolFontCmap.Covers(font, required));
        Assert.Empty(SymbolFontCmap.Missing(font, required));
    }

    [Fact]
    public void Missing_reports_the_codepoints_the_old_subset_lacked()
    {
        // The old Noto Emoji BMP tables: emoji-block codepoints only (heart U+2764, sword
        // U+2694 present; dingbat hearts/stars U+2661/U+2606/U+2727 absent).
        var oldSubset = BuildFormat4Face(0x2764, 0x2694, 0x2B50, 0x2728, 0x263A);
        var required = new[] { 0x2661, 0x2606, 0x2727, 0x2764, 0x2694, 0x2B50, 0x2728, 0x263A };
        var missing = SymbolFontCmap.Missing(oldSubset, required);
        Assert.Equal(new[] { 0x2661, 0x2606, 0x2727 }, missing);
        Assert.False(SymbolFontCmap.Covers(oldSubset, required));
    }

    [Fact]
    public void Missing_treats_unreadable_bytes_as_uncovered()
    {
        var required = new[] { 0x2661 };
        Assert.False(SymbolFontCmap.Covers(Array.Empty<byte>(), required));
        Assert.False(SymbolFontCmap.Covers(new byte[] { 1, 2, 3 }, required));
        Assert.False(SymbolFontCmap.Covers(new byte[] { 0x77, 0x4F, 0x46, 0x32, 0, 0, 0, 0, 0, 0, 0, 0 }, required)); // "wOF2"
        Assert.Equal(required, SymbolFontCmap.Missing(new byte[] { 0x4F, 0x54, 0x54, 0x4F, 0, 0, 0, 0, 0, 0, 0, 0 }, required)); // OTTO
    }

    [Fact]
    public void ReadBmpCodepoints_reads_an_optional_format_12_subtable()
    {
        // sfnt with one 'cmap' table containing only a format 12 subtable: two groups,
        // one covering 0x1F600-0x1F602 (astral, ignored by the BMP reader set), one 0x2600-0x2602.
        var cmap = new List<byte>();
        void CU16(int v) { cmap.Add((byte)(v >> 8)); cmap.Add((byte)v); }
        void CU32(int v) { cmap.Add((byte)(v >> 24)); cmap.Add((byte)(v >> 16)); cmap.Add((byte)(v >> 8)); cmap.Add((byte)v); }
        CU16(0); CU16(1);
        CU16(3); CU16(10); CU32(12);
        CU16(12); CU16(0); CU32(16 + 2 * 12); CU32(0); CU32(2);
        CU32(0x1F600); CU32(0x1F602); CU32(1);
        CU32(0x2600); CU32(0x2602); CU32(10);
        var sfnt = new List<byte>();
        void SU16(int v) { sfnt.Add((byte)(v >> 8)); sfnt.Add((byte)v); }
        void SU32(int v) { sfnt.Add((byte)(v >> 24)); sfnt.Add((byte)(v >> 16)); sfnt.Add((byte)(v >> 8)); sfnt.Add((byte)v); }
        SU32(0x00010000); SU16(1); SU16(0); SU16(0); SU16(0);
        var cmapLen = cmap.Count + 4;
        sfnt.Add((byte)'c'); sfnt.Add((byte)'m'); sfnt.Add((byte)'a'); sfnt.Add((byte)'p');
        SU32(0); SU32(28); SU32(cmapLen);
        sfnt.AddRange(cmap);
        sfnt.AddRange(new byte[] { 0, 0, 0, 0 });
        var set = SymbolFontCmap.ReadBmpCodepoints(sfnt.ToArray());
        Assert.NotNull(set);
        Assert.Contains(0x2600, set);
        Assert.Contains(0x2601, set);
        Assert.Contains(0x2602, set);
        Assert.DoesNotContain(0x2603, set);
        Assert.DoesNotContain(0x1F600, set);
    }
}
