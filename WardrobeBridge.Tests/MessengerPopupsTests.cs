using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// The Settings "New-message popups" switch's pure gate logic: the popup only shows while both
/// popups are enabled and messaging itself is on; muting popups never changes the Messaging
/// master switch's own behaviour.
/// </summary>
public class MessengerPopupsTests
{
    [Fact]
    public void Default_switch_is_on_so_popups_are_opt_out()
    {
        // Configuration.MessengerPopupsEnabled is initialised from this constant: existing
        // users keep their new-message popup until they explicitly turn it off.
        Assert.True(MessengerPopups.DefaultEnabled);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    public void Popup_shows_only_when_both_popups_and_messaging_are_on(bool popups, bool messaging, bool expected)
    {
        Assert.Equal(expected, MessengerPopups.ShouldShow(popupsEnabled: popups, messagingEnabled: messaging));
    }

    [Fact]
    public void Muting_popups_with_messaging_on_silences_only_the_popup()
    {
        // MessagingEnabled may stay true while the popup is muted: Messenger keeps running
        // (the gate never touches MessagingGate), the popup just never opens.
        Assert.False(MessengerPopups.ShouldShow(popupsEnabled: false, messagingEnabled: true));
    }
}
