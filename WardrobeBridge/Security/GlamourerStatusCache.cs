using System.Threading;

namespace WardrobeBridge.Security;

/// <summary>
/// Thread-safe cache for the values GET /status and GET /job report about Glamourer.
///
/// Background (bug fixed in 0.1.56): every /status poll used to do a live Glamourer IPC round-trip
/// on the game's framework thread. While a capture was in flight the framework queue backed up and
/// /status + /job timed out alongside it. The routes now serve these cached values synchronously —
/// they are only refreshed opportunistically (by the Glamourer paths themselves, or by the http
/// bridge's slow refresh timer) and never on the request thread.
///
/// Factored out of HttpBridge so the behaviour is unit-testable offline (no Dalamud).
/// </summary>
public sealed class GlamourerStatusCache
{
    private readonly object _gate = new();

    private bool _available;
    private bool _hasSnapshot;
    private DateTime _updatedUtc;
    private string? _character;

    /// <summary>True when Glamourer was available at the last refresh (false before the first one).</summary>
    public bool Available
    {
        get { lock (_gate) return _available; }
    }

    /// <summary>Character name at the last refresh, or null when not in game / unknown.</summary>
    public string? Character
    {
        get { lock (_gate) return _character; }
    }

    /// <summary>Whether any refresh has landed yet (false until the first tick/call).</summary>
    public bool HasSnapshot
    {
        get { lock (_gate) return _hasSnapshot; }
    }

    /// <summary>UTC time of the last refresh, default(DateTime) before the first one.</summary>
    public DateTime UpdatedUtc
    {
        get { lock (_gate) return _updatedUtc; }
    }

    /// <summary>
    /// Record a fresh availability observation. `character` is only overwritten when non-null so
    /// an unavailable poll does not erase the name the last good one knew about.
    /// </summary>
    public void UpdateAvailability(bool available, string? character = null)
    {
        lock (_gate)
        {
            _available = available;
            _hasSnapshot = true;
            _updatedUtc = DateTime.UtcNow;
            if (character is not null)
                _character = character;
        }
    }

    /// <summary>Record the character name without touching availability.</summary>
    public void UpdateCharacter(string? character)
    {
        lock (_gate)
        {
            if (character is null)
                return;
            _character = character;
            _updatedUtc = DateTime.UtcNow;
        }
    }

    /// <summary>True when the cache is older than `maxAge` (or has never been filled).</summary>
    public bool IsStale(DateTime utcNow, TimeSpan maxAge)
    {
        lock (_gate)
        {
            if (!_hasSnapshot)
                return true;
            return utcNow - _updatedUtc >= maxAge;
        }
    }

    /// <summary>
    /// Claim the right to refresh: returns true when the caller should perform the refresh (stale
    /// and nobody else is refreshing). The claim is cleared by <see cref="ReleaseRefresh"/> —
    /// callers must always call it (try/finally).
    /// </summary>
    public bool TryBeginRefresh(DateTime utcNow, TimeSpan maxAge)
    {
        lock (_gate)
        {
            if (_refreshing)
                return false;
            if (_hasSnapshot && utcNow - _updatedUtc < maxAge)
                return false;
            _refreshing = true;
            return true;
        }
    }

    /// <summary>Release a claim taken by <see cref="TryBeginRefresh"/>.</summary>
    public void ReleaseRefresh()
    {
        lock (_gate)
        {
            _refreshing = false;
        }
    }

    private bool _refreshing;
}

/// <summary>
/// Serialises Glamourer work so overlapping requests (e.g. a capture racing a poll) queue behind
/// one another instead of multiplying framework-thread hops. A refused guard (already busy) is
/// reported to the caller so it can answer "busy" without touching the game thread at all.
/// </summary>
public sealed class GlamourerWorkGuard : IDisposable
{
    private int _busy;

    /// <summary>True while a guarded Glamourer operation is in flight.</summary>
    public bool IsBusy => Volatile.Read(ref _busy) != 0;

    /// <summary>
    /// Try to claim the guard without waiting. Returns null when another Glamourer operation is
    /// already running (the caller should reply 409/busy or fall back to the cached status).
    /// </summary>
    public IDisposable? TryEnter()
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            return null;
        return this;
    }

    /// <summary>
    /// Acquire the guard, waiting up to `timeout` for a concurrent operation to finish. Returns
    /// null on timeout.
    /// </summary>
    public async Task<IDisposable?> EnterAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            var claim = TryEnter();
            if (claim is not null)
                return claim;
            if (DateTime.UtcNow >= deadline)
                return null;
            try
            {
                await Task.Delay(15, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
        }
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _busy, 0);
    }
}
