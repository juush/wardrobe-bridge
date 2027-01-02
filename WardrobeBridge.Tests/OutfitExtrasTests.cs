using System.Text.Json;
using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// The Customize+ and per-leg decision helpers behind an outfit's C+/heels legs: C+ shape
/// validation/normalisation and the Glamourer -> C+ -> Heels apply decisions. Pure.
/// </summary>
public class OutfitExtrasTests
{
    private static JsonElement El(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private const string ValidShape =
        """
        {"Bones":{"j_bak_c":{"Translation":[0,1,2],"Rotation":[0,0,0],
          "PropagateTranslation":true,"ChildScaleIndependent":false}}}
        """;

    [Fact]
    public void ApplyOrder_contract()
    {
        Assert.Equal(new[] { "glamourer", "customize", "heels" }, OutfitExtras.ApplyOrder);
    }

    [Fact]
    public void CustomizeErrorFor_mapping()
    {
        Assert.Null(OutfitExtras.CustomizeErrorFor(0));
        Assert.Equal("ActorNotFound", OutfitExtras.CustomizeErrorFor(1));
        Assert.Equal("InvalidProfile", OutfitExtras.CustomizeErrorFor(2));
        Assert.Equal("ProfileNotFound", OutfitExtras.CustomizeErrorFor(3));
        Assert.Equal("InvalidOperation", OutfitExtras.CustomizeErrorFor(4));
        Assert.Equal("UnexpectedError", OutfitExtras.CustomizeErrorFor(255));
        Assert.Equal("error 7", OutfitExtras.CustomizeErrorFor(7));
    }

    [Fact]
    public void SerializeCustomize_ParseCustomize_round_trip()
    {
        var shape = El(ValidShape);
        var json = OutfitExtras.SerializeCustomize(shape);
        Assert.NotNull(json);

        var back = OutfitExtras.ParseCustomize(json);
        Assert.NotNull(back);
        Assert.Equal(1, back!.Value.GetProperty("Bones").EnumerateObject().Count());
        Assert.True(back.Value.GetProperty("Bones").TryGetProperty("j_bak_c", out _));
    }

    [Fact]
    public void SerializeCustomize_ParseCustomize_rejections()
    {
        // Non-objects are refused both ways.
        Assert.Null(OutfitExtras.SerializeCustomize(null));
        Assert.Null(OutfitExtras.SerializeCustomize(El("[]")));
        Assert.Null(OutfitExtras.ParseCustomize(null));
        Assert.Null(OutfitExtras.ParseCustomize(""));
        Assert.Null(OutfitExtras.ParseCustomize("[]"));
        Assert.Null(OutfitExtras.ParseCustomize("{ broken"));
        // Oversize on either side.
        var big = new string('z', OutfitExtras.MaxCustomizeBytes);
        Assert.Null(OutfitExtras.SerializeCustomize(El($$"""{"Fill":"{{big}}"}""")));
        Assert.Null(OutfitExtras.ParseCustomize("""{"a":1}""" + new string(' ', OutfitExtras.MaxCustomizeBytes)));
    }

    [Fact]
    public void ValidateCustomize_accepts_valid_and_absent_Bones()
    {
        Assert.Null(OutfitExtras.ValidateCustomize(El(ValidShape)));
        // Absent/empty Bones is accepted (an empty temporary profile).
        Assert.Null(OutfitExtras.ValidateCustomize(El("{}")));
        Assert.Null(OutfitExtras.ValidateCustomize(El("""{"Bones":{}}""")));
        // Explicit nulls inside a bone are tolerated.
        Assert.Null(OutfitExtras.ValidateCustomize(El("""{"Bones":{"a":{"Translation":null,"PropagateRotation":null}}}""")));
        // Null input itself is valid (nothing to apply).
        Assert.Null(OutfitExtras.ValidateCustomize(null));
    }

    [Fact]
    public void ValidateCustomize_errors()
    {
        Assert.Equal("Customize shape is not a JSON object.", OutfitExtras.ValidateCustomize(El("[]")));
        Assert.Equal("Bones is not a JSON object.", OutfitExtras.ValidateCustomize(El("""{"Bones":[]}""")));
        Assert.Equal("Bone 'a' Translation is not a 3-number vector.",
            OutfitExtras.ValidateCustomize(El("""{"Bones":{"a":{"Translation":[1,2]}}}""")));
        Assert.Equal("Bone 'a' Rotation is not a 3-number vector.",
            OutfitExtras.ValidateCustomize(El("""{"Bones":{"a":{"Rotation":[1,2,3,4]}}}""")));
        Assert.Equal("Bone 'a' Scaling is not a 3-number vector.",
            OutfitExtras.ValidateCustomize(El("""{"Bones":{"a":{"Scaling":["1",2,3]}}}""")));
        Assert.Equal("Bone 'a' ChildScaling is not a 3-number vector.",
            OutfitExtras.ValidateCustomize(El("""{"Bones":{"a":{"ChildScaling":5}}}""")));
        Assert.Equal("Bone 'a' PropagateTranslation is not a boolean.",
            OutfitExtras.ValidateCustomize(El("""{"Bones":{"a":{"PropagateTranslation":1}}}""")));
        Assert.Equal("Bone 'a' PropagateRotation is not a boolean.",
            OutfitExtras.ValidateCustomize(El("""{"Bones":{"a":{"PropagateRotation":"yes"}}}""")));
        Assert.Equal("Bone 'a' PropagateScale is not a boolean.",
            OutfitExtras.ValidateCustomize(El("""{"Bones":{"a":{"PropagateScale":[]}}}""")));
        Assert.Equal("Bone 'a' ChildScaleIndependent is not a boolean.",
            OutfitExtras.ValidateCustomize(El("""{"Bones":{"a":{"ChildScaleIndependent":3}}}""")));
        Assert.Equal("Bone 'a' is not an object.", OutfitExtras.ValidateCustomize(El("""{"Bones":{"a":5}}""")));
        Assert.Equal("Bone name is empty or too long.", OutfitExtras.ValidateCustomize(El("""{"Bones":{"":{}}}""")));
    }

    [Fact]
    public void ValidateCustomize_bounds()
    {
        // More than MaxBones bones.
        var bones = string.Join(",", Enumerable.Range(0, OutfitExtras.MaxBones + 1)
            .Select(i => "\"b" + i + "\":{\"Translation\":[0,0,0]}"));
        Assert.Equal($"Bones has more than {OutfitExtras.MaxBones} entries.",
            OutfitExtras.ValidateCustomize(El("{\"Bones\":{" + bones + "}}")));
        // Bone name too long.
        var longName = new string('n', OutfitExtras.MaxBoneNameChars + 1);
        Assert.Equal("Bone name is empty or too long.",
            OutfitExtras.ValidateCustomize(El("{\"Bones\":{\"" + longName + "\":{}}}")));
        // Oversize shape (a single bone whose vector pads the JSON past the 32 KB cap).
        var big = new string('9', OutfitExtras.MaxCustomizeBytes);
        var pad = "{\"Bones\":{\"a\":{\"Translation\":[1,2,3],\"Label\":\"" + big + "\"}}}";
        Assert.StartsWith("Customize shape exceeds", OutfitExtras.ValidateCustomize(El(pad)));
    }

    [Fact]
    public void FlattenCustomize_normalises_to_the_ipc_shape()
    {
        var flat = OutfitExtras.FlattenCustomize(El(
            """
            {"Version":9,"Author":"someone","Bones":{
              "good":{"Translation":[1,2,3],"ExtraField":"dropped"},
              "bad_vec":{"Translation":[1,2]},
              "not_obj":5,
              "flags":{"PropagateRotation":true,"PropagateScale":false}}
            }
            """));
        Assert.NotNull(flat);
        var root = flat!.Value;
        // Unknown top-level fields dropped.
        Assert.Equal(1, root.EnumerateObject().Count());
        var bones = root.GetProperty("Bones");
        Assert.Equal(3, bones.EnumerateObject().Count()); // "not_obj" dropped, 3 object bones kept

        var good = bones.GetProperty("good");
        Assert.Equal(new[] { 1.0, 2.0, 3.0 }, good.GetProperty("Translation").EnumerateArray().Select(v => v.GetDouble()).ToArray());
        Assert.Equal(new double[] { 0, 0, 0 }, good.GetProperty("Rotation").EnumerateArray().Select(v => v.GetDouble()).ToArray());
        Assert.Equal(new double[] { 0, 0, 0 }, good.GetProperty("Scaling").EnumerateArray().Select(v => v.GetDouble()).ToArray());
        Assert.Equal(new double[] { 0, 0, 0 }, good.GetProperty("ChildScaling").EnumerateArray().Select(v => v.GetDouble()).ToArray());
        Assert.False(good.GetProperty("PropagateTranslation").GetBoolean());
        Assert.False(good.GetProperty("PropagateRotation").GetBoolean());

        // Bad vector inside a bone is zero-filled (it passes the object test; validation is the gate).
        Assert.Equal(new double[] { 0, 0, 0 }, bones.GetProperty("bad_vec").GetProperty("Translation").EnumerateArray().Select(v => v.GetDouble()).ToArray());

        var flags = bones.GetProperty("flags");
        Assert.False(flags.GetProperty("PropagateTranslation").GetBoolean());
        Assert.True(flags.GetProperty("PropagateRotation").GetBoolean());
        Assert.False(flags.GetProperty("PropagateScale").GetBoolean());
        Assert.False(flags.GetProperty("ChildScaleIndependent").GetBoolean());
    }

    [Fact]
    public void FlattenCustomize_null_and_no_bones()
    {
        Assert.Null(OutfitExtras.FlattenCustomize(null));
        Assert.Null(OutfitExtras.FlattenCustomize(El("[]")));
        // Absent Bones -> an empty Bones object.
        var empty = OutfitExtras.FlattenCustomize(El("{}"));
        Assert.NotNull(empty);
        Assert.Equal(0, empty!.Value.GetProperty("Bones").EnumerateObject().Count());
    }

    [Fact]
    public void IsEmptyCustomize_rules()
    {
        Assert.True(OutfitExtras.IsEmptyCustomize(null));
        Assert.True(OutfitExtras.IsEmptyCustomize(El("[]")));
        Assert.True(OutfitExtras.IsEmptyCustomize(El("{}")));
        Assert.True(OutfitExtras.IsEmptyCustomize(El("""{"Bones":[]}""")));
        Assert.True(OutfitExtras.IsEmptyCustomize(El("""{"Bones":{}}""")));
        Assert.False(OutfitExtras.IsEmptyCustomize(El(ValidShape)));
    }

    [Fact]
    public void DecideCustomize_rules()
    {
        // Nothing stored: graceful skip.
        Assert.True(OutfitExtras.DecideCustomize(null, pluginAvailable: true).Skipped);
        Assert.Equal("no_customize_data", OutfitExtras.DecideCustomize(null, true).State);
        Assert.True(OutfitExtras.DecideCustomize(El("null"), true).Skipped);

        // Empty shape: skip, applying it would clear the profile.
        Assert.True(OutfitExtras.DecideCustomize(El("{}"), true).Skipped);
        Assert.Equal("empty_customize_data", OutfitExtras.DecideCustomize(El("""{"Bones":{}}"""), true).State);

        // Invalid shape fails regardless of availability.
        var bad = OutfitExtras.DecideCustomize(El("""{"Bones":{"a":{"Translation":[1,2]}}}"""), pluginAvailable: true);
        Assert.False(bad.Ok);
        Assert.Contains("Translation", bad.Error);

        // Valid but plugin absent: fail honestly.
        var noPlugin = OutfitExtras.DecideCustomize(El(ValidShape), pluginAvailable: false);
        Assert.False(noPlugin.Ok);
        Assert.Contains("not available", noPlugin.Error);

        // Valid and available: success.
        var ok = OutfitExtras.DecideCustomize(El(ValidShape), pluginAvailable: true);
        Assert.True(ok.Ok);
        Assert.False(ok.Skipped);
        Assert.Null(ok.Error);
    }

    [Fact]
    public void DecideHeels_skip_paths()
    {
        // No subset, no clear -> skip, no error.
        var none = OutfitExtras.DecideHeels(null, clearHeels: false, pluginAvailable: true);
        Assert.True(none.Ok);
        Assert.Equal(OutfitExtras.HeelsPath.Skip, none.Path);
        Assert.Equal("no_heels_data", none.Reason);

        // A subset that carries neither part is malformed (FromJson refuses it) -> skip with
        // the malformed error, never an unregister.
        var empty = OutfitExtras.DecideHeels(
            """{"snapshot":null,"heelsConfig":null,"character":"Rein Fall"}""", false, true);
        Assert.False(empty.Ok);
        Assert.Equal(OutfitExtras.HeelsPath.Skip, empty.Path);
        Assert.Equal("malformed", empty.Reason);
    }

    [Fact]
    public void DecideHeels_clear_paths()
    {
        var ok = OutfitExtras.DecideHeels(null, clearHeels: true, pluginAvailable: true);
        Assert.True(ok.Ok);
        Assert.Equal(OutfitExtras.HeelsPath.IpcUnregister, ok.Path);
        Assert.Equal("clear_requested", ok.Reason);

        // Clear requested but plugin absent: fail.
        var bad = OutfitExtras.DecideHeels(null, clearHeels: true, pluginAvailable: false);
        Assert.False(bad.Ok);
        Assert.Equal(OutfitExtras.HeelsPath.Skip, bad.Path);
        Assert.Equal("unavailable", bad.Reason);
    }

    [Fact]
    public void DecideHeels_register_paths()
    {
        var subset = new HeelsExtras.Subset
        {
            Snapshot = El("""{"DefaultOffset":-0.04,"EmoteConfigs":[]}"""),
            HeelsConfig = El("""[{"ModelId":6135,"Offset":-0.031,"Slot":4}]"""),
            Character = "Rein Fall",
        };
        var json = HeelsExtras.ToJson(subset)!;

        var ok = OutfitExtras.DecideHeels(json, clearHeels: false, pluginAvailable: true);
        Assert.True(ok.Ok);
        Assert.Equal(OutfitExtras.HeelsPath.IpcRegister, ok.Path);
        Assert.Equal("register", ok.Reason);

        // Plugin unavailable but the subset is fine: still Register, reason says so.
        var noPlugin = OutfitExtras.DecideHeels(json, clearHeels: false, pluginAvailable: false);
        Assert.True(noPlugin.Ok);
        Assert.Equal(OutfitExtras.HeelsPath.IpcRegister, noPlugin.Path);
        Assert.Equal("ipc_unavailable", noPlugin.Reason);
    }

    [Fact]
    public void DecideHeels_malformed_is_fail_not_crash()
    {
        var bad = OutfitExtras.DecideHeels("{ broken", clearHeels: false, pluginAvailable: true);
        Assert.False(bad.Ok);
        Assert.Equal(OutfitExtras.HeelsPath.Skip, bad.Path);
        Assert.Equal("malformed", bad.Reason);

        // Well-formed JSON but wrong shape -> malformed too.
        var wrongShape = OutfitExtras.DecideHeels("""{"snapshot":[],"heelsConfig":[]}""", false, true);
        Assert.False(wrongShape.Ok);
        Assert.Equal("malformed", wrongShape.Reason);
    }

    // The capture handlers used to place a System.Text.Json JsonElement straight into a
    // Newtonsoft-serialized response, so the client received {"ValueKind":1} instead of the
    // C+ profile. ToNewtonsoft is the conversion that fixes that; pin that it produces a
    // real JObject that serializes to the same JSON (never the .NET shape stub).
    [Fact]
    public void ToNewtonsoft_null_safe()
    {
        Assert.Null(OutfitExtras.ToNewtonsoft(null));
        Assert.Null(OutfitExtras.ToNewtonsoft(El("null")));
    }

    [Fact]
    public void ToNewtonsoft_is_jobject_and_serializes_real_json()
    {
        var flat = OutfitExtras.FlattenCustomize(El(ValidShape));
        Assert.NotNull(flat);

        var jo = OutfitExtras.ToNewtonsoft(flat);
        Assert.NotNull(jo);
        Assert.IsType<Newtonsoft.Json.Linq.JObject>(jo);

        // Newtonsoft (the HttpBridge serializer) writes the real profile, not a ValueKind stub.
        var serialized = Newtonsoft.Json.JsonConvert.SerializeObject(jo);
        Assert.DoesNotContain("ValueKind", serialized);
        using var doc = JsonDocument.Parse(serialized);
        var root = doc.RootElement;
        Assert.True(root.TryGetProperty("Bones", out var bonesEl));
        Assert.True(bonesEl.TryGetProperty("j_bak_c", out var bone));
        var tr = bone.GetProperty("Translation");
        Assert.Equal(3, tr.GetArrayLength());
        Assert.Equal(1, tr[1].GetDouble());

        // Round-trips to the same JSON STJ would have written for the element.
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(flat.Value), serialized);
    }

    [Fact]
    public void ToNewtonsoft_non_object_yields_null()
    {
        Assert.Null(OutfitExtras.ToNewtonsoft(El("[]")));
        Assert.Null(OutfitExtras.ToNewtonsoft(El("42")));
    }
}
