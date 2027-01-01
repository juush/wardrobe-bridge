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
    public void Phone_shape_turns_the_pop_out_toggle_into_a_caret_glyph_only()
    {
        // User directive: in phone mode pop out is a "^" icon-only pill (the tooltip keeps the
        // words); pop in is the inverse caret "v". No word label -> the pill is minimum width.
        var p = Provider();
        var popOut = Actions(p, State(peer: "alice", popped: false, iconsOnly: true)).Single(a => a.Id == "pop-out");
        Assert.Equal("^", popOut.Glyph);
        Assert.Null(popOut.Label);
        Assert.Equal("^", popOut.Text);
        Assert.Equal("Open the chat in its own window", popOut.Tooltip);

        var popIn = Actions(p, State(peer: "alice", popped: true, iconsOnly: true)).Single(a => a.Id == "pop-in");
        Assert.Equal("v", popIn.Glyph);
        Assert.Null(popIn.Label);
        Assert.Equal("v", popIn.Text);
        Assert.Equal(AppHeader.ActionTone.Emphasised, popIn.Tone);
        Assert.Equal("Bring the chat back into the tablet", popIn.Tooltip);
    }

    [Fact]
    public void The_compact_hint_never_changes_the_back_or_plus_pills()
    {
        // Only the pop-out toggle gets the caret treatment; back and "+" are already glyph-only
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
}
