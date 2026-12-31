using System.Security.Cryptography;

namespace WardrobeBridge.Security;

/// <summary>
/// Per-install shared secret for the bridge HTTP API. The plugin generates a 32-byte random
/// token once, keeps it in its config, and writes it to <c>wardrobe_token.txt</c> in the
/// Penumbra config folder (the same folder the Wardrobe app already locates as the bridge's
/// Penumbra directory). Every request except GET /status, GET /token and POST /token must
/// carry it in the <c>X-Wardrobe-Token</c> header. This keeps a website (which cannot read the
/// file or send a custom header cross-origin without CORS) and other local processes without
/// read access to the user's profile out of the bridge.
/// Pure helpers, factored out so WardrobeBridge.Tests can exercise them without Dalamud.
/// </summary>
public static class BridgeToken
{
    public const string HeaderName = "X-Wardrobe-Token";
    public const string FileName = "wardrobe_token.txt";

    /// <summary>URL paths that work without the token (read-only liveness probes).</summary>
    private static readonly string[] ExemptPaths = { "/status", "/token" };

    /// <summary>A fresh 256-bit token, hex encoded (64 chars).</summary>
    public static string Generate()
    {
        Span<byte> bytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    /// <summary>
    /// True when a request to <paramref name="path"/> is exempt from the token check. Only
    /// GET /status and GET /token are: /status is a harmless liveness probe, and GET /token
    /// lets the app bootstrap the token without needing OS-side path guesses. Everything else,
    /// including POST /token, must present the header.
    /// </summary>
    public static bool IsExempt(string method, string path)
    {
        if (!ExemptPaths.Contains(path))
            return false;
        return string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Constant-time string comparison of the presented token against the expected one.</summary>
    public static bool ConstantTimeEquals(string? expected, string? presented)
    {
        if (string.IsNullOrEmpty(expected) || string.IsNullOrEmpty(presented))
            return false;
        var a = System.Text.Encoding.UTF8.GetBytes(expected);
        var b = System.Text.Encoding.UTF8.GetBytes(presented);
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    /// <summary>
    /// The admission rule for the token: exempt paths pass; everything else must present the
    /// header equal to <paramref name="expected"/>. Header lookup is case-insensitive (the
    /// parser stores keys in an OrdinalIgnoreCase dictionary).
    /// </summary>
    public static bool IsAuthorized(
        IReadOnlyDictionary<string, string> headers,
        string method,
        string path,
        string? expected)
    {
        if (IsExempt(method, path))
            return true;
        if (string.IsNullOrEmpty(expected))
            return false;
        return headers.TryGetValue(HeaderName, out var presented) && ConstantTimeEquals(expected, presented.Trim());
    }

    /// <summary>The HTTP status the token gate returns for a request: 0 = allowed, 401 = wrong/missing token.</summary>
    public static int AdmissionStatus(
        IReadOnlyDictionary<string, string> headers,
        string method,
        string path,
        string? expected)
        => IsAuthorized(headers, method, path, expected) ? 0 : 401;

    /// <summary>
    /// Reads an existing token file (trimmed), or null when missing/empty/unreadable. Never
    /// regenerates: a fresh token is only minted when none exists, so restarts stay stable.
    /// </summary>
    public static string? ReadFromFile(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir))
            return null;
        try
        {
            var path = Path.Combine(dir, FileName);
            if (!File.Exists(path))
                return null;
            var token = File.ReadAllText(path).Trim();
            return token.Length >= 32 ? token : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Writes the token file (creating the folder). Returns true on success. The file is
    /// overwritten atomically-ish (temp + move) so a concurrent reader never sees a partial
    /// token.
    /// </summary>
    public static bool WriteToFile(string? dir, string token)
    {
        if (string.IsNullOrWhiteSpace(dir) || string.IsNullOrEmpty(token))
            return false;
        try
        {
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, FileName);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, token);
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Resolve the token for a config directory: reuse the token already in the file, else the
    /// configured one, else mint a new one; persist it back. Returns the token (or null when
    /// the folder is unusable, in which case the bridge refuses to start authenticated routes
    /// rather than run open).
    /// </summary>
    public static string? LoadOrCreate(string? dir)
    {
        var fromFile = ReadFromFile(dir);
        if (fromFile is not null)
            return fromFile;
        var fresh = Generate();
        return WriteToFile(dir, fresh) ? fresh : null;
    }
}
