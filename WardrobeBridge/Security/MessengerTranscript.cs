using System.Linq;

namespace WardrobeBridge.Security;

/// <summary>One renderable line of a new-message popup transcript: who sent it and the text.</summary>
public sealed record MessengerTranscriptLine(bool Outgoing, string Body);

/// <summary>
/// The lines a new-message popup shows: the newest non-system messages of the conversation
/// (the arrival itself is the last one), oldest first, plus how many older messages were cut.
/// Pure so the selection/truncation rules are unit-testable (no game, no ImGui).
/// </summary>
public sealed record MessengerTranscript(IReadOnlyList<MessengerTranscriptLine> Lines, int HiddenEarlier)
{
    /// <summary>How many recent messages the popup shows before older history is summarised.</summary>
    public const int MaxLines = 6;

    /// <summary>Longest flattened body per line; longer message bodies are cut with an ellipsis
    /// (the full text is still in the conversation when the popup is opened).</summary>
    public const int MaxCharsPerLine = 140;

    /// <summary>
    /// Selects the popup transcript from a conversation's messages (newest last, as stored).
    /// System notes ("tell could not be delivered") never appear; long bodies are flattened
    /// to a single line and clamped; <see cref="HiddenEarlier"/> counts the non-system
    /// messages older than the shown window.
    /// </summary>
    public static MessengerTranscript From(IReadOnlyList<ChatMessage> messages, int max = MaxLines)
    {
        messages ??= Array.Empty<ChatMessage>();
        if (max < 1) max = 1;

        List<ChatMessage> nonSystem = new(messages.Count);
        for (var i = 0; i < messages.Count; i++)
        {
            var m = messages[i];
            if (m is not null && !m.System && !string.IsNullOrWhiteSpace(m.Body))
                nonSystem.Add(m);
        }

        var take = Math.Min(max, nonSystem.Count);
        var lines = new List<MessengerTranscriptLine>(take);
        for (var i = nonSystem.Count - take; i < nonSystem.Count; i++)
        {
            var m = nonSystem[i];
            lines.Add(new MessengerTranscriptLine(m.Outgoing, Flatten(m.Body)));
        }

        return new MessengerTranscript(lines, nonSystem.Count - take);
    }

    /// <summary>Newlines and whitespace runs collapse to single spaces, edges trimmed, length
    /// clamped to MaxCharsPerLine.</summary>
    public static string Flatten(string body)
    {
        var t = (body ?? string.Empty).Trim();
        if (t.Length == 0) return string.Empty;
        var sb = new System.Text.StringBuilder(t.Length);
        var pendingSpace = false;
        foreach (var ch in t)
        {
            if (ch is ' ' or '\t' or '\r' or '\n')
            {
                pendingSpace = sb.Length > 0;
                continue;
            }
            if (pendingSpace)
            {
                sb.Append(' ');
                pendingSpace = false;
            }
            sb.Append(ch);
        }
        var flat = sb.ToString();
        return flat.Length <= MaxCharsPerLine ? flat : flat[..MaxCharsPerLine].TrimEnd() + "…";
    }
}
