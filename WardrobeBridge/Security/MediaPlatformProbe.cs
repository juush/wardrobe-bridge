using System.Runtime.InteropServices;
using Dalamud.Plugin.Services;

namespace WardrobeBridge.Security;

/// <summary>
/// The impure platform detector that feeds <see cref="MediaComponentPlan.Classify"/>. It asks the
/// host four cheap questions and hands the answers to the pure classifier — this file has no
/// decision logic of its own beyond the probe order documented in
/// docs/dependency-components.md §1:
///
/// <list type="number">
/// <item>real Linux: <c>RuntimeInformation.IsOSPlatform(OSPlatform.Linux)</c> (the runtime can
/// never see the Linux host from a Wine Windows process, so this is only true for a genuine
/// Linux process) — short-circuits, never "Windows under Wine";</item>
/// <item>ntdll exports <c>wine_get_version</c> then <c>__wine_unix_spawnvp</c> (primary Wine
/// signal; the spawn export survives a hidden version string);</item>
/// <item>the Wine prefix registry key <c>HKCU\Software\Wine</c> / <c>HKLM\Software\Wine</c>;</item>
/// <item>the <c>Z:\</c> drive root (Wine maps the Linux root there);</item>
/// <item>Wine-only environment variable names among the process's variables.</item>
/// </list>
///
/// Everything is guarded: a probe that throws degrades to <see cref="MediaComponentPlan.Platform.Unknown"/>
/// with one log line, never an exception into the game's frame or the plugin ctor. Unknown plans
/// no components, so nothing is downloaded and no setup row appears — the same "nothing to
/// download" outcome as a native-Windows process for the radio stream, which needs no component
/// on any platform.
///
/// The classification is computed ONCE per session, lazily on the first Radio open — <see cref="Current"/>
/// memoises it. There is no work in the plugin constructor.
/// </summary>
internal static class MediaPlatformProbe
{
    private static readonly object Gate = new();
    private static MediaComponentPlan.Platform? _cached;
    private static IPluginLog? _log;

    /// <summary>Assign the Dalamud log once (Plugin ctor). Cheap — the probe itself still runs
    /// lazily on the first <see cref="Current"/> call.</summary>
    public static void Configure(IPluginLog? log) => _log = log;

    /// <summary>The classified platform for this session, computed on the first call and cached
    /// forever after. Never throws.</summary>
    public static MediaComponentPlan.Platform Current
    {
        get
        {
            var cached = _cached;
            if (cached is { } value) return value;
            lock (Gate)
            {
                if (_cached is { } again) return again;
                var platform = Compute();
                _cached = platform;
                return platform;
            }
        }
    }

    /// <summary>Forget the cached classification. Only for tests / a deliberate re-probe: the
    /// plugin itself never calls this.</summary>
    internal static void Reset()
    {
        lock (Gate)
        {
            _cached = null;
        }
    }

    private static MediaComponentPlan.Platform Compute()
    {
        try
        {
            var probe = BuildProbe();
            var platform = MediaComponentPlan.Classify(probe);
            Log($"Atelier: media platform is {platform} "
                + $"(linux={probe.IsLinux}, wine_get_version={probe.WineGetVersion}, "
                + $"unix_spawn={probe.WineUnixSpawn}, wine_registry={probe.WineRegistryKey}, "
                + $"z_drive={probe.WineDriveRoot}, wine_env={probe.EnvironmentMarkers.Count})");
            return platform;
        }
        catch (Exception e)
        {
            Log($"Atelier: media platform probe failed ({e.GetType().Name}: {e.Message}); "
                + "treating this as native Windows");
            return MediaComponentPlan.Platform.Unknown;
        }
    }

    /// <summary>Collect the raw probe inputs and classify. The impure part: ntdll exports, the
    /// registry, the <c>Z:\</c> root, environment names. Every question is individually guarded —
    /// one that throws (a missing API on this host, a denied key) is simply "false".</summary>
    private static MediaComponentPlan.Probe BuildProbe()
    {
        var isLinux = SafeIsLinux();
        if (isLinux)
        {
            // A real Linux process is never Windows-under-Wine; the Wine probes are noise here.
            return new MediaComponentPlan.Probe(true, false, false, false, false, Array.Empty<string>());
        }

        bool wineGetVersion, wineUnixSpawn;
        try
        {
            (wineGetVersion, wineUnixSpawn) = NtdllExports();
        }
        catch
        {
            wineGetVersion = false;
            wineUnixSpawn = false;
        }

        var wineRegistry = SafeWineRegistryKey();
        var zDrive = SafeZDriveRoot();
        var envNames = SafeWineEnvNames();

        return new MediaComponentPlan.Probe(
            IsLinux: false,
            WineGetVersion: wineGetVersion,
            WineUnixSpawn: wineUnixSpawn,
            WineRegistryKey: wineRegistry,
            WineDriveRoot: zDrive,
            EnvironmentMarkers: envNames);
    }

    private static bool SafeIsLinux()
    {
        try
        {
            return RuntimeInformation.IsOSPlatform(OSPlatform.Linux);
        }
        catch
        {
            return false;
        }
    }

    // ---- ntdll exports (primary signal) -----------------------------------------------------

    private const string Ntdll = "ntdll.dll";

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandleW(string moduleName);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true, BestFitMapping = false)]
    private static extern IntPtr GetProcAddress(IntPtr module, string procName);

    /// <summary>Ask ntdll whether it exports <c>wine_get_version</c> or <c>__wine_unix_spawnvp</c>.
    /// Only meaningful on a Windows process (under Wine); on native Windows both are absent.</summary>
    private static (bool GetVersion, bool UnixSpawn) NtdllExports()
    {
        // Only ask on Windows: kernel32 is not a thing on a real Linux runtime, and P/Invoking it
        // there throws DllNotFoundException — callers already skip this path when IsLinux was true.
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return (false, false);

        var ntdll = GetModuleHandleW(Ntdll);
        if (ntdll == IntPtr.Zero)
            return (false, false);

        var getVersion = GetProcAddress(ntdll, "wine_get_version") != IntPtr.Zero;
        var unixSpawn = GetProcAddress(ntdll, "__wine_unix_spawnvp") != IntPtr.Zero;
        return (getVersion, unixSpawn);
    }

    // ---- fallback signals --------------------------------------------------------------------

    /// <summary>The prefix registry key <c>HKCU\Software\Wine</c> / <c>HKLM\Software\Wine</c>
    /// (verified present in our Proton prefix's system.reg).</summary>
    private static bool SafeWineRegistryKey()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return false;
        try
        {
            using var hkcu = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Wine");
            if (hkcu is not null) return true;
            using var hklm = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"Software\Wine");
            return hklm is not null;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>The <c>Z:\</c> root exists — Wine's default mapping of the Linux root.</summary>
    private static bool SafeZDriveRoot()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return false;
        try
        {
            return Directory.Exists(@"Z:\");
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Which Wine-only environment variable NAMES are present in this process. Only the
    /// names that match <see cref="MediaComponentPlan.IsWineEnvironmentName"/> are returned, so
    /// the probe stays a small list rather than the whole environment.</summary>
    private static IReadOnlyList<string> SafeWineEnvNames()
    {
        try
        {
            var present = new List<string>();
            var names = Environment.GetEnvironmentVariables();
            foreach (System.Collections.DictionaryEntry entry in names)
            {
                if (entry.Key is not string key) continue;
                if (!MediaComponentPlan.IsWineEnvironmentName(key)) continue;
                present.Add(key);
            }
            return present;
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private static void Log(string message)
    {
        try
        {
            if (_log is { } log) log.Info(message);
            else LogRing.Info(message);
        }
        catch
        {
            // Logging must never be the thing that kills the probe.
        }
    }
}
