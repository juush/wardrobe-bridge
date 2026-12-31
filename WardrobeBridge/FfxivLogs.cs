using Dalamud.Plugin;

namespace WardrobeBridge;

/// <summary>
/// FFXIV / Dalamud / XIVLauncher logs for the app's Settings → Logs card (GET /ffxiv/logs).
/// Read-only: the bridge only reads the last bytes of files the user chose to view in the app.
/// Paths are found from Dalamud's own plugin interface (no hardcoded drive letters), with the
/// usual launcher layouts as a fallback.
/// </summary>
public static class FfxivLogs
{
    private const int TailBytes = 256 * 1024;
    private const int MaxLines = 300;

    /// <summary>One log source: the resolved absolute path (null when not found) and its tail.</summary>
    private sealed record Source(string? Path, string? Tail);

    /// <summary>
    /// Serialisable payload: { "sources": { "dalamud": { "path", "tail" }, "boot", "launcher", "crashhandler", "client" } }.
    /// Every source is always present; a missing or unreadable file yields path (if known) + null tail.
    /// </summary>
    public static object Build(IDalamudPluginInterface? pi)
    {
        var logsDir = ResolveLogsDirectory(pi);

        var dalamud = ReadSource(logsDir, "dalamud.log");
        var boot = ReadSource(logsDir, "dalamud.boot.log");
        var launcher = ReadSource(logsDir, "launcher.log");
        var crashhandler = ReadSource(logsDir, "dalamud.crashhandler.log");

        // The in-game chat log is not on disk; a client-side game log path is not known reliably,
        // so report it as unavailable instead of guessing.
        var client = new Source(null, null);

        return new
        {
            sources = new Dictionary<string, object>
            {
                ["dalamud"] = new { path = dalamud.Path, tail = dalamud.Tail },
                ["boot"] = new { path = boot.Path, tail = boot.Tail },
                ["launcher"] = new { path = launcher.Path, tail = launcher.Tail },
                ["crashhandler"] = new { path = crashhandler.Path, tail = crashhandler.Tail },
                ["client"] = new { path = client.Path, tail = client.Tail },
            },
        };
    }

    /// <summary>
    /// The launcher/dalamud logs folder. Dalamud's plugin interface points at our own plugin
    /// config dir (<launcherRoot>/pluginConfigs/WardrobeBridge); Dalamud's / the launcher's logs
    /// sit in <launcherRoot>/logs. Falls back to ~/.xlcore/logs (Linux XIVLauncher) and
    /// %APPDATA%\XIVLauncher\logs (Windows) when the interface gives nothing usable.
    /// </summary>
    private static string? ResolveLogsDirectory(IDalamudPluginInterface? pi)
    {
        var candidates = new List<string>();

        void AddFromPluginConfigDir(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return;
            try
            {
                var configDir = new DirectoryInfo(dir!);
                var root = configDir.Parent?.Parent; // pluginConfigs/<Plugin> -> launcher root
                if (root is not null)
                    candidates.Add(Path.Combine(root.FullName, "logs"));
            }
            catch { /* malformed path */ }
        }

        try { AddFromPluginConfigDir(pi?.ConfigDirectory?.FullName); } catch { /* interface not ready */ }
        try { AddFromPluginConfigDir(Path.GetDirectoryName(pi?.ConfigFile?.FullName)); } catch { /* interface not ready */ }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(home))
        {
            candidates.Add(Path.Combine(home, ".xlcore", "logs"));
            candidates.Add(Path.Combine(home, ".local", "share", "dev.goats.xivlauncher", "logs"));
        }
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrEmpty(appData))
            candidates.Add(Path.Combine(appData, "XIVLauncher", "logs"));

        foreach (var dir in candidates)
        {
            try
            {
                if (Directory.Exists(dir) && Directory.EnumerateFiles(dir, "*.log").Any())
                    return dir;
            }
            catch { /* unreadable candidate, try the next */ }
        }

        // None has a log yet: report where we looked (the first candidate) so the app shows a path.
        return candidates.FirstOrDefault();
    }

    private static Source ReadSource(string? logsDir, string fileName)
    {
        if (string.IsNullOrWhiteSpace(logsDir))
            return new Source(null, null);

        string path;
        try { path = Path.Combine(logsDir!, fileName); }
        catch { return new Source(null, null); }

        try
        {
            if (!File.Exists(path))
                return new Source(path, null);
            return new Source(path, ReadTail(path));
        }
        catch
        {
            // Locked by another process, permissions, vanished between Exists and open: no tail.
            return new Source(path, null);
        }
    }

    /// <summary>
    /// Read at most the last 256 KB of a file, decode UTF-8 (bad bytes replaced), and return the
    /// last 300 lines. Open with FileShare.ReadWrite|Delete so a writer that keeps the file open
    /// (Dalamud's own logger) does not block us.
    /// </summary>
    private static string? ReadTail(string path)
    {
        try
        {
            using var fs = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096,
                FileOptions.SequentialScan);

            var length = fs.Length;
            if (length == 0) return null;

            var toRead = (int)Math.Min(length, TailBytes);
            var start = length - toRead;
            fs.Seek(start, SeekOrigin.Begin);

            var buffer = new byte[toRead];
            var read = 0;
            while (read < toRead)
            {
                var n = fs.Read(buffer, read, toRead - read);
                if (n <= 0) break;
                read += n;
            }
            if (read == 0) return null;

            var text = new System.Text.UTF8Encoding(false, false).GetString(buffer, 0, read);

            // When we started mid-file, drop the partial first line.
            if (start > 0)
            {
                var nl = text.IndexOf('\n');
                if (nl >= 0 && nl < text.Length - 1)
                    text = text[(nl + 1)..];
            }

            var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            // Trailing newline produces one empty final element; drop it.
            var end = lines.Length;
            while (end > 0 && lines[end - 1].Length == 0) end--;
            if (end == 0) return null;

            var first = Math.Max(0, end - MaxLines);
            return string.Join("\n", lines[first..end]);
        }
        catch
        {
            return null;
        }
    }
}
