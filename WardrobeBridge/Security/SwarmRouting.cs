using System.Text.Json;

namespace WardrobeBridge.Security;

/// <summary>
/// SWARM SEEDING pure routing rules: once a peer has verified and stored a blob it can serve
/// that blob's encrypted chunk frames to other peers of the SAME transfer on the same relay
/// channel (peers-as-seeders), so one broadcaster's upload is not the only source of the file.
///
/// The relay is a Supabase Realtime <b>broadcast</b> channel: there is no addressing, every
/// peer sees every message. Request/reply therefore works by REQUEST ID:
///
///   * a peer missing a chunk broadcasts <c>{type:"swarm-req", tx, req, hash, index}</c>
///     (req = random lowercase hex, ≤ <see cref="MaxReqIdChars"/>;
///      hash = the file's full sha256; index = the chunk's frame index);
///   * ANY peer whose verified local copy of <paramref name="hash"/> exists — and who is in
///     one of the two accepted roles for that transfer (see <see cref="MayServe"/>) —
///     answers <c>{type:"swarm-rep", tx, req, hash, index, total, frame}</c>, where frame is
///     the SAME AES-128-GCM frame (same per-transfer key, same AAD) the broadcaster would send;
///   * the requester takes the FIRST valid reply for a request id and ignores duplicates.
///
/// Every accepted reply is decrypted + hash-verified by the requester before use, no matter
/// which peer sent it: the swarm never weakens <see cref="TransferCrypto"/> or the manifest
/// contract.
///
/// This file holds only the pure rules (id/format validation, reply matching, duplicate
/// suppression, have-set bookkeeping, bounded concurrency planning, the per-peer acceptance
/// gate and chunk-index arithmetic) so xUnit can drive them; the sockets live in the app.
/// </summary>
public static class SwarmRouting
{
    /// <summary>A request id is lowercase hex, 8..32 chars (same shape as transfer ids).</summary>
    public const int MinReqIdChars = 8;
    public const int MaxReqIdChars = 32;

    /// <summary>Distinct chunks one requester may have in flight at once (bounded concurrency).</summary>
    public const int MaxInFlight = 3;

    /// <summary>Replies are accepted for this long after a request was emitted (the relay
    /// round-trip is sub-second; a minute tolerates a slow joiner). After this a pending
    /// request is abandoned and the requester falls back to the sender.</summary>
    public static readonly TimeSpan ReplyWindow = TimeSpan.FromSeconds(60);

    /// <summary>Longest a swarm request id list may grow before old answered ids are dropped
    /// (a transfer of a few hundred files stays well inside).</summary>
    public const int MaxTrackedReqs = 4096;

    public static bool IsValidReqId(string? id)
    {
        if (id is null || id.Length < MinReqIdChars || id.Length > MaxReqIdChars) return false;
        foreach (var c in id)
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
                return false;
        return true;
    }

    /// <summary>
    /// PER-PEER CONSENT GATE. A peer may SERVE (or request) chunks of a transfer only when it
    /// is inside that transfer's accepted roles: the original broadcaster (who proposed the
    /// offer) or a joiner who accepted the offer. A peer that never accepted the offer (e.g.
    /// a channel lurker, a peer who declined/blocked ModData) must not be served from and must
    /// not serve — because it does not hold the per-transfer key and the key's possession is
    /// the state-machine guarantee that only accepting peers participate.
    /// </summary>
    public static bool MayServe(bool holdsTheKey, bool acceptedTheOffer)
        => holdsTheKey && acceptedTheOffer;

    /// <summary>
    /// Have-set bookkeeping across peers: a map of peer → the blob hashes that peer has told
    /// us (or that we have verified) it holds. <see cref="PeersWith"/> answers which peers can
    /// probably serve <paramref name="hash"/>; <see cref="NoteHave"/> records a peer's claim
    /// (monotonic — a peer never loses a blob we know it had). Pure wrapper over a dictionary
    /// so the rules can be tested without a socket.
    /// </summary>
    public sealed class PeerHaves
    {
        private readonly Dictionary<string, HashSet<string>> _byPeer = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Record that <paramref name="peer"/> holds <paramref name="hash"/>.</summary>
        public void NoteHave(string peer, string hash)
        {
            if (string.IsNullOrWhiteSpace(peer) || !FileDigest.IsValidHash(hash)) return;
            if (!_byPeer.TryGetValue(peer, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                _byPeer[peer] = set;
            }
            set.Add(hash);
        }

        /// <summary>Record a whole have-set a peer broadcast.</summary>
        public void NoteHaveSet(string peer, IEnumerable<string> hashes)
        {
            if (string.IsNullOrWhiteSpace(peer) || hashes is null) return;
            foreach (var h in hashes) NoteHave(peer, h);
        }

        /// <summary>Peers known to hold <paramref name="hash"/> (sorted for determinism).</summary>
        public List<string> PeersWith(string hash)
        {
            var peers = new List<string>();
            if (!FileDigest.IsValidHash(hash)) return peers;
            foreach (var kv in _byPeer)
                if (kv.Value.Contains(hash)) peers.Add(kv.Key);
            peers.Sort(StringComparer.OrdinalIgnoreCase);
            return peers;
        }

        /// <summary>Count of peers holding <paramref name="hash"/> (0 = only the broadcaster,
        /// or unknown).</summary>
        public int SeederCount(string hash) => PeersWith(hash).Count;

        /// <summary>Every peer tracked (for diagnostics/tests).</summary>
        public IReadOnlyList<string> Peers => _byPeer.Keys.ToList();

        /// <summary>Forget a peer (unpair/leave).</summary>
        public void Remove(string peer) => _byPeer.Remove(peer ?? "");
    }

    /// <summary>
    /// First-wins reply bookkeeping for one requester: a request is pending while an id is
    /// unresolved; the FIRST reply for it resolves it, any later reply for the same id (a
    /// duplicate from another seeder or a retransmit) is suppressed. Also caps the tracking
    /// map so a malicious channel cannot grow it without bound.
    /// </summary>
    public sealed class ReplyMatcher
    {
        private readonly Dictionary<string, DateTime> _pending = new(StringComparer.Ordinal);
        private readonly HashSet<string> _resolved = new(StringComparer.Ordinal);

        /// <summary>Register a new request id (pending until a reply resolves it). Returns false
        /// when the id is invalid or already tracked.</summary>
        public bool Register(string reqId, DateTime now)
        {
            if (!IsValidReqId(reqId)) return false;
            if (_pending.ContainsKey(reqId) || _resolved.Contains(reqId)) return false;
            if (_pending.Count + _resolved.Count >= MaxTrackedReqs)
            {
                // Drop the oldest resolved entry so the map stays bounded.
                foreach (var old in _resolved.Take(_resolved.Count / 4 + 1).ToList()) _resolved.Remove(old);
            }
            _pending[reqId] = now;
            return true;
        }

        /// <summary>Accept the FIRST reply for a pending request. Returns true when this reply
        /// is the winner (caller should use it), false when it is a duplicate/late/unknown.</summary>
        public bool Accept(string reqId, DateTime now)
        {
            if (!_pending.TryGetValue(reqId, out var at)) return false;
            if (now - at > ReplyWindow)
            {
                _pending.Remove(reqId);
                return false;
            }
            _pending.Remove(reqId);
            _resolved.Add(reqId);
            return true;
        }

        /// <summary>Abandon a pending request (timeout / fallback to the sender).</summary>
        public void Abandon(string reqId)
        {
            if (_pending.Remove(reqId)) _resolved.Add(reqId);
        }

        /// <summary>True while the request is still waiting for its first reply.</summary>
        public bool IsPending(string reqId) => _pending.ContainsKey(reqId);

        /// <summary>Pending requests older than the reply window (the caller abandons these).</summary>
        public List<string> Expired(DateTime now)
            => _pending.Where(kv => now - kv.Value > ReplyWindow).Select(kv => kv.Key).ToList();

        public int PendingCount => _pending.Count;
        public int ResolvedCount => _resolved.Count;
    }

    /// <summary>
    /// Bounded-concurrency plan: given the chunks still needed (index list) and how many are
    /// already in flight, return the next batch to request — at most
    /// <see cref="MaxInFlight"/> minus the in-flight count, in index order. Pure; the caller
    /// keeps a queue and calls this before every dispatch.
    /// </summary>
    public static List<int> NextToRequest(IReadOnlyList<int> needed, int inFlight, int maxInFlight = MaxInFlight)
    {
        var result = new List<int>();
        if (needed is null || needed.Count == 0) return result;
        var cap = Math.Max(0, maxInFlight - Math.Max(0, inFlight));
        if (cap == 0) return result;
        var seen = new HashSet<int>();
        foreach (var idx in needed)
        {
            if (idx < 0 || !seen.Add(idx)) continue;
            result.Add(idx);
            if (result.Count >= cap) break;
        }
        return result;
    }

    /// <summary>Number of chunks a file of <paramref name="sizeBytes"/> becomes at
    /// <paramref name="chunkSize"/> (minimum 1 for an empty file, matching frameFile).</summary>
    public static int ChunkCount(long sizeBytes, int chunkSize)
    {
        if (chunkSize <= 0) chunkSize = 1;
        if (sizeBytes <= 0) return 1;
        return (int)((sizeBytes + chunkSize - 1) / chunkSize);
    }

    /// <summary>Byte length of chunk <paramref name="index"/> of a file of
    /// <paramref name="sizeBytes"/> at <paramref name="chunkSize"/> (0 when index is out of
    /// range).</summary>
    public static int ChunkLength(long sizeBytes, int chunkSize, int index, int total)
    {
        if (index < 0 || index >= total || chunkSize <= 0 || sizeBytes < 0) return 0;
        var start = (long)index * chunkSize;
        if (start >= sizeBytes) return 0;
        return (int)Math.Min(chunkSize, sizeBytes - start);
    }

    /// <summary>A swarm request/reply frame on the wire (camelCase). The plugin's own routing
    /// is pure; the app's lib/sync-transfer.ts uses the same field names.</summary>
    public sealed class SwarmMessage
    {
        public string Type { get; set; } = "";
        public string Tx { get; set; } = "";
        public string Req { get; set; } = "";
        public string Hash { get; set; } = "";
        public int Index { get; set; }
        public int Total { get; set; }
        public string? Frame { get; set; }
    }

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
    };

    /// <summary>Validate a swarm request: type/hash/index/req id all well-formed.</summary>
    public static bool IsValidRequest(SwarmMessage? m)
        => m is not null && m.Type == "swarm-req" && IsValidReqId(m.Req)
           && FileDigest.IsValidHash(m.Hash) && m.Index >= 0 && TransferEnvelopes.IsValidTransferId(m.Tx);

    /// <summary>Validate a swarm reply: type/hash/index/req id well-formed and a frame present.</summary>
    public static bool IsValidReply(SwarmMessage? m)
        => m is not null && m.Type == "swarm-rep" && IsValidReqId(m.Req)
           && FileDigest.IsValidHash(m.Hash) && m.Index >= 0 && m.Total > 0
           && !string.IsNullOrEmpty(m.Frame) && TransferEnvelopes.IsValidTransferId(m.Tx);

    public static string? ToJson(SwarmMessage? m)
        => m is null ? null : JsonSerializer.Serialize(m, Json);

    public static SwarmMessage? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<SwarmMessage>(json!, Json); }
        catch { return null; }
    }
}
