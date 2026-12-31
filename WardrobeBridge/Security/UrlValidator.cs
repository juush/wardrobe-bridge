namespace WardrobeBridge.Security;

/// <summary>
/// Validates remote URLs before the bridge/tablet downloads them. The tablet fetches images,
/// avatars and fonts named in /notify payloads (which the app builds from Supabase data); any
/// of those strings could be attacker-controlled. This allows only https URLs on the known
/// hosts (Supabase storage + Google Fonts), refuses redirects that leave the allowlist, and
/// caps download sizes. Pure class, unit-tested in WardrobeBridge.Tests.
/// </summary>
public static class UrlValidator
{
    /// <summary>Max bytes for a downloaded image (feed thumbnails, avatars).</summary>
    public const int MaxImageBytes = 8 * 1024 * 1024;

    /// <summary>Max bytes for a downloaded font file.</summary>
    public const int MaxFontBytes = 4 * 1024 * 1024;

    /// <summary>Max bytes for the Google Fonts CSS response.</summary>
    public const int MaxCssBytes = 512 * 1024;

    /// <summary>
    /// Host allowlist by exact match (case-insensitive) or suffix match on a dot boundary for
    /// the Supabase storage wildcard. No bare ends_with without the leading dot.
    /// </summary>
    private static readonly string[] ExactHosts = { "fonts.googleapis.com", "fonts.gstatic.com" };

    private static readonly string[] SuffixHosts = { ".supabase.co" };

    /// <summary>True when host is an allowed host (".supabase.co" matches any project subdomain).</summary>
    public static bool IsAllowedHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
            return false;
        var h = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (ExactHosts.Contains(h))
            return true;
        return SuffixHosts.Any(s => h.EndsWith(s, StringComparison.Ordinal) && h.Length > s.Length);
    }

    /// <summary>
    /// Parse and validate a URL for a download. Requires an absolute https URL with no
    /// credentials, the default https port, an allowlisted host, and no fragment. Returns the
    /// parsed Uri, or null when rejected. <paramref name="forFonts"/> restricts to the Google
    /// Fonts hosts (the CSS and the font file it points at).
    /// </summary>
    public static Uri? Validate(string? raw, bool forFonts = false)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        var s = raw.Trim();
        if (s.Length > 2048)
            return null;
        if (s.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
            return null;
        if (!s.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return null;
        if (!Uri.TryCreate(s, UriKind.Absolute, out var uri))
            return null;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return null;
        if (!string.IsNullOrEmpty(uri.UserInfo))
            return null;
        if (uri.Port != 443)
            return null;
        if (uri.Fragment.Length > 0)
            return null;
        var host = uri.Host.ToLowerInvariant();
        if (forFonts)
            return ExactHosts.Contains(host) ? uri : null;
        return IsAllowedHost(host) ? uri : null;
    }

    /// <summary>
    /// POST /notify payload fields that carry a URL the tablet will download (image_url /
    /// avatar_url in the feed arrays, avatar_url in the Kupo tabs). Returns the offending
    /// "section.field" when any non-empty URL fails <see cref="Validate"/>, else null.
    /// </summary>
    public static string? FirstInvalidNotifyUrl(
        IEnumerable<string> imageUrlFields,
        IEnumerable<(string Section, string Field, string? Url)> urlFields)
    {
        foreach (var (section, field, url) in urlFields)
        {
            if (string.IsNullOrWhiteSpace(url))
                continue;
            if (Validate(url) is null)
                return $"{section}.{field}";
        }
        foreach (var url in imageUrlFields)
        {
            if (string.IsNullOrWhiteSpace(url))
                continue;
            if (Validate(url) is null)
                return url;
        }
        return null;
    }

    /// <summary>True when a redirect target is still allowed for the given kind of download.</summary>
    public static bool IsAllowedRedirect(string? location, bool forFonts = false)
        => Validate(location, forFonts) is not null;

    /// <summary>Size cap for the kind of download: image, font file, css.</summary>
    public static int CapFor(DownloadKind kind) => kind switch
    {
        DownloadKind.Font => MaxFontBytes,
        DownloadKind.Css => MaxCssBytes,
        _ => MaxImageBytes,
    };

    public enum DownloadKind { Image, Font, Css }

    /// <summary>
    /// True when the Content-Length header is acceptable for the kind: present and <= cap, or
    /// present and > cap => reject. Missing is allowed only for chunked responses, so the caller
    /// must still enforce the cap while streaming.
    /// </summary>
    public static bool IsAcceptableLength(long? contentLength, DownloadKind kind)
        => contentLength is null || (contentLength >= 0 && contentLength <= CapFor(kind));

    /// <summary>
    /// Reads at most <see cref="CapFor"/> bytes from a response stream; returns null when the
    /// stream exceeds the cap (the caller treats it as a rejected download).
    /// </summary>
    public static byte[]? ReadBounded(Stream stream, DownloadKind kind)
    {
        var cap = CapFor(kind);
        using var ms = new MemoryStream();
        var buf = new byte[64 * 1024];
        int n;
        while ((n = stream.Read(buf, 0, buf.Length)) > 0)
        {
            if (ms.Length + n > cap)
                return null;
            ms.Write(buf, 0, n);
        }
        return ms.ToArray();
    }

    /// <summary>Maximum redirect hops followed manually (each checked with <see cref="IsAllowedRedirect"/>).</summary>
    public const int MaxRedirects = 3;

    /// <summary>
    /// Resolve a relative redirect <paramref name="location"/> against the URL that produced
    /// it (Google Fonts CSS points at relative gstatic URLs) and validate the result.
    /// </summary>
    public static Uri? ResolveRedirect(Uri current, string? location, bool forFonts = false)
    {
        if (string.IsNullOrWhiteSpace(location))
            return null;
        // The CSS font URL arrives wrapped in quotes: url(https://...).
        var loc = location.Trim().Trim('\'', '"').Trim();
        if (!Uri.TryCreate(current, loc, out var next))
            return null;
        return Validate(next.AbsoluteUri, forFonts);
    }
}
