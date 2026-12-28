using Dalamud.Plugin.Services;
using Newtonsoft.Json.Linq;

namespace WardrobeBridge;

/// <summary>
/// Reads mod metadata (description, author, version) from Penumbra's meta.json on disk.
/// Penumbra's IPC API does not expose descriptions, so the plugin reads the mod folder directly.
/// </summary>
public sealed class ModMeta
{
    private readonly Penumbra _penumbra;
    private readonly IPluginLog _log;
    private readonly Dictionary<string, (DateTime Mtime, ModMetaEntry Entry)> _cache = new();

    public ModMeta(Penumbra penumbra, IPluginLog log)
    {
        _penumbra = penumbra;
        _log = log;
    }

    public sealed record ModMetaEntry(string? Description, string? Author, string? Version, string? Image, IReadOnlyList<string>? ExtraImages = null);

    public ModMetaEntry Get(string modDirectory)
    {
        var root = _penumbra.ModRoot();
        if (string.IsNullOrWhiteSpace(root))
            return Empty;

        var path = Path.Combine(root, modDirectory, "meta.json");
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
                return Empty;

            if (_cache.TryGetValue(path, out var cached) && cached.Mtime == info.LastWriteTimeUtc)
                return cached.Entry;

            var json = JObject.Parse(File.ReadAllText(path));
            var image = ResolveImage(modDirectory, json);
            var extraImages = ScanImages(modDirectory, image);
            var entry = new ModMetaEntry(
                json.Value<string>("Description"),
                json.Value<string>("Author"),
                json.Value<string>("Version"),
                image,
                extraImages);
            _cache[path] = (info.LastWriteTimeUtc, entry);
            return entry;
        }
        catch (Exception e)
        {
            _log.Warning(e, $"WardrobeBridge: could not read meta for '{modDirectory}'");
            return Empty;
        }
    }

    /// <summary>
    /// The mod's preview image, if its meta.json names one: `Image` / `ImagePath` / `Picture` /
    /// `Preview` / `Thumbnail` (keys matched case-insensitively). A local path is returned
    /// relative to the mod folder; an http(s) URL is returned as-is and fetched by the app.
    /// A URL inside `Website` is NOT used (that is the mod page).
    /// If meta.json names none, the mod folder is scanned for loose image files (preferring
    /// names like preview / image / thumbnail / header, at the folder root or in an
    /// images/ preview/ folder). Returns the path or URL, or null.
    /// </summary>
    private string? ResolveImage(string modDirectory, JObject json)
    {
        var root = _penumbra.ModRoot();
        if (string.IsNullOrWhiteSpace(root)) return null;
        var modDir = Path.Combine(root, modDirectory);

        foreach (var key in new[] { "Image", "ImagePath", "Picture", "Preview", "Thumbnail" })
        {
            var token = json.GetValue(key, StringComparison.OrdinalIgnoreCase);
            var value = token?.Type == JTokenType.String ? token.Value<string>() : null;
            if (string.IsNullOrWhiteSpace(value)) continue;
            value = value.Trim();
            // Remote URLs are passed to the app, which downloads them itself (https only).
            if (value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                value.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                return value;
            // Other schemes (data:, file:, drive paths) are not served.
            if (value.Contains(':')) continue;
            var rel = value.Replace('\\', '/').TrimStart('/');
            if (rel.Split('/').Any(part => part == "..")) continue;
            var full = Path.Combine(modDir, rel.Replace('/', Path.DirectorySeparatorChar));
            if (!IsImageFile(full) || !File.Exists(full)) continue;
            return rel;
        }

        // No meta.json image field: scan the mod folder for loose image files.
        return ScanForImage(modDir);
    }

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp" };

    private static bool IsImageFile(string path) => ImageExtensions.Contains(Path.GetExtension(path));

    /// <summary>
    /// Look for a preview image inside the mod folder: first a mod-root image, then the
    /// images/ preview/ thumbs/ subfolders. Prefers an obvious name (preview, image, thumbnail,
    /// header, banner, cover) over the first image found. Never recurses deeper than 2 levels.
    /// </summary>
    private static string? ScanForImage(string modDir)
    {
        if (!Directory.Exists(modDir)) return null;
        var candidates = new List<string>();
        CollectImages(modDir, 2, candidates);
        if (candidates.Count == 0) return null;

        var preferred = new[] { "preview", "image", "thumbnail", "thumb", "header", "banner", "cover" };
        var best = candidates
            .OrderByDescending(f => preferred.Any(p =>
                Path.GetFileNameWithoutExtension(f).Contains(p, StringComparison.OrdinalIgnoreCase)))
            .ThenBy(f => f.Length)
            .ThenBy(f => f, StringComparer.OrdinalIgnoreCase)
            .First();
        return Path.GetRelativePath(modDir, best).Replace('\\', '/');
    }

    /// <summary>
    /// All preview images found in the mod folder (root plus up to two levels of subfolders),
    /// keeping <paramref name="primary"/> first when it is a local file. Used for the detail
    /// card's image gallery.
    /// </summary>
    private IReadOnlyList<string>? ScanImages(string modDirectory, string? primary)
    {
        var root = _penumbra.ModRoot();
        if (string.IsNullOrWhiteSpace(root)) return null;
        var modDir = Path.Combine(root, modDirectory);
        if (!Directory.Exists(modDir)) return null;
        var found = new List<string>();
        CollectImages(modDir, 2, found);
        if (found.Count == 0) return null;
        var preferred = new[] { "preview", "image", "thumbnail", "thumb", "header", "banner", "cover" };
        var ordered = found
            .Select(f => Path.GetRelativePath(modDir, f).Replace('\\', '/'))
            .OrderByDescending(rel => preferred.Any(p =>
                Path.GetFileNameWithoutExtension(rel).Contains(p, StringComparison.OrdinalIgnoreCase)))
            .ThenBy(rel => rel.Length)
            .ThenBy(rel => rel, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (!string.IsNullOrEmpty(primary) && ordered.Remove(primary))
            ordered.Insert(0, primary);
        return ordered;
    }

    /// <summary>
    /// Collect image files under <paramref name="dir"/> up to <paramref name="depth"/> subfolder
    /// levels deep (0 = files directly in dir). Unreadable folders are skipped.
    /// </summary>
    private static void CollectImages(string dir, int depth, List<string> found)
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir))
                if (IsImageFile(f)) found.Add(f);
        }
        catch
        {
            return;
        }
        if (depth <= 0) return;
        IEnumerable<string> subdirs;
        try
        {
            subdirs = Directory.EnumerateDirectories(dir);
        }
        catch
        {
            return;
        }
        foreach (var sub in subdirs)
            CollectImages(sub, depth - 1, found);
    }

    /// <summary>Forget all cached metadata so the next Get re-reads meta.json and rescans folders.</summary>
    public void ClearCache() => _cache.Clear();

    private static readonly ModMetaEntry Empty = new(null, null, null, null, null);

    /// <summary>
    /// True when the mod has an on-disk definition file (live or .bak): a default_mod.json or a
    /// group_*.json, which carries its option->files mapping.
    /// </summary>
    public bool HasDefinition(string modDirectory)
    {
        var root = _penumbra.ModRoot();
        if (string.IsNullOrWhiteSpace(root))
            return false;
        var dir = Path.Combine(root, modDirectory);
        if (!Directory.Exists(dir))
            return false;
        return FindModFile(dir, "default_mod.json", "default_mod.json.bak") is not null || GroupFiles(dir).Any();
    }

    /// <summary>
    /// The game paths a mod actually redirects in the current selection: the default_mod.json
    /// Files plus the Files of the selected option in every group. Mirrors what Penumbra applies
    /// to the collection cache (unselected options contribute nothing), so overlapping paths
    /// between two mods here are real conflicts, not just shared potential items.
    ///
    /// Penumbra 1.7.x keeps its live mod data in mod_data.db and leaves the old JSON definitions
    /// on disk as *.json.bak, so prefer the live JSON when present and read the .bak otherwise.
    /// The selected option names come from Penumbra's IPC (CurrentSettings), so which files apply
    /// always follows the live selection; only the option->files mapping is read from disk.
    /// </summary>
    public string[] AppliedFiles(string modDirectory, Dictionary<string, List<string>> selected)
    {
        var root = _penumbra.ModRoot();
        if (string.IsNullOrWhiteSpace(root))
            return Array.Empty<string>();
        var dir = Path.Combine(root, modDirectory);
        if (!Directory.Exists(dir))
            return Array.Empty<string>();

        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddFiles(files, FindModFile(dir, "default_mod.json", "default_mod.json.bak"));
        var seenGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var groupFile in GroupFiles(dir))
        {
            try
            {
                var group = JObject.Parse(File.ReadAllText(groupFile));
                var groupName = group.Value<string>("Name");
                if (string.IsNullOrEmpty(groupName) || !seenGroups.Add(groupName))
                    continue;
                var chosen = selected.TryGetValue(groupName, out var sel) ? sel : new List<string>();
                if (group["Options"] is not JArray options)
                    continue;
                foreach (var opt in options.OfType<JObject>())
                {
                    var optName = opt.Value<string>("Name");
                    if (optName is null || !chosen.Contains(optName, StringComparer.OrdinalIgnoreCase))
                        continue;
                    AddFileKeys(files, opt["Files"] as JObject);
                }
            }
            catch (Exception e)
            {
                _log.Warning(e, $"WardrobeBridge: could not read group file '{groupFile}'");
            }
        }
        return files.ToArray();
    }

    /// <summary>
    /// The existing path of a mod definition file, preferring the live name over Penumbra's
    /// .bak of it (null when neither exists).
    /// </summary>
    private static string? FindModFile(string dir, string live, string backup)
    {
        var path = Path.Combine(dir, live);
        if (File.Exists(path)) return path;
        path = Path.Combine(dir, backup);
        return File.Exists(path) ? path : null;
    }

    /// <summary>
    /// The mod's group definition files, live group_*.json first, then group_*.json.bak for
    /// groups that only exist as backups (Penumbra 1.7.x migrated the live data into mod_data.db).
    /// </summary>
    private static IEnumerable<string> GroupFiles(string dir)
    {
        var live = new List<string>();
        var backup = new List<string>();
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir))
            {
                var name = Path.GetFileName(f);
                if (!name.StartsWith("group_", StringComparison.OrdinalIgnoreCase)) continue;
                if (name.EndsWith(".json.bak", StringComparison.OrdinalIgnoreCase)) backup.Add(f);
                else if (name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) live.Add(f);
            }
        }
        catch
        {
            yield break;
        }
        foreach (var f in live) yield return f;
        foreach (var f in backup) yield return f;
    }

    private static void AddFiles(HashSet<string> files, string? path)
    {
        if (path is null)
            return;
        try
        {
            var json = JObject.Parse(File.ReadAllText(path));
            AddFileKeys(files, json["Files"] as JObject);
        }
        catch
        {
            // Unreadable mod file: contributes nothing, same as a mod with no files.
        }
    }

    private static void AddFileKeys(HashSet<string> files, JObject? obj)
    {
        if (obj is null)
            return;
        foreach (var prop in obj.Properties())
            files.Add(prop.Name);
    }
}
