using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Newtonsoft.Json.Linq;
using WardrobeBridge.Security;

namespace WardrobeBridge;

/// <summary>
/// Access to the Glamourer plugin's IPC API (https://github.com/Ottermandias/Glamourer).
/// Apply/Revert go through the official Glamourer.Api package's subscriber classes (compiler-
/// checked signatures); GetState uses a raw IPC label with the (int, uint) tuple return.
///
/// HTTP requests are handled on thread-pool threads, while Dalamud's ObjectTable (and the plugins'
/// IPC endpoints) may only be touched on the game's framework thread, so every call here hops
/// there via <see cref="IFramework.RunOnFrameworkThread{T}(Func{T})"/>.
///
/// Threading contract (0.1.56):
///  - No path here blocks a thread-pool thread on the framework queue (`GetAwaiter().GetResult()`
///    on a framework hop was the cause of /status + /job timing out while a capture ran). All
///    hops are awaited asynchronously.
///  - Every hop is bounded by the hop timeout so a wedged framework queue surfaces as a
///    clean error instead of hanging the request forever.
///  - Public Glamourer work is serialised through a <see cref="SemaphoreSlim"/> so overlapping
///    requests (a capture racing the app's polls) queue behind one another instead of piling
///    hops onto the framework queue.
///  - Availability / character name are mirrored into <see cref="StatusCache"/> opportunistically
///    (after every Glamourer operation, and by the status timer) so /status + /job never need a
///    live framework hop of their own.
/// </summary>
public sealed class Glamourer : IDisposable
{
    private const string GetStateLabel = "Glamourer.GetState";
    private const string ApiVersionLabel = "Glamourer.ApiVersion.V2";

    /// <summary>How long a single framework hop may wait before the caller gets a clean error.</summary>
    private static readonly TimeSpan HopTimeout = TimeSpan.FromSeconds(3);

    /// <summary>How long a caller waits for the serialisation gate before being told "busy".</summary>
    private static readonly TimeSpan GateTimeout = TimeSpan.FromSeconds(10);

    private readonly IObjectTable _objects;
    private readonly IFramework _framework;
    private readonly IPluginLog _log;
    private readonly IDalamudPluginInterface _pi;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Last known availability / character name, served synchronously to /status + /job.</summary>
    public GlamourerStatusCache StatusCache { get; } = new();

    /// <summary>The guard view (tests / diagnostics): true while a Glamourer operation is running.</summary>
    public bool IsBusy => _gate.CurrentCount == 0;

    public Glamourer(IDalamudPluginInterface pi, IObjectTable objects, IFramework framework, IPluginLog log)
    {
        _pi = pi;
        _objects = objects;
        _framework = framework;
        _log = log;
    }

    /// <summary>
    /// Await a framework-thread hop without blocking the calling thread. `func` must not block.
    /// Returns default(T) on timeout so callers can map it to a clean error.
    /// </summary>
    private async Task<(bool Ok, T? Value)> OnMainAsync<T>(Func<T> func, CancellationToken ct = default)
    {
        try
        {
            var task = _framework.RunOnFrameworkThread(func);
            var value = await task.WaitAsync(HopTimeout, ct).ConfigureAwait(false);
            return (true, value);
        }
        catch (TimeoutException)
        {
            _log.Warning("Atelier: framework hop timed out (game thread busy?)");
            return (false, default);
        }
        catch (OperationCanceledException)
        {
            return (false, default);
        }
    }

    /// <summary>Take the serialisation gate so overlapping Glamourer work cannot multiply hops.</summary>
    private async Task<IDisposable?> EnterGateAsync(CancellationToken ct)
    {
        if (!await _gate.WaitAsync(GateTimeout, ct).ConfigureAwait(false))
            return null;
        return new Releaser(_gate);
    }

    private sealed class Releaser : IDisposable
    {
        private readonly SemaphoreSlim _gate;
        private bool _released;
        public Releaser(SemaphoreSlim gate) => _gate = gate;
        public void Dispose()
        {
            if (_released) return;
            _released = true;
            _gate.Release();
        }
    }

    /// <summary>
    /// Availability + character name in ONE framework hop (the double-hop the old
    /// IsAvailable/CharacterName properties did per /glamourer/state call is gone).
    /// Updates <see cref="StatusCache"/> as a side effect.
    /// </summary>
    private async Task<(bool Available, string? Character, bool TimedOut)> ProbeAsync(CancellationToken ct = default)
    {
        (bool Ok, (bool Available, string? Character) Value) hop;
        try
        {
            hop = await OnMainAsync<(bool Available, string? Character)>(() =>
            {
                bool available;
                try
                {
                    var sub = _pi.GetIpcSubscriber<(int, int)>(ApiVersionLabel);
                    var (major, _) = sub.InvokeFunc();
                    available = major != -1;
                }
                catch
                {
                    available = false;
                }
                string? name = null;
                try { name = _objects.LocalPlayer?.Name.TextValue; }
                catch { /* not in game */ }
                return ((bool Available, string? Character))(available, name);
            }, ct).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _log.Warning(e, "Atelier: Glamourer availability probe failed");
            hop = (false, ((bool Available, string? Character))default);
        }

        if (!hop.Ok)
            return (false, null, true);

        StatusCache.UpdateAvailability(hop.Value.Available, hop.Value.Character);
        return (hop.Value.Available, hop.Value.Character, false);
    }

    /// <summary>
    /// Availability + character only (one hop). Used by the slow refresh timer, never by an HTTP
    /// request path. Returns the cached value when the gate is busy so the timer never stacks a
    /// probe behind an in-flight capture.
    /// </summary>
    public async Task<bool> RefreshStatusAsync(CancellationToken ct = default)
    {
        using var lease = await EnterGateAsync(ct).ConfigureAwait(false);
        if (lease is null)
            return StatusCache.Available;
        var (available, _, _) = await ProbeAsync(ct).ConfigureAwait(false);
        return available;
    }

    /// <summary>
    /// The current Glamourer state of the local player as a JSON object, or null when Glamourer is
    /// not available / no character is logged in / Glamourer has no state for the player.
    ///
    /// ONE framework hop for availability + character + GetState — maps a failed probe to
    /// `available=false` instead of a separate IsAvailable round-trip. The game-thread lambda is
    /// kept small (no logging, no allocation-heavy work) so a busy game frame cannot turn this
    /// into the bottleneck it used to be.
    /// </summary>
    public async Task<(bool Available, string? Character, string? Error, JObject? State)> CurrentStateAsync(CancellationToken ct = default)
    {
        using var lease = await EnterGateAsync(ct).ConfigureAwait(false);
        if (lease is null)
            return (StatusCache.Available, StatusCache.Character, "Glamourer call timed out (busy).", null);

        try
        {
            var hop = await OnMainAsync<StateResult>(() =>
            {
                var available = false;
                try
                {
                    var ver = _pi.GetIpcSubscriber<(int, int)>(ApiVersionLabel);
                    var (major, _) = ver.InvokeFunc();
                    available = major != -1;
                }
                catch
                {
                    // Glamourer not loaded: IPC endpoint missing.
                }

                var player = _objects.LocalPlayer;
                var name = player?.Name.TextValue;
                if (!available)
                    return new StateResult(false, name, "Glamourer is not available.", 0, null);
                if (player is null)
                    return new StateResult(true, name, "No character is logged in.", 0, null);

                var sub = _pi.GetIpcSubscriber<int, uint, (int Ec, JObject? State)>(GetStateLabel);
                var (ec, state) = sub.InvokeFunc(player.ObjectIndex, 0u);
                // GlamourerApiEc: 0 = Success, 2 = ActorNotFound, 6 = InvalidKey.
                // Error text is mapped host-side (ErrorFor) after the hop returns.
                return new StateResult(true, name, null, ec, state);

            }, ct).ConfigureAwait(false);

            if (!hop.Ok)
                return (false, StatusCache.Character, "Glamourer did not answer (game thread busy).", null);

            var r = hop.Value;
            StatusCache.UpdateAvailability(r.Available, r.Character);

            // Availability / login problems are self-describing; an IPC error code is mapped
            // host-side here, off the game thread, so the game-thread lambda stays light.
            var error = r.Error;
            if (error is null)
            {
                if (r.ErrorCode != 0 || r.State is null)
                {
                    var mapped = r.ErrorCode == 0 ? null : ErrorFor(r.ErrorCode);
                    error = mapped is null
                        ? $"Glamourer returned error {r.ErrorCode} with no state."
                        : $"Glamourer returned {mapped}.";
                }
            }
            return (r.Available, r.Character, error, r.State);
        }
        catch (Exception e)
        {
            _log.Warning(e, "Atelier: Glamourer GetState failed");
            return (true, StatusCache.Character, $"Glamourer GetState failed: {e.Message}", null);
        }
    }

    /// <summary>Result of a single framework hop: availability + character + state.</summary>
    private readonly record struct StateResult(bool Available, string? Character, string? Error, int ErrorCode, JObject? State);

    /// <summary>Map a GlamourerApiEc return code to the error text the HTTP layer reports.</summary>
    internal static string? ErrorFor(int ec) => ec switch
    {
        0 => null,
        1 => "NothingDone",              // nothing changed (e.g. empty state applied)
        2 => "ActorNotFound",            // no character is logged in / invalid object index
        3 => "ActorNotHuman",
        4 => "DesignNotFound",
        5 => "ItemInvalid",
        6 => "InvalidKey",
        7 => "InvalidState",
        8 => "CouldNotParse",
        _ => $"error {ec}",
    };

    /// <summary>
    /// Apply a raw Glamourer design/state JSON to the local player. `state` is the payload the
    /// app captured from <see cref="CurrentStateAsync"/> (and possibly edited); `lock` decides
    /// whether Glamourer locks the resulting state against further game updates.
    ///
    /// Uses the official Glamourer.Api package's subscriber so the signature is compiler-checked:
    /// v2 IPC is ApplyState.Invoke(JObject design, int objectIndex, uint key, ApplyFlag flags) —
    /// design FIRST, then the object index.
    /// `revert` is accepted for call-site compatibility; v2 expresses revert via RevertState.
    /// </summary>
    public async Task<(string? Error, bool Ok, bool Available)> ApplyStateAsync(JObject state, bool lockState = false, bool revert = false, CancellationToken ct = default)
    {
        _ = revert;
        using var lease = await EnterGateAsync(ct).ConfigureAwait(false);
        if (lease is null)
            return ("Glamourer call timed out (busy).", false, StatusCache.Available);

        var (available, _, timedOut) = await ProbeAsync(ct).ConfigureAwait(false);
        if (timedOut)
            return ("Glamourer did not answer (game thread busy).", false, false);
        if (!available)
            return ("Glamourer is not available.", false, false);

        try
        {
            var hop = await OnMainAsync<(string? Error, bool Ok)>(() =>
            {
                var player = _objects.LocalPlayer;
                if (player is null)
                    return ("No character is logged in.", false);
                var idx = player.ObjectIndex;

                // Once = one-shot apply without registering the state in Glamourer's automation.
                // Equipment | Customization select WHAT gets applied — without them Glamourer
                // performs no manipulation at all (Success + zero change, observed live). We send
                // the full design (both categories) and only add Lock when the caller pins it.
                var flags = global::Glamourer.Api.Enums.ApplyFlag.Once
                    | global::Glamourer.Api.Enums.ApplyFlag.Equipment
                    | global::Glamourer.Api.Enums.ApplyFlag.Customization;
                if (lockState)
                    flags |= global::Glamourer.Api.Enums.ApplyFlag.Lock;
                var sub = new global::Glamourer.Api.IpcSubscribers.ApplyState(_pi);
                var ec = (int)sub.Invoke(state, idx, 0u, flags);
                var err = ErrorFor(ec);
                return (err is null ? null : $"Glamourer returned {err}.", err is null);
            }, ct).ConfigureAwait(false);

            if (!hop.Ok)
                return ("Glamourer did not answer (game thread busy).", false, true);
            return (hop.Value.Error, hop.Value.Ok, true);
        }
        catch (Exception e)
        {
            _log.Warning(e, "Atelier: Glamourer ApplyState failed");
            return ($"Glamourer ApplyState failed: {e.Message}", false, true);
        }
    }

    /// <summary>Revert the local player's Glamourer state back to the game's own gear.</summary>
    public async Task<(string? Error, bool Ok, bool Available)> RevertStateAsync(CancellationToken ct = default)
    {
        using var lease = await EnterGateAsync(ct).ConfigureAwait(false);
        if (lease is null)
            return ("Glamourer call timed out (busy).", false, StatusCache.Available);

        var (available, _, timedOut) = await ProbeAsync(ct).ConfigureAwait(false);
        if (timedOut)
            return ("Glamourer did not answer (game thread busy).", false, false);
        if (!available)
            return ("Glamourer is not available.", false, false);

        try
        {
            var hop = await OnMainAsync<(string? Error, bool Ok)>(() =>
            {
                var player = _objects.LocalPlayer;
                if (player is null)
                    return ("No character is logged in.", false);
                var sub = new global::Glamourer.Api.IpcSubscribers.RevertState(_pi);
                var ec = (int)sub.Invoke(player.ObjectIndex, 0u, (global::Glamourer.Api.Enums.ApplyFlag)0);
                var err = ErrorFor(ec);
                return (err is null ? null : $"Glamourer returned {err}.", err is null);
            }, ct).ConfigureAwait(false);

            if (!hop.Ok)
                return ("Glamourer did not answer (game thread busy).", false, true);
            return (hop.Value.Error, hop.Value.Ok, true);
        }
        catch (Exception e)
        {
            _log.Warning(e, "Atelier: Glamourer RevertState failed");
            return ($"Glamourer RevertState failed: {e.Message}", false, true);
        }
    }

    // ── change notifications (live mirror capture trigger) ─────────────────────────────────

    private global::Glamourer.Api.Helpers.EventSubscriber<nint>? _stateChangedSub;
    private bool _stateChangedSubscribed;

    /// <summary>Raised on the framework thread whenever Glamourer reports a state change for
    /// the local player. The live-mirror capture tick listens (debounce/quiet period lives
    /// there). Subscribing is best-effort: an IPC label mismatch or a missing Glamourer leaves
    /// the mirror on its framework-tick hash poll (still correct, just less immediate).</summary>
    public event Action? StateChanged;

    /// <summary>Subscribe to Glamourer's StateChanged event (idempotent). Call once at startup;
    /// failures are swallowed and logged.</summary>
    public void SubscribeStateChanged()
    {
        if (_stateChangedSubscribed) return;
        try
        {
            _stateChangedSub = global::Glamourer.Api.IpcSubscribers.StateChanged.Subscriber(_pi, OnGlamourerStateChanged);
            _stateChangedSubscribed = true;
        }
        catch (Exception e)
        {
            _log.Warning(e, "Atelier: Glamourer StateChanged subscribe failed (mirror falls back to poll)");
        }
    }

    private void OnGlamourerStateChanged(nint address)
    {
        try
        {
            // Only the local player's own object: other actors' glamour changes are noise.
            var player = _objects.LocalPlayer;
            if (player is null || address != player.Address) return;
            StateChanged?.Invoke();
        }
        catch
        {
            // Never let an IPC callback throw into Glamourer.
        }
    }

    public void Dispose()
    {
        try { _stateChangedSub?.Dispose(); } catch { /* IPC gone */ }
        _gate.Dispose();
    }
}
