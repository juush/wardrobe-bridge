using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using WardrobeBridge.Ui;

namespace WardrobeBridge;

public sealed class Plugin : IDalamudPlugin
{
    [PluginService]
    internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;

    [PluginService]
    internal static IPluginLog Log { get; private set; } = null!;

    [PluginService]
    internal static IObjectTable Objects { get; private set; } = null!;

    [PluginService]
    internal static IFramework Framework { get; private set; } = null!;

    [PluginService]
    internal static ICommandManager Commands { get; private set; } = null!;

    [PluginService]
    internal static ITextureProvider Textures { get; private set; } = null!;

    [PluginService]
    internal static IDataManager DataManager { get; private set; } = null!;

    /// <summary>Chat hook for the tablet messenger (inbound/outbound tells).</summary>
    [PluginService]
    internal static IChatGui ChatGui { get; private set; } = null!;

    /// <summary>The tablet messenger's in-game side, created once the config is loaded and
    /// disposed with the plugin. Exposed so the Messenger screen can reach it.</summary>
    internal Ui.MessengerService? Messenger { get; private set; }

    public const string Name = "WardrobeBridge";

    private readonly Configuration _configuration;
    private readonly HttpBridge _bridge;
    private readonly Penumbra _penumbra;
    private readonly ModFolders _folders;
    private readonly Glamourer _glamourer;
    private readonly CustomizePlus _customize;
    private readonly SimpleHeels _heels;
    private readonly UiHost _ui;
    private readonly TabletPanel _tablet;
    private readonly ModMeta _meta;

    public Plugin()
    {
        _configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        Ui.TabletFont.Directory = PluginInterface.ConfigDirectory.FullName;
        // Media platform probe: only hands over the log here — the classification itself is
        // computed lazily on the first Radio open (Security/MediaPlatformProbe.cs).
        Security.MediaPlatformProbe.Configure(Log);
        // The notifications panel's profile-picture bubble caches its avatar file under the
        // plugin config folder (avatars/) and uploads its texture on the framework thread via
        // the texture provider — both are wired once here, before any draw.
        Ui.ProfileAvatar.Configure(PluginInterface.ConfigDirectory.FullName, Textures);
        // The user's Settings "Font" pick (null = default Geist Sans) decides the tablet font;
        // a pick wins over the app's font sync (Security/TabletFontPolicy.cs).
        Ui.TabletFont.UserPick = _configuration.TabletFontFamily;
        // The global "Reduced motion" preference (Settings → Accessibility) is a static the
        // whole UI reads; seed it from the stored config at startup so the first frames (before
        // the tablet's first Draw publishes it) already honour it.
        Security.ReducedMotionPolicy.Enabled = _configuration.ReducedMotion;
        // Build a base tablet font so the tablet and the messenger's emoji work before/without
        // the desktop app syncing a font: Geist Sans by default, Dalamud default + emoji merge
        // when the user picked Legacy.
        Ui.TabletFont.EnsureBaseFont();
        ApplyDefaultWallpaper();
        Ui.AppTheme.Custom = Ui.AppTheme.FromHex(
            _configuration.TabletThemeBackground,
            _configuration.TabletThemePrimary,
            _configuration.TabletThemeSecondary,
            _configuration.TabletThemeAccent,
            _configuration.TabletThemeText,
            _configuration.TabletThemeCardStyle);
        // No TabletChrome.SetTheme here: the shell palette is resolved lazily by
        // TabletChrome.Theme (Custom ?? Wardrobe) so a theme pushed later — before the tablet's
        // first draw — still reaches the popout, and a startup pin would freeze it.
        _configuration.Save(PluginInterface);

        _penumbra = new Penumbra(PluginInterface, Objects, Framework, Log);
        // The bridge's own config dir is pluginConfigs/WardrobeBridge; Penumbra's is a sibling.
        var folders = new ModFolders(_penumbra, PluginInterface.ConfigDirectory.FullName, Log);
        folders.ApplyPenumbraConfigDir(_configuration.PenumbraConfigDir);
        _folders = folders;
        var meta = new ModMeta(_penumbra, Log);
        _meta = meta;
        _glamourer = new Glamourer(PluginInterface, Objects, Framework, Log);
        // Outfit apply legs 2 and 3: Customize+ (2.2.1.3 IPC) and SimpleHeels (0.11.1.14 IPC;
        // the per-model HeelsConfig is read from pluginConfigs/SimpleHeels.json).
        _customize = new CustomizePlus(PluginInterface, Objects, Framework, Log);
        _heels = new SimpleHeels(PluginInterface, Objects, Framework, Log);
        var jobTracker = new JobTracker(Objects, Framework);
        var modelCapture = new ModelCapture(Objects, Framework, Log, _penumbra, DataManager);
        // One item-option mapper shared by the desktop app's HTTP routes and the in-game
        // tablet/phone drawer (Ui/ModItemApply): both frontends then behave identically.
        var itemOptions = new ItemOptionService(_penumbra, meta, DataManager, Log);
        _bridge = new HttpBridge(_configuration, _penumbra, _glamourer, jobTracker, modelCapture, meta, folders, Log, PluginInterface, DataManager, itemOptions, _customize, _heels);
        _bridge.Start();

        // Headless for now: no panels are registered. Future UI modules call _ui.Add(panel).
        // The Settings "Messaging" switch is read live on every hook/tick (no restart needed).
        Messenger = new Ui.MessengerService(Log, () => _configuration.MessagingEnabled);
        // The bridge's /sync/pending + /sync/modfile routes read the messenger's mod-send
        // queue and sender index (the bridge is constructed before the messenger exists).
        _bridge.AttachMessenger(Messenger);
        Messenger.SetTransferCapProvider(() => _configuration.SyncStorageCapBytes > 0 ? _configuration.SyncStorageCapBytes : Security.BlobStore.DefaultCapBytes);
        // The mod-send flow hands the exporter a Penumbra mod directory NAME (the GetModList
        // key): resolve it under Penumbra's mod root, or every send fails "mod folder not found".
        Messenger.SetModRootProvider(() => _penumbra.ModRoot());
        // Live-mirror capture tick reads these (Glamourer state, C+ profile, heels subset, job).
        Messenger.MirrorCapture = (_glamourer, _customize, _heels, jobTracker);
        // Glamourer change notifications: subscribe once so the capture tick could be driven
        // immediately; the tick's own cadence gate remains the authority (the subscription is
        // best-effort and a label mismatch falls back to the poll).
        try { _glamourer.SubscribeStateChanged(); }
        catch (Exception e) { Log.Warning(e, "Atelier: could not subscribe to Glamourer change notifications"); }
        // The Radio service runs its own stream/decode/playback task; the Settings "Radio"
        // switch gates it through RadioGate on every play request and toggle flip.
        var radio = new Radio.RadioService(_configuration, Log, Radio.RadioService.TryGetAudioProvider(PluginInterface, Log));
        Radio.RadioService.RadioLog = Log;
        _ui = new UiHost();
        _tablet = new TabletPanel(_penumbra, _folders, _meta, _configuration, Log, Textures, Messenger, radio, itemOptions);
        _ui.Add(_tablet);
        // Once-per-version "what's new" card; the version comes from the assembly, the save
        // callback persists the seen version (same Save call as ToggleTablet below).
        _ui.Add(new Ui.WhatsNewScreen(
            _configuration,
            () => _configuration.Save(PluginInterface),
            typeof(Plugin).Assembly.GetName().Version));
        _ui.Add(new Ui.FloatingChatPanel(_tablet));
        // DM arrivals surface IN the tablet: when the tablet is open, a new tell/DM becomes a
        // notification row (sender + one-line preview) in the notifications sidebar; when the
        // tablet is closed or minimised, the sender's pop-out chat window opens instead — the
        // floating window shows the tell AND the stored history with that person (the shared
        // chat view), and can be popped back into the tablet with its "-" button. Rows/floats
        // are skipped while that conversation is already on screen. MessengerService gates
        // Inbound on the Messaging switch, so an opted-out user gets neither.
        Messenger.Inbound += (conv, msg) =>
        {
            // The new-message popups switch (Settings → Features): while muted an inbound DM
            // still lands in the conversation (unread badge, history) but never opens a float
            // or pushes a sidebar row. Gated here so nothing is queued that a later re-enable
            // could dump at once.
            if (!Security.MessengerPopups.ShouldShow(_configuration.MessengerPopupsEnabled, _configuration.MessagingEnabled))
                return;
            if (string.Equals(_tablet.SelectedPeer, conv.Peer, StringComparison.Ordinal)
                || _tablet.IsPoppedOut(conv.Peer))
                return;
            if (_configuration.TabletOpen && !_configuration.TabletMinimized)
            {
                NotificationsProvider.Instance.Add(new Ui.NotificationItem(
                    string.IsNullOrWhiteSpace(conv.Name) ? Ui.MessengerService.NameOnly(conv.Peer) : conv.Name,
                    Ui.MessengerService.TruncatePreview(Security.MessengerTranscript.Flatten(msg.Body)),
                    Peer: conv.Peer));
            }
            else
            {
                _tablet.PopOut(conv.Peer); // idempotent: no-op when the peer already floats
            }
        };
        // A DM row click in the sidebar opens that conversation in the tablet's Messages app.
        // (Routed through the tablet so the row click also opens the tablet itself if needed.)
        PluginInterface.UiBuilder.Draw += _ui.Draw;
        PluginInterface.UiBuilder.OpenConfigUi += ToggleTablet;
        PluginInterface.UiBuilder.OpenMainUi += ToggleTablet;
        Commands.AddHandler("/wr", new Dalamud.Game.Command.CommandInfo((_, _) => ToggleTablet()) { HelpMessage = "Toggle the Wardrobe tablet" });
        Commands.AddHandler("/wardrobe", new Dalamud.Game.Command.CommandInfo((_, _) => ToggleTablet()) { HelpMessage = "Toggle the Wardrobe tablet" });
    }

    /// <summary>
    /// The tablet ships with Tokyo_Pink as its default wallpaper. On first run (or if the configured
    /// file has gone missing) extract the embedded image into the plugin config folder and point
    /// the config at it. A wallpaper the user explicitly cleared (null, initialised) is left alone.
    /// </summary>
    private void ApplyDefaultWallpaper()
    {
        if (_configuration.TabletWallpaperInitialised)
            return;
        var configured = _configuration.TabletWallpaper;
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
        {
            // The user already picked a wallpaper that exists: keep it.
            _configuration.TabletWallpaperInitialised = true;
            return;
        }

        try
        {
            var dir = Path.Combine(PluginInterface.ConfigDirectory.FullName, "wallpapers");
            var target = Path.Combine(dir, "Tokyo_Pink.png");
            if (!File.Exists(target))
            {
                Directory.CreateDirectory(dir);
                using var stream = typeof(Plugin).Assembly.GetManifestResourceStream("WardrobeBridge.Tokyo_Pink.png");
                if (stream is null)
                {
                    Log.Warning("Atelier: bundled Tokyo_Pink wallpaper is missing from the assembly");
                    _configuration.TabletWallpaperInitialised = true;
                    return;
                }
                using var file = File.Create(target);
                stream.CopyTo(file);
            }
            _configuration.TabletWallpaper = target;
            _configuration.TabletWallpaperInitialised = true;
        }
        catch (Exception e)
        {
            Log.Warning(e, "Atelier: could not install the default wallpaper");
        }
    }

    private void ToggleTablet()
    {
        _tablet.Toggle();
        _configuration.Save(PluginInterface);
    }

    public void Dispose()
    {
        PluginInterface.UiBuilder.Draw -= _ui.Draw;
        PluginInterface.UiBuilder.OpenConfigUi -= ToggleTablet;
        PluginInterface.UiBuilder.OpenMainUi -= ToggleTablet;
        Commands.RemoveHandler("/wr");
        Commands.RemoveHandler("/wardrobe");
        _bridge.Dispose();
        _penumbra.Dispose();
        _customize.Dispose();
        _heels.Dispose();
        _tablet.Messages.DisposeAtlas();
        _tablet.DisposeRadio();
        Messenger?.Dispose();
    }
}
