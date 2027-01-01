namespace WardrobeBridge.Security;

/// <summary>
/// Pure decision logic for the Settings "Radio" switch: when the switch is off (the
/// <c>Configuration.RadioEnabled</c> flag is false), the Radio feature is disabled — the Radio
/// home tile is hidden on both shapes, the Radio screen closes if it is open, and the radio
/// service stops playback. Mirrors <see cref="MessagingGate"/>; kept free of ImGui and Dalamud so
/// WardrobeBridge.Tests can exercise it without the game.
/// </summary>
public static class RadioGate
{
    /// <summary>Id of the Radio home-screen app tile and its screen.</summary>
    public const string AppId = RadioCore.AppId;

    /// <summary>The default of <c>Configuration.RadioEnabled</c>: the Radio app is on for
    /// everyone until they switch it off (the switch is an opt-out, like Messaging).</summary>
    public const bool DefaultEnabled = true;

    /// <summary>
    /// True when the "radio" home-screen app (its tile and its screen) may be shown for the
    /// given app id. Any other home app is always allowed.
    /// </summary>
    public static bool ShouldShowTile(string? appId, bool radioEnabled)
        => !string.Equals(appId, AppId, StringComparison.Ordinal) || radioEnabled;

    /// <summary>
    /// True when the shell should navigate back to the home screen because the Radio app is
    /// enabled/disabled out from under an open screen. Only the Radio screen reacts to the
    /// switch (it is hidden when disabled); the other apps keep running.
    /// </summary>
    public static bool ShouldLeaveRadioScreen(bool radioEnabled, bool radioScreenOpen)
        => !radioEnabled && radioScreenOpen;

    /// <summary>
    /// True when the radio should be playing: the switch is on AND the user pressed play.
    /// Turning the switch off must stop an active stream, so the service consults this (or is
    /// simply told to Stop when the toggle flips).
    /// </summary>
    public static bool ShouldBePlaying(bool radioEnabled, bool userWantsPlayback)
        => radioEnabled && userWantsPlayback;
}
