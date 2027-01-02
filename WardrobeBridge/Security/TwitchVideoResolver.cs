using System.Globalization;
using System.Text;

namespace WardrobeBridge.Security;

/// <summary>What the video resolve produced. <see cref="Url"/> is a DIRECT media URL (m3u8
/// playlist or a clip's mp4), never a page link: mpv is fed it with ytdl=no. Width/Height are
/// the display dimensions yt-dlp printed (used by the canvas ladder), null when unavailable.</summary>
internal sealed record TwitchVideoResolved(
    string Url,
    string? Acodec,
    string? Ext,
    double? DurationSeconds,
    string Title,
    string? Protocol,
    int? Width,
    int? Height)
{
    public bool IsUsable => !string.IsNullOrWhiteSpace(Url);
}

/// <summary>One video resolve outcome: either a resolved record or an error from the shared
/// <see cref="TwitchError"/> taxonomy plus the stderr tail for the log.</summary>
internal sealed record TwitchVideoResolveOutcome(
    TwitchVideoResolved? Resolved, TwitchError Error, bool Ran, bool TimedOut, string StderrTail)
{
    public bool Ok => Resolved is { IsUsable: true } && Error == TwitchError.None;
}

/// <summary>
/// The TV tablet's Overture Twitch VIDEO resolver: runs the pinned yt-dlp against one Twitch
/// link with the video format selector (<see cref="TwitchVideoPlan.FormatSelector"/>) and the
/// video print field list (the six audio fields plus width/height), then hands the DIRECT media
/// URL to the mpv video player.
///
/// This is deliberately self-contained: the concurrency constraint on this slice forbids editing
/// <see cref="TwitchResolver"/> (the audio resolver is being changed by another session), so the
/// runner glue is duplicated here (the process runner + the Wine ntdll
/// <c>__wine_unix_spawnvp</c> runner, the trust check and the temp-file discipline all come from
/// the shared helpers in TwitchResolver.cs: <see cref="YtDlpResult"/>,
/// <see cref="WineUnixSpawn"/>, <see cref="WineUnixPath"/>, <see cref="TwitchPrintParse.Parse"/>
/// and <see cref="TwitchPlaybackPlan.ClassifyStderr"/>). The duplication is the argv builder and
/// the small runner wrapper; the plan is to fold this into the shared resolver once the audio
/// slice lands.
///
/// No tests link this file: the process spawn is host plumbing; the decision tables are pinned
/// in <see cref="TwitchVideoPlan"/>.
/// </summary>
internal sealed class TwitchVideoResolver
{
    /// <summary>The create/load watchdog budgets from the report: init 15 s, load accept 15 s,
    /// file-loaded 45 s. The resolve itself is a single HTTP request through yt-dlp: 30 s is the
    /// ceiling AetherPhone uses.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    private readonly string _configDir;
    private readonly MediaComponentPlan.Platform _platform;
    private readonly TimeSpan _timeout;
    private readonly TwitchTempFiles _temp;
    private readonly int _maxHeight;

    public TwitchVideoResolver(string configDir, int maxHeight = TwitchVideoPlan.DefaultMaxHeight)
    {
        _configDir = configDir;
        _platform = MediaPlatformProbe.Current;
        _timeout = DefaultTimeout;
        _temp = new TwitchTempFiles(configDir);
        _maxHeight = maxHeight;
    }

    /// <summary>The platform this resolver was built for.</summary>
    public MediaComponentPlan.Platform Platform => _platform;

    /// <summary>Where the pinned yt-dlp payload lives for this platform (null when the catalogue
    /// has no cell for it).</summary>
    public string? ExpectedExecutablePath
    {
        get
        {
            var pin = PinFor(_platform);
            if (pin is null) return null;
            return Path.Combine(_configDir, MediaSetupRules.InstallFolder,
                MediaSetupRules.ComponentFolder(MediaComponentPlan.Component.YtDlp),
                MediaSetupRules.PayloadName(pin));
        }
    }

    /// <summary>True when the pinned yt-dlp payload is present AND its trust marker matches the
    /// pinned digest AND a runner exists that can start it here (a native Windows process without
    /// the Wine bridge, or a host that hides <c>__wine_unix_spawnvp</c>, is NOT runnable).</summary>
    public bool IsInstalled
    {
        get
        {
            var pin = PinFor(_platform);
            if (pin is null) return false;
            var path = ExpectedExecutablePath;
            if (path is null) return false;

            try
            {
                var payloadExists = File.Exists(path);
                string? marker = null;
                var markerPath = Path.Combine(
                    Path.Combine(_configDir, MediaSetupRules.InstallFolder,
                        MediaSetupRules.ComponentFolder(MediaComponentPlan.Component.YtDlp)),
                    MediaSetupRules.TrustMarker);
                if (File.Exists(markerPath)) marker = File.ReadAllText(markerPath).Trim();
                var facts = new MediaSetupRules.InstalledFacts(payloadExists, marker, PinDigest(pin));
                if (!facts.IsInstalled) return false;
            }
            catch
            {
                return false;
            }

            return RunnerAvailable(_platform);
        }
    }

    /// <summary>Resolve one parsed target to a direct media URL. Never throws: a link that
    /// cannot be resolved comes back with the matching <see cref="TwitchError"/> and the stderr
    /// tail for the log.</summary>
    public async Task<TwitchVideoResolveOutcome> ResolveAsync(TwitchTarget target, CancellationToken ct)
    {
        if (target.Kind == TwitchTarget.LinkKind.NotTwitch)
            return new TwitchVideoResolveOutcome(null, TwitchError.NotTwitchUrl, false, false, string.Empty);

        var pin = PinFor(_platform);
        var exe = ExpectedExecutablePath;
        var runner = RunnerKind(_platform);
        if (pin is null || exe is null)
            return new TwitchVideoResolveOutcome(null, TwitchError.YtDlpMissing, false, false,
                "no yt-dlp pin for this platform");

        if (runner == Runner.None)
            return new TwitchVideoResolveOutcome(null, TwitchError.YtDlpMissing, false, false,
                "yt-dlp runner unavailable on this host");

        if (!IsInstalled)
            return new TwitchVideoResolveOutcome(null, TwitchError.YtDlpMissing, false, false,
                "yt-dlp is not installed (or failed its trust check)");

        var outputFile = _temp.NewPath("video-out");
        var stderrFile = _temp.NewPath("video-err");
        var invocation = new YtDlpInvocation(exe, outputFile, stderrFile, target.NormalizedUrl, _timeout);

        YtDlpResult result;
        try
        {
            result = runner == Runner.Wine
                ? await RunWineAsync(invocation, ct).ConfigureAwait(false)
                : await RunProcessAsync(invocation, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Cleanup(outputFile, stderrFile);
            throw;
        }
        catch (Exception e)
        {
            Cleanup(outputFile, stderrFile);
            return new TwitchVideoResolveOutcome(null, TwitchError.ExtractorBroken, false, false,
                $"resolver threw: {e.Message}");
        }

        if (!result.Started)
        {
            Cleanup(outputFile, stderrFile);
            return new TwitchVideoResolveOutcome(null, TwitchError.YtDlpMissing, false, false, result.StderrTail);
        }

        if (result.TimedOut)
        {
            Cleanup(outputFile, stderrFile);
            return new TwitchVideoResolveOutcome(null, TwitchError.ExtractorBroken, true, true,
                string.IsNullOrEmpty(result.StderrTail) ? "yt-dlp timed out" : result.StderrTail);
        }

        var parsed = ParseVideoOutput(result.Output);
        if (result.ExitCode != 0 || parsed is null || !parsed.IsUsable)
        {
            var error = TwitchPlaybackPlan.ClassifyStderr(result.StderrTail);
            Cleanup(outputFile, stderrFile);
            return new TwitchVideoResolveOutcome(null, error, true, false, result.StderrTail);
        }

        Cleanup(outputFile, stderrFile);
        return new TwitchVideoResolveOutcome(parsed, TwitchError.None, true, false, result.StderrTail);
    }

    /// <summary>Parse the eight-field video print output: url, acodec, ext, duration, title,
    /// protocol, width, height. Tolerant like <see cref="TwitchPrintParse"/>: a title may wrap
    /// onto extra lines, so the tail (everything after the first five lines) is split into the
    /// protocol/dimensions from the END, and whatever is left is the title. Returns null when the
    /// first line (the url) is missing.</summary>
    internal static TwitchVideoResolved? ParseVideoOutput(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;

        var raw = output!.Split('\n');
        var lines = new List<string>(raw.Length);
        foreach (var line in raw) lines.Add(line.TrimEnd('\r'));
        while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1])) lines.RemoveAt(lines.Count - 1);
        if (lines.Count < 5) return null;

        var url = lines[0].Trim();
        if (url.Length == 0 || string.Equals(url, TwitchPrintParse.NotAvailable, StringComparison.OrdinalIgnoreCase))
            return null;

        var acodec = Clean(lines[1]);
        var ext = Clean(lines[2]);
        var duration = ParseDuration(lines[3]);

        // The head is fixed (url, acodec, ext, duration) and the title starts at index 4. The
        // optional tail we know about is protocol, width, height — read them from the END when
        // the shapes match, so a multi-line title stays intact.
        var protocol = (string?)null;
        int? width = null, height = null;
        var titleEnd = lines.Count;

        // Height (last line) and width (second-to-last) only when they are plausible numbers.
        if (lines.Count >= 7 && TryDimension(lines[^1], out var h) && TryDimension(lines[^2], out var w))
        {
            height = h;
            width = w;
            titleEnd = lines.Count - 2;
            // The protocol token may sit just before the width.
            if (titleEnd > 5 && TwitchPrintParse.IsProtocolToken(lines[titleEnd - 1]))
            {
                protocol = Clean(lines[titleEnd - 1]);
                titleEnd--;
            }
        }
        else if (lines.Count >= 6 && TwitchPrintParse.IsProtocolToken(lines[^1]))
        {
            protocol = Clean(lines[^1]);
            titleEnd = lines.Count - 1;
        }

        var title = JoinTitle(lines, 4, titleEnd);
        return new TwitchVideoResolved(url, acodec, ext, duration, title, protocol, width, height);
    }

    private static string? Clean(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.Length == 0) return null;
        if (string.Equals(trimmed, TwitchPrintParse.NotAvailable, StringComparison.OrdinalIgnoreCase)) return null;
        return trimmed;
    }

    private static bool TryDimension(string line, out int value)
    {
        value = 0;
        var t = line.Trim();
        if (t.Length == 0 || string.Equals(t, TwitchPrintParse.NotAvailable, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!int.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)) return false;
        if (parsed <= 0) return false;
        value = parsed;
        return true;
    }

    private static double? ParseDuration(string line)
    {
        var clean = Clean(line);
        if (clean is null) return null;
        if (!double.TryParse(clean, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)) return null;
        if (double.IsNaN(value) || double.IsInfinity(value) || value < 0) return null;
        return value;
    }

    private static string JoinTitle(List<string> lines, int start, int end)
    {
        var parts = new List<string>();
        for (var i = start; i < end && i < lines.Count; i++)
        {
            var line = lines[i].Trim();
            if (line.Length > 0) parts.Add(line);
        }
        return string.Join(" ", parts).Trim();
    }

    // ---- argv + runners (duplicated glue; see the class summary) ---------------------------

    /// <summary>The video yt-dlp argv: the video selector and the eight print fields, URL after
    /// <c>--</c> so a pasted link can never be read as an option.</summary>
    internal static List<string> BuildVideoArgv(string executable, string outputFile, string url, int maxHeight)
    {
        var args = new List<string> { executable };
        args.Add("--no-js-runtime");
        args.Add("--no-warnings");
        args.Add("--skip-download");
        args.Add("--no-playlist");
        args.Add("-f");
        args.Add(TwitchVideoPlan.FormatSelector(maxHeight));
        foreach (var field in TwitchVideoPlan.VideoFields)
        {
            args.Add("--print-to-file");
            args.Add(field);
            args.Add(outputFile);
        }
        args.Add("--");
        args.Add(url);
        return args;
    }

    private enum Runner { None, Process, Wine }

    private Runner RunnerKind(MediaComponentPlan.Platform platform) => platform switch
    {
        MediaComponentPlan.Platform.WindowsNative => Runner.Process,
        MediaComponentPlan.Platform.LinuxNative => Runner.Process,
        MediaComponentPlan.Platform.WindowsUnderWine => WineUnixSpawn.Available ? Runner.Wine : Runner.None,
        _ => Runner.None,
    };

    private bool RunnerAvailable(MediaComponentPlan.Platform platform) => RunnerKind(platform) != Runner.None;

    /// <summary>The digest a trust marker must carry: always the pin's DOWNLOAD digest
    /// (<c>Sha256</c>) — same rule as TwitchResolver and MpvSupervisor: the installer writes
    /// the marker with that value, so comparing against <c>PayloadSha256</c> would break any
    /// archive-installed component. yt-dlp is a direct download, so the two coincide.</summary>
    private static string? PinDigest(in MediaComponentPlan.Pin pin) => pin.Sha256;

    private static MediaComponentPlan.Pin? PinFor(MediaComponentPlan.Platform platform)
    {
        if (platform == MediaComponentPlan.Platform.Unknown) return null;
        var family = MediaComponentPlan.OsFamily(MediaComponentPlan.Component.YtDlp, platform);
        return MediaComponentPlan.FindPin(MediaComponentPlan.Component.YtDlp, family);
    }

    private static void Cleanup(string outputFile, string stderrFile)
    {
        try { if (File.Exists(outputFile)) File.Delete(outputFile); } catch { }
        try { if (File.Exists(stderrFile)) File.Delete(stderrFile); } catch { }
    }

    /// <summary>Native process runner (Windows native / native Linux): --print-to-file output,
    /// stderr captured for the log. A timeout kills the tree.</summary>
    private async Task<YtDlpResult> RunProcessAsync(YtDlpInvocation invocation, CancellationToken ct)
    {
        if (!File.Exists(invocation.ExecutablePath))
            return YtDlpResult.NotStarted($"yt-dlp not found at {invocation.ExecutablePath}");

        var argv = BuildVideoArgv(invocation.ExecutablePath, invocation.OutputFile, invocation.Url, _maxHeight);
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = argv[0],
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        for (var i = 1; i < argv.Count; i++) psi.ArgumentList.Add(argv[i]);

        System.Diagnostics.Process? process;
        try { process = System.Diagnostics.Process.Start(psi); }
        catch (Exception e) { return YtDlpResult.NotStarted($"spawn failed: {e.Message}"); }
        if (process is null) return YtDlpResult.NotStarted("spawn failed: process did not start");

        try { process.StandardInput.Close(); } catch { }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(invocation.Timeout);
        var stderrTask = process.StandardError.ReadToEndAsync();
        var stdoutTask = process.StandardOutput.ReadToEndAsync();

        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            timedOut = !ct.IsCancellationRequested;
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            try { await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
        }

        string stderr = "";
        try { stderr = await stderrTask.ConfigureAwait(false); } catch { }
        try { await stdoutTask.ConfigureAwait(false); } catch { }

        var output = ProcessYtDlpRunner.ReadAndDelete(invocation.OutputFile);
        int exit;
        try { exit = process.ExitCode; } catch { exit = -1; }
        return new YtDlpResult(true, timedOut, timedOut ? -1 : exit, output, ProcessYtDlpRunner.Tail(stderr));
    }

    /// <summary>Wine runner: the native Linux yt-dlp through ntdll's __wine_unix_spawnvp (the
    /// shared <see cref="WineUnixSpawn"/> bridge), stderr redirected to a temp file by a fixed
    /// <c>/bin/sh</c> wrapper, bounded by <c>timeout</c> when present.</summary>
    private async Task<YtDlpResult> RunWineAsync(YtDlpInvocation invocation, CancellationToken ct)
    {
        if (!WineUnixSpawn.Available)
            return YtDlpResult.NotStarted("wine unix spawn bridge unavailable");
        if (!WineUnixPath.TryToUnix(invocation.ExecutablePath, out var exeUnix))
            return YtDlpResult.NotStarted("no wine mapping for the yt-dlp path");
        if (!WineUnixPath.TryToUnix(invocation.OutputFile, out var outUnix))
            return YtDlpResult.NotStarted("no wine mapping for the output file");
        if (!WineUnixPath.TryToUnix(invocation.StderrFile, out var errUnix))
            return YtDlpResult.NotStarted("no wine mapping for the stderr file");

        var ytdlp = BuildVideoArgv(exeUnix, outUnix, invocation.Url, _maxHeight);
        var timeoutPath = FindTimeout();

        const string script = "err=\"$1\"; shift; exec \"$@\" >/dev/null 2>\"$err\"";
        var argv = new List<string>();
        if (timeoutPath is not null)
        {
            argv.Add(timeoutPath);
            argv.Add("--kill-after=3");
            argv.Add($"{Math.Max(1, (int)Math.Ceiling(invocation.Timeout.TotalSeconds))}s");
        }
        argv.Add("/bin/sh");
        argv.Add("-c");
        argv.Add(script);
        argv.Add("sh");
        argv.Add(errUnix);
        argv.AddRange(ytdlp);

        return await Task.Run(() =>
        {
            try
            {
                var code = WineUnixSpawn.SpawnAndWait(argv);
                var timedOut = timeoutPath is not null && (code == 124 || code == 137);
                var stderr = ProcessYtDlpRunner.Tail(ReadWineText(errUnix));
                var output = ProcessYtDlpRunner.ReadAndDelete(invocation.OutputFile);
                TryDeleteWine(errUnix);
                return new YtDlpResult(code is not null, timedOut, code ?? -1, output, stderr);
            }
            catch (Exception e)
            {
                return YtDlpResult.NotStarted($"spawn failed: {e.Message}");
            }
        }, ct);
    }

    private static readonly string[] TimeoutCandidates = [@"Z:\usr\bin\timeout", "/usr/bin/timeout"];

    private static string? FindTimeout()
    {
        foreach (var candidate in TimeoutCandidates)
        {
            try { if (File.Exists(candidate)) return candidate == TimeoutCandidates[0] ? "/usr/bin/timeout" : candidate; }
            catch { }
        }
        return null;
    }

    private static string ReadWineText(string unixPath)
    {
        try
        {
            if (WineUnixPath.TryToWindows(unixPath, out var windowsPath) && File.Exists(windowsPath))
                return File.ReadAllText(windowsPath, Encoding.UTF8);
        }
        catch { }
        return string.Empty;
    }

    private static void TryDeleteWine(string unixPath)
    {
        try
        {
            if (WineUnixPath.TryToWindows(unixPath, out var windowsPath) && File.Exists(windowsPath))
                File.Delete(windowsPath);
        }
        catch { }
    }
}
