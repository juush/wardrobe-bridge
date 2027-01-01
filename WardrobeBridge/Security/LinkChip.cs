using System.Globalization;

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

    /// <summary>Strips characters that can visually spoof rendered text: control characters and
    /// Unicode format characters (category Cf — bidi overrides like U+202E, isolates, joiners).
    /// <see cref="char.IsControl"/> misses Cf, so an RLO in an attacker-chosen marketplace page
    /// title could reverse the display direction of the label text (audit F-01). Applied to
    /// every text that reaches a chip or embed-card label.</summary>
    public static string StripSpoofable(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;
        return new string(text.Where(c => !char.IsControl(c) && char.GetUnicodeCategory(c) != UnicodeCategory.Format).ToArray());
    }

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

    // --- Embed card (a link whose metadata is Ready draws as a card: thumbnail + name + a
    // --- "Download with Wardrobe" button) ---

    /// <summary>The embed card's width: the full message-bubble column (the card IS the row;
    /// the width scales with it). Kept as a floor/cap knob for tests.</summary>
    public const float CardMaxWidth = 240f;

    /// <summary>Thumbnail's square edge inside the card (scaled). Tall enough to dominate the
    /// card (the name and button rows sit right of it / below it); the card's height derives
    /// from it.</summary>
    public const float CardThumb = 112f;

    /// <summary>Inner padding of the card on all sides (scaled).</summary>
    public const float CardPad = 8f;

    /// <summary>Gap between the card's title row and its download button (scaled).</summary>
    public const float CardRowGap = 6f;

    /// <summary>The download button's caption.</summary>
    public const string DownloadLabel = "Download with Wardrobe";

    /// <summary>Trailing feedback on the download button after a click (the staging request is
    /// queued for the app).</summary>
    public const string DownloadQueuedLabel = "Queued";

    /// <summary>The embed card's total height for an image row of <paramref name="thumb"/>
    /// and a text line of <paramref name="lineH"/>: top pad + title line + row gap + image row
    /// + row gap + button row (text line + 0.6·pad) + bottom pad — the same arithmetic the
    /// draw uses, so the slot measure and the drawn card agree.</summary>
    public static float CardHeight(float thumb, float lineH, float scale)
        => (2.6f * CardPad + 2f * CardRowGap) * scale + 2f * lineH + thumb;

    /// <summary>The card's width inside <paramref name="bubbleMaxW"/>: the design width capped
    /// by the column (scaled).</summary>
    /// <summary>The embed card's width: the full message-bubble column (the card IS the row;
    /// the width scales with it, never beyond it).</summary>
    public static float CardWidth(float bubbleMaxW, float scale)
        => Math.Clamp(bubbleMaxW, 0f, MathF.Max(0f, bubbleMaxW));

    /// <summary>
    /// Flows a message's links where some draw as full-width embed cards and the rest as
    /// content-sized text chips. Cards get their own exclusive line (width
    /// <paramref name="cardW"/>, X 0); text chips flow left-to-right and wrap as in
    /// <see cref="Flow"/> — but never share a line with a card. Returns each link's placement
    /// (input order), the line count, and per-line flags (true = the line holds a card).
    /// </summary>
    public static (IReadOnlyList<ChipPlacement> Places, int Lines, IReadOnlyList<bool> CardLines) FlowMixed(
        IReadOnlyList<float> widths, IReadOnlyList<bool> cards, float cardW, float maxRowW, float gap)
    {
        var places = new List<ChipPlacement>(widths.Count);
        var lineCards = new List<bool>();
        var max = MathF.Max(1f, maxRowW);
        var line = 0;
        var x = 0f;
        var curIsCard = false;
        for (var i = 0; i < widths.Count; i++)
        {
            if (cards[i])
            {
                // A card needs a fresh exclusive line: finish any open text line first.
                if (x > 0f) { line++; x = 0f; curIsCard = false; }
                SetLine(lineCards, line, true);
                places.Add(new ChipPlacement(i, line, 0f, Math.Clamp(cardW, 0f, max)));
                line++;
                x = 0f;
                curIsCard = false;
                continue;
            }
            // A text chip never joins a card's line.
            if (curIsCard) { line++; x = 0f; curIsCard = false; }
            SetLine(lineCards, line, false);
            var w = Math.Clamp(widths[i], 0f, max);
            if (x > 0f && x + gap + w > max)
            {
                line++;
                x = 0f;
                SetLine(lineCards, line, false);
            }
            if (x > 0f) x += gap;
            places.Add(new ChipPlacement(i, line, x, w));
            x += w;
        }
        return (places, places.Count == 0 ? 0 : line + 1, lineCards);
    }

    /// <summary>Grows the per-line card flags to <paramref name="index"/> (a line with no entry
    /// yet is a text line; cards set their flag when placed).</summary>
    private static void SetLine(List<bool> flags, int index, bool isCard)
    {
        while (flags.Count <= index) flags.Add(false);
        flags[index] = isCard || flags[index];
    }

    /// <summary>Total height of a mixed chip/card block: each line contributes its own height
    /// (card lines: <paramref name="cardH"/>, text lines: <paramref name="chipH"/>), plus
    /// <paramref name="gap"/> between lines, plus the waiting subtitle when
    /// <paramref name="waiting"/>. Returns 0 for a line count &lt;= 0.</summary>
    public static float BlockHeightMixed(int lines, IReadOnlyList<bool> cardLines, float chipH, float cardH, float gap, float subtitleH, bool waiting)
    {
        if (lines <= 0) return 0f;
        var h = 0f;
        for (var i = 0; i < lines; i++)
            h += (i < cardLines.Count && cardLines[i] ? cardH : chipH) + (i > 0 ? gap : 0f);
        if (waiting) h += gap + subtitleH;
        return h;
    }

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

    /// <summary>The registrable-looking host of a URL for the embed card's provenance sub-label:
    /// scheme and leading "www." dropped, nothing after the first "/" — no truncation, the four
    /// allowed marketplace hosts are short. Empty for null/blank/non-http input.</summary>
    public static string SnippetHost(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return "";
        var s = url.Trim();
        var scheme = s.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0)
            s = s[(scheme + 3)..];
        var cut = s.IndexOf('/', StringComparison.Ordinal);
        if (cut >= 0)
            s = s[..cut];
        s = s.TrimEnd('/');
        if (s.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
            s = s[4..];
        return s;
    }

    /// <summary>Truncate to at most <paramref name="max"/> characters (including the trailing
    /// "…" when cut). Spoofable characters (control + Unicode format, e.g. bidi overrides) are
    /// stripped first — a truncation that kept an RLO could visually relocate the "…". A max
    /// &lt;= 1 yields "…" (or "" for max 0).</summary>
    public static string Truncate(string? text, int max)
    {
        text = StripSpoofable(text);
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
