using System.Runtime.InteropServices;
using System.Text;

namespace WardrobeBridge.Security;

/// <summary>
/// The TV tablet's Overture Twitch VIDEO renderer: libmpv's event loop thread and software
/// render thread, owned by <see cref="MpvSupervisor"/>. The event loop drains
/// mpv_wait_event(0.1), publishes property changes into <see cref="MpvPlayback"/> and routes
/// COMMAND_REPLY / LOG_MESSAGE / property events; the render thread waits on the update callback
/// (set from mpv's thread, never doing work there), calls mpv_render_context_update, renders
/// into a BGRA buffer (MPV_RENDER_API_TYPE_SW, video-timing-offset=0, NO ADVANCED_CONTROL) and
/// memcpys into a ping-pong snapshot the draw thread copies with TryCopyLatestFrame.
///
/// A draw thread never calls mpv: the update callback only sets a ManualResetEventSlim. The
/// renderer's public reads are immutable snapshots and copies.
/// </summary>
internal sealed class MpvRenderer : IDisposable
{
    /// <summary>The software render surface size (the canvas ladder top: 640×360). The canvas
    /// is picked once at start; a bigger source is scaled into it by mpv.</summary>
    internal const int CanvasWidth = TwitchVideoPlan.DefaultCanvasWidth;
    internal const int CanvasHeight = TwitchVideoPlan.DefaultCanvasHeight;
    internal const int CanvasStride = CanvasWidth * 4;                // BGRA
    internal const int CanvasBytes = CanvasStride * CanvasHeight;

    private readonly IntPtr _mpvContext;
    private readonly IntPtr _renderContext;
    private readonly MpvPlayback _playback;
    private readonly Action<string> _log;

    private readonly ManualResetEventSlim _frameReady = new(false);
    private readonly ManualResetEventSlim _quit = new(false);
    private readonly object _snapshotGate = new();

    // The software render target (BGRA) and its two ping-pong snapshots.
    private IntPtr _frameBuffer;
    private IntPtr _snapshotA;
    private IntPtr _snapshotB;
    private IntPtr _latestSnapshot;
    private bool _useSnapshotA = true;

    private IntPtr _renderParameters;
    private IntPtr _sizeParameter;
    private IntPtr _strideParameter;
    private IntPtr _formatParameter;
    private IntPtr _apiTypeString;

    private Thread? _eventThread;
    private Thread? _renderThread;

    private MpvNative.MpvRenderUpdateFn? _updateCallback;
    private GCHandle _updateCallbackHandle;

    private volatile bool _closing;
    private volatile bool _disposed;
    private int _frameVersion;
    private int _consecutiveRenderFailures;

    // watchdog markers the supervisor samples (all UpdateTickCount64 ms values)
    private long _lastEventTickAtMs;
    private long _lastFrameAtMs;
    private long _renderCallStartedAtMs;
    private volatile bool _queueOverflow;
    private volatile bool _errorLogClassified;
    private string? _errorLogReason;

    /// <summary>The event loop's last wait-event iteration (ms tick).</summary>
    internal long LastEventTickAtMs => Volatile.Read(ref _lastEventTickAtMs);

    /// <summary>When the last frame was rendered (ms tick); 0 before the first frame.</summary>
    internal long LastFrameAtMs => Volatile.Read(ref _lastFrameAtMs);

    /// <summary>When the current mpv_render_context_render call started (ms tick); 0 when idle.</summary>
    internal long RenderCallStartedAtMs => Volatile.Read(ref _renderCallStartedAtMs);

    /// <summary>True when MPV_EVENT_QUEUE_OVERFLOW was seen (the event stream lost events).</summary>
    internal bool QueueOverflow => _queueOverflow;

    /// <summary>True when an error-level log message classified as integrity loss was seen.</summary>
    internal bool ErrorLogClassified => _errorLogClassified;

    /// <summary>The classification reason of the last error log that counted.</summary>
    internal string? ErrorLogReason => Volatile.Read(ref _errorLogReason);

    /// <summary>Monotonic frame counter (bumped per rendered frame).</summary>
    internal int FrameVersion => Volatile.Read(ref _frameVersion);

    /// <summary>True once the first frame landed (the supervisor moves Starting → Healthy).</summary>
    internal bool HasFrame => FrameVersion > 0;

    /// <summary>Consecutive render_call failures (diagnostics).</summary>
    internal int ConsecutiveRenderFailures => Volatile.Read(ref _consecutiveRenderFailures);

    internal long LastFrameAtMsOrNow => LastFrameAtMs;

    internal MpvRenderer(IntPtr mpvContext, MpvPlayback playback, Action<string> log)
    {
        _mpvContext = mpvContext;
        _playback = playback;
        _log = log;

        // Software render target buffers.
        _frameBuffer = Marshal.AllocHGlobal(CanvasBytes);
        _snapshotA = Marshal.AllocHGlobal(CanvasBytes);
        _snapshotB = Marshal.AllocHGlobal(CanvasBytes);

        _renderContext = CreateRenderContext();
        BuildRenderParameters();

        _updateCallback = _ => _frameReady.Set();
        _updateCallbackHandle = GCHandle.Alloc(_updateCallback);
        MpvNative.mpv_render_context_set_update_callback(_renderContext, _updateCallback, IntPtr.Zero);
    }

    private IntPtr CreateRenderContext()
    {
        // MPV_RENDER_PARAM_API_TYPE = "sw", then MPV_RENDER_PARAM_INVALID terminator.
        _apiTypeString = Marshal.StringToHGlobalAnsi(MpvCore.ApiTypeSoftware);
        var parameters = Marshal.AllocHGlobal(16 * 2);
        try
        {
            Marshal.StructureToPtr(new MpvNative.MpvRenderParam
            {
                Type = MpvCore.ParamApiType,
                Data = _apiTypeString,
            }, parameters, false);
            Marshal.StructureToPtr(new MpvNative.MpvRenderParam
            {
                Type = MpvCore.ParamInvalid,
                Data = IntPtr.Zero,
            }, parameters + 16, false);

            var renderContext = IntPtr.Zero;
            var created = MpvNative.mpv_render_context_create(ref renderContext, _mpvContext, parameters);
            if (created < 0)
                throw new InvalidOperationException($"mpv could not start rendering: {MpvNative.ErrorText(created)}");
            return renderContext;
        }
        finally
        {
            Marshal.FreeHGlobal(parameters);
        }
    }

    private void BuildRenderParameters()
    {
        _sizeParameter = Marshal.AllocHGlobal(8);
        Marshal.WriteInt32(_sizeParameter, CanvasWidth);
        Marshal.WriteInt32(_sizeParameter + 4, CanvasHeight);

        _strideParameter = Marshal.AllocHGlobal(IntPtr.Size);
        Marshal.WriteIntPtr(_strideParameter, new IntPtr(CanvasStride));

        _formatParameter = Marshal.StringToHGlobalAnsi(MpvCore.SwFormatBgra);

        _renderParameters = Marshal.AllocHGlobal(16 * 5);
        Marshal.StructureToPtr(new MpvNative.MpvRenderParam { Type = MpvCore.ParamSwSize, Data = _sizeParameter },
            _renderParameters, false);
        Marshal.StructureToPtr(new MpvNative.MpvRenderParam { Type = MpvCore.ParamSwFormat, Data = _formatParameter },
            _renderParameters + 16, false);
        Marshal.StructureToPtr(new MpvNative.MpvRenderParam { Type = MpvCore.ParamSwStride, Data = _strideParameter },
            _renderParameters + 32, false);
        Marshal.StructureToPtr(new MpvNative.MpvRenderParam { Type = MpvCore.ParamSwPointer, Data = _frameBuffer },
            _renderParameters + 48, false);
        Marshal.StructureToPtr(new MpvNative.MpvRenderParam { Type = MpvCore.ParamInvalid, Data = IntPtr.Zero },
            _renderParameters + 64, false);
    }

    /// <summary>Start the event and render threads. Called once by the supervisor after the
    /// render context exists.</summary>
    internal void Start()
    {
        if (_eventThread is { IsAlive: true }) return;

        _eventThread = new Thread(EventLoop)
        {
            IsBackground = true,
            Name = "wardrobe-mpv-events",
        };
        _eventThread.Start();

        _renderThread = new Thread(RenderLoop)
        {
            IsBackground = true,
            Name = "wardrobe-mpv-render",
        };
        _renderThread.Start();
    }

    // ---- event loop ------------------------------------------------------------------------

    private void EventLoop()
    {
        try
        {
            while (!_closing)
            {
                var handle = MpvNative.mpv_wait_event(_mpvContext, MpvCore.EventWaitSeconds);
                Volatile.Write(ref _lastEventTickAtMs, Environment.TickCount64);
                if (handle == IntPtr.Zero) continue;

                var evt = Marshal.PtrToStructure<MpvNative.MpvEvent>(handle);
                switch (evt.EventId)
                {
                    case 1: // MPV_EVENT_SHUTDOWN
                        return;

                    case 2: // MPV_EVENT_LOG_MESSAGE
                        HandleLogMessage(evt.Data);
                        break;

                    case 3: // MPV_EVENT_GET_PROPERTY_REPLY
                        HandlePropertyReply(evt.Data);
                        break;

                    case 5: // MPV_EVENT_COMMAND_REPLY
                        _playback.NoteCommandReply(evt.ReplyUserData, evt.Error);
                        break;

                    case 8: // MPV_EVENT_FILE_LOADED
                        _playback.PublishFileLoaded();
                        break;

                    case 22: // MPV_EVENT_PROPERTY_CHANGE
                        HandlePropertyChange(evt.Data);
                        break;

                    case 24: // MPV_EVENT_QUEUE_OVERFLOW
                        _queueOverflow = true;
                        _log("mpv queue overflow: event stream integrity lost");
                        break;

                    default:
                        break;
                }
            }
        }
        catch (Exception e)
        {
            _log($"event loop stopped: {e.GetType().Name}: {e.Message}");
        }
    }

    private void HandleLogMessage(IntPtr data)
    {
        if (data == IntPtr.Zero) return;
        // mpv_event_log_message: prefix*, level*, text*, log_level (int)
        var prefix = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(data));
        var level = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(data + 8));
        var text = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(data + 16));
        if (text is null) return;

        if (MpvCore.IsErrorLevel(level))
        {
            var reason = MpvCore.ClassifyErrorLog(prefix, text);
            if (reason is not null)
            {
                _errorLogReason = reason;
                _errorLogClassified = true;
                _log($"mpv error log classified ({reason}): {prefix}: {text.Trim()}");
            }
            else
            {
                _log($"mpv error: {prefix}: {text.Trim()}");
            }
        }
    }

    private void HandlePropertyChange(IntPtr data)
    {
        if (data == IntPtr.Zero) return;
        // mpv_event_property: name*, format (int at +8), data pointer at +16
        var name = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(data));
        var format = Marshal.ReadInt32(data + 8);
        var pointer = Marshal.ReadIntPtr(data + 16);
        var available = format != 0 && pointer != IntPtr.Zero;
        if (name is null) return;

        if (name == "time-pos" && available)
        {
            if (format == 5) _playback.PublishTimePosition(BitConverter.Int64BitsToDouble(Marshal.ReadInt64(pointer)));
        }
        else if (name == "duration" && available)
        {
            if (format == 5) _playback.PublishDuration(BitConverter.Int64BitsToDouble(Marshal.ReadInt64(pointer)));
        }
        else if (name == "pause" && available)
        {
            _playback.PublishPaused(format == 3 && Marshal.ReadInt32(pointer) != 0);
        }
        else if (name == "core-idle" && available)
        {
            _playback.PublishCoreIdle(format == 3 && Marshal.ReadInt32(pointer) != 0);
        }
    }

    private void HandlePropertyReply(IntPtr data)
    {
        // GET_PROPERTY_REPLY is unused by this slice (no seek): the async deadline table does
        // not await property replies. Kept for symmetry with the observed-property list.
        _ = data;
    }

    // ---- render thread ---------------------------------------------------------------------

    private void RenderLoop()
    {
        try
        {
            while (!_closing && !_disposed)
            {
                if (!_frameReady.Wait(MpvCore.RenderWaitMs)) continue;
                _frameReady.Reset();
                if (_closing || _disposed) return;
                RenderPendingFrame();
            }
        }
        catch (Exception e)
        {
            _log($"render loop stopped: {e.GetType().Name}: {e.Message}");
        }
    }

    private void RenderPendingFrame()
    {
        var flags = MpvNative.mpv_render_context_update(_renderContext);
        if ((flags & MpvCore.RenderUpdateFrame) == 0) return;

        Volatile.Write(ref _renderCallStartedAtMs, Environment.TickCount64);
        try
        {
            var result = MpvNative.mpv_render_context_render(_renderContext, _renderParameters);
            Volatile.Write(ref _renderCallStartedAtMs, 0);
            if (_closing || _disposed) return;

            if (result < 0)
            {
                var failures = Interlocked.Increment(ref _consecutiveRenderFailures);
                if (failures == 1 || failures % 30 == 0)
                    _log($"render failed ({failures} in a row): {MpvNative.ErrorText(result)}");
                return;
            }

            var snapshot = _useSnapshotA ? _snapshotA : _snapshotB;
            _useSnapshotA = !_useSnapshotA;
            unsafe
            {
                Buffer.MemoryCopy((void*)_frameBuffer, (void*)snapshot, CanvasBytes, CanvasBytes);
            }

            lock (_snapshotGate) _latestSnapshot = snapshot;
            Interlocked.Increment(ref _frameVersion);
            Interlocked.Exchange(ref _consecutiveRenderFailures, 0);
            Volatile.Write(ref _lastFrameAtMs, Environment.TickCount64);
        }
        catch (Exception e)
        {
            Volatile.Write(ref _renderCallStartedAtMs, 0);
            var failures = Interlocked.Increment(ref _consecutiveRenderFailures);
            if (failures == 1 || failures % 30 == 0)
                _log($"render threw ({failures} in a row): {e.Message}");
        }
    }

    /// <summary>Copy the latest BGRA frame (CanvasWidth×CanvasHeight×4 bytes) into
    /// <paramref name="destination"/>. Returns false when no frame has rendered yet or the
    /// destination is too small. Safe to call from the draw thread: a lock-guarded memcpy of an
    /// immutable snapshot.</summary>
    internal bool TryCopyLatestFrame(Span<byte> destination)
    {
        if (destination.Length < CanvasBytes) return false;
        IntPtr snapshot;
        lock (_snapshotGate) snapshot = _latestSnapshot;
        if (snapshot == IntPtr.Zero) return false;

        unsafe
        {
            fixed (byte* destinationPointer = destination)
            {
                Buffer.MemoryCopy((void*)snapshot, destinationPointer, destination.Length, CanvasBytes);
            }
        }
        return true;
    }

    /// <summary>The canvas the frames are rendered at (the caller builds its texture from it).</summary>
    internal static (int Width, int Height) Canvas => (CanvasWidth, CanvasHeight);

    // ---- teardown (background only; the supervisor owns it) --------------------------------

    /// <summary>Stop the threads and free the native render context. Runs on the supervisor's
    /// teardown worker, NEVER the game thread. If the render thread is wedged (Join fails) the
    /// caller must abandon this renderer (never free) — <see cref="FreeNative"/> is only called
    /// after the joins succeed.</summary>
    internal bool StopAndJoinThreads(int joinMs)
    {
        _closing = true;
        _frameReady.Set();
        _quit.Set();
        var eventJoined = JoinThread(ref _eventThread, joinMs);
        var renderJoined = JoinThread(ref _renderThread, joinMs);
        return eventJoined && renderJoined;
    }

    private static bool JoinThread(ref Thread? thread, int joinMs)
    {
        var t = thread;
        thread = null;
        if (t is null || !t.IsAlive) return true;
        if (t == Thread.CurrentThread) return false;
        return t.Join(joinMs);
    }

    /// <summary>Free the render context and the software buffers. Only after the threads joined
    /// successfully (a wedged native call would crash on free). Idempotent.</summary>
    internal void FreeNative()
    {
        if (_disposed) return;
        _disposed = true;

        if (_renderContext != IntPtr.Zero)
        {
            MpvNative.mpv_render_context_free(_renderContext);
        }
        if (_updateCallbackHandle.IsAllocated) _updateCallbackHandle.Free();

        FreeUnmanaged(ref _frameBuffer);
        FreeUnmanaged(ref _snapshotA);
        FreeUnmanaged(ref _snapshotB);
        FreeUnmanaged(ref _sizeParameter);
        FreeUnmanaged(ref _strideParameter);
        FreeUnmanaged(ref _formatParameter);
        FreeUnmanaged(ref _renderParameters);
        FreeUnmanaged(ref _apiTypeString);
        lock (_snapshotGate) _latestSnapshot = IntPtr.Zero;
        _frameReady.Dispose();
        _quit.Dispose();
    }

    private static void FreeUnmanaged(ref IntPtr pointer)
    {
        if (pointer == IntPtr.Zero) return;
        Marshal.FreeHGlobal(pointer);
        pointer = IntPtr.Zero;
    }

    /// <summary>Dispose without freeing if the threads could not be joined (zombie abandonment).</summary>
    public void Dispose()
    {
        if (_disposed) return;
        if (StopAndJoinThreads(MpvCore.TeardownJoinMs)) FreeNative();
        else _disposed = true; // abandoned: never free a wedged context
    }
}
