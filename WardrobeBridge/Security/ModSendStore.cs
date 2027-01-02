namespace WardrobeBridge.Security;

/// <summary>
/// Sender-side memory for the "send a mod to a friend" flow: the exported file index of the
/// mod currently offered to each peer. The control plane (sync.tx.offer) carries only the
/// summary; the file list travels over the relay data plane, and the app's sender asks the
/// plugin's <c>GET /sync/modfile?mod=&lt;dir&gt;&amp;hash=&lt;sha&gt;</c> for the bytes. That
/// route resolves a hash through this store — nothing on disk is ever read by path from a
/// request, only hashes the exporter actually offered.
///
/// Invariants: one entry per peer (a new offer replaces the previous one); an entry is
/// dropped when the offer is acknowledged, cancelled, declined or times out. Pure BCL, no
/// Dalamud: xUnit drives it and the messenger owns the instance.
/// </summary>
public sealed class ModSendStore
{
    /// <summary>The exported index for one outgoing offer: the mod folder's display name (the
    /// folder's leaf name, the <c>mod=</c> query value), the manifest summary and the hash ->
    /// on-disk path map.</summary>
    public sealed class Entry
    {
        public string Peer { get; init; } = "";
        public string TxId { get; init; } = "";
        public string FolderName { get; init; } = "";
        public string Name { get; init; } = "";
        public string Author { get; init; } = "";
        public int Files { get; init; }
        public long Bytes { get; init; }
        /// <summary>hash → absolute path on disk (the exporter's <see cref="ModFolderExporter.ExportedFile"/>).</summary>
        public IReadOnlyDictionary<string, string> PathByHash { get; init; } = new Dictionary<string, string>();
        /// <summary>hash → forward-slash game path (the manifest's GamePath for that file).</summary>
        public IReadOnlyDictionary<string, string> GamePaths { get; init; } = new Dictionary<string, string>();
    }

    private readonly Dictionary<string, Entry> _byPeer = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    /// <summary>Remember the index of the offer just made to <paramref name="peer"/>.</summary>
    public void Put(Entry entry)
    {
        lock (_gate)
            _byPeer[entry.Peer] = entry;
    }

    /// <summary>The current outgoing offer for a peer (null when none).</summary>
    public Entry? ForPeer(string peer)
    {
        lock (_gate)
            return _byPeer.TryGetValue(peer, out var e) ? e : null;
    }

    /// <summary>The current outgoing entry with this tx id, or null (stale tx file requests
    /// must not resolve after the offer was replaced).</summary>
    public Entry? ForTx(string txId)
    {
        lock (_gate)
            return _byPeer.Values.FirstOrDefault(e => string.Equals(e.TxId, txId, StringComparison.Ordinal));
    }

    /// <summary>Drop the entry for a peer (offer ended or was replaced).</summary>
    public void Remove(string peer)
    {
        lock (_gate)
            _byPeer.Remove(peer);
    }

    /// <summary>Resolve a file request from the app sender route: the on-disk path for
    /// (<paramref name="folderName"/>, <paramref name="hash"/>) when an active offer for that
    /// exact folder and hash exists; null otherwise (refuse, never guess).</summary>
    public string? ResolvePath(string? folderName, string? hash)
    {
        if (string.IsNullOrWhiteSpace(folderName) || !FileDigest.IsValidHash(hash))
            return null;
        lock (_gate)
        {
            foreach (var e in _byPeer.Values)
            {
                if (!string.Equals(e.FolderName, folderName, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (e.PathByHash.TryGetValue(hash!, out var path))
                    return path;
            }
        }
        return null;
    }
}
