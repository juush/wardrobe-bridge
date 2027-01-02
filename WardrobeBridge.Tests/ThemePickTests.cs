using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// Which palette a tablet/shell reader draws with. Pins the popout bug: the floating chat
/// popout (and What's New) can draw before the tablet's first Draw, so the palette must resolve
/// to the shell theme (the desktop app's pushed custom theme, else Wardrobe) even though no
/// SetTheme has run yet. A per-app pin (Penumbra violet, AetherLens pink) still wins while that
/// app screen draws, and a shell pin keeps tracking custom pushes instead of freezing.
/// </summary>
public class ThemePickTests
{
    private sealed class Palette
    {
        public string Name { get; init; } = "";
    }

    private static readonly Palette Wardrobe = new() { Name = "wardrobe" };
    private static readonly Palette Custom = new() { Name = "custom" };
    private static readonly Palette Penumbra = new() { Name = "penumbra" };

    [Fact]
    public void Before_any_pin_a_reader_gets_the_shell_palette_not_the_built_in_defaults()
    {
        // The popout draws before the tablet has ever opened: no SetTheme has run.
        var picked = ThemePick.Resolve(pinned: null, pinnedShell: false, custom: Custom, Wardrobe);
        Assert.Same(Custom, picked);
    }

    [Fact]
    public void Before_any_pin_without_a_custom_theme_the_shell_falls_back_to_wardrobe()
    {
        var picked = ThemePick.Resolve(pinned: null, pinnedShell: false, custom: null, Wardrobe);
        Assert.Same(Wardrobe, picked);
    }

    [Fact]
    public void A_per_app_pin_wins_while_that_app_screen_draws()
    {
        var picked = ThemePick.Resolve(Penumbra, pinnedShell: false, custom: Custom, Wardrobe);
        Assert.Same(Penumbra, picked);
    }

    [Fact]
    public void A_shell_pin_tracks_a_custom_push_rather_than_freezing_the_palette_it_was_set_with()
    {
        // The tablet reset to the shell palette while Custom was Wardrobe-family; a later push
        // (the app's theme picker / the /notify tablet_theme route) must show on the next read.
        var picked = ThemePick.Resolve(Wardrobe, pinnedShell: true, custom: Custom, Wardrobe);
        Assert.Same(Custom, picked);
    }

    [Fact]
    public void IsShell_recognises_the_shell_palette_so_the_pin_is_recorded_as_shell()
    {
        Assert.True(ThemePick.IsShell(Wardrobe, custom: null, Wardrobe));
        Assert.True(ThemePick.IsShell(Custom, custom: Custom, Wardrobe));
        Assert.False(ThemePick.IsShell(Penumbra, custom: Custom, Wardrobe));
    }

    [Fact]
    public void Shell_is_the_custom_theme_when_present_and_wardrobe_otherwise()
    {
        Assert.Same(Custom, ThemePick.Shell(Custom, Wardrobe));
        Assert.Same(Wardrobe, ThemePick.Shell(null, Wardrobe));
    }
}
