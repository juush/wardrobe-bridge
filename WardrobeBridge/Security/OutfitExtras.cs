using System.Text;
using System.Text.Json;
using Newtonsoft.Json.Linq;

namespace WardrobeBridge.Security;

/// <summary>
/// PURE helpers for the two extra legs of an outfit apply: Customize+ (C+ bone profile) and
/// SimpleHeels (heels offsets). An outfit capture stores both alongside the Glamourer design as
/// optional keys on <see cref="OutfitStore.Outfit"/>; the apply pipeline is
/// Glamourer -> C+ -> Heels, each leg reporting its own ok/error.
///
/// C+ shape (api version (6,4), plugin 2.2.1.3): <c>{ "Bones": { boneName: { Translation,
/// Rotation, Scaling, ChildScaling, PropagateTranslation, PropagateRotation, PropagateScale,
/// ChildScaleIndependent } } }</c>. Vectors are 3 numbers; the booleans are flags; missing fields
/// default to zero/false. <see cref="ValidateCustomize"/> bounds the size (32 KB) and shape,
/// <see cref="FlattenCustomize"/> reduces it to the exact tree the C+ IPC serialiser emits
/// (one bone entry: last template wins in C+'s own IPC conversion) so capture and apply agree.
///
/// No Dalamud / IO here: callers do the IPC and file reads, xUnit drives this directly.
/// </summary>
public static class OutfitExtras
{
    /// <summary>Cap on the stored C+ shape JSON (UTF-8 bytes).</summary>
    public const int MaxCustomizeBytes = 32 * 1024;

    /// <summary>Cap on bone names in one C+ shape (the character skeleton has ~170 deform bones;
    /// 256 leaves headroom and bounds a hostile payload).</summary>
    public const int MaxBones = 256;

    /// <summary>Longest bone name kept (raw game bone names are short).</summary>
    public const int MaxBoneNameChars = 64;

    /// <summary>The legs of an outfit apply, in order. Glamourer first (it shapes the body the
    /// C+ bones and heels offsets then ride on); C+ second; Heels last. The route returns one
    /// per-leg result in exactly this order.</summary>
    public static readonly string[] ApplyOrder = { "glamourer", "customize", "heels" };

    /// <summary>C+ IPC error codes (CustomizePlus.Api enums / the decompiled endpoints):
    /// 0 ok; 1 invalid actor; 2 bad profile JSON; 3 not found (no active profile / no such id);
    /// 4 invalid operation; 255 unexpected.</summary>
    public static string? CustomizeErrorFor(int ec) => ec switch
    {
        0 => null,
        1 => "ActorNotFound",
        2 => "InvalidProfile",
        3 => "ProfileNotFound",
        4 => "InvalidOperation",
        255 => "UnexpectedError",
        _ => $"error {ec}",
    };

    /// <summary>
    /// Serialise a C+ shape compactly, capped at <see cref="MaxCustomizeBytes"/>. Returns null
    /// when the payload exceeds the cap (the caller drops the leg rather than truncating it).
    /// </summary>
    public static string? SerializeCustomize(JsonElement? customize)
    {
        if (customize is not { ValueKind: JsonValueKind.Object } c) return null;
        try
        {
            var json = JsonSerializer.Serialize(c);
            return Encoding.UTF8.GetByteCount(json) <= MaxCustomizeBytes ? json : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Convert a flatten result (a <see cref="System.Text.Json"/> <see cref="JsonElement"/>)
    /// into a Newtonsoft <see cref="JObject"/> so it serializes as real JSON inside a
    /// Newtonsoft-serialized response/hash input (Newtonsoft would otherwise serialize the
    /// JsonElement's .NET shape, emitting <c>{"ValueKind": 1}</c> instead of the profile).
    /// Null-safe: a null/undefined/null-kind element passes through as null; a non-object
    /// element yields null (callers only ever pass flattened C+ objects, which are always
    /// objects). The parsed token is independent of the source document's lifetime.
    /// </summary>
    public static JObject? ToNewtonsoft(JsonElement? customize)
    {
        if (customize is not { } el) return null;
        var kind = el.ValueKind;
        if (kind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        try
        {
            return JObject.Parse(el.GetRawText());
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Parse a stored C+ shape; null when malformed or oversize (or not an object).</summary>
    public static JsonElement? ParseCustomize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        if (Encoding.UTF8.GetByteCount(json) > MaxCustomizeBytes) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.Clone() : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Validate the C+ IPC shape (<c>IPCCharacterProfile</c>): an object with a <c>Bones</c>
    /// object whose entries are objects with optional 3-number vectors (Translation, Rotation,
    /// Scaling, ChildScaling) and optional booleans (PropagateTranslation, PropagateRotation,
    /// PropagateScale, ChildScaleIndependent). Returns an error text or null. A shape with no
    /// <c>Bones</c> key is accepted as an empty profile (C+ turns it into an empty temporary
    /// profile, which clears the character's current one — the caller decides whether that is
    /// wanted).
    /// </summary>
    public static string? ValidateCustomize(JsonElement? customize)
    {
        if (customize is null) return null;
        var c = customize.Value;
        if (c.ValueKind != JsonValueKind.Object) return "Customize shape is not a JSON object.";
        if (c.TryGetProperty("Bones", out var bones))
        {
            if (bones.ValueKind != JsonValueKind.Object) return "Bones is not a JSON object.";
            var n = 0;
            foreach (var b in bones.EnumerateObject())
            {
                if (++n > MaxBones) return $"Bones has more than {MaxBones} entries.";
                if (b.Name.Length == 0 || b.Name.Length > MaxBoneNameChars) return "Bone name is empty or too long.";
                if (b.Value.ValueKind != JsonValueKind.Object) return $"Bone '{b.Name}' is not an object.";
                foreach (var vec in new[] { "Translation", "Rotation", "Scaling", "ChildScaling" })
                {
                    if (!b.Value.TryGetProperty(vec, out var v) || v.ValueKind == JsonValueKind.Null) continue;
                    if (!IsVec3(v)) return $"Bone '{b.Name}' {vec} is not a 3-number vector.";
                }
                foreach (var flag in new[] { "PropagateTranslation", "PropagateRotation", "PropagateScale", "ChildScaleIndependent" })
                {
                    if (!b.Value.TryGetProperty(flag, out var f) || f.ValueKind == JsonValueKind.Null) continue;
                    if (f.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        return $"Bone '{b.Name}' {flag} is not a boolean.";
                }
            }
        }
        if (SerializeCustomize(c) is null)
            return $"Customize shape exceeds {MaxCustomizeBytes} bytes.";
        return null;
    }

    private static bool IsVec3(JsonElement v)
    {
        if (v.ValueKind != JsonValueKind.Array || v.GetArrayLength() != 3) return false;
        foreach (var x in v.EnumerateArray())
            if (x.ValueKind != JsonValueKind.Number) return false;
        return true;
    }

    /// <summary>
    /// Reduce a raw C+ profile JSON to the exact shape the C+ IPC accepts and returns: only the
    /// <c>Bones</c> key, each bone with the four 3-number vectors (zero-filled when absent) and
    /// the four flags (false when absent); unknown fields are dropped. Returns null when the
    /// input is not an object. The result is a new JSON document the caller owns.
    /// </summary>
    public static JsonElement? FlattenCustomize(JsonElement? customize)
    {
        if (customize is not { ValueKind: JsonValueKind.Object } c) return null;
        try
        {
            using var stream = new MemoryStream();
            using (var w = new Utf8JsonWriter(stream))
            {
                w.WriteStartObject();
                w.WritePropertyName("Bones");
                w.WriteStartObject();
                if (c.TryGetProperty("Bones", out var bones) && bones.ValueKind == JsonValueKind.Object)
                {
                    var n = 0;
                    foreach (var b in bones.EnumerateObject())
                    {
                        if (++n > MaxBones) break;
                        if (b.Name.Length == 0 || b.Name.Length > MaxBoneNameChars || b.Value.ValueKind != JsonValueKind.Object)
                            continue;
                        w.WritePropertyName(b.Name);
                        w.WriteStartObject();
                        WriteVec3(w, "Translation", b.Value);
                        WriteVec3(w, "Rotation", b.Value);
                        WriteVec3(w, "Scaling", b.Value);
                        WriteVec3(w, "ChildScaling", b.Value);
                        WriteFlag(w, "PropagateTranslation", b.Value);
                        WriteFlag(w, "PropagateRotation", b.Value);
                        WriteFlag(w, "PropagateScale", b.Value);
                        WriteFlag(w, "ChildScaleIndependent", b.Value);
                        w.WriteEndObject();
                    }
                }
                w.WriteEndObject();
                w.WriteEndObject();
            }
            using var doc = JsonDocument.Parse(stream.ToArray());
            return doc.RootElement.Clone();
        }
        catch
        {
            return null;
        }
    }

    private static void WriteVec3(Utf8JsonWriter w, string name, JsonElement bone)
    {
        w.WritePropertyName(name);
        w.WriteStartArray();
        if (bone.TryGetProperty(name, out var v) && IsVec3(v))
        {
            foreach (var x in v.EnumerateArray()) w.WriteNumberValue(x.GetDouble());
        }
        else
        {
            w.WriteNumberValue(0); w.WriteNumberValue(0); w.WriteNumberValue(0);
        }
        w.WriteEndArray();
    }

    private static void WriteFlag(Utf8JsonWriter w, string name, JsonElement bone)
    {
        var b = bone.TryGetProperty(name, out var f) && f.ValueKind == JsonValueKind.True;
        w.WriteBoolean(name, b);
    }

    /// <summary>True when a C+ shape has no bones (a temporary profile with zero bones clears
    /// the character's current C+ profile — the caller treats "no bones" as no-op at capture).</summary>
    public static bool IsEmptyCustomize(JsonElement? customize)
    {
        if (customize is not { ValueKind: JsonValueKind.Object } c) return true;
        if (!c.TryGetProperty("Bones", out var bones) || bones.ValueKind != JsonValueKind.Object) return true;
        foreach (var _ in bones.EnumerateObject()) return false;
        return true;
    }

    /// <summary>The per-leg outcome of an apply: ok/error plus an optional honest state flag
    /// (e.g. heels "pending_restart" on the file-write fallback).</summary>
    public readonly record struct LegResult(bool Ok, string? Error, string? State = null, bool Skipped = false)
    {
        public static LegResult Success() => new(true, null);
        public static LegResult Skip(string why) => new(true, null, why, true);
        public static LegResult Fail(string error) => new(false, error);
    }

    /// <summary>
    /// The per-leg decision for the C+ leg: which payload (if any) to apply given the outfit's
    /// stored shape and the plugin's availability. "no shape stored" is a graceful skip (old
    /// outfits lack the key), not an error. An empty shape (no bones) is also skipped — applying
    /// it would clear the character's C+ profile, which an outfit without C+ data must not do.
    /// </summary>
    public static LegResult DecideCustomize(JsonElement? customize, bool pluginAvailable)
    {
        if (customize is null) return LegResult.Skip("no_customize_data");
        if (customize.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return LegResult.Skip("no_customize_data");
        var err = ValidateCustomize(customize);
        if (err is not null) return LegResult.Fail(err);
        if (IsEmptyCustomize(customize)) return LegResult.Skip("empty_customize_data");
        if (!pluginAvailable) return LegResult.Fail("Customize+ is not available.");
        return LegResult.Success();
    }

    /// <summary>
    /// The per-leg decision for the heels leg: which path applies. Returns the path as a
    /// <see cref="HeelsPath"/>; null/absent subset is a graceful skip (old outfits lack the key).
    /// </summary>
    public enum HeelsPath
    {
        Skip,
        /// <summary>Preferred: SimpleHeels.RegisterPlayer with the captured snapshot + injected
        /// HeelsConfig (IPC deserialises HeelsConfig though its own serialiser suppresses it).</summary>
        IpcRegister,
        /// <summary>Clear: UnregisterPlayer (only when the request's clear_heels is set).</summary>
        IpcUnregister,
    }

    public readonly record struct HeelsDecision(HeelsPath Path, string? Error, string Reason)
    {
        public bool Ok => Error is null;
    }

    /// <summary>
    /// Decide the heels apply path for the request. <paramref name="subsetJson"/> is the outfit's
    /// stored heels key (null for old outfits); <paramref name="clearHeels"/> is the request's
    /// opt-in clear flag; <paramref name="pluginAvailable"/> is SimpleHeels' availability. Rules:
    ///  - no subset and no clear flag => Skip (no_heels_data): never unregisters on absence.
    ///  - clear flag => Unregister regardless of subset (explicit user request; plugin needed).
    ///  - subset present => validate; invalid => Fail. Otherwise Register, provided the
    ///    snapshot/entries payload can be built (empty subset => no-op skip).
    ///  - plugin absent => Fail (available:false carries the reason).
    /// </summary>
    public static HeelsDecision DecideHeels(string? subsetJson, bool clearHeels, bool pluginAvailable)
    {
        HeelsExtras.Subset? subset = null;
        string? parseError = null;
        if (!string.IsNullOrWhiteSpace(subsetJson))
        {
            subset = HeelsExtras.FromJson(subsetJson);
            if (subset is null) parseError = "Stored heels data is malformed or oversize.";
        }
        if (clearHeels)
        {
            if (!pluginAvailable) return new HeelsDecision(HeelsPath.Skip, "SimpleHeels is not available.", "unavailable");
            return new HeelsDecision(HeelsPath.IpcUnregister, null, "clear_requested");
        }
        if (string.IsNullOrWhiteSpace(subsetJson))
            return new HeelsDecision(HeelsPath.Skip, null, "no_heels_data");
        if (parseError is not null)
            return new HeelsDecision(HeelsPath.Skip, parseError, "malformed");
        var err = HeelsExtras.ValidateSubset(subset);
        if (err is not null) return new HeelsDecision(HeelsPath.Skip, err, "malformed");
        var hasSnapshot = subset!.Snapshot is { ValueKind: JsonValueKind.Object };
        var hasEntries = subset.HeelsConfig is { ValueKind: JsonValueKind.Array };
        if (!hasSnapshot && !hasEntries)
            return new HeelsDecision(HeelsPath.Skip, null, "empty_heels_data");
        var payload = HeelsExtras.BuildRegisterPayload(subset.Snapshot, subset.HeelsConfig);
        if (payload is null)
            return new HeelsDecision(HeelsPath.Skip, "Stored heels data has no usable payload.", "malformed");
        // The IPC path needs SimpleHeels loaded; the file-write fallback (pending_restart) is
        // the wrapper's call when IPC is unavailable but the config file is writable.
        return new HeelsDecision(HeelsPath.IpcRegister, null, pluginAvailable ? "register" : "ipc_unavailable");
    }
}
