using System.Text.Json;

namespace WardrobeBridge.Security;

/// <summary>
/// Synced outfit list for the tablet's Glamourer app. The desktop app owns outfits (its
/// localStorage store in the-wardrobe/lib/outfits.ts); this is only its mirror on the bridge side,
/// so a tablet "Save current" and a desktop edit both end up in one list the tablet can draw.
///
/// Persisted as one JSON file in the plugin config directory (mirrors <see cref="BridgeToken"/>'s
/// file layout) so the list survives a plugin reload. The shape is the desktop app's Outfit:
///   { id, name, mods: string[], design: object | null, job, autoApply, createdAt, updatedAt }
/// Anything unexpected is dropped on parse/merge (<see cref="Normalize"/>), and the list is
/// clamped to <see cref="MaxOutfits"/> so a runaway client cannot grow the file without bound.
///
/// Pure helpers (no Dalamud) so WardrobeBridge.Tests can exercise them offline.
/// </summary>
public static class OutfitStore
{
    public const string FileName = "synced_outfits.json";

    /// <summary>Upper bound on the persisted list (the desktop app's own member cap is 40).</summary>
    public const int MaxOutfits = 200;

    /// <summary>Longest outfit name kept, matching the desktop app's MAX_OUTFIT_NAME_LENGTH.</summary>
    public const int MaxNameLength = 60;

    /// <summary>Ids longer than this are treated as malformed (a UUID is 36 chars).</summary>
    public const int MaxIdLength = 64;

    /// <summary>
    /// One outfit in the bridge's JSON shape. <c>design</c> is a raw JSON object/null (kept as
    /// <see cref="JsonElement"/> so the bridge never re-serialises Glamourer's state field by field).
    /// </summary>
    public sealed class Outfit
    {
        public string Id { get; init; } = "";
        public string Name { get; init; } = "";
        public List<string> Mods { get; init; } = new();
        public JsonElement? Design { get; init; }
        /// <summary>Customize+ bone shape ({ Bones: { bone: {...} } }) captured with the outfit,
        /// optional (v2 key; old outfits lack it and the apply skips the C+ leg).</summary>
        public JsonElement? Customize { get; init; }
        /// <summary>SimpleHeels portable subset + per-model HeelsConfig captured with the outfit,
        /// optional (v2 key; stored as the JSON string <see cref="HeelsExtras.ToJson"/> produces,
        /// parsed on apply).</summary>
        public string? Heels { get; init; }
        public string? Job { get; init; }
        public bool AutoApply { get; init; }
        public long CreatedAt { get; init; }
        public long UpdatedAt { get; init; }
    }

    /// <summary>
    /// The persisted document: { version, outfits }. Versioned so a future shape change can
    /// migrate rather than silently drop (same idea as the desktop app's local store).
    /// </summary>
    private sealed class Document
    {
        /// <summary>2 adds the optional customize/heels keys. v1 documents read as-is (the two
        /// keys are simply absent); saving always writes the current version.</summary>
        public int Version { get; set; } = 2;
        public List<Outfit> Outfits { get; set; } = new();
    }

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
    };

    /// <summary>Read the persisted list; an absent/corrupt file reads as an empty list.</summary>
    public static List<Outfit> Load(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir))
            return new List<Outfit>();
        try
        {
            var path = Path.Combine(dir, FileName);
            if (!File.Exists(path))
                return new List<Outfit>();
            var raw = File.ReadAllText(path);
            var doc = JsonSerializer.Deserialize<Document>(raw, SerializerOptions);
            if (doc?.Outfits is null)
                return new List<Outfit>();
            var list = new List<Outfit>();
            foreach (var o in doc.Outfits)
            {
                var n = Normalize(o);
                if (n is not null) list.Add(n);
            }
            return Clamp(list);
        }
        catch
        {
            return new List<Outfit>();
        }
    }

    /// <summary>
    /// Write the list, clamped to <see cref="MaxOutfits"/>. Written temp-then-move so a reader
    /// never sees a half-written file. Returns false when the directory is unusable.
    /// </summary>
    public static bool Save(string? dir, IEnumerable<Outfit> outfits)
    {
        if (string.IsNullOrWhiteSpace(dir))
            return false;
        try
        {
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, FileName);
            var tmp = path + ".tmp";
            var doc = new Document { Version = 2, Outfits = Clamp(outfits.ToList()) };
            File.WriteAllText(tmp, JsonSerializer.Serialize(doc, SerializerOptions));
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Coerce one parsed outfit into the canonical shape, or null when it is unusable (no valid
    /// id). Name defaults to "Unnamed outfit", mods are de-duped non-empty strings, a non-object
    /// design becomes null, job is upper-cased (or null), and timestamps are filled from one
    /// another. Mirrors <c>normalizeOutfit</c> in the desktop app.
    /// </summary>
    public static Outfit? Normalize(Outfit? raw)
    {
        if (raw is null) return null;
        var id = raw.Id?.Trim() ?? "";
        if (id.Length == 0 || id.Length > MaxIdLength) return null;
        var name = raw.Name?.Trim() ?? "";
        if (name.Length > MaxNameLength) name = name[..MaxNameLength];
        var mods = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in raw.Mods ?? new List<string>())
        {
            if (m is null) continue;
            var v = m.Trim();
            if (v.Length == 0) continue;
            if (seen.Add(v)) mods.Add(v);
        }
        JsonElement? design = null;
        if (raw.Design is { } d && d.ValueKind == JsonValueKind.Object)
            design = d;
        JsonElement? customize = null;
        if (raw.Customize is { } cz && cz.ValueKind == JsonValueKind.Object
            && OutfitExtras.ValidateCustomize(cz) is null)
            customize = cz;
        var heels = raw.Heels;
        if (!string.IsNullOrWhiteSpace(heels) && HeelsExtras.FromJson(heels) is null) heels = null;
        var job = raw.Job?.Trim();
        if (string.IsNullOrEmpty(job)) job = null;
        else job = job!.ToUpperInvariant();
        var createdAt = raw.CreatedAt > 0 ? raw.CreatedAt : raw.UpdatedAt;
        var updatedAt = raw.UpdatedAt > 0 ? raw.UpdatedAt : createdAt;
        return new Outfit
        {
            Id = id,
            Name = name.Length == 0 ? "Unnamed outfit" : name,
            Mods = mods,
            Design = design,
            Customize = customize,
            Heels = string.IsNullOrWhiteSpace(heels) ? null : heels,
            Job = job,
            AutoApply = raw.AutoApply,
            CreatedAt = createdAt,
            UpdatedAt = updatedAt,
        };
    }

    /// <summary>
    /// Merge a batch of incoming outfits into the existing list by id: an id already present is
    /// replaced, one not present is appended. Incoming batches are normalised row by row (bad
    /// rows skipped), and the merged result is clamped. The returned list is the new store.
    /// </summary>
    public static List<Outfit> Merge(IReadOnlyList<Outfit> existing, IEnumerable<Outfit> incoming)
    {
        var result = new List<Outfit>(existing);
        foreach (var raw in incoming)
        {
            var o = Normalize(raw);
            if (o is null) continue;
            var idx = result.FindIndex(x => string.Equals(x.Id, o.Id, StringComparison.Ordinal));
            if (idx >= 0) result[idx] = o;
            else result.Add(o);
        }
        return Clamp(result);
    }

    /// <summary>Keep at most <see cref="MaxOutfits"/> entries (the oldest are dropped first).</summary>
    public static List<Outfit> Clamp(List<Outfit> list)
    {
        if (list.Count <= MaxOutfits) return list;
        var ordered = list.OrderBy(o => o.CreatedAt).ToList();
        return ordered.Skip(ordered.Count - MaxOutfits).ToList();
    }

    /// <summary>
    /// Parse one incoming outfit object (a JObject-shaped element) into the canonical shape, or
    /// null when it is malformed (missing id, wrong field types). The route handler accepts both
    /// a single object and an array of objects; a malformed row is rejected by validation rather
    /// than silently dropped where the caller needs to know.
    /// </summary>
    public static Outfit? TryParse(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        string? id = null;
        if (element.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
            id = idEl.GetString();
        if (string.IsNullOrWhiteSpace(id)) return null;

        string? name = null;
        if (element.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String)
            name = nameEl.GetString();

        var mods = new List<string>();
        if (element.TryGetProperty("mods", out var modsEl))
        {
            if (modsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var m in modsEl.EnumerateArray())
                    if (m.ValueKind == JsonValueKind.String) mods.Add(m.GetString() ?? "");
            }
            else if (modsEl.ValueKind != JsonValueKind.Null)
            {
                return null; // mods present but not an array: malformed
            }
        }

        JsonElement? design = null;
        if (element.TryGetProperty("design", out var designEl))
        {
            if (designEl.ValueKind == JsonValueKind.Object) design = designEl.Clone();
            else if (designEl.ValueKind == JsonValueKind.Null) design = null;
            else return null; // design present but neither object nor null: malformed
        }

        JsonElement? customize = null;
        if (element.TryGetProperty("customize", out var czEl))
        {
            if (czEl.ValueKind == JsonValueKind.Object) customize = czEl.Clone();
            else if (czEl.ValueKind != JsonValueKind.Null) return null;
        }
        string? heels = null;
        if (element.TryGetProperty("heels", out var hEl))
        {
            if (hEl.ValueKind == JsonValueKind.String) heels = hEl.GetString();
            else if (hEl.ValueKind == JsonValueKind.Null) heels = null;
            else return null;
        }

        string? job = null;
        if (element.TryGetProperty("job", out var jobEl))
        {
            if (jobEl.ValueKind == JsonValueKind.String) job = jobEl.GetString();
            else if (jobEl.ValueKind != JsonValueKind.Null) return null;
        }

        var autoApply = false;
        if (element.TryGetProperty("autoApply", out var aaEl))
        {
            if (aaEl.ValueKind is JsonValueKind.True or JsonValueKind.False) autoApply = aaEl.GetBoolean();
            else if (aaEl.ValueKind != JsonValueKind.Null) return null;
        }

        long createdAt = 0, updatedAt = 0;
        if (element.TryGetProperty("createdAt", out var cEl))
        {
            if (cEl.ValueKind == JsonValueKind.Number) createdAt = cEl.TryGetInt64(out var c) ? c : 0;
            else if (cEl.ValueKind != JsonValueKind.Null) return null;
        }
        if (element.TryGetProperty("updatedAt", out var uEl))
        {
            if (uEl.ValueKind == JsonValueKind.Number) updatedAt = uEl.TryGetInt64(out var u) ? u : 0;
            else if (uEl.ValueKind != JsonValueKind.Null) return null;
        }

        return Normalize(new Outfit
        {
            Id = id!,
            Name = name ?? "",
            Mods = mods,
            Design = design,
            Customize = customize,
            Heels = heels,
            Job = job,
            AutoApply = autoApply,
            CreatedAt = createdAt,
            UpdatedAt = updatedAt,
        });
    }

    /// <summary>
    /// Serialise the list as the bare JSON array GET /outfits returns (one object per outfit, the
    /// desktop app's Outfit field names). Kept here so the route and the tests share one writer.
    /// </summary>
    public static string ToJson(IEnumerable<Outfit> outfits)
    {
        var list = outfits.Select(o => new
        {
            id = o.Id,
            name = o.Name,
            mods = o.Mods,
            design = o.Design,
            customize = o.Customize,
            heels = o.Heels,
            job = o.Job,
            autoApply = o.AutoApply,
            createdAt = o.CreatedAt,
            updatedAt = o.UpdatedAt,
        }).ToList();
        return JsonSerializer.Serialize(list);
    }

    /// <summary>The <c>{ outfits: [...] }</c> body POST /outfits answers with (the merged list).</summary>
    public static string ToResponseJson(IEnumerable<Outfit> outfits)
    {
        var list = outfits.Select(o => new
        {
            id = o.Id,
            name = o.Name,
            mods = o.Mods,
            design = o.Design,
            customize = o.Customize,
            heels = o.Heels,
            job = o.Job,
            autoApply = o.AutoApply,
            createdAt = o.CreatedAt,
            updatedAt = o.UpdatedAt,
        }).ToList();
        return JsonSerializer.Serialize(new { outfits = list });
    }
}
