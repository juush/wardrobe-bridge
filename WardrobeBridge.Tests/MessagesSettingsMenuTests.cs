using System.Numerics;
using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// The Messages app's settings cog pill + dropdown (Security/MessagesSettingsMenu): the cog is
/// the atlas-safe gear the notifications panel uses (U+2699), the dropdown hangs from the top
/// of the app area with one row per app-specific setting (the New-message popups switch that
/// moved out of the global Settings screen), the slide is a short ease-out with no overshoot,
/// and the dismissal rules match the Messages overlays (outside click, right click, header
/// pills are the bar's own).
/// </summary>
public class MessagesSettingsMenuTests
{
    private static readonly Vector2 CardMin = new(20f, 34f);
    private static readonly Vector2 CardMax = new(740f, 500f);

    [Fact]
    public void The_cog_reuses_the_atlas_safe_gear_and_has_a_messages_tooltip()
    {
        Assert.Equal("\u2699", MessagesSettingsMenu.Glyph);
        Assert.Equal(NotifyCog.Glyph, MessagesSettingsMenu.Glyph);
        Assert.Equal("Messages settings", MessagesSettingsMenu.Tooltip);
        Assert.Equal("messages-settings", MessagesSettingsMenu.ActionId);
    }

    [Fact]
    public void The_popups_row_carries_the_config_flag_and_the_settings_screen_wording()
    {
        var on = MessagesSettingsMenu.Rows(popupsEnabled: true);
        var row = Assert.Single(on);
        Assert.Equal(MessagesSettingsMenu.PopupsRowId, row.Id);
        Assert.Equal("New-message popups", row.Label);
        Assert.True(row.Value);
        Assert.Equal("On — a new message pops out or shows a row", row.Subtitle);

        var off = Assert.Single(MessagesSettingsMenu.Rows(popupsEnabled: false));
        Assert.False(off.Value);
        Assert.Equal("Off — messages still land, unread count only", off.Subtitle);
    }

    [Fact]
    public void The_master_whisper_switch_is_not_one_of_the_rows()
    {
        // The global kill switch stays in the global Settings screen; the dropdown only holds
        // the app-specific settings.
        var rows = MessagesSettingsMenu.Rows(true);
        Assert.DoesNotContain(rows, r => r.Id.Contains("messaging", StringComparison.OrdinalIgnoreCase)
            && r.Id != MessagesSettingsMenu.PopupsRowId);
        Assert.Single(rows);
    }

    [Fact]
    public void The_dropdown_hangs_below_the_header_and_is_capped_narrower_than_the_app_card()
    {
        var layout = MessagesSettingsMenu.Layout(CardMin, CardMax, scale: 1f, rowCount: 1);
        Assert.True(layout.HasRows);
        // The panel starts BELOW the app card's top (TopOffset) so the top outline and the
        // drop shadow are fully visible under the header row instead of being tucked under it.
        Assert.Equal(CardMin.Y + MessagesSettingsMenu.TopOffset, layout.Min.Y, 3);
        Assert.Equal(MessagesSettingsMenu.TopOffset, layout.Min.Y - CardMin.Y, 3);
        // The panel is capped at MaxWidth and centred in the card: a visible margin either
        // side so the outline reads as its own floating card.
        Assert.Equal(MessagesSettingsMenu.MaxWidth, layout.Max.X - layout.Min.X, 3);
        // The cap, the side margin and the top offset all scale with the draw scale.
        var scaled = MessagesSettingsMenu.Layout(CardMin, CardMax, scale: 1.3f, rowCount: 1);
        Assert.Equal(MessagesSettingsMenu.MaxWidth * 1.3f, scaled.Max.X - scaled.Min.X, 3);
        Assert.Equal(MessagesSettingsMenu.TopOffset * 1.3f, scaled.Min.Y - CardMin.Y, 3);
        var leftGap = layout.Min.X - CardMin.X;
        var rightGap = CardMax.X - layout.Max.X;
        Assert.Equal(leftGap, rightGap, 3);
        Assert.True(leftGap >= MessagesSettingsMenu.SideMargin, $"left margin was {leftGap}");
        // Narrow (phone) card: the cap does not apply, the panel is the card minus SideMargin
        // both sides.
        var phone = MessagesSettingsMenu.Layout(new Vector2(10f, 20f), new Vector2(290f, 400f), scale: 1f, rowCount: 1);
        Assert.Equal(MessagesSettingsMenu.SideMargin, phone.Min.X - 10f, 3);
        Assert.Equal(MessagesSettingsMenu.SideMargin, 290f - phone.Max.X, 3);
        Assert.Equal(MessagesSettingsMenu.TopOffset, phone.Min.Y - 20f, 3);
        // One row inside, padded on both sides.
        var row = Assert.Single(layout.Rows);
        Assert.Equal(layout.Min.X + MessagesSettingsMenu.Pad, row.Min.X, 3);
        Assert.Equal(layout.Max.X - MessagesSettingsMenu.Pad, row.Max.X, 3);
        Assert.Equal(MessagesSettingsMenu.RowHeight, row.Height, 3);
        // The row sits below the title line and inside the panel.
        Assert.True(row.Min.Y >= layout.Min.Y + MessagesSettingsMenu.Pad + MessagesSettingsMenu.TitleHeight);
        Assert.True(row.Max.Y <= layout.Max.Y);
    }

    [Fact]
    public void More_rows_stack_downward_and_grow_the_panel()
    {
        var one = MessagesSettingsMenu.Layout(CardMin, CardMax, scale: 1f, rowCount: 1);
        var two = MessagesSettingsMenu.Layout(CardMin, CardMax, scale: 1f, rowCount: 2);
        Assert.True(two.Max.Y > one.Max.Y);
        Assert.Equal(one.Rows[0].Min, two.Rows[0].Min);
        Assert.Equal(two.Rows[0].Max.Y + MessagesSettingsMenu.RowGap, two.Rows[1].Min.Y, 3);
        // Rows never overlap.
        Assert.True(two.Rows[0].Max.Y < two.Rows[1].Min.Y);
    }

    [Fact]
    public void The_layout_scales_with_the_draw_scale()
    {
        var one = MessagesSettingsMenu.Layout(CardMin, CardMax, scale: 1f, rowCount: 1);
        var s = MessagesSettingsMenu.Layout(CardMin, CardMax, scale: 1.3f, rowCount: 1);
        Assert.Equal(MessagesSettingsMenu.RowHeight * 1.3f, s.Rows[0].Height, 3);
        Assert.Equal(MessagesSettingsMenu.Pad * 1.3f, s.Rows[0].Min.X - s.Min.X, 3);
        Assert.Equal(one.Rows[0].Min.Y - one.Min.Y, (s.Rows[0].Min.Y - s.Min.Y) / 1.3f, 3);
    }

    [Fact]
    public void The_title_and_the_rows_share_one_inner_horizontal_padding()
    {
        // Visual pass: the title's left edge, every row's left edge and (in the draw) the
        // toggle's right inset are all the SAME Pad, so the card has one inner margin.
        var layout = MessagesSettingsMenu.Layout(CardMin, CardMax, scale: 1f, rowCount: 2);
        var row = layout.Rows[0];
        Assert.Equal(layout.Min.X + MessagesSettingsMenu.Pad, row.Min.X, 3);
        Assert.Equal(layout.Max.X - MessagesSettingsMenu.Pad, row.Max.X, 3);
        // The title is drawn at panel.Min.X + Pad; the row starts at the same x.
        Assert.Equal(row.Min.X - layout.Min.X, MessagesSettingsMenu.Pad, 3);
        // The panel's inner padding is the title line's top AND the panel's bottom margin.
        Assert.Equal(MessagesSettingsMenu.Pad, layout.Rows[0].Min.Y - layout.Min.Y - MessagesSettingsMenu.TitleHeight - MessagesSettingsMenu.TitleGap, 3);
        Assert.Equal(MessagesSettingsMenu.Pad, layout.Max.Y - layout.Rows[1].Max.Y, 3);
    }

    [Fact]
    public void The_title_is_smaller_than_the_row_label_and_the_row_leaves_room_for_the_pair()
    {
        // Visual pass: the muted title is an eyebrow, SMALLER than the row label (never
        // competing with it); the row is sized like the global Settings rows so the label and
        // its description are not crammed together.
        Assert.True(MessagesSettingsMenu.TitleScale < 1f);
        Assert.Equal(0.8f, MessagesSettingsMenu.TitleScale, 3);
        Assert.True(MessagesSettingsMenu.RowHeight >= 50f);
        Assert.Equal(52f, MessagesSettingsMenu.RowHeight, 3);
        Assert.Equal(10f, MessagesSettingsMenu.Radius, 3);
        // The text band sits RowPadY inside the row on BOTH ends (the pair is centred in the
        // row, equal margins above the label and below the description).
        var layout = MessagesSettingsMenu.Layout(CardMin, CardMax, scale: 1f, rowCount: 1);
        var row = layout.Rows[0];
        var (labelTop, descBottom) = MessagesSettingsMenu.RowTextBand(row, scale: 1f);
        Assert.Equal(row.Min.Y + MessagesSettingsMenu.RowPadY, labelTop, 3);
        Assert.Equal(row.Max.Y - MessagesSettingsMenu.RowPadY, descBottom, 3);
        Assert.Equal(labelTop - row.Min.Y, row.Max.Y - descBottom, 3);
        // At the tablet's real draw scale (1.3) with its 20px text line the band fits two lines
        // with a real breathing gap (~6.8px): the old 44-row left ~1.6px (the "cramped" bug).
        var draw = MessagesSettingsMenu.Layout(CardMin, CardMax, scale: 1.3f, rowCount: 1);
        var (drawLabelTop, drawDescBottom) = MessagesSettingsMenu.RowTextBand(draw.Rows[0], scale: 1.3f);
        const float line = 20f;
        var gap = drawDescBottom - drawLabelTop - 2f * line;
        Assert.True(gap >= 5f, $"label/description gap was {gap}");
        // The description never overruns the label: its top is below the label's bottom.
        Assert.True(drawDescBottom - line > drawLabelTop + line);
    }

    [Fact]
    public void The_slide_starts_above_the_app_area_and_eases_out_to_rest()
    {
        var layout = MessagesSettingsMenu.Layout(CardMin, CardMax, scale: 1f, rowCount: 1);
        var h = layout.Max.Y - layout.Min.Y;
        // t=0: fully above the rest position — the panel is (height + gap) up, off the top edge.
        var at0 = MessagesSettingsMenu.SlideOffset(layout.Min.Y, h, 0f);
        Assert.Equal(-(h + 4f), at0, 3);
        // t=1: at rest, anchored at the top of the app area.
        Assert.Equal(0f, MessagesSettingsMenu.SlideOffset(layout.Min.Y, h, 1f), 3);
        // Monotonic and ease-out (the first half covers more than half of the travel), no
        // overshoot: never past the rest position.
        var q = MessagesSettingsMenu.SlideOffset(layout.Min.Y, h, 0.5f);
        Assert.True(q > at0 && q < 0f);
        Assert.True(-q < (h + 4f) * 0.5f);
        // Out-of-range t clamps to the rest/top ends.
        Assert.Equal(0f, MessagesSettingsMenu.SlideOffset(layout.Min.Y, h, 2f), 3);
        Assert.Equal(at0, MessagesSettingsMenu.SlideOffset(layout.Min.Y, h, -1f), 3);
        // Slide() shifts the whole rect, keeping its size.
        var half = MessagesSettingsMenu.Slide(layout.Panel, q);
        Assert.Equal(layout.Panel.Min.Y + q, half.Min.Y, 3);
        Assert.Equal(layout.Panel.Max.Y + q, half.Max.Y, 3);
        Assert.Equal(layout.Panel.Width, half.Width, 3);
    }

    [Fact]
    public void The_short_slide_is_the_house_snap_under_reduced_motion()
    {
        Assert.Equal(0.14f, MessagesSettingsMenu.SlideSeconds);
        // The ReducedMotionPolicy.Step the screen feeds snaps to the target in one frame.
        Assert.Equal(1f, ReducedMotionPolicy.Step(0f, 1f, 0.016f, MessagesSettingsMenu.SlideSeconds, reducedMotion: true));
        Assert.Equal(0f, ReducedMotionPolicy.Step(1f, 0f, 0.016f, MessagesSettingsMenu.SlideSeconds, reducedMotion: true));
        // With motion allowed one frame advances partway, not the whole way.
        var advanced = ReducedMotionPolicy.Step(0f, 1f, 0.016f, MessagesSettingsMenu.SlideSeconds, reducedMotion: false);
        Assert.True(advanced > 0f && advanced < 1f);
    }

    [Fact]
    public void Row_hits_are_inclusive_and_edges_belong_to_the_row()
    {
        var layout = MessagesSettingsMenu.Layout(CardMin, CardMax, scale: 1f, rowCount: 2);
        var r0 = layout.Rows[0];
        var r1 = layout.Rows[1];
        Assert.Equal(0, MessagesSettingsMenu.RowIndex((r0.Min + r0.Max) * 0.5f, layout));
        Assert.Equal(0, MessagesSettingsMenu.RowIndex(r0.Min, layout));
        Assert.Equal(0, MessagesSettingsMenu.RowIndex(r0.Max, layout));
        Assert.Equal(1, MessagesSettingsMenu.RowIndex(r1.Min, layout));
        Assert.Equal(1, MessagesSettingsMenu.RowIndex(r1.Max, layout));
        // The gap between rows and the panel padding are row-less.
        Assert.Equal(-1, MessagesSettingsMenu.RowIndex(new Vector2(r0.Min.X + 4f, r0.Max.Y + 1f), layout));
        Assert.Equal(-1, MessagesSettingsMenu.RowIndex(new Vector2(layout.Min.X + 1f, r0.Min.Y + 2f), layout));
        // Outside the panel entirely.
        Assert.Equal(-1, MessagesSettingsMenu.RowIndex(new Vector2(CardMax.X + 10f, CardMin.Y), layout));
    }

    [Fact]
    public void Inside_is_the_panel_rect_with_inclusive_edges()
    {
        var layout = MessagesSettingsMenu.Layout(CardMin, CardMax, scale: 1f, rowCount: 1);
        var p = layout.Panel;
        Assert.True(MessagesSettingsMenu.Inside(p.Min, p));
        Assert.True(MessagesSettingsMenu.Inside(p.Max, p));
        Assert.True(MessagesSettingsMenu.Inside((p.Min + p.Max) * 0.5f, p));
        Assert.False(MessagesSettingsMenu.Inside(new Vector2(p.Min.X - 1f, p.Min.Y + 1f), p));
        Assert.False(MessagesSettingsMenu.Inside(new Vector2(p.Min.X + 1f, p.Max.Y + 1f), p));
    }

    [Fact]
    public void An_outside_click_or_a_right_click_dismisses_and_a_header_pill_is_the_bars_own()
    {
        // Outside left click closes.
        Assert.True(MessagesSettingsMenu.Dismisses(insidePanel: false, onHeaderAction: false, leftClicked: true, rightClicked: false));
        // Inside a row never dismisses on its own.
        Assert.False(MessagesSettingsMenu.Dismisses(insidePanel: true, onHeaderAction: false, leftClicked: true, rightClicked: false));
        // The cog (or any header pill) is the bar's: its own click toggles, not dismisses.
        Assert.False(MessagesSettingsMenu.Dismisses(insidePanel: false, onHeaderAction: true, leftClicked: true, rightClicked: false));
        // Right click anywhere closes (the overlay family's rule).
        Assert.True(MessagesSettingsMenu.Dismisses(insidePanel: true, onHeaderAction: false, leftClicked: false, rightClicked: true));
        // No click at all: nothing happens.
        Assert.False(MessagesSettingsMenu.Dismisses(insidePanel: false, onHeaderAction: false, leftClicked: false, rightClicked: false));
    }

    [Fact]
    public void The_cog_click_toggles_the_dropdown_state()
    {
        Assert.True(MessagesSettingsMenu.Next(open: false, cogClicked: true));
        Assert.False(MessagesSettingsMenu.Next(open: true, cogClicked: true));
        // No cog click: the state is unchanged (outside clicks are handled by Dismisses).
        Assert.True(MessagesSettingsMenu.Next(open: true, cogClicked: false));
        Assert.False(MessagesSettingsMenu.Next(open: false, cogClicked: false));
    }

    // ---- the "Send a mod" dropdown (same presentation + a search box) ------------------------

    [Fact]
    public void The_send_mod_dropdown_reuses_the_settings_card_centring_and_width_cap()
    {
        var settings = MessagesSettingsMenu.Layout(CardMin, CardMax, scale: 1f, rowCount: 1);
        var layout = MessagesSettingsMenu.SendModLayout(CardMin, CardMax, scale: 1f, rowCount: 5);
        // Same card: centred, MaxWidth cap, TopOffset below the card, SideMargin either side.
        Assert.Equal(settings.Min.X, layout.Min.X, 3);
        Assert.Equal(settings.Max.X, layout.Max.X, 3);
        Assert.Equal(CardMin.Y + MessagesSettingsMenu.TopOffset, layout.Min.Y, 3);
        Assert.Equal(MessagesSettingsMenu.MaxWidth, layout.Max.X - layout.Min.X, 3);
        var leftGap = layout.Min.X - CardMin.X;
        var rightGap = CardMax.X - layout.Max.X;
        Assert.Equal(leftGap, rightGap, 3);
        Assert.True(leftGap >= MessagesSettingsMenu.SideMargin);
        // Phone-narrow card: clamped to the card minus SideMargin either side.
        var phone = MessagesSettingsMenu.SendModLayout(new Vector2(10f, 20f), new Vector2(290f, 400f), scale: 1f, rowCount: 5);
        Assert.Equal(MessagesSettingsMenu.SideMargin, phone.Min.X - 10f, 3);
        Assert.Equal(MessagesSettingsMenu.SideMargin, 290f - phone.Max.X, 3);
        // Scales with the draw scale.
        var scaled = MessagesSettingsMenu.SendModLayout(CardMin, CardMax, scale: 1.3f, rowCount: 5);
        Assert.Equal(MessagesSettingsMenu.MaxWidth * 1.3f, scaled.Max.X - scaled.Min.X, 3);
        Assert.Equal(MessagesSettingsMenu.RowHeight * 1.3f, scaled.Rows[0].Height, 3);
    }

    [Fact]
    public void The_send_mod_dropdown_stacks_title_search_rows_and_the_reserved_result_band()
    {
        var layout = MessagesSettingsMenu.SendModLayout(CardMin, CardMax, scale: 1f, rowCount: 5);
        var panel = layout.Panel;
        var pad = MessagesSettingsMenu.Pad;
        // Title eyebrow band at the top, then the search slot, then the rows.
        var search = MessagesSettingsMenu.SearchRect(panel, scale: 1f);
        Assert.Equal(panel.Min.X + pad, search.Min.X, 3);
        Assert.Equal(panel.Max.X - pad, search.Max.X, 3);
        Assert.Equal(MessagesSettingsMenu.SearchRowHeight, search.Height, 3);
        Assert.Equal(panel.Min.Y + pad + MessagesSettingsMenu.TitleHeight + MessagesSettingsMenu.TitleGap, search.Min.Y, 3);
        // First row directly under the search field.
        Assert.Equal(search.Max.Y + MessagesSettingsMenu.SearchRowGap, layout.Rows[0].Min.Y, 3);
        Assert.Equal(search.Min.X, layout.Rows[0].Min.X, 3);
        Assert.Equal(search.Max.X, layout.Rows[0].Max.X, 3);
        // Rows stack with RowGap, full height, never overlapping.
        for (var i = 1; i < layout.Rows.Count; i++)
            Assert.Equal(layout.Rows[i - 1].Max.Y + MessagesSettingsMenu.RowGap, layout.Rows[i].Min.Y, 3);
        // Reserved result band at the bottom: full inner width, ResultRowHeight tall, above the
        // bottom Pad, and it does not overlap the last row.
        var result = MessagesSettingsMenu.ResultRect(panel, scale: 1f);
        Assert.Equal(panel.Min.X + pad, result.Min.X, 3);
        Assert.Equal(panel.Max.X - pad, result.Max.X, 3);
        Assert.Equal(MessagesSettingsMenu.ResultRowHeight, result.Height, 3);
        Assert.Equal(panel.Max.Y - pad, result.Max.Y, 3);
        Assert.True(layout.Rows[^1].Max.Y <= result.Min.Y);
        // Zero rows: no rows, panel still has title + search + result band.
        var empty = MessagesSettingsMenu.SendModLayout(CardMin, CardMax, scale: 1f, rowCount: 0);
        Assert.Empty(empty.Rows);
        Assert.True(empty.Max.Y > empty.Min.Y + MessagesSettingsMenu.Pad * 2f + MessagesSettingsMenu.TitleHeight + MessagesSettingsMenu.SearchRowHeight + MessagesSettingsMenu.ResultRowHeight);
        // Panel height is fixed by the reserved band: a result line never changes geometry.
        Assert.Equal(layout.Max.Y - layout.Min.Y, MessagesSettingsMenu.SendModLayout(CardMin, CardMax, scale: 1f, rowCount: 5).Max.Y - MessagesSettingsMenu.SendModLayout(CardMin, CardMax, scale: 1f, rowCount: 5).Min.Y, 3);
    }

    [Fact]
    public void The_send_mod_dropdown_slides_with_the_settings_motion_and_dismisses_the_same_way()
    {
        var layout = MessagesSettingsMenu.SendModLayout(CardMin, CardMax, scale: 1f, rowCount: 5);
        var h = layout.Max.Y - layout.Min.Y;
        Assert.Equal(-(h + 4f), MessagesSettingsMenu.SlideOffset(layout.Min.Y, h, 0f), 3);
        Assert.Equal(0f, MessagesSettingsMenu.SlideOffset(layout.Min.Y, h, 1f), 3);
        // The same Dismisses rule covers the send-mod panel: outside left / right click closes,
        // a header pill is the bar's own, inside the rows never dismisses on its own.
        Assert.True(MessagesSettingsMenu.Dismisses(insidePanel: false, onHeaderAction: false, leftClicked: true, rightClicked: false));
        Assert.False(MessagesSettingsMenu.Dismisses(insidePanel: true, onHeaderAction: false, leftClicked: true, rightClicked: false));
        Assert.False(MessagesSettingsMenu.Dismisses(insidePanel: false, onHeaderAction: true, leftClicked: true, rightClicked: false));
        Assert.True(MessagesSettingsMenu.Dismisses(insidePanel: true, onHeaderAction: false, leftClicked: false, rightClicked: true));
        Assert.Equal("Send a mod", MessagesSettingsMenu.SendModTitle);
    }

    // ---- the "New message" dropdown (same presentation + a search box) -----------------------

    [Fact]
    public void The_new_message_dropdown_reuses_the_settings_card_centring_title_and_search_slot()
    {
        var settings = MessagesSettingsMenu.Layout(CardMin, CardMax, scale: 1f, rowCount: 1);
        var layout = MessagesSettingsMenu.NewChatLayout(CardMin, CardMax, scale: 1f, rowCount: 5);
        Assert.Equal(settings.Min.X, layout.Min.X, 3);
        Assert.Equal(settings.Max.X, layout.Max.X, 3);
        Assert.Equal(CardMin.Y + MessagesSettingsMenu.TopOffset, layout.Min.Y, 3);
        Assert.Equal(MessagesSettingsMenu.MaxWidth, layout.Max.X - layout.Min.X, 3);
        // Title eyebrow + search field share the send-mod panel's slot.
        var search = MessagesSettingsMenu.SearchRect(layout.Panel, scale: 1f);
        Assert.Equal(layout.Min.X + MessagesSettingsMenu.Pad, search.Min.X, 3);
        Assert.Equal(layout.Max.X - MessagesSettingsMenu.Pad, search.Max.X, 3);
        Assert.Equal(MessagesSettingsMenu.SearchRowHeight, search.Height, 3);
        Assert.Equal(search.Max.X, layout.Rows[0].Max.X, 3);
        Assert.Equal(search.Max.Y + MessagesSettingsMenu.SearchRowGap, layout.Rows[0].Min.Y, 3);
        Assert.Equal(MessagesSettingsMenu.RowHeight, layout.Rows[0].Height, 3);
        Assert.Equal("New message", MessagesSettingsMenu.NewChatTitle);
        // Phone-narrow card: clamped to the card minus SideMargin either side.
        var phone = MessagesSettingsMenu.NewChatLayout(new Vector2(10f, 20f), new Vector2(290f, 400f), scale: 1f, rowCount: 5);
        Assert.Equal(MessagesSettingsMenu.SideMargin, phone.Min.X - 10f, 3);
        Assert.Equal(MessagesSettingsMenu.SideMargin, 290f - phone.Max.X, 3);
    }

    [Fact]
    public void The_new_message_dropdown_appends_the_manual_row_last_and_stacks_rows_with_gaps()
    {
        var withManual = MessagesSettingsMenu.NewChatLayout(CardMin, CardMax, scale: 1f, rowCount: 3, manualRow: true);
        var without = MessagesSettingsMenu.NewChatLayout(CardMin, CardMax, scale: 1f, rowCount: 3, manualRow: false);
        Assert.Equal(4, withManual.Rows.Count);
        Assert.Equal(3, without.Rows.Count);
        // The manual row is the last row, one RowGap below the last friend row.
        Assert.Equal(withManual.Rows[2].Max.Y + MessagesSettingsMenu.RowGap, withManual.Rows[3].Min.Y, 3);
        Assert.True(withManual.Max.Y > without.Max.Y);
        // Rows never overlap and share the same inner width/padding.
        for (var i = 0; i < withManual.Rows.Count; i++)
        {
            Assert.Equal(withManual.Min.X + MessagesSettingsMenu.Pad, withManual.Rows[i].Min.X, 3);
            Assert.Equal(withManual.Max.X - MessagesSettingsMenu.Pad, withManual.Rows[i].Max.X, 3);
            if (i > 0) Assert.Equal(withManual.Rows[i - 1].Max.Y + MessagesSettingsMenu.RowGap, withManual.Rows[i].Min.Y, 3);
        }
        // The slide + dismissal match the settings dropdown exactly.
        var h = withManual.Max.Y - withManual.Min.Y;
        Assert.Equal(-(h + 4f), MessagesSettingsMenu.SlideOffset(withManual.Min.Y, h, 0f), 3);
        Assert.Equal(0f, MessagesSettingsMenu.SlideOffset(withManual.Min.Y, h, 1f), 3);
        Assert.True(MessagesSettingsMenu.Dismisses(insidePanel: false, onHeaderAction: false, leftClicked: true, rightClicked: false));
        Assert.False(MessagesSettingsMenu.Dismisses(insidePanel: false, onHeaderAction: true, leftClicked: true, rightClicked: false));
    }

    [Fact]
    public void The_cog_sits_after_the_plus_pill_in_the_header_strip()
    {
        // Order 25: right of the name pill (not a left/back id) and before pop out (30).
        Assert.False(AppHeader.IsLeftSide(MessagesSettingsMenu.ActionId));
        Assert.True(MessagesSettingsMenu.Order > 20);
        Assert.True(MessagesSettingsMenu.Order < 30);
    }
}
