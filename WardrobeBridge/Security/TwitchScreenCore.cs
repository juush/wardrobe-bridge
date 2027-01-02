namespace WardrobeBridge.Security;

/// <summary>
/// Pure text rules for the Overture TWITCH screen: the chat line formatting (plain text this
/// slice, no third-party emotes), the subscribe/support pill list, the "Subscriber-only" chip
/// copy, the audio-only line, and the status line composition. No ImGui, no IO — the view
/// (Ui/TwitchScreen.cs) only draws these strings.
/// </summary>
public static class TwitchScreenCore
{
    /// <summary>The chip copy when the stream is subscriber-only.</summary>
    public const string SubscriberOnlyChip = "Subscriber-only";

    /// <summary>The honest line when the video card has no picture but audio keeps playing.</summary>
    public const string AudioOnlyLine = "video unavailable — playing audio only";

    /// <summary>The chat column's empty-state line before any lines arrive.</summary>
    public const string ChatEmpty = "No chat yet.";

    /// <summary>The chat column's heading: the channel login, or "Chat" before a channel.</summary>
    public static string ChatHeading(string? channelLogin)
        => string.IsNullOrWhiteSpace(channelLogin) ? "Chat" : "#" + channelLogin!.Trim().TrimStart('#').ToLowerInvariant();

    /// <summary>One chat line's text: the shown name then the message text. Banners (USERNOTICE)
    /// render without a name prefix (the notice's own text already says who/what).</summary>
    public static string FormatLine(TwitchChatLine line, bool isBanner)
    {
        if (isBanner || string.IsNullOrWhiteSpace(line.ShownName))
            return Collapse(line.Text);
        return line.ShownName + ": " + Collapse(line.Text);
    }

    /// <summary>Collapse runs of whitespace (and drop control chars) so a message is one line.</summary>
    public static string Collapse(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var sb = new System.Text.StringBuilder(text!.Length);
        var lastSpace = true;
        foreach (var ch in text)
        {
            // Whitespace (including CR/LF/tab) collapses to a single space so a message reads as
            // one line; other control characters are dropped outright.
            if (char.IsWhiteSpace(ch))
            {
                if (!lastSpace) sb.Append(' ');
                lastSpace = true;
            }
            else if (!char.IsControl(ch))
            {
                sb.Append(ch);
                lastSpace = false;
            }
        }
        return sb.ToString().Trim();
    }

    /// <summary>The support pill list to draw: the always-present Subscribe pill first, then
    /// the lookup's bounded links (already ordered by <see cref="TwitchSupportLinks.Build"/>).
    /// A failed lookup still shows the Subscribe pill — the route never depends on the GQL
    /// answer.</summary>
    public static IReadOnlyList<TwitchSupportLink> Pills(string channelLogin, TwitchSupportResult? lookup)
    {
        var result = new List<TwitchSupportLink>();
        var login = string.IsNullOrWhiteSpace(channelLogin) ? null : channelLogin!.Trim().TrimStart('#').ToLowerInvariant();
        if (login is not null)
            result.Add(TwitchSupportLinks.SubscribeLink(login));
        if (lookup is { Ok: true } ok)
        {
            foreach (var link in ok.Links)
            {
                // The Subscribe pill is always ours; a channel's own /subs link is the same
                // route, so it is not repeated.
                if (link.Kind == TwitchSupportKind.TwitchSubs && link.Url == result[0].Url) continue;
                if (result.Any(r => string.Equals(r.Url, link.Url, StringComparison.OrdinalIgnoreCase))) continue;
                result.Add(link);
            }
        }
        return result;
    }

    /// <summary>True when the "Subscriber-only" chip should show for the lookup's stream info.</summary>
    public static bool ShowsSubscriberChip(TwitchSupportResult? lookup)
        => lookup is { Ok: true } && lookup.Stream.SubscriberOnly;

    /// <summary>The video card's status line from the screen state and the supervisor's facts:
    /// the pure <see cref="TwitchVideoPlan.StatusLine"/> words, escalated to the honest
    /// audio-only line when the supervisor gave up on video.</summary>
    public static string VideoStatus(TwitchVideoState state)
        => TwitchVideoPlan.StatusLine(state);

    /// <summary>True when the card must draw the honest audio-only line instead of a frame:
    /// the supervisor is in AudioOnly/disabled or mpv is not installed.</summary>
    public static bool ShouldDrawAudioOnlyLine(TwitchVideoState state)
        => TwitchVideoPlan.ShowsAudioOnlyLine(state);

    /// <summary>A short facts line under the video title: channel display name + viewers when
    /// the lookup succeeded, else empty (no invented numbers).</summary>
    public static string LookupFacts(TwitchSupportResult? lookup)
    {
        if (lookup is not { Ok: true } ok) return string.Empty;
        var parts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(ok.DisplayName)) parts.Add(ok.DisplayName);
        if (ok.Stream.ViewersCount is { } viewers) parts.Add(viewers.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) + " viewers");
        if (ok.Stream.Title is { Length: > 0 } title) parts.Add(title);
        return string.Join(" · ", parts);
    }

    /// <summary>Truncate the text to fit the character budget with an ellipsis ("…"); the view
    /// additionally measures pixels.</summary>
    public static string Truncate(string? text, int maxChars)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        if (maxChars <= 0) return "…";
        if (text!.Length <= maxChars) return text;
        return text.AsSpan(0, maxChars).ToString().TrimEnd() + "…";
    }
}
