using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// Parser for yt-dlp's --print-to-file output (one field per line: url, acodec, ext, duration,
/// title, optional protocol). Fixtures mirror what the pinned 2026.10.26 ELF printed for a real
/// Twitch VOD, live channel and clip. Pure.
/// </summary>
public class TwitchPrintParseTests
{
    // Captured from a real VOD resolution (pinned yt-dlp 2026.10.26): audio_only fMP4 HLS.
    private const string VodOutput =
        "https://d2vi6trrdongqn.cloudfront.net/f076ee162fed1bb59d39_kaicenat_322041967840_1798139214/audio_only/index-dvr.m3u8\n" +
        "mp4a.40.2\n" +
        "mp4\n" +
        "19467\n" +
        "\U0001F381AMP SECRET SANTA\U0001F381BUYING GIFTS FOR FRIENDS\U0001F381DAY 7/7\U0001F381\n" +
        "m3u8_native\n";

    // A live channel: duration is NA (unbounded) and the protocol is the live HLS playlist.
    private const string LiveOutput =
        "https://use23.playlist.ttvnw.net/v1/playlist/CvoEdbX78aHWTDhBQJXSrn5hvfuutluGqVzliNY2xXbUSB0mKZtXWAm85cMxNz45gAJbLiNxFu9Meg20bQgJDlYIsPgfI37jjciy2HR9OvmecFtHnoNRe0i45TW6Mlz9_vXGCi8so-BzcXfPgSPatCE5CQ2Mb0HXM8KPGyl1_WNSaitcjQrsjf4ARYYeGsTy8BO_h3uN4I5_876yLL57GvirzywM5GJsl0z5e7JBOQ1wMQEB5sswiJwxZqkI7ZEjP1TBXpL_y1cyhuUa5SEGBa8ssIje17RHSdmjkyFOzzfd9Zo1YqsMEEo569UBK4rdNJP59Gt5xFDN-kQBNP5DNttnFbLbhKma83ub9YzLcTX3s24-8K17cEu9T6Zw4qnxZpqGdk9bMipxLErFgGOc_q6Mvw1Ws0gpNkZdOZyYD4h4qYQp3ZWySQtJDJZOYsgICpfCClkhzqMZoWAi09mdvt-98bJtAAiUPZ0q6KNjbIzSzQ8vVCM9c2OcwXIU0Sqj2wYT8GNuGXTqh0yKxsZdMhKgNI01HBy0gvIHAgUelFUYghs84pN-HCr_7ROQTZ5S3OFIQrqiW3IP9IYnUaUEapl69uGL8_PzEeLZSdUlOi4qEPBi0iB0RvBZjuxAqNY8i-vi7NkyfeqTit_D_yQljHolq0h11athy6El-zh1R1puBwWpk86hiTy2z1ijqBq5hY-p8wl5mnP0Sk5jXNzQdvKP2ABRw4YvjB99Q4J3CBmnV9hDuTZe9wyzBDoygRNsZcwL4xGFAfBwPl5xWAZLBSMD5s-7M4TdkTQGoYrADoxFJdrcqhdaNctRnr4MLHLP99EY5XaIT8NbTrQXghoMSy4RjbF1dXCzhihWIAEqCXVzLWVhc3QtMjD3EA.m3u8\n" +
        "mp4a.40.2\n" +
        "mp4\n" +
        "NA\n" +
        "kaicenat live stream\n" +
        "m3u8_native\n";

    // A clip: direct MP4, acodec is NA at the top level (the mp4 is video+audio).
    private const string ClipOutput =
        "https://d1ndex63qxojbr.cloudfront.net/nauth/5a1ff50f/landscape/hevc/source/index.mp4?sig=971a\n" +
        "NA\n" +
        "mp4\n" +
        "16\n" +
        "bro as soon as the teacher calls him out\n" +
        "https\n";

    [Fact]
    public void Vod_output_parses_to_the_six_fields()
    {
        var parsed = TwitchPrintParse.Parse(VodOutput);
        Assert.NotNull(parsed);
        Assert.Equal("https://d2vi6trrdongqn.cloudfront.net/f076ee162fed1bb59d39_kaicenat_322041967840_1798139214/audio_only/index-dvr.m3u8",
            parsed!.Url);
        Assert.Equal("mp4a.40.2", parsed.Acodec);
        Assert.Equal("mp4", parsed.Ext);
        Assert.Equal(19467, parsed.DurationSeconds);
        Assert.Equal("\U0001F381AMP SECRET SANTA\U0001F381BUYING GIFTS FOR FRIENDS\U0001F381DAY 7/7\U0001F381", parsed.Title);
        Assert.Equal("m3u8_native", parsed.Protocol);
        Assert.True(parsed.IsUsable);
    }

    [Fact]
    public void Na_duration_on_a_live_stream_comes_back_null()
    {
        var parsed = TwitchPrintParse.Parse(LiveOutput);
        Assert.NotNull(parsed);
        Assert.Null(parsed!.DurationSeconds);
        Assert.Equal("mp4a.40.2", parsed.Acodec);
        Assert.Equal("m3u8_native", parsed.Protocol);
        Assert.Equal("kaicenat live stream", parsed.Title);
    }

    [Fact]
    public void Clip_output_with_NA_acodec_comes_back_null_acodec()
    {
        var parsed = TwitchPrintParse.Parse(ClipOutput);
        Assert.NotNull(parsed);
        Assert.Null(parsed!.Acodec);
        Assert.Equal("mp4", parsed.Ext);
        Assert.Equal(16, parsed.DurationSeconds);
        Assert.Equal("https", parsed.Protocol);
        Assert.Equal("bro as soon as the teacher calls him out", parsed.Title);
    }

    [Fact]
    public void Five_field_form_has_no_protocol()
    {
        const string five = "https://example.test/a.m3u8\nmp4a.40.2\nmp4\n10\ntitle\n";
        var parsed = TwitchPrintParse.Parse(five);
        Assert.NotNull(parsed);
        Assert.Null(parsed!.Protocol);
        Assert.Equal("title", parsed.Title);
        Assert.Equal(10, parsed.DurationSeconds);
    }

    [Fact]
    public void Crlf_line_endings_are_handled()
    {
        var crlf = VodOutput.Replace("\n", "\r\n");
        var parsed = TwitchPrintParse.Parse(crlf);
        Assert.NotNull(parsed);
        Assert.Equal("mp4a.40.2", parsed!.Acodec);
        Assert.Equal(19467, parsed.DurationSeconds);
        Assert.Equal("m3u8_native", parsed.Protocol);
    }

    [Fact]
    public void Multi_line_title_is_collapsed_and_keeps_no_protocol()
    {
        // A title containing a newline shifts every later line; the 6-line rule no longer
        // applies, so the whole remainder is the title and protocol is null.
        const string multi =
            "https://example.test/a.m3u8\nmp4a.40.2\nmp4\n10\nline one\nline two\n";
        var parsed = TwitchPrintParse.Parse(multi);
        Assert.NotNull(parsed);
        Assert.Equal("line one line two", parsed!.Title);
        Assert.Null(parsed.Protocol);
    }

    [Fact]
    public void Trailing_blank_lines_are_ignored()
    {
        var parsed = TwitchPrintParse.Parse(VodOutput + "\n\n\n");
        Assert.NotNull(parsed);
        Assert.Equal("m3u8_native", parsed!.Protocol);
    }

    [Fact]
    public void Empty_or_short_output_is_null()
    {
        Assert.Null(TwitchPrintParse.Parse(null));
        Assert.Null(TwitchPrintParse.Parse(""));
        Assert.Null(TwitchPrintParse.Parse("url\nmp4a.40.2\nmp4\n"));
    }

    [Fact]
    public void Na_url_is_null()
    {
        Assert.Null(TwitchPrintParse.Parse("NA\nmp4a.40.2\nmp4\n1\ntitle\n"));
    }

    [Fact]
    public void Non_numeric_duration_becomes_null()
    {
        var parsed = TwitchPrintParse.Parse("https://x.test/a.m3u8\nmp4a.40.2\nmp4\nnot-a-number\ntitle\n");
        Assert.NotNull(parsed);
        Assert.Null(parsed!.DurationSeconds);
    }

    [Fact]
    public void Field_list_has_url_first_and_title_before_protocol()
    {
        Assert.Equal(["%(url)s", "%(acodec)s", "%(ext)s", "%(duration)s", "%(title)s", "%(protocol)s"],
            TwitchPrintParse.Fields);
    }
}
