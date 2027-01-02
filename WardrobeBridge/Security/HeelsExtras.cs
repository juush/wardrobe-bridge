using System.Text;
using System.Text.Json;

namespace WardrobeBridge.Security;

/// <summary>
/// PURE helpers for the SimpleHeels leg of an outfit: the portable snapshot SimpleHeels'
/// <c>GetLocalPlayer</c> IPC reports (DefaultOffset + EmoteConfigs + TempOffset + Tags — the
/// plugin's IPC contract suppresses the per-model HeelsConfig list on serialise), the captured
/// subset cap, and the SimpleHeels.json config lookup that supplies the per-shoe HeelsConfig
/// entries for a character.
///
/// Authoritative offsets live per model in SimpleHeels.json's
/// <c>WorldCharacterDictionary[worldId][name]</c> entries (world id is the stringified uint, the
/// name dictionary holds CharacterConfig objects with a HeelsConfig array). Capture stores the
/// portable IPC subset AND the matched HeelsConfig array (capturedExtras) so apply can work
/// without re-reading the file; apply resolves the character honouring SimpleHeels' IdentifyAs
/// override — <c>IdentifyAs[contentId] = [name, worldId]</c> — when one exists, and NEVER
/// creates an entry for an unknown character.
///
/// No Dalamud / IO here: callers read the JSON files and pass text in. xUnit drives it directly.
/// </summary>
public static class HeelsExtras
{
    /// <summary>Cap on the stored heels subset JSON (UTF-8 bytes): the portable IPC snapshot
    /// plus the matched HeelsConfig array. The IPC snapshot alone is ~300 bytes typical.</summary>
    public const int MaxSubsetBytes = 8 * 1024;

    /// <summary>Cap on a single HeelsConfig entry's serialised size (records are small; this
    /// bounds a hostile/corrupt config file).</summary>
    public const int MaxEntryBytes = 1024;

    /// <summary>Cap on the number of HeelsConfig entries kept per character.</summary>
    public const int MaxEntries = 64;

    /// <summary>A SimpleHeels portable snapshot + per-model entries, as stored on an outfit.</summary>
    public sealed class Subset
    {
        /// <summary>The <c>GetLocalPlayer</c> JSON (portable subset: DefaultOffset, EmoteConfigs,
        /// TempOffset, Tags; HeelsConfig is absent from it by the plugin's own serialiser).</summary>
        public JsonElement? Snapshot { get; init; }
        /// <summary>The character's HeelsConfig entries from SimpleHeels.json at capture time.</summary>
        public JsonElement? HeelsConfig { get; init; }
        /// <summary>World id + character name the entries were resolved for (for diagnostics).</summary>
        public string? Character { get; init; }
    }

    /// <summary>One HeelsConfig entry validated/coerced into the minimal field set SimpleHeels
    /// reads (<c>HeelConfig</c> fields). Unknown fields (like <c>$type</c>) are preserved by
    /// <see cref="SanitizeEntries"/> as raw JSON; this record is the typed check.</summary>
    public readonly record struct HeelEntry(
        bool Enabled, string? Label, bool Locked, int ModelId, float Offset, string? Path, bool PathMode,
        int RevertSlot, int Slot);

    /// <summary>
    /// Serialise a captured subset compactly, capped at <see cref="MaxSubsetBytes"/>. Returns null
    /// when the payload exceeds the cap (the caller drops the leg rather than truncating it).
    /// </summary>
    public static string? ToJson(Subset? subset)
    {
        if (subset is null) return null;
        try
        {
            var json = JsonSerializer.Serialize(subset, Options);
            return Encoding.UTF8.GetByteCount(json) <= MaxSubsetBytes ? json : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Parse a stored subset; null when malformed, oversize, or carrying neither part.</summary>
    public static Subset? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        if (Encoding.UTF8.GetByteCount(json) > MaxSubsetBytes) return null;
        try
        {
            var s = JsonSerializer.Deserialize<Subset>(json, Options);
            if (s is null) return null;
            if (s.Snapshot is { ValueKind: not JsonValueKind.Object } || s.HeelsConfig is { ValueKind: not JsonValueKind.Array })
                return null;
            // Neither part present is not a subset (an object like {"random":"stuff"} must not
            // be stored or applied as an empty heels config).
            if (s.Snapshot is null && s.HeelsConfig is null) return null;
            return s;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Validate the portable IPC snapshot's shape: an object, and when it carries TempOffset /
    /// EmoteConfigs / DefaultOffset / Tags they have the expected types. Returns an error text
    /// or null. An empty object is valid (a character with no SimpleHeels settings reports "{}").
    /// Note the snapshot's own HeelsConfig key (should the plugin stop suppressing it) is
    /// accepted and ignored — <see cref="ExtractEntries"/> is the authority for entries.
    /// </summary>
    public static string? ValidateSnapshot(JsonElement snapshot)
    {
        if (snapshot.ValueKind != JsonValueKind.Object)
            return "SimpleHeels snapshot is not a JSON object.";
        if (snapshot.TryGetProperty("DefaultOffset", out var d) && d.ValueKind is not (JsonValueKind.Number or JsonValueKind.Null))
            return "DefaultOffset is not a number.";
        if (snapshot.TryGetProperty("EmoteConfigs", out var e) && e.ValueKind is not (JsonValueKind.Array or JsonValueKind.Null))
            return "EmoteConfigs is not an array.";
        if (snapshot.TryGetProperty("TempOffset", out var t) && t.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null))
            return "TempOffset is not an object.";
        if (snapshot.TryGetProperty("Tags", out var g) && g.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null))
            return "Tags is not an object.";
        if (snapshot.TryGetProperty("HeelsConfig", out var h) && h.ValueKind is not (JsonValueKind.Array or JsonValueKind.Null))
            return "HeelsConfig is not an array.";
        return null;
    }

    /// <summary>
    /// Read a HeelConfig entry into the typed record, or null when it is not an object or a
    /// field has the wrong type. All HeelConfig fields are required to be present-or-defaultable:
    /// missing fields take SimpleHeels' own defaults (Offset 0, Slot/RevertSlot Feet = 4).
    /// </summary>
    public static HeelEntry? TryReadEntry(JsonElement entry)
    {
        if (entry.ValueKind != JsonValueKind.Object) return null;
        bool enabled = true, locked = false, pathMode = false;
        if (entry.TryGetProperty("Enabled", out var en))
        {
            if (en.ValueKind is JsonValueKind.True or JsonValueKind.False) enabled = en.GetBoolean();
            else if (en.ValueKind != JsonValueKind.Null) return null;
        }
        if (entry.TryGetProperty("Locked", out var lk))
        {
            if (lk.ValueKind is JsonValueKind.True or JsonValueKind.False) locked = lk.GetBoolean();
            else if (lk.ValueKind != JsonValueKind.Null) return null;
        }
        if (entry.TryGetProperty("PathMode", out var pm))
        {
            if (pm.ValueKind is JsonValueKind.True or JsonValueKind.False) pathMode = pm.GetBoolean();
            else if (pm.ValueKind != JsonValueKind.Null) return null;
        }
        string? label = null;
        if (entry.TryGetProperty("Label", out var lb))
        {
            if (lb.ValueKind == JsonValueKind.String) label = lb.GetString();
            else if (lb.ValueKind != JsonValueKind.Null) return null;
        }
        string? path = null;
        if (entry.TryGetProperty("Path", out var pt))
        {
            if (pt.ValueKind == JsonValueKind.String) path = pt.GetString();
            else if (pt.ValueKind != JsonValueKind.Null) return null;
        }
        int modelId = 0;
        if (entry.TryGetProperty("ModelId", out var mi))
        {
            if (mi.ValueKind == JsonValueKind.Number && mi.TryGetInt32(out var m)) modelId = m;
            else if (mi.ValueKind != JsonValueKind.Null) return null;
        }
        float offset = 0f;
        if (entry.TryGetProperty("Offset", out var of))
        {
            if (of.ValueKind == JsonValueKind.Number) offset = (float)of.GetDouble();
            else if (of.ValueKind != JsonValueKind.Null) return null;
        }
        int revertSlot = 4, slot = 4; // ModelSlot.Feet
        if (entry.TryGetProperty("RevertSlot", out var rs))
        {
            if (rs.ValueKind == JsonValueKind.Number && rs.TryGetInt32(out var r)) revertSlot = r;
            else if (rs.ValueKind != JsonValueKind.Null) return null;
        }
        if (entry.TryGetProperty("Slot", out var sl))
        {
            if (sl.ValueKind == JsonValueKind.Number && sl.TryGetInt32(out var s)) slot = s;
            else if (sl.ValueKind != JsonValueKind.Null) return null;
        }
        return new HeelEntry(enabled, label, locked, modelId, offset, path, pathMode, revertSlot, slot);
    }

    /// <summary>
    /// Validate a captured HeelsConfig array: every entry must be a readable HeelConfig, at most
    /// <see cref="MaxEntries"/>, each at most <see cref="MaxEntryBytes"/>. Returns an error text
    /// or null. An absent/null array is valid (the character has no per-shoe overrides).
    /// </summary>
    public static string? ValidateEntries(JsonElement? entries)
    {
        if (entries is null || entries.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;
        if (entries.Value.ValueKind != JsonValueKind.Array)
            return "HeelsConfig is not an array.";
        var count = 0;
        foreach (var e in entries.Value.EnumerateArray())
        {
            if (++count > MaxEntries) return $"HeelsConfig has more than {MaxEntries} entries.";
            if (TryReadEntry(e) is null) return "HeelsConfig contains a malformed entry.";
            try
            {
                if (Encoding.UTF8.GetByteCount(e.GetRawText()) > MaxEntryBytes)
                    return "HeelsConfig contains an oversize entry.";
            }
            catch
            {
                return "HeelsConfig contains an unreadable entry.";
            }
        }
        return null;
    }

    /// <summary>
    /// Validate a full captured/apply subset: snapshot shape + entries shape + total size.
    /// Returns an error text or null.
    /// </summary>
    public static string? ValidateSubset(Subset? subset)
    {
        if (subset is null) return "Empty heels subset.";
        if (subset.Snapshot is { } snap)
        {
            var err = ValidateSnapshot(snap);
            if (err is not null) return err;
        }
        var eerr = ValidateEntries(subset.HeelsConfig);
        if (eerr is not null) return eerr;
        var json = ToJson(subset);
        if (json is null) return $"Heels subset exceeds {MaxSubsetBytes} bytes.";
        return null;
    }

    /// <summary>True when the character's HeelsConfig array has at least one enabled entry —
    /// per-shoe offsets only mean something when an entry matches the worn model.</summary>
    public static bool HasEnabledEntry(JsonElement? entries)
    {
        if (entries is null || entries.Value.ValueKind != JsonValueKind.Array) return false;
        foreach (var e in entries.Value.EnumerateArray())
        {
            var r = TryReadEntry(e);
            if (r is { Enabled: true }) return true;
        }
        return false;
    }

    /// <summary>
    /// Resolve a character's SimpleHeels config entry from the plugin's saved config JSON
    /// (<c>pluginConfigs/SimpleHeels.json</c>). Honours the plugin's existing IdentifyAs
    /// override, which SimpleHeels keys by ContentId: <c>IdentifyAs["contentId"] = [name, worldId]</c>
    /// (a .NET ValueTuple, serialised as a 2-element array; also tolerates an object with
    /// Name/WorldId). Without an override the key is (name, homeWorldId) as the game reports it.
    ///
    /// Returns the matching CharacterConfig's raw JSON (the caller reads HeelsConfig from it),
    /// or null when the config has no entry for the character — the caller must NOT create one.
    /// </summary>
    public static JsonElement? ResolveCharacter(
        string? configJson, string? characterName, uint worldId, ulong contentId = 0)
    {
        if (string.IsNullOrWhiteSpace(configJson) || string.IsNullOrWhiteSpace(characterName))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(configJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            var name = characterName!;
            var world = worldId;

            // IdentifyAs override: keys are the player's ContentId as a string.
            if (contentId != 0 && TryGetPropertyCi(root, "IdentifyAs", out var identify) && identify.ValueKind == JsonValueKind.Object)
            {
                if (TryGetProperty(identify, contentId.ToString(), out var mapped))
                {
                    if (TryReadIdentifyAs(mapped, out var mName, out var mWorld))
                    {
                        name = mName;
                        world = mWorld;
                    }
                }
            }

            if (!TryGetPropertyCi(root, "WorldCharacterDictionary", out var dict) || dict.ValueKind != JsonValueKind.Object)
                return null;
            if (!TryGetProperty(dict, world.ToString(), out var worldDict) || worldDict.ValueKind != JsonValueKind.Object)
                return null;
            if (!TryGetProperty(worldDict, name, out var cfg) || cfg.ValueKind != JsonValueKind.Object)
                return null;
            return cfg.Clone();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Read the HeelsConfig array out of a resolved character config object (the result of
    /// <see cref="ResolveCharacter"/>). Null when absent/not an array. The returned element is
    /// cloned so it outlives the caller's JsonDocument.
    /// </summary>
    public static JsonElement? HeelsConfigOf(JsonElement? characterConfig)
    {
        if (characterConfig is not { ValueKind: JsonValueKind.Object } cfg) return null;
        if (!TryGetProperty(cfg, "HeelsConfig", out var h)) return null;
        return h.ValueKind == JsonValueKind.Array ? h.Clone() : null;
    }

    /// <summary>
    /// Build the JSON payload for <c>SimpleHeels.RegisterPlayer</c>: the captured portable
    /// snapshot's fields with the resolved HeelsConfig array injected. SimpleHeels'
    /// <c>IpcCharacterConfig</c> suppresses HeelsConfig on serialise (so the snapshot never has
    /// it) but Newtonsoft deserialises the field on RegisterPlayer, so injecting the array here
    /// is the preferred apply path. The snapshot's own HeelsConfig (if a future plugin version
    /// starts including it) is replaced, not duplicated. Returns null when the inputs are not
    /// objects/arrays.
    /// </summary>
    public static string? BuildRegisterPayload(JsonElement? snapshot, JsonElement? heelsConfig)
    {
        var snap = snapshot is { ValueKind: JsonValueKind.Object } s ? s : default;
        JsonElement? hc = heelsConfig is { ValueKind: JsonValueKind.Array } a ? a : null;
        // An empty array is no entries: it is not a payload (never register an empty subset).
        if (hc is { } arr2 && arr2.GetArrayLength() == 0) hc = null;
        if (snap.ValueKind != JsonValueKind.Object && hc is null) return null;
        try
        {
            using var stream = new MemoryStream();
            using (var w = new Utf8JsonWriter(stream))
            {
                w.WriteStartObject();
                if (snap.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in snap.EnumerateObject())
                    {
                        if (p.NameEquals("HeelsConfig")) continue;
                        p.WriteTo(w);
                    }
                }
                if (hc is { } arr)
                {
                    w.WritePropertyName("HeelsConfig");
                    arr.WriteTo(w);
                }
                w.WriteEndObject();
            }
            return Encoding.UTF8.GetString(stream.ToArray());
        }
        catch
        {
            return null;
        }
    }

    private static bool TryReadIdentifyAs(JsonElement mapped, out string name, out uint world)
    {
        name = "";
        world = 0;
        try
        {
            if (mapped.ValueKind == JsonValueKind.Array && mapped.GetArrayLength() >= 2)
            {
                var n = mapped[0];
                var w = mapped[1];
                if (n.ValueKind == JsonValueKind.String && w.ValueKind == JsonValueKind.Number && w.TryGetUInt32(out var wv))
                {
                    name = n.GetString() ?? "";
                    world = wv;
                    return name.Length > 0;
                }
            }
            if (mapped.ValueKind == JsonValueKind.Object)
            {
                if (TryGetPropertyCi(mapped, "Item1", out var n) && TryGetPropertyCi(mapped, "Item2", out var w)
                    && n.ValueKind == JsonValueKind.String && w.ValueKind == JsonValueKind.Number && w.TryGetUInt32(out var wv))
                {
                    name = n.GetString() ?? "";
                    world = wv;
                    return name.Length > 0;
                }
            }
        }
        catch
        {
            // fall through
        }
        return false;
    }

    private static bool TryGetProperty(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out value))
            return true;
        value = default;
        return false;
    }

    private static bool TryGetPropertyCi(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.ValueKind == JsonValueKind.Object)
        {
            if (obj.TryGetProperty(name, out value)) return true;
            foreach (var p in obj.EnumerateObject())
            {
                if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = p.Value;
                    return true;
                }
            }
        }
        value = default;
        return false;
    }

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
    };
}
