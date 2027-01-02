namespace WardrobeBridge.Security;

/// <summary>
/// Pure decision logic for the Settings "New-message popups" switch: when the switch is off
/// (the <c>Configuration.MessengerPopupsEnabled</c> flag is false), an inbound DM still lands
/// in the conversation (unread badge, history, Messages app all keep working) but the
/// new-message popup is silenced — no notification row while the tablet is open and no popped-out
/// chat window when the tablet is closed or minimised. Distinct from
/// <see cref="MessagingGate"/>: that switch kills messaging entirely. Kept free of ImGui and
/// Dalamud so WardrobeBridge.Tests can exercise it without the game.
/// </summary>
public static class MessengerPopups
{
    /// <summary>The default of <c>Configuration.MessengerPopupsEnabled</c>: popups are on until
    /// the user mutes them (the switch is an opt-out).</summary>
    public const bool DefaultEnabled = true;

    /// <summary>
    /// True when an inbound message may open the new-message popup (the sidebar notification
    /// row while the tablet is open, the popped-out chat window while it is closed/minimised).
    /// The popup only shows while messaging itself is enabled AND popups are not muted.
    /// </summary>
    public static bool ShouldShow(bool popupsEnabled, bool messagingEnabled)
        => popupsEnabled && messagingEnabled;
}
