namespace WardrobeBridge.Security;

/// <summary>
/// A marketplace URL found inside a chat message's text. <see cref="Start"/> and
/// <see cref="Length"/> are offsets into the ORIGINAL (untrimmed) message body, so a caller can
/// map the link back to the exact characters it came from; <see cref="Url"/> is the cleaned
/// URL (trailing sentence punctuation / wrapper parens trimmed, as typed).
/// </summary>
public readonly record struct ChatLink(int Start, int Length, string Url);

/// <summary>
/// Scans a chat message's text for links to the FFXIV mod marketplaces the in-game Browser
/// supports (XIV Mod Archive, Heliosphere, Glamourdresser, Unvaulted). Plain text scan: a
/// manual IndexOf walk for "http" / "https" candidates (no regex per frame — this runs from
/// the chat draw), each candidate validated with Uri.TryCreate and a host test against the
/// one host list below.
///
/// Pure: no Dalamud/game references, unit-tested in WardrobeBridge.Tests.
///
/// HOST LIST — keep mirrored with the desktop app's lib/external-links.ts
/// MARKETPLACE_HOST_SUFFIXES (the app's isMarketplaceUrl / browserRouteFor) and its Rust
/// allowlist (src-tauri/src/xma_view.rs). ONE list in this repo: add a marketplace HERE and
/// mirror it in the app. Matching is: lowercase the host, trim trailing dots, then
/// host == suffix || host.EndsWith("." + suffix) — a suffix only matches on a dot boundary, so
/// xivmodarchive.com.evil.test and notxivmodarchive.com are NOT accepted. Any subdomain
/// (www.xivmodarchive.com, static.xivmodarchive.com…) matches.
/// </summary>
public static class ChatLinkScanner
{
    /// <summary>Marketplace host suffixes: apex + any subdomain (see the class remarks).</summary>
    public static readonly IReadOnlyList<string> MarketplaceHosts = new[]
    {
        "xivmodarchive.com",
        "heliosphere.app",
        "glamourdresser.com",
        "unvaulted.lol",
    };

    /// <summary>At most this many links are surfaced per message (a spam line of 20 URLs shows
    /// the first 3; the conversation layout and chip row stay bounded).</summary>
    public const int MaxLinksPerMessage = 3;

    /// <summary>Longest URL (characters) considered: a candidate starting earlier and running
    /// past this many chars is rejected rather than truncated (a truncated URL would be
    /// invalid anyway).</summary>
    public const int MaxUrlLength = 2048;

    /// <summary>True when <paramref name="host"/> is one of the marketplaces: exact apex or a
    /// subdomain on a dot boundary, case-insensitive, trailing dots trimmed.</summary>
    public static bool IsMarketplaceHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
            return false;
        var h = host.Trim().TrimEnd('.').ToLowerInvariant();
        foreach (var suffix in MarketplaceHosts)
        {
            if (h.Equals(suffix, StringComparison.Ordinal))
                return true;
            if (h.Length > suffix.Length && h.EndsWith("." + suffix, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Finds the marketplace links in <paramref name="text"/>, in order, at most
    /// <see cref="MaxLinksPerMessage"/>. <see cref="ChatLink.Start"/> is the offset of the
    /// "http"/"https" scheme in the ORIGINAL text; <see cref="ChatLink.Length"/> covers the
    /// cleaned URL as it starts at that offset. Both http and https are accepted (the app
    /// opens either; an https-only rule would silently drop a link a player typed with http).
    /// </summary>
    public static IReadOnlyList<ChatLink> Extract(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return Array.Empty<ChatLink>();
        var s = text;
        var found = new List<ChatLink>();
        var i = 0;
        while (i < s.Length && found.Count < MaxLinksPerMessage)
        {
            // A wardrobe:// deep link (the desktop app's Share output) hosts an inner
            // marketplace URL: unwrap it FIRST so the percent-encoded inner text never runs
            // through the http scanner (it would die on "https%3A" anyway). The chip is the
            // inner link; Start points at the inner scheme inside the original text.
            var w = s.IndexOf(WardrobeScheme, i, StringComparison.OrdinalIgnoreCase);
            var wStart = WardrobeBoundaryOk(s, w) ? w : -1;
            var nextHttp = NextHttpIndex(s, i);
            if (wStart >= 0 && (nextHttp < 0 || wStart < nextHttp))
            {
                var tokEnd = wStart;
                while (tokEnd < s.Length && !char.IsWhiteSpace(s[tokEnd]))
                    tokEnd++;
                var token = s.Substring(wStart, tokEnd - wStart);
                var unwrapped = UnwrapWardrobeLink(token);
                if (unwrapped is { } u)
                {
                    // Start points at the inner scheme inside the original text: the decoded
                    // URL isn't literally present in the encoded token, so anchor on the
                    // "http" that follows the url= marker (present in both encoded and plain
                    // inner forms).
                    var qIdx = s.IndexOf("url=", wStart, tokEnd - wStart, StringComparison.OrdinalIgnoreCase);
                    var innerIdx = qIdx >= 0 && qIdx + 4 < tokEnd
                        ? s.IndexOf("http", qIdx + 4, tokEnd - (qIdx + 4), StringComparison.OrdinalIgnoreCase)
                        : -1;
                    found.Add(new ChatLink(innerIdx < 0 ? wStart : innerIdx, u.Length, u.Url));
                }
                i = Math.Max(wStart + 1, tokEnd);
                continue;
            }

            // Manual scan for the next scheme candidate. Cut to the cheaper of the two: an
            // occurrence of either "http://" or "https://" beyond MaxUrlLength from here can't
            // produce a valid candidate, and a match with no scheme break is skipped.
            var next = nextHttp;
            if (next < 0)
                break;
            i = next;
            // End of the candidate: run to whitespace (or the end of the text).
            var end = i;
            while (end < s.Length && !char.IsWhiteSpace(s[end]) && s[end] != '\n' && s[end] != '\r')
                end++;
            var raw = s.Substring(i, end - i);

            // Trim trailing sentence punctuation and unbalanced closing wrappers: "see
            // https://xivmodarchive.com/modid/1)." -> the link stops before ")"; balanced
            // parens inside the URL (a wiki-style path) survive.
            var cleaned = TrimTrailing(raw);
            if (cleaned.Length > 0 && cleaned.Length <= MaxUrlLength && Uri.TryCreate(cleaned, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
                && IsMarketplaceHost(uri.Host))
            {
                // Start points at the scheme; Length covers the cleaned slice (a trimmed
                // tail is outside the link's own span — callers use Url, not the raw span).
                found.Add(new ChatLink(i, cleaned.Length, cleaned));
            }
            // Advance past the raw run (a rejected candidate's characters can't start another
            // valid link, otherwise "http" inside a long URL would re-scan forever).
            i = Math.Max(i + 1, end);
        }
        return found;
    }

    /// <summary>True when <paramref name="wIdx"/> is a valid wardrobe token start: at or after
    /// 0 and the preceding char isn't letter/digit/underscore/dot (same boundary rule as http).
    /// A negative index is always false.</summary>
    private static bool WardrobeBoundaryOk(string s, int wIdx)
        => wIdx >= 0 && (wIdx == 0 || !(char.IsLetterOrDigit(s[wIdx - 1]) || s[wIdx - 1] == '_' || s[wIdx - 1] == '.'));

    /// <summary>Index of the next "http://" or "https://" (case-insensitive) at or after
    /// <paramref name="from"/>, or -1. A candidate must start at a word boundary-ish position:
    /// the previous character must not be a letter/digit (so "xhttp://" inside another token
    /// doesn't become a link; a bare scheme at the start or after space/punctuation does).
    /// Wardrobe deep links are handled separately in <see cref="Extract"/> (their inner
    /// percent-encoded URL never forms an http candidate).</summary>
    private static int NextHttpIndex(string s, int from)
    {
        var i = from;
        while (i < s.Length)
        {
            var h = s.IndexOf("http", i, StringComparison.OrdinalIgnoreCase);
            if (h < 0)
                return -1;
            if (h > 0 && (char.IsLetterOrDigit(s[h - 1]) || s[h - 1] == '_' || s[h - 1] == '.'))
            {
                i = h + 4;
                continue;
            }
            var rest = s.AsSpan(h);
            if (rest.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || rest.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                return h;
            i = h + 4;
        }
        return -1;
    }

    /// <summary>The wardrobe:// scheme token (case-insensitive scan target).</summary>
    private const string WardrobeScheme = "wardrobe://open?";

    /// <summary>
    /// Unwraps a wardrobe://open?url=... token into its inner http(s) marketplace URL
    /// (percent-decoding %3A %2F forms), or null. The inner URL must pass the same host rule
    /// as any other chat link. Tolerant: percent-decoding is manual (Uri's %24→'$' style
    /// decoding also decodes & and = into query separators — manual keeps the param intact).
    /// </summary>
    public static ChatLink? UnwrapWardrobeLink(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        if (!raw.StartsWith(WardrobeScheme, StringComparison.OrdinalIgnoreCase))
            return null;
        var q = raw.IndexOf("url=", StringComparison.OrdinalIgnoreCase);
        if (q < 0)
            return null;
        var enc = raw[(q + 4)..];
        var decoded = PercentDecode(TrimTrailing(enc));
        if (decoded.Length == 0 || decoded.Length > MaxUrlLength)
            return null;
        if (!Uri.TryCreate(decoded, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || !IsMarketplaceHost(uri.Host))
            return null;
        return new ChatLink(0, decoded.Length, decoded);
    }

    /// <summary>Percent-decodes %XX sequences (case-insensitive hex); other characters pass
    /// through untouched. Treats '+' as a literal plus (query-space decoding would corrupt URLs
    /// whose path legitimately contains '+').</summary>
    private static string PercentDecode(string s)
    {
        if (s.IndexOf('%') < 0)
            return s;
        var sb = new System.Text.StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] == '%' && i + 2 < s.Length
                && Uri.IsHexDigit(s[i + 1]) && Uri.IsHexDigit(s[i + 2]))
            {
                sb.Append((char)(Uri.FromHex(s[i + 1]) * 16 + Uri.FromHex(s[i + 2])));
                i += 2;
            }
            else
                sb.Append(s[i]);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Trims trailing characters a chat message glues onto a link: sentence punctuation
    /// (".", ",", ";", ":", "!", "?", "'", "\"", "»", "…") and closing wrappers (")", "]",
    /// "}", ">") only while the count of that closer exceeds its opener in the URL (an
    /// unbalanced trailing ")" was the message's, not the URL's; a balanced ")" belongs to the
    /// URL, as in a wiki path). Repeats until nothing more trims.
    /// </summary>
    public static string TrimTrailing(string raw)
    {
        if (string.IsNullOrEmpty(raw))
            return raw;
        var end = raw.Length;
        while (end > 0)
        {
            var c = raw[end - 1];
            if (c is '.' or ',' or ';' or ':' or '!' or '?' or '\'' or '"' or '…' or '»')
            {
                end--;
                continue;
            }
            if (c is ')' or ']' or '}' or '>')
            {
                var open = c switch { ')' => '(', ']' => '[', '}' => '{', _ => '<' };
                if (UnbalancedCloser(raw.AsSpan(0, end), c, open))
                {
                    end--;
                    continue;
                }
            }
            break;
        }
        return raw.Substring(0, end);
    }

    private static bool UnbalancedCloser(ReadOnlySpan<char> s, char closer, char opener)
    {
        var closeCount = 0;
        var openCount = 0;
        foreach (var ch in s)
        {
            if (ch == closer) closeCount++;
            else if (ch == opener) openCount++;
        }
        return closeCount > openCount;
    }
}
