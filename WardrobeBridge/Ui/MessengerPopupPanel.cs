using Dalamud.Bindings.ImGui;
using System.Numerics;
using WardrobeBridge.Security;

namespace WardrobeBridge.Ui;

/// <summary>
/// Floating new-message popup window, independent of the tablet (a registered IUiPanel). When an
/// inbound message lands while the conversation isn't visible in the tablet, a small bubble
/// window zooms into existence near the game's top-right, holds, then zooms out of existence.
/// Clicking it opens the conversation in the tablet. The window is borderless chrome drawn in
/// the tablet's Wardrobe palette; zoom is an ease-out-back spring on the way in, ease-in on the
/// way out, scaling from its top-right anchor.
/// </summary>
internal sealed class MessengerPopupPanel : IUiPanel
{
    private const double HoldSeconds = 5.0;
    private const double ZoomSeconds = 0.28;
    private const int MaxQueue = 4;

    private readonly MessengerService? _messenger;
    private readonly Func<bool> _tabletVisible;
    private readonly Func<string?> _activePeer;
    private readonly Action<string> _openInTablet;
    /// <summary>Optional full visibility check (tablet OR popped-out float) for the peer.</summary>
    private readonly Func<string, bool>? _isVisible;
    /// <summary>The Settings "Messaging" switch (live read): false suppresses new popups and
    /// closes one already showing, so nothing messenger-related appears while it is off.</summary>
    private readonly Func<bool> _isEnabled;

    // Current popup state. _queue holds further arrivals while one is showing.
    private string _peer = string.Empty;
    private string _title = string.Empty;
    private string _preview = string.Empty;
    private double _bornAt;
    private bool _closing;
    private bool _active;
    private readonly Queue<(string Peer, string Title, string Preview)> _queue = new();

    /// <summary>Set true once the user opens a conversation from a popup (suppresses re-pops).</summary>
    private string? _lastOpenedPeer;

    public string Id => "wardrobe-messenger-popup";

    public MessengerPopupPanel(
        MessengerService? messenger,
        Func<bool> tabletVisible,
        Func<string?> activePeer,
        Action<string> openInTablet,
        Func<string, bool>? isVisible = null,
        Func<bool>? isEnabled = null)
    {
        _messenger = messenger;
        _tabletVisible = tabletVisible;
        _activePeer = activePeer;
        _openInTablet = openInTablet;
        _isVisible = isVisible;
        _isEnabled = isEnabled ?? (() => true);
        if (messenger is not null)
            messenger.Inbound += OnInbound;
    }

    private void OnInbound(Conversation conv, ChatMessage msg)
    {
        // The Settings "Messaging" switch is the only way in: while it is off no popup is raised.
        if (!_isEnabled())
            return;
        // No popup when this conversation is already on screen: open in the tablet, or floating
        // in the popped-out chat window.
        if (_isVisible is not null)
        {
            if (_isVisible(conv.Peer)) return;
        }
        else
        {
            if (string.Equals(_activePeer(), conv.Peer, StringComparison.Ordinal)) return;
            if (_tabletVisible() && string.Equals(_activePeer(), conv.Peer, StringComparison.Ordinal)) return;
        }

        var title = string.IsNullOrWhiteSpace(conv.Name) ? MessengerService.NameOnly(conv.Peer) : conv.Name;
        var entry = (conv.Peer, title, msg.Body.Length > 42 ? msg.Body[..42] + "…" : msg.Body.Replace('\n', ' '));
        if (_active)
        {
            if (_queue.Count < MaxQueue) _queue.Enqueue(entry);
            return;
        }
        (_peer, _title, _preview) = entry;
        _bornAt = ImGui.GetTime();
        _closing = false;
        _active = true;
    }

    public void Draw()
    {
        // Toggling Messaging off while a popup is showing drops it (and its queued arrivals).
        if (!_isEnabled())
        {
            _queue.Clear();
            _active = false;
            _closing = false;
            return;
        }
        if (!_active) return;
        var now = ImGui.GetTime();
        var age = (float)(now - _bornAt);
        if (!_closing && age > HoldSeconds) _closing = true;

        // Reduced motion: no zoom — the bubble is full size the moment it appears (zoomT = 1,
        // so e = 1, no scale ramp) and vanishes on the frame the hold ends (the close branch
        // below disposes it, zoomT = 1). The hold still lasts HoldSeconds so it can be read.
        var zoomT = ReducedMotionPolicy.Enabled
            ? 1f
            : (float)(_closing ? Math.Clamp((age - HoldSeconds) / ZoomSeconds, 0f, 1f) : Math.Clamp(age / ZoomSeconds, 0f, 1f));
        if (_closing && zoomT >= 1f)
        {
            _active = false;
            DrawNextOrStop();
            return;
        }
        var e = _closing ? 1f - EaseIn(zoomT) : EaseOutBack(zoomT);
        if (e <= 0.002f) return;

        // Size the bubble from measured text, then scale by the zoom factor e.
        var pad = 10f * ImGui.GetIO().FontGlobalScale;
        var iconR = 12f * ImGui.GetIO().FontGlobalScale;
        var titleSize = ImGui.CalcTextSize(_title);
        var prevSize = ImGui.CalcTextSize(_preview);
        var wFull = MathF.Max(titleSize.X, prevSize.X) + iconR * 2 + pad * 3;
        var hFull = MathF.Max(titleSize.Y + prevSize.Y + pad * 2.2f, 52f * ImGui.GetIO().FontGlobalScale);
        var w = wFull * e;
        var h = hFull * e;
        if (w < 2f || h < 2f) return;

        // Anchor: top-right of the game viewport, below the chat log, with a margin.
        var vp = ImGui.GetMainViewport().WorkPos;
        var vpSize = ImGui.GetMainViewport().WorkSize;
        var margin = 16f * ImGui.GetIO().FontGlobalScale;
        var full = new Vector2(wFull, hFull);
        var anchor = new Vector2(vp.X + vpSize.X - margin, vp.Y + 120f * ImGui.GetIO().FontGlobalScale);
        var min = anchor + new Vector2(-w, 0f);           // grows leftward from the anchor
        var max = min + new Vector2(w, h);

        var dl = ImGui.GetBackgroundDrawList();
        var fill = TabletChrome.GuiColor(TabletChrome.Surface);
        var outline = TabletChrome.GuiColor(TabletChrome.Accent);

        // Clip while zooming so text doesn't spill outside the growing/shrinking bubble.
        dl.PushClipRect(min, max, true);
        var corner = 12f * ImGui.GetIO().FontGlobalScale * e;
        dl.AddRectFilled(min, max, fill, corner, ImDrawFlags.RoundCornersAll);
        dl.AddRect(min, max, outline, corner, ImDrawFlags.RoundCornersAll, 1.2f);

        // Avatar circle + texts at full-layout coords relative to the full rect's top-right.
        var origin = anchor - new Vector2(wFull, 0f);
        var c = origin + new Vector2(pad + iconR, pad + iconR + 4f * ImGui.GetIO().FontGlobalScale);
        dl.AddCircleFilled(c, iconR, TabletChrome.GuiColor(TabletChrome.Accent));
        var initial = _title.Length > 0 ? char.ToUpperInvariant(_title[0]).ToString() : "?";
        var isize = ImGui.CalcTextSize(initial);
        dl.AddText(c - isize * 0.5f, TabletChrome.GuiColor(TabletChrome.Body), initial);

        var tx = origin + new Vector2(pad * 2 + iconR * 2, pad * 0.9f);
        dl.AddText(tx, TabletChrome.GuiColor(TabletChrome.Text), _title);
        dl.AddText(tx + new Vector2(0f, titleSize.Y + 2f * ImGui.GetIO().FontGlobalScale),
            TabletChrome.GuiColor(TabletChrome.Muted), _preview);
        dl.PopClipRect();

        // Click handling via a zero-decoration overlay window sized to the bubble.
        ImGui.SetNextWindowPos(min);
        ImGui.SetNextWindowSize(max - min);
        ImGui.PushStyleColor(ImGuiCol.WindowBg, TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Surface, 0f)));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        var open = false;
        if (ImGui.Begin("##msgs-popup-hit", ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoMove |
            ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoSavedSettings |
            ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoBringToFrontOnFocus))
        {
            if (ImGui.InvisibleButton("##msgs-popup-open", max - min))
                open = true;
        }
        ImGui.End();
        ImGui.PopStyleVar();
        ImGui.PopStyleColor();
        if (open)
        {
            _lastOpenedPeer = _peer;
            _openInTablet(_peer);
            _closing = true;
        }
    }

    private void DrawNextOrStop()
    {
        if (_queue.Count > 0)
        {
            (_peer, _title, _preview) = _queue.Dequeue();
            _bornAt = ImGui.GetTime();
            _closing = false;
            _active = true;
        }
    }

    private static float EaseOutBack(float t)
    {
        const float c1 = 1.70158f, c3 = c1 + 1f;
        var x = t - 1f;
        return 1f + c3 * x * x * x + c1 * x * x;
    }

    private static float EaseIn(float t) => t * t;
}
