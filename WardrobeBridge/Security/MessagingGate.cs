namespace WardrobeBridge.Security;

/// <summary>
/// Pure decision logic for the Settings "Messaging" switch: when the switch is off (the
/// <c>Configuration.MessagingEnabled</c> flag is false), the Messenger feature is disabled —
/// the Messages home tile is hidden, the app cannot be opened, inbound chat is never recorded,
/// the outbox never types a tell, and the floating/popup messenger panels stay closed. Kept
/// free of ImGui and Dalamud so WardrobeBridge.Tests can exercise it without the game.
/// </summary>
public static class MessagingGate
{
    /// <summary>Id of the Messages home-screen app tile and its screen.</summary>
    public const string AppId = "messages";

    /// <summary>The default of <c>Configuration.MessagingEnabled</c>: messaging is on for
    /// everyone until they switch it off (the switch is an opt-out).</summary>
    public const bool DefaultEnabled = true;

    /// <summary>
    /// True when the "messages" home-screen app (its tile and its screen) may be shown for the
    /// given app id. Any other home app is always allowed.
    /// </summary>
    public static bool ShouldShowTile(string? appId, bool messagingEnabled)
        => !string.Equals(appId, AppId, StringComparison.Ordinal) || messagingEnabled;

    /// <summary>
    /// True when the shell should navigate back to the home screen because the Messenger app is
    /// enabled/disabled out from under an open screen. Only the Messages screen reacts to the
    /// switch (it is hidden when disabled); the other apps keep running.
    /// </summary>
    public static bool ShouldLeaveMessagesScreen(bool messagingEnabled, bool messagesScreenOpen)
        => !messagingEnabled && messagesScreenOpen;
}
