using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin.Services;
using System.Numerics;
using System.Text;
using WardrobeBridge.Security;
using System.Net.Http;

namespace WardrobeBridge.Ui;

/// <summary>
/// Tablet messenger screen: a conversation list on the left, the open chat on the right, and a
/// composer at the bottom of the chat. Pure view: all state (conversations, storage, transport)
/// lives in <see cref="MessengerService"/>; this class only draws it and forwards input.
/// Styled with the tablet's Wardrobe palette (TabletChrome + AppTheme.Wardrobe).
/// </summary>
internal sealed class MessagesScreen
{
    private readonly ITextureProvider _textures;
    private readonly IPluginLog _log;
    private readonly Configuration _config;
    private readonly MessengerService? _messenger;

    /// <summary>Peer key whose chat is open, or null for the list-only view.</summary>
    private string? _peer;
    /// <summary>The conversation currently shown (null = list only). Read by the tablet to decide
    /// whether an inbound message needs a popup.</summary>
    public string? SelectedPeer => _peer;

    /// <summary>Set by the tablet: true when the peer is currently floating in its own window.</summary>
    public Func<string, bool>? IsPoppedOut { get; set; }

    /// <summary>Raised when the header's pop-out button is clicked with the open peer.</summary>
    public Action<string>? PopOutRequested { get; set; }

    /// <summary>Raised when the popped-out conversation should be popped back into the tablet and
    /// shown again (after clicking its conversation row while it floats elsewhere).</summary>
    public Action<string>? PopInRequested { get; set; }

    /// <summary>Opens a conversation directly (popup click-through, new-chat creation).</summary>
    public void OpenConversation(string peer)
    {
        _peer = peer;
        _messenger?.GetOrCreate(peer);
        _messenger?.MarkRead(peer);
        if (_messenger is not null) _messenger.ActivePeer = peer;
        _scrollToBottom = 1f;
    }

    /// <summary>Clears the selection so the in-tablet chat isn't shown twice while the same
    /// conversation floats in its own window. Returns the peer that was deselected, or null.</summary>
    public string? Deselect()
    {
        var was = _peer;
        _peer = null;
        _selectedRowCenterY = null;
        _showNewChat = false;
        _emojiPickerOpen = false;
        return was;
    }

    /// <summary>Draws the shared chat view (message list + composer) for a popped-out window,
    /// inside a caller-supplied rect. Route it through here instead of the tablet draw so both
    /// use the same drawing code.</summary>
    public void DrawDetached(Vector2 pos, Vector2 size, float scale, string peer)
        => DrawChatView(pos, size, scale, peer);

    private string _draft = string.Empty;
    private string _newPeer = string.Empty;
    private string _friendFilter = string.Empty;
    private bool _showNewChat;
    private readonly FriendListService _friends = new();
    private float _scrollToBottom;
    /// <summary>Per-conversation arrival animation state: how many messages were present last
    /// frame and the entry-slide progress (0..1) of the newly appended ones. Keys are peers;
    /// drawing at scale uses the eased fraction for the slide-up offset.</summary>
    private readonly Dictionary<string, (int Prev, float T)> _msgAnim = new();
    private bool _emojiPickerOpen;

    // Speech-bubble edge: the chat bubble's left edge flows out of the selected conversation row.
    // _rootY is the animated (eased) screen Y of the connection point; _rootTargetY is where the
    // selected row currently sits. A short ease makes the edge glide when the selection changes.
    private float _rootY;
    private float _rootTargetY;
    private bool _rootInit;
    private double _lastFrameTime;

    /// <summary>Live on-screen centre Y of the selected conversation row (captured while drawing
    /// the list), or null when nothing is selected / not yet laid out.</summary>
    private float? _selectedRowCenterY;

    /// <summary>Fallback root Y for the first frame before the list has laid out (mid-screen).</summary>
    private float _rootFallbackY;

    // GIF texture cache: key (url or file) -> decoded frames + textures, loaded lazily.
    private readonly Dictionary<string, GifFrames> _gifCache = new(StringComparer.Ordinal);
    private readonly HashSet<string> _gifTried = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> _gifDownloading = new(StringComparer.Ordinal);
    private readonly HttpClient _http = WardrobeBridge.Security.RemoteFetch.NewClient(TimeSpan.FromSeconds(15));

    private sealed class GifFrames
    {
        public readonly List<(IDalamudTextureWrap Texture, int DelayMs)> Frames = new();
        public int TotalDelayMs;
    }

    public MessagesScreen(ITextureProvider textures, IPluginLog log, Configuration config, MessengerService? messenger)
    {
        _textures = textures;
        _log = log;
        _config = config;
        _messenger = messenger;
    }

    public void Draw(Vector2 contentPos, Vector2 contentSize, float scale)
    {
        PumpGifDownloads();
        if (_messenger is null)
        {
            DrawEmptyShell(contentPos, contentSize, scale, "Messenger is unavailable.");
            return;
        }
        var dl = ImGui.GetWindowDrawList();

        // Two separate bubbles with a gap: the conversation list on the left, the chat on the
        // right. The chat bubble's left edge flows out of the selected conversation row like a
        // speech balloon rooted at that row. No fills — outlines only, over the wallpaper.
        // Phone shape: no side-by-side split. The list fills the whole screen until a
        // conversation is opened, then the chat takes over full-screen with a "< Messages"
        // back pill (phone navigation pattern); no speech-balloon edge.
        const float gapScale = 10f;                       // gap between the two bubbles
        // Extra bottom margin: the app-content rect runs to the window card's rounded bottom
        // corners, where the tablet's corner mask and nav-bar band eat the last few pixels of
        // the outline. Lift both bubbles above that zone.
        const float bottomMarginScale = 8f;
        var innerH = contentSize.Y - bottomMarginScale * scale;
        // Outlines use the shared readable-stroke treatment (lifted Track + outer hairline).
        var bubbleOutline = TabletChrome.OutlineFor();

        if (TabletPanel.NarrowLayout)
        {
            // Phone shape: one full-screen bubble (list or chat, never side by side) with the
            // same outline treatment as the tablet's bubbles.
            var full = new Vector2(contentPos.X, contentPos.Y);
            var fullSize = new Vector2(contentSize.X, innerH);
            dl.AddRect(full, full + fullSize, TabletChrome.GuiColor(bubbleOutline.Hairline), 12f * scale, ImDrawFlags.RoundCornersAll, 3f * scale);
            dl.AddRect(full, full + fullSize, TabletChrome.GuiColor(bubbleOutline.Stroke), 12f * scale, ImDrawFlags.RoundCornersAll, 1.5f * scale);
            if (_peer is null)
            {
                DrawConversationList(
                    new Vector2(full.X + 6f * scale, full.Y + 4f * scale),
                    new Vector2(contentSize.X - 12f * scale, innerH - 8f * scale), scale);
                return;
            }

            // Full-screen chat: drawn inside the plain outline above (the balloon edge needs a
            // list to root at). Its chat view gets a top inset so the avatar row sits below the
            // "< Messages" pill, which is painted last so it stays on top.
            DrawChatFull(full, fullSize, scale, _peer);
            DrawPhoneBackPill(full, fullSize.X, scale);
            return;
        }

        var gap = gapScale * scale;
        var listOuterW = MathF.Max(150f * scale, contentSize.X * 0.34f);
        var chatPos = new Vector2(contentPos.X + listOuterW + gap, contentPos.Y);
        var chatSize = new Vector2(contentSize.X - listOuterW - gap, innerH);

        // 1) List bubble.
        var listRect = new Vector4(contentPos.X, contentPos.Y, listOuterW, innerH);
        var listMin = new Vector2(listRect.X, listRect.Y);
        var listMax = new Vector2(listRect.X + listRect.Z, listRect.Y + listRect.W);
        dl.AddRect(listMin, listMax, TabletChrome.GuiColor(bubbleOutline.Hairline), 12f * scale, ImDrawFlags.RoundCornersAll, 3f * scale);
        dl.AddRect(listMin, listMax, TabletChrome.GuiColor(bubbleOutline.Stroke), 12f * scale, ImDrawFlags.RoundCornersAll, 1.5f * scale);
        DrawConversationList(
            new Vector2(listRect.X + 6f * scale, listRect.Y + 4f * scale),
            new Vector2(listRect.Z - 12f * scale, listRect.W - 8f * scale), scale);

        // 2) Chat bubble with the speech-balloon edge.
        _rootFallbackY = contentPos.Y + contentSize.Y * 0.5f;
        var rootTarget = RootTargetY();                   // selected row's live Y (or fallback)
        if (!_rootInit)
        {
            _rootY = _rootTargetY = rootTarget;
            _rootInit = true;
        }
        _rootTargetY = rootTarget;
        var now = Environment.TickCount64 / 1000.0;
        if (_lastFrameTime > 0)
        {
            var dt = Math.Clamp((float)(now - _lastFrameTime), 0.001f, 0.1f);
            var t = 1f - MathF.Exp(-dt * 14f);            // smooth, ~150ms to settle
            _rootY += (_rootTargetY - _rootY) * t;
        }
        else
        {
            _rootY = _rootTargetY;
        }
        _lastFrameTime = now;

        if (_peer is null)
        {
            // Nothing selected: plain outline bubble with a hint.
            dl.AddRect(chatPos, chatPos + chatSize, TabletChrome.GuiColor(bubbleOutline.Hairline), 12f * scale, ImDrawFlags.RoundCornersAll, 3f * scale);
            dl.AddRect(chatPos, chatPos + chatSize, TabletChrome.GuiColor(bubbleOutline.Stroke), 12f * scale, ImDrawFlags.RoundCornersAll, 1.5f * scale);
            ImGui.PushStyleColor(ImGuiCol.Text, TabletChrome.GuiColor(TabletChrome.Muted));
            ImGui.SetCursorScreenPos(new Vector2(chatPos.X + 12f * scale, chatPos.Y + 12f * scale));
            ImGui.TextUnformatted("Select a conversation or start a new one.");
            ImGui.SetCursorScreenPos(new Vector2(chatPos.X + 12f * scale, chatPos.Y + chatSize.Y - 26f * scale));
            ImGui.TextUnformatted("Messages are stored locally on your PC — not collected or tracked.");
            ImGui.PopStyleColor();
            return;
        }
        DrawChatBubble(chatPos, chatSize, scale, _peer, _rootY);
    }

    /// <summary>Screen Y the speech-bubble edge should root at: the selected row's current
    /// on-screen centre when available, else the chat bubble's vertical middle.</summary>
    private float RootTargetY()
        => _selectedRowCenterY ?? _rootFallbackY;

    /// <summary>The friend picker: a compact dropdown panel anchored under the "+" pill in the
    /// list header (drawn in the list's own layout, pushing the conversation list down). Lists
    /// the game's friends (name + online dot), filterable, plus a manual "Name@World" start
    /// row. Closes on picking someone, on a click outside the panel, on a secondary click, or
    /// on the "+" pill again.</summary>
    /// <summary>The friend picker: a compact overlay panel anchored under the "+" pill in the
    /// list header. Drawn LAST in the list column, in screen space, over the conversation rows,
    /// so it never pushes the list down; its buttons are submitted last and therefore capture
    /// clicks (a background button swallows clicks in the panel padding, so nothing leaks to the
    /// rows underneath). Lists the game's friends (name + online dot), filterable, plus a manual
    /// "Name@World" start row. Closes on picking someone, on a click outside the panel, on a
    /// secondary click, or on the "+" pill again.</summary>
    private void DrawFriendDropdown(Vector2 pillP, float width, float listTop, bool justOpened, float scale)
    {
        var pad = 8f * scale;
        var rowH = ImGui.GetFrameHeight();

        // Panel: fixed max height, dark glass Surface with the same outline treatment as the
        // chat cards, anchored under the "+" pill (right-aligned with the pill's right edge,
        // clamped to the list column so it never spills off the app — on the phone shape the
        // pill sits near the screen's right edge and an unclamped panel would open off-screen).
        var panelW = MathF.Min(width - 4f * scale, 300f * scale);
        var pillW = ImGui.GetFrameHeight() * PillShrink(scale) + 8f * scale;
        var listLeft = pillP.X - width + pillW + 2f * scale;
        var panelX = MathF.Max(pillP.X + pillW - panelW, listLeft);
        var panelMin = new Vector2(panelX, listTop);
        var frameH = ImGui.GetFrameHeight();
        var rowsVisible = 5;
        var manualRow = FriendListService.LooksLikeNameAtWorld(_friendFilter);
        var panelH = pad + frameH + 4f * scale + rowsVisible * (rowH + 2f * scale) + (manualRow ? rowH + 2f * scale : 0f) + pad;
        var panelMax = panelMin + new Vector2(panelW, panelH);

        // Click outside the panel (or secondary click anywhere) closes it.
        var mouse = ImGui.GetMousePos();
        var insidePanel = mouse.X >= panelMin.X && mouse.X <= panelMax.X && mouse.Y >= panelMin.Y && mouse.Y <= panelMax.Y;
        if (!justOpened && !insidePanel && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            _showNewChat = false;
            return;
        }
        if (ImGui.IsMouseClicked(ImGuiMouseButton.Right))
        {
            _showNewChat = false;
            return;
        }

        // Everything below lives in its OWN transparent child window created AFTER ##msgs-list,
        // for the same two reasons as KupoScreen's FAB/compose hosts: ImGui renders a parent
        // window's draw data BEFORE its children's, so anything this (parent) window painted
        // would land UNDER the list child's rows no matter the call order; and the list child
        // owns the mouse over its rect, so a button added to the parent would never be hovered.
        // The host covers the panel plus a small margin for the outline strokes.
        var hostMargin = 2f * scale;
        var hostMin = panelMin - new Vector2(hostMargin);
        var hostMax = panelMax + new Vector2(hostMargin);
        var hostFlags = ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse
            | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoSavedSettings;
        var (baseColors, baseVars) = TabletChrome.StyleDepth();
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        var hostBegan = false;
        try
        {
            ImGui.SetCursorScreenPos(hostMin);
            hostBegan = true;
            ImGui.BeginChild("##msgs-friend-host", hostMax - hostMin, false, hostFlags);
            var overlayDl = ImGui.GetWindowDrawList();
            DrawFriendDropdownBody(panelMin, panelMax, panelW, panelH, pad, rowH, justOpened, scale, overlayDl);
        }
        finally
        {
            if (hostBegan)
                ImGui.EndChild();
            ImGui.PopStyleVar();
        }
        TabletChrome.RestoreStyleDepth(baseColors, baseVars, "MessagesScreen.FriendDropdown");
    }

    /// <summary>The friend dropdown's contents: panel glass, filter box, friend rows and the manual
    /// "Name@World" row. Must be called inside the "##msgs-friend-host" child window so the panel,
    /// its widgets and its draw list all render above the conversation rows.</summary>
    private void DrawFriendDropdownBody(Vector2 panelMin, Vector2 panelMax, float panelW, float panelH, float pad, float rowH,
        bool justOpened, float scale, ImDrawListPtr dl)
    {
        var friends = FriendListService.Filter(justOpened ? _friends.Refresh() : _friends.Get(), _friendFilter);
        var manualRow = FriendListService.LooksLikeNameAtWorld(_friendFilter);
        var headerLineH = ImGui.GetTextLineHeight();
        var frameH = ImGui.GetFrameHeight();

        var outline = TabletChrome.OutlineFor();
        dl.AddRectFilled(panelMin, panelMax, TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Surface, 0.85f)), 10f * scale);
        dl.AddRect(panelMin, panelMax, TabletChrome.GuiColor(outline.Hairline), 10f * scale, ImDrawFlags.RoundCornersAll, 3f * scale);
        dl.AddRect(panelMin, panelMax, TabletChrome.GuiColor(outline.Stroke), 10f * scale, ImDrawFlags.RoundCornersAll, 1.5f * scale);
        // Filter box: narrows the friends and is also where a manual Name@World is typed.
        // (The filter is submitted BEFORE the list so typing keeps keyboard focus.)
        ImGui.SetCursorScreenPos(new Vector2(panelMin.X + pad, panelMin.Y + pad));
        ImGui.SetNextItemWidth(panelW - pad * 2f);
        ImGui.PushStyleColor(ImGuiCol.FrameBg, TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Track, 0.55f)));
        ImGui.InputTextWithHint("##msgs-friend-filter", "Name@World or search", ref _friendFilter, 64);
        ImGui.PopStyleColor();
        // The filter doubles as the manual entry when it looks like "Name@World".
        _newPeer = FriendListService.LooksLikeNameAtWorld(_friendFilter) ? _friendFilter.Trim() : string.Empty;

        // Friend rows (scrolling list inside the panel) or the empty message.
        var rowsTop = panelMin.Y + pad + frameH + 4f * scale;
        var rowsH = panelH - (pad + frameH + 4f * scale) - pad;
        ImGui.SetCursorScreenPos(new Vector2(panelMin.X + pad, rowsTop));
        ImGui.PushStyleColor(ImGuiCol.ChildBg, new Vector4(0, 0, 0, 0));
        ImGui.BeginChild("##msgs-friend-rows", new Vector2(panelW - pad * 2f, rowsH), false, ImGuiWindowFlags.None);
        var rowDl = ImGui.GetWindowDrawList();
        var changed = false;
        if (friends.Count == 0)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, TabletChrome.GuiColor(TabletChrome.Muted));
            ImGui.TextUnformatted(_friends.Unavailable
                ? "Friend list unavailable — open your in-game friend list once, then tap + again."
                : "No friends found.");
            ImGui.PopStyleColor();
        }
        else
        {
            var rowW = panelW - pad * 2f;
            foreach (var f in friends)
            {
                var p = ImGui.GetCursorScreenPos();
                var label = $"{f.Name}@{f.World}";
                ImGui.PushID(f.Key);
                var hit = ImGui.InvisibleButton("##friend", new Vector2(rowW, rowH));
                var hovered = ImGui.IsItemHovered();
                rowDl.AddRectFilled(p, p + new Vector2(rowW, rowH),
                    TabletChrome.GuiColor(hovered ? TabletChrome.RowHover : new Vector4(0, 0, 0, 0)), 6f * scale);
                // Online dot: green when StatusIconId != 0, muted track otherwise.
                var dotC = f.Online ? TabletChrome.Green : TabletChrome.WithAlpha(TabletChrome.Track, 0.8f);
                rowDl.AddCircleFilled(new Vector2(p.X + 8f * scale, p.Y + rowH * 0.5f), 3.5f * scale, TabletChrome.GuiColor(dotC));
                rowDl.AddText(new Vector2(p.X + 18f * scale, p.Y + (rowH - headerLineH) * 0.5f),
                    TabletChrome.GuiColor(TabletChrome.Text), label);
                if (hit)
                {
                    _messenger!.GetOrCreate(label, f.Name);
                    OpenConversation(label);
                    _showNewChat = false;
                    _friendFilter = string.Empty;
                    _newPeer = string.Empty;
                    changed = true;
                }
                ImGui.PopID();
                if (changed) break;
            }
        }
        ImGui.EndChild();
        ImGui.PopStyleColor();

        // Manual entry row: any plausible "Name@World" text starts (or selects) that chat, even
        // when the game's friend list doesn't know it.
        if (!changed && manualRow)
        {
            var mp = new Vector2(panelMin.X + pad, rowsTop + rowsH);
            var manual = _newPeer.Trim();
            ImGui.SetCursorScreenPos(mp);
            if (ImGui.InvisibleButton("##msgs-new-peer-manual", new Vector2(panelW - pad * 2f, rowH)))
            {
                OpenConversation(manual);
                _showNewChat = false;
                _newPeer = string.Empty;
                _friendFilter = string.Empty;
                changed = true;
            }
            dl.AddText(new Vector2(mp.X + 18f * scale, mp.Y + (rowH - headerLineH) * 0.5f),
                TabletChrome.GuiColor(ImGui.IsItemHovered() ? TabletChrome.Text : TabletChrome.Muted), "Start " + manual);
        }
    }

    private void DrawEmptyShell(Vector2 contentPos, Vector2 contentSize, float scale, string message)
    {
        ImGui.PushStyleColor(ImGuiCol.Text, TabletChrome.GuiColor(TabletChrome.Muted));
        ImGui.SetCursorScreenPos(contentPos + new Vector2(8f * scale, 8f * scale));
        ImGui.TextUnformatted(message);
        ImGui.PopStyleColor();
    }

    // ---- conversation list -------------------------------------------------------------

    private void DrawConversationList(Vector2 pos, Vector2 size, float scale)
    {
        var dl = ImGui.GetWindowDrawList();
        var x = pos.X;
        var y = pos.Y;

        // Header row: "Messages" pill + the "+" pill (opens the friend dropdown anchored under
        // it). Both draw through DrawHeaderPill so they match the chat header's pills exactly.
        var headerH = ImGui.GetFrameHeight() * PillShrink(scale);
        var msgPillW = ImGui.CalcTextSize("Messages").X * PillShrink(scale) + 20f * scale;
        var msgPillP = new Vector2(x + 2f * scale, y);
        DrawHeaderPill(dl, msgPillP, msgPillW, headerH, "Messages", scale, hovered: false, accent: false, center: false);
        var pillW = headerH + 8f * scale;
        var pillP = new Vector2(x + size.X - pillW - 2f * scale, y);
        var pillRect = new Vector2(pillW, headerH);
        ImGui.SetCursorScreenPos(pillP);
        var pillClicked = ImGui.InvisibleButton("##msgs-new-chat", pillRect);
        if (pillClicked)
            _showNewChat = !_showNewChat;
        DrawHeaderPill(dl, pillP, pillW, headerH, "+", scale, ImGui.IsItemHovered(), _showNewChat, center: true);

        // The list always starts right under the header and keeps its full height: the friend
        // dropdown is a pure overlay drawn after the rows, so opening it never shifts the list.
        var listY = y + headerH + 4f * scale;
        var listH = MathF.Max(20f, pos.Y + size.Y - listY);
        ImGui.SetCursorScreenPos(new Vector2(x, listY));
        ImGui.PushStyleColor(ImGuiCol.ChildBg, new Vector4(0, 0, 0, 0));
        ImGui.BeginChild("##msgs-list", new Vector2(size.X, listH), false, ImGuiWindowFlags.None);
        var rowDl = ImGui.GetWindowDrawList();
        var convs = _messenger!.Conversations.ToList();
        if (convs.Count == 0)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, TabletChrome.GuiColor(TabletChrome.Muted));
            ImGui.TextUnformatted("No conversations yet.");
            ImGui.TextUnformatted("Messages stay on your PC — not collected or tracked.");
            ImGui.PopStyleColor();
        }
        var rowH = 56f * scale;
        var rowGap = 6f * scale;
        var rowW = size.X - 2f * scale;
        var avatarD = 40f * scale;

        // Google Messages list anatomy: avatar-driven rows on a transparent background (no card
        // borders) — round colored avatar left (initial disc when no picture), sender name +
        // last-message snippet stacked, time top-right, unread count under the time. Popped-out
        // conversations collapse to name + a muted "popped out" mark instead of the snippet;
        // the selected row gets a soft surface fill.

        // Google Messages colors unknown-contact discs from a small friendly palette, stable
        // per contact. Body-on-color keeps initials readable on every hue.
        static Vector4 DiscFor(string peer)
        {
            uint seed = 0;
            foreach (var ch in peer) seed = seed * 31u + ch;
            return (seed % 6u) switch
            {
                0 => new Vector4(0.85f, 0.55f, 0.25f, 1f), // orange
                1 => new Vector4(0.62f, 0.45f, 0.92f, 1f), // purple
                2 => new Vector4(0.30f, 0.58f, 0.36f, 1f), // green
                3 => new Vector4(0.28f, 0.48f, 0.85f, 1f), // blue
                4 => new Vector4(0.86f, 0.36f, 0.42f, 1f), // red/pink
                _ => new Vector4(0.85f, 0.70f, 0.25f, 1f), // yellow
            };
        }

        foreach (var c in convs)
        {
            var p = ImGui.GetCursorScreenPos();
            ImGui.PushID(c.Peer);
            var hit = ImGui.InvisibleButton("##row", new Vector2(rowW, rowH));
            var hovered = ImGui.IsItemHovered();
            var isActive = string.Equals(_peer, c.Peer, StringComparison.Ordinal);
            var isPopped = IsPoppedOut?.Invoke(c.Peer) == true;
            // Selected rows take the accent wash; popped-out ones (never selected at the same
            // time — popping deselects) get a neutral fill so the two states read distinctly.
            if (isActive || hovered || isPopped)
                rowDl.AddRectFilled(p, p + new Vector2(rowW, rowH),
                    TabletChrome.GuiColor(isActive ? TabletChrome.AccentDim : TabletChrome.RowHover), 14f * scale);

            // Record the selected row's on-screen centre so the chat bubble can root there.
            if (isActive)
                _selectedRowCenterY = p.Y + rowH * 0.5f;

            // Round profile picture: a colored disc with the sender's initial (Google Messages
            // paints unknown contacts the same way; the color is stable per peer).
            var name = string.IsNullOrWhiteSpace(c.Name) ? MessengerService.NameOnly(c.Peer) : c.Name;
            var aMin = new Vector2(p.X + 8f * scale, p.Y + (rowH - avatarD) * 0.5f);
            var aCentre = aMin + new Vector2(avatarD * 0.5f);
            var disc = DiscFor(c.Peer);
            rowDl.AddCircleFilled(aCentre, avatarD * 0.5f, TabletChrome.GuiColor(disc));
            var initial = name.Length > 0 ? name[..1].ToUpperInvariant() : "?";
            var iw = ImGui.CalcTextSize(initial).X;
            rowDl.AddText(aMin + new Vector2((avatarD - iw) * 0.5f, (avatarD - ImGui.GetTextLineHeight()) * 0.5f),
                TabletChrome.GuiColor(TabletChrome.Body), initial);

            // Name on the first line. A popped-out conversation collapses: instead of the last
            // message it shows a muted "popped out" mark (the chat lives in its own window, so
            // the row is a way back in, not a preview). Highlight = outline-style track pill
            // behind the name so it reads differently from a selected/unread row.
            var textX = aMin.X + avatarD + 10f * scale;
            rowDl.AddText(new Vector2(textX, p.Y + 9f * scale), TabletChrome.GuiColor(TabletChrome.Text), name);
            if (isPopped)
            {
                var mark = "Popped out";
                var mw = ImGui.CalcTextSize(mark).X;
                var mp = new Vector2(textX, p.Y + 27f * scale);
                var mh = 18f * scale;
                rowDl.AddRectFilled(mp - new Vector2(4f * scale, 2f * scale), mp + new Vector2(mw + 4f * scale, mh - 2f * scale),
                    TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Track, 0.55f)), mh * 0.5f);
                rowDl.AddText(mp, TabletChrome.GuiColor(TabletChrome.Muted), mark);
            }
            else
            {
                var last = c.Messages.Count == 0 ? "" : c.Messages[^1].Body;
                if (last.Length > 30) last = last[..30] + "…";
                last = last.Replace('\n', ' ');
                rowDl.AddText(new Vector2(textX, p.Y + 28f * scale), TabletChrome.GuiColor(TabletChrome.Muted), last);
            }

            // Right rail: time of the last message at the top, unread count under it.
            var rightX = p.X + rowW - 10f * scale;
            if (c.Messages.Count > 0)
            {
                var stamp = c.Messages[^1].AtUtc.ToLocalTime().ToString("HH:mm");
                var sw = ImGui.CalcTextSize(stamp).X;
                rowDl.AddText(new Vector2(rightX - sw, p.Y + 9f * scale), TabletChrome.GuiColor(TabletChrome.Muted), stamp);
            }
            if (c.Unread > 0)
            {
                var label = c.Unread > 9 ? "9+" : c.Unread.ToString();
                var tw = ImGui.CalcTextSize(label).X;
                var badgeW = MathF.Max(18f * scale, tw + 10f * scale);
                var badgeH = 18f * scale;
                var pp = new Vector2(rightX - badgeW, p.Y + 30f * scale);
                rowDl.AddCircleFilled(pp + new Vector2(badgeW * 0.5f, badgeH * 0.5f), badgeH * 0.5f, TabletChrome.GuiColor(TabletChrome.Accent));
                rowDl.AddText(pp + new Vector2((badgeW - tw) * 0.5f, (badgeH - ImGui.GetTextLineHeight()) * 0.5f),
                    TabletChrome.GuiColor(TabletChrome.Body), label);
            }
            if (hit)
            {
                if (IsPoppedOut?.Invoke(c.Peer) == true)
                {
                    // That chat is already floating in its own window: pop it back into the
                    // tablet instead of showing the same conversation twice.
                    PopInRequested?.Invoke(c.Peer);
                }
                else
                {
                    _peer = c.Peer;
                    _messenger!.MarkRead(c.Peer);
                    _messenger!.ActivePeer = c.Peer;
                    _scrollToBottom = 1f;
                }
            }
            ImGui.PopID();
        }
        ImGui.EndChild();
        ImGui.PopStyleColor();

        // Friend picker overlay: painted over the list (never pushing it down). Its widgets are
        // submitted after the rows, so clicks stay with the panel.
        if (_showNewChat)
            DrawFriendDropdown(pillP, size.X, listY, pillClicked, scale);
    }

    /// <summary>Scale factor for the phone chat's header pills (back + pop out) and the text
    /// inside them. Only these two pills shrink — bubble text, rows and the composer keep the
    /// global scale.</summary>
    private static float PillShrink(float scale) => scale * 0.7f;

    /// <summary>
    /// The one header-pill painter for the Messages app (list header and phone chat header
    /// alike): rounded fill (RowHover on hover, Surface 0.72 otherwise), hairline outline
    /// (Accent when accent, the shared outline stroke otherwise), and the label drawn at the
    /// shrunken pill font — centred when <paramref name="center"/> (the "+" pill), otherwise
    /// left-padded 10px. Both headers call THIS, so their pills can never drift apart again.
    /// </summary>
    private static void DrawHeaderPill(ImDrawListPtr dl, Vector2 p, float w, float h, string label,
        float scale, bool hovered, bool accent, bool center)
    {
        dl.AddRectFilled(p, p + new Vector2(w, h),
            TabletChrome.GuiColor(hovered ? TabletChrome.RowHover : TabletChrome.WithAlpha(TabletChrome.Surface, 0.72f)), h * 0.5f);
        dl.AddRect(p, p + new Vector2(w, h),
            TabletChrome.GuiColor(accent ? TabletChrome.Accent : TabletChrome.OutlineFor().Stroke),
            h * 0.5f, ImDrawFlags.RoundCornersAll, 1f * scale);
        var s = PillShrink(scale);
        var fontSize = ImGui.GetFontSize() * s;
        var lineH = ImGui.GetTextLineHeight() * s;
        var tw = ImGui.CalcTextSize(label).X * s;
        var tx = center ? p.X + (w - tw) * 0.5f : p.X + 10f * scale;
        dl.AddText(ImGui.GetFont(), fontSize, new Vector2(tx, p.Y + (h - lineH) * 0.5f),
            TabletChrome.GuiColor(TabletChrome.Text), label);
    }

    /// <summary>
    /// Phone-mode back pill: floats over the chat's top-left ("&lt; Messages"). Shares its line
    /// with the "Pop out" pill (top-right). Both pills are the same fixed height (scaled from
    /// the shared font metrics) regardless of their label, so the pair reads as one uniform
    /// row. Click clears the selected conversation; Pop out moves the chat into its own
    /// floating window. Drawn after the chat so it stays on top; its height (plus margins) is
    /// the top strip the chat's own header is pushed below.
    /// </summary>
    private void DrawPhoneBackPill(Vector2 chatPos, float chatW, float scale)
    {
        var h = ImGui.GetFrameHeight() * PillShrink(scale);
        var dl = ImGui.GetWindowDrawList();
        var backW = ImGui.CalcTextSize("< Messages").X * PillShrink(scale) + 20f * scale;
        var popW = ImGui.CalcTextSize("Pop out").X * PillShrink(scale) + 20f * scale;
        var p = new Vector2(chatPos.X + 10f * scale, chatPos.Y + 10f * scale);
        var popP = new Vector2(chatPos.X + chatW - popW - 10f * scale, chatPos.Y + 10f * scale);

        ImGui.SetCursorScreenPos(p);
        if (ImGui.InvisibleButton("##msgs-phone-back", new Vector2(backW, h)))
        {
            _peer = null;
            return;
        }
        var backHovered = ImGui.IsItemHovered();
        ImGui.SetCursorScreenPos(popP);
        if (ImGui.InvisibleButton("##msgs-phone-popout", new Vector2(popW, h)) && _peer is not null)
            PopOutRequested?.Invoke(_peer);
        DrawHeaderPill(dl, p, backW, h, "< Messages", scale, backHovered, accent: false, center: false);
        DrawHeaderPill(dl, popP, popW, h, "Pop out", scale, ImGui.IsItemHovered(), accent: false, center: false);
    }

    /// <summary>Vertical space the phone header pills occupy at the top of the full-screen chat
    /// (their top margin + shrunk pill height + a small gap below). A pure inset on the chat's
    /// own content: the header moves below the pills, list and composer lose the same height.</summary>
    private static float PhoneBackInset(float scale)
        => 10f * scale + ImGui.GetFrameHeight() * PillShrink(scale) + 6f * scale;

    /// <summary>
    /// Full-screen chat for the phone shape: the same header (name, peer, pop-out button) and
    /// chat view the bubble draws, inset below the "&lt; Messages" back pill. The single outline
    /// bubble is drawn by the caller.
    /// </summary>
    private void DrawChatFull(Vector2 pos, Vector2 size, float scale, string peer)
        => DrawChat(pos + new Vector2(0f, PhoneBackInset(scale)), size - new Vector2(0f, PhoneBackInset(scale)), scale, peer);

    /// <summary>
    /// Draws the open chat as a speech balloon whose left edge flows out of the selected
    /// conversation row. Outline only (no fill): one continuous path runs around the bubble,
    /// and where the left edge meets the selected row it bends outward to a tip pointing at
    /// the row, so the balloon appears to grow out of the list.
    /// </summary>
    private void DrawChatBubble(Vector2 pos, Vector2 size, float scale, string peer, float rootY)
    {
        var dl = ImGui.GetWindowDrawList();
        var left = pos.X;
        var right = pos.X + size.X;
        var top = pos.Y;
        var bot = pos.Y + size.Y;
        const float bevel = 12f;
        var r = bevel * scale;
        var bubbleOutline = TabletChrome.OutlineFor();
        var outline = TabletChrome.GuiColor(bubbleOutline.Stroke);

        // Balloon tip: lands in the gap next to the list, at the selected row's (eased) Y.
        var rootX = left - 9f * scale;
        var rootSpread = MathF.Min(40f * scale, size.Y * 0.18f);
        var rootCy = Math.Clamp(rootY, top + rootSpread * 0.45f, bot - rootSpread * 0.45f);

        // Where the left edge starts bending out toward the tip (leave the corner arcs alone).
        var bendTop = Math.Clamp(rootCy - rootSpread, top + r, bot - r);
        var bendBot = Math.Clamp(rootCy + rootSpread, top + r, bot - r);

        // One continuous outline, clockwise from the top-left corner:
        // top edge → top-right corner → right edge → bottom-right corner → bottom edge →
        // bottom-left corner → up the left edge to the lower bend → out to the tip →
        // back in at the upper bend → up the left edge → close at the top-left corner.
        dl.PathClear();
        dl.PathLineTo(new Vector2(left + r, top));                                   // top-left →
        dl.PathLineTo(new Vector2(right - r, top));                                  // top edge
        dl.PathBezierQuadraticCurveTo(new Vector2(right, top), new Vector2(right, top + r));
        dl.PathLineTo(new Vector2(right, bot - r));                                  // right edge
        dl.PathBezierQuadraticCurveTo(new Vector2(right, bot), new Vector2(right - r, bot));
        dl.PathLineTo(new Vector2(left + r, bot));                                   // bottom edge
        dl.PathBezierQuadraticCurveTo(new Vector2(left, bot), new Vector2(left, bot - r));
        dl.PathLineTo(new Vector2(left, bendBot));                                   // left edge up
        if (bendBot > bendTop + 1f)
        {
            // Flow out to the tip and back — the speech-balloon mouth.
            dl.PathBezierQuadraticCurveTo(
                new Vector2(left + (rootX - left) * 0.2f, rootCy + rootSpread * 0.5f),
                new Vector2(rootX, rootCy));
            dl.PathBezierQuadraticCurveTo(
                new Vector2(left + (rootX - left) * 0.2f, rootCy - rootSpread * 0.5f),
                new Vector2(left, bendTop));
        }
        dl.PathLineTo(new Vector2(left, top + r));                                   // remaining edge
        dl.PathBezierQuadraticCurveTo(new Vector2(left, top), new Vector2(left + r, top));
        dl.PathStroke(TabletChrome.GuiColor(bubbleOutline.Hairline), 0, 3.5f * scale);
        dl.PathStroke(outline, 0, 1.5f * scale);

        DrawChat(pos, size, scale, peer);
    }

    private void DrawChat(Vector2 pos, Vector2 size, float scale, string peer)
    {
        var conv = _messenger!.Get(peer);
        var dl = ImGui.GetWindowDrawList();
        _messenger.ActivePeer = peer;
        _messenger.MarkRead(peer);

        var headerH = 26f * scale;
        var name = conv is null || string.IsNullOrWhiteSpace(conv.Name) ? MessengerService.NameOnly(peer) : conv.Name;
        dl.AddText(new Vector2(pos.X + 4f * scale, pos.Y + 2f * scale), TabletChrome.GuiColor(TabletChrome.Text), name);
        var peerText = $"{peer}";
        dl.AddText(new Vector2(pos.X + 4f * scale + ImGui.CalcTextSize(name).X + 8f * scale, pos.Y + 2f * scale),
            TabletChrome.GuiColor(TabletChrome.Muted), peerText);

        // That chat is floating in its own window: keep the header, show a muted placeholder
        // instead of the message list and the (dead) composer. The row click pops it back in.
        if (IsPoppedOut?.Invoke(peer) == true)
        {
            var line = "This conversation is popped out.";
            var tw = ImGui.CalcTextSize(line).X;
            var lineH = ImGui.GetTextLineHeight();
            dl.AddText(new Vector2(pos.X + MathF.Max(0f, (size.X - tw) * 0.5f), pos.Y + headerH + (size.Y - headerH - lineH) * 0.5f),
                TabletChrome.GuiColor(TabletChrome.Muted), line);
            return;
        }

        // Pop-out control on the right of the header: moves this chat into its own floating
        // window. On the phone shape it lives up on the "< Messages" line instead
        // (DrawPhoneBackPill), so the header row here is just the name + peer.
        if (!TabletPanel.NarrowLayout)
        {
            var popLabel = "Pop out";
            var popTw = ImGui.CalcTextSize(popLabel).X;
            var popW = popTw + 16f * scale;
            var popP = new Vector2(pos.X + size.X - popW - 2f * scale, pos.Y);
            var popSize = new Vector2(popW, headerH);
            ImGui.SetCursorScreenPos(popP);
            if (ImGui.InvisibleButton("##msgs-popout", popSize))
                PopOutRequested?.Invoke(peer);
            dl.AddRectFilled(popP, popP + popSize,
                TabletChrome.GuiColor(ImGui.IsItemHovered() ? TabletChrome.RowHover : TabletChrome.Track), 8f * scale);
            dl.AddText(new Vector2(popP.X + 8f * scale, popP.Y + (headerH - ImGui.GetTextLineHeight()) * 0.5f),
                TabletChrome.GuiColor(TabletChrome.Text), popLabel);
        }

        DrawChatView(pos, size, scale, peer);
    }

    /// <summary>
    /// The shared chat view: the scrollable message list, the composer (input, emoji picker,
    /// send) and the emoji picker popup, drawn in the rect <paramref name="pos"/>/<paramref name="size"/>.
    /// Used by the in-tablet chat and by the popped-out floating window so both look and behave
    /// the same. The caller draws its own frame/header around it.
    /// </summary>
    private void DrawChatView(Vector2 pos, Vector2 size, float scale, string peer)
    {
        var conv = _messenger!.Get(peer);
        var dl = ImGui.GetWindowDrawList();
        _messenger.ActivePeer = peer;
        _messenger.MarkRead(peer);

        var headerH = 26f * scale;
        // The composer controls use the same height the text input itself renders at (its
        // ImGui frame height), so the emoji/send pills and the input box line up exactly.
        var inputH = ImGui.GetFrameHeight();
        // Phone shape: lift the composer clear of the window card's rounded bottom edge so the
        // input and pills are never clipped by the corner mask.
        var compLift = TabletPanel.NarrowLayout ? 10f * scale : 0f;
        var messagesY = pos.Y + headerH + 2f * scale;
        var messagesH = MathF.Max(20f, size.Y - headerH - inputH - 6f * scale - compLift);

        ImGui.SetCursorScreenPos(new Vector2(pos.X, messagesY));
        ImGui.PushStyleColor(ImGuiCol.ChildBg, new Vector4(0, 0, 0, 0));
        ImGui.BeginChild("##msgs-chat", new Vector2(size.X, messagesH), false, ImGuiWindowFlags.None);
        if (_scrollToBottom > 0.5f)
        {
            ImGui.SetScrollY(ImGui.GetScrollMaxY());
            _scrollToBottom = 0f;
        }
        // Was the view at (or near) the bottom BEFORE this frame's messages are laid out? New
        // bubbles grow the scroll range, so the after-draw check would always see a too-far
        // scroll and never pin — measuring first is what makes arrival auto-scroll work.
        var wasNearBottom = ImGui.GetScrollY() >= ImGui.GetScrollMaxY() - 24f * scale;
        // Snapshot: the chat hook may append on the framework thread while we draw.
        var list = conv?.Messages.ToArray() ?? Array.Empty<ChatMessage>();

        // Arrival animation state per conversation: Prev = message count seen last frame,
        // T = entry progress (0 = just arrived, 1 = settled). Growth restarts the slide.
        var grew = false;
        var firstNew = int.MaxValue;
        var animT = 1f;
        if (_msgAnim.TryGetValue(peer, out var anim))
        {
            if (list.Length > anim.Prev)
            {
                grew = true;
                firstNew = anim.Prev;
                anim = (list.Length, 0f);
            }
            else
            {
                if (list.Length < anim.Prev)
                    anim.Prev = list.Length; // pruned/cleared: settle without animating
                animT = MathF.Min(1f, anim.T + ImGui.GetIO().DeltaTime / 0.35f);
                anim.T = animT;
            }
        }
        else
        {
            anim = (list.Length, 1f);
        }
        _msgAnim[peer] = anim;

        var chatDl = ImGui.GetWindowDrawList();
        var bubbleMaxW = size.X * 0.72f;
        for (var i = 0; i < list.Length; i++)
        {
            // Messages from firstNew on slide up into place (t²), staggered 0.12 per extra
            // message so a burst reads as a cascade; everything older is settled.
            var t = 1f;
            if (i >= firstNew)
                t = Math.Clamp((animT - (i - firstNew) * 0.12f) / 0.88f, 0f, 1f);
            DrawMessage(chatDl, list[i], size.X, bubbleMaxW, scale, t * t);
        }
        // Auto-scroll: keep pinned while the entry animation plays when the view was already at
        // the bottom, or whenever the new messages are our own (an outgoing send always brings
        // the view down). After settling the existing near-bottom pin keeps following.
        var allOutgoing = firstNew < list.Length;
        for (var i = Math.Max(0, firstNew); allOutgoing && i < list.Length; i++)
            allOutgoing = list[i].Outgoing;
        if ((wasNearBottom && animT < 1f) || (grew && allOutgoing))
            ImGui.SetScrollY(ImGui.GetScrollMaxY());
        else if (ImGui.GetScrollY() >= ImGui.GetScrollMaxY() - 24f * scale)
            ImGui.SetScrollY(ImGui.GetScrollMaxY());
        ImGui.EndChild();
        ImGui.PopStyleColor();

        // Composer. All controls are pills of the same height as the text input; the emoji
        // toggle is square and its glyph is centred in the pill like the Send label.
        var compY = pos.Y + size.Y - inputH - compLift;
        var emojiW = inputH;
        var sendW = 46f * scale;
        var inputW = size.X - emojiW - sendW - 12f * scale;
        ImGui.SetCursorScreenPos(new Vector2(pos.X + 2f * scale, compY));
        ImGui.SetNextItemWidth(inputW);
        var submitted = ImGui.InputTextWithHint("##msgs-compose", "Write a message...", ref _draft, MessageCodec.MaxMessageChars, ImGuiInputTextFlags.EnterReturnsTrue);

        // Emoji picker toggle.
        var ep = new Vector2(pos.X + 2f * scale + inputW + 4f * scale, compY);
        ImGui.SetCursorScreenPos(ep);
        if (ImGui.InvisibleButton("##msgs-emoji-toggle", new Vector2(emojiW, inputH)))
            _emojiPickerOpen = !_emojiPickerOpen;
        dl.AddRectFilled(ep, ep + new Vector2(emojiW, inputH),
            TabletChrome.GuiColor(ImGui.IsItemHovered() ? TabletChrome.RowHover : TabletChrome.Track), 8f * scale);
        var emojiGlyph = "☺";
        dl.AddText(new Vector2(ep.X + (emojiW - ImGui.CalcTextSize(emojiGlyph).X) * 0.5f,
                ep.Y + (inputH - ImGui.GetTextLineHeight()) * 0.5f),
            TabletChrome.GuiColor(TabletChrome.Text), emojiGlyph);

        // Send button.
        var sp = new Vector2(ep.X + emojiW + 4f * scale, compY);
        ImGui.SetCursorScreenPos(sp);
        var canSend = !string.IsNullOrWhiteSpace(_draft);
        if (ImGui.InvisibleButton("##msgs-send", new Vector2(sendW, inputH)) && canSend)
            submitted = true;
        var sendHover = ImGui.IsItemHovered();
        dl.AddRectFilled(sp, sp + new Vector2(sendW, inputH),
            TabletChrome.GuiColor(canSend ? (sendHover ? TabletChrome.Accent : TabletChrome.AccentDim) : TabletChrome.Track), 8f * scale);
        var sendLabel = "Send";
        var sw = ImGui.CalcTextSize(sendLabel).X;
        dl.AddText(new Vector2(sp.X + (sendW - sw) * 0.5f, sp.Y + (inputH - ImGui.GetTextLineHeight()) * 0.5f),
            TabletChrome.GuiColor(canSend ? TabletChrome.Text : TabletChrome.Muted), sendLabel);

        if (submitted && canSend)
        {
            var body = _draft.Trim();
            _draft = string.Empty;
            _messenger.Send(peer, conv?.Name, body);
            _scrollToBottom = 1f;
        }

        // Emoji picker: an overlay in its OWN transparent child window begun AFTER ##msgs-chat
        // (same reason as the friend dropdown above): ImGui renders a parent's draw data before
        // its children's, so a popover painted on this window's draw list lands UNDER the
        // bubbles no matter the call order, and a button on the parent is never hovered because
        // the chat child owns the mouse over its rect.
        if (_emojiPickerOpen)
            DrawEmojiPicker(new Vector2(pos.X + 2f * scale, compY - 86f * scale), size.X, scale);
    }

    private void DrawEmojiPicker(Vector2 pos, float width, float scale)
    {
        var cols = 9;
        var cell = 22f * scale;
        var rows = (EmojiCatalog.All.Count + cols - 1) / cols;
        var h = rows * cell + 8f * scale;
        // Click outside the picker closes it; the toggle pill itself stays with its own button.
        var toggle = new Vector4(pos.X + width - (46f * scale + 2f * scale), pos.Y + h + 86f * scale - ImGui.GetFrameHeight(),
            pos.X + width - 2f * scale, pos.Y + h + 86f * scale);
        var mouse = ImGui.GetMousePos();
        var inside = mouse.X >= pos.X && mouse.X <= pos.X + width && mouse.Y >= pos.Y && mouse.Y <= pos.Y + h;
        if (!inside && ImGui.IsMouseClicked(ImGuiMouseButton.Left) &&
            !(mouse.X >= toggle.X && mouse.X <= toggle.Z && mouse.Y >= toggle.Y && mouse.Y <= toggle.W))
        {
            _emojiPickerOpen = false;
            return;
        }

        // The host child covers the popover plus a 2px margin for the outline stroke (as the
        // friend dropdown host does); NoBackground: the panel is painted by us on the child's
        // own draw list, which ImGui clips to the child's rect.
        var hostMargin = 2f;
        var hostMin = pos - new Vector2(hostMargin * scale);
        var hostMax = pos + new Vector2(width, h) + new Vector2(hostMargin * scale);
        var hostFlags = ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse
            | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoSavedSettings;
        var (baseColors, baseVars) = TabletChrome.StyleDepth();
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        var hostBegan = false;
        try
        {
            ImGui.SetCursorScreenPos(hostMin);
            hostBegan = true;
            ImGui.BeginChild("##msgs-emoji-host", hostMax - hostMin, false, hostFlags);
            var dl = ImGui.GetWindowDrawList();
            // Panel fill and outline first; the glyph cells paint over the fill. The child's
            // padding pushed the cursor, so every position below is the absolute screen rect.
            dl.AddRectFilled(pos, pos + new Vector2(width, h), TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Surface, 0.85f)), 10f * scale);
            dl.AddRect(pos, pos + new Vector2(width, h), TabletChrome.GuiColor(TabletChrome.Track), 10f * scale, ImDrawFlags.RoundCornersAll, 1f);
            for (var i = 0; i < EmojiCatalog.ForDisplay.Count; i++)
            {
                var e = EmojiCatalog.ForDisplay[i];
                var c = new Vector2(pos.X + 8f * scale + (i % cols) * cell, pos.Y + 4f * scale + (i / cols) * cell);
                ImGui.SetCursorScreenPos(c);
                if (ImGui.InvisibleButton($"##emoji-{i}", new Vector2(cell, cell)))
                {
                    _draft += e.Glyph;
                    _emojiPickerOpen = false;
                }
                if (ImGui.IsItemHovered())
                    dl.AddRectFilled(c, c + new Vector2(cell, cell), TabletChrome.GuiColor(TabletChrome.RowHover), 5f * scale);
                dl.AddText(c + new Vector2((cell - ImGui.CalcTextSize(e.Glyph).X) * 0.5f, (cell - ImGui.GetTextLineHeight()) * 0.5f),
                    TabletChrome.GuiColor(TabletChrome.Text), e.Glyph);
            }
        }
        finally
        {
            if (hostBegan)
                ImGui.EndChild();
            ImGui.PopStyleVar();
        }
        TabletChrome.RestoreStyleDepth(baseColors, baseVars, "MessagesScreen.EmojiPicker");
    }

    /// <summary>One message bubble: outgoing right-aligned (accent), incoming left-aligned (surface),
    /// system lines muted and centred. Drawn in the child's screen space. <paramref name="enter"/>
    /// (0..1) eases the arrival: the bubble starts ~14px lower and transparent, sliding up and
    /// fading in as new messages populate (old messages shift up because the content grows).</summary>
    private void DrawMessage(ImDrawListPtr dl, ChatMessage m, float width, float bubbleMaxW, float scale, float enter = 1f)
    {
        var lineH = ImGui.GetTextLineHeight();
        var pad = 8f * scale;
        // Arrival slide: enter 0 -> 14px·scale low and fully transparent; 1 -> settled. Applied
        // to the draw positions and alphas only, never the Dummy layout height, so the flow
        // never rewraps mid-animation.
        var dy = (1f - enter) * 14f * scale;
        var ea = TabletChrome.GuiColor(TabletChrome.Accent); byte eaA = 0xFF;
        var sa = TabletChrome.GuiColor(TabletChrome.Surface); byte saA = 0xFF;
        if (enter < 1f)
        {
            eaA = saA = (byte)(255f * enter);
            ea = (ea & 0x00FFFFFFu) | ((uint)eaA << 24);
            sa = (sa & 0x00FFFFFFu) | ((uint)saA << 24);
        }

        if (m.System)
        {
            var text = m.Body.Replace('\n', ' ');
            var tw = ImGui.CalcTextSize(text).X;
            var p = ImGui.GetCursorScreenPos();
            var col = TabletChrome.GuiColor(TabletChrome.Muted);
            if (enter < 1f) col = (col & 0x00FFFFFFu) | ((uint)(byte)(255f * enter) << 24);
            dl.AddText(new Vector2(p.X + MathF.Max(0f, (width - tw) * 0.5f), p.Y + 4f * scale + dy), col, text);
            var wrap = MathF.Max(1f, MathF.Ceiling(tw / MathF.Max(40f, width - 16f * scale)));
            ImGui.Dummy(new Vector2(width, lineH * wrap + 6f * scale));
            return;
        }

        var isOut = m.Outgoing;
        // A message whose body is a GIF reference (a local name under config/messages/gifs, or an
        // allowlisted https URL) renders as an animated picture instead of text.
        var gifKey = ResolveGifRef(m.Body.Trim());
        if (gifKey is not null)
        {
            var gf = LoadGif(gifKey);
            var frame = gf is null ? null : CurrentGifFrame(gf);
            var originG = ImGui.GetCursorScreenPos();
            var boxH = 110f * scale;
            if (frame is not null && frame.Width > 0 && frame.Height > 0)
            {
                var w = MathF.Min(bubbleMaxW, boxH * frame.Width / frame.Height);
                var bMinG = new Vector2(isOut ? originG.X + width - w - 2f * scale : originG.X + 2f * scale, originG.Y + dy);
                var tint = 0xFFFFFFFFu;
                if (enter < 1f) tint = (0x00FFFFFFu & tint) | ((uint)(byte)(255f * enter) << 24);
                dl.AddImageRounded(frame.Handle, bMinG, bMinG + new Vector2(w, boxH), Vector2.Zero, Vector2.One, tint, 10f * scale);
                ImGui.Dummy(new Vector2(width, boxH + 6f * scale));
            }
            else
            {
                var unavailable = _gifTried.Contains(gifKey) || _gifFailed.Contains(gifKey);
                dl.AddText(new Vector2(originG.X + 4f * scale, originG.Y + dy), TabletChrome.GuiColor(TabletChrome.Muted), unavailable ? "[gif unavailable]" : "[gif loading…]");
                ImGui.Dummy(new Vector2(width, lineH + 6f * scale));
            }
            return;
        }

        // Wrap the body to the bubble width (BMP catalog emoji drop their VS16 for drawing).
        var wrapped = WrapText(EmojiForDisplay(m.Body), bubbleMaxW - pad * 2f);
        var lines = wrapped.Split('\n');
        var textW = 0f;
        foreach (var l in lines) textW = MathF.Max(textW, ImGui.CalcTextSize(l).X);
        var bubbleW = MathF.Min(bubbleMaxW, textW + pad * 2f);
        var bubbleH = lines.Length * lineH + pad * 1.6f;
        var origin = ImGui.GetCursorScreenPos();
        var bMin = new Vector2(isOut ? origin.X + width - bubbleW - 12f * scale : origin.X + 12f * scale, origin.Y + dy);
        var bMax = bMin + new Vector2(bubbleW, bubbleH);
        dl.AddRectFilled(bMin, bMax, isOut ? ea : sa, 10f * scale);
        var textColor = isOut ? TabletChrome.Body : TabletChrome.Text;
        var textCol = TabletChrome.GuiColor(textColor);
        if (enter < 1f) textCol = (textCol & 0x00FFFFFFu) | ((uint)(byte)(255f * enter) << 24);
        for (var i = 0; i < lines.Length; i++)
            dl.AddText(new Vector2(bMin.X + pad, bMin.Y + pad * 0.8f + i * lineH), textCol, lines[i]);

        // Timestamp beside the bubble (left for outgoing, right for incoming).
        var stamp = m.AtUtc.ToLocalTime().ToString("HH:mm");
        var sw = ImGui.CalcTextSize(stamp).X;
        var stampCol = TabletChrome.GuiColor(TabletChrome.Muted);
        if (enter < 1f) stampCol = (stampCol & 0x00FFFFFFu) | ((uint)(byte)(255f * enter) << 24);
        dl.AddText(new Vector2(isOut ? bMin.X - sw - 4f * scale : bMax.X + 4f * scale, bMin.Y + bubbleH - lineH - 2f * scale),
            stampCol, stamp);

        ImGui.Dummy(new Vector2(width, bubbleH + 6f * scale));
    }

    /// <summary>Body text as drawn: catalog BMP emoji lose their VS16 (FE0F) so the selector
    /// cannot render as a stray box in the merged Noto Emoji face.</summary>
    private static string EmojiForDisplay(string text)
    {
        foreach (var e in EmojiCatalog.All)
        {
            if (e.Glyph.Length > 0 && !ContainsSurrogate(e.Glyph))
                text = text.Replace(e.Glyph, e.Glyph.Replace("\uFE0F", string.Empty));
        }
        return text;
    }

    private static bool ContainsSurrogate(string s)
    {
        foreach (var c in s)
            if (char.IsSurrogate(c)) return true;
        return false;
    }

    private static string WrapText(string text, float width)
    {
        if (width <= 10f) return text;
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
        if (cur.Length > 0) lines.Add(cur);
        return string.Join("\n", lines);
    }

    /// <summary>
    /// A GIF reference recognised in a message body: the literal token <c>[gif name]</c> where
    /// <c>name</c> is a file (name + .gif) in the messenger's gifs folder, or an allowlisted
    /// https URL ending .gif. Returns the cache key (file path or URL), or null when the text
    /// is not a gif reference.
    /// </summary>
    private static string? ResolveGifRef(string body)
    {
        if (body.Length > 8 && body[0] == '[' && body[^1] == ']' && body.StartsWith("[gif ", StringComparison.OrdinalIgnoreCase))
        {
            var inner = body.Substring(5, body.Length - 6).Trim();
            if (inner.Length > 0)
            {
                if (inner.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    if (!inner.EndsWith(".gif", StringComparison.OrdinalIgnoreCase)) return null;
                    return UrlValidator.Validate(inner) is null ? null : inner;
                }
                if (inner.Any(c => c == '/' || c == '\\' || c == '.')) return null;
                var path = Path.Combine(GifDir(), inner + ".gif");
                return File.Exists(path) ? path : null;
            }
        }
        return null;
    }

    private static string GifDir()
        => Path.Combine(Plugin.PluginInterface.ConfigDirectory.FullName, "messages", "gifs");

    /// <summary>Loads (and caches) a GIF's frames as Dalamud textures; animations hot-swap the
    /// frame texture by wall-clock. Downloads allowlisted https GIFs in the background.</summary>
    private GifFrames? LoadGif(string key)
    {
        if (_gifCache.TryGetValue(key, out var existing))
            return existing;
        if (_gifTried.Contains(key))
            return null;
        byte[]? data = null;
        if (File.Exists(key))
        {
            try { data = File.ReadAllBytes(key); } catch { data = null; }
        }
        else if (key.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            // Don't block the draw thread: fetch once in the background, cache on success.
            if (!_gifDownloading.ContainsKey(key))
            {
                _gifDownloading[key] = DateTime.UtcNow;
                var url = key;
                _ = Task.Run(() =>
                {
                    var bytes = RemoteFetch.TryGetBytes(_http, url, UrlValidator.DownloadKind.Image, out var err);
                    lock (_gifCache)
                    {
                        if (bytes is not null) _pendingGifBytes[url] = bytes;
                        else _gifFailed.Add(url);
                    }
                });
            }
            return null;
        }
        if (data is null)
        {
            _gifTried.Add(key);
            return null;
        }
        return BuildGifFrames(key, data);
    }

    private readonly Dictionary<string, byte[]> _pendingGifBytes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _gifFailed = new(StringComparer.Ordinal);

    private GifFrames? BuildGifFrames(string key, byte[] data)
    {
        _gifTried.Add(key);
        var img = GifDecoder.Decode(data);
        if (img is null || img.Frames.Count == 0)
            return null;
        try
        {
            var frames = new GifFrames();
            foreach (var f in img.Frames)
            {
                var spec = RawImageSpecification.Rgba32(img.Width, img.Height);
                var tex = _textures.CreateFromRaw(spec, f.Rgba, "wb-gif-" + Math.Abs(key.GetHashCode()).ToString("x"));
                frames.Frames.Add((tex, f.DelayMs));
                frames.TotalDelayMs += f.DelayMs;
            }
            _gifCache[key] = frames;
            return frames;
        }
        catch (Exception e)
        {
            _log.Warning(e, "Atelier: GIF texture upload failed");
            return null;
        }
    }

    /// <summary>Promotes any background-finished GIF downloads into textures (call once a frame).</summary>
    private void PumpGifDownloads()
    {
        List<(string Key, byte[] Data)>? ready = null;
        lock (_gifCache)
        {
            if (_pendingGifBytes.Count == 0) return;
            ready = _pendingGifBytes.Select(kv => (kv.Key, kv.Value)).ToList();
            _pendingGifBytes.Clear();
        }
        foreach (var (key, data) in ready)
            BuildGifFrames(key, data);
    }

    private static IDalamudTextureWrap? CurrentGifFrame(GifFrames g)
    {
        if (g.Frames.Count <= 1) return g.Frames.Count == 1 ? g.Frames[0].Texture : null;
        var pos = (int)(Environment.TickCount64 % Math.Max(1, g.TotalDelayMs));
        var accum = 0;
        foreach (var (tex, delay) in g.Frames)
        {
            accum += delay;
            if (pos < accum)
                return tex;
        }
        return g.Frames[^1].Texture;
    }

    /// <summary>Drops cached GIF textures (call on screen hide/dispose).</summary>
    public void ClearGifCache()
    {
        foreach (var g in _gifCache.Values)
            foreach (var (tex, _) in g.Frames)
                tex.Dispose();
        _gifCache.Clear();
        _gifTried.Clear();
    }
}
