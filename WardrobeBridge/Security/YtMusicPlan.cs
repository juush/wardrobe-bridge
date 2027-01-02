namespace WardrobeBridge.Security;

/// <summary>What yt-dlp printed for one resolved YouTube track. The URL is the only required
/// field; the rest is best-effort metadata (a music.youtube.com track may have no duration, an
/// uploader may be the channel rather than the artist). "NA"/empty → null, the same convention
/// as <see cref="TwitchPrintParse"/>.</summary>
public sealed record YtTrackResolved(
    string Url,
    string? Acodec,
    string? Ext,
    double? DurationSeconds,
    string Title,
    string? Uploader = null,
    string? VideoId = null)
{
    public bool IsUsable => !string.IsNullOrWhiteSpace(Url);
}

/// <summary>The error taxonomy the Overture music tab reports. Mirrors the Twitch taxonomy's
/// shape so the row copy stays consistent, with the YouTube-specific failures the extractor
/// actually produces (age gate, bot check, no match, unplayable format).</summary>
public enum YtError
{
    None = 0,
    /// <summary>The pasted text is not a YouTube / YouTube Music link.</summary>
    NotYoutubeUrl = 1,
    /// <summary>YouTube refused: age-restricted, sign-in required, members-only or private.</summary>
    Restricted = 2,
    /// <summary>YouTube refused the request as a bot / rate-limit check.</summary>
    BotCheck = 3,
    /// <summary>The video is gone or never existed at that id.</summary>
    Unavailable = 4,
    /// <summary>yt-dlp's YouTube extractor broke (unexpected output / site change).</summary>
    ExtractorBroken = 5,
    /// <summary>yt-dlp is not installed (or not runnable) on this platform.</summary>
    YtDlpMissing = 6,
    /// <summary>The host has no Media Foundation decoder for AAC (stock Wine).</summary>
    DecodeUnavailable = 7,
    /// <summary>The resolved audio format isn't one we can decode (not AAC/MP4/M4A).</summary>
    DecodeUnsupported = 8,
    /// <summary>The media server refused the track download (HTTP 403): the resolved URL expired
    /// or the CDN declined this client. Re-resolving usually fixes it.</summary>
    MediaRefused = 9,
}

/// <summary>What the YouTube resolve returned: the parsed track facts plus the error taxonomy
/// value on failure (the YouTube errors a refusal maps to). <see cref="Ok"/> mirrors the Twitch
/// outcome's shape so the UI row copies its pump logic.</summary>
public sealed record YtMusicResolveOutcome(
    YtTrackResolved? Resolved, YtError Error, bool Ran, bool TimedOut, string StderrTail)
{
    public bool Ok => Resolved is { IsUsable: true } && Error == YtError.None;
}

/// <summary>The yt-dlp invocation a single-track YouTube resolve uses, rendered purely so the
/// tests can pin the flags (no process).</summary>
public sealed record YtMusicCommand(IReadOnlyList<string> Flags, IReadOnlyList<string> Fields);

/// <summary>
/// Pure decision table for the Overture music tab's YouTube single-track playback:
///
/// - the yt-dlp selector: itag 140 (m4a AAC-LC, 48 kHz stereo) first, then the generic m4a
///   audio, then any audio — Opus (itag 251) is avoided on purpose because it does not ride the
///   Media Foundation AAC path Twitch VOD audio already uses;
/// - the --print field list (url, acodec, ext, duration, title, uploader, id) and its parser;
/// - the plan: tensor of (link kind × platform × Media Foundation availability) → container,
///   error. The YouTube result is either a direct m4a/mp4 URL (the common case) or an HLS
///   playlist (rare) — both go through the same decode pipeline as the Twitch audios.
/// - the stderr classifier for YouTube's specific refusals.
///
/// Unlike the Twitch invocation this one does NOT pass <c>--no-js-runtime</c>: YouTube's
/// extractor needs the JS runtime (deno, a pinned component) for its challenge checks.
/// </summary>
public static class YtMusicPlan
{
    /// <summary>Itag 140 is the m4a AAC-LC audio-only rendition (48 kHz stereo).</summary>
    public const string Selector = "140/bestaudio[ext=m4a]/bestaudio";

    /// <summary>The neutral user agent for yt-dlp's YouTube calls (the Twitch service uses
    /// "WardrobeAtelier-Twitch/1.0" for its HTTP; the YouTube path passes no UA — yt-dlp picks
    /// its own browser-shaped one, which YouTube's checks expect).</summary>
    public const string UserAgent = "WardrobeAtelier/1.0";

    /// <summary>Whether the resolve invocation passes <c>--no-js-runtime</c>: false for
    /// YouTube (the extractor needs the JS runtime; dropping the flag was verified working
    /// where the Twitch path passes it).</summary>
    public const bool NoJsRuntime = false;

    /// <summary>The --print fields, in the order the parser expects them: url, acodec, ext,
    /// duration, title, uploader, id.</summary>
    public static readonly IReadOnlyList<string> Fields =
        ["%(url)s", "%(acodec)s", "%(ext)s", "%(duration)s", "%(title)s", "%(uploader)s", "%(id)s"];

    /// <summary>The number of lines yt-dlp writes per resolved track.</summary>
    public const int FieldCount = 7;

    /// <summary>The flags before the print fields for a YouTube resolve: no warnings, skip the
    /// download, no playlist expansion (single track), the audio selector. No
    /// <c>--no-js-runtime</c>; no UA override (yt-dlp's own UA is what YouTube expects).</summary>
    public static readonly IReadOnlyList<string> BaseFlags =
    [
        "--no-warnings",
        "--skip-download",
        "--no-playlist",
        "-f", Selector,
    ];

    /// <summary>The yt-dlp invocation for one YouTube track resolve.</summary>
    public static YtMusicCommand Command() => new(BaseFlags, Fields);

    // ---- parse -----------------------------------------------------------------------------

    /// <summary>Parse yt-dlp's --print output for one track. Returns null when the output is
    /// empty or has no usable URL. A title with embedded newlines is the one field that can
    /// wrap: the parser takes the title as the block between the duration line and the tail
    /// (uploader, id), and joins it with a space.</summary>
    public static YtTrackResolved? Parse(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;
        var raw = output!.Split('\n');
        var lines = new List<string>(raw.Length);
        foreach (var line in raw) lines.Add(line.TrimEnd('\r'));
        while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1])) lines.RemoveAt(lines.Count - 1);
        if (lines.Count < FieldCount) return null;

        var url = Clean(lines[0]);
        if (url is null) return null;

        var acodec = Clean(lines[1]);
        var ext = Clean(lines[2]);
        var duration = ParseDuration(lines[3]);

        // The normal FieldCount form is exactly seven lines: url, acodec, ext, duration,
        // title, uploader, id — the tail (uploader, id) is the last two lines. A wrapped
        // title stretches everything between the duration line and that tail; the tail is
        // still the last two lines because uploader/id are always a single line each.
        var uploaderIndex = lines.Count - 2;
        if (uploaderIndex < 4) return null; // impossible for >= FieldCount lines, kept defensive
        var title = JoinTitle(lines, 4, uploaderIndex);
        var uploader = Clean(lines[uploaderIndex]);
        var id = Clean(lines[uploaderIndex + 1]);

        return new YtTrackResolved(url, acodec, ext, duration, title, uploader, id);
    }

    private static string JoinTitle(List<string> lines, int start, int end)
    {
        var parts = new List<string>();
        for (var i = start; i < end && i < lines.Count; i++)
        {
            var t = lines[i].Trim();
            if (t.Length > 0) parts.Add(t);
        }
        return string.Join(" ", parts).Trim();
    }

    private static string? Clean(string? line)
    {
        var trimmed = (line ?? string.Empty).Trim();
        if (trimmed.Length == 0) return null;
        if (string.Equals(trimmed, "NA", StringComparison.OrdinalIgnoreCase)) return null;
        return trimmed;
    }

    private static double? ParseDuration(string? line)
    {
        var clean = Clean(line);
        if (clean is null) return null;
        if (!double.TryParse(clean, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var value))
            return null;
        if (double.IsNaN(value) || double.IsInfinity(value) || value < 0) return null;
        return value;
    }

    // ---- plan ------------------------------------------------------------------------------

    /// <summary>The plan: the container route + the error (if any) that stops playback.</summary>
    public readonly record struct Result(
        MusicContainer Container,
        YtError Error,
        MusicOrigin Origin = MusicOrigin.YouTube)
    {
        public bool Playable => Error == YtError.None;
    }

    /// <summary>The inputs the plan keys on: the link kind (a parsed link or a target), the
    /// platform (reused <see cref="MediaComponentPlan.Platform"/>), the host's Media Foundation
    /// probe and the yt-dlp install check, plus the resolved facts (protocol/acodec/ext).</summary>
    public readonly record struct Facts(
        bool IsYoutubeLink,
        string? Protocol,
        string? Acodec,
        string? Ext,
        MediaComponentPlan.Platform Platform,
        bool MfAvailable,
        bool YtDlpInstalled)
    {
        public static Facts Empty { get; } = new(
            false, null, null, null, MediaComponentPlan.Platform.Unknown, false, false);
    }

    /// <summary>Plan for a resolved YouTube track. Order: not a YouTube link, yt-dlp missing,
    /// then the container from the facts (direct m4a/mp4 or playlist), then whether the host
    /// can decode it (AAC needs Media Foundation; a bare MP3 would be the managed reader).
    /// Everything here is finite: no live reconnect for a track.</summary>
    public static Result Plan(in Facts facts)
    {
        if (!facts.IsYoutubeLink)
            return new Result(MusicContainer.Unknown, YtError.NotYoutubeUrl);

        if (!facts.YtDlpInstalled)
            return new Result(MusicContainer.Unknown, YtError.YtDlpMissing);

        var container = ContainerFor(facts.Protocol, facts.Acodec, facts.Ext);
        if (container == MusicContainer.Unknown)
            return new Result(container, YtError.DecodeUnsupported);

        if (!CanDecode(container, facts.Platform, facts.MfAvailable))
            return new Result(container, YtError.DecodeUnavailable);

        return new Result(container, YtError.None);
    }

    /// <summary>The container for a resolved YouTube track from its facts: an m3u8 protocol is
    /// an fMP4 playlist (YouTube's HLS audio) unless the ext is a direct mp3; a direct m4a/mp4
    /// or an https protocol with an AAC codec is a direct M4A/MP4; a bare mp3 is the managed
    /// stream; anything else is Unknown (the row says unsupported). The audio ext decides
    /// DirectM4a vs DirectMp4; both decode through the same Media Foundation file reader.</summary>
    public static MusicContainer ContainerFor(string? protocol, string? acodec, string? ext)
    {
        var p = protocol ?? string.Empty;
        var a = acodec ?? string.Empty;
        var e = ext ?? string.Empty;

        if (e.Equals("mp3", StringComparison.OrdinalIgnoreCase)
            || a.Contains("mp3", StringComparison.OrdinalIgnoreCase))
            return MusicContainer.Mp3Stream;

        if (p.Contains("m3u8", StringComparison.OrdinalIgnoreCase))
            return MusicContainer.FMp4Playlist;

        if (e.Equals("m4a", StringComparison.OrdinalIgnoreCase)
            || e.Equals("aac", StringComparison.OrdinalIgnoreCase))
            return MusicContainer.DirectM4a;

        if (e.Equals("mp4", StringComparison.OrdinalIgnoreCase))
            return MusicContainer.DirectMp4;

        // A direct https URL with an AAC codec (the itag 140 shape: ext m4a, acodec mp4a.40.2).
        if ((p.Equals("https", StringComparison.OrdinalIgnoreCase) || p.Equals("http", StringComparison.OrdinalIgnoreCase))
            && a.Contains("mp4a", StringComparison.OrdinalIgnoreCase))
            return MusicContainer.DirectM4a;

        return MusicContainer.Unknown;
    }

    /// <summary>Can this host decode the container? MP3 is the managed reader (always); the
    /// AAC/MP4 routes need Media Foundation (native Windows and Wine/Proton when the probe says
    /// so; never a native-Linux process).</summary>
    public static bool CanDecode(MusicContainer container, MediaComponentPlan.Platform platform, bool mfAvailable)
    {
        if (container == MusicContainer.Mp3Stream) return true;
        if (container == MusicContainer.Unknown) return false;
        if (platform == MediaComponentPlan.Platform.LinuxNative) return false;
        return mfAvailable;
    }

    /// <summary>The user-facing copy for a YouTube error state. English, Wardrobe Atelier-facing,
    /// no spinners — the row shows a state word plus this line. Empty for None.</summary>
    public static string ErrorCopy(YtError error) => error switch
    {
        YtError.NotYoutubeUrl => "That isn't a YouTube or YouTube Music link.",
        YtError.Restricted => "YouTube won't play this one without signing in (age-restricted or private).",
        YtError.BotCheck => "YouTube asked for a sign-in check — try again in a moment.",
        YtError.Unavailable => "That video isn't available.",
        YtError.ExtractorBroken => "Couldn't resolve that YouTube link. Try again in a moment.",
        YtError.YtDlpMissing => "Install the link resolver to play YouTube audio.",
        YtError.DecodeUnavailable => "YouTube audio needs the Media Foundation decoder, which isn't available here.",
        YtError.DecodeUnsupported => "This YouTube track's audio format isn't supported here.",
        YtError.MediaRefused => "The media server refused the track download (it may have expired) — play it again to re-resolve.",
        _ => "",
    };

    /// <summary>Map yt-dlp's stderr to the YouTube taxonomy. Order matters: exec/spawn failures
    /// first (about the binary, not the link); the age/sign-in/members gate reads as
    /// Restricted; the bot/rate-limit check as BotCheck; a gone/private/terminated video as
    /// Unavailable; anything else yt-dlp complained about is ExtractorBroken.</summary>
    public static YtError ClassifyStderr(string? stderr)
    {
        if (string.IsNullOrWhiteSpace(stderr)) return YtError.ExtractorBroken;
        var text = stderr!;

        if (Contains(text, "no such file") || Contains(text, "cannot execute")
            || Contains(text, "permission denied") || Contains(text, "exec format error")
            || Contains(text, "not runnable") || Contains(text, "spawn failed"))
            return YtError.YtDlpMissing;

        if (Contains(text, "age-restricted") || Contains(text, "age restricted")
            || Contains(text, "sign in to confirm your age") || Contains(text, "age check")
            || Contains(text, "members-only") || Contains(text, "join this channel")
            || Contains(text, "this video is private") || Contains(text, "private video"))
            return YtError.Restricted;

        if (Contains(text, "sign in to confirm you're not a bot")
            || Contains(text, "sign in to confirm you’re not a bot")
            || Contains(text, "not a bot") || Contains(text, "bot check")
            || Contains(text, "too many requests") || Contains(text, "rate limit"))
            return YtError.BotCheck;

        if (Contains(text, "video unavailable") || Contains(text, "video not available")
            || Contains(text, "no longer available") || Contains(text, "does not exist")
            || Contains(text, "removed") || Contains(text, "terminated")
            || Contains(text, "unavailable"))
            return YtError.Unavailable;

        return YtError.ExtractorBroken;
    }

    private static bool Contains(string haystack, string needle)
        => haystack.Contains(needle, StringComparison.OrdinalIgnoreCase);
}
