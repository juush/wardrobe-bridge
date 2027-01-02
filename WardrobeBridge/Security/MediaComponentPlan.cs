namespace WardrobeBridge.Security;

/// <summary>
/// The one question a runtime-downloaded media component has to answer before anything is
/// fetched: <em>which pinned artefact do I need on THIS machine?</em>
///
/// Everything here is PURE. The impure probes (loading ntdll, reading the registry, reading
/// environment variables) are NOT in this file — a real-feature task feeds their raw results
/// into <see cref="Probe"/> and calls <see cref="Classify"/>/<see cref="Plan"/>. The tests
/// exercise the decision table with injected probes, so they never depend on the machine they
/// run on (our dev box is Linux with the game under Wine; CI may be Windows).
///
/// The radio story is part of the contract: the tablet's Radio app is a managed MP3 decoder over
/// plain HTTP (see <see cref="RadioCore"/> / <c>Radio/RadioFrames.cs</c>) and needs NOTHING
/// downloaded on any platform. <see cref="NeededForRadio"/> is false for every component, and the
/// tests pin that so a future feature cannot quietly turn radio into a download.
/// </summary>
public static class MediaComponentPlan
{
    /// <summary>The three runtime-downloaded components. mpv renders, yt-dlp resolves a page link
    /// to a stream, deno is the JavaScript runtime yt-dlp uses for site checks.</summary>
    public enum Component
    {
        Mpv,
        YtDlp,
        Deno,
    }

    /// <summary>Where the game process actually is. A Wine process sees itself as Windows, so
    /// the Wine split is carried here rather than inferred from the OS name.</summary>
    public enum Platform
    {
        Unknown,
        WindowsNative,
        WindowsUnderWine,
        LinuxNative,
    }

    /// <summary>Raw probe inputs, supplied by the impure detector. All of these are things the
    /// detector can read without a download: an ntdll export, a registry key, an env var.</summary>
    /// <param name="IsLinux">True only for a real Linux process
    /// (<c>RuntimeInformation.IsOSPlatform(OSPlatform.Linux)</c>). Under Wine the process sees
    /// itself as Windows, so this stays false there.</param>
    /// <param name="WineGetVersion">The ntdll <c>wine_get_version</c> export resolved.
    /// AetherPhone's authoritative Wine signal — but XIVLauncher Wine can hide it, so a false
    /// here is not proof of native Windows.</param>
    /// <param name="WineUnixSpawn">The ntdll <c>__wine_unix_spawnvp</c> export resolved. Present
    /// even when <c>wine_get_version</c> is hidden, and it is what a native-child launch needs.</param>
    /// <param name="WineRegistryKey">An <c>HKCU\Software\Wine</c> or <c>HKLM\Software\Wine</c> key
    /// exists in the prefix registry (verified present in our Proton prefix).</param>
    /// <param name="WineDriveRoot">The <c>Z:\</c> root exists, the default mapping of the Linux
    /// root under Wine.</param>
    /// <param name="EnvironmentMarkers">Environment variable NAMES that only exist inside a Wine
    /// prefix (WINEPREFIX, WINEARCH, WINEDEBUG, …). Pass the names that were PRESENT.</param>
    public readonly record struct Probe(
        bool IsLinux,
        bool WineGetVersion,
        bool WineUnixSpawn,
        bool WineRegistryKey,
        bool WineDriveRoot,
        IReadOnlyList<string> EnvironmentMarkers)
    {
        /// <summary>A probe that reports nothing — the "cannot tell" cell for the tests.</summary>
        public static Probe Empty { get; } =
            new(false, false, false, false, false, Array.Empty<string>());
    }

    /// <summary>A Wine-only environment variable NAME this codebase accepts as a fallback
    /// signal. Compared case-insensitively (Windows variable names are not case-sensitive).</summary>
    public static bool IsWineEnvironmentName(string? name)
    {
        if (string.IsNullOrEmpty(name))
            return false;
        return name.Equals("WINEPREFIX", StringComparison.OrdinalIgnoreCase)
            || name.Equals("WINEARCH", StringComparison.OrdinalIgnoreCase)
            || name.Equals("WINEDEBUG", StringComparison.OrdinalIgnoreCase)
            || name.Equals("WINELOADER", StringComparison.OrdinalIgnoreCase)
            || name.Equals("WINEDLLOVERRIDES", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The pure classifier over a probe. Real Linux short-circuits first — a real Linux
    /// process is never "Windows under Wine". Then the PRIMARY signal (the ntdll exports), then
    /// the FALLBACK (prefix registry key / <c>Z:\</c> root / Wine env names).</summary>
    public static Platform Classify(in Probe probe)
    {
        if (probe.IsLinux)
            return Platform.LinuxNative;

        // PRIMARY: the ntdll exports. Either one means Wine is driving the process.
        if (probe.WineGetVersion || probe.WineUnixSpawn)
            return Platform.WindowsUnderWine;

        // FALLBACK: no export, but the prefix still betrays it.
        if (probe.WineRegistryKey || probe.WineDriveRoot || HasWineEnv(probe.EnvironmentMarkers))
            return Platform.WindowsUnderWine;

        // Nothing says Wine and nothing says Linux: a native Windows process.
        return Platform.WindowsNative;
    }

    private static bool HasWineEnv(IReadOnlyList<string>? markers)
    {
        if (markers is null)
            return false;
        for (var i = 0; i < markers.Count; i++)
        {
            if (IsWineEnvironmentName(markers[i]))
                return true;
        }
        return false;
    }

    /// <summary>One pinned artefact for one component on one platform cell: the asset name,
    /// where it comes from, and how it is verified. <see cref="Sha256"/> is the expected digest
    /// of the downloaded payload, <see cref="SizeBytes"/> its exact size in bytes — verified from
    /// an upstream source, never guessed. A cell whose digest is not yet verified upstream carries
    /// a null digest + 0 size (TODO in the doc) rather than an invented value. A cell that is not
    /// downloaded at all (distro-provided mpv — <see cref="Needed"/> false) carries empty
    /// <see cref="Url"/>.</summary>
    /// <param name="Platform">The OS family this artefact belongs to ("windows" or "linux") —
    /// the cell key, not the Wine split. The Wine split is applied in <see cref="Plan(Platform)"/>
    /// because yt-dlp chooses the LINUX artefact under Wine even though the OS is Windows.</param>
    /// <param name="Mirrors">Alternative URLs that serve the SAME bytes as <see cref="Url"/>, tried
    /// BEFORE it. Needed because upstream runtimes rotate their release assets: the pinned
    /// zhongfly/mpv-winbuild build was already gone from GitHub when the downloader was written
    /// (2027-01-02), while a byte-identical mirror stayed up. Empty for cells that are served
    /// directly. Every mirror must carry the same <see cref="Sha256"/> or it is rejected.</param>
    /// <param name="PayloadSha256">For an archive cell: the SHA-256 of the payload AFTER extraction
    /// (<see cref="Asset"/>'s right-hand name), verified separately from the archive digest so a
    /// corrupt extraction is caught. Null for direct downloads (the download's digest is the
    /// payload's digest) and for the non-download distro mpv cell.</param>
    public sealed record Pin(
        Component Component,
        string Platform,
        string Asset,
        string Url,
        long SizeBytes,
        string? Sha256,
        string Verification,
        IReadOnlyList<string>? Mirrors = null,
        string? PayloadSha256 = null)
    {
        /// <summary>Every URL that may serve this pin, in the order the downloader should try:
        /// the mirrors first, then the canonical upstream. A mirror is only ever a transport
        /// choice — the bytes are checked against <see cref="Sha256"/> like any other source.</summary>
        public IReadOnlyList<string> Sources
        {
            get
            {
                if (Mirrors is not { Count: > 0 })
                    return string.IsNullOrEmpty(Url) ? Array.Empty<string>() : [Url];
                var list = new List<string>(Mirrors.Count + 1);
                for (var i = 0; i < Mirrors.Count; i++)
                    if (!string.IsNullOrEmpty(Mirrors[i])) list.Add(Mirrors[i]);
                if (!string.IsNullOrEmpty(Url)) list.Add(Url);
                return list;
            }
        }
    }

    /// <summary>One component's decision for the queried platform.</summary>
    /// <param name="Needed">True when this component must exist for the feature to work here.</param>
    /// <param name="NeededForRadio">Always false: radio never needs a component.</param>
    /// <param name="Pin">The pinned artefact to fetch, or null when nothing is downloaded.</param>
    public sealed record Decision(
        Component Component,
        bool Needed,
        bool NeededForRadio,
        Pin? Pin,
        string? Reason);

    // ---------------------------------------------------------------------------------------
    // Pinned catalogue (data). Verified values come from an upstream source; the rest are
    // marked TODO (null digest / 0 size) with an UNVERIFIED note in
    // docs/dependency-components.md. A missing cell fails the pin tests on purpose.
    // ---------------------------------------------------------------------------------------

    /// <summary>yt-dlp release tag the pins follow (matches AetherPhone's pin; 2026.11.23 and
    /// later break YouTube resolution — see the note in docs/dependency-components.md).</summary>
    public const string YtDlpVersion = "2026.10.26";

    /// <summary>deno release tag the pins follow.</summary>
    public const string DenoVersion = "v2.9.8";

    /// <summary>The mpv build the Windows pin follows.</summary>
    public const string MpvVersion = "2026-11-02-a687796d9d";

    /// <summary>When the Linux-side cells and the mpv mirror were measured (2027-01-02).</summary>
    public const string MeasuredOn = "2027-01-02";

    // yt-dlp 2026.10.26 — Windows exe. Digest from that release's signed SHA2-256SUMS; the size
    // is AetherPhone's measured value for the same asset. Re-verified against the GitHub release
    // asset list 2027-01-02 (size 23_575_744, digest identical).
    internal static readonly Pin YtDlpWindows = new(
        Component.YtDlp, "windows", "yt-dlp.exe",
        $"https://github.com/yt-dlp/yt-dlp/releases/download/{YtDlpVersion}/yt-dlp.exe",
        23_575_744, "f5389d3698ecde4ef06f4e6b1ce0294fe9ac1396228c8990b8d3416d6d177a7d",
        "SHA2-256SUMS (signed by the yt-dlp key)");

    // Under Wine yt-dlp.exe can die on start with SIGFPE (AetherPhone documents it for 2026.10.26
    // as well), so the Wine cell uses the NATIVE Linux build launched through Wine's unix-spawn
    // bridge (__wine_unix_spawnvp), chmod +x first. Digest from the same signed SHA2-256SUMS;
    // size measured from the 2026.10.26 release asset list 2027-01-02 (41,166,968 B; a real ELF
    // executable, verified by magic). Both OS-family yt-dlp cells are now fully pinned.
    internal static readonly Pin YtDlpLinux = new(
        Component.YtDlp, "linux", "yt-dlp_linux",
        $"https://github.com/yt-dlp/yt-dlp/releases/download/{YtDlpVersion}/yt-dlp_linux",
        41_166_968, "767ba9dce7052aa196f8b12652f433d76de128ba168966fa84b6394d5e6c6795",
        "SHA2-256SUMS (signed by the yt-dlp key); size measured " + MeasuredOn
        + " from the 2026.10.26 release asset list");

    // libmpv — Windows asset is zhongfly/mpv-winbuild's .7z, extracted to libmpv-2.dll. Both
    // archive and extracted-DLL size+digest are the AetherPhone 2026-11-03 measurements; the
    // extracted DLL digest was re-verified by extracting the mirrored archive 2027-01-02.
    // zhongfly/mpv-winbuild keeps about 30 days of builds, so the pinned upstream URL was already
    // 404 on 2027-01-02; AetherPhone's byte-identical mirror leads the source list, and the
    // extractor still verifies the pinned SHA-256 so a mirror cannot substitute bytes.
    internal static readonly Pin MpvWindows = new(
        Component.Mpv, "windows",
        "mpv-dev-lgpl-x86_64-20261102-git-a687796d9d.7z -> libmpv-2.dll",
        "https://github.com/zhongfly/mpv-winbuild/releases/download/2026-11-02-a687796d9d/mpv-dev-lgpl-x86_64-20261102-git-a687796d9d.7z",
        29_029_444, "8b61f89716f31a6a1a3c85dc9a16bd7c57c77062b843af8cc8b78f6b5912d2e9",
        "release sha256.txt + GitHub asset digest; libmpv-2.dll SHA-256 "
        + "0c05c3ae5f54563dcd69bed60c69d4baa0a5c19f95a044c5c4c0a253197be41f",
        Mirrors: ["https://media.aetherphone.net/guides/deps/mogcast/mpv/2026-11-02-a687796d9d/mpv-dev-lgpl-x86_64-20261102-git-a687796d9d.7z"],
        PayloadSha256: "0c05c3ae5f54563dcd69bed60c69d4baa0a5c19f95a044c5c4c0a253197be41f");

    // Linux mpv: no bundled download — the distro's libmpv.so.2 is used. Empty URL means "not a
    // download" and the decision's Pin is null.
    internal static readonly Pin MpvLinux = new(
        Component.Mpv, "linux", "libmpv.so.2 (distro)",
        string.Empty,
        0, null,
        "distro package, not downloaded");

    // deno — Windows asset is denoland/deno's x86_64-pc-windows-msvc zip, extracted to deno.exe.
    // Re-verified against the v2.9.8 release asset list 2027-01-02: size 42_917_472, digest
    // identical, inner deno.exe 98_081_568 B with the pinned digest.
    internal static readonly Pin DenoWindows = new(
        Component.Deno, "windows", "deno-x86_64-pc-windows-msvc.zip -> deno.exe",
        $"https://github.com/denoland/deno/releases/download/{DenoVersion}/deno-x86_64-pc-windows-msvc.zip",
        42_917_472, "cba84b26e0df5ae7f74fc66b86a95b866872a86292ebd84fa1e959927edd93bf",
        "release .sha256sum + GitHub asset digest; deno.exe SHA-256 "
        + "924397800533d3eb0ed0c889b20ad70e18b970d93acd8135bc043f425e528266",
        PayloadSha256: "924397800533d3eb0ed0c889b20ad70e18b970d93acd8135bc043f425e528266");

    // deno — Linux asset is denoland/deno's x86_64-unknown-linux-gnu zip, extracted to `deno`.
    // Measured 2027-01-02 from the v2.9.8 release: zip 41,963,064 B with digest from the
    // release's deno-x86_64-unknown-linux-gnu.zip.sha256sum asset, and the inner `deno` binary
    // 96,055,992 B with its own digest (extracted here). The Linux cell is now fully pinned.
    internal static readonly Pin DenoLinux = new(
        Component.Deno, "linux", "deno-x86_64-unknown-linux-gnu.zip -> deno",
        $"https://github.com/denoland/deno/releases/download/{DenoVersion}/deno-x86_64-unknown-linux-gnu.zip",
        41_963_064, "e890975bc2549807bbcc0b584ffafda72cc7c93349dd99c80483dd784f6c4609",
        "release deno-x86_64-unknown-linux-gnu.zip.sha256sum; deno SHA-256 "
        + "368bca08999e02c6911b8f248167b582276b1f547db5712b6e736d7eda1dbda7 (measured "
        + MeasuredOn + ")",
        PayloadSha256: "368bca08999e02c6911b8f248167b582276b1f547db5712b6e736d7eda1dbda7");

    /// <summary>The whole catalogue (both OS-family cells for each component). This is the one
    /// place the pins live; the tests iterate it to prove no cell is missing.</summary>
    public static IReadOnlyList<Pin> Catalog { get; } =
    [
        MpvWindows, MpvLinux,
        YtDlpWindows, YtDlpLinux,
        DenoWindows, DenoLinux,
    ];

    /// <summary>The OS family a component resolves to for a platform: Windows under Wine is
    /// WINDOWS for mpv/deno but LINUX for yt-dlp (the SIGFPE workaround).</summary>
    internal static string OsFamily(Component component, Platform platform)
    {
        if (platform == Platform.LinuxNative)
            return "linux";
        if (platform == Platform.WindowsUnderWine && component == Component.YtDlp)
            return "linux";
        return "windows";
    }

    /// <summary>Look up the catalogue pin for a component on an OS family ("windows"/"linux").</summary>
    public static Pin? FindPin(Component component, string osFamily)
    {
        for (var i = 0; i < Catalog.Count; i++)
        {
            var pin = Catalog[i];
            if (pin.Component == component && pin.Platform == osFamily)
                return pin;
        }
        return null;
    }

    /// <summary>
    /// The planning entry point: classify the probe, then plan for the resolved platform.
    /// </summary>
    public static IReadOnlyList<Decision> Plan(in Probe probe) => Plan(Classify(probe));

    /// <summary>Plan for a resolved platform: one decision per component, in the fixed order
    /// mpv → yt-dlp → deno. A decision is <c>Needed == true</c> when the component must exist
    /// here, and carries a <see cref="Pin"/> only when something is actually downloaded (the
    /// distro-provided Linux mpv is needed but not downloaded). Unknown plans nothing.</summary>
    public static IReadOnlyList<Decision> Plan(Platform platform)
    {
        if (platform == Platform.Unknown)
            return Array.Empty<Decision>();

        return
        [
            Decide(Component.Mpv, platform),
            Decide(Component.YtDlp, platform),
            Decide(Component.Deno, platform),
        ];
    }

    private static Decision Decide(Component component, Platform platform)
    {
        var pin = FindPin(component, OsFamily(component, platform));

        // A Linux mpv cell has a pin but an empty URL: needed to exist (the distro supplies it),
        // but not downloaded. Everything else with a URL is a real download.
        if (component == Component.Mpv && platform == Platform.LinuxNative)
            return new Decision(component, Needed: true, NeededForRadio: false, Pin: null,
                Reason: "distro-provided libmpv.so.2, not downloaded");

        if (pin is null)
            return new Decision(component, Needed: true, NeededForRadio: false, Pin: null,
                Reason: "missing catalogue cell");

        return new Decision(component, Needed: true, NeededForRadio: false, Pin: pin, Reason: null);
    }

    /// <summary>A component is NEVER needed for the tablet's Radio app: radio decodes MP3 in
    /// managed code over HTTP. Pinned as an invariant by the tests.</summary>
    public static bool NeededForRadio(Component component) => false;
}
