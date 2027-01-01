using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// Marketplace metadata-fetch admission (a separate policy from UrlValidator's Supabase/
/// Google-Fonts allowlist), the tolerant Open Graph parser (og:title/og:image, entity decode,
/// 120-char title cap, attribute order/quote tolerance), and the per-session metadata cache
/// (one fetch per URL, failure TTL, Loading state for the spinner).
/// </summary>
public class MarketplaceFetchPolicyTests
{
    [Fact]
    public void Page_validation_admits_the_four_marketplaces_https_only()
    {
        Assert.NotNull(MarketplaceFetchPolicy.ValidatePage("https://xivmodarchive.com/modid/123"));
        Assert.NotNull(MarketplaceFetchPolicy.ValidatePage("https://www.xivmodarchive.com/modid/123"));
        Assert.NotNull(MarketplaceFetchPolicy.ValidatePage("https://heliosphere.app/mod/x"));
        Assert.NotNull(MarketplaceFetchPolicy.ValidatePage("https://glamourdresser.com/guides/y"));
        Assert.NotNull(MarketplaceFetchPolicy.ValidatePage("https://unvaulted.lol/mod/9"));
    }

    [Fact]
    public void Page_validation_rejects_http_non_marketplace_credentials_ports_fragments_and_junk()
    {
        Assert.Null(MarketplaceFetchPolicy.ValidatePage("http://xivmodarchive.com/modid/1"));
        Assert.Null(MarketplaceFetchPolicy.ValidatePage("https://example.com/x"));
        Assert.Null(MarketplaceFetchPolicy.ValidatePage("https://user:pw@xivmodarchive.com/x"));
        Assert.Null(MarketplaceFetchPolicy.ValidatePage("https://xivmodarchive.com:8443/x"));
        Assert.Null(MarketplaceFetchPolicy.ValidatePage("https://xivmodarchive.com/x#frag"));
        Assert.Null(MarketplaceFetchPolicy.ValidatePage("ftp://xivmodarchive.com/x"));
        Assert.Null(MarketplaceFetchPolicy.ValidatePage("not a url"));
        Assert.Null(MarketplaceFetchPolicy.ValidatePage(""));
        Assert.Null(MarketplaceFetchPolicy.ValidatePage(null));
    }

    [Fact]
    public void Image_validation_is_conservative_same_marketplace_subdomains_only()
    {
        Assert.NotNull(MarketplaceFetchPolicy.ValidateImage("https://static.xivmodarchive.com/og/1.png"));
        Assert.NotNull(MarketplaceFetchPolicy.ValidateImage("https://cdn.heliosphere.app/i.jpg"));
        Assert.NotNull(MarketplaceFetchPolicy.ValidateImage("https://unvaulted.lol/og.png"));
        // Third-party CDNs and lookalikes are NOT admitted for og:image.
        Assert.Null(MarketplaceFetchPolicy.ValidateImage("https://i.imgur.com/abc.png"));
        Assert.Null(MarketplaceFetchPolicy.ValidateImage("https://cdn.discordapp.com/x.png"));
        Assert.Null(MarketplaceFetchPolicy.ValidateImage("https://xivmodarchive.com.evil.test/x.png"));
        Assert.Null(MarketplaceFetchPolicy.ValidateImage("http://static.xivmodarchive.com/x.png"));
    }

    [Fact]
    public void Caps_and_ttl_are_pinned()
    {
        Assert.Equal(256 * 1024, MarketplaceFetchPolicy.MaxPageBytes);
        Assert.Equal(8 * 1024 * 1024, MarketplaceFetchPolicy.MaxImageBytes);
        Assert.Equal(TimeSpan.FromSeconds(8), MarketplaceFetchPolicy.FetchTimeout);
        Assert.Equal(TimeSpan.FromMinutes(5), MarketplaceFetchPolicy.FailureTtl);
    }

    [Fact]
    public void The_host_list_is_the_scanner_list()
    {
        // One host list: the policy delegates to ChatLinkScanner's list.
        foreach (var host in ChatLinkScanner.MarketplaceHosts)
        {
            Assert.True(MarketplaceFetchPolicy.IsMarketplaceHost(host));
            Assert.True(MarketplaceFetchPolicy.IsMarketplaceHost("www." + host));
        }
        Assert.False(MarketplaceFetchPolicy.IsMarketplaceHost("example.com"));
    }
}

public class OgParserTests
{
    [Fact]
    public void Parses_og_title_and_og_image_from_standard_meta_tags()
    {
        var html = "<html><head>"
                 + "<meta property=\"og:title\" content=\"Lovely Dress\" />"
                 + "<meta property=\"og:image\" content=\"https://static.xivmodarchive.com/i.png\" />"
                 + "</head><body></body></html>";
        var og = OgParser.Parse(html);
        Assert.Equal("Lovely Dress", og.Title);
        Assert.Equal("https://static.xivmodarchive.com/i.png", og.ImageUrl);
    }

    [Fact]
    public void Tolerates_single_quotes_reversed_attribute_order_and_name_instead_of_property()
    {
        var html = "<meta content='Single Quoted Title' property='og:title'>"
                 + "<meta name=\"og:image\" content='https://xivmodarchive.com/i.jpg'>";
        var og = OgParser.Parse(html);
        Assert.Equal("Single Quoted Title", og.Title);
        Assert.Equal("https://xivmodarchive.com/i.jpg", og.ImageUrl);
    }

    [Fact]
    public void Twitter_image_is_the_fallback_when_og_image_is_absent()
    {
        // XMA ships only twitter:* card tags; the thumbnail lives on the static CDN.
        var html = "<meta name=\"twitter:title\" content=\"Twitter Title\">"
                 + "<meta name=\"twitter:image\" content=\"https://static.xivmodarchive.com/mod-thumbnails/x.jpg\">";
        var og = OgParser.Parse(html);
        Assert.Equal("https://static.xivmodarchive.com/mod-thumbnails/x.jpg", og.ImageUrl);
        // og:image wins when both are present.
        var both = "<meta property=\"og:image\" content=\"https://xivmodarchive.com/og.png\">"
                 + "<meta name=\"twitter:image\" content=\"https://static.xivmodarchive.com/tw.jpg\">";
        Assert.Equal("https://xivmodarchive.com/og.png", OgParser.Parse(both).ImageUrl);
    }

    [Fact]
    public void Decodes_html_entities_in_title_and_image()
    {
        var html = "<meta property=\"og:title\" content=\"A &amp; B &#39;C&#39; &quot;D&quot;\" />"
                 + "<meta property=\"og:image\" content=\"https://xivmodarchive.com/a.png?x=1&amp;y=2\" />";
        var og = OgParser.Parse(html);
        Assert.Equal("A & B 'C' \"D\"", og.Title);
        Assert.Equal("https://xivmodarchive.com/a.png?x=1&y=2", og.ImageUrl);
    }

    [Fact]
    public void First_og_title_wins_and_missing_tags_are_null()
    {
        var html = "<meta property=\"og:title\" content=\"First\">"
                 + "<meta property=\"og:title\" content=\"Second\">";
        var og = OgParser.Parse(html);
        Assert.Equal("First", og.Title);
        Assert.Null(og.ImageUrl);
        Assert.Equal(new OgParser.OgMeta(null, null), OgParser.Parse("<html></html>"));
        Assert.Equal(new OgParser.OgMeta(null, null), OgParser.Parse(""));
        Assert.Equal(new OgParser.OgMeta(null, null), OgParser.Parse(null));
    }

    /// Bounded scan (audit F-13): a page stuffed with unterminated "&lt;meta" runs must not
    /// drive quadratic regex work — matches are only considered within the head scan limit.
    [Fact]
    public void Parse_scans_only_within_the_head_limit()
    {
        var hostile = new string('<', 300_000);
        var timed = OgParser.Parse(hostile + "<meta property=\"og:title\" content=\"Too Far\">");
        Assert.Null(timed.Title);
    }

    [Fact]
    public void Title_is_capped_at_120_chars_with_an_ellipsis()
    {
        var longTitle = new string('t', 300);
        var html = $"<meta property=\"og:title\" content=\"{longTitle}\" />";
        var og = OgParser.Parse(html);
        Assert.NotNull(og.Title);
        Assert.True(og.Title!.Length <= OgParser.MaxTitleChars);
        Assert.EndsWith("…", og.Title);
    }

    [Fact]
    public void Malformed_tags_yield_no_metadata_and_never_throw()
    {
        var html = "<meta property=\"og:title\" content=\"Unterminated";
        var og = OgParser.Parse(html);
        Assert.Null(og.Title);
        Assert.Null(og.ImageUrl);
        Assert.Equal("", OgParser.CapTitle("   "));
    }

    /// og:title is attacker-influenceable text; bidi overrides must not survive into the card
    /// label (audit F-01 — char.IsControl does not catch Unicode format characters).
    [Fact]
    public void CapTitle_strips_bidi_and_format_characters()
    {
        Assert.Equal("OfficialRewards", OgParser.CapTitle("Official\u202eRewards"));
        Assert.Equal("Clean", OgParser.CapTitle("\u2066Clean\u2069"));
    }
}

public class LinkMetaCacheTests
{
    private static readonly DateTime T0 = new(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private const string Url = "https://xivmodarchive.com/modid/1";

    [Fact]
    public void Begin_claims_an_unknown_url_and_marks_it_loading()
    {
        var cache = new LinkMetaCache();
        Assert.True(cache.Begin(Url, T0));
        Assert.Equal(LinkMetaState.Loading, cache.Peek(Url)?.State);
        // A second claim while in flight is refused (one fetch per URL).
        Assert.False(cache.Begin(Url, T0));
    }

    [Fact]
    public void A_ready_url_is_never_re_fetched_in_the_session()
    {
        var cache = new LinkMetaCache();
        cache.Begin(Url, T0);
        cache.Complete(Url, LinkMeta.Ready("Title", null), T0);
        Assert.Equal("Title", cache.Peek(Url)?.Title);
        Assert.False(cache.Begin(Url, T0.AddHours(50)));
    }

    [Fact]
    public void A_failure_is_cached_for_the_ttl_then_retryable()
    {
        var cache = new LinkMetaCache();
        cache.Begin(Url, T0);
        cache.Complete(Url, LinkMeta.Failed("Not found"), T0);
        Assert.Equal(LinkMetaState.Failed, cache.Peek(Url)?.State);
        Assert.Equal("Not found", cache.Peek(Url)?.Reason);
        // Inside the 5-minute TTL: no retry, no hammering.
        Assert.False(cache.Begin(Url, T0.AddMinutes(4)));
        // After the TTL: the URL may be claimed again (transient failure retries).
        Assert.True(cache.Begin(Url, T0.AddMinutes(6)));
        Assert.Equal(LinkMetaState.Loading, cache.Peek(Url)?.State);
    }

    [Fact]
    public void Empty_urls_are_never_claimed_and_clear_empties_the_cache()
    {
        var cache = new LinkMetaCache();
        Assert.False(cache.Begin("", T0));
        cache.Begin(Url, T0);
        cache.Clear();
        Assert.Null(cache.Peek(Url));
    }

    [Fact]
    public void AbsorbExternal_stores_a_ready_title_when_the_url_is_unknown()
    {
        var cache = new LinkMetaCache();
        Assert.True(cache.AbsorbExternal(Url, "Cool Mod", T0));
        var meta = cache.Peek(Url);
        Assert.Equal(LinkMetaState.Ready, meta?.State);
        Assert.Equal("Cool Mod", meta?.Title);
        Assert.Null(meta?.ImageUrl);
        // A Ready entry from the app suppresses the plugin's own fetch.
        Assert.False(cache.Begin(Url, T0));
    }

    [Fact]
    public void AbsorbExternal_cleans_the_title_and_rejects_garbage()
    {
        var cache = new LinkMetaCache();
        // Control characters are stripped and the result trimmed...
        Assert.True(cache.AbsorbExternal(Url, "Co\x00ol\x1bMod ", T0));
        Assert.Equal("CoolMod", cache.Peek(Url)?.Title);
        // ...overlong titles are clamped to 200 characters...
        var longTitle = new string('x', 250);
        Assert.True(cache.AbsorbExternal(Url + "/2", longTitle, T0));
        Assert.Equal(200, cache.Peek(Url + "/2")?.Title?.Length);
        // ...and empty/whitespace-only results are refused.
        Assert.False(cache.AbsorbExternal(Url + "/3", "   ", T0));
        Assert.Null(cache.Peek(Url + "/3"));
        Assert.False(cache.AbsorbExternal(null, "Title", T0));
        Assert.False(cache.AbsorbExternal("", "Title", T0));
    }

    /// Bidi/format characters survive char.IsControl; the cache strips them too (audit F-01):
    /// an RLO in an attacker-chosen marketplace page title must not reverse the card's label.
    [Fact]
    public void AbsorbExternal_strips_bidi_and_format_characters()
    {
        var cache = new LinkMetaCache();
        Assert.True(cache.AbsorbExternal(Url, "Official\u202eRewards", T0));
        Assert.Equal("OfficialRewards", cache.Peek(Url)?.Title);
        Assert.True(cache.AbsorbExternal(Url + "/2", "\u2066Hidden\u2069", T0));
        Assert.Equal("Hidden", cache.Peek(Url + "/2")?.Title);
    }

    /// POST /links/meta boundary (audits F-07/F-08): image URLs are validated against the
    /// marketplace policy (invalid → dropped, entry kept), bad page URLs reject the entry, and
    /// the batch is capped at MaxAbsorbBatch so a runaway push can't grow the cache unboundedly.
    [Fact]
    public void SanitizeBatch_validates_images_caps_entries_and_keeps_clean_pages()
    {
        var batch = new List<(string? Url, string? Title, string? Image)>
        {
            (Url, "Cool Mod", "https://static.xivmodarchive.com/a.jpg"), // all good
            (Url + "/2", "Bad image", "javascript:alert(1)"),           // image dropped, entry kept
            (Url + "/3", "Bad image 2", "https://evil.example/a.jpg"),  // non-marketplace image dropped
            (Url + "/4", "No image", null),                             // image-less entry fine
            ("https://evil.example/modid/1", "Bad page", null),         // whole entry rejected
            (null, "Null url", null),                                   // rejected
        };
        var kept = LinkMetaCache.SanitizeBatch(batch);
        Assert.Equal(4, kept.Count);
        Assert.Equal(("https://xivmodarchive.com/modid/1", "Cool Mod", "https://static.xivmodarchive.com/a.jpg"), kept[0]);
        Assert.Null(kept[1].Image);
        Assert.Null(kept[2].Image);
        Assert.Equal("https://xivmodarchive.com/modid/1/4", kept[3].Url);

        // Over the cap: first MaxAbsorbBatch entries win, the tail is discarded.
        var flood = Enumerable.Range(0, LinkMetaCache.MaxAbsorbBatch + 10)
            .Select(i => ((string? Url, string? Title, string? Image))($"https://xivmodarchive.com/modid/{i}", $"T{i}", null));
        Assert.Equal(LinkMetaCache.MaxAbsorbBatch, LinkMetaCache.SanitizeBatch(flood).Count);
    }

    [Fact]
    public void AbsorbExternal_overrides_loading_but_never_a_plugin_side_ready_result()
    {
        var cache = new LinkMetaCache();
        cache.Begin(Url, T0); // plugin fetch in flight (Loading)
        Assert.True(cache.AbsorbExternal(Url, "From the app", T0));
        Assert.Equal("From the app", cache.Peek(Url)?.Title);
        // A plugin-side Ready result wins over a later app push.
        cache.Complete(Url, LinkMeta.Ready("From the plugin", null), T0);
        Assert.False(cache.AbsorbExternal(Url, "Late app push", T0));
        Assert.Equal("From the plugin", cache.Peek(Url)?.Title);
    }

    [Fact]
    public void Version_moves_on_every_write_so_the_draw_thread_can_catch_app_fed_results()
    {
        var cache = new LinkMetaCache();
        var v0 = cache.Version;
        cache.Complete(Url, LinkMeta.Failed("down"), T0);
        var v1 = cache.Version;
        Assert.True(v1 > v0);
        // The bridge-thread path (AbsorbExternal) bumps too — it bypasses the fetch queue.
        cache.AbsorbExternal(Url + "/2", "From the app", T0);
        Assert.True(cache.Version > v1);
        // A rejected absorb (blank title) does not bump.
        var v3 = cache.Version;
        cache.AbsorbExternal(Url + "/3", "   ", T0);
        Assert.Equal(v3, cache.Version);
    }
}
