using Dalamud.Bindings.ImGui;
using System.Numerics;
using WardrobeBridge.Security;

namespace WardrobeBridge.Ui;

/// <summary>
/// "What's new" card: a small floating window shown once per plugin version, the first time the
/// plugin loads after an update. It lists the running version's highlights (plus a muted line or
/// two about recent Wardrobe desktop-app changes) and closes on "Got it", the X, or ESC — all
/// three write the seen version to the config so it never nags again for that version.
///
/// The changelog copy is the static <see cref="Entries"/> table below: a new release is a
/// one-place edit at the top of this file. The version compared against the config comes from
/// the assembly (never a hardcoded string), and the plain logic lives in
/// <see cref="WhatsNew"/> so the tests can cover it without the game.
/// </summary>
internal sealed class WhatsNewScreen : IUiPanel
{
    /// <summary>A single bullet: a short highlight title and its one-line description.</summary>
    private sealed record Item(string Title, string Desc);

    /// <summary>One release's what's-new card. <see cref="Version"/> is the normalised assembly
    /// version ("0.1.58", see <see cref="WhatsNew.CurrentVersion"/>) and must match the plugin's
    /// &lt;Version&gt; so the card knows which release is running.</summary>
    private sealed record Entry(string Version, string Date, IReadOnlyList<Item> Items);

    /// <summary>Changelog content, newest first (a summary of CHANGELOG.md; keep the claims
    /// accurate). Only the entry matching the running assembly version is ever drawn.</summary>
    private static readonly Entry[] Entries =
    {
        new(
            Version: "0.1.59",
            Date: "2027-01-01",
            Items: new[]
            {
                new Item("New app: Radio",
                    "Listen to the desktop app's Pyre Radio station in game — now playing line, play/pause and volume; the Settings switch turns it off."),
                new Item("Mini-phone when minimized",
                    "Minimizing tucks the window into a tiny phone with your wallpaper and the time; tap to restore, drag to move it."),
                new Item("Feed pictures fixed",
                    "Post avatars show on AetherLens/Kupo cards, and WebP pictures that stayed blank now display."),
                new Item("Card crops match the app",
                    "In-game post cards show the same chosen section the app's uploader cropped; opening a post shows the full picture."),
                new Item("Sharper app windows",
                    "The window outline draws again, post pop-ups are readable on glass themes, and phone app windows gained side room."),
            }),
        new(
            Version: "0.1.58",
            Date: "2026-12-31",
            Items: new[]
            {
                new Item("Plain-text tells",
                    "Messages you send arrive as the words you typed, readable by anyone — long texts split into numbered parts."),
                new Item("Messages arrive smoothly",
                    "New messages auto-scroll and slide up into place with a soft fade."),
                new Item("Uniform pills",
                    "\"< Messages\", \"Pop out\", \"Messages\" and \"+\" share one size and style."),
                new Item("Kupo! rebuilt",
                    "Cleaner top bar with a sliding underline, non-uniform tab labels and a docked compose bar."),
                new Item("Emoji that render",
                    "Hearts, stars, sparkles and friends draw correctly even without the desktop app running."),
                new Item("\"minimize\" status pill",
                    "One tap on the top bar tucks the tablet window away."),
            }),
    };

    /// <summary>Recent Wardrobe (desktop app) changes shown as a muted footnote; the app's own
    /// changelog carries the detail, so these stay short.</summary>
    private static readonly string[] AppUpdates =
    {
        "Image posts keep the full picture; commissions sections, store follows and spam guards on Studio.",
        "Live updates consolidated onto one connection with gentler throttling.",
    };

    private const float BaseWidth = 480f;
    private const float BaseHeight = 520f;
    private const float BaseScale = 1.3f;
    private const float FadeSeconds = 0.15f;
    private const string WindowId = "Atelier — what's new##wardrobe-whatsnew";

    private readonly Configuration _config;
    private readonly Action _save;
    private readonly Entry? _entry;
    private readonly string? _currentVersion;

    private double _shownAt = -1.0;

    /// <summary>Marker for the layout list's full-width divider row (drawn with AddLine at
    /// render time, never as text).</summary>
    private const string SeparatorMarker = "\u0000";

    /// <summary>One measured body row: a wrapped text block at a y offset from the body top.
    /// The rows are laid out once per card (the wrapping needs ImGui's text measure, and the
    /// card shows for a handful of seconds) so the per-frame loop is draw calls only.
    /// <c>SeparatorMarker</c> as the text means the row is the divider rule.</summary>
    private readonly List<(float Y, string Text, Vector4 Color)> _rows = new();
    private float _rowsWidth;
    private float _rowsHeight;
    private bool _rowsLaidOut;

    public string Id => "wardrobe-whats-new";

    /// <summary>
    /// The panel reads the plugin version from <paramref name="assemblyVersion"/> (the Plugin
    /// passes <c>typeof(Plugin).Assembly.GetName().Version</c>; the parameter exists so the
    /// version logic is not hardwired). <paramref name="save"/> persists the config once the
    /// card is dismissed (the Plugin passes its <c>Configuration.Save</c> call — keeping it as a
    /// callback means this panel needs nothing from the plugin entry point beyond the config).
    /// </summary>
    public WhatsNewScreen(Configuration config, Action save, Version? assemblyVersion)
    {
        _config = config;
        _save = save;
        _currentVersion = WhatsNew.CurrentVersion(assemblyVersion);
        _entry = _currentVersion is null ? null : EntryFor(_currentVersion);
    }

    /// <summary>The card content for a version, or null when this release has no copy yet (the
    /// panel then stays hidden rather than showing an empty card).</summary>
    private static Entry? EntryFor(string version)
        => Entries.FirstOrDefault(e => string.Equals(e.Version, version, StringComparison.Ordinal));

    /// <summary>True when the card has content for the running version and that version has not
    /// been acknowledged yet. Cheap: a field read and a string compare, no ImGui work — the
    /// draw path early-outs on this before any window call, so once the card is acknowledged the
    /// panel costs one comparison per frame and nothing else.</summary>
    private bool ShouldShow => _entry is not null && WhatsNew.ShouldShow(_currentVersion, _config.WhatsNewSeenVersion);

    /// <summary>Marks this version as seen and saves the config. Called on every close path
    /// ("Got it", X, ESC) so the card can never pop twice for one release. Also drops the
    /// cached layout/fade so a future version's card starts clean (the scale may have changed).</summary>
    private void Dismiss()
    {
        if (_currentVersion is null)
            return;
        _config.WhatsNewSeenVersion = _currentVersion;
        _rows.Clear();
        _rowsHeight = 0f;
        _rowsWidth = 0f;
        _rowsLaidOut = false;
        _shownAt = -1.0;
        _save();
    }

    public void Draw()
    {
        if (!ShouldShow || _entry is null)
            return;

        var scale = MathF.Max(0.5f, _config.TabletSize / BaseScale);
        var size = new Vector2(BaseWidth * scale, BaseHeight * scale);
        var flags = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoMove
                    | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse | ImGuiWindowFlags.NoNav;

        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, TabletChrome.Radius * scale);
        ImGui.PushStyleColor(ImGuiCol.WindowBg, TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Surface, 0f)));
        ImGui.SetNextWindowSize(size, ImGuiCond.Always);
        var center = ImGui.GetMainViewport().GetCenter();
        ImGui.SetNextWindowPos(center, ImGuiCond.Always, new Vector2(0.5f, 0.5f));
        // The What's New card covers whatever tablet part is under it: publish its rect so the
        // tablet's bezel drag cannot start from a press on the card. The card is centred and
        // sized before Begin, so the rect is computable here (pos - half size .. + half size).
        FloatingWindowRects.Add(center - size * 0.5f, center + size * 0.5f);

        var (baseColors, baseVars) = TabletChrome.StyleDepth();
        var stylePushed = false;
        IDisposable? fontPush = null;
        var windowOpen = false;
        try
        {
            windowOpen = ImGui.Begin(WindowId, flags);
            if (!windowOpen)
                return;

            // Glass card: same palette, font and local outline treatment as the floating chat.
            TabletChrome.PushStyle();
            stylePushed = true;
            fontPush = TabletFont.Push();
            ImGui.SetWindowFontScale(1f);
            var activeFontPx = MathF.Max(1f, ImGui.GetFontSize());
            ImGui.SetWindowFontScale((20f * scale) / activeFontPx);

            var dl = ImGui.GetWindowDrawList();
            var min = ImGui.GetCursorScreenPos();
            var max = min + size;
            var radius = TabletChrome.Radius * scale;
            // Simple ~150 ms fade-in (reduced motion: at most a plain alpha ramp, no movement).
            // The global Settings "Reduced motion" preference snaps the card in at full alpha.
            if (_shownAt < 0.0)
                _shownAt = ImGui.GetTime();
            var alpha = Security.ReducedMotionPolicy.Enabled
                ? 1f
                : Math.Clamp((float)(ImGui.GetTime() - _shownAt) / FadeSeconds, 0f, 1f);
            // Every colour this card paints goes through here: theme token × caller alpha × the
            // card's fade. No literal colours (house rule), no global theme mutation.
            uint Fade(Vector4 c, float fade, float mul = 1f)
                => TabletChrome.GuiColor(TabletChrome.WithAlpha(c, c.W * fade * mul));

            var outline = TabletChrome.OutlineFor();
            dl.AddRectFilled(min, max, Fade(TabletChrome.WithAlpha(TabletChrome.Body, 0.94f), alpha), radius);
            dl.AddRect(min, max, Fade(outline.Hairline, alpha), radius, ImDrawFlags.RoundCornersAll, 3f * scale);
            dl.AddRect(min, max, Fade(outline.Stroke, alpha), radius, ImDrawFlags.RoundCornersAll, 1.5f * scale);

            var pad = 18f * scale;
            var innerX = min.X + pad;
            var innerW = size.X - pad * 2f;
            var y = min.Y + pad;
            var lineH = ImGui.GetTextLineHeight();
            var closeRequested = false;

            // Title row: version header at the left, the release date beside it (both clear of
            // the X chip at the far right).
            var closeSize = ImGui.GetFrameHeight();
            var title = $"what's new in v{_entry.Version}";
            var titleW = ImGui.CalcTextSize(title).X;
            dl.AddText(new Vector2(innerX, y), Fade(TabletChrome.Text, alpha), title);
            dl.AddText(new Vector2(innerX + titleW + 8f * scale, y), Fade(TabletChrome.Muted, alpha), _entry.Date);
            y += lineH + 6f * scale;

            var closePos = new Vector2(max.X - pad - closeSize, min.Y + pad - 2f * scale);
            ImGui.SetCursorScreenPos(closePos);
            if (ImGui.InvisibleButton("##whatsnew-close", new Vector2(closeSize, closeSize)))
                closeRequested = true;
            var closeHovered = ImGui.IsItemHovered();
            if (closeHovered)
                ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            dl.AddRectFilled(closePos, closePos + new Vector2(closeSize, closeSize),
                Fade(TabletChrome.WithAlpha(closeHovered ? TabletChrome.RowHover : TabletChrome.Track, 1f), alpha), 8f * scale);
            dl.AddRect(closePos, closePos + new Vector2(closeSize, closeSize), Fade(outline.Stroke, alpha), 8f * scale, ImDrawFlags.RoundCornersAll, 1.5f * scale);
            dl.AddText(new Vector2(closePos.X + (closeSize - ImGui.CalcTextSize("×").X) * 0.5f, closePos.Y + (closeSize - lineH) * 0.5f),
                Fade(TabletChrome.Text, alpha), "×");

            // The body scrolls (the card is fixed height so it fits over the game); the footer
            // stays docked. A child window gives the body its own clip rect and wheel scrolling.
            var footerH = ImGui.GetFrameHeight() + 10f * scale;
            var bodyH = MathF.Max(1f, max.Y - pad - footerH - y);
            // Lay the rows out once per card (wrapping needs the font measure; doing it per frame
            // would allocate every frame while the card is up). The row colours are stored
            // unfaded — the fade is applied at draw time.
            if (!_rowsLaidOut || MathF.Abs(_rowsWidth - innerW) > 0.5f)
                LayOutRows(innerW, lineH, scale);

            // The child paints its own draw list: every body call takes it fresh, and its
            // coordinates are screen-space so the row offsets below translate to innerX/bodyTop.
            ImGui.PushStyleColor(ImGuiCol.ChildBg, TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Surface, 0f)));
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
            var bodyOpen = false;
            var bodyTop = y;
            try
            {
                ImGui.SetCursorScreenPos(new Vector2(innerX, y));
                bodyOpen = ImGui.BeginChild("##whatsnew-body", new Vector2(innerW, bodyH), false, ImGuiWindowFlags.NoBackground);
                if (bodyOpen)
                {
                    bodyTop = ImGui.GetCursorScreenPos().Y;
                    var bodyDl = ImGui.GetWindowDrawList();
                    foreach (var row in _rows)
                    {
                        if (string.Equals(row.Text, SeparatorMarker, StringComparison.Ordinal))
                            bodyDl.AddLine(new Vector2(innerX, bodyTop + row.Y), new Vector2(innerX + innerW, bodyTop + row.Y), Fade(row.Color, alpha), 1f * scale);
                        else
                            bodyDl.AddText(new Vector2(innerX, bodyTop + row.Y), Fade(row.Color, alpha), row.Text);
                    }
                    // Reserve the measured height so the child's content size (and scroll range)
                    // covers the whole list; the items themselves are drawn on the draw list,
                    // which does not advance the layout cursor.
                    ImGui.Dummy(new Vector2(innerW, MathF.Max(1f, _rowsHeight)));
                }
            }
            finally
            {
                if (bodyOpen)
                    ImGui.EndChild();
                ImGui.PopStyleVar();
                ImGui.PopStyleColor();
            }

            // Footer: one Accent "Got it" pill at the right.
            var pillH = ImGui.GetFrameHeight();
            var pillW = MathF.Max(72f * scale, ImGui.CalcTextSize("Got it").X + 24f * scale);
            var pillPos = new Vector2(max.X - pad - pillW, max.Y - pad - pillH);
            ImGui.SetCursorScreenPos(pillPos);
            var clicked = ImGui.InvisibleButton("##whatsnew-gotit", new Vector2(pillW, pillH));
            var hovered = ImGui.IsItemHovered();
            if (hovered)
                ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            var pillFill = hovered ? TabletChrome.Accent : TabletChrome.WithAlpha(TabletChrome.Accent, 0.82f);
            dl.AddRectFilled(pillPos, pillPos + new Vector2(pillW, pillH), Fade(pillFill, alpha), pillH * 0.5f);
            dl.AddText(new Vector2(pillPos.X + (pillW - ImGui.CalcTextSize("Got it").X) * 0.5f,
                    pillPos.Y + (pillH - lineH) * 0.5f),
                Fade(TabletChrome.Surface, alpha), "Got it");
            if (clicked)
                closeRequested = true;

            if (ImGui.IsKeyPressed(ImGuiKey.Escape))
                closeRequested = true;

            // The X chip and ESC share the "Got it" dismiss path (persist + reset).
            if (closeRequested)
                Dismiss();
        }
        finally
        {
            fontPush?.Dispose();
            if (stylePushed)
                TabletChrome.PopStyle();
            if (windowOpen)
                ImGui.End();
            ImGui.PopStyleColor();
            ImGui.PopStyleVar(2);
            // In the finally (not after it) so an early return — ImGui.Begin returning false on
            // a collapsed/clipped frame — still unwinds any residue to the shared stack.
            TabletChrome.RestoreStyleDepth(baseColors, baseVars, "WhatsNewScreen");
        }
    }

    /// <summary>Measures and wraps the whole card body once (needs the font measure active, so
    /// it runs inside the window after the font/scale are set). Rows are stored as (offset from
    /// the body top, text, theme colour); the render loop only draws them.</summary>
    private void LayOutRows(float width, float lineH, float scale)
    {
        _rows.Clear();
        _rowsWidth = width;
        var cy = 0f;
        if (_entry is not null)
        {
            foreach (var item in _entry.Items)
            {
                _rows.Add((cy, item.Title, TabletChrome.Accent));
                cy += lineH + 2f * scale;
                var desc = WrapText(item.Desc, width, scale);
                _rows.Add((cy, desc, TabletChrome.Text));
                cy += ImGui.CalcTextSize(desc).Y + 9f * scale;
            }

            // Divider row: the layout lists it as a zero-height separator that the render
            // pass draws with AddLine (no glyph dependency); see Draw().
            _rows.Add((cy, SeparatorMarker, TabletChrome.Track));
            cy += 13f * scale;
            _rows.Add((cy, "Recent Wardrobe app updates", TabletChrome.Muted));
            cy += lineH + 4f * scale;
            foreach (var line in AppUpdates)
            {
                var wrapped = "· " + WrapText(line, width, scale);
                _rows.Add((cy, wrapped, TabletChrome.Muted));
                cy += ImGui.CalcTextSize(wrapped).Y + 4f * scale;
            }
        }
        _rowsHeight = MathF.Max(1f, cy);
        _rowsLaidOut = true;
    }

    /// <summary>Wraps <paramref name="text"/> on spaces to <paramref name="width"/> pixels (same
    /// word-by-word measure as Kupo!'s post body). The draw list renders "\n"-separated lines in
    /// one AddText call.</summary>
    private static string WrapText(string text, float width, float scale)
    {
        if (width <= 10f * scale)
            return text;
        var words = text.Split(' ');
        var lines = new List<string>();
        var cur = string.Empty;
        foreach (var w in words)
        {
            var attempt = cur.Length == 0 ? w : cur + " " + w;
            if (ImGui.CalcTextSize(attempt).X <= width || cur.Length == 0)
                cur = attempt;
            else
            {
                lines.Add(cur);
                cur = w;
            }
        }
        if (cur.Length > 0)
            lines.Add(cur);
        return string.Join("\n", lines);
    }
}
