using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

public class NotifyRowsTests
{
    /// <summary>Monospace measure: every character is 10 wide.</summary>
    private static float FixedMeasure(string s) => s.Length * 10f;

    [Fact]
    public void Row_height_is_uniform_actor_line_plus_two_text_lines_plus_padding()
    {
        // 5 units of scale above + below the three lines.
        Assert.Equal(18f * 3f + 10f, NotifyRows.RowHeight(18f, 1f));
        Assert.Equal(18f * 3f + 20f, NotifyRows.RowHeight(18f, 2f));
    }

    [Fact]
    public void Short_text_stays_one_line_without_ellipsis()
    {
        var out_ = NotifyRows.WrapClamped("hello", 100f, FixedMeasure, 2);
        Assert.Equal("hello", out_);
    }

    [Fact]
    public void Long_text_wraps_onto_a_second_line()
    {
        // "aaaa bbbb cccc" is 140 wide; 100 max width forces a wrap after "aaaa bbbb".
        var out_ = NotifyRows.WrapClamped("aaaa bbbb cccc", 100f, FixedMeasure, 2);
        Assert.Equal("aaaa bbbb\ncccc", out_);
    }

    [Fact]
    public void Text_longer_than_two_lines_clamps_with_an_ellipsis_on_the_last_line()
    {
        // Five 4-char words; only the first two fit in two lines of 100 width.
        var out_ = NotifyRows.WrapClamped("aaaa bbbb cccc dddd eeee", 100f, FixedMeasure, 2);
        Assert.True(out_.EndsWith("…"));
        Assert.Equal(2, out_.Split('\n').Length);
        Assert.StartsWith("aaaa bbbb\n", out_);
    }

    [Fact]
    public void Empty_and_whitespace_input_return_an_empty_string()
    {
        Assert.Equal(string.Empty, NotifyRows.WrapClamped("", 100f, FixedMeasure, 2));
        Assert.Equal(string.Empty, NotifyRows.WrapClamped("   ", 100f, FixedMeasure, 2));
    }

    [Fact]
    public void One_word_wider_than_the_column_is_cut_with_an_ellipsis()
    {
        var out_ = NotifyRows.WrapClamped("aaaaaaaaaa", 50f, FixedMeasure, 2);
        Assert.True(out_.EndsWith("…"));
        Assert.True(FixedMeasure(out_) <= 50f);
    }

    [Fact]
    public void Actor_line_clamps_to_a_single_line()
    {
        var out_ = NotifyRows.WrapClamped("A Very Long Actor Name Here", 100f, FixedMeasure, 1);
        Assert.DoesNotContain('\n', out_);
        Assert.True(out_.EndsWith("…"));
    }

    [Fact]
    public void Max_lines_zero_or_negative_returns_empty()
    {
        Assert.Equal(string.Empty, NotifyRows.WrapClamped("hello", 100f, FixedMeasure, 0));
        Assert.Equal(string.Empty, NotifyRows.WrapClamped("hello", 100f, FixedMeasure, -1));
    }

    [Fact]
    public void Ellipsis_marker_itself_never_overflows_the_width()
    {
        // The wrapped result's every line must respect the width after the ellipsis is appended.
        var out_ = NotifyRows.WrapClamped("aabb ccdd eeff gghh iijj kkll", 70f, FixedMeasure, 2);
        foreach (var line in out_.Split('\n'))
            Assert.True(FixedMeasure(line) <= 70f, $"line '{line}' exceeds the width");
    }

    [Fact]
    public void Ellipsis_shortening_terminates_when_the_marker_itself_overflows()
    {
        // Regression: the old trim loop stripped and re-applied the ellipsis without ever
        // removing a content character — an infinite loop that froze the game render thread on
        // the first truncated notification. A width that forces the trim (line + ellipsis over
        // the limit) must terminate and respect the width.
        var out_ = NotifyRows.WrapClamped("word secondword thirdword fourthword", 65f, FixedMeasure, 2);
        foreach (var line in out_.Split('\n'))
            Assert.True(FixedMeasure(line) <= 65f, $"line '{line}' exceeds the width");
        Assert.True(out_.EndsWith("…"));
    }
}
