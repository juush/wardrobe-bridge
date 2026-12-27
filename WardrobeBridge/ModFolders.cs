using System.Text.Json.Nodes;
using Dalamud.Plugin.Services;
using Penumbra.Api.Enums;

namespace WardrobeBridge;

/// <summary>
/// Folders in Penumbra's mod file system.
///
/// Since Penumbra 1.x (Luna) folders are not directories on disk: the mod manager keeps a virtual
/// file system where a folder is just a path prefix in each mod's stored path, and empty folders
/// are listed in the organization file (<c>pluginConfigs/Penumbra/mod_filesystem/organization.json</c>).
/// So:
///  - listing reads every mod's path through the GetModPath IPC and merges in the empty folders
///    from organization.json;
///  - moving a mod calls SetModPath, which makes Penumbra create the folder and save the new path;
///  - creating/deleting a folder edits organization.json (Penumbra reads it on (re)load).
/// Paths are relative to the mod root with '/' separators; "" is the root.
/// </summary>
public sealed class ModFolders
{
    private readonly Penumbra _penumbra;
    private readonly IPluginLog _log;
    private readonly string _defaultPluginConfigsDir;
    private string _organizationFile;

    public ModFolders(Penumbra penumbra, string pluginConfigDirectory, IPluginLog log)
    {
        _penumbra = penumbra;
        _log = log;
        // WardrobeBridge's config dir is pluginConfigs/WardrobeBridge; Penumbra's is a sibling.
        _defaultPluginConfigsDir = Path.GetDirectoryName(
            pluginConfigDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) ?? string.Empty;
        _organizationFile = Path.Combine(_defaultPluginConfigsDir, "Penumbra", "mod_filesystem", "organization.json");
    }

    /// <summary>
    /// The Penumbra config folder: the user's configured path when set, otherwise the Penumbra
    /// folder next to WardrobeBridge's own config folder (i.e. in the same xivlauncher config dir).
    /// Returns null when neither exists.
    /// </summary>
    public string? ResolvePenumbraConfigDir(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var dir = configured.Trim();
            // Accept either the Penumbra config folder itself or its parent pluginConfigs folder.
            var asIs = Directory.Exists(Path.Combine(dir, "mod_filesystem")) || Directory.Exists(Path.Combine(dir, "config"))
                ? dir
                : null;
            if (asIs is not null)
                return Path.GetFullPath(asIs);
            var nested = Path.Combine(dir, "Penumbra");
            if (Directory.Exists(nested))
                return Path.GetFullPath(nested);
            return Path.GetFullPath(dir);
        }

        var detected = Path.Combine(_defaultPluginConfigsDir, "Penumbra");
        return Directory.Exists(detected) ? detected : null;
    }

    /// <summary>Point folder operations at the given Penumbra config folder (null = auto-detect).</summary>
    public void ApplyPenumbraConfigDir(string? configured)
    {
        var dir = ResolvePenumbraConfigDir(configured);
        _organizationFile = dir is null ? string.Empty : Path.Combine(dir, "mod_filesystem", "organization.json");
        DetectedConfigDir = dir;
    }

    /// <summary>The Penumbra config folder currently in use, or null if none was found.</summary>
    public string? DetectedConfigDir { get; private set; }

    public sealed class BridgeException(string message, int status) : Exception(message)
    {
        public int Status { get; } = status;
    }

    /// <summary>Normalised relative folder path ("a/b"), or "" for the root.</summary>
    public static string NormalizeFolder(string? folder)
    {
        var raw = (folder ?? string.Empty).Replace('\\', '/').Trim();
        var parts = raw.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in parts)
        {
            if (part is "." or ".." || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || part.Contains(':') ||
                part != part.Trim())
                throw new BridgeException($"Invalid folder name '{part}'.", 400);
        }
        return string.Join('/', parts);
    }

    /// <summary>Folder a mod currently sits in ("" for root), from Penumbra's mod file system.</summary>
    public string FolderOf(string modDirectory)
        => _penumbra.ModPathInfo(modDirectory)?.Folder ?? string.Empty;

    /// <summary>All folders with their (recursive) mod counts, sorted.</summary>
    public List<object> List()
    {
        if (!_penumbra.IsAvailable)
            throw new BridgeException("Penumbra is not available.", 409);

        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var dir in _penumbra.ModList().Keys)
        {
            var folder = FolderOf(dir);
            while (folder.Length > 0 && folders.Add(folder))
            {
                counts[folder] = counts.GetValueOrDefault(folder) + 1;
                var i = folder.LastIndexOf('/');
                folder = i > 0 ? folder[..i] : string.Empty;
            }
        }

        // Empty folders (and ancestors of non-empty ones) come from the organization file.
        foreach (var path in ReadOrganizationFolders())
            folders.Add(path);

        return folders
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .Select(f => (object)new
            {
                path = f,
                name = f.Contains('/') ? f[(f.LastIndexOf('/') + 1)..] : f,
                mod_count = counts.GetValueOrDefault(f),
            })
            .ToList();
    }

    public object Create(string? path)
    {
        var rel = NormalizeFolder(path);
        if (rel.Length == 0)
            throw new BridgeException("Folder path is empty.", 400);

        var existing = ReadOrganizationFolders();
        if (existing.Any(f => string.Equals(f, rel, StringComparison.OrdinalIgnoreCase)))
            throw new BridgeException("Folder already exists.", 409);

        AddOrganizationFolder(rel);
        return new { folder = rel };
    }

    public object Delete(string? path, bool force)
    {
        var rel = NormalizeFolder(path);
        if (rel.Length == 0)
            throw new BridgeException("Cannot delete the mod root.", 400);

        var folders = ListPaths();
        if (!folders.Contains(rel, StringComparer.OrdinalIgnoreCase))
            throw new BridgeException("Folder not found.", 404);

        var prefix = rel + "/";
        var nested = folders.Where(f => f.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList();
        var mods = _penumbra.ModList().Keys
            .Where(d => IsInFolder(FolderOf(d), rel))
            .ToList();

        if (mods.Count > 0 && !force)
            throw new BridgeException(
                $"Folder is not empty ({mods.Count} mod(s)). Pass force to delete it with its contents.", 409);

        // Force: delete the mods inside (Penumbra removes their settings), then the folder entries.
        foreach (var dir in mods)
        {
            var ec = _penumbra.DeleteMod(dir);
            if (ec != PenumbraApiEc.Success && ec != PenumbraApiEc.NothingChanged)
                throw new BridgeException($"Penumbra returned {ec} while deleting mod '{dir}'.", 409);
        }

        RemoveOrganizationFolders(f => string.Equals(f, rel, StringComparison.OrdinalIgnoreCase) ||
                                       f.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

        return new { deleted = rel };
    }

    /// <summary>Move a mod into a folder ("" = root) through Penumbra.</summary>
    public MoveResult MoveMod(string modDirectory, string? folder)
    {
        if (!_penumbra.ModList().ContainsKey(modDirectory))
            throw new BridgeException($"Mod '{modDirectory}' not found.", 404);

        var relFolder = NormalizeFolder(folder);
        var info = _penumbra.ModPathInfo(modDirectory)
                   ?? throw new BridgeException($"Mod '{modDirectory}' has no path in Penumbra.", 409);

        if (string.Equals(info.Folder, relFolder, StringComparison.OrdinalIgnoreCase))
            return new MoveResult(relFolder, modDirectory, false);

        var sortName = string.IsNullOrWhiteSpace(info.Name) ? modDirectory : info.Name;
        var newPath = relFolder.Length == 0 ? sortName : relFolder + "/" + sortName;

        if (relFolder.Length > 0)
            AddOrganizationFolder(relFolder);

        // SetModPath moves the node in Penumbra's file system, creating folders in the path as
        // needed and saving the new Folder value for the mod.
        var ec = _penumbra.SetModPath(modDirectory, newPath);
        if (ec != PenumbraApiEc.Success)
            throw new BridgeException($"Penumbra returned {ec} while moving the mod to '{newPath}'.", 409);

        return new MoveResult(relFolder, modDirectory, true);
    }

    /// <summary>
    /// Duplicate a mod: copy its directory on disk to a new directory and add that to Penumbra.
    /// The original stays where it is. Returns the new mod directory name.
    /// </summary>
    public string CopyMod(string modDirectory)
    {
        if (!_penumbra.ModList().ContainsKey(modDirectory))
            throw new BridgeException($"Mod '{modDirectory}' not found.", 404);

        var root = _penumbra.ModRoot();
        if (string.IsNullOrWhiteSpace(root))
            throw new BridgeException("Penumbra mod directory not available.", 409);

        var source = Path.Combine(root, modDirectory);
        if (!Directory.Exists(source))
            throw new BridgeException($"Mod directory '{modDirectory}' is missing on disk.", 404);

        // Pick a name that doesn't collide with an existing mod directory.
        var baseName = modDirectory;
        var candidate = $"{baseName} (copy)";
        var n = 2;
        while (Directory.Exists(Path.Combine(root, candidate)) || _penumbra.ModList().ContainsKey(candidate))
        {
            candidate = $"{baseName} (copy {n})";
            n++;
        }

        CopyDirectory(source, Path.Combine(root, candidate));

        var ec = _penumbra.AddMod(candidate);
        if (ec != PenumbraApiEc.Success)
        {
            try { Directory.Delete(Path.Combine(root, candidate), true); } catch { /* best effort */ }
            throw new BridgeException($"Penumbra returned {ec} while adding the copy '{candidate}'.", 409);
        }

        return candidate;
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.GetFiles(source))
        {
            var dest = Path.Combine(target, Path.GetFileName(file));
            File.Copy(file, dest, overwrite: true);
        }
        foreach (var dir in Directory.GetDirectories(source))
        {
            CopyDirectory(dir, Path.Combine(target, Path.GetFileName(dir)));
        }
    }

    /// <summary>
    /// Put mods into the trash folder: moves them under <c>_trash/</c> in Penumbra's folder tree
    /// (so they can still be restored by dragging them back out), remembering where each came from
    /// in <c>mod_filesystem/trash.json</c> so ClearTrash can delete the original copies.
    /// Returns the mod ids that were trashed.
    /// </summary>
    public List<string> TrashMods(IEnumerable<string> modDirectories)
    {
        var trashed = new List<string>();
        var record = ReadTrash() ?? new JsonObject();

        foreach (var dir in modDirectories.Distinct(StringComparer.Ordinal))
        {
            var list = _penumbra.ModList();
            if (!list.TryGetValue(dir, out var name))
                continue;

            var info = _penumbra.ModPathInfo(dir);
            var original = info?.Folder ?? string.Empty;
            var sortName = string.IsNullOrWhiteSpace(info?.Name) ? dir : info!.Value.Name;

            // A mod that is already in the trash keeps its original folder.
            var inTrash = IsInFolder(original, TrashFolder);
            if (inTrash && record[dir] is { } existing)
            {
                original = existing["folder"]?.GetValue<string>() ?? original;
            }

            var target = UniqueTrashFolder(dir, record);
            var newPath = TrashFolder + "/" + target + "/" + sortName;

            var ec = _penumbra.SetModPath(dir, newPath);
            if (ec != PenumbraApiEc.Success)
                throw new BridgeException($"Penumbra returned {ec} while moving '{dir}' to the trash.", 409);

            if (!inTrash)
            {
                record[dir] = new JsonObject
                {
                    ["folder"] = original,
                    ["path"] = newPath,
                };
            }

            trashed.Add(dir);
        }

        AddOrganizationFolder(TrashFolder);
        SaveTrash(record);
        return trashed;
    }

    /// <summary>Permanently delete everything inside the trash folder (mods via Penumbra, then the folder).</summary>
    public List<string> EmptyTrash()
    {
        var dirs = _penumbra.ModList().Keys.Where(d => IsInFolder(FolderOf(d), TrashFolder)).ToList();
        foreach (var dir in dirs)
        {
            var ec = _penumbra.DeleteMod(dir);
            if (ec != PenumbraApiEc.Success && ec != PenumbraApiEc.NothingChanged)
                throw new BridgeException($"Penumbra returned {ec} while deleting '{dir}' from the trash.", 409);
        }

        RemoveOrganizationFolders(f => IsInFolder(f, TrashFolder));
        SaveTrash(new JsonObject());

        // The second pass drops any mods that were moved into the trash while the first pass ran.
        foreach (var dir in _penumbra.ModList().Keys.Where(d => IsInFolder(FolderOf(d), TrashFolder)).ToList())
        {
            var ec = _penumbra.DeleteMod(dir);
            if (ec != PenumbraApiEc.Success && ec != PenumbraApiEc.NothingChanged)
                throw new BridgeException($"Penumbra returned {ec} while deleting '{dir}' from the trash.", 409);
            dirs.Add(dir);
        }

        return dirs;
    }

    private const string TrashFolder = "_trash";

    /// <summary>Folder name inside the trash for this mod, avoiding collisions with other trashed mods.</summary>
    private string UniqueTrashFolder(string dir, JsonObject record)
    {
        var existing = new HashSet<string>(
            _penumbra.ModList().Keys.Where(d => IsInFolder(FolderOf(d), TrashFolder)).Select(FolderOf),
            StringComparer.OrdinalIgnoreCase);
        var baseName = dir;
        var candidate = baseName;
        var n = 1;
        while (existing.Contains(TrashFolder + "/" + candidate) ||
               _penumbra.ModPathInfo(dir) is { } info && info.Folder == TrashFolder + "/" + candidate)
        {
            n++;
            candidate = $"{baseName} ({n})";
        }
        return candidate;
    }

    private JsonObject? ReadTrash()
    {
        var file = TrashFile();
        if (file.Length == 0 || !File.Exists(file))
            return null;
        try
        {
            return JsonNode.Parse(File.ReadAllText(file)) as JsonObject;
        }
        catch (Exception e)
        {
            _log.Warning(e, $"WardrobeBridge: could not read {file}");
            return null;
        }
    }

    private void SaveTrash(JsonObject record)
    {
        var file = TrashFile();
        if (file.Length == 0)
            return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, record.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception e)
        {
            _log.Warning(e, $"WardrobeBridge: could not write {file}");
        }
    }

    private string TrashFile()
        => _organizationFile.Length == 0
            ? string.Empty
            : Path.Combine(Path.GetDirectoryName(_organizationFile)!, "trash.json");

    public sealed record MoveResult(string Folder, string Directory, bool Moved);

    private static bool IsInFolder(string folder, string parent)
        => string.Equals(folder, parent, StringComparison.OrdinalIgnoreCase) ||
           folder.StartsWith(parent + "/", StringComparison.OrdinalIgnoreCase);

    private List<string> ListPaths()
        => List().Select(f => (string)f.GetType().GetProperty("path")!.GetValue(f)!).ToList();

    #region organization.json

    private JsonObject? ReadOrganization()
    {
        if (_organizationFile.Length == 0 || !File.Exists(_organizationFile))
            return null;
        try
        {
            return JsonNode.Parse(File.ReadAllText(_organizationFile)) as JsonObject;
        }
        catch (Exception e)
        {
            _log.Warning(e, $"WardrobeBridge: could not read {_organizationFile}");
            return null;
        }
    }

    private List<string> ReadOrganizationFolders()
    {
        var result = new List<string>();
        var org = ReadOrganization();
        if (org?["Folders"] is not JsonObject folders)
            return result;

        foreach (var (key, _) in folders)
        {
            try { result.Add(NormalizeFolder(key)); }
            catch (BridgeException) { /* ignore malformed entries */ }
        }
        return result.Where(f => f.Length > 0).ToList();
    }

    private void WriteOrganization(JsonObject org)
    {
        if (_organizationFile.Length == 0)
            throw new BridgeException("Penumbra configuration directory not found.", 409);
        Directory.CreateDirectory(Path.GetDirectoryName(_organizationFile)!);
        var tmp = _organizationFile + ".wb.tmp";
        File.WriteAllText(tmp, org.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, _organizationFile, true);
    }

    /// <summary>Add a folder and its ancestors to organization.json's Folders map.</summary>
    private void AddOrganizationFolder(string path)
    {
        var org = ReadOrganization() ?? new JsonObject { ["Version"] = 1, ["Folders"] = new JsonObject(), ["Separators"] = new JsonObject() };
        if (org["Folders"] is not JsonObject folders)
            org["Folders"] = folders = new JsonObject();

        var changed = false;
        var parts = path.Split('/');
        for (var i = 0; i < parts.Length; i++)
        {
            var key = string.Join('/', parts.Take(i + 1));
            var exists = folders.Any(kv => string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase));
            if (!exists)
            {
                folders[key] = new JsonObject();
                changed = true;
            }
        }
        if (changed)
            WriteOrganization(org);
    }

    private void RemoveOrganizationFolders(Func<string, bool> predicate)
    {
        var org = ReadOrganization();
        if (org?["Folders"] is not JsonObject folders)
            return;

        var keys = folders.Select(kv => kv.Key).Where(predicate).ToList();
        if (keys.Count == 0)
            return;
        foreach (var key in keys)
            folders.Remove(key);
        WriteOrganization(org);
    }

    #endregion
}
