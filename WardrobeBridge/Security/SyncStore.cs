using System.Text;
using System.Text.Json;

namespace WardrobeBridge.Security;

/// <summary>
/// Plugin-side storage for received P2P mod-sync payloads (the Mare-style part):
///
///   * content-addressed blob cache at &lt;plugin config&gt;/sync/store/&lt;sha256&gt; — every file
///     body is stored ONCE as its raw bytes (no compression: no zstd dependency exists in-tree,
///     and game textures barely compress anyway);
///   * received mods become SYNTHETIC Penumbra mods: a tiny folder under Penumbra's mod root
///     holding only meta.json + an empty default_mod.json, with every file expressed as a
///     Penumbra FILE REDIRECTION (option FileSwaps: game path → blob path on disk) — the
///     blob stays in the cache and is shared between every mod that references it;
///   * refcount GC: a blob referenced by any synthetic mod (tracked in sync/mod_refs.json —
///     synthetic mod folders carry NO game files, so scanning them is not possible) stays;
///     unreferenced blobs are swept ONLY on an explicit user-triggered cleanup
///     (<see cref="GcPlan"/> reports first; <see cref="SweepGc"/> deletes).
///
/// Pure BCL: no Dalamud, no ImGui — xUnit drives it directly against temp directories. The
/// HTTP layer (HttpBridge /sync/* routes) calls into it and performs the Penumbra.AddMod
/// IPC for assembled planes.
/// </summary>
public sealed class SyncStore
{
    /// <summary>Sync scratch dir under the plugin config folder (store/, mods/ = synthetic mod
    /// staging folders, mod_refs.json = blob refcounts, gc.json = last GC report).</summary>
    public const string DirName = "sync";
    public const string RefsFileName = "mod_refs.json";
    public const string GcFileName = "gc.json";

    /// <summary>Suffix appended to a transferred mod's name for its synthetic Penumbra folder.</summary>
    public const string SyntheticSuffix = " (sync)";

    /// <summary>Outcome of a blob PUT.</summary>
    public enum BlobPut
    {
        Ok,
        Empty,
        HashMismatch,
        TooBig,
        IoError,
    }

    private sealed class RefsDoc
    {
        public int Version { get; set; } = 1;
        public List<RefRow> Mods { get; set; } = new();
    }

    private sealed class RefRow
    {
        public string Folder { get; set; } = "";
        public string Name { get; set; } = "";
        public string Author { get; set; } = "";
        public string Version { get; set; } = "";
        /// <summary>Distinct blob hashes this synthetic mod references.</summary>
        public List<string> Blobs { get; set; } = new();
        /// <summary>Hashes redirected to EXISTING LOCAL mod files (not cache blobs — never
        /// counted for GC; recorded only so self-heal can detect a vanished local file).</summary>
        public List<string> Externals { get; set; } = new();
    }

    public sealed record GcReport(List<string> Reclaimable, long ReclaimableBytes);

    private readonly string? _configDir;
    private readonly object _gate = new();
    private readonly Dictionary<string, RefRow> _refs = new(StringComparer.OrdinalIgnoreCase);

    public SyncStore(string? configDir)
    {
        _configDir = configDir;
        LoadRefs();
    }

    /// <summary>Whether the store is usable (a config dir was supplied).</summary>
    public bool Available => !string.IsNullOrWhiteSpace(_configDir);

    private string ConfigDir => _configDir!;
    private string StoreDir => Path.Combine(ConfigDir, DirName, BlobStore.DirName);
    private string ModsDir => Path.Combine(ConfigDir, DirName, "mods");
    private string RefsPath => Path.Combine(ConfigDir, DirName, RefsFileName);

    private void LoadRefs()
    {
        try
        {
            if (!File.Exists(RefsPath))
                return;
            var doc = JsonSerializer.Deserialize<RefsDoc>(File.ReadAllText(RefsPath), Json);
            if (doc?.Mods is null) return;
            foreach (var r in doc.Mods)
            {
                if (string.IsNullOrWhiteSpace(r.Folder)) continue;
                _refs[r.Folder] = new RefRow
                {
                    Folder = r.Folder, Name = r.Name ?? "", Author = r.Author ?? "", Version = r.Version ?? "",
                    Blobs = (r.Blobs ?? new List<string>()).Where(FileDigest.IsValidHash).Distinct().ToList(),
                    Externals = (r.Externals ?? new List<string>()).Where(FileDigest.IsValidHash).Distinct().ToList(),
                };
            }
        }
        catch
        {
            // Corrupt refs file: start empty (blobs become reclaimable on the next GC).
        }
    }

    private void SaveRefsLocked()
    {
        try
        {
            Directory.CreateDirectory(Path.Combine(ConfigDir, DirName));
            var doc = new RefsDoc { Mods = _refs.Values.ToList() };
            var tmp = RefsPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(doc, Json));
            File.Move(tmp, RefsPath, overwrite: true);
        }
        catch
        {
            // Best-effort persistence; in-memory rows stay authoritative for this session.
        }
    }

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
    };

    /// <summary>Store a blob body idempotently. Verifies the digest equals the declared hash
    /// (when given) and the declared size, and enforces the store cap. Returns Ok when already
    /// present or newly written. Body bytes are written temp-then-move so a reader never sees
    /// a partial blob.</summary>
    public BlobPut PutBlob(byte[] body, string? declaredHash = null, long? declaredSize = null)
    {
        if (!Available) return BlobPut.IoError;
        if (body is null || body.Length == 0) return BlobPut.Empty;
        if (body.LongLength > TransferManifest.MaxFileBytes) return BlobPut.TooBig;
        if (declaredSize is { } ds && ds != body.LongLength) return BlobPut.HashMismatch;
        var actual = FileDigest.Sha256Hex(body);
        if (declaredHash is not null && !string.Equals(declaredHash, actual, StringComparison.Ordinal))
            return BlobPut.HashMismatch;
        var path = BlobStore.BlobPath(ConfigDir, actual);
        if (path is null) return BlobPut.HashMismatch;
        try
        {
            lock (_gate)
            {
                if (File.Exists(path))
                    return BlobPut.Ok; // content-addressed: same bytes, nothing to do
                Directory.CreateDirectory(StoreDir);
                var tmp = path + ".tmp";
                File.WriteAllBytes(tmp, body);
                File.Move(tmp, path, overwrite: true);
                return BlobPut.Ok;
            }
        }
        catch
        {
            return BlobPut.IoError;
        }
    }

    /// <summary>Read a cached blob's bytes, or null when absent/invalid hash.</summary>
    public byte[]? ReadBlob(string hash)
    {
        var path = BlobStore.BlobPath(_configDir, hash);
        if (path is null || !File.Exists(path)) return null;
        try { return File.ReadAllBytes(path); } catch { return null; }
    }

    /// <summary>Hashes currently on disk in the blob store.</summary>
    public List<string> OnDiskHashes()
    {
        if (!Available) return new List<string>();
        try
        {
            if (!Directory.Exists(StoreDir)) return new List<string>();
            return Directory.GetFiles(StoreDir)
                .Select(Path.GetFileName)
                .Where(FileDigest.IsValidHash)
                .Select(n => n!)
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToList();
        }
        catch
        {
            return new List<string>();
        }
    }

    /// <summary>Total bytes of the blob store on disk.</summary>
    public long CacheBytes()
    {
        if (!Available) return 0;
        long total = 0;
        foreach (var h in OnDiskHashes())
        {
            var p = BlobStore.BlobPath(ConfigDir, h);
            if (p is null) continue;
            try { total += new FileInfo(p).Length; } catch { }
        }
        return total;
    }

    /// <summary>The receiver's have-set: all blob hashes currently cached.</summary>
    public List<string> HaveHashes() => OnDiskHashes();

    /// <summary>Whether a transfer of this manifest fits under the storage cap (only missing
    /// blobs count toward the cap).</summary>
    public bool FitsCap(TransferManifest manifest, long capBytes, out long missingBytes)
    {
        var have = new HashSet<string>(HaveHashes(), StringComparer.Ordinal);
        missingBytes = BlobStore.MissingBytes(manifest, have);
        return BlobStore.WithinCap(CacheBytes(), missingBytes, capBytes);
    }

    /// <summary>Hash set referenced by all tracked synthetic mods (refcount >= 1).</summary>
    public HashSet<string> ReferencedHashes()
    {
        lock (_gate)
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            foreach (var r in _refs.Values)
                foreach (var h in r.Blobs)
                    set.Add(h);
            return set;
        }
    }

    /// <summary>Pick a collision-safe synthetic folder name for a mod: "Name (sync)", then
    /// "Name (sync 2)", "Name (sync 3)", … avoiding existing refs and existing folders under
    /// <paramref name="existingFolders"/> (Penumbra's ModList keys).</summary>
    public string UniqueFolderName(string modName, IEnumerable<string> existingFolders)
    {
        lock (_gate)
        {
            var taken = new HashSet<string>(existingFolders, StringComparer.OrdinalIgnoreCase);
            foreach (var f in _refs.Keys) taken.Add(f);
            var clean = (modName ?? "").Trim();
            // Folder names must be valid plain folder parts (no separators / invalid chars);
            // an unusable name falls back to a stable generic label. Penumbra's meta Name is
            // the source name; the folder is just the key on disk.
            if (!BridgeGuard.IsValidFolderPart(clean) || clean.Length > 60)
                clean = "Wardrobe sync mod";
            var baseName = clean + SyntheticSuffix;
            var candidate = baseName;
            var n = 2;
            while (taken.Contains(candidate) || Directory.Exists(Path.Combine(ModsDir, candidate)))
            {
                candidate = $"{baseName} {n}";
                n++;
            }
            return candidate;
        }
    }

    /// <summary>Plan an assembly: the synthetic folder name + per-file blob paths for one
    /// manifest mod. Null (fail closed) when any blob in the manifest is not cached. The
    /// caller performs the folder write + Penumbra.AddMod for each plan.</summary>
    public sealed record AssemblePlan(string FolderName, string StagingDir, List<AssembledFile> Files,
        string Name, string Author, string Version, List<string> BlobHashes, List<string> ExternalHashes);
    public sealed record AssembledFile(string GamePath, string BlobPath, string Hash, bool External = false);

    public AssemblePlan? Assemble(TransferManifest manifest, IEnumerable<string> existingFolders, string? nameOverride = null)
    {
        var all = AssembleAll(manifest, existingFolders, nameOverride);
        return all is { Count: > 0 } ? all[0] : null;
    }

    /// <summary>Plan EVERY mod in the manifest (one synthetic Penumbra mod per manifest mod,
    /// each with its own collision-safe folder and FileSwaps redirects). Null when any blob is
    /// not cached (fail closed).</summary>
    public List<AssemblePlan>? AssembleAll(TransferManifest manifest, IEnumerable<string> existingFolders, string? nameOverride = null, LocalModIndex? localIndex = null)
    {
        if (!Available) return null;
        if (manifest.Mods is null || manifest.Mods.Count == 0) return null;
        // Resolution order per file hash: (1) sync cache blob → (2) EXISTING LOCAL FILE from
        // the index (referenced in place: the redirect points at the installed mod's own file,
        // nothing is copied into the cache) → (3) missing: the caller must fetch it first
        // (blob PUT or, when the local file disappears later, re-run the have-exchange).
        // Fail closed: any hash with neither a cached blob nor a live local file → null.
        var localPathByHash = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var m in manifest.Mods)
            foreach (var f in m.Files)
            {
                if (localPathByHash.ContainsKey(f.Hash) || File.Exists(BlobStore.BlobPath(ConfigDir, f.Hash) ?? ""))
                    continue;
                var local = localIndex?.ResolveLive(f.Hash);
                if (local is not null)
                    localPathByHash[f.Hash] = local;
            }
        foreach (var m in manifest.Mods)
            foreach (var f in m.Files)
            {
                var blob = BlobStore.BlobPath(ConfigDir, f.Hash);
                var cached = blob is not null && File.Exists(blob);
                if (!cached && !localPathByHash.ContainsKey(f.Hash)) return null;
            }
        var taken = existingFolders.ToList();
        var plans = new List<AssemblePlan>();
        for (var i = 0; i < manifest.Mods.Count; i++)
        {
            var mod = manifest.Mods[i];
            var name = i == 0 && !string.IsNullOrWhiteSpace(nameOverride) ? nameOverride! : mod.Name;
            var folder = UniqueFolderName(name, taken);
            taken.Add(folder);
            var files = new List<AssembledFile>();
            foreach (var f in mod.Files)
            {
                var blob = BlobStore.BlobPath(ConfigDir, f.Hash)!;
                if (File.Exists(blob))
                    files.Add(new AssembledFile(f.GamePath, blob, f.Hash, External: false));
                else
                    files.Add(new AssembledFile(f.GamePath, localPathByHash[f.Hash], f.Hash, External: true));
            }
            // Blobs = hashes served from the cache (GC-counted) — external local files are
            // FREE and deliberately NOT recorded as cache refs (they live in the user's mods).
            var blobs = files.Where(x => !x.External).Select(x => x.Hash).Distinct(StringComparer.Ordinal).ToList();
            var externals = files.Where(x => x.External).Select(x => x.Hash).Distinct(StringComparer.Ordinal).ToList();
            plans.Add(new AssemblePlan(folder, Path.Combine(ModsDir, folder), files, name, mod.Author, mod.Version, blobs, externals));
        }
        return plans;
    }

    /// <summary>Self-heal check: re-resolve any EXTERNAL reference whose local file vanished
    /// (mod deleted / replaced). Returns the hashes that need re-fetching via the have-exchange
    /// (their redirect is dead); an empty list means everything still resolves. The caller
    /// then re-runs the transfer for those hashes and re-assembles — cache blobs win on the
    /// next assembly because resolution prefers the cache.</summary>
    public List<string> SelfHeal(string folder, LocalModIndex localIndex)
    {
        lock (_gate)
        {
            if (!_refs.TryGetValue(folder, out var row)) return new List<string>();
            var dead = new List<string>();
            foreach (var h in row.Externals)
            {
                var live = localIndex.ResolveLive(h);
                if (live is null && !File.Exists(BlobStore.BlobPath(ConfigDir, h) ?? ""))
                    dead.Add(h);
            }
            return dead;
        }
    }

    /// <summary>Record a tracked synthetic mod (after its folder is placed + added to
    /// Penumbra) so its blobs are refcounted against GC. Replaces any row with the same folder.</summary>
    public void RegisterMod(string folder, string name, string author, string version, IEnumerable<string> blobs, IEnumerable<string>? externals = null)
    {
        lock (_gate)
        {
            _refs[folder] = new RefRow
            {
                Folder = folder, Name = name ?? "", Author = author ?? "", Version = version ?? "",
                Blobs = blobs.Where(FileDigest.IsValidHash).Distinct(StringComparer.Ordinal).ToList(),
                Externals = (externals ?? Array.Empty<string>()).Where(FileDigest.IsValidHash).Distinct(StringComparer.Ordinal).ToList(),
            };
            SaveRefsLocked();
        }
    }

    /// <summary>Recorded synthetic mods (folder + blobs) — for the app UI cleanup view later.</summary>
    public IReadOnlyList<(string Folder, string Name, IReadOnlyList<string> Blobs)> TrackedMods()
    {
        lock (_gate)
            return _refs.Values.Select(r => (r.Folder, r.Name, (IReadOnlyList<string>)r.Blobs)).ToList();
    }

    /// <summary>GC plan: every on-disk blob not referenced by any tracked synthetic mod,
    /// plus the bytes reclaiming them would free. The endpoint returns this BEFORE sweeping
    /// (user decides); <see cref="SweepGc"/> deletes exactly this set.</summary>
    public GcReport GcPlan(IEnumerable<string>? referenced = null)
    {
        var keep = referenced is null ? ReferencedHashes() : new HashSet<string>(referenced, StringComparer.Ordinal);
        var onDisk = OnDiskHashes();
        var reclaimable = BlobStore.GcReclaimable(keep, onDisk);
        long bytes = 0;
        foreach (var h in reclaimable)
        {
            var p = BlobStore.BlobPath(ConfigDir, h);
            if (p is null) continue;
            try { bytes += new FileInfo(p).Length; } catch { }
        }
        return new GcReport(reclaimable, bytes);
    }

    /// <summary>User-triggered sweep: delete every reclaimable blob (unreferenced). Returns
    /// bytes reclaimed. Never called automatically.</summary>
    public long SweepGc(IEnumerable<string>? referenced = null)
    {
        if (!Available) return 0;
        var plan = GcPlan(referenced);
        long freed = 0;
        lock (_gate)
        {
            foreach (var h in plan.Reclaimable)
            {
                var p = BlobStore.BlobPath(ConfigDir, h);
                if (p is null || !File.Exists(p)) continue;
                try
                {
                    var len = new FileInfo(p).Length;
                    File.Delete(p);
                    freed += len;
                }
                catch { /* best effort per blob */ }
            }
            try
            {
                var report = Path.Combine(ConfigDir, DirName, GcFileName);
                File.WriteAllText(report, JsonSerializer.Serialize(new { sweptAt = DateTime.UtcNow, reclaimed = plan.Reclaimable.Count, bytes = freed }, Json));
            }
            catch { }
        }
        return freed;
    }

    /// <summary>Write a synthetic Penumbra mod folder for an assembled plan: meta.json with
    /// the mod identity and the outgoing-aware group, default_mod.json with the FileSwaps
    /// redirects (game path → blob path), and an empty default.json. Returns the staging
    /// directory (the caller copies it to the Penumbra mod root and calls Penumbra.AddMod).</summary>
    public string WriteSyntheticMod(AssemblePlan plan, string? sourceId = null)
    {
        Directory.CreateDirectory(plan.StagingDir);
        var meta = SyntheticMeta(plan.Name, plan.Author, plan.Version, plan.FolderName, sourceId);
        File.WriteAllText(Path.Combine(plan.StagingDir, "meta.json"), meta.ToString(Newtonsoft.Json.Formatting.Indented));
        var redirects = RedirectManifest(plan.Files);
        File.WriteAllText(Path.Combine(plan.StagingDir, "default_mod.json"), redirects.ToString(Newtonsoft.Json.Formatting.Indented));
        File.WriteAllText(Path.Combine(plan.StagingDir, "default.json"), "{}\n");
        return plan.StagingDir;
    }

    /// <summary>meta.json object for a synthetic mod (Penumbra ModMeta shape).</summary>
    public static Newtonsoft.Json.Linq.JObject SyntheticMeta(string name, string author, string version, string folder, string? sourceId)
    {
        var meta = new Newtonsoft.Json.Linq.JObject
        {
            ["FileVersion"] = 1,
            ["Name"] = name,
            ["Author"] = string.IsNullOrWhiteSpace(author) ? "Wardrobe sync" : author,
            ["Description"] = "Received via Wardrobe peer sync" + (sourceId is null ? "" : $" (from {sourceId})"),
            ["Version"] = string.IsNullOrWhiteSpace(version) ? "1.0" : version,
            ["Website"] = "",
            ["ModTags"] = new Newtonsoft.Json.Linq.JArray("sync"),
        };
        return meta;
    }

    /// <summary>default_mod.json object: FileSwaps mapping game path → blob file path.</summary>
    public static Newtonsoft.Json.Linq.JObject RedirectManifest(IEnumerable<AssembledFile> files)
    {
        var swaps = new Newtonsoft.Json.Linq.JObject();
        foreach (var f in files)
            swaps[f.GamePath] = f.BlobPath;
        return new Newtonsoft.Json.Linq.JObject { ["Files"] = swaps };
    }

    /// <summary>default_mod.json object from a manifest + explicit blob paths aligned by index.</summary>
    public static Newtonsoft.Json.Linq.JObject RedirectManifest(TransferManifest manifest, IReadOnlyList<string> blobPaths)
    {
        var swaps = new Newtonsoft.Json.Linq.JObject();
        var mod = manifest.Mods[0];
        for (var i = 0; i < mod.Files.Count && i < blobPaths.Count; i++)
            swaps[mod.Files[i].GamePath] = blobPaths[i];
        return new Newtonsoft.Json.Linq.JObject { ["Files"] = swaps };
    }

    /// <summary>Remove the tracking row for a synthetic mod folder (unpair cleanup path).</summary>
    public void UnregisterMod(string folder)
    {
        lock (_gate)
        {
            if (_refs.Remove(folder))
                SaveRefsLocked();
        }
    }
}
