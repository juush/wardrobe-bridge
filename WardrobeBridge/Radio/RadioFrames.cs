using NAudio.Wave;
using WardrobeBridge.Security;

namespace WardrobeBridge.Radio;

/// <summary>
/// Incremental MP3 → PCM stream: reads the Icecast HTTP body through NLayer's managed MP3 frame
/// decompressor (MPEG-1 Layer III 320 kbps 44.1 kHz stereo → 32-bit float stereo PCM — NLayer's
/// native output format) and hands the audio out as a stream that Dalamud's PlayLive can consume
/// (it reads it asynchronously, slightly ahead of playback).
/// </summary>
internal sealed class Mp3PcmStream : Stream
{
    private readonly Stream _net;
    private readonly IDisposable? _owner;
    private readonly MpegFrameReader _reader;
    private readonly byte[] _pcmBuf = new byte[16384];
    // PlayLive reads the PCM stream asynchronously and can overlap with a sync read path;
    // the underlying network stream allows only one read in flight, so every read funnels
    // through this gate.
    private readonly SemaphoreSlim _readGate = new(1, 1);
    private int _pcmLen;
    private int _pcmPos;
    private bool _disposed;

    /// <summary>Wraps <paramref name="net"/>; <paramref name="owner"/> (the HTTP lease that owns
    /// the network stream) is disposed with this stream, after the reader.</summary>
    public Mp3PcmStream(Stream net, IDisposable? owner = null, Action<string>? log = null)
    {
        _net = net;
        _owner = owner;
        _reader = new MpegFrameReader(net, log);
    }

    /// <summary>Wraps a leased HTTP response body; the lease is disposed with the stream.</summary>
    public Mp3PcmStream(RadioStreamLease lease, Action<string>? log = null)
        : this(lease.Stream, lease, log) { }

    /// <summary>MP3 frames decoded so far — 0 means playback ended before any audio came out
    /// (the silent reconnect loop the old `using var resp` drain bug caused); the service logs
    /// that at Warning when playback ends.</summary>
    internal int FramesDecoded => _reader.FramesDecoded;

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
        // Joining a live stream mid-song means the first frame usually has no full bit
        // reservoir yet: NLayer decodes it to 0 samples. That is not end of stream — keep
        // pulling frames until one yields PCM.
        while (true)
        {
            var frame = _reader.NextFrame();
            if (frame is null) return false;
            _pcmLen = _reader.Decompress(frame, _pcmBuf);
            _pcmPos = 0;
            if (_pcmLen > 0) return true;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            _disposed = true;
            try { _reader.Dispose(); } catch { }
            try { _net.Dispose(); } catch { }
            try { _owner?.Dispose(); } catch { }
        }
        base.Dispose(disposing);
    }
}

/// <summary>
/// Minimal MPEG audio frame reader + NLayer MP3 decompressor for the live stream: scans the HTTP
/// byte stream for frame sync, hands whole frames to NLayer's managed MP3 frame decompressor
/// (via the NAudio support adapter — the same stack Aetherphone ships) and returns 32-bit float
/// PCM.
/// </summary>
internal sealed class MpegFrameReader : IDisposable
{
    private readonly Stream _stream;
    private readonly Action<string>? _log;
    private readonly NLayer.NAudioSupport.Mp3FrameDecompressor _decompressor;
    private readonly byte[] _frame = new byte[2 * 1024]; // 320 kbps 44.1 kHz frame ≈ 1045 bytes
    private readonly byte[] _window = new byte[4]; // the sliding 4-byte header scan window
    private int _windowLen;
    private bool _disposed;

    /// <summary>Reads frames from <paramref name="stream"/>; <paramref name="log"/> receives
    /// Info-level status lines (null in tests).</summary>
    public MpegFrameReader(Stream stream, Action<string>? log = null)
    {
        _stream = stream;
        _log = log;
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
            // The frame's bytes are consumed; drop the window so the next scan starts fresh
            // from the next byte of the stream. Keeping it made the next NextFrame() re-read
            // the previous header and build a frame with the stale header glued to the
            // following frame's bytes (NLayer then decodes garbage or throws).
            _windowLen = 0;

            // LoadFromStream over the in-memory frame gives us a fully parsed Mp3Frame.
            var parsed = Mp3Frame.LoadFromStream(new MemoryStream(_frame, 0, length, writable: false), readData: true);
            if (parsed is not null)
            {
                if (FramesDecoded == 0)
                    _log?.Invoke($"[radio] first frame synced after {_syncSkipped} skipped bytes, frame len {length}");
                FramesDecoded++;
                LastSyncOk = true;
                return parsed;
            }
            // Parse rejected it — false sync. The frame's bytes are already consumed, so the
            // scan resumes at the next byte (counting them as skipped like any other garbage).
            LastSyncOk = false;
            _syncSkipped += length;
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
