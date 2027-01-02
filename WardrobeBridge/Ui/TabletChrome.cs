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
    // These mirror the active AppTheme; SetTheme swaps them when switching apps. `_theme` is the
    // palette TabletPanel pinned for the current app screen (null = no pin, so a read resolves the
    // shell palette), and `_pinnedShell` records whether the pin is the shell palette so a later
    // AppTheme.Custom push (the app's theme picker, the /notify tablet_theme route) refreshes it.
    private static AppTheme? _theme;
    private static bool _pinnedShell;

    /// <summary>The palette every tablet/shell reader draws with. Before the tablet's first draw —
    /// which is when TabletPanel starts switching per-app palettes — nothing has pinned a palette,
    /// so the getter resolves the shell palette (Custom ?? Wardrobe) on every read: a panel that
    /// draws without the tablet (the floating chat popout, What's New) then honours the desktop
    /// app's pushed theme instead of the Wardrobe defaults. SetTheme pins the palette for the
    /// duration of an app screen (Penumbra violet, AetherLens pink) and the tablet resets to
    /// <see cref="ShellTheme"/> afterwards; a shell pin tracks a Custom push rather than freezing
    /// the palette it was set with.</summary>
    public static AppTheme Theme
        => Security.ThemePick.Resolve(_theme, _pinnedShell, AppTheme.Custom, AppTheme.Wardrobe);

    /// <summary>The shell palette (the desktop app's pushed custom theme, else Wardrobe). The
    /// tablet resets to this after every app screen and the settings drawer; ProfileCard uses it
    /// for the shell-styled card; any reader that wants the shell (not a per-app) palette uses
    /// this directly so it never sees a leftover per-app palette from a frame that threw.</summary>
    public static AppTheme ShellTheme
        => Security.ThemePick.Shell(AppTheme.Custom, AppTheme.Wardrobe);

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

    /// <summary>Switches the palette used by everything drawn under the tablet (widgets, toggles,
    /// rows). Setting the shell palette (see <see cref="ShellTheme"/>) records that, so a later
    /// Custom push replaces it instead of leaving a stale palette pinned.</summary>
    public static void SetTheme(AppTheme theme)
    {
        _theme = theme;
        _pinnedShell = Security.ThemePick.IsShell(theme, AppTheme.Custom, AppTheme.Wardrobe);
    }

    /// <summary>Push the tablet's ImGui style (rounding, colors, spacing). Pair with PopStyle().
    /// The pushed table is remembered so the matching PopStyle() pops exactly what was pushed,
    /// even if the theme changes between the push and the pop.</summary>
    public static void PushStyle()
    {
        PushVars();
        var table = StyleColors(Theme);
        _styleColorDepth.Push(table.Length);
        foreach (var c in table)
            ImGui.PushStyleColor(c.Item1, GuiColor(c.Item2));
    }

    /// <summary>Re-pushes the style colors for the current theme (call after SetTheme mid-frame).</summary>
    public static void PushColors()
    {
        var table = StyleColors(Theme);
        _colorDepth.Push(table.Length);
        foreach (var c in table)
            ImGui.PushStyleColor(c.Item1, GuiColor(c.Item2));
    }

    // Facts of the matching pop's count, recorded at push time: popping with the *current*
    // Theme's length would pop the wrong number of entries when the theme changes mid-frame.
    private static readonly Stack<int> _colorDepth = new();
    private static readonly Stack<int> _styleColorDepth = new();

    /// <summary>Current depth of ImGui's global font stack (ImGuiContext FontStack size).</summary>
    public static unsafe int FontStackDepth()
    {
        var ctx = ImGui.GetCurrentContext();
        return ctx.IsNull ? 0 : ctx.FontStack.Size;
    }

    /// <summary>Undoes any style pushes above a known baseline: warns (naming the caller) and
    /// pops the residue so a stray PushStyleColor/PushStyleVar can never restyle every later
    /// window in the game. Cheap: two counter reads + two comparisons in the normal case.</summary>
    public static void RestoreStyleDepth(int baseColors, int baseVars, string owner)
    {
        var (colors, vars) = StyleDepth();
        var extraColors = colors - baseColors;
        var extraVars = vars - baseVars;
        if (extraColors <= 0 && extraVars <= 0)
            return;
        Plugin.Log.Warning($"Atelier: unbalanced ImGui style pushes after {owner}: {extraColors} colour(s), {extraVars} var(s) — popped");
        if (extraColors > 0)
            ImGui.PopStyleColor(extraColors);
        if (extraVars > 0)
            ImGui.PopStyleVar(extraVars);
    }

    /// <summary>Current depth of ImGui's global style stacks (the ImGuiContext ColorStack /
    /// StyleVarStack sizes — there is no public count getter in the bindings).</summary>
    public static unsafe (int Colors, int Vars) StyleDepth()
    {
        var ctx = ImGui.GetCurrentContext();
        if (ctx.IsNull)
            return (0, 0);
        return (ctx.ColorStack.Size, ctx.StyleVarStack.Size);
    }

    public static void PopColors()
    {
        var n = _colorDepth.Count > 0 ? _colorDepth.Pop() : StyleColors(Theme).Length;
        ImGui.PopStyleColor(n);
    }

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
        var n = _styleColorDepth.Count > 0 ? _styleColorDepth.Pop() : StyleColors(Theme).Length;
        ImGui.PopStyleColor(n);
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

    /// <summary>A copy of <paramref name="c"/> with its alpha replaced. Used by the messenger
    /// glass surfaces (which derive their translucency locally, never from the shared theme).</summary>
    public static System.Numerics.Vector4 WithAlpha(System.Numerics.Vector4 c, float alpha)
        => new(c.X, c.Y, c.Z, System.Math.Clamp(alpha, 0f, 1f));

    /// <summary>A readable card outline: the theme's Track lifted halfway toward Text. Shared by
    /// the floating chat panel and the Kupo! app windows so both hold up over dark and bright
    /// backdrops. Derives the colour at the call site — TabletChrome's own palette is untouched.
    /// Returns the outer dark hairline that keeps the edge visible against bright backdrops.</summary>
    public static (System.Numerics.Vector4 Stroke, System.Numerics.Vector4 Hairline) OutlineFor()
        => OutlineFor(Theme.Track, Theme.Text);

    public static (System.Numerics.Vector4 Stroke, System.Numerics.Vector4 Hairline) OutlineFor(System.Numerics.Vector4 track, System.Numerics.Vector4 text)
    {
        var stroke = new System.Numerics.Vector4(
            track.X + (text.X - track.X) * 0.5f,
            track.Y + (text.Y - track.Y) * 0.5f,
            track.Z + (text.Z - track.Z) * 0.5f,
            0.90f);
        var hairline = new System.Numerics.Vector4(0f, 0f, 0f, 0.40f);
        return (stroke, hairline);
    }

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
        var contentInset = ScreenContentInset;
        if (tile)
        {
            // App window: fills the screen as an overlay with a clear gap around it (drawn as a
            // rounded window by the caller), starting below the notification bar. A gap is left
            // at the bottom too so a sliver of wallpaper shows between the app and the tablet
            // edge (the nav bar is drawn on top of that sliver).
            // Static status bar: the app window shares the home branch's TOP offset so the bar's
            // top edge never moves between home and app-open. HORIZONTAL keeps the wider 12px
            // inset for screen-corner clearance, plus APP_WINDOW_MARGIN — the user wants a
            // visibly smaller card so its themed outline never hugs the screen edges.
            // VERTICAL CENTRING: the card used to hang from just under the status bar with a
            // fixed 37px bottom gap (top-heavy). The STATUS BAR keeps its FIXED home at the
            // screen top (screenMin + ScreenContentInset — identical on the home screen, so the
            // clock/notifications never move when apps open; TabletPanel now draws it there
            // explicitly instead of deriving it from the card rect), and the card is centred
            // EXACTLY in the remaining space: the gap between the bar and the card's top edge
            // equals the gap between the card's bottom edge and the screen bottom. Card size
            // unchanged, so app layouts don't reflow.
            float appMarginX = TabletPanel.NarrowLayout ? 7f : 10f;
            var barStripH = contentInset.Y + topInset;   // fixed bar strip: inset 4 + status bar height
            var availH = System.MathF.Max(60f, screenSize.Y - barStripH);
            var cardH = System.MathF.Max(50f, availH - 27f - 10f);
            var sideGap = System.MathF.Max(0f, (availH - cardH) * 0.5f);
            contentPos = screenMin + new System.Numerics.Vector2(12f + appMarginX, barStripH + sideGap);
            contentSize = new System.Numerics.Vector2(screenSize.X - 24f - 2f * appMarginX, cardH);
        }
        else
        {
            contentPos = screenMin + contentInset + new System.Numerics.Vector2(0f, topInset);
            contentSize = screenSize - contentInset - new System.Numerics.Vector2(contentInset.X, bottomInset + topInset);
        }

        // Wallpaper: cover-fit the image into the screen area, clipped to the rounded screen. It
        // spills a few pixels into the bezel so it looks like it runs under the frame edge.
        _screenMin = screenMin;
        _screenMax = screenMax;
        _screenWallpaper = background;
        DrawWallpaper(dl);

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
        // is fixed and never scrolls. App windows use the shared app-content child
        // (BeginAppContent) for scrolling, so this outer child stays fixed and never scrolls it.
        ImGui.BeginChild(id, contentSize, false, tile ? ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse : ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
    }

    private static bool _tilePaddingPushed;
    private static System.Numerics.Vector2 _screenMin, _screenMax;
    private static Dalamud.Interface.Textures.ISharedImmediateTexture? _screenWallpaper;

    /// <summary>Static-shell inset between the tablet screen's edges and the content/status
    /// bar, in unscaled units: the status bar's top edge and the screen-side origins stay at
    /// this offset in BOTH device shapes and in BOTH states (home / app open), so the bar and
    /// the clock/notifications never move relative to the screen when apps open or close.</summary>
    public static System.Numerics.Vector2 ScreenContentInset => new(10f, 4f);

    /// <summary>Standard padding inside an app window, in unscaled units (same for every app).
    /// Fluid: it grows with the tablet size (6px on the smallest, ~10px at the default size,
    /// 12px on the largest) so small tablets keep more usable content width.</summary>
    public static float AppPaddingX(float scale) => System.Math.Clamp(scale * 8f, 6f, 12f);
    public static float AppPaddingY(float scale) => System.Math.Clamp(scale * 6.5f, 5f, 10f);

    private static bool _appContentOpen;

    /// <summary>
    /// The shared app-window template: every app's own UI is drawn inside this padded, scrollable
    /// content area, so the window chrome, the padding and the scroll behaviour are the same for
    /// all apps. Call after the app window card is drawn, before the app's own draw code, and pair
    /// with <see cref="EndAppContent"/>.
    /// </summary>
    public static void BeginAppContent(string id, System.Numerics.Vector2 windowPos, System.Numerics.Vector2 windowSize, float scale, System.Numerics.Vector2 clipMin, System.Numerics.Vector2 clipMax, out System.Numerics.Vector2 contentPos, out System.Numerics.Vector2 contentSize)
    {
        var padX = AppPaddingX(scale);
        var padY = AppPaddingY(scale);
        ImGui.SetCursorScreenPos(windowPos);
        ImGui.PushStyleColor(ImGuiCol.ChildBg, ImGui.ColorConvertFloat4ToU32(new System.Numerics.Vector4(0, 0, 0, 0)));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new System.Numerics.Vector2(padX, padY));
        ImGui.BeginChild(id, windowSize, false, ImGuiWindowFlags.None);
        // Clip the app's own draw list to the animated window rect: the parent's clip only clips
        // the parent window, not this child, so without this the app stays full-size while its
        // card zooms in/out.
        ImGui.PushClipRect(clipMin, clipMax, true);
        contentPos = windowPos + new System.Numerics.Vector2(padX, padY);
        contentSize = windowSize - new System.Numerics.Vector2(padX * 2f, padY * 2f);
        _appContentOpen = true;
    }

    public static void EndAppContent()
    {
        if (!_appContentOpen)
            return;
        _appContentOpen = false;
        ImGui.PopClipRect();
        ImGui.EndChild();
        ImGui.PopStyleVar();
        ImGui.PopStyleColor();
    }

    /// <summary>Wallpaper + dark veil over the tablet screen, drawn on `dl`.</summary>
    private static void DrawWallpaper(ImDrawListPtr dl)
    {
        if (_screenWallpaper is null)
            return;
        var wrap = _screenWallpaper.GetWrapOrDefault();
        if (wrap is null || wrap.Width <= 0 || wrap.Height <= 0)
            return;
        var spill = 5f;
        var wallMin = _screenMin - new System.Numerics.Vector2(spill);
        var wallMax = _screenMax + new System.Numerics.Vector2(spill);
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

    /// <summary>Redraws the screen backdrop (body fill + wallpaper + veil) clipped to a region,
    /// masking whatever is underneath. Drawn on the foreground list it paints over app content
    /// that reaches the window's square corners.</summary>
    private static void DrawBackdropPatch(ImDrawListPtr dl, System.Numerics.Vector2 clipMin, System.Numerics.Vector2 clipMax)
    {
        dl.PushClipRect(clipMin, clipMax, true);
        dl.AddRectFilled(_screenMin, _screenMax, ImGui.ColorConvertFloat4ToU32(Body), Radius - 6f);
        DrawWallpaper(dl);
        dl.PopClipRect();
    }

    /// <summary>Masks the four square corners of the app window card with the screen backdrop,
    /// so its rounded corners stay clean even though ImGui can only clip content to a rectangle.
    /// The mask only covers the area OUTSIDE the window's rounded shape (the corner square minus
    /// the quarter-circle inside it): masking the whole square painted the backdrop over the
    /// rounded card corners themselves, making the window look square.</summary>
    public static void MaskAppCorners(System.Numerics.Vector2 min, System.Numerics.Vector2 max, float radius)
    {
        if (_screenMax.X <= _screenMin.X || _screenMax.Y <= _screenMin.Y)
            return;
        var fg = ImGui.GetForegroundDrawList();
        var r = MathF.Min(radius, MathF.Min((max.X - min.X) * 0.5f, (max.Y - min.Y) * 0.5f));
        if (r <= 0f)
            return;
        MaskCorner(fg, new System.Numerics.Vector2(min.X, min.Y), r, 1, 1);
        MaskCorner(fg, new System.Numerics.Vector2(max.X, min.Y), r, -1, 1);
        MaskCorner(fg, new System.Numerics.Vector2(min.X, max.Y), r, 1, -1);
        MaskCorner(fg, new System.Numerics.Vector2(max.X, max.Y), r, -1, -1);
    }

    /// <summary>Masks one corner: walks strips along y and fills only the part of the corner
    /// square that lies outside the rounded arc (corner + quadrant).</summary>
    private static void MaskCorner(ImDrawListPtr dl, System.Numerics.Vector2 corner, float r, int sx, int sy)
    {
        // Corner point of the arc's centre, inside the window.
        var cx = corner.X + sx * r;
        var cy = corner.Y + sy * r;
        const int steps = 16;
        for (var i = 0; i < steps; i++)
        {
            var y0 = corner.Y + sy * (r * i / steps);
            var y1 = corner.Y + sy * (r * (i + 1) / steps);
            var ym = corner.Y + sy * (r * (i + 0.5f) / steps);
            var dy = MathF.Abs(ym - cy);
            var dx = MathF.Sqrt(MathF.Max(0f, r * r - dy * dy));
            // Outer edge of the arc at this y (in x), measured from the arc centre.
            var arcX = cx - sx * dx;
            var x0 = MathF.Min(corner.X, arcX);
            var x1 = MathF.Max(corner.X, arcX);
            var lo = new System.Numerics.Vector2(MathF.Min(x0, x1), MathF.Min(y0, y1));
            var hi = new System.Numerics.Vector2(MathF.Max(x0, x1), MathF.Max(y0, y1));
            if (hi.X - lo.X > 0.01f && hi.Y - lo.Y > 0.01f)
            {
                dl.PushClipRect(lo, hi, true);
                dl.AddRectFilled(_screenMin, _screenMax, ImGui.ColorConvertFloat4ToU32(Body), Radius - 6f);
                DrawWallpaper(dl);
                dl.PopClipRect();
            }
        }
    }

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
