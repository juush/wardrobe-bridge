using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace WardrobeBridge.Security;

/// <summary>
/// The TV tablet's Overture Twitch VIDEO: the libmpv command worker. Every mpv call that can
/// wait on mpv's core runs on this one thread (a ConcurrentQueue + ManualResetEventSlim wake);
/// the game/draw thread only enqueues and reads immutable snapshots, so a stalled mpv core can
/// never freeze the game (the structural rule from the research report).
///
/// The deadline table lives here: a command reply that does not arrive in time raises
/// <see cref="CommandOverdue"/> for the supervisor to observe (init 15 s, load accept 15 s,
/// file-loaded 45 s — the constants live in <see cref="MpvCore"/>). The observed-property
/// snapshot is published as an immutable record the renderer reads without locking mpv.
///
/// Internal: only <see cref="MpvRenderer"/> / <see cref="MpvSupervisor"/> construct it.
/// </summary>
internal sealed class MpvPlayback
{
    /// <summary>The immutable playback snapshot the renderer/draw side reads. Written by the
    /// command worker under a lock; readers copy the record (it is a value).</summary>
    internal readonly record struct Snapshot(
        string? Url,
        bool Paused,
        bool CoreIdle,
        double TimePositionSeconds,
        double DurationSeconds,
        bool FileLoaded,
        long FileLoadedAtMs,
        long LastProgressAtMs)
    {
        public static Snapshot Empty { get; } = new(null, false, true, double.NaN, 0d, false, 0, 0);
    }

    private readonly IntPtr _ctx;
    private readonly Action<string> _log;
    private readonly ConcurrentQueue<MpvCommand> _queue = new();
    private readonly ManualResetEventSlim _wake = new(false);
    private readonly object _snapshotGate = new();

    private Thread? _thread;
    private volatile bool _closing;
    private Snapshot _snapshot = Snapshot.Empty;

    // Reply tracking for the deadline table: the request id of the currently outstanding async
    // command (loadfile/quit) and when it was sent. 0 = none outstanding.
    private ulong _outstandingReplyId;
    private long _outstandingSentAtMs;
    private int _outstandingTimeoutMs;
    private volatile bool _commandOverdue;

    private long _loadAcceptedAtMs;
    private long _fileLoadedDeadlineAtMs;
    private volatile bool _fileLoadOverdue;

    /// <summary>True when an outstanding async command reply has not arrived within its deadline.
    /// The supervisor samples this.</summary>
    internal bool CommandOverdue => _commandOverdue;

    /// <summary>True when the loadfile was accepted but the file-loaded event (or first frame)
    /// did not arrive within the file-loaded deadline.</summary>
    internal bool FileLoadOverdue => _fileLoadOverdue;

    internal MpvPlayback(IntPtr ctx, Action<string> log)
    {
        _ctx = ctx;
        _log = log;
    }

    /// <summary>Start the command worker thread.</summary>
    internal void Start()
    {
        if (_thread is { IsAlive: true }) return;
        _thread = new Thread(WorkLoop)
        {
            IsBackground = true,
            Name = "wardrobe-mpv-commands",
        };
        _thread.Start();
    }

    /// <summary>Enqueue a command for the worker. Never blocks the caller.</summary>
    internal void Post(MpvCommand command)
    {
        _queue.Enqueue(command);
        _wake.Set();
    }

    /// <summary>Read the latest observed-property snapshot (a value copy).</summary>
    internal Snapshot ReadSnapshot()
    {
        lock (_snapshotGate) return _snapshot;
    }

    /// <summary>Publish a property observation from the event loop (time-pos / pause / file
    /// loaded). Immutable snapshot swap under a tiny lock — the event thread is the only writer.
    /// </summary>
    internal void PublishTimePosition(double seconds)
    {
        var now = Environment.TickCount64;
        lock (_snapshotGate)
        {
            _snapshot = _snapshot with { TimePositionSeconds = seconds, LastProgressAtMs = now };
        }
    }

    internal void PublishDuration(double seconds)
    {
        lock (_snapshotGate) _snapshot = _snapshot with { DurationSeconds = seconds };
    }

    internal void PublishPaused(bool paused)
    {
        lock (_snapshotGate) _snapshot = _snapshot with { Paused = paused };
    }

    internal void PublishCoreIdle(bool idle)
    {
        lock (_snapshotGate) _snapshot = _snapshot with { CoreIdle = idle };
    }

    internal void PublishFileLoaded()
    {
        var now = Environment.TickCount64;
        lock (_snapshotGate)
        {
            _snapshot = _snapshot with { FileLoaded = true, FileLoadedAtMs = now, LastProgressAtMs = now };
        }
        _fileLoadOverdue = false;
    }

    internal void PublishUrl(string? url)
    {
        lock (_snapshotGate) _snapshot = _snapshot with { Url = url };
    }

    private void WorkLoop()
    {
        while (!_closing)
        {
            if (!_wake.Wait(MpvCore.RenderWaitMs))
            {
                CheckDeadlines();
                continue;
            }
            _wake.Reset();

            while (_queue.TryDequeue(out var command))
            {
                if (_closing) return;
                try
                {
                    Execute(command);
                }
                catch (Exception e)
                {
                    _log($"command worker: {e.GetType().Name}: {e.Message}");
                }
            }
            CheckDeadlines();
        }
    }

    private void Execute(MpvCommand command)
    {
        switch (command.Kind)
        {
            case MpvCommandKind.Load:
                LoadFile(command.Url!);
                break;
            case MpvCommandKind.Stop:
                SendSimple(["stop", null], command.ReplyId);
                break;
            case MpvCommandKind.Pause:
                SendSimple(["set", "pause", command.Flag ? "yes" : "no", null], command.ReplyId);
                break;
            case MpvCommandKind.Quit:
                // The quit that ends a session: mpv tears itself down; no reply is awaited.
                SendSync(["quit", null]);
                break;
            case MpvCommandKind.Command:
                SendSimple(command.Args!, command.ReplyId);
                break;
        }
    }

    private void LoadFile(string url)
    {
        // loadfile <url> replace — async so the worker is not held while mpv opens the stream;
        // the reply id drives the accept-deadline row of the table.
        var argv = MpvNative.AllocArgv(["loadfile", url, "replace", null]);
        try
        {
            var requestId = NextRequestId();
            var result = MpvNative.mpv_command_async(_ctx, requestId, argv);
            if (result < 0)
            {
                _log($"loadfile refused: {MpvNative.ErrorText(result)}");
                return;
            }
            _outstandingReplyId = requestId;
            _outstandingSentAtMs = Environment.TickCount64;
            _outstandingTimeoutMs = MpvCore.LoadAcceptDeadlineMs;
            _commandOverdue = false;
            PublishUrl(url);
        }
        finally
        {
            MpvNative.FreeArgv(argv);
        }
    }

    private void SendSimple(string?[] args, ulong replyId)
    {
        var argv = MpvNative.AllocArgv(args);
        try
        {
            var requestId = replyId != 0 ? replyId : NextRequestId();
            var result = MpvNative.mpv_command_async(_ctx, requestId, argv);
            if (result < 0)
            {
                _log($"command refused: {MpvNative.ErrorText(result)}");
                return;
            }
            if (replyId != 0)
            {
                _outstandingReplyId = requestId;
                _outstandingSentAtMs = Environment.TickCount64;
                _outstandingTimeoutMs = MpvCore.LoadAcceptDeadlineMs;
                _commandOverdue = false;
            }
        }
        finally
        {
            MpvNative.FreeArgv(argv);
        }
    }

    private void SendSync(string?[] args)
    {
        var argv = MpvNative.AllocArgv(args);
        try
        {
            var result = MpvNative.mpv_command(_ctx, argv);
            if (result < 0) _log($"command refused: {MpvNative.ErrorText(result)}");
        }
        finally
        {
            MpvNative.FreeArgv(argv);
        }
    }

    private ulong _nextRequestId = 0x4D505600_00000000ul; // "MPV" + counter: a marker range
    private ulong NextRequestId() => Interlocked.Increment(ref _nextRequestId);

    /// <summary>The event loop reports COMMAND_REPLY with this reply id: clear the outstanding
    /// deadline and, for a loadfile accept, arm the file-loaded deadline.</summary>
    internal void NoteCommandReply(ulong replyId, int error)
    {
        if (replyId == 0) return;
        if (replyId == _outstandingReplyId)
        {
            _outstandingReplyId = 0;
            _outstandingSentAtMs = 0;
            _outstandingTimeoutMs = 0;
            _commandOverdue = false;
            if (error >= 0)
            {
                // The load was ACCEPTED: now the file-loaded deadline (45 s) starts.
                _loadAcceptedAtMs = Environment.TickCount64;
                _fileLoadedDeadlineAtMs = _loadAcceptedAtMs + MpvCore.FileLoadedDeadlineMs;
            }
            else
            {
                _log($"command reply error: {MpvNative.ErrorText(error)}");
            }
        }
    }

    private void CheckDeadlines()
    {
        var now = Environment.TickCount64;
        if (_outstandingReplyId != 0 && _outstandingTimeoutMs > 0
            && now - _outstandingSentAtMs > _outstandingTimeoutMs)
        {
            _commandOverdue = true;
        }
        if (_fileLoadedDeadlineAtMs > 0 && now > _fileLoadedDeadlineAtMs)
        {
            var snapshot = ReadSnapshot();
            if (!snapshot.FileLoaded) _fileLoadOverdue = true;
            else _fileLoadedDeadlineAtMs = 0;
        }
    }

    /// <summary>Stop the worker from accepting new work (the supervisor's safe teardown calls
    /// this BEFORE the context is freed). Does not join.</summary>
    internal void RequestStop()
    {
        _closing = true;
        _wake.Set();
    }

    /// <summary>Join the worker thread for at most <paramref name="milliseconds"/>; returns true
    /// when it exited (false = still wedged in an mpv call → the caller abandons the player as a
    /// zombie and never frees the native context).</summary>
    internal bool Join(int milliseconds = MpvCore.TeardownJoinMs)
    {
        var thread = _thread;
        if (thread is null || !thread.IsAlive) return true;
        if (thread == Thread.CurrentThread) return false;
        return thread.Join(milliseconds);
    }

    internal void ResetSession()
    {
        lock (_snapshotGate) _snapshot = Snapshot.Empty;
        _outstandingReplyId = 0;
        _outstandingSentAtMs = 0;
        _outstandingTimeoutMs = 0;
        _commandOverdue = false;
        _loadAcceptedAtMs = 0;
        _fileLoadedDeadlineAtMs = 0;
        _fileLoadOverdue = false;
    }
}

/// <summary>What the command worker can do. Small and value-like so enqueueing allocates
/// nothing but the queue node.</summary>
internal enum MpvCommandKind
{
    Load,
    Stop,
    Pause,
    Quit,
    Command,
}

internal readonly record struct MpvCommand(
    MpvCommandKind Kind,
    string? Url = null,
    bool Flag = false,
    string?[]? Args = null,
    ulong ReplyId = 0);
