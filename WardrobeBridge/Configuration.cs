using Dalamud.Configuration;
using Dalamud.Plugin;

namespace WardrobeBridge;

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

    /// <summary>Saved tablet window position; X &lt; 0 means "not set yet" (centered on first open).</summary>
    public float TabletPosX { get; set; } = -1f;
    public float TabletPosY { get; set; } = -1f;

    /// <summary>Absolute path to a background image for the tablet; null/empty = none.</summary>
    public string? TabletWallpaper { get; set; }

    /// <summary>
    /// The bundled Tokyo_Pink wallpaper has been written to the plugin config folder (or the user
    /// has already chosen/cleared a wallpaper) so we only do it once.
    /// </summary>
    public bool TabletWallpaperInitialised { get; set; }

    public void Save(IDalamudPluginInterface pi) => pi.SavePluginConfig(this);
}
