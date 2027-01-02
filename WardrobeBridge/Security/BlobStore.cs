using System.Text;

namespace WardrobeBridge.Security;

/// <summary>
/// Pure rules for the plugin-side content-addressed blob cache used by P2P mod sync.
/// Layout on disk: &lt;plugin config&gt;/sync/store/&lt;sha256&gt; (file body stored ONCE, raw bytes —
/// no zstd dependency exists in-tree, so blobs stay uncompressed; textures don't compress
/// anyway). Synthetic Penumbra mods reference these blob files via FILE REDIRECTIONS; the
/// refcount GC sweeps a blob only when NO synthetic mod references it AND the user explicitly
/// triggers cleanup (never automatic).
///
/// This file holds the pure decisions: blob path from hash, the storage-cap check, the
/// compact have-set encoding (receiver broadcasts its known hashes over the relay to skip
/// already-cached files), and the refcount/GC plan. No IO, no Dalamud: xUnit drives it.
/// </summary>
public static class BlobStore
{
    /// <summary>Directory name under the plugin config folder.</summary>
    public const string DirName = "store";

    /// <summary>Default storage cap for received blobs (2 GB), configurable in Configuration.</summary>
    public const long DefaultCapBytes = 2L * 1024 * 1024 * 1024;

    /// <summary>Hard ceiling on the have-set payload (bytes) — well under the Realtime Free
    /// 256 KB broadcast cap; the set is split into multiple messages if longer.</summary>
    public const int MaxHaveChunkBytes = 96 * 1024;

    /// <summary>Hex chars per hash in the compact have-set encoding (128 bits of SHA-256 is
    /// ample for "do I already have this file?" — collision odds negligible at our scale).</summary>
    public const int CompactHashChars = 32;

    /// <summary>Absolute path of a blob for a validated hash, under the plugin config dir, or
    /// null for an invalid hash (fail closed: never build a path from junk).</summary>
    public static string? BlobPath(string configDir, string? hash)
    {
        if (string.IsNullOrWhiteSpace(configDir) || !FileDigest.IsValidHash(hash))
            return null;
        return Path.Combine(configDir, "sync", DirName, hash!);
    }

    /// <summary>Would accepting a transfer of <paramref name="incomingNewBytes"/> (bytes not
    /// already cached) keep the store under the cap? Existing cache bytes count toward the cap,
    /// and only bytes for hashes NOT already present are added. Missing/invalid cap → default.</summary>
    public static bool WithinCap(long currentCacheBytes, long incomingNewBytes, long capBytes)
    {
        if (incomingNewBytes < 0 || currentCacheBytes < 0)
            return false;
        var cap = capBytes > 0 ? capBytes : DefaultCapBytes;
        if (currentCacheBytes > cap)
            return false;
        return incomingNewBytes <= cap - currentCacheBytes;
    }

    /// <summary>Bytes of the transfer that are NOT already in the receiver's cache: the sum
    /// of sizes of manifest files whose hash is absent from <paramref name="have"/>. Each
    /// distinct missing hash counted once.</summary>
    public static long MissingBytes(TransferManifest manifest, IReadOnlySet<string> have)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        long total = 0;
        foreach (var m in manifest.Mods)
            foreach (var f in m.Files)
            {
                if (have.Contains(f.Hash) || !seen.Add(f.Hash))
                    continue;
                total += f.Size;
            }
        return total;
    }

    /// <summary>Compact have-set encoding: the first <see cref="CompactHashChars"/> hex chars of
    /// each hash, newline-free comma-joined. Sorted for deterministic tests. The receiver sends
    /// this over the relay; the sender treats a prefix match as "receiver has it".</summary>
    public static string EncodeHave(IEnumerable<string> fullHashes)
    {
        var parts = fullHashes
            .Where(FileDigest.IsValidHash)
            .Select(h => h[..CompactHashChars])
            .Distinct(StringComparer.Ordinal)
            .OrderBy(h => h, StringComparer.Ordinal);
        return string.Join(",", parts);
    }

    /// <summary>Decode a compact have-set into a predicate over full hashes (prefix match).
    /// Junk entries are skipped; an empty string yields an empty set.</summary>
    public static HashSet<string> DecodeHavePrefixes(string? compact)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(compact))
            return set;
        foreach (var part in compact!.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var p = part.Trim();
            if (p.Length == CompactHashChars && p.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
                set.Add(p);
        }
        return set;
    }

    /// <summary>True when <paramref name="fullHash"/>'s compact prefix is in the decoded set.</summary>
    public static bool HasCompact(HashSet<string> prefixes, string fullHash)
        => FileDigest.IsValidHash(fullHash) && prefixes.Contains(fullHash[..CompactHashChars]);

    /// <summary>Split a full have-set into relay-sized chunks (each encoded ≤
    /// <see cref="MaxHaveChunkBytes"/>). Empty set → one empty chunk so the sender still gets
    /// the "I have nothing" signal.</summary>
    public static List<string> EncodeHaveChunks(IEnumerable<string> fullHashes)
    {
        var prefixes = fullHashes.Where(FileDigest.IsValidHash)
            .Select(h => h[..CompactHashChars]).Distinct(StringComparer.Ordinal)
            .OrderBy(h => h, StringComparer.Ordinal).ToList();
        var chunks = new List<string>();
        var sb = new StringBuilder();
        foreach (var p in prefixes)
        {
            // +1 for the separating comma.
            if (sb.Length > 0 && sb.Length + 1 + p.Length > MaxHaveChunkBytes)
            {
                chunks.Add(sb.ToString());
                sb.Clear();
            }
            if (sb.Length > 0) sb.Append(',');
            sb.Append(p);
        }
        if (sb.Length > 0 || chunks.Count == 0)
            chunks.Add(sb.ToString());
        return chunks;
    }

    /// <summary>Refcount GC plan: given the set of blob hashes referenced by synthetic sync
    /// mods (<paramref name="referenced"/>) and the hashes actually on disk
    /// (<paramref name="onDisk"/>), return the reclaimable hashes = on disk AND unreferenced.
    /// Only the user-triggered cleanup calls the sweep with this list.</summary>
    public static List<string> GcReclaimable(IEnumerable<string> referenced, IEnumerable<string> onDisk)
    {
        var keep = new HashSet<string>(referenced.Where(FileDigest.IsValidHash), StringComparer.Ordinal);
        return onDisk.Where(FileDigest.IsValidHash).Where(h => !keep.Contains(h))
            .Distinct(StringComparer.Ordinal).OrderBy(h => h, StringComparer.Ordinal).ToList();
    }

    /// <summary>Total bytes a transfer would add given the receiver's have-set and the
    /// manifest file sizes (used by the callers to report/check cap before accepting).</summary>
    public static long IncomingBytes(TransferManifest manifest, IReadOnlySet<string> have)
        => MissingBytes(manifest, have);
}
