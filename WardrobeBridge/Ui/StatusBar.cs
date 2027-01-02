using Dalamud.Bindings.ImGui;
using System.Numerics;
using WardrobeBridge.Security;

namespace WardrobeBridge.Ui;

/// <summary>One chip in the tablet's status/notification bar.</summary>
internal sealed class StatusItem
{
    public required string Id { get; init; }
    /// <summary>Short text glyph (one or two chars) drawn in the chip.</summary>
    public string Glyph { get; init; } = "";
    /// <summary>Optional label shown next to the glyph (e.g. the time).</summary>
    public string? Label { get; init; }
    /// <summary>Chip colour; defaults to the theme accent.</summary>
    public Vector4? Color { get; init; }
    /// <summary>Small count badge drawn on the chip when &gt; 0.</summary>
    public int Badge { get; init; }
    /// <summary>Tooltip shown when the chip is hovered.</summary>
    public string? Tooltip { get; init; }
    /// <summary>Invoked when the chip is clicked.</summary>
    public Action? OnClick { get; init; }
}

/// <summary>
/// A module that contributes chips to the status bar. Keep it cheap: GetItems runs every frame
/// the tablet is open.
/// </summary>
internal interface IStatusProvider
{
    IEnumerable<StatusItem> GetItems();
}

/// <summary>
/// Pixel-style status bar: a rounded clock pill on the left and a cluster of notification chips
/// on the right. Modular — providers are registered and can be added at any time.
/// </summary>
internal sealed class StatusBar
{
    private readonly List<IStatusProvider> _providers = new();

    /// <summary>Raised when the centred "-" pill is pressed: the tablet window minimises.</summary>
    public event Action? MinimizeRequested;

    /// <summary>Raised when the ✕ close pill (immediately left of the centre pill) is pressed:
    /// the tablet window closes COMPLETELY (<c>Configuration.TabletOpen</c> false, shrinking to
    /// nothing) — distinct from minimise, which collapses to the mini device. The plugin and
    /// the HTTP bridge keep running; the tablet comes back via the existing reopen paths
    /// (/wr, /wardrobe, the Dalamud main/config UI entry).</summary>
    public event Action? CloseWindowRequested;

    /// <summary>Raised when the centre pill's "×" chip is pressed (only rendered while an app is
    /// open): closes the app and returns the tablet to the home screen.</summary>
    public event Action? CloseAppRequested;

    public StatusBar()
    {
        // Built-in modules. The clock is drawn directly on the left, so it is not a provider.
        _providers.Add(NotificationsProvider.Instance);
    }

    public void AddProvider(IStatusProvider provider) => _providers.Add(provider);

    public static float Height(float scale) => 30f * scale;

    /// <summary>24-hour clock when true (default), 12-hour with AM/PM when false. Mirrors the
    /// Settings toggle (<c>Configuration.TabletClock24Hour</c>) which TabletPanel publishes
    /// every frame; the bar's own clock and every app's clock time read through the shared
    /// <see cref="Security.ClockFormat"/> helper so the rule has a single source.</summary>
    public static bool Use24Hour
    {
        get => Security.ClockFormat.Use24Hour;
        set => Security.ClockFormat.Use24Hour = value;
    }

    /// <summary>Name of the app currently open in the tablet, drawn in the centre pill
    /// (lowercased). Empty/null falls back to "-" (the home screen).</summary>
    public static string? AppLabel { get; set; }

    /// <summary>App id of the screen currently open in the tablet (""/null on the home
    /// screen). The bar asks <see cref="AppHeaderRegistry"/> for this app's header actions and
    /// draws them inline beside the app name.</summary>
    public static string? AppId { get; set; }

    /// <summary>True while the app window is animating (opening/closing): the header actions
    /// are hidden then — they do not slide with the pill (reduced motion snaps, so they stay).</summary>
    public static bool AppAnimating { get; set; }

    /// <summary>The open app's state, handed to its <see cref="AppHeader.IAppHeaderProvider"/>
    /// (the shell passes its own snapshot through).</summary>
    public static object? AppHeaderState { get; set; }

    /// <summary>True when the user prefers reduced motion (the shell's single preference hook,
    /// TabletPanel.ReducedMotion). With reduced motion the bar snaps rather than sliding, so
    /// the header actions are NOT hidden while the app window animates — there is no slide to
    /// hide behind (<see cref="AppHeader.ActionsHidden"/>).</summary>
    public static bool ReducedMotion { get; set; }

    /// <summary>True when the shell is in a compact shape (the phone device shape): the app's
    /// header actions should render icon-only (a glyph, no word label) because the strip is
    /// narrow. Fed from TabletPanel (NarrowLayout) into the provider state.</summary>
    public static bool IconsOnly { get; set; }

    /// <summary>The slots laid out by the last Draw (AppHeader.Slot, in the resolved action
    /// order) — published for the shell's strip click handler, which runs BEFORE the bar in
    /// the frame and must know a click is a header action's, not the strip's (a header click
    /// must never also CloseApp). Empty when no actions were drawn.</summary>
    public static IReadOnlyList<AppHeader.Slot> LastHeaderSlots { get; private set; } = Array.Empty<AppHeader.Slot>();

    /// <summary>
    /// Lays out the app-header action strip for the bar: the side-aware layout with the strip's
    /// LEFT anchor point, so left-anchored actions (Send mod + the sync/transfer pills) START
    /// exactly at <paramref name="leftLimitX"/> (just right of the clock pill, the same gap the
    /// bar uses elsewhere) and grow rightward, clamped so they never reach the app-name pill
    /// (or the home-screen close capsule, when one exists). Negative-infinity (or no anchored
    /// actions) reproduces the classic flow. Pure pass-through to <see cref="AppHeader.Layout"/>
    /// so the bar and the tests share it.
    /// </summary>
    public static IReadOnlyList<AppHeader.Slot> LayoutHeaderActions(
        IReadOnlyList<AppHeader.AppHeaderAction> actions, IReadOnlyList<float> textWidths,
        float barTop, float barHeight, float centreMinX, float centreMaxX,
        float pillH, float pillPad, float gap, float leftLimitX,
        float capsuleLeftMinX = float.PositiveInfinity)
        => AppHeader.Layout(actions, textWidths, barTop, barHeight, centreMinX, centreMaxX,
            pillH, pillPad, gap, leftId: null, leftLimitX: leftLimitX, rightLimitX: float.PositiveInfinity,
            capsuleLeftMinX: capsuleLeftMinX);

    /// <summary>True when <paramref name="point"/> lies on one of the header-action pills drawn
    /// last frame (the bar's own widgets). App overlays that dismiss on an outside click (the
    /// Messages friend picker) consult this so a click on a header pill — e.g. the "+" that
    /// opens the picker — is treated as the bar's, not as a click outside the overlay.</summary>
    public static bool IsOnHeaderAction(Vector2 point)
    {
        var slots = LastHeaderSlots;
        for (var i = 0; i < slots.Count; i++)
        {
            var s = slots[i];
            if (point.X >= s.Min.X && point.X <= s.Max.X && point.Y >= s.Min.Y && point.Y <= s.Max.Y)
                return true;
        }
        return false;
    }

    /// <summary>The hovered header pill's tooltip for THIS frame (set while the pills draw,
    /// painted at the END of Draw). ImGui's SetTooltip opens a separate window that is begun
    /// MID-frame — later-started windows (the mini phone, the chat popouts, What's New) render
    /// ABOVE it, so the phone's corner clipped through the pills' tooltips. Deferring the text
    /// onto the foreground draw list (the same layer the notifications panel and the overflow
    /// popup draw on) keeps it above everything drawn this frame.</summary>
    private string? _hoverTooltip;

    public void Draw(Vector2 pos, float width, float scale, Vector2 boundsMin = default, Vector2 boundsMax = default)
    {
        // The panel's click-swallow flag (NotificationsProvider.ClicksSwallowedThisFrame) is set
        // by this method's routing BELOW, but the shell and the app's click handlers all run
        // BEFORE the bar in the frame (the bar is drawn last, over the app content). They
        // therefore read the value the PREVIOUS frame latched (see ClickSwallowHeld) — one frame
        // behind the click, exactly the frame the shell's own IsMouseClicked-driven CloseApp
        // already runs on. The routing keeps the flag TRUE through the release frame (the frame
        // the click finishes on), so that read sees "swallowed" for the whole click.
        if (!ImGui.IsMouseDown(ImGuiMouseButton.Left) && !ImGui.IsMouseReleased(ImGuiMouseButton.Left))
            NotificationsProvider.Instance.ClicksSwallowedThisFrame = false;

        var hasBounds = boundsMax.X > boundsMin.X && boundsMax.Y > boundsMin.Y;
        var dl = ImGui.GetWindowDrawList();
        var h = Height(scale);

        // Left: time pill. Phone shape drops the AM/PM suffix (user directive): the freed
        // width goes to the header menu pills; 12-hour on the tablet keeps it.
        var now = DateTime.Now;
        var time = Security.ClockFormat.FormatTime(now, Use24Hour, dropMeridiem: IconsOnly);
        // Pills/chips scale: 25px tall (was 20) per user request — the bar's Height is 30*scale,
        // so the pills keep a 2.5px band of bar padding top and bottom.
        var pillH = 25f * scale;
        var pillPad = 10f * scale;
        var tw = ImGui.CalcTextSize(time).X;
        var pillW = tw + pillPad * 2f;
        var pillMin = new Vector2(pos.X + 6f * scale, pos.Y + (h - pillH) * 0.5f);
        var pillMax = pillMin + new Vector2(pillW, pillH);
        dl.AddRectFilled(pillMin, pillMax, ImGui.ColorConvertFloat4ToU32(TabletChrome.Surface), pillH * 0.5f);
        dl.AddText(new Vector2(pillMin.X + pillPad, pillMin.Y + (pillH - ImGui.GetTextLineHeight()) * 0.5f),
            ImGui.ColorConvertFloat4ToU32(TabletChrome.Text), time);

        // SEGMENTED CONTROL (user spec): on the home screen the close (✖) and minimise (➖)
        // controls are ONE capsule — a single rounded container with two abutting segments and
        // a shared hairline divider (Security/StatusBarCapsule.cs holds the geometry; tests pin
        // it). The RIGHT segment keeps the centre pill's exact rect, so the app-header flow and
        // the ➖'s ink centring do not move; the LEFT segment (✖, HOME-SCREEN ONLY — while an
        // app is open only the right segment is drawn) is a square flush against it.
        //  * left segment click  -> CloseWindowRequested (tablet window closes completely)
        //  * right segment click -> minimize (home) / CloseAppRequested (app open)
        // Minimising collapses to the mini device (TabletOpen stays true, TabletMinimized flips
        // true); closing closes the tablet window COMPLETELY (TabletOpen false, shrinking to
        // nothing) — the plugin and the HTTP bridge keep running.
        var hasApp = !string.IsNullOrWhiteSpace(AppLabel);
        // Home-screen fallback label is the HEAVY MINUS ➖ (U+2796) — the same Noto Emoji face
        // the close segment's ✖ (U+2716) comes from, so the pair reads matched. It is a SYMBOL,
        // not text: drawn ink-centred via PillInk (an app name is real text and keeps the
        // ordinary text centring).
        var miniLabel = hasApp ? AppLabel!.ToLowerInvariant() : "➖";
        var miniTw = ImGui.CalcTextSize(miniLabel).X;
        var miniH = 25f * scale;
        var miniW = miniTw + 14f * scale;
        var miniMin = new Vector2(pos.X + (width - miniW) * 0.5f, pos.Y + (h - miniH) * 0.5f);
        var miniMax = miniMin + new Vector2(miniW, miniH);
        var capsule = new StatusBarCapsule.Layout(miniMin, miniMax);
        var hasClose = StatusBarCapsule.HasLeft(hasApp);
        // With no left segment the container IS the right segment: the capsule's left edge moves
        // to miniMin so the app-title pill keeps the OLD pill's silhouette exactly (no phantom
        // bulge where the ✖ square would be), and the centre label stays centred in the bar.
        var capsuleMin = hasClose ? capsule.CapsuleMin : miniMin;
        var capsuleMax = capsule.CapsuleMax;

        // One shared container: one Surface wash, one themed outline, rounded all around.
        // Hover fills only the HOVERED segment's rect (per-corner rounding keeps the capsule's
        // outer ends round where the fill would otherwise square them off).
        var leftRect = (capsule.LeftMin, capsule.LeftMax);
        var rightRect = (capsule.RightMin, capsule.RightMax);

        // Hit testing: two InvisibleButtons that ABUT at the divider (the pure HitSegment's
        // half-open rule — a point on the shared edge belongs to the right segment — matches
        // ImGui's item assignment because the rects are disjoint). The close button is only
        // SUBMITTED while the left segment exists; when an app is open the region left of the
        // pill is left alone entirely (no invisible button stealing the app's clicks).
        if (hasClose)
        {
            ImGui.SetCursorScreenPos(capsule.LeftMin);
            ImGui.InvisibleButton("##status-close", new Vector2(capsule.Height, capsule.Height));
        }
        var closeHovered = hasClose && ImGui.IsItemHovered();
        var closePressed = hasClose && ImGui.IsItemClicked(ImGuiMouseButton.Left);

        var rightMin = capsule.RightMin;
        var rightSize = new Vector2(capsule.RightMax.X - rightMin.X, capsule.RightMax.Y - rightMin.Y);
        ImGui.SetCursorScreenPos(rightMin);
        ImGui.InvisibleButton("##status-minimize", rightSize);
        var miniHovered = ImGui.IsItemHovered();
        var miniPressed = ImGui.IsItemClicked(ImGuiMouseButton.Left);

        // Base: the full capsule in the resting Surface wash...
        dl.AddRectFilled(capsuleMin, capsuleMax, TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Surface, 0.72f)), capsule.Radius);
        // ...the hovered segment's RowHover on top (left-rounded for the left segment so the
        // capsule's outer end stays round; the right segment is plain — its fill's right end is
        // re-covered by the capsule outline below)...
        if (closeHovered)
            dl.AddRectFilled(leftRect.Item1, leftRect.Item2, TabletChrome.GuiColor(TabletChrome.RowHover), capsule.Radius, ImDrawFlags.RoundCornersTopLeft | ImDrawFlags.RoundCornersBottomLeft);
        else if (miniHovered)
            dl.AddRectFilled(rightRect.Item1, rightRect.Item2, ImGui.ColorConvertFloat4ToU32(TabletChrome.RowHover), capsule.Radius, ImDrawFlags.RoundCornersTopRight | ImDrawFlags.RoundCornersBottomRight);
        // ...one capsule outline over everything...
        dl.AddRect(capsuleMin, capsuleMax, TabletChrome.GuiColor(TabletChrome.OutlineFor().Stroke), capsule.Radius, ImDrawFlags.RoundCornersAll, 1f * scale);
        // ...and the shared divider (only while both segments exist), inset by the radius so it
        // does not poke through the rounded ends.
        if (hasClose)
            dl.AddRectFilled(capsule.DividerMin, capsule.DividerMax, ImGui.ColorConvertFloat4ToU32(TabletChrome.OutlineFor().Hairline), 0f);

        // Left segment glyph: the heavy ✖ (U+2716, Noto Emoji — Security/TabletClosePill.Glyph),
        // ink-centred on the LEFT SEGMENT (not the capsule). Full Text ink, matching the ➖.
        if (hasClose)
        {
            var closeGlyphW = ImGui.CalcTextSize(TabletClosePill.Glyph).X;
            // Optical centring: centre the glyph's INK box on the segment (the text-line-box
            // centring left the symbol small/high). Falls back to the old line-box origin when
            // the glyph has no usable ink rect in the active font.
            var closeFallback = new Vector2(capsule.LeftMin.X + (capsule.Height - closeGlyphW) * 0.5f, capsule.LeftMin.Y + (capsule.Height - ImGui.GetTextLineHeight()) * 0.5f);
            var closeOrigin = TryGlyphInk(TabletClosePill.Glyph, out var closeInk)
                ? StatusBarCapsule.GlyphOrigin(capsule, StatusBarCapsule.Segment.Left, closeInk, closeFallback)
                : closeFallback;
            dl.AddText(closeOrigin, TabletChrome.GuiColor(TabletChrome.Text), TabletClosePill.Glyph);
            if (closeHovered)
                _hoverTooltip = TabletClosePill.Tooltip;
            if (closePressed)
                CloseWindowRequested?.Invoke();
        }

        // Right segment label: ➖ on home (symbol, ink-centred on the segment) or the app name
        // (real text, ordinary centring). Click = minimize on home, close-app when an app is open.
        var miniFallback = new Vector2(rightMin.X + (miniW - miniTw) * 0.5f, rightMin.Y + (miniH - ImGui.GetTextLineHeight()) * 0.5f);
        var miniOrigin = !hasApp && TryGlyphInk(miniLabel, out var miniInk)
            ? StatusBarCapsule.GlyphOrigin(capsule, StatusBarCapsule.Segment.Right, miniInk, miniFallback)
            : miniFallback;
        dl.AddText(miniOrigin,
            ImGui.ColorConvertFloat4ToU32(TabletChrome.Text), miniLabel);
        if (miniPressed)
        {
            if (hasApp)
                CloseAppRequested?.Invoke();
            else
                MinimizeRequested?.Invoke();
        }

        // Publish the capsule's rect for the shell's outside-close safe zone (the control sits
        // in the status bar, i.e. inside the "click outside the app window" strip): a click on
        // either segment closes/minimises and must never ALSO fire the shell's CloseApp. While
        // an app is open the left segment does not exist, so the safe zone shrinks to the right
        // segment's rect (one-frame-behind like the notifications chip's rect).
        if (hasClose)
            NotificationsProvider.Instance.SetClosePillRect(capsuleMin, capsuleMax, true);
        else
            NotificationsProvider.Instance.SetClosePillRect(rightMin, capsuleMax, true);

        // App-header actions (Security/AppHeader.cs): the open app's actions, laid out IN LINE
        // beside the centre pill — the app's name and its actions read as one strip. Each app
        // registers an IAppHeaderProvider in AppHeaderRegistry; an app with none (or on the
        // home screen) shows the name alone, exactly as before. The slots are published for
        // the shell's strip-close handler (LastHeaderSlots) because that runs before the bar.
        var actions = string.IsNullOrWhiteSpace(AppId)
            ? AppHeader.NoActions
            : AppHeaderRegistry.ActionsFor(AppId, new AppHeader.IAppHeaderState
            {
                AppId = AppId!,
                Animating = AppAnimating,
                State = AppHeaderState,
                IconsOnly = IconsOnly,
            });
        // Slots are only built while the strip is on screen: hidden while the app window
        // animates (the pill does not slide with the app), and only the prefix that fits the
        // bar is drawn/hit-tested (never an invisible tail stealing the app's clicks).
        // The header strip's right inset: the same 6*scale edge the float masks already use.
        var headerRightX = pos.X + width - 6f * scale;
        IReadOnlyList<AppHeader.Slot> headerSlots = Array.Empty<AppHeader.Slot>();
        var headerVisible = 0;
        // Overflow (Security/HeaderOverflow.cs): when the app's action list is longer than the
        // strip fits, the bar paints a "•••" pill as the last fitting slot and moves the tail
        // into a foreground-draw-list popup under the bar's right edge. The overflow pill is
        // laid out AFTER the visible action pills in the same pill family (same height/metrics),
        // and only existswhen the plain prefix is strictly shorter than the list.
        var haveOverflow = false;
        var overflowPillMin = default(Vector2);
        var overflowPillMax = default(Vector2);
        IReadOnlyList<AppHeader.Slot> hiddenSlots = Array.Empty<AppHeader.Slot>();
        var popupOpen = _overflowOpen;
        var popupLayout = default(OverflowLayout);
        if (actions.Count > 0 && !AppHeader.ActionsHidden(AppAnimating, ReducedMotion))
        {
            var textWidths = new float[actions.Count];
            for (var i = 0; i < actions.Count; i++)
                textWidths[i] = ImGui.CalcTextSize(actions[i].Text).X;
            // Side-aware: the back action rides LEFT of the app-name pill (miniMin.X is its
            // left edge), the rest flow RIGHT from miniMax.X — the strip reads
            // [<] [app name] [+] [Pop out].
            headerSlots = LayoutHeaderActions(actions, textWidths, pos.Y, h, miniMin.X, miniMax.X,
                pillH, 14f * scale, 6f * scale, pillMax.X + 6f * scale,
                hasClose ? leftRect.Item1.X : float.PositiveInfinity);
            // The overflow pill is measured in the same face the action pills use (the
            // renderer draws it with the same pill metrics: max(pillH, text + pad*2)).
            var overflowTextW = ImGui.CalcTextSize(HeaderOverflow.Glyph).X;
            var overflowPillW = MathF.Max(pillH, overflowTextW + 14f * scale * 2f);
            // The visible prefix: everything fits -> no overflow pill; a tail would not fit ->
            // the prefix the overflow leaves room for (FittingWithOverflow); if even the pill
            // would not fit, the plain prefix is kept (FittingWithOverflow returns it).
            headerVisible = HeaderOverflow.FittingWithOverflow(headerSlots, headerRightX,
                overflowPillW, 6f * scale);
            if (headerVisible < headerSlots.Count)
            {
                // The overflow pill sits in the right flow, right after the last visible pill.
                var lastRight = headerVisible - 1;
                while (lastRight >= 0 && headerSlots[lastRight].Side != AppHeader.SlotSide.Right)
                    lastRight--;
                if (lastRight >= 0)
                {
                    var y0 = pos.Y + (h - pillH) * 0.5f;
                    overflowPillMin = new Vector2(headerSlots[lastRight].Max.X + 6f * scale, y0);
                    overflowPillMax = overflowPillMin + new Vector2(overflowPillW, pillH);
                    haveOverflow = true;
                    // The hidden tail: everything after the visible prefix (in resolved order).
                    var tail = new AppHeader.Slot[headerSlots.Count - headerVisible];
                    for (var i = 0; i < tail.Length; i++)
                        tail[i] = headerSlots[headerVisible + i];
                    hiddenSlots = tail;
                }
            }
        }
        // Publish the FITTED prefix (the pills actually drawn/hittable this frame) for the
        // shell's strip-close handler, which runs before the bar in the frame and must know a
        // click is a header action's, not the strip's (a header click must never also CloseApp).
        // The overflow pill is one of the bar's own widgets too: published as a synthetic slot
        // (id "overflow") so the strip guard treats it as a header click, not a close-the-app.
        if (headerVisible > 0 || haveOverflow)
        {
            var visibleSlots = new AppHeader.Slot[headerVisible + (haveOverflow ? 1 : 0)];
            for (var i = 0; i < headerVisible; i++)
                visibleSlots[i] = headerSlots[i];
            if (haveOverflow)
                visibleSlots[headerVisible] = new AppHeader.Slot(
                    new AppHeader.AppHeaderAction { Id = OverflowSlotId, Glyph = HeaderOverflow.Glyph, Tooltip = HeaderOverflow.Tooltip },
                    overflowPillMin, overflowPillMax, AppHeader.SlotSide.Right);
            LastHeaderSlots = visibleSlots;
        }
        else
            LastHeaderSlots = Array.Empty<AppHeader.Slot>();
        // The overflow popup's laid-out geometry (rows for the hidden tail): computed BEFORE
        // the click routing so the routing and the draw agree on the rects. The popup is drawn
        // on the foreground list further below (with the notifications panel).
        if (haveOverflow && popupOpen)
        {
            var rowW = 180f * scale;
            var rowH = 25f * scale;
            var barBottom = pos.Y + h;
            popupLayout = HeaderOverflow.LayoutPopup(hiddenSlots.Count, boundsMin, boundsMax,
                barBottom, scale, rowW, rowH);
        }
        // Draw the visible action pills (after the centre pill: the strip reads left to right).
        // Each is an own InvisibleButton whose click is fired by the routing block below.
        var headerHitId = (string?)null;
        var overflowHit = false;
        for (var i = 0; i < headerVisible; i++)
        {
            var slot = headerSlots[i];
            var action = slot.Action;
            var w = slot.Width;
            ImGui.SetCursorScreenPos(slot.Min);
            if (ImGui.InvisibleButton("##status-header-" + action.Id, new Vector2(w, slot.Height)))
                headerHitId = action.Id;
            var hovered = ImGui.IsItemHovered();
            if (!string.IsNullOrEmpty(action.Tooltip) && hovered)
                _hoverTooltip = action.Tooltip;

            // Colours are resolved HERE, per frame, from the active theme tokens (resolved at
            // draw time inside the shell's per-app theme scope) — never cached, never raw hex.
            // The action's TONE (not a colour) picks which theme token its ink uses, so the
            // glyph/label always follows the open app's font colour (TabletChrome.Text, the
            // same ink the app's own content uses); disabled actions use the muted token, the
            // hover wash is RowHover, and only the accent token marks an emphasised action.
            var fill = hovered ? TabletChrome.RowHover : TabletChrome.WithAlpha(TabletChrome.Surface, 0.72f);
            dl.AddRectFilled(slot.Min, slot.Max, TabletChrome.GuiColor(fill), slot.Height * 0.5f);
            var outline = ToneOutline(action.Tone, action.Enabled);
            dl.AddRect(slot.Min, slot.Max, TabletChrome.GuiColor(outline), slot.Height * 0.5f,
                ImDrawFlags.RoundCornersAll, 1f * scale);
            var text = action.Text;
            if (!string.IsNullOrEmpty(text))
            {
                var actionTw = ImGui.CalcTextSize(text).X;
                var textCol = ToneInk(action.Tone, action.Enabled, hovered);
                dl.AddText(new Vector2(slot.Min.X + (w - actionTw) * 0.5f, slot.Min.Y + (slot.Height - ImGui.GetTextLineHeight()) * 0.5f),
                    TabletChrome.GuiColor(textCol), text);
            }
        }
        // The overflow pill ("•••"): the bar's own widget, same pill family as the actions
        // (min-width pill, Surface wash, themed outline, Text ink). Its own InvisibleButton
        // reports the completed click on release; the routing below opens/closes the popup from
        // the PRESS decision (the same press-latch pattern the header actions use).
        if (haveOverflow)
        {
            var ow = overflowPillMax.X - overflowPillMin.X;
            var oh = overflowPillMax.Y - overflowPillMin.Y;
            ImGui.SetCursorScreenPos(overflowPillMin);
            if (ImGui.InvisibleButton("##status-header-overflow", new Vector2(ow, oh)))
                overflowHit = true;
            var ohov = ImGui.IsItemHovered();
            if (ohov)
                _hoverTooltip = HeaderOverflow.Tooltip;
            var open = _overflowOpen;
            var fill = ohov || open ? TabletChrome.RowHover : TabletChrome.WithAlpha(TabletChrome.Surface, 0.72f);
            dl.AddRectFilled(overflowPillMin, overflowPillMax, TabletChrome.GuiColor(fill), oh * 0.5f);
            dl.AddRect(overflowPillMin, overflowPillMax,
                TabletChrome.GuiColor(open ? TabletChrome.Accent : TabletChrome.OutlineFor().Stroke),
                oh * 0.5f, ImDrawFlags.RoundCornersAll, 1f * scale);
            var gtw = ImGui.CalcTextSize(HeaderOverflow.Glyph).X;
            dl.AddText(new Vector2(overflowPillMin.X + (ow - gtw) * 0.5f,
                    overflowPillMin.Y + (oh - ImGui.GetTextLineHeight()) * 0.5f),
                TabletChrome.GuiColor(TabletChrome.Text), HeaderOverflow.Glyph);
        }

        // Right: chips from providers, laid out right-to-left. The rightmost chip's gap to the
        // screen's right edge mirrors the clock pill's gap to the screen's left edge — the bar's
        // origin carries ScreenContentInset.X (10) which the clock inherits (its left gap reads
        // 10 + 6*scale), so the chip row must end at boundsMax minus the SAME compound inset;
        // starting at pos.X + width - 6*scale would push the chips past the screen edge (the
        // bar's width spans the full screen but its origin is inset) — asymmetric against the
        // tablet frame (user request: chip right gap == clock left gap).
        var chipRightX = hasBounds
            ? boundsMax.X - TabletChrome.ScreenContentInset.X - 6f * scale
            : pos.X + width - 6f * scale;
        var items = new List<StatusItem>();
        foreach (var p in _providers)
        {
            try
            {
                foreach (var item in p.GetItems())
                    items.Add(item);
            }
            catch { /* a bad provider must not break the bar */ }
        }

        var x = chipRightX;
        var chipH = 25f * scale;
        Vector2 chipMin = default, chipMax = default;
        var haveChip = false;
        if (items.Count > 0)
        {
            for (var i = items.Count - 1; i >= 0; i--)
            {
                var item = items[i];
                var text = string.IsNullOrEmpty(item.Label) ? item.Glyph : item.Glyph + " " + item.Label;
                var textW = ImGui.CalcTextSize(text).X;
                var cw = MathF.Max(chipH, textW + 14f * scale);
                var cMin = new Vector2(x - cw, pos.Y + (h - chipH) * 0.5f);
                var cMax = cMin + new Vector2(cw, chipH);
                ImGui.SetCursorScreenPos(cMin);
                var hit = ImGui.InvisibleButton("##status-" + item.Id, new Vector2(cw, chipH));
                var hovered = ImGui.IsItemHovered();
                if (item.Id == "notifications") { chipMin = cMin; chipMax = cMax; haveChip = true; }

                var color = item.Color ?? TabletChrome.Accent;
                var bg = hovered ? TabletChrome.RowHover : color;
                dl.AddRectFilled(cMin, cMax, ImGui.ColorConvertFloat4ToU32(bg), chipH * 0.5f);
                if (!string.IsNullOrEmpty(text))
                    dl.AddText(new Vector2(cMin.X + (cw - textW) * 0.5f, cMin.Y + (chipH - ImGui.GetTextLineHeight()) * 0.5f),
                        ImGui.ColorConvertFloat4ToU32(hovered ? TabletChrome.Text : TabletChrome.Body), text);

                if (item.Badge > 0)
                {
                    var bx = cMax.X - 5f * scale;
                    var by = cMin.Y + 2f * scale;
                    dl.AddCircleFilled(new Vector2(bx, by), 5f * scale, ImGui.ColorConvertFloat4ToU32(TabletChrome.Accent));
                    var bText = item.Badge > 9 ? "9+" : item.Badge.ToString();
                    var btw = ImGui.CalcTextSize(bText).X;
                    dl.AddText(new Vector2(bx - btw * 0.5f, by - ImGui.GetTextLineHeight() * 0.5f),
                        ImGui.ColorConvertFloat4ToU32(TabletChrome.Text), bText);
                }

                if (hit)
                    item.OnClick?.Invoke();
                x -= cw + 6f * scale;
            }
        }
        // Publish the chip's rect for the shell's outside-close safe zone (OutsideCloseSafe):
        // the chip sits in the status bar ABOVE the app card — inside the shell's "click outside
        // the app window closes the app" strip — so clicking the chip to OPEN the panel also
        // fired CloseApp in that same frame (the user's persistent bug). The chip is always a
        // safe zone: its click toggles the panel and nothing else.
        NotificationsProvider.Instance.SetChipRect(chipMin, chipMax, haveChip);

        // The panel's DOCKED (rest) rect is deterministic — publish it every frame so the
        // shell's outside-close test can subtract the panel region without depending on the
        // slide animation or on the previous frame's layout.
        var docked = NotifyPanelHit.DockedRect(hasBounds, boundsMin, boundsMax, width, scale);
        NotificationsProvider.Instance.SetDockedPanelRect(docked.Min, docked.Max);

        // Notifications panel: SLIDES OUT from the RIGHT EDGE of the device screen (replaces the
        // old speech bubble under the chip): eases its X from just off-screen to docked, spanning
        // the full screen height and ~1/4 of the screen width. Drawn on the foreground draw list
        // so it paints above child-window content; clipped to the device screen bounds.
        var target = NotificationsProvider.Instance.BubbleOpen ? 1f : 0f;
        var dt = ImGui.GetIO().DeltaTime;
        // Reduced motion: the panel is docked (or gone) in the same frame — a snap, never a slide
        // in from the right edge; its alpha curve lands on 1 with it.
        if (ReducedMotion)
            _bubbleT = target;
        else if (_bubbleT < target) _bubbleT = Math.Min(target, _bubbleT + dt / 0.38f);
        else if (_bubbleT > target) _bubbleT = Math.Max(target, _bubbleT - dt / 0.38f);
        var panelVisible = _bubbleT > 0.001f && haveChip;
        // Export the visibility for the shell's frame-accurate geometry hit test (MouseOnPanel).
        NotificationsProvider.Instance.SetPanelSlidIn(panelVisible);
        // The switch rect is only valid while the panel is laid out this frame: clear it first
        // (a hidden panel must leave no stale toggle rect for the routing to pick up).
        _hasToggleRect = false;
        _hasAvatarRect = false;
        _hasShapeToggleRect = false;
        _hasCogRect = false;
        _rowMins.Clear();
        _rowMaxs.Clear();
        NotificationsProvider.Instance.SetToggleRect(default, default, false);
        if (panelVisible)
        {
            var bubbleDl = ImGui.GetForegroundDrawList();
            if (hasBounds) bubbleDl.PushClipRect(boundsMin, boundsMax, true);
            DrawNotificationsPanel(bubbleDl, chipMin, chipMax, width, scale, _bubbleT, boundsMin, boundsMax, hasBounds);
            if (hasBounds) bubbleDl.PopClipRect();
        }

        // Overflow popup (Security/HeaderOverflow.cs): a foreground-draw-list overlay like the
        // notifications panel, anchored under the bar's right edge — one fixed row per hidden
        // header action, drawn in the hidden tail's resolved order. It is NOT an ImGui window:
        // the click routing below owns every click on it (published through the same provider
        // broadcast the panel uses, plus the provider's popup rect for the shell's
        // OutsideCloseSafe so a popup click never reaches the close-the-app strip).
        // Reduced motion: the popup snaps open/closed (no fade) — the alpha follows the open
        // state directly.
        var popupVisible = haveOverflow && _overflowOpen && hiddenSlots.Count > 0;
        if (popupVisible)
        {
            var popupDl = ImGui.GetForegroundDrawList();
            if (hasBounds) popupDl.PushClipRect(boundsMin, boundsMax, true);
            DrawOverflowPopup(popupDl, hiddenSlots, popupLayout, scale);
            if (hasBounds) popupDl.PopClipRect();
        }
        // Publish the popup's rect for the shell's outside-close safe zone (OutsideCloseSafe)
        // and for its frame-accurate hit test (MouseOnOverflow): a popup click is the bar's,
        // never the shell's "click outside the app window closes the app" strip. Cleared when
        // the popup is not on screen so a stale rect never guards a strip click.
        NotificationsProvider.Instance.SetOverflowPopupRect(popupLayout.Min, popupLayout.Max, popupVisible);

        // Click routing: the notification panel's rules (pure, tested: Security/NotifyPanelHit.cs)
        // COMPOSED with the header actions' (Security/AppHeader.cs -> HeaderClickRouting) and the
        // overflow popup's (Security/HeaderOverflow.cs -> HeaderOverflow.Resolve). The panel is
        // a foreground-draw-list overlay with NO ImGui window, so without an explicit hit test
        // every click on it fell through to the tablet shell (its "outside the app window"
        // strip called CloseApp) and to the app's widgets underneath. The decision is resolved
        // here — the shell draws the app content BEFORE this bar — and broadcast on the
        // provider, which the shell and the app/drawer handlers consult (ClickSwallowHeld /
        // MouseOnPanel / MouseOnOverflow).
        //
        // The composition (HeaderOverflow.Resolve): the chip always toggles and the open panel
        // swallows/dismisses first (HeaderClickRouting's rules — INCLUDING a click on a header
        // action or the overflow pill while the panel is open, which dismisses the panel only);
        // then the overflow popup: with the popup open a row fires that hidden action (swallowed,
        // popup closes) and anywhere else dismisses the popup only (the panel's Outside rule);
        // with the popup closed the overflow pill toggles it open; otherwise the plain header
        // action rules (a visible action fires; anything else is the app/shell's).
        var notify = NotificationsProvider.Instance;
        var mousePos = ImGui.GetIO().MousePos;
        // The plain panel + header composition (unchanged rules) — the overflow composes on it.
        var clickTarget = HeaderClickRouting.Resolve(
            panelOpen: notify.BubbleOpen,
            panelVisible: panelVisible,
            hasPanelRect: panelVisible, // the rect was only laid out by a visible panel
            mousePos, chipMin, chipMax, haveChip,
            _bubbleMin, _bubbleMax,
            headerSlots, headerVisible,
            _hasToggleRect, _toggleMin, _toggleMax,
            _hasAvatarRect, _avatarMin, _avatarMax,
            _rowMins, _rowMaxs,
            _hasCogRect, _cogMin, _cogMax);

        // The shape tabs sit inside the panel like the toggle: test them explicitly after the
        // composed resolution picked the panel (the routing has no shape-rect parameters; the
        // tabs never overlap toggle/avatar/rows, so the only ambiguity is panel-vs-tabs).
        if (clickTarget == HeaderClickRouting.Target.Panel
            && _hasShapeToggleRect
            && NotifyPanelShapeToggle.TabIndexAt(mousePos, _shapeRowMin, _shapeRowMax, _shapeLabelW[0], _shapeLabelW[1], _shapeRowScale) >= 0)
            clickTarget = HeaderClickRouting.Target.ShapeToggle;

        // The overflow's own decision, composed on top (Security/HeaderOverflow.cs ->
        // HeaderOverflow.Resolve). The notifications-panel targets keep priority (they already
        // claimed the click above); the overflow only gets its say when the panel claims
        // nothing (Underneath) — the popup rows, the pill toggle and the popup's outside
        // dismiss. The routing answer is a plain enum: the popup's open state and a row hit
        // index are carried alongside.
        var overflowTarget = HeaderOverflow.Resolve(
            popupOpen: popupVisible,
            panelOpen: notify.BubbleOpen, panelVisible: panelVisible, hasPanelRect: panelVisible,
            mousePos, chipMin, chipMax, haveChip, _bubbleMin, _bubbleMax,
            headerSlots, headerVisible,
            hasOverflowPill: haveOverflow, overflowPillMin: overflowPillMin, overflowPillMax: overflowPillMax,
            popupLayout,
            _hasToggleRect, _toggleMin, _toggleMax,
            _hasAvatarRect, _avatarMin, _avatarMax,
            _rowMins, _rowMaxs,
            _hasCogRect, _cogMin, _cogMax);
        // A click the notifications panel owns (chip/panel/widgets): keep HeaderClickRouting's
        // answer — the overflow composes UNDER it (it cannot override the panel's priority).
        var overflowClaimed = overflowTarget.TargetKind != OverflowTarget.Kind.None
            && overflowTarget.TargetKind != OverflowTarget.Kind.Panel;
        if (overflowTarget.TargetKind == OverflowTarget.Kind.Panel)
            overflowClaimed = false; // the panel's rule stands (clickTarget already holds it)

        // Swallow: a click on the OPEN panel belongs to the panel alone — it dismisses the panel
        // and must reach nothing underneath (no CloseApp, no app widget, no drag, no profile
        // card backdrop dismiss); an overflow popup ROW is swallowed the same way (the popup
        // covers app content, the app underneath must never react). The pill toggle and the
        // popup's outside dismiss are the bar's click-through rules (not swallowed). The flag
        // is re-latched on every left-click frame (the press frame sets it and the release
        // frame keeps/sets it again, because the release frame's IsMouseClicked is what the
        // shell's handlers check); a frame with no click clears it.
        //
        // HEADER PILLS: ImGui's InvisibleButton reports a click on the RELEASE frame (its
        // default PressedOnClickRelease) while IsMouseClicked is true only on the PRESS frame —
        // the two never coincide in one frame. The routing decision is therefore taken at the
        // PRESS (Resolve/ResolveAction via HeaderClickRouting) and REMEMBERED; the action fires
        // when the widget reports its completed click on the release frame, and only if the
        // press owned that same action (HeaderClickRouting.FiresOnRelease — a press while the
        // notifications panel is open dismissed the panel and must NOT fire). Previously the
        // fire lived inside the IsMouseClicked branch and required headerHitId from the same
        // frame: nothing ever fired ("none of the status bar buttons do anything").
        if (ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            notify.ClicksSwallowedThisFrame = HeaderClickRouting.SwallowsClick(clickTarget)
                || (overflowClaimed && overflowTarget.SwallowsClick);
            _headerPressTarget = clickTarget;
            _headerPressId = HeaderClickRouting.ResolveAction(clickTarget, headerSlots, headerVisible, mousePos);
            _panelPressRow = HeaderClickRouting.ResolveRow(clickTarget, mousePos, _rowMins, _rowMaxs);
            // The overflow's press-time decision: remembered for the release frame (the pill's
            // InvisibleButton reports its click there) and the row fire.
            _overflowPressRow = overflowClaimed && overflowTarget.TargetKind == OverflowTarget.Kind.Row
                ? overflowTarget.Row : -1;
            _overflowPressToggle = overflowClaimed && overflowTarget.TargetKind == OverflowTarget.Kind.Toggle;

            if (clickTarget == HeaderClickRouting.Target.Panel)
                notify.BubbleOpen = false; // swallowed + dismisses the panel
            else if (clickTarget == HeaderClickRouting.Target.Outside)
                notify.BubbleOpen = false; // the panel's dismiss-on-outside-click, unchanged
            else if (clickTarget == HeaderClickRouting.Target.Toggle)
                ToggleAlerts(); // swallowed like the panel, but the switch flips and the panel stays open
            else if (clickTarget == HeaderClickRouting.Target.Avatar)
                OpenOwnProfileCard(); // swallowed, panel stays open: the card opens over the tablet
            else if (clickTarget == HeaderClickRouting.Target.Cog)
            {
                // Swallowed, panel closes: the shell opens the full Settings screen.
                notify.BubbleOpen = false;
                SettingsRequested?.Invoke();
            }
            else if (clickTarget == HeaderClickRouting.Target.Row)
                OpenRowConversation(_panelPressRow); // swallowed, panel stays open: DM rows jump to Messages
            else if (clickTarget == HeaderClickRouting.Target.ShapeToggle)
            {
                // Swallowed, panel stays open: the clicked pill asks the shell to switch shape.
                var tab = NotifyPanelShapeToggle.TabIndexAt(mousePos, _shapeRowMin, _shapeRowMax, _shapeLabelW[0], _shapeLabelW[1], _shapeRowScale);
                if (tab >= 0)
                    ShapeChanged?.Invoke(NotifyPanelShapeToggle.ShapeOf(tab));
            }
            // Target.Chip: the chip's own InvisibleButton already toggled BubbleOpen above.
            // Target.Action: armed — fired below when the pill reports the click completes.
            //
            // Overflow (only when the panel claimed nothing — overflowClaimed):
            if (overflowClaimed)
            {
                if (overflowTarget.TargetKind == OverflowTarget.Kind.Toggle)
                {
                    // The pill toggles the popup open (its InvisibleButton's completed click on
                    // the release frame is the same frame; open NOW so the popup is drawn this
                    // frame — the pill press is the decision, the render follows it).
                    _overflowOpen = true;
                }
                else if (overflowTarget.TargetKind == OverflowTarget.Kind.Row)
                {
                    // A popup row fires its hidden action on the PRESS? No — like the header
                    // pills, the fire happens on the release frame through the row latch. The
                    // popup closes when the action fires.
                    // (Handled below, after the press latch.)
                }
                else if (overflowTarget.TargetKind == OverflowTarget.Kind.Dismiss)
                {
                    _overflowOpen = false; // outside click dismisses the popup only
                }
            }
        }
        else if (ImGui.IsMouseDown(ImGuiMouseButton.Left)
                 && !HeaderClickRouting.SwallowsClick(clickTarget)
                 && !(overflowClaimed && overflowTarget.SwallowsClick))
        {
            // A held button that is not on the panel/popup row (the next reader is a handler
            // later this frame): never left claiming the swallow.
            notify.ClicksSwallowedThisFrame = false;
        }
        // The overflow popup row fire: a press on a row arms `_overflowPressRow`; the row is
        // a draw-list rect (no ImGui item), so the release frame fires the SAME row index when
        // the button comes up inside it — the same press-memory rule as the notification rows.
        if (_overflowPressRow >= 0 && ImGui.IsMouseReleased(ImGuiMouseButton.Left))
        {
            var row = _overflowPressRow;
            _overflowPressRow = -1;
            if (row < hiddenSlots.Count && hiddenSlots.Count > 0)
            {
                var action = hiddenSlots[row].Action;
                if (action is { Enabled: true })
                    action.Invoked?.Invoke();
                _overflowOpen = false; // a fired row closes the popup
            }
        }
        // The pill's completed click (release frame) opens the popup: ImGui's InvisibleButton
        // reports the click on release while the routing decision above is taken on the press
        // (IsMouseClicked). The press already opened the popup for the press frame (drawn next
        // frame); the release keeps it open — unless the press was an outside dismiss (the
        // panel was open), which the press branch cleared. `overflowHit` is only consulted to
        // confirm the widget really completed its click on the same widget the press named.
        if (overflowHit && _overflowPressToggle)
            _overflowOpen = true;
        // The widget's completed click (release frame): fire when the press was this action's.
        if (headerHitId is not null
            && HeaderClickRouting.FiresOnRelease(_headerPressTarget, _headerPressId, headerHitId))
        {
            var action = FindHeaderAction(headerSlots, headerHitId);
            if (action is { Enabled: true })
                action.Invoked?.Invoke();
        }
        // Consume the press once the button is up (or the press was a fast click that also
        // released this frame), so a later stray release can never fire a stale action.
        if (!ImGui.IsMouseDown(ImGuiMouseButton.Left) || ImGui.IsMouseReleased(ImGuiMouseButton.Left))
        {
            _headerPressTarget = HeaderClickRouting.Target.Underneath;
            _headerPressId = null;
            _panelPressRow = -1;
            _overflowPressToggle = false;
        }
        // A click on the popup's rect outside every row (the panel padding) dismisses the popup
        // like its rows' outside rule — the press branch above already handled the popup's
        // decision; nothing more to publish (the provider's rect + open flag cover the shell).

        // One-shot header requests: the app's provider may ask for an action to fire this frame
        // (a keyboard shortcut or a click-through from the app's own chrome). Fired through the
        // same routing as a click: only when no panel/outside dismiss owns the click and the
        // action is enabled — a request while the panel is open must dismiss the panel, not fire.
        var requested = AppHeaderRegistry.RequestedFor(AppId);
        if (requested is { Enabled: true } && clickTarget is HeaderClickRouting.Target.Underneath or HeaderClickRouting.Target.Action)
            requested.Invoked?.Invoke();

        // Deferred tooltip paint (see _hoverTooltip): the foreground list is the topmost layer
        // of THIS frame, so the mini phone / popouts drawn after the bar never cover it. The
        // tip floats at the cursor offset like ImGui's own, sized to the text, clamped to the
        // display, and keeps the pill family's Surface fill + themed stroke (tokens, no hex).
        if (!string.IsNullOrEmpty(_hoverTooltip))
        {
            var tipText = _hoverTooltip!;
            var mouseTip = ImGui.GetIO().MousePos;
            var tipTw = ImGui.CalcTextSize(tipText).X;
            var tipTh = ImGui.GetTextLineHeight();
            var tipPad = 8f * scale;
            var tipMin = new Vector2(mouseTip.X + 16f * scale, mouseTip.Y + 20f * scale);
            var tipMax = tipMin + new Vector2(tipTw + tipPad * 2f, tipTh + tipPad * 2f);
            var display = ImGui.GetIO().DisplaySize;
            var shift = Vector2.Min(Vector2.Zero, new Vector2(display.X, display.Y) - tipMax);
            if (shift != Vector2.Zero)
            {
                tipMin += shift;
                tipMax += shift;
            }
            var fg = ImGui.GetForegroundDrawList();
            fg.AddRectFilled(tipMin, tipMax, TabletChrome.GuiColor(TabletChrome.Surface), 6f * scale);
            fg.AddRect(tipMin, tipMax, TabletChrome.GuiColor(TabletChrome.OutlineFor().Stroke), 6f * scale,
                ImDrawFlags.RoundCornersAll, 1f * scale);
            fg.AddText(new Vector2(tipMin.X + tipPad, tipMin.Y + tipPad), TabletChrome.GuiColor(TabletChrome.Text), tipText);
        }
        _hoverTooltip = null;
    }

    /// <summary>
    /// The ink colour for an action's glyph/label — a THEME TOKEN chosen by the action's
    /// semantic tone, resolved at draw time from the active palette (so it follows the open
    /// app's font colour). Normal = TabletChrome.Text (the app's own ink), Destructive = Muted
    /// (a quiet, shared-token treatment — no hardcoded red), Emphasised = Accent; a disabled
    /// action is always Muted. Hover brightens a normal action to Text (already Text) and keeps
    /// the other tones on their own token. Returns a Vector4 so it can be fed straight to
    /// GuiColor — still a live token read, never a cached colour.
    /// </summary>
    private static Vector4 ToneInk(AppHeader.ActionTone tone, bool enabled, bool hovered)
    {
        if (!enabled) return TabletChrome.Muted;
        return tone switch
        {
            AppHeader.ActionTone.Emphasised => TabletChrome.Accent,
            AppHeader.ActionTone.Destructive => TabletChrome.Muted,
            _ => TabletChrome.Text,
        };
    }

    /// <summary>
    /// The outline colour for an action pill: the shared themed stroke (OutlineFor) for
    /// ordinary actions, the accent token for an emphasised one. A disabled action keeps the
    /// plain stroke. A theme token, resolved at draw time.
    /// </summary>
    private static Vector4 ToneOutline(AppHeader.ActionTone tone, bool enabled)
        => enabled && tone == AppHeader.ActionTone.Emphasised
            ? TabletChrome.Accent
            : TabletChrome.OutlineFor().Stroke;

    /// <summary>
    /// The INK bounding box of a single symbol/glyph as it is DRAWN in the tablet draw, for
    /// <see cref="PillInk"/> optical centring. Looks the codepoint up with
    /// <c>ImFontPtr.FindGlyph</c> on <c>ImGui.GetFont()</c>; the returned X0/Y0/X1/Y1 are ATLAS
    /// pixels (the font's baked <c>FontSize</c> — the tablet atlas is built at 18px) and must be
    /// scaled by <c>GetFontSize() / FontSize</c> (the window font scale TabletPanel applies, 20px
    /// over the 18px atlas) to match the size the glyph is actually rendered at. Without that
    /// scale the ink centre is the atlas-size centre while AddText draws the glyph ~11% larger,
    /// so the glyph sits HIGH in its pill by <c>(scale-1) * inkCentreY</c>. Returns false when the
    /// codepoint is not a single BMP char, the lookup yields the fallback/missing glyph, or the
    /// box is empty — the caller then keeps the old line-box centring (PillInk falls back too).
    /// </summary>
    private static bool TryGlyphInk(string glyph, out PillInk.GlyphBox ink)
    {
        ink = default;
        if (string.IsNullOrEmpty(glyph) || glyph.Length != 1)
            return false;
        // FindGlyph returns the raw ImFontGlyph* (unsafe pointer); wrap the lookup in a narrow
        // unsafe block and read the ink rect through the ImFontGlyphPtr wrapper.
        unsafe
        {
            var font = ImGui.GetFont();
            ImFontGlyphPtr g = font.FindGlyph(glyph[0]);
            if (g.IsNull || g.Codepoint != (uint)glyph[0])
                return false;
            // The glyph box is in ATLAS pixels (font->FontSize); the draw code scales it to the
            // active draw size (GetFontSize(), i.e. font->FontSize * window font scale). Apply
            // the same ratio here so the ink centre is in DRAW pixels.
            var ratio = PillInk.GlyphBox.Ratio(font.FontSize, ImGui.GetFontSize());
            ink = new PillInk.GlyphBox(g.X0, g.Y0, g.X1, g.Y1).Scaled(ratio);
            return ink.IsUsable;
        }
    }

    /// <summary>The press-frame routing decision for the header pills (see Draw): ImGui reports
    /// the click on release, so the press's target + action id are latched here and consumed by
    /// <see cref="HeaderClickRouting.FiresOnRelease"/> when the widget reports the click.</summary>
    private HeaderClickRouting.Target _headerPressTarget = HeaderClickRouting.Target.Underneath;
    private string? _headerPressId;

    /// <summary>The action for a fired header widget id, or null (slots are in resolved order).</summary>
    private static AppHeader.AppHeaderAction? FindHeaderAction(IReadOnlyList<AppHeader.Slot> slots, string id)
    {
        for (var i = 0; i < slots.Count; i++)
            if (string.Equals(slots[i].Action.Id, id, StringComparison.Ordinal))
                return slots[i].Action;
        return null;
    }

    private float _bubbleT;
    private Vector2 _bubbleMin, _bubbleMax;
    /// <summary>The panel's "Alerts" switch hit rect this frame (NotifyPanelHit.ToggleRect), and
    /// whether it was actually laid out (the panel is on screen). Published to the provider so
    /// its OutsideCloseSafe/MouseOnPanel stay consistent, and fed into the click routing.</summary>
    private Vector2 _toggleMin, _toggleMax;
    private bool _hasToggleRect;
    /// <summary>The device-shape pill tabs' row rect this frame (NotifyPanelShapeToggle).
    /// False before the row is drawn; tested by the click routing as Target.ShapeToggle.</summary>
    private bool _hasShapeToggleRect;
    private Vector2 _shapeRowMin, _shapeRowMax;
    /// <summary>This frame's measured tab label widths (Tablet, Phone) at draw scale.</summary>
    private readonly float[] _shapeLabelW = new float[2];
    /// <summary>The scale the shape row was laid out with (hit tests must match the draw).</summary>
    private float _shapeRowScale = 1f;
    /// <summary>The panel's profile-picture bubble hit rect this frame (ProfileAvatarCache.
    /// BubbleRect) and whether it was laid out — the routing tests it after the switch so a
    /// click opens the user's own profile card instead of dismissing the panel.</summary>
    private Vector2 _avatarMin, _avatarMax;
    private bool _hasAvatarRect;
    /// <summary>The panel header's settings cog button hit rect this frame (Security/NotifyCog)
    /// and whether it was laid out — the routing tests it before the avatar so a click opens
    /// the tablet's full Settings screen and closes the panel.</summary>
    private Vector2 _cogMin, _cogMax;
    private bool _hasCogRect;
    /// <summary>The notification rows' hit rects this frame, newest first, index-aligned with
    /// the panel's drawn rows — the routing resolves Target.Row and the bar fires the row's
    /// action (a DM row opens the conversation in the tablet).</summary>
    private readonly List<Vector2> _rowMins = new();
    private readonly List<Vector2> _rowMaxs = new();
    /// <summary>The row index the PRESS claimed (ResolveRow on the press frame); the release
    /// fires the same index — the same press-latch pattern the header actions use.</summary>
    private int _panelPressRow = -1;

    /// <summary>The overflow popup's open state (Security/HeaderOverflow.cs): the "•••" pill
    /// toggles it; an outside click or a fired row closes it. The shell reads the popup's rect
    /// through the notifications provider (MouseOnOverflow / OutsideCloseSafe).</summary>
    private bool _overflowOpen;
    /// <summary>The hidden-tail row the PRESS claimed on the overflow popup (-1 when none): the
    /// release frame fires the same index (the notification rows' press-memory rule).</summary>
    private int _overflowPressRow = -1;
    /// <summary>True when the PRESS landed on the overflow pill itself (the widget's completed
    /// click on the release frame is the same widget's — keeps the popup open).</summary>
    private bool _overflowPressToggle;

    /// <summary>The synthetic slot id the overflow pill publishes in LastHeaderSlots (never
    /// collides with an app action id: the '#' prefix is reserved for the bar's own slots).</summary>
    public const string OverflowSlotId = "#overflow";

    /// <summary>Opens the signed-in user's own profile card (the profile-bubble click): the
    /// card is drawn by TabletPanel over everything else in the tablet; ProfileStore.Open with
    /// the app-pushed user id makes the app answer /profile/requests with the public profile.</summary>
    private static void OpenOwnProfileCard()
    {
        var id = ProfileAvatar.UserId;
        if (id.Length > 0)
            ProfileStore.Open(id);
    }

    /// <summary>Event raised when a DM notification row is clicked, carrying the peer key
    /// ("Name@World"). Plugin wires it to the tablet's OpenConversation so the row click opens
    /// that conversation in the tablet's Messages app (the panel closes to give way).</summary>
    public event Action<string>? ConversationRequested;

    /// <summary>Fires the pressed notification row's action: rows carrying a peer key raise
    /// ConversationRequested; rows without one (app-pushed notices) are inert — the click is
    /// still swallowed so nothing underneath reacts.</summary>
    private void OpenRowConversation(int rowIndex)
    {
        if (rowIndex < 0 || rowIndex >= _rowMins.Count)
            return;
        var peer = NotificationsProvider.Instance.Items[rowIndex].Peer;
        if (!string.IsNullOrWhiteSpace(peer))
        {
            // The user asked to read the message: the panel gives way to the conversation.
            NotificationsProvider.Instance.BubbleOpen = false;
            ConversationRequested?.Invoke(peer);
        }
    }

    /// <summary>True when the point lies on the panel (kept name; also used by the shell).</summary>
    private bool InBubble(Vector2 p)
    {
        return p.X >= _bubbleMin.X && p.X <= _bubbleMax.X && p.Y >= _bubbleMin.Y && p.Y <= _bubbleMax.Y;
    }

    /// <summary>Flips the panel's "Alerts" switch (the switch click handler — see the routing in
    /// Draw / Security/NotifyPanelHit.cs -> Target.Toggle). The bar has no config of its own;
    /// the provider raises AlertsChanged and the shell persists it.</summary>
    private static void ToggleAlerts() => NotificationsProvider.Instance.ToggleAlerts();

    /// <summary>The tablet's device shape as the notifications panel's pill tabs draw it
    /// (Security/NotifyPanelShapeToggle): the shell publishes the live config shape every frame
    /// (the same StatusBar.IconsOnly/Use24Hour convention — the bar holds no config) and the
    /// tabs highlight it. Tablet by default.</summary>
    public static DeviceShapeKind PanelShape { get; set; } = DeviceShapeKind.Tablet;

    /// <summary>Raised when the user clicks a shape tab in the panel (with the requested pure
    /// shape kind). The shell maps it onto Configuration.Shape and saves — the bar itself has
    /// no config.</summary>
    public static event Action<DeviceShapeKind>? ShapeChanged;

    /// <summary>Raised when the panel header's settings cog is clicked: the tablet opens its
    /// full Settings screen (the bar owns the click and closed the panel itself).</summary>
    public event Action? SettingsRequested;

    /// <summary>
    /// The panel header's "Alerts" switch: a pill (track + knob) with the label beside it,
    /// themes from TabletChrome tokens only (accent when on, track when off). Draws on the
    /// panel's own draw list; the click is handled by the bar's routing (the panel has no
    /// ImGui window), so this only paints from the provider's AlertsEnabled state + hover.
    /// </summary>
    private static void DrawAlertsSwitch(ImDrawListPtr dl, NotificationsProvider notify, Vector2 pillMin,
        float scale, float alpha, bool hovered)
    {
        var h = 16f * scale;
        var w = h * 1.75f;
        var max = pillMin + new Vector2(w, h);
        var A = (uint)(int)Math.Clamp(alpha * 255f, 0f, 255f) << 24;
        uint Col(Vector4 c) => (ImGui.ColorConvertFloat4ToU32(c) & 0x00FFFFFFu) | A;
        var on = notify.AlertsEnabled;
        var track = on ? TabletChrome.Accent : TabletChrome.Track;
        if (hovered)
            track = on
                ? new Vector4(MathF.Min(1f, track.X * 1.15f), MathF.Min(1f, track.Y * 1.15f), MathF.Min(1f, track.Z * 1.15f), 1f)
                : TabletChrome.RowHover;
        dl.AddRectFilled(pillMin, max, Col(track), h * 0.5f);
        var knobR = h * 0.5f - 2f * scale;
        var knobX = on ? max.X - knobR - 2f * scale : pillMin.X + knobR + 2f * scale;
        dl.AddCircleFilled(new Vector2(knobX, pillMin.Y + h * 0.5f), knobR, Col(TabletChrome.Text));
    }

    /// <summary>
    /// Draws the overflow popup (Security/HeaderOverflow.cs): a rounded panel anchored under the
    /// bar's right edge with one fixed-height row per hidden header action, in the hidden tail's
    /// resolved order. Theme tokens only (Surface body, OutlineFor stroke, Text ink, RowHover
    /// on the hovered row); no raw colours. Reduced motion: no fade/slide — the popup is drawn
    /// at full alpha the frame it opens (the caller only calls this while it is open).
    /// </summary>
    private static void DrawOverflowPopup(ImDrawListPtr dl, IReadOnlyList<AppHeader.Slot> hiddenSlots,
        OverflowLayout layout, float scale)
    {
        if (!layout.HasRows || hiddenSlots.Count == 0)
            return;
        var radius = 12f * scale;
        // Body: Surface with a subtle shadow, the shared themed stroke.
        dl.AddRectFilled(layout.Min, layout.Max, TabletChrome.GuiColor(TabletChrome.Surface), radius);
        dl.AddRect(layout.Min, layout.Max, TabletChrome.GuiColor(TabletChrome.OutlineFor().Stroke),
            radius, ImDrawFlags.RoundCornersAll, 1.5f * scale);
        var mouse = ImGui.GetIO().MousePos;
        var rowRadius = 8f * scale;
        for (var i = 0; i < hiddenSlots.Count && i < layout.Rows.Count; i++)
        {
            var row = layout.Rows[i];
            var action = hiddenSlots[i].Action;
            var hovered = ImGui.IsMouseHoveringRect(row.Min, row.Max);
            var fill = hovered ? TabletChrome.RowHover : TabletChrome.Track;
            dl.AddRectFilled(row.Min, row.Max, TabletChrome.GuiColor(fill), rowRadius);
            var ink = action.Enabled ? TabletChrome.Text : TabletChrome.Muted;
            if (action.Tone == AppHeader.ActionTone.Emphasised && action.Enabled)
                ink = TabletChrome.Accent;
            else if (action.Tone == AppHeader.ActionTone.Destructive && action.Enabled)
                ink = TabletChrome.Muted;
            var text = action.Text;
            var tw = ImGui.CalcTextSize(text).X;
            dl.AddText(new Vector2(row.Min.X + 10f * scale, row.Min.Y + (row.Height - ImGui.GetTextLineHeight()) * 0.5f),
                TabletChrome.GuiColor(ink), text);
        }
    }

    private void DrawNotificationsPanel(ImDrawListPtr dl, Vector2 chipMin, Vector2 chipMax, float width, float scale, float t, Vector2 boundsMin, Vector2 boundsMax, bool hasBounds)
    {
        var eased = 1f - (1f - t) * (1f - t);
        // Slow fade-in curve: the panel only reaches full opacity near the end of the slide.
        var alpha = t * t;
        var items = NotificationsProvider.Instance.Snapshot();

        // Slide-out panel geometry: ~1/4 of the screen width, FULL screen height, docked to the
        // screen's right edge. The X eases from just off the right edge to the docked position;
        // Y is fixed. House rule: no behaviour changes beyond the requested redesign — the same
        // notification rows render, same dismiss rules, same toggle.
        var screenH = hasBounds ? boundsMax.Y - boundsMin.Y : 300f * scale;
        // The docked geometry comes from NotifyPanelHit.DockedRect (shared with the shell's
        // outside-close safe zone: Security/NotifyPanelHit.cs -> IsSafeFromOutsideClose).
        var docked = NotifyPanelHit.DockedRect(hasBounds, boundsMin, boundsMax, width, scale);
        var restMinX = docked.Min.X;
        var offMinX = boundsMax.X + 2f;
        var minX = offMinX + (restMinX - offMinX) * eased;
        var min = new Vector2(minX, docked.Min.Y);
        var max = docked.Max;
        _bubbleMin = min;
        _bubbleMax = max;
        // Also publish the rect to the provider so the shell's MouseOnPanel can test the panel
        // without reaching into the bar's private fields.
        NotificationsProvider.Instance.SetPanelRect(min, max);

        var A = (uint)(int)Math.Clamp(alpha * 255f, 0f, 255f) << 24;
        uint Col(uint rgb) => (rgb & 0x00FFFFFFu) | A;

        // Panel body: rounded on the LEFT side only (right edge docks flush against the screen
        // edge). No tail — the panel slides in from the edge instead of pointing at the chip.
        var bodyCol = Col(ImGui.ColorConvertFloat4ToU32(TabletChrome.Surface));
        dl.AddRectFilled(min, max, bodyCol, 14f * scale, ImDrawFlags.RoundCornersLeft);
        dl.AddRect(min, max, Col(ImGui.ColorConvertFloat4ToU32(TabletChrome.OutlineFor().Stroke)), 14f * scale, ImDrawFlags.RoundCornersLeft, 1.5f * scale);

        // Header: title on the left, the signed-in user's picture top-right, then the "Alerts"
        // switch row and the notification rows underneath.
        var textCol = Col(ImGui.ColorConvertFloat4ToU32(TabletChrome.Text));
        var mutedCol = Col(ImGui.ColorConvertFloat4ToU32(TabletChrome.Muted));
        var pad = 12f * scale;
        var y = min.Y + 10f * scale;
        dl.AddText(new Vector2(min.X + pad, y), mutedCol, "Notifications");

        // Profile-picture bubble: a circle-clipped textured disc at the panel's top-right (the
        // signed-in user's own picture, cached on disk by Ui/ProfileAvatar), falling back to a
        // neutral initial disc from theme tokens while it loads / when unavailable. The rect is
        // published for the click routing (Target.Avatar opens the user's own profile card).
        var (avMin, avMax) = ProfileAvatarCache.BubbleRect(min, max, scale);
        _avatarMin = avMin;
        _avatarMax = avMax;
        _hasAvatarRect = true;
        DrawProfileBubble(dl, avMin, avMax, scale, alpha);

        // Settings cog button: a small square in the header family immediately LEFT of the
        // avatar bubble (Security/NotifyCog lays out the rect). Its rect is published for the
        // click routing (Target.Cog opens the tablet's full Settings screen and closes the
        // panel). Theme tokens only (Track fill, RowHover wash, themed outline, Text ink);
        // no animation — it appears/disappears with the panel's own slide.
        var (cogMin, cogMax) = NotifyCog.Rect(avMin, avMax, ImGui.GetTextLineHeight(), scale);
        _cogMin = cogMin;
        _cogMax = cogMax;
        _hasCogRect = true;
        var cogHovered = ImGui.IsMouseHoveringRect(cogMin, cogMax);
        var cogCentre = (cogMin + cogMax) * 0.5f;
        dl.AddRectFilled(cogMin, cogMax, Col(ImGui.ColorConvertFloat4ToU32(cogHovered ? TabletChrome.RowHover : TabletChrome.Track)), 8f * scale);
        dl.AddRect(cogMin, cogMax, Col(ImGui.ColorConvertFloat4ToU32(TabletChrome.OutlineFor().Stroke)), 8f * scale, ImDrawFlags.RoundCornersAll, 1f * scale);
        var cogGlyphSize = ImGui.CalcTextSize(NotifyCog.Glyph);
        dl.AddText(cogCentre - cogGlyphSize * 0.5f, cogHovered ? textCol : mutedCol, NotifyCog.Glyph);
        if (cogHovered)
            _hoverTooltip = NotifyCog.Tooltip;

        // "Alerts" switch row directly under the title. Its pill + label rect is published for
        // the click routing (Target.Toggle) — the panel is a draw-list overlay, so the bar owns
        // the click; the row is only painted here.
        var switchY = y + ImGui.GetTextLineHeight() + 8f * scale;
        var label = NotifyAlerts.Label;
        var labelW = ImGui.CalcTextSize(label).X;
        var (tMin, tMax) = NotifyPanelHit.ToggleRect(min, switchY, scale, pad, labelW);
        _toggleMin = tMin;
        _toggleMax = tMax;
        _hasToggleRect = true;
        NotificationsProvider.Instance.SetToggleRect(tMin, tMax, true);
        var hovered = ImGui.IsMouseHoveringRect(tMin, tMax);
        DrawAlertsSwitch(dl, NotificationsProvider.Instance, tMin, scale, alpha, hovered);
        var switchLh = ImGui.GetTextLineHeight();
        dl.AddText(new Vector2(tMin.X + 16f * scale * 1.75f + 8f * scale, switchY + (16f * scale - switchLh) * 0.5f),
            hovered ? textCol : mutedCol, label);
        var rowTop = tMin.Y + 16f * scale + 10f * scale;
        y = rowTop;

        // Device-shape pill tabs ([Tablet | Phone]) — their own header row under the Alerts
        // switch (right-aligned, balancing the avatar above). Drawn as the same segmented-tab
        // family as the desktop app: capsule per tab, accent fill on the active one. Click
        // routing: Target.ShapeToggle (swallowed, panel stays open).
        _hasShapeToggleRect = false;
        _shapeLabelW[0] = ImGui.CalcTextSize(NotifyPanelShapeToggle.Tabs[0]).X;
        _shapeLabelW[1] = ImGui.CalcTextSize(NotifyPanelShapeToggle.Tabs[1]).X;
        var shapeRowSize = NotifyPanelShapeToggle.RowSize(_shapeLabelW[0], _shapeLabelW[1], scale);
        var shapeRowMin = new Vector2(max.X - pad - shapeRowSize.X, rowTop);
        var shapeRowMax = shapeRowMin + shapeRowSize;
        _shapeRowMin = shapeRowMin;
        _shapeRowMax = shapeRowMax;
        _shapeRowScale = scale;
        _hasShapeToggleRect = true;
        var activeTab = NotifyPanelShapeToggle.TabIndex(PanelShape);
        for (var i = 0; i < NotifyPanelShapeToggle.Tabs.Count; i++)
        {
            var (pMin, pMax) = NotifyPanelShapeToggle.TabRect(i, shapeRowMin, shapeRowMax, _shapeLabelW[0], _shapeLabelW[1], scale);
            var isActive = i == activeTab;
            var tabFill = isActive ? TabletChrome.Accent : TabletChrome.Track;
            if (!isActive && ImGui.IsMouseHoveringRect(pMin, pMax))
                tabFill = TabletChrome.RowHover;
            var pA = (uint)(int)Math.Clamp(alpha * 255f, 0f, 255f) << 24;
            uint PillCol(Vector4 c) => (ImGui.ColorConvertFloat4ToU32(c) & 0x00FFFFFFu) | pA;
            dl.AddRectFilled(pMin, pMax, PillCol(tabFill), pMax.Y - pMin.Y);
            var lw = ImGui.CalcTextSize(NotifyPanelShapeToggle.Tabs[i]).X;
            dl.AddText(new Vector2(pMin.X + (pMax.X - pMin.X - lw) * 0.5f, pMin.Y + (pMax.Y - pMin.Y - ImGui.GetTextLineHeight()) * 0.5f),
                PillCol(isActive ? TabletChrome.Text : TabletChrome.Muted), NotifyPanelShapeToggle.Tabs[i]);
        }
        y = shapeRowMax.Y + 8f * scale;

        // Uniform pill rows: every notification is a rounded card of the SAME fixed height
        // (actor line + 2 wrapped text lines, NotifyRows.RowHeight) stacked from the top — a
        // long notification wraps onto the next line (clamped with an ellipsis) instead of
        // stretching the row or spilling out of the panel. The pill background separates each
        // notification visually; the hover wash brightens it (all rows, since the click routing
        // treats DM rows specially). Each row's rect is recorded for the click routing: a DM
        // row (Peer set) opens that conversation in the tablet's Messages app; rows without a
        // peer are inert.
        var textLh = ImGui.GetTextLineHeight();
        var rowH = NotifyRows.RowHeight(textLh, scale);
        var rowGap = NotifyRows.RowGap(scale);
        var pillPad = 8f * scale;                       // inset between the panel edge and the pill
        var textWidth = (max.X - min.X) - pad * 2f - pillPad * 2f;
        var shown = Math.Min(4, items.Length);
        _rowMins.Clear();
        _rowMaxs.Clear();
        if (shown == 0)
        {
            dl.AddText(new Vector2(min.X + pad, y), mutedCol, "No notifications");
            return;
        }
        var pillFill = Col(ImGui.ColorConvertFloat4ToU32(TabletChrome.Track));
        var pillHover = Col(ImGui.ColorConvertFloat4ToU32(TabletChrome.RowHover));
        var pillStroke = Col(ImGui.ColorConvertFloat4ToU32(TabletChrome.OutlineFor().Hairline));
        for (var i = 0; i < shown; i++)
        {
            var n = items[i];
            var rowMin = new Vector2(min.X + pillPad, y);
            var rowMax = new Vector2(max.X - pillPad, y + rowH);
            _rowMins.Add(rowMin);
            _rowMaxs.Add(rowMax);
            var rowHovered = ImGui.IsMouseHoveringRect(rowMin, rowMax);
            dl.AddRectFilled(rowMin, rowMax, rowHovered ? pillHover : pillFill, 8f * scale, ImDrawFlags.RoundCornersAll);
            dl.AddRect(rowMin, rowMax, pillStroke, 8f * scale, ImDrawFlags.RoundCornersAll, 1f * scale);
            var textX = rowMin.X + pillPad;
            // The actor line is a single line, clamped with an ellipsis when too long.
            var actor = NotifyRows.WrapClamped(n.Actor, textWidth, w => ImGui.CalcTextSize(w).X, 1);
            dl.AddText(new Vector2(textX, y + 5f * scale), textCol, actor);
            // The body wraps to at most two lines and clamps with an ellipsis.
            var body = NotifyRows.WrapClamped(n.Text, textWidth, w => ImGui.CalcTextSize(w).X, NotifyRows.MaxTextLines);
            dl.AddText(new Vector2(textX, y + 5f * scale + textLh + 1f * scale), mutedCol, body);
            y += rowH + rowGap;
        }
    }

    /// <summary>
    /// Draws the profile-picture bubble: a circular, cover-cropped textured image when
    /// <see cref="ProfileAvatar.Texture"/> has the user's picture, otherwise a Track disc with
    /// the display name's initial (theme tokens only). The avatar bytes are cached in the plugin
    /// config folder; the worker is pumped here so the upload happens on the framework thread.
    /// </summary>
    private static void DrawProfileBubble(ImDrawListPtr dl, Vector2 avMin, Vector2 avMax, float scale, float alpha)
    {
        var d = avMax.X - avMin.X;
        var centre = (avMin + avMax) * 0.5f;
        var A = (uint)(int)Math.Clamp(alpha * 255f, 0f, 255f) << 24;
        uint Col(uint rgb) => (rgb & 0x00FFFFFFu) | A;

        ProfileAvatar.Pump();
        ProfileAvatar.EnsureLoaded();
        var tex = ProfileAvatar.Texture;
        if (tex is not null && tex.Width > 0 && tex.Height > 0)
        {
            // Cover-fit crop to a square so the circle is always filled.
            var aspect = (float)tex.Width / tex.Height;
            var u0 = 0f; var u1 = 1f; var v0 = 0f; var v1 = 1f;
            if (aspect > 1f) { u0 = (1f - 1f / aspect) * 0.5f; u1 = 1f - u0; }
            else if (aspect < 1f) { v0 = (1f - aspect) * 0.5f; v1 = 1f - v0; }
            dl.AddImageRounded(tex.Handle, avMin, avMax, new Vector2(u0, v0), new Vector2(u1, v1),
                (0x00FFFFFFu | A), d * 0.5f);
        }
        else
        {
            var disc = Col(ImGui.ColorConvertFloat4ToU32(TabletChrome.Track));
            dl.AddCircleFilled(centre, d * 0.5f, disc);
            var initial = ProfileAvatarCache.Initial(ProfileAvatar.DisplayName);
            var iw = ImGui.CalcTextSize(initial).X;
            var lh = ImGui.GetTextLineHeight();
            dl.AddText(centre - new Vector2(iw * 0.5f, lh * 0.5f), Col(ImGui.ColorConvertFloat4ToU32(TabletChrome.Text)), initial);
        }
        dl.AddCircle(centre, d * 0.5f, Col(ImGui.ColorConvertFloat4ToU32(TabletChrome.OutlineFor().Hairline)), 0, 1f * scale);
    }
}

/// <summary>
/// Notifications chip: reflects the signed-in user's recent notifications pushed in from the app
/// (list of 4 most recent). Clicking it toggles a panel that slides out from the screen's right
/// edge (~1/4 screen width, full height) with an eased slide and fade.
/// </summary>
internal sealed class NotificationsProvider : IStatusProvider
{
    public static readonly NotificationsProvider Instance = new();
    private readonly List<NotificationItem> _items = new();

    /// <summary>Guards <see cref="_items"/>/<see cref="_parked"/>/<see cref="AlertsEnabled"/>:
    /// the HTTP bridge's worker threads push notifications (<c>/notify</c> -> Set, and a DM
    /// arrival -> Add) while the draw thread reads the list every frame, so the list must never
    /// be mutated under a draw. Every mutation and every read takes this lock; the draw-side
    /// readers use <see cref="Snapshot"/> so they iterate a private copy and never hold the lock
    /// across ImGui.</summary>
    private readonly object _gate = new();

    /// <summary>A copy of the current rows for the draw thread (newest first).</summary>
    public NotificationItem[] Snapshot()
    {
        lock (_gate) return _items.ToArray();
    }

    /// <summary>Read-only view: callers that iterate must take <see cref="Snapshot"/> first
    /// (a live list can be replaced by the bridge thread mid-iteration). Kept for the cheap
    /// single-element reads (e.g. the row click looking up one index).</summary>
    public IReadOnlyList<NotificationItem> Items
    {
        get { lock (_gate) return _items.ToArray(); }
    }
    public bool BubbleOpen { get; set; }

    /// <summary>
    /// True while a left click belongs to the open slide-out panel and must be swallowed — set
    /// by <see cref="StatusBar.Draw"/>'s click routing (Security/NotifyPanelHit.cs) when the
    /// click landed on the panel's rect. The shell and the app's click handlers read it to skip
    /// their own click behaviour for that click (the shell's "outside the app window closes the
    /// app" strip, the app's InvisibleButtons and the drawer/drag/profile-card backdrop checks),
    /// so clicking the panel can never close or disturb the app underneath. It is latched for
    /// the two frames of the click (press and release) and cleared on the first frame with no
    /// click, so a handler that runs later in the same press frame (the status bar's own
    /// routing) still sees it.
    /// </summary>
    public bool ClicksSwallowedThisFrame { get; set; }

    /// <summary>
    /// <see cref="ClicksSwallowedThisFrame"/> for the shell's handlers, which run one frame
    /// behind the bar's routing: true only while a swallowed click is still live (the frame
    /// after the press, and the release frame), false once the button is up again — so a live
    /// hover with no click never reads the flag as "swallowed".
    /// </summary>
    public bool ClickSwallowHeld => ClicksSwallowedThisFrame && (ImGui.IsMouseDown(ImGuiMouseButton.Left) || ImGui.IsMouseReleased(ImGuiMouseButton.Left));

    /// <summary>
    /// Direct geometry hit test for the panel's rect, for the shell's strip check: the panel is
    /// drawn AFTER the shell's handlers run, so its own frame-accurate hit test would always be
    /// one frame late for a click that lands on the panel's left/right edges (the "outside the
    /// app window" strip). The shell tests the panel rect with the current mouse instead —
    /// no lag. True only when the panel is on screen (BubbleOpen and slid in) and the point is
    /// inside its rect.
    /// </summary>
    public bool MouseOnPanel(Vector2 mouse)
        => BubbleOpen && _panelSlidIn && _panelMin != default && NotifyPanelHit.InRect(mouse, _panelMin, _panelMax);

    /// <summary>
    /// True when a point must NOT reach the shell's "click outside the app window closes the
    /// app" rule (Security/NotifyPanelHit.cs -> IsSafeFromOutsideClose): the notifications CHIP
    /// (always — it sits in the status bar, above the app card) and the notifications panel's
    /// DOCKED rect while the panel is open (BubbleOpen). The docked rect is deterministic
    /// (full screen height, right edge, the panel's rest geometry), so the shell's close test
    /// is correct even on the frames the panel is still sliding in and the animated rect is
    /// off-screen/stale — no frame-order dependence. Every other strip click still closes the
    /// app as before; with the panel closed nothing is excluded.
    /// </summary>
    public bool OutsideCloseSafe(Vector2 mouse)
        => NotifyPanelHit.IsSafeFromOutsideClose(BubbleOpen, mouse, _dockedMin, _dockedMax,
            _chipMin, _chipMax, _hasChip, _hasToggle, _toggleMin, _toggleMax)
           // The overflow popup (Security/HeaderOverflow.cs): its rect while it is on screen is a
           // safe zone too — a popup row click is the bar's (swallowed), and the popup's own
           // outside-dismiss click must never also fire the shell's close-the-app strip.
           || (_hasOverflowPopup && NotifyPanelHit.InRect(mouse, _overflowPopupMin, _overflowPopupMax))
           // The ✕ close pill sits in the status bar ABOVE the app card — inside the shell's
           // "click outside the app window closes the app" strip. Its click closes the WINDOW
           // (TabletOpen false); without this safe zone the same click would ALSO fire the
           // shell's CloseApp (closing the open app back to home). One click, one action.
           || (_hasClosePill && NotifyPanelHit.InRect(mouse, _closePillMin, _closePillMax));

    private bool _panelSlidIn;
    private Vector2 _panelMin, _panelMax;
    /// <summary>The panel's "Alerts" switch rect, published by StatusBar each frame it is laid
    /// out (the provider hands it to OutsideCloseSafe so a switch click is never a close-strip
    /// click). Cleared when the panel is off screen.</summary>
    private Vector2 _toggleMin, _toggleMax;
    private bool _hasToggle;

    /// <summary>The overflow popup's rect and on-screen flag, published by StatusBar.Draw each
    /// frame the popup is laid out (Security/HeaderOverflow.cs). Consumed by
    /// <see cref="OutsideCloseSafe"/> and <see cref="MouseOnOverflow"/> — the shell's strip-close
    /// and drag guards treat a popup click as the bar's, never the strip's. Cleared when the
    /// popup is not on screen so a stale rect never guards a strip click.</summary>
    private Vector2 _overflowPopupMin, _overflowPopupMax;
    private bool _hasOverflowPopup;

    /// <summary>The ✕ close pill's rect and on-screen flag, published by StatusBar.Draw each
    /// frame it is laid out (the same one-frame-behind convention as the notifications chip's
    /// rect). Consumed by <see cref="OutsideCloseSafe"/> so a click on the close pill — which
    /// sits in the status bar above the app card, inside the shell's close-the-app strip — is
    /// never ALSO a CloseApp. Left at its last layout when the bar is not drawn (the same
    /// convention as the chip rect): no bar draw means no close-the-app strip to collide with.</summary>
    private Vector2 _closePillMin, _closePillMax;
    private bool _hasClosePill;

    /// <summary>Publishes this frame's ✕ close pill rect (or clears it with hasPill=false).</summary>
    public void SetClosePillRect(Vector2 min, Vector2 max, bool hasPill)
    {
        _closePillMin = min;
        _closePillMax = max;
        _hasClosePill = hasPill;
    }

    /// <summary>Publishes this frame's overflow popup rect (or clears it with visible=false
    /// when the popup is not on screen).</summary>
    public void SetOverflowPopupRect(Vector2 min, Vector2 max, bool visible)
    {
        _overflowPopupMin = min;
        _overflowPopupMax = max;
        _hasOverflowPopup = visible;
    }

    /// <summary>Direct geometry hit test for the overflow popup, for the shell's strip check
    /// (the same lag-free rule as <see cref="MouseOnPanel"/>): true only while the popup is on
    /// screen and the point lies inside its rect.</summary>
    public bool MouseOnOverflow(Vector2 mouse)
        => _hasOverflowPopup && NotifyPanelHit.InRect(mouse, _overflowPopupMin, _overflowPopupMax);

    /// <summary>Publishes this frame's "Alerts" switch rect (or clears it with hasToggle=false
    /// when the panel is not on screen).</summary>
    public void SetToggleRect(Vector2 min, Vector2 max, bool hasToggle)
    {
        _toggleMin = min;
        _toggleMax = max;
        _hasToggle = hasToggle;
    }
    /// <summary>The panel's DOCKED rect and the notifications chip rect, published by
    /// StatusBar.Draw each frame for <see cref="OutsideCloseSafe"/>.</summary>
    private Vector2 _dockedMin, _dockedMax, _chipMin, _chipMax;
    private bool _hasChip;

    /// <summary>The panel's on-screen flag and its laid-out rect, published by StatusBar.Draw so
    /// the shell's frame-accurate hit test needs neither the bar's internals nor a second frame
    /// of lag. Cleared when the panel is not on screen (the rect stays at its last layout).</summary>
    public void SetPanelSlidIn(bool slidIn) => _panelSlidIn = slidIn;

    /// <summary>Publishes this frame's panel rect (<see cref="MouseOnPanel"/> uses it).</summary>
    public void SetPanelRect(Vector2 min, Vector2 max)
    {
        _panelMin = min;
        _panelMax = max;
    }

    /// <summary>Publishes the panel's docked (rest) rect (<see cref="OutsideCloseSafe"/>).</summary>
    public void SetDockedPanelRect(Vector2 min, Vector2 max)
    {
        _dockedMin = min;
        _dockedMax = max;
    }

    /// <summary>Publishes the notifications chip's rect (<see cref="OutsideCloseSafe"/>).</summary>
    public void SetChipRect(Vector2 min, Vector2 max, bool hasChip)
    {
        _chipMin = min;
        _chipMax = max;
        _hasChip = hasChip;
    }

    public void Set(IEnumerable<NotificationItem> items)
    {
        // While alerts are muted a new push is parked, not shown (the panel history stays as it
        // was); the parked rows join the feed when alerts come back on.
        lock (_gate)
        {
            if (!NotifyAlerts.AdmitsNew(AlertsEnabled))
            {
                foreach (var item in items)
                    if (_parked.Count < 4) _parked.Add(item);
                return;
            }
            _items.Clear();
            _items.AddRange(items.Take(4));
        }
    }

    /// <summary>Prepends one notification (newest first), keeping at most 4 — used by the tablet
    /// messenger so a new-message popup doesn't wipe the app-pushed notifications.</summary>
    public void Add(NotificationItem item)
    {
        lock (_gate)
        {
            if (!NotifyAlerts.AdmitsNew(AlertsEnabled))
            {
                if (_parked.Count < 4) _parked.Add(item);
                return;
            }
            _items.Insert(0, item);
            while (_items.Count > 4)
                _items.RemoveAt(_items.Count - 1);
        }
    }

    /// <summary>The panel's "Alerts" switch (NotifyAlerts.Label), persisted as
    /// <c>Configuration.NotificationsEnabled</c>. Off: the chip drops its count badge and newly
    /// pushed items are parked (NotifyAlerts.AdmitsNew) until alerts come back on; the panel
    /// still opens, and the already-visible history stays browsable.</summary>
    public bool AlertsEnabled { get; set; } = NotifyAlerts.DefaultEnabled;

    /// <summary>Items pushed while alerts were off: kept aside (not lost) and revealed in order
    /// — oldest first, ahead of anything newer — when alerts are switched back on.</summary>
    private readonly List<NotificationItem> _parked = new();

    /// <summary>Raised after the panel's "Alerts" switch flips (the panel's own click path),
    /// with the new value. The shell (TabletPanel) writes it to
    /// <c>Configuration.NotificationsEnabled</c> and saves — the bar itself has no config.</summary>
    public event Action<bool>? AlertsChanged;

    /// <summary>Applies a switch flip: turning alerts back on reveals the parked items.</summary>
    public void SetAlertsEnabled(bool enabled)
    {
        var changed = AlertsEnabled != enabled;
        lock (_gate)
        {
            AlertsEnabled = enabled;
            if (enabled && _parked.Count > 0)
            {
                var revived = _parked.ToArray();
                _parked.Clear();
                for (var i = revived.Length - 1; i >= 0; i--)
                    Add(revived[i]);
            }
        }
        if (changed) AlertsChanged?.Invoke(enabled);
    }

    /// <summary>Flips the panel's "Alerts" switch (the switch click handler).</summary>
    public void ToggleAlerts() => SetAlertsEnabled(!AlertsEnabled);

    public IEnumerable<StatusItem> GetItems()
    {
        int count;
        lock (_gate) count = _items.Count;
        yield return new StatusItem
        {
            Id = "notifications",
            Glyph = "",
            Label = NotifyAlerts.ChipLabel(AlertsEnabled, count),
            OnClick = () => BubbleOpen = !BubbleOpen,
        };
    }
}

/// <summary>One row in the notifications panel. <see cref="Peer"/> is set only on DM rows: the
/// row click opens that conversation in the tablet's Messages app (null = inert row).</summary>
internal sealed record NotificationItem(string Actor, string Text, string? Peer = null);

/// <summary>Mod-updates state: count of mods with an available update, pushed in by the app/bridge.
/// (No longer shown as a chip; kept for the Penumbra "update available" filter.)</summary>
internal sealed class ModUpdatesProvider : IStatusProvider
{
    public static readonly ModUpdatesProvider Instance = new();
    public int Count { get; set; }

    private readonly HashSet<string> _ids = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Replaces the set of mods that have an update (directory or name keys).</summary>
    public void SetMods(IEnumerable<string> ids)
    {
        _ids.Clear();
        foreach (var id in ids)
        {
            var key = id.Trim();
            if (key.Length > 0)
                _ids.Add(key);
        }
    }

    public bool HasUpdate(string? directory, string? name)
    {
        if (_ids.Count == 0) return false;
        if (!string.IsNullOrEmpty(directory) && (_ids.Contains(directory!) || _ids.Contains(System.IO.Path.GetFileName(directory.TrimEnd('/', '\\')))))
            return true;
        return !string.IsNullOrEmpty(name) && _ids.Contains(name!);
    }

    public IEnumerable<StatusItem> GetItems()
    {
        yield break;
    }
}
