using System.Buffers.Binary;

namespace WardrobeBridge.Security;

/// <summary>
/// Minimal TrueType cmap reader used to validate a symbol face before the tablet merges it.
/// ImGui's glyph ranges are 16-bit, so only the BMP part of a face matters here: the reader
/// collects the BMP codepoints a face maps from its cmap format 4 (segment mapping) and
/// format 12 (group ranges) subtables and answers which required codepoints are absent.
///
/// The "?" emoji regression this guards against: Google Fonts' Noto Emoji TTF carries only the
/// 189 emoji-block codepoints in its BMP tables, so a merge that trusts the file blindly adds
/// boxes for the many dingbats/hearts/stars it lacks. A face is only merged when every required
/// codepoint is present in its cmap. Pure (no Dalamud/game references) so the xUnit suite can
/// drive it directly.
/// </summary>
public static class SymbolFontCmap
{
    /// <summary>The required codepoints that <paramref name="font"/> does not map, or an empty
    /// list when the face covers all of them. Returns every required codepoint when the bytes are
    /// not a readable TrueType face with a cmap (truncated, woff2, bitmap-only, or an OTF whose
    /// outlines stb_truetype/ImGui can't merge).</summary>
    public static IReadOnlyList<int> Missing(byte[] font, IReadOnlyList<int> required)
    {
        var set = ReadBmpCodepoints(font);
        if (set is null)
            return required.ToArray();
        var missing = new List<int>();
        foreach (var cp in required)
            if (!set.Contains(cp))
                missing.Add(cp);
        return missing;
    }

    /// <summary>True when the face maps every required codepoint.</summary>
    public static bool Covers(byte[] font, IReadOnlyList<int> required)
        => Missing(font, required).Count == 0;

    /// <summary>BMP codepoints the face's cmap maps, or null when the bytes are not a readable
    /// TrueType sfnt with a cmap table.</summary>
    public static HashSet<int>? ReadBmpCodepoints(byte[] font)
    {
        if (font is null || font.Length < 12)
            return null;
        // sfnt version 1.0 ('1,0,0,0' = 0x00010000): TrueType outlines, the only kind ImGui's
        // stb_truetype merges. 'OTTO' (CFF) and woff/woff2 are rejected.
        if (!(font[0] == 0 && font[1] == 1 && font[2] == 0 && font[3] == 0))
            return null;
        var numTables = BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan(4, 2));
        var cmapOff = -1;
        var cmapLen = 0;
        for (var i = 0; i < numTables; i++)
        {
            var rec = 12 + i * 16;
            if (rec + 16 > font.Length)
                return null;
            if (font[rec] == 'c' && font[rec + 1] == 'm' && font[rec + 2] == 'a' && font[rec + 3] == 'p')
            {
                cmapOff = (int)BinaryPrimitives.ReadUInt32BigEndian(font.AsSpan(rec + 8, 4));
                cmapLen = (int)BinaryPrimitives.ReadUInt32BigEndian(font.AsSpan(rec + 12, 4));
                break;
            }
        }
        if (cmapOff < 0 || cmapLen < 4 || cmapOff + cmapLen > font.Length)
            return null;
        var end = cmapOff + cmapLen;
        if (cmapOff + 4 > end)
            return null;
        var count = BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan(cmapOff + 2, 2));
        var set = new HashSet<int>();
        var sawSubtable = false;
        for (var i = 0; i < count; i++)
        {
            var rec = cmapOff + 4 + i * 8;
            if (rec + 8 > end)
                break;
            var subOff = cmapOff + (int)BinaryPrimitives.ReadUInt32BigEndian(font.AsSpan(rec + 4, 4));
            if (subOff < 0 || subOff + 2 > end)
                continue;
            var format = BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan(subOff, 2));
            if (format == 4)
            {
                sawSubtable = true;
                ReadFormat4(font, subOff, end, set);
            }
            else if (format == 12)
            {
                sawSubtable = true;
                ReadFormat12(font, subOff, end, set);
            }
        }
        return sawSubtable ? set : null;
    }

    /// <summary>Format 4: 16-bit segment mapping. Only the BMP part is collected (the emoji
    /// merge is BMP-only through Dalamud's ushort glyph ranges).</summary>
    private static void ReadFormat4(byte[] b, int off, int end, HashSet<int> set)
    {
        if (off + 14 > end)
            return;
        var segCount = BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(off + 6, 2)) / 2;
        var endCodes = off + 14;
        var startCodes = endCodes + segCount * 2 + 2;
        var idDeltas = startCodes + segCount * 2;
        var idRangeOffsets = idDeltas + segCount * 2;
        if (segCount == 0 || idRangeOffsets + segCount * 2 > end)
            return;
        for (var s = 0; s < segCount; s++)
        {
            var endCode = BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(endCodes + s * 2, 2));
            var startCode = BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(startCodes + s * 2, 2));
            var delta = BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(idDeltas + s * 2, 2));
            var rangeOff = BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(idRangeOffsets + s * 2, 2));
            if (startCode > endCode)
                continue;
            for (int c = startCode; c <= endCode; c++)
            {
                if (rangeOff == 0)
                {
                    if (((c + delta) & 0xFFFF) != 0)
                        set.Add(c);
                }
                else
                {
                    // glyphIdArray lookup: idRangeOffset is measured from its own slot.
                    var gi = idRangeOffsets + s * 2 + rangeOff + (c - startCode) * 2;
                    if (gi + 2 > end)
                        continue;
                    if (BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(gi, 2)) != 0)
                        set.Add(c);
                }
            }
        }
    }

    /// <summary>Format 12: 32-bit start/end/glyph groups; collect the BMP portion.</summary>
    private static void ReadFormat12(byte[] b, int off, int end, HashSet<int> set)
    {
        if (off + 16 > end)
            return;
        var groups = (int)BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(off + 12, 4));
        var rec = off + 16;
        for (var i = 0; i < groups; i++, rec += 12)
        {
            if (rec + 12 > end)
                return;
            var start = BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(rec, 4));
            var finish = BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(rec + 4, 4));
            var glyph = BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(rec + 8, 4));
            if (start > 0xFFFF)
                continue;
            var last = Math.Min(finish, 0xFFFFu);
            for (var c = start; c <= last; c++)
                if (glyph + (c - start) != 0)
                    set.Add((int)c);
        }
    }
}
