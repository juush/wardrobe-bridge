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

    // App theme palette (app/globals.css): background #1c2326, primary #283239,
    // secondary #3e4d56, accent #3a7982, text #6ea2aa.
    // These mirror the active AppTheme; SetTheme swaps them when switching apps. The tablet's own
    // field initializers below keep the Wardrobe defaults so callers before any switch see them.
    public static AppTheme Theme { get; private set; } = AppTheme.Wardrobe;
    public static System.Numerics.Vector4 Body => Theme.Body;
    public static System.Numerics.Vector4 BezelColor => Theme.Bezel;
    public static System.Numerics.Vector4 Text => Theme.Text;
    public static System.Numerics.Vector4 Muted => Theme.Muted;
    public static System.Numerics.Vector4 Accent => Theme.Accent;
    public static System.Numerics.Vector4 AccentDim => Theme.AccentDim;
    public static System.Numerics.Vector4 RowHover => Theme.RowHover;
    public static System.Numerics.Vector4 Track => Theme.Track;
    public static System.Numerics.Vector4 Surface => Theme.Surface;
    public static System.Numerics.Vector4 Green { get; } = new(0.30f, 0.76f, 0.50f, 1f);

    /// <summary>Switches the palette used by everything drawn under the tablet (widgets, toggles, rows).</summary>
    public static void SetTheme(AppTheme theme) => Theme = theme;

    /// <summary>Push the tablet's ImGui style (rounding, colors, spacing). Pair with PopStyle().</summary>
    public static void PushStyle()
    {
        PushVars();
        foreach (var c in StyleColors)
            ImGui.PushStyleColor(c.Item1, GuiColor(c.Item2));
    }

    /// <summary>Re-pushes the style colors for the current theme (call after SetTheme mid-frame).</summary>
    public static void PushColors()
    {
        foreach (var c in StyleColors)
            ImGui.PushStyleColor(c.Item1, GuiColor(c.Item2));
    }

    public static void PopColors() => ImGui.PopStyleColor(StyleColors.Length);

    private static void PushVars()
    {
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, Radius);
        ImGui.PushStyleVar(ImGuiStyleVar.ChildRounding, Radius - 4f);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 10f);
        ImGui.PushStyleVar(ImGuiStyleVar.GrabRounding, 10f);
        ImGui.PushStyleVar(ImGuiStyleVar.ScrollbarRounding, 10f);
        ImGui.PushStyleVar(ImGuiStyleVar.PopupRounding, Radius - 4f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new System.Numerics.Vector2(Bezel + 6f, Bezel + 6f));
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new System.Numerics.Vector2(8f, 8f));
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new System.Numerics.Vector2(10f, 6f));
        ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 0f);
        ImGui.PushStyleVar(ImGuiStyleVar.ChildBorderSize, 0f);
        ImGui.PushStyleVar(ImGuiStyleVar.PopupBorderSize, 1f);
        ImGui.PushStyleVar(ImGuiStyleVar.ScrollbarSize, 10f);
    }

    public static void PopStyle()
    {
        ImGui.PopStyleColor(StyleColors.Length);
        ImGui.PopStyleVar(13);
    }

    private static readonly (ImGuiCol, System.Numerics.Vector4)[] StyleColors =
    {
        (ImGuiCol.Text, Text),
        (ImGuiCol.TextDisabled, Muted),
        (ImGuiCol.WindowBg, Body),
        (ImGuiCol.ChildBg, Surface),
        (ImGuiCol.PopupBg, Surface),
        (ImGuiCol.Border, Track),
        (ImGuiCol.BorderShadow, new System.Numerics.Vector4(0, 0, 0, 0)),
        (ImGuiCol.FrameBg, Track),
        (ImGuiCol.FrameBgHovered, RowHover),
        (ImGuiCol.FrameBgActive, AccentDim),
        (ImGuiCol.TitleBg, Surface),
        (ImGuiCol.TitleBgActive, Surface),
        (ImGuiCol.TitleBgCollapsed, Surface),
        (ImGuiCol.MenuBarBg, Surface),
        (ImGuiCol.ScrollbarBg, new System.Numerics.Vector4(0, 0, 0, 0)),
        (ImGuiCol.ScrollbarGrab, Track),
        (ImGuiCol.ScrollbarGrabHovered, RowHover),
        (ImGuiCol.ScrollbarGrabActive, Accent),
        (ImGuiCol.CheckMark, Accent),
        (ImGuiCol.SliderGrab, Accent),
        (ImGuiCol.SliderGrabActive, Accent),
        (ImGuiCol.Button, Track),
        (ImGuiCol.ButtonHovered, RowHover),
        (ImGuiCol.ButtonActive, Accent),
        (ImGuiCol.Header, AccentDim),
        (ImGuiCol.HeaderHovered, RowHover),
        (ImGuiCol.HeaderActive, Accent),
        (ImGuiCol.Separator, Track),
        (ImGuiCol.SeparatorHovered, Accent),
        (ImGuiCol.SeparatorActive, Accent),
        (ImGuiCol.ResizeGrip, new System.Numerics.Vector4(0, 0, 0, 0)),
        (ImGuiCol.ResizeGripHovered, RowHover),
        (ImGuiCol.ResizeGripActive, Accent),
        (ImGuiCol.Tab, Track),
        (ImGuiCol.TabHovered, RowHover),
        (ImGuiCol.TextSelectedBg, AccentDim),
        (ImGuiCol.TableHeaderBg, Surface),
        (ImGuiCol.TableRowBg, new System.Numerics.Vector4(0, 0, 0, 0)),
        (ImGuiCol.TableRowBgAlt, new System.Numerics.Vector4(1, 1, 1, 0.03f)),
        (ImGuiCol.TableBorderLight, Track),
        (ImGuiCol.TableBorderStrong, Track),
        (ImGuiCol.ModalWindowDimBg, new System.Numerics.Vector4(0, 0, 0, 0.45f)),
    };

    public static uint GuiColor(System.Numerics.Vector4 c) => ImGui.ColorConvertFloat4ToU32(c);

    /// <summary>
    /// Draws the tablet body (bezel + screen background + rounded clip) and starts a child for the
    /// screen content. Call inside an ImGui window whose client area is the tablet.
    /// </summary>
    public static void BeginScreen(string id, System.Numerics.Vector2 size, out System.Numerics.Vector2 contentPos, out System.Numerics.Vector2 contentSize, Dalamud.Interface.Textures.ISharedImmediateTexture? background = null, float bottomInset = 0f)
    {
        var dl = ImGui.GetWindowDrawList();
        var p = ImGui.GetCursorScreenPos();
        var uiScale = size.X / BaseWidth;
        dl.AddRectFilled(p, p + size, ImGui.ColorConvertFloat4ToU32(BezelColor), Radius);
        var inner = new System.Numerics.Vector2(Bezel, Bezel);
        // Standard bezel all round, except a pinhole notch at the bottom centre around the home
        // button: there the screen extends down to 1 px from the edge.
        dl.AddRectFilled(p + inner, p + size - inner, ImGui.ColorConvertFloat4ToU32(Body), Radius - 6f);
        var notchW = 176f * uiScale;
        var notchTop = p.Y + size.Y - Bezel - 14f * uiScale;
        var notchMin = new System.Numerics.Vector2(p.X + size.X * 0.5f - notchW * 0.5f, notchTop);
        var notchMax = new System.Numerics.Vector2(p.X + size.X * 0.5f + notchW * 0.5f, p.Y + size.Y - 1f);
        dl.AddRectFilled(notchMin, notchMax, ImGui.ColorConvertFloat4ToU32(Body), 10f * uiScale, ImDrawFlags.RoundCornersBottom);

        var screenMin = p + inner;
        var screenMax = p + size - inner;
        var screenSize = screenMax - screenMin;
        var contentInset = new System.Numerics.Vector2(10f, 8f);
        contentPos = screenMin + contentInset;
        contentSize = screenSize - contentInset - new System.Numerics.Vector2(contentInset.X, bottomInset);

        // Wallpaper: cover-fit the image into the screen area, clipped to the rounded screen.
        if (background is not null)
        {
            var wrap = background.GetWrapOrDefault();
            if (wrap is not null && wrap.Width > 0 && wrap.Height > 0)
            {
                var scale = MathF.Max(contentSize.X / wrap.Width, contentSize.Y / wrap.Height);
                var drawSize = new System.Numerics.Vector2(wrap.Width * scale, wrap.Height * scale);
                var drawPos = contentPos + (contentSize - drawSize) * 0.5f;
                // Clip the oversized cover-fit image to the screen area and round its corners,
                // otherwise it spills past the tablet edges.
                dl.PushClipRect(contentPos, contentPos + contentSize, true);
                dl.AddImageRounded(wrap.Handle, drawPos, drawPos + drawSize, new System.Numerics.Vector2(0, 0), new System.Numerics.Vector2(1, 1), 0xFFFFFFFFu, Radius - 6f);
                dl.PopClipRect();
                // Subtle dark veil so text stays readable over bright photos.
                dl.AddRectFilled(contentPos, contentPos + contentSize, ImGui.ColorConvertFloat4ToU32(new System.Numerics.Vector4(0.075f, 0.071f, 0.106f, 0.55f)), Radius - 6f);
            }
        }

        // Camera dot, like a tablet in portrait.
        dl.AddCircleFilled(new System.Numerics.Vector2(p.X + size.X * 0.5f, p.Y + Bezel * 0.5f), 2.2f, ImGui.ColorConvertFloat4ToU32(new System.Numerics.Vector4(0.157f, 0.196f, 0.224f, 1f)));

        // Transparent child background so the wallpaper shows through; the color must be pushed
        // before BeginChild or the child paints its opaque Body background over the wallpaper.
        ImGui.PushStyleColor(ImGuiCol.ChildBg, ImGui.ColorConvertFloat4ToU32(new System.Numerics.Vector4(0, 0, 0, 0)));
        ImGui.SetCursorScreenPos(contentPos);
        ImGui.BeginChild(id, contentSize, false, ImGuiWindowFlags.None);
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
            track = value ? new System.Numerics.Vector4(0.30f, 0.56f, 0.60f, 1f) : new System.Numerics.Vector4(0.31f, 0.38f, 0.42f, 1f);
        dl.AddRectFilled(pos, pos + size, ImGui.ColorConvertFloat4ToU32(track), height * 0.5f);

        var knobR = height * 0.5f - 3f;
        var knobX = value ? pos.X + size.X - knobR - 3f : pos.X + knobR + 3f;
        dl.AddCircleFilled(new System.Numerics.Vector2(knobX, pos.Y + height * 0.5f), knobR, ImGui.ColorConvertFloat4ToU32(new System.Numerics.Vector4(1, 1, 1, 1)));

        return clicked;
    }
}
