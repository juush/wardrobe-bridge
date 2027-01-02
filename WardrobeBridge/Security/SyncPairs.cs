namespace WardrobeBridge.Security;

/// <summary>
/// Pure state machine for a Wardrobe sync PAIR: one Wardrobe user's view of their consent
/// relationship with one peer (identified in-band as name@world; the "@ profile" handle travels
/// in the envelope payload, never assumed). Lifecycle:
///
///     (none) --send/approve req--> Requested / Incoming --approve--> Paired
///                                                --deny/cancel--> (none)
///     Paired --revoke (either side)--> (none)
///
/// Per-capability blocks (animations / sounds / everything) exist ONLY on a Paired edge and
/// persist until revoked — mirroring the NotifyAlerts pattern: blocking suppresses APPLICATION
/// on this side, it does not destroy the pair or notify rudely. No clocks: re-request cooldowns
/// live in the caller (game-facing service), not here. Pure: no ImGui, no Dalamud.
/// </summary>
public static class SyncPairs
{
    /// <summary>Pair lifecycle states for one peer as seen by THIS user.</summary>
    public enum PairState
    {
        /// <summary>No relationship (or a previous pair was denied/revoked).</summary>
        None = 0,
        /// <summary>We sent a sync request and are waiting for their answer.</summary>
        Requested = 1,
        /// <summary>They sent us a sync request; we have not answered.</summary>
        Incoming = 2,
        /// <summary>Fully paired: manifests flow per each side's permissions.</summary>
        Paired = 3,
    }

    /// <summary>Capabilities a receiver can individually block from a paired peer. "All" blocks
    /// every capability (the blunt hammer); the flags are for finer grain. ModData (bit 4,
    /// additive so persisted rows keep their meaning) refuses P2P mod transfers from the peer
    /// without tearing the pair down; LiveMirror (bit 8, additive) refuses the automatic
    /// live-mirror of the peer's worn state while manual outfit shares stay allowed;
    /// "Everything" (All) includes both.</summary>
    [Flags]
    public enum Blocked : byte
    {
        None = 0,
        Animations = 1,
        Sounds = 2,
        ModData = 4,
        LiveMirror = 8,
        All = Animations | Sounds | ModData | LiveMirror,
    }

    /// <summary>All state transitions for one peer's CURRENT stored row. Returns the new state
    /// (None when the row should be deleted) and the reply kind to SEND (null = nothing to
    /// send). Invariants enforced here: you cannot approve your own request, deny an already-
    /// approved pair, or pair with yourself (same identity is rejected by the caller before
    /// this runs).</summary>
    /// <param name="state">Current stored state.</param>
    /// <param name="evt">The transition event.</param>
    /// <param name="weActed">True when WE generated the event (clicked approve/deny/request/
    /// revoke); false when it arrived from the peer as an envelope.</param>
    /// <param name="approve">Meaningful only for decision events.</param>
    public static (PairState State, string? ReplyKind) Transition(PairState state, Event evt, bool weActed, bool approve)
    {
        return (evt, weActed) switch
        {
            // A local request: from None it starts Requested; re-request while pending is a no-op
            // (the request is already in flight; no duplicate tell spam).
            (Event.LocalRequest, false) => (state, null),
            (Event.LocalRequest, true) => state switch
            {
                PairState.None => (PairState.Requested, Kind.Request),
                _ => (state, null),
            },
            // Peer's request arrives.
            (Event.PeerRequest, _) => state switch
            {
                PairState.None => (PairState.Incoming, null),
                // They re-request while WE have a pending outgoing request: treat as mutual
                // agreement — pair immediately (both clicked request at nearly the same moment).
                PairState.Requested => (PairState.Paired, Kind.Approve),
                // Already paired / they already pinged us: no state change, no reply.
                _ => (state, null),
            },
            // We approve/deny an INCOMING request. Approving also answers their request tell.
            (Event.LocalDecision, true) when state == PairState.Incoming =>
                approve ? (PairState.Paired, Kind.Approve) : (PairState.None, Kind.Deny),
            // Peer approves/denies OUR outstanding request.
            (Event.PeerDecision, false) when state == PairState.Requested =>
                approve ? (PairState.Paired, null) : (PairState.None, null),
            // Either side revokes a live pair. WE revoke: send the cancel so their side tears
            // down too (nothing pairs silently); THEY revoke: our state just drops.
            (Event.Revoke, true) when state == PairState.Paired => (PairState.None, Kind.Cancel),
            (Event.Revoke, false) when state == PairState.Paired => (PairState.None, null),
            (Event.Revoke, true) => (PairState.None, null),
            // Everything else is a stale/duplicate signal: keep state, reply nothing.
            _ => (state, null),
        };
    }

    /// <summary>Transition events (caller supplies weActed to disambiguate local vs peer).</summary>
    public enum Event
    {
        LocalRequest,
        PeerRequest,
        LocalDecision,
        PeerDecision,
        Revoke,
    }

    /// <summary>Reply kinds the machine produces (subset of <see cref="SyncEnvelope"/> kinds).</summary>
    public static class Kind
    {
        public const string Request = SyncEnvelope.KindSyncRequest;
        public const string Approve = SyncEnvelope.KindSyncApprove;
        public const string Deny = SyncEnvelope.KindSyncDeny;
        public const string Cancel = SyncEnvelope.KindSyncCancel;
    }
}
