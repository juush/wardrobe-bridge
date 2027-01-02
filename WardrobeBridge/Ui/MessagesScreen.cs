using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin.Services;
using System.Collections.Concurrent;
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

    /// <summary>Opens (or closes) the friend picker — the status bar's "+" header action:
    /// a text box that slides down from the top of the message area with a dropdown of the
    /// friends (online first), plus the manual "Name@World" row. Toggles the SAME existing
    /// picker panel whether a conversation is open or not (the old in-card "+" pill did
    /// exactly this); it no longer hijacks the composer caret.
    /// Opening arms <see cref="_friendPickerJustOpened"/> so the picker's first frame forces a
    /// fresh read of the game's friend list (the picker used to refresh on open; without it an
    /// empty cached read kept the list blank until the cache expired).</summary>
    public void ToggleFriendPicker()
    {
        _showNewChat = !_showNewChat;
        if (_showNewChat)
        {
            _friendPickerJustOpened = true;
            _showSendMod = false;
            _settingsOpen = false;
        }
    }

    /// <summary>The paired conversation's header "Sync" pill toggles this menu (the block
    /// rows + Unpair from <see cref="SyncMenu.ItemsFor"/>). Closing the conversation or the
    /// picker closes it too.</summary>
    public void ToggleSyncMenu()
    {
        _syncMenuOpen = !_syncMenuOpen;
        if (_syncMenuOpen)
        {
            _showNewChat = false;
            _showSendMod = false;
            _settingsOpen = false;
        }
    }

    /// <summary>True while the app's settings dropdown is open (the header cog draws emphasised
    /// and the TabletPanel passes it into the header state).</summary>
    public bool SettingsMenuOpen => _settingsOpen;

    /// <summary>The header cog pill's action: toggles the app-specific settings dropdown. The
    /// other Messages overlays close (one overlay at a time).</summary>
    public void ToggleSettingsMenu()
    {
        _settingsOpen = !_settingsOpen;
        if (_settingsOpen)
        {
            _showNewChat = false;
            _showSendMod = false;
            _syncMenuOpen = false;
        }
    }

    /// <summary>Closes the settings dropdown (the app is closing / the screen is leaving).</summary>
    public void CloseSettingsMenu() => _settingsOpen = false;

    /// <summary>
    /// The Messages app's IN-APP back (the status bar's "&lt;" header action): closes the open
    /// conversation and returns to the conversation list. On the list there is nothing to go
    /// back to, so it does nothing. Never closes the app — the shell's CloseApp is not
    /// involved. Returns true when it actually navigated (a conversation was closed).
    /// </summary>
    public bool CloseConversationOrBack()
    {
        if (_peer is null)
            return false;
        Deselect();
        return true;
    }

    /// <summary>Opens a conversation directly (popup click-through, new-chat creation).</summary>
    public void OpenConversation(string peer)
    {
        _peer = peer;
        _messenger?.GetOrCreate(peer);
        _messenger?.MarkRead(peer);
        if (_messenger is not null) _messenger.ActivePeer = peer;
        RequestBottomPin(new BottomPinKey(ChatSurface.Tablet, peer));
    }

    /// <summary>Which view of a conversation is being drawn. The tablet chat and a popped-out
    /// float are two separate ImGui children over the SAME conversation and message store, so
    /// their scroll state, their bottom-follow latch and their fresh-open pin must be separate
    /// too (a shared latch made the float's pin overwrite the tablet's scroll each frame and
    /// locked the float's wheel). Pure key, compared by value.</summary>
    private enum ChatSurface { Tablet, Float }

    private readonly record struct BottomPinKey(ChatSurface Surface, string Peer);

    /// <summary>Remaining forced-bottom frames per surface+peer: covers freshly (re)created chat
    /// children whose first SetScrollY may not stick (app re-open, conversation switch,
    /// popout). Consumed one per frame by DrawChatView, independent for each surface.</summary>
    private readonly Dictionary<BottomPinKey, int> _forceBottomViews = new();

    /// <summary>Arms the fresh-open pin for this surface+peer: a few frames of bottom pinning so
    /// a newly created chat child settles at the newest message.</summary>
    private void RequestBottomPin(BottomPinKey key) => _forceBottomViews[key] = Security.BottomPin.ArmFrames;

    /// <summary>True when the surface+peer has an armed fresh-open pin (so its child must be
    /// treated as freshly created even on a redraw).</summary>
    private bool HasPin(BottomPinKey key) => _forceBottomViews.TryGetValue(key, out var f) && f > 0;

    /// <summary>Clears the selection so the in-tablet chat isn't shown twice while the same
    /// conversation floats in its own window. Returns the peer that was deselected, or null.</summary>
    public string? Deselect()
    {
        var was = _peer;
        _peer = null;
        _selectedRowCenterY = null;
        _showNewChat = false;
        _syncMenuOpen = false;
        _emojiPickerOpen = false;
        _settingsOpen = false;
        return was;
    }

    /// <summary>Draws the shared chat view (message list + composer) for a popped-out window,
    /// inside a caller-supplied rect. Route it through here instead of the tablet draw so both
    /// use the same drawing code.</summary>
    public void DrawDetached(Vector2 pos, Vector2 size, float scale, string peer)
    {
        // Popout window: freshly created child every open. Arm only when the pin target
        // changes — this draws every frame, so unconditional arming would pin forever. The pin
        // is now per SURFACE (tablet / float): the float's pin must never touch the tablet chat.
        var key = new BottomPinKey(ChatSurface.Float, peer);
        if (!_forceBottomViews.ContainsKey(key))
            RequestBottomPin(key);
        DrawChatView(pos, size, scale, peer, ChatSurface.Float);
    }

    private string _draft = string.Empty;
    private bool _refocusComposer;
    private string _newPeer = string.Empty;
    private string _friendFilter = string.Empty;
    private bool _showNewChat;
    /// <summary>Slide progress of the new-message dropdown, 0 (hidden) to 1 (at rest) — the
    /// settings dropdown's motion, stepped through ReducedMotionPolicy.Step.</summary>
    private float _newChatT;
    /// <summary>The "send a mod" picker overlay (the Messages entry point beside the mod
    /// drawer's block): lists the tablet's mod snapshot, searchable, for the open conversation's
    /// peer. Toggled from the status bar's Messages header; closes on pick, outside click,
    /// right click, or the header button again.</summary>
    private bool _showSendMod;
    /// <summary>Slide progress of the send-mod dropdown, 0 (hidden above the app area) to 1
    /// (at rest at the top of the app area) — the settings dropdown's motion, stepped through
    /// ReducedMotionPolicy.Step so reduced motion snaps.</summary>
    private float _sendModT;
    private string _sendModFilter = string.Empty;
    private string? _sendModResult;
    private bool _sendModResultOk;
    /// <summary>The per-peer sync menu (block animations/sounds/everything, unpair) — open
    /// only while a PAIRED conversation is on screen and its header "Sync" pill was clicked.</summary>
    private bool _syncMenuOpen;
    /// <summary>The app-specific SETTINGS dropdown (Security/MessagesSettingsMenu): toggled by
    /// the cog header action (MessagesHeaderProvider), slides down from the top of the app area
    /// over the Messages content, dismissed by an outside left click or a right click. Hosts
    /// the Messages-only settings (the new-message popups switch) that used to live in the
    /// global Settings screen.</summary>
    private bool _settingsOpen;
    /// <summary>Slide progress of the settings dropdown, 0 (hidden above the app area) to 1
    /// (at rest at the top of the app area). Stepped through ReducedMotionPolicy.Step so
    /// reduced motion snaps.</summary>
    private float _settingsT;
    /// <summary>Row ✕ buttons whose left-click PRESS was seen (pressed this frame or still
    /// held). The close fires on RELEASE inside the ✕; geometry-resolved clicks have no ImGui
    /// item to own state, so this set is the press memory. Keyed by the per-row ID.</summary>
    private readonly HashSet<uint> _closePressed = new();
    /// <summary>The ✕ slide-out animation (pure model in Security/RowSlide.cs): a clicked
    /// conversation slides left and fades, then its row is removed.</summary>
    private readonly RowSlide _rowSlide = new();
    /// <summary>One-frame latch: the picker was just opened, so its first draw forces a fresh
    /// friend-list read and does not treat the opening click as an outside click.</summary>
    private bool _friendPickerJustOpened;
    private readonly FriendListService _friends = new();
    /// <summary>Per-conversation arrival animation state: how many messages were present last
    /// frame, the newest message id then, wall-clock start (TickCount64 ms), the index of
    /// the first new message, and the bottom-lock latch — persisted across frames so the slide
    /// measurement, stagger and lock survive past the arrival frame. Wall-clock (not
    /// accumulated dt) keeps the speed right even when the tablet chat and a popped-out window
    /// draw the same conversation.</summary>
    /// <summary>Per-conversation chat flow: per-message eased slide state (see ChatFlow) plus
    /// the bottom-lock latch. The flow keys per peer; the latch lives beside it, PER SURFACE
    /// (tablet vs float) because the two draw the same conversation in separate scroll
    /// children — a shared latch let one surface's pin overwrite the other's scroll.</summary>
    private readonly Dictionary<string, ChatFlow> _chatFlow = new();
    private readonly Dictionary<BottomPinKey, bool> _stickLatch = new();
    /// <summary>The newest visible message id each surface+peer showed last frame: a CHANGED id
    /// is a genuine arrival (re-arm the pin); the same id never re-arms.</summary>
    private readonly Dictionary<BottomPinKey, string?> _lastSeenNewest = new();

    // Per-frame reuse for the chat flow's id/height vectors (grown on demand, never shrunk).
    private string[] _flowIds = Array.Empty<string>();
    private float[] _flowHeights = Array.Empty<float>();

    // Memoised message wrap: (message Id, column width, bubble width, scale) -> measured slot.
    // Wrap work (WrapText + Split + per-line CalcTextSize) is the hottest per-frame cost in the
    // chat; the result only changes when the message, the layout width or the scale changes.
    private readonly Dictionary<(string Id, float Width, float BubbleW, float Scale), float> _slotCache = new();
    private readonly List<(string Id, float Width, float BubbleW, float Scale)> _slotEpoch = new();

    // Marketplace link chips: the message body scan is memoised in a SIBLING cache with the SAME
    // key tuple as the wrap slots (cleared in the same epoch-clear block); the metadata cache
    // feeds the chip's og:title label and its loading spinner. The scan runs from the chat draw
    // so nothing per-frame regexes.
    private readonly Dictionary<(string Id, float Width, float BubbleW, float Scale), ChatLink[]> _linkCache = new();

    /// <summary>Per-line "holds a card" flags from the latest LayoutChips (draw and measure must
    /// agree on which lines are card-height). Invalid between calls — read right after one.</summary>
    private IReadOnlyList<bool> CardLines = Array.Empty<bool>();

    /// <summary>Last-seen <see cref="LinkMetaCache.Version"/>: catches app-fed metadata changes
    /// (bridge thread) that the plugin's own fetch queue never reports.</summary>
    private long _linkMetaVersionSeen;

    /// <summary>URLs whose "Download with Wardrobe" button was clicked this session (the chip
    /// draws the button's "Queued" feedback until the app stages the download).</summary>
    private readonly HashSet<string> _queuedDownloads = new(StringComparer.Ordinal);

    /// <summary>The fullscreen image preview (null = closed): the og:image URL whose thumbnail
    /// was clicked on an embed card. Drawn last in Draw() so it sits over everything.</summary>
    private string? _previewImage;
    private readonly LinkMetaCache _linkMeta = LinkMetaCache.Shared;
    private readonly HttpClient _linkHttp = WardrobeBridge.Security.RemoteFetch.NewClient(MarketplaceFetchPolicy.FetchTimeout);
    private readonly ConcurrentQueue<(string Url, LinkMeta Meta)> _linkMetaDone = new();
    /// <summary>Links the user clicked this session: their chip shows the "Queued" feedback.</summary>
    private readonly HashSet<string> _queuedLinks = new(StringComparer.Ordinal);
    /// <summary>Spinner phase (radians) for the loading chips: accumulated once per frame from
    /// the frame delta; frozen on a static ring while reduced motion is on.</summary>
    private float _spinnerPhase;
    /// <summary>Last frame's app-alive value (the waiting subtitle changes slot heights, so a
    /// flip drops the wrap-slot memo).</summary>
    private bool? _linksDimPrev;
    private long _linkPumpStamp;

    /// <summary>[anim] diagnostics on/off: the WARDROBE_DEBUG_ANIM env var (read once). No
    /// rebuild needed to flip it — set it before launching the game.</summary>
    private static bool _animDebugEnabled() => Environment.GetEnvironmentVariable("WARDROBE_DEBUG_ANIM") == "1";

    /// <summary>Heartbeat for [anim]: one line every 2s even when fully settled, so a silent
    /// log distinguishes "flow idle" from "diagnostic not drawn".</summary>
    private long _animLastLog;
    private bool _animLogGate() => (Environment.TickCount64 - _animLastLog) > 2000 && (_animLastLog = Environment.TickCount64) > 0;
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

    // Baked emoji atlas for the astral catalog glyphs (U+1F300+): ImGui's 16-bit glyph ranges
    // can't carry them, so the picker and whole-body emoji bubbles draw pictures instead of
    // text. Lazily loaded on first draw; unavailable atlas -> everything stays text.
    private readonly EmojiAtlas _emojiAtlas;

    /// <summary>HTTP client for the link-card thumbnails (tight timeout; no auto redirects).</summary>
    private readonly System.Net.Http.HttpClient _cardHttp = WardrobeBridge.Security.RemoteFetch.NewClient(TimeSpan.FromSeconds(15));

    /// <summary>The embed cards' item pictures, downloaded once and cached by URL. The download
    /// path is the marketplace policy (NOT the tablet's Supabase/fonts UrlValidator — a
    /// marketplace CDN was permanently rejected there, the card's gray box).</summary>
    private readonly RemoteImages _cardImages;

    /// <summary>Marketplace-validated image bytes for a card thumbnail (null = rejected or
    /// failed). Same redirect-following and size caps as RemoteFetch, but the URL admission is
    /// MarketplaceFetchPolicy.ValidateImageDownload.</summary>
    private byte[]? TryGetCardImageBytes(string url, out string? error)
    {
        error = null;
        var current = MarketplaceFetchPolicy.ValidateImageDownload(url);
        if (current is null)
        {
            error = "URL not allowed";
            return null;
        }
        try
        {
            var response = _cardHttp.SendAsync(new HttpRequestMessage(HttpMethod.Get, current), HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult();
            try
            {
                var hops = 0;
                while ((int)response.StatusCode is >= 300 and < 400 && hops < WardrobeBridge.Security.UrlValidator.MaxRedirects)
                {
                    var next = response.Headers.Location?.OriginalString;
                    var resolved = next is null ? null : MarketplaceFetchPolicy.ValidateImageDownload(new Uri(current, next).AbsoluteUri);
                    if (resolved is null)
                    {
                        error = "Redirect not allowed";
                        return null;
                    }
                    current = resolved;
                    hops++;
                    response.Dispose();
                    response = _cardHttp.SendAsync(new HttpRequestMessage(HttpMethod.Get, current), HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult();
                }
                if (!response.IsSuccessStatusCode)
                {
                    error = $"HTTP {(int)response.StatusCode}";
                    return null;
                }
                if (response.Content.Headers.ContentLength is { } len && len > MarketplaceFetchPolicy.MaxImageBytes)
                {
                    error = "Image too large";
                    return null;
                }
                using var ms = new MemoryStream();
                using var stream = response.Content.ReadAsStream();
                stream.CopyTo(ms);
                if (ms.Length > MarketplaceFetchPolicy.MaxImageBytes)
                {
                    error = "Image too large";
                    return null;
                }
                return ms.ToArray();
            }
            finally { response.Dispose(); }
        }
        catch (Exception e)
        {
            error = e.Message;
            return null;
        }
    }

    public MessagesScreen(ITextureProvider textures, IPluginLog log, Configuration config, MessengerService? messenger)
    {
        _textures = textures;
        _log = log;
        _config = config;
        _messenger = messenger;
        _emojiAtlas = new EmojiAtlas(textures, log);
        _cardImages = new RemoteImages(textures, log, _cardHttp, "wardrobe-linkcards", "[LinkCard]", TryGetCardImageBytes);
    }

    public void Draw(Vector2 contentPos, Vector2 contentSize, float scale)
    {
        DrawContent(contentPos, contentSize, scale);
        // The app-specific settings dropdown (Security/MessagesSettingsMenu) draws LAST — its own
        // child host paints over the conversation list / chat, the same overlay discipline the
        // friend picker and sync menu use. Anchored to the app-window CARD rect (the padded
        // content rect is AppPadding inside it) so it hangs from the top of the app area.
        var cardPadX = TabletChrome.AppPaddingX(scale);
        var cardPadY = TabletChrome.AppPaddingY(scale);
        var cardPos = contentPos - new Vector2(cardPadX, cardPadY);
        var cardSize = contentSize + new Vector2(cardPadX * 2f, cardPadY * 2f);
        DrawSettingsMenu(cardPos, cardSize, scale);
    }

    private void DrawContent(Vector2 contentPos, Vector2 contentSize, float scale)
    {
        _previewScale = scale;
        PumpGifDecodes();
        // Keep the friend cache warm while the Messages screen is open: Get() refreshes at most
        // once per FriendListService.CacheSeconds, so the picker always opens on near-fresh data
        // instead of forcing a game read at open time.
        _ = _friends.Get();
        if (_messenger is null)
        {
            DrawEmptyShell(contentPos, contentSize, scale, "Whisper is unavailable.");
            return;
        }
        var dl = ImGui.GetWindowDrawList();

        // Two separate bubbles with a gap: the conversation list on the left, the chat on the
        // right. The chat bubble's left edge flows out of the selected conversation row like a
        // speech balloon rooted at that row. No fills — outlines only, over the wallpaper.
        // Phone shape: no side-by-side split. The list fills the whole screen until a
        // conversation is opened, then the chat takes over full-screen; back to the list is the
        // status bar's "<" header action (no in-app pill); no speech-balloon edge.
        const float gapScale = 10f;                       // gap between the two bubbles
        // The app-window card: BeginAppContent hands us the card's padded inner rect, so the
        // card itself is AppPadding bigger on every side. The outlines hug the CARD edge (not
        // the padded content edge) and the chat content is laid out inside them with the same
        // inset — content never reaches past the outline.
        var cardPadX = TabletChrome.AppPaddingX(scale);
        var cardPadY = TabletChrome.AppPaddingY(scale);
        var cardPos = contentPos - new Vector2(cardPadX, cardPadY);
        var cardSize = contentSize + new Vector2(cardPadX * 2f, cardPadY * 2f);
        // Content inset inside an outline card: keeps the composer/rows/strokes off the edge.
        var inset = CardInset(scale);
        // Corner radius of the outlines: the app-window card's own radius, so the outlines and
        // the card's rounded corners (TabletPanel's MaskAppCorners, same radius) coincide
        // instead of the mask clipping the outline's arcs.
        var cardRadius = 14f * scale;
        // Outlines use the shared readable-stroke treatment (lifted Track + outer hairline).
        var bubbleOutline = TabletChrome.OutlineFor();

        if (TabletPanel.NarrowLayout)
        {
            // Phone shape: one full-screen bubble (list or chat, never side by side) with the
            // same outline treatment as the tablet's bubbles, on the app-window card edge.
            var full = cardPos;
            var fullSize = cardSize;
            dl.AddRect(full, full + fullSize, TabletChrome.GuiColor(TabletChrome.WithAlpha(bubbleOutline.Stroke, 0.40f)), cardRadius, ImDrawFlags.RoundCornersAll, 3f * scale);
            dl.AddRect(full, full + fullSize, TabletChrome.GuiColor(bubbleOutline.Stroke), cardRadius, ImDrawFlags.RoundCornersAll, 1.5f * scale);
            if (_peer is null)
            {
                DrawConversationList(full + new Vector2(inset, inset), fullSize - new Vector2(inset * 2f), scale, full, fullSize);
                return;
            }

            // Full-screen chat: drawn inside the plain outline above (the balloon edge needs a
            // list to root at). No in-app back pill: the status bar's "<" header action is the
            // in-app back (MessagesScreen.CloseConversationOrBack), so the phone keeps no
            // duplicated back-to-list pill of its own.
            DrawChatFull(full + new Vector2(inset), fullSize - new Vector2(inset * 2f), scale, _peer);
            // Friend picker (status bar "+") over the phone chat: the list column (which hosts
            // the picker) is not drawn when the phone shows a full-screen chat, so the picker is
            // anchored to the top-right of the phone's content area here.
            if (_showNewChat || _newChatT > 0.001f)
                DrawFriendDropdown(full, fullSize, scale);
            if (_showSendMod || _sendModT > 0.001f)
                DrawSendModPicker(full, fullSize, scale);
            DrawImagePreview();
            return;
        }

        var gap = gapScale * scale;
        var listOuterW = MathF.Max(150f * scale, cardSize.X * 0.34f);
        var chatPos = new Vector2(cardPos.X + listOuterW + gap, cardPos.Y);
        var chatSize = new Vector2(cardSize.X - listOuterW - gap, cardSize.Y);

        // 1) List bubble: NO outline in any state. With nothing selected its right edge and the
        // chat bubble's left edge read as two stray lines mid-card; with a chat open the same
        // pair reappears beside the balloon. The app-card outline frames the list side; the
        // chat side keeps its speech-balloon outline (rooted at the selected row) only.
        var listRect = new Vector4(cardPos.X, cardPos.Y, listOuterW, cardSize.Y);
        var listMin = new Vector2(listRect.X, listRect.Y);
        var listMax = new Vector2(listRect.X + listRect.Z, listRect.Y + listRect.W);
        DrawConversationList(listMin + new Vector2(inset), new Vector2(listRect.Z - inset * 2f, listRect.W - inset * 2f), scale, cardPos, cardSize);

        // 2) Chat bubble with the speech-balloon edge.
        _rootFallbackY = cardPos.Y + cardSize.Y * 0.5f;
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
            // Nothing selected: NO inner chat bubble outline either — same two-stray-lines
            // problem as the list bubble; the app-card outline already frames everything.
            ImGui.PushStyleColor(ImGuiCol.Text, TabletChrome.GuiColor(TabletChrome.Muted));
            ImGui.SetCursorScreenPos(new Vector2(chatPos.X + 12f * scale, chatPos.Y + 12f * scale));
            ImGui.TextUnformatted("Select a conversation or start a new one.");
            ImGui.SetCursorScreenPos(new Vector2(chatPos.X + 12f * scale, chatPos.Y + chatSize.Y - 26f * scale));
            // Wrap width so the privacy note breaks inside the card instead of running past
            // its right edge (it is clipped there by the app-content clip).
            ImGui.PushTextWrapPos(chatPos.X + chatSize.X - 12f * scale);
            ImGui.TextUnformatted("Messages are stored locally on your PC — not collected or tracked.");
            ImGui.PopTextWrapPos();
            ImGui.PopStyleColor();
            return;
        }
        DrawChatBubble(chatPos, chatSize, scale, _peer, _rootY);
        DrawImagePreview();
    }

    /// <summary>
    /// The Messages app's SETTINGS dropdown (Security/MessagesSettingsMenu): toggled by the
    /// header cog action, slides down from the top of the app area over the Messages content
    /// (ease-out, ~140ms; reduced motion snaps through ReducedMotionPolicy.Step). Its own
    /// transparent child host created after the list/chat children so it paints over them and
    /// owns the mouse (the friend picker / sync menu's overlay discipline). Rows: one per
    /// app-specific setting (the New-message popups switch, <c>Configuration.MessengerPopupsEnabled</c>);
    /// the master "Whisper" kill switch stays in the global Settings screen. Dismissed by an
    /// outside left click or a right click; a click on a status-bar header pill is the bar's
    /// own (the cog toggles the dropdown, the other pills keep their actions).
    /// </summary>
    private void DrawSettingsMenu(Vector2 cardPos, Vector2 cardSize, float scale)
    {
        var cardMin = cardPos;
        var cardMax = cardPos + cardSize;
        var dt = Math.Clamp(ImGui.GetIO().DeltaTime, 0f, 0.1f);
        _settingsT = ReducedMotionPolicy.Step(_settingsT, _settingsOpen ? 1f : 0f, dt,
            MessagesSettingsMenu.SlideSeconds, ReducedMotionPolicy.Enabled);
        if (_settingsT <= 0.001f && !_settingsOpen)
            return;

        var rows = MessagesSettingsMenu.Rows(_config.MessengerPopupsEnabled);
        var layout = MessagesSettingsMenu.Layout(cardMin, cardMax, scale, rows.Count);
        var offsetY = MessagesSettingsMenu.SlideOffset(layout.Min.Y, layout.Max.Y - layout.Min.Y, _settingsT);
        var panel = MessagesSettingsMenu.Slide(layout.Panel, offsetY);
        var slidRows = new Rect[layout.Rows.Count];
        for (var i = 0; i < slidRows.Length; i++)
            slidRows[i] = new Rect(layout.Rows[i].Min + new Vector2(0f, offsetY), layout.Rows[i].Max + new Vector2(0f, offsetY));

        // Dismissal: outside left click, or a right click anywhere (the overlay family's rule).
        // A header pill click is the bar's own — the cog's action toggles the state, so it is
        // never treated as an outside click here.
        var mouse = ImGui.GetMousePos();
        var inside = MessagesSettingsMenu.Inside(mouse, panel);
        if (MessagesSettingsMenu.Dismisses(inside, StatusBar.IsOnHeaderAction(mouse),
                ImGui.IsMouseClicked(ImGuiMouseButton.Left), ImGui.IsMouseClicked(ImGuiMouseButton.Right)))
        {
            _settingsOpen = false;
        }

        var pad = MessagesSettingsMenu.Pad * scale;
        // Drop shadow under the panel (the app-window card's own treatment: the same offset
        // a few pixels down, a theme token — never a raw colour) so the card reads as a layer
        // ABOVE the list it covers instead of a same-tone patch on it. The host rect grows by
        // the shadow's drop so the host's clip never cuts it off.
        const float shadowDropUnits = 4f;
        var shadowDrop = shadowDropUnits * scale;
        var hostMargin = 2f * scale;
        var hostMin = panel.Min - new Vector2(hostMargin);
        var hostMax = panel.Max + new Vector2(hostMargin, hostMargin + shadowDrop);
        // The panel is a floating card (MessagesSettingsMenu.Layout: MaxWidth cap, SideMargin
        // either side, TopOffset below the card's top) so its outline and shadow never touch
        // the header row or the app edges. Clamp the host to the app-window area above so a
        // lowered panel can never clip against the parent's bottom edge.
        hostMin.X = MathF.Max(hostMin.X, cardMin.X - hostMargin);
        hostMax.X = MathF.Min(hostMax.X, cardMax.X + hostMargin);
        hostMax.Y = MathF.Min(hostMax.Y, cardMax.Y + hostMargin);
        var hostFlags = ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse
            | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoSavedSettings;
        var (baseColors, baseVars) = TabletChrome.StyleDepth();
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        var hostBegan = false;
        try
        {
            ImGui.SetCursorScreenPos(hostMin);
            hostBegan = true;
            ImGui.BeginChild("##msgs-settings-host", hostMax - hostMin, false, hostFlags);
            var dl = ImGui.GetWindowDrawList();
            var radius = MessagesSettingsMenu.Radius * scale;

            // Panel glass: the outlined-solid recipe the friend picker / sync menu / overflow
            // popup use (opaque Surface, soft + full themed stroke) — no raw colours, theme
            // tokens only. The shadow is drawn FIRST, under the card: the outline's dark
            // hairline token at the app card's own shadow strength (no raw hex).
            var outline = TabletChrome.OutlineFor();
            dl.AddRectFilled(panel.Min + new Vector2(0f, shadowDrop), panel.Max + new Vector2(0f, shadowDrop),
                TabletChrome.GuiColor(TabletChrome.WithAlpha(outline.Hairline, 0.40f)), radius);
            dl.AddRectFilled(panel.Min, panel.Max, TabletChrome.GuiColor(TabletChrome.Surface), radius);
            dl.AddRect(panel.Min, panel.Max, TabletChrome.GuiColor(TabletChrome.WithAlpha(outline.Stroke, 0.40f)), radius, ImDrawFlags.RoundCornersAll, 3f * scale);
            dl.AddRect(panel.Min, panel.Max, TabletChrome.GuiColor(outline.Stroke), radius, ImDrawFlags.RoundCornersAll, 1.5f * scale);

            // Title line: the small muted eyebrow above the rows. It is drawn SMALLER than the
            // row label (MessagesSettingsMenu.TitleScale) so the label stays the loudest line
            // in the card, and it starts on the same inner padding as everything else.
            var lineH = ImGui.GetTextLineHeight();
            var titleLineH = lineH * MessagesSettingsMenu.TitleScale;
            var titleBand = MessagesSettingsMenu.TitleHeight * scale;
            dl.AddText(ImGui.GetFont(), ImGui.GetFontSize() * MessagesSettingsMenu.TitleScale,
                new Vector2(panel.Min.X + pad, panel.Min.Y + pad + (titleBand - titleLineH) * 0.5f),
                TabletChrome.GuiColor(TabletChrome.Muted), MessagesSettingsMenu.Title);

            // Rows: label + muted description on the left, the shared toggle on the right. The
            // full row is one hit target (the whole row flips the switch, like the global
            // Settings rows did); the toggle is submitted after it so it owns its own click.
            const float toggleH = 24f;                       // TabletChrome.Toggle's default height
            const float toggleW = toggleH * 1.75f;           // its default track width
            var toggleGap = 12f * scale;                     // text ↔ toggle breathing room
            var textMaxW = panel.Max.X - pad - toggleW - toggleGap - (panel.Min.X + pad);
            for (var i = 0; i < rows.Count && i < slidRows.Length; i++)
            {
                var r = rows[i];
                var row = slidRows[i];
                ImGui.SetCursorScreenPos(row.Min);
                var rowHit = ImGui.InvisibleButton("##msgs-settings-row-" + r.Id, new Vector2(row.Width, row.Height));
                var hovered = ImGui.IsItemHovered();
                if (hovered)
                    dl.AddRectFilled(row.Min, row.Max, TabletChrome.GuiColor(TabletChrome.RowHover), 8f * scale);

                // Label + description: the label's top and the description's bottom are the same
                // RowPadY inside the row (MessagesSettingsMenu.RowTextBand), so the pair is
                // centred in the row and the description has real breathing room under the label.
                var (labelTop, descBottom) = MessagesSettingsMenu.RowTextBand(row, scale);
                var label = FitText(r.Label, textMaxW);
                var sub = FitText(r.Subtitle, textMaxW);
                dl.AddText(new Vector2(row.Min.X, labelTop),
                    TabletChrome.GuiColor(TabletChrome.Text), label);
                dl.AddText(new Vector2(row.Min.X, descBottom - lineH),
                    TabletChrome.GuiColor(TabletChrome.Muted), sub);

                // The shared toggle at its default (unscaled) size — the same call the global
                // Settings rows make; it centres on the row and is right-aligned on the card's
                // one inner padding.
                ImGui.SetCursorScreenPos(new Vector2(panel.Max.X - pad - toggleW, row.Min.Y + (row.Height - toggleH) * 0.5f));
                var toggleClicked = TabletChrome.Toggle("##msgs-settings-toggle-" + r.Id, r.Value);
                if (toggleClicked || rowHit)
                    FlipSettingRow(r.Id);
            }
        }
        finally
        {
            if (hostBegan)
                ImGui.EndChild();
            ImGui.PopStyleVar();
        }
        TabletChrome.RestoreStyleDepth(baseColors, baseVars, "MessagesScreen.SettingsMenu");
    }

    /// <summary>Ellipsises <paramref name="text"/> to fit <paramref name="maxWidth"/> (the same
    /// tail-truncation the Settings rows use at the phone width).</summary>
    private static string FitText(string text, float maxWidth)
    {
        if (maxWidth <= 0f || ImGui.CalcTextSize(text).X <= maxWidth)
            return text;
        while (text.Length > 4 && ImGui.CalcTextSize(text).X > maxWidth)
            text = text[..^4] + "...";
        return text;
    }

    /// <summary>Flips one of the dropdown's settings rows. The new-message popups switch is
    /// <c>Configuration.MessengerPopupsEnabled</c>; the inbound handler in Plugin reads it live
    /// per message, so the flip only persists (no teardown, nothing queued to dump).</summary>
    private void FlipSettingRow(string rowId)
    {
        if (rowId == MessagesSettingsMenu.PopupsRowId)
        {
            _config.MessengerPopupsEnabled = !_config.MessengerPopupsEnabled;
            _config.Save(Plugin.PluginInterface);
        }
    }

    /// <summary>Screen Y the speech-bubble edge should root at: the selected row's current
    /// on-screen centre when available, else the chat bubble's vertical middle.</summary>
    private float RootTargetY()
        => _selectedRowCenterY ?? _rootFallbackY;

    /// <summary>
    /// The "New message" dropdown (the status bar's "+" header action): the SAME in-app
    /// dropdown presentation as the settings menu (MessagesSettingsMenu.NewChatLayout —
    /// card-centred floating card, MaxWidth cap, Surface fill + drop shadow + double outline,
    /// eyebrow title, slide-down ease-out with the reduced-motion snap, own transparent child
    /// host grown by the shadow drop and clamped to the card) with a search field that filters
    /// the game's friend list live, the friend rows (name + right-aligned muted world/online
    /// status, name ellipsised to fit) and the manual "Start Name@World" row at the bottom
    /// while the filter reads like a Name@World entry. Picking a row opens that conversation.
    /// Dismissed by an outside left click or a right click; a status-bar header pill is the
    /// bar's own (the "+" toggles the overlay on its release).
    /// </summary>
    private void DrawFriendDropdown(Vector2 cardPos, Vector2 cardSize, float scale)
    {
        var cardMin = cardPos;
        var cardMax = cardPos + cardSize;
        var dt = Math.Clamp(ImGui.GetIO().DeltaTime, 0f, 0.1f);
        _newChatT = ReducedMotionPolicy.Step(_newChatT, _showNewChat ? 1f : 0f, dt,
            MessagesSettingsMenu.SlideSeconds, ReducedMotionPolicy.Enabled);
        if (_newChatT <= 0.001f && !_showNewChat)
            return;

        // The frame the picker was opened: force a fresh friend-list read and skip the
        // outside-click close (the opening click landed on the status bar's "+").
        var justOpened = _friendPickerJustOpened;
        _friendPickerJustOpened = false;

        // Friend list (online first, filtered) + whether the filter reads like a manual
        // Name@World entry (the manual row sits last, as a row in the same menu).
        var friends = FriendListService.Filter(justOpened ? _friends.Refresh() : _friends.Get(), _friendFilter);
        var manualRow = FriendListService.LooksLikeNameAtWorld(_friendFilter);
        const int rowsVisible = 5;
        var reserveRows = Math.Min(rowsVisible,
            (int)MathF.Floor((cardSize.Y - MessagesSettingsMenu.TopOffset * scale - MessagesSettingsMenu.Pad * scale * 2f
                - MessagesSettingsMenu.TitleHeight * scale - MessagesSettingsMenu.TitleGap * scale
                - MessagesSettingsMenu.SearchRowHeight * scale - MessagesSettingsMenu.SearchRowGap * scale
                - (manualRow ? MessagesSettingsMenu.RowHeight * scale + MessagesSettingsMenu.RowGap * scale : 0f))
                / (MessagesSettingsMenu.RowHeight * scale + MessagesSettingsMenu.RowGap * scale)));
        if (reserveRows < 1)
            reserveRows = 1;
        var layout = MessagesSettingsMenu.NewChatLayout(cardMin, cardMax, scale,
            Math.Min(Math.Max(friends.Count, 1), reserveRows), manualRow);
        var offsetY = MessagesSettingsMenu.SlideOffset(layout.Min.Y, layout.Max.Y - layout.Min.Y, _newChatT);
        var panel = MessagesSettingsMenu.Slide(layout.Panel, offsetY);

        // Dismissal: outside left click, or a right click anywhere (the overlay family's rule).
        // A header pill click is the bar's own — the "+" toggles the state.
        var mouse = ImGui.GetMousePos();
        var inside = MessagesSettingsMenu.Inside(mouse, panel);
        if (!justOpened && MessagesSettingsMenu.Dismisses(inside, StatusBar.IsOnHeaderAction(mouse),
                ImGui.IsMouseClicked(ImGuiMouseButton.Left), ImGui.IsMouseClicked(ImGuiMouseButton.Right)))
        {
            _showNewChat = false;
            return;
        }

        var pad = MessagesSettingsMenu.Pad * scale;
        const float shadowDropUnits = 4f;
        var shadowDrop = shadowDropUnits * scale;
        var hostMargin = 2f * scale;
        var hostMin = panel.Min - new Vector2(hostMargin);
        var hostMax = panel.Max + new Vector2(hostMargin, hostMargin + shadowDrop);
        hostMin.X = MathF.Max(hostMin.X, cardMin.X - hostMargin);
        hostMax.X = MathF.Min(hostMax.X, cardMax.X + hostMargin);
        hostMax.Y = MathF.Min(hostMax.Y, cardMax.Y + hostMargin);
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
            DrawFriendDropdownBody(panel, layout, friends, manualRow, offsetY, scale);
        }
        finally
        {
            if (hostBegan)
                ImGui.EndChild();
            ImGui.PopStyleVar();
        }
        TabletChrome.RestoreStyleDepth(baseColors, baseVars, "MessagesScreen.FriendDropdown");
    }

    /// <summary>The friend dropdown's contents: panel glass, title eyebrow, search field,
    /// friend rows and the manual "Start Name@World" row. Must be called inside the
    /// "##msgs-friend-host" child window so the panel, its widgets and its draw list all render
    /// above the conversation rows.</summary>
    private void DrawFriendDropdownBody(Rect panel, MenuLayout layout, IReadOnlyList<FriendEntry> friends,
        bool manualRow, float offsetY, float scale)
    {
        var panelMin = panel.Min;
        var panelMax = panel.Max;
        var pad = MessagesSettingsMenu.Pad * scale;
        var radius = MessagesSettingsMenu.Radius * scale;
        var dl = ImGui.GetWindowDrawList();
        var outline = TabletChrome.OutlineFor();
        // Panel glass: the SAME recipe as the settings / send-mod dropdowns (shadow, Surface
        // fill, soft + full themed stroke) — theme tokens only, no raw colours.
        dl.AddRectFilled(panelMin + new Vector2(0f, 4f * scale), panelMax + new Vector2(0f, 4f * scale),
            TabletChrome.GuiColor(TabletChrome.WithAlpha(outline.Hairline, 0.40f)), radius);
        dl.AddRectFilled(panelMin, panelMax, TabletChrome.GuiColor(TabletChrome.Surface), radius);
        dl.AddRect(panelMin, panelMax, TabletChrome.GuiColor(TabletChrome.WithAlpha(outline.Stroke, 0.40f)), radius, ImDrawFlags.RoundCornersAll, 3f * scale);
        dl.AddRect(panelMin, panelMax, TabletChrome.GuiColor(outline.Stroke), radius, ImDrawFlags.RoundCornersAll, 1.5f * scale);
        var lineH = ImGui.GetTextLineHeight();
        var titleLineH = lineH * MessagesSettingsMenu.TitleScale;
        var titleBand = MessagesSettingsMenu.TitleHeight * scale;
        dl.AddText(ImGui.GetFont(), ImGui.GetFontSize() * MessagesSettingsMenu.TitleScale,
            new Vector2(panelMin.X + pad, panelMin.Y + pad + (titleBand - titleLineH) * 0.5f),
            TabletChrome.GuiColor(TabletChrome.Muted), MessagesSettingsMenu.NewChatTitle);

        // Search field: narrows the friends and doubles as the manual Name@World entry.
        // (Submitted BEFORE the list so typing keeps keyboard focus.)
        var search = MessagesSettingsMenu.SearchRect(panel, scale);
        ImGui.SetCursorScreenPos(search.Min);
        ImGui.SetNextItemWidth(search.Width);
        ImGui.PushStyleColor(ImGuiCol.FrameBg, TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Track, 0.55f)));
        ImGui.InputTextWithHint("##msgs-friend-filter", "Name@World or search", ref _friendFilter, 64);
        ImGui.PopStyleColor();
        // The filter doubles as the manual entry when it looks like "Name@World".
        _newPeer = FriendListService.LooksLikeNameAtWorld(_friendFilter) ? _friendFilter.Trim() : string.Empty;

        // Friend rows: the first reserved row's slot down to the manual row (or the panel pad).
        var rowH = layout.Rows[0].Height;
        var rowW = layout.Rows[0].Width;
        var rowsTop = layout.Rows[0].Min.Y + offsetY;
        var manualSlot = manualRow ? layout.Rows[^1] : default;
        var rowsBottom = manualRow
            ? manualSlot.Min.Y + offsetY - MessagesSettingsMenu.RowGap * scale
            : panel.Max.Y - pad;
        var rowsH = MathF.Max(rowH, rowsBottom - rowsTop);
        var changed = false;
        ImGui.SetCursorScreenPos(new Vector2(panelMin.X + pad, rowsTop));
        ImGui.PushStyleColor(ImGuiCol.ChildBg, TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Surface, 0f)));
        // NoScrollbar: the friend dropdown's rail is hidden too (wheel scroll still works).
        ImGui.BeginChild("##msgs-friend-rows", new Vector2(rowW, rowsH), false, ImGuiWindowFlags.NoScrollbar);
        var rowDl = ImGui.GetWindowDrawList();
        if (friends.Count == 0)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, TabletChrome.GuiColor(TabletChrome.Muted));
            ImGui.TextWrapped(_friends.Unavailable
                ? "Friend list unavailable — open your in-game friend list once, then tap + again."
                : "No friends found.");
            ImGui.PopStyleColor();
        }
        else
        {
            foreach (var f in friends)
            {
                var p = ImGui.GetCursorScreenPos();
                var label = $"{f.Name}@{f.World}";
                ImGui.PushID(f.Key);
                var hit = ImGui.InvisibleButton("##friend", new Vector2(rowW, rowH));
                var hovered = ImGui.IsItemHovered();
                rowDl.AddRectFilled(p, p + new Vector2(rowW, rowH),
                    TabletChrome.GuiColor(hovered ? TabletChrome.RowHover : TabletChrome.WithAlpha(TabletChrome.Surface, 0f)), 6f * scale);
                // Online dot: green when StatusIconId != 0, muted track otherwise.
                var dotC = f.Online ? TabletChrome.Green : TabletChrome.WithAlpha(TabletChrome.Track, 0.8f);
                rowDl.AddCircleFilled(new Vector2(p.X + 8f * scale, p.Y + rowH * 0.5f), 3.5f * scale, TabletChrome.GuiColor(dotC));
                // Name + right-aligned muted secondary (world · online status), the name
                // ellipsised to fit so the two never overlap.
                var sub = f.Online ? "Online" : "Offline";
                var subW = ImGui.CalcTextSize(sub).X + 10f * scale;
                var nameMaxW = MathF.Max(0f, rowW - 18f * scale - 8f * scale - subW);
                rowDl.AddText(new Vector2(p.X + 18f * scale, p.Y + (rowH - lineH) * 0.5f),
                    TabletChrome.GuiColor(TabletChrome.Text), FitText(label, nameMaxW));
                rowDl.AddText(new Vector2(p.X + rowW - subW - 2f * scale, p.Y + (rowH - lineH) * 0.5f),
                    TabletChrome.GuiColor(TabletChrome.Muted), sub);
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
        // when the game's friend list doesn't know it. Styled as the last row of the menu.
        if (!changed && manualRow)
        {
            var mp = new Vector2(panelMin.X + pad, manualSlot.Min.Y + offsetY);
            var manual = _newPeer.Trim();
            ImGui.SetCursorScreenPos(mp);
            var clicked = ImGui.InvisibleButton("##msgs-new-peer-manual", new Vector2(rowW, rowH));
            var hovered = ImGui.IsItemHovered();
            dl.AddRectFilled(mp, mp + new Vector2(rowW, rowH),
                TabletChrome.GuiColor(hovered ? TabletChrome.RowHover : TabletChrome.WithAlpha(TabletChrome.Surface, 0f)), 6f * scale);
            dl.AddText(new Vector2(mp.X + 8f * scale, mp.Y + (rowH - lineH) * 0.5f),
                TabletChrome.GuiColor(hovered ? TabletChrome.Text : TabletChrome.Muted), FitText("Start " + manual, rowW - 16f * scale));
            if (clicked)
            {
                OpenConversation(manual);
                _showNewChat = false;
                _newPeer = string.Empty;
                _friendFilter = string.Empty;
            }
        }
    }

    /// <summary>
    /// The per-peer sync menu for a PAIRED conversation: the block rows (animations / sounds /
    /// everything) and Unpair, from <see cref="SyncMenu.ItemsFor"/>. Same overlay discipline
    /// as the friend dropdown — its own transparent child host created after ##msgs-list so it
    /// paints over the rows and owns the mouse — anchored top-right under the header "Sync"
    /// pill. Outside-click or right-click closes; a click on a status-bar pill reaches the bar
    /// (so the Sync pill itself can toggle the menu). Row clicks route through
    /// <see cref="SyncMenu.AfterClick"/> into <see cref="MessengerService.Sync"/>; Unpair
    /// revokes via a sync.cancel envelope.
    /// </summary>
    private void DrawSyncMenu(Vector2 pillP, float width, float listTop, float scale)
    {
        var peer = _peer!;
        var state = _messenger!.Sync.StateOf(peer);
        var blocks = _messenger!.Sync.BlocksFor(peer);
        var rows = SyncMenu.ItemsFor(state, blocks, _messenger!.MirrorEnabledByUs(peer));
        if (rows is null)
        {
            _syncMenuOpen = false; // unpaired mid-open: nothing to show
            return;
        }
        var pad = 8f * scale;
        var rowH = ImGui.GetFrameHeight();
        var panelW = MathF.Min(width - 4f * scale, 220f * scale);
        var pillW = ImGui.GetFrameHeight() * PillShrink(scale) + 8f * scale;
        var listLeft = pillP.X - width + pillW + 2f * scale;
        var panelX = MathF.Max(pillP.X + pillW - panelW, listLeft);
        var panelMin = new Vector2(panelX, listTop);
        var headerH = ImGui.GetTextLineHeight() + 6f * scale;
        var panelH = pad + headerH + rows.Count * (rowH + 2f * scale) + pad;
        var panelMax = panelMin + new Vector2(panelW, panelH);

        // Outside/right click closes (status-bar pill clicks are the bar's).
        var mouse = ImGui.GetMousePos();
        var insidePanel = mouse.X >= panelMin.X && mouse.X <= panelMax.X && mouse.Y >= panelMin.Y && mouse.Y <= panelMax.Y;
        if (!insidePanel && !StatusBar.IsOnHeaderAction(mouse) && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            _syncMenuOpen = false;
            return;
        }
        if (ImGui.IsMouseClicked(ImGuiMouseButton.Right))
        {
            _syncMenuOpen = false;
            return;
        }

        // Own transparent child host: paints above the list child and receives hover there.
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
            ImGui.BeginChild("##msgs-sync-host", hostMax - hostMin, false, hostFlags);
            var dl = ImGui.GetWindowDrawList();

            // Panel glass: the same outlined-solid recipe as the friend dropdown.
            var outline = TabletChrome.OutlineFor();
            dl.AddRectFilled(panelMin, panelMax, TabletChrome.GuiColor(TabletChrome.Surface), 10f * scale);
            dl.AddRect(panelMin, panelMax, TabletChrome.GuiColor(TabletChrome.WithAlpha(outline.Stroke, 0.40f)), 10f * scale, ImDrawFlags.RoundCornersAll, 3f * scale);
            dl.AddRect(panelMin, panelMax, TabletChrome.GuiColor(outline.Stroke), 10f * scale, ImDrawFlags.RoundCornersAll, 1.5f * scale);

            // Header: "Block from them:".
            ImGui.SetCursorScreenPos(new Vector2(panelMin.X + pad, panelMin.Y + pad));
            ImGui.PushStyleColor(ImGuiCol.Text, TabletChrome.GuiColor(TabletChrome.Muted));
            ImGui.TextUnformatted(SyncMenu.Title);
            ImGui.PopStyleColor();

            // Rows: checkbox squares + labels; dangerous row styled via the outline stroke.
            var rowW = panelW - pad * 2f;
            for (var i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                var rp = new Vector2(panelMin.X + pad, panelMin.Y + pad + headerH + i * (rowH + 2f * scale));
                ImGui.SetCursorScreenPos(rp);
                ImGui.PushID("syncrow" + r.Id);
                var hit = ImGui.InvisibleButton("##syncrow", new Vector2(rowW, rowH));
                var hovered = ImGui.IsItemHovered();
                dl.AddRectFilled(rp, rp + new Vector2(rowW, rowH),
                    TabletChrome.GuiColor(hovered && !r.Disabled ? TabletChrome.RowHover : TabletChrome.WithAlpha(TabletChrome.Surface, 0f)), 6f * scale);
                // Checkbox: track square + accent tick when checked; mute the whole row when
                // disabled (the Everything state owns the flags).
                var box = 10f * scale;
                var boxMin = new Vector2(rp.X + 6f * scale, rp.Y + (rowH - box) * 0.5f);
                var boxMax = boxMin + new Vector2(box, box);
                var ink = r.Disabled ? TabletChrome.Muted : TabletChrome.Text;
                dl.AddRect(boxMin, boxMax, TabletChrome.GuiColor(TabletChrome.WithAlpha(ink, 0.6f)), 3f * scale, ImDrawFlags.RoundCornersAll, 1.4f * scale);
                if (r.Checked)
                {
                    dl.AddLine(new Vector2(boxMin.X + 2f * scale, boxMin.Y + box * 0.55f),
                        new Vector2(boxMin.X + box * 0.38f, boxMax.Y - 2f * scale), TabletChrome.GuiColor(TabletChrome.Accent), 1.6f * scale);
                    dl.AddLine(new Vector2(boxMin.X + box * 0.38f, boxMax.Y - 2f * scale),
                        new Vector2(boxMax.X - 2f * scale, boxMin.Y + box * 0.22f), TabletChrome.GuiColor(TabletChrome.Accent), 1.6f * scale);
                }
                var lineH = ImGui.GetTextLineHeight();
                dl.AddText(new Vector2(rp.X + box + 10f * scale, rp.Y + (rowH - lineH) * 0.5f),
                    TabletChrome.GuiColor(r.Disabled ? TabletChrome.Muted : TabletChrome.Text), r.Label);
                if (hit && !r.Disabled)
                {
                    switch (SyncMenu.ActionFor(r.Id))
                    {
                        case SyncMenu.RowAction.Unpair:
                            var reply = _messenger!.Sync.LocalAction(peer, SyncPairs.Event.Revoke, approve: false);
                            if (reply is not null)
                                _messenger!.SendEnvelope(peer, reply);
                            _messenger!.ForgetMirrorFor(peer);
                            _syncMenuOpen = false;
                            break;
                        case SyncMenu.RowAction.ToggleLiveMirror:
                            _messenger!.ToggleMirror(peer);
                            break;
                        default:
                            var newBlocks = SyncMenu.AfterClick(blocks, r.Id);
                            _messenger!.Sync.SetBlocks(peer, newBlocks);
                            break;
                    }
                }
                ImGui.PopID();
            }
        }
        finally
        {
            if (hostBegan)
                ImGui.EndChild();
            ImGui.PopStyleVar();
        }
        TabletChrome.RestoreStyleDepth(baseColors, baseVars, "MessagesScreen.SyncMenu");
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
        // Backing: this theme's Surface alpha can be low (glass themes), which let conversation
        // rows bleed straight through the dropdown (user screenshot). Use the outlined-solid
        // recipe instead — fully opaque Surface — matching the standardized modal treatment.
        dl.AddRectFilled(panelMin, panelMax, TabletChrome.GuiColor(TabletChrome.Surface), 10f * scale);
        dl.AddRect(panelMin, panelMax, TabletChrome.GuiColor(TabletChrome.WithAlpha(outline.Stroke, 0.40f)), 10f * scale, ImDrawFlags.RoundCornersAll, 3f * scale);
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
        ImGui.PushStyleColor(ImGuiCol.ChildBg, TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Surface, 0f)));
        // NoScrollbar: the friend dropdown's rail is hidden too (wheel scroll still works).
        ImGui.BeginChild("##msgs-friend-rows", new Vector2(panelW - pad * 2f, rowsH), false, ImGuiWindowFlags.NoScrollbar);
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
                    TabletChrome.GuiColor(hovered ? TabletChrome.RowHover : TabletChrome.WithAlpha(TabletChrome.Surface, 0f)), 6f * scale);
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

    // ---- "Send a mod" picker overlay ----------------------------------------------------

    /// <summary>Opens (or closes) the "Send a mod to a friend" picker — the Messages app's
    /// second entry point beside the mod drawer's block. The picker lists the mods this player
    /// owns (<see cref="TabletModCache.Latest"/>, the tablet's own snapshot: the draw path
    /// never walks Penumbra IPC or disk), filtered by a search box; picking a mod offers it to
    /// the OPEN conversation's peer through <see cref="MessengerService.ProposeModTransfer"/>
    /// and reports the outcome in one honest line. Toggles the SAME overlay, so the header
    /// button opens and closes it.</summary>
    public void ToggleSendModPicker()
    {
        _showSendMod = !_showSendMod;
        if (_showSendMod)
        {
            _sendModFilter = string.Empty;
            _sendModResult = null;
            _sendModResultOk = false;
            _showNewChat = false;
            _syncMenuOpen = false;
            _settingsOpen = false;
        }
    }

    /// <summary>
    /// Draws the "Send a mod" dropdown over the app card: the SAME floating-card presentation
    /// as the settings dropdown (MessagesSettingsMenu.SendModLayout — card-centred, MaxWidth cap,
    /// Surface fill + drop shadow + double outline, eyebrow title, slide-down ease-out with the
    /// reduced-motion snap, own transparent child host grown by the shadow drop and clamped to
    /// the card) plus a search field, the mod rows (full-row hit target, hover wash, name +
    /// right-aligned subtitle with the name ellipsised to fit) and the reserved outcome line.
    /// The row click offers the mod to the OPEN conversation's peer and reports the result in
    /// the outcome band; nothing is sent until the receiver accepts. Dismissed by an outside
    /// left click or a right click; a status-bar header pill is the bar's own (the Send mod
    /// pill toggles the overlay on its release).
    /// </summary>
    private void DrawSendModPicker(Vector2 cardPos, Vector2 cardSize, float scale)
    {
        var cardMin = cardPos;
        var cardMax = cardPos + cardSize;
        var dt = Math.Clamp(ImGui.GetIO().DeltaTime, 0f, 0.1f);
        _sendModT = ReducedMotionPolicy.Step(_sendModT, _showSendMod ? 1f : 0f, dt,
            MessagesSettingsMenu.SlideSeconds, ReducedMotionPolicy.Enabled);
        if (_sendModT <= 0.001f && !_showSendMod)
            return;

        var snapshot = TabletModCache.Latest;
        var rows = BuildPickerRows(snapshot);
        var visible = ModSendPickerModel.Filter(rows, _sendModFilter);
        // Rows visible in the list region: the row height is the bar's frame height and the
        // region fits 5 rows (same as before); reserved layout rows = 5 so the panel height is
        // stable as the wheel scrolls the list child.
        const int rowsVisible = 5;
        // The reserved rows are clamped to what the app card can actually show (phone shape):
        // the panel then fits the card instead of running past its bottom edge.
        var reserveRows = Math.Min(rowsVisible,
            (int)MathF.Floor((cardSize.Y - MessagesSettingsMenu.TopOffset * scale - MessagesSettingsMenu.Pad * scale * 2f
                - MessagesSettingsMenu.TitleHeight * scale - MessagesSettingsMenu.TitleGap * scale
                - MessagesSettingsMenu.SearchRowHeight * scale - MessagesSettingsMenu.SearchRowGap * scale
                - MessagesSettingsMenu.ResultRowHeight * scale)
                / (MessagesSettingsMenu.RowHeight * scale + MessagesSettingsMenu.RowGap * scale)));
        if (reserveRows < 1)
        {
            _showSendMod = false;
            return;
        }
        var layout = MessagesSettingsMenu.SendModLayout(cardMin, cardMax, scale, reserveRows);
        var offsetY = MessagesSettingsMenu.SlideOffset(layout.Min.Y, layout.Max.Y - layout.Min.Y, _sendModT);
        var panel = MessagesSettingsMenu.Slide(layout.Panel, offsetY);

        // Dismissal: outside left click, or a right click anywhere (the overlay family's rule).
        // A header pill click is the bar's own — the Send mod pill toggles the state.
        var mouse = ImGui.GetMousePos();
        var inside = MessagesSettingsMenu.Inside(mouse, panel);
        if (MessagesSettingsMenu.Dismisses(inside, StatusBar.IsOnHeaderAction(mouse),
                ImGui.IsMouseClicked(ImGuiMouseButton.Left), ImGui.IsMouseClicked(ImGuiMouseButton.Right)))
        {
            _showSendMod = false;
        }

        var pad = MessagesSettingsMenu.Pad * scale;
        // Drop shadow under the panel (same treatment as the settings dropdown / app-window
        // card): a theme token, never a raw colour. The host rect grows by the shadow's drop so
        // the host's clip never cuts it off.
        const float shadowDropUnits = 4f;
        var shadowDrop = shadowDropUnits * scale;
        var hostMargin = 2f * scale;
        var hostMin = panel.Min - new Vector2(hostMargin);
        var hostMax = panel.Max + new Vector2(hostMargin, hostMargin + shadowDrop);
        hostMin.X = MathF.Max(hostMin.X, cardMin.X - hostMargin);
        hostMax.X = MathF.Min(hostMax.X, cardMax.X + hostMargin);
        hostMax.Y = MathF.Min(hostMax.Y, cardMax.Y + hostMargin);
        var hostFlags = ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse
            | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoSavedSettings;
        var (baseColors, baseVars) = TabletChrome.StyleDepth();
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        var hostBegan = false;
        try
        {
            ImGui.SetCursorScreenPos(hostMin);
            hostBegan = true;
            ImGui.BeginChild("##msgs-sendmod-host", hostMax - hostMin, false, hostFlags);
            DrawSendModPickerBody(panel, layout, snapshot, visible, offsetY, scale);
        }
        finally
        {
            if (hostBegan)
                ImGui.EndChild();
            ImGui.PopStyleVar();
        }
        TabletChrome.RestoreStyleDepth(baseColors, baseVars, "MessagesScreen.SendModPicker");
    }

    private void DrawSendModPickerBody(Rect panel, MenuLayout layout, IReadOnlyList<TabletModRow>? snapshot,
        IReadOnlyList<ModPickerRow> visible, float offsetY, float scale)
    {
        var panelMin = panel.Min;
        var panelMax = panel.Max;
        var dl = ImGui.GetWindowDrawList();
        var pad = MessagesSettingsMenu.Pad * scale;
        var radius = MessagesSettingsMenu.Radius * scale;

        // Panel glass: the SAME recipe as the settings dropdown (shadow, Surface fill, soft +
        // full themed stroke) — theme tokens only, no raw colours.
        var outline = TabletChrome.OutlineFor();
        dl.AddRectFilled(panelMin + new Vector2(0f, 4f * scale), panelMax + new Vector2(0f, 4f * scale),
            TabletChrome.GuiColor(TabletChrome.WithAlpha(outline.Hairline, 0.40f)), radius);
        dl.AddRectFilled(panelMin, panelMax, TabletChrome.GuiColor(TabletChrome.Surface), radius);
        dl.AddRect(panelMin, panelMax, TabletChrome.GuiColor(TabletChrome.WithAlpha(outline.Stroke, 0.40f)), radius, ImDrawFlags.RoundCornersAll, 3f * scale);
        dl.AddRect(panelMin, panelMax, TabletChrome.GuiColor(outline.Stroke), radius, ImDrawFlags.RoundCornersAll, 1.5f * scale);

        // Title eyebrow: small muted line, same as the settings dropdown.
        var lineH = ImGui.GetTextLineHeight();
        var titleLineH = lineH * MessagesSettingsMenu.TitleScale;
        var titleBand = MessagesSettingsMenu.TitleHeight * scale;
        dl.AddText(ImGui.GetFont(), ImGui.GetFontSize() * MessagesSettingsMenu.TitleScale,
            new Vector2(panelMin.X + pad, panelMin.Y + pad + (titleBand - titleLineH) * 0.5f),
            TabletChrome.GuiColor(TabletChrome.Muted), MessagesSettingsMenu.SendModTitle);

        // Search field FIRST so typing keeps focus while the rows below redraw: full inner
        // width, themed FrameBg Track (same recipe as the old picker).
        var search = MessagesSettingsMenu.SearchRect(panel, scale);
        ImGui.SetCursorScreenPos(search.Min);
        ImGui.SetNextItemWidth(search.Width);
        ImGui.PushStyleColor(ImGuiCol.FrameBg, TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Track, 0.55f)));
        ImGui.InputTextWithHint("##msgs-sendmod-filter", "Search your mods", ref _sendModFilter, 64);
        ImGui.PopStyleColor();

        // Rows: the scrolling list child occupies the first reserved row's slot and the region
        // down to the outcome band.
        var firstRow = layout.Rows[0];
        var rowsTop = firstRow.Min.Y + offsetY;
        var result = MessagesSettingsMenu.ResultRect(panel, scale);
        var rowsH = MathF.Max(firstRow.Height, result.Min.Y - rowsTop - MessagesSettingsMenu.RowGap * scale);
        var rowW = panel.Width - pad * 2f;
        var rowH = firstRow.Height;
        var peer = _peer;
        var peerLabel = peer is null ? "your friend" : PeerLabel(peer);
        ImGui.SetCursorScreenPos(new Vector2(panel.Min.X + pad, rowsTop));
        ImGui.PushStyleColor(ImGuiCol.ChildBg, TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Surface, 0f)));
        ImGui.BeginChild("##msgs-sendmod-rows", new Vector2(rowW, rowsH), false, ImGuiWindowFlags.NoScrollbar);
        var rowDl = ImGui.GetWindowDrawList();
        var changed = false;
        if (peer is null)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, TabletChrome.GuiColor(TabletChrome.Muted));
            ImGui.TextWrapped("Open a conversation first — pick who to send to, then choose a mod.");
            ImGui.PopStyleColor();
        }
        else if (visible.Count == 0)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, TabletChrome.GuiColor(TabletChrome.Muted));
            ImGui.TextWrapped(snapshot is null || snapshot.Count == 0
                ? "No mods loaded yet — open Mods once, then try again."
                : "No mods match that search.");
            ImGui.PopStyleColor();
        }
        else
        {
            // The name ellipsises before the right-aligned subtitle: the widest name is the
            // row minus both 8px insets and the widest possible subtitle's room — measured per
            // row against the ACTUAL subtitle so a long name yields to whatever is on its row.
            foreach (var r in visible)
            {
                var p = ImGui.GetCursorScreenPos();
                ImGui.PushID("sendmod:" + r.Directory);
                var hit = ImGui.InvisibleButton("##sendmod-row", new Vector2(rowW, rowH));
                var hovered = ImGui.IsItemHovered();
                rowDl.AddRectFilled(p, p + new Vector2(rowW, rowH),
                    TabletChrome.GuiColor(hovered ? TabletChrome.RowHover : TabletChrome.WithAlpha(TabletChrome.Surface, 0f)), 6f * scale);
                var sub = ModSendPickerModel.Subtitle(r);
                var subW = sub.Length > 0 ? ImGui.CalcTextSize(sub).X + 10f * scale : 0f;
                var nameMaxW = MathF.Max(0f, rowW - 16f * scale - subW);
                rowDl.AddText(new Vector2(p.X + 8f * scale, p.Y + (rowH - lineH) * 0.5f),
                    TabletChrome.GuiColor(TabletChrome.Text), FitText(r.Name, nameMaxW));
                if (sub.Length > 0)
                {
                    rowDl.AddText(new Vector2(p.X + rowW - subW - 2f * scale, p.Y + (rowH - lineH) * 0.5f),
                        TabletChrome.GuiColor(TabletChrome.Muted), sub);
                }

                if (hit)
                {
                    string? reject = null;
                    var ok = _messenger is not null && _messenger.ProposeModTransfer(peer, r.Directory, r.Name, out reject);
                    reject ??= string.Empty;
                    _sendModResultOk = ok;
                    _sendModResult = ok
                        ? $"Offered \"{r.Name}\" to {peerLabel} — waiting for them to accept."
                        : ModSendPickerModel.RejectLine(reject, peerLabel);
                    changed = true;
                }
                ImGui.PopID();
                if (changed) break;
            }
        }
        ImGui.EndChild();
        ImGui.PopStyleColor();

        // Outcome line: bottom-aligned inside the reserved band so the panel height never
        // changes with a result (green ok / muted failure).
        if (_sendModResult is not null)
        {
            var resultTextH = MathF.Min(ImGui.CalcTextSize(_sendModResult, false, result.Width).Y, result.Height);
            ImGui.SetCursorScreenPos(new Vector2(result.Min.X, result.Max.Y - resultTextH));
            ImGui.PushStyleColor(ImGuiCol.Text, TabletChrome.GuiColor(_sendModResultOk ? TabletChrome.Green : TabletChrome.Muted));
            ImGui.PushTextWrapPos(result.Max.X);
            ImGui.TextWrapped(_sendModResult);
            ImGui.PopTextWrapPos();
            ImGui.PopStyleColor();
        }
    }

    /// <summary>The pure row projection: the tablet's mod snapshot becomes picker rows.</summary>
    private static List<ModPickerRow> BuildPickerRows(IReadOnlyList<TabletModRow>? snapshot)
    {
        if (snapshot is null || snapshot.Count == 0)
            return new List<ModPickerRow>();
        var rows = new List<ModPickerRow>(snapshot.Count);
        foreach (var m in snapshot)
        {
            if (string.IsNullOrWhiteSpace(m.Directory))
                continue;
            rows.Add(new ModPickerRow(m.Directory, string.IsNullOrWhiteSpace(m.Name) ? ModSendPickerModel.FolderName(m.Directory) : m.Name, m.Author, m.Version));
        }
        return rows;
    }

    /// <summary>Display label for a peer key: the name part of 'name@world', or the key as-is.</summary>
    private static string PeerLabel(string peer)
    {
        var at = peer.IndexOf('@');
        return at > 0 ? peer[..at] : peer;
    }

    private void DrawEmptyShell(Vector2 contentPos, Vector2 contentSize, float scale, string message)
    {
        ImGui.PushStyleColor(ImGuiCol.Text, TabletChrome.GuiColor(TabletChrome.Muted));
        ImGui.SetCursorScreenPos(contentPos + new Vector2(8f * scale, 8f * scale));
        ImGui.TextUnformatted(message);
        ImGui.PopStyleColor();
    }

    // ---- conversation list -------------------------------------------------------------

    private void DrawConversationList(Vector2 pos, Vector2 size, float scale, Vector2 cardPos, Vector2 cardSize)
    {
        var dl = ImGui.GetWindowDrawList();
        var x = pos.X;
        var y = pos.Y;

        // Header row: the "Messages" title pill and the "+" new-message pill are GONE — the
        // status bar's header strip carries the app name and the "+" now (the app must not
        // duplicate them inside its card). The old header band's height is NOT kept as a
        // spacer (user: "slim that gap at the top to match the gap at the bottom"): leaving it
        // in put the first row noticeably farther from the card's top than the bottom padding
        // below the last row. The list now starts at the content top, so the child's own
        // WindowPadding is the WHOLE top gap — the same padding that shows below the last
        // row. The friend picker still anchors to the top-right corner where the "+" used to sit.
        var pillW = ImGui.GetFrameHeight() * PillShrink(scale) + 8f * scale;
        var pillP = new Vector2(x + size.X - pillW - 2f * scale, y);
        // The list starts at the content top and keeps its full height: the friend dropdown is
        // a pure overlay drawn after the rows, so opening it never shifts the list.
        var listY = y;
        var listH = MathF.Max(20f, pos.Y + size.Y - listY);
        ImGui.SetCursorScreenPos(new Vector2(x, listY));
        ImGui.PushStyleColor(ImGuiCol.ChildBg, TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Surface, 0f)));
        // NoScrollbar: the rail/thumb is invisible in Messages (user directive) — wheel
        // scrolling still works; only the BAR is disabled.
        ImGui.BeginChild("##msgs-list", new Vector2(size.X, listH), false, ImGuiWindowFlags.NoScrollbar);
        var rowDl = ImGui.GetWindowDrawList();
        // NOTE: no blanket "clear press memory when the mouse is up" here — on the RELEASE
        // frame the mouse is up, and clearing before the row loop would wipe the very press
        // the release is supposed to consume (the first implementation's click-vanishing
        // bug). Per-row stale cleanup below handles abandoned presses.
        var convs = _messenger!.Conversations.ToList();
        // Slide-out dismissals: advance every running row; finished ones drop from the
        // conversation list here (in-memory only — history stays on disk).
        foreach (var gone in _rowSlide.Advance(Math.Clamp(ImGui.GetIO().DeltaTime, 0f, 0.1f)))
        {
            _messenger!.Remove(gone);
            if (string.Equals(_peer, gone, StringComparison.OrdinalIgnoreCase))
                _peer = null;
        }
        // Row count changed (slide finished): rebuild the list and skip drawing ghosts.
        convs.RemoveAll(c => _rowSlide.IsDone(c.Peer));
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

        // Google Messages colours unknown-contact discs from a small stable palette; here the
        // palette is derived from the theme tokens instead of raw hues (House rule: no raw
        // colour literals in draw code), so a custom theme's palette flows through the discs.
        // Six slots: the four app accents full-strength, then two softened mixes (an accent
        // tinted over Track, so the chip still carries the theme's hue at reduced saturation)
        // to round out the palette. Stable per contact. Body-on-color keeps initials readable
        // on every slot.
        static Vector4 DiscFor(string peer)
        {
            uint seed = 0;
            foreach (var ch in peer) seed = seed * 31u + ch;
            return (seed % 6u) switch
            {
                0 => AppTheme.Wardrobe.Accent,                       // teal (Wardrobe)
                1 => AppTheme.AetherLens.Accent,                     // warm pink (AetherLens)
                2 => AppTheme.Penumbra.Accent,                       // violet (Penumbra)
                3 => TabletChrome.Accent,                            // active theme accent
                4 => SoftMix(AppTheme.AetherLens.Accent, 0.55f),     // rose-tinted Track
                _ => SoftMix(TabletChrome.Accent, 0.55f),            // teal-tinted Track
            };
        }

        // A softened accent: the hue keeps its identity but leans toward the current theme's
        // Track, so the disc reads as a tint rather than a flat accent and stays legible in
        // both dark and light palettes.
        static Vector4 SoftMix(Vector4 accent, float amount)
        {
            var track = TabletChrome.Track;
            return new Vector4(
                track.X + (accent.X - track.X) * amount,
                track.Y + (accent.Y - track.Y) * amount,
                track.Z + (accent.Z - track.Z) * amount,
                1f);
        }

        foreach (var c in convs)
        {
            // Sliding rows draw shifted left with fading ink; their hit target shrinks with
            // them (the row button still occupies the layout slot so the list never reflows
            // mid-animation — the visual slide reads, the layout is stable until removal).
            var (slideProg, slideOff, slideAlpha) = _rowSlide.StateOf(c.Peer, scale);
            var sliding = slideProg > 0f;
            var p = ImGui.GetCursorScreenPos();
            if (sliding)
                p = new Vector2(p.X - slideOff, p.Y);
            ImGui.PushID(c.Peer);
            var hit = ImGui.InvisibleButton("##row", new Vector2(rowW, rowH));
            // Layout anchor: the hover close button below submits its OWN item (advancing the
            // cursor); without restoring, rows would shift down whenever the ✕ appeared and
            // shift back when it vanished — the "hover animation" jiggle — and the moving ✕
            // slid away from clicks. Everything after this point must land the cursor back HERE.
            var cursorAfterRow = ImGui.GetCursorScreenPos();
            var hovered = ImGui.IsItemHovered();
            var isActive = string.Equals(_peer, c.Peer, StringComparison.OrdinalIgnoreCase);
            var isPopped = IsPoppedOut?.Invoke(c.Peer) == true;
            // Selected rows take the accent wash; popped-out ones (never selected at the same
            // time — popping deselects) get a neutral fill so the two states read distinctly.
            if (isActive || hovered || isPopped)
            {
                var fill = TabletChrome.GuiColor(isActive ? TabletChrome.AccentDim : TabletChrome.RowHover);
                if (sliding) fill = TabletChrome.GuiColor(TabletChrome.WithAlpha(isActive ? TabletChrome.AccentDim : TabletChrome.RowHover, slideAlpha));
                rowDl.AddRectFilled(p, p + new Vector2(rowW, rowH), fill, 14f * scale);
            }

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
                if (last.Length > 12) last = last[..12] + "…";
                last = last.Replace('\n', ' ');
                rowDl.AddText(new Vector2(textX, p.Y + 28f * scale), TabletChrome.GuiColor(TabletChrome.Muted), last);
            }

            // Hover close button, on the RIGHT side of the row (hover-only): removes the
            // conversation from the LIST without deleting its persisted history (closing hides
            // the chat; reopening the user reloads the file). The ✕ ink is muted and brightens
            // on hover.
            //
            // This is deliberately NOT an InvisibleButton: the row button (submitted first,
            // covering the whole row INCLUDING the ✕ zone) can claim the click and starve the
            // close item — two overlapping items fighting over one pointer is exactly the
            // flicker/click-miss family of bugs this button has had twice. Instead the click is
            // resolved by raw geometry + frame mouse state, which no item can steal: the row's
            // own InvisibleButton is defused over the ✕ zone (see its click handler below), and
            // a LEFT-CLICK RELEASE fully inside the ✕ rect closes. Press-inside/release-outside
            // does NOT fire, so dragging through can't misclose.
            var closeRect = ConversationRowHit.CloseRect(p, rowW, rowH, scale);
            var ptr = ImGui.GetIO().MousePos;
            var rowMax = p + new Vector2(rowW, rowH);
            var pointerInRow = ConversationRowHit.PointerInRow(ptr, p, rowMax);
            var pointerInClose = ConversationRowHit.PointerInClose(ptr, closeRect.Min, closeRect.Max);
            var closeHoverNow = pointerInClose && pointerInRow;
            // Track per-row press state so release fires only when the press began here.
            var pressId = ImGui.GetID("##convclose");
            if (closeHoverNow && ImGui.IsMouseDown(ImGuiMouseButton.Left))
            {
                _ = _closePressed.Add(pressId);
            }
            var wasPressed = _closePressed.Contains(pressId);
            if (wasPressed && ImGui.IsMouseReleased(ImGuiMouseButton.Left))
            {
                _closePressed.Remove(pressId);
                if (closeHoverNow)
                {
                    // History stays on disk and comes back when the user opens a chat with
                    // this peer again. The row SLIDES out first (RowSlide): the removal lands
                    // when the animation finishes (or snaps under reduced motion).
                    _rowSlide.Begin(c.Peer, ReducedMotionPolicy.Enabled);
                }
            }
            else if (!closeHoverNow && !ImGui.IsMouseDown(ImGuiMouseButton.Left))
            {
                _closePressed.Remove(pressId); // stale press (pointer left, button up): reset
            }
            if (pointerInRow)
            {
                var cx = closeRect.Min.X + (closeRect.Max.X - closeRect.Min.X) * 0.5f;
                var cy = closeRect.Min.Y + (closeRect.Max.Y - closeRect.Min.Y) * 0.5f;
                var arm = 4.5f * scale;
                var ink = closeHoverNow ? TabletChrome.Text : TabletChrome.Muted;
                var col = TabletChrome.GuiColor(ink);
                rowDl.AddLine(new Vector2(cx - arm, cy - arm), new Vector2(cx + arm, cy + arm), col, 1.4f * scale);
                rowDl.AddLine(new Vector2(cx - arm, cy + arm), new Vector2(cx + arm, cy - arm), col, 1.4f * scale);
            }

            // Hand the cursor back at the row's natural bottom edge: whether or not the ✕
            // submitted an item this frame, the next row starts exactly where it would have
            // without the close button — no list-wide jiggle, and the ✕ stays put under the
            // pointer while the user moves toward it.
            ImGui.SetCursorScreenPos(cursorAfterRow);

            // Right rail: unread count only. The per-conversation clock stamp (last message's
            // time at the top right) is not drawn — rows show name + snippet/side only.
            var rightX = p.X + rowW - 10f * scale;
            if (c.Unread > 0)
            {
                var label = c.Unread > 9 ? "9+" : c.Unread.ToString();
                var tw = ImGui.CalcTextSize(label).X;
                var badgeW = MathF.Max(18f * scale, tw + 10f * scale);
                var badgeH = 18f * scale;
                // Vertically centred in the row now that the time stamp above it is gone.
                var pp = new Vector2(rightX - badgeW, p.Y + (rowH - badgeH) * 0.5f);
                rowDl.AddCircleFilled(pp + new Vector2(badgeW * 0.5f, badgeH * 0.5f), badgeH * 0.5f, TabletChrome.GuiColor(TabletChrome.Accent));
                rowDl.AddText(pp + new Vector2((badgeW - tw) * 0.5f, (badgeH - ImGui.GetTextLineHeight()) * 0.5f),
                    TabletChrome.GuiColor(TabletChrome.Body), label);
            }
            // The row's own click handler yields to the ✕ zone: on the frame the pointer enters
            // the close zone ImGui's last-item rule may still report the row as hovered/hit, and
            // opening the chat while the user is aiming at its close button is the wrong action.
            if (hit && !pointerInClose && !closeHoverNow)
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
                    RequestBottomPin(new BottomPinKey(ChatSurface.Tablet, c.Peer));
                }
            }
            ImGui.PopID();
        }
        ImGui.EndChild();
        ImGui.PopStyleColor();

        // Friend picker overlay: painted over the list (never pushing it down). Its widgets are
        // submitted after the rows, so clicks stay with the panel.
        if (_showNewChat || _newChatT > 0.001f)
            DrawFriendDropdown(cardPos, cardSize, scale);

        // Sync menu (block rows + Unpair): same overlay discipline, anchored top-right under
        // the status bar's "Sync" pill.
        if (_syncMenuOpen && _peer is not null && SyncPrompt.OpensMenu(_messenger!.Sync.StateOf(_peer)))
            DrawSyncMenu(pillP, size.X, listY, scale);
        else
            _syncMenuOpen = false;

        // "Send a mod" dropdown overlay: the Messages entry point (header action opens it),
        // card-centred like the settings dropdown (it gets the app card rect).
        if (_showSendMod || _sendModT > 0.001f)
            DrawSendModPicker(cardPos, cardSize, scale);
    }

    /// <summary>Scale factor for the phone chat's header pills (back + pop out) and the text
    /// inside them. Only these two pills shrink — bubble text, rows and the composer keep the
    /// global scale.</summary>
    /// <summary>Header-pill shrink factor for the Messages / + / Pop out pill family: was
    /// halved to 0.35, nudged back up to 0.5 ("a little bit bigger"); the label font scales
    /// with the same factor so text always matches the pill size.</summary>
    private static float PillShrink(float scale) => scale * 0.5f;

    /// <summary>
    /// The one header-pill painter for the Messages app (list header and phone chat header
    /// alike): rounded fill (RowHover on hover, Surface at 0.72 otherwise), hairline outline
    /// (Accent when accent, the shared outline stroke otherwise), and the label drawn at the
    /// shrunken pill font, centred in the pill.
    /// </summary>
    private static void DrawHeaderPill(ImDrawListPtr dl, Vector2 p, float w, float h, string label,
        float scale, bool hovered, bool accent)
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
        var tx = p.X + (w - tw) * 0.5f;
        dl.AddText(ImGui.GetFont(), fontSize, new Vector2(tx, p.Y + (h - lineH) * 0.5f),
            TabletChrome.GuiColor(TabletChrome.Text), label);
    }

    /// <summary>
    /// Full-screen chat for the phone shape: the same chat view the bubble draws, with no top
    /// inset for a back pill (there is none — the status bar's "&lt;" is the in-app back). The
    /// single outline bubble is drawn by the caller.
    /// </summary>
    private void DrawChatFull(Vector2 pos, Vector2 size, float scale, string peer)
        => DrawChat(pos, size, scale, peer);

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
        // Corner radius matches the app-window card (and the MaskAppCorners radius), so the
        // outline's arcs sit exactly on the card's rounded corners instead of being clipped.
        const float bevel = 14f;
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
        dl.PathStroke(TabletChrome.GuiColor(TabletChrome.WithAlpha(bubbleOutline.Stroke, 0.40f)), 0, 3.5f * scale);
        dl.PathStroke(outline, 0, 1.5f * scale);

        // Content sits inside the outline stroke: the same 6*scale card inset the list side
        // uses, so the header/pills/message child/composer never touch the outline edge.
        DrawChat(pos + new Vector2(CardInset(scale)), size - new Vector2(CardInset(scale) * 2f), scale, peer);
    }

    /// <summary>Content inset inside an outline card: keeps the chat view (and the list) off
    /// the outline stroke. The caller's outline rect is the app-window card edge.</summary>
    private static float CardInset(float scale) => 6f * scale;

    private void DrawChat(Vector2 pos, Vector2 size, float scale, string peer)
    {
        var conv = _messenger!.Get(peer);
        var dl = ImGui.GetWindowDrawList();
        _messenger.ActivePeer = peer;
        _messenger.MarkRead(peer);

        // Title row (name + Name@World): PHONE shape only. On the tablet shape the user asked
        // for both texts to go ("at the top of the message window in tablet mode, get rid of
        // the name and name@world text") — and the row was only ever there for those texts, so
        // the band's height is reclaimed too: the chat starts clean at the top (headerH = 0,
        // DrawChatView drops its reserved band and the message area gains that height).
        // The phone keeps only the peer key: a smaller muted annotation at the TOP RIGHT of the
        // message window (Security/PhonePeerLabel owns the text/truncation rules) — the name on
        // the left went too ("remove the name on the left of the phone message window"), so the
        // label is the only header text and fits against the full band width.
        var showTitleRow = TabletPanel.NarrowLayout;
        var headerH = showTitleRow ? ImGui.GetFrameHeight() * PillShrink(scale) : 0f;
        if (showTitleRow)
        {
            var peerLabel = PhonePeerLabel.Text(peer);
            if (peerLabel.Length > 0)
            {
                // Smaller than the old name line (half the scale, the header-pill font ratio), muted.
                // Same measure trick as DrawHeaderPill: CalcTextSize at the base size, scaled.
                var s = PillShrink(scale);
                var labelFontSize = ImGui.GetFontSize() * s;
                var labelLineH = ImGui.GetTextLineHeight() * s;
                float Measure(string w) => ImGui.CalcTextSize(w).X * s;
                var bandLeft = pos.X + 4f * scale;
                var bandRight = pos.X + size.X - 4f * scale;
                var label = PhonePeerLabel.Fit(peerLabel, MathF.Max(0f, bandRight - bandLeft), Measure);
                if (label.Length > 0)
                {
                    var lx = PhonePeerLabel.X(bandRight, Measure(label), minX: bandLeft);
                    var ly = PhonePeerLabel.Y(pos.Y, headerH, labelLineH);
                    dl.AddText(ImGui.GetFont(), labelFontSize, new Vector2(lx, ly),
                        TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Muted, 0.85f)), label);
                }
            }
        }

        // That chat is floating in its own window: show a muted placeholder instead of the
        // message list and the (dead) composer. The row click pops it back in. With the tablet
        // title row gone (headerH 0) the placeholder simply centres in the whole chat pane.
        if (IsPoppedOut?.Invoke(peer) == true)
        {
            var line = "This conversation is popped out.";
            var tw = ImGui.CalcTextSize(line).X;
            var lineH = ImGui.GetTextLineHeight();
            dl.AddText(new Vector2(pos.X + MathF.Max(0f, (size.X - tw) * 0.5f), pos.Y + headerH + (size.Y - headerH - lineH) * 0.5f),
                TabletChrome.GuiColor(TabletChrome.Muted), line);
            return;
        }

        // No in-card "Pop out" pill: the status bar's header strip carries it now (the strip
        // only shows pop out/pop in while a conversation is open).
        DrawChatView(pos, size, scale, peer, ChatSurface.Tablet, reserveHeader: showTitleRow);
    }

    /// <summary>
    /// The shared chat view: the scrollable message list, the composer (input, emoji picker,
    /// send) and the emoji picker popup, drawn in the rect <paramref name="pos"/>/<paramref name="size"/>.
    /// Used by the in-tablet chat and by the popped-out floating window so both look and behave
    /// the same. The caller draws its own frame/header around it.
    /// </summary>
    private void DrawChatView(Vector2 pos, Vector2 size, float scale, string peer, ChatSurface surface, bool reserveHeader = true)
    {
        var conv = _messenger!.Get(peer);
        var dl = ImGui.GetWindowDrawList();
        _messenger.ActivePeer = peer;
        _messenger.MarkRead(peer);
        // Link-chip metadata pump (one per frame, whichever surface drew first): drains the
        // background fetch results, advances the spinner phase, invalidates the wrap memo when
        // a result or the app-alive state changes what the chips occupy.
        PumpLinkMeta();

        // The title band above the message list: a pill-height row that used to hold the
        // name + peer texts (the tablet chat pane no longer shows them, so it passes
        // reserveHeader: false and the band is reclaimed — messages start at the top). The
        // phone chat and the popped-out floating window keep the band (default true).
        var headerH = reserveHeader ? ImGui.GetFrameHeight() * PillShrink(scale) : 0f;
        // The composer controls use the same height the text input itself renders at (its
        // ImGui frame height), so the emoji/send pills and the input box line up exactly.
        var inputH = ImGui.GetFrameHeight();
        // Phone shape: lift the composer clear of the window card's rounded bottom edge so the
        // input and pills are never clipped by the corner mask.
        var compLift = TabletPanel.NarrowLayout ? 10f * scale : 0f;
        var messagesY = pos.Y + headerH + 2f * scale;
        var messagesH = MathF.Max(20f, size.Y - headerH - inputH - 6f * scale - compLift);

        ImGui.SetCursorScreenPos(new Vector2(pos.X, messagesY));
        // Zero window padding on the chat child: the message column starts at the child's
        // top-left (contentPos == window pos), so "height of the chat area" is exactly
        // messagesH below and the bottom-anchor spacer can be placed in child-local Y.
        ImGui.PushStyleColor(ImGuiCol.ChildBg, TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Surface, 0f)));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        // NoScrollbar (user directive): the chat history shows no rail/thumb; wheel scrolling and
        // the bottom-pin logic (which reads GetScrollY / GetScrollMaxY) are unaffected by the
        // hidden bar.
        // One chat child per SURFACE: the tablet chat and a float can show the same peer at the
        // same time (a float over the tablet Messages app is unusual but possible), and ImGui
        // children are id-scoped per window — keeping the ids distinct makes the intent explicit
        // and guarantees the two surfaces never share scroll state.
        ImGui.BeginChild(surface == ChatSurface.Float ? "##msgs-chat-float" : "##msgs-chat", new Vector2(size.X, messagesH), false, ImGuiWindowFlags.NoScrollbar);
        // Snapshot: the chat hook may append on the framework thread while we draw.
        var list = conv?.Messages.ToArray() ?? Array.Empty<ChatMessage>();

        // Chat flow: per-message eased slide state lives in ChatFlow (see below); here we only
        // keep the bottom-lock latch per surface+peer. The latch and the fresh-open pin are
        // SEPARATE per surface (tablet vs popped-out float): the two draw the same conversation
        // in different children with different scroll state, and a shared latch/pin made one
        // surface's pin overwrite the other's scroll every frame (the float's wheel was dead).
        var key = new BottomPinKey(surface, peer);
        var latch = _stickLatch.GetValueOrDefault(key, true);
        // This frame's vertical wheel input: the pin may never fight a wheel-up
        // (Security/BottomPin.cs holds the rules; pure and tested).
        var wheel = ImGui.GetIO().MouseWheel;
        var armed = HasPin(key) ? _forceBottomViews[key] : 0;
        var pinned = Security.BottomPin.StickThisFrame(armed, latch, wheel);
        var chatDl = ImGui.GetWindowDrawList();
        var bubbleMaxW = size.X * 0.72f;

        // ---- Per-message flow (ChatFlow): each message is its own element ------------------
        // Every message owns an element whose DRAWN position eases toward its settled layout
        // slot. A new arrival is born at the composer line and glides up while the older
        // elements glide up to make room — nothing snaps, and because the offsets are
        // draw-time only the scroll geometry NEVER changes mid-animation (no scrollbar toggle,
        // no rewrap, no thumb movement). Eviction: only the newest MaxMessages are shown.
        var visCount = Math.Min(list.Length, ChatFlow.MaxMessages);
        var firstVis = list.Length - visCount;
        // Reused buffers (grown on demand): fresh arrays here allocated every frame at up to
        // ChatFlow.MaxMessages entries.
        if (_flowIds.Length < visCount) _flowIds = new string[visCount];
        if (_flowHeights.Length < visCount) _flowHeights = new float[visCount];
        var ids = _flowIds;
        var heights = _flowHeights;
        for (var i = 0; i < visCount; i++)
        {
            ids[i] = list[firstVis + i].Id;
            heights[i] = MeasureMessageSlot(list[firstVis + i], size.X, bubbleMaxW, scale);
        }
        var itemSp = ImGui.GetStyle().ItemSpacing.Y;
        // N messages -> (N-1) inter-slot spacings are consumed inside the flow (each Dummy's
        // ItemSize adds ItemSpacing.Y before the next item); the trailing spacing after the
        // last Dummy does not count toward visible stack height.
        var stackFlowH = visCount > 0 ? heights.Sum() + itemSp * (visCount - 1) : 0f;

        // ARRIVAL re-arm: a genuinely NEW message id re-arms the pin (and with it the follow)
        // for this surface only. Keyed on the newest visible id so a steady-state redraw — the
        // frame after frame of the same conversation — never re-arms, and the user's scroll is
        // never fought (Security/BottomPin.ShouldArmOnArrival, pure/tested).
        var newestId = visCount > 0 ? ids[visCount - 1] : null;
        var seenKey = new BottomPinKey(surface, peer);
        var lastSeen = _lastSeenNewest.GetValueOrDefault(seenKey);
        if (Security.BottomPin.ShouldArmOnArrival(lastSeen, newestId))
        {
            _lastSeenNewest[seenKey] = newestId;
            // First draw of a conversation (lastSeen null) is a fresh open: arm. A changed id is
            // an arrival: arm. Either way the pin is a few frames, then the latch governs.
            if (newestId is not null)
                RequestBottomPin(key);
            armed = HasPin(key) ? _forceBottomViews[key] : 0;
            pinned = Security.BottomPin.StickThisFrame(armed, latch, wheel);
        }

        // BOTTOM ANCHOR (top gap, not bottom): a scroll region lays content out from the TOP.
        // To make the stack sit flush on the composer, the free space must go ABOVE the first
        // bubble — a spacer BELOW the stack only pads the bottom while the bubbles still hug
        // the header (exactly the bug the user kept seeing). composerLift holds the settled
        // stack a few px clear of the composer so the newest bubble rests just above the text
        // box instead of touching it; it is a CONSTANT of the layout (present from the first
        // frame), so it never toggles scrollbar state. User asked for ~5px MORE lift so the
        // newest bubble floats clearly above the text box.
        const float ComposerLiftUnits = 11f;
        var composerLift = ComposerLiftUnits * scale;
        var anchorH = MathF.Max(0f, messagesH - composerLift);
        var flow = _chatFlow.TryGetValue(peer, out var f) ? f : _chatFlow[peer] = new ChatFlow();
        // The global Settings "Reduced motion" preference: on, a new arrival (and every older
        // message's reflow) is at its settled slot the same frame — no birth glide, no fade ramp.
        var offsets = flow.Step(ids, heights, itemSp, anchorH, ImGui.GetIO().DeltaTime,
            reducedMotion: Security.ReducedMotionPolicy.Enabled);

        // Latch re-measurement, AFTER the flow step and only on SETTLED frames (mid-slide the
        // geometry is transient and would misread as "scrolled up", unlocking the follow).
        // Wheeling up on a settled frame clears the latch; wheeling back to the bottom sets it.
        // Forced bottom-pin (conversation opened, message arrival, app re-opened, chat popped
        // out) holds the latch on for a few frames because a freshly (re)created chat child
        // can drop the first frame's SetScrollY and a naive latch would measure the unapplied
        // state as "scrolled up" and never re-attach (exact bug: "snapping to the top when you
        // open the app").
        // Skip the measure on the frame right after growth: the content grew THIS frame, the
        // applied scroll is still against the PREVIOUS content size, so GetScrollY reads low
        // and a naive check would clear the latch — leaving the new message half below the
        // fold. The flow gives us the settled signal: non-zero max offset = mid-motion.
        // The wheel rule lives in Security/BottomPin (pure, tested): a wheel-up always unlocks
        // and outranks the pin, and a frame the user is scrolling never re-measures the latch.
        // A wheel-up consumes any armed fresh-open pin: the user's scroll must never be
        // overwritten on the next frame either (the pin exists only to settle a brand-new child,
        // and the user has already shown they are scrolling history).
        if (Security.BottomPin.WheelUp(wheel) && armed > 0)
        {
            _forceBottomViews.Remove(key);
            armed = 0;
            pinned = false;
        }
        var maxOff = offsets.Length > 0 ? offsets.Max(MathF.Abs) : 0f;
        var grewThisFrame = flow.LastGrowStamp == Environment.TickCount64;
        var settled = maxOff <= 0.5f && !grewThisFrame;
        var mayMeasure = Security.BottomPin.MeasureLatch(pinned, settled, wheel);
        var nearBottom = mayMeasure && Security.BottomPin.NearBottom(ImGui.GetScrollY(), ImGui.GetScrollMaxY(), scale);
        latch = Security.BottomPin.NextLatch(latch, mayMeasure, nearBottom, wheel);
        _stickLatch[key] = latch;

        // Diagnostics ([anim]: gated at runtime by WARDROBE_DEBUG_ANIM=1, always compiled in):
        // proves whether arrivals fire, what the flow is doing, and how long easing takes.
        if (_animDebugEnabled())
        {
            var offStr = string.Join(",", offsets.Select(o => o.ToString("F1")));
            if (visCount > 0 && (offsets.Any(o => MathF.Abs(o) > 0.5f) || _animLogGate()))
                _log.Info($"[anim] n={visCount} t={DateTime.Now:HH:mm:ss.fff} stack={stackFlowH:F1} vp={messagesH:F1} offs=[{offStr}]");
        }

        var topGap = MathF.Max(0f, anchorH - stackFlowH);
        ImGui.BeginGroup();
        for (var i = 0; i < visCount; i++)
        {
            // Every element draws at its settled slot; its per-message offset (usually 0)
            // supplies the eased slide. The fade-in alpha is FRESH-ONLY: keyed off the flow
            // element's birth state (entry.Fresh), so old messages gliding to their new slots
            // stay fully opaque — driving it off |offset| made every bubble flash on send.
            var off = offsets[i];
            var entry = i < flow.Entries.Count ? flow.Entries[i] : null;
            var t = entry is { Fresh: true } && entry.BirthDrop > 1f
                ? 1f - Math.Clamp(MathF.Abs(off) / entry.BirthDrop, 0f, 1f)
                : 1f;
            DrawMessage(chatDl, list[firstVis + i], size.X, bubbleMaxW, scale, t, off);
        }
        ImGui.EndGroup();
        // EndGroup() re-emits the group as one item, so the cursor is one ItemSpacing.Y below
        // the group's bottom edge (the last bubble's Dummy bottom, no trailing spacing).
        var flowBottom = ImGui.GetCursorPosY() - ImGui.GetStyle().ItemSpacing.Y;
        // For a conversation TALLER than the viewport the top gap is 0 and the ordinary
        // bottom-follow scroll logic below handles the pin; nothing further to reserve.

        // Bottom lock (user spec): while the latch is set the view stays glued to the bottom —
        // new messages arrive above the composer, and a new message NEVER unlocks (the latch
        // carries through growth). The latch is cleared only by the user wheeling up while
        // settled, and re-set by wheeling back to the bottom. Pin target is computed from THIS
        // frame's own numbers rather than GetScrollMaxY(): SetScrollY only takes effect at the
        // next BeginChild and is clamped against the previous frame's content size, so a
        // target derived from the stale max can land one frame behind a content change.
        // Writing (stackFlowH + composerLift) - messagesH is the exact bottom-of-content
        // target for every frame; when the stack is shorter than the viewport it clamps to 0.
        if (pinned)
        {
            ImGui.SetScrollY(MathF.Max(0f, stackFlowH + composerLift - messagesH));
            if (armed > 0)
                _forceBottomViews[key] = armed - 1;
        }
        ImGui.EndChild();
        ImGui.PopStyleVar();
        ImGui.PopStyleColor();

        // Composer. All controls are pills of the same height as the text input. Layout: ONE
        // full-width input (Enter sends), the emoji toggle nested INSIDE the box at its right
        // edge (submitted after the input so the button wins hover in its corner), no send
        // pill — the input's hint doubles as the send affordance ("Write a message... ↵").
        // IN-TABLET ONLY: the composer sits 4px higher than the card's bottom inset puts it —
        // the user wants breathing room between the input and the card edge (the popped-out
        // window's composer is NOT shifted; its own bottom padding already reads right).
        var composerShiftUp = IsPoppedOut?.Invoke(peer) == true ? 0f : 4f * scale;
        var compY = pos.Y + size.Y - inputH - compLift - composerShiftUp;
        var emojiW = inputH;
        var inputW = size.X - 4f * scale;
        ImGui.SetCursorScreenPos(new Vector2(pos.X + 2f * scale, compY));
        ImGui.SetNextItemWidth(inputW);
        // After a successful send (Enter or the Send pill) the composer regains keyboard focus
        // automatically: the one-shot flag was set on the send frame, consumed here right
        // before the input so SetKeyboardFocusHere targets the composer.
        if (_refocusComposer)
        {
            _refocusComposer = false;
            ImGui.SetKeyboardFocusHere();
        }
        // Composer frame parity with the message-list card: the tablet chrome disables
        // FrameBorderSize, so ImGui never draws a border and the bare dark FrameBg read as a
        // black box next to the outlined cards. ALSO pin FrameBgHovered/Active: ImGui switches
        // to those when the input is hovered/focused, and the chrome only themes the base —
        // unpinned, the composer changed colour the moment a conversation/input was opened.
        // Track fill in every state + the same OutlineFor() stroke the list card uses.
        ImGui.PushStyleColor(ImGuiCol.FrameBg, TabletChrome.GuiColor(TabletChrome.Track));
        ImGui.PushStyleColor(ImGuiCol.FrameBgHovered, TabletChrome.GuiColor(TabletChrome.Track));
        ImGui.PushStyleColor(ImGuiCol.FrameBgActive, TabletChrome.GuiColor(TabletChrome.Track));
        var submitted = ImGui.InputTextWithHint("##msgs-compose", "Write a message... ↵", ref _draft, MessageCodec.MaxMessageChars, ImGuiInputTextFlags.EnterReturnsTrue);
        ImGui.PopStyleColor(3);
        {
            var cMin = new Vector2(pos.X + 2f * scale, compY);
            var cMax = cMin + new Vector2(inputW, inputH);
            // The composer outline draws AFTER the chat child ended, so the captured window
            // list (captured before the child began) may still carry the child's clip — fetch
            // the CURRENT window's list fresh here so the stroke obeys the composer's own
            // window clip, not the ended child's.
            var composerDl = ImGui.GetWindowDrawList();
            composerDl.AddRect(cMin, cMax, TabletChrome.GuiColor(TabletChrome.OutlineFor().Stroke), 8f * scale,
                ImDrawFlags.RoundCornersAll, 1.5f * scale);
        }

        // Emoji toggle INSIDE the box: overlapping interactive widgets resolve to the LAST
        // submitted for hover, so declaring it after the input makes its rect win hover in
        // its corner while typing elsewhere in the box still edits normally. Padding puts the
        // square glyph chip clear of the rounded corner.
        var ep = new Vector2(pos.X + 2f * scale + inputW - emojiW - 6f * scale, compY + (inputH - emojiW) * 0.5f);
        ImGui.SetCursorScreenPos(ep);
        if (ImGui.InvisibleButton("##msgs-emoji-toggle", new Vector2(emojiW, emojiW)))
            _emojiPickerOpen = !_emojiPickerOpen;
        dl.AddRectFilled(ep, ep + new Vector2(emojiW, emojiW),
            TabletChrome.GuiColor(ImGui.IsItemHovered() ? TabletChrome.RowHover : new Vector4(0f)), 8f * scale);
        var emojiGlyph = "☺";
        dl.AddText(new Vector2(ep.X + (emojiW - ImGui.CalcTextSize(emojiGlyph).X) * 0.5f,
                ep.Y + (emojiW - ImGui.GetTextLineHeight()) * 0.5f),
            TabletChrome.GuiColor(TabletChrome.Text), emojiGlyph);

        if (submitted && !string.IsNullOrWhiteSpace(_draft))
        {
            var body = _draft.Trim();
            _draft = string.Empty;
            _messenger.Send(peer, conv?.Name, body);
            // Keep the caret in the composer after Enter so consecutive messages type without
            // re-clicking: consume next frame, BEFORE the InputText (SetKeyboardFocusHere
            // applies to the next widget submitted after the call).
            _refocusComposer = true;
        }

        // Emoji picker: an overlay in its OWN transparent child window begun AFTER ##msgs-chat
        // (same reason as the friend dropdown above): ImGui renders a parent's draw data before
        // its children's, so a popover painted on this window's draw list lands UNDER the
        // bubbles no matter the call order, and a button on the parent is never hovered because
        // the chat child owns the mouse over its rect. Anchored above the emoji chip; the
        // outside-click dismissal treats the chip's own rect as the toggle.
        var chipTop = new Vector2(pos.X + 2f * scale + inputW - emojiW - 6f * scale, compY);
        var chipRect = new Vector4(chipTop.X, chipTop.Y, chipTop.X + emojiW, chipTop.Y + inputH);
        if (_emojiPickerOpen)
            DrawEmojiPicker(new Vector2(pos.X + 2f * scale, compY - 86f * scale), size.X - 4f * scale, scale, chipRect);
    }

    private void DrawEmojiPicker(Vector2 pos, float width, float scale, Vector4 toggleRect)
    {
        var cols = 9;
        var cell = 22f * scale;
        var rows = (EmojiCatalog.All.Count + cols - 1) / cols;
        var h = rows * cell + 8f * scale;
        // Click outside the picker closes it; the emoji chip's own rect (passed in from the
        // composer) is the toggle, so clicking it doesn't fight the dismissal.
        var toggle = toggleRect;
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
                // Astral catalog glyphs (U+1F300+) draw from the baked emoji atlas: ImGui's glyph
                // ranges are 16-bit, so the font atlas renders them as "?" boxes. BMP entries
                // (heart, star, sparkles, sword) still draw as text from the merged face. The
                // atlas draws only when ready; otherwise the picker keeps its current text.
                var glyphSize = MathF.Min(cell * 0.86f, ImGui.GetTextLineHeight());
                if (EmojiAtlasData.IsAstralGlyph(e.Glyph) &&
                    _emojiAtlas.Draw(dl, c + new Vector2((cell - glyphSize) * 0.5f, (cell - glyphSize) * 0.5f),
                        glyphSize, e.Glyph, TabletChrome.Text))
                    continue;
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
    private void DrawMessage(ImDrawListPtr dl, ChatMessage m, float width, float bubbleMaxW, float scale, float enter = 1f, float colOff = 0f)
    {
        var lineH = ImGui.GetTextLineHeight();
        var pad = 8f * scale;
        // Arrival fade: alpha only — enter 0 -> fully transparent, 1 -> opaque. The slide
        // motion is solely colOff (the element's eased draw offset); keeping the two separate
        // means an OLD message gliding to its new slot never fades, only fresh arrivals do.
        var dy = colOff;
        var alpha = enter;
        var ea = TabletChrome.GuiColor(TabletChrome.Accent); byte eaA = 0xFF;
        var sa = TabletChrome.GuiColor(TabletChrome.Surface); byte saA = 0xFF;
        if (alpha < 1f)
        {
            eaA = saA = (byte)(255f * alpha);
            ea = (ea & 0x00FFFFFFu) | ((uint)eaA << 24);
            sa = (sa & 0x00FFFFFFu) | ((uint)saA << 24);
        }

        if (m.System)
        {
            var text = m.Body.Replace('\n', ' ');
            var tw = ImGui.CalcTextSize(text).X;
            var p = ImGui.GetCursorScreenPos();
            var col = TabletChrome.GuiColor(TabletChrome.Muted);
            if (alpha < 1f) col = (col & 0x00FFFFFFu) | ((uint)(byte)(255f * alpha) << 24);
            dl.AddText(new Vector2(p.X + MathF.Max(0f, (width - tw) * 0.5f), p.Y + 4f * scale + dy), col, text);
            var wrap = MathF.Max(1f, MathF.Ceiling(tw / MathF.Max(40f, width - 16f * scale)));
            // Full-height slot from frame one: the arrival motion is the whole column's offset
            // (DrawChatView), not this slot growing — so old messages ride up with the stack.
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
                if (alpha < 1f) tint = (0x00FFFFFFu & tint) | ((uint)(byte)(255f * alpha) << 24);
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

        // Whole-body catalog emoji: a body that is EXACTLY one astral catalog glyph (the common
        // case — the user tapped one emoji and sent) draws from the baked emoji atlas as a
        // picture sized ~1.5x the line height instead of a "?" text box. Mixed text+emoji (and
        // single BMP emoji) keep the text path: inline per-glyph emoji substitution inside
        // arbitrary message text is out of scope. EmojiForDisplay strips VS16 so the lookup and
        // the glyph comparison agree.
        var bodyTrim = EmojiCatalog.StripVariationSelectors(m.Body).Trim();
        if (IsWholeBodyEmoji(bodyTrim, out var emojiSize))
        {
            var boxW = emojiSize + pad * 2f;
            var boxH = emojiSize + pad * 1.6f;
            var originE = ImGui.GetCursorScreenPos();
            var eMin = new Vector2(isOut ? originE.X + width - boxW - 12f * scale : originE.X + 12f * scale, originE.Y + dy);
            var eMax = eMin + new Vector2(boxW, boxH);
            dl.AddRectFilled(eMin, eMax, isOut ? ea : sa, 10f * scale);
            var tintE = isOut ? TabletChrome.Body : TabletChrome.Text;
            var tintU32 = TabletChrome.GuiColor(tintE);
            if (alpha < 1f) tintU32 = (tintU32 & 0x00FFFFFFu) | ((uint)(byte)(255f * alpha) << 24);
            // Fall through to the text path when the atlas is unavailable: Draw returns false
            // without emitting anything, so the bubble keeps drawing the glyph as text.
            if (_emojiAtlas.Draw(dl, eMin + new Vector2(pad, pad * 0.8f), emojiSize, bodyTrim, tintU32))
            {
                ImGui.Dummy(new Vector2(width, boxH + 6f * scale));
                return;
            }
        }

        // Wrap the body to the bubble width (BMP catalog emoji drop their VS16 for drawing).
        // WordWrap hard-breaks tokens wider than the column (pasted URLs) so the bubble can
        // never overflow the chat column on an unbreakable line.
        var wrapped = WordWrap.Wrap(EmojiForDisplay(m.Body), bubbleMaxW - pad * 2f, t => ImGui.CalcTextSize(t).X);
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
        if (alpha < 1f) textCol = (textCol & 0x00FFFFFFu) | ((uint)(byte)(255f * alpha) << 24);
        for (var i = 0; i < lines.Length; i++)
            dl.AddText(new Vector2(bMin.X + pad, bMin.Y + pad * 0.8f + i * lineH), textCol, lines[i]);

        // Marketplace link chips UNDER the bubble: a flowed row of rounded text chips for
        // unresolved links, full-width embed cards (thumbnail + name + Download with Wardrobe)
        // for resolved ones. Clicking a text chip queues the URL for the desktop app
        // (Ui.PendingLinks -> GET /links/pending); a card's Download button queues a download
        // request (GET /downloads/pending) and its body opens the page. Rendered here, per
        // message, so the tablet chat, the popped-out float and the phone shape all get them.
        var chipsBlockH = 0f;
        var chipLinks = LinksFor(m, width, bubbleMaxW, scale);
        if (chipLinks.Length > 0)
        {
            foreach (var link in chipLinks) EnsureLinkMeta(link.Url);
            var views = LayoutChips(chipLinks, bubbleMaxW, scale, out var chipLines, out var chipsDim);
            var chipPadX = LinkChip.ChipPadX * scale;
            var chipPadY = LinkChip.ChipPadY * scale;
            var chipGap = LinkChip.ChipGap * scale;
            var chipH = lineH + 2f * chipPadY;
            var cardW = LinkChip.CardWidth(bubbleMaxW, scale);
            var thumb = LinkChip.CardThumb * scale;
            var cardH = LinkChip.CardHeight(thumb, lineH, scale);
            var blockX = isOut ? bMax.X - MathF.Max(0f, views.Max(v => v.X + v.Width)) : bMin.X;
            var topY = bMax.Y + chipGap;
            var cardPad = LinkChip.CardPad * scale;
            var cardRowGap = LinkChip.CardRowGap * scale;
            foreach (var v in views)
            {
                var lineH_i = CardLines.Count > v.Line && CardLines[v.Line] ? cardH : chipH;
                var rMin = new Vector2(blockX + v.X, topY + v.Line * 0f);
                // Walk the line tops by re-deriving: lines are stacked in order, each line's
                // height depends on its kind; recompute the Y for this chip's line.
                var y = topY;
                for (var l = 0; l < v.Line; l++)
                    y += (CardLines.Count > l && CardLines[l] ? cardH : chipH) + chipGap;
                rMin = new Vector2(blockX + v.X, y);
                var rMax = rMin + new Vector2(v.Width, lineH_i);
                if (v.Card)
                {
                    DrawEmbedCard(v, rMin, rMax, cardPad, cardRowGap, thumb, chipsDim, alpha, scale);
                    // Card interactions draw their own widgets; keep the cursor bookkeeping below.
                    continue;
                }
                ImGui.SetCursorScreenPos(rMin);
                var clicked = ImGui.InvisibleButton($"##msgs-link-{m.Id}-{v.Index}", new Vector2(v.Width, chipH));
                var hovered = ImGui.IsItemHovered();
                var fill = chipsDim ? TabletChrome.WithAlpha(TabletChrome.Track, 0.5f)
                    : hovered ? TabletChrome.RowHover : TabletChrome.Track;
                dl.AddRectFilled(rMin, rMax, FadeCol(TabletChrome.GuiColor(fill), alpha), chipH * 0.5f);
                var chipText = TabletChrome.GuiColor(chipsDim ? TabletChrome.Muted : TabletChrome.Text);
                chipText = FadeCol(chipText, alpha);
                var tx = rMin.X + chipPadX;
                if (v.Loading)
                {
                    var spCentre = new Vector2(tx + LinkChip.SpinnerDiameter * scale * 0.5f, rMin.Y + chipH * 0.5f);
                    DrawChipSpinner(dl, spCentre, LinkChip.SpinnerDiameter * scale,
                        FadeCol(TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Muted, 0.35f)), alpha),
                        FadeCol(TabletChrome.GuiColor(chipsDim ? TabletChrome.Muted : TabletChrome.Accent), alpha), 1.4f * scale);
                    tx += LinkChip.SpinnerDiameter * scale + chipGap;
                }
                dl.AddText(new Vector2(tx, rMin.Y + chipPadY), chipText, v.Label);
                if (v.Queued)
                {
                    var qw = ImGui.CalcTextSize(LinkChip.QueuedLabel).X;
                    var qcol = FadeCol(TabletChrome.GuiColor(chipsDim ? TabletChrome.Muted : TabletChrome.Accent), alpha);
                    dl.AddText(new Vector2(rMax.X - chipPadX - qw, rMin.Y + chipPadY), qcol, LinkChip.QueuedLabel);
                }
                if (clicked)
                {
                    PendingLinks.Enqueue(v.Link.Url);
                    if (_queuedLinks.Add(v.Link.Url))
                    {
                        // The "Queued" label widens the chip (possibly re-flowing the row): drop
                        // the wrap-slot memo so the next frame re-measures the slot height.
                        _slotCache.Clear();
                        _slotEpoch.Clear();
                    }
                }
            }
            if (chipsDim && chipLines > 0)
            {
                var subY = topY;
                for (var l = 0; l < chipLines; l++)
                    subY += (CardLines.Count > l && CardLines[l] ? cardH : chipH) + chipGap;
                dl.AddText(new Vector2(blockX, subY), FadeCol(TabletChrome.GuiColor(TabletChrome.Muted), alpha),
                    LinkChip.WaitingSubtitle);
            }
            chipsBlockH = chipGap + LinkChip.BlockHeightMixed(chipLines, CardLines, chipH, cardH, chipGap, lineH, chipsDim);
            // The chips moved the cursor (InvisibleButtons); put it back on the slot's top-left so
            // the Dummy below reserves the whole message slot from the right place.
            ImGui.SetCursorScreenPos(origin);
        }

        // Full-height slot from frame one (see the system path above): the arrival motion is
        // the whole column's offset, so the newest slot occupies its final space immediately.
        ImGui.Dummy(new Vector2(width, bubbleH + chipsBlockH + 6f * scale));
    }

    /// <summary>Applies the arrival-fade alpha to a packed ImGui colour (no-op at alpha 1).</summary>
    private static uint FadeCol(uint col, float alpha)
    {
        if (alpha >= 1f) return col;
        var a = (byte)(((col >> 24) & 0xFF) * Math.Clamp(alpha, 0f, 1f));
        return (col & 0x00FFFFFFu) | ((uint)a << 24);
    }

    /// <summary>Draws one resolved link as an embed card: item thumbnail (placeholder when the
    /// image is missing/undecoded yet), the page's name, and a "Download with Wardrobe" button.
    /// Card body click = open the page in the app (the normal chip enqueue); Download click =
    /// enqueue a download request (/downloads/pending). InvisibleButton release = click, so
    /// press-then-drag never misfires.</summary>
    private void DrawEmbedCard(in ChipView v, Vector2 rMin, Vector2 rMax, float cardPad, float cardRowGap,
        float thumb, bool dim, float alpha, float scale)
    {
        var dl = ImGui.GetWindowDrawList();
        var id = $"##msgs-link-card-{MessageIdForId(v)}-{v.Index}";
        var bg = dim ? TabletChrome.WithAlpha(TabletChrome.Track, 0.5f) : TabletChrome.Track;
        dl.AddRectFilled(rMin, rMax, FadeCol(TabletChrome.GuiColor(bg), alpha), 8f * scale);
        dl.AddRect(rMin, rMax, FadeCol(TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Track, 1f)), alpha), 8f * scale);

        // Layout: TITLE line on top (the mod's name, full width, ellipsized), then the image
        // (contain-fit at its true aspect ratio inside a constant-height row — width varies,
        // height doesn't, so slot measure parity holds), then the Download button. Clicking
        // the image opens the fullscreen preview (a TOP-LEVEL window — child-window draw
        // lists are clip-rect'd to the app card and z-ordered under later chrome).
        var lineH = ImGui.GetTextLineHeight();
        var cardH = rMax.Y - rMin.Y;
        // Provenance sub-label (audit F-01): the host from the VALIDATED chat URL (not from
        // metadata, which is attacker-influenceable text), drawn right-aligned on the title row
        // so "Official Square Enix Rewards" can never hide where the link really goes.
        var provHost = LinkChip.SnippetHost(v.Link.Url);
        var provSize = provHost is { Length: > 0 } ? ImGui.CalcTextSize(provHost) : default;
        var provPad = 6f * scale;
        var titleMin = new Vector2(rMin.X + cardPad, rMin.Y + cardPad);
        var titleW = MathF.Max(0f, rMax.X - cardPad - titleMin.X);
        var nameW = MathF.Max(0f, titleW - (provSize.X > 0f ? provSize.X + provPad : 0f));
        var name = FitLabel(v.Label, nameW);
        dl.AddText(titleMin, FadeCol(TabletChrome.GuiColor(dim ? TabletChrome.Muted : TabletChrome.Text), alpha), name);
        if (provSize.X > 0f)
        {
            var provMin = new Vector2(titleMin.X + nameW + provPad, titleMin.Y + (lineH - provSize.Y) * 0.5f);
            dl.AddText(provMin, FadeCol(TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Muted, 1f)), alpha), provHost);
        }

        var rowMin = new Vector2(rMin.X + cardPad, titleMin.Y + lineH + cardRowGap);
        var rowH = cardH - cardPad * 2f - 2f * lineH - 2f * cardRowGap - 0.6f * cardPad;
        var tex = v.ImageUrl is { Length: > 0 } ? _cardImages.Get(v.ImageUrl) : null;
        var size = MathF.Max(rowH, 0f);
        if (tex is not null && tex.Width > 0 && tex.Height > 0)
        {
            // Contain-fit: fill the row's WIDTH (it is the full card interior), letterbox
            // vertically inside the constant rowH.
            var fit = MathF.Min((rMax.X - cardPad - rowMin.X) / tex.Width, rowH / tex.Height);
            var draw = new Vector2(tex.Width * fit, tex.Height * fit);
            var imgMin = rowMin + new Vector2((rMax.X - cardPad - rowMin.X - draw.X) * 0.5f, (rowH - draw.Y) * 0.5f);
            dl.AddImage(tex.Handle, imgMin, imgMin + draw);
            // Preview button covers the whole image row (the click target, not the ink).
            ImGui.SetCursorScreenPos(rowMin);
            if (ImGui.InvisibleButton($"{MessageIdForId(v)}-{v.Index}##preview", new Vector2(rMax.X - cardPad - rowMin.X, size)))
            {
                _previewImage = v.ImageUrl;
                _previewCaption = v.Label;
            }
        }
        else
        {
            dl.AddRectFilled(rowMin, rowMin + new Vector2(rMax.X - cardPad - rowMin.X, size),
                FadeCol(TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Muted, 0.25f)), alpha), 6f * scale);
        }

        // "Download with Wardrobe" button across the card's lower row.
        var btnH = (rMax.Y - cardPad) - (rowMin.Y + size + cardRowGap);
        var btnMin = new Vector2(rMin.X + cardPad, rowMin.Y + size + cardRowGap);
        var btnMax = new Vector2(rMax.X - cardPad, btnMin.Y + MathF.Max(btnH, ImGui.GetTextLineHeight() + cardPad * 0.6f));
        var btnLabel = _queuedDownloads.Contains(v.Link.Url) ? LinkChip.DownloadQueuedLabel : LinkChip.DownloadLabel;
        ImGui.SetCursorScreenPos(btnMin);
        var pressed = ImGui.InvisibleButton($"{id}##btn", btnMax - btnMin);
        var hovered = ImGui.IsItemHovered();
        var accent = dim ? TabletChrome.WithAlpha(TabletChrome.Accent, 0.5f) : TabletChrome.Accent;
        var btnBg = pressed ? TabletChrome.WithAlpha(TabletChrome.Accent, 0.65f) : dim ? accent : hovered ? TabletChrome.WithAlpha(TabletChrome.Accent, 0.95f) : accent;
        dl.AddRectFilled(btnMin, btnMax, FadeCol(TabletChrome.GuiColor(btnBg), alpha), (btnMax.Y - btnMin.Y) * 0.35f);
        // Button label in the CURRENT theme's font colour, sampled from the LIVE style stack
        // (ImGuiCol.Text as pushed by TabletChrome.PushColors for the active app) — the exact
        // ink every other widget on this screen renders with. Sampling the stack rather than
        // TabletChrome.Text guarantees the label can never drift from the theme actually in
        // force at draw time (per-app palettes, the custom theme, dimmed states).
        var ink = FadeCol(LiveTextColor(), alpha);
        var bl = ImGui.CalcTextSize(btnLabel).X;
        var bw = btnMax.X - btnMin.X;
        dl.AddText(new Vector2(btnMin.X + (bw - bl) * 0.5f, btnMin.Y + (btnMax.Y - btnMin.Y - ImGui.GetTextLineHeight()) * 0.5f), ink, btnLabel);
        if (pressed && !dim && _queuedDownloads.Add(v.Link.Url))
        {
            PendingLinks.EnqueueDownload(v.Link.Url);
            _slotCache.Clear();
            _slotEpoch.Clear();
        }

        // The title row is the open-page target (the natural affordance now that the name sits
        // on top): clicking it queues the URL like a text chip does. The image has its own
        // preview button, the button its own — the three rows never overlap.
        ImGui.SetCursorScreenPos(titleMin);
        if (titleW > 0f && ImGui.InvisibleButton($"{MessageIdForId(v)}-{v.Index}##title", new Vector2(titleW, lineH + cardRowGap * 0.4f)))
        {
            PendingLinks.Enqueue(v.Link.Url);
            if (_queuedLinks.Add(v.Link.Url))
            {
                _slotCache.Clear();
                _slotEpoch.Clear();
            }
        }
        ImGui.SetCursorScreenPos(rMax);
    }

    /// <summary>Stable id token for the card's widgets (derived from the URL, stable per link).</summary>
    private static string MessageIdForId(in ChipView v) => v.Link.Url.GetHashCode().ToString("x8");

    /// <summary>The LIVE text colour from ImGui's style stack (what TabletChrome.PushColors
    /// pushed for the active app) — the exact ink every widget on the current screen renders
    /// with. Falls back to the static theme when the stack cannot be read.</summary>
    private static unsafe uint LiveTextColor()
    {
        try
        {
            var p = ImGui.GetStyleColorVec4(ImGuiCol.Text);
            return p is not null ? ImGui.ColorConvertFloat4ToU32(*p) : TabletChrome.GuiColor(TabletChrome.Text);
        }
        catch
        {
            return TabletChrome.GuiColor(TabletChrome.Text);
        }
    }

    /// <summary>The fullscreen image preview as a TOP-LEVEL ImGui window: child-window draw
    /// lists are clipped to the app card and z-ordered beneath later chrome, so the old
    /// in-child overlay rendered behind the Messages window. A separate window (no borders,
    /// no decorations, fixed position over the whole game viewport) draws above everything;
    /// a fullscreen button closes on click anywhere; the image is letterboxed at its true
    /// aspect ratio; the card's title captions it. Reduced motion: appears instantly.</summary>
    private void DrawImagePreview()
    {
        if (_previewImage is null) return;
        var scale = _previewScale;
        var viewport = ImGui.GetMainViewport();
        var areaPos = viewport.WorkPos;
        var areaSize = viewport.WorkSize;
        var areaMax = areaPos + areaSize;
        ImGui.SetNextWindowPos(areaPos);
        ImGui.SetNextWindowSize(areaSize);
        // The preview covers the whole work area (tablet included): publish it so the tablet's
        // bezel drag cannot start from a press on the preview.
        FloatingWindowRects.Add(areaPos, areaMax);
        var win = ImGui.Begin("##wardrobe-image-preview",
            ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoSavedSettings |
            ImGuiWindowFlags.NoBringToFrontOnFocus | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoBackground);
        if (!win)
        {
            ImGui.End();
            return;
        }
        var dl = ImGui.GetWindowDrawList();
        var tex = _cardImages.Get(_previewImage);

        // Scrim + close-on-click: a fullscreen invisible button eats the click first.
        dl.AddRectFilled(areaPos, areaMax, TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Track, 0.92f)));
        ImGui.PushStyleColor(ImGuiCol.Button, 0);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, 0);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, 0);
        var closed = ImGui.Button("##preview-close", areaSize);
        ImGui.PopStyleColor(3);

        var pad = 24f * scale;
        var boxMin = areaPos + new Vector2(pad, pad);
        var boxMax = areaMax - new Vector2(pad, pad + ImGui.GetTextLineHeight() * 1.6f);
        if (tex is not null && boxMax.X > boxMin.X && boxMax.Y > boxMin.Y)
        {
            // Letterbox fit: largest centered rect matching the texture's aspect ratio.
            var box = boxMax - boxMin;
            var fit = MathF.Min(box.X / tex.Width, box.Y / tex.Height);
            var draw = new Vector2(tex.Width * fit, tex.Height * fit);
            var imgMin = boxMin + (box - draw) * 0.5f;
            dl.AddImage(tex.Handle, imgMin, imgMin + draw);
        }
        else
        {
            // Still decoding: centred status text (the placeholder path).
            ImGui.PushStyleColor(ImGuiCol.Text, TabletChrome.GuiColor(TabletChrome.Muted));
            ImGui.SetCursorScreenPos(boxMin + ((boxMax - boxMin) - new Vector2(0f, ImGui.GetTextLineHeight())) * 0.5f);
            ImGui.TextUnformatted("Loading image…");
            ImGui.PopStyleColor();
        }

        // Caption: the card's title (captured at open time from that card's label).
        var caption = _previewCaption;
        if (!string.IsNullOrEmpty(caption))
        {
            var capSize = ImGui.CalcTextSize(caption);
            var capPos = new Vector2(areaPos.X + (areaSize.X - capSize.X) * 0.5f, areaPos.Y + 10f * scale);
            dl.AddText(capPos, TabletChrome.GuiColor(TabletChrome.Text), caption);
        }

        ImGui.End();
        if (closed) { _previewImage = null; _previewCaption = null; }
    }

    /// <summary>The scale at which the preview chrome draws (captured from the latest Messages
    /// Draw call — the preview opens from a card the user just clicked at that scale).</summary>
    private float _previewScale = 1f;


    /// <summary>The title shown above the open image preview (captured at open time from the
    /// card's label — never re-derived, so a live chip update cannot change the caption).</summary>
    private string? _previewCaption;

    /// <summary>The small circular progress indicator inside a loading chip: a faint track ring
    /// plus an accent arc sweeping with the shared spinner phase. Reduced motion: a STATIC
    /// accent ring (no sweep — the animation is the only thing that changes; the chip still
    /// reads as busy). No animation framework — the phase is a float accumulated in the draw.</summary>
    private void DrawChipSpinner(ImDrawListPtr dl, Vector2 centre, float diameter, uint trackCol, uint accentCol, float thickness)
    {
        var r = MathF.Max(0.5f, diameter * 0.5f - thickness * 0.5f);
        dl.AddCircle(centre, r, trackCol, 16, thickness);
        if (ReducedMotionPolicy.Enabled)
        {
            dl.AddCircle(centre, r, accentCol, 16, thickness);
            return;
        }
        var arc = 4.2f;                                  // ~240 degrees of accent sweep
        dl.PathClear();
        dl.PathArcTo(centre, r, _spinnerPhase, _spinnerPhase + arc, 16);
        dl.PathStroke(accentCol, 0, thickness);
    }

    /// <summary>The memoised link scan for a message body, keyed like the wrap slot (Id, width,
    /// bubble width, scale). A message's body never changes, so the scan runs once per layout.</summary>
    private ChatLink[] LinksFor(ChatMessage m, float width, float bubbleMaxW, float scale)
    {
        var key = (m.Id, width, bubbleMaxW, scale);
        if (_linkCache.TryGetValue(key, out var cached))
            return cached;
        var links = ChatLinkScanner.Extract(m.Body).ToArray();
        _linkCache[key] = links;
        return links;
    }

    /// <summary>One chip's laid-out geometry and state (built by <see cref="LayoutChips"/>).</summary>
    private readonly record struct ChipView(int Index, int Line, float X, float Width, string Label,
        ChatLink Link, bool Loading, bool Queued, bool Card, string? ImageUrl, bool DownloadQueued);

    /// <summary>
    /// Lays out the link chips for a message: each chip's label (og:title when Ready and
    /// non-empty, else the host+path snippet, ellipsized to fit the bubble column), its
    /// progress-circle flag (metadata Loading), its "Queued" feedback flag, then the flow into
    /// rows via <see cref="LinkChip.Flow"/>. <paramref name="dim"/> is the app-away state
    /// (<see cref="AppHeartbeat"/> stale) that dims the chips and adds the waiting subtitle.
    /// Shared by the draw and the slot measure so the two never disagree.
    /// </summary>
    private List<ChipView> LayoutChips(ChatLink[] links, float bubbleMaxW, float scale, out int lines, out bool dim)
    {
        lines = 0;
        dim = !AppHeartbeat.IsRecentlyAliveNow();
        var views = new List<ChipView>(links.Length);
        if (links.Length == 0) { CardLines = Array.Empty<bool>(); return views; }
        var padX = LinkChip.ChipPadX * scale;
        var gap = LinkChip.ChipGap * scale;
        var spD = LinkChip.SpinnerDiameter * scale;
        var queuedW = ImGui.CalcTextSize(LinkChip.QueuedLabel).X;
        // Per-line "this line holds a card" flags from the latest FlowMixed (measure parity).
        CardLines = Array.Empty<bool>();
        var widths = new float[links.Length];
        var labels = new string[links.Length];
        var loadings = new bool[links.Length];
        var queueds = new bool[links.Length];
        var cards = new bool[links.Length];
        var images = new string?[links.Length];
        var dnQueueds = new bool[links.Length];
        for (var i = 0; i < links.Length; i++)
        {
            var url = links[i].Url;
            var meta = _linkMeta.Peek(url);
            var loading = meta is null || meta.State == LinkMetaState.Loading;
            // A link with a Ready title draws as an embed card (thumbnail + name + Download);
            // an untitled/unresolved link keeps the text chip. The image is optional — a card
            // without a thumbnail still draws (name + button, placeholder thumb).
            var titled = meta is { State: LinkMetaState.Ready, Title: { Length: > 0 } };
            cards[i] = titled;
            images[i] = meta?.ImageUrl;
            var label = titled
                ? LinkChip.Truncate(meta!.Title!, LinkChip.MaxSnippetChars)
                : LinkChip.Snippet(url);
            // The "Queued" tag is the click feedback while the link is unresolved; once the
            // app-fed or plugin-fetched title is showing, it yields to it (the resolution IS
            // the acknowledgment — keeping both reads as "still pending" forever).
            var queued = _queuedLinks.Contains(url) && !titled;
            var fixedW = padX * 2f + (loading ? spD + gap : 0f) + (queued ? gap + queuedW : 0f);
            label = FitLabel(label, MathF.Max(0f, bubbleMaxW - fixedW));
            labels[i] = label;
            loadings[i] = loading;
            queueds[i] = queued;
            widths[i] = fixedW + ImGui.CalcTextSize(label).X;
            dnQueueds[i] = _queuedDownloads.Contains(url);
        }
        var cardW = LinkChip.CardWidth(bubbleMaxW, scale);
        var (places, lineCount, cardLines) = LinkChip.FlowMixed(widths, cards, cardW, bubbleMaxW, gap);
        lines = lineCount;
        CardLines = cardLines;
        foreach (var p in places)
            views.Add(new ChipView(p.Index, p.Line, p.X, p.Width, labels[p.Index], links[p.Index],
                loadings[p.Index], queueds[p.Index], cards[p.Index], images[p.Index], dnQueueds[p.Index]));
        return views;
    }

    /// <summary>Ellipsizes <paramref name="label"/> until its measured width fits
    /// <paramref name="maxTextW"/> (binary search on the prefix length; ImGui measures).</summary>
    private static string FitLabel(string label, float maxTextW)
    {
        if (label.Length == 0) return label;
        if (maxTextW <= 0f) return "";
        if (ImGui.CalcTextSize(label).X <= maxTextW) return label;
        var lo = 0;
        var hi = label.Length;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            var candidate = mid >= label.Length ? label : label[..mid].TrimEnd() + "…";
            if (ImGui.CalcTextSize(candidate).X <= maxTextW) lo = mid; else hi = mid - 1;
        }
        return lo <= 0 ? "…" : label[..lo].TrimEnd() + "…";
    }

    /// <summary>The extra slot height a message's link chips need (top gap + flowed chip block +
    /// the waiting subtitle when the app is away): the measure-side twin of the chip draw, via
    /// the same <see cref="LayoutChips"/>.</summary>
    private float ChipsBlockHeight(ChatLink[] links, float bubbleMaxW, float scale)
    {
        if (links.Length == 0) return 0f;
        var views = LayoutChips(links, bubbleMaxW, scale, out var lines, out var dim);
        if (views.Count == 0) return 0f;
        var lineH = ImGui.GetTextLineHeight();
        var chipH = lineH + 2f * LinkChip.ChipPadY * scale;
        var gap = LinkChip.ChipGap * scale;
        // Card lines are taller: thumb row + button row (the same arithmetic the draw uses).
        var cardH = LinkChip.CardHeight(LinkChip.CardThumb * scale, lineH, scale);
        return gap + LinkChip.BlockHeightMixed(lines, CardLines, chipH, cardH, gap, lineH, dim);
    }

    /// <summary>Drains background metadata results once per frame, advances the spinner phase
    /// (frozen under reduced motion), and drops the wrap-slot memo when a chip's content or the
    /// app-alive state changed (it changes the slot heights); the memo repopulates next frame.</summary>
    private void PumpLinkMeta()
    {
        var stamp = Environment.TickCount64;
        if (stamp == _linkPumpStamp) return;
        _linkPumpStamp = stamp;
        var changed = false;
        while (_linkMetaDone.TryDequeue(out var done))
        {
            _linkMeta.Complete(done.Url, done.Meta, DateTime.UtcNow);
            changed = true;
        }
        // App-fed results (POST /links/meta -> LinkMetaCache.Shared from the bridge thread)
        // bypass the queue above: a moved write-stamp means new titles/images exist and every
        // slot height can have changed — drop the memo so the measure matches the draw.
        if (_linkMeta.Version != _linkMetaVersionSeen)
        {
            _linkMetaVersionSeen = _linkMeta.Version;
            changed = true;
        }
        var dim = !AppHeartbeat.IsRecentlyAliveNow();
        if (_linksDimPrev is null) _linksDimPrev = dim;
        else if (_linksDimPrev != dim) { _linksDimPrev = dim; changed = true; }
        if (changed)
        {
            _slotCache.Clear();
            _slotEpoch.Clear();
        }
        if (!ReducedMotionPolicy.Enabled)
        {
            var dt = Math.Clamp(ImGui.GetIO().DeltaTime, 0f, 0.1f);
            _spinnerPhase += dt * MathF.Tau * 0.45f;
            if (_spinnerPhase >= MathF.Tau) _spinnerPhase -= MathF.Tau;
        }
    }

    /// <summary>Starts the background OG metadata fetch for a URL when the cache allows it
    /// (<see cref="LinkMetaCache.Begin"/> — one fetch per URL per session, failures retried
    /// after the TTL). The page is validated with <see cref="MarketplaceFetchPolicy.ValidatePage"/>
    /// before any request; the result is queued for the draw thread (ConcurrentQueue ->
    /// PumpLinkMeta) — no draw-thread blocking.</summary>
    private void EnsureLinkMeta(string url)
    {
        var page = MarketplaceFetchPolicy.ValidatePage(url);
        if (page is null) return;
        if (!_linkMeta.Begin(url, DateTime.UtcNow)) return;
        var http = _linkHttp;
        var done = _linkMetaDone;
        _ = Task.Run(() =>
        {
            LinkMeta result;
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, page);
                using var resp = http.Send(req, HttpCompletionOption.ResponseHeadersRead);
                var code = (int)resp.StatusCode;
                if (code is 404 or 410)
                    result = LinkMeta.Failed("Not found");
                else if (!resp.IsSuccessStatusCode)
                    result = LinkMeta.Failed("Unavailable");
                else
                {
                    var html = ReadBoundedText(resp, MarketplaceFetchPolicy.MaxPageBytes);
                    var og = OgParser.Parse(html);
                    var image = og.ImageUrl is { Length: > 0 } img && MarketplaceFetchPolicy.ValidateImage(img) is not null
                        ? img : null;
                    result = LinkMeta.Ready(og.Title, image);
                }
            }
            catch (OperationCanceledException) { result = LinkMeta.Failed("Timed out"); }
            catch (Exception) { result = LinkMeta.Failed("Unavailable"); }
            done.Enqueue((url, result));
        });
    }

    /// <summary>Reads at most <paramref name="maxBytes"/> of a response body as UTF-8 text (the
    /// OG tags live in the head; a huge page never gets read whole).</summary>
    private static string ReadBoundedText(HttpResponseMessage resp, int maxBytes)
    {
        using var stream = resp.Content.ReadAsStream();
        using var ms = new MemoryStream();
        var buf = new byte[16 * 1024];
        int n;
        while ((n = stream.Read(buf, 0, buf.Length)) > 0)
        {
            var take = Math.Min(n, maxBytes - (int)ms.Length);
            if (take > 0) ms.Write(buf, 0, take);
            if (ms.Length >= maxBytes) break;
        }
        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    /// <summary>The settled slot height DrawMessage reserves for a message (its Dummy height),
    /// measured without touching the cursor or emitting draw data. Mirrors the three DrawMessage
    /// paths exactly: system line, GIF box, text bubble. Used to size the arrival slide's
    /// whole-column offset.</summary>
    private float MeasureMessageSlot(ChatMessage m, float width, float bubbleMaxW, float scale)
    {
        // Memoise per (message, layout): the wrap re-derivation is the hottest per-frame cost,
        // and its inputs (body, width, scale) are immutable per message + layout. Bounded by
        // epoch-clearing below.
        var key = (m.Id, width, bubbleMaxW, scale);
        if (_slotCache.TryGetValue(key, out var cached))
            return cached;
        var h = MeasureMessageSlotUncached(m, width, bubbleMaxW, scale);
        if (_slotCache.Count >= 512)
        {
            // Simple bounded eviction: clear the whole cache when it grows past the cap (the
            // next frame repopulates only the visible entries). The link-scan sibling shares
            // the same key tuple and epoch, so it is dropped with it.
            _slotCache.Clear();
            _slotEpoch.Clear();
            _linkCache.Clear();
        }
        _slotCache[key] = h;
        _slotEpoch.Add(key);
        return h;
    }

    private float MeasureMessageSlotUncached(ChatMessage m, float width, float bubbleMaxW, float scale)
    {
        var lineH = ImGui.GetTextLineHeight();
        var pad = 8f * scale;
        if (m.System)
        {
            var text = m.Body.Replace('\n', ' ');
            var tw = ImGui.CalcTextSize(text).X;
            var wrap = MathF.Max(1f, MathF.Ceiling(tw / MathF.Max(40f, width - 16f * scale)));
            return lineH * wrap + 6f * scale;
        }
        var gifKey = ResolveGifRef(m.Body.Trim());
        if (gifKey is not null && LoadGif(gifKey) is not null)
            return 110f * scale + 6f * scale;
        // Whole-body astral emoji: same picture box as DrawMessage, so the slide's column offset
        // matches the settled layout. Checked before the text path; DrawMessage falls back to
        // text when the atlas is unavailable, and so does this (the text wrap is measured then).
        if (IsWholeBodyEmoji(EmojiCatalog.StripVariationSelectors(m.Body).Trim(), out var emojiSize))
            return emojiSize + pad * 1.6f + 6f * scale;
        // Text bubble: same wrap as DrawMessage (emoji-substituted, bubble width minus padding).
        var wrapped = WordWrap.Wrap(EmojiForDisplay(m.Body), bubbleMaxW - pad * 2f, t => ImGui.CalcTextSize(t).X);
        var lines = wrapped.Split('\n');
        // Marketplace link chips drawn under the bubble (same layout helper as the draw).
        return lines.Length * lineH + pad * 1.6f + ChipsBlockHeight(LinksFor(m, width, bubbleMaxW, scale), bubbleMaxW, scale) + 6f * scale;
    }

    /// <summary>True when the trimmed body is exactly one astral catalog emoji AND the atlas can
    /// draw it right now. Both DrawMessage and MeasureMessageSlot call this so the reserved slot
    /// height always matches what was drawn. The size is the picture's square edge (~1.5x line
    /// height); a false result keeps the text path (BMP emoji, mixed text, missing atlas).</summary>
    private bool IsWholeBodyEmoji(string bodyTrim, out float emojiSize)
    {
        emojiSize = 0f;
        if (!EmojiCatalog.TryMatchGlyph(bodyTrim, out _) || !EmojiAtlasData.IsAstralGlyph(bodyTrim))
            return false;
        if (!_emojiAtlas.Has(bodyTrim))
            return false;
        emojiSize = ImGui.GetTextLineHeight() * 1.5f;
        return true;
    }

    /// <summary>Releases the emoji atlas texture (call on plugin dispose).</summary>
    public void DisposeAtlas() => _emojiAtlas.Dispose();

    /// <summary>Body text as drawn: catalog BMP emoji lose their VS16 (FE0F) so the selector
    /// cannot render as a stray box in the merged Noto Emoji face. Fast path: a body with no
    /// VS16 character at all cannot change, so the per-catalog Replace loop is skipped.</summary>
    private static string EmojiForDisplay(string text)
    {
        if (!text.Contains('\uFE0F'))
            return text;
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
        if (File.Exists(key))
        {
            // Read + decode off the draw thread: GIF decode is the expensive half (LZW +
            // compositing), and a local file can be just as large as a downloaded one. The
            // _gifDownloading gate prevents rescheduling while the task runs.
            if (!_gifDownloading.ContainsKey(key))
            {
                _gifDownloading[key] = DateTime.UtcNow;
                var path = key;
                _ = Task.Run(() =>
                {
                    byte[]? bytes = null;
                    try { bytes = File.ReadAllBytes(path); } catch { bytes = null; }
                    var img = bytes is null ? null : GifDecoder.Decode(bytes);
                    lock (_gifCache)
                    {
                        _decodedGifs.Add((path, img));
                    }
                });
            }
            return null;
        }
        else if (key.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            // Don't block the draw thread: fetch AND decode in the background, upload the
            // decoded frames on the framework thread (CreateFromRaw is the part that must
            // stay on it). Cache on success; a decode failure lands in _gifFailed.
            if (!_gifDownloading.ContainsKey(key))
            {
                _gifDownloading[key] = DateTime.UtcNow;
                var url = key;
                _ = Task.Run(() =>
                {
                    var bytes = RemoteFetch.TryGetBytes(_http, url, UrlValidator.DownloadKind.Image, out var err);
                    var img = bytes is null ? null : GifDecoder.Decode(bytes);
                    lock (_gifCache)
                    {
                        if (img is not null) _decodedGifs.Add((url, img));
                        else _gifFailed.Add(url);
                    }
                });
            }
            return null;
        }
        // Neither an existing file nor an allowlisted https url: give up (stays tried).
        _gifTried.Add(key);
        return null;
    }

    /// <summary>Decoded-but-not-yet-uploaded GIFs (key, decoded image). Produced off-thread by
    /// LoadGif's background tasks; consumed on the framework thread by PumpGifDecodes.</summary>
    private readonly List<(string Key, GifDecoder.Image? Image)> _decodedGifs = new();

    private readonly HashSet<string> _gifFailed = new(StringComparer.Ordinal);

    /// <summary>Uploads background-decoded GIF frames into textures (call once a frame);
    /// CreateFromRaw stays on the framework thread, decode no longer does.</summary>
    private void PumpGifDecodes()
    {
        List<(string Key, GifDecoder.Image? Image)>? ready = null;
        lock (_gifCache)
        {
            if (_decodedGifs.Count == 0) return;
            ready = _decodedGifs;
            _decodedGifs.Clear();
        }
        foreach (var (key, img) in ready)
        {
            if (img is null) continue;
            BuildGifFrames(key, img);
        }
    }

    private GifFrames? BuildGifFrames(string key, GifDecoder.Image img)
    {
        _gifTried.Add(key);
        if (img.Frames.Count == 0)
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
