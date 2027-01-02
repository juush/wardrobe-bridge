using System.Text;

namespace WardrobeBridge.Security;

/// <summary>
/// Pure decision table behind the Overture music-tab strip (Ui/MusicRow.cs): the labels, the
/// button gating, the state word and the facts line for a resolved YouTube track. No ImGui, no
/// process, no IO — WardrobeBridge.Tests pins the strings; the view only draws them and
/// forwards clicks. Same discipline as <see cref="TwitchTestRowCore"/>.
/// </summary>
public static class MusicRowCore
{
    /// <summary>The section heading and the input hint.</summary>
    public const string Heading = "Music (test)";
    public const string UrlHint = "Paste a YouTube or YouTube Music link";

    /// <summary>Hard cap on the pasted text the input accepts (chars): a YouTube link is well
    /// under this and a pasted novel can never blow up the input buffer.</summary>
    public const int MaxUrlLength = 400;

    /// <summary>Display columns for the resolved title before the result line ellipsizes it.</summary>
    public const int MaxTitleChars = 60;

    /// <summary>The resolve button's label: "Resolve", or "Resolving…" while a request is in
    /// flight (horizontal ellipsis U+2026, never three dots).</summary>
    public static string ResolveButtonLabel(bool resolving) => resolving ? "Resolving…" : "Resolve";

    /// <summary>Whether the resolve button accepts a press. A press while a resolve is in
    /// flight is allowed on purpose (it cancels the previous one and starts the new one).</summary>
    public static bool CanResolve(string? draft) => !string.IsNullOrWhiteSpace(draft);

    /// <summary>The idle line before anything has been typed or attempted.</summary>
    public const string IdleCopy = "Paste a YouTube link to play a track in game.";

    /// <summary>The state word for the row's status line: idle / resolving / resolved / failed.
    /// Word-based only — no spinner (reduced motion).</summary>
    public static string StateLine(MusicRowState state, YtError error)
    {
        return state switch
        {
            MusicRowState.Idle => IdleCopy,
            MusicRowState.Resolving => "Resolving…",
            MusicRowState.Resolved => "Resolved.",
            MusicRowState.Failed => FailureLine(error),
            _ => string.Empty,
        };
    }

    private static string FailureLine(YtError error)
    {
        var copy = YtMusicPlan.ErrorCopy(error);
        return string.IsNullOrEmpty(copy) ? "Resolve failed." : "Failed — " + copy;
    }

    /// <summary>The play button's label: "Play (not wired yet)" when no host is registered
    /// (a disabled button, never hidden), else "Stop" while this row's track is playing, else
    /// "Play".</summary>
    public static string PlayButtonLabel(bool wired, bool playing)
    {
        if (!wired) return "Play (not wired yet)";
        return playing ? "Stop" : "Play";
    }

    /// <summary>Whether the play button accepts clicks: only when a host is registered AND the
    /// last resolve succeeded.</summary>
    public static bool CanPlay(bool wired, bool hasResolved) => wired && hasResolved;

    /// <summary>Tooltip for the disabled play button when no playback host is registered.</summary>
    public const string NotWiredTooltip = "Playback isn't wired up yet — the decoder arrives in a later build.";

    /// <summary>The playback key a row uses to detect "this row's track is the one playing":
    /// the canonical watch URL of the resolved link (the same string the host's CurrentUrl
    /// carries).</summary>
    public static string PlaybackKey(YtLink link, YtMusicResolveOutcome? outcome)
    {
        if (outcome?.Resolved is { IsUsable: true } resolved && !string.IsNullOrWhiteSpace(resolved.VideoId))
            return YtLink.WatchUrlFor(resolved.VideoId!);
        return link.IsYoutube ? link.NormalizedUrl : string.Empty;
    }

    /// <summary>One "key: value" line of the resolved facts: title, uploader, duration, codec,
    /// ext. <see cref="TwitchTestRowCore.DescribeResolved"/>'s discipline: the pure side owns
    /// the text so a fixture pins it.</summary>
    public static string DescribeResolved(YtTrackResolved resolved)
    {
        var parts = new List<string>(5);
        var title = string.IsNullOrWhiteSpace(resolved.Title) ? "—" : Collapse(resolved.Title);
        parts.Add("title: " + Truncate(title, MaxTitleChars));
        if (!string.IsNullOrWhiteSpace(resolved.Uploader))
            parts.Add("by: " + Truncate(Collapse(resolved.Uploader), MaxTitleChars));
        parts.Add("duration: " + (resolved.DurationSeconds is { } s ? FormatDuration(s) : "—"));
        parts.Add("codec: " + (string.IsNullOrWhiteSpace(resolved.Acodec) ? "—" : resolved.Acodec!.Trim()));
        parts.Add("ext: " + (string.IsNullOrWhiteSpace(resolved.Ext) ? "—" : resolved.Ext!.Trim()));
        return string.Join(" · ", parts);
    }

    /// <summary>The pasted text normalised for the resolver (trimmed; empty stays empty).</summary>
    public static string NormalizeDraft(string? draft) => string.IsNullOrWhiteSpace(draft) ? string.Empty : draft!.Trim();

    /// <summary>Human duration: "1h 2m", "3m 4s", "16s". Whole seconds; null/negative/NaN → "—".</summary>
    public static string FormatDuration(double? seconds)
    {
        if (seconds is not { } d || double.IsNaN(d) || double.IsInfinity(d) || d < 0) return "—";
        var total = (long)Math.Round(d);
        var h = total / 3600;
        var m = (total % 3600) / 60;
        var s = total % 60;
        if (h > 0) return m > 0 ? $"{h}h {m}m" : $"{h}h";
        if (m > 0) return s > 0 ? $"{m}m {s}s" : $"{m}m";
        return $"{s}s";
    }

    /// <summary>Collapse runs of whitespace to one space (a title can carry newlines).</summary>
    public static string Collapse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var sb = new StringBuilder(text!.Length);
        var lastSpace = true;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!lastSpace) sb.Append(' ');
                lastSpace = true;
            }
            else
            {
                sb.Append(ch);
                lastSpace = false;
            }
        }
        return sb.ToString().Trim();
    }

    /// <summary>Plain char truncation with an ellipsis ("…").</summary>
    public static string Truncate(string? text, int maxChars)
    {
        if (string.IsNullOrEmpty(text)) return "—";
        if (maxChars <= 0) return "…";
        if (text!.Length <= maxChars) return text;
        return text.AsSpan(0, maxChars).ToString().TrimEnd() + "…";
    }

    /// <summary>The parse-failure line for input that is not a YouTube link at all.</summary>
    public static string NotYoutubeCopy => YtMusicPlan.ErrorCopy(YtError.NotYoutubeUrl);
}

/// <summary>The music row's resolve-task states (same shape as TwitchTestState).</summary>
public enum MusicRowState
{
    Idle = 0,
    Resolving = 1,
    Resolved = 2,
    Failed = 3,
}
