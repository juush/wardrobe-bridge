using System.Text.Json;
using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// The outfit document that rides a P2P transfer alongside the mod manifest: sender's outfit
/// (name/design + optional C+ shape and heels subset). Caps mirror OutfitExtras (32 KB) /
/// HeelsExtras (8 KB); a bad leg is omitted with an honest per-leg note, never a whole-document
/// failure; a received document is storable as a normal OutfitStore outfit (v2 keys intact).
/// </summary>
public class TransferOutfitTests
{
    private static JsonElement El(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private const string CustomizeOk = """{"Bones":{"j_bak_c":{"Translation":[0,1,2],"PropagateTranslation":true}}}""";
    private const string CustomizeBad = """{"Bones":{"j_bak_c":{"Translation":[1,2]}}}""";

    private static readonly string HeelsJson =
        HeelsExtras.ToJson(new HeelsExtras.Subset
        {
            Snapshot = El("""{"DefaultOffset":-0.04}"""),
            HeelsConfig = El("""[{"ModelId":6135,"Offset":-0.031,"Slot":4}]"""),
            Character = "Rein Fall",
        })!;

    private static TransferOutfit.TransferOutfitDoc FullDoc() => new()
    {
        Name = "Heeled Outfit",
        Design = El("""{"state":{"r":{"a":1}}}"""),
        Customize = El(CustomizeOk),
        Heels = HeelsJson,
        Job = "whm",
    };

    [Fact]
    public void Round_trips_design_customize_and_heels_through_json()
    {
        var json = TransferOutfit.ToJson(FullDoc());
        Assert.NotNull(json);
        var back = TransferOutfit.FromJson(json);
        Assert.NotNull(back);
        Assert.Equal("Heeled Outfit", back!.Name);
        Assert.NotNull(back.Design);
        Assert.NotNull(back.Customize);
        Assert.True(back.Customize!.Value.GetProperty("Bones").TryGetProperty("j_bak_c", out _));
        Assert.Equal(HeelsJson, back.Heels);
        Assert.Equal("whm", back.Job);
        Assert.True(TransferOutfit.HasExtras(back));
        // Legs: both ok
        Assert.Contains(back.Legs!, l => l.Leg == "customize" && l.Ok);
        Assert.Contains(back.Legs!, l => l.Leg == "heels" && l.Ok);
    }

    [Fact]
    public void Wire_shape_pins_the_camelCase_field_names()
    {
        var json = TransferOutfit.ToJson(FullDoc())!;
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.True(root.TryGetProperty("name", out _));
        Assert.True(root.TryGetProperty("design", out var design) && design.ValueKind == JsonValueKind.Object);
        Assert.True(root.TryGetProperty("customize", out var cz) && cz.ValueKind == JsonValueKind.Object);
        Assert.True(root.TryGetProperty("heels", out var hs) && hs.ValueKind == JsonValueKind.String);
        Assert.True(root.TryGetProperty("legs", out var legs) && legs.ValueKind == JsonValueKind.Array);
        Assert.Equal("customize", legs[0].GetProperty("leg").GetString());
        Assert.Equal("heels", legs[1].GetProperty("leg").GetString());
    }

    [Fact]
    public void Bad_customize_leg_is_omitted_with_an_honest_error()
    {
        var doc = new TransferOutfit.TransferOutfitDoc
        {
            Name = "Bad C+",
            Customize = El(CustomizeBad),
            Heels = HeelsJson,
        };
        var json = TransferOutfit.ToJson(doc);
        Assert.NotNull(json);
        var back = TransferOutfit.FromJson(json);
        Assert.NotNull(back);
        Assert.Null(back!.Customize); // omitted, not stored
        Assert.Equal(HeelsJson, back.Heels); // the good leg survives
        var note = back.Legs!.First(l => l.Leg == "customize");
        Assert.False(note.Ok);
        Assert.False(string.IsNullOrWhiteSpace(note.Error));
        Assert.Contains(back.Legs!, l => l.Leg == "heels" && l.Ok);
    }

    [Fact]
    public void Bad_heels_leg_is_omitted_with_an_honest_error()
    {
        var doc = new TransferOutfit.TransferOutfitDoc
        {
            Name = "Bad heels",
            Customize = El(CustomizeOk),
            Heels = "{ not json",
        };
        var back = TransferOutfit.FromJson(TransferOutfit.ToJson(doc));
        Assert.NotNull(back);
        Assert.Null(back!.Heels);
        Assert.NotNull(back.Customize);
        var note = back.Legs!.First(l => l.Leg == "heels");
        Assert.False(note.Ok);
        Assert.False(string.IsNullOrWhiteSpace(note.Error));
    }

    [Fact]
    public void Oversize_customize_is_omitted_not_serialized()
    {
        // ~40 KB of bone data: valid shape but over the 32 KB OutfitExtras cap.
        var bones = string.Join(",", Enumerable.Range(0, 400)
            .Select(i => $"\"b{i}\":{{\"Translation\":[0,0,0],\"Rotation\":[0,0,0],\"Scaling\":[1,1,1],\"ChildScaling\":[1,1,1]}}"));
        var big = El("{\"Bones\":{" + bones + "}}");
        Assert.NotNull(OutfitExtras.ValidateCustomize(big)); // over 32 KB or > 256 bones
        var doc = new TransferOutfit.TransferOutfitDoc { Name = "Big", Customize = big, Heels = HeelsJson };
        var back = TransferOutfit.FromJson(TransferOutfit.ToJson(doc));
        Assert.NotNull(back);
        Assert.Null(back!.Customize);
        Assert.Equal(HeelsJson, back.Heels);
        Assert.False(back.Legs!.First(l => l.Leg == "customize").Ok);
    }

    [Fact]
    public void Oversize_heels_is_omitted()
    {
        var big = "{\"Snapshot\":{\"Tags\":\"" + new string('x', 9000) + "\"}}";
        var doc = new TransferOutfit.TransferOutfitDoc { Name = "Big heels", Heels = big };
        var back = TransferOutfit.FromJson(TransferOutfit.ToJson(doc));
        Assert.NotNull(back);
        Assert.Null(back!.Heels);
        Assert.False(back.Legs!.First(l => l.Leg == "heels").Ok);
    }

    [Fact]
    public void Junk_and_oversize_documents_parse_to_null()
    {
        Assert.Null(TransferOutfit.FromJson(null));
        Assert.Null(TransferOutfit.FromJson(""));
        Assert.Null(TransferOutfit.FromJson("not json"));
        Assert.Null(TransferOutfit.FromJson("{}")); // no name → unusable
        Assert.Null(TransferOutfit.FromJson("{\"name\":\"   \"}"));
        var huge = "{\"name\":\"x\",\"heavy\":\"" + new string('p', TransferOutfit.MaxJsonBytes + 100) + "\"}";
        Assert.Null(TransferOutfit.FromJson(huge));
    }

    [Fact]
    public void Empty_legs_serialise_as_null_and_has_extras_is_false()
    {
        var json = TransferOutfit.ToJson(new TransferOutfit.TransferOutfitDoc { Name = "Plain" });
        var back = TransferOutfit.FromJson(json);
        Assert.NotNull(back);
        Assert.Null(back!.Customize);
        Assert.Null(back.Heels);
        Assert.False(TransferOutfit.HasExtras(back));
        Assert.All(back.Legs!, l => Assert.True(l.Ok)); // absent legs are not errors
    }

    [Fact]
    public void Received_id_is_stable_hex_prefixed_and_name_based()
    {
        var a = TransferOutfit.ReceivedId("Heeled Outfit");
        var b = TransferOutfit.ReceivedId("heeled outfit ");
        Assert.Equal(a, b); // trimmed + lowercased
        Assert.StartsWith("sync-", a);
        Assert.Equal(5 + 16, a.Length);
        Assert.NotEqual(a, TransferOutfit.ReceivedId("Other Outfit"));
        Assert.True(a.Length <= OutfitStore.MaxIdLength);
    }

    [Fact]
    public void MergeReceived_stores_the_outfit_with_both_legs_and_stable_on_resync()
    {
        var doc = FullDoc();
        var list = TransferOutfit.MergeReceived(new List<OutfitStore.Outfit>(), doc, new[] { "Mod A (sync)" }, 1000);
        Assert.NotNull(list);
        Assert.Single(list!);
        var o = list[0];
        Assert.Equal("Heeled Outfit", o.Name);
        Assert.Equal(new[] { "Mod A (sync)" }, o.Mods);
        Assert.Equal(1000, o.CreatedAt);
        Assert.NotNull(o.Customize);
        Assert.Equal(HeelsJson, o.Heels);
        Assert.StartsWith("sync-", o.Id);

        // Re-syncing the same name replaces rather than duplicates.
        var again = TransferOutfit.MergeReceived(list!, doc, new[] { "Mod B (sync)" }, 2000);
        Assert.NotNull(again);
        Assert.Single(again!);
        Assert.Equal(o.Id, again![0].Id);
        Assert.Equal(new[] { "Mod B (sync)" }, again[0].Mods);
    }

    [Fact]
    public void Explicit_id_wins_over_the_derived_one()
    {
        var doc = FullDoc();
        doc.Id = "peer-outfit-7";
        var list = TransferOutfit.MergeReceived(new List<OutfitStore.Outfit>(), doc, Array.Empty<string>(), 5)!;
        Assert.Equal("peer-outfit-7", list[0].Id);
        Assert.Empty(list[0].Mods);
    }
}

/// <summary>
/// A RECEIVED outfit (stored into OutfitStore through the transfer path) round-trips with its
/// v2 keys intact and — written to disk — reads back with customize + heels still attached,
/// exactly like a locally captured outfit. Old received/v1 outfits without the keys still parse.
/// </summary>
public class SyncReceivedOutfitStoreTests : IDisposable
{
    private readonly string _dir;

    public SyncReceivedOutfitStoreTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "wb-syncoutfit-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static JsonElement El(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static readonly string HeelsJson =
        HeelsExtras.ToJson(new HeelsExtras.Subset
        {
            Snapshot = El("""{"DefaultOffset":-0.04}"""),
            HeelsConfig = El("""[{"ModelId":6135,"Offset":-0.031,"Slot":4}]"""),
        })!;

    private const string CustomizeOk = """{"Bones":{"j_bak_c":{"Translation":[0,1,2]}}}""";

    [Fact]
    public void Received_outfit_survives_save_then_load_with_both_legs()
    {
        var doc = new TransferOutfit.TransferOutfitDoc
        {
            Name = "Received Heeled",
            Customize = El(CustomizeOk),
            Heels = HeelsJson,
        };
        var merged = TransferOutfit.MergeReceived(new List<OutfitStore.Outfit>(), doc, new[] { "Mod (sync)" }, 4242)!;
        Assert.True(OutfitStore.Save(_dir, merged));
        var back = OutfitStore.Load(_dir);
        Assert.Single(back);
        Assert.NotNull(back[0].Customize);
        Assert.Equal(HeelsJson, back[0].Heels);
        Assert.Equal(new[] { "Mod (sync)" }, back[0].Mods);
        Assert.Equal(4242, back[0].CreatedAt);
        // GET /outfits writer keeps both keys for the receiver's UI/list.
        using var outDoc = JsonDocument.Parse(OutfitStore.ToJson(back));
        var o = outDoc.RootElement[0];
        Assert.Equal(JsonValueKind.Object, o.GetProperty("customize").ValueKind);
        Assert.Equal(HeelsJson, o.GetProperty("heels").GetString());
    }

    [Fact]
    public void Received_outfit_without_extras_stays_a_valid_v1_compatible_row()
    {
        var doc = new TransferOutfit.TransferOutfitDoc { Name = "No Extras" };
        var merged = TransferOutfit.MergeReceived(new List<OutfitStore.Outfit>(), doc, Array.Empty<string>(), 7)!;
        Assert.True(OutfitStore.Save(_dir, merged));
        var back = OutfitStore.Load(_dir);
        Assert.Single(back);
        Assert.Null(back[0].Customize);
        Assert.Null(back[0].Heels);
        // Raw persisted JSON is a v2 document; the row still parses through TryParse (the
        // store's own incoming-outfit reader) without the optional keys.
        var raw = File.ReadAllText(Path.Combine(_dir, OutfitStore.FileName));
        using var doc2 = JsonDocument.Parse(raw);
        Assert.Equal(2, doc2.RootElement.GetProperty("version").GetInt32());
        var row = doc2.RootElement.GetProperty("outfits")[0];
        Assert.NotNull(OutfitStore.TryParse(row));
    }

    [Fact]
    public void Old_v1_document_on_disk_loads_next_to_a_received_one()
    {
        // Hand-write a v1 document (no customize/heels keys) then merge a received outfit in.
        File.WriteAllText(Path.Combine(_dir, OutfitStore.FileName),
            """{"version":1,"outfits":[{"id":"local1","name":"Old Local","mods":["m"],"design":null,"job":"WHM","autoApply":false,"createdAt":10,"updatedAt":10}]}""");
        var existing = OutfitStore.Load(_dir);
        Assert.Single(existing);
        Assert.Null(existing[0].Customize);

        var doc = new TransferOutfit.TransferOutfitDoc { Name = "New Received", Heels = HeelsJson };
        var merged = TransferOutfit.MergeReceived(existing, doc, Array.Empty<string>(), 20)!;
        Assert.Equal(2, merged.Count);
        Assert.True(OutfitStore.Save(_dir, merged));
        var back = OutfitStore.Load(_dir);
        Assert.Equal(2, back.Count);
        Assert.Contains(back, o => o.Id == "local1" && o.Customize is null && o.Heels is null);
        Assert.Contains(back, o => o.Name == "New Received" && o.Heels == HeelsJson);
    }
}
