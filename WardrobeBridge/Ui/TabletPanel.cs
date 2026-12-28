using Dalamud.Bindings.ImGui;
using Dalamud.Plugin.Services;
using System.Numerics;
using PenumbraGroupType = Penumbra.Api.Enums.GroupType;

namespace WardrobeBridge.Ui;

/// <summary>
/// In-game tablet: a tablet-styled window with the Mods browser.
/// Talks to Penumbra through the same wrappers the HTTP bridge uses, so no HTTP hop.
/// </summary>
public sealed class TabletPanel : IUiPanel
{
    private readonly Penumbra _penumbra;
    private readonly ModFolders _folders;
    private readonly ModMeta _meta;
    private readonly Configuration _config;
    private readonly IPluginLog _log;

    private static readonly string[] ImageExtensions = { ".png", ".jpg", ".jpeg", ".webp" };

    private ModEntry[]? _mods;
    private DateTime _fetchedAt = DateTime.MinValue;
    private string _search = string.Empty;
    private string? _selectedDir;

    private sealed record ModEntry(string Directory, string Name, bool Enabled, string? Author, string? Version, string? Folder);

    public string Id => "wardrobe-tablet";

    public TabletPanel(Penumbra penumbra, ModFolders folders, ModMeta meta, Configuration config, IPluginLog log)
    {
        _penumbra = penumbra;
        _folders = folders;
        _meta = meta;
        _config = config;
        _log = log;
    }

    public void Toggle() => _config.TabletOpen = !_config.TabletOpen;

    public void Draw()
    {
        if (!_config.TabletOpen)
            return;

        var scale = MathF.Max(0.75f, ImGui.GetFontSize() / 18f);
        var size = new Vector2(TabletChrome.BaseWidth * scale, TabletChrome.BaseHeight * scale);

        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(0f, 0f));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, TabletChrome.Radius * scale);
        ImGui.PushStyleColor(ImGuiCol.WindowBg, new Vector4(0f, 0f, 0f, 0f));
        var flags = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoMove;
        ImGui.SetNextWindowSize(size, ImGuiCond.Always);
        if (ImGui.Begin("Wardrobe Tablet", flags))
        {
            ImGui.PopStyleColor();
            ImGui.PopStyleVar(2);

            TabletChrome.PushStyle();
            TabletChrome.BeginScreen("tablet-screen", size, out _, out var contentSize);
            if (_selectedDir is null)
                DrawModList(contentSize, scale);
            else
                DrawModDetail(contentSize, scale);
            TabletChrome.EndScreen();

            TabletChrome.PopStyle();
        }
        else
        {
            ImGui.PopStyleColor();
            ImGui.PopStyleVar(2);
        }
        ImGui.End();
    }

    private void DrawHeader(string title, bool back, float scale)
    {
        var dl = ImGui.GetWindowDrawList();
        var p = ImGui.GetCursorScreenPos();
        var w = ImGui.GetContentRegionAvail().X;
        var h = TabletChrome.HeaderHeight * scale;

        ImGui.PushStyleColor(ImGuiCol.Text, ImGui.ColorConvertFloat4ToU32(TabletChrome.Text));
        if (back)
        {
            if (ImGui.InvisibleButton("##back", new Vector2(36f * scale, h)))
                _selectedDir = null;
            if (ImGui.IsItemHovered())
                dl.AddRectFilled(p, p + new Vector2(36f * scale, h), ImGui.ColorConvertFloat4ToU32(TabletChrome.RowHover), 10f);
            dl.AddText(new Vector2(p.X + 10f * scale, p.Y + h * 0.5f - ImGui.GetTextLineHeight() * 0.5f), ImGui.ColorConvertFloat4ToU32(TabletChrome.Text), "<");
            ImGui.SameLine(0f, 4f);
        }
        ImGui.TextUnformatted(title);

        // Close button on the right.
        var closeW = 36f * scale;
        ImGui.SameLine(w - closeW);
        var closeP = ImGui.GetCursorScreenPos();
        if (ImGui.InvisibleButton("##close", new Vector2(closeW, h)))
            _config.TabletOpen = false;
        if (ImGui.IsItemHovered())
            dl.AddRectFilled(closeP, closeP + new Vector2(closeW, h), ImGui.ColorConvertFloat4ToU32(TabletChrome.RowHover), 10f);
        dl.AddText(new Vector2(closeP.X + 12f * scale, closeP.Y + h * 0.5f - ImGui.GetTextLineHeight() * 0.5f), ImGui.ColorConvertFloat4ToU32(TabletChrome.Muted), "x");
        ImGui.PopStyleColor();

        dl.AddLine(new Vector2(p.X, p.Y + h), new Vector2(p.X + w, p.Y + h), ImGui.ColorConvertFloat4ToU32(TabletChrome.RowHover), 1f);
        ImGui.SetCursorScreenPos(new Vector2(p.X, p.Y + h + 8f * scale));
    }

    private void RefreshIfStale()
    {
        if (_mods is not null && (DateTime.UtcNow - _fetchedAt) < TimeSpan.FromSeconds(30))
            return;

        try
        {
            var collection = _penumbra.ActiveCollection(_config.Collection);
            var states = collection is { } c ? _penumbra.ModStates(c.Id) : new Dictionary<string, (bool, int)>();
            var list = new List<ModEntry>();
            foreach (var kv in _penumbra.ModList())
            {
                var dir = kv.Key;
                var enabled = states.TryGetValue(dir, out var s) && s.Item1;
                var meta = _meta.Get(dir);
                list.Add(new ModEntry(dir, kv.Value, enabled, meta.Author, meta.Version, _folders.FolderOf(dir)));
            }
            list.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
            _mods = list.ToArray();
            _fetchedAt = DateTime.UtcNow;
        }
        catch (Exception e)
        {
            _log.Warning(e, "WardrobeBridge: tablet refresh failed");
        }
    }

    private void DrawModList(Vector2 contentSize, float scale)
    {
        RefreshIfStale();
        DrawHeader("Mods", back: false, scale);

        // Search box.
        ImGui.SetNextItemWidth(contentSize.X);
        ImGui.InputTextWithHint("##search", "Search mods...", ref _search, 128);

        var mods = _mods ?? Array.Empty<ModEntry>();
        var query = _search.Trim();
        var filtered = mods.Where(m =>
            query.Length == 0 ||
            m.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            m.Directory.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();

        if (filtered.Length == 0)
        {
            ImGui.Spacing();
            ImGui.PushStyleColor(ImGuiCol.Text, ImGui.ColorConvertFloat4ToU32(TabletChrome.Muted));
            ImGui.TextUnformatted(_mods is null ? "Loading mods..." : "No mods match.");
            ImGui.PopStyleColor();
            return;
        }

        var rowH = 44f * scale;
        var scrollH = contentSize.Y - (ImGui.GetCursorScreenPos().Y - ImGui.GetWindowPos().Y) - 16f * scale;
        if (scrollH < 40f) scrollH = 40f;
        if (ImGui.BeginChild("##mods-scroll", new Vector2(0f, scrollH), false))
        {
            var first = Math.Max(0, (int)(ImGui.GetScrollY() / rowH) - 2);
            var last = Math.Min(filtered.Length - 1, first + (int)(ImGui.GetWindowHeight() / rowH) + 6);
            if (first > 0)
                ImGui.Dummy(new Vector2(0f, first * rowH));
            for (var i = first; i <= last; i++)
                DrawModRow(filtered[i], rowH, scale, i);
            if (last < filtered.Length - 1)
                ImGui.Dummy(new Vector2(0f, (filtered.Length - 1 - last) * rowH));
        }
        ImGui.EndChild();
    }

    private void DrawModRow(ModEntry mod, float rowH, float scale, int index)
    {
        var dl = ImGui.GetWindowDrawList();
        var p = ImGui.GetCursorScreenPos();
        var w = ImGui.GetContentRegionAvail().X;

        var toggleW = 24f * 1.75f;
        var rowW = w - toggleW - 18f * scale;
        var clicked = ImGui.InvisibleButton($"##row-{index}", new Vector2(rowW, rowH));
        var hovered = ImGui.IsItemHovered();
        if (hovered)
            dl.AddRectFilled(p, p + new Vector2(w, rowH), ImGui.ColorConvertFloat4ToU32(TabletChrome.RowHover), 10f);
        if (clicked)
        {
            _selectedDir = mod.Directory;
            return;
        }

        // Thumbnail placeholder: accent-tinted rounded square with the first letter.
        var thumb = rowH - 12f * scale;
        var tp = p + new Vector2(8f * scale, 6f * scale);
        dl.AddRectFilled(tp, tp + new Vector2(thumb, thumb), ImGui.ColorConvertFloat4ToU32(TabletChrome.AccentDim), 8f);
        var letter = string.IsNullOrEmpty(mod.Name) ? "?" : mod.Name[..1].ToUpperInvariant();
        var ts = ImGui.CalcTextSize(letter);
        dl.AddText(tp + new Vector2((thumb - ts.X) * 0.5f, (thumb - ts.Y) * 0.5f), ImGui.ColorConvertFloat4ToU32(TabletChrome.Accent), letter);

        var textX = tp.X + thumb + 10f * scale;
        var nameY = p.Y + 7f * scale;
        dl.AddText(new Vector2(textX, nameY), ImGui.ColorConvertFloat4ToU32(mod.Enabled ? TabletChrome.Text : TabletChrome.Muted), mod.Name);

        var sub = string.Join("  ·  ", new[] { mod.Author, mod.Version, mod.Folder }.Where(s => !string.IsNullOrWhiteSpace(s)));
        if (sub.Length > 0)
            dl.AddText(new Vector2(textX, nameY + ImGui.GetTextLineHeight() + 2f), ImGui.ColorConvertFloat4ToU32(TabletChrome.Muted), sub);

        // Enable switch on the right.
        ImGui.SetCursorScreenPos(new Vector2(p.X + rowW + 8f * scale, p.Y + (rowH - 24f) * 0.5f));
        if (TabletChrome.Toggle($"##en-{index}", mod.Enabled))
        {
            var collection = _penumbra.ActiveCollection(_config.Collection);
            if (collection is { } c)
            {
                _penumbra.SetEnabled(c.Id, mod.Directory, !mod.Enabled);
                _mods = _mods?.Select(m => m.Directory == mod.Directory ? m with { Enabled = !m.Enabled } : m).ToArray();
            }
        }
        ImGui.SetCursorScreenPos(new Vector2(p.X, p.Y + rowH));
    }

    private void DrawModDetail(Vector2 contentSize, float scale)
    {
        var dir = _selectedDir!;
        var mod = _mods?.FirstOrDefault(m => m.Directory == dir)
                  ?? new ModEntry(dir, dir, false, null, null, _folders.FolderOf(dir));

        DrawHeader(mod.Name, back: true, scale);

        ImGui.PushStyleColor(ImGuiCol.Text, ImGui.ColorConvertFloat4ToU32(TabletChrome.Muted));
        var sub = string.Join("  ·  ", new[] { mod.Author, mod.Version, mod.Folder }.Where(s => !string.IsNullOrWhiteSpace(s)));
        if (sub.Length > 0)
            ImGui.TextWrapped(sub);
        ImGui.PopStyleColor();

        var collection = _penumbra.ActiveCollection(_config.Collection);
        if (collection is { } c)
        {
            if (TabletChrome.Toggle("##detail-enabled", mod.Enabled))
            {
                _penumbra.SetEnabled(c.Id, mod.Directory, !mod.Enabled);
                _mods = _mods?.Select(m => m.Directory == mod.Directory ? m with { Enabled = !m.Enabled } : m).ToArray();
            }
            ImGui.SameLine();
            ImGui.TextUnformatted(mod.Enabled ? "Enabled" : "Disabled");

            ImGui.Separator();

            var available = _penumbra.AvailableSettings(mod.Directory);
            var current = _penumbra.CurrentSettings(c.Id, mod.Directory);
            foreach (var (group, value) in available)
            {
                ImGui.TextUnformatted(group);
                var options = value.Options;
                var selected = current.TryGetValue(group, out var sel) ? sel : new List<string>();
                if (value.Type == PenumbraGroupType.Single)
                {
                    for (var i = 0; i < options.Length; i++)
                    {
                        var chosen = selected.Contains(options[i]);
                        if (ImGui.RadioButton($"{options[i]}##{group}-{i}", chosen) && !chosen)
                        {
                            _penumbra.SetModSetting(c.Id, mod.Directory, group, options[i]);
                            current[group] = new List<string> { options[i] };
                        }
                    }
                }
                else
                {
                    for (var i = 0; i < options.Length; i++)
                    {
                        var chosen = selected.Contains(options[i]);
                        if (ImGui.Checkbox($"{options[i]}##{group}-{i}", ref chosen))
                        {
                            var next = selected.ToList();
                            if (chosen) next.Add(options[i]); else next.Remove(options[i]);
                            _penumbra.SetModSettings(c.Id, mod.Directory, group, next);
                            current[group] = next;
                            selected = next;
                        }
                    }
                }
                ImGui.Spacing();
            }
            if (available.Count == 0)
            {
                ImGui.PushStyleColor(ImGuiCol.Text, ImGui.ColorConvertFloat4ToU32(TabletChrome.Muted));
                ImGui.TextUnformatted("No options for this mod.");
                ImGui.PopStyleColor();
            }
        }
    }
}
