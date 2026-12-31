using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// URL allowlist for tablet downloads triggered by /notify (audit H2): https only, known
/// hosts, no redirects leaving the allowlist, size caps.
/// </summary>
public class UrlValidatorTests
{
    [Theory]
    [InlineData("https://abcdefgh.supabase.co/storage/v1/object/public/user-media/u1/a.png")]
    [InlineData("https://fonts.googleapis.com/css2?family=Inter:wght@500")]
    [InlineData("https://fonts.gstatic.com/s/inter/v13/abc.ttf")]
    public void Accepts_https_on_allowlisted_hosts(string url)
    {
        Assert.NotNull(UrlValidator.Validate(url));
    }

    [Theory]
    [InlineData("http://abcdefgh.supabase.co/storage/v1/object/public/user-media/u1/a.png")] // not https
    [InlineData("ftp://abcdefgh.supabase.co/a.png")]
    [InlineData("file:///etc/passwd")]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:image/png;base64,AAAA")]
    [InlineData("https://example.com/a.png")]
    [InlineData("https://evil.com/supabase.co/a.png")]
    [InlineData("https://supabase.co.evil.com/a.png")]
    [InlineData("https://evilsupabase.co/a.png")] // no dot boundary
    [InlineData("https://abcdefgh.supabase.co.evil.com/a.png")]
    [InlineData("https://abcdefgh.supabase.co:8443/a.png")] // non-default port
    [InlineData("https://user:pass@abcdefgh.supabase.co/a.png")] // credentials
    [InlineData("https://abcdefgh.supabase.co/a.png#frag")]
    [InlineData("https://abcdefgh.supabase.co/a b.png")] // whitespace
    [InlineData("https://abcdefgh.supabase.co/a.png\r\nX-Injected: 1")] // control chars
    [InlineData("//abcdefgh.supabase.co/a.png")] // scheme-relative
    [InlineData("")]
    public void Rejects_bad_scheme_host_credentials_or_junk(string url)
    {
        Assert.Null(UrlValidator.Validate(url));
    }

    [Fact]
    public void Rejects_overlong_urls()
    {
        var url = "https://abcdefgh.supabase.co/" + new string('a', 2100);
        Assert.Null(UrlValidator.Validate(url));
    }

    [Fact]
    public void Font_urls_only_accept_google_fonts_hosts()
    {
        Assert.NotNull(UrlValidator.Validate("https://fonts.googleapis.com/css2?family=Inter", forFonts: true));
        Assert.NotNull(UrlValidator.Validate("https://fonts.gstatic.com/s/inter/v13/abc.ttf", forFonts: true));
        Assert.Null(UrlValidator.Validate("https://abcdefgh.supabase.co/a.ttf", forFonts: true));
    }

    [Fact]
    public void Redirect_targets_are_validated_per_hop()
    {
        // Google Fonts CSS -> gstatic font: allowed.
        Assert.True(UrlValidator.IsAllowedRedirect("https://fonts.gstatic.com/s/inter/v13/abc.ttf", forFonts: true));
        // A redirect to another host (e.g. an attacker's server) is refused.
        Assert.False(UrlValidator.IsAllowedRedirect("https://evil.com/a.png"));
        Assert.False(UrlValidator.IsAllowedRedirect("http://fonts.gstatic.com/s/inter/v13/abc.ttf", forFonts: true));
        // Relative Location resolves against the current URL, then validates.
        var current = new Uri("https://fonts.googleapis.com/css2?family=Inter");
        Assert.NotNull(UrlValidator.ResolveRedirect(current, "/css2/next", forFonts: true));
        Assert.Null(UrlValidator.ResolveRedirect(current, "https://evil.com/x", forFonts: true));
        Assert.Null(UrlValidator.ResolveRedirect(current, null, forFonts: true));
        // Quoted url(...) values from the CSS are unwrapped.
        Assert.NotNull(UrlValidator.ResolveRedirect(current, "'https://fonts.gstatic.com/x.ttf'", forFonts: true));
    }

    [Fact]
    public void Size_caps_are_exported_and_enforced()
    {
        Assert.Equal(8 * 1024 * 1024, UrlValidator.MaxImageBytes);
        Assert.Equal(4 * 1024 * 1024, UrlValidator.MaxFontBytes);
        Assert.Equal(UrlValidator.MaxImageBytes, UrlValidator.CapFor(UrlValidator.DownloadKind.Image));
        Assert.Equal(UrlValidator.MaxFontBytes, UrlValidator.CapFor(UrlValidator.DownloadKind.Font));
        Assert.True(UrlValidator.IsAcceptableLength(null, UrlValidator.DownloadKind.Image));
        Assert.True(UrlValidator.IsAcceptableLength(UrlValidator.MaxImageBytes, UrlValidator.DownloadKind.Image));
        Assert.False(UrlValidator.IsAcceptableLength(UrlValidator.MaxImageBytes + 1, UrlValidator.DownloadKind.Image));
        Assert.False(UrlValidator.IsAcceptableLength(UrlValidator.MaxFontBytes + 1, UrlValidator.DownloadKind.Font));
        Assert.False(UrlValidator.IsAcceptableLength(-1, UrlValidator.DownloadKind.Image));
    }

    [Fact]
    public void Bounded_read_stops_at_the_cap()
    {
        var small = new MemoryStream(new byte[10]);
        Assert.Equal(10, UrlValidator.ReadBounded(small, UrlValidator.DownloadKind.Image)!.Length);
        var big = new MemoryStream(new byte[UrlValidator.MaxImageBytes + 1]);
        Assert.Null(UrlValidator.ReadBounded(big, UrlValidator.DownloadKind.Image));
    }

    [Fact]
    public void Notify_url_fields_are_checked()
    {
        var ok = new (string, string, string?)[] { ("aetherlens_feed", "image_url", "https://a.supabase.co/x.png") };
        Assert.Null(UrlValidator.FirstInvalidNotifyUrl(Array.Empty<string>(), ok));
        var bad = new (string, string, string?)[] { ("kupo_feed.trending", "avatar_url", "https://evil.com/x.png") };
        Assert.Equal("kupo_feed.trending.avatar_url", UrlValidator.FirstInvalidNotifyUrl(Array.Empty<string>(), bad));
        // Empty URLs (text-only posts) are fine.
        var empty = new (string, string, string?)[] { ("kupo_feed.following", "avatar_url", "") };
        Assert.Null(UrlValidator.FirstInvalidNotifyUrl(Array.Empty<string>(), empty));
    }
}
