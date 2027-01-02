using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Textures;
using Dalamud.Plugin.Services;
using System.Numerics;
using WardrobeBridge.Security;
using DeviceLayout = WardrobeBridge.Security.DeviceLayout;
using PenumbraGroupType = Penumbra.Api.Enums.GroupType;

namespace WardrobeBridge.Ui;

/// <summary>
/// In-game tablet: a tablet-styled window with the Mods browser.
/// Talks to Penumbra through the same wrappers the HTTP bridge uses, so no HTTP hop.
/// </summary>
public sealed class TabletPanel : IUiPanel
{
    private readonly Penumbra _penumbra;
    private readonly ModItemApply _itemApply;
    private readonly ModSendBlock _modSend;
    private readonly ModFolders _folders;
    private readonly ModMeta _meta;
    private readonly Configuration _config;
    private readonly IPluginLog _log;
    private readonly ITextureProvider _textures;
    private readonly MessengerService? _messenger;
    private readonly FileDialogManager _fileDialog = new();
    private ISharedImmediateTexture? _wallpaper;
    private string? _wallpaperPath;

    private static readonly string[] ImageExtensions = { ".png", ".jpg", ".jpeg", ".webp" };

    private ModEntry[]? _mods;
    private DateTime _fetchedAt = DateTime.MinValue;
    /// <summary>The snapshot instance already imported into _mods (identity check avoids
    /// rebuilding the array every frame the cache holds the same snapshot).</summary>
    private TabletModRow[]? _modsSnapshotSeen;
    private string _search = string.Empty;

    private enum Screen { Home, Mods, Detail, Folders, Settings, AetherLens, Kupo, Messages, Radio }
    private Screen _screen = Screen.Home;
    /// <summary>Folder the mod list is filtered to ("" = all folders).</summary>
    private string _folderFilter = string.Empty;
    private List<FolderRow>? _foldersCache;
    private DateTime _foldersFetchedAt = DateTime.MinValue;
    private readonly List<(Vector2 Min, Vector2 Max)> _dragRects = new();
    private readonly List<string> _colRoots = new() { string.Empty };
    private float _easedDrawer;
    private bool _dragging;
    /// <summary>The tablet scale that is shown as 100% (the tablet's design size).</summary>
    private const float TabletBaseSize = 1.3f;
    // (Size slider removed: no drag state needed anymore.)
    private Vector2 _lastTabletTop;
    /// <summary>Open-animation progress for an app window: 0 = at the home tile, 1 = fully open.</summary>
    private float _appOpenT = 1f;
    /// <summary>True while an open app is zooming back into its home tile (reverse of opening).</summary>
    private bool _closingApp;
    private Vector2 _appOpenFrom;

    // ---- Open/close zoom (ZoomTransition) ------------------------------------------------
    // The tablet window eases between the mini device's rect and its full rect instead of
    // popping. Three phases:
    //   Idle          — no transition; Draw()'s normal branch logic applies.
    //   Growing       — opening from closed/minimised: the tablet content is drawn in the
    //                   animating rect and fades in while the frame zooms out to full size.
    //   Shrinking     — minimising/closing: the tablet content is drawn in the shrinking rect
    //                   and fades out; only when Done does the state swap (mini device, or
    //                   nothing at all for close), so the full tablet never pops into the mini
    //                   (or into nothing) mid-rect.
    private enum ZoomPhase { Idle, Growing, Shrinking }
    private ZoomPhase _zoomPhase;
    private double _zoomStartMs;      // Stopwatch-based (monotonic), not DateTime: a clock jump must not freeze or skip the phase
    private bool _zoomInitialised;    // first Draw() after construction: the restored TabletOpen=true must NOT animate
    // The rect the window occupied when the transition started, in SCREEN coordinates (absolute),
    // so the animating window never jumps between frames and (for a grow out of the mini device)
    // starts exactly where the mini device was last drawn.
    private Vector2 _zoomSmallMin, _zoomSmallMax;
    private Vector2 _zoomFullMin, _zoomFullMax;

    private readonly StatusBar _statusBar = new();    private readonly AetherLensScreen _aetherLens;
    private readonly KupoScreen _kupo;
    private readonly MessagesScreen _messages;
    private readonly ProfileCard _profileCard;
    private readonly TransferCard _transferCard = new();
    private readonly Radio.RadioService? _radio;
    /// <summary>The Overture app's first-run media setup panel (optional components for songs and
    /// video — never gates the radio stream). Constructed lazily on the first Radio draw.</summary>
    private RadioSetupPanel? _radioSetup;
    /// <summary>The conversations popped out into their own floating windows (one per peer).</summary>
    private readonly MessagePopout _popout = new();
    /// <summary>The Messages app's status-bar header-action provider (the pilot); registered
    /// with AppHeaderRegistry in the constructor.</summary>
    private readonly MessagesHeaderProvider _messagesHeader;
    /// <summary>The AetherLens header provider (post-detail back action in the bar).</summary>
    private readonly AetherLensHeaderProvider _aetherLensHeader;
    /// <summary>The Penumbra header provider (Folders + Update filter in the bar).</summary>
    private readonly PenumbraHeaderProvider _penumbraHeader;

    internal Configuration Config => _config;
    internal MessagesScreen Messages => _messages;
    internal MessengerService? Messenger => _messenger;
    private List<HomeApp>? _apps;
    private bool _miniDragging;
    private bool _miniPressActive;
    private Vector2 _miniPressStart;
    private Vector2 _miniDragOffset;
    private Vector2 _dragOffset;

    // Side drawer: slides out over the right edge when a mod is clicked. 0 = closed, 1 = open.
    private float _drawerT;
    private string? _drawerDir;
    private string? _drawerClosingDir;
    /// <summary>Active settings-section tab in the mod settings sheet (null = first section).</summary>
    private string? _drawerTab;
    private string? _drawerTabMod;
    private sealed record ModEntry(string Directory, string Name, bool Enabled, string? Author, string? Version, string? Folder);
    private sealed record FolderRow(string Path, string Name, int Depth, int Count);

    public string Id => "wardrobe-tablet";

    /// <summary>True when the active device shape (Tablet/Phone) wants narrow stacked layouts:
    /// full-screen list/chat switching in Messages, phone nav. Set every frame from the config
    /// so screens can read it without a config dependency.</summary>
    internal static bool NarrowLayout { get; private set; }

    internal TabletPanel(Penumbra penumbra, ModFolders folders, ModMeta meta, Configuration config, IPluginLog log, ITextureProvider textures, MessengerService? messenger = null, Radio.RadioService? radio = null, ItemOptionService? itemOptions = null)
    {
        _penumbra = penumbra;
        _itemApply = new ModItemApply(itemOptions ?? new ItemOptionService(penumbra, meta, Plugin.DataManager, log));
        _modSend = new ModSendBlock(messenger);


        _folders = folders;
        _meta = meta;
        _config = config;
        _log = log;
        _textures = textures;
        _messenger = messenger;
        _radio = radio;
        _aetherLens = new AetherLensScreen(textures, log, config);
        _kupo = new KupoScreen(textures, log, config);
        _messages = new MessagesScreen(textures, log, config, messenger);
        _messages.IsPoppedOut = peer => _popout.Shows(peer);
        _messages.PopOutRequested = PopOut;
        _messages.PopInRequested = PopIn;
        _statusBar.MinimizeRequested += () =>
        {
            // Minimise: shrink to the mini device's rect, THEN swap to the mini (the swap lives
            // at the end of the shrinking phase in Draw()).
            if (!_config.TabletMinimized)
                BeginZoomShrink(toMini: true);
            _config.TabletMinimized = true;
            _config.Save(Plugin.PluginInterface);
        };
        // The status pill's "×" chip (shown only while an app is open) closes the app -> home.
        _statusBar.CloseAppRequested += CloseApp;
        // The status bar's ✕ close pill (immediately left of the centre pill): closes the tablet
        // window COMPLETELY — TabletOpen false, shrinking to nothing (the same close the drawer
        // header's "x" does). Distinct from minimising (the centre pill), which collapses to the
        // mini device with TabletOpen still true. The plugin and the HTTP bridge keep running;
        // the tablet reopens via the existing paths (StatusBar.MinimizeRequested's sibling —
        // see Toggle() called from /wr, /wardrobe and the Dalamud main/config UI).
        _statusBar.CloseWindowRequested += CloseTablet;
        // A DM notification row click in the sidebar opens that conversation in Messages: the
        // bar owns the click (Target.Row); the tablet routes it like any other open request
        // (opens the tablet, enters Messages, selects the conversation).
        _statusBar.ConversationRequested += OpenConversation;
        // The notifications panel's header cog (Target.Cog): the bar owns the click and closed
        // its panel; the shell opens the full Settings screen (the way in — the home tile is gone).
        _statusBar.SettingsRequested += OpenSettings;
        // The notifications panel's [Tablet | Phone] pill tabs: the bar owns the click
        // (Target.ShapeToggle) and asks for a shape; the shell persists it. Mapping a shape
        // also mirrors the Settings page's rules (mini-device position is per-shape, the zoom
        // endpoints recompute from the new layout on the next frame — no restart needed).
        StatusBar.ShapeChanged += shape =>
        {
            var value = (DeviceShape)(int)shape;
            if (_config.Shape == value)
                return;
            _config.Shape = value;
            _config.Save(Plugin.PluginInterface);
        };
        // Dynamic status bar pilot: the Messages app's header actions (Security/AppHeader.cs).
        // The provider is app-agnostic from the bar's point of view — it asks the registry by
        // the open app's id; this app's callbacks are the tablet's own methods.
        _messagesHeader = new MessagesHeaderProvider(new MessagesHeaderProvider.Callbacks
        {
            // IN-APP back (user directive): closes the open conversation / returns to the
            // conversation list. NOT CloseApp — the app stays open.
            Back = () => _messages.CloseConversationOrBack(),
            NewMessage = () => _messages.ToggleFriendPicker(),
            SendMod = () => _messages.ToggleSendModPicker(),
            PopOut = () => { if (_messages.SelectedPeer is { } p) PopOut(p); },
            PopIn = () => { if (_messages.SelectedPeer is { } p) PopIn(p); },
            // The app-specific settings cog: toggles the dropdown that slides down from the
            // top of the Messages area (Security/MessagesSettingsMenu).
            Settings = () => _messages.ToggleSettingsMenu(),
            // Sync pills (pair-state affordance): the pill click routes the consent action
            // through the inbox and the messenger's encoded path. Approve=true is implicit in
            // the pill id (the provider passes it as the decision bit).
            SyncState = peer => _messenger?.Sync.StateOf(peer) ?? SyncPairs.PairState.None,
            SyncSecondsLeft = peer => _messenger?.SyncRequestSecondsLeft(peer),
            SyncPill = (pillId, approve) =>
            {
                if (_messenger is null || _messages.SelectedPeer is not { } peer)
                    return;
                if (SyncPrompt.OpensMenu(_messenger.Sync.StateOf(peer)))
                    return; // the paired pill opens the screen's block menu, not a transition
                var evt = SyncPrompt.ClickEvent(_messenger.Sync.StateOf(peer), pillId);
                if (evt is null)
                    return;
                var reply = _messenger.Sync.LocalAction(peer, evt.Value, approve);
                if (reply is not null)
                    _messenger.SendEnvelope(peer, reply);
            },
            TransferState = peer => _messenger?.TransferStateOf(peer) ?? TransferState.State.Idle,
            TransferSecondsLeft = peer => _messenger?.TransferSecondsLeft(peer),
            TransferPill = (pillId, accept) =>
            {
                if (_messenger is null || _messages.SelectedPeer is not { } peer)
                    return;
                if (pillId == SyncPrompt.IdTxAccept)
                {
                    // Open the review card: the receiver sees name/author/size/cap BEFORE
                    // Accept (never one-click accept inside the header).
                    var info = _messenger.TransferOfferOf(peer);
                    if (info is not null)
                        _transferCard.Model.Open(info);
                    else
                        _messenger.AcceptTransfer(peer);
                }
                else if (pillId == SyncPrompt.IdTxDecline)
                    _messenger.DeclineTransfer(peer);
                else if (pillId == SyncPrompt.IdTxCancel)
                    _messenger.CancelTransfer(peer, local: true);
            },
        });
        AppHeaderRegistry.Register(_messagesHeader);
        // Status-bar relocation (stage 2): AetherLens post detail's back action and Penumbra's
        // Folders + Update controls moved out of the app screens into the top bar. Same
        // app-agnostic registry as the Messages pilot — the shell asks by the open app's id.
        _aetherLensHeader = new AetherLensHeaderProvider(new AetherLensHeaderProvider.Callbacks
        {
            Back = () => _aetherLens.ClosePost(),
        });
        AppHeaderRegistry.Register(_aetherLensHeader);
        _penumbraHeader = new PenumbraHeaderProvider(new PenumbraHeaderProvider.Callbacks
        {
            Back = PenumbraBack,
            Folders = GoFolders,
        });
        AppHeaderRegistry.Register(_penumbraHeader);
        if (messenger is not null)
            messenger.IsPeerVisible = peer => _popout.IsVisible(peer, SelectedPeer);
        _profileCard = new ProfileCard(textures, log);
        _transferCard.Messenger = messenger;
        _transferCard.Accept = peer => _messenger?.AcceptTransfer(peer);
        _transferCard.Decline = peer => _messenger?.DeclineTransfer(peer);
        _transferCard.Storage = () =>
        {
            var cap = _config.SyncStorageCapBytes > 0 ? _config.SyncStorageCapBytes : Security.BlobStore.DefaultCapBytes;
            return (cap, 0);
        };
    }

    /// <summary>Peers floating in their own windows, in the order they were popped out.</summary>
    public IReadOnlyList<string> PoppedPeers => _config.MessagingEnabled ? _popout.Peers : Array.Empty<string>();

    /// <summary>Stops the radio service and the Twitch audio service (plugin teardown).
    /// Null-safe for tests.</summary>
    public void DisposeRadio()
    {
        _radio?.Dispose();
        try { _twitchAudio?.Dispose(); } catch { }
        _twitchAudio = null;
        if (TwitchTestRow.PlaybackHost is Security.TwitchAudioService)
            TwitchTestRow.PlaybackHost = null;
        if (MusicRow.PlaybackHost is Security.TwitchAudioService)
            MusicRow.PlaybackHost = null;
        MusicRow.PlayPlan = null;
        // The Twitch screen stack too: the supervisor joins its render thread, the chat
        // disconnects, and the screen itself drops its textures. Recreated lazily on the next
        // Overture draw.
        try { _twitchScreen?.Dispose(); } catch { }
        _twitchScreen = null;
        try { _twitchChat?.Dispose(); } catch { }
        _twitchChat = null;
        try { _twitchGql?.Dispose(); } catch { }
        _twitchGql = null;
        try { _twitchSupervisor?.Dispose(); } catch { }
        _twitchSupervisor = null;
    }

    /// <summary>True when the given peer's chat is floating in its own window.</summary>
    public bool IsPoppedOut(string peer) => _config.MessagingEnabled && _popout.Shows(peer);

    /// <summary>Pops a conversation out into its own floating window (no-op when it already
    /// floats): deselects it in the tablet so it is never shown twice.</summary>
    public void PopOut(string peer)
    {
        // The Messenger switch is the only way in: while it is off nothing may float.
        if (!_config.MessagingEnabled)
            return;
        if (_popout.PopOut(peer) is null)
            return;
        if (string.Equals(_messages.SelectedPeer, peer, StringComparison.Ordinal))
            _messages.Deselect();
    }

    /// <summary>Pops a floating conversation back into the tablet: drops its float and shows it
    /// in the tablet's chat pane. Does nothing when the peer isn't floating. This is the only
    /// dismiss path for a float (its header has no close control).</summary>
    /// <remarks>Only an on-screen tablet (open, not minimised) receives the conversation — the
    /// same rule Plugin.cs's inbound DM handler uses to decide whether the tablet can show a
    /// row. While the tablet is closed or minimised the float is simply dismissed, so popping in
    /// never wakes the tablet; the conversation row is still there next time it is opened.</remarks>
    public void PopIn(string peer)
    {
        if (_popout.PopIn(peer) is null)
            return;
        if (!_config.TabletOpen || _config.TabletMinimized)
            return;
        OpenConversation(peer);
    }

    public void Toggle()
    {
        if (!_config.TabletOpen)
        {
            _config.TabletOpen = true;
            _config.TabletMinimized = false;
            BeginZoomGrow(fromMini: false);
        }
        else if (_config.TabletMinimized)
        {
            _config.TabletMinimized = false;
            BeginZoomGrow(fromMini: true);
        }
        else
        {
            _config.TabletOpen = false;
            BeginZoomShrink(toMini: false);
        }
    }

    /// <summary>The status bar's ✕ close pill: closes the tablet window COMPLETELY — the same
    /// close the drawer header's "x" does (TabletOpen false, shrinking to nothing; not the
    /// mini device). Minimising instead sets TabletMinimized and leaves TabletOpen true (the
    /// centre pill, StatusBar.MinimizeRequested). Persisted so a closed tablet stays closed
    /// across a reload; the plugin and its HTTP bridge keep running, and the tablet comes back
    /// through the existing reopen paths (Toggle from /wr, /wardrobe, the Dalamud main/config
    /// UI). A no-op when the window is already closed (a stale release frame can never start a
    /// second shrink).</summary>
    private void CloseTablet()
    {
        if (!_config.TabletOpen)
            return;
        _config.TabletOpen = false;
        BeginZoomShrink(toMini: false);
        _config.Save(Plugin.PluginInterface);
    }

    // ---- Open/close zoom geometry ---------------------------------------------------------

    /// <summary>Monotonic milliseconds (only differences are used, so the epoch is irrelevant).</summary>
    private static double NowMs() => System.Diagnostics.Stopwatch.GetTimestamp() * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

    /// <summary>True when the user prefers reduced motion: the global Settings → Accessibility
    /// switch (Configuration.ReducedMotion), read live from Security/ReducedMotionPolicy.Enabled
    /// — the shell publishes the stored value into that static every frame. Every animation
    /// consumer in the shell and the app screens honours it (snaps, never eases).</summary>
    private static bool ReducedMotion => ReducedMotionPolicy.Enabled;

    /// <summary>The device's full rect for the current shape/scale: where the default open
    /// position (centred) is derived from. Used to seed a grow-from-closed's small start rect and
    /// to keep the animating rect anchored to the shape the user configured.</summary>
    private Vector2 FullBaseSize()
    {
        var shape = DeviceLayout.Of((int)_config.Shape);
        return DeviceLayout.BaseSize(shape, TabletBaseSize);
    }

    /// <summary>The mini device's body size for the ACTIVE device shape (matches
    /// DrawMinimizedBar's body size × scale), so a grow out of the minimised state starts
    /// exactly from the mini's rect.</summary>
    private Vector2 MiniSize(float scale) =>
        MiniDevice.Size(DeviceLayout.Of((int)_config.Shape)) * scale;

    /// <summary>The mini device's screen rect: where DrawMinimizedBar put (or would put) the
    /// mini body. Same anchor rule as DrawMinimizedBar: the saved TabletMiniX/Y when set, else
    /// the viewport's bottom-left corner inset 24px. Computed without touching config so a grow
    /// from closed and a grow from the mini share the same start point.</summary>
    private (Vector2 Min, Vector2 Max) MiniRect()
    {
        var size = MiniSize(TabletBaseSize);
        Vector2 pos;
        if (_config.TabletMiniX >= 0f && _config.TabletMiniY >= 0f)
            pos = new Vector2(_config.TabletMiniX, _config.TabletMiniY);
        else
        {
            var vp = ImGui.GetMainViewport();
            pos = new Vector2(vp.Pos.X + 24f, vp.Pos.Y + vp.Size.Y - size.Y - 24f);
        }
        return (pos, pos + size);
    }

    /// <summary>The tablet window's full rect: the saved per-shape position when set, else the
    /// viewport centre (the same anchor rule Draw() applies to SetNextWindowPos).</summary>
    private (Vector2 Min, Vector2 Max) FullRect()
    {
        var size = FullBaseSize();
        var (posX, posY) = _config.ShapePos;
        Vector2 min;
        if (posX >= 0f && posY >= 0f)
            min = new Vector2(posX, posY);
        else
        {
            var c = ImGui.GetMainViewport().GetCenter();
            min = c - size * 0.5f;
        }
        return (min, min + size);
    }

    /// <summary>The small start rect for a grow from FULLY CLOSED: there is no mini device on
    /// screen to grow out of, so the tablet opens around the centre of its full rect — the
    /// natural point the window spawns at (centred when it has no saved position). A quarter
    /// of the full size (0.25 linear = 1/16 area), which reads as "the tablet zooms out of its
    /// own middle".</summary>
    private (Vector2 Min, Vector2 Max) ClosedSmallRect(Vector2 fullMin, Vector2 fullMax)
    {
        var c = (fullMin + fullMax) * 0.5f;
        var half = (fullMax - fullMin) * 0.125f; // half of a quarter-size box
        return (c - half, c + half);
    }

    /// <summary>Begins a grow (small → full). Called from every path that un-minimises or
    /// re-opens the tablet. Sets <paramref name="fromMini"/> true when the mini device was on
    /// screen (its rect is the start), false when the tablet was fully closed (a small rect
    /// around the centre instead).</summary>
    private void BeginZoomGrow(bool fromMini)
    {
        var full = FullRect();
        var small = fromMini ? MiniRect() : ClosedSmallRect(full.Min, full.Max);
        _zoomSmallMin = small.Min;
        _zoomSmallMax = small.Max;
        _zoomFullMin = full.Min;
        _zoomFullMax = full.Max;
        _zoomPhase = ZoomPhase.Growing;
        _zoomStartMs = NowMs();
    }

    /// <summary>Begins a shrink (full → small): the tablet content is drawn in the shrinking rect
    /// and fades out; when Done, the caller's final state (mini device for minimise, nothing for
    /// close) takes over. Target is the mini device for minimise — so the tablet visibly folds
    /// into the mini's spot — and a quarter-size box around its centre for close.</summary>
    private void BeginZoomShrink(bool toMini)
    {
        var full = FullRect();
        var small = toMini ? MiniRect() : ClosedSmallRect(full.Min, full.Max);
        _zoomSmallMin = small.Min;
        _zoomSmallMax = small.Max;
        _zoomFullMin = full.Min;
        _zoomFullMax = full.Max;
        _zoomPhase = ZoomPhase.Shrinking;
        _zoomStartMs = NowMs();
    }

    /// <summary>One frame of the active zoom: elapsed since the phase began. Keeps the phase
    /// time-based (not frame-count) so a hitch never speeds it up or stalls it.</summary>
    private ZoomTransition.Result ZoomFrame(out bool finished)
    {
        var elapsed = (float)(NowMs() - _zoomStartMs);
        var r = ZoomTransition.Evaluate(
            (_zoomSmallMin, _zoomSmallMax),
            (_zoomFullMin, _zoomFullMax),
            growing: _zoomPhase == ZoomPhase.Growing,
            elapsedMs: elapsed,
            durationMs: ZoomTransition.DurationMs,
            reducedMotion: ReducedMotion);
        finished = r.Done;
        return r;
    }

    /// <summary>The peer whose conversation is open in the messenger (null = none/other screen).</summary>
    public string? SelectedPeer
        => _config.TabletOpen && !_config.TabletMinimized && _screen == Screen.Messages && _config.MessagingEnabled ? _messages.SelectedPeer : null;

    /// <summary>Opens the tablet straight into the Settings app (the notifications panel's cog
    /// button — the only way in since the home-screen tile was removed).</summary>
    public void OpenSettings() => OpenApp("settings");

    /// <summary>Opens the tablet straight into a conversation (used by the floating popups).</summary>
    public void OpenConversation(string peer)
    {
        // The Messenger switch is the only way in: while it is off the app cannot be opened
        // (an in-flight popup click is a no-op instead of resurrecting the Messages screen).
        if (!MessagingGate.ShouldShowTile(MessagingGate.AppId, _config.MessagingEnabled))
            return;
        var wasMini = _config.TabletMinimized;
        _config.TabletOpen = true;
        _config.TabletMinimized = false;
        BeginZoomGrow(fromMini: wasMini);
        _screen = Screen.Messages;
        _messages.OpenConversation(peer);
    }

    public void Draw()
    {
        // NOTE: the radio is deliberately not touched here. Playback belongs to the service, not
        // to the tablet's visibility: it keeps playing while the tablet is closed or minimised
        // into the mini phone, and stops only through the Settings switch (ApplyRadioGate) or
        // plugin teardown (DisposeRadio). A stop tied to Draw() would kill the stream on the
        // frame after Play was pressed.
        if (!_config.MessagingEnabled)
            ApplyMessagingGate();
        if (!_config.RadioEnabled)
            ApplyRadioGate();

        // First Draw after construction: the config was restored, so a persisted TabletOpen=true
        // is the tablet being ON, not the user opening it — no surprise zoom on login. The flag
        // is consumed here exactly once, so every later transition (Toggle, status-pill
        // minimise, mini click) animates. Consequence: if the config restored TabletOpen=true
        // AND TabletMinimized=true, the mini device simply appears without a reverse zoom (the
        // right call: nobody asked for a transition, they just logged in).
        if (!_zoomInitialised)
        {
            _zoomInitialised = true;
            _zoomPhase = ZoomPhase.Idle;
        }

        // The state to paint is decided by TabletDraw.Decide (pure, tested): the precedence
        // matters and is easy to break silently — see that method's doc for the invariants.
        // The one twist here is the shrinking phase's Done: it swaps the state as it goes Idle
        // (the mini device or nothing) and then falls through to the shared decision, so there
        // is exactly one place that maps the flags to what gets painted.
        if (_zoomPhase == ZoomPhase.Shrinking)
        {
            var zoomDone = ZoomFrame(out var zoomFinished);
            if (!zoomFinished)
            {
                // Still shrinking: draw the tablet in the zoom's rect. The state it shrinks to
                // is reached on the Done frame below, never mid-shrink.
                DrawTablet(zoomDone, contentAlpha: zoomDone.ContentAlpha);
                return;
            }
            _zoomPhase = ZoomPhase.Idle;
        }

        var mode = TabletDraw.Decide(
            open: _config.TabletOpen,
            minimized: _config.TabletMinimized,
            zooming: _zoomPhase is ZoomPhase.Growing or ZoomPhase.Shrinking,
            zoomDone: false);

        switch (mode)
        {
            case TabletDrawMode.Nothing:
                return;
            case TabletDrawMode.MiniDevice:
                DrawMinimizedBar(TabletBaseSize);
                return;
            case TabletDrawMode.TabletZoom:
                {
                    // A grow in flight draws the tablet content in the growing rect (the caller
                    // that un-minimised started it with BeginZoomGrow); once it reports Done the
                    // normal full-rect path takes over with the exact full rect. Reduced motion:
                    // the first Evaluate comes back Done at the full rect, so the grow snaps
                    // with no intermediate frames.
                    var zoom = ZoomFrame(out var zoomFinished);
                    if (zoomFinished)
                        _zoomPhase = ZoomPhase.Idle;
                    DrawTablet(zoom, contentAlpha: zoom.ContentAlpha);
                    return;
                }
            default:
                // Idle: the steady-state full-rect draw, unchanged.
                DrawTablet(null, contentAlpha: 1f);
                return;
        }
    }

    /// <summary>
    /// Draws the tablet window (the full shell: chrome, status bar, screens, drawer). When
    /// <paramref name="zoom"/> is non-null the window is placed/sized at the zoom's animating
    /// rect and the content is faded by <paramref name="contentAlpha"/> — the zoom frame is the
    /// only thing that changes the window's rect or content alpha; the steady-state call (zoom
    /// null) is exactly the old behaviour (saved position / centred, base size).
    /// </summary>
    private void DrawTablet(ZoomTransition.Result? zoom, float contentAlpha, bool zoomFinished = true)
    {
        // The tablet draws at its shape's fixed design size — no user scaling.
        var scale = TabletBaseSize;
        // Publish the layout mode for the screens (Messages reads it for stacked list/chat).
        NarrowLayout = _config.Shape == DeviceShape.Phone;
        // Device shape: Tablet keeps its landscape 760×520 base; Phone switches to a portrait
        // 380×680 base (roughly a 9:16 phone). The scale slider works the same for both.
        var shape = DeviceLayout.Of((int)_config.Shape);
        var baseSize = DeviceLayout.BaseSize(shape, scale);
        var drawerH = 300f * scale;

        // Slide the sheet: open when a mod is selected, close when none is. The tablet itself keeps
        // its size; the window grows downward so the settings sheet can slide out from under the
        // tablet's bottom edge, attached below it.
        var target = _drawerDir is null ? 0f : 1f;
        var dt = ImGui.GetIO().DeltaTime;
        // Reduced motion: the sheet is at its open/closed position in the same frame (a snap,
        // no slide out from under the tablet's bottom edge).
        _drawerT = ReducedMotion
            ? target
            : Math.Clamp(_drawerT + Math.Sign(target - _drawerT) * Math.Min(dt * 8f, Math.Abs(target - _drawerT)), 0f, 1f);
        if (_drawerT <= 0.001f && _drawerDir is null)
            _drawerClosingDir = null;
        var eased = 1f - (1f - _drawerT) * (1f - _drawerT); // ease-out
        _easedDrawer = eased;
        // The tablet window itself is a fixed size: apps live inside it, and the mod settings
        // sheet is drawn in its own separate window attached below the tablet instead of growing
        // the tablet window.
        //
        // Zoom: while a transition is active the window is placed at the zoom's animating rect
        // (absolute screen coords, so the rect never jumps between frames and a grow out of the
        // mini device starts exactly where the mini was). Idle keeps the old anchor rule.
        var size = baseSize;
        Vector2 windowPos;
        Vector2 windowSize;
        var zooming = zoom is not null;
        if (zoom is { } z)
        {
            windowPos = z.Min;
            windowSize = z.Size;
        }
        else
        {
            windowSize = size;
            var (posX, posY) = _config.ShapePos;
            var pos = new Vector2(posX, posY);
            if (pos.X >= 0f && pos.Y >= 0f)
                ImGui.SetNextWindowPos(pos, ImGuiCond.Always);
            else
            {
                var center = ImGui.GetMainViewport().GetCenter();
                ImGui.SetNextWindowPos(center, ImGuiCond.Always, new Vector2(0.5f, 0.5f));
            }
            windowPos = default; // unused when zoom==null
        }

        EnsureWallpaper();

        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(0f, 0f));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, TabletChrome.Radius * scale);
        ImGui.PushStyleColor(ImGuiCol.WindowBg, TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Surface, 0f)));
        var flags = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse;
        ImGui.SetNextWindowSize(windowSize, ImGuiCond.Always);
        if (zooming)
            ImGui.SetNextWindowPos(windowPos, ImGuiCond.Always);
        // Snapshot the global style stacks BEFORE any push of our own (the first one in the
        // frame is the truth): if a previous panel/frame left pushes behind, the guard below
        // would otherwise leave them on top for the rest of the game.
        var (baseColorDepth, baseVarDepth) = TabletChrome.StyleDepth();
        var windowOpen = false;
        try
        {
        windowOpen = ImGui.Begin("Wardrobe Atelier", flags);
        if (windowOpen)
        {
            var stylePushed = false;
            IDisposable? fontPush = null;
            try
            {
            TabletChrome.PushStyle();
            stylePushed = true;
            fontPush = TabletFont.Push();
            // Text on the tablet is 18px at the 100% design size and scales only with the tablet.
            // Normalise against the font actually in use (the synced app font or Dalamud's default)
            // so the text is the same pixel size whichever font is active: reset the window scale
            // to 1 first, read the font's base size, then apply the ratio we want.
            ImGui.SetWindowFontScale(1f);
            var activeFontPx = MathF.Max(1f, ImGui.GetFontSize());
            var fontScale = scale / TabletBaseSize;
            // Zoom rect vs full rect: the window (and its chrome) is drawn in a rect that is
            // smaller than the design size mid-transition. Text must not reflow at that size —
            // the layout constants are tuned for the full size — so the whole UI keeps its
            // design metrics and is simply CLIPPED to the animating window rect. The visible
            // effect is a mask-reveal of the full-size UI inside a zooming frame, which reads
            // as the window growing, not as text resizing: ImGui cannot scale glyph layout to
            // an animated factor anyway (font sizes are baked into the atlas).
            //
            // Content fade: push the window alpha while zooming. ImGui honours it on every
            // draw call we do (rects, images, text), so the full-size content fades in on
            // open and out on close WITHOUT touching any screen code.
            var alphaPushed = false;
            if (zoom is not null && contentAlpha < 0.999f)
            {
                ImGui.PushStyleVar(ImGuiStyleVar.Alpha, contentAlpha);
                alphaPushed = true;
            }
            // Crop the window's paint to the animating rect: the layout draws at the full design
            // size while the window is still small (text is baked at one size), and a screen's
            // own PushClipRect(contentPos, +contentSize) — computed from baseSize — would let
            // content spill outside the animating frame. An outer draw-list clip bounds it.
            var zoomClip = zoom is { } zc;
            if (zoomClip)
                ImGui.GetWindowDrawList().PushClipRect(zoom!.Value.Min, zoom.Value.Max, true);
            try
            {
            ImGui.SetWindowFontScale((20f * fontScale) / activeFontPx);
            _dragRects.Clear();
            var tabletTop = ImGui.GetCursorScreenPos();
            _lastTabletTop = tabletTop;
            // The screen's own content rect: BeginAppContent rewrites contentPos/contentSize to the
            // app's padded child area, so the shell (status bar, nav bar) keeps these.
            Vector2 screenPos = default, screenSize = default;
            // Per-app theme: system apps (Home, Settings) use the Wardrobe palette; the Penumbra app
            // uses its own. A custom theme pushed from the desktop app overrides all of them.
            // Advance the app-window animation (0 = at the tile, 1 = fully open). Closing runs the
            // open animation backwards, so an app shrinks back into its tile when dismissed.
            // Reduced motion: the open/close zoom snaps — 0 -> 1 on the frame the app opens and
            // 1 -> 0 on the frame it closes, so the card goes straight to its home tile / full
            // rect with no eased intermediate (the closing hand-off still runs GoHome()).
            // Open/close zoom pacing (user-tuned): 0.55 s with a quintic ease-out — slower than
            // the original 0.28 s cubic (which lunged out of the tile), spending more of its
            // time settling into the full rect. Constant must match the divisor below.
            const float AppZoomSeconds = 0.55f;
            var dtApp = ImGui.GetIO().DeltaTime;
            if (_closingApp)
            {
                _appOpenT = ReducedMotion ? 0f : MathF.Max(0f, _appOpenT - dtApp / AppZoomSeconds);
                if (_appOpenT <= 0f)
                {
                    _closingApp = false;
                    GoHome();
                }
            }
            else if (_screen != Screen.Home && _appOpenT < 1f)
                _appOpenT = ReducedMotion ? 1f : MathF.Min(1f, _appOpenT + dtApp / AppZoomSeconds);

            var theme = AppTheme.Custom ?? (_screen == Screen.Folders || _screen == Screen.Mods || _screen == Screen.Detail
                ? AppTheme.Penumbra
                : _screen == Screen.AetherLens ? AppTheme.AetherLens
                : _screen == Screen.Kupo ? AppTheme.Penumbra
                : AppTheme.Wardrobe);
            // The bottom nav band is retired (nav bar removed): 0 bottom inset lets content run
            // to the screen's bottom padding edge on every screen.
            var statusH = StatusBar.Height(scale);
            // The wallpaper stays visible behind the notification bar (and around the app window)
            // on every screen, so apps look like overlays on the home screen.
            var wallpaperBg = _wallpaper;
            Vector2 contentPos, contentSize;
            TabletChrome.SetTheme(theme);
            TabletChrome.PushColors();
            try
            {
            // The app window card is painted on THIS list (the shell's), not the screen child's:
            // the child is clipped to the padded content rect, which discards the card's ±3px
            // overhang, the outline's outward half and the +4px shadow entirely (the "no
            // outline visible on any app" regression). Commands appended here render after the
            // wallpaper but BEFORE the child content, so the card fill sits behind the app UI.
            var shellDl = ImGui.GetWindowDrawList();
            TabletChrome.BeginScreen("tablet-screen", baseSize, out contentPos, out contentSize, wallpaperBg, 0f, statusH, tile: _screen != Screen.Home);
                // The screen's own content rect: BeginAppContent below rewrites contentPos/contentSize
                // to the app's padded child area, so the shell (status bar, nav bar) must keep these.
                (screenPos, screenSize) = (contentPos, contentSize);

                // App window: a rounded card that zooms in from the home tile on open.
                var hasAppWin = _screen != Screen.Home;
                var appWinMin = default(Vector2);
                var appWinMax = default(Vector2);
                var appWinRadius = 0f;
                var animMin = default(Vector2);
                var animMax = default(Vector2);
                if (hasAppWin)
                {
                    var appDl = shellDl;
                    var winMin = new Vector2(contentPos.X - 3f, contentPos.Y - 3f);
                    var winMax = contentPos + contentSize + new Vector2(3f, 3f);
                    var openT = _appOpenT;
                    // Quintic ease-out: gentler launch than the old cubic — most of the zoom's
                    // time goes to the settle instead of the first frames.
                    var easedOpen = 1f - (1f - openT) * (1f - openT) * (1f - openT) *
                        (1f - openT) * (1f - openT);
                    var from = _appOpenFrom;
                    if (from.X <= 0f || from.Y <= 0f)
                    {
                        from = new Vector2((winMin.X + winMax.X) * 0.5f, (winMin.Y + winMax.Y) * 0.5f);
                        _appOpenFrom = from;
                    }
                    // Interpolate the window rect between the icon's centre (tiny) and the full
                    // window; the start is a near-point so the zoom reads as growing out of the
                    // clicked icon itself.
                    var s = 0.04f + 0.96f * easedOpen;
                    var cx = from.X + ((winMin.X + winMax.X) * 0.5f - from.X) * easedOpen;
                    var cy = from.Y + ((winMin.Y + winMax.Y) * 0.5f - from.Y) * easedOpen;
                    var w2 = (winMax.X - winMin.X) * 0.5f * s;
                    var h2 = (winMax.Y - winMin.Y) * 0.5f * s;
                    var animMinT = new Vector2(cx - w2, cy - h2);
                    var animMaxT = new Vector2(cx + w2, cy + h2);
                    animMin = animMinT;
                    animMax = animMaxT;
                    var radiusPx = (14f + (1f - easedOpen) * 10f) * scale;
                    // Shadow + window fill (the app's body colour) behind the content. Every app
                    // now draws over a glass veil — the same Body-at-VeilAlpha card the pop-out
                    // chat windows use (alpha derived locally; the shared theme stays opaque) —
                    // instead of the old opaque Body fill (Messages was fully transparent).
                    // Card outline: the shared themed treatment (OutlineFor) on every app window
                    // so the card edge reads against the wallpaper and follows the app palette.
                    // Drawn AFTER the shadow+fill — these lines sit exactly on the fill's edge,
                    // so an earlier position is painted over and the outline disappears.
                    appDl.AddRectFilled(animMin + new Vector2(0f, 4f * scale), animMax + new Vector2(0f, 4f * scale), 0x66000000u, radiusPx);
                    appDl.AddRectFilled(animMin, animMax, ImGui.ColorConvertFloat4ToU32(TabletChrome.WithAlpha(TabletChrome.Body, FloatingChatPanel.VeilAlpha)), radiusPx);
                    var appOutline = TabletChrome.OutlineFor();
                    // Both rings derive from the APP THEME — the old outer hairline was hardcoded
                    // black (0,0,0,0.40), which read as a black band around the card over the
                    // wallpaper instead of following the app's palette like the interior outlines.
                    // The outer ring keeps a softer (low-alpha) pass of the stroke colour for edge
                    // depth; the inner ring is the full-strength themed stroke.
                    appDl.AddRect(animMin, animMax, TabletChrome.GuiColor(TabletChrome.WithAlpha(appOutline.Stroke, 0.40f)), radiusPx, ImDrawFlags.RoundCornersAll, 3f * scale);
                    appDl.AddRect(animMin, animMax, TabletChrome.GuiColor(appOutline.Stroke), radiusPx, ImDrawFlags.RoundCornersAll, 1.5f * scale);
                    // NOTE: no outer clip is pushed for the animation here. The app content is
                    // bounded to the animating rect by the explicit clipMin/clipMax handed to
                    // BeginAppContent (a push on the INNER child's stack); an outer ImGui.PushClipRect
                    // on this child would leak (it was never popped) and would also clip the card's
                    // own outline strokes on this list to the animating rect mid-zoom.
                    appWinMin = winMin;
                    appWinMax = winMax;
                    appWinRadius = 14f * scale;

                    // Clicking the tablet outside the app window (the strip around the card, below
                    // the notification bar) closes the app with the same zoom-back as Home.
                    // EXCEPTION: the status bar's slide-out notifications panel is a
                    // foreground-draw-list overlay (no ImGui window) covering the right edge of
                    // this strip. Without the swallow flag a click on the panel landed here and
                    // CLOSED THE OPEN APP (the user's bug report): the panel's own click routing
                    // (StatusBar.Draw -> Security/NotifyPanelHit.cs) dismisses the panel and
                    // latches the provider's swallow flag for this and every other shell/app
                    // handler to honour; the shell's handlers run before the bar's routing, so
                    // they read that flag one frame behind the click (ClickSwallowHeld), the same
                    // frame the shell's own CloseApp runs on.
                    // SAFE ZONES (user rule): the status bar sits ABOVE the app card — inside
                    // this very "outside the app window" strip — so a click on the notifications
                    // CHIP opened the panel and fired CloseApp in the same frame; and while the
                    // panel is open its docked rect (full screen height at the right edge) also
                    // lies in the strip. OutsideCloseSafe (Security/NotifyPanelHit.cs ->
                    // IsSafeFromOutsideClose) subtracts both from the close trigger, independent
                    // of the one-frame-behind swallow flag relay. Every other strip click still
                    // closes the app exactly as before; a closed panel excludes nothing.
                    if (!_closingApp && _appOpenT >= 1f
                        && !NotificationsProvider.Instance.ClickSwallowHeld
                        && !NotificationsProvider.Instance.OutsideCloseSafe(ImGui.GetIO().MousePos)
                        && !OnStatusHeaderAction(ImGui.GetIO().MousePos)
                        && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
                    {
                        var mouse = ImGui.GetIO().MousePos;
                        var scrMin = tabletTop + new Vector2(TabletChrome.Bezel);
                        var scrMax = tabletTop + baseSize - new Vector2(TabletChrome.Bezel);
                        var inScreen = mouse.X >= scrMin.X && mouse.X <= scrMax.X && mouse.Y >= scrMin.Y && mouse.Y <= scrMax.Y;
                        var inWindow = mouse.X >= winMin.X && mouse.X <= winMax.X && mouse.Y >= winMin.Y && mouse.Y <= winMax.Y;
                        if (inScreen && !inWindow)
                            CloseApp();
                    }
                }

                // Clip to the app-window CARD rect when an app is open: card-style app outlines
                // sit ON the card edge, outside the padded content rect, so a content-rect clip
                // discards them entirely (the "no outline visible on any app" regression). The
                // animated zoom clip inside BeginAppContent still bounds content during the
                // animation; on the home screen (no app window) the padded rect stays the clip.
                if (hasAppWin)
                    ImGui.PushClipRect(appWinMin, appWinMax, true);
                else
                    ImGui.PushClipRect(contentPos, contentPos + contentSize, true);
                // Shared app-window template: all apps draw inside the same padded, scrollable area.
                // The animation's closing state keeps the app code alive until the zoom-back finishes.
                if (hasAppWin)
                {
                    var clipMin = new Vector2(MathF.Max(appWinMin.X, animMin.X), MathF.Max(appWinMin.Y, animMin.Y));
                    var clipMax = new Vector2(MathF.Min(appWinMax.X, animMax.X), MathF.Min(appWinMax.Y, animMax.Y));
                    TabletChrome.BeginAppContent("##app-content", contentPos, contentSize, scale, clipMin, clipMax, out contentPos, out contentSize);
                }
                ImGui.PushClipRect(contentPos, contentPos + contentSize, true);
                ImGui.SetCursorScreenPos(contentPos);
                switch (_screen)
                {
                    case Screen.Home: DrawHome(contentSize, scale); break;
                    case Screen.Settings: DrawSettings(contentSize, scale); break;
                    case Screen.AetherLens: _aetherLens.Draw(contentPos, contentSize, scale); break;
                    case Screen.Kupo: _kupo.Draw(contentPos, contentSize, scale); break;
                    case Screen.Messages: _messages.Draw(contentPos, contentSize, scale); break;
                    case Screen.Radio: DrawRadio(contentPos, contentSize, scale); break;
                    case Screen.Folders: DrawFolders(contentSize, scale); break;
                    default: DrawModList(contentSize, scale); break;
                }
                ImGui.PopClipRect();
                if (hasAppWin)
                    TabletChrome.EndAppContent();
                if (_screen != Screen.Home)
                    ImGui.PopClipRect();
                TabletChrome.EndScreen();

                // Re-mask the app window's rounded corners: content drawn inside the clip rect
                // reaches the card's square corners, so paint the screen backdrop over them.
                if (hasAppWin && _appOpenT >= 1f)
                    TabletChrome.MaskAppCorners(appWinMin, appWinMax, appWinRadius);

                // Notification/status bar across the top of the screen (Pixel-style).
                StatusBar.Use24Hour = _config.TabletClock24Hour;
                // The global "Reduced motion" preference is published every frame so every UI
                // class (StatusBar, the app screens, the pop-outs) reads one static without a
                // config dependency — the same sync pattern as Use24Hour above.
                ReducedMotionPolicy.Enabled = _config.ReducedMotion;
                // The centre pill names the open app (lowercase); empty on the home screen.
                StatusBar.AppLabel =
                    _screen == Screen.Folders || _screen == Screen.Mods || _screen == Screen.Detail ? "penumbra"
                    : _screen == Screen.Settings ? "settings"
                    : _screen == Screen.AetherLens ? "aetherlens"
                    : _screen == Screen.Kupo ? "kupo!"
                    : _screen == Screen.Messages ? "messages"
                    : _screen == Screen.Radio ? "radio"
                    : null;
                // App-header actions (Security/AppHeader.cs): the open app's id selects its
                // registered provider; while the app window is animating (opening/closing) the
                // actions are hidden (the pill does not slide with them); the provider gets the
                // app's live state (Messages pilot: selection / pop-out).
                StatusBar.AppId =
                    _screen == Screen.Folders || _screen == Screen.Mods || _screen == Screen.Detail ? "penumbra"
                    : _screen == Screen.Settings ? "settings"
                    : _screen == Screen.AetherLens ? "aetherlens"
                    : _screen == Screen.Kupo ? "kupo"
                    : _screen == Screen.Messages ? MessagingGate.AppId
                    : _screen == Screen.Radio ? RadioGate.AppId
                    : null;
                StatusBar.AppAnimating = _closingApp || _appOpenT < 1f;
                StatusBar.ReducedMotion = ReducedMotion;
                // Compact shape (phone): the header strip is narrow -> icon-only actions.
                StatusBar.IconsOnly = _config.Shape == DeviceShape.Phone;
                // The notifications panel's shape tabs draw the live shape; the bar raises
                // ShapeChanged on a pill click and the shell maps it onto the config + saves.
                StatusBar.PanelShape = DeviceLayout.Of((int)_config.Shape);
                // Per-screen header state (only the open app's provider reads it; the others
                // keep their previous Current — irrelevant while their screen is not open).
                var aetherPostOpen = _screen == Screen.AetherLens && _aetherLens.IsOpenPost;
                var penumbraOpen = _screen == Screen.Folders || _screen == Screen.Mods || _screen == Screen.Detail;
                if (_screen == Screen.Messages)
                {
                    var selectedPeer = _messages.SelectedPeer;
                    var messageState = new MessagesHeaderProvider.State
                    {
                        SelectedPeer = selectedPeer,
                        PoppedOut = selectedPeer is not null && _popout.Shows(selectedPeer),
                        CanMessage = _messenger is not null && _config.MessagingEnabled,
                        SettingsOpen = _messages.SettingsMenuOpen,
                    };
                    _messagesHeader.Current = messageState;
                    StatusBar.AppHeaderState = messageState;
                }
                else if (_screen == Screen.AetherLens)
                {
                    var aetherState = new AetherLensHeaderProvider.State { PostOpen = aetherPostOpen };
                    _aetherLensHeader.Current = aetherState;
                    StatusBar.AppHeaderState = aetherState;
                }
                else if (penumbraOpen)
                {
                    var penumbraState = new PenumbraHeaderProvider.State
                    {
                        FoldersOpen = _screen == Screen.Folders,
                        FolderFiltered = _folderFilter.Length > 0,
                    };
                    _penumbraHeader.Current = penumbraState;
                    StatusBar.AppHeaderState = penumbraState;
                }
                else
                {
                    StatusBar.AppHeaderState = null;
                }
                // The status bar keeps its FIXED home at the screen's top-left inset — it must
                // NOT ride on the app card's rect (contentPos is now the vertically centred
                // card top; deriving the bar from it slid the clock down and the bundle looked
                // top-stuck). Same anchor as the home screen: screen inset + ScreenContentInset.
                var barTop = tabletTop + new Vector2(TabletChrome.Bezel + TabletChrome.ScreenContentInset.X,
                                                      TabletChrome.Bezel + TabletChrome.ScreenContentInset.Y);
                _statusBar.Draw(barTop, baseSize.X - TabletChrome.Bezel * 2f, scale,
                    tabletTop + new Vector2(TabletChrome.Bezel), tabletTop + baseSize - new Vector2(TabletChrome.Bezel));            }
            finally
            {
                TabletChrome.PopColors();
                // The settings sheet belongs to the tablet shell, not to the app inside the screen,
                // so leave the shell theme active for it.
                TabletChrome.SetTheme(TabletChrome.ShellTheme);
            }

            // Profile card: opens when a profile picture / author name is tapped in Kupo! or
            // AetherLens, drawn over everything else in the tablet.
            // (The Android-style bottom nav bar is retired: close-the-app moved into the status
            // pill's "×" chip, and the pill itself handles minimize.)
            _profileCard.Draw(tabletTop + new Vector2(TabletChrome.Bezel), baseSize - new Vector2(TabletChrome.Bezel * 2f), scale);
            _transferCard.Draw(tabletTop + new Vector2(TabletChrome.Bezel), baseSize - new Vector2(TabletChrome.Bezel * 2f), scale);

            // Drag the tablet by its bezel frame: the strips around the screen, not the screen
            // content itself (apps/buttons live there).
            var bezel = new Vector2(TabletChrome.Bezel);
            var screenMinPt = tabletTop + bezel;
            var screenMaxPt = tabletTop + baseSize - bezel;
            _dragRects.Add((tabletTop, new Vector2(tabletTop.X + baseSize.X, screenMinPt.Y))); // top
            _dragRects.Add((new Vector2(tabletTop.X, screenMinPt.Y), new Vector2(screenMinPt.X, screenMaxPt.Y))); // left
            _dragRects.Add((new Vector2(screenMaxPt.X, screenMinPt.Y), new Vector2(tabletTop.X + baseSize.X, screenMaxPt.Y))); // right
            _dragRects.Add((new Vector2(tabletTop.X, screenMaxPt.Y), tabletTop + baseSize)); // bottom

            // Minimize is the status-bar "minimize" pill (StatusBar.MinimizeRequested); the
            // home-screen tile and the old bezel corner button are both gone.

            if (_drawerT > 0.001f)
            {
                // The sheet lives outside the screen's style push (the colours were popped above),
                // so push the shell theme again or its widgets fall back to ImGui's default theme.
                var drawerTheme = TabletChrome.ShellTheme;
                TabletChrome.SetTheme(drawerTheme);
                TabletChrome.PushColors();
                try
                {
                    DrawDrawer(tabletTop, baseSize, scale, drawerH, eased);
                }
                finally
                {
                    TabletChrome.PopColors();
                    TabletChrome.SetTheme(TabletChrome.ShellTheme);
                }
            }
            HandleDrag();
            _fileDialog.Draw();
            }
            finally
            {
                if (zoomClip)
                    ImGui.GetWindowDrawList().PopClipRect();
                if (alphaPushed)
                    ImGui.PopStyleVar();
            }
            }
            finally
            {
                fontPush?.Dispose();
                // Always pop the tablet style, even when a screen's draw threw: the ImGui style
                // stack is global, and a leftover push would restyle every later window in the
                // game (other plugins included) with the tablet's colours/rounding.
                if (stylePushed)
                    TabletChrome.PopStyle();
            }
        }
        }
        finally
        {
            // The window style vars/color are popped on EVERY path (Begin false included) and
            // only after the window body ran: with ImGui a style push outlives Begin's push of
            // the window's own style (that nested copy is popped at End), so popping before the
            // body would have dropped the WindowBg transparency while the window was open.
            ImGui.PopStyleColor();
            ImGui.PopStyleVar(2);
            if (windowOpen)
                ImGui.End();
        }
        // Belt and suspenders: never let a stray push from anything we drew stay behind.
        TabletChrome.RestoreStyleDepth(baseColorDepth, baseVarDepth, "TabletPanel");
    }

    /// <summary>
    /// Modern Android-style gesture bar: a single centered pill at the bottom of the screen.
    /// Clicking anywhere on it goes Home.
    /// </summary>
    /// <summary>
    /// The Android-style bottom nav bar (gesture pill + glow) was removed: its Home role moved
    /// into the status pill — the "×" chip closes the app, the pill itself minimizes.
    /// </summary>

    private void GoHome()
    {
        CloseDrawer();
        _appOpenT = 1f;
        _closingApp = false;
        _screen = Screen.Home;
        _search = string.Empty;
        _folderFilter = string.Empty;
        ResetColumns();
    }

    /// <summary>
    /// True when the point lies on a status-bar header action (the bar's published slot list,
    /// Security/AppHeader.cs -> StatusBar.LastHeaderSlots). The bar draws LAST in the frame, so
    /// the shell's own click handlers (which run before it) test the previous frame's slots —
    /// the same one-frame-behind convention as NotificationsProvider.ClickSwallowHeld. Without
    /// this a click on a header action pill would ALSO be a "click outside the app window"
    /// strip click and close the app (a header click owns its pill, never the strip).
    /// </summary>
    private bool OnStatusHeaderAction(Vector2 mouse)
    {
        // Only while the bar's header strip is actually on screen (an app is open and the
        // tablet is not minimised): a stale slot list from before a minimise must not guard
        // the mini device's restore click.
        if (_screen == Screen.Home || _config.TabletMinimized)
            return false;
        var slots = StatusBar.LastHeaderSlots;
        for (var i = 0; i < slots.Count; i++)
        {
            var s = slots[i];
            if (mouse.X >= s.Min.X && mouse.X <= s.Max.X && mouse.Y >= s.Min.Y && mouse.Y <= s.Max.Y)
                return true;
        }
        return false;
    }

    /// <summary>Dismisses the open app with the reverse of the open animation (it zooms back
    /// into its home tile) and then shows the home screen.</summary>
    private void CloseApp()
    {
        if (_screen == Screen.Home || _closingApp)
            return;
        _closingApp = true;
        _appOpenT = 1f;
        _messages.CloseSettingsMenu();
        CloseDrawer();
    }

    /// <summary>The collapsed tablet: a miniature DEVICE in the active shape (bezel, wallpaper
    /// screen, centred clock) — a portrait mini-phone for the phone, a landscape mini-tablet for
    /// the tablet. A clean click anywhere on it restores the tablet; dragging moves it.</summary>
    private void DrawMinimizedBar(float scale)
    {
        var miniShape = DeviceLayout.Of((int)_config.Shape);
        var bodySize = MiniDevice.Size(miniShape) * scale;
        var w = bodySize.X;
        var h = bodySize.Y;
        var radius = MiniDevice.RadiusFor(miniShape) * scale;
        var bezel = MiniDevice.BezelFor(miniShape) * scale;
        var screenRadius = MiniDevice.ScreenRadiusFor(miniShape) * scale;
        EnsureWallpaper();
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, radius);
        ImGui.PushStyleColor(ImGuiCol.WindowBg, TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Surface, 0f)));
        var flags = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse;
        ImGui.SetNextWindowSize(bodySize, ImGuiCond.Always);
        if (_config.TabletMiniX >= 0f && _config.TabletMiniY >= 0f)
            ImGui.SetNextWindowPos(new Vector2(_config.TabletMiniX, _config.TabletMiniY), ImGuiCond.Always);
        else
        {
            var vp = ImGui.GetMainViewport();
            ImGui.SetNextWindowPos(new Vector2(vp.Pos.X + 24f, vp.Pos.Y + vp.Size.Y - h - 24f), ImGuiCond.Always);
        }
        var (miniColorDepth, miniVarDepth) = TabletChrome.StyleDepth();
        var miniOpen = false;
        try
        {
        miniOpen = ImGui.Begin("Wardrobe Atelier Mini", flags);
        if (miniOpen)
        {
            var dl = ImGui.GetWindowDrawList();
            var p = ImGui.GetWindowPos();

            // Device body: bezel ring, then the screen inset by the bezel.
            dl.AddRectFilled(p, p + bodySize, ImGui.ColorConvertFloat4ToU32(TabletChrome.BezelColor), radius, ImDrawFlags.RoundCornersAll);
            var screenMin = p + new Vector2(bezel, bezel);
            var screenMax = p + bodySize - new Vector2(bezel, bezel);
            var screenSize = screenMax - screenMin;
            dl.AddRectFilled(screenMin, screenMax, ImGui.ColorConvertFloat4ToU32(TabletChrome.Body), screenRadius, ImDrawFlags.RoundCornersAll);
            DrawMiniWallpaper(dl, screenMin, screenMax, screenRadius);

            // Centred clock, same 12/24h formatting as the status bar.
            var clock = MiniDevice.FormatClock(DateTime.Now, _config.TabletClock24Hour);
            var clockSize = ImGui.CalcTextSize(clock);
            var clockPos = screenMin + (screenSize - clockSize) * 0.5f;
            dl.AddText(clockPos, ImGui.ColorConvertFloat4ToU32(TabletChrome.Text), clock);

            // Input: the whole device is the button. A press is tracked until the pointer moves
            // past the drag threshold; under it the release is a click (restores the tablet),
            // at or over it the press becomes a drag (moves the device, never restores).
            // A click the notifications panel swallowed (it is drawn on the foreground list over
            // the whole screen, so it covers the mini device too when open) never restores.
            var mouse = ImGui.GetIO().MousePos;
            var hovered = mouse.X >= p.X && mouse.X <= p.X + w && mouse.Y >= p.Y && mouse.Y <= p.Y + h;
            var threshold = MiniDevice.DragThreshold * scale;
            if (ImGui.IsMouseClicked(ImGuiMouseButton.Left) && hovered && !NotificationsProvider.Instance.ClickSwallowHeld
                && !NotificationsProvider.Instance.MouseOnPanel(mouse) && !OnStatusHeaderAction(mouse)
                && !NotificationsProvider.Instance.MouseOnOverflow(mouse)
                && !Security.DragOcclusion.Blocked(mouse, FloatingWindowRects.Current))
            {
                _miniPressActive = true;
                _miniDragging = false;
                _miniPressStart = mouse;
                _miniDragOffset = mouse - p;
            }
            if (_miniPressActive)
            {
                if (!_miniDragging)
                {
                    var moved = (mouse - _miniPressStart).Length();
                    if (MiniDevice.IsDrag(moved, threshold))
                        _miniDragging = true;
                }
                if (!ImGui.IsMouseDown(ImGuiMouseButton.Left))
                {
                    _miniPressActive = false;
                    if (_miniDragging)
                    {
                        _miniDragging = false;
                        _config.Save(Plugin.PluginInterface);
                    }
                    else
                    {
                        // Clean click: restore the tablet (grow out of the mini device's rect).
                        _config.TabletMinimized = false;
                        BeginZoomGrow(fromMini: true);
                        _config.Save(Plugin.PluginInterface);
                    }
                }
                else if (_miniDragging)
                {
                    var target = mouse - _miniDragOffset;
                    _config.TabletMiniX = target.X;
                    _config.TabletMiniY = target.Y;
                }
            }
        }
        }
        finally
        {
            ImGui.PopStyleColor();
            ImGui.PopStyleVar(2);
            if (miniOpen)
                ImGui.End();
        }
        TabletChrome.RestoreStyleDepth(miniColorDepth, miniVarDepth, "TabletPanel.Minimized");
    }

    /// <summary>Cover-fit wallpaper + dark veil inside the mini phone's screen rect, mimicking the
    /// big tablet screen (TabletChrome.DrawWallpaper) at miniature size and rounded to the
    /// screen radius.</summary>
    private void DrawMiniWallpaper(ImDrawListPtr dl, Vector2 screenMin, Vector2 screenMax, float screenRadius)
    {
        var wallpaper = _wallpaper;
        if (wallpaper is null)
            return;
        var wrap = wallpaper.GetWrapOrDefault();
        if (wrap is null || wrap.Width <= 0 || wrap.Height <= 0)
            return;
        var screenSize = screenMax - screenMin;
        var fit = MathF.Max(screenSize.X / wrap.Width, screenSize.Y / wrap.Height);
        var drawSize = new Vector2(wrap.Width * fit, wrap.Height * fit);
        var drawPos = screenMin + (screenSize - drawSize) * 0.5f;
        dl.AddImageRounded(wrap.Handle, drawPos, drawPos + drawSize, new Vector2(0, 0), new Vector2(1, 1), 0xFFFFFFFFu, screenRadius, ImDrawFlags.RoundCornersAll);
        // Subtle dark veil so the clock stays readable over bright photos (same tint/alpha as the
        // big screen's veil; derived locally, the tablet's own colours are untouched).
        dl.AddRectFilled(screenMin, screenMax, ImGui.ColorConvertFloat4ToU32(new Vector4(0.075f, 0.071f, 0.106f, 0.55f)), screenRadius, ImDrawFlags.RoundCornersAll);
    }

    private void DrawHeader(string title, bool back, float scale, bool registerDrag = true)
    {
        var dl = ImGui.GetWindowDrawList();
        var p = ImGui.GetCursorScreenPos();
        var w = ImGui.GetContentRegionAvail().X;
        var h = TabletChrome.HeaderHeight * scale;

        ImGui.PushStyleColor(ImGuiCol.Text, ImGui.ColorConvertFloat4ToU32(TabletChrome.Text));
        if (back)
        {
            var backHit = ImGui.InvisibleButton("##back", new Vector2(36f * scale, h));
            if (backHit)
            {
                if (_drawerDir is not null)
                {
                    CloseDrawer();
                }
                else if (_screen == Screen.Settings)
                {
                    _screen = Screen.Home;
                }
                else if (_screen == Screen.Folders)
                {
                    _screen = Screen.Home;
                    ResetColumns();
                }
                else if (_screen == Screen.Mods)
                {
                    _screen = Screen.Home;
                }
                else if (_folderFilter.Length > 0)
                {
                    _folderFilter = string.Empty;
                }
            }
            if (ImGui.IsItemHovered())
                dl.AddRectFilled(p, p + new Vector2(36f * scale, h), ImGui.ColorConvertFloat4ToU32(TabletChrome.RowHover), 10f);
            dl.AddText(new Vector2(p.X + 10f * scale, p.Y + h * 0.5f - ImGui.GetTextLineHeight() * 0.5f), ImGui.ColorConvertFloat4ToU32(TabletChrome.Text), "<");
            ImGui.SameLine(0f, 4f);
        }
        ImGui.TextUnformatted(title);

        // Close button on the right.
        var closeW = 36f * scale;
        ImGui.SameLine(w - closeW);
        var closeP = ImGui.GetCursorScreenPos();
        if (ImGui.InvisibleButton("##close", new Vector2(closeW, h)))
        {
            _config.TabletOpen = false;
            BeginZoomShrink(toMini: false);
        }
        if (ImGui.IsItemHovered())
            dl.AddRectFilled(closeP, closeP + new Vector2(closeW, h), ImGui.ColorConvertFloat4ToU32(TabletChrome.RowHover), 10f);
        dl.AddText(new Vector2(closeP.X + 12f * scale, closeP.Y + h * 0.5f - ImGui.GetTextLineHeight() * 0.5f), ImGui.ColorConvertFloat4ToU32(TabletChrome.Muted), "x");
        ImGui.PopStyleColor();

        var titleStart = p.X + (back ? 40f * scale : 4f * scale);
        if (registerDrag)
            _dragRects.Add((new Vector2(titleStart, p.Y), new Vector2(p.X + w - 36f * scale, p.Y + h)));

        dl.AddLine(new Vector2(p.X, p.Y + h), new Vector2(p.X + w, p.Y + h), ImGui.ColorConvertFloat4ToU32(TabletChrome.RowHover), 1f);
        ImGui.SetCursorScreenPos(new Vector2(p.X, p.Y + h + 8f * scale));
    }

    /// <summary>
    /// Swap in the latest published mod snapshot from the bridge's watcher cache. Zero IPC in
    /// the draw path: the watcher (background thread, ~2s ticks) reads Penumbra and metadata for
    /// us, so the tablet never lags the game on list refresh. Rows are immutable records; toggle
    /// handlers below still patch the local array optimistically (row with { Enabled = ... }).
    /// </summary>
    private void RefreshIfStale()
    {
        var snapshot = TabletModCache.Latest;
        if (snapshot is null)
        {
            // No snapshot yet (watcher hasn't ticked since Penumbra came up): keep drawing the
            // previous list, or the Loading state — no synchronous IPC fallback, which is what
            // used to stall the game.
            return;
        }
        if (!ReferenceEquals(snapshot, _modsSnapshotSeen))
        {
            _modsSnapshotSeen = snapshot;
            _mods = snapshot.Select(r => new ModEntry(r.Directory, r.Name, r.Enabled, r.Author, r.Version, r.Folder)).ToArray();
            _fetchedAt = DateTime.UtcNow;
        }
    }

    /// <summary>The non-allocating row subtitle for a mod: "Author  ·  Version  ·  Folder"
    /// with blank fields skipped, matching the old string.Join/Where output byte-for-byte.
    /// No LINQ, no array, no enumerator per visible row per frame.</summary>
    private static string ModSubtitle(ModEntry mod)
    {
        Span<char> buf = stackalloc char[256];
        var len = 0;
        AddPart(ref buf, ref len, mod.Author);
        AddPart(ref buf, ref len, mod.Version);
        AddPart(ref buf, ref len, mod.Folder);
        return len == 0 ? string.Empty : buf[..len].ToString();
    }

    private static void AddPart(ref Span<char> buf, ref int len, string? part)
    {
        if (string.IsNullOrWhiteSpace(part)) return;
        if (len > 0)
        {
            "  ·  ".AsSpan().CopyTo(buf.Slice(len, 5));
            len += 5;
        }
        var n = Math.Min(part.Length, buf.Length - len);
        part.AsSpan(0, n).CopyTo(buf.Slice(len, n));
        len += n;
    }

    /// <summary>Drag the tablet by its title/header strip; the position is saved to the config.</summary>
    private void HandleDrag()
    {
        var io = ImGui.GetIO();
        // A click on the open notifications panel belongs to the panel (swallowed, see
        // Security/NotifyPanelHit.cs): the bezel drag must not start from it either. A click
        // inside a floating window that sits ON TOP of the tablet (chat popout, What's New,
        // profile card, image preview) belongs to that window too — that part of the tablet
        // is behind the window and must never start the bezel drag (Security/DragOcclusion.cs,
        // rects published each frame by the windows themselves into Ui/FloatingWindowRects).
        if (ImGui.IsMouseClicked(ImGuiMouseButton.Left) && !ImGui.IsAnyItemHovered()
            && !NotificationsProvider.Instance.ClickSwallowHeld && !NotificationsProvider.Instance.MouseOnPanel(io.MousePos)
            && !NotificationsProvider.Instance.MouseOnOverflow(io.MousePos)
            && !Security.DragOcclusion.Blocked(io.MousePos, FloatingWindowRects.Current))
        {
            var mouse = io.MousePos;
            foreach (var (min, max) in _dragRects)
            {
                if (mouse.X >= min.X && mouse.X <= max.X && mouse.Y >= min.Y && mouse.Y <= max.Y)
                {
                    _dragging = true;
                    _dragOffset = mouse - ImGui.GetWindowPos();
                    break;
                }
            }
        }
        if (_dragging)
        {
            if (!ImGui.IsMouseDown(ImGuiMouseButton.Left))
            {
                _dragging = false;
                _config.Save(Plugin.PluginInterface);
            }
            else
            {
                var target = io.MousePos - _dragOffset;
                _config.ShapePos = (target.X, target.Y);
            }
        }
    }

    /// <summary>Centered search bar at the top of the tablet, used by both the folder view and the mod list.</summary>
    private void DrawSearchBar(Vector2 contentSize, float scale)
    {
        var w = MathF.Min(contentSize.X * 0.55f, 340f * scale);
        var p = ImGui.GetCursorScreenPos();
        ImGui.SetCursorScreenPos(new Vector2(p.X + (contentSize.X - w) * 0.5f, p.Y + 2f * scale));
        ImGui.SetNextItemWidth(w);
        ImGui.InputTextWithHint("##search", "Search mods...", ref _search, 128);
        ImGui.SetCursorScreenPos(new Vector2(p.X, p.Y + ImGui.GetFrameHeight() + 10f * scale));
    }

    /// <summary>Loads/replaces the wallpaper texture when the configured path changes.</summary>
    private void EnsureWallpaper()
    {
        var path = _config.TabletWallpaper;
        if (string.Equals(path, _wallpaperPath, StringComparison.Ordinal) && (_wallpaper is not null || string.IsNullOrEmpty(path)))
            return;
        _wallpaperPath = path;
        _wallpaper = null;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return;
        try
        {
            _wallpaper = _textures.GetFromFile(path);
        }
        catch (Exception e)
        {
            _log.Warning(e, "Atelier: could not load tablet wallpaper");
        }
    }

    /// <summary>Lets the user pick a background image from the file system, or clear it.</summary>
    private void PickWallpaper()
    {
        _fileDialog.OpenFileDialog("Pick a wallpaper", ".png,.jpg,.jpeg,.webp", (ok, path) =>
        {
            if (!ok || string.IsNullOrWhiteSpace(path)) return;
            _config.TabletWallpaper = path;
            _config.TabletWallpaperInitialised = true;
            _config.Save(Plugin.PluginInterface);
        });
    }

    /// <summary>
    /// The tablet's home screen: a launcher grid. Every app is a <see cref="HomeApp"/> tile with the
    /// same drag/snap rules; clicking one opens its screen.
    /// </summary>
    private void DrawHome(Vector2 contentSize, float scale)
    {
        var dl = ImGui.GetWindowDrawList();
        // Tile size/gap and grid size come from the device shape (Phone: bigger tiles relative to
        // the narrow screen; both shapes derive their rows from the content height) — see
        // DeviceLayout. The drag/snap math below is shape-agnostic and derives everything from
        // these numbers.
        var shape = DeviceLayout.Of((int)_config.Shape);
        var tileSize = DeviceLayout.TileSize(shape, scale);
        var tileW = tileSize.X;
        var tileH = tileSize.Y;
        var gap = DeviceLayout.TileGap(shape, scale);
        var cols = DeviceLayout.GridCols(shape, scale, contentSize.X);
        var rows = DeviceLayout.GridRows(shape, scale, contentSize.Y);
        var gridX = ImGui.GetCursorScreenPos().X + (contentSize.X - (cols * tileW + (cols - 1) * gap)) * 0.5f;
        var gridY = ImGui.GetCursorScreenPos().Y + 14f * scale;

        if (_apps is null)
            InitApps();

        foreach (var app in _apps!)
            app.Init(cols, rows);

        // Resolve collisions among the settled tiles: a later app sharing a cell with an earlier
        // one moves to the nearest free cell (never stacking).
        var cells = new Occupancy(cols, rows);
        foreach (var app in _apps!)
        {
            if (!cells.IsFree(app.Col, app.Row))
                (app.Col, app.Row) = HomeGrid.Resolve(cols, rows, cells.IsTaken, app.Col, app.Row);
            cells.Take(app.Col, app.Row);
        }

        var iconS = DeviceLayout.IconSize(shape, scale);
        var mouse = ImGui.GetIO().MousePos;

        // The cell the cursor points at (the tile's centre follows the cursor). Read once per
        // frame; the dragged tile's InvisibleButton sits under the cursor, so the mouse position
        // does not move within this pass.
        var hoverCol = Math.Clamp((int)MathF.Round((mouse.X - tileW * 0.5f - gridX) / (tileW + gap)), 0, cols - 1);
        var hoverRow = Math.Clamp((int)MathF.Round((mouse.Y - tileH * 0.5f - gridY) / (tileH + gap)), 0, rows - 1);

        foreach (var app in _apps!)
        {
            if (app.Dragging)
            {
                // While dragging, the tile follows the cursor. A dropped tile may never share a
                // cell with another tile, so the live snap already resolves to the nearest FREE
                // cell to the cursor — the user sees exactly where the tile will land.
                (app.Col, app.Row) = HomeGrid.Resolve(cols, rows, (c, r) => OccupiedByOther(app.Id, c, r), hoverCol, hoverRow);
            }

            var p = app.CellPos(0, gridX, gridY, tileW, tileH, gap);
            ImGui.SetCursorScreenPos(p);
            var hovered = ImGui.InvisibleButton($"##app-{app.Id}", new Vector2(tileW, tileH));
            var active = ImGui.IsItemActive();

            if (ImGui.IsItemActivated())
            {
                app.Dragging = true;
                app.DragMoved = false;
                app.DragStartCol = app.Col;
                app.DragStartRow = app.Row;
            }
            var released = ImGui.IsItemDeactivated();
            if (active && app.Dragging)
            {
                var (nextCol, nextRow) = HomeGrid.Resolve(cols, rows, (c, r) => OccupiedByOther(app.Id, c, r), hoverCol, hoverRow);
                if (nextCol != app.DragStartCol || nextRow != app.DragStartRow)
                    app.DragMoved = true;
                app.Col = nextCol;
                app.Row = nextRow;
            }
            else if (app.Dragging)
            {
                app.Dragging = false;
                if (app.DragMoved)
                {
                    // Drop resolution: if the target cell is occupied by another tile, land on the
                    // nearest free cell to the dropped cell (full grid = stay in place), then save
                    // the resolved arrangement into the active shape's layout.
                    (app.Col, app.Row) = HomeGrid.Resolve(cols, rows, (c, r) => OccupiedByOther(app.Id, c, r), app.Col, app.Row);
                    SaveAppPositions();
                }
            }

            // LOGICAL position: the hit/click rect, hover detection and drop target always use
            // the tile's true (snapped) cell — never the spring's drawn position.
            p = app.CellPos(0, gridX, gridY, tileW, tileH, gap);
            if (hovered || active)
                dl.AddRectFilled(p, p + new Vector2(tileW, tileH), ImGui.ColorConvertFloat4ToU32(TabletChrome.RowHover), 16f);

            // DRAWN position (Security/TileSpring): the tile's visuals trail the logical cell
            // with a lightly underdamped spring, so a drag reads as the tile gliding through
            // water (one small overshoot and settle per cell hop) instead of teleporting.
            // Reduced motion snaps straight to the logical position. The follower initialises
            // on the tile's first drawn frame (never flies in from an origin) and adopts the
            // exact logical position once settled so the resting grid stays pixel-perfect.
            if (!app.VisualPos.HasValue || ReducedMotion)
            {
                app.VisualPos = p;
                app.VisualVel = Vector2.Zero;
            }
            else
            {
                var (npos, nvel) = TileSpring.Step(app.VisualPos.Value, app.VisualVel, p, ImGui.GetIO().DeltaTime, ReducedMotion);
                app.VisualPos = TileSpring.Settled(npos, nvel, p) ? p : npos;
                app.VisualVel = nvel;
            }
            var dp = app.VisualPos.Value;

            // Squash & stretch (Security/TileSpring.Squash): while the spring carries velocity
            // the tile leans into its travel — stretched along the motion, compressed across
            // it (volume-preserving), fading out as it settles. The ICON (fill, image, line
            // face, glyph) and the LABEL all deform about the tile centre; the tile rect and
            // hover highlight stay undeformed (they are the chrome, the contents are the jelly).
            var (stretch, dir) = TileSpring.Squash(app.VisualVel, scale);
            var tileCentre = dp + new Vector2(tileW, tileH) * 0.5f;

            var ip = dp + new Vector2((tileW - iconS) * 0.5f, 10f * scale);

            // Hover lift (Security/IconHover): the icon scales gently about its centre and a soft
            // stacked shadow fades in beneath it. Visual only — the hover/click rect above is the
            // untouched tile rect, a hover on it drives the lift. Reduced motion snaps the timer
            // to its end state (no easing, no animation loop).
            if (!app.HoverT.HasValue)
                app.HoverT = 0f;
            var hoverTarget = hovered && !app.Dragging ? 1f : 0f;
            app.HoverT = IconHover.Step(app.HoverT.Value, hoverTarget, ImGui.GetIO().DeltaTime, ReducedMotion);
            var hoverT = app.HoverT.Value;
            var iconS2 = iconS * IconHover.Scale(hoverT);
            var ip2 = ip + new Vector2(iconS - iconS2, iconS - iconS2) * 0.5f;
            var iconRadius = 12f * IconHover.Scale(hoverT);

            // Icon corners deformed about the tile centre: each corner is an offset-from-centre
            // pushed through the squash, so the icon box leans with the drag. All four corners
            // go through Deform, then the box is drawn from the deformed extremes (axis-aligned
            // draw — at these small stretches the aabb reads as the lean; the rounded corners
            // keep it soft).
            var ic0 = tileCentre + TileSpring.Deform(ip2 - tileCentre, dir, stretch);
            var ic1 = tileCentre + TileSpring.Deform(ip2 + new Vector2(iconS2, 0f) - tileCentre, dir, stretch);
            var ic2 = tileCentre + TileSpring.Deform(ip2 + new Vector2(0f, iconS2) - tileCentre, dir, stretch);
            var ic3 = tileCentre + TileSpring.Deform(ip2 + new Vector2(iconS2, iconS2) - tileCentre, dir, stretch);
            var ibmin = new Vector2(MathF.Min(MathF.Min(ic0.X, ic1.X), MathF.Min(ic2.X, ic3.X)), MathF.Min(MathF.Min(ic0.Y, ic1.Y), MathF.Min(ic2.Y, ic3.Y)));
            var ibmax = new Vector2(MathF.Max(MathF.Max(ic0.X, ic1.X), MathF.Max(ic2.X, ic3.X)), MathF.Max(MathF.Max(ic0.Y, ic1.Y), MathF.Max(ic2.Y, ic3.Y)));

            if (hoverT > 0f)
            {
                // Soft shadow: a small stack of rounded rects from the outermost/faintest to the
                // innermost/strongest, each dropping slightly below the icon — layered alphas
                // read as a soft edge, never one hard rectangle. Painted before the icon fill so
                // it stays behind the icon.
                var iconCentre = (ibmin + ibmax) * 0.5f;
                for (var layer = 0; layer < IconHover.ShadowLayers; layer++)
                {
                    var spread = iconS2 * IconHover.ShadowLayerSpread(layer);
                    var bmin = new Vector2(iconCentre.X - iconS2 * 0.5f - spread, iconCentre.Y - iconS2 * 0.5f - spread + iconS2 * IconHover.ShadowDrop * hoverT);
                    var bmax = new Vector2(iconCentre.X + iconS2 * 0.5f + spread, iconCentre.Y + iconS2 * 0.5f + spread + iconS2 * IconHover.ShadowDrop * hoverT);
                    dl.AddRectFilled(bmin, bmax, TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.RowHover, IconHover.ShadowLayerAlpha(hoverT, layer))), iconRadius + spread);
                }
            }

            dl.AddRectFilled(ibmin, ibmax, ImGui.ColorConvertFloat4ToU32(app.IconColor), iconRadius);
            // Per-app icon: an app that opts into a raster image (HomeApp.IconImage) draws the
            // bundled picture over the tile fill; apps with a line icon (AppIcon, pure geometry)
            // get the crisp vector face stroked in a colour resolved against the tile's own fill;
            // the rest keep the centred glyph they shipped with. All ride the deformed box (the
            // helpers take a scalar size — the deformed box is near-square at our small stretch,
            // so its mean dimension keeps the icon's proportions through the lean).
            var ibw = ibmax.X - ibmin.X;
            var ibh = ibmax.Y - ibmin.Y;
            var ibMean = (ibw + ibh) * 0.5f;
            if (!DrawTileImage(dl, app, ibmin, ibMean) && !DrawLineIcon(dl, app, ibmin, ibMean, scale))
            {
                var gs = ImGui.CalcTextSize(app.Glyph);
                dl.AddText((ibmin + ibmax) * 0.5f - gs * 0.5f, ImGui.ColorConvertFloat4ToU32(TabletChrome.Text), app.Glyph);
            }

            // The label leans with the tile too: its centred rest position (an offset from the
            // tile centre) goes through the same squash.
            var ls = ImGui.CalcTextSize(app.Label);
            var labelRest = new Vector2(dp.X + (tileW - ls.X) * 0.5f, ip.Y + iconS + 6f * scale) - tileCentre;
            var labelPos = tileCentre + TileSpring.Deform(labelRest, dir, stretch);
            dl.AddText(labelPos, ImGui.ColorConvertFloat4ToU32(TabletChrome.Text), app.Label);

            // A click (press+release without moving to another cell) opens the app.
            if (released && !app.DragMoved)
            {
                // Remember the icon's centre so the app window can zoom out of it (not the
                // whole tile's centre — the icon is what the eye is on when clicking).
                _appOpenFrom = ip + new Vector2(iconS, iconS) * 0.5f;
                OpenApp(app.Id);
            }
        }
    }

    /// <summary>
    /// Optional raster icon for a home tile (HomeApp.IconImage): extracts the bundled Kupo!
    /// asset (Assets/kupo.png, the "Mooglerein" moogle) to &lt;config&gt;/icons/kupo.png —
    /// overwriting a stale cached copy when the bundled bytes differ, the same rule the Kupo!
    /// screen's like icon uses — and draws it inside the tile's rounded icon box. Returns true
    /// when an image was drawn (the caller then skips the line icon / glyph fallback); false
    /// when the app has no image or the extraction/load failed, so the tile falls back to the
    /// line icon ("Kupo!") or the glyph — never an empty tile, never a crash.
    /// </summary>
    private bool DrawTileImage(ImDrawListPtr dl, HomeApp app, Vector2 iconPos, float iconSize)
    {
        if (string.IsNullOrEmpty(app.IconImage)) return false;
        // Only the Kupo! tile opts into an image today; its file is the shared like-icon asset.
        if (!string.Equals(app.IconImage, Security.AppTileIcon.KupoFileName, StringComparison.Ordinal)) return false;
        var tex = KupoTileIcon()?.GetWrapOrDefault();
        if (tex is null || tex.Width <= 0 || tex.Height <= 0) return false;
        // Inset a hair so the moogle's outline does not kiss the rounded corners: the tile fill
        // behind (app.IconColor, drawn before us) stays visible as the backing colour, which is
        // the design's flat cartoon look.
        var pad = iconSize * 0.08f;
        var drawPos = iconPos + new Vector2(pad, pad);
        var drawSize = new Vector2(iconSize - pad * 2f, iconSize - pad * 2f);
        dl.AddImageRounded(tex.Handle, drawPos, drawPos + drawSize, Vector2.Zero, Vector2.One, 0xFFFFFFFFu, iconSize * 0.22f);
        return true;
    }

    private ISharedImmediateTexture? _kupoTileIcon;
    private bool _kupoTileIconTried;

    /// <summary>The Kupo! home-tile image texture, extracted on first use (mirrors
    /// KupoScreen.LikeIcon: same embedded asset, same config/icons/kupo.png destination, same
    /// overwrite-when-stale rule). Cached after the first attempt; null on any failure so the
    /// tile falls back to the glyph.</summary>
    private ISharedImmediateTexture? KupoTileIcon()
    {
        if (_kupoTileIconTried) return _kupoTileIcon;
        _kupoTileIconTried = true;
        try
        {
            var configDir = Plugin.PluginInterface.ConfigDirectory.FullName;
            var file = Security.AppTileIcon.FilePath(configDir);
            var dir = Path.Combine(configDir, Security.AppTileIcon.IconsFolder);
            long? fileLen = null;
            try { fileLen = File.Exists(file) ? new FileInfo(file).Length : null; } catch { /* treat as missing */ }

            using var embedded = typeof(TabletPanel).Assembly.GetManifestResourceStream(Security.AppTileIcon.KupoResource);
            long? embLen = embedded?.Length;
            bool? bytesEqual = null;
            if (fileLen is > 0 && embLen is not null && fileLen.Value == embLen.Value)
            {
                using var fresh = typeof(TabletPanel).Assembly.GetManifestResourceStream(Security.AppTileIcon.KupoResource);
                using var disk = File.OpenRead(file);
                bytesEqual = Security.AppTileIcon.StreamsEqual(fresh, disk);
            }
            var needsExtract = embedded is null || Security.AppTileIcon.NeedsExtract(fileLen, embLen ?? 0, bytesEqual);
            if (needsExtract)
            {
                if (embedded is null)
                    return null;
                Directory.CreateDirectory(dir);
                using var stream = typeof(TabletPanel).Assembly.GetManifestResourceStream(Security.AppTileIcon.KupoResource);
                if (stream is null) return null;
                using var outStream = File.Create(file);
                stream.CopyTo(outStream);
            }
            _kupoTileIcon = _textures.GetFromFile(file);
            return _kupoTileIcon;
        }
        catch (Exception e)
        {
            _log.Debug(e, "[Tablet] could not load the Kupo tile icon");
            return null;
        }
    }

    /// <summary>
    /// Draws the app's line icon (AppIcon, pure unit-square geometry) onto the tile's icon box
    /// <paramref name="iconPos"/>/<paramref name="iconSize"/>, returned true when the icon exists
    /// (the caller then skips the legacy glyph). Stroke colour comes from the tile's OWN fill
    /// (IconStrokeColor.Resolve picks a pole that contrasts with it, tinted toward the current
    /// accent); line weight is AppIcon.BaseStrokeWidth scaled to the icon's drawn edge so the
    /// phone's 42-unit icon and the tablet's 46-unit one look equally weighted.
    /// </summary>
    private bool DrawLineIcon(ImDrawListPtr dl, HomeApp app, Vector2 iconPos, float iconSize, float scale)
    {
        var def = AppIcon.For(app.Id);
        if (def is null)
            return false;
        // Reduce-motion or any other state never affects a static icon; no animation, no toasts.
        var stroke = IconStrokeColor.Resolve(app.IconColor, TabletChrome.Accent);
        var color = TabletChrome.GuiColor(stroke);
        // The whisker threshold is a design decision on the unscaled icon edge (phone 42, tablet
        // 46), not a side effect of how large the tablet is drawn on screen.
        var strokes = AppIcon.StrokesFor(def, iconSize / MathF.Max(scale, 0.0001f));
        foreach (var s in strokes)
        {
            var pts = s.Points;
            Vector2 At(Vector2 u) => iconPos + new Vector2(u.X * iconSize, u.Y * iconSize);
            var w = MathF.Max(1f, AppIcon.BaseStrokeWidth * s.WidthScale * iconSize / AppIcon.StrokeReferenceSize);
            switch (s.Kind)
            {
                case AppIconStrokeKind.Line:
                    dl.AddLine(At(pts[0]), At(pts[1]), color, w);
                    break;
                case AppIconStrokeKind.Bezier:
                    dl.AddBezierCubic(At(pts[0]), At(pts[1]), At(pts[2]), At(pts[3]), color, w);
                    break;
                case AppIconStrokeKind.QuadBezier:
                    dl.AddBezierQuadratic(At(pts[0]), At(pts[1]), At(pts[2]), color, w);
                    break;
                case AppIconStrokeKind.Circle:
                    dl.AddCircle(At(pts[0]), MathF.Max(1.5f, s.Radius * iconSize), color, 24, w);
                    break;
                case AppIconStrokeKind.Dot:
                    // A filled dot reads as a crisp eye at every size; never a stroked ring.
                    dl.AddCircleFilled(At(pts[0]), MathF.Max(1.5f, s.Radius * iconSize), color);
                    break;
            }
        }
        return true;
    }

    /// <summary>True when another tile (not <paramref name="selfId"/>) occupies the cell.</summary>
    private bool OccupiedByOther(string selfId, int col, int row)
    {
        foreach (var other in _apps ?? new List<HomeApp>())
        {
            if (other.Id == selfId) continue;
            if (other.Col == col && other.Row == row) return true;
        }
        return false;
    }

    /// <summary>Occupancy set of one home-grid pass (used by the settled-layout collision pass).</summary>
    private sealed class Occupancy
    {
        private readonly int _cols;
        private readonly int _rows;
        private readonly bool[] _taken;

        public Occupancy(int cols, int rows)
        {
            _cols = Math.Max(1, cols);
            _rows = Math.Max(1, rows);
            _taken = new bool[_cols * _rows];
        }

        public bool IsFree(int col, int row) => !IsTaken(col, row);

        public bool IsTaken(int col, int row)
            => col >= 0 && col < _cols && row >= 0 && row < _rows && _taken[row * _cols + col];

        public void Take(int col, int row)
        {
            if (col >= 0 && col < _cols && row >= 0 && row < _rows)
                _taken[row * _cols + col] = true;
        }
    }

    private void InitApps()
    {
        // One-time migration: users who arranged their tiles before the per-shape layouts kept
        // that arrangement in the legacy shared fields. Seed both shapes' layouts from them so
        // nothing moves for existing users; from then on each shape is saved independently.
        var migrated = false;
        if (_config.ShapeTileLayoutUnset)
        {
            _config.SeedShapeTileLayoutFromLegacy();
            migrated = true;
        }

        HomeApp Tile(string id, string label, string glyph, Vector4 color, int defaultCol, int defaultRow, string? image = null)
        {
            var (col, row) = _config.ShapeTilePos(id);
            return new HomeApp { Id = id, Label = label, Glyph = glyph, IconImage = image, IconColor = color, DefaultCol = defaultCol, DefaultRow = defaultRow, Col = col, Row = row };
        }

        // No Settings tile: the notifications panel's cog button (StatusBar.SettingsRequested ->
        // OpenSettings) is the way into the full Settings screen.
        _apps = new List<HomeApp>
        {
            Tile("penumbra", "Penumbra", "P", AppTheme.Penumbra.Accent, -1, 0),
            Tile("aetherlens", "AetherLens", "A", AppTheme.AetherLens.Accent, 1, 0),
            Tile("kupo", "Kupo!", "K", AppTheme.Penumbra.Accent, 2, 0, Security.AppTileIcon.KupoFileName),
        };
        // The Messages tile is only laid out while the Messenger switch is on; toggling it back on
        // re-appends the tile at its configured cell (SetMessagingEnabled clears the cached list).
        if (MessagingGate.ShouldShowTile(MessagingGate.AppId, _config.MessagingEnabled))
            _apps.Add(Tile(MessagingGate.AppId, "Whisper", "M", AppTheme.Wardrobe.Accent, 0, 1));
        // Same pattern for the Overture tile (Settings "Radio" switch, opt-out).
        if (RadioGate.ShouldShowTile(RadioGate.AppId, _config.RadioEnabled) && _radio is not null)
            _apps.Add(Tile(RadioGate.AppId, "Overture", "R", AppTheme.AetherLens.Accent, 1, 1));

        if (migrated)
            _config.Save(Plugin.PluginInterface);
    }

    /// <summary>The Settings "Font" pick changed: persist the family value and swap the font in
    /// immediately (Geist loads the Geist face; Legacy restores the app-synced font or the
    /// Dalamud-default base font). TabletFont.SetUserFont runs the load off the UI thread and
    /// leaves the previous font in place when the download fails.</summary>
    private void SetTabletFont(Security.TabletFontChoice choice)
    {
        _config.TabletFontFamily = TabletFontPolicy.ToConfigValue(choice);
        _config.Save(Plugin.PluginInterface);
        TabletFont.SetUserFont(choice);
    }

    /// <summary>The Settings "Reduced motion" switch changed: persist the global preference and
    /// publish it to the static every UI class reads (Security/ReducedMotionPolicy.Enabled). The
    /// shell re-publishes from the config every frame too, so a config edit picked up on load
    /// behaves the same as a flip here.</summary>
    private void SetReducedMotion(bool enabled)
    {
        _config.ReducedMotion = enabled;
        _config.Save(Plugin.PluginInterface);
        ReducedMotionPolicy.Enabled = enabled;
    }

    /// <summary>The Settings "Messaging" switch changed: hide the tile (or bring it back) and close
    /// an open Messages screen / float. Saves through the standard config save.</summary>
    private void SetMessagingEnabled(bool enabled)
    {
        _config.MessagingEnabled = enabled;
        _config.Save(Plugin.PluginInterface);
        _apps = null;
        ApplyMessagingGate();
    }

    /// <summary>Enforces the Messenger switch on the shell: the Messages screen must not stay open
    /// while messaging is disabled (close it through the normal app-close path), and popped-out
    /// chats are dropped with the feature.</summary>
    private void ApplyMessagingGate()
    {
        var enabled = _config.MessagingEnabled;
        if (MessagingGate.ShouldLeaveMessagesScreen(enabled, _screen == Screen.Messages))
            CloseApp();
        if (!enabled)
            _popout.CloseAll();
    }

    /// <summary>The Settings "Radio" switch changed: hide/show the tile and stop an active
    /// stream when the feature goes off. Saves through the standard config save.</summary>
    private void SetRadioEnabled(bool enabled)
    {
        _config.RadioEnabled = enabled;
        _config.Save(Plugin.PluginInterface);
        _apps = null;
        ApplyRadioGate();
    }

    /// <summary>Enforces the Radio switch on the shell: the Overture screen must not stay open
    /// while the feature is disabled, and an active stream stops with the feature.</summary>
    private void ApplyRadioGate()
    {
        var enabled = _config.RadioEnabled;
        if (RadioGate.ShouldLeaveRadioScreen(enabled, _screen == Screen.Radio))
            CloseApp();
        if (!enabled)
        {
            if (RadioStateMachine.IsActive(_radio?.State ?? RadioState.Idle))
                _radio?.Stop();
        }
    }

    /// <summary>The Overture app window's content: the styled player card (state, now-playing,
    /// play/pause, volume). The service owns everything behind it.</summary>
    private void DrawRadio(Vector2 contentPos, Vector2 contentSize, float scale)
    {
        if (_radio is null)
        {
            var dl = ImGui.GetWindowDrawList();
            dl.AddText(contentPos, TabletChrome.GuiColor(TabletChrome.Muted), "Overture is unavailable in this build.");
            return;
        }
        // Build the setup panel (+ the installer it drives) lazily on the first Radio draw: the
        // platform probe only runs here, never in the plugin ctor. Construction is cheap and does
        // no network work — an install only starts when the user presses Install.
        if (_radioSetup is null)
        {
            try
            {
                var configDir = Plugin.PluginInterface.ConfigDirectory.FullName;
                var installer = new MediaComponentInstaller(configDir, _log);
                _radioSetup = new RadioSetupPanel(_config, installer, _log);
            }
            catch (Exception e)
            {
                _log.Warning(e, "Atelier: could not create the media setup panel");
            }
        }
        if (_twitchRow is null)
        {
            string? configDir = null;
            try { configDir = Plugin.PluginInterface.ConfigDirectory.FullName; } catch { }
            _twitchRow = new TwitchTestRow(configDir, _log);
        }
        if (_musicRow is null)
        {
            string? configDir = null;
            try { configDir = Plugin.PluginInterface.ConfigDirectory.FullName; } catch { }
            _musicRow = new MusicRow(configDir, _log);
        }
        if (_twitchScreen is null && !_twitchScreenFailed)
        {
            // The Overture Twitch screen: the composite view over the mpv video stack, the
            // anonymous IRC chat and the GQL support lookup. Constructed lazily on the first
            // Overture draw like the other media hosts; if anything here throws the tab falls
            // back to the plain test strip (the bool keeps a broken stack from retry-spamming).
            string? configDir = null;
            try { configDir = Plugin.PluginInterface.ConfigDirectory.FullName; } catch { }
            if (!string.IsNullOrEmpty(configDir))
            {
                try
                {
                    _twitchChat ??= new Security.TwitchChatService(_log);
                    _twitchGql ??= new Security.TwitchGqlClient();
                    _twitchSupervisor ??= new Security.MpvSupervisor(_log, configDir);
                    _twitchScreen = new Ui.TwitchScreen(_textures, configDir, _log,
                        _twitchSupervisor, _twitchChat, _twitchGql);
                }
                catch (Exception e)
                {
                    _twitchScreenFailed = true;
                    _log.Warning(e, "Atelier: could not create the Overture Twitch screen");
                }
            }
        }
        if (_twitchAudio is null)
        {
            // Slice 3: the Twitch audio playback service + its audio provider (same singleton the
            // radio uses). Constructed lazily here (never in the plugin ctor) like the radio
            // itself; registered as the row's playback host so the Play button becomes live.
            // The SAME service plays YouTube music plans (PlayPlan) through the same pipeline.
            string? configDir = null;
            try { configDir = Plugin.PluginInterface.ConfigDirectory.FullName; } catch { }
            if (!string.IsNullOrEmpty(configDir))
            {
                try
                {
                    _twitchAudio = new Security.TwitchAudioService(configDir, _log,
                        Radio.RadioService.TryGetAudioProvider(Plugin.PluginInterface, _log));
                    _twitchAudio.RegisterAsPlaybackHost();
                    MusicRow.PlaybackHost = _twitchAudio;
                    MusicRow.PlayPlan = (plan, key, live) => _twitchAudio?.PlayPlan(plan, key, live);
                }
                catch (Exception e)
                {
                    _log.Warning(e, "Atelier: could not create the Twitch audio service");
                }
            }
        }
        // The screen's own volume slider drives the shared audio service (the video is muted;
        // this is the audio-of-record path's volume).
        if (_twitchScreen is { } screen && _twitchAudio is { } audio)
            audio.Volume = screen.Volume;
        _radioScreen ??= new RadioScreen(_radio, _radioSetup, _twitchRow, _musicRow, _twitchScreen);
        _radioScreen.Draw(contentPos, contentSize, scale);
    }

    private RadioScreen? _radioScreen;
    /// <summary>The Twitch (test) row's harness: owned here so it survives screen reconstruction
    /// the same way the setup panel does. Constructed lazily on the first Overture draw (the
    /// resolver only reads files when a link is actually resolved).</summary>
    private TwitchTestRow? _twitchRow;

    /// <summary>The Music (test) row's harness: owned here like the Twitch row; created lazily on
    /// the first Overture draw.</summary>
    private MusicRow? _musicRow;

    /// <summary>The Overture Twitch screen (chat + video + support pills) and its services:
    /// owned here like the other media hosts, created lazily on the first Overture draw. A
    /// failed construction latches <see name="_twitchScreenFailed"/> so the tab keeps the plain
    /// test strip instead of retry-thrashing a broken stack every frame.</summary>
    private Ui.TwitchScreen? _twitchScreen;
    private Security.TwitchChatService? _twitchChat;
    private Security.TwitchGqlClient? _twitchGql;
    private Security.MpvSupervisor? _twitchSupervisor;
    private bool _twitchScreenFailed;

    /// <summary>The Twitch audio playback service (slice 3): owned here next to the radio so it
    /// survives screen reconstruction; created lazily on the first Overture draw. Also plays
    /// YouTube music plans through the same decode pipeline.</summary>
    private Security.TwitchAudioService? _twitchAudio;

    private void SaveAppPositions()
    {
        // Each shape keeps its own arrangement: write into the ACTIVE shape's layout only, so
        // dragging a tile on the phone never moves the tablet's tiles.
        foreach (var app in _apps ?? new List<HomeApp>())
            _config.SetShapeTilePos(app.Id, app.Col, app.Row);
        _config.Save(Plugin.PluginInterface);
    }

    private void OpenApp(string id)
    {
        CloseDrawer();
        _appOpenT = 0f;
        if (id == "penumbra")
        {
            _screen = Screen.Folders;
            ResetColumns();
            _search = string.Empty;
            _folderFilter = string.Empty;
        }
        else if (id == "settings")
        {
            _screen = Screen.Settings;
        }
        else if (id == "aetherlens")
        {
            _screen = Screen.AetherLens;
        }
        else if (id == "kupo")
        {
            _screen = Screen.Kupo;
        }
        else if (id == "messages")
        {
            // The Messenger switch is the only way in: while it is off the app cannot be opened
            // by any path (tile, popup, OpenConversation), so this is a no-op instead of a
            // messages screen with nothing to drive it.
            if (MessagingGate.ShouldShowTile(MessagingGate.AppId, _config.MessagingEnabled))
                _screen = Screen.Messages;
        }
        else if (id == RadioGate.AppId)
        {
            // The Radio switch is the only way in (mirrors the Messenger gate above).
            if (RadioGate.ShouldShowTile(RadioGate.AppId, _config.RadioEnabled) && _radio is not null)
                _screen = Screen.Radio;
        }
    }

    /// <summary>
    /// The Settings app, laid out like Android's settings: section headers and rounded cards of
    /// rows, each with a title, optional subtitle, and trailing chevron.
    /// </summary>
    private void DrawSettings(Vector2 contentSize, float scale)
    {
        // Settings grows taller than the screen: the screen child scrolls (mouse wheel). All rows
        // are drawn at absolute screen coords derived from the content's scrolled origin (the
        // child's cursor is pinned to contentPos by the caller, so subtract GetScrollY ourselves
        // for the content to actually move), then the full content height is registered so the
        // child has something to scroll.
        var dl = ImGui.GetWindowDrawList();
        var scrollY = ImGui.GetScrollY();
        var localStartY = ImGui.GetCursorPosY();
        var x = ImGui.GetCursorScreenPos().X;
        var startY = ImGui.GetCursorScreenPos().Y - scrollY;
        var y = startY;
        var w = contentSize.X;
        var rowH = 56f * scale;
        var hasWallpaper = !string.IsNullOrEmpty(_config.TabletWallpaper);

        var rows = new List<(string Title, string? Subtitle, Action OnClick)>
        {
            (hasWallpaper ? "Change wallpaper" : "Set wallpaper", hasWallpaper ? _config.TabletWallpaper : "Pick an image from your computer", PickWallpaper),
        };
        if (hasWallpaper)
            rows.Add(("Clear wallpaper", null, () =>
            {
                _config.TabletWallpaper = null;
                _config.TabletWallpaperInitialised = true;
                _config.Save(Plugin.PluginInterface);
            }));

        y = DrawSettingsSection(dl, "Appearance", x, y, w, scale);
        var cardTop = y;
        var cardH = rows.Count * rowH + 8f * scale;
        dl.AddRectFilled(new Vector2(x, cardTop), new Vector2(x + w, cardTop + cardH), TabletChrome.GuiColor(TabletChrome.Surface), 16f * scale);
        y += 4f * scale;

        for (var i = 0; i < rows.Count; i++)
        {
            ImGui.SetCursorScreenPos(new Vector2(x + 8f * scale, y));
            var hit = ImGui.InvisibleButton($"##settings-row-{i}", new Vector2(w - 16f * scale, rowH));
            if (ImGui.IsItemHovered())
                dl.AddRectFilled(new Vector2(x + 8f * scale, y), new Vector2(x + w - 8f * scale, y + rowH), TabletChrome.GuiColor(TabletChrome.RowHover), 12f * scale);

            var titleColor = TabletChrome.GuiColor(TabletChrome.Text);
            var lineH = ImGui.GetTextLineHeight();
            if (rows[i].Subtitle is null)
            {
                dl.AddText(new Vector2(x + 24f * scale, y + (rowH - lineH) * 0.5f), titleColor, rows[i].Title);
            }
            else
            {
                dl.AddText(new Vector2(x + 24f * scale, y + 10f * scale), titleColor, rows[i].Title);
                var sub = rows[i].Subtitle!;
                var maxW = w - 24f * scale - 44f * scale;
                while (sub.Length > 4 && ImGui.CalcTextSize(sub).X > maxW)
                    sub = sub[..^4] + "...";
                dl.AddText(new Vector2(x + 24f * scale, y + 32f * scale), TabletChrome.GuiColor(TabletChrome.Muted), sub);
            }
            DrawChevron(dl, x + w - 26f * scale, y + rowH * 0.5f, scale);
            if (i < rows.Count - 1)
                dl.AddLine(new Vector2(x + 24f * scale, y + rowH), new Vector2(x + w - 24f * scale, y + rowH), TabletChrome.GuiColor(TabletChrome.Track), 1f);

            if (hit)
                rows[i].OnClick();
            y += rowH;
        }
        y = cardTop + cardH + 26f * scale;

        // --- Section: Font ---
        // The tablet/phone font: two choices only (user directive): "Geist (new)" — the default —
        // and "Legacy" (the pre-experiment behaviour: the desktop app's synced font, else
        // Dalamud's default face + emoji merge). Styled like the Atelier shape rows (card, row
        // hover, radio dot on the current pick — no popup list, no toast): clicking the other
        // choice swaps. A pick wins over the app's font sync;
        // the choice persists in Configuration.TabletFontFamily and applies immediately through
        // TabletFont.SetUserFont (a failed download keeps the previous font, logs a Warning).
        y = DrawSettingsSection(dl, "Font", x, y, w, scale);
        var fontChoice = TabletFontPolicy.Parse(_config.TabletFontFamily);
        var fontRows = new (Security.TabletFontChoice Choice, string Subtitle)[]
        {
            (Security.TabletFontChoice.Geist, "Geist Sans — the new Atelier font"),
            (Security.TabletFontChoice.Legacy, "App-synced font, else the Dalamud default"),
        };
        var fontCardH = fontRows.Length * rowH + 8f * scale;
        dl.AddRectFilled(new Vector2(x, y), new Vector2(x + w, y + fontCardH), TabletChrome.GuiColor(TabletChrome.Surface), 16f * scale);
        for (var i = 0; i < fontRows.Length; i++)
        {
            var ry = y + 4f * scale + i * rowH;
            ImGui.SetCursorScreenPos(new Vector2(x + 8f * scale, ry));
            var hit = ImGui.InvisibleButton($"##settings-font-{i}", new Vector2(w - 16f * scale, rowH));
            if (ImGui.IsItemHovered())
                dl.AddRectFilled(new Vector2(x + 8f * scale, ry), new Vector2(x + w - 8f * scale, ry + rowH), TabletChrome.GuiColor(TabletChrome.RowHover), 12f * scale);
            var selected = fontChoice == fontRows[i].Choice;
            dl.AddText(new Vector2(x + 24f * scale, ry + 9f * scale), TabletChrome.GuiColor(TabletChrome.Text), TabletFontPolicy.Label(fontRows[i].Choice));
            var fontSub = fontRows[i].Subtitle;
            var fontSubMaxW = w - 24f * scale - 44f * scale;
            while (fontSub.Length > 4 && ImGui.CalcTextSize(fontSub).X > fontSubMaxW)
                fontSub = fontSub[..^4] + "...";
            dl.AddText(new Vector2(x + 24f * scale, ry + 32f * scale), TabletChrome.GuiColor(TabletChrome.Muted), fontSub);
            var dotC = new Vector2(x + w - 32f * scale, ry + rowH * 0.5f);
            if (selected)
            {
                dl.AddCircleFilled(dotC, 8f * scale, TabletChrome.GuiColor(TabletChrome.Accent));
                dl.AddCircle(dotC, 8f * scale, ImGui.ColorConvertFloat4ToU32(TabletChrome.Surface), 0, 2f * scale);
            }
            else
            {
                dl.AddCircle(dotC, 8f * scale, TabletChrome.GuiColor(TabletChrome.Track), 0, 2f * scale);
            }
            if (i < fontRows.Length - 1)
                dl.AddLine(new Vector2(x + 24f * scale, ry + rowH), new Vector2(x + w - 24f * scale, ry + rowH), TabletChrome.GuiColor(TabletChrome.Track), 1f);
            if (hit && !selected)
                SetTabletFont(fontRows[i].Choice);
        }
        y += fontCardH + 26f * scale;

        // --- Section: Atelier ---
        // The product name for the companion device (Wardrobe Atelier). Two rows, radio-style:
        // the shape decides the base geometry (landscape tablet vs portrait phone) and the
        // narrow-screen layouts that come with it.
        y = DrawSettingsSection(dl, "Atelier", x, y, w, scale);
        var shapeRows = new (string Title, string Sub, DeviceShape Shape)[] {
            ("Tablet", "Landscape — the classic layout", DeviceShape.Tablet),
            ("Phone", "Portrait — narrow phone-style screens", DeviceShape.Phone),
        };
        var shapeCardH = shapeRows.Length * rowH + 8f * scale;
        dl.AddRectFilled(new Vector2(x, y), new Vector2(x + w, y + shapeCardH), TabletChrome.GuiColor(TabletChrome.Surface), 16f * scale);
        for (var i = 0; i < shapeRows.Length; i++)
        {
            var ry = y + 4f * scale + i * rowH;
            ImGui.SetCursorScreenPos(new Vector2(x + 8f * scale, ry));
            var hit = ImGui.InvisibleButton($"##settings-shape-{i}", new Vector2(w - 16f * scale, rowH));
            if (ImGui.IsItemHovered())
                dl.AddRectFilled(new Vector2(x + 8f * scale, ry), new Vector2(x + w - 8f * scale, ry + rowH), TabletChrome.GuiColor(TabletChrome.RowHover), 12f * scale);
            var selected = _config.Shape == shapeRows[i].Shape;
            dl.AddText(new Vector2(x + 24f * scale, ry + 9f * scale), TabletChrome.GuiColor(TabletChrome.Text), shapeRows[i].Title);
            // Same ellipsis rule as the Appearance rows: at the phone width the subtitle has to
            // fit between the text's left inset and the radio dot on the right.
            var shapeSub = shapeRows[i].Sub;
            var shapeSubMaxW = w - 24f * scale - 44f * scale;
            while (shapeSub.Length > 4 && ImGui.CalcTextSize(shapeSub).X > shapeSubMaxW)
                shapeSub = shapeSub[..^4] + "...";
            dl.AddText(new Vector2(x + 24f * scale, ry + 32f * scale), TabletChrome.GuiColor(TabletChrome.Muted), shapeSub);
            // Radio dot on the right: filled ring when selected, hollow circle otherwise.
            var dotC = new Vector2(x + w - 32f * scale, ry + rowH * 0.5f);
            if (selected)
            {
                dl.AddCircleFilled(dotC, 8f * scale, TabletChrome.GuiColor(TabletChrome.Accent));
                dl.AddCircle(dotC, 8f * scale, ImGui.ColorConvertFloat4ToU32(TabletChrome.Surface), 0, 2f * scale);
            }
            else
            {
                dl.AddCircle(dotC, 8f * scale, TabletChrome.GuiColor(TabletChrome.Track), 0, 2f * scale);
            }
            if (i < shapeRows.Length - 1)
                dl.AddLine(new Vector2(x + 24f * scale, ry + rowH), new Vector2(x + w - 24f * scale, ry + rowH), TabletChrome.GuiColor(TabletChrome.Track), 1f);
            if (hit && !selected)
            {
                _config.Shape = shapeRows[i].Shape;
                _config.Save(Plugin.PluginInterface);
            }
        }
        y += shapeCardH + 26f * scale;

        // --- Section: Mod settings ---
        y = DrawSettingsSection(dl, "Mod settings", x, y, w, scale);
        var modRowH = 56f * scale;
        var modCardH = modRowH + 8f * scale;
        dl.AddRectFilled(new Vector2(x, y), new Vector2(x + w, y + modCardH), TabletChrome.GuiColor(TabletChrome.Surface), 16f * scale);
        ImGui.SetCursorScreenPos(new Vector2(x + 8f * scale, y + 4f * scale));
        var modHit = ImGui.InvisibleButton("##settings-mod-tabs-row", new Vector2(w - 16f * scale, modRowH));
        if (ImGui.IsItemHovered())
            dl.AddRectFilled(new Vector2(x + 8f * scale, y + 4f * scale), new Vector2(x + w - 8f * scale, y + 4f * scale + modRowH), TabletChrome.GuiColor(TabletChrome.RowHover), 12f * scale);
        dl.AddText(new Vector2(x + 24f * scale, y + 4f * scale + 10f * scale), TabletChrome.GuiColor(TabletChrome.Text), "Settings sheet tabs");
        dl.AddText(new Vector2(x + 24f * scale, y + 4f * scale + 32f * scale), TabletChrome.GuiColor(TabletChrome.Muted),
            _config.TabletModSettingsTabs ? "On — one tab per settings section" : "Off — sections listed in two columns");
        var modLh = ImGui.GetTextLineHeight();
        ImGui.SetCursorScreenPos(new Vector2(x + w - 92f * scale, y + 4f * scale + (modRowH - modLh) * 0.5f));
        if (TabletChrome.Toggle("##settings-mod-tabs", _config.TabletModSettingsTabs))
        {
            _config.TabletModSettingsTabs = !_config.TabletModSettingsTabs;
            _config.Save(Plugin.PluginInterface);
        }
        if (modHit)
        {
            _config.TabletModSettingsTabs = !_config.TabletModSettingsTabs;
            _config.Save(Plugin.PluginInterface);
        }
        y += modCardH + 26f * scale;

        // --- Section: Clock ---
        y = DrawSettingsSection(dl, "Clock", x, y, w, scale);
        var clockRowH = 56f * scale;
        var clockCardH = clockRowH + 8f * scale;
        dl.AddRectFilled(new Vector2(x, y), new Vector2(x + w, y + clockCardH), TabletChrome.GuiColor(TabletChrome.Surface), 16f * scale);
        ImGui.SetCursorScreenPos(new Vector2(x + 8f * scale, y + 4f * scale));
        var clockHit = ImGui.InvisibleButton("##settings-clock-24h", new Vector2(w - 16f * scale, clockRowH));
        if (ImGui.IsItemHovered())
            dl.AddRectFilled(new Vector2(x + 8f * scale, y + 4f * scale), new Vector2(x + w - 8f * scale, y + 4f * scale + clockRowH), TabletChrome.GuiColor(TabletChrome.RowHover), 12f * scale);
        dl.AddText(new Vector2(x + 24f * scale, y + 4f * scale + 10f * scale), TabletChrome.GuiColor(TabletChrome.Text), "24-hour clock");
        dl.AddText(new Vector2(x + 24f * scale, y + 4f * scale + 32f * scale), TabletChrome.GuiColor(TabletChrome.Muted),
            _config.TabletClock24Hour ? "On — 13:45" : "Off — 1:45 PM");
        var clockLh = ImGui.GetTextLineHeight();
        ImGui.SetCursorScreenPos(new Vector2(x + w - 92f * scale, y + 4f * scale + (clockRowH - clockLh) * 0.5f));
        if (TabletChrome.Toggle("##settings-clock-toggle", _config.TabletClock24Hour))
        {
            _config.TabletClock24Hour = !_config.TabletClock24Hour;
            _config.Save(Plugin.PluginInterface);
        }
        if (clockHit)
        {
            _config.TabletClock24Hour = !_config.TabletClock24Hour;
            _config.Save(Plugin.PluginInterface);
        }
        y += clockCardH + 26f * scale;

        // --- Section: Accessibility ---
        // The global "Reduced motion" switch (Configuration.ReducedMotion). On, EVERY animation
        // in the tablet, the phone and the floating panels snaps to its end state instead of
        // easing/sliding/zooming (Security/ReducedMotionPolicy.Enabled, published by the shell
        // every frame; the consumers read that static). Styled like the Clock/Messaging rows:
        // one card, title + muted subtitle, TabletChrome.Toggle on the right.
        y = DrawSettingsSection(dl, "Accessibility", x, y, w, scale);
        var rmRowH = 56f * scale;
        var rmCardH = rmRowH + 8f * scale;
        dl.AddRectFilled(new Vector2(x, y), new Vector2(x + w, y + rmCardH), TabletChrome.GuiColor(TabletChrome.Surface), 16f * scale);
        ImGui.SetCursorScreenPos(new Vector2(x + 8f * scale, y + 4f * scale));
        var rmHit = ImGui.InvisibleButton("##settings-reduced-motion", new Vector2(w - 16f * scale, rmRowH));
        if (ImGui.IsItemHovered())
            dl.AddRectFilled(new Vector2(x + 8f * scale, y + 4f * scale), new Vector2(x + w - 8f * scale, y + 4f * scale + rmRowH), TabletChrome.GuiColor(TabletChrome.RowHover), 12f * scale);
        dl.AddText(new Vector2(x + 24f * scale, y + 4f * scale + 10f * scale), TabletChrome.GuiColor(TabletChrome.Text), "Reduced motion");
        var rmSub = ReducedMotionPolicy.Subtitle(_config.ReducedMotion);
        var rmSubMaxW = w - 24f * scale - 44f * scale;
        while (rmSub.Length > 4 && ImGui.CalcTextSize(rmSub).X > rmSubMaxW)
            rmSub = rmSub[..^4] + "...";
        dl.AddText(new Vector2(x + 24f * scale, y + 4f * scale + 32f * scale), TabletChrome.GuiColor(TabletChrome.Muted), rmSub);
        var rmLh = ImGui.GetTextLineHeight();
        ImGui.SetCursorScreenPos(new Vector2(x + w - 92f * scale, y + 4f * scale + (rmRowH - rmLh) * 0.5f));
        if (TabletChrome.Toggle("##settings-reduced-motion-toggle", _config.ReducedMotion))
            SetReducedMotion(!_config.ReducedMotion);
        if (rmHit)
            SetReducedMotion(!_config.ReducedMotion);
        y += rmCardH + 26f * scale;

        // --- Section: Features ---
        // Master switch for the tablet's messenger: off hides the Messages tile, blocks the app
        // (any open Messages screen closes on the next frame) and stops the messenger's background
        // polling/sending through the live config read in MessengerService.
        y = DrawSettingsSection(dl, "Features", x, y, w, scale);
        var msgRowH = 56f * scale;
        var msgCardH = msgRowH + 8f * scale;
        dl.AddRectFilled(new Vector2(x, y), new Vector2(x + w, y + msgCardH), TabletChrome.GuiColor(TabletChrome.Surface), 16f * scale);
        ImGui.SetCursorScreenPos(new Vector2(x + 8f * scale, y + 4f * scale));
        var msgHit = ImGui.InvisibleButton("##settings-messaging", new Vector2(w - 16f * scale, msgRowH));
        if (ImGui.IsItemHovered())
            dl.AddRectFilled(new Vector2(x + 8f * scale, y + 4f * scale), new Vector2(x + w - 8f * scale, y + 4f * scale + msgRowH), TabletChrome.GuiColor(TabletChrome.RowHover), 12f * scale);
        dl.AddText(new Vector2(x + 24f * scale, y + 4f * scale + 10f * scale), TabletChrome.GuiColor(TabletChrome.Text), "Whisper");
        var msgSub = _config.MessagingEnabled
            ? "On — Whisper app, pop-outs and message features"
            : "Off — Whisper app hidden, nothing sent or received";
        // Same ellipsis rule as the Appearance rows: fit between the text's left inset and the
        // toggle on the right at the phone width.
        var msgSubMaxW = w - 24f * scale - 44f * scale;
        while (msgSub.Length > 4 && ImGui.CalcTextSize(msgSub).X > msgSubMaxW)
            msgSub = msgSub[..^4] + "...";
        dl.AddText(new Vector2(x + 24f * scale, y + 4f * scale + 32f * scale), TabletChrome.GuiColor(TabletChrome.Muted), msgSub);
        var msgLh = ImGui.GetTextLineHeight();
        ImGui.SetCursorScreenPos(new Vector2(x + w - 92f * scale, y + 4f * scale + (msgRowH - msgLh) * 0.5f));
        if (TabletChrome.Toggle("##settings-messaging-toggle", _config.MessagingEnabled))
            SetMessagingEnabled(!_config.MessagingEnabled);
        if (msgHit)
            SetMessagingEnabled(!_config.MessagingEnabled);
        y += msgCardH + 26f * scale;

        // The "New-message popups" switch moved OUT of the global Settings screen: it is now a
        // row in the Whisper app's own settings dropdown (tap the ⚙ cog in the status bar while
        // the app is open — Security/MessagesSettingsMenu, drawn by MessagesScreen). This screen
        // keeps only the master "Whisper" kill switch above (Configuration.MessagingEnabled).

        // --- Section: Radio (own card in Features, mirroring the Messaging row) ---
        // The master switch for the Radio feature: off hides the Overture tile, closes an open
        // Overture screen and stops an active stream (see SetRadioEnabled/ApplyRadioGate).
        var radRowH = 56f * scale;
        var radCardH = radRowH + 8f * scale;
        dl.AddRectFilled(new Vector2(x, y), new Vector2(x + w, y + radCardH), TabletChrome.GuiColor(TabletChrome.Surface), 16f * scale);
        ImGui.SetCursorScreenPos(new Vector2(x + 8f * scale, y + 4f * scale));
        var radHit = ImGui.InvisibleButton("##settings-radio", new Vector2(w - 16f * scale, radRowH));
        if (ImGui.IsItemHovered())
            dl.AddRectFilled(new Vector2(x + 8f * scale, y + 4f * scale), new Vector2(x + w - 8f * scale, y + 4f * scale + radRowH), TabletChrome.GuiColor(TabletChrome.RowHover), 12f * scale);
        dl.AddText(new Vector2(x + 24f * scale, y + 4f * scale + 10f * scale), TabletChrome.GuiColor(TabletChrome.Text), "Overture");
        var radSub = _config.RadioEnabled
            ? "On — Overture app plays Pyre Radio in game"
            : "Off — Overture app hidden, no playback";
        var radSubMaxW = w - 24f * scale - 44f * scale;
        while (radSub.Length > 4 && ImGui.CalcTextSize(radSub).X > radSubMaxW)
            radSub = radSub[..^4] + "...";
        dl.AddText(new Vector2(x + 24f * scale, y + 4f * scale + 32f * scale), TabletChrome.GuiColor(TabletChrome.Muted), radSub);
        var radLh = ImGui.GetTextLineHeight();
        ImGui.SetCursorScreenPos(new Vector2(x + w - 92f * scale, y + 4f * scale + (radRowH - radLh) * 0.5f));
        if (TabletChrome.Toggle("##settings-radio-toggle", _config.RadioEnabled))
            SetRadioEnabled(!_config.RadioEnabled);
        if (radHit)
            SetRadioEnabled(!_config.RadioEnabled);
        y += radCardH + 26f * scale;

        // --- Section: Size ---
        // REMOVED: the free size slider. Scaling the whole UI down shrank text without
        // re-laying-out anything, so at smaller sizes the UI looked cramped and the font stopped
        // matching the layout. Size is now purely the shape choice (Tablet/Phone), each drawn at
        // its fixed design size where every constant was tuned. `TabletSize` remains in the
        // config for save compatibility but is no longer user-adjustable.
        y += 26f * scale;

        // --- Section: About ---
        y = DrawSettingsSection(dl, "About", x, y, w, scale);
        var aboutH = rowH + 8f * scale;
        dl.AddRectFilled(new Vector2(x, y), new Vector2(x + w, y + aboutH), TabletChrome.GuiColor(TabletChrome.Surface), 16f * scale);
        var lh = ImGui.GetTextLineHeight();
        dl.AddText(new Vector2(x + 24f * scale, y + 4f * scale + (rowH - lh) * 0.5f), TabletChrome.GuiColor(TabletChrome.Text), "Wardrobe Atelier");
        var ver = typeof(Plugin).Assembly.GetName().Version?.ToString(3) ?? "?";
        var vs = ImGui.CalcTextSize(ver);
        dl.AddText(new Vector2(x + w - 24f * scale - vs.X, y + 4f * scale + (rowH - lh) * 0.5f), TabletChrome.GuiColor(TabletChrome.Muted), ver);
        // Register the full content height with the scrolling screen child. `startY` has the
        // scroll offset subtracted, so the drawn height includes GetScrollY; remove it again or
        // the registered height grows every frame as the user scrolls (endless scroll).
        var contentH = localStartY + (y + aboutH - startY) - scrollY + 16f * scale;
        ImGui.SetCursorPosY(contentH);
        ImGui.Dummy(new Vector2(1f, 1f));
    }

    private static float DrawSettingsSection(ImDrawListPtr dl, string text, float x, float y, float w, float scale)
    {
        dl.AddText(new Vector2(x + 20f * scale, y + 2f * scale), TabletChrome.GuiColor(TabletChrome.Accent), text);
        return y + 26f * scale;
    }

    private static void DrawChevron(ImDrawListPtr dl, float x, float y, float scale)
    {
        var c = TabletChrome.GuiColor(TabletChrome.Muted);
        dl.AddLine(new Vector2(x - 3f * scale, y - 4f * scale), new Vector2(x + 1f * scale, y), c, 1.5f * scale);
        dl.AddLine(new Vector2(x + 1f * scale, y), new Vector2(x - 3f * scale, y + 4f * scale), c, 1.5f * scale);
    }

    private void DrawModList(Vector2 contentSize, float scale)
    {
        RefreshIfStale();

        var mods = _mods ?? Array.Empty<ModEntry>();
        var query = _search.Trim();

        // No in-screen Folders / Update row (status-bar relocation): the folders control is now
        // the "penumbra" strip's header action (PenumbraHeaderProvider). The updates filter was
        // removed with the relocation (user directive: drop the Update pill) so the mod list
        // always shows every mod in scope. The search field stays in-screen; the mod list
        // itself never had one — the folders screen does (DrawFolders -> DrawSearchBar).
        var filtered = mods.Where(m =>
            (query.Length == 0 ||
             m.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
             m.Directory.Contains(query, StringComparison.OrdinalIgnoreCase)) &&
            (_folderFilter.Length == 0 || InFolder(m.Folder, _folderFilter))).ToArray();

        if (filtered.Length == 0)
        {
            ImGui.Spacing();
            ImGui.PushStyleColor(ImGuiCol.Text, ImGui.ColorConvertFloat4ToU32(TabletChrome.Muted));
            ImGui.TextUnformatted(_mods is null ? "Loading mods..." : "No mods match.");
            ImGui.PopStyleColor();
            return;
        }

        var rowH = 44f * scale;
        var scrollH = contentSize.Y - (ImGui.GetCursorScreenPos().Y - ImGui.GetWindowPos().Y) - 16f * scale;
        if (scrollH < 40f) scrollH = 40f;
        if (ImGui.BeginChild("##mods-scroll", new Vector2(0f, scrollH), false))
        {
            var first = Math.Max(0, (int)(ImGui.GetScrollY() / rowH) - 2);
            var last = Math.Min(filtered.Length - 1, first + (int)(ImGui.GetWindowHeight() / rowH) + 6);
            if (first > 0)
                ImGui.Dummy(new Vector2(0f, first * rowH));
            for (var i = first; i <= last; i++)
                DrawModRow(filtered[i], rowH, scale, i);
            if (last < filtered.Length - 1)
                ImGui.Dummy(new Vector2(0f, (filtered.Length - 1 - last) * rowH));
        }
        ImGui.EndChild();
    }

    private static bool InFolder(string? folder, string filter)
    {
        if (string.IsNullOrEmpty(folder)) return false;
        return folder.Equals(filter, StringComparison.OrdinalIgnoreCase) ||
               folder.StartsWith(filter + "/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The Penumbra "Folders" header action: with a folder filter narrowing the mod
    /// list it clears the filter back to all mods; otherwise it opens the folder browser
    /// (clearing search + filter, columns reset) — the behaviour the old in-screen button had.
    /// A no-op while the folder browser is already the screen on show.</summary>
    private void GoFolders()
    {
        if (_screen == Screen.Folders)
            return;
        if (_folderFilter.Length > 0)
        {
            _folderFilter = string.Empty;
            return;
        }
        _search = string.Empty;
        _screen = Screen.Folders;
        ResetColumns();
    }

    /// <summary>The Penumbra IN-APP back (status-bar "&lt;"): the folder browser returns to the
    /// mod list, and a filtered mod list clears its folder filter. The mod list's back is the
    /// shell's close-app (centre pill / strip outside-click), never this action.</summary>
    private void PenumbraBack()
    {
        if (_screen == Screen.Folders)
        {
            _screen = Screen.Mods;
            ResetColumns();
            return;
        }
        if (_screen != Screen.Folders && _screen != Screen.Mods && _screen != Screen.Detail)
            return;
        if (_folderFilter.Length > 0)
            _folderFilter = string.Empty;
    }

    private void RefreshFoldersIfStale()
    {
        if (_foldersCache is not null && (DateTime.UtcNow - _foldersFetchedAt) < TimeSpan.FromSeconds(30))
            return;

        var mods = _mods ?? Array.Empty<ModEntry>();
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in mods)
        {
            var f = m.Folder ?? string.Empty;
            while (f.Length > 0 && paths.Add(f))
            {
                counts[f] = counts.GetValueOrDefault(f) + 1;
                var i = f.LastIndexOf('/');
                f = i > 0 ? f[..i] : string.Empty;
            }
        }
        _foldersCache = paths
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .Select(p => new FolderRow(p, p.Contains('/') ? p[(p.LastIndexOf('/') + 1)..] : p, p.Count(c => c == '/'), counts.GetValueOrDefault(p)))
            .ToList();
        _foldersFetchedAt = DateTime.UtcNow;
    }

    private void DrawFolders(Vector2 contentSize, float scale)
    {
        RefreshIfStale();
        RefreshFoldersIfStale();
        DrawSearchBar(contentSize, scale);

        var query = _search.Trim();
        var baseMods = _mods ?? Array.Empty<ModEntry>();
        var allMods = query.Length > 0
            ? baseMods.Where(m =>
                m.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                m.Directory.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray()
            : baseMods;
        var rows = _foldersCache ?? new List<FolderRow>();
        if (rows.Count == 0 && allMods.Length == 0)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, ImGui.ColorConvertFloat4ToU32(TabletChrome.Muted));
            ImGui.TextUnformatted("No folders.");
            ImGui.PopStyleColor();
            return;
        }

        // The columns fill the full tablet height; when the bottom sheet is open it sits outside the
        // tablet body, so nothing changes here.
        var topY = ImGui.GetCursorScreenPos().Y;
        var contentTop = ImGui.GetWindowPos().Y;
        var colH = MathF.Max(80f * scale, contentSize.Y - (topY - contentTop) - 16f * scale);
        var gap = 8f * scale;
        var leftX = ImGui.GetCursorScreenPos().X;

        // Always reserve three equal columns; deeper chains drop the leftmost column and shift the
        // rest left so columns never shrink.
        var start = Math.Max(0, _colRoots.Count - 3);
        var colW = (contentSize.X - gap * 2f) / 3f;
        for (var ci = start; ci < _colRoots.Count; ci++)
        {
            var root = _colRoots[ci];
            var colX = leftX + (ci - start) * (colW + gap);
            var childIndex = ci - start;
            ImGui.SetCursorScreenPos(new Vector2(colX, topY));
            if (ImGui.BeginChild($"##folders-col-{childIndex}", new Vector2(colW, colH), false))
            {
                var dl = ImGui.GetWindowDrawList();
                var rowH = 36f * scale;

                // "All mods" pseudo-folder at the top of the root column.
                if (root.Length == 0)
                {
                    var p = ImGui.GetCursorScreenPos();
                    var w = ImGui.GetContentRegionAvail().X;
                    var selected = _colRoots.Count == 1;
                    if (ImGui.InvisibleButton($"##allmods-{childIndex}", new Vector2(w, rowH)))
                    {
                        _colRoots.RemoveRange(1, _colRoots.Count - 1);
                        CloseDrawer();
                        return;
                    }
                    if (selected || ImGui.IsItemHovered())
                        dl.AddRectFilled(p, p + new Vector2(w, rowH), ImGui.ColorConvertFloat4ToU32(selected ? TabletChrome.AccentDim : TabletChrome.RowHover), 10f);
                    dl.AddText(new Vector2(p.X + 10f * scale, p.Y + (rowH - ImGui.GetTextLineHeight()) * 0.5f), ImGui.ColorConvertFloat4ToU32(TabletChrome.Text), "All mods");
                    var total = $"{allMods.Length}";
                    var ts = ImGui.CalcTextSize(total);
                    dl.AddText(new Vector2(p.X + w - ts.X - 10f * scale, p.Y + (rowH - ImGui.GetTextLineHeight()) * 0.5f), ImGui.ColorConvertFloat4ToU32(TabletChrome.Muted), total);
                }

                // Subfolders of this folder.
                var children = rows.Where(r => IsDirectChild(r.Path, root)).ToList();
                for (var i = 0; i < children.Count; i++)
                {
                    var f = children[i];
                    var p = ImGui.GetCursorScreenPos();
                    var w = ImGui.GetContentRegionAvail().X;
                    var selected = ci + 1 < _colRoots.Count && f.Path.Equals(_colRoots[ci + 1], StringComparison.OrdinalIgnoreCase);
                    if (ImGui.InvisibleButton($"##f-{childIndex}-{i}", new Vector2(w, rowH)))
                    {
                        _colRoots.RemoveRange(ci + 1, _colRoots.Count - ci - 1);
                        if (!selected)
                            _colRoots.Add(f.Path);
                        CloseDrawer();
                        return;
                    }
                    var hovered = ImGui.IsItemHovered();
                    if (selected || hovered)
                        dl.AddRectFilled(p, p + new Vector2(w, rowH), ImGui.ColorConvertFloat4ToU32(selected ? TabletChrome.AccentDim : TabletChrome.RowHover), 10f);
                    dl.AddText(new Vector2(p.X + 10f * scale, p.Y + (rowH - ImGui.GetTextLineHeight()) * 0.5f), ImGui.ColorConvertFloat4ToU32(TabletChrome.Text), f.Name + "/");
                    var count = $"{f.Count} mod{(f.Count == 1 ? "" : "s")}";
                    var cs = ImGui.CalcTextSize(count);
                    dl.AddText(new Vector2(p.X + w - cs.X - 10f * scale, p.Y + (rowH - ImGui.GetTextLineHeight()) * 0.5f), ImGui.ColorConvertFloat4ToU32(TabletChrome.Muted), count);
                }

                // Mods directly in this folder (root column = all mods, any folder).
                var modsHere = root.Length == 0
                    ? allMods
                    : allMods.Where(m => string.Equals(m.Folder ?? string.Empty, root, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (modsHere.Length > 0 && (children.Count > 0 || root.Length == 0))
                {
                    var sepY = ImGui.GetCursorScreenPos().Y + 4f * scale;
                    dl.AddLine(new Vector2(ImGui.GetCursorScreenPos().X + 8f * scale, sepY), new Vector2(ImGui.GetCursorScreenPos().X + ImGui.GetContentRegionAvail().X - 8f * scale, sepY), ImGui.ColorConvertFloat4ToU32(TabletChrome.RowHover), 1f);
                    ImGui.Dummy(new Vector2(0f, 8f * scale));
                }
                for (var i = 0; i < modsHere.Length; i++)
                {
                    var m = modsHere[i];
                    var p = ImGui.GetCursorScreenPos();
                    var w = ImGui.GetContentRegionAvail().X;
                    var toggleW = 20f * 1.75f;
                    var rowW2 = w - toggleW - 8f * scale;
                    if (ImGui.InvisibleButton($"##fm-{childIndex}-{i}", new Vector2(rowW2, rowH)))
                    {
                        _drawerDir = m.Directory;
                        return;
                    }
                    var selectedMod = _drawerDir == m.Directory;
                    var modHovered = ImGui.IsItemHovered();
                    if (selectedMod || modHovered)
                        dl.AddRectFilled(p, p + new Vector2(w, rowH), ImGui.ColorConvertFloat4ToU32(selectedMod ? TabletChrome.AccentDim : TabletChrome.RowHover), 10f);
                    dl.AddText(new Vector2(p.X + 10f * scale, p.Y + (rowH - ImGui.GetTextLineHeight()) * 0.5f), ImGui.ColorConvertFloat4ToU32(m.Enabled ? TabletChrome.Text : TabletChrome.Muted), m.Name);
                    ImGui.SetCursorScreenPos(new Vector2(p.X + rowW2 + 4f * scale, p.Y + (rowH - 20f) * 0.5f));
                    if (TabletChrome.Toggle($"##fm-en-{childIndex}-{i}", m.Enabled, 20f))
                    {
                        var collection = _penumbra.ActiveCollection(_config.Collection);
                        if (collection is { } c)
                        {
                            _penumbra.SetEnabled(c.Id, m.Directory, !m.Enabled);
                            _mods = _mods?.Select(x => x.Directory == m.Directory ? x with { Enabled = !x.Enabled } : x).ToArray();
                        }
                    }
                    ImGui.SetCursorScreenPos(new Vector2(p.X, p.Y + rowH));
                }
            }
            ImGui.EndChild();
        }
    }

    private void ResetColumns()
    {
        _colRoots.Clear();
        _colRoots.Add(string.Empty);
    }

    /// <summary>True when `path` is a folder directly inside `parent` ("" = top level).</summary>
    private static bool IsDirectChild(string path, string parent)
    {
        if (string.IsNullOrEmpty(parent))
            return !path.Contains('/');
        if (!path.StartsWith(parent + "/", StringComparison.OrdinalIgnoreCase))
            return false;
        var rest = path[(parent.Length + 1)..];
        return !rest.Contains('/');
    }

    private void DrawModRow(ModEntry mod, float rowH, float scale, int index)
    {
        var dl = ImGui.GetWindowDrawList();
        var p = ImGui.GetCursorScreenPos();
        var w = ImGui.GetContentRegionAvail().X;

        var toggleW = 24f * 1.75f;
        var rowW = w - toggleW - 18f * scale;
        var clicked = ImGui.InvisibleButton($"##row-{index}", new Vector2(rowW, rowH));
        var hovered = ImGui.IsItemHovered();
        var selectedMod = _drawerDir == mod.Directory;
        if (selectedMod || hovered)
            dl.AddRectFilled(p, p + new Vector2(w, rowH), ImGui.ColorConvertFloat4ToU32(selectedMod ? TabletChrome.AccentDim : TabletChrome.RowHover), 10f);
        if (clicked)
        {
            if (selectedMod) CloseDrawer(); else _drawerDir = mod.Directory;
            return;
        }

        // Thumbnail placeholder: accent-tinted rounded square with the first letter.
        var thumb = rowH - 12f * scale;
        var tp = p + new Vector2(8f * scale, 6f * scale);
        dl.AddRectFilled(tp, tp + new Vector2(thumb, thumb), ImGui.ColorConvertFloat4ToU32(TabletChrome.AccentDim), 8f);
        var letter = string.IsNullOrEmpty(mod.Name) ? "?" : mod.Name[..1].ToUpperInvariant();
        var ts = ImGui.CalcTextSize(letter);
        dl.AddText(tp + new Vector2((thumb - ts.X) * 0.5f, (thumb - ts.Y) * 0.5f), ImGui.ColorConvertFloat4ToU32(TabletChrome.Accent), letter);

        var textX = tp.X + thumb + 10f * scale;
        var nameY = p.Y + 7f * scale;
        dl.AddText(new Vector2(textX, nameY), ImGui.ColorConvertFloat4ToU32(mod.Enabled ? TabletChrome.Text : TabletChrome.Muted), mod.Name);

        var sub = ModSubtitle(mod);
        if (sub.Length > 0)
            dl.AddText(new Vector2(textX, nameY + ImGui.GetTextLineHeight() + 2f), ImGui.ColorConvertFloat4ToU32(TabletChrome.Muted), sub);

        // Enable switch on the right.
        ImGui.SetCursorScreenPos(new Vector2(p.X + rowW + 8f * scale, p.Y + (rowH - 24f) * 0.5f));
        if (TabletChrome.Toggle($"##en-{index}", mod.Enabled))
        {
            var collection = _penumbra.ActiveCollection(_config.Collection);
            if (collection is { } c)
            {
                _penumbra.SetEnabled(c.Id, mod.Directory, !mod.Enabled);
                _mods = _mods?.Select(m => m.Directory == mod.Directory ? m with { Enabled = !m.Enabled } : m).ToArray();
            }
        }
        ImGui.SetCursorScreenPos(new Vector2(p.X, p.Y + rowH));
    }

    private void CloseDrawer()
    {
        _drawerClosingDir = _drawerDir;
        _drawerDir = null;
    }

    /// <summary>
    /// The mod settings sheet: slides down out of the bottom outside edge of the tablet and sits
    /// attached underneath it (the window grows downward; the tablet body itself stays the same
    /// size). While opening, the sheet's lower part is outside the screen area — it is revealed
    /// from the top down, anchored to the tablet's bottom edge.
    /// </summary>
    private void DrawDrawer(Vector2 tabletTop, Vector2 tabletSize, float scale, float drawerH, float eased)
    {
        var dir = _drawerDir ?? _drawerClosingDir;
        if (dir is null)
            return;

        var active = _drawerDir is not null;
        var fullW = tabletSize.X - TabletChrome.Bezel * 2f;
        var sheetX = tabletTop.X + TabletChrome.Bezel;
        var y = tabletTop.Y + tabletSize.Y; // the tablet's outer bottom edge
        var height = drawerH * eased;

        // The sheet is its own window attached below the tablet (the tablet window itself keeps a
        // fixed size). Its height follows the slide animation, so the window clips the sheet as it
        // reveals (and unclips it when closing).
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.SetNextWindowPos(new Vector2(sheetX, y - 2f), ImGuiCond.Always);
        ImGui.SetNextWindowSize(new Vector2(fullW, MathF.Max(1f, height + 4f)), ImGuiCond.Always);
        var drawerFlags = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoSavedSettings
                          | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse;
        var (drawerColorDepth, drawerVarDepth) = TabletChrome.StyleDepth();
        ImGui.Begin("##drawer-sheet", drawerFlags);
        try
        {
        var dl = ImGui.GetWindowDrawList();
        // Sheet body: the same bezel/surface as the tablet, seamlessly below it.
        dl.AddRectFilled(new Vector2(sheetX, y - 2f), new Vector2(sheetX + fullW, y + drawerH), ImGui.ColorConvertFloat4ToU32(TabletChrome.BezelColor), TabletChrome.Radius * scale);
        dl.AddRectFilled(new Vector2(sheetX + 6f, y + 2f), new Vector2(sheetX + fullW - 6f, y + drawerH - 6f), ImGui.ColorConvertFloat4ToU32(TabletChrome.Body), (TabletChrome.Radius - 4f) * scale);
        if (active)
            dl.AddLine(new Vector2(sheetX + 6f, y + 1f), new Vector2(sheetX + fullW - 6f, y + 1f), ImGui.ColorConvertFloat4ToU32(TabletChrome.Accent), 2f);

        var contentPos = new Vector2(sheetX + 16f, y + 12f);
        var contentSize = new Vector2(fullW - 32f, drawerH - 32f);

        // Content is laid out at its full height but clipped to the revealed strip so text never
        // rewraps mid-animation. The child gets a transparent background so the sheet's Body fill
        // (the exact tablet screen color) shows through instead of the card surface color.
        ImGui.PushClipRect(contentPos, new Vector2(contentPos.X + contentSize.X, contentPos.Y + drawerH - 28f), true);
        ImGui.SetCursorScreenPos(new Vector2(contentPos.X, y + 18f - (drawerH - 18f) * (1f - eased)));
        ImGui.PushStyleColor(ImGuiCol.ChildBg, TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Surface, 0f)));
        if (ImGui.BeginChild("##drawer", contentSize, false))
        {
            var childDl = ImGui.GetWindowDrawList();
            var p = ImGui.GetCursorScreenPos();
            var w = ImGui.GetContentRegionAvail().X;
            var h = TabletChrome.HeaderHeight * scale;

            childDl.AddRectFilled(p, p + new Vector2(w, h), ImGui.ColorConvertFloat4ToU32(TabletChrome.AccentDim), 10f);

            var mod = _mods?.FirstOrDefault(m => m.Directory == dir)
                      ?? new ModEntry(dir, dir, false, null, null, _folders.FolderOf(dir));

            if (active)
            {
                // Close button in the drawer's header.
                var closeW = 32f * scale;
                ImGui.SetCursorScreenPos(new Vector2(p.X + w - closeW - 6f * scale, p.Y + (h - 28f * scale) * 0.5f));
                if (ImGui.InvisibleButton("##drawer-close", new Vector2(closeW, 28f * scale)))
                    CloseDrawer();
                if (ImGui.IsItemHovered())
                    childDl.AddRectFilled(ImGui.GetItemRectMin(), ImGui.GetItemRectMax(), ImGui.ColorConvertFloat4ToU32(TabletChrome.RowHover), 10f);
                childDl.AddText(new Vector2(p.X + w - closeW, p.Y + (h - ImGui.GetTextLineHeight()) * 0.5f), ImGui.ColorConvertFloat4ToU32(TabletChrome.Muted), "x");
            }

            childDl.AddText(new Vector2(p.X + 10f * scale, p.Y + (h - ImGui.GetTextLineHeight()) * 0.5f), ImGui.ColorConvertFloat4ToU32(TabletChrome.Text), mod.Name);
            ImGui.SetCursorScreenPos(new Vector2(p.X, p.Y + h + 8f * scale));

            if (!active)
            {
                ImGui.EndChild();
                // Unwind the pushes above before returning (the drawer window is left open for
                // the finally below to End + pop its WindowPadding).
                ImGui.PopStyleColor();
                ImGui.PopClipRect();
                return;
            }

                ImGui.PushStyleColor(ImGuiCol.Text, ImGui.ColorConvertFloat4ToU32(TabletChrome.Muted));
            var sub = ModSubtitle(mod);
            if (sub.Length > 0)
                ImGui.TextWrapped(sub);
            ImGui.PopStyleColor();

            var collection = _penumbra.ActiveCollection(_config.Collection);
            if (collection is { } c)
            {
                var current = _penumbra.CurrentSettings(c.Id, mod.Directory);
                if (mod.Enabled)
                    DrawModOverrides(mod.Directory, current, scale);
                if (TabletChrome.Toggle("##detail-enabled", mod.Enabled))
                {
                    _penumbra.SetEnabled(c.Id, mod.Directory, !mod.Enabled);
                    _mods = _mods?.Select(m => m.Directory == mod.Directory ? m with { Enabled = !m.Enabled } : m).ToArray();
                }
                ImGui.SameLine();
                ImGui.TextUnformatted(mod.Enabled ? "Enabled" : "Disabled");

                ImGui.Separator();

                var available = _penumbra.AvailableSettings(mod.Directory);
                var tabsMode = _config.TabletModSettingsTabs;
                if (available.Count == 0)
                {
                    ImGui.PushStyleColor(ImGuiCol.Text, ImGui.ColorConvertFloat4ToU32(TabletChrome.Muted));
                    ImGui.TextUnformatted("No options for this mod.");
                    ImGui.PopStyleColor();
                }
                else if (tabsMode)
                {
                    // Tab strip: one tab per settings section. Only the active section is shown below
                    // (always in two columns so the sheet never changes shape).
                    var groups = available.Keys.ToList();
                    if (_drawerTabMod != dir)
                    {
                        _drawerTabMod = dir;
                        _drawerTab = null;
                    }
                    if (_drawerTab is null || !available.ContainsKey(_drawerTab))
                        _drawerTab = groups[0];
                    var x0 = ImGui.GetCursorScreenPos().X;
                    var tabH = 26f * scale;
                    foreach (var g in groups)
                    {
                        var label = g.Length > 22 ? g[..21] + "…" : g;
                        var tw = ImGui.CalcTextSize(label).X + 18f * scale;
                        var tp = ImGui.GetCursorScreenPos();
                        var activeTab = g == _drawerTab;
                        if (ImGui.InvisibleButton($"##drawer-tab-{g}", new Vector2(tw, tabH)))
                            _drawerTab = g;
                        var hovered = ImGui.IsItemHovered();
                        var tdl = ImGui.GetWindowDrawList();
                        var bg = activeTab ? TabletChrome.Accent : hovered ? TabletChrome.RowHover : TabletChrome.Surface;
                        tdl.AddRectFilled(tp, tp + new Vector2(tw, tabH), ImGui.ColorConvertFloat4ToU32(bg), 8f * scale);
                        tdl.AddText(new Vector2(tp.X + 9f * scale, tp.Y + (tabH - ImGui.GetTextLineHeight()) * 0.5f),
                            ImGui.ColorConvertFloat4ToU32(activeTab ? TabletChrome.Body : TabletChrome.Text), label);
                        ImGui.SameLine(0f, 4f * scale);
                        if (ImGui.GetContentRegionMax().X < (tp.X - x0) + tw + 4f * scale && tp.X > x0)
                            ImGui.NewLine();
                    }
                    ImGui.Spacing();

                    DrawModSettingColumns(c.Id, mod.Directory, new List<string> { _drawerTab! }, available, current, scale);
                }
                else
                {
                    // List mode: all sections, laid out in two columns.
                    DrawModSettingColumns(c.Id, mod.Directory, available.Keys.ToList(), available, current, scale);
                }

                // Changed Items: pick a vanilla item the mod changes, hit Apply -> the plugin
                // configures the mod so the character wears that item's look from it (same
                // ItemOptionService the desktop app's /mods/item-options routes use).
                ImGui.Separator();
                var appliedItem = _itemApply.Draw(mod.Directory, c.Id, mod.Enabled, scale, mod.Name);
                if (appliedItem is not null)
                {
                    // Refresh the drawer's view of the mod: Apply may have enabled it and set
                    // options, so the Enabled toggle and radio/checkbox rows redraw right away.
                    var nowOn = _penumbra.GetState(c.Id, mod.Directory)?.Enabled ?? mod.Enabled;
                    _mods = _mods?.Select(m => m.Directory == mod.Directory ? m with { Enabled = nowOn } : m).ToArray();
                }

                // "Send to a friend": offer this mod to an online friend over the Lucarne
                // relay (mod name/author travel in the offer; the review card shows the cap
                // requirement on the receiver's side before they accept).
                if (_messenger is not null && _config.MessagingEnabled)
                {
                    ImGui.Separator();
                    _modSend.Draw(mod.Directory, mod.Name, scale);
                }
            }
        }
        ImGui.EndChild();
        ImGui.PopStyleColor();
        ImGui.PopClipRect();

        // Accent edge line where the sheet starts.
        if (active)
        {
            dl.AddLine(new Vector2(sheetX + 6f, y), new Vector2(sheetX + fullW - 6f, y), ImGui.ColorConvertFloat4ToU32(TabletChrome.Accent), 2f);
        }
        }
        finally
        {
            ImGui.End();
            ImGui.PopStyleVar();
        }
        TabletChrome.RestoreStyleDepth(drawerColorDepth, drawerVarDepth, "TabletPanel.Drawer");
    }

    /// <summary>Cache for the detail card's override summary: the paths are read from disk only
    /// when the card opens (or its options change), never on the draw path every frame.</summary>
    private ModOverrides.Summary? _overrideSummary;
    private object? _overrideSummarySource;

    /// <summary>
    /// What an enabled mod overrides, shown on the detail card right above the Enabled toggle:
    /// its selected options and the categories (animation, model, minion, ...) with the names of
    /// the game files they redirect. The applied paths come from the same local definition
    /// (default_mod.json / group_*.json, live or .bak) the conflict scan uses; nothing is fetched
    /// over IPC here. Read once per (mod, selection) and cached. The selected-options snapshot is
    /// PASSED IN (the drawer already fetched it at :2117) — an IPC call per frame while the
    /// drawer is open was the cache's whole point defeated.
    /// </summary>
    private void DrawModOverrides(string modDirectory, Dictionary<string, List<string>> selected, float scale)
    {
        // Cheap identity key: the settings dict's reference changes when Penumbra returns a new
        // selection (the IPC result is rebuilt per call), so the recompute is gated on content
        // change without per-frame LINQ key building.
        if (!ReferenceEquals(selected, _overrideSummarySource))
        {
            _overrideSummarySource = selected;
            var applied = _meta.HasDefinition(modDirectory)
                ? _meta.AppliedFiles(modDirectory, selected)
                : Array.Empty<string>();
            _overrideSummary = ModOverrides.Summarize(applied, selected);
        }

        var summary = _overrideSummary;
        if (summary is null || !summary.HasAny)
            return;

        if (summary.Options.Length > 0)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, ImGui.ColorConvertFloat4ToU32(TabletChrome.Muted));
            ImGui.TextWrapped("Options: " + string.Join("  ·  ", summary.Options));
            ImGui.PopStyleColor();
        }

        foreach (var bucket in summary.Categories)
        {
            var more = bucket.Hidden > 0 ? $"  (+{bucket.Hidden} more)" : string.Empty;
            ImGui.PushStyleColor(ImGuiCol.Text, ImGui.ColorConvertFloat4ToU32(TabletChrome.Accent));
            ImGui.TextUnformatted(bucket.Label + ":" + more);
            ImGui.PopStyleColor();
            ImGui.PushStyleColor(ImGuiCol.Text, ImGui.ColorConvertFloat4ToU32(TabletChrome.Text));
            foreach (var item in bucket.Items)
                ImGui.TextWrapped("  " + item.Name);
            ImGui.PopStyleColor();
        }
        ImGui.Spacing();
    }

    /// <summary>
    /// The mod settings options, always laid out in two equal columns. `groups` picks which
    /// sections are drawn (all of them in list mode, just the active one in tab mode).
    /// </summary>
    private void DrawModSettingColumns(Guid collectionId, string modDirectory, List<string> groups, Dictionary<string, (string[] Options, PenumbraGroupType Type)> available, Dictionary<string, List<string>> current, float scale)
    {
        var gap = 12f * scale;
        var avail = ImGui.GetContentRegionAvail().X;
        var colW = MathF.Max(80f * scale, (avail - gap) * 0.5f);
        var startX = ImGui.GetCursorScreenPos().X;
        var startY = ImGui.GetCursorScreenPos().Y;

        // Split the sections into two balanced columns (by option count so neither column is much
        // taller than the other).
        var colLists = new[] { new List<string>(), new List<string>() };
        var colHeights = new[] { 0, 0 };
        foreach (var g in groups)
        {
            var optCount = available[g].Options.Length;
            var target = colHeights[0] <= colHeights[1] ? 0 : 1;
            colLists[target].Add(g);
            colHeights[target] += optCount + 1;
        }

        for (var col = 0; col < 2; col++)
        {
            var colX = startX + col * (colW + gap);
            ImGui.SetCursorScreenPos(new Vector2(colX, startY));
            ImGui.BeginGroup();
            ImGui.PushItemWidth(colW);
            foreach (var group in colLists[col])
            {
                var value = available[group];
                ImGui.PushStyleColor(ImGuiCol.Text, ImGui.ColorConvertFloat4ToU32(TabletChrome.Accent));
                ImGui.TextUnformatted(group);
                ImGui.PopStyleColor();
                var options = value.Options;
                var selected = current.TryGetValue(group, out var sel) ? sel : new List<string>();
                if (value.Type == PenumbraGroupType.Single)
                {
                    for (var i = 0; i < options.Length; i++)
                    {
                        var chosen = selected.Contains(options[i]);
                        if (ImGui.RadioButton($"##{group}-{i}", chosen) && !chosen)
                        {
                            _penumbra.SetModSetting(collectionId, modDirectory, group, options[i]);
                            current[group] = new List<string> { options[i] };
                            selected = current[group];
                        }
                        ImGui.SameLine();
                        ImGui.PushStyleColor(ImGuiCol.Text, ImGui.ColorConvertFloat4ToU32(chosen ? TabletChrome.Accent : TabletChrome.Text));
                        ImGui.TextUnformatted(options[i]);
                        ImGui.PopStyleColor();
                    }
                }
                else
                {
                    for (var i = 0; i < options.Length; i++)
                    {
                        var chosen = selected.Contains(options[i]);
                        var before = chosen;
                        var toggled = ImGui.Checkbox($"##{group}-{i}", ref chosen);
                        if (toggled)
                        {
                            var next = selected.ToList();
                            if (chosen) next.Add(options[i]); else next.Remove(options[i]);
                            _penumbra.SetModSettings(collectionId, modDirectory, group, next);
                            current[group] = next;
                            selected = next;
                        }
                        ImGui.SameLine();
                        ImGui.PushStyleColor(ImGuiCol.Text, ImGui.ColorConvertFloat4ToU32(before ? TabletChrome.Accent : TabletChrome.Text));
                        ImGui.TextUnformatted(options[i]);
                        ImGui.PopStyleColor();
                    }
                }
                ImGui.Spacing();
            }
            ImGui.PopItemWidth();
            ImGui.EndGroup();
        }
    }
}
