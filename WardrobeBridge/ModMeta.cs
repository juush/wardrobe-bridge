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

    public sealed record ModMetaEntry(string? Description, string? Author, string? Version);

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
                json.Value<string>("Version"));
            _cache[path] = (info.LastWriteTimeUtc, entry);
            return entry;
        }
        catch (Exception e)
        {
            _log.Warning(e, $"WardrobeBridge: could not read meta for '{modDirectory}'");
            return Empty;
        }
    }

    private static readonly ModMetaEntry Empty = new(null, null, null);
}
