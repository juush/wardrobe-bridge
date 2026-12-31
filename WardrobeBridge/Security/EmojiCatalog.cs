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

    /// <summary>The catalog glyphs as drawn on the tablet/float: BMP entries (sword, star,
    /// sparkles, heart) lose their variation selector-16 (FE0F) so it cannot render as a stray
    /// box; astral entries keep theirs for the game's emoji font.</summary>
    public static IReadOnlyList<Entry> ForDisplay => Display;

    private static readonly Entry[] Display = BuildDisplay();

    private static Entry[] BuildDisplay()
    {
        var result = new Entry[Entries.Length];
        for (var i = 0; i < Entries.Length; i++)
        {
            var e = Entries[i];
            var bmp = true;
            foreach (var c in e.Glyph)
                if (char.IsSurrogate(c)) { bmp = false; break; }
            result[i] = bmp ? new Entry(e.Code, e.Glyph.Replace("\uFE0F", string.Empty)) : e;
        }
        return result;
    }

    /// <summary>True when the UTF-16 code unit is in an emoji-range block (surrogate halves of a
    /// supplementary emoji fall in 0xD800-0xDFFF; the BMP gesture symbols are 0x2600-0x27BF).</summary>
    public static bool IsEmoji(char c)
        => (c >= 0xD800 && c <= 0xDFFF) || (c >= 0x2600 && c <= 0x27BF);
}
