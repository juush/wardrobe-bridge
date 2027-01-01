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
/// - <see cref="SyncPairs.PairState.Requested"/> (we asked): no pill — the conversation's
///   waiting state is shown as a system line ("waiting for their answer") instead, so the strip
///   stays uncluttered.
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
    /// conversation list (no peer open) there is no sync affordance.</summary>
    public static bool ShowPrompt(SyncPairs.PairState state) => state != SyncPairs.PairState.Requested;

    /// <summary>The pill labels for the state. Empty when <see cref="ShowPrompt"/> is false.
    /// Paired uses the idiom of the other toggles ("Sync", like "Pop out") — the accent /
    /// toggle-active look comes from the renderer via <see cref="AppHeader.ActionTone"/>.</summary>
    public static string LabelFor(SyncPairs.PairState state) => state switch
    {
        SyncPairs.PairState.None => "Sync",
        SyncPairs.PairState.Incoming => "Approve",
        SyncPairs.PairState.Paired => "Sync",
        _ => "",
    };

    /// <summary>Deny pill label (only meaningful in the Incoming state).</summary>
    public const string DenyLabel = "Deny";

    /// <summary>Tooltip for the state's primary pill. Requested → null (no pill at all).</summary>
    public static string? TooltipFor(SyncPairs.PairState state) => state switch
    {
        SyncPairs.PairState.None => "Ask them to sync outfits (they must approve)",
        SyncPairs.PairState.Incoming => "Pair with them",
        SyncPairs.PairState.Paired => "Sync options: block animations, sounds or everything",
        _ => null,
    };

    /// <summary>Which pills to render, in strip order (primary pill first). Empty when the
    /// state shows no pills; the Incoming state yields exactly two: approve then deny.</summary>
    public static IReadOnlyList<(string Id, string Label)> Pills(SyncPairs.PairState state)
    {
        if (state == SyncPairs.PairState.Incoming)
            return [(IdApprove, "Approve"), (IdDeny, "Deny")];
        if (state == SyncPairs.PairState.None || state == SyncPairs.PairState.Paired)
            return [(IdSync, "Sync")];
        return [];
    }

    /// <summary>What a header-pill click means (the event the caller feeds to
    /// <see cref="SyncInbox.LocalAction"/>; for <see cref="SyncPairs.Event.LocalDecision"/> the
    /// approve bit is simply whether the clicked pill was Approve, which the caller knows).
    /// Null when the click needs no transition: the PAIRED state's "Sync" pill opens the
    /// <see cref="SyncMenu"/> instead (the caller checks <see cref="OpensMenu"/> before calling
    /// this), and unknown pills are ignored.</summary>
    public static SyncPairs.Event? ClickEvent(SyncPairs.PairState state, string pillId)
    {
        return (state, pillId) switch
        {
            (SyncPairs.PairState.None, IdSync) => SyncPairs.Event.LocalRequest,
            (SyncPairs.PairState.Incoming, IdApprove) => SyncPairs.Event.LocalDecision,
            (SyncPairs.PairState.Incoming, IdDeny) => SyncPairs.Event.LocalDecision,
            _ => null,
        };
    }

    /// <summary>True when the state's primary pill opens the block menu rather than sending a
    /// signal. Only the PAIRED state's pill does (the caller shows <see cref="SyncMenu"/>
    /// rows under it).</summary>
    public static bool OpensMenu(SyncPairs.PairState state) => state == SyncPairs.PairState.Paired;
}
