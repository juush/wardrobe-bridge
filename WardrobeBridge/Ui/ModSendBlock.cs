using Dalamud.Bindings.ImGui;
using System.Numerics;
using WardrobeBridge.Security;

namespace WardrobeBridge.Ui;

/// <summary>
/// The "Send to a friend" block of the tablet/phone mod drawer: pick an ONLINE friend and
/// send this mod to them as a single-mod Lucarne transfer
/// (<see cref="MessengerService.ProposeModTransfer"/>).
///
/// Mirrors ModItemApply's drawer styling (Surface trigger, RowHover, Accent) and its inline
/// result line — no toasts, no modal: a send's outcome is one honest line under the button
/// ("Offered to Nyx", "Nyx is offline", "Mod folder has no content files", …). The friend
/// list is the game's own friend list (<see cref="FriendListCache"/>, same source the
/// Messages picker uses); only online friends are offered, because an offline peer's offer
/// times out and leaves a dead pill. Peers must also be paired and unblocked — the gate is
/// the messenger's, and the message it returns says which leg refused.
///
/// The sender side's file index (hash → path) is kept by the messenger so the app can stream
/// the bytes when the friend accepts; this block only initiates.
/// </summary>
internal sealed class ModSendBlock
{
    private readonly MessengerService? _messenger;
    private readonly FriendListService _friends;
    private readonly Func<IReadOnlyList<FriendEntry>>? _friendSource;

    private string? _modDir;
    private bool _pickerOpen;
    private string? _selectedPeer;
    private string? _result;
    private bool _resultOk;

    /// <summary>Friend source override for tests (defaults to the live game friend list).</summary>
    public ModSendBlock(MessengerService? messenger, FriendListService? friends = null, Func<IReadOnlyList<FriendEntry>>? friendSource = null)
    {
        _messenger = messenger;
        _friends = friends ?? new FriendListService();
        _friendSource = friendSource;
    }

    /// <summary>Reset per-mod widget state when the drawer shows a different mod.</summary>
    public void ResetFor(string? modDirectory)
    {
        if (string.Equals(_modDir, modDirectory, StringComparison.Ordinal))
            return;
        _modDir = modDirectory;
        _pickerOpen = false;
        _result = null;
        _resultOk = false;
    }

    private IReadOnlyList<FriendEntry> Friends()
        => _friendSource is not null ? _friendSource() : _friends.Get();

    /// <summary>Draw the block inside the drawer for one mod folder. <paramref name="fallbackName"/>
    /// is the mod-list name the exporter falls back to when meta.json has none.</summary>
    public void Draw(string modDirectory, string? fallbackName, float scale)
    {
        ResetFor(modDirectory);
        var w = ImGui.GetContentRegionAvail().X;

        ImGui.Spacing();
        ImGui.PushStyleColor(ImGuiCol.Text, ImGui.ColorConvertFloat4ToU32(TabletChrome.Accent));
        ImGui.TextUnformatted("Send to a friend");
        ImGui.PopStyleColor();

        // Only online friends are offered: an offline peer's offer times out (60 s) and the
        // sender is left staring at a dead pill; the messenger gates offline peers anyway.
        var online = Friends()
            .Where(f => f.Online)
            .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => f.World, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (online.Count == 0)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, ImGui.ColorConvertFloat4ToU32(TabletChrome.Muted));
            ImGui.TextWrapped("No friends are online right now.");
            ImGui.PopStyleColor();
            return;
        }

        if (_selectedPeer is null || !online.Any(f => string.Equals(f.Key, _selectedPeer, StringComparison.OrdinalIgnoreCase)))
            _selectedPeer = online[0].Key;

        // Compact peer picker: a pill trigger (the selected friend + caret) toggling the
        // online friend list under it.
        DrawPicker(online, w, scale);

        var sendH = 26f * scale;
        var label = $"Send this mod to {Shorten(FriendLabel(online.FirstOrDefault(f => string.Equals(f.Key, _selectedPeer, StringComparison.OrdinalIgnoreCase))), 24)}";
        var min = ImGui.GetCursorScreenPos();
        var clicked = ImGui.InvisibleButton($"##mod-send-{modDirectory}", new Vector2(w, sendH));
        var hovered = ImGui.IsItemHovered();
        var dl = ImGui.GetWindowDrawList();
        var bg = hovered ? TabletChrome.Accent : TabletChrome.AccentDim;
        dl.AddRectFilled(min, min + new Vector2(w, sendH), ImGui.ColorConvertFloat4ToU32(bg), 8f * scale);
        dl.AddText(new Vector2(min.X + 10f * scale, min.Y + (sendH - ImGui.GetTextLineHeight()) * 0.5f),
            ImGui.ColorConvertFloat4ToU32(TabletChrome.Body), label);

        if (clicked && _selectedPeer is { Length: > 0 } peer)
        {
            _result = null;
            _resultOk = false;
            string? reject = null;
            var ok = _messenger is not null && _messenger.ProposeModTransfer(peer, modDirectory, fallbackName, out reject);
            reject ??= "";
            _resultOk = ok;
            var who = FriendLabel(online.FirstOrDefault(f => string.Equals(f.Key, peer, StringComparison.OrdinalIgnoreCase)));
            _result = ok
                ? $"Offered to {who} — waiting for them to accept."
                : ModSendPickerModel.RejectLine(reject, who.Split('@')[0]);
        }

        if (_result is not null)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, ImGui.ColorConvertFloat4ToU32(_resultOk ? TabletChrome.Green : TabletChrome.Muted));
            ImGui.TextWrapped(_result);
            ImGui.PopStyleColor();
        }
    }

    private static string FriendLabel(FriendEntry? e)
        => e is null ? "friend" : $"{e.Name}@{e.World}";

    private static string Shorten(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    private void DrawPicker(IReadOnlyList<FriendEntry> online, float w, float scale)
    {
        var h = 24f * scale;
        var p = ImGui.GetCursorScreenPos();
        var opened = _pickerOpen;
        if (ImGui.InvisibleButton($"##mod-send-picker-{_modDir}", new Vector2(w, h)))
            _pickerOpen = !_pickerOpen;
        var hoveredPick = ImGui.IsItemHovered();

        var dl = ImGui.GetWindowDrawList();
        dl.AddRectFilled(p, p + new Vector2(w, h), ImGui.ColorConvertFloat4ToU32(hoveredPick ? TabletChrome.RowHover : TabletChrome.Surface), 8f * scale);
        var selected = online.FirstOrDefault(f => string.Equals(f.Key, _selectedPeer, StringComparison.OrdinalIgnoreCase));
        dl.AddText(new Vector2(p.X + 9f * scale, p.Y + (h - ImGui.GetTextLineHeight()) * 0.5f),
            ImGui.ColorConvertFloat4ToU32(TabletChrome.Text), Shorten(FriendLabel(selected), 34));
        dl.AddText(new Vector2(p.X + w - 16f * scale, p.Y + (h - ImGui.GetTextLineHeight()) * 0.5f),
            ImGui.ColorConvertFloat4ToU32(TabletChrome.Muted), opened ? "^" : "v");

        if (!_pickerOpen)
            return;

        var listH = MathF.Min(online.Count, 6) * 20f * scale;
        if (ImGui.BeginChild($"##mod-send-list-{_modDir}", new Vector2(w, listH), false, ImGuiWindowFlags.NoScrollbar))
        {
            foreach (var f in online)
            {
                var isSel = string.Equals(f.Key, _selectedPeer, StringComparison.OrdinalIgnoreCase);
                if (ImGui.Selectable($"##mod-send-row-{f.Key}", isSel, 0, new Vector2(w, 20f * scale)))
                {
                    _selectedPeer = f.Key;
                    _pickerOpen = false;
                }
                var rowMin = ImGui.GetItemRectMin();
                var rowDl = ImGui.GetWindowDrawList();
                rowDl.AddText(new Vector2(rowMin.X + 6f * scale, rowMin.Y + (20f * scale - ImGui.GetTextLineHeight()) * 0.5f),
                    ImGui.ColorConvertFloat4ToU32(isSel ? TabletChrome.Accent : TabletChrome.Text), FriendLabel(f));
            }
        }
        ImGui.EndChild();
    }
}
