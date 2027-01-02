using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// The TV tablet Overture app's Twitch link grammar: which pasted URLs are playable Twitch
/// VOD/clip/channel links, the normalised URL the resolver is given, and the ?t= start offset.
/// Pure — every branch here is a link a user can paste, and a wrong answer is a link that either
/// vanishes or resolves to the wrong thing in game.
/// </summary>
public class TwitchTargetTests
{
    private static TwitchTarget Parse(string? url) => TwitchTarget.Parse(url);

    // ---- VOD ---------------------------------------------------------------------------------

    [Theory]
    [InlineData("https://www.twitch.tv/videos/2967878539")]
    [InlineData("https://twitch.tv/videos/2967878539")]
    [InlineData("https://m.twitch.tv/videos/2967878539")]
    [InlineData("https://www.twitch.tv/videos/2967878539/")]
    [InlineData("  https://www.twitch.tv/videos/2967878539  ")]
    public void Vod_links_parse_to_a_vod(string url)
    {
        var target = Parse(url);
        Assert.Equal(TwitchTarget.LinkKind.Vod, target.Kind);
        Assert.Equal("2967878539", target.Id);
        Assert.Equal("https://www.twitch.tv/videos/2967878539", target.NormalizedUrl);
        Assert.Equal(0, target.StartSeconds);
    }

    [Fact]
    public void Vod_link_with_t_query_carries_the_start_seconds()
    {
        var target = Parse("https://www.twitch.tv/videos/2967878539?t=1h2m3s");
        Assert.Equal(TwitchTarget.LinkKind.Vod, target.Kind);
        Assert.Equal(3723, target.StartSeconds);
        Assert.Equal("https://www.twitch.tv/videos/2967878539?t=3723s", target.NormalizedUrl);
    }

    [Theory]
    [InlineData("?t=90", 90)]
    [InlineData("?t=90s", 90)]
    [InlineData("?t=1:30", 90)]
    [InlineData("?t=01:30", 90)]
    [InlineData("?t=1:02:03", 3723)]
    [InlineData("?t=2m3s", 123)]
    [InlineData("?t=1h2m", 3720)]
    [InlineData("?start=45", 45)]
    [InlineData("?time_continue=12", 12)]
    [InlineData("?time=7", 7)]
    public void Vod_start_offsets_accept_the_twitch_conventions(string query, int seconds)
    {
        var target = Parse("https://www.twitch.tv/videos/2967878539" + query);
        Assert.Equal(TwitchTarget.LinkKind.Vod, target.Kind);
        Assert.Equal(seconds, target.StartSeconds);
    }

    [Fact]
    public void Fragment_t_is_used_when_no_query_t_exists()
    {
        var target = Parse("https://www.twitch.tv/videos/2967878539#t=1m30s");
        Assert.Equal(TwitchTarget.LinkKind.Vod, target.Kind);
        Assert.Equal(90, target.StartSeconds);
    }

    [Fact]
    public void Garbage_start_values_are_zero_not_a_crash()
    {
        Assert.Equal(0, Parse("https://www.twitch.tv/videos/1?t=banana").StartSeconds);
        Assert.Equal(0, Parse("https://www.twitch.tv/videos/1?t=-5").StartSeconds);
        Assert.Equal(0, Parse("https://www.twitch.tv/videos/1?t=3s2h").StartSeconds);
    }

    [Theory]
    [InlineData("https://www.twitch.tv/videos/abc")]
    [InlineData("https://www.twitch.tv/videos/")]
    [InlineData("https://www.twitch.tv/videos/123456789012345678901")] // > 20 digits
    public void Vod_links_with_a_bad_id_are_rejected(string url)
    {
        Assert.Equal(TwitchTarget.LinkKind.NotTwitch, Parse(url).Kind);
    }

    // ---- clips -------------------------------------------------------------------------------

    [Theory]
    [InlineData("https://clips.twitch.tv/ExpensiveThoughtfulSalamanderJebaited-cWA3Pm0Zq9cil6vQ")]
    [InlineData("https://www.twitch.tv/kaicenat/clip/ExpensiveThoughtfulSalamanderJebaited-cWA3Pm0Zq9cil6vQ")]
    [InlineData("https://twitch.tv/kaicenat/clip/ExpensiveThoughtfulSalamanderJebaited-cWA3Pm0Zq9cil6vQ")]
    [InlineData("https://clips.twitch.tv/embed?clip=ExpensiveThoughtfulSalamanderJebaited-cWA3Pm0Zq9cil6vQ")]
    public void Clip_links_parse_to_a_clip(string url)
    {
        var target = Parse(url);
        Assert.Equal(TwitchTarget.LinkKind.Clip, target.Kind);
        Assert.Equal("ExpensiveThoughtfulSalamanderJebaited-cWA3Pm0Zq9cil6vQ", target.Id);
        Assert.Equal("https://clips.twitch.tv/ExpensiveThoughtfulSalamanderJebaited-cWA3Pm0Zq9cil6vQ",
            target.NormalizedUrl);
    }

    [Fact]
    public void Clip_under_a_reserved_channel_path_is_rejected()
    {
        // "/videos/clip/..." is not a channel clip.
        Assert.Equal(TwitchTarget.LinkKind.NotTwitch,
            Parse("https://www.twitch.tv/videos/clip/abc").Kind);
    }

    [Theory]
    [InlineData("https://clips.twitch.tv/")]
    [InlineData("https://clips.twitch.tv/embed")]
    public void Clips_with_no_id_are_rejected(string url)
    {
        Assert.Equal(TwitchTarget.LinkKind.NotTwitch, Parse(url).Kind);
    }

    // ---- live channels -----------------------------------------------------------------------

    [Theory]
    [InlineData("https://www.twitch.tv/kaicenat")]
    [InlineData("https://twitch.tv/kaicenat")]
    [InlineData("https://m.twitch.tv/kaicenat")]
    [InlineData("https://www.twitch.tv/kaicenat/")]
    [InlineData("https://www.twitch.tv/Kaicenat")]
    public void Channel_links_parse_to_live(string url)
    {
        var target = Parse(url);
        Assert.Equal(TwitchTarget.LinkKind.Live, target.Kind);
        Assert.Equal("kaicenat", target.Id);
        Assert.Equal("https://www.twitch.tv/kaicenat", target.NormalizedUrl);
    }

    [Fact]
    public void Player_embed_channel_and_video_links_parse()
    {
        var live = Parse("https://player.twitch.tv/?channel=kaicenat");
        Assert.Equal(TwitchTarget.LinkKind.Live, live.Kind);
        Assert.Equal("kaicenat", live.Id);

        var vod = Parse("https://player.twitch.tv/?video=v2967878539&t=30");
        Assert.Equal(TwitchTarget.LinkKind.Vod, vod.Kind);
        Assert.Equal("2967878539", vod.Id);
        Assert.Equal(30, vod.StartSeconds);
    }

    [Fact]
    public void Live_links_drop_any_start_offset()
    {
        var target = Parse("https://www.twitch.tv/kaicenat?t=30s");
        Assert.Equal(TwitchTarget.LinkKind.Live, target.Kind);
        Assert.Equal(0, target.StartSeconds);
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("videos")]
    [InlineData("settings")]
    [InlineData("search")]
    [InlineData("login")]
    [InlineData("clips")]
    [InlineData("embed")]
    public void Reserved_words_are_not_channels(string reserved)
    {
        Assert.Equal(TwitchTarget.LinkKind.NotTwitch, Parse("https://www.twitch.tv/" + reserved).Kind);
    }

    [Fact]
    public void Reserved_words_are_rejected_case_insensitively()
    {
        Assert.Equal(TwitchTarget.LinkKind.NotTwitch, Parse("https://www.twitch.tv/Directory").Kind);
    }

    [Fact]
    public void Channel_with_a_dash_is_rejected()
    {
        Assert.Equal(TwitchTarget.LinkKind.NotTwitch, Parse("https://www.twitch.tv/foo-bar").Kind);
    }

    [Fact]
    public void Channel_longer_than_25_chars_is_rejected()
    {
        Assert.Equal(TwitchTarget.LinkKind.NotTwitch,
            Parse("https://www.twitch.tv/" + new string('a', 26)).Kind);
        Assert.Equal(TwitchTarget.LinkKind.Live,
            Parse("https://www.twitch.tv/" + new string('a', 25)).Kind);
    }

    // ---- rejection: ports, userinfo, other hosts ----------------------------------------------

    [Theory]
    [InlineData("https://www.twitch.tv:8443/videos/2967878539")]
    [InlineData("http://www.twitch.tv:8080/kaicenat")]
    public void Non_default_ports_are_rejected(string url)
    {
        Assert.Equal(TwitchTarget.LinkKind.NotTwitch, Parse(url).Kind);
    }

    [Theory]
    [InlineData("https://user:pass@www.twitch.tv/videos/2967878539")]
    [InlineData("https://evil@www.twitch.tv/kaicenat")]
    public void Userinfo_is_rejected(string url)
    {
        Assert.Equal(TwitchTarget.LinkKind.NotTwitch, Parse(url).Kind);
    }

    [Theory]
    [InlineData("https://www.youtube.com/watch?v=abc")]
    [InlineData("https://not-twitch.tv/kaicenat")]
    [InlineData("https://twitch.tv.evil.example/kaicenat")]
    [InlineData("ftp://www.twitch.tv/kaicenat")]
    [InlineData("not a url at all")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Non_twitch_or_malformed_input_is_not_twitch(string? url)
    {
        Assert.Equal(TwitchTarget.LinkKind.NotTwitch, Parse(url).Kind);
        Assert.False(Parse(url).IsTwitch);
    }

    [Fact]
    public void Default_port_443_is_accepted()
    {
        Assert.Equal(TwitchTarget.LinkKind.Vod, Parse("https://www.twitch.tv:443/videos/2967878539").Kind);
    }
}
