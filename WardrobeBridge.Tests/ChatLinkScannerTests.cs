using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// The chat message link scanner: marketplace URLs typed into a message are found with their
/// offsets in the original text; lookalike hosts, junk and non-http schemes are rejected;
/// trailing sentence punctuation and unbalanced wrappers are trimmed; at most 3 per message.
/// Pure: no game assemblies.
/// </summary>
public class ChatLinkScannerTests
{
    [Fact]
    public void Extracts_a_plain_xma_link_with_its_original_offsets()
    {
        var text = "look at https://xivmodarchive.com/modid/123 please";
        var links = ChatLinkScanner.Extract(text);
        var link = Assert.Single(links);
        Assert.Equal("https://xivmodarchive.com/modid/123", link.Url);
        Assert.Equal("https://xivmodarchive.com/modid/123", text.Substring(link.Start, link.Length));
    }

    [Fact]
    public void Accepts_www_and_subdomains_of_every_marketplace()
    {
        foreach (var url in new[]
                 {
                     "https://www.xivmodarchive.com/modid/1",
                     "https://static.xivmodarchive.com/x",
                     "https://heliosphere.app/mod/x",
                     "https://www.heliosphere.app/mod/x",
                     "https://glamourdresser.com/guides/y",
                     "https://unvaulted.lol/mod/9",
                     "http://xivmodarchive.com/modid/2",
                 })
        {
            var links = ChatLinkScanner.Extract("see " + url + " ok");
            Assert.Equal(url, Assert.Single(links).Url);
        }
    }

    [Fact]
    public void Rejects_lookalike_hosts_and_other_sites()
    {
        foreach (var url in new[]
                 {
                     "https://notxivmodarchive.com/modid/1",
                     "https://xivmodarchive.com.evil.test/modid/1",
                     "https://example.com/heliosphere.app",
                     "https://example.com/?u=https://xivmodarchive.com",
                     "https://xivmodarchive.community/mod/1",
                     "https://xma.example/xivmodarchive.com",
                 })
        {
            Assert.Empty(ChatLinkScanner.Extract("see " + url + " ok"));
        }
    }

    [Fact]
    public void Rejects_non_http_schemes_and_junk()
    {
        Assert.Empty(ChatLinkScanner.Extract("ftp://xivmodarchive.com/modid/1"));
        Assert.Empty(ChatLinkScanner.Extract("xivmodarchive.com/modid/1")); // no scheme: not a link
        Assert.Empty(ChatLinkScanner.Extract("not a url at all"));
        Assert.Empty(ChatLinkScanner.Extract(""));
        Assert.Empty(ChatLinkScanner.Extract(null));
    }

    [Fact]
    public void Trims_trailing_sentence_punctuation()
    {
        var links = ChatLinkScanner.Extract("go https://xivmodarchive.com/modid/1. and see https://heliosphere.app/mod/x!");
        Assert.Equal(2, links.Count);
        Assert.Equal("https://xivmodarchive.com/modid/1", links[0].Url);
        Assert.Equal("https://heliosphere.app/mod/x", links[1].Url);
    }

    [Fact]
    public void Trims_unbalanced_closing_wrappers_but_keeps_balanced_ones()
    {
        var links = ChatLinkScanner.Extract("(see https://xivmodarchive.com/modid/1)");
        Assert.Equal("https://xivmodarchive.com/modid/1", Assert.Single(links).Url);

        // A balanced ")(" inside the path that closes itself is part of the URL.
        var balanced = ChatLinkScanner.Extract("see https://xivmodarchive.com/modid/(abc) done");
        Assert.Equal("https://xivmodarchive.com/modid/(abc)", Assert.Single(balanced).Url);
    }

    [Fact]
    public void Caps_at_three_links_per_message_in_order()
    {
        var text = "https://xivmodarchive.com/modid/1 https://heliosphere.app/mod/2 "
                 + "https://glamourdresser.com/x https://unvaulted.lol/mod/4";
        var links = ChatLinkScanner.Extract(text);
        Assert.Equal(ChatLinkScanner.MaxLinksPerMessage, links.Count);
        Assert.Equal("https://xivmodarchive.com/modid/1", links[0].Url);
        Assert.Equal("https://heliosphere.app/mod/2", links[1].Url);
        Assert.Equal("https://glamourdresser.com/x", links[2].Url);
    }

    [Fact]
    public void A_candidate_embedded_in_a_word_is_not_a_link()
    {
        // "xhttps://…" is one token; the scheme must start at a boundary.
        Assert.Empty(ChatLinkScanner.Extract("xhttps://xivmodarchive.com/modid/1"));
    }

    [Fact]
    public void Overlong_links_are_rejected_not_truncated()
    {
        var longPath = new string('a', ChatLinkScanner.MaxUrlLength + 10);
        var links = ChatLinkScanner.Extract("https://xivmodarchive.com/" + longPath);
        Assert.Empty(links);
    }

    [Fact]
    public void Host_test_is_case_insensitive_and_trims_trailing_dots()
    {
        Assert.True(ChatLinkScanner.IsMarketplaceHost("XIVMODARCHIVE.COM"));
        Assert.True(ChatLinkScanner.IsMarketplaceHost("WWW.xivmodarchive.com."));
        Assert.False(ChatLinkScanner.IsMarketplaceHost("xivmodarchive.community"));
        Assert.False(ChatLinkScanner.IsMarketplaceHost(null));
        Assert.False(ChatLinkScanner.IsMarketplaceHost(""));
    }

    [Fact]
    public void Link_text_can_be_lifted_out_by_its_span()
    {
        var text = "ping https://unvaulted.lol/mod/9.";
        var link = Assert.Single(ChatLinkScanner.Extract(text));
        Assert.Equal("https://unvaulted.lol/mod/9", text.Substring(link.Start, link.Length));
    }

    // ---- wardrobe:// deep links (the desktop app's Share button output) ----

    [Fact]
    public void Wardrobe_link_yields_the_inner_marketplace_url()
    {
        // The exact share format: percent-encoded inner https URL.
        var text = "wardrobe://open?url=https%3A%2F%2Fwww.xivmodarchive.com%2Fmodid%2F12345";
        var link = Assert.Single(ChatLinkScanner.Extract(text));
        Assert.Equal("https://www.xivmodarchive.com/modid/12345", link.Url);
        // The chip label derives from the INNER url; the span points at the inner scheme.
        Assert.Equal("https", text.Substring(link.Start, 5));
    }

    [Fact]
    public void Wardrobe_link_mid_sentence_still_chips()
    {
        var text = "check this out wardrobe://open?url=https%3A%2F%2Fheliosphere.app%2Fmod%2Fcool!";
        var link = Assert.Single(ChatLinkScanner.Extract(text));
        Assert.Equal("https://heliosphere.app/mod/cool", link.Url);
    }

    [Fact]
    public void Wardrobe_wrapper_around_a_foreign_url_is_not_a_link()
    {
        var text = "wardrobe://open?url=https%3A%2F%2Fevil.test%2Fsteal";
        Assert.Empty(ChatLinkScanner.Extract(text));
    }

    [Fact]
    public void Wardrobe_link_with_plain_inner_url_decodes_without_percent_encoding()
    {
        // Some clients leave the inner URL unencoded — still unwrappable.
        var text = "wardrobe://open?url=https://unvaulted.lol/mod/7";
        var link = Assert.Single(ChatLinkScanner.Extract(text));
        Assert.Equal("https://unvaulted.lol/mod/7", link.Url);
    }

    [Fact]
    public void Mixed_message_highest_http_first_then_wardrobe()
    {
        var text = "https://xivmodarchive.com/modid/1 and wardrobe://open?url=https%3A%2F%2Fwww.heliosphere.app%2Fmod%2F2";
        var links = ChatLinkScanner.Extract(text);
        Assert.Equal(2, links.Count);
        Assert.Equal("https://xivmodarchive.com/modid/1", links[0].Url);
        Assert.Equal("https://www.heliosphere.app/mod/2", links[1].Url);
    }

    [Fact]
    public void UnwrapWardrobeLink_rejects_malformed_tokens()
    {
        Assert.Null(ChatLinkScanner.UnwrapWardrobeLink("wardrobe://open"));
        Assert.Null(ChatLinkScanner.UnwrapWardrobeLink("wardrobe://close?url=https://xivmodarchive.com"));
        Assert.Null(ChatLinkScanner.UnwrapWardrobeLink("wardrobe://open?foo=bar"));
        Assert.Null(ChatLinkScanner.UnwrapWardrobeLink(""));
    }
}
