namespace WardrobeBridge.Security;

/// <summary>One placed chip in a message's link-chip area: its index (into the message's link
/// list), the flow line it sits on (0-based), its X offset from the block's left edge, and its
/// width. Pure numbers — the draw code turns them into rects.</summary>
public readonly record struct ChipPlacement(int Index, int Line, float X, float Width);

/// <summary>
/// Pure rules for the messenger's marketplace link chips drawn under a chat bubble: the chip
/// label (host + path snippet), its truncation, and the flow layout that places up to
/// <see cref="ChatLinkScanner.MaxLinksPerMessage"/> chips inside the bubble column.
///
/// The chip row lives BELOW the message bubble (never carving the text), is content-sized, and
/// must fit <c>bubbleMaxW</c> on every shape — the phone chat is the narrow case. A chip wider
/// than the row is clamped by the caller (its text ellipsized to measure), and this layout then
/// wraps the chips onto as many lines as needed. Pure: no ImGui, no Dalamud.
/// </summary>
public static class LinkChip
{
    /// <summary>Longest chip label (characters) before the ellipsis: host + path fit in a phone
    /// bubble without measuring; anything longer is cut at <see cref="MaxSnippetChars"/> - 1 and
    /// gets "…".</summary>
    public const int MaxSnippetChars = 34;

    /// <summary>The muted subtitle line under the chip row while the desktop app is away
    /// (<see cref="AppHeartbeat"/> stale): the chips dim and say what they are waiting for.</summary>
    public const string WaitingSubtitle = "Waiting for Wardrobe";

    /// <summary>The trailing feedback word on a chip after the user clicked it (the link is in
    /// the app's drain queue).</summary>
    public const string QueuedLabel = "Queued";

    /// <summary>Gap between chips on the same line, and between wrapped lines (scaled at draw).</summary>
    public const float ChipGap = 4f;

    /// <summary>Horizontal padding inside a chip (scaled at draw).</summary>
    public const float ChipPadX = 8f;

    /// <summary>Vertical padding above the chip's text line (scaled at draw).</summary>
    public const float ChipPadY = 3f;

    /// <summary>Diameter of the small progress circle drawn inside a loading chip (scaled).</summary>
    public const float SpinnerDiameter = 10f;

    /// <summary>
    /// The chip's label for a URL: the host plus the first path segment (scheme and a leading
    /// "www." dropped), trailing slash trimmed, truncated to <see cref="MaxSnippetChars"/> with a
    /// trailing "…". Never wraps (the draw code draws it on one line).
    /// </summary>
    public static string Snippet(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return "";
        var s = url.Trim();
        var scheme = s.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0)
            s = s[(scheme + 3)..];
        // Drop query/fragment noise: the snippet names the page, not its tracking params.
        var cut = s.IndexOfAny(new[] { '?', '#' });
        if (cut >= 0)
            s = s[..cut];
        s = s.TrimEnd('/');
        if (s.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
            s = s[4..];
        return Truncate(s, MaxSnippetChars);
    }

    /// <summary>Truncate to at most <paramref name="max"/> characters (including the trailing
    /// "…" when cut). A max &lt;= 1 yields "…" (or "" for max 0).</summary>
    public static string Truncate(string? text, int max)
    {
        text ??= string.Empty;
        if (max <= 0)
            return "";
        if (text.Length <= max)
            return text;
        if (max == 1)
            return "…";
        return text[..(max - 1)].TrimEnd() + "…";
    }

    /// <summary>
    /// Flows content-sized chips left to right inside <paramref name="maxRowW"/>, wrapping to a
    /// new line when the next chip does not fit. A chip wider than the row is clamped to
    /// <paramref name="maxRowW"/> (the caller already ellipsized its label to measure, so this
    /// clamp is the last-resort guarantee — the row never overflows the bubble column).
    /// Returns the placement of every chip (in input order) and the number of lines used.
    /// </summary>
    public static (IReadOnlyList<ChipPlacement> Places, int Lines) Flow(IReadOnlyList<float> widths, float maxRowW, float gap)
    {
        var places = new List<ChipPlacement>(widths.Count);
        var max = MathF.Max(1f, maxRowW);
        var line = 0;
        var x = 0f;
        for (var i = 0; i < widths.Count; i++)
        {
            var w = Math.Clamp(widths[i], 0f, max);
            if (x > 0f && x + gap + w > max)
            {
                line++;
                x = 0f;
            }
            if (x > 0f)
                x += gap;
            places.Add(new ChipPlacement(i, line, x, w));
            x += w;
        }
        return (places, places.Count == 0 ? 0 : line + 1);
    }

    /// <summary>Total height of a flowed chip block: <paramref name="lines"/> chip lines of
    /// <paramref name="chipH"/> with <c>gap</c> between them, plus one subtitle line of
    /// <paramref name="subtitleH"/> under the block when <paramref name="waiting"/> (the app is
    /// away and the chips say "Waiting for Wardrobe"). Returns 0 when there are no chips.</summary>
    public static float BlockHeight(int lines, float chipH, float gap, float subtitleH, bool waiting)
    {
        if (lines <= 0)
            return 0f;
        var h = lines * chipH + (lines - 1) * gap;
        if (waiting)
            h += gap + subtitleH;
        return h;
    }
}
