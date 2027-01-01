namespace WardrobeBridge.Security;

/// <summary>
/// Pure behaviour for the notifications panel's toggle switch (the "Alerts" switch in the panel
/// header). The switch silences what the chip and the panel SHOW without losing anything:
/// while alerts are off the chip loses its count badge and the incoming feed is parked (new
/// rows wait rather than appearing/accumulating), the panel still opens and the parked rows
/// show again the moment alerts come back on. The persisted flag is
/// <c>Configuration.NotificationsEnabled</c>; this class owns the rules so the bar and the
/// tests agree.
/// </summary>
public static class NotifyAlerts
{
    /// <summary>The label drawn beside the switch in the panel header. Rename here to relabel
    /// (the report notes it for the user).</summary>
    public const string Label = "Alerts";

    /// <summary>The default of <c>Configuration.NotificationsEnabled</c>: alerts are on until
    /// the user mutes them (the switch is an opt-out).</summary>
    public const bool DefaultEnabled = true;

    /// <summary>True when the chip should draw the count badge: only while alerts are on.</summary>
    public static bool ShowsBadge(bool alertsEnabled) => alertsEnabled;

    /// <summary>
    /// True when a newly pushed item should join the visible feed: while alerts are off it is
    /// parked instead (kept, revealed when alerts return). The panel history that was already
    /// on screen stays browsable either way.
    /// </summary>
    public static bool AdmitsNew(bool alertsEnabled) => alertsEnabled;

    /// <summary>The chip's count label: the item count when alerts are on, blank when muted
    /// (the chip stays, clickable, so the panel can still be opened).</summary>
    public static string ChipLabel(bool alertsEnabled, int count)
        => ShowsBadge(alertsEnabled) ? count.ToString() : "";
}
