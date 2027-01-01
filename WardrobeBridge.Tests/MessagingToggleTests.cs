using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// The Settings "Messaging" switch's pure gate logic: the Messages home tile is hidden while
/// the switch is off (all other tiles stay), the Messages screen is closed when the switch goes
/// off while it is open, and the messenger's background polling/sending is skipped entirely.
/// </summary>
public class MessagingToggleTests
{
    [Fact]
    public void Default_switch_is_on_so_messaging_is_opt_out()
    {
        // Configuration.MessagingEnabled is initialised from this constant: the switch is on
        // until the user explicitly turns it off, so existing users keep their Messages tile.
        Assert.True(MessagingGate.DefaultEnabled);
    }

    [Fact]
    public void Messages_tile_hides_when_disabled()
    {
        Assert.False(MessagingGate.ShouldShowTile("messages", messagingEnabled: false));
    }

    [Fact]
    public void Messages_tile_shows_when_enabled()
    {
        Assert.True(MessagingGate.ShouldShowTile("messages", messagingEnabled: true));
    }

    [Fact]
    public void Other_home_tiles_are_never_affected()
    {
        foreach (var id in new[] { "penumbra", "settings", "aetherlens", "kupo", "", null })
        {
            Assert.True(MessagingGate.ShouldShowTile(id, messagingEnabled: false));
            Assert.True(MessagingGate.ShouldShowTile(id, messagingEnabled: true));
        }
    }

    [Fact]
    public void Open_messages_screen_is_left_when_the_switch_goes_off()
    {
        Assert.True(MessagingGate.ShouldLeaveMessagesScreen(messagingEnabled: false, messagesScreenOpen: true));
    }

    [Fact]
    public void Other_screens_are_not_affected_by_the_switch()
    {
        Assert.False(MessagingGate.ShouldLeaveMessagesScreen(messagingEnabled: false, messagesScreenOpen: false));
        Assert.False(MessagingGate.ShouldLeaveMessagesScreen(messagingEnabled: true, messagesScreenOpen: true));
        Assert.False(MessagingGate.ShouldLeaveMessagesScreen(messagingEnabled: true, messagesScreenOpen: false));
    }
}
