using System.Net.Http;

namespace WardrobeBridge.Security;

/// <summary>
/// Bounded, allowlist-checked download used by the tablet's image/avatar/font loaders. The
/// URL must pass <see cref="UrlValidator.Validate"/>, redirects are followed manually (no
/// automatic redirect: each hop is validated — Google Fonts CSS redirects to gstatic, and a
/// Supabase CDN can redirect), and the body is read with a hard size cap.
/// The HttpClient handed in must be built with AllowAutoRedirect=false.
/// </summary>
public static class RemoteFetch
{
    /// <summary>Downloads the URL after validation, or returns null when the URL is not allowed,
    /// a redirect escapes the allowlist, the response is not success, or the body exceeds the cap.</summary>
    public static byte[]? TryGetBytes(HttpClient http, string? url, UrlValidator.DownloadKind kind, out string? error)
    {
        error = null;
        var forFonts = kind != UrlValidator.DownloadKind.Image;
        var current = UrlValidator.Validate(url, forFonts);
        if (current is null)
        {
            error = "URL not allowed";
            return null;
        }
        try
        {
            var response = http.SendAsync(new HttpRequestMessage(HttpMethod.Get, current), HttpCompletionOption.ResponseHeadersRead)
                .GetAwaiter().GetResult();
            try
            {
                var hops = 0;
                while ((int)response.StatusCode is >= 300 and < 400 && hops < UrlValidator.MaxRedirects)
                {
                    var next = UrlValidator.ResolveRedirect(current, response.Headers.Location?.OriginalString, forFonts);
                    if (next is null)
                    {
                        error = "Redirect not allowed";
                        return null;
                    }
                    current = next;
                    hops++;
                    response.Dispose();
                    response = http.SendAsync(new HttpRequestMessage(HttpMethod.Get, current), HttpCompletionOption.ResponseHeadersRead)
                        .GetAwaiter().GetResult();
                }
                if ((int)response.StatusCode is >= 300 and < 400)
                {
                    error = "Too many redirects";
                    return null;
                }
                if (!response.IsSuccessStatusCode)
                {
                    error = $"HTTP {(int)response.StatusCode}";
                    return null;
                }
                if (!UrlValidator.IsAcceptableLength(response.Content.Headers.ContentLength, kind))
                {
                    error = "Download too large";
                    return null;
                }
                using var stream = response.Content.ReadAsStream();
                var bytes = UrlValidator.ReadBounded(stream, kind);
                if (bytes is null)
                {
                    error = "Download too large";
                    return null;
                }
                return bytes;
            }
            finally
            {
                response.Dispose();
            }
        }
        catch (Exception e)
        {
            error = e.Message;
            return null;
        }
    }

    /// <summary>An HttpClient configured for <see cref="TryGetBytes"/>: no automatic redirects.</summary>
    public static HttpClient NewClient(TimeSpan timeout)
        => new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = timeout };
}
