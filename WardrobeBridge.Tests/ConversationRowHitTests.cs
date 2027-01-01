using System.Numerics;
using WardrobeBridge.Ui;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// Regression guard for the Messages list hover ✕ that "did not reliably remove the row".
///
/// Root cause was an ImGui overlapping-item rule around the close button: the ✕ sits INSIDE
/// the row's rect and is submitted AFTER the row, so the moment the pointer reached the ✕ the
/// close item stole hover from the row — and because the close item was only submitted while
/// the ROW reported IsItemHovered(), the button flickered (submitted / not submitted on
/// alternating frames) and clicks fell through to the row (opening the chat instead of closing
/// it). The fix: geometry in <see cref="ConversationRowHit"/>, the close item submitted whenever
/// the pointer is inside the row, and the row's click handler yielding to the close zone.
/// </summary>
public class ConversationRowHitTests
{
    private static readonly Vector2 RowMin = new(100f, 200f);
    private const float RowW = 300f;
    private const float RowH = 56f;

    [Fact]
    public void Close_rect_sits_inside_the_row_at_the_right_edge()
    {
        var (min, max) = ConversationRowHit.CloseRect(RowMin, RowW, RowH, scale: 1f);
        Assert.Equal(new Vector2(RowMin.X + RowW - 16f - 8f, RowMin.Y + (RowH - 16f) * 0.5f), min);
        Assert.Equal(16f, max.X - min.X);
        Assert.Equal(16f, max.Y - min.Y);
        // Wholly inside the row rect: the button is a subset of the row and can never poke out.
        Assert.True(min.X >= RowMin.X && max.X <= RowMin.X + RowW);
        Assert.True(min.Y >= RowMin.Y && max.Y <= RowMin.Y + RowH);
    }

    [Fact]
    public void Close_rect_scales_with_the_ui_scale()
    {
        var (minS, maxS) = ConversationRowHit.CloseRect(RowMin, RowW, RowH, scale: 2f);
        var (min1, max1) = ConversationRowHit.CloseRect(RowMin, RowW, RowH, scale: 1f);
        Assert.Equal(32f, maxS.X - minS.X);
        // Vertically centred in the row at every scale: the centre is the row's midpoint.
        Assert.Equal(RowMin.Y + RowH * 0.5f, (minS.Y + maxS.Y) * 0.5f);
        Assert.Equal(RowMin.Y + RowH * 0.5f, (min1.Y + max1.Y) * 0.5f);
        // The right inset from the row edge is 8*scale, and the max edge sits one d (=16*scale)
        // further in: min.X is rowRight - 24*scale.
        Assert.Equal(RowMin.X + RowW - 24f * 2f, minS.X);
        Assert.Equal(RowMin.X + RowW - 24f * 1f, min1.X);
    }

    [Fact]
    public void The_close_rect_centre_is_in_the_close_zone_and_in_the_row()
    {
        var (min, max) = ConversationRowHit.CloseRect(RowMin, RowW, RowH, 1f);
        var centre = (min + max) * 0.5f;
        Assert.True(ConversationRowHit.PointerInClose(centre, min, max));
        Assert.True(ConversationRowHit.PointerInRow(centre, RowMin, RowMin + new Vector2(RowW, RowH)));
    }

    [Fact]
    public void The_row_body_left_of_the_close_zone_is_in_the_row_but_not_in_the_close()
    {
        var (min, max) = ConversationRowHit.CloseRect(RowMin, RowW, RowH, 1f);
        var namePoint = new Vector2(RowMin.X + 20f, RowMin.Y + RowH * 0.5f);
        Assert.True(ConversationRowHit.PointerInRow(namePoint, RowMin, RowMin + new Vector2(RowW, RowH)));
        Assert.False(ConversationRowHit.PointerInClose(namePoint, min, max));
    }

    [Fact]
    public void A_pointer_outside_the_row_never_counts_as_hovering_it()
    {
        var rowMax = RowMin + new Vector2(RowW, RowH);
        foreach (var p in new[]
        {
            RowMin - new Vector2(1f, 1f),
            new Vector2(rowMax.X + 1f, RowMin.Y + 1f),
            new Vector2(RowMin.X + 1f, rowMax.Y + 1f),
            new Vector2(RowMin.X + 1f, RowMin.Y - 10f),
        })
        {
            Assert.False(ConversationRowHit.PointerInRow(p, RowMin, rowMax));
        }
    }

    [Fact]
    public void Row_rect_edges_are_inclusive_matching_the_other_hit_tests()
    {
        var rowMax = RowMin + new Vector2(RowW, RowH);
        Assert.True(ConversationRowHit.PointerInRow(RowMin, RowMin, rowMax));
        Assert.True(ConversationRowHit.PointerInRow(rowMax, RowMin, rowMax));
        var (min, max) = ConversationRowHit.CloseRect(RowMin, RowW, RowH, 1f);
        Assert.True(ConversationRowHit.PointerInClose(min, min, max));
        Assert.True(ConversationRowHit.PointerInClose(max, min, max));
    }
}
