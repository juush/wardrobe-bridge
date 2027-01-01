using System.Linq;
using System.Text;

namespace WardrobeBridge.Security;

/// <summary>
/// Shortcodes for the messenger's built-in emoji set: ":smile:" -> 😄 etc. Text rendering of the
/// pictographs is left to the game's font, so no glyph atlas is needed; the shortcodes are also
/// what the composer inserts when a glyph can't be typed. Pure (no Dalamud references).
/// </summary>
public static class EmojiCatalog
{
    /// <summary>A shortcode (without colons) and its glyph.</summary>
    public sealed record Entry(string Code, string Glyph);

    private static readonly Entry[] Entries =
    {
        new("smile", "\U0001F604"), new("grin", "\U0001F601"), new("joy", "\U0001F602"),
        new("wink", "\U0001F609"), new("blush", "\U0001F60A"), new("heart", "\u2764\uFE0F"),
        new("wave", "\U0001F44B"), new("thumbsup", "\U0001F44D"), new("thumbsdown", "\U0001F44E"),
        new("clap", "\U0001F44F"), new("cry", "\U0001F622"), new("sob", "\U0001F62D"),
        new("think", "\U0001F914"), new("shrug", "\U0001F937"), new("party", "\U0001F389"),
        new("cake", "\U0001F382"), new("fire", "\U0001F525"), new("star", "\u2B50"),
        new("sparkles", "\u2728"), new("cat", "\U0001F431"), new("dog", "\U0001F436"),
        new("kk", "\U0001F4AF"), new("gg", "\U0001F3AE"), new("heal", "\U0001F497"),
        new("sword", "\u2694\uFE0F"), new("shield", "\U0001F6E1\uFE0F"), new("mount", "\U0001F40E"),
    };

    public static IReadOnlyList<Entry> All => Entries;

    /// <summary>Replaces every known <c>:code:</c> shortcode in the text with its glyph.</summary>
    public static string Substitute(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return text ?? string.Empty;
        var sb = new StringBuilder(text.Length);
        var i = 0;
        while (i < text.Length)
        {
            if (text[i] == ':')
            {
                var end = text.IndexOf(':', i + 1);
                if (end > i + 1)
                {
                    var code = text.Substring(i + 1, end - i - 1);
                    var found = Entries.FirstOrDefault(e => e.Code.Equals(code, StringComparison.OrdinalIgnoreCase));
                    if (found is not null)
                    {
                        sb.Append(found.Glyph);
                        i = end + 1;
                        continue;
                    }
                }
            }
            sb.Append(text[i]);
            i++;
        }
        return sb.ToString();
    }

    /// <summary>The catalog glyphs as drawn on the tablet/float: every entry loses its variation
    /// selector-16 (FE0F) so it cannot render as a stray box in any face. Astral entries (U+1F300+)
    /// are drawn through the baked emoji atlas when it is ready (ImGui's glyph ranges are 16-bit
    /// and cannot carry them); the stripped glyph is also what the atlas lookup keys on.</summary>
    public static IReadOnlyList<Entry> ForDisplay => Display;

    private static readonly Entry[] Display = BuildDisplay();

    private static Entry[] BuildDisplay()
    {
        var result = new Entry[Entries.Length];
        for (var i = 0; i < Entries.Length; i++)
        {
            var e = Entries[i];
            result[i] = new Entry(e.Code, StripVariationSelectors(e.Glyph));
        }
        return result;
    }

    /// <summary>Removes every variation selector-16 (U+FE0F) from a glyph string. A VS16 has no
    /// standalone glyph in the merged Noto Emoji face and would draw as a stray box. Returns the
    /// input instance unchanged (no allocation) when there is nothing to strip — the draw path
    /// calls this per frame.</summary>
    public static string StripVariationSelectors(string? glyph)
    {
        if (string.IsNullOrEmpty(glyph))
            return glyph ?? string.Empty;
        if (glyph!.IndexOf('\uFE0F') < 0)
            return glyph;
        return glyph.Replace("\uFE0F", string.Empty);
    }

    /// <summary>True when the string's first codepoint is astral (supplementary plane, U+10000+):
    /// the catalog entries that need the baked emoji atlas instead of the font atlas.</summary>
    public static bool IsAstralGlyph(string? glyph)
        => WardrobeBridge.Security.EmojiAtlasData.IsAstralGlyph(glyph);

    /// <summary>True when the UTF-16 code unit is in an emoji-range block (surrogate halves of a
    /// supplementary emoji fall in 0xD800-0xDFFF; the BMP gesture symbols are 0x2600-0x27BF).</summary>
    public static bool IsEmoji(char c)
        => (c >= 0xD800 && c <= 0xDFFF) || (c >= 0x2600 && c <= 0x27BF);

    /// <summary>
    /// Finds the catalog entry whose glyph equals <paramref name="glyph"/> after VS16 stripping
    /// and trimming. Returns the entry's codepoint so callers can ask the emoji atlas for a cell.
    /// Recognises only the catalog's own glyphs (the common case: a body that is exactly one
    /// catalog emoji) — arbitrary emoji text is not mapped.
    /// </summary>
    public static bool TryMatchGlyph(string? glyph, out Entry entry)
    {
        entry = null!;
        if (string.IsNullOrEmpty(glyph))
            return false;
        var needle = StripVariationSelectors(glyph).Trim();
        if (needle.Length == 0)
            return false;
        // Stripped comparison table built once (the per-frame call must not allocate per entry).
        var stripped = StrippedGlyphs;
        for (var i = 0; i < stripped.Length; i++)
        {
            if (stripped[i].Equals(needle, StringComparison.Ordinal))
            {
                entry = Entries[i];
                return true;
            }
        }
        return false;
    }

    private static readonly string[] StrippedGlyphs = BuildStrippedGlyphs();

    private static string[] BuildStrippedGlyphs()
    {
        var result = new string[Entries.Length];
        for (var i = 0; i < Entries.Length; i++)
            result[i] = StripVariationSelectors(Entries[i].Glyph);
        return result;
    }
}
