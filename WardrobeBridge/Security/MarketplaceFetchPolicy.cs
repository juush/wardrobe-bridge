namespace WardrobeBridge.Security;

/// <summary>
/// URL admission for the messenger's link-chip metadata fetch (Open Graph title / image).
/// Separate from <see cref="UrlValidator"/> on purpose: that allowlist covers the tablet's
/// image/avatar/font downloads (Supabase + Google Fonts), and a marketplace page fetch must not
/// widen it. This policy reuses the SAME four marketplace roots as
/// <see cref="ChatLinkScanner.MarketplaceHosts"/> (one host list — mirrored with the desktop
/// app's lib/external-links.ts) and admits only:
///
///  - PAGE fetches: https, default port, no credentials, no fragment, host is a marketplace
///    (apex or any subdomain on a dot boundary), and the URL's path is a page path (not a
///    direct file download — irrelevant here but kept: we only read the HTML head).
///  - IMAGE fetches (og:image): the same marketplace-root rule — CONSERVATIVE: only
///    subdomains of the same marketplace root (static.xivmodarchive.com etc.), NO third-party
///    CDNs. An og:image on any other host is dropped (the chip falls back to its monogram).
///
/// Size caps: page HTML 256 KiB, image 8 MiB (the UrlValidator image cap). Pure BCL, tested in
/// WardrobeBridge.Tests.
/// </summary>
public static class MarketplaceFetchPolicy
{
    /// <summary>Max page HTML bytes read when looking for the OG tags.</summary>
    public const int MaxPageBytes = 256 * 1024;

    /// <summary>Max og:image bytes (same cap as the tablet's other pictures).</summary>
    public const int MaxImageBytes = UrlValidator.MaxImageBytes;

    /// <summary>Per-request timeout for the metadata fetch.</summary>
    public static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(8);

    /// <summary>How long a FAILED fetch is remembered before the URL may be retried: a 404 or
    /// a timeout should not hammer the site on every re-render, but a transient failure can
    /// retry later.</summary>
    public static readonly TimeSpan FailureTtl = TimeSpan.FromMinutes(5);

    /// <summary>True when <paramref name="host"/> is one of the four marketplace roots or a
    /// subdomain on a dot boundary (the same test ChatLinkScanner uses).</summary>
    public static bool IsMarketplaceHost(string? host) => ChatLinkScanner.IsMarketplaceHost(host);

    /// <summary>
    /// Validates a marketplace PAGE url for the OG fetch: https only, default port, no
    /// credentials, no fragment, marketplace host, length ≤ 2048, no whitespace/control.
    /// Returns the parsed Uri or null.
    /// </summary>
    public static Uri? ValidatePage(string? raw)
    {
        var uri = BasicHttps(raw);
        if (uri is null)
            return null;
        return IsMarketplaceHost(uri.Host) ? uri : null;
    }

    /// <summary>
    /// Validates an og:image url: the same strict https/basic checks, and the host must be a
    /// subdomain of a marketplace root (or the apex itself) — conservative: no third-party
    /// CDNs, no unrelated hosts. Returns the parsed Uri or null.
    /// </summary>
    public static Uri? ValidateImage(string? raw)
    {
        var uri = BasicHttps(raw);
        if (uri is null)
            return null;
        return IsMarketplaceHost(uri.Host) ? uri : null;
    }

    /// <summary>
    /// Validates an image DOWNLOAD URL for the messenger's embed-card thumbnails: same strict
    /// https/basic checks as <see cref="ValidateImage"/>. Deliberately separate from the
    /// tablet's <see cref="UrlValidator"/> (whose allowlist is Supabase storage + Google Fonts
    /// only): the cards' pictures come from the marketplaces' own CDNs, so this admits
    /// marketplace hosts instead. Pure, tested.
    /// </summary>
    public static Uri? ValidateImageDownload(string? raw)
        => ValidateImage(raw);

    private static Uri? BasicHttps(string? raw)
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
        return uri;
    }
}
