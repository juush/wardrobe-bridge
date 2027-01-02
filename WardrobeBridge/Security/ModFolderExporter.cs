using System.Text.Json;

namespace WardrobeBridge.Security;

/// <summary>
/// Sender-side exporter for the "send a mod to a friend" flow: walks one Penumbra mod folder
/// on disk and builds the 1-mod <see cref="TransferManifest"/> the relay data plane streams.
///
/// Penumbra convention: a mod folder holds its game files MIRRORED at their game paths
/// (e.g. <c>chara/equipment/e0001/model/c0101_top.mdl</c>), plus Penumbra's own metadata and
/// option-config files. Those config files are NOT game content: <c>meta.json</c>,
/// <c>default_mod.json</c>, <c>default.json</c> and every <c>group_*.json</c> are skipped (the
/// same skip rule <see cref="LocalModIndex"/> indexes with, plus the group files).
///
/// Each remaining file becomes a <see cref="TransferManifest.FileEntry"/>: gamePath = the
/// forward-slash folder-relative path, hash = SHA-256, size = exact byte length. The result goes
/// through <see cref="TransferManifest.Validate"/> so the caps the receiver enforces (mods,
/// files, 512 MB/file, 8 GB total, safe paths) are the SAME at the sender: an over-cap folder
/// fails here, not after a doomed offer.
///
/// The mod's display name/author/version come from its meta.json (Penumbra ModMeta: Name,
/// Author, Version) when present; the sender's mod-list name is the fallback (folder name).
/// Pure BCL: no Dalamud, no ImGui — xUnit drives it against temp directories.
/// </summary>
public static class ModFolderExporter
{
    /// <summary>The Penumbra metadata/option-config files that are not game content.</summary>
    public static bool IsSkippedFile(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return true;
        if (fileName.Equals("meta.json", StringComparison.OrdinalIgnoreCase)) return true;
        if (fileName.Equals("default_mod.json", StringComparison.OrdinalIgnoreCase)) return true;
        if (fileName.Equals("default.json", StringComparison.OrdinalIgnoreCase)) return true;
        if (fileName.StartsWith("group_", StringComparison.OrdinalIgnoreCase)
            && fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>One exported file: the manifest entry plus the absolute path on disk (the
    /// sender's GET /sync/modfile route reads the file from here by hash).</summary>
    public sealed record ExportedFile(string Hash, long Size, string GamePath, string FullPath);

    /// <summary>The exporter's result: the validated 1-mod manifest + the disk index the sender
    /// route reads by hash + the summary numbers the offer envelope carries.</summary>
    public sealed record Result(
        TransferManifest Manifest,
        IReadOnlyList<ExportedFile> Files,
        string Name,
        string Author,
        long Bytes);

    /// <summary>The mod's meta.json identity (Name/Author/Version). Missing/unreadable meta →
    /// nulls (the caller falls back to its mod-list name).</summary>
    public static (string? Name, string? Author, string? Version) ReadMeta(string modDir)
    {
        try
        {
            var path = Path.Combine(modDir, "meta.json");
            if (!File.Exists(path)) return (null, null, null);
            using var doc = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return (null, null, null);
            var root = doc.RootElement;
            string? Str(string key)
            {
                foreach (var p in root.EnumerateObject())
                    if (string.Equals(p.Name, key, StringComparison.OrdinalIgnoreCase)
                        && p.Value.ValueKind == JsonValueKind.String)
                        return p.Value.GetString();
                return null;
            }
            return (Str("Name"), Str("Author"), Str("Version"));
        }
        catch
        {
            return (null, null, null);
        }
    }

    /// <summary>Deterministic file list under a mod folder (sorted ordinal by relative path),
    /// with the Penumbra config files skipped. Never throws: an unreadable folder yields what
    /// could be read.</summary>
    public static List<string> EnumerateContentFiles(string modDir)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(modDir) || !Directory.Exists(modDir)) return result;
        try
        {
            foreach (var f in Directory.EnumerateFiles(modDir, "*", SearchOption.AllDirectories))
            {
                if (IsSkippedFile(Path.GetFileName(f))) continue;
                result.Add(f);
            }
        }
        catch
        {
            // unreadable tree: export what we could read
        }
        result.Sort(StringComparer.Ordinal);
        return result;
    }

    /// <summary>
    /// Resolve a mod directory as Penumbra names it (the <c>GetModList</c> key, e.g.
    /// "Halcyon Top" — relative to the mod root) to the absolute folder on disk the exporter
    /// walks. An already-absolute path is returned as-is (the app/Caller may pass one); a
    /// relative name is joined under <paramref name="modRoot"/> and must stay inside it
    /// (a mod directory cannot escape the root). Null when the name is empty or no root is
    /// available (the caller then reports "mod folder not found").
    /// </summary>
    public static string? ResolveModDir(string? modRoot, string? modDirectory)
    {
        if (string.IsNullOrWhiteSpace(modDirectory))
            return null;
        var dir = modDirectory.Trim();
        if (Path.IsPathRooted(dir))
            return dir;
        if (string.IsNullOrWhiteSpace(modRoot))
            return null;
        var rootFull = Path.GetFullPath(modRoot);
        var full = Path.GetFullPath(Path.Combine(rootFull, dir));
        var rootWithSep = rootFull.EndsWith(Path.DirectorySeparatorChar)
            ? rootFull
            : rootFull + Path.DirectorySeparatorChar;
        if (!full.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
            return null;
        return full;
    }

    /// <summary>Export a mod folder to a validated 1-mod manifest. <paramref name="fallbackName"/>
    /// is the sender's mod-list name (used when meta.json has no Name). Null + error when the
    /// folder is missing/empty, a path is unsafe, or any <see cref="TransferManifest.Validate"/>
    /// cap is exceeded (fail closed at the sender: never offer what the receiver would refuse).</summary>
    public static Result? Export(string modDir, string? fallbackName, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(modDir) || !Directory.Exists(modDir))
        {
            error = "mod folder not found";
            return null;
        }
        var fullRoot = Path.GetFullPath(modDir);
        var (metaName, metaAuthor, metaVersion) = ReadMeta(fullRoot);
        var name = FirstNonEmpty(metaName, fallbackName, Path.GetFileName(fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));
        name = Truncate(name.Trim(), TransferManifest.MaxNameChars);
        if (name.Length == 0)
        {
            error = "mod has no name";
            return null;
        }
        var author = Truncate((metaAuthor ?? "").Trim(), TransferManifest.MaxNameChars);
        var version = Truncate((metaVersion ?? "").Trim(), TransferManifest.MaxVersionChars);

        var modFiles = EnumerateContentFiles(fullRoot);
        if (modFiles.Count == 0)
        {
            error = "mod folder has no content files";
            return null;
        }

        var manifest = new TransferManifest();
        var mod = new TransferManifest.ModEntry { Name = name, Author = author, Version = version };
        var exported = new List<ExportedFile>(modFiles.Count);
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long bytes = 0;
        foreach (var file in modFiles)
        {
            var rel = Path.GetRelativePath(fullRoot, file).Replace('\\', '/');
            if (!TransferManifest.IsSafeGamePath(rel))
            {
                error = "unsafe file path in mod folder";
                return null;
            }
            long size;
            try { size = new FileInfo(file).Length; }
            catch
            {
                error = "could not read mod file";
                return null;
            }
            // Zero-byte files are legal content (Validate allows Size >= 0): the receiver
            // materializes them as empty files. Only the per-file cap and the total cap bite.
            if (size > TransferManifest.MaxFileBytes)
            {
                error = "file too large for transfer";
                return null;
            }
            var hash = FileDigest.Sha256FileHex(file);
            if (hash is null)
            {
                error = "could not hash mod file";
                return null;
            }
            // Validate rejects case-insensitive duplicate game paths; check with the same
            // comparer here so the message is the exporter's, not "duplicate game path".
            if (!seenPaths.Add(rel))
            {
                error = "duplicate game path in mod folder";
                return null;
            }
            mod.Files.Add(new TransferManifest.FileEntry { Hash = hash, Size = size, GamePath = rel });
            exported.Add(new ExportedFile(hash, size, rel, file));
            bytes += size;
        }
        manifest.Mods.Add(mod);
        var validated = TransferManifest.Validate(manifest, out var validateError);
        if (validated is null)
        {
            error = validateError ?? "invalid manifest";
            return null;
        }
        return new Result(validated, exported, name, author, bytes);
    }

    /// <summary>The offer's one-line display copy: "Name by Author" (or just the name when no
    /// author is set). Bounded for the card.</summary>
    public static string DisplayLine(string name, string author)
        => string.IsNullOrWhiteSpace(author) ? name : $"{name} by {author}";

    private static string FirstNonEmpty(params string?[] values)
    {
        foreach (var v in values)
            if (!string.IsNullOrWhiteSpace(v)) return v!.Trim();
        return "";
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}
