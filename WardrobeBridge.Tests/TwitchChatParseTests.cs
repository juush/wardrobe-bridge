using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// PURE Twitch IRC-over-TLS parser: tags, PING/PONG, JOIN confirmation, RECONNECT hint,
/// PRIVMSG with badges/colour, USERNOTICE, and robustness against malformed lines.
/// </summary>
public class TwitchChatParseTests
{
    private const string Privmsg =
        "@badge-info=subscriber/3;badges=subscriber/3,premium/1;color=#1E90FF;" +
        "display-name=Alice;emotes=;id=abc-123;mod=0;room-id=1;subscriber=1;" +
        "tmi-sent-ts=1700000000000;user-id=2;user-type= :alice!alice@alice.tmi.twitch.tv " +
        "PRIVMSG #somechannel :hello world";

    [Fact]
    public void Parses_a_privmsg_with_tags()
    {
        var a = TwitchChatParse.Parse(Privmsg);
        Assert.Equal(TwitchIrcKind.Chat, a.Kind);
        var c = a.Chat!.Value;
        Assert.Equal("Alice", c.DisplayName);
        Assert.Equal("Alice", c.ShownName);
        Assert.Equal("hello world", c.Text);
        Assert.Equal("#1E90FF", c.Color);
        Assert.Equal("abc-123", c.Id);
        Assert.Equal("subscriber/3,premium/1", c.Badges);
        Assert.True(c.IsSubscriber);
        Assert.False(c.IsMod);
        Assert.False(c.IsBroadcaster);
        Assert.Equal(1700000000000L, c.SentTimestampMs);
    }

    [Fact]
    public void Parses_mod_and_broadcaster_badges()
    {
        const string mod = "@badges=moderator/1,subscriber/12;mod=1;display-name=Moddy; " +
                           ":moddy!moddy@moddy.tmi.twitch.tv PRIVMSG #chan :hi there";
        var c = TwitchChatParse.Parse(mod).Chat!.Value;
        Assert.True(c.IsMod);
        Assert.Equal("Moddy", c.DisplayName);
        Assert.Equal("hi there", c.Text);

        const string broadcaster = "@badges=broadcaster/1;display-name=Owner; " +
                                   ":owner!owner@owner.tmi.twitch.tv PRIVMSG #chan :welcome";
        var b = TwitchChatParse.Parse(broadcaster).Chat!.Value;
        Assert.True(b.IsBroadcaster);
    }

    [Fact]
    public void Pings_produce_the_pong_token()
    {
        var a = TwitchChatParse.Parse("PING :tmi.twitch.tv");
        Assert.Equal(TwitchIrcKind.Ping, a.Kind);
        Assert.Equal("tmi.twitch.tv", a.PongToken);
    }

    [Fact]
    public void A_bare_ping_still_pings()
    {
        var plain = TwitchChatParse.Parse("PING");
        Assert.Equal(TwitchIrcKind.Ping, plain.Kind);
        Assert.Null(plain.PongToken); // the client answers with its own token
    }

    [Fact]
    public void Join_confirmation_and_366_are_recognised()
    {
        Assert.Equal(TwitchIrcKind.JoinConfirmed,
            TwitchChatParse.Parse(":justinfan1234!justinfan1234@justinfan1234.tmi.twitch.tv JOIN #chan").Kind);
        Assert.Equal(TwitchIrcKind.JoinConfirmed,
            TwitchChatParse.Parse(":justinfan1234.tmi.twitch.tv 366 justinfan1234 #chan :End of /NAMES list").Kind);
    }

    [Fact]
    public void Reconnect_hint_is_surfaced()
    {
        Assert.Equal(TwitchIrcKind.Reconnect, TwitchChatParse.Parse(":tmi.twitch.tv RECONNECT").Kind);
        Assert.Equal(TwitchIrcKind.Reconnect, TwitchChatParse.Parse("RECONNECT").Kind);
    }

    [Fact]
    public void User_notice_becomes_a_banner_line()
    {
        const string notice = "@msg-id=sub;login=twitch;display-name=Twitch;color=#7c3aed;" +
                              "system-msg=alice\\ssubscribed\\sat\\sTier\\s1!;tmi-sent-ts=1700000000001;" +
                              " :tmi.twitch.tv USERNOTICE #chan :alice subscribed at Tier 1!";
        var a = TwitchChatParse.Parse(notice);
        Assert.Equal(TwitchIrcKind.UserNotice, a.Kind);
        Assert.Equal("alice subscribed at Tier 1!", a.Chat!.Value.Text);
        Assert.Equal("Twitch", a.Chat!.Value.DisplayName);
        Assert.Equal(1700000000001L, a.Chat!.Value.SentTimestampMs);
    }

    [Fact]
    public void Notice_keeps_the_text()
    {
        var a = TwitchChatParse.Parse(":tmi.twitch.tv NOTICE * :Login authentication failed");
        Assert.Equal(TwitchIrcKind.Notice, a.Kind);
        Assert.Equal("Login authentication failed", a.Text);
    }

    [Fact]
    public void Escaped_tag_values_are_unescaped()
    {
        var tags = TwitchChatParse.ParseTags("system-msg=alice\\ssubscribed\\sat\\sTier\\s1;id=1");
        Assert.Equal("alice subscribed at Tier 1", tags["system-msg"]);
        var semicolon = TwitchChatParse.ParseTags("a=one\\:two");
        Assert.Equal("one;two", semicolon["a"]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("garbage that is not irc")]
    [InlineData("@tags-only-no-space")]
    [InlineData("PRIVMSG #chan no-trailing-marker")]
    [InlineData("PRIVMSG notachannel :text")]
    [InlineData(":prefixwithoutspace")]
    [InlineData("CAP * ACK :twitch.tv/tags twitch.tv/commands")]
    [InlineData(":tmi.twitch.tv 001 justinfan1234 :Welcome, GLHF!")]
    [InlineData(":tmi.twitch.tv 353 justinfan1234 = #chan :a b c")]
    public void Malformed_or_uninteresting_lines_yield_none(string? line)
    {
        Assert.Equal(TwitchIrcKind.None, TwitchChatParse.Parse(line).Kind);
    }

    [Fact]
    public void Overlong_lines_are_dropped()
    {
        var longLine = "@id=1; " + ":a!a@a PRIVMSG #c :" + new string('x', TwitchChatParse.MaxLineLength);
        Assert.Equal(TwitchIrcKind.None, TwitchChatParse.Parse(longLine).Kind);
    }

    [Fact]
    public void Control_characters_are_stripped_from_chat_text()
    {
        var line = "@display-name=Bob; :bob!bob@bob PRIVMSG #c :hi\r\nthere\t\tworld";
        var c = TwitchChatParse.Parse(line).Chat!.Value;
        Assert.Equal("hi there world", c.Text);
        Assert.DoesNotContain('\n', c.Text);
        Assert.DoesNotContain('\t', c.Text);
    }

    [Fact]
    public void Bad_colours_are_dropped()
    {
        var line = "@color=red;display-name=Bob; :bob!bob@bob PRIVMSG #c :hello";
        Assert.Null(TwitchChatParse.Parse(line).Chat!.Value.Color);

        var line2 = "@color=#12;display-name=Bob; :bob!bob@bob PRIVMSG #c :hello";
        Assert.Null(TwitchChatParse.Parse(line2).Chat!.Value.Color);
    }

    [Fact]
    public void Handshake_is_the_anon_cap_req_pass_and_nick()
    {
        var lines = TwitchChatParse.Handshake("justinfan1234");
        Assert.Equal(3, lines.Count);
        Assert.Equal("CAP REQ :twitch.tv/tags twitch.tv/commands\r\n", lines[0]);
        Assert.Equal("PASS SCHMOOPIIE\r\n", lines[1]);
        Assert.Equal("NICK justinfan1234\r\n", lines[2]);
    }

    [Fact]
    public void Join_line_lowercases_the_channel()
    {
        Assert.Equal("JOIN #somestreamer\r\n", TwitchChatParse.JoinLine("SomeStreamer"));
    }

    [Fact]
    public void Anonymous_nick_is_justinfan_plus_digits()
    {
        var nick = TwitchChatParse.AnonymousNick(new Random(1234), digits: 6);
        Assert.StartsWith("justinfan", nick);
        var digits = nick["justinfan".Length..];
        Assert.Equal(6, digits.Length);
        Assert.All(digits, ch => Assert.True(char.IsAsciiDigit(ch)));
        // The nickel is 4–8 digits (Twitch's anonymous rule).
        Assert.InRange(TwitchChatParse.AnonymousNick(digits: 4).Length, 13, 17);
        Assert.InRange(TwitchChatParse.AnonymousNick(digits: 99).Length, 13, 17);
    }
}
