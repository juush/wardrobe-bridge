using System.Text;

namespace WardrobeBridge.Security;

/// <summary>
/// Game-agnostic sync handshake service: holds each peer's sync-pair row in memory (persisted
/// through <see cref="SyncPairStore"/>), drives <see cref="SyncPairs.Transition"/> for both
/// local actions and inbound envelopes, and emits the reply envelope for the caller to send.
/// The messenger layer supplies transport (encoded tells); UI supplies user decisions. Pure —
/// no ImGui, no Dalamud — so the xUnit suite drives it directly.
/// </summary>
public sealed class SyncInbox
{
    private readonly string? _dir;
    private readonly Dictionary<string, SyncPairStore.Peer> _peers = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    /// <summary>Upper bound on a peer key accepted from an INBOUND envelope (mirror of the
    /// store's persistence bound; one narrower bound everywhere keeps flooding bounded).</summary>
    public const int MaxPeerKeyLength = SyncPairStore.MaxPeerKeyLength;

    /// <summary>How long an unanswered outgoing request stays pending. After this the request
    /// expires: our row drops and the caller sends the cancel tell so the peer's Incoming
    /// prompt clears too (nobody sits on a stale Approve/Deny forever).</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Time source (tests inject a fake clock; production uses UTC now).</summary>
    public Func<DateTime> Clock { get; set; } = static () => DateTime.UtcNow;

    /// <summary>When each pending Requested row entered that state (per canonical key). In
    /// memory only: a reloaded Requested row simply gets a fresh window, which is the
    /// friendlier reading of a session restart anyway.</summary>
    private readonly Dictionary<string, DateTime> _requestedAt = new(StringComparer.Ordinal);

    /// <summary>Canonical → ORIGINAL-cased peer key, remembered from the first transition that
    /// touched the peer. Expiry must report the ORIGINAL casing to the caller: the messenger's
    /// conversation keys are case-sensitive ordinal, and a lowercased key would fork a SECOND
    /// conversation (system notes landing on a duplicate row).</summary>
    private readonly Dictionary<string, string> _displayKeys = new(StringComparer.Ordinal);

    /// <summary>Raised whenever persisted state changed (the UI listens to refresh its
    /// request/approve affordances). Fires after the store save returns.</summary>
    public event Action? Changed;

    /// <summary>Create the inbox rooted at the plugin config dir; loads existing pairs.</summary>
    public SyncInbox(string? dir)
    {
        _dir = dir;
        foreach (var p in SyncPairStore.Load(dir))
            _peers[p.Key] = p;
    }

    /// <summary>Snapshot of all pair rows (newest last, store order).</summary>
    public IReadOnlyList<SyncPairStore.Peer> Peers
    {
        get
        {
            lock (_gate)
                return _peers.Values.ToList();
        }
    }

    /// <summary>Current state for a peer key (ordinal lookup matching the messenger's keying;
    /// missing → <see cref="SyncPairs.PairState.None"/>).</summary>
    public SyncPairs.PairState StateOf(string peer)
    {
        lock (_gate)
            return _peers.TryGetValue(NormKey(peer), out var p) ? (SyncPairs.PairState)p.State : SyncPairs.PairState.None;
    }

    /// <summary>Seconds until a pending Requested row expires (null when the peer is not
    /// waiting on our request). Drives the header's "Requested Ns" countdown.</summary>
    public int? SecondsLeft(string peer)
    {
        lock (_gate)
        {
            var key = NormKey(peer);
            if (!_peers.TryGetValue(key, out var p) || (SyncPairs.PairState)p.State != SyncPairs.PairState.Requested
                || !_requestedAt.TryGetValue(key, out var at))
                return null;
            return Math.Max(0, (int)Math.Ceiling((at + RequestTimeout - Clock()).TotalSeconds));
        }
    }

    /// <summary>Expires every overdue pending request: drops the row, persists, fires
    /// <see cref="Changed"/>, and returns (peer, cancel-envelope) pairs for the caller to
    /// transmit — the peer must learn the request died so ITS Incoming prompt clears.</summary>
    public IReadOnlyList<(string Peer, string Envelope)> ExpireOverdue()
    {
        var expired = new List<(string Peer, string Envelope)>();
        lock (_gate)
        {
            var now = Clock();
            var overdue = new List<string>();
            foreach (var p in _peers.Values)
            {
                if ((SyncPairs.PairState)p.State == SyncPairs.PairState.Requested
                    && _requestedAt.TryGetValue(p.Key, out var at)
                    && now - at >= RequestTimeout)
                    overdue.Add(p.Key);
            }
            foreach (var peer in overdue)
            {
                _peers.Remove(peer);
                _requestedAt.Remove(peer);
                if (SyncEnvelope.TryBuild(SyncEnvelope.KindSyncCancel, null, out var env))
                    expired.Add((_displayKeys.TryGetValue(peer, out var display) ? display : peer, env));
                _displayKeys.Remove(peer);
            }
            if (overdue.Count > 0)
            {
                SaveLocked();
                Changed?.Invoke();
            }
        }
        return expired;
    }

    /// <summary>Capability blocks for a peer (missing → None). Blocks live ONLY on a Paired
    /// edge per the state machine; this simply reads what is stored.</summary>
    public SyncPairs.Blocked BlocksFor(string peer)
    {
        lock (_gate)
            return _peers.TryGetValue(NormKey(peer), out var p) ? (SyncPairs.Blocked)p.Blocked : SyncPairs.Blocked.None;
    }

    /// <summary>Set (or clear) the per-peer capability blocks on a live pair. No-op for peers
    /// that are not currently Paired — blocking only means something while paired.</summary>
    public void SetBlocks(string peer, SyncPairs.Blocked blocked)
    {
        lock (_gate)
        {
            if (!_peers.TryGetValue(NormKey(peer), out var p) || (SyncPairs.PairState)p.State != SyncPairs.PairState.Paired)
                return;
            p.Blocked = (byte)blocked;
            SaveLocked();
        }
        Changed?.Invoke();
    }

    // ── live mirror session (per pair) ─────────────────────────────────────────────────────

    /// <summary>The pair's live-mirror record (null when the peer has no row).</summary>
    public LiveMirror.Session? MirrorSessionOf(string peer)
    {
        lock (_gate)
        {
            if (!_peers.TryGetValue(NormKey(peer), out var p)) return null;
            return new LiveMirror.Session
            {
                State = (LiveMirror.MirrorState)p.MirrorState,
                Key = p.MirrorKey,
                Channel = p.MirrorChannel,
                LocalEnabled = p.MirrorLocal,
                PeerEnabled = p.MirrorPeer,
                Gen = LiveMirror.Session.TryParseGen(p.MirrorGen, out var g) ? g : 0,
            };
        }
    }

    /// <summary>True when the pair's mirror is live: paired, not blocked, both sides enabled,
    /// and a key is present (the exact <see cref="LiveMirror.CanRun"/> gate).</summary>
    public bool MirrorActive(string peer)
    {
        lock (_gate)
        {
            if (!_peers.TryGetValue(NormKey(peer), out var p)) return false;
            return LiveMirror.CanRun(
                (SyncPairs.PairState)p.State == SyncPairs.PairState.Paired,
                (SyncPairs.Blocked)p.Blocked,
                p.MirrorLocal, p.MirrorPeer, p.MirrorKey);
        }
    }

    /// <summary>Record the local user's mirror intent (the menu toggle). Returns the envelope to
    /// SEND (a fresh sync.live.on invite when turning on; sync.live.off when turning off), or
    /// null when the toggle cannot apply (not paired, blocked). Turning ON moves the state to
    /// Invited (or InvitedByPeer when the peer had already invited us); turning OFF returns to
    /// Off and clears the session.</summary>
    public string? SetMirrorEnabled(string peer, bool enabled)
    {
        lock (_gate)
        {
            var key = NormKey(peer);
            if (!_peers.TryGetValue(key, out var p) || (SyncPairs.PairState)p.State != SyncPairs.PairState.Paired)
                return null;
            var blocks = (SyncPairs.Blocked)p.Blocked;
            if (!enabled)
            {
                var had = (LiveMirror.MirrorState)p.MirrorState != LiveMirror.MirrorState.Off;
                var offKey = p.MirrorKey;
                ClearMirror(p);
                SaveLocked();
                Changed?.Invoke();
                return had ? LiveMirror.BuildOff(offKey, "off") : null;
            }
            if (!LiveMirror.MayAcceptInvite(true, blocks))
                return null; // Blocked.LiveMirror: the local toggle cannot enable the mirror
            var state = (LiveMirror.MirrorState)p.MirrorState;
            if (state == LiveMirror.MirrorState.Active)
                return null; // already live
            if (state == LiveMirror.MirrorState.InvitedByPeer)
            {
                // We accept their invite: echo their key + channel as our sync.live.on (the ack).
                p.MirrorLocal = true;
                p.MirrorPeer = true;
                p.MirrorState = (int)LiveMirror.MirrorState.Active;
                SaveLocked();
                Changed?.Invoke();
                return p.MirrorKey is not null && p.MirrorChannel is not null
                    ? LiveMirror.BuildOn(p.MirrorKey, p.MirrorChannel, ack: true, gen: p.MirrorGen)
                    : null;
            }
            // Fresh invite: our key + the deterministic per-pair channel.
            var newKey = TransferCrypto.GenerateKeyHex();
            var channel = LiveMirror.ChannelFor(key);
            p.MirrorKey = newKey;
            p.MirrorChannel = channel;
            p.MirrorLocal = true;
            p.MirrorPeer = false;
            p.MirrorState = (int)LiveMirror.MirrorState.Invited;
            SaveLocked();
            Changed?.Invoke();
            return LiveMirror.BuildOn(newKey, channel, ack: false);
        }
    }

    /// <summary>An inbound sync.live.on arrived. If we already invited them, this is their
    /// answer (their key is adopted — the inviter's key wins unless the peer answered first):
    /// the session goes Active. If they invited us and we have not enabled the mirror, the
    /// record moves to InvitedByPeer (the UI shows the pending toggle). Returns the envelope
    /// to SEND back (our ack) or null.</summary>
    public string? OnMirrorInvite(string peer, LiveMirror.EnablePayload invite)
    {
        lock (_gate)
        {
            var key = NormKey(peer);
            if (!_peers.TryGetValue(key, out var p) || (SyncPairs.PairState)p.State != SyncPairs.PairState.Paired)
                return null;
            if (!LiveMirror.MayAcceptInvite(true, (SyncPairs.Blocked)p.Blocked))
                return null;
            var state = (LiveMirror.MirrorState)p.MirrorState;
            switch (state)
            {
                case LiveMirror.MirrorState.Invited:
                    // Their answer to OUR invite: adopt their key/channel only when we have none
                    // (the inviter drove the key; an ack echoes ours). Both sides enable.
                    p.MirrorKey ??= invite.Key;
                    p.MirrorChannel ??= invite.Channel;
                    p.MirrorPeer = true;
                    p.MirrorState = (int)LiveMirror.MirrorState.Active;
                    SaveLocked();
                    Changed?.Invoke();
                    return null; // our invite already went out; no extra envelope
                case LiveMirror.MirrorState.Active:
                    return null; // duplicate/retransmit
                default:
                    // They are inviting US: remember their key/channel, stay InvitedByPeer until
                    // our user enables the mirror (consent is opt-in per side).
                    if (!p.MirrorLocal)
                    {
                        p.MirrorKey = invite.Key;
                        p.MirrorChannel = invite.Channel;
                        p.MirrorPeer = true;
                        p.MirrorState = (int)LiveMirror.MirrorState.InvitedByPeer;
                        SaveLocked();
                        Changed?.Invoke();
                    }
                    return null;
            }
        }
    }

    /// <summary>An inbound sync.live.off arrived: the peer disabled the mirror. When it names
    /// our key (or none), tear the session down to Off; when we were Invited (waiting for their
    /// answer), a sync.live.off is their DECLINE and also lands Off. Nothing is sent back.</summary>
    public void OnMirrorOff(string peer, LiveMirror.OffPayload? off)
    {
        lock (_gate)
        {
            var key = NormKey(peer);
            if (!_peers.TryGetValue(key, out var p)) return;
            var state = (LiveMirror.MirrorState)p.MirrorState;
            if (state == LiveMirror.MirrorState.Off) return;
            if (off?.Key is not null && p.MirrorKey is not null && !string.Equals(off.Key, p.MirrorKey, StringComparison.Ordinal))
                return; // stale key from a previous session: ignore
            ClearMirror(p);
            SaveLocked();
            Changed?.Invoke();
        }
    }

    /// <summary>Record the storage-cap pause (receiver) or clear it. A paused mirror stays
    /// local+peer enabled; only the state flips so the UI/system line can say why.</summary>
    public void SetMirrorPaused(string peer, bool paused)
    {
        lock (_gate)
        {
            if (!_peers.TryGetValue(NormKey(peer), out var p)) return;
            if ((LiveMirror.MirrorState)p.MirrorState == LiveMirror.MirrorState.Off) return;
            p.MirrorState = (int)(paused ? LiveMirror.MirrorState.PausedCap : LiveMirror.MirrorState.Active);
            SaveLocked();
        }
        Changed?.Invoke();
    }

    /// <summary>Bump + persist the per-pair generation counter (the sender stamps each
    /// generation; the receiver records what it applied). Returns the new gen hex.</summary>
    public string NextMirrorGen(string peer)
    {
        lock (_gate)
        {
            var key = NormKey(peer);
            if (!_peers.TryGetValue(key, out var p)) return "0";
            var gen = (LiveMirror.Session.TryParseGen(p.MirrorGen, out var g) ? g : 0) + 1;
            p.MirrorGen = gen.ToString("x");
            SaveLocked();
            return p.MirrorGen;
        }
    }

    /// <summary>Record the receiver's applied generation (so a restart resumes the ordering).</summary>
    public void NoteMirrorGen(string peer, ulong gen)
    {
        lock (_gate)
        {
            var key = NormKey(peer);
            if (!_peers.TryGetValue(key, out var p)) return;
            var cur = LiveMirror.Session.TryParseGen(p.MirrorGen, out var g) ? g : 0;
            if (gen <= cur) return;
            p.MirrorGen = gen.ToString("x");
            SaveLocked();
        }
    }

    private static void ClearMirror(SyncPairStore.Peer p)
    {
        p.MirrorState = (int)LiveMirror.MirrorState.Off;
        p.MirrorKey = null;
        p.MirrorChannel = null;
        p.MirrorLocal = false;
        p.MirrorPeer = false;
        p.MirrorGen = null;
    }

    /// <summary>The canonical peer key form used by the inbox (trimmed lowercase).</summary>
    public static string NormalizePeerKey(string peer) => NormKey(peer);

    /// <summary>A local user action: request sync with a peer, approve/deny their incoming
    /// request, or revoke a live pair. Returns the envelope to SEND (null when the action was
    /// a no-op — duplicate request, deny with nothing pending, …). Caller transmits it; the
    /// remote side runs the mirror transition.</summary>
    public string? LocalAction(string peer, SyncPairs.Event evt, bool approve)
    {
        var replyKind = Apply(peer, evt, weActed: true, approve);
        if (replyKind is null)
            return null;
        return SyncEnvelope.TryBuild(replyKind, null, out var env) ? env : null;
    }

    /// <summary>An envelope ARRIVED from a peer (already parsed by the caller). Applies the
    /// mirror transition and returns the reply envelope to SEND (e.g. our Approve answering
    /// their request), or null when nothing should go back. Silent for stale/duplicate
    /// signals — a hostile peer cannot extract tell traffic by replaying envelopes. The
    /// decision bit derives from the kind itself: Approve approves, Deny denies.</summary>
    public string? OnEnvelope(string peer, string kind)
    {
        if (string.IsNullOrWhiteSpace(peer) || peer.Length > MaxPeerKeyLength)
            return null;
        // Map the wire kind to the machine event. The kind gates which transition applies, so
        // an unexpected kind can't masquerade as another one.
        SyncPairs.Event? evt = kind switch
        {
            SyncEnvelope.KindSyncRequest => SyncPairs.Event.PeerRequest,
            SyncEnvelope.KindSyncApprove => SyncPairs.Event.PeerDecision,
            SyncEnvelope.KindSyncDeny => SyncPairs.Event.PeerDecision,
            SyncEnvelope.KindSyncCancel => SyncPairs.Event.Revoke,
            _ => null,
        };
        if (evt is null)
            return null;
        var replyKind = Apply(peer, evt.Value, weActed: false, approve: kind == SyncEnvelope.KindSyncApprove);
        if (replyKind is null)
            return null;
        return SyncEnvelope.TryBuild(replyKind, null, out var env) ? env : null;
    }

    /// <summary>Runs one transition against the stored row, persists the result and returns
    /// the reply kind (null = no reply). Deletes the row when the machine lands on None.</summary>
    private string? Apply(string peer, SyncPairs.Event evt, bool weActed, bool approve)
    {
        if (string.IsNullOrWhiteSpace(peer) || peer.Length > MaxPeerKeyLength || peer.Contains('\n'))
            return null;
        // One canonical key form everywhere: lowercased (the store normalizes to lowercase on
        // persistence, so lookups must match that or reloaded rows would be invisible). The
        // ORIGINAL casing is kept for reporting back (see _displayKeys).
        var display = peer.Trim();
        peer = NormKey(peer);
        lock (_gate)
        {
            var state = SyncPairs.PairState.None;
            if (_peers.TryGetValue(peer, out var row))
                state = (SyncPairs.PairState)row.State;
            var (newState, replyKind) = SyncPairs.Transition(state, evt, weActed, approve);
            if (newState == state && replyKind is null)
                return null; // stale/duplicate: don't touch storage, don't notify
            // First-touch wins: remember the ORIGINAL casing under the same lock as every
            // other read/write of the map (ExpireOverdue runs on the caller's thread). Only a
            // transition that actually lands a row records it, so stale/duplicate no-ops above
            // cannot leak a display key for a peer with no row.
            if (newState != SyncPairs.PairState.None && !_displayKeys.ContainsKey(peer))
                _displayKeys[peer] = display;
            if (newState == SyncPairs.PairState.None)
            {
                _peers.Remove(peer);
                _requestedAt.Remove(peer);
                _displayKeys.Remove(peer);
            }
            else
            {
                // A transition that keeps the pair live (e.g. mutual request -> Paired) must NOT
                // lose the per-peer consent bits (blocks) or the live-mirror session; a fresh
                // pair (or a revoked/re-paired edge) starts with both cleared.
                var keeping = row is not null && newState == SyncPairs.PairState.Paired && (SyncPairs.PairState)row.State == SyncPairs.PairState.Paired;
                _peers[peer] = new SyncPairStore.Peer
                {
                    Key = peer,
                    State = (int)newState,
                    Handle = row?.Handle,
                    Blocked = newState == SyncPairs.PairState.Paired ? row?.Blocked ?? 0 : (byte)0,
                    MirrorState = keeping ? row!.MirrorState : 0,
                    MirrorKey = keeping ? row!.MirrorKey : null,
                    MirrorChannel = keeping ? row!.MirrorChannel : null,
                    MirrorLocal = keeping && row!.MirrorLocal,
                    MirrorPeer = keeping && row!.MirrorPeer,
                    MirrorGen = keeping ? row!.MirrorGen : null,
                };
                if (newState == SyncPairs.PairState.Requested)
                    _requestedAt[peer] = Clock();
            }
            SaveLocked();
            Changed?.Invoke();
            return replyKind;
        }
    }

    /// <summary>The canonical peer key form: trimmed + lowercase (matches the store's
    /// normalization, so in-memory rows and reloaded rows always agree).</summary>
    private static string NormKey(string peer) => peer.Trim().ToLowerInvariant();

    /// <summary>Persist the current rows (temp-then-move via the store). Called under _gate.
    /// A failed save is swallowed: the in-memory state remains correct and the next change
    /// retries the write — losing one persistence cycle never loses a consent DECISION.</summary>
    private void SaveLocked()
    {
        try
        {
            SyncPairStore.Save(_dir, _peers.Values);
        }
        catch (Exception)
        {
            // Swallowed deliberately: see doc comment.
        }
    }
}
