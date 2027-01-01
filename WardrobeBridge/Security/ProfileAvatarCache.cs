using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace WardrobeBridge.Security;

/// <summary>
/// Pure rules for the signed-in user's profile-picture bubble in the notifications panel: the
/// cached avatar file's name, the refresh rule, and the bubble's geometry in the panel header.
/// No ImGui, no Dalamud — WardrobeBridge.Tests drives it directly.
///
/// The avatar is cached on DISK (the plugin config folder, under avatars/) keyed by the URL's
/// SHA-1 + a meta sidecar recording when it was fetched, so the picture is available immediately
/// on later opens / reloads instead of being re-downloaded every time. The URL itself is the
/// invalidation key: a new URL is a new cache entry (the old one is simply never asked for
/// again). The refresh rule (IsStale) re-fetches the same URL at most once per RefreshHours.
/// </summary>
public static class ProfileAvatarCache
{
    /// <summary>How long a cached avatar is considered fresh before the same URL is fetched
    /// again (the picture may be replaced server-side under an unchanged URL).</summary>
    public const int RefreshHours = 12;

    /// <summary>The <c>POST /notify</c> object that carries the signed-in user's own profile
    /// ("user": { "display_name": ..., "avatar_url": ... }). The app already has these values
    /// for the signed-in account — no new data collection, just the URL the tablet needs to
    /// show the user their own picture.</summary>
    public const string NotifyKey = "user";

    /// <summary>File name for a URL under the avatar cache dir: SHA-1 (lowercase hex) of the
    /// URL plus the URL path's extension when it looks like one (a hint only — the decoder
    /// sniffs the bytes).</summary>
    public static string FileName(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "";
        var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(url))).ToLowerInvariant();
        var ext = "";
        try { ext = Path.GetExtension(new Uri(url).AbsolutePath); } catch { /* not a URI: no ext */ }
        if (string.IsNullOrEmpty(ext) || ext.Length > 5) ext = ".img";
        foreach (var c in ext)
            if (!char.IsLetterOrDigit(c) && c != '.') { ext = ".img"; break; }
        return hash + ext;
    }

    /// <summary>True when the cached avatar must be fetched again: never fetched, the meta is
    /// unreadable, or older than <see cref="RefreshHours"/>. <paramref name="nowUtc"/> is
    /// passed in so the caller/test controls the clock.</summary>
    public static bool IsStale(DateTime? fetchedAtUtc, DateTime nowUtc, int refreshHours = RefreshHours)
    {
        if (fetchedAtUtc is null) return true;
        var age = nowUtc - fetchedAtUtc.Value;
        // A meta timestamp in the future (clock skew) counts as fresh — never fetch-loop.
        return age.TotalHours >= refreshHours;
    }

    /// <summary>
    /// Where the avatar bubble sits in the panel header: a circle of <c>diameter</c> at the
    /// top-right of the panel's docked header row (inset <paramref name="pad"/> from the
    /// panel's right edge, vertically centred on the title line). Returns the square the
    /// circle is inscribed in.
    /// </summary>
    public static (Vector2 Min, Vector2 Max) BubbleRect(Vector2 panelMin, Vector2 panelMax,
        float scale, float diameter = 28f, float pad = 12f)
    {
        var d = MathF.Max(8f, diameter * scale);
        var inset = pad * scale;
        var min = new Vector2(panelMax.X - inset - d, panelMin.Y + 10f * scale);
        return (min, min + new Vector2(d, d));
    }

    /// <summary>The neutral placeholder letter for a display name: the first non-space rune
    /// (upper-cased), or "?" when there is nothing to show.</summary>
    public static string Initial(string? displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName)) return "?";
        foreach (var ch in displayName.Trim())
            if (!char.IsWhiteSpace(ch))
                return char.ToUpperInvariant(ch).ToString();
        return "?";
    }
}
