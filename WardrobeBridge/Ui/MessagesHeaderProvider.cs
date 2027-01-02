using WardrobeBridge.Security;

namespace WardrobeBridge.Ui;

/// <summary>
/// The Messages app's header-action provider (the pilot of the dynamic status bar): the app's
/// contextual actions appear IN LINE beside the app name in the top bar — back (in-app: close
/// the open conversation / return to the list), "+" (new message / focus the composer) and the
/// pop-out toggle.
///
/// Pure decision logic lives here (no ImGui): given the app's state snapshot the provider
/// returns the same resolved, ordered action list the bar paints; the callbacks are wired in
/// by the tablet so the bar needs no knowledge of the Messages screen. One provider per app,
/// registered with <see cref="AppHeaderRegistry"/>.
/// </summary>
internal sealed class MessagesHeaderProvider : AppHeader.IAppHeaderProvider
{
    public string AppId => MessagingGate.AppId;

    /// <summary>The app's state the bar passes through each frame (built by the tablet):
    /// whether the app is animating (actions hidden), the app's live state (conversation
    /// selected, popped out, messenger available) and the shell's compact-shape hint.</summary>
    public sealed class State
    {
        /// <summary>The peer whose chat is open in the tablet, or null (list-only view).</summary>
        public string? SelectedPeer { get; init; }
        /// <summary>True when the selected conversation is floating in its own window.</summary>
        public bool PoppedOut { get; init; }
        /// <summary>True when the messenger is available (a "+" that can do nothing is disabled).</summary>
        public bool CanMessage { get; init; } = true;
        /// <summary>True while the app's settings dropdown (Security/MessagesSettingsMenu) is
        /// open: the cog pill draws emphasised (the active toggle treatment).</summary>
        public bool SettingsOpen { get; init; }
    }

    /// <summary>The tablet's callbacks for the pilot actions (wired once at construction).</summary>
    public sealed class Callbacks
    {
        /// <summary>IN-APP back: close the open conversation / return to the conversation
        /// list. Never the shell's CloseApp — the app stays open.</summary>
        public Action? Back { get; init; }
        /// <summary>"+" — open the new-message picker, or focus the composer when a chat is open.</summary>
        public Action? NewMessage { get; init; }
        /// <summary>"Send" — open the "send a mod to a friend" picker (or close it again); only
        /// offered while a conversation is open (the picker sends to the open peer).</summary>
        public Action? SendMod { get; init; }
        /// <summary>Pop the selected conversation out into its own floating window.</summary>
        public Action? PopOut { get; init; }
        /// <summary>Pop a floating conversation back in.</summary>
        public Action? PopIn { get; init; }
        /// <summary>The selected peer's sync state this frame (from the messenger's inbox);
        /// null (or a null messenger) disables every sync affordance.</summary>
        public Func<string, SyncPairs.PairState>? SyncState { get; init; }
        /// <summary>A header sync pill fired: pill id + whether a LocalDecision click was the
        /// APPROVE pill. The tablet routes to SyncInbox.LocalAction and sends the reply.</summary>
        public Action<string, bool>? SyncPill { get; init; }
        /// <summary>Seconds left on the selected peer's pending outgoing request (for the
        /// "Requested Ns" countdown); null/absent when not waiting.</summary>
        public Func<string, int?>? SyncSecondsLeft { get; init; }
        /// <summary>The selected peer's P2P mod-transfer state (null = transfer pills unsupported).</summary>
        public Func<string, TransferState.State>? TransferState { get; init; }
        /// <summary>Seconds left on the transfer offer/stall timer (countdown pill).</summary>
        public Func<string, int?>? TransferSecondsLeft { get; init; }
        /// <summary>A transfer pill click (approve bit is true only for Accept).</summary>
        public Action<string, bool>? TransferPill { get; init; }
        /// <summary>The cog pill (Security/MessagesSettingsMenu): toggle the app's settings
        /// dropdown (slides down from the top of the app area).</summary>
        public Action? Settings { get; init; }
    }

    private readonly Callbacks _callbacks;

    public MessagesHeaderProvider(Callbacks callbacks) => _callbacks = callbacks;

    /// <summary>The current state (set by the tablet each frame before the bar draws).</summary>
    public State Current { get; set; } = new();

    /// <summary>
    /// The pilot's actions, in bar order: back (10) · "+" (20) · pop out / pop in (30).
    ///
    /// Layout rules (user directive): the back action rides LEFT of the app-name pill (the
    /// strip reads [&lt;] [messages] [+] [Pop out]); "+" stays to the right. The pop-out/pop-in
    /// action is only PRESENT while a conversation is open — it is returned as no action at all
    /// (not a disabled pill) when no peer is selected, so no slot and no gap remains; when the
    /// conversation floats the same slot reads "Pop in" (accent, active) and pops back in.
    /// There is no close pill in the strip: the app still closes via the strip's outside-click
    /// and the centre pill.
    ///
    /// Semantics (user directive): "&lt;" is IN-APP back — with a conversation open it closes
    /// that conversation (returns to the list); on the list it is unavailable, so it is
    /// DISABLED (muted, layout stable: the slot keeps its place and the click is a no-op)
    /// rather than hidden. The tooltip follows the state.
    ///
    /// Compact shape (user directive): when the shell passes IconsOnly (the phone shape) the
    /// pop-out toggle is a caret glyph with no label — "^" to pop out (up out of the tablet) and
    /// "v" to pop back in; tablet keeps the "Pop out"/"Pop in" words. Tooltips keep the words.
    /// </summary>
    public IReadOnlyList<AppHeader.AppHeaderAction>? GetActionList(AppHeader.IAppHeaderState state)
    {
        var st = state.State as State ?? Current;
        var selected = st.SelectedPeer;
        var popped = st.PoppedOut;
        // Shape comes from the SHELL (IAppHeaderState.IconsOnly), never the app's own state.
        var iconsOnly = state.IconsOnly;

        var actions = new List<AppHeader.AppHeaderAction>
        {
            new()
            {
                Id = AppHeader.BackId,
                Glyph = "<",
                Kind = AppHeader.ActionKind.Primary,
                Order = 10,
                // In-app back: with a conversation open it closes it (back to the list); on
                // the list there is nothing to go back to, so the pill is disabled (muted,
                // stable layout) and its click is a no-op.
                Enabled = selected is not null,
                Tooltip = selected is not null ? "Close conversation" : "Back to conversations",
                Invoked = _callbacks.Back,
            },
            new()
            {
                Id = "new-message",
                Glyph = "+",
                Kind = AppHeader.ActionKind.Primary,
                Order = 20,
                Enabled = st.CanMessage,
                Tooltip = selected is null ? "New message" : "Write a message",
                Invoked = _callbacks.NewMessage,
            },
        };

        // The app-specific SETTINGS cog (Security/MessagesSettingsMenu): one more header action
        // in the same strip — the atlas-safe gear the notifications panel's settings cog uses
        // (U+2699). It toggles the dropdown that slides down from the top of the app area and
        // hosts the Messages-only settings (the new-message popups switch); the master Whisper
        // kill switch stays in the global Settings screen. Emphasised while the dropdown is open.
        if (_callbacks.Settings is not null)
        {
            actions.Add(new AppHeader.AppHeaderAction
            {
                Id = MessagesSettingsMenu.ActionId,
                Glyph = MessagesSettingsMenu.Glyph,
                Kind = AppHeader.ActionKind.Options,
                Order = MessagesSettingsMenu.Order,
                Tone = st.SettingsOpen ? AppHeader.ActionTone.Emphasised : AppHeader.ActionTone.Normal,
                Tooltip = MessagesSettingsMenu.Tooltip,
                Invoked = _callbacks.Settings,
            });
        }

        // Pop out / pop in only while a conversation is actually open. Phone shape spells the
        // action out in words ("Pop out" / "Pop in"): the old caret glyphs read as noise and
        // the word pill is what the user asked for (glyph pills are minimum-width anyway).
        if (selected is not null)
        {
            actions.Add(popped
                ? new AppHeader.AppHeaderAction
                {
                    Id = "pop-in",
                    Label = "Pop in",
                    Kind = AppHeader.ActionKind.Toggle,
                    Order = 30,
                    Tone = AppHeader.ActionTone.Emphasised,
                    Tooltip = "Bring the chat back into the tablet",
                    Invoked = _callbacks.PopIn,
                }
                : new AppHeader.AppHeaderAction
                {
                    Id = "pop-out",
                    Label = "Pop out",
                    Kind = AppHeader.ActionKind.Toggle,
                    Order = 30,
                    Tooltip = "Open the chat in its own window",
                    Invoked = _callbacks.PopOut,
                });
        }

        // "Send mod" pill: only while a conversation is open — the picker offers a mod to the
        // open peer (the drawer's block is the other entry point). Word label on both shapes:
        // "Send" fits the phone strip and the atlas has no safe glyph for it.
        if (selected is not null && _callbacks.SendMod is not null)
        {
            actions.Add(new AppHeader.AppHeaderAction
            {
                Id = "send-mod",
                Label = "Send mod",
                Kind = AppHeader.ActionKind.Toggle,
                Order = 60,
                // Left-anchored group, LAST pill (user directive order: clock → sync → send mod):
                // Sync/transfer pills come first (40+/50+), Send mod sits nearest the centre pill.
                Anchor = AppHeader.Anchor.Left,
                Tooltip = "Send a mod to this friend",
                Invoked = _callbacks.SendMod,
            });
        }

        // Sync pills (only while a conversation is open, only when the inbox is wired): the
        // pair state decides what appears — "Sync" to request, Approve/Deny pair for an
        // incoming request, "Sync" (toggle look) for a live pair whose pill opens the block
        // menu. Requested shows nothing (the conversation's system line carries the wait).
        if (selected is not null && _callbacks.SyncState is not null)
        {
            var syncState = _callbacks.SyncState(selected);
            if (SyncPrompt.ShowPrompt(syncState))
            {
                var pills = SyncPrompt.Pills(syncState);
                for (var i = 0; i < pills.Count; i++)
                {
                    var (id, label) = pills[i];
                    var isDeny = id == SyncPrompt.IdDeny;
                    var isCancel = id == SyncPrompt.IdCancel;
                    var destructive = isDeny || isCancel;
                    // The Requested pill's label is LIVE: "Requested Ns" counts down to the
                    // request's expiry (the tablet feeds SecondsLeft via Callbacks).
                    if (isCancel && syncState == SyncPairs.PairState.Requested)
                        label = SyncPrompt.RequestedLabel(_callbacks.SyncSecondsLeft?.Invoke(selected!));
                    // Phone shape (IconsOnly): words don't fit — compact glyphs, tooltips keep
                    // the meaning. Only codepoints the atlas actually merges are safe as glyphs
                    // (Dingbats ✓/✕); ⇄/⏳/◐ fall outside 2600-27BF/2B00-2BFF and render as the
                    // missing-glyph "?" box, so those pills spell their word out instead.
                    // Request ✓, Deny ✕, everything else ("Sync", "Requested Ns") the word.
                    var glyph = iconsOnly
                        ? id switch
                        {
                            SyncPrompt.IdApprove => "✓",
                            SyncPrompt.IdDeny => "✕",
                            _ => "",
                        }
                        : "";
                    actions.Add(new AppHeader.AppHeaderAction
                    {
                        Id = "sync-" + id,
                        Glyph = glyph,
                        // Word label only when there is no glyph to draw (icon-less pills spell
                        // their word; glyph pills are icon-only with the tooltip carrying it).
                        Label = glyph.Length > 0 ? null : label,
                        Kind = destructive ? AppHeader.ActionKind.Primary : AppHeader.ActionKind.Toggle,
                        Order = 40 + i,
                        // Left-anchored group, FIRST pills: they start right of the clock pill
                        // (user directive order: clock → sync → send mod).
                        Anchor = AppHeader.Anchor.Left,
                        Enabled = true,
                        Tone = destructive
                            ? AppHeader.ActionTone.Destructive
                            : syncState == SyncPairs.PairState.Paired
                                ? AppHeader.ActionTone.Emphasised
                                : AppHeader.ActionTone.Normal,
                        Tooltip = SyncPrompt.TooltipFor(syncState),
                        Invoked = () => _callbacks.SyncPill?.Invoke(id, !isDeny),
                    });
                }
            }
        }

        // Transfer pills (sync.tx.* control plane): Accept/Decline on an incoming mod offer,
        // a countdown on our outgoing offer, Cancel while transferring. They sit AFTER the
        // sync pills (order 50+) and vanish for Idle/terminal states. Progress is reported
        // as system lines in the transcript, not here.
        if (selected is not null && _callbacks.TransferState is not null)
        {
            var txState = _callbacks.TransferState(selected);
            var txPills = SyncPrompt.TransferPills(txState, _callbacks.TransferSecondsLeft?.Invoke(selected!));
            for (var i = 0; i < txPills.Count; i++)
            {
                var (id, label) = txPills[i];
                var destructive = id != SyncPrompt.IdTxAccept;
                // Same atlas rule as the sync pills: only ✓/✕ are safe glyph codepoints;
                // a transfer pill the atlas cannot draw spells its word ("Cancel transfer").
                var glyph = iconsOnly
                    ? id switch { SyncPrompt.IdTxAccept => "✓", SyncPrompt.IdTxDecline => "✕", _ => "" }
                    : "";
                actions.Add(new AppHeader.AppHeaderAction
                {
                    Id = "tx-" + id,
                    Glyph = glyph,
                    // Word label only when there is no glyph to draw (same atlas rule).
                    Label = glyph.Length > 0 ? null : label,
                    Kind = destructive ? AppHeader.ActionKind.Primary : AppHeader.ActionKind.Toggle,
                    Order = 50 + i,
                    // Left-anchored group: transfer pills sit between the sync pills and Send mod.
                    Anchor = AppHeader.Anchor.Left,
                    Enabled = true,
                    Tone = destructive ? AppHeader.ActionTone.Destructive : AppHeader.ActionTone.Emphasised,
                    Tooltip = SyncPrompt.TransferTooltip(id),
                    Invoked = () => _callbacks.TransferPill?.Invoke(id, id == SyncPrompt.IdTxAccept),
                });
            }
        }

        return actions;
    }
}
