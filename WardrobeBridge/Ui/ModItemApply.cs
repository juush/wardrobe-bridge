using Dalamud.Bindings.ImGui;
using System.Numerics;
using WardrobeBridge.Security;
using PenumbraGroupType = Penumbra.Api.Enums.GroupType;

namespace WardrobeBridge.Ui;

/// <summary>
/// The "Changed Items" block of the tablet/phone mod drawer: pick a vanilla item the mod
/// changes, hit Apply, and the plugin configures the mod so the character wears that item's
/// look from it (every affecting option group set to the option that produces the item, and
/// the mod enabled when it is off in the active collection).
///
/// Shares <see cref="ItemOptionService"/> with the desktop app's GET /mods/item-options and
/// POST /mods/item-options/apply, so both frontends behave identically. Drawn inside the
/// TablemPanel drawer (after the options list); the item picker follows the drawer's pill
/// styling (TabletChrome.Surface / RowHover / Accent). No toasts: the result is an inline
/// line under the Apply button, and reduced motion just skips the hover fade (there is none —
/// state changes are snaps per the drawer's ReducedMotion rule).
/// </summary>
internal sealed class ModItemApply
{
    private readonly ItemOptionService _service;

    public ModItemApply(ItemOptionService service)
    {
        _service = service;
    }

    // Drawer-scoped widget state, reset when the drawer shows a different mod.
    private string? _modDir;
    private bool _pickerOpen;
    private string? _selectedItem;
    private string? _result;      // inline result line (null = none)
    private bool _resultOk;

    /// <summary>Forget the widget state (drawer closed or another mod opened).</summary>
    public void ResetFor(string? modDirectory)
    {
        if (string.Equals(_modDir, modDirectory, StringComparison.Ordinal))
            return;
        _modDir = modDirectory;
        _pickerOpen = false;
        _selectedItem = null;
        _result = null;
        _resultOk = false;
    }

    /// <summary>
    /// Draw the Changed Items block: the item dropdown, the Apply button directly under it,
    /// and the inline result line. <paramref name="collectionId"/> is the resolved collection
    /// the drawer already works in; <paramref name="enabled"/> the mod's state there.
    /// Returns the item name that was applied this frame (so the drawer can refresh its
    /// per-mod state), or null.
    /// </summary>
    public string? Draw(string modDirectory, Guid collectionId, bool enabled, float scale, string? modName = null)
    {
        ResetFor(modDirectory);

        var payload = _service.Describe(modDirectory, modName ?? modDirectory, collectionId, enabled);
        if (payload.Items.Length == 0)
            return null;

        // Items the mapping has option data for are listed first and marked; an item with an
        // empty groups array still appears (honest: Apply then only enables the mod and says so).
        var items = payload.Items;
        if (_selectedItem is null || !items.Any(i => i.Name == _selectedItem))
            _selectedItem = items[0].Name;

        ImGui.Spacing();
        ImGui.PushStyleColor(ImGuiCol.Text, ImGui.ColorConvertFloat4ToU32(TabletChrome.Accent));
        ImGui.TextUnformatted("Changed Items");
        ImGui.PopStyleColor();

        // Compact item picker: a pill trigger (the selected item name + caret) toggling a
        // list of the mod's changed items below it. Rows are full-width buttons in the
        // drawer's hover style; the marked ones (with option data) use the accent text.
        DrawPicker(items, scale);

        // The Apply button sits directly UNDER the dropdown: apply the mod with the selected
        // vanilla changed item's look on the character.
        var applyH = 26f * scale;
        var label = $"Apply {(_selectedItem is { Length: > 0 } s ? Shorten(s, 28) : "item")} to character";
        var w = ImGui.GetContentRegionAvail().X;
        var clicked = ImGui.InvisibleButton($"##item-apply-{modDirectory}", new Vector2(w, applyH));
        var dl = ImGui.GetWindowDrawList();
        var min = ImGui.GetItemRectMin();
        var hovered = ImGui.IsItemHovered();
        var bg = hovered ? TabletChrome.Accent : TabletChrome.AccentDim;
        dl.AddRectFilled(min, min + new Vector2(w, applyH), ImGui.ColorConvertFloat4ToU32(bg), 8f * scale);
        dl.AddText(new Vector2(min.X + 10f * scale, min.Y + (applyH - ImGui.GetTextLineHeight()) * 0.5f),
            ImGui.ColorConvertFloat4ToU32(TabletChrome.Body), label);

        if (clicked && _selectedItem is { Length: > 0 } chosen)
        {
            var result = _service.Apply(modDirectory, collectionId, chosen, enabled);
            _resultOk = result.Ok && result.Applied.Count > 0;
            _result = Describe(result);
            return chosen;
        }

        if (_result is not null)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, ImGui.ColorConvertFloat4ToU32(_resultOk ? TabletChrome.Green : TabletChrome.Muted));
            ImGui.TextWrapped(_result);
            ImGui.PopStyleColor();
        }
        return null;
    }

    private void DrawPicker(ItemOptionsPayload.Item[] items, float scale)
    {
        var w = ImGui.GetContentRegionAvail().X;
        var h = 24f * scale;
        var p = ImGui.GetCursorScreenPos();
        var opened = _pickerOpen;
        if (ImGui.InvisibleButton($"##item-picker-{_modDir}", new Vector2(w, h)))
            _pickerOpen = !_pickerOpen;
        var hoveredPick = ImGui.IsItemHovered();

        var dl = ImGui.GetWindowDrawList();
        dl.AddRectFilled(p, p + new Vector2(w, h), ImGui.ColorConvertFloat4ToU32(hoveredPick ? TabletChrome.RowHover : TabletChrome.Surface), 8f * scale);
        var shown = _selectedItem is { Length: > 0 } s ? Shorten(s, 34) : "Select an item";
        dl.AddText(new Vector2(p.X + 9f * scale, p.Y + (h - ImGui.GetTextLineHeight()) * 0.5f),
            ImGui.ColorConvertFloat4ToU32(TabletChrome.Text), shown);
        dl.AddText(new Vector2(p.X + w - 16f * scale, p.Y + (h - ImGui.GetTextLineHeight()) * 0.5f),
            ImGui.ColorConvertFloat4ToU32(TabletChrome.Muted), opened ? "^" : "v");

        if (!_pickerOpen)
            return;

        // Open list under the trigger (bounded: at most 8 rows visible, the rest scroll — the
        // drawer is a few hundred pixels tall). Rows are simple full-width buttons.
        var listH = MathF.Min(items.Length, 8) * 20f * scale;
        var start = ImGui.GetCursorScreenPos();
        if (ImGui.BeginChild($"##item-picker-list-{_modDir}", new Vector2(w, listH), false, ImGuiWindowFlags.NoScrollbar))
        {
            foreach (var item in items)
            {
                var hasData = item.Groups.Count > 0;
                var selected = item.Name == _selectedItem;
                if (ImGui.Selectable($"##item-row-{item.Name}", selected, 0, new Vector2(w, 20f * scale)))
                {
                    _selectedItem = item.Name;
                    _pickerOpen = false;
                }
                var rowMin = ImGui.GetItemRectMin();
                var rowDl = ImGui.GetWindowDrawList();
                rowDl.AddText(new Vector2(rowMin.X + 6f * scale, rowMin.Y + (20f * scale - ImGui.GetTextLineHeight()) * 0.5f),
                    ImGui.ColorConvertFloat4ToU32(selected || hasData ? TabletChrome.Accent : TabletChrome.Text),
                    Shorten(item.Name, 40) + (hasData ? string.Empty : "  (no option data)"));
            }
        }
        ImGui.EndChild();
        _ = start;
    }

    /// <summary>The inline result line: item first, the group→option pairs as detail, plus the
    /// enable step (mirrors the desktop card's wording).</summary>
    private static string Describe(ApplyResult r)
    {
        if (!r.Ok && r.Applied.Count == 0)
        {
            return $"Enabled the mod for {r.Item}, but could not pick its option: no option data for this item. " +
                   "Pick the option under Options.";
        }
        var pairs = string.Join(", ", r.Applied.Select(p => $"{p.Group} → {p.Option}"));
        var enableStep = r.WasEnabled ? "already enabled" : "enabled in this collection";
        return $"Applied {r.Item} ({pairs}) — {enableStep}.";
    }

    private static string Shorten(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";
}
