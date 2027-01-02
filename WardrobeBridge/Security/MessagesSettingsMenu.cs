using System.Numerics;

namespace WardrobeBridge.Security;

/// <summary>
/// Pure model + geometry for the Messages app's SETTINGS cog pill and the dropdown that slides
/// down from the top of the app area when it is clicked.
///
/// The cog is one MORE HEADER ACTION contributed by the Messages header provider while the
/// Messages app is open (Security/AppHeader.cs -> the same app-agnostic action list the bar
/// paints beside the app name; the glyph is the atlas-safe ⚙ U+2699 the notifications panel's
/// settings cog uses — Security/NotifyCog.Glyph). Clicking it toggles the dropdown; the dropdown
/// is drawn by the Messages screen itself (Ui/MessagesScreen.cs) as a foreground child host
/// over the app content, the same overlay discipline as the friend picker / sync menu.
///
/// The dropdown hosts the app-specific settings that used to live in the global Settings screen
/// ("New-message popups"); the master "Whisper" kill switch stays in global Settings
/// (<c>Configuration.MessagingEnabled</c>, Security/MessagingGate.cs).
///
/// No ImGui, no Dalamud, no colours — WardrobeBridge.Tests drives this directly.
/// </summary>
public static class MessagesSettingsMenu
{
    /// <summary>The header action id of the Messages settings cog pill (the shell's widget id,
    /// routing key and test handle).</summary>
    public const string ActionId = "messages-settings";

    /// <summary>The glyph drawn in the cog pill: U+2699 GEAR — the atlas-safe symbol the
    /// notifications panel's settings cog uses (Security/NotifyCog.Glyph).</summary>
    public const string Glyph = NotifyCog.Glyph;

    /// <summary>The hover tooltip text.</summary>
    public const string Tooltip = "Messages settings";

    /// <summary>The dropdown's title line.</summary>
    public const string Title = "Messages settings";

    /// <summary>Action order in the Messages header strip: right of the name pill, right after
    /// "+" (order 20) so the cog stays near the front and is visible before the sync/transfer
    /// tail can push it into the overflow popup.</summary>
    public const int Order = 25;

    /// <summary>The panel's ONE inner horizontal padding, unscaled (multiplied by the draw
    /// scale): the title's left edge, every row's left edge and the toggle's right inset all
    /// sit this far in from the panel edge, so the card has a single visual margin.</summary>
    public const float Pad = 12f;

    /// <summary>Row height (unscaled, scaled by the draw scale). Sized to the global Settings
    /// rows (56) rather than the old 44 so the label + description pair has room to breathe.</summary>
    public const float RowHeight = 52f;

    /// <summary>Gap between stacked rows (unscaled).</summary>
    public const float RowGap = 6f;

    /// <summary>Vertical padding inside a row (unscaled): the label's top and the description's
    /// bottom. What is left over between them is the label↔description gap.</summary>
    public const float RowPadY = 8f;

    /// <summary>The title line's reserved height (unscaled). The title is drawn at
    /// <see cref="TitleScale"/> of the row label's size, so it reads as a small muted eyebrow
    /// above the row rather than competing with the row label.</summary>
    public const float TitleHeight = 16f;

    /// <summary>The title font size relative to the row label's (0.8 — smaller than the label,
    /// which is what makes the hierarchy read).</summary>
    public const float TitleScale = 0.8f;

    /// <summary>Gap from the title line to the first row (unscaled).</summary>
    public const float TitleGap = 10f;

    /// <summary>The panel's corner radius (unscaled) — the same radius the sibling dropdowns
    /// (friend picker, sync menu) use; the draw must take it from here, not a literal.</summary>
    public const float Radius = 10f;

    /// <summary>Hard cap on the panel width (unscaled, scaled by the draw scale). The panel is
    /// at most this wide even on a full tablet app card (the card is ~694*scale wide after its
    /// padding; 420*scale leaves a visible margin either side so the outline reads as its own
    /// floating card instead of hugging the app edges), and is still clamped to the card minus
    /// the side margin on narrow (phone) shapes.</summary>
    public const float MaxWidth = 420f;

    /// <summary>Horizontal gap between the panel and the app card's left edge (unscaled); the
    /// right side gets the same gap — the panel is centred in the card.</summary>
    public const float SideMargin = 8f;

    /// <summary>Vertical gap between the app card's top edge (under the status bar) and the
    /// panel's top edge (unscaled). The panel hangs a little BELOW the header row so the top
    /// outline and the drop shadow are fully visible instead of being tucked under it.</summary>
    public const float TopOffset = 8f;

    /// <summary>Slide length in seconds (short, ease-out, no bounce).</summary>
    public const float SlideSeconds = 0.14f;

    /// <summary>Whether the settings dropdown is open (the cog's toggle state). The pure
    /// state machine the screen feeds: the cog click toggles, an outside click closes.</summary>
    public static bool Next(bool open, bool cogClicked) => cogClicked ? !open : open;

    /// <summary>
    /// One row of the dropdown: the id the screen routes on, the label, and the muted
    /// subtitle (which carries the on/off state — the same wording the global Settings screen
    /// used before the row moved here). Value is the live config flag the toggle flips.
    /// </summary>
    public readonly record struct Row(string Id, string Label, string Subtitle, bool Value);

    /// <summary>The row id of the "New-message popups" switch
    /// (<c>Configuration.MessengerPopupsEnabled</c>).</summary>
    public const string PopupsRowId = "new-message-popups";

    /// <summary>The dropdown's rows for the given live config flag: one row per app-specific
    /// Messages setting. The master "Whisper" on/off switch is NOT here — it stays in the
    /// global Settings screen (Security/MessagingGate).</summary>
    public static IReadOnlyList<Row> Rows(bool popupsEnabled) => new[]
    {
        new Row(PopupsRowId,
            "New-message popups",
            popupsEnabled
                ? "On — a new message pops out or shows a row"
                : "Off — messages still land, unread count only",
            popupsEnabled),
    };

    /// <summary>
    /// The dropdown's rest layout: a rounded floating card below the TOP of the app area
    /// (<paramref name="cardMin"/>/<paramref name="cardMax"/> — the Messages app-window card
    /// rect, already below the status bar). The panel is centred in the card, at most
    /// <see cref="MaxWidth"/> wide (scaled) and always leaving <see cref="SideMargin"/> (scaled)
    /// on either side, and it starts <see cref="TopOffset"/> (scaled) below the card's top so
    /// the top outline and the drop shadow are never clipped by the header row. Not yet slid:
    /// the caller shifts it down by <see cref="SlideOffset"/>. The title line and every row
    /// share ONE inner horizontal padding (<see cref="Pad"/>): the title's left edge, the row
    /// rects' left edge and (in the draw) the toggle's right inset are the same margin, so the
    /// card reads with a single inner margin.
    /// </summary>
    public static MenuLayout Layout(Vector2 cardMin, Vector2 cardMax, float scale, int rowCount)
    {
        var pad = Pad * scale;
        var sideMargin = SideMargin * scale;
        var titleH = TitleHeight * scale;
        var titleGap = TitleGap * scale;
        var rowH = RowHeight * scale;
        var rowGap = RowGap * scale;
        var usableW = MathF.Max(0f, cardMax.X - cardMin.X - 2f * sideMargin);
        var panelW = MathF.Min(usableW, MaxWidth * scale);
        var panelH = pad + titleH + titleGap + rowCount * rowH + MathF.Max(0, rowCount - 1) * rowGap + pad;
        var panelX = cardMin.X + (cardMax.X - cardMin.X - panelW) * 0.5f;
        var min = new Vector2(panelX, cardMin.Y + TopOffset * scale);
        var max = new Vector2(min.X + panelW, min.Y + panelH);
        var rows = new Rect[rowCount];
        var rowW = panelW - pad * 2f;
        var top = min.Y + pad + titleH + titleGap;
        for (var i = 0; i < rowCount; i++)
        {
            var rowMin = new Vector2(min.X + pad, top + i * (rowH + rowGap));
            rows[i] = new Rect(rowMin, rowMin + new Vector2(rowW, rowH));
        }
        return new MenuLayout(min, max, rows, true);
    }

    /// <summary>
    /// Where a row's label and description sit vertically: the label's top is
    /// <see cref="RowPadY"/> inside the row and the description's bottom is the same
    /// <see cref="RowPadY"/> above the row's end, so the leftover (the label↔description
    /// breathing room) is spread evenly around the pair — the block is centred in the row.
    /// The toggle centres on the row's middle. Pure so the draw and a test agree on the gaps.
    /// </summary>
    public static (float LabelTop, float DescriptionBottom) RowTextBand(Rect row, float scale)
    {
        var padY = RowPadY * scale;
        return (row.Min.Y + padY, row.Max.Y - padY);
    }

    /// <summary>
    /// The vertical slide offset for a progress <paramref name="t"/> in 0..1: the panel starts
    /// fully above its rest position (−<paramref name="layeredHeight"/>, the panel height plus
    /// the bar gap) and eases out to 0 (rest, at the layout's top edge below the header) over the
    /// slide — ease-out quad, no bounce and no overshoot (the house curve). Reduced motion is
    /// handled by the caller through <see cref="ReducedMotionPolicy.Step"/>: t snaps to 0/1 and
    /// the offset snaps with it.
    /// </summary>
    public static float SlideOffset(float restTopY, float panelHeight, float t)
    {
        var clamped = Math.Clamp(t, 0f, 1f);
        var eased = 1f - (1f - clamped) * (1f - clamped);
        return -(panelHeight + 4f) * (1f - eased);
    }

    /// <summary>The panel rect shifted down the slide by <paramref name="offsetY"/>.</summary>
    public static Rect Slide(Rect rest, float offsetY) => new(rest.Min + new Vector2(0f, offsetY), rest.Max + new Vector2(0f, offsetY));

    // ---- the "Send a mod" dropdown (the SAME dropdown presentation + a search box) ----------

    /// <summary>The send-mod dropdown's title eyebrow.</summary>
    public const string SendModTitle = "Send a mod";

    /// <summary>Reserved height of the search field row, unscaled (the InputText frame plus a
    /// small breathing gap under the title).</summary>
    public const float SearchRowHeight = 24f;

    /// <summary>Gap under the search field before the mod rows begin (unscaled).</summary>
    public const float SearchRowGap = 6f;

    /// <summary>Reserved height of the SETTLED outcome line band at the bottom of the panel,
    /// unscaled: two text lines plus a breathing gap — reserved on every frame so the panel
    /// height never changes with a result.</summary>
    public const float ResultRowHeight = 32f;

    /// <summary>
    /// The "Send a mod" dropdown's rest layout: the SAME floating card as the settings dropdown
    /// (centred in the card, capped at <see cref="MaxWidth"/>, <see cref="SideMargin"/> either
    /// side, <see cref="TopOffset"/> below the card top, one inner <see cref="Pad"/>) with the
    /// card's vertical rhythm: title eyebrow → search field row → <paramref name="rowCount"/>
    /// full-height rows (<see cref="RowHeight"/> with <see cref="RowGap"/>) → the reserved
    /// outcome band (<see cref="ResultRowHeight"/>). Every rect is the rest (unslid) geometry;
    /// the caller slides the whole card through <see cref="Slide"/> and shifts the rects by the
    /// same offset.
    /// </summary>
    public static MenuLayout SendModLayout(Vector2 cardMin, Vector2 cardMax, float scale, int rowCount)
    {
        var pad = Pad * scale;
        var sideMargin = SideMargin * scale;
        var titleH = TitleHeight * scale;
        var titleGap = TitleGap * scale;
        var searchH = SearchRowHeight * scale;
        var searchGap = SearchRowGap * scale;
        var rowH = RowHeight * scale;
        var rowGap = RowGap * scale;
        var resultH = ResultRowHeight * scale;
        var usableW = MathF.Max(0f, cardMax.X - cardMin.X - 2f * sideMargin);
        var panelW = MathF.Min(usableW, MaxWidth * scale);
        var rowsH = rowCount > 0 ? rowCount * rowH + MathF.Max(0, rowCount - 1) * rowGap : 0f;
        var panelH = pad + titleH + titleGap + searchH + searchGap + rowsH + resultH + pad;
        var panelX = cardMin.X + (cardMax.X - cardMin.X - panelW) * 0.5f;
        var min = new Vector2(panelX, cardMin.Y + TopOffset * scale);
        var max = new Vector2(min.X + panelW, min.Y + panelH);
        var rows = new Rect[rowCount];
        var rowW = panelW - pad * 2f;
        var top = min.Y + pad + titleH + titleGap + searchH + searchGap;
        for (var i = 0; i < rowCount; i++)
        {
            var rowMin = new Vector2(min.X + pad, top + i * (rowH + rowGap));
            rows[i] = new Rect(rowMin, rowMin + new Vector2(rowW, rowH));
        }
        return new MenuLayout(min, max, rows, true);
    }

    /// <summary>The search field rect inside a send-mod panel: the full inner width, in the row
    /// directly under the title eyebrow (the same slot <see cref="SendModLayout"/> reserved).</summary>
    public static Rect SearchRect(Rect panel, float scale)
    {
        var pad = Pad * scale;
        var top = panel.Min.Y + pad + TitleHeight * scale + TitleGap * scale;
        return new Rect(new Vector2(panel.Min.X + pad, top),
            new Vector2(panel.Max.X - pad, top + SearchRowHeight * scale));
    }

    /// <summary>The reserved outcome band at the bottom of a send-mod panel: the full inner
    /// width, <see cref="ResultRowHeight"/> tall, above the bottom <see cref="Pad"/>. The result
    /// text is drawn bottom-aligned inside it so the band is a fixed slot every frame.</summary>
    public static Rect ResultRect(Rect panel, float scale)
    {
        var pad = Pad * scale;
        var bottom = panel.Max.Y - pad;
        return new Rect(new Vector2(panel.Min.X + pad, bottom - ResultRowHeight * scale),
            new Vector2(panel.Max.X - pad, bottom));
    }

    // ---- the "New message" dropdown (the SAME dropdown presentation + a search box) ---------

    /// <summary>The new-message dropdown's title eyebrow.</summary>
    public const string NewChatTitle = "New message";

    /// <summary>
    /// The "New message" dropdown's rest layout: the SAME floating card as the settings and
    /// send-mod dropdowns (centred in the card, capped at <see cref="MaxWidth"/>,
    /// <see cref="SideMargin"/> either side, <see cref="TopOffset"/> below the card top, one
    /// inner <see cref="Pad"/>): title eyebrow → search field row (the filter / manual
    /// Name@World box) → the friend rows → the manual "Start Name@World" row at the bottom
    /// (present only while the filter looks like a Name@World entry — [manualRow]). The rows
    /// rect list is the friend rows followed by the manual row when present; every rect is the
    /// rest (unslid) geometry — the caller slides the whole card through [Slide].
    /// </summary>
    public static MenuLayout NewChatLayout(Vector2 cardMin, Vector2 cardMax, float scale, int rowCount, bool manualRow = false)
    {
        var pad = Pad * scale;
        var sideMargin = SideMargin * scale;
        var titleH = TitleHeight * scale;
        var titleGap = TitleGap * scale;
        var searchH = SearchRowHeight * scale;
        var searchGap = SearchRowGap * scale;
        var rowH = RowHeight * scale;
        var rowGap = RowGap * scale;
        var usableW = MathF.Max(0f, cardMax.X - cardMin.X - 2f * sideMargin);
        var panelW = MathF.Min(usableW, MaxWidth * scale);
        var totalRows = rowCount + (manualRow ? 1 : 0);
        var rowsH = totalRows > 0 ? totalRows * rowH + MathF.Max(0, totalRows - 1) * rowGap : 0f;
        var panelH = pad + titleH + titleGap + searchH + searchGap + rowsH + pad;
        var panelX = cardMin.X + (cardMax.X - cardMin.X - panelW) * 0.5f;
        var min = new Vector2(panelX, cardMin.Y + TopOffset * scale);
        var max = new Vector2(min.X + panelW, min.Y + panelH);
        var rows = new Rect[totalRows];
        var rowW = panelW - pad * 2f;
        var top = min.Y + pad + titleH + titleGap + searchH + searchGap;
        for (var i = 0; i < totalRows; i++)
        {
            var rowMin = new Vector2(min.X + pad, top + i * (rowH + rowGap));
            rows[i] = new Rect(rowMin, rowMin + new Vector2(rowW, rowH));
        }
        return new MenuLayout(min, max, rows, true);
    }

    /// <summary>Index of the row containing <paramref name="mouse"/> (inclusive edges, the
    /// same rule as <see cref="NotifyPanelHit.InRect"/>), or −1 when none. The rects must be
    /// the SLID ones the frame drew.</summary>
    public static int RowIndex(Vector2 mouse, MenuLayout layout)
    {
        if (!layout.HasRows) return -1;
        for (var i = 0; i < layout.Rows.Count; i++)
            if (NotifyPanelHit.InRect(mouse, layout.Rows[i].Min, layout.Rows[i].Max))
                return i;
        return -1;
    }

    /// <summary>True when <paramref name="mouse"/> is inside the panel rect (inclusive).</summary>
    public static bool Inside(Vector2 mouse, Rect panel)
        => NotifyPanelHit.InRect(mouse, panel.Min, panel.Max);

    /// <summary>
    /// Whether a click dismisses the open dropdown: an outside left click, or a right click
    /// anywhere (the same rule the friend picker and sync menu use). A click on a status-bar
    /// header pill (the cog itself, or any sibling pill) is the BAR's, not an outside click —
    /// the cog's own action toggles the dropdown, and the other pills keep their own clicks.
    /// </summary>
    public static bool Dismisses(bool insidePanel, bool onHeaderAction, bool leftClicked, bool rightClicked)
        => rightClicked || (leftClicked && !insidePanel && !onHeaderAction);
}

/// <summary>The dropdown's laid-out geometry: rest panel rect, row rects in row order, and
/// whether anything was laid out at all. Rect is the shared pure rect
/// (Security/HeaderOverflow.cs) so the row hit test and the draw agree.</summary>
public readonly record struct MenuLayout(Vector2 Min, Vector2 Max, IReadOnlyList<Rect> Rows, bool HasRows)
{
    public Rect Panel => new(Min, Max);
}
