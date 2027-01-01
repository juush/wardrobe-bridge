using FFXIVClientStructs.FFXIV.Client.UI.Arrays;
using System.Collections.Generic;
using System.Linq;

namespace WardrobeBridge.Security;

/// <summary>
/// Reads the game's friend list (names + online flags) from the client's SocialList ATK arrays
/// and caches it, so the messenger's new-message picker never blocks the draw thread or forces
/// a game-API hit on every open. Refreshes at most once per <see cref="CacheSeconds"/> and only
/// when asked (LazyRefresh). Reading goes through FFXIVClientStructs' RaptureAtkUnitManager
/// singleton; the game populates these arrays when it updates the social window, so the data is
/// whatever the client last knew — good enough for a picker, and the manual Name@World fallback
/// stays available for anyone not on the friends list.
/// Pure-data design: the game-touching part is isolated in <see cref="TryReadGame"/>; everything
/// else (cache age, filtering, parsing) is unit-testable without the game.
/// </summary>
public sealed class FriendListService
{
    /// <summary>Cache window for the friend list read (~10 minutes): reads happen while the
    /// Messages screen draws (cheap, in-process array reads on the draw thread), so by the time
    /// the picker opens the cache is nearly always fresh and no per-open game-API hit happens.</summary>
    public const int CacheSeconds = 600;

    /// <summary>One cached friend: lowercase 'Name@World' key, display name, online flag.</summary>
    public sealed record FriendEntry(string Key, string Name, string World, bool Online);

    private readonly object _gate = new();
    private List<FriendEntry> _cache = new();
    private DateTime _lastReadUtc = DateTime.MinValue;
    private bool _everFailed;

    public FriendListService()
    {
    }

    /// <summary>Cached friends (may be empty). Never throws; never blocks on the game.</summary>
    public IReadOnlyList<FriendEntry> Cached
    {
        get { lock (_gate) return _cache.ToList(); }
    }

    /// <summary>True once a game read has failed or returned nothing (picker shows fallback).</summary>
    public bool Unavailable => _everFailed;

    /// <summary>Forced refresh, ignoring the cache age — used when the picker is (re)opened so a
    /// friend list that became readable (e.g. the user just opened the in-game Social window)
    /// shows up immediately instead of after the cache interval.</summary>
    public IReadOnlyList<FriendEntry> Refresh()
    {
        lock (_gate) _lastReadUtc = DateTime.MinValue;
        return Get();
    }

    /// <summary>Returns cached entries, refreshing in place if the cache is older than
    /// <see cref="CacheSeconds"/>. The refresh itself reads the client's arrays (fast, in-process).</summary>
    public IReadOnlyList<FriendEntry> Get()
    {
        lock (_gate)
        {
            if ((DateTime.UtcNow - _lastReadUtc).TotalSeconds < CacheSeconds)
                return _cache.ToList();
        }
        var fresh = TryReadGame();
        lock (_gate)
        {
            _lastReadUtc = DateTime.UtcNow;
            if (fresh is { Count: > 0 })
            {
                _cache = fresh;
                _everFailed = false;
            }
            else
            {
                _everFailed = true; // keep whatever the cache had; picker offers manual fallback
            }
            return _cache.ToList();
        }
    }

    /// <summary>Filters cached friends by a substring across name/world (case-insensitive),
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

    /// <summary>Reads the friend list from the game's SocialList arrays. Isolated so failures
    /// (wrong client state, binding changes) degrade to the manual-entry fallback.</summary>
    private unsafe List<FriendEntry>? TryReadGame()
    {
        try
        {
            var stringArray = SocialListStringArray.Instance();
            var numberArray = SocialListNumberArray.Instance();
            if (stringArray is null || numberArray is null)
                return null;

            // Layout per client: number array holds one entry block per friend slot with an
            // online/status field; string array holds the full 'Name@World' labels.
            var labels = ReadLabels(stringArray);
            var online = ReadOnlineFlags(numberArray);
            if (labels.Count == 0)
                return null;

            var result = new List<FriendEntry>(labels.Count);
            for (var i = 0; i < labels.Count; i++)
            {
                var label = labels[i].Trim();
                if (label.Length == 0)
                    continue;
                var at = label.LastIndexOf('@');
                if (at <= 0 || at >= label.Length - 1)
                    continue; // skip malformed rows rather than guessing
                var name = label[..at].Trim();
                var world = label[(at + 1)..].Trim();
                var isOnline = i < online.Count && online[i];
                result.Add(new FriendEntry(
                    Key: $"{name}@{world}".ToLowerInvariant(),
                    Name: name,
                    World: world,
                    Online: isOnline));
            }
            // Online-first, alphabetical — matches the picker's Filter ordering for consistency.
            return Filter(result, string.Empty);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Extracts 'Name@World' labels from the SocialList string array, skipping UI junk.</summary>
    private static unsafe List<string> ReadLabels(SocialListStringArray* array)
    {
        var result = new List<string>(200);
        var friends = array->Friends;
        for (var i = 0; i < friends.Length; i++)
        {
            var name = friends[i].PlayerName.ToString();
            if (string.IsNullOrWhiteSpace(name))
                continue;
            result.Add(name);
        }
        return result;
    }

    /// <summary>Extracts per-slot online flags from the SocialList number array (StatusIconId != 0).</summary>
    private static unsafe List<bool> ReadOnlineFlags(SocialListNumberArray* array)
    {
        var result = new List<bool>(200);
        var players = array->Players;
        for (var i = 0; i < players.Length; i++)
            result.Add(players[i].StatusIconId != 0);
        return result;
    }
}
