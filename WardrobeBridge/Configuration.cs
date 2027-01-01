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
    /// Home-screen app tile position in grid cells (column, row). -1 = not placed yet (use the
    /// centred default slot).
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

    /// <summary>The tablet Messenger feature (the Messages app, its home tile, the popped-out
    /// chats and the new-message popup). True by default; the Settings switch is an opt-out that
    /// hides the tile, closes an open Messages screen and stops all message polling/sending.</summary>
    public bool MessagingEnabled { get; set; } = Security.MessagingGate.DefaultEnabled;

    /// <summary>Device shape of the tablet UI: Tablet (landscape 760×520 base, side nav) or
    /// Phone (portrait 342×612 base, narrow-screen layouts). Persists so the chosen shape
    /// survives reloads; the Size slider scales whichever shape is active.</summary>
    public DeviceShape Shape { get; set; } = DeviceShape.Tablet;

    /// <summary>Tablet size (0.78–1.625, default 1.3 = 100%). Drives the whole tablet: window
    /// size, text, padding and icons all scale with it — independent of the game's UI scale.
    /// 1.3 is the tablet's design size and is displayed as 100% in the settings slider.</summary>
    public float TabletSize { get; set; } = 1.3f;

    /// <summary>The plugin version whose "what's new" card the user has already seen (normalised
    /// assembly version, e.g. "0.1.58"); null/empty = never acknowledged yet. The card shows on
    /// the first load after an update and writes this on close, so a version only ever pops
    /// once. Null-safe for configs written before this field existed.</summary>
    public string? WhatsNewSeenVersion { get; set; }

    public void Save(IDalamudPluginInterface pi) => pi.SavePluginConfig(this);
}
