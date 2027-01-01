using System.Globalization;
using System.Text.Json;

namespace WardrobeBridge.Security;

/// <summary>
/// The pure, testable half of the tablet's Radio app: the station constants, the
/// status-json.xsl parser (now-playing / listeners / bitrate), the playback state machine and
/// the volume clamp. No Dalamud, no NAudio, no ImGui — everything here is unit-tested in
/// WardrobeBridge.Tests, and the game-facing <c>RadioService</c> wires it to the audio output.
/// </summary>
public static class RadioCore
{
    /// <summary>The station the tablet's Radio app plays: the Wardrobe desktop app's Pyre Radio
    /// (Icecast 2.4.4, MP3 320 kbps 44.1 kHz stereo, no auth). A plain GET returns audio/mpeg.</summary>
    public const string StreamUrl = "https://pyre-server.ocelot-pride.ts.net:8443/stream";

    /// <summary>Icecast's status JSON (icestats.source.title etc.) — polled for the now-playing
    /// line, listener count and bitrate. Never send Icy-MetaData: 1 to the stream itself, so the
    /// MP3 bytes stay metadata-free.</summary>
    public const string StatusUrl = "https://pyre-server.ocelot-pride.ts.net:8443/status-json.xsl";

    /// <summary>Id of the Radio home-screen app tile and its screen (see <see cref="RadioGate"/>).</summary>
    public const string AppId = "radio";

    /// <summary>The station name shown on the card (status-json server_name fallback too).</summary>
    public const string StationName = "Pyre Radio";

    public const int SampleRate = 44100;
    public const int Channels = 2;

    /// <summary>Default volume, matching the desktop app's radio player (0.8).</summary>
    public const float DefaultVolume = 0.8f;

    /// <summary>How often the UI polls status-json.xsl for the now-playing line.</summary>
    public static readonly TimeSpan StatusPollInterval = TimeSpan.FromSeconds(12);

    /// <summary>First reconnect delay after a drop; doubles up to <see cref="MaxBackoff"/>.</summary>
    public static readonly TimeSpan InitialBackoff = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);

    /// <summary>Clamps a volume scalar to 0..1, mapping NaN to the default. Input from a config
    /// file or a slider drag is untrusted; the audio instance only accepts 0..1.</summary>
    public static float ClampVolume(float volume)
    {
        if (float.IsNaN(volume)) return DefaultVolume;
        if (volume <= 0f) return 0f;
        if (volume >= 1f) return 1f;
        return volume;
    }

    /// <summary>Reconnect delay for attempt <paramref name="attempt"/> (1-based): 1s, 2s, 4s,
    /// 8s, 16s, then 30s forever. Exponential backoff so a dead station doesn't spin.</summary>
    public static TimeSpan BackoffFor(int attempt)
    {
        if (attempt <= 1) return InitialBackoff;
        var ticks = InitialBackoff.Ticks * (1L << Math.Min(attempt - 1, 20));
        return ticks >= MaxBackoff.Ticks ? MaxBackoff : TimeSpan.FromTicks(ticks);
    }

    /// <summary>Parses the Icecast status JSON. Returns null when the body isn't JSON, has no
    /// icestats, or has no stream title yet — the UI then shows its "—" placeholder.</summary>
    public static RadioNowPlaying? ParseStatus(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json!);
            if (!doc.RootElement.TryGetProperty("icestats", out var stats)) return null;
            if (!stats.TryGetProperty("source", out var sourceEl)) return null;
            // One mount point -> source is an object; several mounts -> an array of objects.
            if (sourceEl.ValueKind == JsonValueKind.Array)
            {
                JsonElement? picked = null;
                foreach (var item in sourceEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    if (picked is null) picked = item;
                    if (item.TryGetProperty("server_name", out var sn) && sn.ValueKind == JsonValueKind.String
                        && string.Equals(sn.GetString(), StationName, StringComparison.OrdinalIgnoreCase))
                    { picked = item; break; }
                }
                if (picked is not { } chosen) return null;
                sourceEl = chosen;
            }
            if (sourceEl.ValueKind != JsonValueKind.Object) return null;

            var title = Str(sourceEl, "title") ?? "";
            var serverName = Str(sourceEl, "server_name");
            var listeners = Int(sourceEl, "listeners");
            var bitrate = Int(sourceEl, "bitrate");
            var sampleRate = Int(sourceEl, "samplerate");

            if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(serverName)
                && listeners is null && bitrate is null)
                return null;

            return new RadioNowPlaying
            {
                Title = title.Trim(),
                StationName = string.IsNullOrWhiteSpace(serverName) ? StationName : serverName!.Trim(),
                Listeners = listeners,
                Bitrate = bitrate,
                SampleRate = sampleRate,
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Str(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static int? Int(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var el)) return null;
        if (el.ValueKind == JsonValueKind.Number)
        {
            if (el.TryGetInt32(out var i)) return i;
            if (el.TryGetDouble(out var d)) return (int)Math.Round(d);
        }
        if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        return null;
    }

    /// <summary>The meta line under the now-playing title: "128 listeners · 320 kbps", or a
    /// graceful subset when the status hasn't loaded yet / has no counts.</summary>
    public static string MetaLine(RadioNowPlaying? np)
    {
        if (np is null) return "";
        var parts = new List<string>(2);
        if (np.Listeners is { } l) parts.Add(l == 1 ? "1 listener" : $"{l} listeners");
        if (np.Bitrate is { } b) parts.Add($"{b} kbps");
        return string.Join(" · ", parts);
    }

    /// <summary>The now-playing title as shown on the card: trimmed, or "—" when unknown/empty.</summary>
    public static string DisplayTitle(RadioNowPlaying? np)
    {
        var t = np?.Title;
        return string.IsNullOrWhiteSpace(t) ? "—" : t!.Trim();
    }
}

/// <summary>One snapshot of the station's status-json.xsl.</summary>
public sealed class RadioNowPlaying
{
    public string Title { get; init; } = "";
    public string StationName { get; init; } = RadioCore.StationName;
    public int? Listeners { get; init; }
    public int? Bitrate { get; init; }
    public int? SampleRate { get; init; }
}

/// <summary>Playback states of the Radio service. Idle is "off"; the state line on the card
/// reads On air (Playing) / Tuning in… (Connecting, Reconnecting) / Off air (Idle) /
/// Could not connect (Stalled/Failed).</summary>
public enum RadioState
{
    Idle = 0,
    Connecting = 1,
    Playing = 2,
    Stalled = 3,
    Reconnecting = 4,
}

/// <summary>
/// The Radio state machine: the allowed transitions between the service's playback states and
/// the user-facing state line. A pure value so the transitions are unit-testable without the
/// game: a bad transition here is a UI that lies about what the stream is doing.
/// </summary>
public sealed class RadioStateMachine
{
    private readonly object _gate = new();
    private RadioState _state = RadioState.Idle;
    private int _attempt;

    public RadioState State
    {
        get { lock (_gate) return _state; }
    }

    /// <summary>Reconnect attempt count since the stream last played (0 when Playing/Idle).</summary>
    public int Attempt
    {
        get { lock (_gate) return _attempt; }
    }

    /// <summary>The user pressed play: Idle → Connecting (and Connecting from any error state is
    /// the same request: start tuning).</summary>
    public RadioState UserPlay()
    {
        lock (_gate)
        {
            _attempt = 0;
            return _state = RadioState.Connecting;
        }
    }

    /// <summary>The user pressed stop: everything → Idle.</summary>
    public RadioState UserStop()
    {
        lock (_gate)
        {
            _attempt = 0;
            return _state = RadioState.Idle;
        }
    }

    /// <summary>The first audio frames reached the output: Connecting/Reconnecting → Playing.
    /// A state that isn't tuning stays where it is (Idle must not jump to Playing on a late
    /// callback after the user pressed stop — that's the "radio comes back after stop" bug).</summary>
    public RadioState StreamPlaying()
    {
        lock (_gate)
        {
            if (_state is RadioState.Connecting or RadioState.Reconnecting or RadioState.Stalled)
            {
                _state = RadioState.Playing;
                _attempt = 0;
            }
            return _state;
        }
    }

    /// <summary>The stream dropped or stalled while tuning/playing: → Stalled (the service then
    /// schedules a reconnect and reports Reconnecting). Ignored when Idle — a drop callback
    /// arriving after stop must not resurrect the radio.</summary>
    public RadioState StreamDropped()
    {
        lock (_gate)
        {
            if (_state is RadioState.Connecting or RadioState.Playing or RadioState.Reconnecting)
                _state = RadioState.Stalled;
            return _state;
        }
    }

    /// <summary>The service started a reconnect attempt: Stalled/Connecting/Reconnecting →
    /// Reconnecting, bumping the backoff attempt count.</summary>
    public RadioState ReconnectScheduled()
    {
        lock (_gate)
        {
            if (_state is RadioState.Stalled or RadioState.Connecting or RadioState.Reconnecting)
            {
                _attempt++;
                _state = RadioState.Reconnecting;
            }
            return _state;
        }
    }

    /// <summary>The user-facing state line on the card. No spinners: a short state word per
    /// state (reduced-motion: no animation).</summary>
    public static string StateLine(RadioState state) => state switch
    {
        RadioState.Playing => "On air",
        RadioState.Connecting => "Tuning in…",
        RadioState.Idle => "Off air",
        RadioState.Stalled => "Could not connect",
        RadioState.Reconnecting => "Tuning in…",
        _ => "Off air",
    };

    /// <summary>True when the state means "audio is meant to be running" (the play button shows
    /// pause and the service should be connecting/playing).</summary>
    public static bool IsActive(RadioState state) => state is not RadioState.Idle;
}
