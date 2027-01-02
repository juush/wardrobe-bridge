namespace WardrobeBridge.Security;

/// <summary>
/// Greedy word wrap for chat bubble text, with a hard break for oversized tokens: a word that
/// does not fit the column on its own line (a pasted URL is the classic case) is split
/// character-by-character across as many lines as its measured width requires, so the bubble
/// column is never overflowed by an unbreakable token (the old splitter only broke on spaces,
/// and the bubble sized itself to the widest unwrapped line — a long link pushed the bubble
/// out past the chat column). The measuring function is injected so the pure tests can use a
/// fake metrics; the UI feeds ImGui's CalcTextSize.
///
/// Behaviour kept from the original splitter: split on spaces only (multiple/consecutive
/// spaces preserved in the flow), newlines already in the text force line breaks, and the
/// returned lines are joined with '\n' for the draw side to split again.
///
/// Pure: no ImGui, no Dalamud — WardrobeBridge.Tests pins the rules with a synthetic measurer.
/// </summary>
public static class WordWrap
{
    /// <summary>Wraps <paramref name="text"/> to <paramref name="width"/> using
    /// <paramref name="measure"/> (measured pixel width of a candidate string). A token wider
    /// than the whole column is hard-broken across lines; the remainder keeps flowing so the
    /// following words continue after its last fragment.</summary>
    public static string Wrap(string? text, float width, Func<string, float> measure)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;
        if (width <= 0f)
            return text;
        var lines = new List<string>();
        foreach (var paragraph in text.Split('\n'))
        {
            var cur = string.Empty;
            foreach (var word in paragraph.Split(' '))
            {
                // A single word wider than the column: flush the current line, then hard-break
                // the word character by character. The trailing fragment becomes the current
                // line so the next word continues after it (or is flushed alone if empty).
                if (measure(word) > width && word.Length > 0)
                {
                    if (cur.Length > 0)
                    {
                        lines.Add(cur);
                        cur = string.Empty;
                    }
                    var chunk = string.Empty;
                    foreach (var ch in word)
                    {
                        var trial = chunk + ch;
                        if (chunk.Length > 0 && measure(trial) > width)
                        {
                            lines.Add(chunk);
                            chunk = ch.ToString();
                        }
                        else
                        {
                            chunk = trial;
                        }
                    }
                    cur = chunk;
                    continue;
                }

                var attempt = cur.Length == 0 ? word : cur + " " + word;
                if (measure(attempt) <= width || cur.Length == 0)
                    cur = attempt;
                else
                {
                    lines.Add(cur);
                    cur = word;
                }
            }
            if (cur.Length > 0)
                lines.Add(cur);
            else if (wordlessLine(paragraph))
                lines.Add(string.Empty);
        }
        return string.Join("\n", lines);
    }

    // An empty paragraph (a "\n\n" in the source) must yield an empty LINE so consecutive
    // blank lines survive the round-trip; the greedy loop produces no line for it.
    private static bool wordlessLine(string paragraph) => paragraph.Length == 0;
}
