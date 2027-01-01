using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// The Settings "Radio" switch's pure gate logic: the Radio home tile is hidden while the switch
/// is off (all other tiles stay), an open Radio screen is closed when the switch goes off, and
/// the service stops playback instead of continuing behind the hidden app. Mirrors
/// MessagingToggleTests.
/// </summary>
public class RadioToggleTests
{
    [Fact]
    public void Default_switch_is_on_so_radio_is_opt_out()
    {
        // Configuration.RadioEnabled is initialised from this constant: the switch is on until
        // the user explicitly turns it off, so existing users keep their Radio tile.
        Assert.True(RadioGate.DefaultEnabled);
    }

    [Fact]
    public void Radio_tile_hides_when_disabled()
    {
        Assert.False(RadioGate.ShouldShowTile("radio", radioEnabled: false));
    }

    [Fact]
    public void Radio_tile_shows_when_enabled()
    {
        Assert.True(RadioGate.ShouldShowTile("radio", radioEnabled: true));
    }

    [Fact]
    public void Other_home_tiles_are_never_affected()
    {
        foreach (var id in new[] { "penumbra", "settings", "aetherlens", "kupo", "messages", "", null })
        {
            Assert.True(RadioGate.ShouldShowTile(id, radioEnabled: false));
            Assert.True(RadioGate.ShouldShowTile(id, radioEnabled: true));
        }
    }

    [Fact]
    public void Open_radio_screen_is_left_when_the_switch_goes_off()
    {
        Assert.True(RadioGate.ShouldLeaveRadioScreen(radioEnabled: false, radioScreenOpen: true));
    }

    [Fact]
    public void Other_screens_are_not_affected_by_the_switch()
    {
        Assert.False(RadioGate.ShouldLeaveRadioScreen(radioEnabled: false, radioScreenOpen: false));
        Assert.False(RadioGate.ShouldLeaveRadioScreen(radioEnabled: true, radioScreenOpen: true));
        Assert.False(RadioGate.ShouldLeaveRadioScreen(radioEnabled: true, radioScreenOpen: false));
    }

    [Fact]
    public void Playback_is_stopped_when_the_switch_is_off_even_if_the_user_wanted_play()
    {
        Assert.False(RadioGate.ShouldBePlaying(radioEnabled: false, userWantsPlayback: true));
    }

    [Fact]
    public void Playback_runs_only_when_enabled_and_requested()
    {
        Assert.True(RadioGate.ShouldBePlaying(radioEnabled: true, userWantsPlayback: true));
        Assert.False(RadioGate.ShouldBePlaying(radioEnabled: true, userWantsPlayback: false));
    }
}
