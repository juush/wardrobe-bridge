using Dalamud.Configuration;
using Dalamud.Plugin;

namespace WardrobeBridge;

/// <summary>Physical shape of the Wardrobe tablet UI. Tablet = the original landscape device;
/// Phone = a narrow portrait device with phone-style stacked layouts.</summary>
public enum DeviceShape
{
    Tablet = 0,
    Phone = 1,
}

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    /// <summary>Port the local HTTP bridge listens on. Must match Wardrobe Settings.</summary>
    public int Port { get; set; } = 5731;

    /// <summary>Storage cap (bytes) for received P2P mod-sync blobs. Default 2 GB; 0 or less
    /// falls back to BlobStore.DefaultCapBytes. Checked before accepting transfer offers.</summary>
    public long SyncStorageCapBytes { get; set; } = 2L * 1024 * 1024 * 1024;

    /// <summary>Penumbra collection to toggle mods in. Empty = the game's current collection.</summary>
    public string? Collection { get; set; }

    /// <summary>
    /// The Penumbra plugin config folder (contains mod_filesystem/organization.json and mod_data.db).
    /// Empty = detect it next to WardrobeBridge's own config folder.
    /// </summary>
    public string? PenumbraConfigDir { get; set; }

    /// <summary>
    /// Duplicate groups the user chose to ignore. Each entry is the sorted list of mod directory
    /// names in the group (joined with '|'), so the group isn't reported again unless it changes.
    /// </summary>
    public List<string> IgnoredDuplicateGroups { get; set; } = new();

    /// <summary></summary>
    public bool TabletOpen { get; set; }

    /// <summary>Tablet collapsed to a small draggable bar.</summary>
    public bool TabletMinimized { get; set; }

    /// <summary>Saved position of the minimized bar; X &lt; 0 = not set yet.</summary>
    public float TabletMiniX { get; set; } = -1f;
    public float TabletMiniY { get; set; } = -1f;

    /// <summary>
    /// Legacy shared home-screen tile positions (grid cell column/row, -1 = not placed yet).
    /// Before per-shape layouts these were the one arrangement used by both shapes; they are now
    /// only the seed for <see cref="ShapeTilePos"/> on the first run with the per-shape fields
    /// unset (see <c>HomeTileLayout.SeedFromLegacy</c>), and are no longer read afterwards.
    /// </summary>
    public int HomeTileCol { get; set; } = -1;
    public int HomeTileRow { get; set; } = -1;

    /// <summary>Grid cell of the Settings app tile; -1 = not placed yet.</summary>
    public int SettingsTileCol { get; set; } = -1;
    public int SettingsTileRow { get; set; } = -1;

    /// <summary>Grid cell of the AetherLens app tile; -1 = not placed yet.</summary>
    public int AetherLensTileCol { get; set; } = -1;
    public int AetherLensTileRow { get; set; } = -1;

    /// <summary>Grid cell of the Kupo! app tile; -1 = not placed yet.</summary>
    public int KupoTileCol { get; set; } = -1;
    public int KupoTileRow { get; set; } = -1;

    /// <summary>Grid cell of the Messages app tile; -1 = not placed yet.</summary>
    public int MessagesTileCol { get; set; } = -1;
    public int MessagesTileRow { get; set; } = -1;

    // Per-shape home-screen tile layouts. Each device shape keeps its own arrangement so the
    // narrow portrait phone grid and the landscape tablet grid never clobber each other when the
    // user switches shapes (the grids differ in columns and rows). Explicit fields per shape,
    // following the TabletPos*/PhonePos* naming used for the saved window position. Values are
    // the grid cell (-1 = not placed yet). On the first run with these unset, both shapes are
    // seeded from the legacy shared fields above (HomeTileCol/Row, SettingsTileCol/Row,
    // AetherLensTileCol/Row, KupoTileCol/Row, MessagesTileCol/Row) by
    // WardrobeBridge.Security.HomeTileLayout.SeedFromLegacy; see InitApps/SaveAppPositions in
    // TabletPanel for the read/write path.

    /// <summary>Tablet-shape tile cells (column, row); -1 = not placed yet.</summary>
    public int TabletHomeTileCol { get; set; } = -1;
    public int TabletHomeTileRow { get; set; } = -1;
    public int TabletSettingsTileCol { get; set; } = -1;
    public int TabletSettingsTileRow { get; set; } = -1;
    public int TabletAetherLensTileCol { get; set; } = -1;
    public int TabletAetherLensTileRow { get; set; } = -1;
    public int TabletKupoTileCol { get; set; } = -1;
    public int TabletKupoTileRow { get; set; } = -1;
    public int TabletMessagesTileCol { get; set; } = -1;
    public int TabletMessagesTileRow { get; set; } = -1;

    /// <summary>Phone-shape tile cells (column, row); -1 = not placed yet.</summary>
    public int PhoneHomeTileCol { get; set; } = -1;
    public int PhoneHomeTileRow { get; set; } = -1;
    public int PhoneSettingsTileCol { get; set; } = -1;
    public int PhoneSettingsTileRow { get; set; } = -1;
    public int PhoneAetherLensTileCol { get; set; } = -1;
    public int PhoneAetherLensTileRow { get; set; } = -1;
    public int PhoneKupoTileCol { get; set; } = -1;
    public int PhoneKupoTileRow { get; set; } = -1;
    public int PhoneMessagesTileCol { get; set; } = -1;
    public int PhoneMessagesTileRow { get; set; } = -1;

    /// <summary>
    /// Reads the tile cell of one app id in the CURRENT device shape's layout (-1 = not placed
    /// yet). Unknown ids return (-1, -1).
    /// </summary>
    public (int Col, int Row) ShapeTilePos(string appId)
    {
        var phone = Shape == DeviceShape.Phone;
        return appId switch
        {
            "penumbra" => phone ? (PhoneHomeTileCol, PhoneHomeTileRow) : (TabletHomeTileCol, TabletHomeTileRow),
            "settings" => phone ? (PhoneSettingsTileCol, PhoneSettingsTileRow) : (TabletSettingsTileCol, TabletSettingsTileRow),
            "aetherlens" => phone ? (PhoneAetherLensTileCol, PhoneAetherLensTileRow) : (TabletAetherLensTileCol, TabletAetherLensTileRow),
            "kupo" => phone ? (PhoneKupoTileCol, PhoneKupoTileRow) : (TabletKupoTileCol, TabletKupoTileRow),
            "messages" => phone ? (PhoneMessagesTileCol, PhoneMessagesTileRow) : (TabletMessagesTileCol, TabletMessagesTileRow),
            _ => (-1, -1),
        };
    }

    /// <summary>Writes the tile cell of one app id into the CURRENT device shape's layout.</summary>
    public void SetShapeTilePos(string appId, int col, int row)
    {
        var phone = Shape == DeviceShape.Phone;
        switch (appId)
        {
            case "penumbra":
                if (phone) (PhoneHomeTileCol, PhoneHomeTileRow) = (col, row);
                else (TabletHomeTileCol, TabletHomeTileRow) = (col, row);
                break;
            case "settings":
                if (phone) (PhoneSettingsTileCol, PhoneSettingsTileRow) = (col, row);
                else (TabletSettingsTileCol, TabletSettingsTileRow) = (col, row);
                break;
            case "aetherlens":
                if (phone) (PhoneAetherLensTileCol, PhoneAetherLensTileRow) = (col, row);
                else (TabletAetherLensTileCol, TabletAetherLensTileRow) = (col, row);
                break;
            case "kupo":
                if (phone) (PhoneKupoTileCol, PhoneKupoTileRow) = (col, row);
                else (TabletKupoTileCol, TabletKupoTileRow) = (col, row);
                break;
            case "messages":
                if (phone) (PhoneMessagesTileCol, PhoneMessagesTileRow) = (col, row);
                else (TabletMessagesTileCol, TabletMessagesTileRow) = (col, row);
                break;
        }
    }

    /// <summary>
    /// True while any of the per-shape penumbra anchor cells is still unset (the -1 sentinel).
    /// <see cref="SeedShapeTileLayoutFromLegacy"/> uses the same anchors, so once both shapes
    /// have been seeded this is false and the migration never runs again.
    /// </summary>
    public bool ShapeTileLayoutUnset =>
        TabletHomeTileCol < 0 || TabletHomeTileRow < 0 || PhoneHomeTileCol < 0 || PhoneHomeTileRow < 0
        || TabletSettingsTileCol < 0 || TabletSettingsTileRow < 0 || PhoneSettingsTileCol < 0 || PhoneSettingsTileRow < 0
        || TabletAetherLensTileCol < 0 || TabletAetherLensTileRow < 0 || PhoneAetherLensTileCol < 0 || PhoneAetherLensTileRow < 0
        || TabletKupoTileCol < 0 || TabletKupoTileRow < 0 || PhoneKupoTileCol < 0 || PhoneKupoTileRow < 0
        || TabletMessagesTileCol < 0 || TabletMessagesTileRow < 0 || PhoneMessagesTileCol < 0 || PhoneMessagesTileRow < 0;

    /// <summary>
    /// Copies the legacy shared arrangement into BOTH shapes' layouts. Called once when the
    /// per-shape fields are still unset so users who already arranged their tiles keep their
    /// arrangement; from then on the two shapes diverge independently. Safe to call repeatedly
    /// (a no-op once any per-shape field holds a real value).
    /// </summary>
    public void SeedShapeTileLayoutFromLegacy()
    {
        // Only seed shapes whose own penumbra cell (the anchor app) is still unset, so a config
        // that was partly migrated (one shape already arranged) does not lose that arrangement.
        if (TabletHomeTileCol < 0 || TabletHomeTileRow < 0)
        {
            TabletHomeTileCol = HomeTileCol; TabletHomeTileRow = HomeTileRow;
            TabletSettingsTileCol = SettingsTileCol; TabletSettingsTileRow = SettingsTileRow;
            TabletAetherLensTileCol = AetherLensTileCol; TabletAetherLensTileRow = AetherLensTileRow;
            TabletKupoTileCol = KupoTileCol; TabletKupoTileRow = KupoTileRow;
            TabletMessagesTileCol = MessagesTileCol; TabletMessagesTileRow = MessagesTileRow;
        }
        if (PhoneHomeTileCol < 0 || PhoneHomeTileRow < 0)
        {
            PhoneHomeTileCol = HomeTileCol; PhoneHomeTileRow = HomeTileRow;
            PhoneSettingsTileCol = SettingsTileCol; PhoneSettingsTileRow = SettingsTileRow;
            PhoneAetherLensTileCol = AetherLensTileCol; PhoneAetherLensTileRow = AetherLensTileRow;
            PhoneKupoTileCol = KupoTileCol; PhoneKupoTileRow = KupoTileRow;
            PhoneMessagesTileCol = MessagesTileCol; PhoneMessagesTileRow = MessagesTileRow;
        }
    }

    /// <summary>Saved window position per device shape — phone and tablet remember separate
    /// placements so the phone can use its own spot (X &lt; 0 means "not set yet": centered on
    /// first open).</summary>
    public float TabletPosX { get; set; } = -1f;
    public float TabletPosY { get; set; } = -1f;
    public float PhonePosX { get; set; } = -1f;
    public float PhonePosY { get; set; } = -1f;

    /// <summary>Position fields for the CURRENT device shape (shape-aware read/write).</summary>
    public (float X, float Y) ShapePos
    {
        get => Shape == DeviceShape.Phone ? (PhonePosX, PhonePosY) : (TabletPosX, TabletPosY);
        set
        {
            if (Shape == DeviceShape.Phone) (PhonePosX, PhonePosY) = value;
            else (TabletPosX, TabletPosY) = value;
        }
    }

    /// <summary>Absolute path to a background image for the tablet; null/empty = none.</summary>
    public string? TabletWallpaper { get; set; }

    /// <summary>
    /// The bundled Tokyo_Pink wallpaper has been written to the plugin config folder (or the user
    /// has already chosen/cleared a wallpaper) so we only do it once.
    /// </summary>
    public bool TabletWallpaperInitialised { get; set; }

    /// <summary>
    /// The tablet's custom palette pushed from the Wardrobe app's theme picker (hex colours); null =
    /// use the built-in per-app palettes.
    /// </summary>
    public string? TabletThemeBackground { get; set; }
    public string? TabletThemePrimary { get; set; }
    public string? TabletThemeSecondary { get; set; }
    public string? TabletThemeAccent { get; set; }
    public string? TabletThemeText { get; set; }
    /// <summary>Card treatment from the app's theme ("glass" / "liquid" …), drives the tablet's glass cards.</summary>
    public string? TabletThemeCardStyle { get; set; }

    /// <summary>Show the mod settings sheet as tabs (one tab per settings group) instead of a list.</summary>
    public bool TabletModSettingsTabs { get; set; } = true;

    /// <summary>Show the tablet clock in 24-hour format (off = 12-hour with AM/PM).</summary>
    public bool TabletClock24Hour { get; set; } = true;

    /// <summary>The global "Reduced motion" accessibility switch (Settings → Accessibility):
    /// false by default. On, every animation in the tablet, the phone and the floating panels
    /// snaps to its end state instead of easing/sliding/zooming (see Security/ReducedMotionPolicy,
    /// which the shell publishes every frame). Additive optional field for old configs.</summary>
    public bool ReducedMotion { get; set; } = Security.ReducedMotionPolicy.DefaultEnabled;

    /// <summary>The tablet Messenger feature (the Messages app, its home tile, the popped-out
    /// chats and the new-message popup). True by default; the Settings switch is an opt-out that
    /// hides the tile, closes an open Messages screen and stops all message polling/sending.</summary>
    public bool MessagingEnabled { get; set; } = Security.MessagingGate.DefaultEnabled;

    /// <summary>The Messenger new-message popup: true by default; the Settings switch is an
    /// opt-out that silences the popup only. Messenger itself keeps working (no popped-out chat
    /// window opening on an inbound DM while the tablet is closed/minimised, no DM row pushed to
    /// the sidebar while it is open) and the message still lands in the conversation as an
    /// unread badge (see <see cref="Security.MessengerPopups"/>).</summary>
    public bool MessengerPopupsEnabled { get; set; } = Security.MessengerPopups.DefaultEnabled;

    /// <summary>The notifications panel's "Alerts" switch (Security/NotifyAlerts): true by
    /// default. Off silences the chip badge and parks new rows; the panel still opens and the
    /// visible history stays browsable. See also <c>Ui.NotificationsProvider.AlertsEnabled</c>,
    /// which is seeded from this value and written back when the switch flips.</summary>
    public bool NotificationsEnabled { get; set; } = Security.NotifyAlerts.DefaultEnabled;

    /// <summary>The tablet Radio feature: the Settings switch is an opt-out that hides the Radio
    /// home tile, closes an open Radio screen and stops an active stream (see
    /// <see cref="Security.RadioGate"/>). Playback state, volume and tile position persist.</summary>
    public bool RadioEnabled { get; set; } = Security.RadioGate.DefaultEnabled;

    /// <summary>Radio volume 0..1 (clamped on read through <see cref="Security.RadioCore.ClampVolume"/>);
    /// persists across sessions, matching the desktop app's player default.</summary>
    public float RadioVolume { get; set; } = Security.RadioCore.DefaultVolume;

    /// <summary>Device shape of the tablet UI: Tablet (landscape 760×520 base, side nav) or
    /// Phone (portrait 342×612 base, narrow-screen layouts). Persists so the chosen shape
    /// survives reloads; the Size slider scales whichever shape is active.</summary>
    public DeviceShape Shape { get; set; } = DeviceShape.Tablet;

    /// <summary>Tablet size (0.78–1.625, default 1.3 = 100%). Drives the whole tablet: window
    /// size, text, padding and icons all scale with it — independent of the game's UI scale.
    /// 1.3 is the tablet's design size and is displayed as 100% in the settings slider.</summary>
    public float TabletSize { get; set; } = 1.3f;

    /// <summary>The tablet/phone font the user picked in Settings: null/empty = the default Geist
    /// Sans ("geist"), "legacy" = the pre-experiment behaviour (the desktop app's synced font,
    /// else Dalamud's default face + emoji merge). Stored as a family name so more curated
    /// choices can be added later without a migration. Read by TabletFont through
    /// Security.TabletFontPolicy. A pick wins over the app's font sync.</summary>
    public string? TabletFontFamily { get; set; }

    /// <summary>The plugin version whose "what's new" card the user has already seen (normalised
    /// assembly version, e.g. "0.1.58"); null/empty = never acknowledged yet. The card shows on
    /// the first load after an update and writes this on close, so a version only ever pops
    /// once. Null-safe for configs written before this field existed.</summary>
    public string? WhatsNewSeenVersion { get; set; }

    // ---- Runtime media components (Radio screen setup panel) --------------------------------
    // Per-component "Not now": dismissing a row hides it for good until the feature that needs
    // that component is used again (see Security/MediaSetupRules.ShouldShowRow). Additive and
    // default false, so configs written before these fields exist read as "not dismissed" and
    // the first-run panel appears as expected. Radio itself never needs a component — these
    // flags only ever hide the optional setup rows.

    /// <summary>The user dismissed the libmpv video engine row ("Not now").</summary>
    public bool MediaDismissedMpv { get; set; }

    /// <summary>The user dismissed the yt-dlp link resolver row ("Not now").</summary>
    public bool MediaDismissedYtDlp { get; set; }

    /// <summary>The user dismissed the Deno JS runtime row ("Not now").</summary>
    public bool MediaDismissedDeno { get; set; }

    public void Save(IDalamudPluginInterface pi) => pi.SavePluginConfig(this);
}
