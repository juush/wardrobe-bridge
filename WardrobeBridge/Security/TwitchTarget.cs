using System.Globalization;
using System.Text;

namespace WardrobeBridge.Security;

/// <summary>
/// Pure, testable parser for a pasted Twitch link. It answers one question: is this a Twitch
/// URL the Overture app can play, and in which shape (VOD, clip, live channel)? No Dalamud, no
/// ImGui, no network — WardrobeBridge.Tests pins every branch.
///
/// The rules mirror the sibling AetherPhone's <c>MediaSource.Twitch</c> link grammar: the
/// twitch.tv / www. / m. web hosts, clips.twitch.tv, and player.twitch.tv embeds; a channel
/// name is 1–25 chars of <c>[A-Za-z0-9_]</c> (deliberately NO '-', Twitch never puts one in a
/// channel name) and is rejected when it is one of Twitch's reserved first path segments
/// (directory, videos, settings, …). A VOD id is 1–20 digits; a clip id is 1–128 chars of
/// <c>[A-Za-z0-9_-]</c>. Links carrying userinfo or a non-default port are refused outright —
/// they are not trustworthy Twitch links.
///
/// A <c>?t=</c> / <c>?start=</c> / <c>?time_continue=</c> / <c>?time=</c> (or a <c>#t=</c>
/// fragment) is parsed to a start offset in whole seconds; the offset only ever applies to a
/// VOD, never to a live channel.
/// </summary>
public readonly record struct TwitchTarget(
    TwitchTarget.LinkKind Kind,
    string Id,
    string NormalizedUrl,
    int StartSeconds)
{
    /// <summary>The three playable Twitch shapes, plus the "not a Twitch link" rejection.</summary>
    public enum LinkKind
    {
        NotTwitch = 0,
        Vod = 1,
        Clip = 2,
        Live = 3,
    }

    public bool IsTwitch => Kind != LinkKind.NotTwitch;

    /// <summary>The rejection sentinel: not a Twitch link.</summary>
    public static TwitchTarget NotTwitch { get; } =
        new(LinkKind.NotTwitch, string.Empty, string.Empty, 0);

    // ---- channel rules -----------------------------------------------------------------------

    /// <summary>Twitch channel names are at most 25 characters.</summary>
    public const int MaxChannelLength = 25;

    /// <summary>First path segments that are Twitch site routes, not channel names. Compared
    /// case-insensitively. Mirrors AetherPhone's list.</summary>
    public static readonly IReadOnlyList<string> ReservedChannels =
    [
        "directory", "videos", "settings", "search", "login", "signup", "subscriptions",
        "downloads", "wallet", "inventory", "drops", "jobs", "turbo", "friends", "following",
        "messages", "p", "popout", "embed", "clip", "clips",
    ];

    private static readonly HashSet<string> ReservedChannelSet =
        new(ReservedChannels, StringComparer.OrdinalIgnoreCase);

    /// <summary>Parse a pasted link. Null, empty, malformed, or non-Twitch input returns
    /// <see cref="TwitchTarget.NotTwitch"/> (never throws).</summary>
    public static TwitchTarget Parse(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return NotTwitch;
        var trimmed = input!.Trim();

        // TryCreate accepts relative strings; require an absolute http(s) URI.
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var link)) return NotTwitch;
        if (link.Scheme is not ("http" or "https")) return NotTwitch;
        // A link with credentials in it is not a link we trust as a Twitch page.
        if (!string.IsNullOrEmpty(link.UserInfo)) return NotTwitch;
        // Only the default port is accepted; a :8443 Twitch URL is somebody's proxy, not Twitch.
        if (!link.IsDefaultPort) return NotTwitch;

        var host = link.Host.ToLowerInvariant();
        var parts = PathParts(link);
        var query = ParseQuery(link.Query, stripQuestionMark: true);
        var start = StartTime(query, link.Fragment);

        if (host == "clips.twitch.tv")
        {
            var clip = parts switch
            {
                ["embed"] => ClipId(query.GetValueOrDefault("clip")),
                [var single] => ClipId(single),
                _ => null,
            };
            return clip is null ? NotTwitch : MakeClip(clip);
        }

        if (host == "player.twitch.tv" && link.AbsolutePath == "/")
        {
            if (query.TryGetValue("channel", out var channel))
            {
                var live = Channel(channel);
                return live is null ? NotTwitch : MakeLive(live, start);
            }
            var video = query.GetValueOrDefault("video");
            if (video is { Length: > 1 } && video[0] is 'v' or 'V')
            {
                var vod = RecordingId(video[1..]);
                return vod is null ? NotTwitch : MakeVod(vod, start);
            }
            return NotTwitch;
        }

        if (host is not ("twitch.tv" or "www.twitch.tv" or "m.twitch.tv"))
            return NotTwitch;

        switch (parts)
        {
            case ["videos", var video]:
            {
                var vod = RecordingId(video);
                return vod is null ? NotTwitch : MakeVod(vod, start);
            }
            case [var channel, "clip", var clip]:
            {
                if (Channel(channel) is null) return NotTwitch;
                var id = ClipId(clip);
                return id is null ? NotTwitch : MakeClip(id);
            }
            case [var channel]:
            {
                var live = Channel(channel);
                return live is null ? NotTwitch : MakeLive(live, start);
            }
            default:
                return NotTwitch;
        }
    }

    private static TwitchTarget MakeVod(string id, int start)
    {
        var url = $"https://www.twitch.tv/videos/{id}";
        if (start > 0) url += $"?t={start.ToString(CultureInfo.InvariantCulture)}s";
        return new TwitchTarget(LinkKind.Vod, id, url, start);
    }

    private static TwitchTarget MakeClip(string id)
        => new(LinkKind.Clip, id, $"https://clips.twitch.tv/{id}", 0);

    private static TwitchTarget MakeLive(string channel, int start)
        => new(LinkKind.Live, channel.ToLowerInvariant(), $"https://www.twitch.tv/{channel.ToLowerInvariant()}",
            // A live channel has no meaningful seek offset; the timestamp is dropped.
            0);

    /// <summary>The path split on '/', with the leading slash stripped and a trailing slash
    /// ignored. "/foo/" and "/foo" both give ["foo"].</summary>
    private static string[] PathParts(Uri link)
    {
        var path = link.AbsolutePath.StartsWith('/') ? link.AbsolutePath[1..] : link.AbsolutePath;
        if (path.EndsWith('/')) path = path[..^1];
        return path.Length == 0 ? Array.Empty<string>() : path.Split('/');
    }

    /// <summary>A channel name: 1..25 chars of [A-Za-z0-9_] and not a reserved Twitch route.</summary>
    public static string? Channel(string? channel)
    {
        if (string.IsNullOrEmpty(channel)) return null;
        if (channel!.Length > MaxChannelLength) return null;
        if (!IsValidId(channel, allowDash: false)) return null;
        if (ReservedChannelSet.Contains(channel)) return null;
        return channel;
    }

    /// <summary>A VOD id: 1..20 decimal digits.</summary>
    public static string? RecordingId(string? id)
    {
        if (string.IsNullOrEmpty(id) || id!.Length > 20) return null;
        foreach (var c in id)
            if (c is < '0' or > '9') return null;
        return id;
    }

    /// <summary>A clip id: 1..128 chars of [A-Za-z0-9_-].</summary>
    public static string? ClipId(string? id)
    {
        if (string.IsNullOrEmpty(id) || id!.Length > 128) return null;
        return IsValidId(id, allowDash: true) ? id : null;
    }

    /// <summary>The id charset: ASCII letters/digits, plus '_' and (when allowed) '-'.</summary>
    public static bool IsValidId(string id, bool allowDash)
    {
        foreach (var c in id)
        {
            var ok = char.IsAsciiLetterOrDigit(c) || c == '_' || (allowDash && c == '-');
            if (!ok) return false;
        }
        return id.Length > 0;
    }

    /// <summary>Hand-rolled query parsing (no System.Web dependency, and it tolerates the
    /// percent-encoded / repeated keys a pasted link carries). Keys are case-insensitive;
    /// the first value of a key wins.</summary>
    private static Dictionary<string, string> ParseQuery(string query, bool stripQuestionMark)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var text = query;
        if (stripQuestionMark && text.StartsWith('?')) text = text[1..];
        if (text.Length == 0) return result;
        foreach (var pair in text.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var key = eq >= 0 ? pair[..eq] : pair;
            var value = eq >= 0 ? pair[(eq + 1)..] : string.Empty;
            if (key.Length == 0) continue;
            var decodedKey = Uri.UnescapeDataString(key);
            if (!result.ContainsKey(decodedKey))
                result[decodedKey] = DecodeQueryValue(value);
        }
        return result;
    }

    private static string DecodeQueryValue(string value)
    {
        // A '+' in a query string means a space; Uri.UnescapeDataString does not do that.
        var spaced = value.Replace('+', ' ');
        try { return Uri.UnescapeDataString(spaced); }
        catch (UriFormatException) { return spaced; }
    }

    /// <summary>The start offset in whole seconds from the query/fragment, or 0. Accepts the
    /// Twitch/YouTube conventions: "90" (seconds), "90s", "1h2m3s", "1h2m", "2m3s", "1:02:03",
    /// "1:02". Garbage, negative, or out-of-range input yields 0. A value with a unit after a
    /// larger unit ('s' before 'h', etc.) is rejected rather than half-applied.</summary>
    public static int StartTime(IReadOnlyDictionary<string, string> query, string fragment)
    {
        query.TryGetValue("t", out var value);
        value ??= query.GetValueOrDefault("start");
        value ??= query.GetValueOrDefault("time_continue");
        value ??= query.GetValueOrDefault("time");

        if (value is null && fragment.Length > 1)
        {
            var fragQuery = ParseQuery(fragment[1..], stripQuestionMark: false);
            fragQuery.TryGetValue("t", out value);
        }

        if (string.IsNullOrWhiteSpace(value)) return 0;
        var parsed = ParseStartValue(value!.Trim());
        return parsed > int.MaxValue ? 0 : (int)parsed;
    }

    // The clock forms "h:mm:ss" and "m:ss" (and "mm:ss").
    private static readonly string[] ClockFormats = [@"h\:mm\:ss", @"hh\:mm\:ss", @"m\:ss", @"mm\:ss"];

    private static long ParseStartValue(string value)
    {
        if (value.Contains(':'))
            return TimeSpan.TryParseExact(value, ClockFormats, CultureInfo.InvariantCulture, out var clock)
                ? (long)clock.TotalSeconds
                : 0;

        var total = 0L;
        var lastUnit = int.MaxValue;
        var remaining = value.AsSpan();
        while (!remaining.IsEmpty)
        {
            var end = remaining.IndexOfAnyExceptInRange('0', '9');
            var digits = end < 0 ? remaining : remaining[..end];
            if (digits.IsEmpty) return 0;
            if (!int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var amount)) return 0;

            var unit = end < 0
                ? 1
                : char.ToLowerInvariant(remaining[end]) switch
                {
                    'h' => 3600,
                    'm' => 60,
                    's' => 1,
                    _ => 0,
                };
            if (unit == 0 || unit >= lastUnit) return 0;
            total += (long)amount * unit;
            lastUnit = unit;
            remaining = end < 0 ? default : remaining[(end + 1)..];
        }
        return total;
    }
}
