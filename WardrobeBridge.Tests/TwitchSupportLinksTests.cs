using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// PURE Twitch support-link layer: the https-only host allowlist, the host-first classify
/// rule, the dedupe/order build, the Subscribe route, and the "never auto-open" shape.
/// </summary>
public class TwitchSupportLinksTests
{
    // ---- allowlist + https-only ------------------------------------------------------------

    [Theory]
    [InlineData("https://www.patreon.com/user", true)]
    [InlineData("https://ko-fi.com/user", true)]
    [InlineData("https://streamlabs.com/user/tip", true)]
    [InlineData("https://streamelements.com/user/tip", true)]
    [InlineData("https://tipeeestream.com/user/tip", true)]
    [InlineData("https://paypal.me/user", true)]
    [InlineData("https://www.twitch.tv/subs/user", true)]
    [InlineData("https://linktr.ee/user", true)]
    [InlineData("https://twitter.com/user", true)]
    [InlineData("https://x.com/user", true)]
    [InlineData("https://discord.gg/code", true)]
    [InlineData("https://youtube.com/@user", true)]
    [InlineData("https://instagram.com/user", true)]
    [InlineData("https://tiktok.com/@user", true)]
    public void Allows_the_expected_hosts(string url, bool allowed)
    {
        Assert.Equal(allowed, TwitchSupportLinks.IsAllowedHost(new Uri(url).Host));
    }

    [Theory]
    [InlineData("http://ko-fi.com/user")]          // http refused: https only
    [InlineData("javascript:alert(1)")]
    [InlineData("data:text/html,hi")]
    [InlineData("https://evil.example/support")]    // host not allowlisted
    [InlineData("https://ko-fi.com.evil.example/x")] // suffix-spoof not allowed (host ends .evil)
    [InlineData("https://user:pw@ko-fi.com/x")]      // credentials
    [InlineData("https://ko-fi.com:444/tip")]        // non-default port
    public void Refuses_non_https_or_non_allowlisted_urls(string url)
    {
        Assert.Null(TwitchSupportLinks.NormalizeUrl(url));
    }

    [Fact]
    public void Normalizes_an_allowed_url_to_absolute_uri()
    {
        Assert.Equal("https://ko-fi.com/user", TwitchSupportLinks.NormalizeUrl("  https://ko-fi.com/user  "));
    }

    // ---- classification: host first, then keyword ------------------------------------------

    [Theory]
    [InlineData("https://www.patreon.com/user", TwitchSupportKind.Patreon)]
    [InlineData("https://ko-fi.com/user", TwitchSupportKind.KoFi)]
    [InlineData("https://streamlabs.com/user", TwitchSupportKind.StreamLabs)]
    [InlineData("https://streamelements.com/user", TwitchSupportKind.StreamElements)]
    [InlineData("https://tipeeestream.com/user", TwitchSupportKind.Tip)]
    [InlineData("https://paypal.me/user", TwitchSupportKind.PayPal)]
    [InlineData("https://www.twitch.tv/subs/user", TwitchSupportKind.TwitchSubs)]
    [InlineData("https://linktr.ee/user", TwitchSupportKind.Linktree)]
    [InlineData("https://twitter.com/user", TwitchSupportKind.Social)]
    [InlineData("https://x.com/user", TwitchSupportKind.Social)]
    [InlineData("https://discord.gg/code", TwitchSupportKind.Social)]
    public void Classifies_by_host_first(string url, TwitchSupportKind expected)
    {
        Assert.Equal(expected, TwitchSupportLinks.Classify(url, label: null));
    }

    [Fact]
    public void A_host_beats_a_confusing_label()
    {
        // A ko-fi link labelled "Patreon" is still Ko-fi (host first).
        Assert.Equal(TwitchSupportKind.KoFi,
            TwitchSupportLinks.Classify("https://ko-fi.com/user", "Patreon"));
    }

    [Fact]
    public void A_non_allowlisted_host_falls_back_to_keywords()
    {
        Assert.Equal(TwitchSupportKind.Patreon, TwitchSupportLinks.Classify("https://example.org/x", "Patreon"));
        Assert.Equal(TwitchSupportKind.OtherSupport, TwitchSupportLinks.Classify("https://example.org/x", "Support me"));
    }

    // ---- build: dedupe, order, labels ------------------------------------------------------

    [Fact]
    public void Build_filters_dedupes_and_orders_subscribe_first()
    {
        var links = TwitchSupportLinks.Build(new (string?, string?)[]
        {
            ("Twitter", "https://twitter.com/u"),
            ("Patreon", "https://www.patreon.com/u"),
            ("Twin patreon", "https://www.patreon.com/u"),
            ("Bad", "http://ko-fi.com/u"),
            ("Support", "https://example.org/support"),
            ("Ko-fi", "https://ko-fi.com/u"),
        });

        Assert.Equal(3, links.Count); // dedupe dropped the twin patreon; http + non-allowlisted dropped
        Assert.Equal(TwitchSupportKind.Patreon, links[0].Kind);
        Assert.Equal(TwitchSupportKind.KoFi, links[1].Kind);
        Assert.Equal(TwitchSupportKind.Social, links[2].Kind);
        Assert.Equal("Patreon", links[0].ShortLabel);
        Assert.Equal("Ko-fi", links[1].ShortLabel);
    }

    [Fact]
    public void Subscribe_link_routes_to_the_subs_page()
    {
        var link = TwitchSupportLinks.SubscribeLink("SomeStreamer");
        Assert.Equal(TwitchSupportKind.TwitchSubs, link.Kind);
        Assert.Equal("Subscribe", link.ShortLabel);
        Assert.Equal("https://www.twitch.tv/subs/somestreamer", link.Url);
    }

    [Fact]
    public void Labels_are_collapsed_and_truncated_for_a_pill()
    {
        var link = TwitchSupportLinks.Build(new[] { ("  my   very long   panel   label that exceeds the pill width ", "https://ko-fi.com/u") })[0];
        Assert.Equal(TwitchSupportKind.KoFi, link.Kind);
        Assert.True(link.Label.Length <= 29);
        Assert.DoesNotContain("  ", link.Label);
    }

    // ---- stream restriction ----------------------------------------------------------------

    [Fact]
    public void Subscriber_only_restriction_is_detected()
    {
        Assert.True(new TwitchStreamInfo("1", "t", 10, "SUB_ONLY_LIVE").SubscriberOnly);
        Assert.False(new TwitchStreamInfo("1", "t", 10, null).SubscriberOnly);
        Assert.False(new TwitchStreamInfo("1", "t", 10, "").SubscriberOnly);
    }

    // ---- url kind of the classified link is always https -----------------------------------

    [Fact]
    public void Every_built_link_is_https()
    {
        var links = TwitchSupportLinks.Build(new[]
        {
            ("Patreon", "https://patreon.com/u"),
            ("Ko-fi", "https://ko-fi.com/u"),
            ("Twitch", "https://twitch.tv/subs/u"),
        });
        Assert.All(links, l => Assert.StartsWith("https://", l.Url));
    }

    // ---- GQL json extraction ---------------------------------------------------------------

    private const string Fixture = """
        {
          "data": {
            "user": {
              "id": "1",
              "displayName": "SomeStreamer",
              "roles": { "isPartner": true, "isAffiliate": true },
              "channel": {
                "socialMedias": [
                  { "name": "Twitter", "url": "https://twitter.com/some" },
                  { "name": "Bad", "url": "http://twitter.com/some" }
                ],
                "panels": [
                  { "id": "p1", "title": "Support me", "linkURL": "https://ko-fi.com/some", "description": null },
                  { "id": "p2", "title": "Patreon", "linkURL": null,
                    "description": "[Patreon](https://www.patreon.com/some) and https://example.org/x and https://evil.example/y" },
                  { "id": "p3", "title": "Links", "description": "https://linktr.ee/some." }
                ],
                "stream": {
                  "id": "s1",
                  "title": "Hello",
                  "viewersCount": 1234,
                  "restriction": { "type": "SUB_ONLY_LIVE" }
                }
              }
            }
          }
        }
        """;

    [Fact]
    public void Parses_channel_facts_and_links_from_a_gql_body()
    {
        var result = TwitchGqlParse.Parse("somestreamer", Fixture);
        Assert.True(result.Ok);
        Assert.Equal("somestreamer", result.ChannelLogin);
        Assert.Equal("SomeStreamer", result.DisplayName);
        Assert.True(result.IsPartner);
        Assert.True(result.IsAffiliate);
        Assert.Null(result.Error);
        Assert.Equal("s1", result.Stream.StreamId);
        Assert.Equal("Hello", result.Stream.Title);
        Assert.Equal(1234, result.Stream.ViewersCount);
        Assert.True(result.Stream.SubscriberOnly);

        Assert.Contains(result.Links, l => l.Kind == TwitchSupportKind.KoFi && l.Url == "https://ko-fi.com/some");
        Assert.Contains(result.Links, l => l.Kind == TwitchSupportKind.Patreon && l.Url == "https://www.patreon.com/some");
        Assert.Contains(result.Links, l => l.Kind == TwitchSupportKind.Linktree && l.Url == "https://linktr.ee/some");
        Assert.Contains(result.Links, l => l.Kind == TwitchSupportKind.Social && l.Url == "https://twitter.com/some");
        Assert.DoesNotContain(result.Links, l => l.Url.Contains("example"));
        Assert.DoesNotContain(result.Links, l => l.Url.StartsWith("http://"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("{\"data\":{\"user\":null}}")]
    [InlineData("{\"errors\":[{\"message\":\"nope\"}],\"data\":{\"user\":null}}")]
    public void Failed_or_malformed_bodies_return_a_failed_result(string? json)
    {
        var result = TwitchGqlParse.Parse("somestreamer", json);
        Assert.False(result.Ok);
        Assert.Equal("somestreamer", result.ChannelLogin);
        Assert.Equal("somestreamer", result.DisplayName);
        Assert.Empty(result.Links);
        Assert.False(result.Stream.SubscriberOnly);
        Assert.False(string.IsNullOrEmpty(result.Error));
    }

    [Fact]
    public void Body_over_the_cap_is_refused()
    {
        var huge = new string(' ', TwitchGqlParse.MaxResponseChars + 1);
        var result = TwitchGqlParse.Parse("x", huge);
        Assert.False(result.Ok);
        Assert.Contains("large", result.Error!);
    }

    [Fact]
    public void Nested_default_panel_fragment_is_scanned()
    {
        const string json = """
            {"data":{"user":{"displayName":"A","channel":{"panels":[
              {"__typename":"DefaultPanel","DefaultPanel":{"id":"d","title":"Tip","linkURL":"https://tipeeestream.com/a/tip","description":null}}
            ]}}}}
            """;
        var result = TwitchGqlParse.Parse("a", json);
        Assert.True(result.Ok);
        Assert.Contains(result.Links, l => l.Kind == TwitchSupportKind.Tip && l.Url == "https://tipeeestream.com/a/tip");
    }

    [Fact]
    public void Offline_channel_has_empty_stream_info()
    {
        var result = TwitchGqlParse.Parse("a", "{\"data\":{\"user\":{\"displayName\":\"A\",\"channel\":{\"stream\":null}}}}");
        Assert.True(result.Ok);
        Assert.Null(result.Stream.StreamId);
        Assert.Null(result.Stream.Title);
        Assert.Null(result.Stream.ViewersCount);
        Assert.False(result.Stream.SubscriberOnly);
    }

    [Fact]
    public void Markdown_links_strip_trailing_punctuation_and_ignore_http()
    {
        var links = TwitchGqlParse.ExtractMarkdownLinks("[hi](https://ko-fi.com/u), http://x.example/y and https://patreon.com/u;").ToList();
        Assert.Equal(2, links.Count);
        Assert.Equal("https://ko-fi.com/u", links[0].Item2);
        Assert.Equal("https://patreon.com/u", links[1].Item2);
    }
}
