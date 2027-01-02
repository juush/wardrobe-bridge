using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace WardrobeBridge.Security;

/// <summary>
/// Typed message envelope for Wardrobe-to-Wardrobe signals carried over the messenger's tell
/// pipeline (sync-shell requests, consents, outfit manifests, later shells). Sits ON TOP of
/// <see cref="MessageCodec"/>: the plaintext payload of an encoded tell is a JSON envelope of
/// the form
///
///     {"v":1,"k":"sync.req","d":{...}}
///
/// where "k" (kind) discriminates the structured signal and "d" is its data. Old builds that
/// receive one just render the JSON as plain conversation text (the existing behavior for
/// encoded tells) — no crash, no confusion, and the new kind dispatches only when BOTH builds
/// speak it. Pure: no ImGui, no Dalamud — xUnit drives it directly.
/// </summary>
public static class SyncEnvelope
{
    /// <summary>Envelope schema version.</summary>
    public const int Version = 1;

    /// <summary>Upper bound on a decoded envelope's UTF-8 length (bytes). Kept well under the
    /// codec's <see cref="MessageCodec.MaxMessageBytes"/> so the JSON overhead always fits one
    /// reassembled tell; bulk data (manifests) travels as SEQUENCES of envelopes, not one.</summary>
    public const int MaxEnvelopeBytes = 1200;

    /// <summary>Bound on kind length and every string field read from the envelope (a hostile
    /// tell must not hand the parser an unbounded string).</summary>
    private const int MaxKindChars = 40;

    /// <summary>Kinds (exact strings on the wire): the sync handshake and its follow-ups.</summary>
    public const string KindSyncRequest = "sync.req";
    public const string KindSyncApprove = "sync.ok";
    public const string KindSyncDeny = "sync.no";
    public const string KindSyncCancel = "sync.cancel";
    // P2P mod-transfer control plane (the data plane rides the app's Supabase Realtime relay;
    // these tells only carry consent + the per-transfer key/channel + completion).
    public const string KindTxOffer = "sync.tx.offer";
    public const string KindTxAccept = "sync.tx.accept";
    public const string KindTxDecline = "sync.tx.decline";
    public const string KindTxCancel = "sync.tx.cancel";
    public const string KindTxDone = "sync.tx.done";
    // LIVE MIRROR control plane: enable/ack (key + channel + gen) and disable/decline. Both
    // fit the 1200-byte budget (key 32 hex + channel ≤ 24 chars); the live state itself never
    // rides chat — it rides the per-pair realtime channel named here.
    public const string KindLiveOn = "sync.live.on";
    public const string KindLiveOff = "sync.live.off";

    /// <summary>True when the reassembled tell text parses as a sync envelope of the current
    /// version with a KNOWN kind. Unknown kinds parse but yield null from <see cref="Parse"/>
    /// (forward compatibility: drop, don't crash); a hostile tell never throws.</summary>
    public static bool LooksEnvelope(string? text) => TryParse(text, out _, out _);

    /// <summary>Parse the reassembled tell text into (kind, data-json). False when it is not an
    /// envelope: wrong shape, unknown version, or a kind the build doesn't know. Parsing is
    /// bounded: the whole text ≤ <see cref="MaxEnvelopeBytes"/> UTF-8 bytes, the kind short,
    /// and the data re-serialized compactly and re-checked before use.</summary>
    public static bool TryParse(string? text, out string kind, out string? data)
    {
        kind = "";
        data = null;
        if (string.IsNullOrWhiteSpace(text) || text![0] != '{' || !text.EndsWith("}"))
            return false;
        if (Encoding.UTF8.GetByteCount(text) > MaxEnvelopeBytes)
            return false;
        try
        {
            var o = JObject.Parse(text);
            if (o["v"]?.Type != JTokenType.Integer || (int)o["v"]! != Version)
                return false;
            var k = o["k"]?.ToString();
            if (k is null || k.Length == 0 || k.Length > MaxKindChars)
                return false;
            var dNode = o["d"];
            var d = dNode is null ? "null" : dNode.ToString(Formatting.None);
            if (Encoding.UTF8.GetByteCount(d) > MaxEnvelopeBytes)
                return false;
            if (!KnownKinds.Contains(k))
                return false;
            kind = k;
            data = d;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Known kinds: the handshake family (more kinds land with their features).</summary>
    private static readonly HashSet<string> KnownKinds = new(StringComparer.Ordinal)
    {
        KindSyncRequest, KindSyncApprove, KindSyncDeny, KindSyncCancel,
        KindTxOffer, KindTxAccept, KindTxDecline, KindTxCancel, KindTxDone,
        KindLiveOn, KindLiveOff,
    };

    /// <summary>Build a one-tell envelope (caller checks the data fits). False when too big.</summary>
    public static bool TryBuild(string kind, string? data, out string envelope)
    {
        envelope = "";
        if (kind.Length == 0 || kind.Length > MaxKindChars || !KnownKinds.Contains(kind))
            return false;
        var d = data ?? "null";
        if (Encoding.UTF8.GetByteCount(d) > MaxEnvelopeBytes)
            return false;
        try
        {
            // Round-trip through JObject to guarantee the exact shape the parser expects
            // (compact, no stray fields a hostile "data" string could smuggle in).
            var o = new JObject { ["v"] = Version, ["k"] = kind, ["d"] = JToken.Parse(d) };
            envelope = o.ToString(Formatting.None);
            return envelope.Length <= MaxEnvelopeBytes && Encoding.UTF8.GetByteCount(envelope) <= MaxEnvelopeBytes;
        }
        catch
        {
            return false;
        }
    }
}
