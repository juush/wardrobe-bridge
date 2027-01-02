using System;
using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// The single 12/24-hour clock rule shared by the status bar's clock pill, the minimised
/// device's clock and every app that renders a clock time (Messages conversation list).
/// 24-hour is "H:mm" ("13:45"), 12-hour is "h:mm tt" ("1:45 PM"): fixed, culture-independent
/// patterns byte-identical to what the status bar always drew, so flipping the Settings
/// "24-hour clock" toggle changes every surface on the next frame.
/// </summary>
public class ClockFormatTests
{
    private static readonly DateTime Afternoon = new(2026, 12, 31, 13, 45, 0);
    private static readonly DateTime Morning = new(2026, 12, 31, 9, 5, 0);
    private static readonly DateTime Evening = new(2026, 12, 31, 23, 28, 0);

    [Fact]
    public void Use24Hour_uses_H_mm_without_leading_zero()
    {
        Assert.Equal("13:45", ClockFormat.FormatTime(Afternoon, use24Hour: true));
        Assert.Equal("9:05", ClockFormat.FormatTime(Morning, use24Hour: true));
        Assert.Equal("23:28", ClockFormat.FormatTime(Evening, use24Hour: true));
    }

    [Fact]
    public void Twelve_hour_uses_h_mm_tt_with_uppercase_meridiem()
    {
        Assert.Equal("1:45 PM", ClockFormat.FormatTime(Afternoon, use24Hour: false));
        Assert.Equal("9:05 AM", ClockFormat.FormatTime(Morning, use24Hour: false));
        Assert.Equal("11:28 PM", ClockFormat.FormatTime(Evening, use24Hour: false));
    }

    [Fact]
    public void Midnight_is_12_AM_and_noon_is_12_PM()
    {
        var midnight = new DateTime(2026, 12, 31, 0, 15, 0);
        var noon = new DateTime(2026, 12, 31, 12, 0, 0);
        Assert.Equal("12:15 AM", ClockFormat.FormatTime(midnight, use24Hour: false));
        Assert.Equal("0:15", ClockFormat.FormatTime(midnight, use24Hour: true));
        Assert.Equal("12:00 PM", ClockFormat.FormatTime(noon, use24Hour: false));
        Assert.Equal("12:00", ClockFormat.FormatTime(noon, use24Hour: true));
    }

    [Fact]
    public void one_arg_overload_follows_the_static_preference()
    {
        var prev = ClockFormat.Use24Hour;
        try
        {
            ClockFormat.Use24Hour = true;
            Assert.Equal("23:28", ClockFormat.FormatTime(Evening));
            ClockFormat.Use24Hour = false;
            Assert.Equal("11:28 PM", ClockFormat.FormatTime(Evening));
        }
        finally
        {
            ClockFormat.Use24Hour = prev;
        }
    }

    [Fact]
    public void minidevice_clock_delegates_to_the_shared_formatter()
    {
        Assert.Equal(ClockFormat.FormatTime(Afternoon, true), MiniDevice.FormatClock(Afternoon, true));
        Assert.Equal(ClockFormat.FormatTime(Afternoon, false), MiniDevice.FormatClock(Afternoon, false));
        Assert.Equal("1:45 PM", MiniDevice.FormatClock(Afternoon, false));
    }

    [Fact]
    public void Dropping_the_meridiem_removes_am_pm_but_keeps_hours_and_minutes()
    {
        // Phone-shape status bar: the AM/PM suffix is dropped to widen the header pills;
        // 12-hour h:mm keeps its no-leading-zero hour, 24-hour output is untouched.
        Assert.Equal("1:45", ClockFormat.FormatTime(Afternoon, use24Hour: false, dropMeridiem: true));
        Assert.Equal("9:05", ClockFormat.FormatTime(Morning, use24Hour: false, dropMeridiem: true));
        Assert.Equal("11:28", ClockFormat.FormatTime(Evening, use24Hour: false, dropMeridiem: true));
        Assert.Equal("12:15", ClockFormat.FormatTime(new DateTime(2026, 12, 31, 0, 15, 0), use24Hour: false, dropMeridiem: true));
        Assert.Equal("23:28", ClockFormat.FormatTime(Evening, use24Hour: true, dropMeridiem: true));
        // Without the flag the suffixed formats are unchanged.
        Assert.Equal("1:45 PM", ClockFormat.FormatTime(Afternoon, use24Hour: false, dropMeridiem: false));
    }
}
