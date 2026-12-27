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

    public sealed record ModMetaEntry(string? Description, string? Author, string? Version, string? Image);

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
            var entry = new ModMetaEntry(
                json.Value<string>("Description"),
                json.Value<string>("Author"),
                json.Value<string>("Version"),
                ResolveImage(modDirectory, json));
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
    /// `Preview` / `Thumbnail`, or a URL inside `Website` is NOT used (that is the mod page).
    /// If meta.json names none, the mod folder is scanned for loose image files (preferring
    /// names like preview / image / thumbnail / header, at the folder root or in an
    /// images/ preview/ folder). Returns the path of the image inside the mod folder, or null.
    /// </summary>
    private string? ResolveImage(string modDirectory, JObject json)
    {
        var root = _penumbra.ModRoot();
        if (string.IsNullOrWhiteSpace(root)) return null;
        var modDir = Path.Combine(root, modDirectory);

        foreach (var key in new[] { "Image", "ImagePath", "Picture", "Preview", "Thumbnail" })
        {
            var value = json.Value<string>(key);
            if (string.IsNullOrWhiteSpace(value)) continue;
            value = value.Trim();
            // Remote URLs would need a network fetch; only local files in the mod folder are served.
            if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                value.Contains(':')) continue;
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
        try
        {
            foreach (var f in Directory.EnumerateFiles(modDir))
                if (IsImageFile(f)) candidates.Add(f);
            foreach (var sub in new[] { "images", "preview", "previews", "thumbs", "thumbnails" })
            {
                var dir = Path.Combine(modDir, sub);
                if (!Directory.Exists(dir)) continue;
                foreach (var f in Directory.EnumerateFiles(dir))
                    if (IsImageFile(f)) candidates.Add(f);
            }
        }
        catch
        {
            return null;
        }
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

    private static readonly ModMetaEntry Empty = new(null, null, null, null);

    /// <summary>
    /// The game paths a mod actually redirects in the current selection: the default_mod.json
    /// Files plus the Files of the selected option in every group. Mirrors what Penumbra applies
    /// to the collection cache (unselected options contribute nothing), so overlapping paths
    /// between two mods here are real conflicts, not just shared potential items.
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
        AddFiles(files, Path.Combine(dir, "default_mod.json"), null);
        foreach (var groupFile in Directory.EnumerateFiles(dir, "group_*.json"))
        {
            try
            {
                var group = JObject.Parse(File.ReadAllText(groupFile));
                var groupName = group.Value<string>("Name");
                if (string.IsNullOrEmpty(groupName))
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

    private static void AddFiles(HashSet<string> files, string path, string? _)
    {
        try
        {
            if (!File.Exists(path))
                return;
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
