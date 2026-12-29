using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Penumbra.Api.Enums;
using Penumbra.Api.IpcSubscribers;

namespace WardrobeBridge;

/// <summary>Thin wrapper around Penumbra's IPC API (Penumbra.Api NuGet package).</summary>
public sealed class Penumbra : IDisposable
{
    private readonly IPluginLog _log;

    private readonly GetModList _getModList;
    private readonly GetCollections _getCollections;
    private readonly GetCollection _getCollection;
    private readonly GetCollectionForObject _getCollectionForObject;
    private readonly IObjectTable _objects;
    private readonly IFramework _framework;
    private readonly GetAllModSettings _getAllModSettings;
    private readonly GetCurrentModSettings _getCurrentModSettings;
    private readonly GetAvailableModSettings _getAvailableModSettings;
    private readonly TrySetMod _trySetMod;
    private readonly TrySetModSetting _trySetModSetting;
    private readonly TrySetModSettings _trySetModSettings;
    private readonly GetModPath _getModPath;
    private readonly GetModDirectory _getModDirectory;
    private readonly SetModPath _setModPath;
    private readonly ResolvePlayerPath _resolvePlayerPath;
    private readonly DeleteMod _deleteMod;
    private readonly ReloadMod _reloadMod;
    private readonly AddMod _addMod;
    private readonly InstallMod _installMod;
    private readonly GetChangedItems _getChangedItems;

    public Penumbra(IDalamudPluginInterface pi, IObjectTable objects, IFramework framework, IPluginLog log)
    {
        _log = log;
        _objects = objects;
        _framework = framework;
        _getModList = new GetModList(pi);
        _getCollections = new GetCollections(pi);
        _getCollection = new GetCollection(pi);
        _getCollectionForObject = new GetCollectionForObject(pi);
        _getAllModSettings = new GetAllModSettings(pi);
        _getCurrentModSettings = new GetCurrentModSettings(pi);
        _getAvailableModSettings = new GetAvailableModSettings(pi);
        _trySetMod = new TrySetMod(pi);
        _trySetModSetting = new TrySetModSetting(pi);
        _trySetModSettings = new TrySetModSettings(pi);
        _getModPath = new GetModPath(pi);
        _getModDirectory = new GetModDirectory(pi);
        _setModPath = new SetModPath(pi);
        _resolvePlayerPath = new ResolvePlayerPath(pi);
        _deleteMod = new DeleteMod(pi);
        _reloadMod = new ReloadMod(pi);
        _addMod = new AddMod(pi);
        _installMod = new InstallMod(pi);
        _getChangedItems = new GetChangedItems(pi);
    }

    /// <summary>True when Penumbra's IPC endpoints are available.</summary>
    public bool IsAvailable
    {
        get
        {
            try
            {
                _ = _getModList.Invoke();
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    /// <summary>Directory name -> display name.</summary>
    public Dictionary<string, string> ModList()
    {
        try { return _getModList.Invoke(); }
        catch (Exception e)
        {
            _log.Warning(e, "WardrobeBridge: GetModList failed");
            return new();
        }
    }

    public Dictionary<Guid, string> Collections()
    {
        try { return _getCollections.Invoke(); }
        catch (Exception e)
        {
            _log.Warning(e, "WardrobeBridge: GetCollections failed");
            return new();
        }
    }

    /// <summary>
    /// Resolve the collection to act in: configured name/id, else the collection actually applied to the
    /// local player (individual assignment or default), else the game's current collection.
    /// </summary>
    public (Guid Id, string Name)? ActiveCollection(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var all = Collections();
            if (Guid.TryParse(configured, out var g) && all.TryGetValue(g, out var n))
                return (g, n);
            foreach (var kv in all)
                if (string.Equals(kv.Value, configured, StringComparison.OrdinalIgnoreCase))
                    return (kv.Key, kv.Value);
        }

        try
        {
            var playerIndex = _framework.RunOnFrameworkThread(() => _objects.LocalPlayer?.ObjectIndex).GetAwaiter().GetResult();
            if (playerIndex is { } idx)
            {
                var (valid, _, effective) = _getCollectionForObject.Invoke(idx);
                if (valid && effective.Id != Guid.Empty)
                    return effective;
            }
        }
        catch (Exception e)
        {
            _log.Warning(e, "WardrobeBridge: GetCollectionForObject failed");
        }

        try
        {
            var current = _getCollection.Invoke(ApiCollectionType.Current);
            if (current is { } c && c.Id != Guid.Empty)
                return c;
        }
        catch (Exception e)
        {
            _log.Warning(e, "WardrobeBridge: GetCollection(Current) failed");
        }

        return null;
    }

    /// <summary>
    /// All mod settings for a collection in one IPC call, including inherited state. Mods without
    /// any settings are absent from the result.
    /// </summary>
    public Dictionary<string, (bool Enabled, int Priority)> ModStates(Guid collectionId)
    {
        try
        {
            var (ec, settings) = _getAllModSettings.Invoke(collectionId, false, false, 0);
            if (ec != PenumbraApiEc.Success || settings is null)
                return new();
            return settings.ToDictionary(kv => kv.Key, kv => (kv.Value.Item1, kv.Value.Item2));
        }
        catch (Exception e)
        {
            _log.Warning(e, "WardrobeBridge: GetAllModSettings failed");
            return new();
        }
    }

    /// <summary>Per-mod enabled state and priority in a collection. Missing mods have no settings.</summary>
    public (bool Enabled, int Priority)? GetState(Guid collectionId, string modDirectory)
        => ModStates(collectionId).TryGetValue(modDirectory, out var s) ? s : null;

    /// <summary>
    /// The mod's available option groups: group name -> (option names, group type). Empty if the mod has
    /// no options or is missing.
    /// </summary>
    public Dictionary<string, (string[] Options, GroupType Type)> AvailableSettings(string modDirectory)
    {
        try
        {
            var settings = _getAvailableModSettings.Invoke(modDirectory, string.Empty);
            if (settings is null)
                return new();
            return settings.ToDictionary(kv => kv.Key, kv => (kv.Value.Item1, kv.Value.Item2));
        }
        catch (Exception e)
        {
            _log.Warning(e, "WardrobeBridge: GetAvailableModSettings failed");
            return new();
        }
    }

    /// <summary>Current selected options for a mod in a collection: group name -> selected option names.</summary>
    public Dictionary<string, List<string>> CurrentSettings(Guid collectionId, string modDirectory)
    {
        try
        {
            var (ec, settings) = _getCurrentModSettings.Invoke(collectionId, modDirectory, string.Empty, false);
            if (ec != PenumbraApiEc.Success || settings is null)
                return new();
            return settings.Value.Item3 ?? new();
        }
        catch (Exception e)
        {
            _log.Warning(e, "WardrobeBridge: GetCurrentModSettings failed");
            return new();
        }
    }

    public PenumbraApiEc SetModSetting(Guid collectionId, string modDirectory, string groupName, string optionName)
    {
        try { return _trySetModSetting.Invoke(collectionId, modDirectory, groupName, optionName, string.Empty); }
        catch (Exception e)
        {
            _log.Warning(e, "WardrobeBridge: TrySetModSetting failed");
            return PenumbraApiEc.UnknownError;
        }
    }

    public PenumbraApiEc SetModSettings(Guid collectionId, string modDirectory, string groupName, IReadOnlyList<string> optionNames)
    {
        try { return _trySetModSettings.Invoke(collectionId, modDirectory, groupName, optionNames, string.Empty); }
        catch (Exception e)
        {
            _log.Warning(e, "WardrobeBridge: TrySetModSettings failed");
            return PenumbraApiEc.UnknownError;
        }
    }

    /// <summary>
    /// Ask Penumbra where the local player's copy of a game file lives on disk (the active mod file if a
    /// mod replaces it, otherwise the game's own path). Returns null if resolution fails.
    /// </summary>
    public string? ResolvePlayerPath(string gamePath)
    {
        try { return _resolvePlayerPath.Invoke(gamePath); }
        catch (Exception e)
        {
            _log.Debug($"WardrobeBridge: ResolvePlayerPath failed: {e.Message}");
            return null;
        }
    }

    /// <summary>Root folder on disk where Penumbra keeps its mods.</summary>
    public string? ModRoot()
    {
        try
        {
            var dir = _getModDirectory.Invoke();
            return string.IsNullOrWhiteSpace(dir) ? null : dir;
        }
        catch (Exception e)
        {
            _log.Warning(e, "WardrobeBridge: GetModDirectory failed");
            return null;
        }
    }

    /// <summary>Full path of a mod's folder, or null if not found.</summary>
    public string? ModPath(string modDirectory)
    {
        try
        {
            var (ec, path, _, _) = _getModPath.Invoke(modDirectory, string.Empty);
            return ec == PenumbraApiEc.Success && !string.IsNullOrWhiteSpace(path) ? path : null;
        }
        catch (Exception e)
        {
            _log.Warning(e, "WardrobeBridge: GetModPath failed");
            return null;
        }
    }

    /// <summary>Folder and sort name of a mod in Penumbra's mod file system, or null if missing. Folder is "" at root.</summary>
    public (string Folder, string Name)? ModPathInfo(string modDirectory)
    {
        try
        {
            var (ec, path, _, _) = _getModPath.Invoke(modDirectory, string.Empty);
            if (ec != PenumbraApiEc.Success || string.IsNullOrWhiteSpace(path))
                return null;
            path = path.Replace('\\', '/').Trim('/');
            var slash = path.LastIndexOf('/');
            return slash < 0 ? (string.Empty, path) : (path[..slash], path[(slash + 1)..]);
        }
        catch (Exception e)
        {
            _log.Warning(e, "WardrobeBridge: GetModPath failed");
            return null;
        }
    }

    /// <summary>
    /// Ask Penumbra to move a mod to a new path in its mod file system. The path is
    /// "Folder/Name" or just "Name" for the root; folders in the path are created by Penumbra.
    /// </summary>
    public PenumbraApiEc SetModPath(string modDirectory, string newRelativePath)
    {
        // NOTE: the IPC subscriber signature is Invoke(modDirectory, newPath, modName = "") — it
        // reorders the arguments before sending (provider expects directory, name, path). Passing
        // "" as the second argument sends an empty path and Penumbra answers InvalidArgument.
        try { return _setModPath.Invoke(modDirectory, newRelativePath); }
        catch (Exception e)
        {
            _log.Warning(e, "WardrobeBridge: SetModPath failed");
            return PenumbraApiEc.UnknownError;
        }
    }

    /// <summary>Delete a mod through Penumbra so its collection settings are cleaned up too.</summary>
    public PenumbraApiEc DeleteMod(string modDirectory)
    {
        try { return _deleteMod.Invoke(modDirectory, string.Empty); }
        catch (Exception e)
        {
            _log.Warning(e, "WardrobeBridge: DeleteMod failed");
            return PenumbraApiEc.UnknownError;
        }
    }

    /// <summary>Reload a mod from disk (picks up filesystem changes made outside Penumbra).</summary>
    public PenumbraApiEc ReloadMod(string modDirectory)
    {
        try { return _reloadMod.Invoke(modDirectory, string.Empty); }
        catch (Exception e)
        {
            _log.Warning(e, "WardrobeBridge: ReloadMod failed");
            return PenumbraApiEc.UnknownError;
        }
    }

    /// <summary>Unpack and install a mod package (.pmp, .ttmp2, .ttmp, .pcp) the way a manual install does.</summary>
    public PenumbraApiEc InstallMod(string modFilePackagePath)
    {
        try { return _installMod.Invoke(modFilePackagePath); }
        catch (Exception e)
        {
            _log.Warning(e, "WardrobeBridge: InstallMod failed");
            return PenumbraApiEc.UnknownError;
        }
    }

    /// <summary>Ask Penumbra to pick up a newly created mod directory under its mod root.</summary>
    public PenumbraApiEc AddMod(string modDirectory)
    {
        try { return _addMod.Invoke(modDirectory); }
        catch (Exception e)
        {
            _log.Warning(e, "WardrobeBridge: AddMod failed");
            return PenumbraApiEc.UnknownError;
        }
    }

    /// <summary>The game paths a mod changes (all options), as keys. Empty if missing or none.</summary>
    public string[] ChangedItems(string modDirectory)
    {
        try
        {
            var items = _getChangedItems.Invoke(modDirectory, string.Empty);
            return items?.Keys.ToArray() ?? Array.Empty<string>();
        }
        catch (Exception e)
        {
            _log.Warning(e, "WardrobeBridge: GetChangedItems failed");
            return Array.Empty<string>();
        }
    }

    public PenumbraApiEc SetEnabled(Guid collectionId, string modDirectory, bool enabled)
    {
        try { return _trySetMod.Invoke(collectionId, modDirectory, enabled); }
        catch (Exception e)
        {
            _log.Warning(e, "WardrobeBridge: TrySetMod failed");
            return PenumbraApiEc.UnknownError;
        }
    }

    public void Dispose()
    {
        // Subscribers are stateless wrappers; nothing to unregister.
    }
}
