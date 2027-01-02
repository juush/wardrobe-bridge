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
        /// <summary>Display name of the single mod offered (≤ 80 chars; empty for an older
        /// build's summary-only offer). Additive/optional on the wire so old payloads parse.</summary>
        public string Mod { get; set; } = "";
        /// <summary>Author of the offered mod (≤ 80 chars; empty when unknown / older build).</summary>
        public string Author { get; set; } = "";
    }

    /// <summary>Longest mod name / author the offer carries (mirrors TransferManifest).</summary>
    public const int MaxOfferModChars = 80;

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

    /// <summary>Build the sync.tx.offer envelope for a validated manifest summary
    /// (summary-only; the mod name/author block stays empty — the pre-mod-send shape).</summary>
    public static string? BuildOffer(string txId, string keyHex, string channel, int mods, int files, long bytes)
        => BuildOffer(txId, keyHex, channel, mods, files, bytes, null, null);

    /// <summary>Build the sync.tx.offer envelope for a single-mod send: the summary PLUS the
    /// offered mod's display name and author (both ≤ 80 chars, trimmed; oversize values are
    /// refused rather than silently truncated — the caller clamps before building). Null when
    /// the inputs are invalid or the built envelope would exceed 1200 bytes.</summary>
    public static string? BuildOffer(string txId, string keyHex, string channel, int mods, int files, long bytes,
        string? modName, string? author)
    {
        if (!IsValidTransferId(txId) || !TransferCrypto.IsValidKeyHex(keyHex) || !IsValidChannel(channel, txId))
            return null;
        var name = (modName ?? "").Trim();
        var by = (author ?? "").Trim();
        if (name.Length > MaxOfferModChars || by.Length > MaxOfferModChars)
            return null;
        var payload = new OfferPayload
        {
            Tx = txId, Key = keyHex, Channel = channel,
            Mods = Math.Max(0, mods), Files = Math.Max(0, files), Bytes = Math.Max(0, bytes),
            Mod = name, Author = by,
        };
        var json = JsonSerializer.Serialize(payload, Json);
        return SyncEnvelope.TryBuild(SyncEnvelope.KindTxOffer, json, out var env) ? env : null;
    }

    /// <summary>Build a COMPACT sync.tx.offer: the envelope's data payload is an array
    /// [blob, mods, files, bytes, mod, author] where blob is the URL-safe base64 (no padding)
    /// of the 24 bytes tx-id(8) + key(16). Measured worst-case after the codec's
    /// deflate+base64url one-line budget: 145/156 payload chars (1000 random-id runs; manifest
    /// caps and 80-char name/author included). The legacy object shape above stays as the
    /// fallback for very long strings that could not fit (BuildCompact returns null then, and
    /// the caller surfaces the honest too-large line). Receivers parse BOTH shapes.
    /// Null when inputs are invalid.</summary>
    public static string? BuildOfferCompact(string txId, string keyHex, int mods, int files, long bytes,
        string? modName, string? author)
    {
        if (!IsValidTransferId(txId) || !TransferCrypto.IsValidKeyHex(keyHex))
            return null;
        if (!TryPackIdAndKey(txId, keyHex, out var blob))
            return null;
        var name = (modName ?? "").Trim();
        var by = (author ?? "").Trim();
        if (name.Length > MaxOfferModChars || by.Length > MaxOfferModChars)
            return null;
        var data = JsonSerializer.Serialize(new object?[]
        {
            blob, Math.Max(0, mods), Math.Max(0, files), Math.Max(0, bytes), name, by,
        });
        return SyncEnvelope.TryBuild(SyncEnvelope.KindTxOffer, data, out var env) ? env : null;
    }

    /// <summary>Transfer ids are 16 lowercase hex = 8 bytes.</summary>
    internal const int IdBytes = 8;

    /// <summary>Pack the transfer id (8 bytes) and key (16 bytes) into ONE 24-byte URL-safe
    /// base64 string (no padding — 24 divides by 3). False when either input is invalid.</summary>
    internal static bool TryPackIdAndKey(string txId, string keyHex, out string blob)
    {
        blob = "";
        try
        {
            var bytes = new byte[IdBytes + TransferCrypto.KeyBytes];
            if (!TryHexToBytes(txId, bytes.AsSpan(0, IdBytes))) return false;
            if (!TryHexToBytes(keyHex, bytes.AsSpan(IdBytes, TransferCrypto.KeyBytes))) return false;
            blob = Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Unpack the compact blob back into (txId hex, keyHex hex). Null when malformed.</summary>
    internal static (string TxId, string KeyHex)? UnpackIdAndKey(string? blob)
    {
        if (string.IsNullOrWhiteSpace(blob)) return null;
        try
        {
            var b64 = blob.Replace('-', '+').Replace('_', '/');
            var pad = b64.Length % 4 == 0 ? "" : new string('=', 4 - b64.Length % 4);
            var bytes = Convert.FromBase64String(b64 + pad);
            if (bytes.Length != IdBytes + TransferCrypto.KeyBytes) return null;
            var txId = Convert.ToHexString(bytes, 0, IdBytes).ToLowerInvariant();
            var keyHex = Convert.ToHexString(bytes, IdBytes, TransferCrypto.KeyBytes).ToLowerInvariant();
            if (!IsValidTransferId(txId) || !TransferCrypto.IsValidKeyHex(keyHex)) return null;
            return (txId, keyHex);
        }
        catch
        {
            return null;
        }
    }

    private static bool TryHexToBytes(ReadOnlySpan<char> hex, Span<byte> destination)
    {
        if (hex.Length != destination.Length * 2) return false;
        // Convert.FromHexString throws rather than returning; validate the charset then convert.
        foreach (var c in hex)
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')))
                return false;
        try
        {
            var converted = Convert.FromHexString(hex);
            converted.CopyTo(destination);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Parse a sync.tx.offer payload; null when malformed, oversize, or invalid
    /// (fail closed). Accepts BOTH shapes: the compact array (BuildOfferCompact) and the
    /// legacy object (BuildOffer, older builds' senders).</summary>
    public static OfferPayload? ParseOffer(string? data)
    {
        if (string.IsNullOrWhiteSpace(data))
            return null;
        if (data![0] == '[')
            return ParseCompactOffer(data);
        try
        {
            var p = JsonSerializer.Deserialize<OfferPayload>(data!, Json);
            if (p is null) return null;
            if (!IsValidTransferId(p.Tx) || !TransferCrypto.IsValidKeyHex(p.Key) || !IsValidChannel(p.Channel, p.Tx))
                return null;
            if (p.Mods < 0 || p.Files < 0 || p.Bytes < 0)
                return null;
            // The mod-name/author block is ADDITIVE (an older offerer leaves it absent → the
            // deserializer defaults to ""). Normalize + bound it (fail closed on oversize).
            p.Mod = (p.Mod ?? "").Trim();
            p.Author = (p.Author ?? "").Trim();
            if (p.Mod.Length > MaxOfferModChars || p.Author.Length > MaxOfferModChars)
                return null;
            return p;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Parse the compact array payload: [blob, mods, files, bytes, mod, author]. The
    /// channel is derived ("txn:&lt;tx&gt;" — the canonical form every builder used anyway).
    /// Null when the array is malformed, the blob does not unpack, or bounds are violated.</summary>
    private static OfferPayload? ParseCompactOffer(string data)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(data);
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array) return null;
            var items = doc.RootElement;
            if (items.GetArrayLength() is < 4 or > 6) return null;
            var blob = items[0].GetString();
            var unpacked = UnpackIdAndKey(blob);
            if (unpacked is not { } ids) return null;
            var mods = items[1].GetInt32();
            var files = items[2].GetInt32();
            if (mods < 0 || files < 0) return null;
            long bytes = 0;
            if (items.GetArrayLength() >= 5)
            {
                if (items[3].ValueKind != System.Text.Json.JsonValueKind.Number) return null;
                bytes = items[3].GetInt64();
                if (bytes < 0) return null;
            }
            var mod = items.GetArrayLength() >= 5 ? items[4].GetString() ?? "" : "";
            var author = items.GetArrayLength() >= 6 ? items[5].GetString() ?? "" : "";
            if (mod.Length > MaxOfferModChars || author.Length > MaxOfferModChars) return null;
            return new OfferPayload
            {
                Tx = ids.TxId, Key = ids.KeyHex, Channel = ChannelPrefix + ids.TxId,
                Mods = mods, Files = files, Bytes = bytes, Mod = mod, Author = author,
            };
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
