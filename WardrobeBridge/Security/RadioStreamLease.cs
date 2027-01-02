using System.Net.Http;

namespace WardrobeBridge.Security;

/// <summary>
/// A live HTTP response body plus the <see cref="HttpResponseMessage"/> that owns it: the
/// response stays alive for as long as its content stream is being read, and dies with it.
/// <para>
/// The radio stream is read for hours, one frame at a time. Disposing the response while the
/// body is still streaming (e.g. <c>using var resp = await http.SendAsync(…,
/// ResponseHeadersRead)</c> and returning the content stream) aborts the connection and makes
/// .NET 10 start a background drain read on the same socket; the next stream read then throws
/// <see cref="NotSupportedException"/> ("This method may not be called when another read
/// operation is pending."). The MP3 frame reader never syncs a frame, Dalamud's PipeFeed ends
/// playback and the Radio app reconnects in a silent loop — so the two lifetimes are tied
/// together here instead of at each call site.
/// </para>
/// </summary>
public sealed class RadioStreamLease : IDisposable
{
    private readonly HttpResponseMessage _response;

    /// <summary>The response whose content stream <see cref="Stream"/> is — status/content-type
    /// are still readable for logging while the lease is alive.</summary>
    public HttpResponseMessage Response => _response;

    /// <summary>The response body stream. Read it only for as long as this lease is alive.</summary>
    public Stream Stream { get; }

    private RadioStreamLease(HttpResponseMessage response, Stream stream)
    {
        _response = response;
        Stream = stream;
    }

    /// <summary>GETs <paramref name="url"/> and returns the still-streaming body leased with its
    /// response. Throws (and disposes the response) when the server did not answer with a
    /// success status, so a failed open never leaks a connection. <paramref name="rangeFromZero"/>
    /// sends <c>Range: bytes=0-</c> — an open-ended range from the first byte: servers that honour
    /// it answer 206 with the whole file, and some CDNs (youtube's googlevideo) refuse a plain
    /// full-length GET with 403 where the ranged request succeeds.</summary>
    public static async Task<RadioStreamLease> OpenAsync(HttpClient http, string url, CancellationToken ct, bool rangeFromZero = false)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (rangeFromZero)
            request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, null);
        var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        try
        {
            response.EnsureSuccessStatusCode();
            var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            return new RadioStreamLease(response, stream);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        // Disposing the response disposes the content stream itself (and its drain); do the
        // stream first so the response's Dispose only has to close the connection.
        try { Stream.Dispose(); } finally { _response.Dispose(); }
    }
}
