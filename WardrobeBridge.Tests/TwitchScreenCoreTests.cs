using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// PURE Twitch screen copy rules: chat line formatting, the pill list (Subscribe always
/// present, lookup links appended, no duplicate subs route), the subscriber-only chip, the
/// audio-only line, the lookup facts line.
/// </summary>
public class TwitchScreenCoreTests
{
    private static TwitchChatLine Line(string name, string? display, string text)
        => new(name, display, text, null, null, null, false, false, false, 0);

    [Fact]
    public void Chat_line_is_name_colon_text_with_whitespace_collapsed()
    {
        Assert.Equal("Alice: hello world", TwitchScreenCore.FormatLine(Line("alice", "Alice", " hello\nworld "), false));
        Assert.Equal("hello world", TwitchScreenCore.FormatLine(Line("", null, "hello\tworld"), true));
        Assert.Equal("viewer: hi", TwitchScreenCore.FormatLine(Line("viewer", null, "hi"), false));
    }

    [Fact]
    public void Control_characters_are_dropped()
    {
        Assert.Equal("abc", TwitchScreenCore.Collapse("a\u0001b\u0007c"));
        Assert.Equal("a b", TwitchScreenCore.Collapse("a\r\nb"));
        Assert.Equal("", TwitchScreenCore.Collapse(null));
    }

    [Fact]
    public void Heading_is_the_channel_or_chat()
    {
        Assert.Equal("#somestreamer", TwitchScreenCore.ChatHeading("SomeStreamer"));
        Assert.Equal("#somestreamer", TwitchScreenCore.ChatHeading("#somestreamer"));
        Assert.Equal("Chat", TwitchScreenCore.ChatHeading(null));
        Assert.Equal("Chat", TwitchScreenCore.ChatHeading(" "));
    }

    [Fact]
    public void Pills_always_include_subscribe_first_even_without_a_lookup()
    {
        var pills = TwitchScreenCore.Pills("SomeStreamer", null);
        Assert.Single(pills);
        Assert.Equal("https://www.twitch.tv/subs/somestreamer", pills[0].Url);
        Assert.Equal(TwitchSupportKind.TwitchSubs, pills[0].Kind);
    }

    [Fact]
    public void Pills_append_lookup_links_and_dedupe_the_subs_route()
    {
        var lookup = new TwitchSupportResult(true, "somestreamer", "SomeStreamer", false, false,
            new[]
            {
                new TwitchSupportLink(TwitchSupportKind.TwitchSubs, "Subscribe", "https://www.twitch.tv/subs/somestreamer"),
                new TwitchSupportLink(TwitchSupportKind.KoFi, "Ko-fi", "https://ko-fi.com/some"),
                new TwitchSupportLink(TwitchSupportKind.Patreon, "Patreon", "https://www.patreon.com/some"),
            },
            new TwitchStreamInfo(null, null, null, null), null);

        var pills = TwitchScreenCore.Pills("somestreamer", lookup);
        Assert.Equal(3, pills.Count);
        Assert.Equal(TwitchSupportKind.TwitchSubs, pills[0].Kind);
        Assert.Equal(TwitchSupportKind.KoFi, pills[1].Kind);
        Assert.Equal(TwitchSupportKind.Patreon, pills[2].Kind);
    }

    [Fact]
    public void Failed_lookup_still_only_shows_subscribe()
    {
        var failed = TwitchSupportResult.Failed("somestreamer", "HTTP 500");
        var pills = TwitchScreenCore.Pills("somestreamer", failed);
        Assert.Single(pills);
        Assert.Equal(TwitchSupportKind.TwitchSubs, pills[0].Kind);
    }

    [Fact]
    public void Subscriber_chip_follows_the_stream_restriction()
    {
        var subOnly = new TwitchSupportResult(true, "a", "A", false, false, Array.Empty<TwitchSupportLink>(),
            new TwitchStreamInfo("1", "t", 5, "SUB_ONLY_LIVE"), null);
        Assert.True(TwitchScreenCore.ShowsSubscriberChip(subOnly));
        Assert.False(TwitchScreenCore.ShowsSubscriberChip(null));
        Assert.False(TwitchScreenCore.ShowsSubscriberChip(new TwitchSupportResult(true, "a", "A", false, false,
            Array.Empty<TwitchSupportLink>(), new TwitchStreamInfo("1", "t", 5, null), null)));
    }

    [Fact]
    public void Audio_only_line_matches_the_pinned_copy()
    {
        Assert.True(TwitchScreenCore.ShouldDrawAudioOnlyLine(TwitchVideoState.AudioOnly));
        Assert.True(TwitchScreenCore.ShouldDrawAudioOnlyLine(TwitchVideoState.Unavailable));
        Assert.Equal("video unavailable — playing audio only", TwitchScreenCore.AudioOnlyLine);
        Assert.Equal("Video unavailable — playing audio only", TwitchVideoPlan.StatusLine(TwitchVideoState.AudioOnly));
    }

    [Fact]
    public void Lookup_facts_are_empty_when_the_lookup_failed_and_composed_when_ok()
    {
        Assert.Equal("", TwitchScreenCore.LookupFacts(null));
        Assert.Equal("", TwitchScreenCore.LookupFacts(TwitchSupportResult.Failed("a", "x")));

        var ok = new TwitchSupportResult(true, "a", "Alice", false, false, Array.Empty<TwitchSupportLink>(),
            new TwitchStreamInfo("1", "Hello", 1234, null), null);
        var facts = TwitchScreenCore.LookupFacts(ok);
        Assert.Contains("Alice", facts);
        Assert.Contains("1,234 viewers", facts);
        Assert.Contains("Hello", facts);
    }

    [Fact]
    public void Truncate_adds_an_ellipsis_and_keeps_short_text()
    {
        Assert.Equal("", TwitchScreenCore.Truncate(null, 5));
        Assert.Equal("abc", TwitchScreenCore.Truncate("abc", 5));
        Assert.Equal("abc…", TwitchScreenCore.Truncate("abcdefgh", 3));
        Assert.Equal("…", TwitchScreenCore.Truncate("abc", 0));
    }
}
