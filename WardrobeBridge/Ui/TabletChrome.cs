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
    public const float Bezel = 16f;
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
        foreach (var c in StyleColors(Theme))
            ImGui.PushStyleColor(c.Item1, GuiColor(c.Item2));
    }

    /// <summary>Re-pushes the style colors for the current theme (call after SetTheme mid-frame).</summary>
    public static void PushColors()
    {
        foreach (var c in StyleColors(Theme))
            ImGui.PushStyleColor(c.Item1, GuiColor(c.Item2));
    }

    public static void PopColors() => ImGui.PopStyleColor(StyleColors(Theme).Length);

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
        ImGui.PopStyleColor(StyleColors(Theme).Length);
        ImGui.PopStyleVar(13);
    }

    // Built per call from the *current* Theme — a static array would freeze the colours at class
    // load time (Wardrobe defaults) and widgets would ignore the custom / per-app theme.
    private static (ImGuiCol, System.Numerics.Vector4)[] StyleColors(AppTheme t)
    {
        var text = t.Text;
        var muted = t.Muted;
        var body = t.Body;
        var surface = t.Surface;
        var track = t.Track;
        var rowHover = t.RowHover;
        var accent = t.Accent;
        var accentDim = t.AccentDim;
        return new[]
        {
            (ImGuiCol.Text, text),
            (ImGuiCol.TextDisabled, muted),
            (ImGuiCol.WindowBg, body),
            (ImGuiCol.ChildBg, surface),
            (ImGuiCol.PopupBg, surface),
            (ImGuiCol.Border, track),
            (ImGuiCol.BorderShadow, new System.Numerics.Vector4(0, 0, 0, 0)),
            (ImGuiCol.FrameBg, track),
            (ImGuiCol.FrameBgHovered, rowHover),
            (ImGuiCol.FrameBgActive, accentDim),
            (ImGuiCol.TitleBg, surface),
            (ImGuiCol.TitleBgActive, surface),
            (ImGuiCol.TitleBgCollapsed, surface),
            (ImGuiCol.MenuBarBg, surface),
            (ImGuiCol.ScrollbarBg, new System.Numerics.Vector4(0, 0, 0, 0)),
            (ImGuiCol.ScrollbarGrab, track),
            (ImGuiCol.ScrollbarGrabHovered, rowHover),
            (ImGuiCol.ScrollbarGrabActive, accent),
            (ImGuiCol.CheckMark, accent),
            (ImGuiCol.SliderGrab, accent),
            (ImGuiCol.SliderGrabActive, accent),
            (ImGuiCol.Button, track),
            (ImGuiCol.ButtonHovered, rowHover),
            (ImGuiCol.ButtonActive, accent),
            (ImGuiCol.Header, accentDim),
            (ImGuiCol.HeaderHovered, rowHover),
            (ImGuiCol.HeaderActive, accent),
            (ImGuiCol.Separator, track),
            (ImGuiCol.SeparatorHovered, accent),
            (ImGuiCol.SeparatorActive, accent),
            (ImGuiCol.ResizeGrip, new System.Numerics.Vector4(0, 0, 0, 0)),
            (ImGuiCol.ResizeGripHovered, rowHover),
            (ImGuiCol.ResizeGripActive, accent),
            (ImGuiCol.Tab, track),
            (ImGuiCol.TabHovered, rowHover),
            (ImGuiCol.TextSelectedBg, accentDim),
            (ImGuiCol.TableHeaderBg, surface),
            (ImGuiCol.TableRowBg, new System.Numerics.Vector4(0, 0, 0, 0)),
            (ImGuiCol.TableRowBgAlt, new System.Numerics.Vector4(1, 1, 1, 0.03f)),
            (ImGuiCol.TableBorderLight, track),
            (ImGuiCol.TableBorderStrong, track),
            (ImGuiCol.ModalWindowDimBg, new System.Numerics.Vector4(0, 0, 0, 0.45f)),
        };
    }

    public static uint GuiColor(System.Numerics.Vector4 c) => ImGui.ColorConvertFloat4ToU32(c);

    /// <summary>
    /// Draws the tablet body (bezel + screen background + rounded clip) and starts a child for the
    /// screen content. Call inside an ImGui window whose client area is the tablet.
    /// </summary>
    public static void BeginScreen(string id, System.Numerics.Vector2 size, out System.Numerics.Vector2 contentPos, out System.Numerics.Vector2 contentSize, Dalamud.Interface.Textures.ISharedImmediateTexture? background = null, float bottomInset = 0f, float topInset = 0f, bool tile = false)
    {
        var dl = ImGui.GetWindowDrawList();
        var p = ImGui.GetCursorScreenPos();
        dl.AddRectFilled(p, p + size, ImGui.ColorConvertFloat4ToU32(BezelColor), Radius);
        var inner = new System.Numerics.Vector2(Bezel, Bezel);
        dl.AddRectFilled(p + inner, p + size - inner, ImGui.ColorConvertFloat4ToU32(Body), Radius - 6f);

        var screenMin = p + inner;
        var screenMax = p + size - inner;
        var screenSize = screenMax - screenMin;
        var contentInset = new System.Numerics.Vector2(10f, 8f);
        if (tile)
        {
            // App window: fills the screen as an overlay with a clear gap around it (drawn as a
            // rounded window by the caller), starting below the notification bar. A gap is left
            // at the bottom too so a sliver of wallpaper shows between the app and the tablet
            // edge (the nav bar is drawn on top of that sliver).
            // The caller draws the window rect 3px outside this content rect, so 8 here puts the
            // visible rounded window edge about 5px from the screen edge. The bottom gets a
            // larger margin (28) so the window stays clearly clear of the tablet's bottom edge
            // and the home-button band.
            contentPos = screenMin + new System.Numerics.Vector2(8f, topInset + 8f);
            contentSize = new System.Numerics.Vector2(screenSize.X - 16f, screenSize.Y - topInset - 36f);
        }
        else
        {
            contentPos = screenMin + contentInset + new System.Numerics.Vector2(0f, topInset);
            contentSize = screenSize - contentInset - new System.Numerics.Vector2(contentInset.X, bottomInset + topInset);
        }

        // Wallpaper: cover-fit the image into the screen area, clipped to the rounded screen. It
        // spills a few pixels into the bezel so it looks like it runs under the frame edge.
        if (background is not null)
        {
            var wrap = background.GetWrapOrDefault();
            if (wrap is not null && wrap.Width > 0 && wrap.Height > 0)
            {
                var spill = 5f;
                var wallMin = screenMin - new System.Numerics.Vector2(spill);
                var wallMax = screenMax + new System.Numerics.Vector2(spill);
                var wallSize = wallMax - wallMin;
                var scale = MathF.Max(wallSize.X / wrap.Width, wallSize.Y / wrap.Height);
                var drawSize = new System.Numerics.Vector2(wrap.Width * scale, wrap.Height * scale);
                var drawPos = wallMin + (wallSize - drawSize) * 0.5f;
                dl.PushClipRect(wallMin, wallMax, true);
                dl.AddImageRounded(wrap.Handle, drawPos, drawPos + drawSize, new System.Numerics.Vector2(0, 0), new System.Numerics.Vector2(1, 1), 0xFFFFFFFFu, Radius);
                dl.PopClipRect();
                // Subtle dark veil so text stays readable over bright photos.
                dl.AddRectFilled(wallMin, wallMax, ImGui.ColorConvertFloat4ToU32(new System.Numerics.Vector4(0.075f, 0.071f, 0.106f, 0.55f)), Radius);
            }
        }

        // Camera dot, like a tablet in portrait.
        dl.AddCircleFilled(new System.Numerics.Vector2(p.X + size.X * 0.5f, p.Y + Bezel * 0.5f), 2.2f, ImGui.ColorConvertFloat4ToU32(new System.Numerics.Vector4(0.157f, 0.196f, 0.224f, 1f)));

        // Transparent child background so the wallpaper shows through; the color must be pushed
        // before BeginChild or the child paints its opaque Body background over the wallpaper.
        ImGui.PushStyleColor(ImGuiCol.ChildBg, ImGui.ColorConvertFloat4ToU32(new System.Numerics.Vector4(0, 0, 0, 0)));
        if (tile)
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new System.Numerics.Vector2(8f, 6f));
        _tilePaddingPushed = tile;
        ImGui.SetCursorScreenPos(contentPos);
        // Every app window is a scrollable container (mouse wheel over the app); the home screen
        // is fixed and never scrolls.
        ImGui.BeginChild(id, contentSize, false, tile ? ImGuiWindowFlags.None : ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
    }

    private static bool _tilePaddingPushed;

    public static void EndScreen()
    {
        ImGui.PopStyleColor();
        ImGui.EndChild();
        if (_tilePaddingPushed)
        {
            ImGui.PopStyleVar();
            _tilePaddingPushed = false;
        }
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
            track = value
                ? new System.Numerics.Vector4(
                    MathF.Min(1f, Accent.X * 1.15f),
                    MathF.Min(1f, Accent.Y * 1.15f),
                    MathF.Min(1f, Accent.Z * 1.15f),
                    1f)
                : new System.Numerics.Vector4(
                    RowHover.X, RowHover.Y, RowHover.Z, 1f);
        dl.AddRectFilled(pos, pos + size, ImGui.ColorConvertFloat4ToU32(track), height * 0.5f);

        var knobR = height * 0.5f - 3f;
        var knobX = value ? pos.X + size.X - knobR - 3f : pos.X + knobR + 3f;
        dl.AddCircleFilled(new System.Numerics.Vector2(knobX, pos.Y + height * 0.5f), knobR, ImGui.ColorConvertFloat4ToU32(new System.Numerics.Vector4(1, 1, 1, 1)));

        return clicked;
    }
}
