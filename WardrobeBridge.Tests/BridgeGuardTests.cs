using System.Text;
using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// Security tests for the bridge HTTP server's request admission rules. These call the same
/// BridgeGuard code HttpBridge uses on every request, so a regression in the guard fails here.
/// </summary>
public class BridgeGuardTests
{
    private static Dictionary<string, string> Headers(params (string Key, string Value)[] pairs)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in pairs) d[k] = v;
        return d;
    }

    // ---- Host / Origin admission -------------------------------------------------------

    [Fact]
    public void Accepts_exact_loopback_host_with_no_origin()
    {
        var h = Headers(("Host", "127.0.0.1:5731"));
        Assert.True(BridgeGuard.IsAllowedRequest(h, 5731));
    }

    [Fact]
    public void Host_match_is_case_insensitive_and_trimmed()
    {
        Assert.True(BridgeGuard.IsAllowedRequest(Headers(("Host", "  127.0.0.1:5731  ")), 5731));
    }

    [Theory]
    [InlineData("localhost:5731")]
    [InlineData("127.0.0.1:5732")] // wrong port
    [InlineData("127.0.0.1")]      // missing port
    [InlineData("192.168.1.20:5731")] // LAN address
    [InlineData("0.0.0.0:5731")]
    [InlineData("[::1]:5731")]
    [InlineData("evil.example:5731")]
    [InlineData("127.0.0.1:5731.evil.example")]
    [InlineData("127.0.0.1:57311")]
    [InlineData("")]
    public void Rejects_any_other_host(string host)
    {
        Assert.False(BridgeGuard.IsAllowedRequest(Headers(("Host", host)), 5731));
    }

    [Fact]
    public void Rejects_missing_host()
    {
        Assert.False(BridgeGuard.IsAllowedRequest(Headers(), 5731));
    }

    [Fact]
    public void Rejects_any_request_carrying_an_origin_header()
    {
        // Browsers always send Origin; even the correct Host + Origin must be refused.
        var h = Headers(("Host", "127.0.0.1:5731"), ("Origin", "https://evil.example"));
        Assert.False(BridgeGuard.IsAllowedRequest(h, 5731));

        var sameOrigin = Headers(("Host", "127.0.0.1:5731"), ("Origin", "http://127.0.0.1:5731"));
        Assert.False(BridgeGuard.IsAllowedRequest(sameOrigin, 5731));
    }

    [Fact]
    public void Origin_key_is_case_insensitive()
    {
        Assert.False(BridgeGuard.IsAllowedRequest(Headers(("Host", "127.0.0.1:5731"), ("origin", "https://evil.example")), 5731));
    }

    // ---- Request head parsing (header smuggling / query handling) -----------------------

    private const string Head = "GET /mods?collection=Default%20Collection&x=1 HTTP/1.1\r\nHost: 127.0.0.1:5731\r\nX-Test: y";

    [Fact]
    public void Parses_method_path_and_query_params()
    {
        var parsed = BridgeGuard.ParseRequestHead(Head);
        Assert.NotNull(parsed);
        var (method, path, headers) = parsed!.Value;
        Assert.Equal("GET", method);
        Assert.Equal("/mods", path);
        Assert.Equal("Default%20Collection", headers["x-query-collection"]);
        Assert.Equal("1", headers["x-query-x"]);
        Assert.Equal("127.0.0.1:5731", headers["host"]);
        Assert.Equal("y", headers["x-test"]);
    }

    [Fact]
    public void Method_is_upper_cased()
    {
        var parsed = BridgeGuard.ParseRequestHead("post /x HTTP/1.1\r\nHost: h");
        Assert.Equal("POST", parsed!.Value.Method);
    }

    [Fact]
    public void Trailing_slash_is_trimmed_and_root_is_slash()
    {
        Assert.Equal("/mods", BridgeGuard.ParseRequestHead("GET /mods/ HTTP/1.1\r\nHost: h")!.Value.Path);
        Assert.Equal("/", BridgeGuard.ParseRequestHead("GET / HTTP/1.1\r\nHost: h")!.Value.Path);
    }

    [Fact]
    public void Malformed_request_line_returns_null()
    {
        Assert.Null(BridgeGuard.ParseRequestHead("GARBAGE\r\nHost: h"));
        Assert.Null(BridgeGuard.ParseRequestHead(""));
    }

    [Fact]
    public void Bracketed_ipv6_or_other_host_in_absolute_form_url_is_not_treated_as_host_header()
    {
        // A proxy-style absolute target must not be interpreted as an allowed host.
        var parsed = BridgeGuard.ParseRequestHead("GET http://evil.example/status HTTP/1.1\r\nHost: 127.0.0.1:5731");
        Assert.NotNull(parsed);
        // The routed path is the absolute URL, so no route matches ("/status" does not exist as a
        // path) — and the Host check still applies via the header dictionary.
        Assert.NotEqual("/status", parsed!.Value.Path);
        Assert.True(BridgeGuard.IsAllowedRequest(parsed.Value.Headers, 5731));
    }

    [Fact]
    public void Query_key_cannot_override_a_real_header()
    {
        var parsed = BridgeGuard.ParseRequestHead(
            "GET /mods?Host=evil.example HTTP/1.1\r\nHost: 127.0.0.1:5731");
        Assert.NotNull(parsed);
        // The real Host header wins because headers are read after query params.
        Assert.Equal("127.0.0.1:5731", parsed!.Value.Headers["Host"]);
    }

    [Fact]
    public void Query_key_cannot_shadow_origin_header_presence_check()
    {
        // Even if a query supplies an "x-query-*" style key, only the real "Origin" matters and
        // a real Origin is caught by IsAllowedRequest.
        var parsed = BridgeGuard.ParseRequestHead(
            "GET /mods?Origin=https://evil.example HTTP/1.1\r\nHost: 127.0.0.1:5731");
        // No real Origin header → allowed (the query param is a separate synthetic header).
        Assert.True(BridgeGuard.IsAllowedRequest(parsed!.Value.Headers, 5731));
    }

    // ---- Body size / Content-Length ----------------------------------------------------

    [Theory]
    [InlineData(null, 0, true)]
    [InlineData("0", 0, true)]
    [InlineData("1024", 1024, true)]
    [InlineData("1048576", 1048576, true)] // exactly 1 MiB
    [InlineData("1048577", 0, false)]      // 1 byte over
    [InlineData("-1", 0, false)]
    [InlineData("notanumber", 0, false)]
    [InlineData("99999999999999999999", 0, false)] // > int range
    public void Content_length_must_be_within_limit(string? value, int expected, bool ok)
    {
        var accepted = BridgeGuard.IsAcceptableContentLength(value, out var length);
        Assert.Equal(ok, accepted);
        if (ok) Assert.Equal(expected, length);
    }

    // ---- Image path safety -------------------------------------------------------------

    [Theory]
    [InlineData("..")]
    [InlineData("../secret.png")]
    [InlineData("a/../../b.png")]
    [InlineData("a/..")]
    [InlineData("./a.png")]
    [InlineData("C:secret.png")]
    [InlineData("a\\..\\b.png")]
    [InlineData("")]
    [InlineData("/")]
    public void Rejects_unsafe_image_paths(string rel)
    {
        Assert.Throws<ArgumentException>(() => BridgeGuard.SafeImageRelativePath(rel));
    }

    [Theory]
    [InlineData("image.png", "image.png")]
    [InlineData("/image.png", "image.png")]
    [InlineData("dir/image.png", "dir/image.png")]
    [InlineData("dir\\image.png", "dir/image.png")]
    [InlineData("a/b/c.webp", "a/b/c.webp")]
    public void Accepts_relative_image_paths(string rel, string expected)
    {
        Assert.Equal(expected, BridgeGuard.SafeImageRelativePath(rel));
    }

    // ---- Folder name validation --------------------------------------------------------

    [Theory]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("")]
    [InlineData(" padded")]
    [InlineData("trailing ")]
    [InlineData("bad:name")]
    public void Rejects_invalid_folder_parts(string part)
    {
        Assert.False(BridgeGuard.IsValidFolderPart(part));
    }

    [Theory]
    [InlineData("Mods")]
    [InlineData("My Folder")]
    [InlineData("sub-folder_2")]
    public void Accepts_normal_folder_parts(string part)
    {
        Assert.True(BridgeGuard.IsValidFolderPart(part));
    }
}
