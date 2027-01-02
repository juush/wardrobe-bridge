using System.Text.Json;

namespace WardrobeBridge.Security;

/// <summary>
/// LIVE MIRROR (the flagship Lucarne mode): the currently-worn state (Glamourer design +
/// Customize+ bone shape + SimpleHeels subset) follows the wearer in real time, the way Mare /
/// Lightless do for mods. The manual offer/share flow stays — live mirror is per-pair, opt-in
/// on BOTH sides, and can be refused independently of manual shares (<see cref="SyncPairs.Blocked"/>).
///
/// This file holds ONLY the pure rules (doc hashing, debounce/quiet-period state machine,
/// consent gating, cap-guard decision, generation ordering, apply rate limiting, envelope
/// payloads) so xUnit can drive them; the framework tick, the Glamourer IPC subscription and
/// the app relay live in the game-facing layers.
///
/// Wire model:
///   * enabling a mirror exchanges ONE chat envelope: <c>sync.live.on</c> {key, channel, gen}
///     (key = 32 lowercase hex AES key, channel = <c>live:&lt;pair-key-hash&gt;</c>), answered by
///     the peer's <c>sync.live.on</c> (with the answer key when it accepted) or
///     <c>sync.live.off</c> when it refused. Disabling sends <c>sync.live.off</c> {key?}.
///   * the persistent state rides a per-pair Supabase Realtime channel, encrypted with the
///     per-pair key (AES-128-GCM, mirror role subkey). Payloads are the outfit document +
///     manifest tagged with a generation id; every live message carries the generation so the
///     receiver can drop stale/replayed frames and ack the one it applied (liveness).
/// </summary>
public static class LiveMirror
{
    /// <summary>Quiet period after a worn-state change before a generation is captured: people
    /// swap glams rapidly (Glamourer applies several pieces in a row) and we want ONE capture
    /// of the final result, not one per piece.</summary>
    public static readonly TimeSpan QuietPeriod = TimeSpan.FromSeconds(2.5);

    /// <summary>Minimum spacing between two APPLIED generations on the receiver.</summary>
    public static readonly TimeSpan MinApplyInterval = TimeSpan.FromSeconds(2);

    /// <summary>How long an unanswered mirror invite stays pending (then it is abandoned).</summary>
    public static readonly TimeSpan InviteTimeout = TimeSpan.FromSeconds(60);

    /// <summary>Cap on generations remembered for ordering (a long session of glams).</summary>
    public const int MaxRememberedGens = 512;

    /// <summary>Mirror channel prefix; the app derives the same topic from the pair.</summary>
    public const string ChannelPrefix = "live:";

    /// <summary>Envelope kinds (whitelisted in <see cref="SyncEnvelope"/>).</summary>
    public const string KindOn = "sync.live.on";
    public const string KindOff = "sync.live.off";

    /// <summary>The generation id is a monotonically increasing 64-bit counter rendered as
    /// lowercase hex (1..16 chars). Ordering is numeric, never lexical.</summary>
    public const int MaxGenChars = 16;

    // ── doc hash ────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Stable hash of the WORN STATE: the same normalization the outfit document uses
    /// (<see cref="TransferOutfit.Normalize"/>), serialized deterministically. Two captures of
    /// the same outfit must produce the same hash regardless of JSON member order, so the
    /// hash is computed over a canonical form (sorted object keys, fixed number formatting,
    /// no legs/notes — those are informational only).
    /// </summary>
    public static string HashOf(TransferOutfit.OutfitLite doc)
    {
        var canon = Canonical(doc);
        return FileDigest.Sha256Hex(System.Text.Encoding.UTF8.GetBytes(canon));
    }

    /// <summary>Canonical JSON of the hash-relevant parts of a document: design, customize,
    /// heels, job. Name and id are deliberately excluded — renaming a saved outfit must not
    /// re-trigger a mirror generation (the worn state did not change).</summary>
    public static string Canonical(TransferOutfit.OutfitLite doc)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = false }))
        {
            w.WriteStartObject();
            w.WritePropertyName("design");
            WriteCanonical(w, doc.Design);
            w.WritePropertyName("customize");
            WriteCanonical(w, doc.Customize);
            w.WritePropertyName("heels");
            WriteCanonicalString(w, doc.Heels);
            w.WritePropertyName("job");
            WriteCanonicalString(w, doc.Job);
            w.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(ms.ToArray());
    }

    private static void WriteCanonicalString(Utf8JsonWriter w, string? s)
    {
        if (s is null) w.WriteNullValue();
        else w.WriteStringValue(s);
    }

    /// <summary>Write a JSON value with object keys sorted ordinally and numbers normalized
    /// through their round-trip text, so member order and formatting never change the hash.</summary>
    private static void WriteCanonical(Utf8JsonWriter w, JsonElement? el)
    {
        if (el is null || el.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            w.WriteNullValue();
            return;
        }
        var e = el.Value;
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                w.WriteStartObject();
                var props = new List<JsonProperty>();
                foreach (var p in e.EnumerateObject())
                    props.Add(p);
                props.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
                foreach (var p in props)
                {
                    w.WritePropertyName(p.Name);
                    WriteCanonical(w, p.Value);
                }
                w.WriteEndObject();
                break;
            case JsonValueKind.Array:
                w.WriteStartArray();
                foreach (var item in e.EnumerateArray())
                    WriteCanonical(w, item);
                w.WriteEndArray();
                break;
            case JsonValueKind.String:
                w.WriteStringValue(e.GetString());
                break;
            case JsonValueKind.Number:
                // Round-trip text keeps -0 / 1.0 / 1e2 forms distinct only where they are distinct
                // numbers; JsonElement.GetRawText is what the sender wrote, so normalize via double.
                if (e.TryGetDouble(out var d))
                {
                    if (double.IsNaN(d) || double.IsInfinity(d)) w.WriteNullValue();
                    else w.WriteNumberValue(d);
                }
                else w.WriteRawValue(e.GetRawText());
                break;
            case JsonValueKind.True:
                w.WriteBooleanValue(true);
                break;
            case JsonValueKind.False:
                w.WriteBooleanValue(false);
                break;
            default:
                w.WriteNullValue();
                break;
        }
    }

    // ── debounce / capture state machine ────────────────────────────────────────────────────

    /// <summary>
    /// SENDER-SIDE debounce: the worn-state hash is observed on a framework tick; a change
    /// starts (or restarts) a quiet period; when the period elapses with no further change the
    /// hash is emitted once. Per-pair: each mirrored peer has its own machine, and a hash that
    /// equals the last one SENT to that peer is skipped (a flapping glam back to what they
    /// already have must not cost a generation).
    /// </summary>
    public sealed class CaptureDebounce
    {
        private readonly TimeSpan _quiet;
        private readonly Func<DateTime> _clock;
        private string? _lastObserved;
        private string? _lastSent;
        private DateTime _changedAt;
        private bool _pending;

        public CaptureDebounce(TimeSpan? quiet = null, Func<DateTime>? clock = null)
        {
            _quiet = quiet ?? QuietPeriod;
            _clock = clock ?? (() => DateTime.UtcNow);
        }

        /// <summary>The hash last emitted for this peer (null = none yet).</summary>
        public string? LastSent => _lastSent;

        /// <summary>True when a changed hash is waiting out its quiet period.</summary>
        public bool Pending => _pending;

        /// <summary>Observe the current worn-state hash. Returns the hash to CAPTURE when the
        /// quiet period has elapsed (and it differs from the last one sent), else null.
        /// <paramref name="paused"/> pauses capture without forgetting state.</summary>
        public string? Observe(string? hash, bool paused = false)
        {
            if (paused || string.IsNullOrEmpty(hash))
                return null;
            if (hash != _lastObserved)
            {
                _lastObserved = hash;
                _changedAt = _clock();
                _pending = true;
                return null;
            }
            if (!_pending)
                return null;
            if (_clock() - _changedAt < _quiet)
                return null;
            _pending = false;
            if (hash == _lastSent)
                return null;
            _lastSent = hash;
            return hash;
        }

        /// <summary>Force the current observed hash to be captured on the next tick (mirror
        /// just enabled: the peer should get the worn state even if nothing changed since).</summary>
        public void RequestImmediate(string? hash)
        {
            _lastObserved = null;
            _lastSent = null;
            _pending = false;
            if (!string.IsNullOrEmpty(hash))
            {
                _lastObserved = hash;
                _changedAt = _clock() - _quiet;
                _pending = true;
            }
        }

        /// <summary>A sent generation failed: allow the same hash to be sent again.</summary>
        public void ForgetSent()
        {
            _lastSent = null;
            _pending = _lastObserved is not null;
            _changedAt = _clock() - _quiet;
        }
    }

    // ── consent gating ──────────────────────────────────────────────────────────────────────

    /// <summary>
    /// RECEIVER/SENDER consent gate for one pair. A mirror may run ONLY when: the pair is
    /// Paired, neither side's <see cref="SyncPairs.Blocked.LiveMirror"/> bit is set, mirror was
    /// enabled locally AND the peer acknowledged with an enabled reply carrying a key, and the
    /// pair key is present. Blocked.LiveMirror is separate from Blocked.ModData so a user can
    /// still accept manual outfit shares while refusing automatic mirroring.
    /// </summary>
    public static bool CanRun(bool paired, SyncPairs.Blocked blocks, bool localEnabled, bool peerEnabled,
        string? keyHex)
        => paired
           && (blocks & SyncPairs.Blocked.LiveMirror) == 0
           && localEnabled
           && peerEnabled
           && TransferCrypto.IsValidKeyHex(keyHex);

    /// <summary>Whether a mirror invite from the peer may be accepted at all (a blocked or
    /// unpaired peer's invite is refused silently).</summary>
    public static bool MayAcceptInvite(bool paired, SyncPairs.Blocked blocks) => paired && (blocks & SyncPairs.Blocked.LiveMirror) == 0;

    /// <summary>The per-pair channel name: <c>live:&lt;sha256(lowercased pair key)[..16]&gt;</c>.
    /// Deterministic so both peers derive the same topic without exchanging it; the key
    /// material still comes from the envelope, never from the name.</summary>
    public static string ChannelFor(string pairKey)
    {
        var norm = (pairKey ?? "").Trim().ToLowerInvariant();
        var hex = FileDigest.Sha256Hex(System.Text.Encoding.UTF8.GetBytes(norm));
        return ChannelPrefix + hex[..16];
    }

    // ── generation ordering (receiver) ──────────────────────────────────────────────────────

    /// <summary>
    /// Generation ordering for one pair: a generation is accepted only when it is strictly
    /// NEWER than the last applied one. Stale/duplicate/replayed frames are dropped. A state
    /// reset (mirror re-enabled with a fresh key) clears the watermark.
    /// </summary>
    public sealed class GenerationTracker
    {
        private ulong _lastApplied;
        private readonly HashSet<string> _seenHashes = new(StringComparer.Ordinal);

        /// <summary>Highest applied generation (0 = none yet).</summary>
        public ulong LastApplied => _lastApplied;

        public bool Accept(ulong gen)
        {
            if (gen == 0) return false;
            if (gen <= _lastApplied) return false;
            _lastApplied = gen;
            if (_seenHashes.Count > MaxRememberedGens) _seenHashes.Clear();
            return true;
        }

        /// <summary>Remember the doc hash of an applied generation so an identical doc
        /// (the peer re-sent the same worn state) is not applied twice.</summary>
        public bool NoteDocHash(string hash)
        {
            if (string.IsNullOrEmpty(hash)) return true;
            if (_seenHashes.Contains(hash)) return false;
            _seenHashes.Add(hash);
            return true;
        }

        public void Reset()
        {
            _lastApplied = 0;
            _seenHashes.Clear();
        }
    }

    // ── apply rate limiter (receiver) ───────────────────────────────────────────────────────

    /// <summary>Minimum spacing between applied generations: a burst of quick worn-state
    /// captures must not hammer the 3-leg apply pipeline (Glamourer/C+/Heels IPC).</summary>
    public sealed class ApplyRateLimiter
    {
        private readonly TimeSpan _minInterval;
        private readonly Func<DateTime> _clock;
        private DateTime _lastAppliedAt = DateTime.MinValue;

        public ApplyRateLimiter(TimeSpan? minInterval = null, Func<DateTime>? clock = null)
        {
            _minInterval = minInterval ?? MinApplyInterval;
            _clock = clock ?? (() => DateTime.UtcNow);
        }

        /// <summary>Remaining wait before another apply may run (zero when allowed).</summary>
        public TimeSpan Remaining
        {
            get
            {
                var due = _lastAppliedAt + _minInterval;
                var now = _clock();
                return now < due ? due - now : TimeSpan.Zero;
            }
        }

        public bool Allowed => Remaining == TimeSpan.Zero;

        /// <summary>Try to take the slot for one apply. False when still cooling down.</summary>
        public bool TryTake()
        {
            if (!Allowed) return false;
            _lastAppliedAt = _clock();
            return true;
        }
    }

    // ── storage cap guard ───────────────────────────────────────────────────────────────────

    public enum CapDecision
    {
        /// <summary>The manifest's missing bytes fit under the cap: fetch and apply.</summary>
        Fit,
        /// <summary>Fetching would exceed the cap: PAUSE the mirror with an honest system line.</summary>
        PauseCap,
    }

    /// <summary>Decide whether a generation's mods may be fetched: only missing blobs count
    /// toward the cap (<see cref="SyncStore.FitsCap"/> semantics). An exceeded cap PAUSES the
    /// mirror instead of silently failing.</summary>
    public static CapDecision CapGuard(long currentCacheBytes, long missingBytes, long capBytes, long manifestTotalBytes)
    {
        if (capBytes <= 0) return CapDecision.Fit;
        if (missingBytes < 0) missingBytes = 0;
        if (currentCacheBytes > capBytes) return CapDecision.PauseCap;
        var room = capBytes - currentCacheBytes;
        if (missingBytes > room) return CapDecision.PauseCap;
        // A manifest declaring more than the cap itself is also refused (a bogus huge manifest
        // must not cause a pause-loop: pause is the honest answer for both).
        if (manifestTotalBytes > capBytes) return CapDecision.PauseCap;
        return CapDecision.Fit;
    }

    // ── mirror session state (per pair) ─────────────────────────────────────────────────────

    /// <summary>Where one pair's mirror currently sits (couples consent + lifecycle honestly).</summary>
    public enum MirrorState
    {
        Off = 0,
        /// <summary>We asked (sync.live.on sent) and are waiting for the peer's answer.</summary>
        Invited = 1,
        /// <summary>They asked us; shown as a pending invite.</summary>
        InvitedByPeer = 2,
        /// <summary>Both sides enabled and a key is present: live.</summary>
        Active = 3,
        /// <summary>Live was paused by the storage cap guard (honest system line).</summary>
        PausedCap = 4,
    }

    /// <summary>One pair's mirror record. Persisted in <see cref="SyncPairStore.Peer"/>: the
    /// key is the shared secret both sides derived from the invite envelope (the inviter's
    /// key wins; the invitee echoes it), so a restart resumes the live channel without a new
    /// invite.</summary>
    public sealed class Session
    {
        public MirrorState State { get; set; } = MirrorState.Off;
        public string? Key { get; set; }
        public string? Channel { get; set; }
        /// <summary>True when THIS side wants the mirror on (local toggle).</summary>
        public bool LocalEnabled { get; set; }
        /// <summary>True when the PEER acknowledged with live.on (their toggle).</summary>
        public bool PeerEnabled { get; set; }
        /// <summary>Last generation emitted/received (hex, numeric ordering via ulong).</summary>
        public ulong Gen { get; set; }

        public string GenHex => Gen == 0 ? "0" : Gen.ToString("x");

        public static bool TryParseGen(string? hex, out ulong gen)
        {
            gen = 0;
            if (string.IsNullOrEmpty(hex) || hex!.Length > MaxGenChars) return false;
            foreach (var c in hex)
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
                    return false;
            return ulong.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out gen);
        }

        public string NextGen()
        {
            Gen += 1;
            return GenHex;
        }
    }

    // ── envelope building/parsing ───────────────────────────────────────────────────────────

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
    };

    public sealed class EnablePayload
    {
        public string Key { get; set; } = "";
        public string Channel { get; set; } = "";
        /// <summary>"on" = enabling (and/or acking), "off" = disabling/declining.</summary>
        public string Mode { get; set; } = "on";
        public string? Gen { get; set; }
    }

    public sealed class OffPayload
    {
        public string? Key { get; set; }
        public string? Reason { get; set; }
    }

    /// <summary>Build sync.live.on: our key (32 hex), the channel derived from the pair, and
    /// the mode. Null when the inputs are invalid or the envelope would not fit the budget.</summary>
    public static string? BuildOn(string keyHex, string channel, bool ack, string? gen = null)
    {
        if (!TransferCrypto.IsValidKeyHex(keyHex)) return null;
        if (string.IsNullOrWhiteSpace(channel) || !channel.StartsWith(ChannelPrefix, StringComparison.Ordinal)) return null;
        var p = new EnablePayload { Key = keyHex, Channel = channel, Mode = "on", Gen = ack ? gen : null };
        var json = JsonSerializer.Serialize(p, Json);
        return SyncEnvelope.TryBuild(KindOn, json, out var env) ? env : null;
    }

    /// <summary>Build sync.live.off (disable or decline).</summary>
    public static string? BuildOff(string? keyHex = null, string? reason = null)
    {
        var p = new OffPayload { Key = keyHex, Reason = reason };
        var json = JsonSerializer.Serialize(p, Json);
        return SyncEnvelope.TryBuild(KindOff, json, out var env) ? env : null;
    }

    public static EnablePayload? ParseOn(string? data)
    {
        if (string.IsNullOrWhiteSpace(data)) return null;
        try
        {
            var p = JsonSerializer.Deserialize<EnablePayload>(data!, Json);
            if (p is null || p.Mode != "on") return null;
            if (!TransferCrypto.IsValidKeyHex(p.Key)) return null;
            if (string.IsNullOrWhiteSpace(p.Channel) || !p.Channel!.StartsWith(ChannelPrefix, StringComparison.Ordinal))
                return null;
            if (p.Gen is not null && !Session.TryParseGen(p.Gen, out _)) return null;
            return p;
        }
        catch
        {
            return null;
        }
    }

    public static OffPayload? ParseOff(string? data)
    {
        if (string.IsNullOrWhiteSpace(data)) return null;
        try
        {
            return JsonSerializer.Deserialize<OffPayload>(data!, Json);
        }
        catch
        {
            return null;
        }
    }
}
