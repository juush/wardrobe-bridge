using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// The messenger's link-chip pure rules: the host+path snippet label (truncation, scheme/www
/// strip), the flow layout that wraps chips inside the bubble column, and the block-height sum.
/// No ImGui, no game assemblies.
/// </summary>
public class LinkChipTests
{
    [Fact]
    public void Snippet_drops_scheme_and_www_and_keeps_host_and_path()
    {
        Assert.Equal("xivmodarchive.com/modid/123", LinkChip.Snippet("https://www.xivmodarchive.com/modid/123"));
        Assert.Equal("heliosphere.app/mod/x", LinkChip.Snippet("https://heliosphere.app/mod/x"));
        Assert.Equal("unvaulted.lol/mod/9", LinkChip.Snippet("https://unvaulted.lol/mod/9/"));
    }

    [Fact]
    public void Snippet_drops_query_and_fragment()
    {
        Assert.Equal("xivmodarchive.com/modid/1", LinkChip.Snippet("https://xivmodarchive.com/modid/1?ref=abc#top"));
    }

    [Fact]
    public void Snippet_keeps_a_bare_host_when_there_is_no_path()
    {
        Assert.Equal("glamourdresser.com", LinkChip.Snippet("https://glamourdresser.com"));
    }

    [Fact]
    public void Snippet_truncates_long_paths_with_an_ellipsis_within_the_cap()
    {
        var url = "https://xivmodarchive.com/modid/123/" + new string('a', 80);
        var s = LinkChip.Snippet(url);
        Assert.True(s.Length <= LinkChip.MaxSnippetChars);
        Assert.EndsWith("…", s);
        Assert.StartsWith("xivmodarchive.com/modid/123/", s);
    }

    [Fact]
    public void Snippet_of_empty_or_junk_is_empty_prefix_safe()
    {
        Assert.Equal("", LinkChip.Snippet(""));
        Assert.Equal("", LinkChip.Snippet(null));
        Assert.Equal("", LinkChip.Snippet("   "));
    }

    [Fact]
    public void Truncate_respects_the_cap_including_the_ellipsis()
    {
        Assert.Equal("abc", LinkChip.Truncate("abc", 5));
        Assert.Equal("abcd…", LinkChip.Truncate("abcdefgh", 5));
        Assert.Equal("…", LinkChip.Truncate("abcdefgh", 1));
        Assert.Equal("", LinkChip.Truncate("abcdefgh", 0));
    }

    [Fact]
    public void Flow_keeps_fitting_chips_on_one_line()
    {
        var (places, lines) = LinkChip.Flow(new[] { 100f, 100f, 100f }, maxRowW: 400f, gap: 4f);
        Assert.Equal(1, lines);
        Assert.Equal(3, places.Count);
        Assert.Equal(0f, places[0].X);
        Assert.Equal(104f, places[1].X);
        Assert.Equal(208f, places[2].X);
        Assert.All(places, p => Assert.Equal(0, p.Line));
    }

    [Fact]
    public void Flow_wraps_a_chip_that_does_not_fit_onto_the_next_line()
    {
        var (places, lines) = LinkChip.Flow(new[] { 150f, 150f, 150f }, maxRowW: 320f, gap: 4f);
        Assert.Equal(2, lines);
        // chip 0 at 0, chip 1 at 154 (fits: 154+150=304<=320), chip 2 wraps to line 1 at 0.
        Assert.Equal(0f, places[0].X);
        Assert.Equal(154f, places[1].X);
        Assert.Equal(1, places[2].Line);
        Assert.Equal(0f, places[2].X);
    }

    [Fact]
    public void Flow_clamps_a_chip_wider_than_the_row_and_never_overflows()
    {
        var (places, lines) = LinkChip.Flow(new[] { 900f }, maxRowW: 200f, gap: 4f);
        Assert.Equal(1, lines);
        Assert.Equal(200f, Assert.Single(places).Width);
    }

    [Fact]
    public void Flow_of_nothing_is_zero_lines()
    {
        var (places, lines) = LinkChip.Flow(Array.Empty<float>(), 200f, 4f);
        Assert.Empty(places);
        Assert.Equal(0, lines);
    }

    [Fact]
    public void Block_height_counts_lines_gaps_and_the_waiting_subtitle_only_when_waiting()
    {
        var chipH = 20f;
        var gap = 4f;
        var sub = 14f;
        Assert.Equal(0f, LinkChip.BlockHeight(0, chipH, gap, sub, true));
        Assert.Equal(20f, LinkChip.BlockHeight(1, chipH, gap, sub, false));
        Assert.Equal(44f, LinkChip.BlockHeight(2, chipH, gap, sub, false));
        // Waiting adds the subtitle line plus one gap (20 + 4 + 14).
        Assert.Equal(20f + 4f + 14f, LinkChip.BlockHeight(1, chipH, gap, sub, true));
    }

    [Fact]
    public void Waiting_subtitle_and_queued_label_are_pinned_strings()
    {
        Assert.Equal("Waiting for Wardrobe", LinkChip.WaitingSubtitle);
        Assert.Equal("Queued", LinkChip.QueuedLabel);
    }

    // --- Embed card layout ---

    [Fact]
    public void CardWidth_spans_the_full_message_column()
    {
        // The card IS the row: its width equals the bubble column (scale-independent).
        Assert.Equal(500f, LinkChip.CardWidth(500f, 2f));
        Assert.Equal(90f, LinkChip.CardWidth(90f, 2f));
        Assert.Equal(0f, LinkChip.CardWidth(0f, 2f));
    }

    [Fact]
    public void FlowMixed_gives_cards_exclusive_full_width_lines()
    {
        var widths = new float[] { 40f, 100f, 50f };
        var cards = new[] { false, true, false };
        var (places, lines, cardLines) = LinkChip.FlowMixed(widths, cards, 200f, 400f, 4f);
        Assert.Equal(3, lines);
        Assert.Equal(0, places[0].Line);
        // The card occupies line 1 alone, full card width, X 0.
        Assert.Equal(1, places[1].Line);
        Assert.Equal(0f, places[1].X);
        Assert.Equal(200f, places[1].Width);
        Assert.True(cardLines[1]);
        Assert.False(cardLines[0]);
        // The trailing text chip starts a fresh text line.
        Assert.Equal(2, places[2].Line);
        Assert.False(cardLines[2]);
    }

    [Fact]
    public void FlowMixed_wraps_text_chips_without_sharing_card_lines()
    {
        var widths = new float[] { 300f, 300f, 100f };
        var cards = new[] { true, false, false };
        var (places, lines, cardLines) = LinkChip.FlowMixed(widths, cards, 200f, 400f, 4f);
        Assert.Equal(3, lines);
        Assert.True(cardLines[0]);
        Assert.False(cardLines[1]);
        Assert.False(cardLines[2]);
        Assert.Equal(1, places[1].Line);
        Assert.Equal(2, places[2].Line); // wrapped: 300+4+300 > 400
    }

    [Fact]
    public void BlockHeightMixed_sums_per_line_heights_and_subtitle()
    {
        var cardLines = new[] { true, false };
        // card line 40 + gap 4 + chip line 20 = 64; waiting adds gap 4 + subtitle 10.
        Assert.Equal(64f, LinkChip.BlockHeightMixed(2, cardLines, 20f, 40f, 4f, 10f, false));
        Assert.Equal(78f, LinkChip.BlockHeightMixed(2, cardLines, 20f, 40f, 4f, 10f, true));
        Assert.Equal(0f, LinkChip.BlockHeightMixed(0, cardLines, 20f, 40f, 4f, 10f, true));
    }

    [Fact]
    public void CardHeight_matches_the_draw_geometry()
    {
        // pad + title line + row gap + image row + row gap + button row (line + 0.6 pad) + pad
        // = (2.6 pad + 2 gap)*scale + 2 lines + thumb, all scaled — the title sits on top now.
        var expected = (2.6f * 8f + 2f * 6f) * 2f + 2f * 20f + 40f * 2f;
        Assert.Equal(expected, LinkChip.CardHeight(40f * 2f, 20f, 2f));
    }

    [Fact]
    public void SnippetHost_names_the_host_without_path_or_www()
    {
        Assert.Equal("xivmodarchive.com", LinkChip.SnippetHost("https://www.xivmodarchive.com/modid/165612"));
        Assert.Equal("xivmodarchive.com", LinkChip.SnippetHost("https://xivmodarchive.com/"));
        Assert.Equal("", LinkChip.SnippetHost(""));
        Assert.Equal("", LinkChip.SnippetHost(null));
    }

    /// Bidi overrides (RLO U+202E) and other format characters survive char.IsControl, so an
    /// attacker-chosen marketplace page title could visually reverse the label text (audit F-01).
    [Fact]
    public void StripSpoofable_removes_control_and_format_characters()
    {
        // RLO reverses the rendering of everything after it; isolates/CF chars likewise.
        Assert.Equal("OfficialReward", LinkChip.StripSpoofable("Official\u202eReward"));
        Assert.Equal("ab", LinkChip.StripSpoofable("\u2066ab\u2069"));
        // Zero-width joiner is Cf too.
        Assert.Equal("ab", LinkChip.StripSpoofable("a\u200db"));
        // Plain text (and combining marks like accents — Mn, not Cf) passes through untouched.
        Assert.Equal("Café", LinkChip.StripSpoofable("Caf\u00e9"));
        Assert.Equal("", LinkChip.StripSpoofable(null));
    }

    /// Truncate strips spoofables BEFORE cutting, so the ellipsis can never be relocated by a
    /// bidi override and the character budget counts visible text only.
    [Fact]
    public void Truncate_strips_spoofables_before_cutting()
    {
        var rlo = "ab\u202ecd";
        Assert.Equal("abcd", LinkChip.Truncate(rlo, 10));
        Assert.Equal(4, LinkChip.Truncate(rlo, 10).Length);
        // After stripping, the cut counts real characters.
        Assert.Equal("ab…", LinkChip.Truncate(rlo, 3));
    }
}
