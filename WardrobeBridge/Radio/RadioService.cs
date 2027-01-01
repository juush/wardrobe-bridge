// IAudioProvider is marked [Experimental("Dalamud001")] in Dalamud API 15; it is the only way
// to play audio from a plugin, so the evaluation warning is suppressed for this file.
#pragma warning disable Dalamud001

using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using NAudio.Wave;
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
                // Stream ended while the user still wants audio: reconnect.
                _machine.StreamDropped();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                _log.Debug(e, "Atelier: radio stream attempt failed");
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

    /// <summary>Opens the stream and an incremental MP3 → PCM(16-bit 44.1kHz stereo) stream over
    /// it. The returned stream blocks when no decoded data is available, which is what
    /// Dalamud's PlayLive expects.</summary>
    private async Task<Stream> OpenPcmStreamAsync(CancellationToken ct)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, RadioCore.StreamUrl);
        // Read the body incrementally: a live stream never ends, so buffering would hang.
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        _log.Info($"[radio] connected: {(int)resp.StatusCode} {resp.Content.Headers.ContentType}");
        var net = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return new Mp3PcmStream(net);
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

/// <summary>Dalamud's audio provider as the playback sink: PlayLive streams raw PCM16 samples
/// through the game's BGM mixer (so the game's BGM volume/mute governs it, like in-game music).</summary>
internal sealed class DalamudRadioOutput : IRadioOutput
{
    private readonly IAudioProvider _audio;
    public DalamudRadioOutput(IAudioProvider audio) => _audio = audio;

    public IRadioPlaybackHandle Play(Stream pcm, float volume)
    {
        var specs = new DalamudAudio.RawAudioSpecification(RadioCore.SampleRate, RadioCore.Channels, DalamudAudio.SampleFormat.Float32);
        var options = new DalamudAudio.AudioPlayOptions
        {
            Mixer = DalamudAudio.MixerType.Bgm,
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

/// <summary>
/// Incremental MP3 → PCM stream: reads the Icecast HTTP body through NLayer's managed MP3 frame
/// decompressor (MPEG-1 Layer III 320 kbps 44.1 kHz stereo → 32-bit float stereo PCM — NLayer's
/// native output format) and hands the audio out as a stream that Dalamud's PlayLive can consume
/// (it reads it asynchronously, slightly ahead of playback).
/// </summary>
internal sealed class Mp3PcmStream : Stream
{
    private readonly Stream _net;
    private readonly MpegFrameReader _reader;
    private readonly byte[] _pcmBuf = new byte[16384];
    // Dalamud's PlayLive issues overlapping async reads; two simultaneous reads on the
    // underlying SslStream throw NotSupportedException. Every read path funnels through
    // this gate so exactly one network read is ever in flight.
    private readonly SemaphoreSlim _readGate = new(1, 1);
    private int _pcmLen;
    private int _pcmPos;
    private bool _disposed;

    public Mp3PcmStream(Stream net)
    {
        _net = net;
        _reader = new MpegFrameReader(net);
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count)
    {
        _readGate.Wait();
        try { return ReadCore(buffer, offset, count); }
        finally { _readGate.Release(); }
    }

    // PlayLive reads asynchronously; without this override the base Stream.ReadAsync fans
    // out through sync wrappers that can interleave with direct sync reads and race the
    // network stream. The gate serializes everything.
    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        await _readGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return ReadCore(buffer, offset, count); }
        finally { _readGate.Release(); }
    }

    private int ReadCore(byte[] buffer, int offset, int count)
    {
        if (_disposed) return 0;
        while (_pcmPos >= _pcmLen)
        {
            // Decode the next MP3 frame into PCM. Returns false at end of stream.
            if (!FillPcm()) return 0;
        }
        var n = Math.Min(count, _pcmLen - _pcmPos);
        Buffer.BlockCopy(_pcmBuf, _pcmPos, buffer, offset, n);
        _pcmPos += n;
        return n;
    }

    private bool FillPcm()
    {
        var frame = _reader.NextFrame();
        if (frame is null) return false;
        _pcmLen = _reader.Decompress(frame, _pcmBuf);
        _pcmPos = 0;
        return _pcmLen > 0;
    }

    protected override void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            _disposed = true;
            try { _net.Dispose(); } catch { }
            try { _reader.Dispose(); } catch { }
        }
        base.Dispose(disposing);
    }
}

/// <summary>
/// Minimal MPEG audio frame reader + NLayer MP3 decompressor for the live stream: scans the HTTP
/// byte stream for frame sync, hands whole frames to NLayer's managed MP3 frame decompressor
/// (via the NAudio support adapter — the same stack Aetherphone ships) and returns PCM16.
/// </summary>
internal sealed class MpegFrameReader : IDisposable
{
    private readonly Stream _stream;
    private readonly NLayer.NAudioSupport.Mp3FrameDecompressor _decompressor;
    private readonly byte[] _frame = new byte[2 * 1024]; // 320 kbps 44.1 kHz frame ≈ 1045 bytes
    private readonly byte[] _window = new byte[4]; // the sliding 4-byte header scan window
    private int _windowLen;
    private bool _disposed;

    public MpegFrameReader(Stream stream)
    {
        _stream = stream;
        // NLayer's decompressor outputs IEEE float PCM at the MP3's native sample rate; build
        // the WaveFormat at 44.1 kHz stereo and let the frame header override details at decode.
        var mp3Format = new Mp3WaveFormat(44100, 2, 1152, 320000);
        _decompressor = new NLayer.NAudioSupport.Mp3FrameDecompressor(mp3Format);
    }

    /// <summary>Reads the next complete MP3 frame, or null at end of stream. Skips leading ID3 /
    /// garbage until a valid MPEG frame header is found, then loads that frame.</summary>
    public Mp3Frame? NextFrame()
    {
        while (!_disposed)
        {
            if (!SyncToHeader()) return null;
            var length = FrameLength(_window);
            if (length < 4 || length > _frame.Length)
            {
                // False sync (a stray 0xFF 0xEx byte pair): drop one byte and keep scanning.
                ShiftWindow();
                continue;
            }

            Buffer.BlockCopy(_window, 0, _frame, 0, 4);
            var got = 4;
            while (got < length)
            {
                var n = _stream.Read(_frame, got, length - got);
                if (n <= 0) return null; // stream ended mid-frame
                got += n;
            }
            // LoadFromStream over the in-memory frame gives us a fully parsed Mp3Frame.
            var parsed = Mp3Frame.LoadFromStream(new MemoryStream(_frame, 0, length, writable: false), readData: true);
            if (parsed is not null)
            {
                if (FramesDecoded == 0)
                    RadioService.RadioLog?.Info($"[radio] first frame synced after {_syncSkipped} skipped bytes, frame len {length}");
                FramesDecoded++;
                LastSyncOk = true;
                return parsed;
            }
            // Parse rejected it — false sync; advance one byte and rescan.
            LastSyncOk = false;
            ShiftWindow();
        }
        return null;
    }

    /// <summary>Advances the stream until the 4-byte window is a valid MPEG audio frame header.
    /// Returns false at end of stream.</summary>
    private bool SyncToHeader()
    {
        while (true)
        {
            FillWindow();
            if (_windowLen == 4 && IsFrameHeader(_window)) return true;
            if (_windowLen < 4) return false; // end of stream
            ShiftWindow();
        }
    }

    /// <summary>Bytes skipped while hunting for a frame header — logged on first sync.</summary>
    private int _syncSkipped;

    internal bool LastSyncOk { get; private set; }
    internal int FramesDecoded { get; private set; }

    /// <summary>Slides the 4-byte window forward one byte (drop byte 0, read one more).</summary>
    private void ShiftWindow()
    {
        _window[0] = _window[1];
        _window[1] = _window[2];
        _window[2] = _window[3];
        _windowLen = 3;
        _syncSkipped++;
    }

    private void FillWindow()
    {
        while (_windowLen < 4)
        {
            var n = _stream.Read(_window, _windowLen, 4 - _windowLen);
            if (n <= 0) return;
            _windowLen += n;
        }
    }

    /// <summary>MPEG audio frame sync: 11 set bits, a channel mode that isn't reserved, and a
    /// bitrate/index pair that isn't "free"/"bad". The strict checks keep false syncs (0xFF in
    /// cover art or random HTTP bytes) from being parsed as frames.</summary>
    private static bool IsFrameHeader(byte[] h)
    {
        if (h[0] != 0xFF || (h[1] & 0xE0) != 0xE0) return false;
        // Version bits 0b01 are reserved; layer bits 0b00 are reserved — MPEG-1 Layer III
        // encodes as 0b01 (FF FB ⇒ 0xFB>>1&3 == 1). The previous check inverted this and
        // rejected every real MP3 frame, which kept the stream in "Tuning in…" forever.
        var version = (h[1] >> 3) & 0x03;
        var layer = (h[1] >> 1) & 0x03;
        if (version == 1 || layer == 0) return false;
        var bitrateIndex = (h[2] >> 4) & 0x0F;
        var sampleRateIndex = (h[2] >> 2) & 0x03;
        if (bitrateIndex == 0 || bitrateIndex == 15) return false; // free/bad
        if (sampleRateIndex == 3) return false; // reserved
        return true;
    }

    /// <summary>Frame length in bytes for MPEG-1 Layer III: 144 * bitrate / sampleRate +
    /// padding. Read from the header's bitrate/sample-rate indices directly (the same
    /// arithmetic NAudio's Mp3Frame does).</summary>
    private static int FrameLength(byte[] h)
    {
        var version = (h[1] >> 3) & 0x03;      // 3 = MPEG-1, 2 = MPEG-2, 0 = MPEG-2.5
        var layer = (h[1] >> 1) & 0x03;        // 1 = Layer III
        if (layer != 1 || version != 3) return 0; // the station is MPEG-1 Layer III only

        // MPEG-1 Layer III bitrate table (kbps): index 0 = free, 15 = bad.
        ReadOnlySpan<int> bitrates = stackalloc[] { 0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 0 };
        ReadOnlySpan<int> sampleRates = stackalloc[] { 44100, 48000, 32000 };
        var bitrateIndex = (h[2] >> 4) & 0x0F;
        var sampleRateIndex = (h[2] >> 2) & 0x03;
        if (bitrateIndex is 0 or 15 || sampleRateIndex == 3) return 0;
        var bitrate = bitrates[bitrateIndex] * 1000;
        var sampleRate = sampleRates[sampleRateIndex];
        var padding = (h[2] >> 1) & 0x01;
        return 144 * bitrate / sampleRate + padding;
    }

    public int Decompress(Mp3Frame frame, byte[] pcm)
        => _decompressor.DecompressFrame(frame, pcm, 0);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _decompressor.Dispose(); } catch { }
    }
}
