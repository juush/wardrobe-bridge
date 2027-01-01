using System.Collections.Generic;
using System.Linq;

namespace WardrobeBridge.Security;

/// <summary>One friend of the player: lowercase 'Name@World' key, display name, world, online flag.</summary>
public sealed record FriendEntry(string Key, string Name, string World, bool Online);

/// <summary>
/// Pure cache policy for the friend list read (no game state, fully unit-testable): a
/// <see cref="CacheSeconds"/> TTL on a good read, a short <see cref="FailureRetrySeconds"/>
/// backoff after a read that returned nothing, and the filtering/ordering the picker draws.
///
/// The failure backoff exists because the first read after login / before the client's friend
/// data is loaded comes back EMPTY: pinning that empty result for the whole cache TTL is what
/// left the picker blank for ten minutes while its own text said "tap + again". A failed read
/// now retries a couple of seconds later instead, and the picker's open forces a read at once
/// (<see cref="Invalidate"/>).
/// </summary>
public sealed class FriendListCache
{
    /// <summary>Cache window for a good friend-list read (~10 minutes).</summary>
    public const int CacheSeconds = 600;

    /// <summary>How long an empty/failed read waits before the next attempt.</summary>
    public const int FailureRetrySeconds = 2;

    private readonly object _gate = new();
    private List<FriendEntry> _cache = new();
    private DateTime _lastGoodReadUtc = DateTime.MinValue;
    private DateTime _lastFailedReadUtc = DateTime.MinValue;
    private bool _everFailed;

    /// <summary>Cached friends (may be empty).</summary>
    public IReadOnlyList<FriendEntry> Cached
    {
        get { lock (_gate) return _cache.ToList(); }
    }

    /// <summary>True once a game read has failed or returned nothing (picker shows fallback).</summary>
    public bool Unavailable
    {
        get { lock (_gate) return _everFailed; }
    }

    /// <summary>True while the cache still answers for itself: a good read under the TTL, or a
    /// failed read still inside its retry backoff.</summary>
    public bool IsFresh(DateTime utcNow)
    {
        lock (_gate)
        {
            if ((utcNow - _lastGoodReadUtc).TotalSeconds < CacheSeconds)
                return true;
            return (utcNow - _lastFailedReadUtc).TotalSeconds < FailureRetrySeconds;
        }
    }

    /// <summary>Forgets both the good read and any failure backoff, so the next
    /// <see cref="IsFresh"/> says false and the caller re-reads immediately (picker open).</summary>
    public void Invalidate()
    {
        lock (_gate)
        {
            _lastGoodReadUtc = DateTime.MinValue;
            _lastFailedReadUtc = DateTime.MinValue;
        }
    }

    /// <summary>Applies a game read: a non-empty list refreshes the cache, a null/empty one is a
    /// failure (keeps whatever the cache had and starts the retry backoff — never the TTL).</summary>
    public IReadOnlyList<FriendEntry> Apply(DateTime utcNow, IReadOnlyList<FriendEntry>? fresh)
    {
        lock (_gate)
        {
            if (fresh is { Count: > 0 })
            {
                _cache = fresh.ToList();
                _everFailed = false;
                _lastGoodReadUtc = utcNow;
                _lastFailedReadUtc = DateTime.MinValue;
            }
            else
            {
                _everFailed = true;
                _lastFailedReadUtc = utcNow;
            }
            return _cache.ToList();
        }
    }

    /// <summary>Filters friends by a substring across name/world/key (case-insensitive),
    /// online first, then alphabetical.</summary>
    public static List<FriendEntry> Filter(IReadOnlyList<FriendEntry> friends, string query)
    {
        var q = query.Trim();
        IEnumerable<FriendEntry> source = friends;
        if (q.Length > 0)
            source = source.Where(f => f.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                                       || f.World.Contains(q, StringComparison.OrdinalIgnoreCase)
                                       || f.Key.Contains(q, StringComparison.OrdinalIgnoreCase));
        return source
            .OrderByDescending(f => f.Online)
            .ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>True when the text is a plausible 'Name@World' (used to offer a manual-start row).</summary>
    public static bool LooksLikeNameAtWorld(string text)
    {
        var t = text.Trim();
        var at = t.IndexOf('@');
        return at > 0 && at < t.Length - 1 && !t.Contains(' ');
    }
}
