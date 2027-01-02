using Dalamud.Bindings.ImGui;
using System.Numerics;

namespace WardrobeBridge.Ui;

/// <summary>
/// The popped-out conversations: each peer floating in the popout registry gets its own small
/// chromeless card, independent of the tablet (one registered IUiPanel). Drawn with the same
/// rounded card, palette and chat view (message list + composer) as the in-tablet Messages app.
/// Any number may float at once (one card per peer); each card remembers its own position and
/// drag state, opens cascaded so fresh cards don't sit exactly on top of each other, and is
/// draggable by its header so it can be parked anywhere over the game.
///
/// Glass treatment is local to this panel: the veil alpha and the outline colours are derived
/// here from the current theme, so nothing global is pushed or changed. The only dismiss control
/// on the header is the "&lt;" pop-in button — popping in returns the conversation to the tablet.
/// </summary>
internal sealed class FloatingChatPanel : IUiPanel
{
    private const float Width = 330f;
    private const float Height = 380f;
    /// <summary>The tablet's 100% design scale; the float scales with the tablet size.</summary>
    private const float BaseScale = 1.3f;

    /// <summary>Body veil alpha for a float: translucent enough to feel like glass over the
    /// game, opaque enough that the message text stays readable (frosted look without a real
    /// blur pass; a true backdrop-grab blur could replace this later). Only the floating cards
    /// use this veil — in-tablet app windows are opaque outlined-solid cards
    /// (TabletPanel's app-window recipe).</summary>
    internal const float VeilAlpha = 0.74f;

    private readonly TabletPanel _tablet;
    // Per-peer card positions (session-only), and the peer whose header is currently dragged.
    private readonly Dictionary<string, Vector2> _pos = new(StringComparer.Ordinal);
    private string? _draggingPeer;

    public string Id => "wardrobe-messenger-float";

    public FloatingChatPanel(TabletPanel tablet)
    {
        _tablet = tablet;
    }

    public void Draw()
    {
        // Snapshot: clicking "<" inside a card changes its peer's registry entry.
        var peers = _tablet.PoppedPeers.ToList();
        if (peers.Count == 0)
        {
            _pos.Clear();
            _draggingPeer = null;
            return;
        }

        // Forget positions of peers that were popped in/closed.
        foreach (var stale in _pos.Keys.Where(k => !peers.Contains(k)).ToList())
            _pos.Remove(stale);
        if (_draggingPeer is not null && !peers.Contains(_draggingPeer))
            _draggingPeer = null;

        var scale = Math.Clamp(_tablet.Config.TabletSize, BaseScale * 0.6f, BaseScale * 1.25f);
        // Pop-out legibility boost: the content (chat view text + header, and the card rect so
        // nothing clips) draws ~15% larger than the tablet-derived scale alone.
        var contentScale = scale * 1.15f;
        var size = new Vector2(Width * contentScale, Height * contentScale);

        // First-open position: right-hand side of the viewport, cascaded by slot so several
        // floats don't sit exactly on top of each other; afterwards each card keeps where the
        // user dragged it. Resolved before any window begins so the drag hit-test can use it.
        var vp = ImGui.GetMainViewport();
        for (var i = 0; i < peers.Count; i++)
        {
            if (_pos.ContainsKey(peers[i]))
                continue;
            var cascade = (i % 5) * 26f * scale;
            _pos[peers[i]] = new Vector2(
                vp.WorkPos.X + vp.WorkSize.X - size.X - 24f * scale - cascade,
                vp.WorkPos.Y + (vp.WorkSize.Y - size.Y) * 0.5f + cascade);
        }

        // Drag start: left click anywhere in a card's header strip left of the pop-in button.
        // Checked topmost-first (the last card drawn is the one ImGui puts on top) and before
        // Begin so the position can go through SetNextWindowPos and nothing leaks into the
        // child windows below.
        if (_draggingPeer is null && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            var io = ImGui.GetIO();
            for (var i = peers.Count - 1; i >= 0; i--)
            {
                var p = _pos[peers[i]];
                var metrics = HeaderMetrics(contentScale, p, size);
                if (io.MousePos.X >= p.X && io.MousePos.X <= metrics.PopInPos.X - 4f * scale
                    && io.MousePos.Y >= p.Y && io.MousePos.Y <= p.Y + metrics.StripH)
                {
                    _draggingPeer = peers[i];
                    break;
                }
            }
        }

        foreach (var peer in peers)
            DrawOne(peer, scale, contentScale, size);
    }

    /// <summary>Side/bottom padding between the card's edge and the message list/composer.
    /// The header strip is flush with the top edge and spans the card's full width.</summary>
    private const float OuterPadScale = 10f;

    /// <summary>Content inset inside the flush header strip (top/bottom/right): close to the
    /// edge but not touching it.</summary>
    private const float StripInnerScale = 5f;

    /// <summary>Header layout of one card at <paramref name="pos"/>: the pop-in button is the
    /// same square as the composer's emoji toggle in MessagesScreen (a frame-height square),
    /// placed at the strip's right. The strip's fill is flush with the card's top edge (the
    /// rounded corners clip it); its content sits StripInnerScale in from the top. PopInPos is
    /// where the drag region ends (the whole rest of the strip, down to its bottom, drags).</summary>
    private static (float Outer, float Inner, float Ctrl, float StripH, Vector2 PopInPos) HeaderMetrics(float scale, Vector2 pos, Vector2 size)
    {
        var outer = OuterPadScale * scale;
        var inner = StripInnerScale * scale;
        var ctrl = ImGui.GetFrameHeight();
        var stripH = ctrl + inner * 2f;
        var popInPos = new Vector2(pos.X + size.X - outer - ctrl, pos.Y + inner);
        return (outer, inner, ctrl, stripH, popInPos);
    }

    private void DrawOne(string peer, float scale, float contentScale, Vector2 size)
    {
        var pos = _pos[peer];

        // Continue the active drag: the header follows the mouse delta, even when the pointer
        // leaves the card. Released on mouse-up.
        if (string.Equals(_draggingPeer, peer, StringComparison.Ordinal))
        {
            if (!ImGui.IsMouseDown(ImGuiMouseButton.Left))
                _draggingPeer = null;
            else
                pos += ImGui.GetIO().MouseDelta;
            _pos[peer] = pos;
        }

        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, TabletChrome.Radius * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.PushStyleColor(ImGuiCol.WindowBg, TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Surface, 0f)));
        var flags = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoSavedSettings |
                    ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse;
        ImGui.SetNextWindowSize(size, ImGuiCond.Always);
        ImGui.SetNextWindowPos(pos, ImGuiCond.Always);
        // Publish the card's occupied rect for the tablet's drag occlusion test
        // (Ui/TabletPanel.cs HandleDrag): a press on the card — including mid-drag, when the
        // pointer has drifted past the card's edge — belongs to the card, never to the tablet.
        FloatingWindowRects.Add(pos, pos + size);
        var (baseColors, baseVars) = TabletChrome.StyleDepth();
        // One window name per peer: ImGui keys its window state (id, focus, child windows)
        // by this name, so it must be unique per card. "##" keeps the title hidden anyway
        // (NoDecoration) and lets the ids differ.
        var stylePushed = false;
        IDisposable? fontPush = null;
        var windowOpen = false;
        try
        {
            windowOpen = ImGui.Begin("Wardrobe Messenger##" + peer, flags);
            if (windowOpen)
            {
            // The float shares the tablet's Wardrobe palette and synced font. Both are popped in
            // the finally below so a throwing draw never leaves the global style stack dirty.
            TabletChrome.PushStyle();
            stylePushed = true;
            fontPush = TabletFont.Push();
            var fontScale = contentScale / BaseScale;
            ImGui.SetWindowFontScale(1f);
            var activeFontPx = MathF.Max(1f, ImGui.GetFontSize());
            ImGui.SetWindowFontScale((20f * fontScale) / activeFontPx);

            var dl = ImGui.GetWindowDrawList();
            var min = ImGui.GetCursorScreenPos();
            var max = min + size;
            var radius = TabletChrome.Radius * scale;

            // Local glass card: a translucent veil of Body, never the opaque theme fill. The
            // alpha is derived here (TabletChrome's shared Body stays opaque for every other
            // window in the game). The outline is a lifted Track with an outer dark hairline so
            // the edge reads over both dark and bright backdrops.
            var outline = TabletChrome.OutlineFor();
            dl.AddRectFilled(min, max, TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Body, VeilAlpha)), radius);
            // Header strip: slightly stronger fill so the title/controls read above the veil.
            var (pad, innerPad, ctrl, stripH, _) = HeaderMetrics(contentScale, pos, size);
            // Header strip: flush with the card's top edge AND full card width — the rounded
            // top corners clip it, so no horizontal inset; it fills edge to edge.
            dl.AddRectFilled(min, new Vector2(max.X, min.Y + stripH),
                TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Surface, 0.55f)), radius, ImDrawFlags.RoundCornersTop);
            // Outline on top of both fills: outer dark hairline + lifted stroke.
            dl.AddRect(min, max, TabletChrome.GuiColor(outline.Hairline), radius, ImDrawFlags.RoundCornersAll, 3f * scale);
            dl.AddRect(min, max, TabletChrome.GuiColor(outline.Stroke), radius, ImDrawFlags.RoundCornersAll, 1.5f * scale);

            var clickPopIn = false;

            // Header: name + peer, and the pop-in button (the only dismiss control).
            var textLine = ImGui.GetTextLineHeight();
            var titleY = min.Y + innerPad + (ctrl - textLine) * 0.5f;
            var titlePos = new Vector2(min.X + pad, titleY);
            var conv = _tablet.Messenger?.Get(peer);
            var name = conv is null || string.IsNullOrWhiteSpace(conv.Name)
                ? MessengerService.NameOnly(peer)
                : conv.Name;
            dl.AddText(titlePos, TabletChrome.GuiColor(TabletChrome.Text), name);
            dl.AddText(new Vector2(titlePos.X + ImGui.CalcTextSize(name).X + 8f * scale, titleY),
                TabletChrome.GuiColor(TabletChrome.Muted), peer);

            var popPos = new Vector2(max.X - pad - ctrl, min.Y + innerPad);
            ImGui.SetCursorScreenPos(popPos);
            clickPopIn = ImGui.InvisibleButton("##float-popin", new Vector2(ctrl, ctrl));
            // Same pill as the composer's emoji toggle, with the bright stroke on top.
            dl.AddRectFilled(popPos, popPos + new Vector2(ctrl, ctrl),
                TabletChrome.GuiColor(ImGui.IsItemHovered() ? TabletChrome.RowHover : TabletChrome.Track), 8f * scale);
            dl.AddRect(popPos, popPos + new Vector2(ctrl, ctrl),
                TabletChrome.GuiColor(outline.Stroke), 8f * scale, ImDrawFlags.RoundCornersAll, 1.5f * scale);
            dl.AddText(new Vector2(popPos.X + (ctrl - ImGui.CalcTextSize("-").X) * 0.5f,
                    popPos.Y + (ctrl - textLine) * 0.5f),
                TabletChrome.GuiColor(TabletChrome.Text), "-");

            // The shared chat view (message list + composer) fills the rest of the card.
            var viewPos = new Vector2(min.X + pad, min.Y + stripH + 4f * scale);
            var viewSize = new Vector2(size.X - pad * 2f, size.Y - pad - (stripH + 4f * scale));
            _tablet.Messages.DrawDetached(viewPos, viewSize, contentScale, peer);

            if (clickPopIn)
            {
                _pos.Remove(peer);
                if (string.Equals(_draggingPeer, peer, StringComparison.Ordinal))
                    _draggingPeer = null;
                _tablet.PopIn(peer);
            }
            }
        }
        finally
        {
            fontPush?.Dispose();
            if (stylePushed)
                TabletChrome.PopStyle();
            // The window's own style vars/color are popped only after the body: with ImGui a
            // pre-Begin push sits under the window's nested style copy, which is restored at End.
            if (windowOpen)
                ImGui.End();
            ImGui.PopStyleColor();
            ImGui.PopStyleVar(2);
        }
        TabletChrome.RestoreStyleDepth(baseColors, baseVars, "FloatingChatPanel");
    }
}
