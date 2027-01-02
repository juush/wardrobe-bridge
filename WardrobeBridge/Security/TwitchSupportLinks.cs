namespace WardrobeBridge.Security;

/// <summary>What a support link is for. Classified by host first, then by keyword in the panel
/// title / description; <see cref="Social"/> is a plain follow link (twitter, discord, …).</summary>
public enum TwitchSupportKind
{
    OtherSupport = 0,
    Patreon = 1,
    KoFi = 2,
    StreamLabs = 3,
    StreamElements = 4,
    Tip = 5,
    PayPal = 6,
    TwitchSubs = 7,
    Linktree = 8,
    Social = 9,
}

/// <summary>One support/social link detected on a Twitch channel page.</summary>
public readonly record struct TwitchSupportLink(
    TwitchSupportKind Kind,
    string Label,
    string Url)
{
    /// <summary>The pill caption: the kind's own name, or the panel's label for the OtherSupport
    /// case (truncated).</summary>
    public string ShortLabel => Kind switch
    {
        TwitchSupportKind.Patreon => "Patreon",
        TwitchSupportKind.KoFi => "Ko-fi",
        TwitchSupportKind.StreamLabs => "Streamlabs",
        TwitchSupportKind.StreamElements => "StreamElements",
        TwitchSupportKind.Tip => "Tipeee",
        TwitchSupportKind.PayPal => "PayPal",
        TwitchSupportKind.TwitchSubs => "Subscribe",
        TwitchSupportKind.Linktree => "Linktree",
        TwitchSupportKind.Social => string.IsNullOrWhiteSpace(Label) ? "Social" : Label,
        _ => string.IsNullOrWhiteSpace(Label) ? "Support" : Label,
    };
}

/// <summary>One social media link from the channel's socialMedias block.</summary>
public readonly record struct TwitchSocialLink(string Name, string Url);

/// <summary>The channel's stream restriction facts the GQL query returns: live + sub-only.</summary>
public readonly record struct TwitchStreamInfo(
    string? StreamId,
    string? Title,
    int? ViewersCount,
    string? RestrictionType)
{
    /// <summary>True when the stream is subscriber-only (the "Subscriber-only" chip).</summary>
    public bool SubscriberOnly =>
        string.Equals(RestrictionType, "SUB_ONLY_LIVE", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// The TV tablet's Overture Twitch SUPPORT LINKS: the pure half of the anonymous GraphQL
/// lookup. Given the raw GQL response text (or the narrow pieces the caller extracted), it
/// produces the bounded set of https-only, host-allowlisted links, each classified by host
/// first and keyword second, and NEVER auto-opened (the UI shows a pill; the click opens it).
///
/// The GQL client (<c>TwitchGqlClient</c>) does the single POST; the cache
/// (<c>TwitchSupportCache</c>) owns the TTL. WardrobeBridge.Tests pins the allowlist, the
/// classifier, the https-only rule and the JSON extraction against a fixture.
/// </summary>
public static class TwitchSupportLinks
{
    /// <summary>The allowlisted hosts (and their www./m. variants handled by normalization):
    /// support platforms, Twitch's own subs page, link hubs and the social networks the support
    /// pill row may show.</summary>
    public static readonly IReadOnlyList<string> AllowedHosts =
    [
        "patreon.com",
        "ko-fi.com",
        "streamlabs.com",
        "streamelements.com",
        "tipeeestream.com",
        "paypal.me",
        "paypal.com",
        "twitch.tv",
        "linktr.ee",
        "beacons.ai",
        "twitter.com",
        "x.com",
        "discord.gg",
        "discord.com",
        "youtube.com",
        "youtu.be",
        "instagram.com",
        "tiktok.com",
    ];

    /// <summary>Patreon, Ko-fi, Streamlabs, StreamElements, Tipeee, PayPal, Twitch subs,
    /// Linktree, then social hosts.</summary>
    public static bool IsAllowedHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        var h = host!.ToLowerInvariant().TrimEnd('.');
        if (h.StartsWith("www.", StringComparison.Ordinal)) h = h[4..];
        if (h.StartsWith("m.", StringComparison.Ordinal)) h = h[2..];
        foreach (var allowed in AllowedHosts)
        {
            if (h.Equals(allowed, StringComparison.OrdinalIgnoreCase)) return true;
            if (h.EndsWith("." + allowed, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>Validate + normalize one candidate URL: https only, default port, no
    /// credentials, allowlisted host. Returns the canonical absolute URL or null. A javascript:
    /// / data: / http: link is always refused (never opened).</summary>
    public static string? NormalizeUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw!.Trim().TrimEnd(')', '.', ',', ';');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) return null;
        if (!string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)) return null;
        if (!string.IsNullOrEmpty(uri.UserInfo)) return null;
        if (!uri.IsDefaultPort) return null;
        if (!IsAllowedHost(uri.Host)) return null;
        return uri.AbsoluteUri;
    }

    /// <summary>Classify a link: host first (patreon.com → Patreon, ko-fi.com → KoFi, …), then
    /// keywords in the label/title (a "support me" panel on an unknown host → OtherSupport).</summary>
    public static TwitchSupportKind Classify(string? url, string? label = null)
    {
        var host = HostOf(url);
        if (host is null) return ClassifyByKeyword(label);

        if (host.EndsWith("patreon.com", StringComparison.OrdinalIgnoreCase)) return TwitchSupportKind.Patreon;
        if (host.EndsWith("ko-fi.com", StringComparison.OrdinalIgnoreCase)) return TwitchSupportKind.KoFi;
        if (host.EndsWith("streamlabs.com", StringComparison.OrdinalIgnoreCase)) return TwitchSupportKind.StreamLabs;
        if (host.EndsWith("streamelements.com", StringComparison.OrdinalIgnoreCase)) return TwitchSupportKind.StreamElements;
        if (host.EndsWith("tipeeestream.com", StringComparison.OrdinalIgnoreCase)) return TwitchSupportKind.Tip;
        if (host.EndsWith("paypal.me", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith("paypal.com", StringComparison.OrdinalIgnoreCase)) return TwitchSupportKind.PayPal;
        if (host.EndsWith("twitch.tv", StringComparison.OrdinalIgnoreCase))
        {
            // The subs page is /subs/<login> or /<login>/subscribe; both route to a channel
            // subscription. A plain /<login> link is not a support link.
            var path = UriOf(url)?.AbsolutePath ?? string.Empty;
            if (path.Contains("/subs/", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith("/subscribe", StringComparison.OrdinalIgnoreCase))
                return TwitchSupportKind.TwitchSubs;
        }
        if (host.EndsWith("linktr.ee", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith("beacons.ai", StringComparison.OrdinalIgnoreCase)) return TwitchSupportKind.Linktree;
        if (host.EndsWith("twitter.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith("x.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith("discord.gg", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith("discord.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith("youtube.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith("youtu.be", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith("instagram.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith("tiktok.com", StringComparison.OrdinalIgnoreCase))
            return TwitchSupportKind.Social;

        return ClassifyByKeyword(label);
    }

    private static TwitchSupportKind ClassifyByKeyword(string? label)
    {
        if (string.IsNullOrWhiteSpace(label)) return TwitchSupportKind.OtherSupport;
        var t = label!.ToLowerInvariant();
        if (t.Contains("patreon", StringComparison.Ordinal)) return TwitchSupportKind.Patreon;
        if (t.Contains("ko-fi", StringComparison.Ordinal) || t.Contains("kofi", StringComparison.Ordinal)
            || t.Contains("coffee", StringComparison.Ordinal)) return TwitchSupportKind.KoFi;
        if (t.Contains("streamlabs", StringComparison.Ordinal)) return TwitchSupportKind.StreamLabs;
        if (t.Contains("streamelements", StringComparison.Ordinal)) return TwitchSupportKind.StreamElements;
        if (t.Contains("tipee", StringComparison.Ordinal) || t.Contains("tip", StringComparison.Ordinal))
            return TwitchSupportKind.Tip;
        if (t.Contains("paypal", StringComparison.Ordinal)) return TwitchSupportKind.PayPal;
        if (t.Contains("subscribe", StringComparison.Ordinal) || t.Contains("sub", StringComparison.Ordinal))
            return TwitchSupportKind.TwitchSubs;
        if (t.Contains("linktree", StringComparison.Ordinal) || t.Contains("links", StringComparison.Ordinal))
            return TwitchSupportKind.Linktree;
        if (t.Contains("support", StringComparison.Ordinal) || t.Contains("donate", StringComparison.Ordinal)
            || t.Contains("tip", StringComparison.Ordinal)) return TwitchSupportKind.OtherSupport;
        return TwitchSupportKind.OtherSupport;
    }

    private static Uri? UriOf(string? url)
        => string.IsNullOrWhiteSpace(url) ? null
            : Uri.TryCreate(url!.Trim(), UriKind.Absolute, out var u) ? u : null;

    private static string? HostOf(string? url) => UriOf(url)?.Host.ToLowerInvariant();

    /// <summary>Read the support links from a raw URL list + label list (the pieces the GQL
    /// client extracted): https-only, host-allowlisted, deduplicated by URL, classified. Order
    /// is stable: the support kinds first in pill order, then social, then the rest.</summary>
    public static IReadOnlyList<TwitchSupportLink> Build(
        IEnumerable<(string? Label, string? Url)> candidates)
    {
        var result = new List<TwitchSupportLink>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (label, raw) in candidates)
        {
            var url = NormalizeUrl(raw);
            if (url is null) continue;
            if (!seen.Add(url)) continue;
            var kind = Classify(url, label);
            var shown = string.IsNullOrWhiteSpace(label) ? DefaultLabel(kind) : Collapse(label!);
            result.Add(new TwitchSupportLink(kind, shown, url));
        }

        // Stable pill order: Subscribe always first, then support kinds, then social, then other.
        return result
            .OrderBy(l => Order(l.Kind))
            .ThenBy(l => l.ShortLabel, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static int Order(TwitchSupportKind kind) => kind switch
    {
        TwitchSupportKind.TwitchSubs => 0,
        TwitchSupportKind.Patreon => 1,
        TwitchSupportKind.KoFi => 2,
        TwitchSupportKind.StreamLabs => 3,
        TwitchSupportKind.StreamElements => 4,
        TwitchSupportKind.Tip => 5,
        TwitchSupportKind.PayPal => 6,
        TwitchSupportKind.Linktree => 7,
        TwitchSupportKind.OtherSupport => 8,
        TwitchSupportKind.Social => 9,
        _ => 10,
    };

    private static string DefaultLabel(TwitchSupportKind kind) => kind switch
    {
        TwitchSupportKind.Patreon => "Patreon",
        TwitchSupportKind.KoFi => "Ko-fi",
        TwitchSupportKind.StreamLabs => "Streamlabs",
        TwitchSupportKind.StreamElements => "StreamElements",
        TwitchSupportKind.Tip => "Tipeee",
        TwitchSupportKind.PayPal => "PayPal",
        TwitchSupportKind.TwitchSubs => "Subscribe",
        TwitchSupportKind.Linktree => "Linktree",
        TwitchSupportKind.Social => "Social",
        _ => "Support",
    };

    /// <summary>The Subscribe pill's always-present route: Twitch's own subs page for the login.
    /// Free with no channel subscriptions — the pill says where it routes.</summary>
    public static TwitchSupportLink SubscribeLink(string channelLogin)
        => new(TwitchSupportKind.TwitchSubs, "Subscribe",
            $"https://www.twitch.tv/subs/{channelLogin.ToLowerInvariant()}");

    /// <summary>Collapse whitespace and trim to a sane label length (measured further by the UI).</summary>
    private static string Collapse(string text, int max = 28)
    {
        var span = text.AsSpan().Trim();
        var sb = new System.Text.StringBuilder(span.Length);
        var lastSpace = true;
        foreach (var ch in span)
        {
            if (char.IsControl(ch)) continue;
            if (char.IsWhiteSpace(ch))
            {
                if (!lastSpace) sb.Append(' ');
                lastSpace = true;
            }
            else
            {
                sb.Append(ch);
                lastSpace = false;
            }
        }
        var collapsed = sb.ToString().Trim();
        return collapsed.Length <= max ? collapsed : collapsed[..max].TrimEnd() + "…";
    }
}

/// <summary>What one anonymous GQL channel lookup produced: the channel facts + the bounded
/// support links. <see cref="Ok"/> false means the lookup failed (network/HTTP/parse) and the
/// caller should show only the always-present Subscribe pill.</summary>
public sealed record TwitchSupportResult(
    bool Ok,
    string ChannelLogin,
    string DisplayName,
    bool IsPartner,
    bool IsAffiliate,
    IReadOnlyList<TwitchSupportLink> Links,
    TwitchStreamInfo Stream,
    string? Error)
{
    public static TwitchSupportResult Failed(string login, string error)
        => new(false, login, login, false, false, Array.Empty<TwitchSupportLink>(),
            new TwitchStreamInfo(null, null, null, null), error);
}

/// <summary>
/// Pure JSON extraction for the anonymous Twitch GraphQL channel query (System.Text.Json; no
/// network). The impure <c>TwitchGqlClient</c> POSTs one query per channel and hands the body
/// text here; WardrobeBridge.Tests pins this against a fixture, including missing/broken shapes.
///
/// The query returns <c>user(login){ id displayName roles{isPartner isAffiliate}
/// channel{socialMedias{name url} panels{... on DefaultPanel{id title linkURL description}}}
/// stream{id title viewersCount restriction{type}} }</c>. Support links live in panel linkURLs
/// AND inside panel description markdown AND socialMedias — all three are scanned (https-only,
/// allowlisted, classified).
/// </summary>
public static class TwitchGqlParse
{
    /// <summary>Hard cap on the GQL response body (256 KiB). A body larger than this is refused
    /// (the client already stops reading at the cap; this is the parser's belt-and-braces).</summary>
    public const int MaxResponseChars = 256 * 1024;

    /// <summary>Parse one channel response body. Never throws: a malformed body returns a
    /// Failed result with a short reason. <paramref name="fallbackLogin"/> is used when the
    /// body has no displayName.</summary>
    public static TwitchSupportResult Parse(string channelLogin, string? json)
    {
        if (json is { Length: > MaxResponseChars })
            return TwitchSupportResult.Failed(channelLogin, "response too large");
        if (string.IsNullOrWhiteSpace(json))
            return TwitchSupportResult.Failed(channelLogin, "empty response");

        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("errors", out var errors)
                && errors.ValueKind == System.Text.Json.JsonValueKind.Array
                && errors.GetArrayLength() > 0)
                // GraphQL-level error: the data may be null or partial.
                if (!root.TryGetProperty("data", out var d0) || d0.ValueKind == System.Text.Json.JsonValueKind.Null)
                    return TwitchSupportResult.Failed(channelLogin, "graphql error");

            var user = Navigation(root, "data", "user");
            if (user is null) return TwitchSupportResult.Failed(channelLogin, "no user in response");

            var displayName = String(user.Value, "displayName");
            if (string.IsNullOrWhiteSpace(displayName)) displayName = channelLogin;
            var isPartner = Bool(user.Value, "roles", "isPartner");
            var isAffiliate = Bool(user.Value, "roles", "isAffiliate");

            var candidates = new List<(string?, string?)>();

            // 1. socialMedias{name url}
            if (user.Value.TryGetProperty("channel", out var channel)
                && channel.TryGetProperty("socialMedias", out var socials)
                && socials.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var social in socials.EnumerateArray())
                {
                    candidates.Add((String(social, "name"), String(social, "url")));
                }
            }

            // 2. panels (DefaultPanel fragments): linkURL + urls inside the description markdown.
            if (channel.ValueKind == System.Text.Json.JsonValueKind.Object
                && channel.TryGetProperty("panels", out var panels)
                && panels.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var panel in panels.EnumerateArray())
                {
                    var title = String(panel, "title");
                    var linkUrl = String(panel, "linkURL");
                    candidates.Add((title, linkUrl));
                    var description = String(panel, "description");
                    foreach (var (label, url) in ExtractMarkdownLinks(description))
                        candidates.Add((label ?? title, url));
                    // Some panels nest the fragment under the typename key; scan one level for a
                    // "DefaultPanel" object too.
                    if (!panel.TryGetProperty("linkURL", out _)
                        && panel.TryGetProperty("DefaultPanel", out var defaultPanel)
                        && defaultPanel.ValueKind == System.Text.Json.JsonValueKind.Object)
                    {
                        var dpLink = String(defaultPanel, "linkURL");
                        candidates.Add((String(defaultPanel, "title"), dpLink));
                        foreach (var (label, url) in ExtractMarkdownLinks(String(defaultPanel, "description")))
                            candidates.Add((label ?? String(defaultPanel, "title"), url));
                    }
                }
            }

            var links = TwitchSupportLinks.Build(candidates);

            // Stream block: id/title/viewersCount/restriction{type}. Absent when offline.
            var stream = new TwitchStreamInfo(null, null, null, null);
            if (channel.ValueKind == System.Text.Json.JsonValueKind.Object
                && channel.TryGetProperty("stream", out var streamElement)
                && streamElement.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                int? viewers = streamElement.TryGetProperty("viewersCount", out var v)
                               && v.ValueKind == System.Text.Json.JsonValueKind.Number
                               && v.TryGetInt32(out var n) ? n : null;
                string? restriction = null;
                if (streamElement.TryGetProperty("restriction", out var r)
                    && r.ValueKind == System.Text.Json.JsonValueKind.Object)
                    restriction = String(r, "type");
                stream = new TwitchStreamInfo(String(streamElement, "id"), String(streamElement, "title"),
                    viewers, restriction);
            }

            return new TwitchSupportResult(true, channelLogin, displayName!, isPartner, isAffiliate,
                links, stream, null);
        }
        catch (Exception e)
        {
            return TwitchSupportResult.Failed(channelLogin, $"parse failed: {e.GetType().Name}");
        }
    }

    /// <summary>The <c>href="..."</c> or bare-URL links inside a panel description markdown
    /// blob. Returns (label=null, url) pairs; the caller uses the panel title as label.</summary>
    public static IEnumerable<(string?, string?)> ExtractMarkdownLinks(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) yield break;
        var i = 0;
        var t = text!;
        while (i < t.Length)
        {
            var start = t.IndexOf("https://", i, StringComparison.OrdinalIgnoreCase);
            if (start < 0) yield break;
            var end = start;
            while (end < t.Length && !char.IsWhiteSpace(t[end]) && t[end] != ')' && t[end] != ']'
                   && t[end] != '"' && t[end] != '<' && t[end] != '>')
                end++;
            // Stop at a trailing punctuation that is not part of the URL.
            var url = t[start..end].TrimEnd('.', ',', ';', ':');
            if (url.Length > "https://".Length) yield return (null, url);
            i = end;
        }
    }

    private static System.Text.Json.JsonElement? Navigation(System.Text.Json.JsonElement root, params string[] path)
    {
        var current = root;
        foreach (var step in path)
        {
            if (current.ValueKind != System.Text.Json.JsonValueKind.Object
                || !current.TryGetProperty(step, out current))
                return null;
        }
        return current;
    }

    private static string? String(System.Text.Json.JsonElement parent, string property)
    {
        if (parent.ValueKind != System.Text.Json.JsonValueKind.Object) return null;
        if (!parent.TryGetProperty(property, out var value)) return null;
        return value.ValueKind == System.Text.Json.JsonValueKind.String ? value.GetString() : null;
    }

    private static bool Bool(System.Text.Json.JsonElement parent, string obj, string property)
    {
        if (parent.ValueKind != System.Text.Json.JsonValueKind.Object) return false;
        if (!parent.TryGetProperty(obj, out var objElement)
            || objElement.ValueKind != System.Text.Json.JsonValueKind.Object) return false;
        if (!objElement.TryGetProperty(property, out var value)
            || value.ValueKind != System.Text.Json.JsonValueKind.True) return false;
        return true;
    }
}
