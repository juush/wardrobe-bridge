using System.Globalization;
using System.Text;

namespace WardrobeBridge.Security;

/// <summary>One parsed Twitch chat line (anonymous read: no badges images, no third-party
/// emotes in this slice — the text is rendered plain).</summary>
public readonly record struct TwitchChatLine(
    string Name,
    string? DisplayName,
    string Text,
    string? Color,
    string? Badges,
    string? Id,
    bool IsMod,
    bool IsSubscriber,
    bool IsBroadcaster,
    long SentTimestampMs)
{
    /// <summary>The name to show: the display-name tag when present, else the fallback.</summary>
    public string ShownName => string.IsNullOrWhiteSpace(DisplayName) ? Name : DisplayName!;
}

/// <summary>What an IRC line means to the client. Pure parsing: the client only acts on these.</summary>
public enum TwitchIrcKind
{
    /// <summary>Not a line we act on (blank, malformed, PRIVMSG from someone else's channel…).</summary>
    None = 0,
    /// <summary>PING from the server — answer PONG with the token.</summary>
    Ping = 1,
    /// <summary>The server confirmed our JOIN of our channel (353/366 or the JOIN echo).</summary>
    JoinConfirmed = 2,
    /// <summary>RECONNECT — the server asks us to reconnect cleanly.</summary>
    Reconnect = 3,
    /// <summary>A chat message (PRIVMSG) with its parsed tags.</summary>
    Chat = 4,
    /// <summary>USERNOTICE — a sub/resub/raid/announcement banner line.</summary>
    UserNotice = 5,
    /// <summary>The server refuses us (NOTICE/LOGIN_FAILED/USER…): surface the text.</summary>
    Notice = 6,
}

/// <summary>One line parsed to its kind plus the fields the client needs.</summary>
public readonly record struct TwitchIrcAction(
    TwitchIrcKind Kind,
    string? PongToken = null,
    string? Text = null,
    TwitchChatLine? Chat = null)
{
    public static TwitchIrcAction None { get; } = new(TwitchIrcKind.None);
}

/// <summary>
/// PURE Twitch IRC-over-TLS parser (anonymous read: PASS SCHMOOPIIE, NICK justinfanNNN,
/// CAP REQ :twitch.tv/tags twitch.tv/commands). No socket, no thread, no Dalamud — the client
/// (<c>TwitchIrcClient</c>) owns the TCP/TLS connection and feeds raw lines to
/// <see cref="Parse"/>; WardrobeBridge.Tests walks every branch, including malformed input.
///
/// A Twitch IRC line is either "<c>@tag=value;key=value :prefix COMMAND params :trailing</c>"
/// or the plain "PING :tmi.twitch.tv" form. Tags are escaped (\\s = space, \\: = semicolon,
/// \\ = backslash); the tag list is bounded so a hostile server cannot blow up memory.
/// </summary>
public static class TwitchChatParse
{
    /// <summary>Hard cap on a single IRC line (chars). Twitch caps at 2048; a longer line is
    /// dropped by the client and (defensively) by the parser.</summary>
    public const int MaxLineLength = 2048;

    /// <summary>Cap on the tag blob so a hostile line cannot allocate a huge dictionary.</summary>
    public const int MaxTagChars = 2048;

    /// <summary>The anonymous-join nickname prefix: justinfan plus 4–8 random digits.</summary>
    public const string JustinfanPrefix = "justinfan";

    /// <summary>Default IRC host/ports: TLS first, plaintext fallback (the client prefers 6697).</summary>
    public const string DefaultHost = "irc.chat.twitch.tv";
    public const int TlsPort = 6697;
    public const int PlainPort = 6667;

    /// <summary>Build the anonymous about-to-login handshake (CAP REQ + PASS + NICK). Returns the
    /// exact CRLF-terminated lines the client writes after connecting.</summary>
    public static IReadOnlyList<string> Handshake(string nick)
    {
        return
        [
            "CAP REQ :twitch.tv/tags twitch.tv/commands\r\n",
            "PASS SCHMOOPIIE\r\n",
            $"NICK {nick}\r\n",
        ];
    }

    /// <summary>The JOIN line for a channel login.</summary>
    public static string JoinLine(string login) => $"JOIN #{login.ToLowerInvariant()}\r\n";

    /// <summary>The anonymous nick: justinfan plus <paramref name="digits"/> random digits.</summary>
    public static string AnonymousNick(Random? random = null, int digits = 8)
    {
        var rng = random ?? Random.Shared;
        var span = Math.Clamp(digits, 4, 8);
        var lo = (int)Math.Pow(10, span - 1);
        var hi = (int)Math.Pow(10, span);
        var n = rng.Next(lo, hi);
        return JustinfanPrefix + n.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Parse one raw IRC line (CRLF already stripped or not). Never throws on malformed
    /// input: anything unrecognised is <see cref="TwitchIrcKind.None"/>.</summary>
    public static TwitchIrcAction Parse(string? rawLine)
    {
        if (string.IsNullOrEmpty(rawLine)) return TwitchIrcAction.None;
        if (rawLine!.Length > MaxLineLength) return TwitchIrcAction.None;
        var line = rawLine.TrimEnd('\r', '\n');
        if (line.Length == 0) return TwitchIrcAction.None;

        Dictionary<string, string>? tags = null;
        var pos = 0;

        // "@tag=value;..." prefix
        if (line[0] == '@')
        {
            var space = line.IndexOf(' ');
            if (space < 0) return TwitchIrcAction.None;
            var tagBlob = line.AsSpan(1, space - 1);
            if (tagBlob.Length > MaxTagChars) return TwitchIrcAction.None;
            tags = ParseTags(tagBlob.ToString());
            pos = space + 1;
        }

        // ":prefix" (ignored for our purposes — the name comes from the tags or trailing, not the
        // prefix; a PRIVMSG prefix is ":name!name@name.tmi.twitch.tv" which we do not trust over
        // the display-name tag).
        if (pos < line.Length && line[pos] == ':')
        {
            var space = line.IndexOf(' ', pos);
            if (space < 0) return TwitchIrcAction.None;
            pos = space + 1;
        }
        if (pos >= line.Length) return TwitchIrcAction.None;

        // COMMAND
        var cmdEnd = line.IndexOf(' ', pos);
        var command = cmdEnd < 0 ? line[pos..] : line[pos..cmdEnd];
        var restStart = cmdEnd < 0 ? line.Length : cmdEnd + 1;
        var rest = restStart <= line.Length ? line[restStart..] : string.Empty;

        switch (command.ToUpperInvariant())
        {
            case "PING":
                return TwitchIrcActionForPing(rest);

            case "RECONNECT":
                return new TwitchIrcAction(TwitchIrcKind.Reconnect);

            case "PRIVMSG":
                return ParsePrivmsg(tags, rest);

            case "USERNOTICE":
                return ParseUserNotice(tags, rest);

            case "JOIN":
                return new TwitchIrcAction(TwitchIrcKind.JoinConfirmed, Text: rest.Trim());

            case "366":   // end of names list: the JOIN is fully confirmed
                return new TwitchIrcAction(TwitchIrcKind.JoinConfirmed, Text: rest.Trim());

            case "NOTICE":
            {
                // "NOTICE * :Login authentication failed" — the first token is the target ("*"),
                // the trailing is the text.
                var (_, noticeText) = SplitTrailing(rest);
                if (noticeText is not null)
                    return new TwitchIrcAction(TwitchIrcKind.Notice, Text: noticeText);
                return new TwitchIrcAction(TwitchIrcKind.Notice, Text: StripLeadingColon(rest));
            }

            case "353":   // names list chunk — not our confirmation trigger
            case "001":   // welcome
            case "002":
            case "003":
            case "004":
            case "375":
            case "372":
            case "376":
            case "CAP":
            case "PONG":
                return TwitchIrcAction.None;

            default:
                return TwitchIrcAction.None;
        }
    }

    private static TwitchIrcAction TwitchIrcActionForPing(string rest)
    {
        // "PING :tmi.twitch.tv" -> token "tmi.twitch.tv"; a bare "PING" carries no token (the
        // client answers with its own anyway).
        var token = StripLeadingColon(rest).Trim();
        return new TwitchIrcAction(TwitchIrcKind.Ping,
            PongToken: token.Length == 0 ? null : token);
    }

    private static TwitchIrcAction ParsePrivmsg(Dictionary<string, string>? tags, string rest)
    {
        // "PRIVMSG #channel :text" (the channel is the first token, the text after the first " :")
        var (channel, text) = SplitTrailing(rest);
        if (text is null) return TwitchIrcAction.None;
        if (!channel.StartsWith('#')) return TwitchIrcAction.None;

        // With the tags capability the login tag is present (Twitch always sends it when
        // twitch.tv/tags is ACKed); when it is missing we fall back to the generic "viewer" name
        // rather than trusting the IRC prefix's nickname.
        var chat = BuildChatLine(tags, text);
        if (chat is null) return TwitchIrcAction.None;
        return new TwitchIrcAction(TwitchIrcKind.Chat, Chat: chat.Value, Text: chat.Value.Text);
    }

    private static TwitchIrcAction ParseUserNotice(Dictionary<string, string>? tags, string rest)
    {
        // USERNOTICE #channel :system message (e.g. a subscription banner). Built as a chat
        // line so the UI can show the banner text with the system username ("twitch").
        var (channel, text) = SplitTrailing(rest);
        if (text is null || !channel.StartsWith('#')) return TwitchIrcAction.None;
        var line = BuildChatLine(tags, text, defaultName: "twitch");
        if (line is null) return TwitchIrcAction.None;
        return new TwitchIrcAction(TwitchIrcKind.UserNotice, Chat: line.Value, Text: line.Value.Text);
    }

    private static TwitchChatLine? BuildChatLine(
        Dictionary<string, string>? tags, string text, string defaultName = "viewer")
    {
        if (text.Length == 0) return null;

        string? Tag(string key) => tags is not null && tags.TryGetValue(key, out var v) ? v : null;

        var login = Tag("login") ?? defaultName;
        var displayName = Tag("display-name");
        if (string.IsNullOrWhiteSpace(displayName)) displayName = null;
        var name = string.IsNullOrWhiteSpace(login) ? defaultName : login;

        var badges = Tag("badges");
        var mod = Tag("mod") == "1" || HasBadge(badges, "moderator");
        var broadcaster = HasBadge(badges, "broadcaster");
        var subscriber = Tag("subscriber") == "1" || HasBadge(badges, "subscriber") || HasBadge(badges, "founder");

        var color = Tag("color");
        if (! IsValidColor(color)) color = null;
        var id = Tag("id");
        var sent = ParseTimestamp(Tag("tmi-sent-ts"));

        var cleanText = CollapseControl(text);
        if (cleanText.Length == 0) return null;

        return new TwitchChatLine(name, displayName, cleanText, color, badges, id, mod, subscriber,
            broadcaster, sent);
    }

    private static bool HasBadge(string? badges, string badge)
        => !string.IsNullOrEmpty(badges)
           && badges!.Contains(badge + "/", StringComparison.OrdinalIgnoreCase);

    private static bool IsValidColor(string? color)
    {
        if (string.IsNullOrEmpty(color) || color!.Length != 7 || color[0] != '#') return false;
        for (var i = 1; i < 7; i++)
        {
            var c = color[i];
            if (!char.IsAsciiHexDigit(c)) return false;
        }
        return true;
    }

    private static long ParseTimestamp(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return 0;
        return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms) ? ms : 0;
    }

    /// <summary>Strip control characters (CR/LF/tab and C0) from chat text so a crafted message
    /// cannot break the layout or the scrollback. Whitespace runs collapse to one space.</summary>
    private static string CollapseControl(string text)
    {
        var sb = new StringBuilder(text.Length);
        var lastSpace = true;
        foreach (var ch in text)
        {
            if (ch is '\r' or '\n' or '\t' or '\0')
            {
                if (!lastSpace) sb.Append(' ');
                lastSpace = true;
                continue;
            }
            if (char.IsControl(ch)) continue;
            if (ch == ' ')
            {
                if (!lastSpace) sb.Append(' ');
                lastSpace = true;
                continue;
            }
            sb.Append(ch);
            lastSpace = false;
        }
        return sb.ToString().Trim();
    }

    /// <summary>Split "channel :trailing text" into (channel, text). The trailing starts at the
    /// first " :" (the IRC trailing delimiter). Returns (rest, null) when there is none.</summary>
    private static (string Channel, string? Text) SplitTrailing(string rest)
    {
        var marker = rest.IndexOf(" :", StringComparison.Ordinal);
        if (marker < 0) return (rest.Trim(), null);
        var channel = rest[..marker].Trim();
        var text = rest[(marker + 2)..];
        return (channel, text);
    }

    private static string StripLeadingColon(string rest)
    {
        var t = rest.TrimStart();
        return t.StartsWith(':') ? t[1..].Trim() : t.Trim();
    }

    /// <summary>Parse the IRC tag blob "k=v;k=v" into a dictionary. Unescapes the IRCv3 escapes
    /// (\\:→;, \\s→space, \\→\\). Never throws.</summary>
    public static Dictionary<string, string> ParseTags(string blob)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (blob.Length == 0) return result;
        foreach (var part in blob.Split(';'))
        {
            if (part.Length == 0) continue;
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            var key = part[..eq];
            var value = Unescape(part[(eq + 1)..]);
            result[key] = value;
        }
        return result;
    }

    /// <summary>IRCv3 tag value unescape.</summary>
    private static string Unescape(string value)
    {
        if (value.IndexOf('\\') < 0) return value;
        var sb = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c == '\\' && i + 1 < value.Length)
            {
                var next = value[++i];
                sb.Append(next switch
                {
                    ':' => ';',
                    's' => ' ',
                    'r' => '\r',
                    'n' => '\n',
                    '\\' => '\\',
                    _ => next,
                });
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }
}
