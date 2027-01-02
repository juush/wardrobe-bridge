namespace WardrobeBridge.Security;

/// <summary>
/// Pure rules for the Messages header's sync affordance: given a peer's pair state (from
/// <see cref="SyncInbox.StateOf"/>) the provider decides which pill(s) appear in the header
/// strip and what clicking each does. The consent flow is always EXPLICIT — nothing pairs or
/// unpairs implicitly, and the prompts are conversation-local (no toasts, no popups).
///
/// Header semantics by state:
/// - <see cref="SyncPairs.PairState.None"/>: pill "Sync" — clicking SENDS the request (and the
///   pill turns to the Requested state next frame). Disabled while we have an outgoing request
///   already in flight (duplicate tells are refused by the inbox anyway).
/// - <see cref="SyncPairs.PairState.Requested"/> (we asked): pill "Requested Ns" (destructive)
///   with a live countdown — the visible waiting indicator AND the escape hatch: clicking
///   withdraws. The request also expires on its own after
///   <see cref="SyncInbox.RequestTimeout"/> (default 30s), the peer being told via
///   sync.cancel so its Incoming prompt clears. (An earlier design hid the pill here entirely,
///   leaving the user with no affordance while a request sat unanswered — a dead end.)
/// - <see cref="SyncPairs.PairState.Incoming"/>: pills "Approve" (Emphasised) + "Deny"
///   (Destructive) — clicking sends the answer; both vanish when the state resolves.
/// - <see cref="SyncPairs.PairState.Paired">: pill "Sync" (toggle-active look) opening the
///   block/unpair menu (<see cref="SyncMenu.ItemsFor"/>).
///
/// No ImGui, no Dalamud — xUnit drives the decisions directly.
/// </summary>
public static class SyncPrompt
{
    /// <summary>Header pill ids (also click-routing keys).</summary>
    public const string IdSync = "sync";
    public const string IdApprove = "approve";
    public const string IdDeny = "deny";

    /// <summary>True when the header should show a pill (or pills) for this peer. On the
    /// conversation list (no peer open) there is no sync affordance. Every peer state shows
    /// one — including Requested, whose Cancel pill is the visible waiting indicator and the
    /// way to withdraw.</summary>
    /// <summary>Whether the per-peer sync pills render at all (Requests/Approve/Deny/paired
    /// menu). FALSE for now (user directive: the sync experience is incomplete — pills are
    /// disabled until it ships properly). Existing pairs still WORK underneath: envelopes,
    /// mod-send and the live mirror keep flowing; only the affordances are hidden. Flip to
    /// true when the sync UX is ready.</summary>
    public static bool ShowPrompt(SyncPairs.PairState state) => false;

    /// <summary>The pill labels for the state. Requested's label is built per-frame by
    /// <see cref="RequestedLabel"/> (countdown); the rest are static. Paired uses the idiom of
    /// the other toggles ("Sync", like "Pop out") — the accent / toggle-active look comes from
    /// the renderer via <see cref="AppHeader.ActionTone"/>.</summary>
    public static string LabelFor(SyncPairs.PairState state) => state switch
    {
        SyncPairs.PairState.None => "Sync",
        SyncPairs.PairState.Requested => RequestedLabel(null),
        SyncPairs.PairState.Incoming => "Approve",
        SyncPairs.PairState.Paired => "Sync",
        _ => "",
    };

    /// <summary>The Requested pill's live label: "Requested" plus the countdown when known
    /// (e.g. "Requested 12s"), just "Requested" once the expiry is imminent/unknown. The pill
    /// stays CLICKABLE the whole time — it withdraws the request.</summary>
    public static string RequestedLabel(int? secondsLeft)
        => secondsLeft is { } s && s > 0 ? $"Requested {s}s" : "Requested";

    /// <summary>Deny pill label (only meaningful in the Incoming state).</summary>
    public const string DenyLabel = "Deny";

    /// <summary>Tooltip for the state's primary pill. Requested → withdraw hint (the
    /// countdown speaks for itself).</summary>
    public static string? TooltipFor(SyncPairs.PairState state) => state switch
    {
        SyncPairs.PairState.None => "Ask them to Lucarne (they must approve)",
        SyncPairs.PairState.Requested => "Waiting for their answer — click to withdraw",
        SyncPairs.PairState.Incoming => "Pair with them",
        SyncPairs.PairState.Paired => "Lucarne options: block animations, sounds or everything",
        _ => null,
    };

    /// <summary>Which pills to render, in strip order (primary pill first). Every peer state
    /// yields at least one pill; the Incoming state yields exactly two: approve then deny.</summary>
    public static IReadOnlyList<(string Id, string Label)> Pills(SyncPairs.PairState state)
    {
        if (state == SyncPairs.PairState.Incoming)
            return [(IdApprove, "Approve"), (IdDeny, "Deny")];
        if (state == SyncPairs.PairState.None || state == SyncPairs.PairState.Paired)
            return [(IdSync, "Sync")];
        if (state == SyncPairs.PairState.Requested)
            return [(IdCancel, RequestedLabel(null))];
        return [];
    }

    /// <summary>The Requested pill's id (click = withdraw). The label carries the live
    /// countdown via <see cref="RequestedLabel"/>.</summary>
    public const string IdCancel = "cancel";

    /// <summary>What a header-pill click means (the event the caller feeds to
    /// <see cref="SyncInbox.LocalAction"/>; for <see cref="SyncPairs.Event.LocalDecision"/> the
    /// approve bit is simply whether the clicked pill was Approve, which the caller knows).
    /// Null when the click needs no transition: the PAIRED state's "Sync" pill opens the
    /// <see cref="SyncMenu"/> instead (the caller checks <see cref="OpensMenu"/> before calling
    /// this), and unknown pills are ignored. Cancel maps to Revoke (withdraw = tear down our
    /// pending row and tell them).</summary>
    public static SyncPairs.Event? ClickEvent(SyncPairs.PairState state, string pillId)
    {
        return (state, pillId) switch
        {
            (SyncPairs.PairState.None, IdSync) => SyncPairs.Event.LocalRequest,
            (SyncPairs.PairState.Requested, IdCancel) => SyncPairs.Event.Revoke,
            (SyncPairs.PairState.Incoming, IdApprove) => SyncPairs.Event.LocalDecision,
            (SyncPairs.PairState.Incoming, IdDeny) => SyncPairs.Event.LocalDecision,
            _ => null,
        };
    }

    /// <summary>Transfer pill ids (sync.tx.* control plane, shown IN ADDITION to the sync
    /// pills while a transfer is active): Accept/Decline on an incoming offer, Requested Ns
    /// countdown (click = cancel) on our outgoing offer, Cancel while accepted/transferring.
    /// The % progress is a system line in the transcript, not a pill.</summary>
    public const string IdTxAccept = "tx-accept";
    public const string IdTxDecline = "tx-decline";
    public const string IdTxCancel = "tx-cancel";

    /// <summary>Pills for the peer's transfer state, appended after the sync pills in strip
    /// order. Idle/terminal states yield none.</summary>
    public static IReadOnlyList<(string Id, string Label)> TransferPills(TransferState.State state, int? secondsLeft = null)
    {
        return state switch
        {
            TransferState.State.OfferedIn => [(IdTxAccept, "Accept"), (IdTxDecline, "Decline")],
            TransferState.State.OfferedOut => [(IdTxCancel, secondsLeft is { } s && s > 0 ? $"Lucarne offer {s}s" : "Lucarne offer")],
            TransferState.State.Accepted or TransferState.State.Transferring => [(IdTxCancel, "Cancel transfer")],
            _ => [],
        };
    }

    /// <summary>Tooltip for a transfer pill id (null for unknown ids).</summary>
    public static string? TransferTooltip(string pillId) => pillId switch
    {
        IdTxAccept => "Accept the incoming Lucarne transfer",
        IdTxDecline => "Decline the Lucarne transfer",
        IdTxCancel => "Stop the Lucarne transfer",
        _ => null,
    };

    /// <summary>True when the state's primary pill opens the block menu rather than sending a
    /// signal. Only the PAIRED state's pill does (the caller shows <see cref="SyncMenu"/>
    /// rows under it).</summary>
    public static bool OpensMenu(SyncPairs.PairState state) => state == SyncPairs.PairState.Paired;
}
