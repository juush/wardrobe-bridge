using System.Text.Json;

namespace WardrobeBridge.Security;

/// <summary>
/// Pure payload builders/parsers for the sync.tx.* control envelopes (sync.tx.offer,
/// sync.tx.accept, sync.tx.decline, sync.tx.cancel, sync.tx.done). Each payload must fit the
/// 1200-byte <see cref="SyncEnvelope.MaxEnvelopeBytes"/> budget, so the offer carries only the
/// transfer id, the 128-bit transfer key (32 hex), the relay channel name (txn:&lt;id&gt;) and the
/// manifest summary (mod count, file count, total bytes) — NOT the file list (that travels
/// over the relay in the data plane). Pure System.Text.Json: xUnit drives it; the app's
/// lib/sync-transfer.ts serializes the same camelCase shape.
/// </summary>
public static class TransferEnvelopes
{
    /// <summary>A transfer id is a 16-32 char lowercase hex string.</summary>
    public const int MinIdChars = 8;
    public const int MaxIdChars = 40;

    /// <summary>Relay channel prefix; the offer names "txn:&lt;id&gt;" (configurable on the app side).</summary>
    public const string ChannelPrefix = "txn:";

    public sealed class OfferPayload
    {
        public string Tx { get; set; } = "";
        /// <summary>Transfer key, 32 lowercase hex (AES-128-derived via TransferCrypto.DeriveKey).</summary>
        public string Key { get; set; } = "";
        /// <summary>Supabase Realtime broadcast channel name, "txn:&lt;random&gt;".</summary>
        public string Channel { get; set; } = "";
        public int Mods { get; set; }
        public int Files { get; set; }
        public long Bytes { get; set; }
    }

    public sealed class ReplyPayload
    {
        public string Tx { get; set; } = "";
    }

    public static bool IsValidTransferId(string? id)
    {
        if (id is null || id.Length < MinIdChars || id.Length > MaxIdChars)
            return false;
        foreach (var c in id)
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
                return false;
        return true;
    }

    /// <summary>True when the channel name is the canonical "txn:&lt;id&gt;" form for the id.</summary>
    public static bool IsValidChannel(string? channel, string? id)
        => channel == ChannelPrefix + id && IsValidTransferId(id);

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
    };

    /// <summary>Build the sync.tx.offer envelope for a validated manifest summary. Null when
    /// the inputs are invalid or the built envelope would exceed 1200 bytes.</summary>
    public static string? BuildOffer(string txId, string keyHex, string channel, int mods, int files, long bytes)
    {
        if (!IsValidTransferId(txId) || !TransferCrypto.IsValidKeyHex(keyHex) || !IsValidChannel(channel, txId))
            return null;
        var payload = new OfferPayload
        {
            Tx = txId, Key = keyHex, Channel = channel,
            Mods = Math.Max(0, mods), Files = Math.Max(0, files), Bytes = Math.Max(0, bytes),
        };
        var json = JsonSerializer.Serialize(payload, Json);
        return SyncEnvelope.TryBuild(SyncEnvelope.KindTxOffer, json, out var env) ? env : null;
    }

    /// <summary>Parse a sync.tx.offer payload; null when malformed, oversize, or invalid
    /// (fail closed).</summary>
    public static OfferPayload? ParseOffer(string? data)
    {
        if (string.IsNullOrWhiteSpace(data))
            return null;
        try
        {
            var p = JsonSerializer.Deserialize<OfferPayload>(data!, Json);
            if (p is null) return null;
            if (!IsValidTransferId(p.Tx) || !TransferCrypto.IsValidKeyHex(p.Key) || !IsValidChannel(p.Channel, p.Tx))
                return null;
            if (p.Mods < 0 || p.Files < 0 || p.Bytes < 0)
                return null;
            return p;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Build a simple {tx} reply envelope (accept/decline/cancel/done).</summary>
    public static string? BuildReply(string kind, string txId)
    {
        if (!IsValidTransferId(txId) || kind is not (SyncEnvelope.KindTxAccept or SyncEnvelope.KindTxDecline
            or SyncEnvelope.KindTxCancel or SyncEnvelope.KindTxDone))
            return null;
        var json = JsonSerializer.Serialize(new ReplyPayload { Tx = txId }, Json);
        return SyncEnvelope.TryBuild(kind, json, out var env) ? env : null;
    }

    /// <summary>Parse a {tx} reply payload; null when malformed.</summary>
    public static string? ParseReplyTx(string? data)
    {
        if (string.IsNullOrWhiteSpace(data))
            return null;
        try
        {
            var p = JsonSerializer.Deserialize<ReplyPayload>(data!, Json);
            return p is not null && IsValidTransferId(p.Tx) ? p.Tx : null;
        }
        catch
        {
            return null;
        }
    }
}
