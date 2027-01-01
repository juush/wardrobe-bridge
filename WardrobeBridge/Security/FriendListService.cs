using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Info;

namespace WardrobeBridge.Security;

/// <summary>
/// Reads the game's friend list (names, worlds, online flags) from the client's live friend-list
/// info proxy (<see cref="AgentFriendlist"/> → <see cref="InfoProxyFriendList"/>) and caches it.
///
/// The proxy is the client's own friend model: the server fills it at login and keeps it current
/// for the session, whether or not the in-game Friends window has ever been opened. The ATK
/// "<c>SocialList</c>" arrays this used to read are a UI-bound copy that only exists while that
/// window updates (often empty), and their <c>PlayerName</c> labels are not 'Name@World' — so the
/// picker came up empty. Every other Dalamud friend-list consumer reads this proxy.
///
/// The cache policy (TTL, short retry after an empty read, filtering) is the pure
/// <see cref="FriendListCache"/>; the game-touching part is isolated in <see cref="TryReadGame"/>.
/// </summary>
public sealed class FriendListService
{
    private readonly FriendListCache _cache = new();

    /// <summary>Cached friends (may be empty).</summary>
    public IReadOnlyList<FriendEntry> Cached => _cache.Cached;

    /// <summary>True once a game read has failed or returned nothing (picker shows fallback).</summary>
    public bool Unavailable => _cache.Unavailable;

    /// <summary>Forced refresh, ignoring the cache age — the picker (re)opening asks for one so a
    /// friend list that became readable since the last read shows up immediately.</summary>
    public IReadOnlyList<FriendEntry> Refresh()
    {
        _cache.Invalidate();
        return Get();
    }

    /// <summary>Returns cached entries, re-reading the game when the cache is stale. The read is
    /// in-process array access (fast, on the draw thread).</summary>
    public IReadOnlyList<FriendEntry> Get()
    {
        var now = DateTime.UtcNow;
        if (_cache.IsFresh(now))
            return _cache.Cached;
        return _cache.Apply(now, TryReadGame());
    }

    /// <summary>Filters friends by a substring across name/world/key, online first, then alphabetical.</summary>
    public static List<FriendEntry> Filter(IReadOnlyList<FriendEntry> friends, string query)
        => FriendListCache.Filter(friends, query);

    /// <summary>True when the text is a plausible 'Name@World' (used to offer a manual-start row).</summary>
    public static bool LooksLikeNameAtWorld(string text)
        => FriendListCache.LooksLikeNameAtWorld(text);

    /// <summary>Reads the friend list from the client's friend-list info proxy. Isolated so failures
    /// (not logged in, null proxy, binding changes) degrade to the manual-entry fallback.</summary>
    private static unsafe List<FriendEntry>? TryReadGame()
    {
        try
        {
            var agent = AgentFriendlist.Instance();
            if (agent is null)
                return null;
            var proxy = agent->InfoProxy;
            if (proxy is null)
                return null;
            var entries = ((InfoProxyCommonList*)proxy)->CharDataSpan;
            if (entries.IsEmpty)
                return null;

            var worldNames = ReadWorldNames(entries);
            var result = new List<FriendEntry>(entries.Length);
            foreach (ref readonly var entry in entries)
            {
                if (entry.ContentId == 0)
                    continue; // empty slot
                var name = entry.NameString.Trim();
                if (name.Length == 0)
                    continue;
                var worldId = entry.CurrentWorld != 0 ? entry.CurrentWorld : entry.HomeWorld;
                if (worldId == 0)
                    continue;
                if (!worldNames.TryGetValue(worldId, out var world) || string.IsNullOrWhiteSpace(world))
                    continue; // no world name -> cannot key 'Name@World'
                result.Add(new FriendEntry(
                    Key: $"{name}@{world}".ToLowerInvariant(),
                    Name: name,
                    World: world,
                    Online: entry.State != InfoProxyCommonList.CharacterData.OnlineStatus.Offline));
            }
            // Online-first, alphabetical — matches the picker's Filter ordering for consistency.
            return result.Count == 0 ? null : FriendListCache.Filter(result, string.Empty);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>World id → display name for every world the proxy's entries point at, resolved
    /// once per read from Lumina's World sheet (the proxy stores ids, not names).</summary>
    private static unsafe Dictionary<ushort, string> ReadWorldNames(ReadOnlySpan<InfoProxyCommonList.CharacterData> entries)
    {
        var result = new Dictionary<ushort, string>();
        var sheet = Plugin.DataManager.Excel.GetSheet<Lumina.Excel.Sheets.World>();
        foreach (ref readonly var entry in entries)
        {
            var id = entry.CurrentWorld != 0 ? entry.CurrentWorld : entry.HomeWorld;
            if (id == 0 || result.ContainsKey(id))
                continue;
            if (sheet.TryGetRow(id, out var row))
                result[id] = row.Name.ExtractText();
        }
        return result;
    }
}
