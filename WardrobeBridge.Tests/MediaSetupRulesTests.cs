using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// Pins the pure media-install decisions: component folder + marker names, payload name
/// extraction, archive detection, download cap, progress math, the installed test, the first-run
/// setup panel / row visibility rules, and the failure copy. No IO, no network, no host OS.
/// </summary>
public class MediaSetupRulesTests
{
    // ---- names and layout -------------------------------------------------------------------

    [Fact]
    public void Component_folders_match_the_design_doc_layout()
    {
        Assert.Equal("mpv", MediaSetupRules.ComponentFolder(MediaComponentPlan.Component.Mpv));
        Assert.Equal("yt-dlp", MediaSetupRules.ComponentFolder(MediaComponentPlan.Component.YtDlp));
        Assert.Equal("deno", MediaSetupRules.ComponentFolder(MediaComponentPlan.Component.Deno));
        Assert.Equal("mediadeps", MediaSetupRules.InstallFolder);
        Assert.Equal(".version", MediaSetupRules.VersionMarker);
        Assert.Equal(".sha256", MediaSetupRules.TrustMarker);
        Assert.Equal(".highest-", MediaSetupRules.HighestTagPrefix);
    }

    [Fact]
    public void Payload_name_is_the_part_after_the_arrow_for_archives_and_the_asset_itself_directly()
    {
        var mpv = MediaComponentPlan.FindPin(MediaComponentPlan.Component.Mpv, "windows")!;
        Assert.Equal("libmpv-2.dll", MediaSetupRules.PayloadName(mpv));

        var denoWin = MediaComponentPlan.FindPin(MediaComponentPlan.Component.Deno, "windows")!;
        Assert.Equal("deno.exe", MediaSetupRules.PayloadName(denoWin));

        var denoLinux = MediaComponentPlan.FindPin(MediaComponentPlan.Component.Deno, "linux")!;
        Assert.Equal("deno", MediaSetupRules.PayloadName(denoLinux));

        var ytWin = MediaComponentPlan.FindPin(MediaComponentPlan.Component.YtDlp, "windows")!;
        Assert.Equal("yt-dlp.exe", MediaSetupRules.PayloadName(ytWin));

        var ytLinux = MediaComponentPlan.FindPin(MediaComponentPlan.Component.YtDlp, "linux")!;
        Assert.Equal("yt-dlp_linux", MediaSetupRules.PayloadName(ytLinux));
    }

    [Fact]
    public void Archives_are_detected_from_the_pin_asset_and_direct_downloads_are_not()
    {
        Assert.True(MediaSetupRules.IsArchive(MediaComponentPlan.FindPin(MediaComponentPlan.Component.Mpv, "windows")!));
        Assert.True(MediaSetupRules.IsArchive(MediaComponentPlan.FindPin(MediaComponentPlan.Component.Deno, "windows")!));
        Assert.True(MediaSetupRules.IsArchive(MediaComponentPlan.FindPin(MediaComponentPlan.Component.Deno, "linux")!));

        Assert.False(MediaSetupRules.IsArchive(MediaComponentPlan.FindPin(MediaComponentPlan.Component.YtDlp, "windows")!));
        Assert.False(MediaSetupRules.IsArchive(MediaComponentPlan.FindPin(MediaComponentPlan.Component.YtDlp, "linux")!));
    }

    [Fact]
    public void Only_the_two_linux_binaries_need_the_executable_bit()
    {
        Assert.True(MediaSetupRules.NeedsExecutableBit("yt-dlp_linux"));
        Assert.True(MediaSetupRules.NeedsExecutableBit("deno"));
        Assert.False(MediaSetupRules.NeedsExecutableBit("libmpv-2.dll"));
        Assert.False(MediaSetupRules.NeedsExecutableBit("deno.exe"));
        Assert.False(MediaSetupRules.NeedsExecutableBit("yt-dlp.exe"));
    }

    // ---- cap and progress -------------------------------------------------------------------

    [Fact]
    public void Download_cap_is_three_times_the_pinned_archive_size()
    {
        var yt = MediaComponentPlan.FindPin(MediaComponentPlan.Component.YtDlp, "windows")!;
        Assert.Equal(yt.SizeBytes * 3, MediaSetupRules.DownloadCapBytes(yt));

        var mpv = MediaComponentPlan.FindPin(MediaComponentPlan.Component.Mpv, "windows")!;
        Assert.Equal(mpv.SizeBytes * 3, MediaSetupRules.DownloadCapBytes(mpv));
    }

    [Fact]
    public void Cap_check_allows_exactly_the_cap_and_stops_one_byte_past_it()
    {
        var cap = 1000L;
        Assert.False(MediaSetupRules.ExceedsCap(0, cap));
        Assert.False(MediaSetupRules.ExceedsCap(1000, cap));   // == cap is still OK
        Assert.True(MediaSetupRules.ExceedsCap(1001, cap));    // one byte past it is too much
        Assert.False(MediaSetupRules.ExceedsCap(999999, 0));   // zero/negative = no cap
        Assert.False(MediaSetupRules.ExceedsCap(999999, -1));
    }

    [Theory]
    [InlineData(0, 100, 0f)]
    [InlineData(50, 100, 0.5f)]
    [InlineData(100, 100, 1f)]
    [InlineData(150, 100, 1f)]     // clamped, never > 1
    [InlineData(10, 0, 0f)]        // unknown total -> 0, no divide-by-zero
    [InlineData(10, -5, 0f)]
    public void Progress_fraction_is_clamped_and_never_divides_by_zero(long received, long total, float expected)
    {
        Assert.Equal(expected, MediaSetupRules.ProgressFraction(received, total), 3);
    }

    [Fact]
    public void Progress_fraction_is_never_nan_or_infinity()
    {
        var f = MediaSetupRules.ProgressFraction(long.MaxValue, 1);
        Assert.False(float.IsNaN(f));
        Assert.False(float.IsInfinity(f));
        Assert.Equal(1f, f);
    }

    [Theory]
    [InlineData(0, "")]
    [InlineData(-1, "")]
    [InlineData(29_029_444, "(28 MB)")]
    [InlineData(41_166_968, "(40 MB)")]
    [InlineData(41_963_064, "(41 MB)")]
    [InlineData(23_575_744, "(23 MB)")]
    [InlineData(42_917_472, "(41 MB)")]
    [InlineData(1, "(1 MB)")]      // rounds up so it never reads "(0 MB)"
    public void Size_label_is_whole_rounded_up_megabytes(long bytes, string expected)
    {
        Assert.Equal(expected, MediaSetupRules.SizeLabel(bytes));
    }

    // ---- installed test ----------------------------------------------------------------------

    [Fact]
    public void Installed_requires_the_payload_and_a_matching_trust_marker()
    {
        var pinned = new string('a', 64);
        var match = new MediaSetupRules.InstalledFacts(true, pinned, pinned);
        Assert.True(match.IsInstalled);

        // Case-insensitive digest comparison (a marker written with upper case still counts).
        var upper = new MediaSetupRules.InstalledFacts(true, pinned.ToUpperInvariant(), pinned);
        Assert.True(upper.IsInstalled);

        // No payload -> not installed even with a marker.
        Assert.False(new MediaSetupRules.InstalledFacts(false, pinned, pinned).IsInstalled);
        // Marker missing -> not installed.
        Assert.False(new MediaSetupRules.InstalledFacts(true, null, pinned).IsInstalled);
        Assert.False(new MediaSetupRules.InstalledFacts(true, "", pinned).IsInstalled);
        // Marker disagrees with the pin -> not installed (the file is stale/foreign).
        Assert.False(new MediaSetupRules.InstalledFacts(true, new string('b', 64), pinned).IsInstalled);
        // No pin -> not installed.
        Assert.False(new MediaSetupRules.InstalledFacts(true, pinned, null).IsInstalled);
    }

    // ---- setup row / panel visibility --------------------------------------------------------

    private static MediaComponentPlan.Decision NeededDownloadable() => new(
        MediaComponentPlan.Component.YtDlp, Needed: true, NeededForRadio: false,
        MediaComponentPlan.FindPin(MediaComponentPlan.Component.YtDlp, "windows"), null);

    private static MediaComponentPlan.Decision DistroSupplied() => new(
        MediaComponentPlan.Component.Mpv, Needed: true, NeededForRadio: false, Pin: null,
        "distro-provided libmpv.so.2, not downloaded");

    [Fact]
    public void Row_shows_when_needed_not_installed_and_not_dismissed()
    {
        Assert.True(MediaSetupRules.ShouldShowRow(NeededDownloadable(), installed: false, dismissed: false));
    }

    [Fact]
    public void Row_hides_when_installed_or_dismissed()
    {
        Assert.False(MediaSetupRules.ShouldShowRow(NeededDownloadable(), installed: true, dismissed: false));
        Assert.False(MediaSetupRules.ShouldShowRow(NeededDownloadable(), installed: false, dismissed: true));
        Assert.False(MediaSetupRules.ShouldShowRow(NeededDownloadable(), installed: true, dismissed: true));
    }

    [Fact]
    public void Distro_supplied_component_still_shows_an_informational_row_until_dismissed()
    {
        // Linux native mpv: needed (the distro supplies it), no download. It is shown as an info
        // row ("install libmpv via your distro") until the user dismisses it.
        Assert.True(MediaSetupRules.ShouldShowRow(DistroSupplied(), installed: false, dismissed: false));
        Assert.False(MediaSetupRules.ShouldShowRow(DistroSupplied(), installed: false, dismissed: true));
    }

    [Fact]
    public void A_component_the_platform_does_not_need_never_shows_a_row()
    {
        var notNeeded = new MediaComponentPlan.Decision(
            MediaComponentPlan.Component.Mpv, Needed: false, NeededForRadio: false, Pin: null, null);
        Assert.False(MediaSetupRules.ShouldShowRow(notNeeded, installed: false, dismissed: false));
    }

    [Fact]
    public void Panel_shows_when_any_row_shows_and_hides_when_all_are_done_or_dismissed()
    {
        var rows = new List<(MediaComponentPlan.Decision, bool, bool)>
        {
            (NeededDownloadable(), false, false),
        };
        Assert.True(MediaSetupRules.ShouldShowPanel(rows));

        // Installed -> no row -> no panel.
        var installedRows = new List<(MediaComponentPlan.Decision, bool, bool)>
        {
            (NeededDownloadable(), true, false),
        };
        Assert.False(MediaSetupRules.ShouldShowPanel(installedRows));

        // Dismissed -> no row -> no panel.
        var dismissedRows = new List<(MediaComponentPlan.Decision, bool, bool)>
        {
            (NeededDownloadable(), false, true),
        };
        Assert.False(MediaSetupRules.ShouldShowPanel(dismissedRows));

        // One still-missing component keeps the panel up.
        var mixed = new List<(MediaComponentPlan.Decision, bool, bool)>
        {
            (NeededDownloadable(), true, false),
            (DistroSupplied(), false, false),
        };
        Assert.True(MediaSetupRules.ShouldShowPanel(mixed));

        Assert.False(MediaSetupRules.ShouldShowPanel(null!));
        Assert.False(MediaSetupRules.ShouldShowPanel(new List<(MediaComponentPlan.Decision, bool, bool)>()));
    }

    [Fact]
    public void Unknown_platform_plans_no_rows_so_the_setup_panel_stays_hidden()
    {
        // A probe that throws degrades to Unknown (MediaPlatformProbe.Compute). Unknown plans
        // nothing, so there is no setup panel — the same "nothing to download" outcome as a
        // native-Windows process for the radio stream, which needs no component anywhere.
        Assert.Empty(MediaComponentPlan.Plan(MediaComponentPlan.Platform.Unknown));

        var rows = new List<(MediaComponentPlan.Decision, bool, bool)>();
        foreach (var decision in MediaComponentPlan.Plan(MediaComponentPlan.Platform.Unknown))
            rows.Add((decision, false, false));
        Assert.False(MediaSetupRules.ShouldShowPanel(rows));
    }

    [Fact]
    public void Each_platform_plan_shows_the_rows_it_should_on_a_fresh_install()
    {
        // Windows native: three downloadable rows (mpv, yt-dlp, deno) on a fresh install.
        var win = MediaComponentPlan.Plan(MediaComponentPlan.Platform.WindowsNative)
            .Select(d => (d, false, false)).ToList();
        Assert.True(MediaSetupRules.ShouldShowPanel(win));
        Assert.All(win, r => Assert.True(r.Item1.Pin is not null));

        // Wine: same three rows (yt-dlp is the native Linux cell, still a download).
        var wine = MediaComponentPlan.Plan(MediaComponentPlan.Platform.WindowsUnderWine)
            .Select(d => (d, false, false)).ToList();
        Assert.True(MediaSetupRules.ShouldShowPanel(wine));

        // Linux native: mpv is a distro info row (no Pin), yt-dlp + deno are downloads.
        var linux = MediaComponentPlan.Plan(MediaComponentPlan.Platform.LinuxNative)
            .Select(d => (d, false, false)).ToList();
        Assert.True(MediaSetupRules.ShouldShowPanel(linux));
        var mpvRow = linux.Single(r => r.Item1.Component == MediaComponentPlan.Component.Mpv);
        Assert.Null(mpvRow.Item1.Pin);
        Assert.True(MediaSetupRules.ShouldShowRow(mpvRow.Item1, installed: false, dismissed: false));
    }

    [Fact]
    public void Every_failure_kind_has_english_copy_and_none_is_empty()
    {
        foreach (var kind in Enum.GetValues<MediaSetupRules.FailureKind>())
        {
            var copy = MediaSetupRules.FailureCopy(kind);
            if (kind == MediaSetupRules.FailureKind.None)
                Assert.Equal("", copy);
            else
                Assert.False(string.IsNullOrWhiteSpace(copy), $"{kind} has no copy");
        }

        Assert.Contains("checksum", MediaSetupRules.FailureCopy(MediaSetupRules.FailureKind.Checksum));
        Assert.Contains("larger than expected", MediaSetupRules.FailureCopy(MediaSetupRules.FailureKind.CapExceeded));
        Assert.Contains("connection", MediaSetupRules.FailureCopy(MediaSetupRules.FailureKind.NoSource));
    }

    [Fact]
    public void Purpose_display_name_and_distro_copy_are_non_empty_for_every_component()
    {
        foreach (var c in Enum.GetValues<MediaComponentPlan.Component>())
        {
            Assert.False(string.IsNullOrWhiteSpace(MediaSetupRules.Purpose(c)));
            Assert.False(string.IsNullOrWhiteSpace(MediaSetupRules.DisplayName(c)));
        }
        Assert.Equal("install libmpv via your distro", MediaSetupRules.DistroSuppliedCopy);
    }
}
