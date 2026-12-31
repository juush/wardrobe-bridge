using System.Text.Json;

namespace WardrobeBridge.Security;

/// <summary>
/// Pure parsing of a mod's on-disk Penumbra definition files (default_mod.json / group_*.json,
/// or their .bak twins), factored out of <see cref="ModMeta"/> so the option->files mapping and
/// conflict-scan behaviour can be unit-tested without Dalamud / the filesystem. Same pattern as
/// <see cref="ModsWatch"/> / <see cref="ChangedItemSlots"/>: the bridge only does the IO.
/// </summary>
public static class ModDefinitions
{
    /// <summary>A parsed definition: the default file's Files and each group's option->files map.</summary>
    public sealed record Parsed(
        string[] DefaultFiles,
        Dictionary<string, Dictionary<string, string[]>> Groups)
    {
        public bool HasAny => DefaultFiles.Length > 0 || Groups.Count > 0;
    }

    /// <summary>
    /// The file keys ("Files" property names) of a default_mod.json body. Unparseable JSON
    /// contributes nothing (same as a mod with no files); so does a missing "Files" object.
    /// </summary>
    public static string[] DefaultFiles(string json)
    {
        var result = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            CollectFileKeys(result, doc.RootElement, "Files");
        }
        catch (JsonException)
        {
            // Unreadable mod file: contributes nothing.
        }
        return result.ToArray();
    }

    /// <summary>
    /// One group file: its Name and option->files mapping. Returns null when the body has no
    /// usable (non-empty) Name — the same "skip" rule the old inline parser used.
    /// Option names are matched case-insensitively by the caller; a duplicate option name keeps
    /// its first occurrence.
    /// </summary>
    public static (string Name, Dictionary<string, string[]> Options)? Group(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("Name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String)
                return null;
            var name = nameEl.GetString();
            if (string.IsNullOrEmpty(name))
                return null;

            var options = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
            if (root.TryGetProperty("Options", out var optionsEl) && optionsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var opt in optionsEl.EnumerateArray())
                {
                    if (opt.ValueKind != JsonValueKind.Object) continue;
                    if (!opt.TryGetProperty("Name", out var optNameEl) || optNameEl.ValueKind != JsonValueKind.String)
                        continue;
                    var optName = optNameEl.GetString();
                    if (optName is null || options.ContainsKey(optName))
                        continue;
                    var keys = new List<string>();
                    CollectFileKeys(keys, opt, "Files");
                    options[optName] = keys.ToArray();
                }
            }
            return (name, options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Mirrors AppliedFiles' aggregation: default Files first, then the Files of every selected
    /// option in every group (matched case-insensitively against the option names). Selected
    /// names that match no option contribute nothing; unselected options contribute nothing.
    /// </summary>
    public static string[] Applied(
        Parsed definition,
        IReadOnlyDictionary<string, List<string>> selected)
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in definition.DefaultFiles)
            files.Add(f);
        foreach (var (groupName, options) in definition.Groups)
        {
            if (!selected.TryGetValue(groupName, out var chosen) || chosen.Count == 0)
                continue;
            foreach (var optName in chosen)
                if (options.TryGetValue(optName, out var optFiles))
                    foreach (var f in optFiles)
                        files.Add(f);
        }
        return files.ToArray();
    }

    private static void CollectFileKeys(List<string> files, JsonElement obj, string property)
    {
        if (obj.ValueKind != JsonValueKind.Object) return;
        if (!obj.TryGetProperty(property, out var filesEl) || filesEl.ValueKind != JsonValueKind.Object)
            return;
        foreach (var prop in filesEl.EnumerateObject())
            files.Add(prop.Name);
    }
}
