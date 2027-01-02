namespace WardrobeBridge.Security;

/// <summary>
/// Pure grammar for a pasted YouTube / YouTube Music link: does this text point at one video
/// the music tab can resolve? Accepts the web hosts (youtube.com, www., m., music.), the share
/// host youtu.be, the music.youtube.com host, the embed / shorts / live path forms, and the
/// YouTube Music "watch?v=" / "watch?v=&amp;list=" form — the video id is what matters; a
/// playlist parameter is ignored (single-track playback only in this slice).
///
/// Refused: non-YouTube hosts, credentials in the URL, non-default ports, and anything without
/// a syntactically valid 11-char video id (the id alphabet is <c>[A-Za-z0-9_-]</c>). A bare id is
/// NOT accepted — the tab takes a link (a ytsearch result is resolved by its watch URL).
/// </summary>
public readonly record struct YtLink(
    bool IsYoutube,
    string VideoId,
    string NormalizedUrl)
{
    /// <summary>The rejection sentinel: not a YouTube link.</summary>
    public static YtLink NotYoutube { get; } = new(false, string.Empty, string.Empty);

    /// <summary>YouTube video ids are 11 characters of <c>[A-Za-z0-9_-]</c>.</summary>
    public const int IdLength = 11;

    /// <summary>The canonical watch URL for a video id — what yt-dlp is asked to resolve.</summary>
    public static string WatchUrlFor(string videoId) => "https://www.youtube.com/watch?v=" + videoId;

    /// <summary>Parse a pasted link. Null, empty, malformed or non-YouTube input returns
    /// <see cref="NotYoutube"/> (never throws).</summary>
    public static YtLink Parse(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return NotYoutube;
        var trimmed = input!.Trim();

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var link)) return NotYoutube;
        if (link.Scheme is not ("http" or "https")) return NotYoutube;
        if (!string.IsNullOrEmpty(link.UserInfo)) return NotYoutube;
        if (!link.IsDefaultPort) return NotYoutube;

        var host = link.Host.ToLowerInvariant();
        string? id = null;

        if (host == "youtu.be")
        {
            var parts = PathParts(link);
            if (parts.Length == 1) id = ValidId(parts[0]);
            else if (parts.Length == 2 && parts[1].Length == 0) id = ValidId(parts[0]);
            return Make(id);
        }

        if (host is not ("youtube.com" or "www.youtube.com" or "m.youtube.com" or "music.youtube.com"))
            return NotYoutube;

        // The watch form lives at the root path ("/watch?v=…") — the id is in the query, so
        // only the first segment matters; a bare "/watch" is the same test.
        var path = PathParts(link);
        if (path.Length >= 1 && path[0].Equals("watch", StringComparison.OrdinalIgnoreCase))
        {
            id = ValidId(QueryGet(link.Query, "v"));
        }
        else if (path.Length >= 2 && path[0].Equals("shorts", StringComparison.OrdinalIgnoreCase))
        {
            id = ValidId(path[1]);
        }
        else if (path.Length >= 2 && path[0].Equals("embed", StringComparison.OrdinalIgnoreCase))
        {
            id = ValidId(path[1]);
        }
        else if (path.Length >= 2 && path[0].Equals("live", StringComparison.OrdinalIgnoreCase))
        {
            id = ValidId(path[1]);
        }
        else if (path.Length >= 2 && path[0].Equals("v", StringComparison.OrdinalIgnoreCase)
                 && host == "music.youtube.com")
        {
            id = ValidId(path[1]);
        }
        return Make(id);
    }

    private static YtLink Make(string? id)
        => id is null ? NotYoutube : new YtLink(true, id, WatchUrlFor(id));

    /// <summary>The path segments (leading slash dropped, trailing slash dropped from the last
    /// segment so "watch/" still reads as "watch"). Empty when the path is "/" or empty.</summary>
    private static string[] PathParts(Uri link)
    {
        var raw = link.AbsolutePath;
        if (string.IsNullOrEmpty(raw) || raw == "/") return Array.Empty<string>();
        var segments = raw.Split('/');
        // Leading empty segment from the leading slash; drop it and a trailing empty.
        var list = new List<string>(segments.Length);
        for (var i = 1; i < segments.Length; i++) list.Add(segments[i]);
        while (list.Count > 0 && list[^1].Length == 0) list.RemoveAt(list.Count - 1);
        // Uri normalises "watch?v=" to a trailing slash on AbsolutePath in some runtimes; also
        // strip a trailing slash from the last segment so "watch/" reads as "watch" and the
        // query (not the path) carries the id.
        if (list.Count > 0 && list[^1].Equals("watch", StringComparison.OrdinalIgnoreCase)) list[^1] = "watch";
        return list.ToArray();
    }

    /// <summary>A query value for <paramref name="key"/> (case-sensitive: YouTube's v is lower
    /// case), URL-decoded, or null.</summary>
    private static string? QueryGet(string query, string key)
    {
        if (string.IsNullOrEmpty(query)) return null;
        var q = query.StartsWith('?') ? query[1..] : query;
        foreach (var pair in q.Split('&'))
        {
            if (pair.Length == 0) continue;
            var eq = pair.IndexOf('=');
            var k = eq >= 0 ? pair[..eq] : pair;
            if (!k.Equals(key, StringComparison.Ordinal)) continue;
            return eq >= 0 ? Uri.UnescapeDataString(pair[(eq + 1)..]) : string.Empty;
        }
        return null;
    }

    /// <summary>A syntactically valid video id (exactly 11 chars of the id alphabet), or null.</summary>
    private static string? ValidId(string? raw)
    {
        if (raw is null) return null;
        if (raw.Length != IdLength) return null;
        foreach (var c in raw)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c == '_' || c == '-')) return null;
        }
        return raw;
    }
}
