using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace WardrobeBridge.Security;

/// <summary>
/// Minimal, tolerant reader for a marketplace page's Open Graph tags: <c>og:title</c> and
/// <c>og:image</c>. Regex-based on purpose (no HTML DOM dependency, no full document parse):
/// it scans <c>&lt;meta …&gt;</c> tags for property/name og:title|og:image and reads the
/// content attribute with either quote style; attributes may appear in either order, and the
/// tag may self-close. It is NOT an HTML parser: a malformed page (unterminated tag, content
/// split across attributes) simply yields no metadata and the chip keeps its snippet label.
/// Title is HTML-entity-decoded and capped at <see cref="MaxTitleChars"/>; image is returned raw
/// (validation is <see cref="MarketplaceFetchPolicy.ValidateImage"/>'s job). Pure BCL, unit-tested.
/// </summary>
public static class OgParser
{
    /// <summary>Cap on the og:title length (the chip is single-line anyway).</summary>
    public const int MaxTitleChars = 120;

    /// <summary>How far into the page <see cref="Parse"/> looks for meta tags (characters). OG
    /// tags live in the document head, which on every allowed marketplace sits well within the
    /// first few kilobytes; scanning to the document end on a hostile page of endless unterminated
    /// "&lt;meta" runs is quadratic (audit F-13). 16k chars is ~10x generous and bounds the regex
    /// work to a fraction of the 256 KiB page cap.</summary>
    public const int ScanLimit = 16 * 1024;

    /// <summary>A &lt;meta&gt; tag: attributes in either order, single or double quotes, optional
    /// trailing slash. Tolerant: stops at the next '&gt;' (no nested quotes support needed
    /// beyond the quoted content). Case-insensitive.</summary>
    private static readonly Regex MetaTag = new("<meta\\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex PropertyAttr = new("(?:property|name)\\s*=\\s*(?:\"([^\"]*)\"|'([^']*)')", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ContentAttr = new("content\\s*=\\s*(?:\"([^\"]*)\"|'([^']*)')", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Parsed Open Graph metadata: <paramref name="Title"/> null when absent/empty;
    /// <paramref name="ImageUrl"/> null when absent/empty (the caller validates its host).</summary>
    public readonly record struct OgMeta(string? Title, string? ImageUrl);

    /// <summary>
    /// Extracts og:title and og:image from a page's HTML (only the first of each wins — the
    /// OG spec has one of each). Missing tags yield nulls; junk yields (null, null) without
    /// throwing (never throws on null input).
    /// </summary>
    public static OgMeta Parse(string? html)
    {
        if (string.IsNullOrEmpty(html))
            return new OgMeta(null, null);
        string? title = null;
        string? image = null;
        foreach (Match tag in MetaTag.Matches(html))
        {
            if (tag.Index >= ScanLimit)
                break;
            var text = tag.Value;
            var prop = FirstGroup(PropertyAttr.Match(text));
            if (prop.Length == 0)
                continue;
            var isTitle = prop.Equals("og:title", StringComparison.OrdinalIgnoreCase);
            // og:image first; twitter:image is the documented fallback (XMA pages ship only
            // the twitter card tags — their thumbnails live on static.xivmodarchive.com).
            var isImage = prop.Equals("og:image", StringComparison.OrdinalIgnoreCase)
                || (image is null && prop.Equals("twitter:image", StringComparison.OrdinalIgnoreCase));
            if (!isTitle && !isImage)
                continue;
            var content = FirstGroup(ContentAttr.Match(text));
            if (content.Length == 0)
                continue;
            if (isTitle && title is null)
                title = CapTitle(WebUtility.HtmlDecode(content).Trim());
            else if (isImage && image is null)
                image = WebUtility.HtmlDecode(content).Trim();
            if (title is not null && image is not null)
                break;
        }
        return new OgMeta(title, image);
    }

    /// <summary>Decode basic HTML entities in a raw title/content (named entities via
    /// WebUtility, plus numeric &#NN; / &#xHH; which it also handles).</summary>
    public static string Decode(string? s) => WebUtility.HtmlDecode(s ?? string.Empty);

    /// <summary>Cap a title at <see cref="MaxTitleChars"/> with an ellipsis ("…") when cut.
    /// Spoofable characters (control + Unicode format, e.g. bidi overrides) are stripped
    /// first — marketplace page titles are attacker-influenceable text (audit F-01).</summary>
    public static string CapTitle(string? title)
    {
        var t = LinkChip.StripSpoofable(title).Trim();
        if (t.Length <= MaxTitleChars)
            return t;
        return t[..(MaxTitleChars - 1)].TrimEnd() + "…";
    }

    private static string FirstGroup(Match m)
    {
        if (!m.Success) return "";
        return m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Success ? m.Groups[2].Value : "";
    }
}
