using System;
using System.Collections.Generic;

namespace WardrobeBridge.Security;

/// <summary>
/// Layout rules for the notifications side panel's rows (StatusBar's DrawNotificationsPanel):
/// every row is the SAME height — one actor line plus up to <see cref="MaxTextLines"/> wrapped
/// text lines — and a longer notification wraps onto the next line (clamped with an ellipsis)
/// instead of spilling out of the panel. Pure so the tests can pin the rules without ImGui.
/// </summary>
internal static class NotifyRows
{
    /// <summary>Text lines a row's body may use (the actor line is extra and never truncated).</summary>
    public const int MaxTextLines = 2;

    /// <summary>Uniform row height: actor line + 2 body lines + vertical breathing room
    /// (5 units of scale above and below the three text lines).</summary>
    public static float RowHeight(float lineHeight, float scale)
        => lineHeight * (1 + MaxTextLines) + 10f * scale;

    /// <summary>Gap between consecutive rows.</summary>
    public static float RowGap(float scale) => 4f * scale;

    /// <summary>
    /// Word-wraps <paramref name="text"/> to <paramref name="maxWidth"/> (measured with
    /// <paramref name="measureX"/>) and clamps to <paramref name="maxLines"/> lines, appending
    /// an ellipsis to the last kept line when anything was cut. Returns the text with '\n'
    /// separators, ready for a single AddText. Empty input stays empty.
    /// </summary>
    public static string WrapClamped(string text, float maxWidth, Func<string, float> measureX, int maxLines)
    {
        if (string.IsNullOrWhiteSpace(text) || maxLines < 1)
            return string.Empty;

        // Tokenise the original words once, then greedily fill lines; keep a cursor so the
        // "anything cut" decision is exact even when a line breaks mid-sequence.
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var lines = new List<string>();
        var cursor = 0;
        while (cursor < words.Length && lines.Count < maxLines)
        {
            var line = words[cursor];
            cursor++;
            // A lone word wider than the column is cut with an ellipsis (nothing else fits).
            if (measureX(line) > maxWidth)
            {
                while (line.Length > 1 && measureX(line + "…") > maxWidth)
                    line = line[..^1];
                line += "…";
                lines.Add(line);
                break;
            }
            // Grow the line while the next word still fits within the width.
            while (cursor < words.Length)
            {
                var attempt = line + " " + words[cursor];
                if (measureX(attempt) > maxWidth) break;
                line = attempt;
                cursor++;
            }
            lines.Add(line);
        }

        // Cut means: words never consumed (filled every line and ran out of lines). An ellipsis
        // is appended to the last line, shortened if the marker itself overflows the width.
        // NB: each iteration must drop one CONTENT character — stripping the trailing ellipsis
        // and re-applying it would leave the string unchanged and loop forever (the game-freeze
        // bug this guard exists against).
        if (cursor < words.Length && lines.Count > 0)
        {
            var last = lines[^1] + "…";
            while (last.Length > 1 && measureX(last) > maxWidth)
            {
                var baseText = last[..^1];              // drop the ellipsis…
                if (baseText.Length > 0)
                    baseText = baseText[..^1];          // …and one content character
                last = baseText.TrimEnd() + "…";        // re-apply the ellipsis
            }
            lines[^1] = last.TrimEnd();
        }
        return string.Join("\n", lines);
    }
}
