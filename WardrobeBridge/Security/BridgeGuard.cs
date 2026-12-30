using System.Text;

namespace WardrobeBridge.Security;

/// <summary>
/// Pure, testable security helpers for the bridge HTTP server. These are the exact checks the
/// server relies on, factored out of <see cref="HttpBridge"/> so they can be unit-tested without
/// Dalamud / Penumbra. HttpBridge calls them on every request — keep the two in sync.
/// </summary>
public static class BridgeGuard
{
    /// <summary>The only Host header the bridge accepts: loopback on its own port.</summary>
    public static string ExpectedHost(int port) => $"127.0.0.1:{port}";

    /// <summary>
    /// Only allow loopback callers: Host must be the exact loopback address and port the bridge
    /// listens on, and browser requests (which always send Origin) are refused. Blocks LAN
    /// access, DNS rebinding and drive-by web page requests.
    /// </summary>
    public static bool IsAllowedRequest(
        IReadOnlyDictionary<string, string> headers, int port)
    {
        if (!headers.TryGetValue("Host", out var host) || string.IsNullOrEmpty(host))
            return false;
        if (!string.Equals(host.Trim(), ExpectedHost(port), StringComparison.OrdinalIgnoreCase))
            return false;

        // Desktop clients send no Origin; browsers always do.
        return !headers.ContainsKey("Origin");
    }

    /// <summary>
    /// A request path may only reference files under the mod root. Rejects absolute paths,
    /// drive-qualified paths and any ".." segment (before or after decoding separators).
    /// </summary>
    public static string SafeImageRelativePath(string relImage)
    {
        var rel = relImage.Replace('\\', '/').TrimStart('/');
        if (rel.Length == 0 || rel.Split('/').Any(part => part == ".." || part == "."))
            throw new ArgumentException("Invalid image path.");
        // A drive letter or colon is never a valid relative game-asset path.
        if (rel.Contains(':'))
            throw new ArgumentException("Invalid image path.");
        return rel;
    }

    /// <summary>
    /// Parses a raw HTTP request head (without the trailing CRLFCRLF) into method, path, query
    /// params (as synthetic "x-query-*" headers, case-insensitive) and headers. Returns null when
    /// the request line is malformed.
    /// </summary>
    public static (string Method, string Path, Dictionary<string, string> Headers)? ParseRequestHead(string head)
    {
        var lines = head.Split("\r\n");
        if (lines.Length == 0)
            return null;

        var requestLine = lines[0].Split(' ');
        if (requestLine.Length < 2)
            return null;

        var method = requestLine[0].ToUpperInvariant();
        var rawTarget = requestLine[1];

        var qIndex = rawTarget.IndexOf('?');
        var path = rawTarget;
        var query = string.Empty;
        if (qIndex >= 0)
        {
            path = rawTarget[..qIndex];
            query = rawTarget[(qIndex + 1)..];
        }
        path = path.TrimEnd('/');
        if (path.Length == 0)
            path = "/";

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var key = eq >= 0 ? pair[..eq] : pair;
            var value = eq >= 0 ? pair[(eq + 1)..] : string.Empty;
            headers["x-query-" + Uri.UnescapeDataString(key.Replace('+', ' '))] = value;
        }
        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Length == 0)
                continue;
            var colon = line.IndexOf(':');
            if (colon <= 0)
                continue;
            headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }

        return (method, path, headers);
    }

    /// <summary>Content-Length must be present-parseable, non-negative and at most 1 MiB.</summary>
    public const int MaxBodyBytes = 1024 * 1024;

    public static bool IsAcceptableContentLength(string? value, out int length)
    {
        length = 0;
        if (value is null)
            return true; // no body
        if (!int.TryParse(value.Trim(), out length))
            return false;
        return length >= 0 && length <= MaxBodyBytes;
    }

    /// <summary>Header block may not exceed 64 KiB.</summary>
    public const int MaxHeaderBytes = 64 * 1024;

    /// <summary>Folder names must be plain relative path components — no traversal, no separators,
    /// no invalid filename chars, no colon (drive), no leading/trailing whitespace.</summary>
    public static bool IsValidFolderPart(string part)
    {
        if (part.Length == 0)
            return false;
        if (part is "." or ".." || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || part.Contains(':') ||
            part != part.Trim())
            return false;
        return true;
    }
}
