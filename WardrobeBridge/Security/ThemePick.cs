namespace WardrobeBridge.Security;

/// <summary>
/// The one rule for which palette a tablet/shell reader draws with, in a pure form so the tests
/// can pin it (no ImGui, no Dalamud, matching TabletDrawMode / ReducedMotionPolicy).
///
/// The shell palette is the desktop app's pushed custom theme when there is one, else the
/// Wardrobe defaults. TabletPanel switches to a per-app palette only while an app screen draws:
/// before the tablet's first draw NOTHING has been pinned, and panels that draw without the
/// tablet (the floating chat popout, What's New) must already see the shell palette rather than
/// the Wardrobe defaults — the bug that produced a popout that only themed itself after the
/// tablet had been opened once.
///
/// The pin is what SetTheme records: <c>pinnedShell</c> marks that the pin IS the shell palette,
/// so a later custom theme push replaces it instead of leaving the old palette stuck. A pin
/// that is not the shell palette (Penumbra violet, AetherLens pink) wins until the tablet's own
/// reset sets it back to the shell.
/// </summary>
public static class ThemePick
{
    /// <summary>The shell palette: the pushed custom theme when valid, else the built-in
    /// Wardrobe palette.</summary>
    public static T Shell<T>(T? custom, T builtIn) where T : class => custom ?? builtIn;

    /// <summary>The palette a reader gets: the pinned palette when it is not the shell palette
    /// (a per-app screen is drawing), otherwise the shell palette resolved fresh so a custom
    /// push shows up on the next read. <paramref name="pinned"/> is null before any SetTheme.</summary>
    public static T Resolve<T>(T? pinned, bool pinnedShell, T? custom, T builtIn) where T : class
        => pinnedShell || pinned is null ? Shell(custom, builtIn) : pinned;

    /// <summary>True when the given palette IS the shell palette, so recording it as the pin
    /// must keep tracking custom pushes (reference equality: the palettes are immutable
    /// singletons built once by AppTheme).</summary>
    public static bool IsShell<T>(T theme, T? custom, T builtIn) where T : class
        => ReferenceEquals(theme, Shell(custom, builtIn));
}
