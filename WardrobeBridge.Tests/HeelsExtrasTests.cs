using System.Text.Json;
using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// The SimpleHeels leg of an outfit apply: the portable IPC snapshot subset, the per-character
/// HeelsConfig entries from SimpleHeels.json, and the RegisterPlayer payload that combines them.
/// Pure System.Text.Json — driven here without the plugin or Dalamud.
/// </summary>
public class HeelsExtrasTests
{
    private static JsonElement El(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static HeelsExtras.Subset Subset(string snapshotJson, string? entriesJson, string? character = "Rein Fall")
        => new()
        {
            Snapshot = El(snapshotJson),
            HeelsConfig = entriesJson is null ? null : El(entriesJson),
            Character = character,
        };

    private const string EntriesJson =
        """[{"Enabled":true,"Label":"","Locked":false,"ModelId":6135,"Offset":-0.031,"Path":"","PathMode":false,"RevertSlot":4,"Slot":4}]""";

    private const string ConfigJson =
        """
        {
          "IdentifyAs": {},
          "WorldCharacterDictionary": {
            "93": {
              "Rein Fall": {
                "Enabled": true,
                "HeelsConfig": [
                  {"Enabled":true,"Label":"","Locked":false,"ModelId":6135,"Offset":-0.031,"Path":"","PathMode":false,"RevertSlot":4,"Slot":4}
                ]
              }
            }
          }
        }
        """;

    [Fact]
    public void ToJson_FromJson_round_trip()
    {
        var subset = Subset("""{"DefaultOffset":-0.04,"EmoteConfigs":[]}""", EntriesJson);
        var json = HeelsExtras.ToJson(subset);
        Assert.NotNull(json);

        var back = HeelsExtras.FromJson(json);
        Assert.NotNull(back);
        Assert.Equal(subset.Character, back!.Character);
        Assert.NotNull(back.Snapshot);
        Assert.Equal(-0.04, back.Snapshot!.Value.GetProperty("DefaultOffset").GetDouble(), 6);
        Assert.NotNull(back.HeelsConfig);
        Assert.Equal(1, back.HeelsConfig!.Value.GetArrayLength());
        Assert.Equal(6135, back.HeelsConfig.Value[0].GetProperty("ModelId").GetInt32());
    }

    [Fact]
    public void ToJson_null_subset_is_null()
    {
        Assert.Null(HeelsExtras.ToJson(null));
    }

    [Fact]
    public void FromJson_rejects_malformed_and_wrong_kinds()
    {
        Assert.Null(HeelsExtras.FromJson(null));
        Assert.Null(HeelsExtras.FromJson(""));
        Assert.Null(HeelsExtras.FromJson("   "));
        Assert.Null(HeelsExtras.FromJson("{ not json"));
        // Snapshot must be an object, HeelsConfig an array.
        Assert.Null(HeelsExtras.FromJson("""{"snapshot":[],"heelsConfig":[]}"""));
        Assert.Null(HeelsExtras.FromJson("""{"snapshot":{},"heelsConfig":{}}"""));
        // A subset with neither part is not a subset (an object with no snapshot and no
        // entries must not be stored or applied).
        Assert.Null(HeelsExtras.FromJson("{}"));
        Assert.Null(HeelsExtras.FromJson("""{"snapshot":[]}"""));
    }

    [Fact]
    public void ToJson_rejects_an_oversize_subset()
    {
        var huge = new string('x', HeelsExtras.MaxSubsetBytes);
        var subset = new HeelsExtras.Subset
        {
            Snapshot = El("{\"Tags\":{\"Big\":\"" + huge + "\"}}"),
            Character = "Rein Fall",
        };
        Assert.Null(HeelsExtras.ToJson(subset));
        // And FromJson refuses anything over the cap too.
        var justOver = """{"snapshot":{"a":1},"heelsConfig":[]}""" + new string(' ', HeelsExtras.MaxSubsetBytes);
        Assert.Null(HeelsExtras.FromJson(justOver));
    }

    [Fact]
    public void ValidateSnapshot_good_shapes()
    {
        Assert.Null(HeelsExtras.ValidateSnapshot(El("{}")));
        Assert.Null(HeelsExtras.ValidateSnapshot(El("""{"DefaultOffset":-0.04,"EmoteConfigs":[],"TempOffset":{},"Tags":{}}""")));
        // Explicit nulls are tolerated.
        Assert.Null(HeelsExtras.ValidateSnapshot(El("""{"DefaultOffset":null,"EmoteConfigs":null}""")));
        // A snapshot that also carries HeelsConfig (a future plugin version) is accepted.
        Assert.Null(HeelsExtras.ValidateSnapshot(El("""{"HeelsConfig":[]}""")));
    }

    [Fact]
    public void ValidateSnapshot_bad_shapes()
    {
        Assert.Equal("SimpleHeels snapshot is not a JSON object.", HeelsExtras.ValidateSnapshot(El("[]")));
        Assert.Equal("DefaultOffset is not a number.", HeelsExtras.ValidateSnapshot(El("""{"DefaultOffset":"low"}""")));
        Assert.Equal("EmoteConfigs is not an array.", HeelsExtras.ValidateSnapshot(El("""{"EmoteConfigs":{}}""")));
        Assert.Equal("TempOffset is not an object.", HeelsExtras.ValidateSnapshot(El("""{"TempOffset":[]}""")));
        Assert.Equal("Tags is not an object.", HeelsExtras.ValidateSnapshot(El("""{"Tags":5}""")));
        Assert.Equal("HeelsConfig is not an array.", HeelsExtras.ValidateSnapshot(El("""{"HeelsConfig":{}}""")));
    }

    [Fact]
    public void TryReadEntry_full_entry_and_defaults()
    {
        var full = HeelsExtras.TryReadEntry(El(
            """{"Enabled":true,"Label":"","Locked":false,"ModelId":6135,"Offset":-0.031,"Path":"","PathMode":false,"RevertSlot":4,"Slot":4}"""));
        Assert.NotNull(full);
        Assert.True(full!.Value.Enabled);
        Assert.False(full.Value.Locked);
        Assert.Equal(6135, full.Value.ModelId);
        Assert.Equal(-0.031f, full.Value.Offset);
        Assert.Equal(4, full.Value.RevertSlot);
        Assert.Equal(4, full.Value.Slot);

        // Missing fields take SimpleHeels' defaults: enabled, offset 0, slots Feet (4).
        var empty = HeelsExtras.TryReadEntry(El("{}"));
        Assert.NotNull(empty);
        Assert.True(empty!.Value.Enabled);
        Assert.Null(empty.Value.Label);
        Assert.Equal(0f, empty.Value.Offset);
        Assert.Equal(0, empty.Value.ModelId);
        Assert.Equal(4, empty.Value.RevertSlot);
        Assert.Equal(4, empty.Value.Slot);
    }

    [Fact]
    public void TryReadEntry_malformed_types_are_null()
    {
        Assert.Null(HeelsExtras.TryReadEntry(El("[]")));
        Assert.Null(HeelsExtras.TryReadEntry(El("5")));
        Assert.Null(HeelsExtras.TryReadEntry(El("""{"Enabled":"yes"}""")));
        Assert.Null(HeelsExtras.TryReadEntry(El("""{"Locked":1}""")));
        Assert.Null(HeelsExtras.TryReadEntry(El("""{"PathMode":[]}""")));
        Assert.Null(HeelsExtras.TryReadEntry(El("""{"Label":5}""")));
        Assert.Null(HeelsExtras.TryReadEntry(El("""{"Path":{}}""")));
        Assert.Null(HeelsExtras.TryReadEntry(El("""{"ModelId":"abc"}""")));
        Assert.Null(HeelsExtras.TryReadEntry(El("""{"ModelId":1.5}""")));
        Assert.Null(HeelsExtras.TryReadEntry(El("""{"Offset":"tall"}""")));
        Assert.Null(HeelsExtras.TryReadEntry(El("""{"RevertSlot":true}""")));
        Assert.Null(HeelsExtras.TryReadEntry(El("""{"Slot":"feet"}""")));
    }

    [Fact]
    public void ValidateEntries_null_and_empty_are_ok()
    {
        Assert.Null(HeelsExtras.ValidateEntries(null));
        Assert.Null(HeelsExtras.ValidateEntries(El("null")));
        Assert.Null(HeelsExtras.ValidateEntries(El("[]")));
        Assert.Null(HeelsExtras.ValidateEntries(El(EntriesJson)));
    }

    [Fact]
    public void ValidateEntries_non_array_is_error()
    {
        Assert.Equal("HeelsConfig is not an array.", HeelsExtras.ValidateEntries(El("{}")));
        Assert.Equal("HeelsConfig is not an array.", HeelsExtras.ValidateEntries(El("""[[]][0]""".Replace("[[]][0]", "5"))));
    }

    [Fact]
    public void ValidateEntries_malformed_entry_is_error()
    {
        Assert.Equal("HeelsConfig contains a malformed entry.",
            HeelsExtras.ValidateEntries(El("""[{"Enabled":"wat"}]""")));
        Assert.Equal("HeelsConfig contains a malformed entry.",
            HeelsExtras.ValidateEntries(El("""["not an object"]""")));
    }

    [Fact]
    public void ValidateEntries_over_count_is_error()
    {
        var many = "[" + string.Join(",", Enumerable.Repeat("""{"ModelId":1}""", HeelsExtras.MaxEntries + 1)) + "]";
        Assert.Equal($"HeelsConfig has more than {HeelsExtras.MaxEntries} entries.",
            HeelsExtras.ValidateEntries(El(many)));
        // Exactly MaxEntries well-formed entries pass.
        var exactly = "[" + string.Join(",", Enumerable.Repeat("""{"ModelId":1}""", HeelsExtras.MaxEntries)) + "]";
        Assert.Null(HeelsExtras.ValidateEntries(El(exactly)));
    }

    [Fact]
    public void ValidateEntries_oversize_entry_is_error()
    {
        var big = new string('p', HeelsExtras.MaxEntryBytes);
        var entry = $$"""[{"Path":"{{big}}"}]""";
        Assert.Equal("HeelsConfig contains an oversize entry.", HeelsExtras.ValidateEntries(El(entry)));
    }

    [Fact]
    public void ValidateSubset_good_null_and_errors()
    {
        Assert.Null(HeelsExtras.ValidateSubset(Subset("""{"DefaultOffset":-0.04}""", EntriesJson)));
        // Null entries (no per-shoe overrides) is fine.
        Assert.Null(HeelsExtras.ValidateSubset(Subset("""{"DefaultOffset":-0.04}""", null)));

        Assert.Equal("Empty heels subset.", HeelsExtras.ValidateSubset(null));
        Assert.Equal("HeelsConfig is not an array.",
            HeelsExtras.ValidateSubset(new HeelsExtras.Subset { HeelsConfig = El("{}") }));
        Assert.Equal("SimpleHeels snapshot is not a JSON object.",
            HeelsExtras.ValidateSubset(new HeelsExtras.Subset { Snapshot = El("[]") }));
        var oversize = new HeelsExtras.Subset
        {
            Snapshot = El("{\"Tags\":{\"Big\":\"" + new string('y', HeelsExtras.MaxSubsetBytes) + "\"}}"),
        };
        Assert.StartsWith("Heels subset exceeds", HeelsExtras.ValidateSubset(oversize));
    }

    [Fact]
    public void HasEnabledEntry_rules()
    {
        Assert.False(HeelsExtras.HasEnabledEntry(null));
        Assert.False(HeelsExtras.HasEnabledEntry(El("{}")));
        Assert.False(HeelsExtras.HasEnabledEntry(El("[]")));
        Assert.True(HeelsExtras.HasEnabledEntry(El(EntriesJson)));
        Assert.False(HeelsExtras.HasEnabledEntry(El("""[{"Enabled":false,"ModelId":6135}]""")));
        // Malformed entries are simply not enabled.
        Assert.False(HeelsExtras.HasEnabledEntry(El("""["junk"]""")));
    }

    [Fact]
    public void ResolveCharacter_finds_the_config()
    {
        var cfg = HeelsExtras.ResolveCharacter(ConfigJson, "Rein Fall", 93);
        Assert.NotNull(cfg);
        Assert.Equal(6135, HeelsExtras.HeelsConfigOf(cfg)!.Value[0].GetProperty("ModelId").GetInt32());
        // Config structure preserved.
        Assert.True(cfg!.Value.TryGetProperty("Enabled", out var e) && e.GetBoolean());
    }

    [Fact]
    public void ResolveCharacter_missing_character_is_null()
    {
        Assert.Null(HeelsExtras.ResolveCharacter(ConfigJson, "Unknown Name", 93));
        Assert.Null(HeelsExtras.ResolveCharacter(ConfigJson, "Rein Fall", 94)); // no such world
        // World key must match exactly ("93" is a stringified uint).
        Assert.Null(HeelsExtras.ResolveCharacter(ConfigJson, "Rein Fall", 0));
    }

    [Fact]
    public void ResolveCharacter_bad_inputs_are_null()
    {
        Assert.Null(HeelsExtras.ResolveCharacter(null, "Rein Fall", 93));
        Assert.Null(HeelsExtras.ResolveCharacter("", "Rein Fall", 93));
        Assert.Null(HeelsExtras.ResolveCharacter(ConfigJson, "", 93));
        Assert.Null(HeelsExtras.ResolveCharacter(ConfigJson, null, 93));
        Assert.Null(HeelsExtras.ResolveCharacter("[]", "Rein Fall", 93)); // not an object
        Assert.Null(HeelsExtras.ResolveCharacter("{ broken", "Rein Fall", 93));
        Assert.Null(HeelsExtras.ResolveCharacter("""{"WorldCharacterDictionary":[]}""", "Rein Fall", 93));
    }

    [Fact]
    public void ResolveCharacter_honours_the_IdentifyAs_override()
    {
        const string withOverride =
            """
            {
              "IdentifyAs": {"12345": ["Rein Fall", 93]},
              "WorldCharacterDictionary": {
                "93": {
                  "Rein Fall": {"Enabled": true, "HeelsConfig": [{"ModelId": 6135, "Offset": -0.031}]}
                }
              }
            }
            """;
        var cfg = HeelsExtras.ResolveCharacter(withOverride, "Other Name", 1, contentId: 12345);
        Assert.NotNull(cfg);
        Assert.Equal(6135, HeelsExtras.HeelsConfigOf(cfg)!.Value[0].GetProperty("ModelId").GetInt32());

        // Without the contentId the override does not apply and the lookup misses.
        Assert.Null(HeelsExtras.ResolveCharacter(withOverride, "Other Name", 1));
    }

    [Fact]
    public void ResolveCharacter_IdentifyAs_object_form_is_tolerated()
    {
        const string objectForm =
            """
            {
              "IdentifyAs": {"12345": {"Item1": "Rein Fall", "Item2": 93}},
              "WorldCharacterDictionary": {
                "93": { "Rein Fall": {"HeelsConfig": [{"ModelId": 6135}]} }
              }
            }
            """;
        var cfg = HeelsExtras.ResolveCharacter(objectForm, "Other Name", 1, contentId: 12345);
        Assert.NotNull(cfg);
    }

    [Fact]
    public void HeelsConfigOf_edge_cases()
    {
        Assert.Null(HeelsExtras.HeelsConfigOf(null));
        Assert.Null(HeelsExtras.HeelsConfigOf(El("[]")));
        Assert.Null(HeelsExtras.HeelsConfigOf(El("""{"NoHeels":true}""")));
        // Not an array -> null.
        Assert.Null(HeelsExtras.HeelsConfigOf(El("""{"HeelsConfig":{}}""")));
        Assert.NotNull(HeelsExtras.HeelsConfigOf(El("""{"HeelsConfig":[]}""")));
    }

    [Fact]
    public void BuildRegisterPayload_merges_snapshot_and_entries()
    {
        var payload = HeelsExtras.BuildRegisterPayload(
            El("""{"DefaultOffset":-0.04,"EmoteConfigs":[]}"""), El(EntriesJson));
        Assert.NotNull(payload);
        using var doc = JsonDocument.Parse(payload!);
        var root = doc.RootElement;
        Assert.Equal(-0.04, root.GetProperty("DefaultOffset").GetDouble(), 6);
        Assert.True(root.TryGetProperty("EmoteConfigs", out var emotes) && emotes.ValueKind == JsonValueKind.Array);
        Assert.True(root.TryGetProperty("HeelsConfig", out var hc) && hc.GetArrayLength() == 1);
        Assert.Equal(6135, hc[0].GetProperty("ModelId").GetInt32());
    }

    [Fact]
    public void BuildRegisterPayload_replaces_the_snapshots_own_HeelsConfig()
    {
        // A future snapshot that includes HeelsConfig must be overridden, not duplicated.
        var payload = HeelsExtras.BuildRegisterPayload(
            El("""{"DefaultOffset":0,"HeelsConfig":[{"Stale":true}]}"""), El(EntriesJson));
        Assert.NotNull(payload);
        using var doc = JsonDocument.Parse(payload!);
        Assert.True(doc.RootElement.TryGetProperty("HeelsConfig", out var hc));
        Assert.Equal(1, hc.GetArrayLength());
        Assert.Equal(6135, hc[0].GetProperty("ModelId").GetInt32());
    }

    [Fact]
    public void BuildRegisterPayload_entries_only_and_null_cases()
    {
        // Entries only -> just the HeelsConfig key.
        var entriesOnly = HeelsExtras.BuildRegisterPayload(null, El(EntriesJson));
        Assert.NotNull(entriesOnly);
        using var d1 = JsonDocument.Parse(entriesOnly!);
        Assert.Equal(1, d1.RootElement.EnumerateObject().Count());
        Assert.True(d1.RootElement.TryGetProperty("HeelsConfig", out _));

        // Snapshot only -> snapshot verbatim.
        var snapOnly = HeelsExtras.BuildRegisterPayload(El("""{"DefaultOffset":-0.04}"""), null);
        Assert.NotNull(snapOnly);
        Assert.Equal("""{"DefaultOffset":-0.04}""", snapOnly);

        // Nothing usable -> null; an empty entries array is no payload either (never register
        // an empty subset).
        Assert.Null(HeelsExtras.BuildRegisterPayload(null, null));
        Assert.Null(HeelsExtras.BuildRegisterPayload(null, El("[]")));
        var emptyArr = HeelsExtras.BuildRegisterPayload(El("[]"), El("[]"));
        Assert.Null(emptyArr);
    }
}
