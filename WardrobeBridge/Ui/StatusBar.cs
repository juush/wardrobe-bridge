using Dalamud.Bindings.ImGui;
using System.Numerics;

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

        // Notifications speech bubble: fades in in place, clipped to the tablet screen. Drawn on
        // the foreground draw list so it paints above child-window content (home icons, etc.),
        // which the parent window's own draw list renders underneath.
        var target = NotificationsProvider.Instance.BubbleOpen ? 1f : 0f;
        var dt = ImGui.GetIO().DeltaTime;
        if (_bubbleT < target) _bubbleT = Math.Min(target, _bubbleT + dt / 0.38f);
        else if (_bubbleT > target) _bubbleT = Math.Max(target, _bubbleT - dt / 0.38f);
        if (_bubbleT > 0.001f && haveChip)
        {
            var bubbleDl = ImGui.GetForegroundDrawList();
            if (hasBounds) bubbleDl.PushClipRect(boundsMin, boundsMax, true);
            DrawNotificationsBubble(bubbleDl, chipMin, chipMax, width, scale, _bubbleT, boundsMin, boundsMax, hasBounds);
            if (hasBounds) bubbleDl.PopClipRect();
        }

        // Clicking anywhere outside the open bubble dismisses it; the existing fade-out runs
        // from BubbleOpen = false. The chip itself is excluded so its click still toggles.
        if (NotificationsProvider.Instance.BubbleOpen && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            var mouse = ImGui.GetIO().MousePos;
            var inChip = haveChip && mouse.X >= chipMin.X && mouse.X <= chipMax.X && mouse.Y >= chipMin.Y && mouse.Y <= chipMax.Y;
            var inBubble = (_bubbleT > 0.001f) && InBubble(mouse);
            if (!inChip && !inBubble)
                NotificationsProvider.Instance.BubbleOpen = false;
        }
    }

    private float _bubbleT;
    private Vector2 _bubbleMin, _bubbleMax;
    private Vector2 _bubbleTailMin, _bubbleTailMax;

    /// <summary>True when the point lies on the bubble body or its tail.</summary>
    private bool InBubble(Vector2 p)
    {
        if (p.X >= _bubbleMin.X && p.X <= _bubbleMax.X && p.Y >= _bubbleMin.Y && p.Y <= _bubbleMax.Y)
            return true;
        return p.X >= _bubbleTailMin.X && p.X <= _bubbleTailMax.X && p.Y >= _bubbleTailMin.Y && p.Y <= _bubbleTailMax.Y;
    }

    private void DrawNotificationsBubble(ImDrawListPtr dl, Vector2 chipMin, Vector2 chipMax, float width, float scale, float t, Vector2 boundsMin, Vector2 boundsMax, bool hasBounds)
    {
        var eased = 1f - (1f - t) * (1f - t);
        // Slow fade-in curve: the bubble only reaches full opacity near the end of the slide.
        var alpha = t * t;
        var items = NotificationsProvider.Instance.Items;

        // Fixed bubble size, measured so "user has commented on your status" always fits.
        var sample = "user has commented on your status";
        var bubbleW = MathF.Max(250f * scale, ImGui.CalcTextSize(sample).X + 28f * scale);
        var rowH = 30f * scale;
        var shown = Math.Min(4, items.Count);
        var bubbleH = 4 * rowH + 12f * scale; // fixed height for 4 rows

        // Resting position: tucked under the chip and inside the screen bounds.
        var margin = 10f * scale;
        var finalMaxX = chipMax.X;
        var finalMinY = chipMax.Y + 10f * scale;
        if (hasBounds)
        {
            finalMaxX = MathF.Min(finalMaxX, boundsMax.X - margin);
            finalMinY = MathF.Min(finalMinY, boundsMax.Y - margin - bubbleH);
        }
        var finalMinX = finalMaxX - bubbleW;
        if (hasBounds)
            finalMinX = MathF.Max(finalMinX, boundsMin.X + margin);

        var min = new Vector2(finalMinX, finalMinY);
        var max = new Vector2(min.X + bubbleW, min.Y + bubbleH);
        _bubbleMin = min;
        _bubbleMax = max;

        var A = (uint)(int)Math.Clamp(alpha * 255f, 0f, 255f) << 24;
        uint Col(uint rgb) => (rgb & 0x00FFFFFFu) | A;

        // Shadow, body.
        var bodyCol = Col(ImGui.ColorConvertFloat4ToU32(TabletChrome.Surface));
        dl.AddRectFilled(min + new Vector2(0f, 3f * scale), max + new Vector2(0f, 3f * scale), Col(0x000000), 12f * scale);
        dl.AddRectFilled(min, max, bodyCol, 12f * scale);

        // Speech-bubble tail pointing up at the chip.
        var tailX = max.X - 18f * scale;
        _bubbleTailMin = new Vector2(tailX - 7f * scale, min.Y - 8f * scale);
        _bubbleTailMax = new Vector2(tailX + 7f * scale, min.Y);
        var tail = new[]
        {
            new Vector2(tailX - 7f * scale, min.Y + 1f),
            new Vector2(tailX, min.Y - 8f * scale),
            new Vector2(tailX + 7f * scale, min.Y + 1f),
        };
        dl.AddTriangleFilled(tail[0], tail[1], tail[2], bodyCol);

        var textCol = Col(ImGui.ColorConvertFloat4ToU32(TabletChrome.Text));
        var mutedCol = Col(ImGui.ColorConvertFloat4ToU32(TabletChrome.Muted));
        var y = min.Y + 6f * scale;
        if (shown == 0)
        {
            dl.AddText(new Vector2(min.X + 12f * scale, y), mutedCol, "No notifications");
            return;
        }
        for (var i = 0; i < shown; i++)
        {
            var n = items[i];
            dl.AddText(new Vector2(min.X + 12f * scale, y), textCol, n.Actor);
            dl.AddText(new Vector2(min.X + 12f * scale, y + 14f * scale), mutedCol, n.Text);
            y += rowH;
        }
    }
}

/// <summary>
/// Notifications chip: reflects the signed-in user's recent notifications pushed in from the app
/// (list of 4 most recent). Clicking it toggles a speech-bubble panel that slides down from the
/// chip and fades in.
/// </summary>
internal sealed class NotificationsProvider : IStatusProvider
{
    public static readonly NotificationsProvider Instance = new();
    private readonly List<NotificationItem> _items = new();

    public IReadOnlyList<NotificationItem> Items => _items;
    public bool BubbleOpen { get; set; }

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
