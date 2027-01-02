using System.Text.Json;
using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// The v2 optional keys on <see cref="OutfitStore.Outfit"/>: the Customize+ shape (object) and
/// the SimpleHeels subset (JSON string produced by HeelsExtras.ToJson). Old v1 documents lack
/// both keys; malformed values are dropped (the outfit itself is kept when it has a valid id).
/// </summary>
public class OutfitStoreExtrasTests
{
    private static JsonElement El(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private const string CustomizeOk = """{"Bones":{"j_bak_c":{"Translation":[0,1,2]}}}""";
    private const string CustomizeBad = """{"Bones":{"j_bak_c":{"Translation":[1,2]}}}""";

    private static readonly string HeelsJson =
        HeelsExtras.ToJson(new HeelsExtras.Subset
        {
            Snapshot = El("""{"DefaultOffset":-0.04}"""),
            HeelsConfig = El("""[{"ModelId":6135,"Offset":-0.031,"Slot":4}]"""),
            Character = "Rein Fall",
        })!;

    [Fact]
    public void TryParse_accepts_optional_keys()
    {
        var parsed = OutfitStore.TryParse(El($$"""
            {"id":"o1","name":"Heeled","mods":["m"],"design":null,
             "customize":{{CustomizeOk}},"heels":{{JsonSerializer.Serialize(HeelsJson)}}}
            """));
        Assert.NotNull(parsed);
        Assert.NotNull(parsed!.Customize);
        Assert.True(parsed.Customize!.Value.GetProperty("Bones").TryGetProperty("j_bak_c", out _));
        Assert.Equal(HeelsJson, parsed.Heels);
    }

    [Fact]
    public void TryParse_customize_non_object_rejects()
    {
        Assert.Null(OutfitStore.TryParse(El("""{"id":"o1","customize":5}""")));
        Assert.Null(OutfitStore.TryParse(El("""{"id":"o1","customize":"nope"}""")));
        Assert.Null(OutfitStore.TryParse(El("""{"id":"o1","customize":[]}""")));
    }

    [Fact]
    public void TryParse_heels_non_string_rejects()
    {
        Assert.Null(OutfitStore.TryParse(El("""{"id":"o1","heels":5}""")));
        Assert.Null(OutfitStore.TryParse(El("""{"id":"o1","heels":{}}""")));
        Assert.Null(OutfitStore.TryParse(El("""{"id":"o1","heels":[]}""")));
        // Explicit nulls are fine (key present but empty).
        Assert.NotNull(OutfitStore.TryParse(El("""{"id":"o1","heels":null,"customize":null}""")));
    }

    [Fact]
    public void Normalize_drops_invalid_customize_keeps_outfit()
    {
        var raw = new OutfitStore.Outfit
        {
            Id = "o1",
            Customize = El(CustomizeBad), // Translation is not a 3-number vector
        };
        var norm = OutfitStore.Normalize(raw);
        Assert.NotNull(norm); // outfit kept
        Assert.Null(norm!.Customize); // bad shape dropped
    }

    [Fact]
    public void Normalize_drops_malformed_heels_keeps_outfit()
    {
        var raw = new OutfitStore.Outfit { Id = "o1", Heels = "{ broken json" };
        var norm = OutfitStore.Normalize(raw);
        Assert.NotNull(norm);
        Assert.Null(norm!.Heels);

        // Well-formed JSON but not a subset shape is also dropped (FromJson refuses a
        // subset with neither snapshot nor entries).
        var wrongShape = new OutfitStore.Outfit { Id = "o1", Heels = """{"random":"stuff"}""" };
        Assert.Null(OutfitStore.Normalize(wrongShape)!.Heels);
    }

    [Fact]
    public void Normalize_keeps_valid_extras()
    {
        var norm = OutfitStore.Normalize(new OutfitStore.Outfit
        {
            Id = "o1",
            Customize = El(CustomizeOk),
            Heels = HeelsJson,
        });
        Assert.NotNull(norm);
        Assert.NotNull(norm!.Customize);
        Assert.Equal(HeelsJson, norm.Heels);
    }

    [Fact]
    public void ToJson_round_trips_the_keys()
    {
        var outfit = OutfitStore.Normalize(new OutfitStore.Outfit
        {
            Id = "o1",
            Customize = El(CustomizeOk),
            Heels = HeelsJson,
        })!;
        var json = OutfitStore.ToJson(new[] { outfit });
        using var doc = JsonDocument.Parse(json);
        var o = doc.RootElement[0];
        Assert.True(o.TryGetProperty("customize", out var cz) && cz.ValueKind == JsonValueKind.Object);
        Assert.True(cz.TryGetProperty("Bones", out _));
        Assert.True(o.TryGetProperty("heels", out var hs) && hs.ValueKind == JsonValueKind.String);
        Assert.Equal(HeelsJson, hs.GetString());

        var response = OutfitStore.ToResponseJson(new[] { outfit });
        using var rd = JsonDocument.Parse(response);
        var ro = rd.RootElement.GetProperty("outfits")[0];
        Assert.True(ro.TryGetProperty("customize", out _) && ro.TryGetProperty("heels", out _));
        Assert.Equal(HeelsJson, ro.GetProperty("heels").GetString());
    }

    [Fact]
    public void ToJson_omitted_keys_serialise_as_null()
    {
        var outfit = OutfitStore.Normalize(new OutfitStore.Outfit { Id = "o1" })!;
        using var doc = JsonDocument.Parse(OutfitStore.ToJson(new[] { outfit }));
        var o = doc.RootElement[0];
        Assert.True(o.TryGetProperty("customize", out var cz) && cz.ValueKind == JsonValueKind.Null);
        Assert.True(o.TryGetProperty("heels", out var hs) && hs.ValueKind == JsonValueKind.Null);
    }

    [Fact]
    public void V1_document_without_the_keys_still_parses()
    {
        var parsed = OutfitStore.TryParse(El(
            """{"id":"o1","name":"Old","mods":["m"],"design":{"state":{}},"job":"whm","autoApply":true,"createdAt":100,"updatedAt":100}"""));
        Assert.NotNull(parsed);
        Assert.Null(parsed!.Customize);
        Assert.Null(parsed.Heels);
        Assert.Equal("WHM", parsed.Job);
        Assert.True(parsed.AutoApply);
    }
}
