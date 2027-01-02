using System.Text.Json;

namespace WardrobeBridge.Security;

/// <summary>
/// Persisted sync-pair store: one JSON file in the plugin config directory (mirrors
/// <see cref="OutfitStore"/>'s file layout and hygiene: temp-then-move writes, bounded sizes,
/// normalize-on-load). Holds each peer's <see cref="SyncPairs.PairState"/>, per-peer capability
/// blocks and the peer's in-band identity handle. Pure persistence — no Dalamud — so the xUnit
/// suite drives it directly; the game-facing service layers transitions on top.
/// </summary>
public static class SyncPairStore
{
    public const string FileName = "sync_pairs.json";

    /// <summary>Upper bound on tracked peers (pairs + pending requests). A hostile flood of
    /// incoming requests is refused past this rather than growing the file without bound.</summary>
    public const int MaxPeers = 200;

    /// <summary>Longest peer key kept ("Name@World"; FFXIV names ≤ 30 chars + @ + world).</summary>
    public const int MaxPeerKeyLength = 64;

    /// <summary>Longest peer handle kept (the peer's Wardrobe "@ profile" string from the
    /// envelope payload; unvalidated otherwise — it is display data, not a security key).</summary>
    public const int MaxHandleLength = 40;

    /// <summary>One peer's row.</summary>
    public sealed class Peer
    {
        /// <summary>"name@world" exactly as the messenger keys peers (lowercase key).</summary>
        public string Key { get; set; } = "";
        /// <summary><see cref="SyncPairs.PairState"/>.</summary>
        public int State { get; set; }
        /// <summary>The peer's Wardrobe handle ("@name"), as they sent it in-band.</summary>
        public string? Handle { get; set; }
        /// <summary><see cref="SyncPairs.Blocked"/> flags.</summary>
        public byte Blocked { get; set; }
    }

    private sealed class Document
    {
        public int Version { get; set; } = 1;
        public List<Peer> Peers { get; set; } = new();
    }

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
    };

    /// <summary>Read the persisted rows; an absent/corrupt file reads as empty.</summary>
    public static List<Peer> Load(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir))
            return new List<Peer>();
        try
        {
            var path = Path.Combine(dir, FileName);
            if (!File.Exists(path))
                return new List<Peer>();
            var doc = JsonSerializer.Deserialize<Document>(File.ReadAllText(path), SerializerOptions);
            if (doc?.Peers is null)
                return new List<Peer>();
            var rows = new List<Peer>();
            foreach (var p in doc.Peers)
            {
                var n = Normalize(p);
                if (n is not null) rows.Add(n);
            }
            // Newest last (insertion order); the cap drops nothing silently — the caller refuses
            // NEW peers past MaxPeers, existing rows are always kept.
            return rows;
        }
        catch
        {
            return new List<Peer>();
        }
    }

    /// <summary>Write the rows temp-then-move. False when the directory is unusable.</summary>
    public static bool Save(string? dir, IEnumerable<Peer> peers)
    {
        if (string.IsNullOrWhiteSpace(dir))
            return false;
        try
        {
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, FileName);
            var tmp = path + ".tmp";
            var doc = new Document { Version = 1, Peers = peers.Select(Normalize).Where(p => p is not null).Cast<Peer>().ToList() };
            if (doc.Peers.Count > MaxPeers)
                return false; // never silently truncate persisted state
            File.WriteAllText(tmp, JsonSerializer.Serialize(doc, SerializerOptions));
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Coerce one parsed row, or null when unusable (bad key/state).</summary>
    private static Peer? Normalize(Peer? p)
    {
        if (p is null)
            return null;
        var key = (p.Key ?? "").Trim().ToLowerInvariant();
        if (key.Length == 0 || key.Length > MaxPeerKeyLength || !key.Contains('@'))
            return null;
        var state = p.State;
        if (state < 0 || state > (int)SyncPairs.PairState.Paired)
            return null;
        var handle = p.Handle?.Trim();
        if (handle is { Length: > MaxHandleLength })
            handle = handle[..MaxHandleLength];
        // Keep only known block bits so a hostile/corrupt byte cannot smuggle flags forward
        // (Blocked.ModData is additive: old files without bit 4 read as unblocked).
        var blocked = (byte)(p.Blocked & (byte)SyncPairs.Blocked.All);
        return new Peer { Key = key, State = state, Handle = string.IsNullOrEmpty(handle) ? null : handle, Blocked = blocked };
    }
}
