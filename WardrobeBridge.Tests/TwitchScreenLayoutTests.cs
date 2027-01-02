using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// PURE Twitch screen geometry: chat column left ~3/4, video card top-right 16:9, volume strip
/// and pill row below the video, the stacked narrow shape, pill layout + hit-testing.
/// </summary>
public class TwitchScreenLayoutTests
{
    private static readonly TwitchRect Content = new(0, 0, 1000, 640);

    [Fact]
    public void Wide_layout_puts_chat_left_and_video_top_right()
    {
        var l = TwitchScreenLayout.Compute(Content, 1f);
        Assert.False(l.Stacked);

        // Chat gets the rest of the width right of the video card, full height.
        Assert.Equal(0f, l.Chat.X);
        Assert.Equal(640f, l.Chat.H);
        // Video: a corner quarter driven by height — 55% of the free height (640 − 22 − 26 −
        // 2×10 = 572 → 314.6), 16:9 → width 559.3, under the 60%-of-width cap (600).
        Assert.Equal(314.6f, l.Video.H, 1);
        Assert.Equal(559.3f, l.Video.W, 1);
        // Flush to the top-right corner of the content rect.
        Assert.Equal(0f, l.Video.Y, 3);
        Assert.Equal(1000f, l.Video.Right, 1);
        Assert.True(l.Chat.Right <= l.Video.X);
        // Volume directly below the video, pills below the volume, both as wide as the card.
        Assert.Equal(l.Video.X, l.Volume.X, 3);
        Assert.Equal(l.Video.W, l.Volume.W, 3);
        Assert.Equal(l.Video.W, l.Pills.W, 3);
        // Volume strip directly below the video; pills directly below the volume.
        Assert.True(l.Volume.Y >= l.Video.Bottom);
        Assert.Equal(l.Video.X, l.Volume.X);
        Assert.Equal(l.Video.W, l.Volume.W);
        Assert.True(l.Pills.Y >= l.Volume.Bottom);
        Assert.True(l.Pills.Bottom <= Content.Bottom + 0.01f);
    }

    [Fact]
    public void Video_never_overflows_the_content_bottom()
    {
        var shortContent = new TwitchRect(0, 0, 1000, 300);
        var l = TwitchScreenLayout.Compute(shortContent, 1f);
        Assert.True(l.Volume.Bottom <= shortContent.Bottom + 0.01f);
        Assert.True(l.Pills.Bottom <= shortContent.Bottom + 0.01f);
        Assert.True(l.Video.W > 0f);
        Assert.True(l.Video.H > 0f);
    }

    [Fact]
    public void Narrow_layout_stacks_video_above_chat()
    {
        var narrow = new TwitchRect(0, 0, 400, 700);
        var l = TwitchScreenLayout.Compute(narrow, 1f);
        Assert.True(l.Stacked);
        Assert.Equal(400f, l.Video.W, 1);
        Assert.Equal(225f, l.Video.H, 1);
        Assert.True(l.Volume.Y >= l.Video.Bottom);
        Assert.True(l.Pills.Y >= l.Volume.Bottom);
        Assert.True(l.Chat.Y >= l.Pills.Bottom - 0.01f);
        Assert.Equal(narrow.Bottom, l.Chat.Bottom, 3);
    }

    [Fact]
    public void Scale_grows_the_gaps_and_strips()
    {
        var one = TwitchScreenLayout.Compute(Content, 1f);
        var two = TwitchScreenLayout.Compute(new TwitchRect(0, 0, 2000, 1280), 2f);
        Assert.Equal(one.Volume.H * 2f, two.Volume.H, 3);
        Assert.Equal(one.Pills.H * 2f, two.Pills.H, 3);
        // The video card's height share scales with the content; the chat takes the rest.
        Assert.Equal(one.Video.H * 2f, two.Video.H, 3);
        Assert.Equal(one.Chat.W * 2f, two.Chat.W, 3);
    }

    [Fact]
    public void Degenerate_content_never_throws_or_goes_negative()
    {
        var l = TwitchScreenLayout.Compute(new TwitchRect(0, 0, 0, 0), 1f);
        Assert.True(l.Video.W >= 0f);
        Assert.True(l.Chat.H >= 0f);
        Assert.True(l.Volume.W >= 0f);

        var zeroScale = TwitchScreenLayout.Compute(Content, 0f);
        Assert.True(zeroScale.Video.W > 0f);
    }

    [Fact]
    public void Pills_layout_left_to_right_capped_and_dropped_when_they_do_not_fit()
    {
        var row = new TwitchRect(100, 50, 220, 26);
        var pills = TwitchScreenLayout.PillRects(row, new[] { 40f, 50f, 40f, 80f }, 1f);
        Assert.Equal(3, pills.Count); // widths: 64, 74, 64 → 64+8+74+8+64 = 218 ≤ 220; the 4th (capped 104) does not fit
        Assert.Equal(100f, pills[0].X);
        Assert.Equal(64f, pills[0].W);
        Assert.Equal(100f + 64f + 8f, pills[1].X);
        Assert.Equal(26f, pills[0].H);

        // A single huge label is capped at the max pill width.
        var capped = TwitchScreenLayout.PillRects(new TwitchRect(0, 0, 500, 26), new[] { 500f }, 1f);
        Assert.Single(capped);
        Assert.Equal(TwitchScreenLayout.PillMaxWidthUnits, capped[0].W);

        // No room: nothing.
        Assert.Empty(TwitchScreenLayout.PillRects(new TwitchRect(0, 0, 10, 26), new[] { 40f }, 1f));
    }

    [Fact]
    public void Pill_hit_testing_picks_the_pill_under_the_pointer()
    {
        var row = new TwitchRect(0, 0, 400, 26);
        var pills = TwitchScreenLayout.PillRects(row, new[] { 40f, 40f }, 1f);
        Assert.Equal(0, TwitchScreenLayout.PillHit(pills, pills[0].X + 1f, pills[0].Y + 1f));
        Assert.Equal(1, TwitchScreenLayout.PillHit(pills, pills[1].X + 1f, pills[1].Y + 1f));
        Assert.Equal(-1, TwitchScreenLayout.PillHit(pills, 399f, 25f));
        Assert.Equal(-1, TwitchScreenLayout.PillHit(pills, -1f, -1f));
    }

    [Fact]
    public void Volume_is_clamped_to_unit_range_and_nan_is_zero()
    {
        Assert.Equal(0f, TwitchScreenLayout.Volume01(-0.5f));
        Assert.Equal(1f, TwitchScreenLayout.Volume01(2f));
        Assert.Equal(0.4f, TwitchScreenLayout.Volume01(0.4f), 5);
        Assert.Equal(0f, TwitchScreenLayout.Volume01(float.NaN));
    }

    [Fact]
    public void Rect_contains_and_clamps()
    {
        var r = new TwitchRect(10, 20, 100, 30);
        Assert.True(r.Contains(10, 20));
        Assert.True(r.Contains(110, 50));
        Assert.False(r.Contains(111, 20));
        Assert.Equal((10f, 50f), r.Clamp(0, 99));
        Assert.Equal((60f, 35f), r.Clamp(60, 35));
    }

    [Fact]
    public void Chip_anchors_inside_the_video_card_top_left()
    {
        var l = TwitchScreenLayout.Compute(Content, 1f);
        Assert.True(l.Chip.X > l.Video.X);
        Assert.True(l.Chip.Y > l.Video.Y);
        Assert.True(l.Chip.X < l.Video.Right);
        Assert.True(l.Chip.Y < l.Video.Bottom);
    }
}
