using System.Globalization;

namespace WardrobeBridge.Security;

/// <summary>
/// The single source of truth for how the tablet renders clock times (the status bar's clock
/// pill, the minimised device's centred clock, and any app showing a message timestamp).
/// 24-hour mode is "H:mm" ("13:45"), 12-hour mode is "h:mm tt" ("1:45 PM") — the same fixed,
/// culture-independent formats the status bar has always used, so flipping the Settings
/// "24-hour clock" toggle changes every clock-bearing surface on the next frame.
/// Pure: no ImGui, no Dalamud, so WardrobeBridge.Tests can pin the formats without the game.
/// </summary>
public static class ClockFormat
{
    /// <summary>The app-wide 24-hour preference. Mirrors the Settings toggle
    /// (<see cref="Configuration.TabletClock24Hour"/>); <see cref="Ui.StatusBar"/> keeps its
    /// per-frame publish in sync, and apps that render a clock time read
    /// <see cref="FormatTime(DateTime)"/> so they follow the toggle without extra plumbing.</summary>
    public static bool Use24Hour { get; set; } = true;

    /// <summary>Formats a local clock time with the given 12/24-hour preference: "H:mm" when
    /// <paramref name="use24Hour"/>, "h:mm tt" otherwise ("13:45" vs "1:45 PM"). Fixed
    /// (culture-independent) patterns, matching the status bar's original formatting byte for
    /// byte: no leading zero on the hour, uppercase AM/PM.</summary>
    public static string FormatTime(DateTime time, bool use24Hour)
        => time.ToString(use24Hour ? "H:mm" : "h:mm tt", CultureInfo.InvariantCulture);

    /// <summary>Same as <see cref="FormatTime(DateTime, bool)"/> with the meridiem (" AM"/" PM")
    /// dropped: the phone shape's status bar clock pill gives the AM/PM suffix back to the header
    /// pills (user directive — the bar needs the width for the menu pills), while message
    /// timestamps and the mini device's centred clock keep the suffix. 24-hour output is
    /// unaffected (it never had one).</summary>
    public static string FormatTime(DateTime time, bool use24Hour, bool dropMeridiem)
        => time.ToString(dropMeridiem && !use24Hour ? "h:mm" : use24Hour ? "H:mm" : "h:mm tt",
            CultureInfo.InvariantCulture);

    /// <summary>Convenience overload: formats with the current <see cref="Use24Hour"/> preference.</summary>
    public static string FormatTime(DateTime time) => FormatTime(time, Use24Hour);
}
