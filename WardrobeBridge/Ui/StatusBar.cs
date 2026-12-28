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

    public StatusBar()
    {
        // Built-in modules. The clock is drawn directly on the left, so it is not a provider.
        _providers.Add(MessagesProvider.Instance);
        _providers.Add(ModUpdatesProvider.Instance);
    }

    public void AddProvider(IStatusProvider provider) => _providers.Add(provider);

    public static float Height(float scale) => 30f * scale;

    public void Draw(Vector2 pos, float width, float scale)
    {
        var dl = ImGui.GetWindowDrawList();
        var h = Height(scale);

        // Left: time pill.
        var time = DateTime.Now.ToString("H:mm");
        var pillH = 20f * scale;
        var pillPad = 10f * scale;
        var tw = ImGui.CalcTextSize(time).X;
        var pillW = tw + pillPad * 2f;
        var pillMin = new Vector2(pos.X + 12f * scale, pos.Y + (h - pillH) * 0.5f);
        var pillMax = pillMin + new Vector2(pillW, pillH);
        dl.AddRectFilled(pillMin, pillMax, ImGui.ColorConvertFloat4ToU32(TabletChrome.Surface), pillH * 0.5f);
        dl.AddText(new Vector2(pillMin.X + pillPad, pillMin.Y + (pillH - ImGui.GetTextLineHeight()) * 0.5f),
            ImGui.ColorConvertFloat4ToU32(TabletChrome.Text), time);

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

        var x = pos.X + width - 12f * scale;
        var chipH = 20f * scale;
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
                if (hovered && !string.IsNullOrEmpty(item.Tooltip))
                    ImGui.SetTooltip(item.Tooltip);
                x -= cw + 6f * scale;
            }
        }
    }
}

/// <summary>Mod-updates chip: count of mods with an available update, pushed in by the app/bridge.</summary>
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
        // Always present, even with nothing to show: the chip reads 0 instead of disappearing.
        yield return new StatusItem { Id = "mod-updates", Glyph = "!", Label = Count.ToString(), Color = TabletChrome.Accent, Badge = Count, Tooltip = "Mod updates available" };
    }
}

/// <summary>
/// Messages inbox placeholder. Nothing feeds it yet (the app will push messages later); expose
/// `Push` so the bridge/HTTP can drop items in without touching the bar.
/// </summary>
internal sealed class MessagesProvider : IStatusProvider
{
    public static readonly MessagesProvider Instance = new();
    private readonly List<string> _messages = new();

    public void Push(string text) => _messages.Add(text);

    public IEnumerable<StatusItem> GetItems()
    {
        // Always present: read 0 when there are no messages.
        yield return new StatusItem
        {
            Id = "messages",
            Glyph = "!",
            Label = _messages.Count.ToString(),
            Badge = _messages.Count,
            Tooltip = "Messages",
            OnClick = () => _messages.Clear(),
        };
    }
}
