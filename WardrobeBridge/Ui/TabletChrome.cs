using Dalamud.Bindings.ImGui;

namespace WardrobeBridge.Ui;

/// <summary>
/// Shared visual bits for the tablet look: rounded body with bezel, header, close button.
/// Kept in one place so every screen (list, detail) uses identical chrome.
/// </summary>
internal static class TabletChrome
{
    // Dimensions in unscaled units; the caller scales by the font size so the tablet is readable
    // at any game UI scale (same trick Dalamud windows use).
    public const float BaseWidth = 760f;
    public const float BaseHeight = 520f;
    public const float Bezel = 10f;
    public const float Radius = 18f;
    public const float HeaderHeight = 46f;

    public static readonly System.Numerics.Vector4 Body = new(0.075f, 0.071f, 0.106f, 0.97f);   // #13121b-ish
    public static readonly System.Numerics.Vector4 BezelColor = new(0.02f, 0.02f, 0.03f, 1f);
    public static readonly System.Numerics.Vector4 Text = new(0.94f, 0.93f, 0.97f, 1f);
    public static readonly System.Numerics.Vector4 Muted = new(0.62f, 0.60f, 0.70f, 1f);
    public static readonly System.Numerics.Vector4 Accent = new(0.427f, 0.290f, 1.0f, 1f);      // #6d4aff
    public static readonly System.Numerics.Vector4 AccentDim = new(0.427f, 0.290f, 1.0f, 0.22f);
    public static readonly System.Numerics.Vector4 RowHover = new(0.16f, 0.15f, 0.22f, 1f);
    public static readonly System.Numerics.Vector4 Track = new(0.22f, 0.21f, 0.30f, 1f);
    public static readonly System.Numerics.Vector4 Green = new(0.30f, 0.76f, 0.50f, 1f);

    /// <summary>Push the tablet's ImGui style (rounding, colors, spacing). Pair with PopStyle().</summary>
    public static void PushStyle()
    {
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, Radius);
        ImGui.PushStyleVar(ImGuiStyleVar.ChildRounding, Radius - 4f);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 10f);
        ImGui.PushStyleVar(ImGuiStyleVar.GrabRounding, 10f);
        ImGui.PushStyleVar(ImGuiStyleVar.ScrollbarRounding, 10f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new System.Numerics.Vector2(Bezel + 6f, Bezel + 6f));
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new System.Numerics.Vector2(8f, 8f));
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new System.Numerics.Vector2(10f, 6f));
    }

    public static void PopStyle()
    {
        ImGui.PopStyleVar(8);
    }

    /// <summary>
    /// Draws the tablet body (bezel + screen background + rounded clip) and starts a child for the
    /// screen content. Call inside an ImGui window whose client area is the tablet.
    /// </summary>
    public static void BeginScreen(string id, System.Numerics.Vector2 size, out System.Numerics.Vector2 contentPos, out System.Numerics.Vector2 contentSize)
    {
        var dl = ImGui.GetWindowDrawList();
        var p = ImGui.GetCursorScreenPos();
        dl.AddRectFilled(p, p + size, ImGui.ColorConvertFloat4ToU32(BezelColor), Radius);
        var inner = new System.Numerics.Vector2(Bezel, Bezel);
        dl.AddRectFilled(p + inner, p + size - inner, ImGui.ColorConvertFloat4ToU32(Body), Radius - 6f);

        // Camera dot, like a tablet in portrait.
        dl.AddCircleFilled(new System.Numerics.Vector2(p.X + size.X * 0.5f, p.Y + Bezel * 0.5f), 2.2f, ImGui.ColorConvertFloat4ToU32(new System.Numerics.Vector4(0.25f, 0.25f, 0.32f, 1f)));

        contentPos = p + inner + new System.Numerics.Vector2(10f, 8f);
        contentSize = size - inner * 2f - new System.Numerics.Vector2(20f, 16f);

        ImGui.SetCursorScreenPos(contentPos);
        ImGui.BeginChild(id, contentSize, false, ImGuiWindowFlags.None);
        ImGui.PushStyleColor(ImGuiCol.ChildBg, ImGui.ColorConvertFloat4ToU32(new System.Numerics.Vector4(0, 0, 0, 0)));
    }

    public static void EndScreen()
    {
        ImGui.PopStyleColor();
        ImGui.EndChild();
    }

    /// <summary>
    /// A pill-shaped switch. Returns true when clicked by the user (caller flips the value).
    /// `value` is the current state; callers draw it optimistically.
    /// </summary>
    public static bool Toggle(string id, bool value, float height = 24f)
    {
        var dl = ImGui.GetWindowDrawList();
        var label = (height * 1.75f);
        var pos = ImGui.GetCursorScreenPos();
        var size = new System.Numerics.Vector2(label, height);
        ImGui.InvisibleButton(id, size);
        var hovered = ImGui.IsItemHovered();
        var clicked = ImGui.IsItemClicked();

        var track = value ? Accent : Track;
        if (hovered)
            track = value ? new System.Numerics.Vector4(0.50f, 0.37f, 1f, 1f) : new System.Numerics.Vector4(0.28f, 0.27f, 0.38f, 1f);
        dl.AddRectFilled(pos, pos + size, ImGui.ColorConvertFloat4ToU32(track), height * 0.5f);

        var knobR = height * 0.5f - 3f;
        var knobX = value ? pos.X + size.X - knobR - 3f : pos.X + knobR + 3f;
        dl.AddCircleFilled(new System.Numerics.Vector2(knobX, pos.Y + height * 0.5f), knobR, ImGui.ColorConvertFloat4ToU32(new System.Numerics.Vector4(1, 1, 1, 1)));

        return clicked;
    }
}
