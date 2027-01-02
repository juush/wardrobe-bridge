namespace WardrobeBridge.Security;

/// <summary>What kind of media URL the Twitch video resolver handed back. The resolved URL is a
/// DIRECT media address (never a page link): mpv is fed it with ytdl=no because its own yt-dlp
/// hook would spawn a second resolver, which breaks under Wine.</summary>
public enum TwitchVideoUrlKind
{
    Unknown = 0,
    /// <summary>A <c>.m3u8</c> master playlist (variants to pick from).</summary>
    M3u8Master = 1,
    /// <summary>A <c>.m3u8</c> media playlist (segments).</summary>
    M3u8Variant = 2,
    /// <summary>A direct progressive file: a clip's <c>.mp4</c>, or another direct extension.</summary>
    DirectFile = 3,
}

/// <summary>
/// Pure decision table for the Overture Twitch VIDEO slice: the yt-dlp format selector that
/// asks for a video rendition, which software canvas to render it on, and the classification of
/// the resolved media URL. No Dalamud, no process, no IO — WardrobeBridge.Tests pins the table.
///
/// The browser/TV route AetherPhone uses renders at 640×360 up to 1920×1080; our Overture card
/// is a quarter of a tablet window, so the ladder tops out at 854×480 (SW render cost rises
/// steeply above that).
/// </summary>
public static class TwitchVideoPlan
{
    /// <summary>The default maximum video height the format selector asks for.</summary>
    public const int DefaultMaxHeight = 720;

    /// <summary>The canvas the renderer starts on (and the only one this slice uploads).</summary>
    public const int DefaultCanvasWidth = 640;
    public const int DefaultCanvasHeight = 360;

    /// <summary>The largest canvas the ladder returns: 854×480 (16:9, even dimensions).</summary>
    public const int MaxCanvasWidth = 854;
    public const int MaxCanvasHeight = 480;

    /// <summary>The yt-dlp selector for a video rendition, mirroring AetherPhone's
    /// <c>MpvRenderer.FormatSelector</c>: prefer AVC video + audio, then an mp4 container, then a
    /// height-capped best, then any best. <paramref name="maxHeight"/> is clamped to a sane
    /// positive range so a garbage value never produces an empty selector.</summary>
    public static string FormatSelector(int maxHeight = DefaultMaxHeight)
    {
        var h = Math.Clamp(maxHeight, 144, 2160);
        return $"bestvideo[height<=?{h}][vcodec^=avc1]+bestaudio/"
            + $"bestvideo[height<=?{h}][ext=mp4]+bestaudio/"
            + $"best[height<=?{h}]/best";
    }

    /// <summary>The --print field list for a video resolve: the six audio fields
    /// (<see cref="TwitchPrintParse.Fields"/>) plus the display dimensions the canvas pick needs.
    /// Kept in one list so the resolver and the tests agree on the order.</summary>
    public static readonly IReadOnlyList<string> VideoFields =
        ["%(url)s", "%(acodec)s", "%(ext)s", "%(duration)s", "%(title)s", "%(protocol)s",
         "%(width)s", "%(height)s"];

    /// <summary>The picked software canvas: always 16:9, even dimensions, at most 854×480 and at
    /// least 640×360. SW render cost rises steeply above 854×480, so a 1080p source is capped
    /// there rather than upscaled.</summary>
    public static (int Width, int Height) CanvasFor(int sourceHeight)
    {
        if (sourceHeight <= 360) return (DefaultCanvasWidth, DefaultCanvasHeight);
        if (sourceHeight <= 480) return (MaxCanvasWidth, MaxCanvasHeight);
        return (MaxCanvasWidth, MaxCanvasHeight);
    }

    /// <summary>Pick the canvas for a resolved source (height may be unavailable → default).</summary>
    public static (int Width, int Height) CanvasFor(int? sourceHeight)
        => sourceHeight is { } h && h > 0 ? CanvasFor(h) : (DefaultCanvasWidth, DefaultCanvasHeight);

    /// <summary>Classify a resolved direct media URL. A <c>.m3u8</c> path is a playlist; whether
    /// it is a master or a variant is decided by the caller after fetching it (a master carries
    /// <c>#EXT-X-STREAM-INF</c>; the URL alone cannot tell). An <c>.mp4</c> (or other direct
    /// extension) is a progressive file. Anything else is Unknown — the caller logs and skips
    /// rather than feeding mpv a page URL.</summary>
    public static TwitchVideoUrlKind ClassifyUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return TwitchVideoUrlKind.Unknown;
        string path;
        try
        {
            if (!Uri.TryCreate(url!.Trim(), UriKind.Absolute, out var uri)) return TwitchVideoUrlKind.Unknown;
            if (uri.Scheme is not ("http" or "https")) return TwitchVideoUrlKind.Unknown;
            path = uri.AbsolutePath;
        }
        catch
        {
            return TwitchVideoUrlKind.Unknown;
        }

        if (path.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
            return TwitchVideoUrlKind.M3u8Variant;
        if (path.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".m4v", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".webm", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".ts", StringComparison.OrdinalIgnoreCase))
            return TwitchVideoUrlKind.DirectFile;
        return TwitchVideoUrlKind.Unknown;
    }

    /// <summary>Refine a playlist classification once the text is known: a master playlist
    /// (carrying <c>#EXT-X-STREAM-INF</c>) is <see cref="TwitchVideoUrlKind.M3u8Master"/>, a
    /// media playlist stays <see cref="TwitchVideoUrlKind.M3u8Variant"/>.</summary>
    public static TwitchVideoUrlKind RefinePlaylist(TwitchVideoUrlKind kind, string? playlistText)
    {
        if (kind != TwitchVideoUrlKind.M3u8Variant) return kind;
        return TwitchHls.IsMaster(playlistText) ? TwitchVideoUrlKind.M3u8Master : TwitchVideoUrlKind.M3u8Variant;
    }

    /// <summary>The one-line state word for the video card, word-based (no spinner): mirrors the
    /// Twitch test row's discipline. Pure so the UI and tests agree.</summary>
    public static string StatusLine(TwitchVideoState state) => state switch
    {
        TwitchVideoState.Idle => "No video",
        TwitchVideoState.Resolving => "Resolving video…",
        TwitchVideoState.Loading => "Loading video…",
        TwitchVideoState.Playing => "Playing",
        TwitchVideoState.AudioOnly => "Video unavailable — playing audio only",
        TwitchVideoState.Unavailable => "Video unavailable",
        TwitchVideoState.Failed => "Video failed",
        _ => string.Empty,
    };

    /// <summary>True when the card should draw the honest "audio only" line instead of a frame:
    /// the supervisor said AudioOnly, the session is disabled, or mpv is not installed.</summary>
    public static bool ShowsAudioOnlyLine(TwitchVideoState state)
        => state is TwitchVideoState.AudioOnly or TwitchVideoState.Unavailable;

    /// <summary>Whether the video card should ask the supervisor for a frame this frame.
    /// Playing only: a resolving/loading card has no frame yet, and an audio-only card never
    /// uploads.</summary>
    public static bool ShouldUploadFrame(TwitchVideoState state) => state == TwitchVideoState.Playing;

    /// <summary>The frame-upload cadence cap: at most 30 uploads a second, regardless of the
    /// render thread's rate. Returns true when enough time has passed since
    /// <paramref name="lastUploadMs"/> to upload again.</summary>
    public static bool UploadDue(long nowMs, long lastUploadMs, int minIntervalMs = 33)
        => lastUploadMs <= 0 || nowMs - lastUploadMs >= Math.Max(0, minIntervalMs);
}

/// <summary>The video card's small state machine label (pure; the Ui draws the words above).</summary>
public enum TwitchVideoState
{
    Idle = 0,
    Resolving = 1,
    Loading = 2,
    Playing = 3,
    /// <summary>mpv could not show video (unsupported, disabled, or the supervisor gave up):
    /// the card says so plainly and the audio of record keeps playing.</summary>
    AudioOnly = 4,
    /// <summary>mpv is not installed or not runnable on this host.</summary>
    Unavailable = 5,
    Failed = 6,
}
