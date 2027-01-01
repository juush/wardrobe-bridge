using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// The phone chat's top-right muted "Name@World" label (Security/PhonePeerLabel.cs) — text and
/// truncation rules pinned pure (no ImGui): the whole key where it fits, the world half shrinks
/// first, the name half only when it alone is too wide.
/// </summary>
public class PhonePeerLabelTests
{
    /// <summary>Monospace measure: every character is 10 wide.</summary>
    private static float M(string s) => s.Length * 10f;

    [Fact]
    public void A_full_peer_key_is_the_label_unchanged()
    {
        Assert.Equal("Coy Fae@Ultros", PhonePeerLabel.Text("Coy Fae@Ultros"));
    }

    [Fact]
    public void A_bare_name_reads_as_the_name_and_never_a_dangling_at()
    {
        Assert.Equal("Coy Fae", PhonePeerLabel.Text("Coy Fae"));
        Assert.Equal("Coy Fae", PhonePeerLabel.Text("Coy Fae@"));
    }

    [Fact]
    public void Empty_or_whitespace_peers_draw_nothing()
    {
        Assert.Equal(string.Empty, PhonePeerLabel.Text(""));
        Assert.Equal(string.Empty, PhonePeerLabel.Text("   "));
        Assert.Equal(string.Empty, PhonePeerLabel.Text(null));
        Assert.Equal(string.Empty, PhonePeerLabel.Fit("", 100f, M));
        Assert.Equal(string.Empty, PhonePeerLabel.Fit("Coy Fae@Ultros", 0f, M));
    }

    [Fact]
    public void A_label_that_fits_is_returned_verbatim()
    {
        Assert.Equal("Coy Fae@Ultros", PhonePeerLabel.Fit("Coy Fae@Ultros", 200f, M));
        Assert.Equal("Coy Fae@Ultros", PhonePeerLabel.Fit("Coy Fae@Ultros", 140f, M));
    }

    [Fact]
    public void Truncation_shortens_the_world_half_and_keeps_the_name_and_at()
    {
        // "Coy Fae@Ultros" is 14 chars = 140 wide; 120 wide fits "Coy Fae@U…"? 10 chars = 100,
        // 11 = 110, 12 = 120 -> "Coy Fae@Ult…" (12 chars) fits, 13 "Coy Fae@Ultr…" = 130 too wide.
        var fit = PhonePeerLabel.Fit("Coy Fae@Ultros", 120f, M);
        Assert.Equal("Coy Fae@Ult…", fit);
        Assert.True(fit.StartsWith("Coy Fae@"));
        Assert.True(fit.EndsWith("…"));
    }

    [Fact]
    public void When_only_the_name_plus_at_plus_ellipsis_fits_the_world_is_dropped_but_the_at_stays()
    {
        // "Coy Fae@…" is 9 chars = 90 wide; 90 fits it, 80 does not (name alone 7 chars = 70 + …).
        Assert.Equal("Coy Fae@…", PhonePeerLabel.Fit("Coy Fae@Ultros", 90f, M));
    }

    [Fact]
    public void A_name_too_wide_even_without_the_world_is_cut_with_a_trailing_ellipsis()
    {
        var fit = PhonePeerLabel.Fit("Bartholomew@Ultros", 80f, M);
        Assert.Equal("Barthol…", fit);
        Assert.DoesNotContain("@", fit);
    }

    [Fact]
    public void Nothing_fits_returns_empty()
    {
        Assert.Equal(string.Empty, PhonePeerLabel.Fit("Coy Fae@Ultros", 5f, M));
    }

    [Fact]
    public void The_label_x_is_right_aligned_to_the_band_and_clamped_left_of_the_name()
    {
        // 200 band right, 100 label -> 100 when the name leaves room (minX 80). When the name
        // extends further right (minX 120) the label is clamped left to that edge.
        Assert.Equal(100f, PhonePeerLabel.X(200f, 100f, minX: 80f));
        Assert.Equal(120f, PhonePeerLabel.X(200f, 100f, minX: 120f));
    }

    [Fact]
    public void The_label_y_centres_in_the_header_band()
    {
        // 24 band top, 20 band height, 14 line height -> 24 + 3 = 27.
        Assert.Equal(27f, PhonePeerLabel.Y(24f, 20f, 14f));
    }
}
