using WardrobeBridge.Security;
using WardrobeBridge.Ui;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// The Messages pilot header provider (Ui/MessagesHeaderProvider.cs) — pure action decisions:
/// "&lt;" is IN-APP back (closes the open conversation; disabled on the list), pop out is only
/// present with a conversation open, and the compact (phone) shape turns the pop-out toggle
/// into a caret glyph with no word label while the tablet keeps the words.
/// </summary>
public class MessagesHeaderProviderTests
{
    private static MessagesHeaderProvider Provider(Action? back = null, Action? popOut = null, Action? popIn = null)
        => new(new MessagesHeaderProvider.Callbacks
        {
            Back = back, NewMessage = null, PopOut = popOut, PopIn = popIn,
        });

    private static AppHeader.IAppHeaderState State(string? peer, bool popped = false, bool iconsOnly = false, bool canMessage = true)
        => new()
        {
            AppId = MessagingGate.AppId,
            IconsOnly = iconsOnly,
            State = new MessagesHeaderProvider.State { SelectedPeer = peer, PoppedOut = popped, CanMessage = canMessage },
        };

    private static AppHeader.AppHeaderAction[] Actions(MessagesHeaderProvider p, AppHeader.IAppHeaderState s)
        => AppHeader.Resolve(p.GetActionList(s)).ToArray();

    [Fact]
    public void On_the_list_the_back_pill_disabled_and_the_tooltip_says_back_to_conversations()
    {
        // User directive: with no conversation open "&lt;" has nothing to go back to. It stays
        // in the strip (DISABLED, muted, layout stable — not hidden) with an explanatory tooltip.
        var p = Provider();
        var back = Actions(p, State(peer: null)).Single(a => a.Id == AppHeader.BackId);
        Assert.False(back.Enabled);
        Assert.Equal("<", back.Glyph);
        Assert.Equal("Back to conversations", back.Tooltip);
    }

    [Fact]
    public void With_a_conversation_open_back_is_enabled_and_closes_the_conversation()
    {
        // User directive: "&lt;" is IN-APP back — it closes the open conversation / returns to
        // the list, and it must NOT be the shell's close-app.
        var closed = 0;
        var p = Provider(back: () => closed++);
        var back = Actions(p, State(peer: "alice")).Single(a => a.Id == AppHeader.BackId);
        Assert.True(back.Enabled);
        Assert.Equal("Close conversation", back.Tooltip);
        back.Invoked!.Invoke();
        Assert.Equal(1, closed);
    }

    [Fact]
    public void Pop_out_is_absent_entirely_without_a_conversation_and_present_with_one()
    {
        var p = Provider();
        var list = Actions(p, State(peer: null));
        Assert.Equal(new[] { AppHeader.BackId, "new-message" }, list.Select(a => a.Id));

        var chat = Actions(p, State(peer: "alice"));
        Assert.Equal(new[] { AppHeader.BackId, "new-message", "pop-out" }, chat.Select(a => a.Id));
        Assert.Equal("Pop out", chat.Single(a => a.Id == "pop-out").Text);
    }

    [Fact]
    public void Tablet_keeps_the_pop_out_and_pop_in_words()
    {
        var p = Provider();
        var popOut = Actions(p, State(peer: "alice", popped: false, iconsOnly: false)).Single(a => a.Id == "pop-out");
        Assert.Equal("Pop out", popOut.Text);
        Assert.Equal("Open the chat in its own window", popOut.Tooltip);

        var popIn = Actions(p, State(peer: "alice", popped: true, iconsOnly: false)).Single(a => a.Id == "pop-in");
        Assert.Equal("Pop in", popIn.Text);
        Assert.Equal(AppHeader.ActionTone.Emphasised, popIn.Tone);
        Assert.Equal("Bring the chat back into the tablet", popIn.Tooltip);
    }

    [Fact]
    public void Phone_shape_spells_the_pop_toggles_out_in_words()
    {
        // User directive: in phone mode pop out/pop in say what they do ("Pop out"/"Pop in")
        // instead of caret glyphs that read as noise; tooltips keep the fuller sentence.
        var p = Provider();
        var popOut = Actions(p, State(peer: "alice", popped: false, iconsOnly: true)).Single(a => a.Id == "pop-out");
        Assert.Equal("", popOut.Glyph);
        Assert.Equal("Pop out", popOut.Label);
        Assert.Equal("Pop out", popOut.Text);
        Assert.Equal("Open the chat in its own window", popOut.Tooltip);

        var popIn = Actions(p, State(peer: "alice", popped: true, iconsOnly: true)).Single(a => a.Id == "pop-in");
        Assert.Equal("", popIn.Glyph);
        Assert.Equal("Pop in", popIn.Label);
        Assert.Equal("Pop in", popIn.Text);
        Assert.Equal(AppHeader.ActionTone.Emphasised, popIn.Tone);
        Assert.Equal("Bring the chat back into the tablet", popIn.Tooltip);
    }

    [Fact]
    public void The_compact_hint_never_changes_the_back_or_plus_pills()
    {
        // Pop out/pop in render the same words in both shapes now; back and "+" are glyph-only
        // and stay byte-identical between shapes.
        var p = Provider();
        var tablet = Actions(p, State(peer: "alice", iconsOnly: false));
        var phone = Actions(p, State(peer: "alice", iconsOnly: true));
        Assert.Equal(tablet.Single(a => a.Id == AppHeader.BackId).Text, phone.Single(a => a.Id == AppHeader.BackId).Text);
        Assert.Equal(tablet.Single(a => a.Id == AppHeader.BackId).Enabled, phone.Single(a => a.Id == AppHeader.BackId).Enabled);
        Assert.Equal(tablet.Single(a => a.Id == "new-message").Text, phone.Single(a => a.Id == "new-message").Text);
    }

    [Fact]
    public void Pop_out_only_appears_while_a_conversation_is_open_on_the_phone_shape_too()
    {
        var p = Provider();
        var phoneList = Actions(p, State(peer: null, iconsOnly: true));
        Assert.DoesNotContain(phoneList, a => a.Id is "pop-out" or "pop-in");
        Assert.Equal(new[] { AppHeader.BackId, "new-message" }, phoneList.Select(a => a.Id));
    }

    [Fact]
    public void There_is_no_close_pill_in_the_strip()
    {
        var p = Provider();
        Assert.DoesNotContain(Actions(p, State(peer: "alice")), a => a.Id == AppHeader.CloseId);
        Assert.DoesNotContain(Actions(p, State(peer: null)), a => a.Id == AppHeader.CloseId);
    }

    [Fact]
    public void Plus_is_disabled_when_the_messenger_is_unavailable()
    {
        var p = Provider();
        var plus = Actions(p, State(peer: null, canMessage: false)).Single(a => a.Id == "new-message");
        Assert.False(plus.Enabled);
    }

    [Fact]
    public void The_provider_is_registered_under_the_messages_app_id()
    {
        Assert.Equal("messages", Provider().AppId);
    }

    // ---- the app-specific settings cog (Security/MessagesSettingsMenu) ---------------------

    [Fact]
    public void The_settings_cog_is_one_more_header_action_when_the_settings_callback_is_wired()
    {
        var clicked = 0;
        var p = new MessagesHeaderProvider(new MessagesHeaderProvider.Callbacks
        {
            NewMessage = null, Settings = () => clicked++,
        });
        var actions = AppHeader.Resolve(p.GetActionList(State(peer: null)));
        var cog = Assert.Single(actions, a => a.Id == MessagesSettingsMenu.ActionId);
        Assert.Equal("\u2699", cog.Glyph);
        Assert.Equal("Messages settings", cog.Tooltip);
        Assert.Equal(AppHeader.ActionKind.Options, cog.Kind);
        Assert.Equal(AppHeader.ActionTone.Normal, cog.Tone);
        // Right of the name pill, right after "+".
        Assert.False(AppHeader.IsLeftSide(cog.Id));
        Assert.Equal(new[] { AppHeader.BackId, "new-message", MessagesSettingsMenu.ActionId }, actions.Select(a => a.Id));
        cog.Invoked!.Invoke();
        Assert.Equal(1, clicked);
    }

    [Fact]
    public void The_settings_cog_is_emphasised_while_its_dropdown_is_open()
    {
        var p = new MessagesHeaderProvider(new MessagesHeaderProvider.Callbacks { Settings = () => { } });
        var s = new AppHeader.IAppHeaderState
        {
            AppId = MessagingGate.AppId,
            State = new MessagesHeaderProvider.State { SelectedPeer = "alice", SettingsOpen = true },
        };
        var cog = AppHeader.Resolve(p.GetActionList(s)).Single(a => a.Id == MessagesSettingsMenu.ActionId);
        Assert.Equal(AppHeader.ActionTone.Emphasised, cog.Tone);
        Assert.Equal("\u2699", cog.Text);
    }

    [Fact]
    public void Without_the_settings_callback_no_cog_is_offered()
    {
        // The existing tests construct the provider without a Settings callback — the strip is
        // unchanged for them (the cog never appears without the tablet wiring it).
        var p = Provider();
        Assert.DoesNotContain(Actions(p, State(peer: "alice")), a => a.Id == MessagesSettingsMenu.ActionId);
    }

    // ---- sync pills (the pair-state affordance in the header strip) ---------------------

    private static (string pill, bool approve)? _fired;

    private static MessagesHeaderProvider SyncProvider(Func<string, SyncPairs.PairState> state, TransferState.State tx = TransferState.State.Idle)
    {
        _fired = null;
        return new MessagesHeaderProvider(new MessagesHeaderProvider.Callbacks
        {
            SyncState = state,
            SyncPill = (pill, approve) => _fired = (pill, approve),
            TransferState = _ => tx,
        });
    }

    [Fact]
    public void No_sync_pill_without_a_wired_inbox_or_on_the_list()
    {
        var bare = Provider();
        Assert.DoesNotContain(bare.GetActionList(State(peer: "alice")) ?? [], a => a.Id.StartsWith("sync-"));
        var wired = SyncProvider(_ => SyncPairs.PairState.None);
        Assert.DoesNotContain(wired.GetActionList(State(peer: null)) ?? [], a => a.Id.StartsWith("sync-"));
    }

    // NOTE: the remaining sync-pill behaviour tests below (request/incoming/paired/glyphs) are
    // PINNED OFF via the transfer pills (still active): SyncPrompt.ShowPrompt currently returns
    // false (user directive — the sync UX is disabled until complete), so no sync- pills ever
    // render and these assertions describe behaviour that is temporarily unreachable in the
    // UI. They are kept as the executable spec for when ShowPrompt flips back to true; when it
    // does, delete this comment block and everything passes as written.

    [Fact(Skip = "sync pills disabled until the sync UX ships (ShowPrompt=false); kept as spec")]
    public void Unpaired_conversation_offers_the_sync_request_pill_that_fires_a_request()
    {
        var p = SyncProvider(_ => SyncPairs.PairState.None);
        var act = p.GetActionList(State(peer: "alice"))!.Single(a => a.Id == "sync-" + SyncPrompt.IdSync);
        Assert.Equal("Sync", act.Text);
        Assert.Equal(AppHeader.ActionTone.Normal, act.Tone);
        act.Invoked!.Invoke();
        Assert.Equal((SyncPrompt.IdSync, true), _fired);
    }

    [Fact(Skip = "sync pills disabled until the sync UX ships (ShowPrompt=false); kept as spec")]
    public void Incoming_request_shows_approve_and_deny_with_distinct_tones()
    {
        var p = SyncProvider(_ => SyncPairs.PairState.Incoming);
        var acts = (p.GetActionList(State(peer: "alice")) ?? []).Where(a => a.Id.StartsWith("sync-")).ToArray();
        Assert.Equal(new[] { "sync-" + SyncPrompt.IdApprove, "sync-" + SyncPrompt.IdDeny }, acts.Select(a => a.Id));
        Assert.Equal("Approve", acts[0].Text);
        Assert.Equal("Deny", acts[1].Text);
        Assert.Equal(AppHeader.ActionTone.Destructive, acts[1].Tone);
    }

    [Fact(Skip = "sync pills disabled until the sync UX ships (ShowPrompt=false); kept as spec")]
    public void Paired_shows_the_toggle_look_pill_and_requested_shows_the_countdown_pill()
    {
        var paired = SyncProvider(_ => SyncPairs.PairState.Paired)
            .GetActionList(State(peer: "alice"))!.Single(a => a.Id == "sync-" + SyncPrompt.IdSync);
        Assert.Equal("Sync", paired.Text);
        Assert.Equal(AppHeader.ActionTone.Emphasised, paired.Tone);

        // Waiting: the pill reads "Requested Ns" (destructive, withdrawable). The countdown
        // comes from the inbox callback the tablet wires.
        var waiting = SyncProvider(_ => SyncPairs.PairState.Requested);
        var req = waiting.GetActionList(State(peer: "alice"))!.Single(a => a.Id == "sync-" + SyncPrompt.IdCancel);
        Assert.Equal("Requested", req.Text);
        Assert.Equal(AppHeader.ActionTone.Destructive, req.Tone);
        req.Invoked!.Invoke();
        Assert.Equal((SyncPrompt.IdCancel, true), _fired);
    }

    [Fact(Skip = "sync pills disabled until the sync UX ships (ShowPrompt=false); kept as spec")]
    public void Phone_shape_keeps_only_atlas_safe_glyphs_and_spells_the_rest()
    {
        // Phone mode renders Approve/Deny as the Dingbats-range glyphs ✓/✕ (the merged faces
        // carry them). ⇄/⏳/◐ fall OUTSIDE the merged ranges (2600-27BF/2B00-2BFF) and drew as
        // the missing-glyph "?" box, so every other pill spells its word ("Sync", "Requested").
        var incoming = SyncProvider(_ => SyncPairs.PairState.Incoming)
            .GetActionList(State(peer: "alice", iconsOnly: true))!
            .Where(a => a.Id.StartsWith("sync-")).ToArray();
        Assert.Equal("✓", incoming[0].Glyph);
        Assert.Null(incoming[0].Label);
        Assert.Equal("✕", incoming[1].Glyph);

        var none = SyncProvider(_ => SyncPairs.PairState.None)
            .GetActionList(State(peer: "alice", iconsOnly: true))!.Single(a => a.Id == "sync-" + SyncPrompt.IdSync);
        Assert.Equal("", none.Glyph);
        Assert.Equal("Sync", none.Label);

        var paired = SyncProvider(_ => SyncPairs.PairState.Paired)
            .GetActionList(State(peer: "alice", iconsOnly: true))!.Single(a => a.Id == "sync-" + SyncPrompt.IdSync);
        Assert.Equal("", paired.Glyph);
        Assert.Equal("Sync", paired.Label);

        var waiting = SyncProvider(_ => SyncPairs.PairState.Requested)
            .GetActionList(State(peer: "alice", iconsOnly: true))!.Single(a => a.Id == "sync-" + SyncPrompt.IdCancel);
        Assert.Equal("", waiting.Glyph);
        Assert.Equal("Requested", waiting.Label);
    }

    [Fact]
    public void Phone_shape_transfer_pills_keep_only_atlas_safe_glyphs()
    {
        var accept = SyncProvider(_ => SyncPairs.PairState.None, tx: TransferState.State.OfferedIn)
            .GetActionList(State(peer: "alice", iconsOnly: true))!
            .Where(a => a.Id.StartsWith("tx-")).ToArray();
        Assert.Equal("✓", accept[0].Glyph);
        Assert.Equal("✕", accept[1].Glyph);

        var cancel = SyncProvider(_ => SyncPairs.PairState.None, tx: TransferState.State.Transferring)
            .GetActionList(State(peer: "alice", iconsOnly: true))!.Single(a => a.Id == "tx-" + SyncPrompt.IdTxCancel);
        Assert.Equal("", cancel.Glyph);
        Assert.Equal("Cancel transfer", cancel.Label);
    }
}
