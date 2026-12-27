using System.Text;

namespace WardrobeBridge;

/// <summary>
/// In-memory ring buffer of bridge activity (requests, warnings, errors), shown in the app's
/// Settings → Logs section. Bounded so it can't grow without limit.
/// </summary>
public static class LogRing
{
    private const int MaxLines = 500;
    private static readonly object Gate = new();
    private static readonly LinkedList<string> Lines = new();

    public static void Add(string level, string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{level}] {message}";
        lock (Gate)
        {
            Lines.AddLast(line);
            while (Lines.Count > MaxLines)
                Lines.RemoveFirst();
        }
    }

    public static void Info(string message) => Add("INFO", message);
    public static void Warn(string message) => Add("WARN", message);
    public static void Error(string message) => Add("ERROR", message);

    public static string[] Snapshot()
    {
        lock (Gate)
            return Lines.ToArray();
    }

    /// <summary>Drop all buffered lines (Settings → Logs → Clear logs).</summary>
    public static void Clear()
    {
        lock (Gate)
            Lines.Clear();
    }

    public static string ToText()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"WardrobeBridge log — {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        foreach (var line in Snapshot())
            sb.AppendLine(line);
        return sb.ToString();
    }
}
