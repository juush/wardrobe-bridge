using System.Globalization;
using System.Text;

namespace WardrobeBridge.Security;

/// <summary>
/// The TV tablet's Overture "Twitch (test)" row: the pure decision table behind the little
/// resolver test strip under the radio card. No ImGui, no process, no IO — WardrobeBridge.Tests
/// pins the row's labels, the button gating and the result-line formatting. The view itself
/// (Ui/TwitchTestRow.cs) only draws these strings and forwards clicks.
/// </summary>
public static class TwitchTestRowCore
{
    /// <summary>The section heading and the input hint (the input is styled by the view, but the
    /// copy lives here so tests can pin it).</summary>
    public const string Heading = "Twitch (test)";
    public const string UrlHint = "Paste a Twitch video, clip or channel link";

    /// <summary>Hard cap on the pasted text the input accepts (chars): a Twitch link is well under
    /// this, and a pasted novel can never blow up the input buffer.</summary>
    public const int MaxUrlLength = 400;

    /// <summary>Display columns for the resolved title before the result line ellipsizes it. The
    /// view's <c>Fit</c> trims further by measured pixel width; this keeps the model short.</summary>
    public const int MaxTitleChars = 60;

    /// <summary>The resolve button's label: "Resolve", or "Resolving…" while a request is in
    /// flight. The ellipsis is the horizontal-ellipsis char (U+2026), never three dots.</summary>
    public static string ResolveButtonLabel(bool resolving) => resolving ? "Resolving…" : "Resolve";

    /// <summary>Whether the resolve button accepts a press. A press while a resolve is in flight
    /// is allowed on purpose: it cancels the previous request and starts the new one (the row's
    /// CancellationTokenSource swap). Only an empty or whitespace draft is refused.</summary>
    public static bool CanResolve(string? draft) => !string.IsNullOrWhiteSpace(draft);

    /// <summary>The parse-failure line for input that is not a Twitch link at all. Rendered inline
    /// without ever calling the resolver.</summary>
    public static string NotTwitchCopy => TwitchPlaybackPlan.ErrorCopy(TwitchError.NotTwitchUrl);

    /// <summary>The play button's label. <paramref name="wired"/> is whether a playback host is
    /// registered; <paramref name="playing"/> is whether that host currently plays this row's
    /// link. The "not wired yet" state is a disabled button, never a hidden one — the user should
    /// see that Play exists and that slice 3 has not plugged in yet.</summary>
    public static string PlayButtonLabel(bool wired, bool playing)
    {
        if (!wired) return "Play (not wired yet)";
        return playing ? "Stop" : "Play";
    }

    /// <summary>Whether the play button accepts clicks: only when a host is registered AND the
    /// last resolve succeeded. The host being absent makes it a disabled button with the
    /// tooltip copy below; an unresolved/erroneous row has nothing to play yet.</summary>
    public static bool CanPlay(bool wired, bool hasResolved) => wired && hasResolved;

    /// <summary>Tooltip for the disabled play button when no playback host is registered.</summary>
    public static string NotWiredTooltip => "Playback isn't wired up yet — the decoder arrives in a later build.";

    /// <summary>The state word for the row's status line: idle before anything was pasted, then
    /// resolving/resolved/failed. Word-based only — no spinner (reduced motion).</summary>
    public static string StateLine(TwitchTestState state, TwitchError error)
    {
        return state switch
        {
            TwitchTestState.Idle => IdleCopy,
            TwitchTestState.Resolving => "Resolving…",
            TwitchTestState.Resolved => "Resolved.",
            TwitchTestState.Failed => FailureLine(error),
            _ => string.Empty,
        };
    }

    /// <summary>The idle line before anything has been typed or attempted.</summary>
    public const string IdleCopy = "Paste a Twitch link to test the resolver.";

    private static string FailureLine(TwitchError error)
    {
        var copy = TwitchPlaybackPlan.ErrorCopy(error);
        return string.IsNullOrEmpty(copy) ? "Resolve failed." : "Failed — " + copy;
    }

    /// <summary>One "key: value" pair of the resolved facts: kind, codec/ext, duration, title.
    /// The view joins them with a middle dot (or wraps at the row width); the pure side owns the
    /// formatting so a fixture pins the exact text.</summary>
    public static string DescribeResolved(TwitchTarget target, TwitchResolved resolved)
    {
        var parts = new List<string>(5);
        parts.Add("kind: " + KindName(target.Kind));

        var codec = string.IsNullOrWhiteSpace(resolved.Acodec) ? "—" : resolved.Acodec!.Trim();
        var ext = string.IsNullOrWhiteSpace(resolved.Ext) ? "—" : resolved.Ext!.Trim();
        parts.Add("codec: " + codec);
        parts.Add("ext: " + ext);

        if (resolved.DurationSeconds is { } seconds)
            parts.Add("duration: " + FormatDuration(seconds));
        else
            parts.Add("duration: —");

        var title = string.IsNullOrWhiteSpace(resolved.Title) ? "—" : Collapse(resolved.Title);
        parts.Add("title: " + Truncate(title, MaxTitleChars));

        if (!string.IsNullOrWhiteSpace(resolved.Protocol))
            parts.Add("protocol: " + resolved.Protocol!.Trim());

        return string.Join(" · ", parts);
    }

    /// <summary>The pasted text normalised for the resolver: trimmed; an empty string stays
    /// empty (the caller skips the start rather than calling with a blank link).</summary>
    public static string NormalizeDraft(string? draft) => string.IsNullOrWhiteSpace(draft) ? string.Empty : draft!.Trim();

    /// <summary>Human duration: "1h 2m", "3m 4s", "16s". Whole seconds; negative/NaN → "—".</summary>
    public static string FormatDuration(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0) return "—";
        var total = (long)Math.Round(seconds);
        var h = total / 3600;
        var m = (total % 3600) / 60;
        var s = total % 60;
        if (h > 0) return m > 0 ? $"{h}h {m}m" : $"{h}h";
        if (m > 0) return s > 0 ? $"{m}m {s}s" : $"{m}m";
        return $"{s}s";
    }

    /// <summary>Collapse runs of whitespace (a title can carry newlines from yt-dlp) to one space.</summary>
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

    /// <summary>Plain char truncation with an ellipsis ("…"), for the model side of the result
    /// line. The view additionally measures pixels against the row width.</summary>
    public static string Truncate(string? text, int maxChars)
    {
        if (string.IsNullOrEmpty(text)) return "—";
        if (maxChars <= 0) return "…";
        if (text!.Length <= maxChars) return text;
        return text.AsSpan(0, maxChars).ToString().TrimEnd() + "…";
    }

    /// <summary>The link kind's display word.</summary>
    public static string KindName(TwitchTarget.LinkKind kind) => kind switch
    {
        TwitchTarget.LinkKind.Vod => "vod",
        TwitchTarget.LinkKind.Clip => "clip",
        TwitchTarget.LinkKind.Live => "live",
        _ => "not:twitch",
    };

    /// <summary>The row's small state machine label for the resolve task.</summary>
    public static string ResolveStateName(TwitchTestState state) => state switch
    {
        TwitchTestState.Idle => "idle",
        TwitchTestState.Resolving => "resolving",
        TwitchTestState.Resolved => "resolved",
        TwitchTestState.Failed => "failed",
        _ => "idle",
    };

    /// <summary>The short diagnostic the row can show under the resolve line: the resolver
    /// outcome's error copy, or empty when the resolve succeeded (the facts line already says
    /// what came back).</summary>
    public static string OutcomeCopy(TwitchError error) => TwitchPlaybackPlan.ErrorCopy(error);
}

/// <summary>The row's resolve-task states. Idle = nothing typed/attempted; Resolving = a
/// background resolve is in flight; Resolved = the facts line is populated; Failed = the parse
/// or the resolver refused (the reason sits in the row's error field).</summary>
public enum TwitchTestState
{
    Idle = 0,
    Resolving = 1,
    Resolved = 2,
    Failed = 3,
}
