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
            // Manual scan for the next scheme candidate. Cut to the cheaper of the two: an
            // occurrence of either "http://" or "https://" beyond MaxUrlLength from here can't
            // produce a valid candidate, and a match with no scheme break is skipped.
            var next = NextSchemeIndex(s, i);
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

    /// <summary>Index of the next "http://" or "https://" (case-insensitive) at or after
    /// <paramref name="from"/>, or -1. A candidate must start at a word boundary-ish position:
    /// the previous character must not be a letter/digit (so "xhttp://" inside another token
    /// doesn't become a link; a bare scheme at the start or after space/punctuation does).</summary>
    private static int NextSchemeIndex(string s, int from)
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
