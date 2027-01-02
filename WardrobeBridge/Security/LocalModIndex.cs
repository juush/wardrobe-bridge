using System.Text.Json;

namespace WardrobeBridge.Security;

/// <summary>
/// P2P mod-sync local-file index: lazily built, persisted map of the hash → file path for
/// files INSIDE the user's existing Penumbra mod folders (which game path each mod file
/// serves, its size and mtime). Purpose: the have-exchange can then tell the sender "I
/// already have this file" for files that live in ordinary installed mods, not just the sync
/// blob cache — a synthetic mod built for a peer transfer prefers an EXISTING local file
/// (referenced IN PLACE via a Penumbra file redirection; no copy into the cache) over the
/// cache.
///
/// Privacy rule: a peer NEVER receives the library index. The have-response for an offer is
/// the INTERSECTION of this index (and the blob cache) with the offer's manifest hashes only
/// — see <see cref="IntersectForManifest"/> — so hashes of unrelated library files are never
/// sent. Also, when a mod is assembled from an existing local file, the redirect points at
/// the installed mod's OWN file path (read-only reference), never copied.
///
/// Persistence: <c>&lt;plugin config&gt;/sync/mod_index.json</c> — a compact JSON document:
/// <c>{"v":1,"files":{"&lt;sha256&gt;":{"p":"&lt;game path&gt;","m":mtimeTicks,"s":size}}}</c>.
/// JSON over a binary format on purpose: one small document, human-inspectable, rebuilt
/// incrementally, and mtime/size re-hashed on the next scan only when they changed.
///
/// Pure BCL: no Dalamud, no ImGui — xUnit drives the walker against temp directories.
/// </summary>
public sealed class LocalModIndex
{
    public const string FileName = "mod_index.json";
    public const int Version = 1;
    public const int MaxEntries = 200_000;

    /// <summary>One indexed file: the entry key is its SHA-256 (the index key), the value is
    /// the local path on disk plus the metadata used to decide whether to re-hash on scan.</summary>
    public sealed class Entry
    {
        /// <summary>Absolute path of the file on disk (inside some Penumbra mod folder).</summary>
        public string Path { get; set; } = "";
        /// <summary>Size in bytes at the time it was hashed.</summary>
        public long Size { get; set; }
        /// <summary>Last-write time (UTC ticks) at the time it was hashed.</summary>
        public long MtimeTicks { get; set; }
    }

    private sealed class Document
    {
        public int V { get; set; } = Version;
        public Dictionary<string, Entry> Files { get; set; } = new();
    }

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
    };

    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _files = new(StringComparer.Ordinal);
    private string? _configDir;
    private readonly HashSet<string> _importExtensions = new(StringComparer.OrdinalIgnoreCase) { ".tex", ".mdl", ".mtrl", ".shpk", ".shcd", ".avfx", ".pap", ".tmb", ".anim", ".scd", ".sklb", ".skp", ".eid", ".pbd", ".atex", ".atexb", ".uka" };

    public LocalModIndex(string? configDir = null)
    {
        _configDir = configDir;
        Load();
    }

    /// <summary>Directory the index file lives under (the plugin's sync folder).</summary>
    public string? IndexPath => string.IsNullOrWhiteSpace(_configDir) ? null : Path.Combine(_configDir!, "sync", FileName);

    public bool Available => !string.IsNullOrWhiteSpace(_configDir);

    /// <summary>Number of indexed entries (hashes).</summary>
    public int Count { get { lock (_gate) return _files.Count; } }

    /// <summary>All known hashes (for the intersection — never ship this to a peer).</summary>
    public IReadOnlyList<string> Hashes()
    {
        lock (_gate) return _files.Keys.ToList();
    }

    /// <summary>The local file path for a hash, or null when the index has no entry.</summary>
    public Entry? Resolve(string hash)
    {
        if (!FileDigest.IsValidHash(hash)) return null;
        lock (_gate) return _files.TryGetValue(hash, out var e) ? e : null;
    }

    /// <summary>PRIVACY: the have-set response for a specific offer manifest = hashes in
    /// <paramref name="manifestHashes"/> that this index (or <paramref name="cachedHashes"/>)
    /// contains. Hashes outside the manifest are never returned, so the peer learns only
    /// "do you have these offered files", never the library contents. Returns the compact
    /// 32-hex prefix chunks (see <see cref="BlobStore.EncodeHaveChunks"/>).</summary>
    public List<string> IntersectForManifest(IEnumerable<string> manifestHashes, IEnumerable<string> cachedHashes)
    {
        var offered = new HashSet<string>(manifestHashes.Where(FileDigest.IsValidHash), StringComparer.Ordinal);
        var have = new HashSet<string>(cachedHashes.Where(FileDigest.IsValidHash), StringComparer.Ordinal);
        lock (_gate)
        {
            foreach (var h in offered)
                if (_files.ContainsKey(h))
                    have.Add(h);
        }
        // Keep only offered hashes (no library leakage).
        have.IntersectWith(offered);
        return BlobStore.EncodeHaveChunks(have);
    }

    /// <summary>True when the index has a valid file (present on disk with the indexed
    /// size/mtime) for the hash — the self-heal check after a cached entry's file disappears.
    /// Returns the path when the file still exists and matches the recorded size/mtime;
    /// null when missing/stale (caller falls back to re-fetching the blob).</summary>
    public string? ResolveLive(string hash)
    {
        var e = Resolve(hash);
        if (e is null) return null;
        try
        {
            var fi = new FileInfo(e.Path);
            if (!fi.Exists) return null;
            if (fi.Length != e.Size || fi.LastWriteTimeUtc.Ticks != e.MtimeTicks) return null;
            return e.Path;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Record (or update) one hash entry. Only acceptable absolute file paths.</summary>
    public void Put(string hash, string path, long size, long mtimeTicks)
    {
        if (!FileDigest.IsValidHash(hash) || string.IsNullOrWhiteSpace(path) || size < 0) return;
        lock (_gate)
        {
            if (!_files.ContainsKey(hash) && _files.Count >= MaxEntries) return;
            _files[hash] = new Entry { Path = path, Size = size, MtimeTicks = mtimeTicks };
        }
    }

    /// <summary>Drop one hash (file deleted or no longer hashes the same).</summary>
    public void Remove(string hash)
    {
        lock (_gate) _files.Remove(hash);
    }

    /// <summary>Load persisted entries; absent/corrupt reads as empty (a fresh incremental
    /// scan rebuilds) and invalid rows are dropped.</summary>
    public void Load()
    {
        var path = IndexPath;
        if (path is null || !File.Exists(path)) return;
        try
        {
            var doc = JsonSerializer.Deserialize<Document>(File.ReadAllText(path), Json);
            if (doc?.Files is null || doc.V != Version) return;
            lock (_gate)
            {
                _files.Clear();
                foreach (var (h, e) in doc.Files)
                {
                    if (FileDigest.IsValidHash(h) && e is not null && e.Path.Length > 0 && e.Size >= 0)
                        _files[h] = e;
                }
            }
        }
        catch
        {
            // corrupt: start empty, scan rebuilds
        }
    }

    /// <summary>Persist the index atomically (temp + move). False when the directory is unusable.</summary>
    public bool Save()
    {
        var path = IndexPath;
        if (path is null) return false;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var doc = new Document();
            lock (_gate)
                doc.Files = new Dictionary<string, Entry>(_files, StringComparer.Ordinal);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(doc, Json));
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Scan ONE batch of files under <paramref name="modRoot"/> (the Penumbra mod root): walk
    /// (deterministically ordered) candidates, skipping the synthetic-mod folders (those
    /// redirect to the cache and are not real content), and hash only files whose
    /// size/mtime changed since the index was built (or that are not indexed yet).
    /// <paramref name="maxHashesPerCall"/> bounds the work done per tick (idle pacing: callers
    /// invoke the walker once per tick with a small cap). Returns the number of files hashed
    /// this call; <paramref name="complete"/> is true when the walk finished.
    /// Stale entries (file missing or replaced) are removed when their path is revisited.
    /// </summary>
    public int ScanBatch(string? modRoot, int maxHashesPerCall, ref int cursor, out bool complete, HashSet<string>? skipPaths = null)
    {
        complete = false;
        if (!Available || string.IsNullOrWhiteSpace(modRoot) || !Directory.Exists(modRoot))
        {
            complete = true;
            return 0;
        }
        var root = Path.GetFullPath(modRoot);
        var files = EnumerableFiles(root);
        if (files.Count == 0)
        {
            complete = true;
            PruneMissing();
            return 0;
        }
        if (cursor >= files.Count)
            cursor = 0;
        var hashed = 0;
        var limit = Math.Max(1, maxHashesPerCall);
        var visited = 0;
        while (cursor < files.Count && hashed < limit && visited < limit * 4)
        {
            var file = files[cursor++];
            visited++;
            // Skip synthetic mod folders (sync staging/copies) — they hold only meta/config
            // and their blobs live in the cache (indexed via the have-set cache path).
            if (skipPaths is not null && skipPaths.Any(s => file.StartsWith(s, StringComparison.OrdinalIgnoreCase)))
                continue;
            if (!_importExtensions.Contains(Path.GetExtension(file)))
                continue;
            FileInfo fi;
            try { fi = new FileInfo(file); } catch { continue; }
            if (!fi.Exists) continue;
            var mtime = fi.LastWriteTimeUtc.Ticks;
            var size = fi.Length;
            // Index keyed by hash: is this path already indexed with the same size/mtime?
            string? alreadyHash = null;
            lock (_gate)
            {
                foreach (var kv in _files)
                {
                    if (string.Equals(kv.Value.Path, file, StringComparison.OrdinalIgnoreCase))
                    {
                        alreadyHash = kv.Key;
                        break;
                    }
                }
                if (alreadyHash is not null)
                {
                    var e = _files[alreadyHash];
                    if (e.Size == size && e.MtimeTicks == mtime)
                        continue; // unchanged
                }
            }
            var h = FileDigest.Sha256FileHex(file);
            if (h is null) continue;
            lock (_gate)
            {
                if (alreadyHash is not null && alreadyHash != h)
                    _files.Remove(alreadyHash);
                if (!_files.ContainsKey(h))
                    _files[h] = new Entry { Path = file, Size = size, MtimeTicks = mtime };
                else
                {
                    // Same content at another path: keep one canonical entry (first wins) but
                    // refresh the metadata so the self-heal check stays accurate.
                    var e = _files[h];
                    if (string.Equals(e.Path, file, StringComparison.OrdinalIgnoreCase))
                    {
                        e.Size = size; e.MtimeTicks = mtime;
                    }
                }
            }
            hashed++;
        }
        if (cursor >= files.Count)
        {
            complete = true;
            PruneMissing();
        }
        return hashed;
    }

    /// <summary>Remove entries whose file has disappeared (called when a scan completes).</summary>
    public int PruneMissing()
    {
        var removed = 0;
        lock (_gate)
        {
            foreach (var h in _files.Where(kv => !File.Exists(kv.Value.Path)).Select(kv => kv.Key).ToList())
            {
                _files.Remove(h);
                removed++;
            }
        }
        return removed;
    }

    /// <summary>Deterministic list of files under the mod root (sorted path ordinal), excluding
    /// the index store itself and Penumbra's dot/meta trivia.</summary>
    private static List<string> EnumerableFiles(string root)
    {
        var list = new List<string>();
        try
        {
            foreach (var f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                var name = Path.GetFileName(f);
                if (name.Equals("meta.json", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("default_mod.json", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("default.json", StringComparison.OrdinalIgnoreCase))
                    continue;
                list.Add(f);
            }
        }
        catch
        {
            // unreadable tree: index what we can
        }
        list.Sort(StringComparer.Ordinal);
        return list;
    }
}
