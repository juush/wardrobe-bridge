using System.Net;
using System.Text;
using NAudio.Wave;
using WardrobeBridge.Radio;

namespace WardrobeBridge.Security;

/// <summary>Thrown by the decode pipeline when a stream cannot be played; <see cref="Error"/> is
/// the taxonomy value the UI and logs use.</summary>
internal sealed class TwitchStreamException : Exception
{
    public TwitchStreamException(TwitchError error, string message, Exception? inner = null)
        : base(message, inner)
    {
        Error = error;
    }

    public TwitchError Error { get; }
}

/// <summary>Decodes one container file into 32-bit float PCM at 48 kHz stereo (what Dalamud's
/// PlayLive sink wants). Implementations may throw <see cref="TwitchStreamException"/> with
/// <see cref="TwitchError.DecodeUnavailable"/> when the host has no decoder.</summary>
internal interface ITwitchAudioDecoder
{
    /// <summary>True when the decoder can run on this host at all (cached probe).</summary>
    bool Available { get; }

    /// <summary>Decode the file at <paramref name="path"/> to a PCM stream. The reader is
    /// positioned at the start; the returned stream must be disposed with the caller.</summary>
    Stream Open(string path);
}

/// <summary>
/// Media Foundation as the AAC decoder: a <see cref="MediaFoundationReader"/> over a temp file
/// (a clip MP4, a VOD fMP4 concat, or a live segment's ADTS AAC), reading float32 PCM. Media
/// Foundation needs an actual file path (SourceReader over a URL cannot be told to give float
/// PCM reliably), so the pipeline always materialises the container into a temp file first.
///
/// A host without a working Media Foundation (stock Wine: MFStartup fails 0xC00D36E3) reports
/// <see cref="Available"/> false and the pipeline maps that to
/// <see cref="TwitchError.DecodeUnavailable"/> — the row's error copy then tells the user the
/// decoder is missing instead of failing silently.
/// </summary>
internal sealed class MediaFoundationAacDecoder : ITwitchAudioDecoder
{
    private static readonly object StartupGate = new();
    private static int _startup; // 0 = untried, 1 = ok, -1 = failed

    public bool Available => EnsureStarted();

    /// <summary>Try MediaFoundationApi.Startup() once; a failure is remembered so every later
    /// attempt reports DecodeUnavailable without paying the failed probe again.</summary>
    internal static bool EnsureStarted()
    {
        var state = Volatile.Read(ref _startup);
        if (state != 0) return state > 0;

        lock (StartupGate)
        {
            if (_startup != 0) return _startup > 0;
            try
            {
                NAudio.MediaFoundation.MediaFoundationApi.Startup();
                Volatile.Write(ref _startup, 1);
                return true;
            }
            catch (Exception)
            {
                Volatile.Write(ref _startup, -1);
                return false;
            }
        }
    }

    public Stream Open(string path)
    {
        if (!EnsureStarted())
            throw new TwitchStreamException(TwitchError.DecodeUnavailable, "Media Foundation is not available on this host");
        try
        {
            var settings = new MediaFoundationReader.MediaFoundationReaderSettings
            {
                // float32 stereo: the sink's RawAudioSpecification is 48 kHz / 2 channels / Float32.
                RequestFloatOutput = true,
                SingleReaderObject = false,
                RepositionInRead = false,
            };
            return new MediaFoundationReader(path, settings);
        }
        catch (Exception e)
        {
            // Map by HRESULT where one is carried; the COMException text includes it.
            var error = e is System.Runtime.InteropServices.COMException com
                ? TwitchStreamRules.ClassifyDecodeFailure(com.HResult)
                : TwitchError.DecodeUnavailable;
            throw new TwitchStreamException(error, "twitch decode failed: " + e.Message, e);
        }
    }
}

/// <summary>
/// The decoded-PCM <see cref="Stream"/> handed to PlayLive: a bounded ring buffer the decoder
/// writes into and the sink reads from. Reads block until at least one frame is available (or
/// the stream ended / was disposed). The buffer cap is <see cref="TwitchBuffer.MaxBufferedBytes"/>:
/// the decoder side waits for the sink once full, so a stalled/stopped player can never let the
/// decoder run away.
/// </summary>
internal sealed class TwitchPcmBuffer : Stream
{
    private const int InitialCapacity = 256 * 1024;
    private readonly object _gate = new();
    private readonly byte[] _ring;
    private readonly int _cap;
    private int _readPos;
    private int _writePos;
    private int _count;
    private bool _ended;
    private bool _disposed;

    public TwitchPcmBuffer(int capacity = InitialCapacity)
    {
        _cap = Math.Max(TwitchBuffer.BytesPerFrame, capacity);
        _ring = new byte[_cap];
    }

    /// <summary>Bytes currently buffered (for diagnostics/logs).</summary>
    public int Buffered
    {
        get { lock (_gate) return _count; }
    }

    /// <summary>True once the producer signalled the end of the stream.</summary>
    public bool Ended
    {
        get { lock (_gate) return _ended; }
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <summary>The producer writes PCM (float32 stereo 48 kHz). Blocks when the ring is full;
    /// returns false when the stream was disposed (the producer must stop).</summary>
    public bool WritePcm(ReadOnlySpan<byte> pcm, CancellationToken ct)
    {
        lock (_gate)
        {
            while (!_disposed && TwitchBuffer.FreeSpace(_count, _cap) == 0)
            {
                Monitor.Wait(_gate, 50);
                if (ct.IsCancellationRequested) return false;
            }
            if (_disposed) return false;

            var remaining = Math.Min(pcm.Length, TwitchBuffer.FreeSpace(_count, _cap));
            var offset = 0;
            while (offset < remaining)
            {
                var chunk = Math.Min(remaining - offset, _cap - _writePos);
                pcm.Slice(offset, chunk).CopyTo(_ring.AsSpan(_writePos, chunk));
                _writePos = (_writePos + chunk) % _cap;
                _count += chunk;
                offset += chunk;
            }
            Monitor.PulseAll(_gate);
            return true;
        }
    }

    /// <summary>The producer finished: subsequent reads drain the buffer then return 0.</summary>
    public void MarkEnded()
    {
        lock (_gate)
        {
            _ended = true;
            Monitor.PulseAll(_gate);
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (count <= 0) return 0;
        lock (_gate)
        {
            while (_count < TwitchBuffer.BytesPerFrame && !_ended && !_disposed)
            {
                Monitor.Wait(_gate, 50);
            }
            if (_count <= 0) return 0;

            // Hand whole frames to the sink; a partial frame at the end of a chunk is kept.
            var take = Math.Min(count, _count);
            take -= take % TwitchBuffer.BytesPerFrame;
            if (take <= 0) take = 0;
            var n = 0;
            while (n < take)
            {
                var chunk = Math.Min(take - n, _cap - _readPos);
                Buffer.BlockCopy(_ring, _readPos, buffer, offset + n, chunk);
                _readPos = (_readPos + chunk) % _cap;
                _count -= chunk;
                n += chunk;
            }
            Monitor.PulseAll(_gate);
            return n;
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => Task.FromResult(Read(buffer, offset, count));

    public override void Write(byte[] buffer, int offset, int count)
        => WritePcm(buffer.AsSpan(offset, count), CancellationToken.None);

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _ended = true;
            Monitor.PulseAll(_gate);
        }
        base.Dispose(disposing);
    }
}

/// <summary>
/// The Twitch audio decode pipeline: turns a resolved Twitch link into a float32 stereo 48 kHz
/// PCM stream. Three transports (see <see cref="TwitchStreamRules.TransportFor"/>):
///
/// <list type="bullet">
/// <item><c>Direct</c> (clip MP4): download to a temp file, decode with the decoder.</item>
/// <item><c>HlsVod</c> (VOD fMP4): fetch the media playlist, concatenate the EXT-X-MAP init
/// segment + every segment (a byte stream of fMP4 fragments; the init box is the file header)
/// into ONE temp file, then decode the whole file. The VOD's audio_only is ~a couple of
/// megabytes per minute; the concat is bounded by the segment list the playlist declares (cap
/// enforced per download read).</item>
/// <item><c>HlsLive</c> (live TS): reload the playlist at half the target duration, download
/// each new segment, demux its MPEG-TS to ADTS AAC with <see cref="TwitchTs.Demuxer"/>, write
/// one temp .aac per segment, decode it, and emit the frames. The first live load joins the
/// last few segments (near the live edge), not the whole window.</item>
/// </list>
///
/// Everything goes through <see cref="TwitchTempFiles"/> (under the config dir's
/// <c>mediadeps/twitch-tmp/</c>) and every temp file is deleted when the stream ends or is
/// disposed — a live session creates one per segment and disposes it immediately after decode.
///
/// The stream is single-use: read it to the end (or dispose it) exactly once.
/// </summary>
internal sealed class TwitchPcmStream : Stream
{
    private const int MaxPlaylistBytes = 2 * 1024 * 1024;
    private const int LiveStartSegments = 3;
    private const int MaxConsecutiveFailures = 4;
    private const long SegmentCapBytes = 64L * 1024 * 1024;
    private const long VodCapBytes = 512L * 1024 * 1024;
    private const int MaxStalledReloads = 8;

    private readonly HttpClient _http;
    private readonly MusicPlaybackPlan _plan;
    private readonly string _url;
    private readonly ITwitchAudioDecoder _decoder;
    private readonly TwitchTempFiles _temp;
    private readonly Action<string>? _log;
    private readonly CancellationToken _ct;
    private readonly TwitchStreamRules.Transport _transport;
    private readonly TwitchPcmBuffer _buffer = new();
    private readonly Task _pump;
    private readonly List<string> _ownedTemp = new();

    private bool _disposed;

    /// <summary>Run the pipeline over a source-neutral <see cref="MusicPlaybackPlan"/>: the
    /// transport is <see cref="TwitchStreamRules.TransportForPlan"/> and the media URL is the
    /// plan's URL (a YouTube m4a, a Twitch clip/VOD/HLS, or a local file path — the plan shape
    /// is all the pipeline needs).</summary>
    public TwitchPcmStream(
        HttpClient http,
        MusicPlaybackPlan plan,
        ITwitchAudioDecoder decoder,
        TwitchTempFiles temp,
        Action<string>? log,
        CancellationToken ct)
    {
        _http = http;
        _plan = plan;
        _url = plan.Url ?? string.Empty;
        _decoder = decoder;
        _temp = temp;
        _log = log;
        _ct = ct;
        _transport = TwitchStreamRules.TransportForPlan(plan);
        _pump = Task.Run(() => PumpAsync(ct), CancellationToken.None);
    }

    /// <summary>The Twitch entry point (unchanged behaviour): the same plan is built from the
    /// target + resolved facts via <see cref="MusicPlans.FromTwitch"/> and the plan ctor runs.
    /// Null plan (an unusable resolved record) becomes an empty direct plan.</summary>
    public TwitchPcmStream(
        HttpClient http,
        TwitchTarget target,
        TwitchResolved resolved,
        ITwitchAudioDecoder decoder,
        TwitchTempFiles temp,
        Action<string>? log,
        CancellationToken ct)
        : this(http,
            MusicPlans.FromTwitch(target, resolved)
                ?? new MusicPlaybackPlan(resolved.Url ?? string.Empty, MusicContainer.DirectMp4,
                    target.Kind == TwitchTarget.LinkKind.Live ? MusicOrigin.Live : MusicOrigin.Twitch),
            decoder, temp, log, ct)
    {
    }

    /// <summary>The transport the pipeline chose (for the service's log line).</summary>
    internal TwitchStreamRules.Transport Transport => _transport;

    /// <summary>The failure that ended the pipeline, if any (the pump stores it here so the
    /// service can classify why playback stopped instead of reading a silent 0).</summary>
    internal TwitchError FailureError { get; private set; } = TwitchError.None;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => _buffer.Read(buffer, offset, count);

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => _buffer.ReadAsync(buffer, offset, count, cancellationToken);

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (_disposed) return;
        _disposed = true;
        try { _pump.Wait(TimeSpan.FromSeconds(2)); } catch { }
        try { _buffer.Dispose(); } catch { }
        DeleteOwnedTemp();
        base.Dispose(disposing);
    }

    private async Task PumpAsync(CancellationToken ct)
    {
        try
        {
            switch (_transport)
            {
                case TwitchStreamRules.Transport.Mp3Stream:
                    await PumpMp3Async(ct).ConfigureAwait(false);
                    break;
                case TwitchStreamRules.Transport.HlsVod:
                    await PumpHlsVodAsync(ct).ConfigureAwait(false);
                    break;
                case TwitchStreamRules.Transport.HlsLive:
                    await PumpHlsLiveAsync(ct).ConfigureAwait(false);
                    break;
                case TwitchStreamRules.Transport.DirectTs:
                    await PumpDirectTsAsync(ct).ConfigureAwait(false);
                    break;
                default:
                    await PumpDirectAsync(ct).ConfigureAwait(false);
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            // The service cancelled (stop / dispose): not a failure.
        }
        catch (TwitchStreamException e)
        {
            FailureError = e.Error;
            _log?.Invoke($"[twitch] stream failed ({e.Error}): {e.Message}");
        }
        catch (Exception e)
        {
            FailureError = ClassifyUnexpected(e);
            _log?.Invoke($"[twitch] stream failed: {e.GetType().Name}: {e.Message}");
        }
        finally
        {
            _buffer.MarkEnded();
        }
    }

    // ---- transports ------------------------------------------------------------------------

    private async Task PumpDirectAsync(CancellationToken ct)
    {
        // A direct file: a Twitch clip (mp4), a YouTube itag 140 (m4a), or a local file. Download
        // it whole (bounded), decode. The extension follows the plan's container so the temp
        // file carries the right suffix for the Media Foundation reader.
        var (prefix, ext) = _plan.Container == MusicContainer.DirectM4a ? ("audio", ".m4a") : ("clip", ".mp4");
        var path = await DownloadToTempAsync(new Uri(_url), prefix, ext, SegmentCapBytes, ct).ConfigureAwait(false);
        await DecodeFileToPcmAsync(path, ct).ConfigureAwait(false);
    }

    /// <summary>A direct MPEG-TS file (a local .ts): demux the whole file to ADTS AAC and decode
    /// it from a temp .aac. Bounded by the same segment cap as a direct clip.</summary>
    private async Task PumpDirectTsAsync(CancellationToken ct)
    {
        var rawPath = await DownloadToTempAsync(new Uri(_url), "ts", ".ts", SegmentCapBytes, ct).ConfigureAwait(false);
        var data = await File.ReadAllBytesAsync(rawPath, ct).ConfigureAwait(false);
        DeleteFile(rawPath);
        var demuxer = new TwitchTs.Demuxer();
        demuxer.Demux(data.AsSpan());
        if (demuxer.HasUnsupportedAudio)
            throw new TwitchStreamException(TwitchError.DecodeUnsupported, "ts file uses an unsupported audio codec");
        var audio = demuxer.Output;
        if (audio.Length == 0)
            throw new TwitchStreamException(TwitchError.DecodeUnsupported, "ts file has no audio");
        var aacPath = _temp.NewPath("ts", ".aac");
        Track(aacPath);
        try
        {
            await File.WriteAllBytesAsync(aacPath, audio, ct).ConfigureAwait(false);
            await DecodeFileToPcmAsync(aacPath, ct, ownFile: false).ConfigureAwait(false);
        }
        finally
        {
            DeleteFile(aacPath);
        }
    }

    private async Task PumpMp3Async(CancellationToken ct)
    {
        // A bare MP3 stream: the radio's NLayer reader decodes it incrementally into float PCM.
        // The radio's reader is fixed at 44.1 kHz; Twitch's format here is whatever the server
        // serves — in practice no Twitch audio_only resolves to mp3, this path is defensive.
        var lease = await RadioStreamLease.OpenAsync(_http, _url, ct).ConfigureAwait(false);
        try
        {
            using var pcm = new Mp3PcmStream(lease, _log);
            var buf = new byte[16384];
            while (!ct.IsCancellationRequested)
            {
                var n = await pcm.ReadAsync(buf, 0, buf.Length, ct).ConfigureAwait(false);
                if (n <= 0) break;
                if (!_buffer.WritePcm(buf.AsSpan(0, n), ct)) break;
            }
        }
        finally
        {
            lease.Dispose();
        }
    }

    private async Task PumpHlsVodAsync(CancellationToken ct)
    {
        var playlistUri = new Uri(_url);
        var (mediaUri, media) = await LoadMediaPlaylistAsync(playlistUri, ct).ConfigureAwait(false);
        if (media.Segments.Count == 0)
            throw new TwitchStreamException(TwitchError.DecodeUnsupported, "VOD playlist has no segments");
        if (media.Encrypted)
            throw new TwitchStreamException(TwitchError.DecodeUnsupported, "VOD playlist is encrypted");

        // fMP4: the EXT-X-MAP init segment is the container header; every segment's bytes follow
        // it in order. One temp .mp4 for the whole VOD (bounded by VodCapBytes) is what the
        // Media Foundation source reader can open and seek in.
        var path = _temp.NewPath("vod", ".mp4");
        Track(path);
        long total = 0;
        try
        {
            await using (var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 64 * 1024, useAsync: true))
            {
                var initUri = media.Segments[0].InitUri;
                if (initUri is not null)
                    total += await CopyUrlToAsync(initUri, file, VodCapBytes - total, ct).ConfigureAwait(false);
                foreach (var segment in media.Segments)
                {
                    if (ct.IsCancellationRequested) return;
                    total += await CopyUrlToAsync(segment.Uri, file, VodCapBytes - total, ct).ConfigureAwait(false);
                }
            }
        }
        catch (TwitchStreamException)
        {
            DeleteFile(path);
            throw;
        }
        _log?.Invoke($"[twitch] vod playlist: {media.Segments.Count} segments, {total} bytes -> decode");
        await DecodeFileToPcmAsync(path, ct).ConfigureAwait(false);
    }

    private async Task PumpHlsLiveAsync(CancellationToken ct)
    {
        var mediaUri = new Uri(_url);
        TwitchHlsMediaPlaylist? media = null;
        long lastQueued = -1;
        var stalledReloads = 0;
        var failures = 0;
        var started = false;
        var demuxer = new TwitchTs.Demuxer();

        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (media is null || !started)
                {
                    (mediaUri, media) = await LoadMediaPlaylistAsync(mediaUri, ct).ConfigureAwait(false);
                }
                else
                {
                    // Reload at half the target duration (the HLS client cadence).
                    var spacing = TimeSpan.FromSeconds(Math.Max(0.5, media.TargetDuration / 2.0));
                    await Task.Delay(spacing, ct).ConfigureAwait(false);
                    var text = await GetStringAsync(mediaUri, ct).ConfigureAwait(false);
                    media = TwitchHls.ParseMedia(text, mediaUri);
                }
                failures = 0;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                failures++;
                _log?.Invoke($"[twitch] live playlist reload failed ({failures}/{MaxConsecutiveFailures}): {e.Message}");
                if (failures >= MaxConsecutiveFailures)
                    throw new TwitchStreamException(TwitchError.Offline, "live playlist unreachable", e);
                await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
                continue;
            }

            if (media.Encrypted)
                throw new TwitchStreamException(TwitchError.DecodeUnsupported, "live playlist is encrypted");

            var segments = TwitchHls.NextSegments(media, lastQueued, LiveStartSegments);
            if (segments.Count == 0)
            {
                stalledReloads++;
                if (stalledReloads >= MaxStalledReloads)
                {
                    // The playlist stopped growing: the channel ended or the window is stale.
                    if (media.EndList) break;
                    throw new TwitchStreamException(TwitchError.Offline, "live playlist stalled");
                }
                continue;
            }
            stalledReloads = 0;
            started = true;

            foreach (var segment in segments)
            {
                if (ct.IsCancellationRequested) return;
                var ok = await ProcessLiveSegmentAsync(demuxer, segment, ct).ConfigureAwait(false);
                if (!ok) break;
                lastQueued = Math.Max(lastQueued, segment.Sequence);
            }
        }
    }

    /// <summary>One live segment: download the .ts (or fMP4 fragment with its EXT-X-MAP init),
    /// route by container — TS → demux to ADTS AAC → temp .aac; fMP4 → init + fragment → temp
    /// .mp4 — then decode it and feed the buffer. Returns false when the segment could not be
    /// fetched (the caller stops this reload pass).</summary>
    private async Task<bool> ProcessLiveSegmentAsync(TwitchTs.Demuxer demuxer, TwitchHlsSegment segment, CancellationToken ct)
    {
        byte[] data;
        try
        {
            data = await GetBytesAsync(segment.Uri, SegmentCapBytes, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e)
        {
            _log?.Invoke($"[twitch] live segment fetch failed (seq {segment.Sequence}): {e.Message}");
            return false;
        }

        var container = TwitchStreamRules.ContainerFor(segment, data.AsSpan(0, Math.Min(data.Length, TwitchStreamSniff.HeadLength)));
        if (container == TwitchStreamRules.LiveSegmentContainer.Mp4Fragments)
        {
            await DecodeLiveMp4SegmentAsync(segment, data, ct).ConfigureAwait(false);
            return true;
        }

        if (segment.Discontinuity) demuxer.Reset();
        demuxer.Demux(data);
        if (demuxer.HasUnsupportedAudio)
            throw new TwitchStreamException(TwitchError.DecodeUnsupported, "live stream uses an unsupported audio codec");
        if (!demuxer.HasAudio) return true; // a segment with no PMT yet: nothing to play

        var audio = demuxer.Output;
        if (audio.Length == 0) return true;

        // Per-segment temp file (ADTS AAC); decode and delete immediately so a long live session
        // never accumulates files under twitch-tmp.
        var path = _temp.NewPath("live", ".aac");
        Track(path);
        await File.WriteAllBytesAsync(path, audio, ct).ConfigureAwait(false);
        try
        {
            await DecodeFileToPcmAsync(path, ct, ownFile: false).ConfigureAwait(false);
        }
        finally
        {
            DeleteFile(path);
        }
        return true;
    }

    /// <summary>Decode one live fMP4 segment: the playlist's EXT-X-MAP init segment is the
    /// container header (ftyp+moov) and the segment is moof+mdat fragments; MediaFoundationReader
    /// needs them in ONE file, so write init + segment to a temp .mp4 and decode it. Refuse to
    /// guess when the playlist never gave an init (an fMP4 fragment without moov is undecodable).
    /// </summary>
    private async Task DecodeLiveMp4SegmentAsync(TwitchHlsSegment segment, byte[] data, CancellationToken ct)
    {
        var initUri = segment.InitUri
            ?? throw new TwitchStreamException(TwitchError.DecodeUnsupported, "live fMP4 segment has no init map");
        byte[] init;
        try
        {
            init = await GetBytesAsync(initUri, SegmentCapBytes, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e)
        {
            _log?.Invoke($"[twitch] live init fetch failed (seq {segment.Sequence}): {e.Message}");
            return;
        }

        var path = _temp.NewPath("live", ".mp4");
        Track(path);
        try
        {
            await using (var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 64 * 1024, useAsync: true))
            {
                await file.WriteAsync(init.AsMemory(0, init.Length), ct).ConfigureAwait(false);
                await file.WriteAsync(data.AsMemory(0, data.Length), ct).ConfigureAwait(false);
            }
            await DecodeFileToPcmAsync(path, ct, ownFile: false).ConfigureAwait(false);
        }
        finally
        {
            DeleteFile(path);
        }
    }

    // ---- decode -----------------------------------------------------------------------------

    private async Task DecodeFileToPcmAsync(string path, CancellationToken ct, bool ownFile = true)
    {
        try
        {
            Stream pcm;
            try
            {
                pcm = _decoder.Open(path);
            }
            catch (TwitchStreamException)
            {
                throw;
            }
            catch (Exception e)
            {
                throw new TwitchStreamException(TwitchError.DecodeUnavailable, "decode open failed: " + e.Message, e);
            }
            using (pcm)
            {
                await PumpDecodedAsync(pcm, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            if (ownFile) DeleteFile(path);
        }
    }

    /// <summary>Read the decoder's PCM and push it into the bounded buffer. Convert the reader's
    /// format to float32 stereo 48 kHz if it isn't (MediaFoundationReader honours
    /// RequestFloatOutput; a source that ignored it comes back as 16-bit PCM and gets widened
    /// here so the sink spec is always right).</summary>
    private async Task PumpDecodedAsync(Stream pcm, CancellationToken ct)
    {
        // MediaFoundationReader honours RequestFloatOutput, so a Twitch stream (AAC-LC 48 kHz
        // stereo) comes out already in the sink's format. If the source declares a different
        // format anyway (some clips), push it through MediaFoundationResampler to the 48 kHz
        // stereo float format the sink spec demands; a WaveStream is an IWaveProvider.
        var format = (pcm as WaveStream)?.WaveFormat;
        var needsConvert = format is not null && (format.SampleRate != TwitchCore.SampleRate
            || format.Channels != TwitchCore.Channels || format.BitsPerSample != 32
            || format.Encoding != WaveFormatEncoding.IeeeFloat);

        Stream source = pcm;
        IDisposable? resampler = null;
        if (needsConvert && pcm is WaveStream waveStream)
        {
            var converted = new MediaFoundationResampler(waveStream, new WaveFormat(TwitchCore.SampleRate, 32, TwitchCore.Channels));
            resampler = converted;
            source = new WaveProviderStream(converted);
        }

        try
        {
            var buf = new byte[32 * 1024];
            while (!ct.IsCancellationRequested)
            {
                var n = await source.ReadAsync(buf, 0, buf.Length, ct).ConfigureAwait(false);
                if (n <= 0) break;
                if (!_buffer.WritePcm(buf.AsSpan(0, n), ct)) break;
            }
        }
        finally
        {
            if (resampler is not null) { try { resampler.Dispose(); } catch { } }
        }
    }

    // ---- HTTP helpers -----------------------------------------------------------------------

    /// <summary>Classify an unexpected pump exception honestly instead of blaming the decoder:
    /// an HttpRequestException carrying an HTTP status maps by status (403/401 → MediaRefused,
    /// the CDN declined or the resolved URL expired), everything else stays DecodeUnavailable.</summary>
    internal static TwitchError ClassifyUnexpected(Exception e)
    {
        if (e is HttpRequestException hre
            && hre.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            return TwitchError.MediaRefused;
        return TwitchError.DecodeUnavailable;
    }

    private async Task<(Uri MediaUri, TwitchHlsMediaPlaylist Playlist)> LoadMediaPlaylistAsync(Uri playlistUri, CancellationToken ct)
    {
        var text = await GetStringAsync(playlistUri, ct).ConfigureAwait(false);
        if (TwitchHls.IsMaster(text))
        {
            var variant = TwitchHls.PickMasterVariant(text, playlistUri)
                ?? throw new TwitchStreamException(TwitchError.ExtractorBroken, "master playlist has no variant");
            playlistUri = variant;
            text = await GetStringAsync(playlistUri, ct).ConfigureAwait(false);
        }
        if (!TwitchHls.StartsWithHeader(text))
            throw new TwitchStreamException(TwitchError.ExtractorBroken, "media playlist is not an m3u8");
        return (playlistUri, TwitchHls.ParseMedia(text, playlistUri));
    }

    private async Task<string> GetStringAsync(Uri uri, CancellationToken ct)
    {
        var bytes = await GetBytesAsync(uri, MaxPlaylistBytes, ct).ConfigureAwait(false);
        return Encoding.UTF8.GetString(bytes);
    }

    private async Task<byte[]> GetBytesAsync(Uri uri, long cap, CancellationToken ct)
    {
        using var lease = await RadioStreamLease.OpenAsync(_http, uri.ToString(), ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buf = new byte[16 * 1024];
        while (true)
        {
            var n = await lease.Stream.ReadAsync(buf, 0, buf.Length, ct).ConfigureAwait(false);
            if (n <= 0) break;
            if (TwitchStreamRules.OverCap(ms.Length + n, cap))
                throw new TwitchStreamException(TwitchError.DecodeUnsupported, $"response exceeded {cap} bytes");
            ms.Write(buf, 0, n);
        }
        return ms.ToArray();
    }

    private async Task<string> DownloadToTempAsync(Uri uri, string prefix, string extension, long cap, CancellationToken ct)
    {
        var path = _temp.NewPath(prefix, extension);
        Track(path);
        try
        {
            await using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 64 * 1024, useAsync: true);
            await CopyUrlToAsync(uri, file, cap, ct).ConfigureAwait(false);
            return path;
        }
        catch
        {
            DeleteFile(path);
            throw;
        }
    }

    private async Task<long> CopyUrlToAsync(Uri uri, Stream destination, long cap, CancellationToken ct)
    {
        if (cap <= 0)
            throw new TwitchStreamException(TwitchError.DecodeUnsupported, "download cap reached");
        using var lease = await RadioStreamLease.OpenAsync(_http, uri.ToString(), ct, rangeFromZero: _plan.Origin == MusicOrigin.YouTube).ConfigureAwait(false);
        var buf = new byte[32 * 1024];
        long total = 0;
        while (true)
        {
            var n = await lease.Stream.ReadAsync(buf, 0, buf.Length, ct).ConfigureAwait(false);
            if (n <= 0) break;
            if (TwitchStreamRules.OverCap(total + n, cap))
                throw new TwitchStreamException(TwitchError.DecodeUnsupported, $"download exceeded {cap} bytes");
            await destination.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
            total += n;
        }
        return total;
    }

    // ---- temp file bookkeeping ---------------------------------------------------------------

    private void Track(string path)
    {
        lock (_ownedTemp) _ownedTemp.Add(path);
    }

    private void DeleteOwnedTemp()
    {
        List<string> paths;
        lock (_ownedTemp)
        {
            paths = new List<string>(_ownedTemp);
            _ownedTemp.Clear();
        }
        foreach (var path in paths) DeleteFile(path);
    }

    private void DeleteFile(string path)
    {
        lock (_ownedTemp) _ownedTemp.Remove(path);
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    // ---- format helpers ---------------------------------------------------------------------

    /// <summary>An <see cref="IWaveProvider"/> backed by the resampler, surfaced as a Stream so
    /// the same pump loop reads it.</summary>
    private sealed class WaveProviderStream : Stream
    {
        private readonly IWaveProvider _provider;
        public WaveProviderStream(IWaveProvider provider) => _provider = provider;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
        public override int Read(byte[] buffer, int offset, int count) => _provider.Read(buffer, offset, count);
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
