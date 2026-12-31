namespace WardrobeBridge.Ui;

/// <summary>One row of the tablet's mod list: everything the Mods screen renders, captured by
/// the bridge's background mods watcher. Immutable and cheap to copy.</summary>
public sealed record TabletModRow(
    string Directory,
    string Name,
    bool Enabled,
    string? Author,
    string? Version,
    string? Folder);

/// <summary>
/// Shared snapshot of the mod list for the tablet's Mods screen. The bridge's watcher loop
/// (background thread, ~2s ticks) publishes a new immutable array only when the mod list or its
/// states changed, so the tablet draw path swaps in a reference and never calls Penumbra IPC or
/// reads meta.json while rendering — the same pattern as ProfileStore / AetherLensFeed. Readers
/// must treat the array as frozen (records are copied out row-by-row, never mutated).
/// </summary>
internal static class TabletModCache
{
    private static TabletModRow[]? _rows;

    /// <summary>The latest published snapshot, or null before the first publish (no data yet).</summary>
    public static TabletModRow[]? Latest
    {
        get { lock (Gate) return _rows; }
    }

    private static readonly object Gate = new();

    /// <summary>Publish a new snapshot. Call only with a fully-built array (never mutate after).</summary>
    public static void Publish(TabletModRow[] rows)
    {
        lock (Gate) _rows = rows;
    }
}
