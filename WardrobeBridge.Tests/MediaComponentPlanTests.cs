using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// Pins the pure media-dependency planning layer: platform classification (the Wine decision
/// table), the per-platform plan, the component catalogue's completeness, and the invariant that
/// radio never needs a download. All inputs are injected — no host OS is consulted.
/// </summary>
public class MediaComponentPlanTests
{
    private static readonly string[] NoEnv = [];

    // ---- Wine decision table: Classify ------------------------------------------------------

    [Fact]
    public void Linux_process_is_linux_native_even_if_wine_flags_are_set()
    {
        // A real Linux process is never Windows-under-Wine; the Wine probes are noise here.
        var probe = new MediaComponentPlan.Probe(
            IsLinux: true, WineGetVersion: true, WineUnixSpawn: true,
            WineRegistryKey: true, WineDriveRoot: true, ["WINEPREFIX"]);
        Assert.Equal(MediaComponentPlan.Platform.LinuxNative, MediaComponentPlan.Classify(probe));
    }

    [Fact]
    public void Wine_get_version_export_means_windows_under_wine()
    {
        var probe = new MediaComponentPlan.Probe(
            IsLinux: false, WineGetVersion: true, WineUnixSpawn: false,
            WineRegistryKey: false, WineDriveRoot: false, NoEnv);
        Assert.Equal(MediaComponentPlan.Platform.WindowsUnderWine, MediaComponentPlan.Classify(probe));
    }

    [Fact]
    public void Unix_spawn_export_means_windows_under_wine_even_when_version_is_hidden()
    {
        // XIVLauncher Wine can hide wine_get_version; __wine_unix_spawnvp still betrays it.
        var probe = new MediaComponentPlan.Probe(
            IsLinux: false, WineGetVersion: false, WineUnixSpawn: true,
            WineRegistryKey: false, WineDriveRoot: false, NoEnv);
        Assert.Equal(MediaComponentPlan.Platform.WindowsUnderWine, MediaComponentPlan.Classify(probe));
    }

    [Fact]
    public void No_exports_but_a_wine_registry_key_is_the_fallback_signal()
    {
        var probe = new MediaComponentPlan.Probe(
            IsLinux: false, WineGetVersion: false, WineUnixSpawn: false,
            WineRegistryKey: true, WineDriveRoot: false, NoEnv);
        Assert.Equal(MediaComponentPlan.Platform.WindowsUnderWine, MediaComponentPlan.Classify(probe));
    }

    [Fact]
    public void No_exports_but_a_z_drive_root_is_the_fallback_signal()
    {
        var probe = new MediaComponentPlan.Probe(
            IsLinux: false, WineGetVersion: false, WineUnixSpawn: false,
            WineRegistryKey: false, WineDriveRoot: true, NoEnv);
        Assert.Equal(MediaComponentPlan.Platform.WindowsUnderWine, MediaComponentPlan.Classify(probe));
    }

    [Fact]
    public void No_exports_but_a_wine_env_name_is_the_fallback_signal()
    {
        var probe = new MediaComponentPlan.Probe(
            IsLinux: false, WineGetVersion: false, WineUnixSpawn: false,
            WineRegistryKey: false, WineDriveRoot: false, ["WINEPREFIX"]);
        Assert.Equal(MediaComponentPlan.Platform.WindowsUnderWine, MediaComponentPlan.Classify(probe));
    }

    [Fact]
    public void Wine_env_matching_is_case_insensitive_and_ignores_other_names()
    {
        Assert.True(MediaComponentPlan.IsWineEnvironmentName("wineprefix"));
        Assert.True(MediaComponentPlan.IsWineEnvironmentName("WinEdEbUg"));
        Assert.False(MediaComponentPlan.IsWineEnvironmentName("PATH"));
        Assert.False(MediaComponentPlan.IsWineEnvironmentName(null));
        Assert.False(MediaComponentPlan.IsWineEnvironmentName(string.Empty));

        var probe = new MediaComponentPlan.Probe(false, false, false, false, false, ["PATH", "HOME"]);
        Assert.Equal(MediaComponentPlan.Platform.WindowsNative, MediaComponentPlan.Classify(probe));
    }

    [Fact]
    public void Nothing_says_wine_and_nothing_says_linux_is_native_windows()
    {
        Assert.Equal(MediaComponentPlan.Platform.WindowsNative,
            MediaComponentPlan.Classify(MediaComponentPlan.Probe.Empty));
    }

    // ---- Plan per platform -----------------------------------------------------------------

    [Fact]
    public void Windows_native_plan_downloads_all_three_from_the_windows_cells()
    {
        var plan = MediaComponentPlan.Plan(MediaComponentPlan.Platform.WindowsNative);

        Assert.Equal(3, plan.Count);
        Assert.All(plan, d => Assert.True(d.Needed));
        Assert.All(plan, d => Assert.NotNull(d.Pin));

        var mpv = plan.Single(d => d.Component == MediaComponentPlan.Component.Mpv);
        Assert.EndsWith(".7z -> libmpv-2.dll", mpv.Pin!.Asset);
        Assert.Contains("zhongfly/mpv-winbuild", mpv.Pin.Url);

        var yt = plan.Single(d => d.Component == MediaComponentPlan.Component.YtDlp);
        Assert.Equal("yt-dlp.exe", yt.Pin!.Asset);
        Assert.Contains("/2026.10.26/yt-dlp.exe", yt.Pin.Url);

        var deno = plan.Single(d => d.Component == MediaComponentPlan.Component.Deno);
        Assert.Contains("windows-msvc", deno.Pin!.Asset);
    }

    [Fact]
    public void Wine_plan_uses_the_native_linux_yt_dlp_and_windows_mpv_and_deno()
    {
        var plan = MediaComponentPlan.Plan(MediaComponentPlan.Platform.WindowsUnderWine);

        Assert.Equal(3, plan.Count);

        // yt-dlp under Wine: the native Linux build (yt-dlp.exe can SIGFPE under Wine).
        var yt = plan.Single(d => d.Component == MediaComponentPlan.Component.YtDlp);
        Assert.StartsWith("yt-dlp_linux", yt.Pin!.Asset, StringComparison.Ordinal);
        Assert.Contains("/2026.10.26/yt-dlp_linux", yt.Pin.Url);
        Assert.DoesNotContain(".exe", yt.Pin.Url);

        // mpv and deno stay Windows cells: Wine runs Windows libraries fine.
        var mpv = plan.Single(d => d.Component == MediaComponentPlan.Component.Mpv);
        Assert.Contains("mpv-winbuild", mpv.Pin!.Url);

        var deno = plan.Single(d => d.Component == MediaComponentPlan.Component.Deno);
        Assert.Contains("windows-msvc", deno.Pin!.Asset);
    }

    [Fact]
    public void Linux_native_plan_does_not_download_mpv_but_does_download_yt_dlp_and_deno()
    {
        var plan = MediaComponentPlan.Plan(MediaComponentPlan.Platform.LinuxNative);
        Assert.Equal(3, plan.Count);

        // mpv is distro-provided: needed, but NOT downloaded (no Pin).
        var mpv = plan.Single(d => d.Component == MediaComponentPlan.Component.Mpv);
        Assert.True(mpv.Needed);
        Assert.Null(mpv.Pin);
        Assert.NotNull(mpv.Reason);

        var yt = plan.Single(d => d.Component == MediaComponentPlan.Component.YtDlp);
        Assert.StartsWith("yt-dlp_linux", yt.Pin!.Asset, StringComparison.Ordinal);

        var deno = plan.Single(d => d.Component == MediaComponentPlan.Component.Deno);
        Assert.Contains("linux-gnu", deno.Pin!.Asset);
    }

    [Fact]
    public void Unknown_platform_plans_nothing()
    {
        Assert.Empty(MediaComponentPlan.Plan(MediaComponentPlan.Platform.Unknown));
    }

    // ---- Radio needs nothing (invariant) ---------------------------------------------------

    [Fact]
    public void No_component_is_ever_needed_for_radio()
    {
        foreach (var component in Enum.GetValues<MediaComponentPlan.Component>())
            Assert.False(MediaComponentPlan.NeededForRadio(component));

        foreach (var platform in Enum.GetValues<MediaComponentPlan.Platform>())
        {
            foreach (var decision in MediaComponentPlan.Plan(platform))
                Assert.False(decision.NeededForRadio);
        }
    }

    [Fact]
    public void Radio_has_no_download_in_its_own_pure_core()
    {
        // RadioCore holds the station/problem constants; its presence is the zero-download radio
        // story. If a component plan ever needed to touch radio, this cross-check would fail.
        Assert.False(string.IsNullOrEmpty(RadioCore.StreamUrl));
        foreach (var platform in Enum.GetValues<MediaComponentPlan.Platform>())
        {
            Assert.DoesNotContain(
                MediaComponentPlan.Plan(platform),
                d => d.NeededForRadio);
        }
    }

    // ---- Pin immutability / catalogue completeness -----------------------------------------

    [Fact]
    public void Every_component_has_a_cell_for_each_os_family()
    {
        foreach (var component in Enum.GetValues<MediaComponentPlan.Component>())
        {
            Assert.NotNull(MediaComponentPlan.FindPin(component, "windows"));
            Assert.NotNull(MediaComponentPlan.FindPin(component, "linux"));
        }
    }

    [Fact]
    public void Every_catalogue_entry_is_self_consistent()
    {
        foreach (var pin in MediaComponentPlan.Catalog)
        {
            // A downloadable cell (non-empty URL) must name an asset and carry a positive size
            // and a 64-char lowercase hex digest; an unverified cell is allowed to be null/0 but
            // must say TODO in its verification string so it cannot pass as verified.
            if (pin.Url.Length > 0)
            {
                Assert.False(string.IsNullOrWhiteSpace(pin.Asset));
                var unverified = pin.Sha256 is null || pin.SizeBytes == 0;
                if (unverified)
                {
                    Assert.Contains("UNVERIFIED", pin.Verification, StringComparison.Ordinal);
                    Assert.Contains("TODO", pin.Asset + pin.Verification, StringComparison.Ordinal);
                }
                else
                {
                    Assert.Equal(64, pin.Sha256!.Length);
                    Assert.True(pin.SizeBytes > 0);
                }
            }
        }
    }

    [Fact]
    public void Verified_pins_carry_the_known_upstream_digests()
    {
        // The three Windows pins are verified from upstream (signed sums / release sha256.txt).
        var mpv = MediaComponentPlan.FindPin(MediaComponentPlan.Component.Mpv, "windows")!;
        Assert.Equal("8b61f89716f31a6a1a3c85dc9a16bd7c57c77062b843af8cc8b78f6b5912d2e9", mpv.Sha256);
        Assert.Equal(29_029_444, mpv.SizeBytes);

        var yt = MediaComponentPlan.FindPin(MediaComponentPlan.Component.YtDlp, "windows")!;
        Assert.Equal("f5389d3698ecde4ef06f4e6b1ce0294fe9ac1396228c8990b8d3416d6d177a7d", yt.Sha256);
        Assert.Equal(23_575_744, yt.SizeBytes);

        var deno = MediaComponentPlan.FindPin(MediaComponentPlan.Component.Deno, "windows")!;
        Assert.Equal("cba84b26e0df5ae7f74fc66b86a95b866872a86292ebd84fa1e959927edd93bf", deno.Sha256);
        Assert.Equal(42_917_472, deno.SizeBytes);

        // yt-dlp_linux: digest from the same signed sums; size measured 2027-01-02 from the
        // 2026.10.26 release asset list (a real ELF executable).
        var ytLinux = MediaComponentPlan.FindPin(MediaComponentPlan.Component.YtDlp, "linux")!;
        Assert.Equal("767ba9dce7052aa196f8b12652f433d76de128ba168966fa84b6394d5e6c6795", ytLinux.Sha256);
        Assert.Equal(41_166_968, ytLinux.SizeBytes);

        // deno Linux zip: digest from the release .sha256sum asset, size from the release list.
        var denoLinux = MediaComponentPlan.FindPin(MediaComponentPlan.Component.Deno, "linux")!;
        Assert.Equal("e890975bc2549807bbcc0b584ffafda72cc7c93349dd99c80483dd784f6c4609", denoLinux.Sha256);
        Assert.Equal(41_963_064, denoLinux.SizeBytes);
        Assert.Contains("368bca08999e02c6911b8f248167b582276b1f547db5712b6e736d7eda1dbda7", denoLinux.Verification);
    }

    [Fact]
    public void Every_downloadable_cell_is_fully_pinned_now_that_the_linux_cells_are_measured()
    {
        // No cell may still be TODO/UNVERIFIED: every downloadable asset has a real size and a
        // 64-char digest. A regression here means a pin went back to "guess it".
        foreach (var pin in MediaComponentPlan.Catalog)
        {
            if (pin.Url.Length == 0)
                continue; // distro-provided mpv — not a download
            Assert.True(pin.SizeBytes > 0, $"{pin.Component}/{pin.Platform} has no size");
            Assert.NotNull(pin.Sha256);
            Assert.Equal(64, pin.Sha256!.Length);
            Assert.DoesNotContain("UNVERIFIED", pin.Asset, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Mpv_windows_pin_leads_with_the_byte_identical_mirror_because_upstream_rotates()
    {
        // zhongfly/mpv-winbuild keeps ~30 days of builds: by 2027-01-02 the pinned upstream URL
        // was 404 while AetherPhone's mirror still served the same bytes. Sources must therefore
        // try the mirror first, then the canonical upstream.
        var mpv = MediaComponentPlan.FindPin(MediaComponentPlan.Component.Mpv, "windows")!;
        Assert.NotNull(mpv.Mirrors);
        var sources = mpv.Sources;
        Assert.True(sources.Count >= 2);
        Assert.Contains("media.aetherphone.net", sources[0]);
        Assert.Contains("zhongfly/mpv-winbuild", sources[^1]);

        // The canonical Url is unchanged (the old tests assert on it), only the ordering changes.
        Assert.Contains("zhongfly/mpv-winbuild", mpv.Url);
    }

    [Fact]
    public void A_cell_with_no_mirrors_reports_its_url_as_its_only_source()
    {
        var yt = MediaComponentPlan.FindPin(MediaComponentPlan.Component.YtDlp, "windows")!;
        Assert.Single(yt.Sources);
        Assert.Equal(yt.Url, yt.Sources[0]);

        var distroMpv = MediaComponentPlan.FindPin(MediaComponentPlan.Component.Mpv, "linux")!;
        Assert.Empty(distroMpv.Sources);
    }

    [Fact]
    public void Every_archive_cell_carries_the_extracted_payload_digest()
    {
        // Archives get a second-line check: the extracted payload must match its own pinned
        // digest (the same value recorded in Verification). Direct downloads carry the payload
        // digest as the download digest itself, so PayloadSha256 may stay null there.
        var mpv = MediaComponentPlan.FindPin(MediaComponentPlan.Component.Mpv, "windows")!;
        Assert.Equal("0c05c3ae5f54563dcd69bed60c69d4baa0a5c19f95a044c5c4c0a253197be41f", mpv.PayloadSha256);
        Assert.Contains(mpv.PayloadSha256!, mpv.Verification);

        var denoWin = MediaComponentPlan.FindPin(MediaComponentPlan.Component.Deno, "windows")!;
        Assert.Equal("924397800533d3eb0ed0c889b20ad70e18b970d93acd8135bc043f425e528266", denoWin.PayloadSha256);
        Assert.Contains(denoWin.PayloadSha256!, denoWin.Verification);

        var denoLinux = MediaComponentPlan.FindPin(MediaComponentPlan.Component.Deno, "linux")!;
        Assert.Equal("368bca08999e02c6911b8f248167b582276b1f547db5712b6e736d7eda1dbda7", denoLinux.PayloadSha256);
        Assert.Contains(denoLinux.PayloadSha256!, denoLinux.Verification);
    }

    [Fact]
    public void Linux_mpv_cell_is_not_a_download()
    {
        var pin = MediaComponentPlan.FindPin(MediaComponentPlan.Component.Mpv, "linux")!;
        Assert.Equal(string.Empty, pin.Url);
        Assert.Null(pin.Sha256);
    }

    [Fact]
    public void Plan_from_probe_matches_plan_from_classified_platform()
    {
        var probe = new MediaComponentPlan.Probe(
            IsLinux: false, WineGetVersion: false, WineUnixSpawn: true,
            WineRegistryKey: false, WineDriveRoot: false, NoEnv);

        var fromProbe = MediaComponentPlan.Plan(probe);
        var fromPlatform = MediaComponentPlan.Plan(MediaComponentPlan.Classify(probe));

        Assert.Equal(fromPlatform.Count, fromProbe.Count);
        for (var i = 0; i < fromProbe.Count; i++)
            Assert.Equal(fromPlatform[i], fromProbe[i]);
    }
}
