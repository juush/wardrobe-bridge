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

    /// <summary>Raised when the centred "minimize" pill is pressed: the tablet window minimises.</summary>
    public event Action? MinimizeRequested;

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

    /// <summary>24-hour clock when true (default), 12-hour with AM/PM when false.</summary>
    public static bool Use24Hour { get; set; } = true;

    /// <summary>Name of the app currently open in the tablet, drawn in the centre pill
    /// (lowercased). Empty/null falls back to "minimize" (the home screen).</summary>
    public static string? AppLabel { get; set; }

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

        // Left: time pill.
        var now = DateTime.Now;
        var time = Security.MiniDevice.FormatClock(now, Use24Hour);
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

        // Click semantics (user spec): while an app is open the pill acts as the HOME button —
        // clicking it (anywhere, including the "×" zone) closes the app. On the home screen the
        // pill reads "minimize" and clicking minimizes the tablet window. The separate "×" chip
        // is therefore redundant and not drawn.
        // Static bar: the bar's position, offsets and pill heights never change with app state;
        // the centre pill's LABEL reflects the open app (falling back to "minimize" on home) and
        // stays exactly centred as its width follows the text.
        var hasApp = !string.IsNullOrWhiteSpace(AppLabel);
        var miniLabel = hasApp ? AppLabel!.ToLowerInvariant() : "minimize";
        var miniTw = ImGui.CalcTextSize(miniLabel).X;
        var miniH = 25f * scale;
        var miniW = miniTw + 14f * scale;
        var miniMin = new Vector2(pos.X + (width - miniW) * 0.5f, pos.Y + (h - miniH) * 0.5f);
        var miniMax = miniMin + new Vector2(miniW, miniH);
        ImGui.SetCursorScreenPos(miniMin);
        ImGui.InvisibleButton("##status-minimize", new Vector2(miniW, miniH));
        var miniHovered = ImGui.IsItemHovered();
        var miniPressed = ImGui.IsItemClicked(ImGuiMouseButton.Left);

        dl.AddRectFilled(miniMin, miniMax, ImGui.ColorConvertFloat4ToU32(miniHovered ? TabletChrome.RowHover : TabletChrome.WithAlpha(TabletChrome.Surface, 0.72f)), miniH * 0.5f);
        dl.AddRect(miniMin, miniMax, ImGui.ColorConvertFloat4ToU32(TabletChrome.OutlineFor().Stroke), miniH * 0.5f, ImDrawFlags.RoundCornersAll, 1f * scale);
        dl.AddText(new Vector2(miniMin.X + (miniW - miniTw) * 0.5f, miniMin.Y + (miniH - ImGui.GetTextLineHeight()) * 0.5f),
            ImGui.ColorConvertFloat4ToU32(TabletChrome.Text), miniLabel);
        if (miniPressed)
        {
            if (hasApp)
                CloseAppRequested?.Invoke();
            else
                MinimizeRequested?.Invoke();
        }

        // Right: chips from providers, laid out right-to-left.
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

        var x = pos.X + width - 6f * scale;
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

        // Notifications panel: SLIDES OUT from the RIGHT EDGE of the device screen (replaces the
        // old speech bubble under the chip): eases its X from just off-screen to docked, spanning
        // the full screen height and ~1/4 of the screen width. Drawn on the foreground draw list
        // so it paints above child-window content; clipped to the device screen bounds.
        var target = NotificationsProvider.Instance.BubbleOpen ? 1f : 0f;
        var dt = ImGui.GetIO().DeltaTime;
        if (_bubbleT < target) _bubbleT = Math.Min(target, _bubbleT + dt / 0.38f);
        else if (_bubbleT > target) _bubbleT = Math.Max(target, _bubbleT - dt / 0.38f);
        var panelVisible = _bubbleT > 0.001f && haveChip;
        // Export the visibility for the shell's frame-accurate geometry hit test (MouseOnPanel).
        NotificationsProvider.Instance.SetPanelSlidIn(panelVisible);
        if (panelVisible)
        {
            var bubbleDl = ImGui.GetForegroundDrawList();
            if (hasBounds) bubbleDl.PushClipRect(boundsMin, boundsMax, true);
            DrawNotificationsPanel(bubbleDl, chipMin, chipMax, width, scale, _bubbleT, boundsMin, boundsMax, hasBounds);
            if (hasBounds) bubbleDl.PopClipRect();
        }

        // Click routing for the panel (pure, tested: Security/NotifyPanelHit.cs). The panel is a
        // foreground-draw-list overlay with NO ImGui window, so without an explicit hit test every
        // click on it fell through to the tablet shell (its "outside the app window" strip called
        // CloseApp) and to the app's widgets underneath. The decision is resolved here — the
        // shell draws the app content BEFORE this bar — and broadcast on the provider, which the
        // shell and the app/drawer handlers consult (ClickSwallowHeld / MouseOnPanel).
        var notify = NotificationsProvider.Instance;
        var mousePos = ImGui.GetIO().MousePos;
        var clickTarget = NotifyPanelHit.Resolve(
            panelOpen: notify.BubbleOpen,
            panelVisible: panelVisible,
            hasPanelRect: panelVisible, // the rect was only laid out by a visible panel
            mousePos, chipMin, chipMax, haveChip,
            _bubbleMin, _bubbleMax);

        // Swallow: a click on the OPEN panel belongs to the panel alone — it dismisses the panel
        // and must reach nothing underneath (no CloseApp, no app widget, no drag, no profile
        // card backdrop dismiss). The flag is re-latched on every left-click frame (the press
        // frame sets it and the release frame keeps/sets it again, because the release frame's
        // IsMouseClicked is what the shell's handlers check); a frame with no click clears it.
        if (ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            notify.ClicksSwallowedThisFrame = NotifyPanelHit.SwallowsClick(clickTarget);
            if (clickTarget == NotifyPanelHit.Target.Panel)
                notify.BubbleOpen = false; // swallowed + dismisses the panel
            else if (clickTarget == NotifyPanelHit.Target.Outside)
                notify.BubbleOpen = false; // the panel's dismiss-on-outside-click, unchanged
            // Target.Chip: the chip's own InvisibleButton already toggled BubbleOpen above.
        }
        else if (ImGui.IsMouseDown(ImGuiMouseButton.Left) && !NotifyPanelHit.SwallowsClick(clickTarget))
        {
            // A held button that is not on the panel (the next reader is a handler later this
            // frame): never left claiming the swallow.
            notify.ClicksSwallowedThisFrame = false;
        }
    }

    private float _bubbleT;
    private Vector2 _bubbleMin, _bubbleMax;

    /// <summary>True when the point lies on the panel (kept name; also used by the shell).</summary>
    private bool InBubble(Vector2 p)
    {
        return p.X >= _bubbleMin.X && p.X <= _bubbleMax.X && p.Y >= _bubbleMin.Y && p.Y <= _bubbleMax.Y;
    }

    private void DrawNotificationsPanel(ImDrawListPtr dl, Vector2 chipMin, Vector2 chipMax, float width, float scale, float t, Vector2 boundsMin, Vector2 boundsMax, bool hasBounds)
    {
        var eased = 1f - (1f - t) * (1f - t);
        // Slow fade-in curve: the panel only reaches full opacity near the end of the slide.
        var alpha = t * t;
        var items = NotificationsProvider.Instance.Items;

        // Slide-out panel geometry: ~1/4 of the screen width, FULL screen height, docked to the
        // screen's right edge. The X eases from just off the right edge to the docked position;
        // Y is fixed. House rule: no behaviour changes beyond the requested redesign — the same
        // notification rows render, same dismiss rules, same toggle.
        var screenW = hasBounds ? boundsMax.X - boundsMin.X : width;
        var screenH = hasBounds ? boundsMax.Y - boundsMin.Y : 300f * scale;
        var panelW = MathF.Max(180f * scale, screenW * 0.25f);
        var restMinX = boundsMax.X - panelW - 6f * scale;
        var offMinX = boundsMax.X + 2f;
        var minX = offMinX + (restMinX - offMinX) * eased;
        var min = new Vector2(minX, boundsMin.Y);
        var max = new Vector2(boundsMax.X, boundsMax.Y);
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

        // Header: small title so the panel reads as a menu, then the notification rows.
        var textCol = Col(ImGui.ColorConvertFloat4ToU32(TabletChrome.Text));
        var mutedCol = Col(ImGui.ColorConvertFloat4ToU32(TabletChrome.Muted));
        var pad = 12f * scale;
        var y = min.Y + 10f * scale;
        dl.AddText(new Vector2(min.X + pad, y), mutedCol, "Notifications");
        y += ImGui.GetTextLineHeight() + 8f * scale;

        // Rows spaced comfortably across the panel's full height (fixed 4-row capacity as before).
        var rowH = MathF.Max(30f * scale, (max.Y - y - 10f * scale) / 4f);
        var shown = Math.Min(4, items.Count);
        if (shown == 0)
        {
            dl.AddText(new Vector2(min.X + pad, y), mutedCol, "No notifications");
            return;
        }
        for (var i = 0; i < shown; i++)
        {
            var n = items[i];
            dl.AddText(new Vector2(min.X + pad, y), textCol, n.Actor);
            dl.AddText(new Vector2(min.X + pad, y + 14f * scale), mutedCol, n.Text);
            y += rowH;
        }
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

    public IReadOnlyList<NotificationItem> Items => _items;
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

    private bool _panelSlidIn;
    private Vector2 _panelMin, _panelMax;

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

    public void Set(IEnumerable<NotificationItem> items)
    {
        _items.Clear();
        _items.AddRange(items.Take(4));
    }

    /// <summary>Prepends one notification (newest first), keeping at most 4 — used by the tablet
    /// messenger so a new-message popup doesn't wipe the app-pushed notifications.</summary>
    public void Add(NotificationItem item)
    {
        _items.Insert(0, item);
        while (_items.Count > 4)
            _items.RemoveAt(_items.Count - 1);
    }

    public IEnumerable<StatusItem> GetItems()
    {
        yield return new StatusItem
        {
            Id = "notifications",
            Glyph = "",
            Label = _items.Count.ToString(),
            OnClick = () => BubbleOpen = !BubbleOpen,
        };
    }
}

internal sealed record NotificationItem(string Actor, string Text);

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
