using System.Net;
using System.Net.Http;
using System.Text;

namespace WardrobeBridge.Security;

/// <summary>
/// The TV tablet's Overture Twitch SUPPORT-LINK lookup: one anonymous GraphQL POST per channel
/// to <c>https://gql.twitch.tv/gql</c> with the public web Client-ID, then the pure
/// <see cref="TwitchGqlParse"/> turns the body into channel facts + bounded, https-only,
/// host-allowlisted links.
///
/// Anonymous: no token, no cookies, no login. The body is read with a hard 256 KiB cap (a
/// hostile or broken response cannot exhaust memory), the request times out after 8 s, and
/// redirects are NOT followed (<c>AllowAutoRedirect=false</c>): the GQL endpoint answers in
/// place, so a 3xx is treated as a failure rather than followed to another host.
///
/// Never throws: every failure comes back as a <see cref="TwitchSupportResult"/> with
/// <see cref="TwitchSupportResult.Ok"/> false and a short reason for the log.
/// </summary>
internal sealed class TwitchGqlClient : IDisposable
{
    /// <summary>The public anonymous web Client-ID Twitch's own web client uses (same value the
    /// desktop research pinned for the anonymous GQL endpoint). Not a secret.</summary>
    public const string ClientId = "kimne78kx3ncx6brgo4mv6wki5h1ko";

    /// <summary>The GQL endpoint (single POST).</summary>
    public const string Endpoint = "https://gql.twitch.tv/gql";

    /// <summary>Wall-clock budget for the whole request (connect + headers + body).</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(8);

    /// <summary>Hard cap on the response body in bytes (256 KiB; matches
    /// <see cref="TwitchGqlParse.MaxResponseChars"/> for the parsed text).</summary>
    public const int MaxResponseBytes = 256 * 1024;

    /// <summary>The one channel query: user + roles + socialMedias + panels (DefaultPanel
    /// fragment) + stream (id/title/viewersCount/restriction.type). Support links live in
    /// linkURLs, in panel description markdown, and in socialMedias — the parser scans all
    /// three.</summary>
    public const string ChannelQuery =
        "query($login:String!){user(login:$login){id displayName roles{isPartner isAffiliate} " +
        "channel{socialMedias{name url} panels{... on DefaultPanel{id title description linkURL imageURL}} " +
        "stream{id title viewersCount restriction{type}}}}}";

    private readonly HttpClient _http;
    private readonly bool _ownsClient;

    /// <summary>Build the client. <paramref name="handler"/> is for tests (a stub handler);
    /// null builds the default no-redirect handler. The timeout is forced onto the client so a
    /// caller-supplied HttpClient cannot stretch the 8 s budget.</summary>
    public TwitchGqlClient(HttpMessageHandler? handler = null)
    {
        var h = handler ?? new HttpClientHandler { AllowAutoRedirect = false };
        _http = new HttpClient(h) { Timeout = Timeout };
        _ownsClient = true;
    }

    /// <summary>Look one channel up. Never throws. A channel whose login cannot be a Twitch
    /// login fails immediately without a network call.</summary>
    public async Task<TwitchSupportResult> LookupAsync(string channelLogin, CancellationToken ct)
    {
        var login = NormalizeLogin(channelLogin);
        if (login is null)
            return TwitchSupportResult.Failed(channelLogin ?? string.Empty, "invalid channel login");

        var body = BuildRequestBody(login);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint);
            request.Headers.TryAddWithoutValidation("Client-ID", ClientId);
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");

            using var response = await _http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);

            if ((int)response.StatusCode is >= 300 and < 400)
                return TwitchSupportResult.Failed(login, $"redirect refused (HTTP {(int)response.StatusCode})");
            if (!response.IsSuccessStatusCode)
                return TwitchSupportResult.Failed(login, $"HTTP {(int)response.StatusCode}");

            if (response.Content.Headers.ContentLength is { } length && length > MaxResponseBytes)
                return TwitchSupportResult.Failed(login, "response too large");

            var bytes = await ReadBoundedAsync(response.Content, MaxResponseBytes, ct).ConfigureAwait(false);
            if (bytes is null)
                return TwitchSupportResult.Failed(login, "response too large");

            var json = Encoding.UTF8.GetString(bytes);
            return TwitchGqlParse.Parse(login, json);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return TwitchSupportResult.Failed(login, "cancelled");
        }
        catch (OperationCanceledException)
        {
            // HttpClient throws TaskCanceledException on its own timeout.
            return TwitchSupportResult.Failed(login, "timeout");
        }
        catch (Exception e)
        {
            return TwitchSupportResult.Failed(login, $"{e.GetType().Name}: {e.Message}");
        }
    }

    /// <summary>The JSON request body for one channel: the query and a JSON-escaped login
    /// string (a login is [A-Za-z0-9_] anyway, but escaping keeps the body well-formed for
    /// any input).</summary>
    internal static string BuildRequestBody(string login)
        => "{\"operationName\":null,\"variables\":{\"login\":" + JsonString(login)
           + "},\"query\":" + JsonString(ChannelQuery) + "}";

    private static string JsonString(string value)
    {
        var sb = new StringBuilder(value.Length + 2);
        sb.Append('"');
        foreach (var ch in value)
        {
            switch (ch)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (ch < 0x20) sb.Append("\\u").Append(((int)ch).ToString("x4"));
                    else sb.Append(ch);
                    break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }

    /// <summary>Read at most <paramref name="cap"/> bytes; returns null when the body is
    /// larger (the stream is abandoned rather than buffered unboundedly).</summary>
    private static async Task<byte[]?> ReadBoundedAsync(HttpContent content, int cap, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buffer = new byte[16 * 1024];
        using var ms = new MemoryStream();
        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
            if (read <= 0) break;
            if (ms.Length + read > cap) return null;
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }

    private static string? NormalizeLogin(string? login)
    {
        if (string.IsNullOrWhiteSpace(login)) return null;
        var t = login!.Trim().TrimStart('#').ToLowerInvariant();
        if (t.Length == 0 || t.Length > TwitchTarget.MaxChannelLength) return null;
        foreach (var c in t)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c == '_')) return null;
        }
        return t;
    }

    public void Dispose()
    {
        if (_ownsClient) _http.Dispose();
    }
}
