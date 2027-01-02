using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// The chat bubble's word wrap with the hard-break rule: a token wider than the whole column
/// (a pasted URL is the classic case) is split character-by-character across lines instead of
/// overflowing the bubble, while normal words keep the greedy space-wrap behaviour. Measured
/// with a synthetic measurer (10 units per char) so the rules are pinned without ImGui.
/// </summary>
public class WordWrapTests
{
    // Every character measures exactly 10 units; a space also 10 (candidate includes it).
    private static float M(string s) => s.Length * 10f;

    [Fact]
    public void Normal_words_wrap_greedily_on_spaces()
    {
        // "aa bb cc" with column 25: "aa bb" (50) fits; adding "cc" (60) overflows -> break.
        var w = WordWrap.Wrap("aa bb cc", 50f, M);
        Assert.Equal("aa bb\ncc", w);
    }

    [Fact]
    public void An_oversized_url_hard_breaks_across_lines_instead_of_overflowing()
    {
        // A 12-char URL in a 5-char-wide column: broken 5/5/2.
        var w = WordWrap.Wrap("abcdefghij kl", 50f, M);
        Assert.Equal("abcde\nfghij\nkl", w);
    }

    [Fact]
    public void The_word_after_a_hard_broken_url_continues_after_its_last_fragment()
    {
        var w = WordWrap.Wrap("https://example.com/very/long/path hi", 50f, M);
        // 37-char URL -> fragments of 5 up to 35, remainder "h" on the last fragment line,
        // then "hi" would exceed -> its own line.
        var lines = w.Split('\n');
        Assert.Equal(8, lines.Length);
        Assert.EndsWith("h", lines[^2]);
        Assert.Equal("hi", lines[^1]);
    }

    [Fact]
    public void Explicit_newlines_are_honoured_and_blank_lines_survive()
    {
        var w = WordWrap.Wrap("aa\n\nbb", 50f, M);
        Assert.Equal("aa\n\nbb", w);
    }

    [Fact]
    public void Short_text_is_not_touched()    {
        var w = WordWrap.Wrap("hi", 50f, M);
        Assert.Equal("hi", w);
    }

    [Fact]
    public void Null_and_empty_yield_empty()
    {
        Assert.Equal("", WordWrap.Wrap(null, 50f, M));
        Assert.Equal("", WordWrap.Wrap("", 50f, M));
    }
}
