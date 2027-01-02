// IAudioProvider is marked [Experimental("Dalamud001")] in Dalamud API 15; it is the only way
// to play audio from a plugin, so the evaluation warning is suppressed for this file.
#pragma warning disable Dalamud001

using Dalamud.Plugin.Services;
using DalamudAudio = Dalamud.Audio;
using WardrobeBridge.Ui;

namespace WardrobeBridge.Security;

/// <summary>
/// The TV tablet's Overture Twitch audio playback: resolves a pasted link (through the shared
/// <see cref="TwitchResolver"/>), opens the PCM stream (clip MP4 / VOD fMP4 / live TS → ADTS /
/// bare MP3) and hands it to Dalamud's <c>PlayLive</c> as 32-bit float 48 kHz stereo PCM on the
/// SYSTEM mixer (same bus decision as the radio: the game's Music slider must not silence it).
///
/// The service is the <see cref="TwitchTestRow.ITwitchPlaybackHost"/> implementation the
/// row plugs into: <see cref="Play"/> and <see cref="Stop"/> are called on the draw thread, the
/// network/decode work runs on a background task, and the playback handle is owned under the
/// same stop discipline the radio uses (cancel the run token, wait briefly, dispose the handle
/// under the gate).
///
/// State machine and backoff are the radio's (<see cref="RadioStateMachine"/>, <see cref="RadioState"/>,
/// <see cref="RadioCore.BackoffFor"/>), so the two Overture sources share one set of
/// transitions; no new state model. Volume is <see cref="TwitchCore.DefaultVolume"/> clamped
/// through <see cref="TwitchCore.ClampVolume"/> (the persisted Twitch volume slider is a later
/// slice — the config property does not exist yet).
/// </summary>
internal sealed class TwitchAudioService : TwitchTestRow.ITwitchPlaybackHost, IDisposable
{
    private readonly IPluginLog _log;
    private readonly ITwitchAudioDecoder _decoder;
    private readonly TwitchTempFiles _temp;
    private readonly ITwitchAudioOutput _output;
    private readonly RadioStateMachine _machine = new();
    private readonly HttpClient _http;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly object _gate = new();

    private CancellationTokenSource? _runCts;
    private Task? _runTask;
    private ITwitchPlaybackHandle? _handle;
    private volatile string? _currentUrl;
    private volatile TwitchError _lastError;
    private bool _disposed;

    /// <summary>The service the row's host hook is pointing at (set by the tablet wiring; the
    /// row only reads the interface). Null until the Overture app is first drawn.</summary>
    internal static TwitchAudioService? Current { get; private set; }

    /// <summary>Constructor for the plugin wiring: uses Dalamud's audio provider (null when the
    /// build hides the API — then playback is a silent no-op but the row still resolves) and the
    /// Media Foundation decoder.</summary>
    public TwitchAudioService(string configDir, IPluginLog log, IAudioProvider? audio)
        : this(configDir, log, audio, new MediaFoundationAacDecoder())
    {
    }

    /// <summary>Testable seam: every host fact injected (no tests link this file today — the
    /// pure decision tables are pinned in TwitchPlaybackPlan/TwitchStreamRules instead).</summary>
    public TwitchAudioService(string configDir, IPluginLog log, IAudioProvider? audio, ITwitchAudioDecoder decoder)
    {
        _log = log;
        _decoder = decoder;
        _temp = new TwitchTempFiles(configDir);
        _output = audio is null ? new NullTwitchOutput() : new DalamudTwitchOutput(audio);
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("WardrobeAtelier-Twitch/1.0");
    }

    /// <summary>Current playback state (same machine the radio uses).</summary>
    internal RadioState State => _machine.State;

    /// <summary>The failure that stopped the last playback attempt (None when it ended cleanly).</summary>
    internal TwitchError LastError => _lastError;

    /// <summary>The last resolve outcome's error copy, or empty when the last resolve was fine.</summary>
    internal string LastErrorCopy => _lastError == TwitchError.None ? string.Empty : TwitchPlaybackPlan.ErrorCopy(_lastError);

    /// <summary>Playback volume 0..1 (clamped on read; applied when a stream starts through
    /// PlayLive and live for the running handle via the screen's slider).</summary>
    internal float Volume
    {
        get => TwitchCore.ClampVolume(_volume);
        set => _volume = value;
    }
    private volatile float _volume = TwitchCore.DefaultVolume;

    // ---- ITwitchPlaybackHost ----------------------------------------------------------------

    public bool IsAvailable => !_disposed && _output.CanPlay;

    public string? CurrentUrl => _currentUrl;

    /// <summary>Start playing a resolved Twitch link. Called on the draw thread; the resolve
    /// (fresh, because the row's resolved facts are from the row's own resolve which may predate
    /// playback) + stream open + PlayLive wiring run on a background task. Never throws.</summary>
    public void Play(TwitchTarget target, TwitchResolved resolved)
    {
        if (_disposed) return;
        var plan = MusicPlans.FromTwitch(target, resolved);
        if (plan is null)
        {
            // Unusable resolved record: nothing to play. Keep the row's error surface honest.
            _lastError = TwitchError.ExtractorBroken;
            return;
        }
        PlayPlan(plan, target.NormalizedUrl, target.Kind == TwitchTarget.LinkKind.Live);
    }

    /// <summary>Play one source-neutral plan — the same MF decode + SYSTEM-mixer PlayLive path
    /// the Twitch links use. <paramref name="playbackKey"/> is the string the row's Play/Stop
    /// button compares against (<see cref="CurrentUrl"/>); <paramref name="live"/> means the
    /// stream reconnects on drop instead of ending (true only for a live channel today).</summary>
    public void PlayPlan(MusicPlaybackPlan plan, string playbackKey, bool live)
    {
        if (_disposed) return;
        try
        {
            lock (_gate)
            {
                if (RadioStateMachine.IsActive(_machine.State)) return; // already playing something: stop first (Stop is the toggle)
                _machine.UserPlay();
                _lastError = TwitchError.None;
                _currentUrl = playbackKey;
                var cts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
                _runCts = cts;
                _runTask = Task.Run(() => RunPlanAsync(plan, live, cts.Token));
            }
        }
        catch (Exception e)
        {
            _log.Warning(e, "[twitch] play could not start");
        }
    }

    /// <summary>Stop whatever is playing and go Idle. Same discipline as the radio: cancel,
    /// wait briefly, dispose the handle under the gate.</summary>
    public void Stop()
    {
        CancellationTokenSource? cts;
        Task? task;
        lock (_gate)
        {
            cts = _runCts;
            _runCts = null;
            task = _runTask;
            _runTask = null;
            _machine.UserStop();
        }
        try { cts?.Cancel(); } catch (ObjectDisposedException) { }
        try { task?.Wait(TimeSpan.FromSeconds(2)); } catch (AggregateException) { }
        lock (_gate)
        {
            _handle?.Dispose();
            _handle = null;
            _currentUrl = null;
        }
        try { cts?.Dispose(); } catch { }
    }

    /// <summary>Playback ended on its own and the link was NOT live: go Idle (the stream is
    /// finite — a VOD past its end or a clip). Live links stay active and reconnect with
    /// backoff (the same loop the radio uses).</summary>
    private async Task RunPlanAsync(MusicPlaybackPlan plan, bool live, CancellationToken ct)
    {
        var attempt = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var pcm = new TwitchPcmStream(_http, plan, _decoder, _temp,
                        line => _log.Info("[twitch] " + line), ct);
                    var ended = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    ITwitchPlaybackHandle handle;
                    lock (_gate)
                    {
                        if (ct.IsCancellationRequested) { pcm.Dispose(); return; }
                        handle = _output.Play(pcm, Volume);
                        handle.Completed += () => ended.TrySetResult(true);
                        _handle = handle;
                    }
                    _machine.StreamPlaying();
                    attempt = 0;

                    using (ct.Register(() => ended.TrySetResult(false)))
                    {
                        await ended.Task.ConfigureAwait(false);
                    }
                    if (ct.IsCancellationRequested) break;

                    var failure = pcm.FailureError;
                    if (failure != TwitchError.None)
                    {
                        _lastError = failure;
                        _log.Info($"[twitch] playback ended with {failure}: {TwitchPlaybackPlan.ErrorCopy(failure)}");
                        if (!live)
                        {
                            // Finite stream failed for a decode reason: do not loop forever.
                            if (failure is TwitchError.DecodeUnavailable or TwitchError.DecodeUnsupported or TwitchError.Offline)
                                break;
                        }
                        _machine.StreamDropped();
                    }
                    else if (!live)
                    {
                        // A VOD or clip that ended cleanly is done: stop, do not reconnect.
                        break;
                    }
                    else
                    {
                        // Live link whose audio stream dropped: reconnect with backoff.
                        _machine.StreamDropped();
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (TwitchStreamException e)
                {
                    _lastError = e.Error;
                    if (attempt == 0) _log.Warning(e, $"[twitch] stream attempt failed — retrying with backoff ({e.Error})");
                    else _log.Debug(e, $"[twitch] stream attempt failed again ({attempt})");
                    if (!live && e.Error is TwitchError.DecodeUnavailable or TwitchError.DecodeUnsupported or TwitchError.Offline)
                        break;
                    _machine.StreamDropped();
                }
                catch (Exception e)
                {
                    _lastError = TwitchError.DecodeUnavailable;
                    if (attempt == 0) _log.Warning(e, "[twitch] stream attempt failed — retrying with backoff");
                    else _log.Debug(e, $"[twitch] stream attempt failed again ({attempt})");
                    if (!live) break;
                    _machine.StreamDropped();
                }

                if (ct.IsCancellationRequested) break;
                attempt++;
                _machine.ReconnectScheduled();
                try { await Task.Delay(RadioCore.BackoffFor(attempt), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
        finally
        {
            lock (_gate)
            {
                _handle?.Dispose();
                _handle = null;
                // A finite link (VOD/clip) that ended on its own is done: Idle and no current
                // URL, so the row's button flips back to Play. A live link that ended because
                // the service is stopping/disposed is also Idle.
                _currentUrl = null;
                _machine.UserStop();
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        try { Stop(); } catch { }
        _disposed = true;
        try { _disposeCts.Cancel(); } catch (ObjectDisposedException) { }
        try { _disposeCts.Dispose(); } catch { }
        try { _http.Dispose(); } catch { }
        if (ReferenceEquals(Current, this)) Current = null;
    }

    /// <summary>Register this service as the row's playback host (the tablet wiring calls this
    /// once on the first Overture draw).</summary>
    internal void RegisterAsPlaybackHost()
    {
        Current = this;
        TwitchTestRow.PlaybackHost = this;
    }
}

/// <summary>Where the decoded PCM goes. The real implementation wraps Dalamud's
/// <see cref="IAudioProvider.PlayLive"/> at 48 kHz stereo float32 on the SYSTEM mixer; the null
/// sink keeps the service runnable without the game audio API.</summary>
internal interface ITwitchAudioOutput
{
    /// <summary>True when this sink can play (a real audio provider behind it).</summary>
    bool CanPlay { get; }

    /// <summary>Starts playing 32-bit float 48 kHz stereo PCM streamed from <paramref name="pcm"/>.</summary>
    ITwitchPlaybackHandle Play(Stream pcm, float volume);
}

/// <summary>A running Twitch playback. Disposing stops it; <see cref="Completed"/> fires when
/// the output ended the flow on its own (stream end, read failure or provider-side failure).</summary>
internal interface ITwitchPlaybackHandle : IDisposable
{
    event Action? Completed;

    /// <summary>Volume scalar 0..1, applied on top of the game's mixer volume.</summary>
    float Volume { get; set; }
}

/// <summary>Fallback sink when Dalamud's audio provider isn't available (an older Dalamud): the
/// row still resolves/plays "silently" in the service's state terms, no sound. CanPlay=false so
/// the row's Play button shows the not-wired tooltip.</summary>
internal sealed class NullTwitchOutput : ITwitchAudioOutput
{
    public bool CanPlay => false;
    public ITwitchPlaybackHandle Play(Stream pcm, float volume) => new NullHandle();

    private sealed class NullHandle : ITwitchPlaybackHandle
    {
        public float Volume { get; set; }
        public event Action? Completed { add { } remove { } }
        public void Dispose() { }
    }
}

/// <summary>Dalamud's audio provider as the Twitch sink: PlayLive streams raw 32-bit float PCM
/// at 48 kHz stereo through the game's SYSTEM mixer (same bus as the radio — the game's Music
/// slider does not govern it; the BGM keeps playing underneath).</summary>
internal sealed class DalamudTwitchOutput : ITwitchAudioOutput
{
    private readonly IAudioProvider _audio;
    public DalamudTwitchOutput(IAudioProvider audio) => _audio = audio;

    public bool CanPlay => true;

    public ITwitchPlaybackHandle Play(Stream pcm, float volume)
    {
        var specs = new DalamudAudio.RawAudioSpecification(TwitchCore.SampleRate, TwitchCore.Channels, DalamudAudio.SampleFormat.Float32);
        var options = new DalamudAudio.AudioPlayOptions
        {
            Mixer = DalamudAudio.MixerType.System,
            Volume = TwitchCore.ClampVolume(volume),
            Loop = null,
            FadeIn = TimeSpan.Zero,
        };
        // StreamOwnership.Dispose: the provider disposes the PCM stream when playback ends.
        var instance = _audio.PlayLive(pcm, specs, options, DalamudAudio.StreamOwnership.Dispose);
        return new DalamudHandle(instance);
    }

    private sealed class DalamudHandle : ITwitchPlaybackHandle
    {
        private readonly DalamudAudio.IAudioInstance _instance;
        public DalamudHandle(DalamudAudio.IAudioInstance instance)
        {
            _instance = instance;
            _instance.Completed += OnCompleted;
        }

        public event Action? Completed;
        private void OnCompleted(DalamudAudio.IAudioInstance instance) => Completed?.Invoke();

        public float Volume
        {
            get => _instance.Volume;
            set => _instance.Volume = Math.Clamp(value, 0f, 1f);
        }

        public void Dispose()
        {
            try { _instance.Completed -= OnCompleted; } catch { }
            try { _instance.Stop(TimeSpan.Zero); } catch { }
        }
    }
}
