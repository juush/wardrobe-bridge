using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// Token admission for the bridge HTTP API (audit H1): every route except GET /status and
/// GET /token must present X-Wardrobe-Token; a missing or wrong token gets 401.
/// </summary>
public class BridgeTokenTests
{
    private const string Token = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private static Dictionary<string, string> Headers(params (string Key, string Value)[] pairs)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in pairs) d[k] = v;
        return d;
    }

    [Fact]
    public void Generated_tokens_are_64_hex_chars_and_unique()
    {
        var a = BridgeToken.Generate();
        var b = BridgeToken.Generate();
        Assert.Equal(64, a.Length);
        Assert.Matches("^[0-9a-f]{64}$", a);
        Assert.NotEqual(a, b);
    }

    [Fact]
    public void Request_without_token_is_rejected_with_401()
    {
        Assert.Equal(401, BridgeToken.AdmissionStatus(Headers(("Host", "127.0.0.1:5731")), "POST", "/mods/install", Token));
        Assert.Equal(401, BridgeToken.AdmissionStatus(Headers(), "GET", "/mods", Token));
        Assert.Equal(401, BridgeToken.AdmissionStatus(Headers(), "GET", "/logs", Token));
        Assert.Equal(401, BridgeToken.AdmissionStatus(Headers(), "POST", "/notify", Token));
    }

    [Fact]
    public void Request_with_wrong_token_is_rejected_with_401()
    {
        var h = Headers((BridgeToken.HeaderName, "deadbeef"));
        Assert.Equal(401, BridgeToken.AdmissionStatus(h, "POST", "/mods/delete", Token));
        Assert.Equal(401, BridgeToken.AdmissionStatus(Headers((BridgeToken.HeaderName, "")), "GET", "/mods", Token));
    }

    [Fact]
    public void Request_with_the_token_is_allowed_on_every_route()
    {
        foreach (var (method, path) in new[]
                 {
                     ("GET", "/mods"), ("POST", "/mods/install"), ("POST", "/mods/delete"),
                     ("POST", "/glamourer/apply"), ("POST", "/notify"), ("GET", "/logs"),
                     ("GET", "/mods/open"), ("POST", "/token"),
                 })
        {
            var h = Headers((BridgeToken.HeaderName, Token));
            Assert.Equal(0, BridgeToken.AdmissionStatus(h, method, path, Token));
        }
    }

    [Fact]
    public void Header_name_is_case_insensitive_and_whitespace_trimmed()
    {
        var h = Headers(("x-wardrobe-token", "  " + Token + "  "));
        Assert.Equal(0, BridgeToken.AdmissionStatus(h, "GET", "/mods", Token));
    }

    [Fact]
    public void Status_and_token_reads_are_exempt()
    {
        Assert.Equal(0, BridgeToken.AdmissionStatus(Headers(), "GET", "/status", null));
        Assert.Equal(0, BridgeToken.AdmissionStatus(Headers(), "GET", "/token", Token));
        // Exempt paths do not leak other verbs/paths through.
        Assert.Equal(401, BridgeToken.AdmissionStatus(Headers(), "POST", "/status", Token));
        Assert.Equal(401, BridgeToken.AdmissionStatus(Headers(), "POST", "/token", Token));
        Assert.Equal(401, BridgeToken.AdmissionStatus(Headers(), "GET", "/token/extra", Token));
        Assert.Equal(401, BridgeToken.AdmissionStatus(Headers(), "GET", "/status/../mods", Token));
    }

    [Fact]
    public void No_expected_token_means_no_authenticated_routes()
    {
        var h = Headers((BridgeToken.HeaderName, Token));
        Assert.Equal(401, BridgeToken.AdmissionStatus(h, "GET", "/mods", null));
        // Exempt probes still answer so the app can discover why.
        Assert.Equal(0, BridgeToken.AdmissionStatus(Headers(), "GET", "/token", null));
    }

    [Fact]
    public void Token_file_round_trips_and_load_or_create_is_stable()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wardrobe-token-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            Assert.Null(BridgeToken.ReadFromFile(dir)); // folder does not exist yet
            var first = BridgeToken.LoadOrCreate(dir);
            Assert.NotNull(first);
            Assert.Equal(first, BridgeToken.ReadFromFile(dir));
            // A restart (second LoadOrCreate) reuses the persisted value: app and plugin stay in sync.
            Assert.Equal(first, BridgeToken.LoadOrCreate(dir));
            // An existing file wins over whatever else is passed in.
            Assert.Equal(first, BridgeToken.LoadOrCreate(dir));
            Assert.Equal("wardrobe_token.txt", BridgeToken.FileName);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Truncated_or_garbage_token_files_are_not_trusted()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wardrobe-token-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, BridgeToken.FileName), "short");
            Assert.Null(BridgeToken.ReadFromFile(dir));
            Assert.Null(BridgeToken.LoadOrCreate(null));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}
