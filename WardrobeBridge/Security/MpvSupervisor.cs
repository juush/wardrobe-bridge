using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Dalamud.Plugin.Services;

namespace WardrobeBridge.Security;

/// <summary>
/// The TV tablet's Overture Twitch VIDEO supervisor: owns the libmpv player's lifecycle, the
/// watchdog and the diagnostics. The public surface is NON-BLOCKING only: Post/Play/Stop enqueue
/// work for the command worker; reads are immutable snapshots; frame reads copy the latest
/// snapshot (<see cref="TryCopyLatestFrame"/>).
///
/// The watchdog decision logic is the PURE <see cref="MpvCore.Step"/>; this class only samples
/// the facts (deadlines, frame watermark, render-call marker, event-tick gap, queue overflow,
/// classified error logs), calls Step and executes the returned action:
///   - RestartPlayer: one stop + safe teardown + one fresh start (Recovering),
///   - EnterAudioOnly: the supervisor rests in AudioOnly (the audio of record keeps playing),
///   - DisableForSession: terminal for the session after two failed recoveries.
///
/// SAFE TEARDOWN (never on the game thread): stop uploads → enqueue quit → the worker joins the
/// render thread (signal frameReady first; Join(TearDownJoinMs); if hung, ABANDON as a zombie —
/// never free) → join the event thread → render_context_free then terminate_destroy on the
/// worker; if init is still in flight the startup task is retired off-thread.
///
/// Diagnostics go to the Dalamud log ([twitch-video] prefix) AND a direct-write video-freeze.log
/// under the plugin config folder (unbuffered, game-freeze-proof): render fps, last render ms,
/// longest stuck call, event-loop tick gap.
/// </summary>
internal sealed class MpvSupervisor : IDisposable
{
    private readonly IPluginLog? _log;
    private readonly string? _configDir;
    private readonly string? _logFilePath;
    private readonly Action<string> _diag;
    private readonly object _gate = new();
    private readonly object _writeGate = new();

    // The player session (null when disabled/unavailable).
    private IntPtr _mpvContext;
    private MpvPlayback? _playback;
    private MpvRenderer? _renderer;
    private Thread? _watchdog;
    private volatile bool _watchdogStop;
    private volatile bool _disposed;

    // supervisor state (guarded by _gate)
    private MpvCore.SupervisorState _state = MpvCore.SupervisorState.Disabled;
    private long _stateSinceMs;
    private int _failedRecoveries;
    private volatile bool _playerAvailable;
    private string? _lastError;

    // watchdog sampling scratch
    private long _lastDiagAtMs;
    private int _diagFramesAtLast;
    private long _longestStuckMs;
    private long _longestTickGapMs;
    private long _lastRenderMs;

    /// <summary>The current supervisor state (a value copy).</summary>
    internal MpvCore.SupervisorState State { get { lock (_gate) return _state; } }

    /// <summary>True when the player is usable (mpv was installed and initialised).</summary>
    internal bool IsAvailable => _playerAvailable;

    /// <summary>True when the supervisor has settled in AudioOnly or was disabled: the UI draws
    /// the honest "video unavailable — playing audio only" line.</summary>
    internal bool IsAudioOnly => State is MpvCore.SupervisorState.AudioOnly or MpvCore.SupervisorState.DisabledForSession;

    /// <summary>The last player error text (logs/UI), or null.</summary>
    internal string? LastError => Volatile.Read(ref _lastError);

    /// <summary>The video canvas (always CanvasWidth×CanvasHeight).</summary>
    internal static (int Width, int Height) Canvas => MpvRenderer.Canvas;

    /// <summary>True when a frame is available to upload (the supervisor has rendered one).</summary>
    internal bool HasFrame => _renderer is { HasFrame: true } && State == MpvCore.SupervisorState.Healthy;

    public MpvSupervisor(IPluginLog? log = null, string? configDir = null)
    {
        _log = log;
        _configDir = configDir;
        _logFilePath = string.IsNullOrEmpty(configDir) ? null : Path.Combine(configDir, "video-freeze.log");
        _diag = line => Diag(line);
    }

    /// <summary>Locate the verified libmpv DLL (the pinned, trust-checked mediadeps payload) and
    /// register the DllImport resolver. Returns false when it is not installed or its trust
    /// marker does not match: the supervisor then reports Unavailable, never throws.</summary>
    private bool EnsureLibrary()
    {
        if (MpvNative.LibraryPresent) return true;
        if (string.IsNullOrEmpty(_configDir)) return false;
        try
        {
            var platform = MediaPlatformProbe.Current;
            var pin = PinFor(platform);
            if (pin is null) return false;
            var folder = Path.Combine(_configDir, MediaSetupRules.InstallFolder,
                MediaSetupRules.ComponentFolder(MediaComponentPlan.Component.Mpv));
            var payload = Path.Combine(folder, MediaSetupRules.PayloadName(pin));
            if (!File.Exists(payload)) return false;

            // Trust check: the marker's digest must match the pin's DOWNLOAD digest (the same
            // rule the installer uses: InstalledFacts is always compared against pin.Sha256 —
            // for an archive component that is the archive's digest, NOT the extracted payload's;
            // the extracted payload has its own pin.PayloadSha256 which the installer verifies
            // during extraction). Comparing the marker against PayloadSha256 here made every
            // archive-installed libmpv fail the trust check forever ("video unavailable").
            var expected = pin.Sha256 ?? pin.PayloadSha256;
            var markerPath = Path.Combine(folder, MediaSetupRules.TrustMarker);
            if (!File.Exists(markerPath)) return false;
            var marker = File.ReadAllText(markerPath).Trim();
            var facts = new MediaSetupRules.InstalledFacts(true, marker, expected);
            if (!facts.IsInstalled)
            {
                Diag($"libmpv trust check failed ({payload}); video stays unavailable");
                return false;
            }

            MpvNative.Register(payload);
            return MpvNative.LibraryPresent;
        }
        catch (Exception e)
        {
            Diag($"libmpv locate failed: {e.GetType().Name}: {e.Message}");
            return false;
        }
    }

    private static MediaComponentPlan.Pin? PinFor(MediaComponentPlan.Platform platform)
    {
        if (platform == MediaComponentPlan.Platform.Unknown) return null;
        var family = MediaComponentPlan.OsFamily(MediaComponentPlan.Component.Mpv, platform);
        return MediaComponentPlan.FindPin(MediaComponentPlan.Component.Mpv, family);
    }

    /// <summary>Start the player session (off the draw thread: a background task does the
    /// native init). Idempotent while starting/healthy. Never throws.</summary>
    internal void Start()
    {
        if (_disposed) return;
        lock (_gate)
        {
            if (_state is MpvCore.SupervisorState.Starting or MpvCore.SupervisorState.Healthy
                or MpvCore.SupervisorState.Suspect or MpvCore.SupervisorState.Recovering)
                return;
            if (_state == MpvCore.SupervisorState.DisabledForSession) return;
            // AudioOnly is a resting state; a fresh explicit Start (e.g. after an mpv install)
            // retries from Starting once, without resetting the failed-recovery ledger.
            SetStateLocked(MpvCore.SupervisorState.Starting);
        }

        if (!EnsureLibrary())
        {
            _playerAvailable = false;
            SetState(MpvCore.SupervisorState.AudioOnly);
            Diag("libmpv is not installed (or not trusted): video unavailable, audio of record continues");
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                StartNative();
            }
            catch (Exception e)
            {
                Volatile.Write(ref _lastError, $"{e.GetType().Name}: {e.Message}");
                Diag($"player start failed: {e.GetType().Name}: {e.Message}");
                _playerAvailable = false;
                SetState(MpvCore.SupervisorState.AudioOnly);
            }
        });
    }

    private void StartNative()
    {
        // Native init: create, options, initialize, observe, render context (in MpvRenderer's
        // ctor), threads. The init deadline is checked by the watchdog's Start deadline row.
        var startedAt = Environment.TickCount64;
        var context = MpvNative.mpv_create();
        if (context == IntPtr.Zero)
        {
            Diag("mpv_create returned null");
            SetState(MpvCore.SupervisorState.AudioOnly);
            return;
        }

        try
        {
            SetOption(context, "vo", "libmpv");
            var wine = MediaPlatformProbe.Current == MediaComponentPlan.Platform.WindowsUnderWine;
            foreach (var option in MpvCore.Options(wine))
            {
                SetOption(context, option.Name, option.Value);
            }
            _ = MpvNative.mpv_request_log_messages(context, "terminal-default");

            var init = MpvNative.mpv_initialize(context);
            if (init < 0)
            {
                Diag($"mpv_initialize failed: {MpvNative.ErrorText(init)}");
                MpvNative.mpv_terminate_destroy(context);
                SetState(MpvCore.SupervisorState.AudioOnly);
                return;
            }

            // Observe the properties the renderer publishes into the snapshot.
            MpvNative.mpv_observe_property(context, 1, "time-pos", 5);
            MpvNative.mpv_observe_property(context, 2, "duration", 5);
            MpvNative.mpv_observe_property(context, 3, "pause", 3);
            MpvNative.mpv_observe_property(context, 4, "core-idle", 3);

            var playback = new MpvPlayback(context, _diag);
            var renderer = new MpvRenderer(context, playback, _diag);

            lock (_gate)
            {
                _mpvContext = context;
                _playback = playback;
                _renderer = renderer;
            }

            renderer.Start();
            playback.Start();
            _playerAvailable = true;
            EnsureWatchdog();

            Diag($"player started in {Environment.TickCount64 - startedAt} ms (canvas {MpvRenderer.CanvasWidth}x{MpvRenderer.CanvasHeight})");
            // Starting → Healthy is decided by the watchdog once a frame lands (or the start
            // deadline fires). A first frame can arrive within a frame tick or later.
        }
        catch (Exception e)
        {
            try { MpvNative.mpv_terminate_destroy(context); } catch { }
            Volatile.Write(ref _lastError, $"{e.GetType().Name}: {e.Message}");
            Diag($"player start threw: {e.GetType().Name}: {e.Message}");
            _playerAvailable = false;
            SetState(MpvCore.SupervisorState.AudioOnly);
        }
    }

    private static void SetOption(IntPtr ctx, string name, string value)
    {
        var result = MpvNative.mpv_set_option_string(ctx, name, value);
        // Ignore refusals: libmpv versions differ on harmless options (logged by the caller only
        // in debug); the critical ones are pinned by the tests in MpvCore.Options.
        _ = result;
    }

    /// <summary>Load a direct media URL (resolved by TwitchVideoResolver — never a page URL).
    /// Enqueues on the command worker; never blocks.</summary>
    internal void Play(string url)
    {
        if (_disposed || string.IsNullOrWhiteSpace(url)) return;
        var playback = _playback;
        if (playback is null || _state == MpvCore.SupervisorState.DisabledForSession) return;
        playback.Post(new MpvCommand(MpvCommandKind.Load, Url: url));
    }

    /// <summary>Stop the current media (the supervisor keeps the player alive for the next
    /// load). Enqueues; never blocks.</summary>
    internal void Stop()
    {
        var playback = _playback;
        playback?.Post(new MpvCommand(MpvCommandKind.Stop));
    }

    /// <summary>Copy the latest BGRA frame into the caller's buffer. The draw thread calls this
    /// (a lock-guarded memcpy). Returns false when no frame is available.</summary>
    internal bool TryCopyLatestFrame(Span<byte> destination)
    {
        var renderer = _renderer;
        if (renderer is null) return false;
        return renderer.TryCopyLatestFrame(destination);
    }

    /// <summary>Sample the watchdog facts and one <see cref="MpvCore.Step"/> decision on a
    /// scheduled worker (started lazily by <see cref="Start"/>/the first Play). Called by the
    /// watchdog thread loop.</summary>
    private void WatchdogLoop()
    {
        while (!_watchdogStop && !_disposed)
        {
            Thread.Sleep(250);
            try
            {
                Tick();
            }
            catch (Exception e)
            {
                Diag($"watchdog tick threw: {e.GetType().Name}: {e.Message}");
            }
        }
    }

    private void EnsureWatchdog()
    {
        if (_watchdog is { IsAlive: true }) return;
        _watchdogStop = false;
        _watchdog = new Thread(WatchdogLoop)
        {
            IsBackground = true,
            Name = "wardrobe-mpv-watchdog",
        };
        _watchdog.Start();
    }

    private void Tick()
    {
        var now = Environment.TickCount64;
        var renderer = _renderer;
        var playback = _playback;

        MpvCore.SupervisorState current;
        long since;
        lock (_gate) { current = _state; since = _stateSinceMs; }

        if (current == MpvCore.SupervisorState.Disabled || current == MpvCore.SupervisorState.AudioOnly
            || current == MpvCore.SupervisorState.DisabledForSession)
            return;

        // Starting → Healthy when the first frame landed; a start whose init hangs is caught by
        // the deadline row.
        if (current == MpvCore.SupervisorState.Starting && renderer is { HasFrame: true })
        {
            SetState(MpvCore.SupervisorState.Healthy);
            Diag("player healthy (first frame rendered)");
            return;
        }

        var snapshot = playback?.ReadSnapshot() ?? MpvPlayback.Snapshot.Empty;
        var shouldAdvance = snapshot.FileLoaded && !snapshot.Paused && !snapshot.CoreIdle;

        var commandOverdue = playback?.CommandOverdue == true || playback?.FileLoadOverdue == true;
        if (current == MpvCore.SupervisorState.Starting && now - since > MpvCore.InitDeadlineMs)
            commandOverdue = true;

        var noProgress = shouldAdvance && snapshot.LastProgressAtMs > 0
            && now - snapshot.LastProgressAtMs > MpvCore.NoProgressMs;
        var frameStale = renderer is not null
            && MpvCore.IsFrameStale(now, renderer.LastFrameAtMs, shouldAdvance);
        var renderStuck = renderer is not null
            && MpvCore.IsRenderStuck(now, renderer.RenderCallStartedAtMs);
        var loopGap = renderer is not null && MpvCore.IsEventLoopGap(now, renderer.LastEventTickAtMs);
        var overflow = renderer?.QueueOverflow == true;
        var errorLog = renderer?.ErrorLogClassified == true;

        if (renderer is not null)
        {
            _longestStuckMs = Math.Max(_longestStuckMs, now - renderer.RenderCallStartedAtMs);
            _longestTickGapMs = Math.Max(_longestTickGapMs, now - renderer.LastEventTickAtMs);
        }

        int failed;
        lock (_gate) failed = _failedRecoveries;

        var facts = new MpvCore.WatchdogFacts(current, failed, commandOverdue, noProgress, frameStale,
            renderStuck, loopGap, overflow, errorLog, since > 0 ? now - since : 0);

        var (next, action) = MpvCore.Step(facts);

        if (next != current)
        {
            Diag($"watchdog {current} -> {next} (overdue={commandOverdue} noProgress={noProgress} frameStale={frameStale} renderStuck={renderStuck} loopGap={loopGap} overflow={overflow} errorLog={errorLog})");
            SetState(next);
        }

        switch (action)
        {
            case MpvCore.SupervisorAction.RestartPlayer:
                _ = Task.Run(() => RecoverAsync());
                break;
            case MpvCore.SupervisorAction.EnterAudioOnly:
                _failedRecoveries++;
                Diag("watchdog entered audio-only: the audio of record keeps playing");
                break;
            case MpvCore.SupervisorAction.DisableForSession:
                _failedRecoveries++;
                _playerAvailable = false;
                Diag("watchdog disabled video for the session after two failed recoveries");
                break;
        }

        // Periodic diagnostics: render fps, last render ms, longest stuck call, tick gap.
        if (now - _lastDiagAtMs >= 2_000)
        {
            var frames = renderer?.FrameVersion ?? 0;
            var fps = (frames - _diagFramesAtLast) / Math.Max(1.0, (now - _lastDiagAtMs) / 1000.0);
            _lastDiagAtMs = now;
            _diagFramesAtLast = frames;
            _lastRenderMs = renderer?.RenderCallStartedAtMs > 0 ? now - renderer.RenderCallStartedAtMs : 0;
            Diag($"fps={fps:F1} lastRenderMs={_lastRenderMs} longestStuckMs={_longestStuckMs} longestTickGapMs={_longestTickGapMs} state={next}");
        }
    }

    /// <summary>One recovery: safe teardown of the current player (off the game thread) then ONE
    /// fresh start. A failed recovery is counted and the state falls to AudioOnly (one) or
    /// DisabledForSession (two) via MpvCore.Step's ladder.</summary>
    private void RecoverAsync()
    {
        lock (_gate)
        {
            if (_state == MpvCore.SupervisorState.Recovering)
            {
                // already recovering; another tick arrived — do not double-restart.
                if (_failedRecoveries > 0) return;
            }
        }

        try
        {
            SafeTeardown();
        }
        catch (Exception e)
        {
            Diag($"recovery teardown threw: {e.GetType().Name}: {e.Message}");
        }

        // A fresh start: the next Tick sees Starting and waits for a frame (or the init deadline).
        StartNative();
    }

    /// <summary>Safe teardown: off-thread only. Stop accepting frames, enqueue quit, signal the
    /// render thread, join for at most TeardownJoinMs; if hung, ABANDON as a zombie (never
    /// free); else free the render context and terminate_destroy the mpv handle; join the
    /// event thread. Clears the session fields.</summary>
    private void SafeTeardown()
    {
        MpvRenderer? renderer;
        MpvPlayback? playback;
        IntPtr context;
        lock (_gate)
        {
            renderer = _renderer;
            playback = _playback;
            context = _mpvContext;
            _renderer = null;
            _playback = null;
            _mpvContext = IntPtr.Zero;
        }

        try { playback?.Post(new MpvCommand(MpvCommandKind.Quit)); } catch { }

        var joined = renderer is null || renderer.StopAndJoinThreads(MpvCore.TeardownJoinMs);
        if (!joined)
        {
            Diag("SAFE TEARDOWN: threads did not join; abandoning the player as a zombie (never freed)");
        }
        else
        {
            if (renderer is not null) renderer.FreeNative();
            playback?.RequestStop();
            playback?.Join(MpvCore.TeardownJoinMs);
            if (context != IntPtr.Zero)
            {
                try { MpvNative.mpv_terminate_destroy(context); } catch { }
            }
        }
        playback?.ResetSession();
    }

    private void SetState(MpvCore.SupervisorState next)
    {
        lock (_gate)
        {
            if (_state == next) return;
            _state = next;
            _stateSinceMs = Environment.TickCount64;
        }
    }

    private void SetStateLocked(MpvCore.SupervisorState next)
    {
        if (_state == next) return;
        _state = next;
        _stateSinceMs = Environment.TickCount64;
    }

    // ---- diagnostics -----------------------------------------------------------------------

    private void Diag(string message)
    {
        try { _log?.Info("[twitch-video] " + message); } catch { }
        DirectLog(message);
    }

    /// <summary>Direct-write the diagnostics file (unbuffered FileStream append, game-freeze
    /// proof: the file is closed after each line). Never throws.</summary>
    private void DirectLog(string message)
    {
        var path = _logFilePath;
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            lock (_writeGate)
            {
                using var stream = new FileStream(path!, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 256, FileOptions.None);
                var bytes = Encoding.UTF8.GetBytes($"{DateTime.UtcNow:O} [twitch-video] {message}\n");
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush();
            }
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _watchdogStop = true;
        try { _watchdog?.Join(500); } catch { }
        try { SafeTeardown(); } catch { }
    }
}
