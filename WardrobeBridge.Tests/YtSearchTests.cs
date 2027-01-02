using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// Pure layer for YouTube search in Overture: the ytsearch pseudo-URL grammar, the parser for
/// yt-dlp's per-field --print output (six fields per entry: id, title, channel, duration,
/// view_count, thumbnail), the NA convention, a wrapped title, the derived thumbnail URL and the
/// human formatters. Fixtures are synthetic output shaped like the pinned yt-dlp 2026.10.26
/// --print-to-file would emit for `ytsearch2:... --flat-playlist`.
/// </summary>
public class YtSearchTests
{
    // Two flat search entries: a normal video and one with a missing duration/view count.
    // yt-dlp's --print writes "NA" for an absent field (one line per field, always six).
    private const string TwoResults =
        "dQw4w9WgXcQ\n" +
        "Never Gonna Give You Up\n" +
        "Rick Astley\n" +
        "212\n" +
        "1650000000\n" +
        "NA\n" +
        "jNQXAC9IVRw\n" +
        "Me at the zoo\n" +
        "jawed\n" +
        "NA\n" +
        "NA\n" +
        "NA\n";

    [Fact]
    public void BuildQuery_CountQuery()
    {
        Assert.Equal("ytsearch10:lofi beats", YtSearch.BuildQuery("lofi beats"));
        Assert.Equal("ytsearch5:lofi beats", YtSearch.BuildQuery("  lofi beats  ", 5));
    }

    [Fact]
    public void BuildQuery_BlankIsNull()
    {
        Assert.Null(YtSearch.BuildQuery(null));
        Assert.Null(YtSearch.BuildQuery(""));
        Assert.Null(YtSearch.BuildQuery("   "));
    }

    [Fact]
    public void BuildQuery_ClampsCount()
    {
        Assert.Equal("ytsearch1:x", YtSearch.BuildQuery("x", 0));
        Assert.Equal("ytsearch50:x", YtSearch.BuildQuery("x", 999));
    }

    [Fact]
    public void BuildQuery_TruncatesLongQuery()
    {
        var longQuery = new string('a', 500);
        var built = YtSearch.BuildQuery(longQuery);
        Assert.NotNull(built);
        Assert.StartsWith("ytsearch10:", built);
        Assert.Equal("ytsearch10:".Length + YtSearch.MaxQueryLength, built!.Length);
    }

    [Fact]
    public void BuildQuery_PastedUrlIsSearchedAsTextNotResolved()
    {
        // The leading ytsearchN: always wins so a pasted URL cannot become a second resolve.
        var built = YtSearch.BuildQuery("https://www.youtube.com/watch?v=dQw4w9WgXcQ");
        Assert.Equal("ytsearch10:https://www.youtube.com/watch?v=dQw4w9WgXcQ", built);
    }

    [Fact]
    public void Parse_TwoResults()
    {
        var results = YtSearch.Parse(TwoResults);
        Assert.Equal(2, results.Count);

        var first = results[0];
        Assert.Equal("dQw4w9WgXcQ", first.VideoId);
        Assert.Equal("Never Gonna Give You Up", first.Title);
        Assert.Equal("Rick Astley", first.Channel);
        Assert.Equal(212, first.DurationSeconds);
        Assert.Equal(1650000000, first.ViewCount);
        Assert.Null(first.ThumbnailUrl);
        Assert.Equal("https://www.youtube.com/watch?v=dQw4w9WgXcQ", first.WatchUrl);
        Assert.True(first.IsUsable);

        var second = results[1];
        Assert.Equal("jNQXAC9IVRw", second.VideoId);
        Assert.Equal("Me at the zoo", second.Title);
        Assert.Equal("jawed", second.Channel);
        Assert.Null(second.DurationSeconds);
        Assert.Null(second.ViewCount);
    }

    [Fact]
    public void Parse_EmptyOutputIsEmptyList()
    {
        Assert.Empty(YtSearch.Parse(null));
        Assert.Empty(YtSearch.Parse(""));
        Assert.Empty(YtSearch.Parse("   \n\n"));
    }

    [Fact]
    public void Parse_CrlfAndTrailingBlanks()
    {
        var crlf = TwoResults.Replace("\n", "\r\n") + "\r\n\r\n";
        var results = YtSearch.Parse(crlf);
        Assert.Equal(2, results.Count);
        Assert.Equal("Rick Astley", results[0].Channel);
    }

    [Fact]
    public void Parse_WrappedTitleJoinsAndKeepsTheTail()
    {
        // A title with an embedded newline stretches the record to seven lines: the tail is
        // still the last four lines (channel, duration, view_count, thumbnail).
        var text =
            "abc123XYZ01\n" +
            "Part one of the\n" +
            "title\n" +
            "Some Channel\n" +
            "123.5\n" +
            "4200\n" +
            "NA\n";
        var results = YtSearch.Parse(text);
        Assert.Single(results);
        Assert.Equal("abc123XYZ01", results[0].VideoId);
        Assert.Equal("Part one of the title", results[0].Title);
        Assert.Equal("Some Channel", results[0].Channel);
        Assert.Equal(123.5, results[0].DurationSeconds);
        Assert.Equal(4200, results[0].ViewCount);
    }

    [Fact]
    public void Parse_DropsEntriesWithNoId()
    {
        var text =
            "NA\n" +
            "A playlist-ish entry\n" +
            "Channel\n" +
            "10\n" +
            "5\n" +
            "NA\n" +
            "realid00001\n" +
            "Real entry\n" +
            "Channel\n" +
            "20\n" +
            "7\n" +
            "NA\n";
        var results = YtSearch.Parse(text);
        Assert.Single(results);
        Assert.Equal("realid00001", results[0].VideoId);
    }

    [Fact]
    public void Parse_TrailingPartialRecordIsDropped()
    {
        var text = "onlyid\nJust A Title\nChannel\n";
        Assert.Empty(YtSearch.Parse(text));
    }

    [Fact]
    public void ThumbnailUrlFor_BuildsTheDerivedImageUrl()
    {
        Assert.Equal("https://i.ytimg.com/vi/dQw4w9WgXcQ/mqdefault.jpg",
            YtSearch.ThumbnailUrlFor("dQw4w9WgXcQ"));
    }

    [Fact]
    public void ThumbnailUrlFor_RejectsBlankAndPathBreakingIds()
    {
        Assert.Null(YtSearch.ThumbnailUrlFor(null));
        Assert.Null(YtSearch.ThumbnailUrlFor("  "));
        Assert.Null(YtSearch.ThumbnailUrlFor("a/b"));
        Assert.Null(YtSearch.ThumbnailUrlFor("a b"));
        Assert.Null(YtSearch.ThumbnailUrlFor("a?x"));
        Assert.Null(YtSearch.ThumbnailUrlFor("a#x"));
    }

    [Fact]
    public void FormatDuration_HumanShapes()
    {
        Assert.Equal("16s", YtSearch.FormatDuration(16));
        Assert.Equal("3m 4s", YtSearch.FormatDuration(184));
        Assert.Equal("1h 2m", YtSearch.FormatDuration(3720));
        Assert.Equal("1h", YtSearch.FormatDuration(3600));
        Assert.Equal("—", YtSearch.FormatDuration(null));
        Assert.Equal("—", YtSearch.FormatDuration(double.NaN));
        Assert.Equal("—", YtSearch.FormatDuration(-1));
    }

    [Fact]
    public void FormatViews_HumanShapes()
    {
        Assert.Equal("12 views", YtSearch.FormatViews(12));
        Assert.Equal("43.2K views", YtSearch.FormatViews(43_210));
        Assert.Equal("1.2M views", YtSearch.FormatViews(1_234_567));
        Assert.Equal("—", YtSearch.FormatViews(null));
    }

    [Fact]
    public void Fields_AreSixAndStable()
    {
        Assert.Equal(6, YtSearch.Fields.Count);
        Assert.Equal(6, YtSearch.FieldCount);
        Assert.Equal("%(id)s", YtSearch.Fields[0]);
        Assert.Equal("%(title)s", YtSearch.Fields[1]);
        Assert.Equal("%(channel)s", YtSearch.Fields[2]);
        Assert.Equal("%(duration)s", YtSearch.Fields[3]);
        Assert.Equal("%(view_count)s", YtSearch.Fields[4]);
        Assert.Equal("%(thumbnail)s", YtSearch.Fields[5]);
    }
}
