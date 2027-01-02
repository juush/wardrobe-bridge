using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Dalamud.Plugin.Services;

namespace WardrobeBridge.Security;

/// <summary>One yt-dlp resolution request. Paths are in the plugin process's own path space
/// (Windows-form under Wine / native Windows; POSIX on native Linux); each runner converts them
/// for the process it launches. <see cref="OutputFile"/> is where <c>--print-to-file</c> appends
/// the six field lines; <see cref="StderrFile"/> is the Wine runner's stderr redirect target.</summary>
internal sealed record YtDlpInvocation(
    string ExecutablePath,
    string OutputFile,
    string StderrFile,
    string Url,
    TimeSpan Timeout,
    IReadOnlyList<string>? Flags = null,
    IReadOnlyList<string>? Fields = null);

/// <summary>What a runner produced. <see cref="Started"/> is false when the process could not be
/// launched at all (missing export, spawn refused); <see cref="Output"/> is the text of the
/// --print-to-file output; <see cref="StderrTail"/> is the trailing stderr for logs and error
/// classification; <see cref="TimedOut"/> is set when the runner killed a hung yt-dlp.</summary>
internal sealed record YtDlpResult(bool Started, bool TimedOut, int ExitCode, string Output, string StderrTail)
{
    public static YtDlpResult NotStarted(string reason)
        => new(false, false, -1, string.Empty, reason);
}

/// <summary>Spaws yt-dlp on the current host. Three implementations: the shared process runner
/// (Windows native <c>yt-dlp.exe</c>, and native-Linux ELF) and the Wine runner (the native ELF
/// through ntdll's <c>__wine_unix_spawnvp</c>). All behind this one interface; the resolver
/// fakes it in tests by construction (tests do not link this file).</summary>
internal interface IYtDlpRunner
{
    /// <summary>True when this runner can launch anything on this host at all.</summary>
    bool Available { get; }

    Task<YtDlpResult> RunAsync(YtDlpInvocation invocation, CancellationToken ct);
}

/// <summary>The yt-dlp command line shared by every runner: audio-only selector, no JS runtime
/// (verified: Deno is NOT needed for Twitch), skip the download, and six --print-to-file fields
/// written to the output file. The URL is passed after <c>--</c> so a pasted link can never be
/// read as an option.
///
/// The YouTube music path passes its own <paramref name="flags"/> and
/// <paramref name="fields"/> (see <see cref="YtMusicPlan.Command"/>: no --no-js-runtime, a
/// different selector and field list) — the argv shape is otherwise identical, so one
/// command-line builder serves both sources.</summary>
internal static class YtDlpCommandLine
{
    /// <summary>The fixed flags before the print fields (the Twitch set).</summary>
    public static readonly IReadOnlyList<string> BaseFlags =
    [
        "--no-js-runtime",
        "--no-warnings",
        "--skip-download",
        "--no-playlist",
        "-f", TwitchPlaybackPlan.AudioSelector,
    ];

    /// <summary>Build the argv for one resolution. <paramref name="executable"/> is the path of
    /// the yt-dlp binary in the target process's own path space; <paramref name="outputFile"/>
    /// the same for the --print-to-file target. The default flag/field set is the Twitch one;
    /// a YouTube resolve passes <see cref="YtMusicPlan.BaseFlags"/> / <see cref="YtMusicPlan.Fields"/>.</summary>
    public static List<string> Build(string executable, string outputFile, string url,
        IReadOnlyList<string>? flags = null, IReadOnlyList<string>? fields = null)
    {
        var args = new List<string> { executable };
        args.AddRange(flags ?? BaseFlags);
        foreach (var field in fields ?? TwitchPrintParse.Fields)
        {
            args.Add("--print-to-file");
            args.Add(field);
            args.Add(outputFile);
        }
        args.Add("--");
        args.Add(url);
        return args;
    }
}

/// <summary>Launches yt-dlp as a child PROCESS (native Windows / native Linux). Stdout is unused
/// because the field output goes through --print-to-file; stderr is captured for the log and the
/// error classification. A timeout or cancellation kills the process tree.</summary>
internal sealed class ProcessYtDlpRunner : IYtDlpRunner
{
    public bool Available => true;

    public async Task<YtDlpResult> RunAsync(YtDlpInvocation invocation, CancellationToken ct)
    {
        if (!File.Exists(invocation.ExecutablePath))
            return YtDlpResult.NotStarted($"yt-dlp not found at {invocation.ExecutablePath}");

        var argv = YtDlpCommandLine.Build(invocation.ExecutablePath, invocation.OutputFile, invocation.Url, invocation.Flags, invocation.Fields);
        var psi = new ProcessStartInfo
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

        Process? process = null;
        try
        {
            process = Process.Start(psi);
        }
        catch (Exception e)
        {
            return YtDlpResult.NotStarted($"spawn failed: {e.Message}");
        }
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
            KillQuietly(process);
            try { await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
        }

        string stderr = "";
        try { stderr = await stderrTask.ConfigureAwait(false); } catch { }
        try { await stdoutTask.ConfigureAwait(false); } catch { }

        var output = ReadAndDelete(invocation.OutputFile);
        return new YtDlpResult(true, timedOut, timedOut ? -1 : SafeExitCode(process),
            output, Tail(stderr));
    }

    private static int SafeExitCode(Process p)
    {
        try { return p.ExitCode; } catch { return -1; }
    }

    private static void KillQuietly(Process p)
    {
        try
        {
            if (!p.HasExited) p.Kill(entireProcessTree: true);
        }
        catch { /* already gone */ }
    }

    /// <summary>Read the --print-to-file output if it exists, then delete it (the next resolve
    /// uses a fresh path anyway).</summary>
    internal static string ReadAndDelete(string path)
    {
        try
        {
            if (!File.Exists(path)) return string.Empty;
            var text = File.ReadAllText(path, Encoding.UTF8);
            try { File.Delete(path); } catch { }
            return text;
        }
        catch { return string.Empty; }
    }

    internal static string Tail(string? text, int limit = 1200)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var t = text!.Trim();
        return t.Length <= limit ? t : t[^limit..];
    }
}

/// <summary>
/// Launches the native Linux yt-dlp ELF from inside a Wine/Proton process through ntdll's
/// <c>__wine_unix_spawnvp</c> bridge. spawnvp inherits fds (no pipes), which is why the output
/// comes from <c>--print-to-file</c> and stderr is redirected to a temp FILE by a tiny
/// <c>/bin/sh</c> wrapper; the argv after the wrapper is positional (<c>"$@"</c>), never
/// interpolated into script text, so a pasted URL with shell metacharacters is inert.
///
/// The wait is bounded by <c>/usr/bin/timeout</c> when present (the spawn call itself blocks
/// until exit and offers no handle to kill). When the ntdll export is absent (a real Windows
/// host, or a Wine build that hides it) <see cref="Available"/> is false and the resolver
/// degrades to <see cref="TwitchError.YtDlpMissing"/>.
/// </summary>
internal sealed unsafe class WineUnixYtDlpRunner : IYtDlpRunner
{
    private static readonly string[] TimeoutCandidates = [@"Z:\usr\bin\timeout", "/usr/bin/timeout"];

    public bool Available => WineUnixSpawn.Available;

    public Task<YtDlpResult> RunAsync(YtDlpInvocation invocation, CancellationToken ct)
    {
        if (!WineUnixSpawn.Available)
            return Task.FromResult(YtDlpResult.NotStarted("wine unix spawn bridge unavailable"));

        if (!WineUnixPath.TryToUnix(invocation.ExecutablePath, out var exeUnix))
            return Task.FromResult(YtDlpResult.NotStarted("no wine mapping for the yt-dlp path"));

        if (!WineUnixPath.TryToUnix(invocation.OutputFile, out var outUnix))
            return Task.FromResult(YtDlpResult.NotStarted("no wine mapping for the output file"));

        if (!WineUnixPath.TryToUnix(invocation.StderrFile, out var errUnix))
            return Task.FromResult(YtDlpResult.NotStarted("no wine mapping for the stderr file"));

        var ytdlp = YtDlpCommandLine.Build(exeUnix, outUnix, invocation.Url, invocation.Flags, invocation.Fields);
        var timeout = FindTimeout();

        // /usr/bin/timeout [--kill-after] <secs> /bin/sh -c 'err="$1"; shift; exec "$@" >/dev/null 2>"$err"' sh <errFile> <ytdlp...>
        // stdout goes to /dev/null and stderr to the temp file: spawnvp has no pipes, so this
        // is the only way to capture either. The script is a fixed string with positional
        // args, so a URL carrying shell metacharacters is never interpreted.
        const string script = "err=\"$1\"; shift; exec \"$@\" >/dev/null 2>\"$err\"";
        var argv = new List<string>();
        if (timeout is not null)
        {
            argv.Add(timeout);
            argv.Add("--kill-after=3");
            argv.Add($"{Math.Max(1, (int)Math.Ceiling(invocation.Timeout.TotalSeconds))}s");
        }
        argv.Add("/bin/sh");
        argv.Add("-c");
        argv.Add(script);
        argv.Add("sh");       // $0
        argv.Add(errUnix);    // $1
        argv.AddRange(ytdlp);

        return Task.Run(() =>
        {
            try
            {
                var code = WineUnixSpawn.SpawnAndWait(argv);
                var timedOut = timeout is not null && (code == 124 || code == 137);
                var stderr = ProcessYtDlpRunner.Tail(ReadText(errUnix));
                var output = ProcessYtDlpRunner.ReadAndDelete(invocation.OutputFile);
                TryDelete(errUnix);
                return new YtDlpResult(code is not null, timedOut,
                    code ?? -1, output, stderr);
            }
            catch (Exception e)
            {
                return YtDlpResult.NotStarted($"spawn failed: {e.Message}");
            }
        }, ct);
    }

    private static string? FindTimeout()
    {
        foreach (var candidate in TimeoutCandidates)
        {
            try { if (File.Exists(candidate)) return candidate == TimeoutCandidates[0] ? "/usr/bin/timeout" : candidate; }
            catch { /* a drive that doesn't exist */ }
        }
        return null;
    }

    private static string ReadText(string unixPath)
    {
        // We read through the Windows path space (the same file under Z:), because this process
        // is a Windows process and cannot open "/usr/..." directly.
        try
        {
            if (WineUnixPath.TryToWindows(unixPath, out var windowsPath) && File.Exists(windowsPath))
                return File.ReadAllText(windowsPath, Encoding.UTF8);
        }
        catch { }
        return string.Empty;
    }

    private static void TryDelete(string unixPath)
    {
        try
        {
            if (WineUnixPath.TryToWindows(unixPath, out var windowsPath) && File.Exists(windowsPath))
                File.Delete(windowsPath);
        }
        catch { }
    }
}

/// <summary>The ntdll <c>__wine_unix_spawnvp</c> bridge. <c>NTSYSAPI NTSTATUS WINAPI
/// __wine_unix_spawnvp(const char *const argv[], int wait)</c>; wait=1 blocks until the child
/// exits and returns its exit code (or -1 on error). The argv array must be NULL-terminated.</summary>
internal static unsafe class WineUnixSpawn
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr GetModuleHandleW(string moduleName);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
    private static extern IntPtr GetProcAddress(IntPtr module, string procName);

    /// <summary>Resolved once; null when not a Windows process or the export is absent.</summary>
    private static readonly IntPtr SpawnPointer = Resolve();

    public static bool Available => SpawnPointer != IntPtr.Zero;

    private static IntPtr Resolve()
    {
        try
        {
            if (!OperatingSystem.IsWindows()) return IntPtr.Zero;
            var ntdll = GetModuleHandleW("ntdll.dll");
            if (ntdll == IntPtr.Zero) return IntPtr.Zero;
            return GetProcAddress(ntdll, "__wine_unix_spawnvp");
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    /// <summary>Run <paramref name="args"/> (argv, argv[0] = program) and wait for exit. Returns
    /// the child's exit code, or null when the bridge is unavailable or the spawn failed.</summary>
    public static int? SpawnAndWait(IReadOnlyList<string> args)
    {
        var fn = SpawnPointer;
        if (fn == IntPtr.Zero || args.Count == 0) return null;

        var pointers = new IntPtr[args.Count + 1];
        try
        {
            for (var i = 0; i < args.Count; i++)
            {
                var bytes = Encoding.UTF8.GetBytes(args[i] + "\0");
                var block = Marshal.AllocHGlobal(bytes.Length);
                Marshal.Copy(bytes, 0, block, bytes.Length);
                pointers[i] = block;
            }

            fixed (IntPtr* argv = pointers)
            {
                return ((delegate* unmanaged[Cdecl]<IntPtr*, int, int>)fn)(argv, 1);
            }
        }
        finally
        {
            for (var i = 0; i < args.Count; i++)
            {
                if (pointers[i] != IntPtr.Zero) Marshal.FreeHGlobal(pointers[i]);
            }
        }
    }
}

/// <summary>Path conversion between the Windows path space a Wine process sees and the Linux
/// path space the native yt-dlp child needs. Uses kernel32's <c>wine_get_unix_file_name</c> when
/// present, else the default <c>Z:\</c> root mapping, and the mirror <c>wine_get_dos_file_name</c>
/// for reading a unix path back through the Windows API.</summary>
internal static unsafe class WineUnixPath
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr GetModuleHandleW(string moduleName);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
    private static extern IntPtr GetProcAddress(IntPtr module, string procName);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetProcessHeap();

    [DllImport("kernel32.dll")]
    private static extern bool HeapFree(IntPtr heap, uint flags, IntPtr memory);

    private static readonly IntPtr ToUnixFn = Resolve("wine_get_unix_file_name");
    private static readonly IntPtr ToWindowsFn = Resolve("wine_get_dos_file_name");

    private static IntPtr Resolve(string export)
    {
        try
        {
            if (!OperatingSystem.IsWindows()) return IntPtr.Zero;
            var kernel32 = GetModuleHandleW("kernel32.dll");
            return kernel32 == IntPtr.Zero ? IntPtr.Zero : GetProcAddress(kernel32, export);
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    /// <summary>Convert a Windows path (e.g. <c>Z:\mnt\…</c>) to the Linux path the native child
    /// uses. Tries kernel32's converter, then the Z:\ root mapping.</summary>
    public static bool TryToUnix(string windowsPath, out string unixPath)
    {
        unixPath = string.Empty;
        if (string.IsNullOrEmpty(windowsPath)) return false;

        if (ToUnixFn != IntPtr.Zero)
        {
            try
            {
                char* text;
                fixed (char* path = windowsPath)
                {
                    text = ((delegate* unmanaged[Cdecl]<char*, char*>)ToUnixFn)(path);
                }
                if (text != null)
                {
                    try
                    {
                        var converted = new string(text);
                        if (converted.StartsWith('/'))
                        {
                            unixPath = converted;
                            return true;
                        }
                    }
                    finally
                    {
                        _ = HeapFree(GetProcessHeap(), 0, (IntPtr)text);
                    }
                }
            }
            catch { }
        }

        if (windowsPath.Length >= 3 && windowsPath[1] == ':' && windowsPath[2] is '\\' or '/'
            && char.ToUpperInvariant(windowsPath[0]) == 'Z')
        {
            unixPath = "/" + windowsPath[3..].Replace('\\', '/');
            return true;
        }
        return false;
    }

    /// <summary>Convert a Linux path back to the Windows path this process can open (for reading
    /// yt-dlp's stderr temp file). Tries kernel32's converter, then the Z:\ root mapping.</summary>
    public static bool TryToWindows(string unixPath, out string windowsPath)
    {
        windowsPath = string.Empty;
        if (string.IsNullOrEmpty(unixPath) || unixPath[0] != '/') return false;

        if (ToWindowsFn != IntPtr.Zero)
        {
            try
            {
                var bytes = Encoding.UTF8.GetBytes(unixPath + '\0');
                char* text;
                fixed (byte* p = bytes)
                    text = ((delegate* unmanaged[Cdecl]<byte*, char*>)ToWindowsFn)(p);
                if (text != null)
                {
                    try
                    {
                        var converted = new string(text);
                        if (converted.Length > 0)
                        {
                            windowsPath = converted;
                            return true;
                        }
                    }
                    finally
                    {
                        _ = HeapFree(GetProcessHeap(), 0, (IntPtr)text);
                    }
                }
            }
            catch { }
        }

        windowsPath = @"Z:\" + unixPath[1..].Replace('/', '\\');
        return true;
    }
}

/// <summary>Temporary-file paths for one resolution (unique per call so a stale output from a
/// previous attempt can never be read back as this attempt's result). Lives under
/// <c>&lt;configDir&gt;/mediadeps/twitch-tmp/</c> beside the other media components.</summary>
internal sealed class TwitchTempFiles
{
    private readonly string _dir;

    public TwitchTempFiles(string configDir)
    {
        var root = Path.Combine(configDir, MediaSetupRules.InstallFolder, TwitchCore.TempFolder);
        try { Directory.CreateDirectory(root); } catch { }
        _dir = root;
    }

    public string NewPath(string prefix, string extension = ".txt")
    {
        var name = $"{prefix}-{Guid.NewGuid():N}{extension}";
        return Path.Combine(_dir, name);
    }

    public string Dir => _dir;
}

/// <summary>Where the resolver's output came from. <see cref="Ran"/> false means yt-dlp never
/// started (bridge missing, path unmappable, spawn threw); <see cref="Error"/> already carries the
/// matching taxonomy value so callers only branch on the error.</summary>
internal sealed record TwitchResolveOutcome(TwitchResolved? Resolved, TwitchError Error, bool Ran, bool TimedOut, string StderrTail)
{
    public bool Ok => Resolved is { IsUsable: true } && Error == TwitchError.None;
}

/// <summary>
/// Runs the pinned yt-dlp against ONE pasted Twitch link and turns its <c>--print-to-file</c>
/// output into a <see cref="TwitchResolved"/> plus a <see cref="TwitchError"/> on failure.
///
/// The impure half of the Twitch Overture feature: it picks the platform's yt-dlp payload (same
/// rules the installer uses: Windows native → yt-dlp.exe, Linux native and Wine/Proton →
/// yt-dlp_linux), decides which runner can actually launch it HERE (<see cref="WineUnixSpawn"/>
/// needs the ntdll bridge; without it the resolver degrades to <see cref="TwitchError.YtDlpMissing"/>
/// rather than pretending the component is usable), and reads the trust marker so a
/// swapped/tampered binary is treated as missing.
///
/// No unit tests link this file (tests never reference the game assemblies): the runners and the
/// process spawn are host plumbing; the decision tables they feed are pinned in
/// <see cref="TwitchPlaybackPlan"/> / <see cref="TwitchPrintParse"/> instead.
/// </summary>
internal sealed class TwitchResolver
{
    /// <summary>One resolution is a single HTTP request to Twitch through yt-dlp; 30 s is the
    /// same ceiling AetherPhone uses and long enough for a slow extractor page.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    private readonly string _configDir;
    private readonly IYtDlpRunner _nativeRunner;
    private readonly IYtDlpRunner _wineRunner;
    private readonly MediaComponentPlan.Platform _platform;
    private readonly TimeSpan _timeout;
    private readonly TwitchTempFiles _temp;

    /// <summary>Default construction: probe the platform, build both runners (only one is ever
    /// used per host), temp files under the config dir's mediadeps folder.</summary>
    public TwitchResolver(string configDir)
        : this(configDir, MediaPlatformProbe.Current, new ProcessYtDlpRunner(), new WineUnixYtDlpRunner(),
            DefaultTimeout)
    {
    }

    /// <summary>Testable seam: every host fact injected. The plugin uses the ctor above; a
    /// future harness could inject a fake runner (no tests link this file today).</summary>
    public TwitchResolver(
        string configDir,
        MediaComponentPlan.Platform platform,
        IYtDlpRunner nativeRunner,
        IYtDlpRunner wineRunner,
        TimeSpan timeout)
    {
        _configDir = configDir;
        _platform = platform;
        _nativeRunner = nativeRunner;
        _wineRunner = wineRunner;
        _timeout = timeout;
        _temp = new TwitchTempFiles(configDir);
    }

    /// <summary>The platform this resolver was built for.</summary>
    public MediaComponentPlan.Platform Platform => _platform;

    /// <summary>Where the yt-dlp payload lives for this platform (null when the catalogue has no
    /// cell for it, e.g. an unknown platform).</summary>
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
                if (File.Exists(markerPath))
                    marker = File.ReadAllText(markerPath).Trim();
                var facts = new MediaSetupRules.InstalledFacts(payloadExists, marker, PinDigest(pin));
                if (!facts.IsInstalled) return false;
            }
            catch
            {
                return false;
            }

            return RunnerFor(_platform).Available;
        }
    }

    /// <summary>Resolve one parsed target. Never throws: a link that cannot be resolved comes back
    /// with the matching <see cref="TwitchError"/> and the stderr tail for the log. A
    /// <see cref="TwitchTarget.LinkKind.NotTwitch"/> input is rejected before any process runs.</summary>
    public async Task<TwitchResolveOutcome> ResolveAsync(TwitchTarget target, CancellationToken ct)
    {
        if (target.Kind == TwitchTarget.LinkKind.NotTwitch)
            return new TwitchResolveOutcome(null, TwitchError.NotTwitchUrl, false, false, string.Empty);

        var OUT = await RunYtDlpAsync(target.NormalizedUrl, null, null, ct).ConfigureAwait(false);
        if (!OUT.Started)
            return new TwitchResolveOutcome(null, OUT.NotStartedError, false, false, OUT.StderrTail);
        if (OUT.TimedOut)
            return new TwitchResolveOutcome(null, TwitchError.ExtractorBroken, true, true,
                string.IsNullOrEmpty(OUT.StderrTail) ? "yt-dlp timed out" : OUT.StderrTail);

        var parsed = TwitchPrintParse.Parse(OUT.Output);
        if (OUT.ExitCode != 0 || parsed is null || !parsed.IsUsable)
        {
            // yt-dlp exits 1 and writes no output file on failure: the stderr text is the only
            // evidence of WHY. Classify it into the taxonomy rather than guessing from the exit
            // code (1 = offline / private / extractor, all different copy in the UI).
            var error = TwitchPlaybackPlan.ClassifyStderr(OUT.StderrTail);
            return new TwitchResolveOutcome(null, error, true, false, OUT.StderrTail);
        }

        return new TwitchResolveOutcome(parsed, TwitchError.None, true, false, OUT.StderrTail);
    }

    /// <summary>The shared yt-dlp spawn for every source: honours the install/trust/runner gates,
    /// writes the print output to a fresh temp file and returns the raw result. A null
    /// <paramref name="flags"/>/<paramref name="fields"/> uses the Twitch command line; the
    /// YouTube music resolver passes <see cref="YtMusicPlan.BaseFlags"/> / <see cref="YtMusicPlan.Fields"/>.
    /// When any gate fails, <see cref="RawOutcome.Started"/> is false and the caller maps it to
    /// its own taxonomy (Twitch: YtDlpMissing).</summary>
    internal async Task<RawOutcome> RunYtDlpAsync(string url, IReadOnlyList<string>? flags,
        IReadOnlyList<string>? fields, CancellationToken ct)
    {
        var pin = PinFor(_platform);
        var exe = ExpectedExecutablePath;
        var runner = RunnerFor(_platform);
        if (pin is null || exe is null)
            return RawOutcome.FailedToStart("no yt-dlp pin for this platform");

        if (!runner.Available)
            return RawOutcome.FailedToStart("yt-dlp runner unavailable on this host");

        if (!IsInstalled)
            return RawOutcome.FailedToStart("yt-dlp is not installed (or failed its trust check)");

        var outputFile = _temp.NewPath("resolve-out");
        var stderrFile = _temp.NewPath("resolve-err");
        var invocation = new YtDlpInvocation(exe, outputFile, stderrFile, url, _timeout, flags, fields);

        try
        {
            var result = await runner.RunAsync(invocation, ct).ConfigureAwait(false);
            if (!result.Started)
            {
                Cleanup(outputFile, stderrFile);
                return RawOutcome.FailedToStart(result.StderrTail);
            }
            // The runner already read-and-deleted the output file; nothing else to clean.
            Cleanup(outputFile, stderrFile);
            return new RawOutcome(true, result.TimedOut, result.ExitCode, result.Output, result.StderrTail);
        }
        catch (OperationCanceledException)
        {
            Cleanup(outputFile, stderrFile);
            throw;
        }
        catch (Exception e)
        {
            // The runner threw (not a yt-dlp failure): report it as a broken resolver with the
            // exception text as the stderr tail, the same shape the Twitch path has always used.
            Cleanup(outputFile, stderrFile);
            return new RawOutcome(true, false, 1, string.Empty, "resolver threw: " + e.Message);
        }
    }

    /// <summary>The raw yt-dlp run outcome: <see cref="Started"/> false means a gate refused
    /// (not installed / no runner); <see cref="Output"/> is the --print text; the stderr tail is
    /// for the caller's error classifier.</summary>
    internal sealed record RawOutcome(
        bool Started, bool TimedOut, int ExitCode, string Output, string StderrTail)
    {
        public static RawOutcome FailedToStart(string reason) => new(false, false, -1, string.Empty, reason);

        /// <summary>The install-gate error code the Twitch resolver reports for a not-started run.</summary>
        public TwitchError NotStartedError => TwitchError.YtDlpMissing;
    }

    /// <summary>The YouTube music resolver: one parsed <see cref="YtLink"/> → a
    /// <see cref="YtMusicResolveOutcome"/> carrying the <see cref="YtTrackResolved"/> facts and a
    /// <see cref="YtError"/> on failure. Same pinned yt-dlp, same Wine/native runners, same
    /// --print-to-file temp shape; only the command line (<see cref="YtMusicPlan.Command"/>) and
    /// the parse (read the seven-line output) differ. Never throws; a cancelled run rethrows
    /// like the Twitch resolver.</summary>
    public async Task<YtMusicResolveOutcome> ResolveYoutubeAsync(string normalizedUrl, CancellationToken ct)
    {
        var cmd = YtMusicPlan.Command();
        var raw = await RunYtDlpAsync(normalizedUrl, cmd.Flags, cmd.Fields, ct).ConfigureAwait(false);
        if (!raw.Started)
            return new YtMusicResolveOutcome(null, YtError.YtDlpMissing, false, false, raw.StderrTail);
        if (raw.TimedOut)
            return new YtMusicResolveOutcome(null, YtError.ExtractorBroken, true, true,
                string.IsNullOrEmpty(raw.StderrTail) ? "yt-dlp timed out" : raw.StderrTail);

        var parsed = YtMusicPlan.Parse(raw.Output);
        if (raw.ExitCode != 0 || parsed is null || !parsed.IsUsable)
        {
            var error = YtMusicPlan.ClassifyStderr(raw.StderrTail);
            return new YtMusicResolveOutcome(null, error, true, false, raw.StderrTail);
        }
        return new YtMusicResolveOutcome(parsed, YtError.None, true, false, raw.StderrTail);
    }

    /// <summary>The digest a trust marker must carry: always the pin's DOWNLOAD digest
    /// (<c>Sha256</c>) — the installer writes the marker with that same value, and for an
    /// archive component (mpv) it is the ARCHIVE's digest, never the extracted payload's
    /// (<c>PayloadSha256</c>, which the installer verifies separately during extraction).
    /// Direct downloads (yt-dlp) have no payload digest, so the two coincide there.</summary>
    private static string? PinDigest(in MediaComponentPlan.Pin pin) => pin.Sha256;

    private static MediaComponentPlan.Pin? PinFor(MediaComponentPlan.Platform platform)
    {
        if (platform == MediaComponentPlan.Platform.Unknown) return null;
        var family = MediaComponentPlan.OsFamily(MediaComponentPlan.Component.YtDlp, platform);
        return MediaComponentPlan.FindPin(MediaComponentPlan.Component.YtDlp, family);
    }

    private IYtDlpRunner RunnerFor(MediaComponentPlan.Platform platform) => platform switch
    {
        MediaComponentPlan.Platform.WindowsUnderWine => _wineRunner,
        MediaComponentPlan.Platform.LinuxNative => _nativeRunner,
        MediaComponentPlan.Platform.WindowsNative => _nativeRunner,
        _ => new UnavailableYtDlpRunner(),
    };

    private static void Cleanup(string outputFile, string stderrFile)
    {
        try { if (File.Exists(outputFile)) File.Delete(outputFile); } catch { }
        try { if (File.Exists(stderrFile)) File.Delete(stderrFile); } catch { }
    }

    /// <summary>The "no runner" cell: unknown platform, or a Windows process whose host cannot
    /// launch a child (no Wine bridge). Reports Available=false so the resolver degrades to
    /// <see cref="TwitchError.YtDlpMissing"/> instead of throwing at spawn time.</summary>
    private sealed class UnavailableYtDlpRunner : IYtDlpRunner
    {
        public bool Available => false;

        public Task<YtDlpResult> RunAsync(YtDlpInvocation invocation, CancellationToken ct)
            => Task.FromResult(YtDlpResult.NotStarted("no yt-dlp runner for this host"));
    }
}
