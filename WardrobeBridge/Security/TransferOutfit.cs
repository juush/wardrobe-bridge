using System.Text;
using System.Text.Json;

namespace WardrobeBridge.Security;

/// <summary>
/// The OUTFIT DOCUMENT that rides the P2P data plane ALONGSIDE a mod transfer: the sender's
/// outfit (name, Glamourer design, optional Customize+ bone shape and optional SimpleHeels
/// subset) so a received outfit arrives with its C+ and heels legs and can be stored +
/// applied exactly like a locally captured one.
///
/// It deliberately does NOT travel in the 1200-byte control envelopes nor in the 2 MB
/// <see cref="TransferManifest"/> — the manifest stays mods+design only (fail-closed size
/// discipline). The outfit document is a relay message of its own, JSON, inside the
/// already-E2E-encrypted transfer channel.
///
/// Size caps are the SAME <see cref="OutfitExtras"/> / <see cref="HeelsExtras"/> caps the
/// capture path enforces: customize ≤ 32 KB (object, validated), heels ≤ 8 KB (string, subset
/// validated). A malformed or oversize payload is OMITTED for that leg with an honest per-leg
/// error (<see cref="TransferOutfitDoc.legs"/>) — never a whole-transfer failure.
///
/// Pure System.Text.Json (no Dalamud, no IO): xUnit drives it; the app's lib/sync-transfer.ts
/// serializes the same camelCase shape and its contract tests pin the field names.
/// </summary>
public static class TransferOutfit
{
    /// <summary>Hard cap on the serialized outfit document (bytes). The two legs are ≤ 32 KB
    /// and ≤ 8 KB; the wrapper + escaped heels string stay well under this.</summary>
    public const int MaxJsonBytes = 48 * 1024;

    /// <summary>Optional document schema version.</summary>
    public const int Version = 1;

    /// <summary>Longest outfit name kept (matches <see cref="OutfitStore.MaxNameLength"/>).</summary>
    public const int MaxNameChars = OutfitStore.MaxNameLength;

    /// <summary>Longest explicit outfit id kept (matches <see cref="OutfitStore.MaxIdLength"/>).</summary>
    public const int MaxIdChars = OutfitStore.MaxIdLength;

    /// <summary>The <c>legs</c> entries of a normalized document: one per C+/heels leg with
    /// ok (payload kept) or an honest error (payload omitted).</summary>
    public sealed class LegNote
    {
        public string Leg { get; set; } = "";
        public bool Ok { get; set; }
        public string? Error { get; set; }
    }

    /// <summary>
    /// UN-NORMALIZED view of the worn state used for LIVE-MIRROR change hashing: the capture
    /// path's raw legs before <see cref="TransferOutfitDoc"/> caps/validates them. It exists so
    /// the change-hash covers the whole worn state — a Customize+ payload over the 32 KB cap
    /// still changes the hash (the user changed their shape) rather than silently hashing the
    /// same "omitted" leg twice. Not a wire shape.
    /// </summary>
    public sealed class OutfitLite
    {
        public JsonElement? Design { get; set; }
        public JsonElement? Customize { get; set; }
        public string? Heels { get; set; }
        public string? Job { get; set; }
    }

    /// <summary>Wire + normalized document shape. camelCase JSON.</summary>
    public sealed class TransferOutfitDoc
    {
        /// <summary>Optional explicit outfit id (preferred when a peer re-syncs the same
        /// outfit). Absent → the receiver derives a stable one from the name.</summary>
        public string? Id { get; set; }
        public string Name { get; set; } = "";
        /// <summary>The outfit's Glamourer <c>design</c> object when the sender has one (same
        /// field the outfit store calls <c>design</c>).</summary>
        public JsonElement? Design { get; set; }
        /// <summary>The C+ bone shape (validated against <see cref="OutfitExtras.ValidateCustomize"/>),
        /// or null when omitted.</summary>
        public JsonElement? Customize { get; set; }
        /// <summary>The heels subset JSON STRING (<see cref="HeelsExtras.ToJson"/> shape),
        /// or null when omitted.</summary>
        public string? Heels { get; set; }
        public string? Job { get; set; }
        /// <summary>Per-leg notes from normalization (ok:false entries explain an omitted
        /// payload). Purely informational on the wire.</summary>
        public List<LegNote>? Legs { get; set; }
    }

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
    };

    /// <summary>
    /// Normalize a document: enforce every cap and validate the two optional legs. The result
    /// always has a usable core (name/id/design); a leg that is malformed or oversize is
    /// omitted (null) and recorded in <c>legs</c> with an honest error. Returns null only when
    /// the document itself is unusable (no name at all).
    /// </summary>
    public static TransferOutfitDoc? Normalize(TransferOutfitDoc? raw, out List<LegNote> notes)
    {
        notes = new List<LegNote>();
        if (raw is null) return null;
        var rawNotes = raw.Legs ?? new List<LegNote>();
        var name = (raw.Name ?? "").Trim();
        if (name.Length > MaxNameChars) name = name[..MaxNameChars];
        if (name.Length == 0) return null;

        string? id = null;
        if (!string.IsNullOrWhiteSpace(raw.Id))
        {
            var t = raw.Id!.Trim();
            if (t.Length <= MaxIdChars) id = t;
        }

        JsonElement? design = null;
        if (raw.Design is { ValueKind: JsonValueKind.Object } d)
            design = d.Clone();

        // Customize+ leg: object, validated, ≤ 32 KB serialized.
        JsonElement? customize = null;
        var customizeOk = true;
        string? customizeError = null;
        var customizeAbsent = true;
        if (raw.Customize is { } cz)
        {
            if (cz.ValueKind == JsonValueKind.Null || cz.ValueKind == JsonValueKind.Undefined)
            {
                // Absent: nothing to note (old/simple outfits).
            }
            else
            {
                customizeAbsent = false;
                if (cz.ValueKind != JsonValueKind.Object)
                {
                    customizeOk = false;
                    customizeError = "Customize shape is not a JSON object.";
                }
                else
                {
                    var err = OutfitExtras.ValidateCustomize(cz);
                    if (err is not null)
                    {
                        customizeOk = false;
                        customizeError = err;
                    }
                    else
                    {
                        customize = cz.Clone();
                    }
                }
            }
        }
        // A payload was omitted because it failed: keep the error so a re-normalized document
        // (the JSON round-trip) still explains itself instead of reading as "absent".
        if (!customizeOk)
            notes.Add(new LegNote { Leg = "customize", Ok = false, Error = customizeError });
        else if (!customizeAbsent)
            notes.Add(new LegNote { Leg = "customize", Ok = true });
        else if (rawNotes.Any(n => n is not null && n.Leg == "customize" && !n.Ok))
            notes.Add(new LegNote { Leg = "customize", Ok = false, Error = rawNotes.First(n => n is not null && n.Leg == "customize" && !n.Ok).Error });

        // Heels leg: subset JSON string, parsed + validated, ≤ 8 KB.
        string? heels = null;
        var heelsOk = true;
        string? heelsError = null;
        var heelsAbsent = string.IsNullOrWhiteSpace(raw.Heels);
        if (!heelsAbsent)
        {
            var parsed = HeelsExtras.FromJson(raw.Heels);
            if (parsed is null)
            {
                heelsOk = false;
                heelsError = "Stored heels data is malformed or oversize.";
            }
            else
            {
                var err = HeelsExtras.ValidateSubset(parsed);
                if (err is not null)
                {
                    heelsOk = false;
                    heelsError = err;
                }
                else
                {
                    // Re-serialise the validated subset compactly (same capped writer the
                    // capture path uses) so the stored string is canonical and bounded.
                    heels = HeelsExtras.ToJson(parsed);
                    if (heels is null)
                    {
                        heelsOk = false;
                        heelsError = "Stored heels data is malformed or oversize.";
                    }
                }
            }
        }
        // Same rule as the customize leg: keep the omission error across re-normalization.
        if (!heelsOk)
            notes.Add(new LegNote { Leg = "heels", Ok = false, Error = heelsError });
        else if (!heelsAbsent)
            notes.Add(new LegNote { Leg = "heels", Ok = true });
        else if (rawNotes.Any(n => n is not null && n.Leg == "heels" && !n.Ok))
            notes.Add(new LegNote { Leg = "heels", Ok = false, Error = rawNotes.First(n => n is not null && n.Leg == "heels" && !n.Ok).Error });

        var job = raw.Job?.Trim();
        if (string.IsNullOrEmpty(job)) job = null;

        return new TransferOutfitDoc
        {
            Id = id,
            Name = name,
            Design = design,
            Customize = customize,
            Heels = heels,
            Job = job is null ? null : (job!.Length > 16 ? job[..16] : job),
        };
    }

    /// <summary>Serialize camelCase compact JSON. Null when over <see cref="MaxJsonBytes"/>
    /// or the input is unusable.</summary>
    public static string? ToJson(TransferOutfitDoc? doc)
    {
        var norm = Normalize(doc, out var notes);
        if (norm is null) return null;
        norm.Legs = notes;
        try
        {
            var json = JsonSerializer.Serialize(norm, Json);
            return Encoding.UTF8.GetByteCount(json) <= MaxJsonBytes ? json : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Parse + normalize a document off the wire; null when malformed, oversize or
    /// unusable. Per-leg errors are kept in <c>legs</c> (with an omitted payload) — a bad leg
    /// never fails the document.</summary>
    public static TransferOutfitDoc? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        if (Encoding.UTF8.GetByteCount(json!) > MaxJsonBytes) return null;
        try
        {
            var raw = JsonSerializer.Deserialize<TransferOutfitDoc>(json!, Json);
            var norm = Normalize(raw, out var notes);
            if (norm is null) return null;
            norm.Legs = notes;
            return norm;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>True when the document carries at least one of the two optional legs.</summary>
    public static bool HasExtras(TransferOutfitDoc? doc)
        => doc is not null && (doc.Customize is not null || doc.Heels is not null);

    /// <summary>
    /// Deterministic outfit id for a received outfit: 16 hex chars from the name (the
    /// "sync-..." prefix marks provenance without a schema change). Stable across re-syncs
    /// of the same name so the receiver's list updates rather than duplicates.
    /// </summary>
    public static string ReceivedId(string name)
    {
        var clean = (name ?? "").Trim().ToLowerInvariant();
        var hex = FileDigest.Sha256Hex(Encoding.UTF8.GetBytes(clean)).Substring(0, 16);
        return "sync-" + hex;
    }

    /// <summary>
    /// Turn a normalized outfit document into an <see cref="OutfitStore.Outfit"/> for the
    /// receive path: every stored field (name, mods, design, customize, heels, job, timestamps)
    /// is filled so the outfit is indistinguishable from a locally captured one except for
    /// the id prefix. <paramref name="mods"/> are the synthetic Penumbra folders the transfer
    /// assembled (may be empty); <paramref name="nowMs"/> fills createdAt/updatedAt.
    /// </summary>
    public static OutfitStore.Outfit ToStoredOutfit(TransferOutfitDoc doc, IEnumerable<string> mods, long nowMs)
    {
        var id = string.IsNullOrWhiteSpace(doc.Id) ? ReceivedId(doc.Name) : doc.Id!;
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in mods ?? Array.Empty<string>())
        {
            var v = (m ?? "").Trim();
            if (v.Length > 0 && seen.Add(v)) list.Add(v);
        }
        return new OutfitStore.Outfit
        {
            Id = id,
            Name = doc.Name,
            Mods = list,
            Design = doc.Design,
            Customize = doc.Customize,
            Heels = doc.Heels,
            Job = doc.Job,
            AutoApply = false,
            CreatedAt = nowMs,
            UpdatedAt = nowMs,
        };
    }

    /// <summary>
    /// Pure receive-side step: normalize the document, build the stored outfit from it, merge
    /// into the existing list (<see cref="OutfitStore.Merge"/>) and return the new list. Null
    /// when the document is unusable (nothing to store).
    /// </summary>
    public static List<OutfitStore.Outfit>? MergeReceived(
        IReadOnlyList<OutfitStore.Outfit> existing, TransferOutfitDoc? doc, IEnumerable<string> mods, long nowMs)
    {
        var norm = Normalize(doc, out var notes);
        if (norm is null) return null;
        norm.Legs = notes;
        var outfit = ToStoredOutfit(norm, mods, nowMs);
        return OutfitStore.Merge(existing, new[] { outfit });
    }
}
