namespace WardrobeBridge.Security;

/// <summary>
/// The pure (no ImGui, no Dalamud, no IO) rules behind the runtime media-component installer:
/// where a component's payload and marker files live, how a byte count turns into a progress
/// fraction, whether a download has to stop at its cap, and whether the Radio screen's first-run
/// setup panel should be visible at all.
///
/// This file holds ONLY decisions — the impure half (the HTTP fetch, the SHA-256 stream, the
/// archive extraction, the registry/ntdll probes) lives in
/// <c>Security/MediaComponentInstaller.cs</c> / <c>Ui/RadioSetupPanel.cs</c> and calls these so
/// the tests pin the behaviour without touching the network or the host OS.
/// </summary>
public static class MediaSetupRules
{
    /// <summary>The subfolder under the plugin config directory all components live in (matches
    /// docs/dependency-components.md §3: <c>pluginConfigs/WardrobeBridge/mediadeps/…</c>).</summary>
    public const string InstallFolder = "mediadeps";

    /// <summary>Marker: the pinned version/tag that was installed, beside the payload.</summary>
    public const string VersionMarker = ".version";

    /// <summary>Marker: the digest of the payload that was verified, beside the payload. A file
    /// with a matching marker is trusted on the hot path without re-hashing.</summary>
    public const string TrustMarker = ".sha256";

    /// <summary>Prefix of yt-dlp's anti-rollback marker (<c>.highest-&lt;channel&gt;</c>), kept so
    /// a replayed older release cannot downgrade a component.</summary>
    public const string HighestTagPrefix = ".highest-";

    /// <summary>The component's folder name under <see cref="InstallFolder"/>. Stable string ids
    /// (not enum names) so the on-disk layout is spelled exactly like the design doc.</summary>
    public static string ComponentFolder(MediaComponentPlan.Component component) => component switch
    {
        MediaComponentPlan.Component.Mpv => "mpv",
        MediaComponentPlan.Component.YtDlp => "yt-dlp",
        MediaComponentPlan.Component.Deno => "deno",
        _ => "unknown",
    };

    /// <summary>The payload file name a component installs: the verified binary extracted out of
    /// the archive (or downloaded directly). The <see cref="MediaComponentPlan.Pin.Asset"/> string
    /// is "asset -> payload" for archives and just "asset" for a direct download.</summary>
    public static string PayloadName(in MediaComponentPlan.Pin pin)
    {
        var asset = pin.Asset;
        var arrow = asset.IndexOf(" -> ", StringComparison.Ordinal);
        return arrow >= 0 ? asset[(arrow + 4)..].Trim() : asset.Trim();
    }

    /// <summary>True when the pin's asset is an archive that has to be extracted (a 7z or zip);
    /// a direct download (yt-dlp.exe / yt-dlp_linux) is installed as-is.</summary>
    public static bool IsArchive(in MediaComponentPlan.Pin pin)
    {
        var asset = pin.Asset;
        return asset.EndsWith(".7z", StringComparison.OrdinalIgnoreCase)
            || asset.Contains(".7z ->", StringComparison.OrdinalIgnoreCase)
            || asset.Contains(".zip ->", StringComparison.OrdinalIgnoreCase)
            || asset.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether the payload is an executable that must be made runnable (chmod +x on
    /// Linux / Wine: yt-dlp_linux and the Linux deno binary). Windows binaries do not need it.</summary>
    public static bool NeedsExecutableBit(string payloadName) =>
        payloadName.Equals("yt-dlp_linux", StringComparison.OrdinalIgnoreCase)
        || payloadName.Equals("deno", StringComparison.OrdinalIgnoreCase);

    /// <summary>The per-component download cap in bytes: ~3× the pinned archive size, matching
    /// the design doc's "cap about 3× its current size". Enforced while streaming (a body that
    /// grows past this is aborted, not buffered). A pin with size 0 (never downloaded in practice)
    /// still gets a sane floor so the check can never divide by zero or cap at zero.</summary>
    public static long DownloadCapBytes(in MediaComponentPlan.Pin pin)
    {
        var size = pin.SizeBytes > 0 ? pin.SizeBytes : 1;
        return size * 3;
    }

    /// <summary>Decide, for a streamed byte count, whether the download must stop because it has
    /// outgrown <paramref name="capBytes"/>. Negative caps are treated as "no cap". Kept separate
    /// so the capped-reader and the tests agree on the boundary (exactly == cap is still OK).</summary>
    public static bool ExceedsCap(long receivedBytes, long capBytes) =>
        capBytes > 0 && receivedBytes > capBytes;

    /// <summary>The determinate progress fraction in 0..1 for a download: the received bytes over
    /// the expected total. A zero/unknown total reports 0 (an indeterminate bar that still never
    /// divides by zero or overshoots). Never returns NaN or Infinity.</summary>
    public static float ProgressFraction(long receivedBytes, long totalBytes)
    {
        if (totalBytes <= 0)
            return 0f;
        var f = (float)receivedBytes / totalBytes;
        if (float.IsNaN(f) || f < 0f) return 0f;
        if (f > 1f) return 1f;
        return f;
    }

    /// <summary>The user-facing size on an Install button ("(41 MB)"): the pinned byte size as a
    /// whole-megabyte number, rounding up so a 29,029,444-byte archive reads "(28 MB)" and never
    /// "(0 MB)". Pure number → string so the UI and the tests agree.</summary>
    public static string SizeLabel(long sizeBytes)
    {
        if (sizeBytes <= 0) return "";
        const long MiB = 1024 * 1024;
        var mb = (sizeBytes + MiB - 1) / MiB; // ceiling to whole MiB
        return $"({mb} MB)";
    }

    /// <summary>Whether a component is already installed for this platform: its payload exists in
    /// the component folder AND its trust marker matches the pinned digest. The impure side does
    /// the file reads; the caller passes a small facts record so the decision itself is testable.</summary>
    public readonly record struct InstalledFacts(
        bool PayloadExists,
        string? TrustMarkerDigest,
        string? PinnedDigest)
    {
        public bool IsInstalled =>
            PayloadExists
            && !string.IsNullOrEmpty(TrustMarkerDigest)
            && !string.IsNullOrEmpty(PinnedDigest)
            && string.Equals(TrustMarkerDigest, PinnedDigest, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Should a component's setup row be shown on the Radio screen's first-run panel?
    /// <c>Needed == true</c> (the plan says the platform needs it), it is NOT installed, and the
    /// user has not dismissed/declined it ("Not now") yet. A distro-provided component (Linux mpv,
    /// <c>Pin == null</c>, <c>Needed == true</c>) is shown as an informational row with no Install
    /// button — it is not "missing", it is "supplied by your distro".</summary>
    public static bool ShouldShowRow(
        MediaComponentPlan.Decision decision,
        bool installed,
        bool dismissed)
    {
        if (decision.NeededForRadio) return false; // paranoia: radio never triggers a row
        if (!decision.Needed) return false;
        if (dismissed) return false;
        return !installed;
    }

    /// <summary>Should the whole setup panel be shown on the Radio screen? Only when at least one
    /// row would be shown. The radio stream itself is never gated by this — the panel is an
    /// addition above the player, not a replacement. Takes the per-component (decision, installed,
    /// dismissed) triples so callers don't have to precompute a "does any row show" boolean.</summary>
    public static bool ShouldShowPanel(
        IReadOnlyList<(MediaComponentPlan.Decision Decision, bool Installed, bool Dismissed)> rows)
    {
        if (rows is null) return false;
        for (var i = 0; i < rows.Count; i++)
        {
            var (decision, installed, dismissed) = rows[i];
            if (ShouldShowRow(decision, installed, dismissed))
                return true;
        }
        return false;
    }

    /// <summary>The failure copy shown under a failed component (docs/dependency-components.md §5),
    /// keyed by the failure kind the installer reports. English, Wardrobe Atelier-facing.</summary>
    public enum FailureKind
    {
        None,
        Checksum,
        CapExceeded,
        NoSource,
        Extract,
        Write,
    }

    public static string FailureCopy(FailureKind kind) => kind switch
    {
        FailureKind.Checksum =>
            "The download didn't match its expected checksum and was deleted. Retry to download again.",
        FailureKind.CapExceeded =>
            "The download was larger than expected and was stopped.",
        FailureKind.NoSource =>
            "Couldn't reach the download source. Check your connection and retry.",
        FailureKind.Extract =>
            "The download couldn't be unpacked. Retry to download again.",
        FailureKind.Write =>
            "Couldn't save the file. Check the plugin folder's free space and retry.",
        _ => "",
    };

    /// <summary>The row's one-line purpose (plain language, what the component is for). Shown
    /// beside the component name on the setup panel.</summary>
    public static string Purpose(MediaComponentPlan.Component component) => component switch
    {
        MediaComponentPlan.Component.Mpv => "Plays video streams",
        MediaComponentPlan.Component.YtDlp => "Resolves song and video links to playable streams",
        MediaComponentPlan.Component.Deno => "Runs the JavaScript checks yt-dlp needs",
        _ => "",
    };

    /// <summary>The component's display name on the setup row.</summary>
    public static string DisplayName(MediaComponentPlan.Component component) => component switch
    {
        MediaComponentPlan.Component.Mpv => "libmpv video engine",
        MediaComponentPlan.Component.YtDlp => "yt-dlp link resolver",
        MediaComponentPlan.Component.Deno => "Deno JS runtime",
        _ => component.ToString(),
    };

    /// <summary>The informational row text for a distro-provided component (Linux native mpv):
    /// the user installs it themselves, there is no Install button.</summary>
    public const string DistroSuppliedCopy = "install libmpv via your distro";
}
