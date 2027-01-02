using System.IO.Compression;
using System.Text;

namespace WardrobeBridge.Security;

/// <summary>
/// Wire format for the tablet's in-game messenger. A message is carried over the game's own
/// tell channel as one or more compact ASCII chunks:
///
///     ‹│•WG1│id│seq│total│payload
///
/// The marker (U+2039 U+2502 U+2022 = "‹│•") is three non-ASCII characters no player types by
/// accident, so ordinary tells never decode and a player without the plugin just sees a line
/// starting with odd symbols. `WG1` is the protocol tag/version. `id` is a short random id per
/// message (chunks of the same message share it), `seq`/`total` are 1-based chunk counters, and
/// `payload` is URL-safe base64 of either raw UTF-8 or (when shorter) deflate-compressed UTF-8.
/// The first payload character is the encoding tag: 'r' = raw, 'z' = deflate.
///
/// This class is pure (no Dalamud/game references) so the xUnit suite can drive it directly.
/// </summary>
public static class MessageCodec
{
    public const string Marker = "\u2039\u2502\u2022WG1";
    private const char Separator = '\u2502';

    /// <summary>Distinct payload prefix characters, so the decoder knows if deflate was used.
    /// Both are base64url characters so the payload charset test accepts them.</summary>
    private const char TagRaw = 'A';
    private const char TagDeflate = 'Q';

    /// <summary>Longest single wire chunk (characters) handed to the chat box. FFXIV accepts
    /// ~180 characters in a tell; a chunk longer than this would be clipped by the game and
    /// corrupt reassembly, so the encoder never emits one.</summary>
    public const int MaxChunkChars = 180;

    /// <summary>Hard cap: a wire line claiming more chunks than this is never decoded. The
    /// encoder only ever emits ONE wire line since multi-message chunking was removed; the
    /// legacy 12-chunk value stays so old chunked packets in flight still reassemble.</summary>
    public const int MaxChunks = 12;

    /// <summary>Longest message text (UTF-16 chars) the composer accepts — a sane cap for chat.
    /// A message is a SINGLE tell: the composer clamps to this, the encoder truncates to it, and
    /// whatever of the capped text cannot fit one wire line is dropped (no splitting).</summary>
    public const int MaxMessageChars = 500;

    /// <summary>Largest plaintext (UTF-8 bytes) a messsenger packet may decompress to.</summary>
    public const int MaxMessageBytes = 1400;

    private static readonly UTF8Encoding Utf8 = new(false);

    /// <summary>One chunk of an encoded message: the wire text (for /tell) and its sequence info.</summary>
    public sealed record Chunk(string Wire, string Id, int Seq, int Total);

    /// <summary>A reassembled inbound message.</summary>
    public sealed record Decoded(string Id, string Text, int Chunks);

    /// <summary>True when the text looks like a messenger packet (starts with the marker).</summary>
    public static bool LooksEncoded(string? text)
        => !string.IsNullOrEmpty(text) && text.StartsWith(Marker, StringComparison.Ordinal);

    /// <summary>
    /// Encodes a message as ONE wire line. A single message is a single tell: the text is capped
    /// at <see cref="MaxMessageChars"/> and the payload is never split across several chunks, so
    /// the encoded text must fit one wire line. Returns exactly one chunk, or an empty list when
    /// the message is empty, whitespace, or — after capping — cannot be carried in one line.
    /// </summary>
    public static IReadOnlyList<Chunk> Encode(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return Array.Empty<Chunk>();
        var trimmed = text.Length > MaxMessageChars ? text[..MaxMessageChars] : text;
        if (trimmed.Trim().Length == 0)
            return Array.Empty<Chunk>();

        var bytes = Utf8.GetBytes(trimmed);
        var payload = EncodePayload(bytes);
        // What's left for payload after the header fields. The header is 4 separators + an 8-char
        // id + one digit seq + one digit total = 14 chars; the marker is 8 chars.
        var perChunk = MaxChunkChars - Marker.Length - 16;
        // No multi-message support: a payload that needs more than one line is refused, never
        // split. Incompressible text can hit this inside the 500-char cap — see MaxMessageChars.
        if (payload.Length > perChunk)
            return Array.Empty<Chunk>();

        var id = NewId();
        var wire = Marker + Separator + id + Separator + 1 + Separator + 1 + Separator + payload;
        return new[] { new Chunk(wire, id, 1, 1) };
    }

    /// <summary>
    /// Decodes one wire chunk. Returns false for anything that is not a valid messenger packet
    /// (ordinary tells, other protocol versions, malformed fields) so the caller can leave it
    /// alone. A chunk is returned with its id/seq/total so the caller can reassemble.
    /// </summary>
    public static bool TryDecodeChunk(string? wire, out Chunk chunk)
    {
        chunk = null!;
        if (!LooksEncoded(wire))
            return false;
        var rest = wire!.Substring(Marker.Length);
        // Field layout after the marker: │id│seq│total│payload — split from the left so a payload
        // that happens to contain the separator is still part of the payload.
        if (rest.Length < 1 || rest[0] != Separator)
            return false;
        var parts = rest.Substring(1).Split(new[] { Separator }, 4, StringSplitOptions.None);
        if (parts.Length != 4)
            return false;
        var id = parts[0];
        var payload = parts[3];
        if (id.Length is 0 or > 16)
            return false;
        if (id.Any(c => !char.IsAsciiLetterOrDigit(c)))
            return false;
        if (!int.TryParse(parts[1], out var seq) || !int.TryParse(parts[2], out var total))
            return false;
        if (total < 1 || total > MaxChunks || seq < 1 || seq > total)
            return false;
        if (payload.Length == 0 || payload.Length > MaxChunkChars)
            return false;
        if (payload.Any(c => !IsBase64UrlChar(c)))
            return false;
        chunk = new Chunk(wire!, id, seq, total);
        return true;
    }

    /// <summary>
    /// Decodes a single complete wire line to plaintext (only valid when it carries the whole
    /// message, i.e. total = 1 and seq = 1). Returns null when not a full message.
    /// </summary>
    public static Decoded? TryDecodeWhole(string? wire)
    {
        if (!TryDecodeChunk(wire, out var chunk) || chunk.Total != 1 || chunk.Seq != 1)
            return null;
        var part = WirePayload(wire!);
        if (part is null)
            return null;
        var text = DecodePayload(part);
        return text is null ? null : new Decoded(chunk.Id, text, 1);
    }

    /// <summary>
    /// Reassembles a set of chunks for one message id. Chunks may arrive in any order and
    /// duplicates are ignored. Returns the plaintext once every chunk 1..total is present and
    /// decodes, otherwise null (a missing chunk keeps it pending).
    /// </summary>
    public static string? Reassemble(IReadOnlyDictionary<int, string> payloadBySeq, int total)
    {
        if (total < 1 || total > MaxChunks || payloadBySeq.Count != total)
            return null;
        var sb = new StringBuilder();
        for (var seq = 1; seq <= total; seq++)
        {
            if (!payloadBySeq.TryGetValue(seq, out var part) || part.Length == 0)
                return null;
            sb.Append(part);
        }
        return DecodePayload(sb.ToString());
    }

    /// <summary>Extracts the payload field from a wire chunk (validates the prefix first).</summary>
    public static string? WirePayload(string wire)
    {
        if (!TryDecodeChunk(wire, out _))
            return null;
        var parts = wire.Substring(Marker.Length + 1).Split(new[] { Separator }, 4, StringSplitOptions.None);
        return parts.Length == 4 ? parts[3] : null;
    }

    private static bool IsBase64UrlChar(char c)
        => (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-' || c == '_';

    private static string NewId()
    {
        // 8 lower-case alphanumeric chars from a GUID: short, unambiguous, always valid for the
        // chunk id field (which only allows ASCII letters/digits).
        const string alphabet = "abcdefghijklmnopqrstuvwxyz0123456789";
        var bytes = Guid.NewGuid().ToByteArray();
        var chars = new char[8];
        for (var i = 0; i < chars.Length; i++)
            chars[i] = alphabet[bytes[i] % alphabet.Length];
        return new string(chars);
    }

    /// <summary>UTF-8 (or deflate-compressed UTF-8, when shorter) -> tagged base64url.</summary>
    private static string EncodePayload(byte[] utf8)
    {
        var raw = Base64Url(utf8);
        var compressed = Compress(utf8);
        if (compressed is not null && compressed.Length < utf8.Length)
        {
            var z = Base64Url(compressed);
            if (z.Length <= raw.Length)
                return TagDeflate + z;
        }
        return TagRaw + raw;
    }

    private static string? DecodePayload(string tagged)
    {
        if (tagged.Length < 2)
            return null;
        var tag = tagged[0];
        var body = tagged.Substring(1);
        try
        {
            switch (tag)
            {
                case TagRaw:
                    return Utf8.GetString(Base64UrlFrom(body));
                case TagDeflate:
                {
                    var compressed = Base64UrlFrom(body);
                    var plain = Decompress(compressed);
                    return plain is null ? null : Utf8.GetString(plain);
                }
                default:
                    return null;
            }
        }
        catch
        {
            // Malformed base64 / a corrupt deflate stream: treat as not-a-message, never throw
            // into the chat hook.
            return null;
        }
    }

    private static string Base64Url(byte[] data)
        => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Base64UrlFrom(string s)
    {
        var b64 = s.Replace('-', '+').Replace('_', '/');
        switch (b64.Length % 4)
        {
            case 2: b64 += "=="; break;
            case 3: b64 += "="; break;
            case 1: throw new FormatException("invalid base64url length");
            case 0: break;
        }
        return Convert.FromBase64String(b64);
    }

    private static byte[]? Compress(byte[] data)
    {
        try
        {
            using var ms = new MemoryStream();
            using (var z = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            {
                z.Write(data, 0, data.Length);
                z.Flush(); // Flush is not enough for the deflate footer; using-blocks close it.
            }
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
    }

    private static byte[]? Decompress(byte[] data)
    {
        try
        {
            using var input = new MemoryStream(data);
            using var z = new DeflateStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            z.CopyTo(output);
            if (output.Length > MaxMessageBytes * 4)
                return null; // decompression bomb guard
            return output.ToArray();
        }
        catch
        {
            return null;
        }
    }
}
