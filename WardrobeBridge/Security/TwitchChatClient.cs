using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using Dalamud.Plugin.Services;

namespace WardrobeBridge.Security;

/// <summary>
/// The TV tablet's Overture Twitch CHAT read: an anonymous IRC-over-TLS connection to
/// irc.chat.twitch.tv:6697 (PASS SCHMOOPIIE, NICK justinfanNNN, CAP REQ tags+commands, JOIN
/// #login). No account, no OAuth: for an anonymous reader the server ignores the PASS value
/// and only the nick shape matters.
///
/// A background thread owns the socket and read loop; the UI never touches it. A bounded ring
/// buffer (~200 lines) holds the recent chat for the screen to draw. Reconnect uses exponential
/// backoff (1 s → 30 s) and never joins more channels than the 20/10 s Twitch limit allows in
/// this slice (one channel). A PING from the server is answered with PONG on the same writer;
/// a RECONNECT hint closes the socket so the loop dials again.
///
/// All the parsing is in the pure <see cref="TwitchChatParse"/>; this class only moves bytes.
/// </summary>
internal sealed class TwitchChatClient : IDisposable
{
    /// <summary>The scrollback cap: the ring buffer holds this many recent lines.</summary>
    public const int RingCapacity = 200;

    private const int ReadBufferSize = 8192;
    private const int BackoffMinMs = 1_000;
    private const int BackoffMaxMs = 30_000;

    private readonly IPluginLog? _log;
    private readonly object _ringGate = new();
    private int _ringCount;
    private int _ringStart;

    private readonly CancellationTokenSource _disposeCts = new();
    private readonly object _gate = new();

    private TcpClient? _socket;
    private Stream? _stream;
    private Thread? _readThread;
    private volatile bool _disposed;

    private string? _channel;
    private long _totalLines;
    private long _joinedAtMs;
    private volatile bool _connected;
    private volatile bool _joined;
    private int _joinGeneration;

    /// <summary>One chat line to draw: the parsed line plus whether it is a system/user-notice
    /// banner (USERNOTICE) rather than a normal chat message.</summary>
    internal readonly record struct Entry(TwitchChatLine Line, bool IsBanner);

    public TwitchChatClient(IPluginLog? log = null)
    {
        _log = log;
    }

    /// <summary>True when the socket is connected and the JOIN was confirmed.</summary>
    public bool IsConnected => _connected;

    /// <summary>True when the JOIN confirmation arrived (after that, PRIVMSGs flow).</summary>
    public bool IsJoined => _joined;

    /// <summary>The channel currently joined (lower-case login), or null.</summary>
    public string? Channel => _channel;

    /// <summary>Total lines received since construction (diagnostics).</summary>
    public long TotalLines => Interlocked.Read(ref _totalLines);

    /// <summary>Count of lines currently in the ring buffer.</summary>
    public int BufferedCount
    {
        get { lock (_ringGate) return _ringCount; }
    }

    /// <summary>Join a channel (leaves the previous one first; the 20-joins-per-10s limit means
    /// one join per switch is fine). Starts the background read loop on first use, and again
    /// after a leave if it stopped.</summary>
    public void Join(string channelLogin)
    {
        if (_disposed) return;
        var login = NormalizeChannel(channelLogin);
        if (login is null) return;

        lock (_ringGate)
        {
            _ringCount = 0;
            _ringStart = 0;
        }
        _joinedAtMs = Environment.TickCount64;

        lock (_gate)
        {
            if (string.Equals(_channel, login, StringComparison.Ordinal) && _readThread is { IsAlive: true })
                return;
            _channel = login;
            _joinGeneration++;
            _joined = false;
        }

        StartLoopIfNeeded();
    }

    /// <summary>Leave the channel and close the socket; the loop stops. The ring keeps the last
    /// lines until the next Join clears them.</summary>
    public void Leave()
    {
        lock (_gate)
        {
            _channel = null;
            _joined = false;
            _joinGeneration++;
        }
        CloseSocket();
    }

    /// <summary>Snapshot the ring buffer in chronological order (oldest → newest). The UI calls
    /// this once a frame; the copy is a small array of immutable lines.</summary>
    public Entry[] Snapshot()
    {
        lock (_ringGate)
        {
            var result = new Entry[_ringCount];
            for (var i = 0; i < _ringCount; i++)
            {
                var index = (_ringStart + i) % RingCapacity;
                result[i] = _entries[index];
            }
            return result;
        }
    }

    private readonly Entry[] _entries = new Entry[RingCapacity];

    private void Append(TwitchChatLine line, bool isBanner)
    {
        lock (_ringGate)
        {
            if (_ringCount < RingCapacity)
            {
                _entries[(_ringStart + _ringCount) % RingCapacity] = new Entry(line, isBanner);
                _ringCount++;
            }
            else
            {
                _entries[_ringStart] = new Entry(line, isBanner);
                _ringStart = (_ringStart + 1) % RingCapacity;
            }
        }
        Interlocked.Increment(ref _totalLines);
    }

    private static string? NormalizeChannel(string? login)
    {
        if (string.IsNullOrWhiteSpace(login)) return null;
        var t = login!.Trim().TrimStart('#').ToLowerInvariant();
        foreach (var c in t)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c == '_')) return null;
        }
        return t.Length == 0 ? null : t;
    }

    private void StartLoopIfNeeded()
    {
        lock (_gate)
        {
            if (_readThread is { IsAlive: true }) return;
            _readThread = new Thread(ReadLoop)
            {
                IsBackground = true,
                Name = "wardrobe-twitch-chat",
            };
            _readThread.Start();
        }
    }

    private void ReadLoop()
    {
        var backoff = BackoffMinMs;
        while (!_disposed)
        {
            string? channel;
            int generation;
            lock (_gate)
            {
                channel = _channel;
                generation = _joinGeneration;
            }
            if (channel is null)
            {
                // Nothing to join: sleep briefly and re-check (a Join starts a new loop thread if
                // the previous one exited; a Leave leaves this thread idling until disposal).
                Thread.Sleep(250);
                lock (_gate)
                {
                    if (_readThread == Thread.CurrentThread && _channel is null && _joinGeneration == generation)
                    {
                        // Idle out so a later Join starts a fresh thread instead of reviving us.
                        _readThread = null;
                        return;
                    }
                }
                continue;
            }

            try
            {
                ConnectAndRead(channel!, generation);
                backoff = BackoffMinMs;
            }
            catch (Exception e)
            {
                if (_disposed) return;
                Log($"twitch-chat: connection ended ({e.GetType().Name}: {e.Message}); retrying in {backoff} ms");
                _connected = false;
                _joined = false;
            }
            finally
            {
                CloseSocket();
            }

            if (_disposed) return;
            // Only reconnect while the SAME channel is still wanted.
            lock (_gate)
            {
                if (_joinGeneration != generation || _channel is null) continue;
            }
            SleepBackoff(ref backoff);
        }
    }

    private void SleepBackoff(ref int backoff)
    {
        var until = Environment.TickCount64 + backoff;
        while (!_disposed && Environment.TickCount64 < until)
        {
            lock (_gate)
            {
                if (_channel is null) return;
            }
            Thread.Sleep(100);
        }
        backoff = Math.Min(backoff * 2, BackoffMaxMs);
    }

    private void ConnectAndRead(string channel, int generation)
    {
        using var socket = new TcpClient();
        socket.NoDelay = true;
        // Connect with a bounded wait so a dead network never wedges the loop.
        var connect = socket.ConnectAsync(TwitchChatParse.DefaultHost, TwitchChatParse.TlsPort);
        if (!connect.Wait(TimeSpan.FromSeconds(10)))
            throw new TimeoutException("connect timed out");
        connect.GetAwaiter().GetResult();

        using var ssl = new SslStream(socket.GetStream(), leaveInnerStreamOpen: false);
        ssl.AuthenticateAsClient(TwitchChatParse.DefaultHost);

        lock (_gate)
        {
            if (_joinGeneration != generation || _disposed) return;
            _socket = socket;
            _stream = ssl;
        }

        // Handshake: CAP REQ tags+commands, PASS SCHMOOPIIE, NICK justinfanNNN.
        var nick = TwitchChatParse.AnonymousNick();
        WriteLines(ssl, TwitchChatParse.Handshake(nick));
        WriteLines(ssl, new[] { TwitchChatParse.JoinLine(channel) });
        _connected = true;
        Log($"twitch-chat: connected to {TwitchChatParse.DefaultHost}:{TwitchChatParse.TlsPort} as {nick}, joined #{channel}");

        // Read loop: one IRC line at a time, capped at MaxLineLength.
        var buffer = new byte[ReadBufferSize];
        var pending = new StringBuilder();
        while (!_disposed && IsGenerationCurrent(generation))
        {
            var read = ssl.Read(buffer, 0, buffer.Length);
            if (read <= 0) break;
            pending.Append(Encoding.UTF8.GetString(buffer, 0, read));

            while (true)
            {
                var newline = IndexOfNewline(pending);
                if (newline < 0)
                {
                    // A line longer than the hard cap with no newline in sight: drop the buffer.
                    if (pending.Length > TwitchChatParse.MaxLineLength * 2) pending.Clear();
                    break;
                }
                var line = pending.ToString(0, newline);
                pending.Remove(0, newline + 1);
                if (line.Length > TwitchChatParse.MaxLineLength) continue;

                HandleLine(ssl, line, generation);
            }
        }
    }

    private static int IndexOfNewline(StringBuilder sb)
    {
        for (var i = 0; i < sb.Length; i++)
        {
            if (sb[i] == '\n') return i;
        }
        return -1;
    }

    private bool IsGenerationCurrent(int generation)
    {
        lock (_gate) return _joinGeneration == generation && _channel is not null;
    }

    private void HandleLine(Stream stream, string line, int generation)
    {
        var action = TwitchChatParse.Parse(line);
        switch (action.Kind)
        {
            case TwitchIrcKind.Ping:
                WriteLine(stream, "PONG :" + (action.PongToken ?? "tmi.twitch.tv") + "\r\n");
                break;

            case TwitchIrcKind.JoinConfirmed:
                _joined = true;
                Log("twitch-chat: joined " + (_channel ?? "?"));
                break;

            case TwitchIrcKind.Reconnect:
                // The server wants a clean reconnect: close the socket, the loop dials again.
                Log("twitch-chat: server asked to reconnect");
                CloseSocket();
                break;

            case TwitchIrcKind.Chat:
                if (action.Chat is { } chat) Append(chat, isBanner: false);
                break;

            case TwitchIrcKind.UserNotice:
                if (action.Chat is { } notice) Append(notice, isBanner: true);
                break;

            case TwitchIrcKind.Notice:
                Log("twitch-chat: notice: " + (action.Text ?? string.Empty));
                break;

            default:
                break;
        }
        _ = generation;
    }

    private void WriteLines(Stream stream, IReadOnlyList<string> lines)
    {
        var bytes = new byte[Encoding.UTF8.GetByteCount(string.Concat(lines))];
        var offset = 0;
        foreach (var line in lines)
        {
            var b = Encoding.UTF8.GetBytes(line);
            Buffer.BlockCopy(b, 0, bytes, offset, b.Length);
            offset += b.Length;
        }
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush();
    }

    private void WriteLine(Stream stream, string line)
    {
        try
        {
            var b = Encoding.UTF8.GetBytes(line);
            stream.Write(b, 0, b.Length);
            stream.Flush();
        }
        catch (Exception)
        {
            // The read loop will see the dead socket and reconnect.
        }
    }

    private void CloseSocket()
    {
        lock (_gate)
        {
            try { _stream?.Dispose(); } catch { }
            try { _socket?.Dispose(); } catch { }
            _stream = null;
            _socket = null;
        }
        _connected = false;
        _joined = false;
    }

    private void Log(string message)
    {
        try { _log?.Info("[twitch-chat] " + message); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _disposeCts.Cancel();
        CloseSocket();
        Thread? thread;
        lock (_gate) thread = _readThread;
        if (thread is { IsAlive: true } && thread != Thread.CurrentThread)
            thread.Join(TimeSpan.FromSeconds(2));
        try { _disposeCts.Dispose(); } catch { }
    }
}
