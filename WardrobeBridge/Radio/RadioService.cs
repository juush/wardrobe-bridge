// IAudioProvider is marked [Experimental("Dalamud001")] in Dalamud API 15; it is the only way
// to play audio from a plugin, so the evaluation warning is suppressed for this file.
#pragma warning disable Dalamud001

using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using WardrobeBridge.Security;
using DalamudAudio = Dalamud.Audio;

namespace WardrobeBridge.Radio;

/// <summary>Where the decoded PCM goes. The real implementation wraps Dalamud's
/// <see cref="IAudioProvider.PlayLive"/>; tests (and a future non-Dalamud output) can slot in a
/// fake, which keeps the whole service runnable without the game.</summary>
internal interface IRadioOutput
{
    /// <summary>Starts playing 32-bit float 44.1 kHz stereo PCM streamed from <paramref name="pcm"/>.
    /// The stream is read incrementally — it blocks when the decoder has nothing yet.
    /// Returns the playing handle (dispose stops it).</summary>
    IRadioPlaybackHandle Play(Stream pcm, float volume);
}

/// <summary>A running playback of a PCM stream. Disposing stops it; <see cref="Completed"/> fires
/// when the output ended the flow on its own (stream end, stream read failure or a provider-side
/// failure). Implementations must be safe to call from any thread.</summary>
internal interface IRadioPlaybackHandle : IDisposable
{
    /// <summary>Raised once when playback ends for any reason. May be called from any thread.</summary>
    event Action? Completed;

    /// <summary>Volume scalar 0..1, applied on top of the game's mixer volume.</summary>
    float Volume { get; set; }
}

/// <summary>
/// The TV tablet's Radio app service: streams the desktop app's Pyre Radio station in game.
/// Network and MP3 decode run on a background task; the service only exposes state that the
/// ImGui app reads. Reconnects with exponential backoff when the stream drops; volume and the
/// on/off state persist through <see cref="Configuration"/>.
/// </summary>
internal sealed class RadioService : IDisposable
{
    private readonly Configuration _config;
    private readonly IPluginLog _log;
    private readonly IRadioOutput _output;
    private readonly RadioStateMachine _machine = new();
    private readonly HttpClient _http;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly object _gate = new();

    private CancellationTokenSource? _runCts;
    private Task? _runTask;
    private IRadioPlaybackHandle? _handle;
    private volatile RadioNowPlaying? _nowPlaying;
    private DateTime _lastStatusPoll = DateTime.MinValue;
    private int _statusFetching;

    /// <summary>Static so the frame reader deep inside the decode path can log without a
    /// service reference; assigned once in the Plugin ctor, null in unit tests.</summary>
    internal static IPluginLog? RadioLog { get; set; }

    /// <summary>Fetches Dalamud's audio playback service when this build provides it. The API
    /// is [Experimental("Dalamud001")] and may be absent on an older Dalamud; never throws, so
    /// the plugin still loads and the Radio app just falls back to its silent sink.</summary>
    internal static IAudioProvider? TryGetAudioProvider(IDalamudPluginInterface? pluginInterface, IPluginLog log)
    {
        if (pluginInterface is null) return null;
        try
        {
            return pluginInterface.GetService(typeof(IAudioProvider)) as IAudioProvider;
        }
        catch (Exception e)
        {
            log?.Warning(e, "Atelier: audio provider unavailable — the Radio app will be silent");
            return null;
        }
    }

    public RadioService(Configuration config, IPluginLog log, IAudioProvider? audio)
    {
        _config = config;
        _log = log;
        _output = audio is null ? new NullRadioOutput() : new DalamudRadioOutput(audio);
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("WardrobeAtelier-Radio/1.0");
    }

    internal RadioState State => _machine.State;
    internal RadioNowPlaying? NowPlaying => _nowPlaying;

    internal float Volume
    {
        get => RadioCore.ClampVolume(_config.RadioVolume);
        set
        {
            var v = RadioCore.ClampVolume(value);
            if (Math.Abs(_config.RadioVolume - v) < 0.0001f) return;
            _config.RadioVolume = v;
            _config.Save(Plugin.PluginInterface);
            lock (_gate) _handle?.Volume = v;
        }
    }

    /// <summary>User pressed play: start the stream + decode task. No-op while active.</summary>
    internal void Play()
    {
        // The Settings switch is the only way in: while the Radio feature is off, play is a
        // no-op (the tile and screen are hidden too).
        if (!RadioGate.ShouldBePlaying(_config.RadioEnabled, userWantsPlayback: true)) return;
        lock (_gate)
        {
            if (RadioStateMachine.IsActive(_machine.State)) return;
            _machine.UserPlay();
            var cts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
            _runCts = cts;
            _runTask = Task.Run(() => RunStreamAsync(cts.Token));
        }
    }

    /// <summary>User pressed stop: cancel the run, stop the audio instance, go Idle.</summary>
    internal void Stop()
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
        }
        cts?.Dispose();
    }

    /// <summary>Called once per UI frame (cheap): refreshes the now-playing metadata from
    /// status-json.xsl at most every <see cref="RadioCore.StatusPollInterval"/>.</summary>
    internal void PollStatusIfDue()
    {
        if (!_config.RadioEnabled) return;
        if ((DateTime.UtcNow - _lastStatusPoll) < RadioCore.StatusPollInterval) return;
        if (Interlocked.Exchange(ref _statusFetching, 1) == 1) return;
        _lastStatusPoll = DateTime.UtcNow;
        _ = Task.Run(async () =>
        {
            try
            {
                using var resp = await _http.GetAsync(RadioCore.StatusUrl, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) return;
                var json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                var parsed = RadioCore.ParseStatus(json);
                if (parsed is not null) _nowPlaying = parsed;
            }
            catch (Exception)
            {
                // Status is cosmetic: keep the last known title, quietly retry next interval.
            }
            finally
            {
                Volatile.Write(ref _statusFetching, 0);
            }
        });
    }

    /// <summary>Background run loop: connect, decode, play; on drop, backoff and retry until
    /// cancelled (user stop or plugin teardown).</summary>
    private async Task RunStreamAsync(CancellationToken ct)
    {
        var attempt = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var pcm = await OpenPcmStreamAsync(ct).ConfigureAwait(false);
                IRadioPlaybackHandle handle;
                var ended = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                lock (_gate)
                {
                    if (ct.IsCancellationRequested) { pcm.Dispose(); return; }
                    handle = _output.Play(pcm, Volume);
                    handle.Completed += () => ended.TrySetResult(true);
                    _handle = handle;
                }
                _machine.StreamPlaying();
                attempt = 0;

                // Wait for the playback to end on its own (stream length 0, read failure —
                // PlayLive raises Completed) or the task to be cancelled.
                using (ct.Register(() => ended.TrySetResult(false)))
                {
                    await ended.Task.ConfigureAwait(false);
                }
                if (ct.IsCancellationRequested) break;
                // Playback ended on its own. Surface the diagnostic the live log was missing:
                // the PumpStreamAsync that failed inside Dalamud's PipeFeed ends the instance
                // silently (its exception never reaches this loop), so a stream that produced
                // no audio at all used to reconnect in total silence.
                var decoded = (pcm as Mp3PcmStream)?.FramesDecoded ?? -1;
                if (decoded == 0)
                    _log.Warning($"[radio] playback ended with no decoded audio — reconnecting (attempt {attempt + 1})");
                else
                    _log.Debug($"[radio] playback ended after {decoded} decoded frames — reconnecting");
                // Stream ended while the user still wants audio: reconnect.
                _machine.StreamDropped();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                // First failure of a streak at Warning (visible in the Dalamud log by default),
                // repeats at Debug so an offline network doesn't spam the log on every backoff.
                if (attempt == 0)
                    _log.Warning(e, "[radio] stream attempt failed — retrying with backoff");
                else
                    _log.Debug(e, $"[radio] stream attempt failed again ({attempt})");
                _machine.StreamDropped();
            }

            if (ct.IsCancellationRequested) break;
            attempt++;
            _machine.ReconnectScheduled();
            try { await Task.Delay(RadioCore.BackoffFor(attempt), ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
        lock (_gate)
        {
            _handle?.Dispose();
            _handle = null;
        }
    }

    /// <summary>Opens the stream and an incremental MP3 → 32-bit float PCM (44.1 kHz stereo)
    /// stream over it. The returned stream blocks when no decoded data is available, which is
    /// what Dalamud's PlayLive expects.</summary>
    private async Task<Stream> OpenPcmStreamAsync(CancellationToken ct)
    {
        // Read the body incrementally: a live stream never ends, so buffering would hang. The
        // lease keeps the HttpResponseMessage alive while the PCM stream reads its body —
        // disposing the response here (the old `using var resp`) starts a background drain
        // read on the same socket and every read then throws NotSupportedException.
        var lease = await RadioStreamLease.OpenAsync(_http, RadioCore.StreamUrl, ct).ConfigureAwait(false);
        _log.Info($"[radio] connected: {(int)lease.Response.StatusCode} {lease.Response.Content.Headers.ContentType}");
        return new Mp3PcmStream(lease, line => RadioLog?.Info(line));
    }

    public void Dispose()
    {
        try { Stop(); } catch { }
        try { _disposeCts.Cancel(); } catch (ObjectDisposedException) { }
        try { _disposeCts.Dispose(); } catch { }
        try { _http.Dispose(); } catch { }
    }
}

/// <summary>Fallback sink when Dalamud's audio provider isn't available (older Dalamud): the
/// radio UI still works, but no sound is produced. Everything else (state machine, metadata)
/// behaves identically.</summary>
internal sealed class NullRadioOutput : IRadioOutput
{
    public IRadioPlaybackHandle Play(Stream pcm, float volume) => new NullHandle();

    private sealed class NullHandle : IRadioPlaybackHandle
    {
        public float Volume { get; set; }
        // Never raised: the null sink plays nothing, so playback never ends on its own.
        public event Action? Completed { add { } remove { } }
        public void Dispose() { }
    }
}

/// <summary>Dalamud's audio provider as the playback sink: PlayLive streams raw 32-bit float
/// PCM samples through the game's BGM mixer (so the game's BGM volume/mute governs it, like
/// in-game music).</summary>
internal sealed class DalamudRadioOutput : IRadioOutput
{
    private readonly IAudioProvider _audio;
    public DalamudRadioOutput(IAudioProvider audio) => _audio = audio;

    public IRadioPlaybackHandle Play(Stream pcm, float volume)
    {
        var specs = new DalamudAudio.RawAudioSpecification(RadioCore.SampleRate, RadioCore.Channels, DalamudAudio.SampleFormat.Float32);
        var options = new DalamudAudio.AudioPlayOptions
        {
            // SYSTEM BUS (user directive): playback rides the game's System mixer instead of Bgm.
            // It is no longer governed by the game's Music slider — a user with game music muted
            // (very common) previously heard NOTHING (the Overture app looked broken); system
            // sounds stay audible at every sensible config. The game's own OST keeps playing on
            // the Bgm bus underneath; gating between them is a separate decision.
            Mixer = DalamudAudio.MixerType.System,
            Volume = volume,
            Loop = null,
            FadeIn = TimeSpan.Zero,
        };
        // StreamOwnership.Dispose: the provider disposes the PCM stream when playback ends.
        var instance = _audio.PlayLive(pcm, specs, options, DalamudAudio.StreamOwnership.Dispose);
        return new DalamudHandle(instance);
    }

    private sealed class DalamudHandle : IRadioPlaybackHandle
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
