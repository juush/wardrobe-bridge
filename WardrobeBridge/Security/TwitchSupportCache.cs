using System.Collections.Concurrent;

namespace WardrobeBridge.Security;

/// <summary>
/// TTL cache for the anonymous Twitch support-link lookups: a success is kept for 6 h, a
/// failure for 5 min (a transient network blip must not stick for hours, and hammering GQL on
/// every draw is not an option). Bounded to a small dictionary keyed by the lower-case login.
///
/// Pure bookkeeping (no network): the caller checks <see cref="TryGet"/> and, on a miss, runs
/// the <see cref="TwitchGqlClient"/> and hands the outcome to <see cref="Put"/>.
/// </summary>
public sealed class TwitchSupportCache
{
    /// <summary>A success stays for 6 hours.</summary>
    public static readonly TimeSpan SuccessTtl = TimeSpan.FromHours(6);

    /// <summary>A failure stays for 5 minutes.</summary>
    public static readonly TimeSpan FailureTtl = TimeSpan.FromMinutes(5);

    /// <summary>Cap on cached channels (oldest entries are evicted beyond this).</summary>
    public const int MaxEntries = 64;

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly TimeSpan _successTtl;
    private readonly TimeSpan _failureTtl;
    private readonly Func<long> _nowMs;

    public TwitchSupportCache(TimeSpan? successTtl = null, TimeSpan? failureTtl = null, Func<long>? nowMs = null)
    {
        _successTtl = successTtl ?? SuccessTtl;
        _failureTtl = failureTtl ?? FailureTtl;
        _nowMs = nowMs ?? (() => Environment.TickCount64);
    }

    /// <summary>Look one login up. False when absent or expired (the caller then runs the
    /// client).</summary>
    public bool TryGet(string? channelLogin, out TwitchSupportResult? result)
    {
        result = null;
        var key = Key(channelLogin);
        if (key is null) return false;
        if (!_entries.TryGetValue(key, out var entry)) return false;
        if (_nowMs() >= entry.ExpiresAtMs)
        {
            _entries.TryRemove(key, out _);
            return false;
        }
        result = entry.Result;
        return true;
    }

    /// <summary>Store an outcome: success → success TTL, failure → short failure TTL.</summary>
    public void Put(string? channelLogin, TwitchSupportResult result)
    {
        var key = Key(channelLogin);
        if (key is null || result is null) return;
        var ttl = result.Ok ? _successTtl : _failureTtl;
        _entries[key] = new Entry(result, _nowMs() + (long)Math.Max(0, ttl.TotalMilliseconds));
        Trim();
    }

    /// <summary>Drop one channel (a fresh resolve should re-fetch).</summary>
    public void Invalidate(string? channelLogin)
    {
        var key = Key(channelLogin);
        if (key is not null) _entries.TryRemove(key, out _);
    }

    /// <summary>Number of live entries (diagnostics/tests).</summary>
    public int Count => _entries.Count;

    private void Trim()
    {
        if (_entries.Count <= MaxEntries) return;
        // Evict the entry that expires soonest until we are back under the cap.
        var ordered = _entries.ToArray();
        Array.Sort(ordered, (a, b) => a.Value.ExpiresAtMs.CompareTo(b.Value.ExpiresAtMs));
        var remove = ordered.Length - MaxEntries;
        for (var i = 0; i < remove; i++) _entries.TryRemove(ordered[i].Key, out _);
    }

    private static string? Key(string? login)
    {
        if (string.IsNullOrWhiteSpace(login)) return null;
        return login!.Trim().TrimStart('#').ToLowerInvariant();
    }

    private readonly record struct Entry(TwitchSupportResult Result, long ExpiresAtMs);
}
