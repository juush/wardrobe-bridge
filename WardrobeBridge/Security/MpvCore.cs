namespace WardrobeBridge.Security;

/// <summary>
/// PURE decision logic for the Overture Twitch video stack: libmpv options, deadliness,
/// the watchdog state machine and the canvas ladder. No DllImport, no threads, no IO — the
/// impure half (<c>MpvNative</c> / <c>MpvPlayback</c> / <c>MpvRenderer</c> / <c>MpvSupervisor</c>)
/// only executes what these functions decide, so WardrobeBridge.Tests can walk every branch
/// without a native library or a game process.
///
/// The watchdog design mirrors the research report's thresholds:
///  - command reply overdue (init 15 s, load accept 15 s, file-loaded 45 s),
///  - no property change / time-pos for &gt; 3 s while unpaused,
///  - frame watermark stale &gt; 1.5 s while video should be advancing,
///  - render call stuck &gt; 2 s,
///  - event loop tick gap &gt; 1 s,
///  - MPV_EVENT_QUEUE_OVERFLOW (integrity loss),
///  - error-level log messages (classified).
/// </summary>
public static class MpvCore
{
    /// <summary>The P/Invoke library name (the verified DLL is loaded by the resolver in
    /// <c>MpvNative</c> from the plugin's mediadeps folder only).</summary>
    public const string Library = "libmpv-2";

    // ---- watchdog thresholds (milliseconds) ------------------------------------------------

    /// <summary>mpv_initialize() must answer within this; a hung init is a start failure.</summary>
    public const int InitDeadlineMs = 15_000;

    /// <summary>The loadfile command must be accepted within this.</summary>
    public const int LoadAcceptDeadlineMs = 15_000;

    /// <summary>After acceptance, the file-loaded event (or first frame) must arrive within
    /// this, even for a paused join.</summary>
    public const int FileLoadedDeadlineMs = 45_000;

    /// <summary>No property-change / time-pos event for this long while unpaused = suspect.</summary>
    public const int NoProgressMs = 3_000;

    /// <summary>The frame watermark going stale longer than this while video should be
    /// advancing = suspect.</summary>
    public const int FrameStaleMs = 1_500;

    /// <summary>A single render call stuck longer than this = suspect.</summary>
    public const int RenderStuckMs = 2_000;

    /// <summary>The event loop's wait loop produced no MPV_EVENT_NONE tick for this long =
    /// suspect (the thread is wedged in a native call).</summary>
    public const int EventTickGapMs = 1_000;

    /// <summary>How long Healthy may look suspect before the supervisor acts.</summary>
    public const int SuspectGraceMs = 5_000;

    /// <summary>How many failed recoveries before the player is disabled for the session.</summary>
    public const int MaxFailedRecoveries = 2;

    /// <summary>How long a stopped player may take to join its threads before it is abandoned
    /// as a zombie (never freed: freeing a hung native context on a live thread crashes).</summary>
    public const int TeardownJoinMs = 2_000;

    /// <summary>The render thread's wait slice.</summary>
    public const int RenderWaitMs = 250;

    /// <summary>The event loop's wait-event timeout (seconds, as the C API takes it).</summary>
    public const double EventWaitSeconds = 0.1;

    // ---- supervisor state -----------------------------------------------------------------

    /// <summary>The supervisor lifecycle state. <see cref="DisabledForSession"/> is terminal
    /// for the session: after two failed recoveries the player stays off until the plugin
    /// restarts.</summary>
    public enum SupervisorState
    {
        Disabled = 0,
        Starting = 1,
        Healthy = 2,
        Suspect = 3,
        Recovering = 4,
        AudioOnly = 5,
        DisabledForSession = 6,
    }

    /// <summary>What one supervisor step wants done. <see cref="RestartPlayer"/> drives the
    /// one allowed restart: stop + safe teardown + one fresh start.</summary>
    public enum SupervisorAction
    {
        None = 0,
        StartPlayer = 1,
        RestartPlayer = 2,
        EnterAudioOnly = 3,
        DisableForSession = 4,
    }

    /// <summary>The facts one watchdog step reads. Every field is a plain value the supervisor
    /// samples off its own threads; nothing here touches mpv.</summary>
    public readonly record struct WatchdogFacts(
        SupervisorState State,
        int FailedRecoveries,
        bool CommandOverdue,
        bool NoProgressWhileUnpaused,
        bool FrameStale,
        bool RenderStuck,
        bool EventLoopGap,
        bool QueueOverflow,
        bool ErrorLogClassified,
        long MsInCurrentState)
    {
        public static WatchdogFacts Initial { get; } =
            new(SupervisorState.Disabled, 0, false, false, false, false, false, false, false, 0);
    }

    /// <summary>One step of the watchdog state machine. Deterministic: given the sampled facts
    /// and the time spent in the current state, it returns the next state plus the action the
    /// supervisor should take. The recovery attempt count is carried by the caller (it only
    /// changes when a recovery fails, which the caller observes by the player never reaching
    /// Healthy).</summary>
    public static (SupervisorState Next, SupervisorAction Action) Step(in WatchdogFacts f)
    {
        // Terminal: nothing further happens this session.
        if (f.State == SupervisorState.DisabledForSession)
            return (SupervisorState.DisabledForSession, SupervisorAction.None);

        // Integrity loss is immediate: a queue overflow means events were dropped and the
        // property snapshot can no longer be trusted.
        var integrityLoss = f.QueueOverflow || f.ErrorLogClassified;

        switch (f.State)
        {
            case SupervisorState.Disabled:
                return (SupervisorState.Disabled, SupervisorAction.None);

            case SupervisorState.Starting:
                // A start that never becomes Healthy (its own deadlines are CommandOverdue /
                // FrameStale in the supervisor's start task) is treated like a failed recovery.
                if (integrityLoss || f.CommandOverdue)
                    return RecoverOrGiveUp(f);
                return (SupervisorState.Starting, SupervisorAction.None);

            case SupervisorState.Healthy:
                if (f.RenderStuck || f.EventLoopGap || integrityLoss)
                    return (SupervisorState.Suspect, SupervisorAction.None);
                if (f.CommandOverdue || f.NoProgressWhileUnpaused || f.FrameStale)
                    return (SupervisorState.Suspect, SupervisorAction.None);
                return (SupervisorState.Healthy, SupervisorAction.None);

            case SupervisorState.Suspect:
                if (f.State == SupervisorState.Suspect && f.MsInCurrentState >= SuspectGraceMs)
                    return RecoverOrGiveUp(f);
                return (SupervisorState.Suspect, SupervisorAction.None);

            case SupervisorState.Recovering:
                // The supervisor drives the restart itself; the step is passive here so the
                // restart task owns the transitions out of Recovering.
                return (SupervisorState.Recovering, SupervisorAction.None);

            case SupervisorState.AudioOnly:
                // Audio-only is a resting state: the audio of record keeps playing and there is
                // no frame to watch. Nothing escalates from here.
                return (SupervisorState.AudioOnly, SupervisorAction.None);

            default:
                return (SupervisorState.Disabled, SupervisorAction.None);
        }
    }

    /// <summary>A recovery attempt: stop + safe teardown + one restart while attempts remain,
    /// else fall to AudioOnly (one failed recovery) and DisabledForSession (two).</summary>
    private static (SupervisorState Next, SupervisorAction Action) RecoverOrGiveUp(in WatchdogFacts f)
    {
        if (f.FailedRecoveries >= MaxFailedRecoveries)
            return (SupervisorState.DisabledForSession, SupervisorAction.DisableForSession);
        if (f.FailedRecoveries >= MaxFailedRecoveries - 1)
            return (SupervisorState.AudioOnly, SupervisorAction.EnterAudioOnly);
        return (SupervisorState.Recovering, SupervisorAction.RestartPlayer);
    }

    /// <summary>The state the supervisor moves to after a start succeeds (first frame seen, no
    /// suspect signal): Healthy. Pure so tests pin it.</summary>
    public static SupervisorState AfterStart(bool ok) =>
        ok ? SupervisorState.Healthy : SupervisorState.AudioOnly;

    // ---- libmpv options --------------------------------------------------------------------

    /// <summary>One libmpv option (name, value) the player sets before mpv_initialize. Order
    /// does not matter to mpv, but the list is deterministic so the tests can pin it.</summary>
    public readonly record struct Option(string Name, string Value);

    /// <summary>Stream reconnect options for the lavf demuxer: a dropped HLS segment on a live
    /// Twitch stream reconnects instead of ending playback. Mirrors AetherPhone's string.</summary>
    public const string StreamReconnectOptions =
        "reconnect=1,reconnect_streamed=1,reconnect_on_network_error=1,reconnect_on_http_error=5xx,reconnect_delay_max=30";

    /// <summary>The options the video player sets before initialize: software render only
    /// (vo=libmpv), sw-fast profile, no hardware decode, audio disabled (the audio of record is
    /// the existing TwitchAudioService path — mpv runs MUTED so the two never double-play), no
    /// yt-dlp hook (we resolve to a direct URL ourselves), no terminal, idle, keep-open off,
    /// warns only, audio-fallback-to-null, stream reconnect.
    ///
    /// <paramref name="wineTls"/> is true under Wine, where the TLS verify path is the
    /// AetherPhone precedent (<c>tls-verify=no</c> for direct media URLs — Wine's certificate
    /// store is not wired into libmpv's FFmpeg).</summary>
    public static IReadOnlyList<Option> Options(bool wineTls)
    {
        var list = new List<Option>(14)
        {
            new("vo", "libmpv"),
            new("profile", "sw-fast"),
            new("hwdec", "no"),
            new("aid", "no"),
            new("vid", "auto"),
            new("ytdl", "no"),
            new("terminal", "no"),
            new("idle", "yes"),
            new("keep-open", "no"),
            new("msg-level", "all=warn"),
            new("audio-fallback-to-null", "yes"),
            new("stream-lavf-o", StreamReconnectOptions),
            new("video-timing-offset", "0"),
            new("audio-display", "no"),
        };
        if (wineTls) list.Add(new("tls-verify", "no"));
        return list;
    }

    /// <summary>Render-context parameter types the software renderer uses (MPV_RENDER_PARAM_*).</summary>
    public const int ParamInvalid = 0;
    public const int ParamApiType = 1;
    public const int ParamAdvancedControl = 10;
    public const int ParamSwSize = 17;
    public const int ParamSwFormat = 18;
    public const int ParamSwStride = 19;
    public const int ParamSwPointer = 20;

    /// <summary>The software render API type string (MPV_RENDER_API_TYPE_SW).</summary>
    public const string ApiTypeSoftware = "sw";
    /// <summary>The pixel format for the BGRA software buffer.</summary>
    public const string SwFormatBgra = "bgra";

    /// <summary>The render-update flag that means "a new frame is ready" (mpv_render_context_update
    /// returns a bitmask; 1 is MPV_RENDER_UPDATE_FRAME).</summary>
    public const ulong RenderUpdateFrame = 1;

    // ---- log classification ----------------------------------------------------------------

    /// <summary>The mpv log levels that count as an error for the watchdog. <paramref name="level"/>
    /// is the lower-case mpv level token ("error", "fatal", …).</summary>
    public static bool IsErrorLevel(string? level)
        => level is "error" or "fatal";

    /// <summary>Classify an error-level mpv log text into an integrity-loss reason (or null).
    /// The report says error-level messages are classified: only the ones that mean the event
    /// stream can no longer be trusted (a dropped queue, a failed decoder init, a broken output
    /// chain) count; a plain network hiccup does not.</summary>
    public static string? ClassifyErrorLog(string? prefix, string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = text!;
        if (prefix == "overflow") return "overflow";
        if (t.Contains("Failed to initialize", StringComparison.OrdinalIgnoreCase)) return "init-failed";
        if (t.Contains("Could not open", StringComparison.OrdinalIgnoreCase)) return "open-failed";
        if (t.Contains("EOF on", StringComparison.OrdinalIgnoreCase)) return "eof";
        if (t.Contains("Failed to load segment", StringComparison.OrdinalIgnoreCase)) return null;
        return null;
    }

    // ---- frame watermark -------------------------------------------------------------------

    /// <summary>True when the frame watermark is stale: no new frame version for longer than
    /// <see cref="FrameStaleMs"/> while the player is supposed to be advancing video.</summary>
    public static bool IsFrameStale(long nowMs, long lastFrameAtMs, bool shouldAdvance)
        => shouldAdvance && lastFrameAtMs > 0 && nowMs - lastFrameAtMs > FrameStaleMs;

    /// <summary>True when the event loop's last tick is older than <see cref="EventTickGapMs"/>.</summary>
    public static bool IsEventLoopGap(long nowMs, long lastTickAtMs)
        => lastTickAtMs > 0 && nowMs - lastTickAtMs > EventTickGapMs;

    /// <summary>True when a render call has been running longer than <see cref="RenderStuckMs"/>.</summary>
    public static bool IsRenderStuck(long nowMs, long renderCallStartedAtMs)
        => renderCallStartedAtMs > 0 && nowMs - renderCallStartedAtMs > RenderStuckMs;
}
