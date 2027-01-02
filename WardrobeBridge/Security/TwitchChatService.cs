using Dalamud.Plugin.Services;

namespace WardrobeBridge.Security;

/// <summary>
/// The TV tablet's Overture Twitch CHAT facade: the screen calls <see cref="Join"/> with the
/// channel login and <see cref="Snapshot"/> once a frame; the service owns the anonymous IRC
/// connection (<see cref="TwitchChatClient"/>) and keeps the ring buffer. This is the one
/// object the Twitch screen is handed for chat, so the UI never sees the socket or the threads.
///
/// Anonymous read only: no OAuth, no sending, no history before the join. Third-party emotes
/// (7TV/BTTV/FFZ) are not fetched in this slice — the text is rendered plain (follow-up).
/// </summary>
internal sealed class TwitchChatService : IDisposable
{
    private readonly TwitchChatClient _client;
    private readonly IPluginLog? _log;
    private readonly object _gate = new();
    private string? _channel;
    private bool _disposed;

    public TwitchChatService(IPluginLog? log = null)
    {
        _log = log;
        _client = new TwitchChatClient(log);
    }

    /// <summary>The channel currently joined (lower-case login), or null.</summary>
    public string? Channel
    {
        get { lock (_gate) return _channel; }
    }

    /// <summary>True when the socket is connected and the JOIN was confirmed.</summary>
    public bool IsConnected => _client.IsConnected && _client.IsJoined;

    /// <summary>Total lines received since construction (diagnostics).</summary>
    public long TotalLines => _client.TotalLines;

    /// <summary>Join a channel (leaves the previous one first). Idempotent for the same login.
    /// The connection work runs on the client's own background thread.</summary>
    public void Join(string channelLogin)
    {
        if (_disposed) return;
        var login = Normalize(channelLogin);
        if (login is null) return;
        lock (_gate)
        {
            if (string.Equals(_channel, login, StringComparison.Ordinal)) return;
            _channel = login;
        }
        try
        {
            Log($"twitch-chat: joining #{login}");
            _client.Join(login);
        }
        catch (Exception e)
        {
            Log($"twitch-chat: join threw: {e.Message}");
        }
    }

    /// <summary>Leave the current channel and close the socket (the ring keeps the last lines
    /// until the next Join clears them).</summary>
    public void Leave()
    {
        lock (_gate)
        {
            if (_channel is null) return;
            _channel = null;
        }
        try { _client.Leave(); } catch { }
    }

    /// <summary>Snapshot the recent chat lines (oldest → newest, at most
    /// <see cref="TwitchChatClient.RingCapacity"/>). Copied off the ring under its own lock, so
    /// the UI can hold it across the frame.</summary>
    public TwitchChatClient.Entry[] Snapshot() => _client.Snapshot();

    /// <summary>The scrollback capacity (for the UI's layout maths).</summary>
    public int Capacity => TwitchChatClient.RingCapacity;

    private static string? Normalize(string? login)
    {
        if (string.IsNullOrWhiteSpace(login)) return null;
        var t = login!.Trim().TrimStart('#').ToLowerInvariant();
        foreach (var c in t)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c == '_')) return null;
        }
        return t.Length == 0 ? null : t;
    }

    private void Log(string message)
    {
        try { _log?.Info(message); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _client.Dispose(); } catch { }
    }
}
