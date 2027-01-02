namespace WardrobeBridge.Security;

/// <summary>
/// One YouTube search result: what a flat yt-dlp search entry exposes. The search pseudo-URL is
/// <c>ytsearch&lt;N&gt;:&lt;query&gt;</c> resolved with <c>--flat-playlist</c>; flat entries carry
/// id, title, channel, duration and view_count (a thumbnail is often absent from flat entries, so
/// the view's image URL is derived from the id instead). "NA"/empty means absent → null.
/// </summary>
public sealed record YtSearchResult(
    string VideoId,
    string Title,
    string? Channel,
    double? DurationSeconds,
    long? ViewCount,
    string? ThumbnailUrl = null)
{
    /// <summary>A result is only useful with a video id; everything else is best-effort metadata.</summary>
    public bool IsUsable => !string.IsNullOrWhiteSpace(VideoId);

    /// <summary>The canonical watch URL for this result.</summary>
    public string WatchUrl => "https://www.youtube.com/watch?v=" + VideoId;
}

/// <summary>
/// The TV tablet's Overture YouTube-search pure layer: the ytsearch grammar, the field list a
/// resolver asks yt-dlp to print (one result = one record, fields in fixed order), and the pure
/// parser from the printed text to a <see cref="YtSearchResult"/> list. No ImGui, no process, no
/// IO — WardrobeBridge.Tests pins the grammar, the parser (LF/CRLF, NA, a title with embedded
/// newlines, missing fields) and the derived thumbnail URL.
///
/// The search call is the SAME yt-dlp spawn the Twitch resolver already runs (same pinned binary,
/// same Wine/native runners, same --print-to-file + temp file shape); only the input
/// ("ytsearch&lt;N&gt;:&lt;query&gt;" instead of a Twitch URL) and the parse differ.
/// </summary>
public static class YtSearch
{
    /// <summary>Hard cap on the query text accepted (chars): a search string is short and this
    /// keeps a pasted novel from blowing up the input buffer (same role as
    /// <see cref="TwitchTestRowCore.MaxUrlLength"/>).</summary>
    public const int MaxQueryLength = 200;

    /// <summary>How many results the default search asks for. Ten is yt-dlp's ytsearch default and
    /// keeps one search a single search-page request with no extra page fetches.</summary>
    public const int DefaultCount = 10;

    /// <summary>The upper bound a caller may ask for; one search page is ~20 entries and more
    /// would need extra requests (rate-limit exposure), so 50 is the ceiling.</summary>
    public const int MaxCount = 50;

    /// <summary>The pseudo-URL yt-dlp's YouTube search extractor understands:
    /// <c>ytsearch&lt;N&gt;:&lt;query&gt;</c>. The count is clamped to 1..<see cref="MaxCount"/>
    /// and a blank query returns null (nothing to search). A query that itself starts with a
    /// scheme-like prefix ("ytsearch:", "http:") is passed through as text after the count —
    /// the leading "ytsearchN:" always wins, so a pasted URL is searched as a literal string
    /// rather than resolved as a second URL.</summary>
    public static string? BuildQuery(string? query, int count = DefaultCount)
    {
        if (string.IsNullOrWhiteSpace(query)) return null;
        var trimmed = query!.Trim();
        if (trimmed.Length > MaxQueryLength) trimmed = trimmed[..MaxQueryLength];
        var n = Math.Clamp(count, 1, MaxCount);
        return $"ytsearch{n}:{trimmed}";
    }

    /// <summary>The --print fields, in the order the parser expects them: video id, title,
    /// channel, duration, view_count, thumbnail. Passed to yt-dlp as repeatable
    /// <c>--print-to-file "TEMPLATE" FILE</c> exactly like <see cref="TwitchPrintParse.Fields"/>.</summary>
    public static readonly IReadOnlyList<string> Fields =
        ["%(id)s", "%(title)s", "%(channel)s", "%(duration)s", "%(view_count)s", "%(thumbnail)s"];

    /// <summary>The number of lines yt-dlp's print writes per search entry.</summary>
    public const int FieldCount = 6;

    /// <summary>
    /// Parse yt-dlp's --print output for a ytsearch resolution into results. yt-dlp appends the
    /// fields of each entry in order, so the output is a flat run of <see cref="FieldCount"/>-line
    /// records (N entries → N×6 lines when every field is present; a field whose value is empty
    /// still prints a line, so the records stay aligned). A title containing embedded newlines is
    /// the one field that can wrap: the parser reads the title as the block between the id line
    /// and the channel line, then expects the remaining four fields (channel, duration,
    /// view_count, thumbnail) as the record's tail. Entries with no usable id are dropped.
    /// Returns an empty list when the output is empty or not parseable.
    /// </summary>
    public static List<YtSearchResult> Parse(string? output)
    {
        var results = new List<YtSearchResult>();
        if (string.IsNullOrWhiteSpace(output)) return results;

        var raw = output!.Split('\n');
        var lines = new List<string>(raw.Length);
        foreach (var line in raw) lines.Add(line.TrimEnd('\r'));
        while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1])) lines.RemoveAt(lines.Count - 1);
        if (lines.Count == 0) return results;

        var i = 0;
        while (i < lines.Count)
        {
            if (string.IsNullOrWhiteSpace(lines[i])) { i++; continue; }

            // Need at least the id line plus the four-line tail.
            if (i + FieldCount > lines.Count) break;

            var id = Clean(lines[i]);

            // The record is id, title (one line unless it wraps), then a four-line tail:
            // channel, duration, view_count, thumbnail. yt-dlp prints a line per field even when
            // the value is absent (NA), so a well-formed record is exactly FieldCount lines and
            // the fast path is a fixed window at i..i+FieldCount. A wrapped title stretches it:
            // then the earliest tail-shaped window (IsTail: duration-or-NA, view_count-or-NA,
            // at least one numeric anchor) after the id is the record's tail — and when no wrap
            // happened but the tail is all-NA, there is no anchor, so scan and then fall back
            // to the fixed width.
            int titleStart = i + 1;
            int tailStart = -1;

            if (IsTail(lines, i + 2))
            {
                tailStart = i + 2;
            }
            else
            {
                for (var t = i + 3; t + 4 <= lines.Count; t++)
                {
                    if (IsTail(lines, t)) { tailStart = t; break; }
                }
                // No anchored tail: if the fixed window still fits, take it (an all-NA tail).
                if (tailStart < 0 && i + FieldCount <= lines.Count) tailStart = i + 2;
            }
            if (tailStart < 0) { i += FieldCount; continue; }

            var title = JoinNonEmpty(lines, titleStart, tailStart);
            var channel = Clean(lines[tailStart]);
            var duration = ParseDuration(lines[tailStart + 1]);
            var views = ParseCount(lines[tailStart + 2]);
            var thumb = Clean(lines[tailStart + 3]);
            i = tailStart + 4;

            if (id is null) continue; // not a usable entry; the record was still consumed
            results.Add(new YtSearchResult(id, title, channel, duration, views, thumb));
        }
        return results;
    }

    /// <summary>A record's four-line tail at <paramref name="at"/>: channel, duration,
    /// view_count, thumbnail. Credible when the duration line parses as a number OR the view
    /// count parses as one — at least one numeric anchor, so a NA/NA tail with an empty channel
    /// does not match arbitrary lines.</summary>
    private static bool IsTail(List<string> lines, int at)
    {
        var duration = ParseDuration(lines[at + 1]);
        var views = ParseCount(lines[at + 2]);
        return IsDurationLine(lines[at + 1]) && IsCountLine(lines[at + 2]) && (duration is not null || views is not null);
    }

    private static bool IsDurationLine(string? line)
    {
        var clean = Clean(line ?? string.Empty);
        if (clean is null) return true; // NA duration is valid (live / unknown length)
        return double.TryParse(clean, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var v)
            && !double.IsNaN(v) && !double.IsInfinity(v) && v >= 0;
    }

    private static bool IsCountLine(string? line)
    {
        var clean = Clean(line ?? string.Empty);
        if (clean is null) return true; // NA view count is valid (hidden)
        return long.TryParse(clean, System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var v) && v >= 0;
    }

    /// <summary>The yt-dlp "NA" convention: "NA" (or empty/whitespace) means the field was
    /// absent and comes back as null.</summary>
    private static string? Clean(string? line)
    {
        var trimmed = (line ?? string.Empty).Trim();
        if (trimmed.Length == 0) return null;
        if (string.Equals(trimmed, "NA", StringComparison.OrdinalIgnoreCase)) return null;
        return trimmed;
    }

    private static string JoinNonEmpty(List<string> lines, int start, int end)
    {
        var parts = new List<string>();
        for (var i = start; i < end && i < lines.Count; i++)
        {
            var t = lines[i].Trim();
            if (t.Length > 0) parts.Add(t);
        }
        return string.Join(" ", parts).Trim();
    }

    private static double? ParseDuration(string? line)
    {
        var clean = Clean(line ?? string.Empty);
        if (clean is null) return null;
        if (!double.TryParse(clean, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var value))
            return null;
        if (double.IsNaN(value) || double.IsInfinity(value) || value < 0) return null;
        return value;
    }

    private static long? ParseCount(string? line)
    {
        var clean = Clean(line ?? string.Empty);
        if (clean is null) return null;
        if (!long.TryParse(clean, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var value))
            return null;
        if (value < 0) return null;
        return value;
    }

    /// <summary>The thumbnail image URL the search UI can show even when a flat search entry did
    /// not carry a %(thumbnail)s value: YouTube serves <c>https://i.ytimg.com/vi/&lt;id&gt;/mqdefault.jpg</c>
    /// for every video id (same origin as the result cards); returns null for an empty or
    /// path-breaking id.</summary>
    public static string? ThumbnailUrlFor(string? videoId)
    {
        if (string.IsNullOrWhiteSpace(videoId)) return null;
        var id = videoId!.Trim();
        foreach (var c in id)
        {
            if (char.IsWhiteSpace(c) || c == '/' || c == '?' || c == '#') return null;
        }
        return $"https://i.ytimg.com/vi/{id}/mqdefault.jpg";
    }

    /// <summary>The extra flag a search adds to the shared yt-dlp command line: flat playlist, so a
    /// search is one page and entries are not individually extracted — cheap and far less
    /// rate-limit exposure. No other flag changes for a search.</summary>
    public const string FlatPlaylistFlag = "--flat-playlist";

    /// <summary>Human duration for a result row: "1h 2m", "3m 4s", "16s"; null/negative/NaN → "—".</summary>
    public static string FormatDuration(double? seconds)
    {
        if (seconds is not { } s || double.IsNaN(s) || double.IsInfinity(s) || s < 0) return "—";
        var total = (long)Math.Round(s);
        var h = total / 3600;
        var m = (total % 3600) / 60;
        var sec = total % 60;
        if (h > 0) return m > 0 ? $"{h}h {m}m" : $"{h}h";
        if (m > 0) return sec > 0 ? $"{m}m {sec}s" : $"{m}m";
        return $"{sec}s";
    }

    /// <summary>Human view count: "1.2M views", "43.2K views", "12 views"; null → "—".</summary>
    public static string FormatViews(long? views)
    {
        if (views is not { } v || v < 0) return "—";
        if (v >= 1_000_000) return (v / 1_000_000.0).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + "M views";
        if (v >= 1_000) return (v / 1_000.0).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + "K views";
        return v + " views";
    }
}
