using System.Text.Json;

namespace WardrobeBridge.Security;

/// <summary>
/// Manifest of one P2P mod transfer: the sender's synthetic-mod payload shape. A transfer
/// ships one or more mods; each mod has metadata (name/author/version) and a list of files,
/// every file described by its full SHA-256 (content address in the receiver's blob cache),
/// byte size and the Penumbra FILE REDIRECTION it maps: a game path (e.g.
/// "chara/equipment/e0001/model/c0101_top.mdl") -> blob hash. Files are stored ONCE in the
/// cache and referenced by any number of mods (have-exchange at file granularity: a file the
/// receiver already has is not resent).
/// Pure System.Text.Json (no Newtonsoft, no Dalamud): xUnit drives it directly; the app's
/// lib/sync-transfer.ts serializes the same shape (camelCase JSON) and contract tests pin it.
/// </summary>
public sealed class TransferManifest
{
    /// <summary>Manifest schema version.</summary>
    public const int Version = 1;

    /// <summary>Cap on mods per transfer.</summary>
    public const int MaxMods = 64;

    /// <summary>Cap on files per mod (a typical gear mod is 4-30 files; 512 leaves room).</summary>
    public const int MaxFilesPerMod = 512;

    /// <summary>Cap on total files per transfer.</summary>
    public const int MaxTotalFiles = 4096;

    /// <summary>Cap on a single file's size (bytes) the receiver accepts into a transfer.</summary>
    public const long MaxFileBytes = 512L * 1024 * 1024;

    /// <summary>Cap on total transfer size (bytes) the manifest can declare (storage cap is
    /// checked separately against the receiver's setting).</summary>
    public const long MaxTotalBytes = 8L * 1024 * 1024 * 1024;

    /// <summary>Longest mod name / author / version kept.</summary>
    public const int MaxNameChars = 80;
    public const int MaxVersionChars = 32;

    /// <summary>Longest a game path or folder path may be.</summary>
    public const int MaxPathChars = 260;

    /// <summary>Serialized manifest budget (bytes) — the offer carries it via the app relay,
    /// not chat envelopes, but bounded anyway.</summary>
    public const int MaxJsonBytes = 2 * 1024 * 1024;

    public sealed class FileEntry
    {
        /// <summary>Lowercase hex SHA-256 of the file bytes (the blob cache key).</summary>
        public string Hash { get; set; } = "";
        /// <summary>Exact byte size of the file.</summary>
        public long Size { get; set; }
        /// <summary>Game path the file redirects (forward slashes, relative to the game root).</summary>
        public string GamePath { get; set; } = "";
    }

    public sealed class ModEntry
    {
        public string Name { get; set; } = "";
        public string Author { get; set; } = "";
        public string Version { get; set; } = "";
        public List<FileEntry> Files { get; set; } = new();
    }

    public int VersionNumber { get; set; } = Version;
    public List<ModEntry> Mods { get; set; } = new();

    /// <summary>True when the path is a safe relative game path: forward-slash separated,
    /// non-empty segments each a valid folder part, no leading/trailing slash, no backslash,
    /// no drive colon, no "." or "..". Uses the same per-segment rules as
    /// <see cref="BridgeGuard.IsValidFolderPart"/>. Null/whitespace → false.</summary>
    public static bool IsSafeGamePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path!.Length > MaxPathChars)
            return false;
        if (path.Contains('\\') || path.StartsWith('/') || path.EndsWith('/') || path.Contains("//"))
            return false;
        foreach (var seg in path.Split('/'))
        {
            if (!BridgeGuard.IsValidFolderPart(seg))
                return false;
        }
        return true;
    }

    /// <summary>Total bytes the manifest declares (sum of file sizes, each file counted once
    /// per mod entry; duplicate hashes in one manifest are still distinct redirect entries).</summary>
    public long TotalBytes()
    {
        long total = 0;
        foreach (var m in Mods)
            foreach (var f in m.Files)
            {
                if (f.Size < 0) return long.MaxValue;
                total = total > MaxTotalBytes - f.Size ? long.MaxValue : total + f.Size;
            }
        return total;
    }

    /// <summary>Distinct blob hashes referenced (the have-exchange want set).</summary>
    public HashSet<string> DistinctHashes()
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in Mods)
            foreach (var f in m.Files)
                set.Add(f.Hash);
        return set;
    }

    /// <summary>Validate the manifest (caps, hashes, sizes, safe paths, metadata bounds) and
    /// return a normalized copy; null when anything is off (fail closed — the receiver refuses
    /// the offer rather than guessing).</summary>
    public static TransferManifest? Validate(TransferManifest? m, out string? error)
    {
        error = null;
        if (m is null) { error = "missing manifest"; return null; }
        if (m.VersionNumber != Version) { error = "unsupported manifest version"; return null; }
        if (m.Mods is null) { error = "missing mods"; return null; }
        if (m.Mods.Count == 0) { error = "empty manifest"; return null; }
        if (m.Mods.Count > MaxMods) { error = "too many mods"; return null; }
        long totalBytes = 0;
        var totalFiles = 0;
        var seenGamePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var normalized = new TransferManifest();
        foreach (var mod in m.Mods)
        {
            if (mod is null) { error = "null mod"; return null; }
            var name = (mod.Name ?? "").Trim();
            if (name.Length == 0 || name.Length > MaxNameChars) { error = "bad mod name"; return null; }
            var author = (mod.Author ?? "").Trim();
            if (author.Length > MaxNameChars) author = author[..MaxNameChars];
            var version = (mod.Version ?? "").Trim();
            if (version.Length > MaxVersionChars) version = version[..MaxVersionChars];
            if (mod.Files is null || mod.Files.Count == 0) { error = "mod without files"; return null; }
            if (mod.Files.Count > MaxFilesPerMod) { error = "too many files in mod"; return null; }
            var nm = new ModEntry { Name = name, Author = author, Version = version };
            foreach (var f in mod.Files)
            {
                if (f is null) { error = "null file"; return null; }
                if (!FileDigest.IsValidHash(f.Hash)) { error = "bad file hash"; return null; }
                if (f.Size < 0 || f.Size > MaxFileBytes) { error = "bad file size"; return null; }
                if (!IsSafeGamePath(f.GamePath)) { error = "unsafe game path"; return null; }
                // Two mods in one transfer cannot claim the same game path (last-wins ambiguity).
                if (!seenGamePaths.Add(f.GamePath)) { error = "duplicate game path"; return null; }
                totalBytes += f.Size;
                if (totalBytes > MaxTotalBytes) { error = "transfer too large"; return null; }
                totalFiles++;
                if (totalFiles > MaxTotalFiles) { error = "too many files"; return null; }
                nm.Files.Add(new FileEntry { Hash = f.Hash, Size = f.Size, GamePath = f.GamePath });
            }
            normalized.Mods.Add(nm);
        }
        return normalized;
    }

    /// <summary>Re-check a declared size against the actual downloaded bytes for one file:
    /// the caller verifies <see cref="FileDigest.Sha256Hex(ReadOnlySpan{byte})"/> equals the
    /// manifest hash AND the byte length equals the declared size before committing to cache.</summary>
    public static bool Matches(FileEntry expected, ReadOnlySpan<byte> bytes)
        => bytes.Length == expected.Size && FileDigest.Sha256Hex(bytes) == expected.Hash;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
    };

    /// <summary>Serialize camelCase compact JSON. Null when over the JSON budget.</summary>
    public string? ToJson()
    {
        var s = JsonSerializer.Serialize(this, Json);
        return System.Text.Encoding.UTF8.GetByteCount(s) > MaxJsonBytes ? null : s;
    }

    /// <summary>Parse + validate; null when malformed, oversize or invalid.</summary>
    public static TransferManifest? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || System.Text.Encoding.UTF8.GetByteCount(json!) > MaxJsonBytes)
            return null;
        try
        {
            var m = JsonSerializer.Deserialize<TransferManifest>(json!, Json);
            return Validate(m, out _);
        }
        catch
        {
            return null;
        }
    }
}
