using System.Collections.Concurrent;
using Dalamud.Plugin.Services;
using Penumbra.Api.Enums;
using WardrobeBridge.Security;

namespace WardrobeBridge;

/// <summary>
/// The one place that answers "which option group/option produces the look of this vanilla
/// item, and how do I put that look on the character" for a mod. Both frontends use it:
///   - the desktop app over HTTP (GET /mods/item-options, POST /mods/item-options/apply), and
///   - the in-game phone/tablet mod drawer (Ui/TabletPanel.cs) directly, in-process.
///
/// The mapping (option -> manipulated game files -> (model id, slot token) -> item) is derived
/// from the mod's on-disk Penumbra definition (the same ModMeta parsed record the conflict
/// scan uses) and the Item Excel sheet (ModelMain + EquipSlotCategory). Penumbra's IPC has no
/// per-option ChangedItems: ChangedItems is per mod, keyed by vanilla item NAME.
///
/// Pure core is <see cref="ItemOptions"/> (+ <see cref="ChangedItemSlots"/>); this class does
/// the IO/IPC glue and is the shared service the two routes and the phone call.
///
/// CACHING: the parsed definition is cached by ModMeta (invalidated on file mtime / reload and
/// on /mods/rescan). The Item sheet is static per client; its name -> (item id, slot bytes,
/// ModelMain) table is built once per service lifetime (a build costs one full sheet pass
/// and is reused by every call — the same table the resolve route builds per request would
/// be wasteful on every drawer tick). The derived item map is computed per call from data
/// that Penumbra's IPC may change under us (ChangedItems, selection); it is a handful of
/// dictionary lookups once the definition is parsed.
/// </summary>
public sealed class ItemOptionService
{
    private readonly Penumbra _penumbra;
    private readonly ModMeta _meta;
    private readonly IDataManager _dataManager;
    private readonly IPluginLog _log;

    public ItemOptionService(Penumbra penumbra, ModMeta meta, IDataManager dataManager, IPluginLog log)
    {
        _penumbra = penumbra;
        _meta = meta;
        _dataManager = dataManager;
        _log = log;
    }

    private readonly object _sheetLock = new();
    private ItemSheet? _sheet;

    /// <summary>The Item sheet table (name -> row fields), built once. Rebuild via <see cref="Refresh"/>.</summary>
    private ItemSheet Sheet
    {
        get
        {
            var sheet = _sheet;
            if (sheet is not null)
                return sheet;
            lock (_sheetLock)
            {
                sheet ??= ItemSheet.FromExcel(_dataManager, _log);
                _sheet = sheet;
                return sheet;
            }
        }
    }

    /// <summary>Drop the cached sheet table (call on /mods/rescan, same as ModMeta.ClearCache).</summary>
    public void Refresh()
    {
        lock (_sheetLock)
            _sheet = null;
    }

    /// <summary>
    /// The item -> affecting groups map for a mod directory: the mod's ChangedItem names
    /// resolved through the Item sheet, matched against the definition's option file keys.
    /// Keys are vanilla item names (Penumbra's ChangedItems keys); values list the groups with
    /// their affecting options in definition order. Groups with no option touching the item are
    /// omitted; items with no group are absent (the UI shows the honest "no option data" result).
    /// </summary>
    public Dictionary<string, List<ItemOptions.GroupHit>> Map(string modDirectory)
    {
        var parsed = _meta.Definition(modDirectory);
        if (parsed is null)
            return new(StringComparer.OrdinalIgnoreCase);

        var sheet = Sheet;
        var items = _penumbra.ChangedItems(modDirectory);
        var entries = ChangedItemSlots.Resolve(items, sheet);
        var identities = new List<ItemOptions.ItemIdentity>(entries.Count);
        foreach (var e in entries)
        {
            string? modelId = null;
            string? slotToken = null;
            if (sheet.TryGetByName(e.Name, out var row) && row.Slots is { } bytes)
            {
                slotToken = ItemOptions.SlotTokenForSlot(ChangedItemSlots.SlotFromEquipCategory(bytes));
                if (slotToken is not null)
                    modelId = ItemOptions.ModelIdFromSheet(row.ModelMain);
            }
            identities.Add(new ItemOptions.ItemIdentity(e.Name, modelId, slotToken));
        }
        return ItemOptions.Map(identities, parsed);
    }

    /// <summary>
    /// The full item-options payload for a mod in a collection: per changed item its resolved
    /// (item_id, slot), the affecting groups (with each group's current selection and the
    /// deterministic option an Apply sets), and the mod's enabled state in the collection.
    /// </summary>
    public ItemOptionsPayload Describe(string modDirectory, string modName, Guid collectionId, bool enabled)
    {
        var map = Map(modDirectory);
        var selected = _penumbra.CurrentSettings(collectionId, modDirectory);
        var sheet = Sheet;
        var entries = ChangedItemSlots.Resolve(_penumbra.ChangedItems(modDirectory), sheet);
        var items = new List<ItemOptionsPayload.Item>(entries.Count);
        foreach (var e in entries)
        {
            var groups = new List<ItemOptionsPayload.GroupInfo>();
            if (map.TryGetValue(e.Name, out var hits))
            {
                var plan = ItemOptions.ApplyPlan(map, e.Name);
                foreach (var hit in hits)
                {
                    var current = selected.TryGetValue(hit.Group, out var sel) ? sel.ToArray() : Array.Empty<string>();
                    var chosen = plan.FirstOrDefault(p => p.Group == hit.Group).Option ?? hit.Options[0];
                    groups.Add(new ItemOptionsPayload.GroupInfo(hit.Group, hit.Options, current, chosen));
                }
            }
            items.Add(new ItemOptionsPayload.Item(e.Name, e.ItemId, e.Slot, groups));
        }
        return new ItemOptionsPayload(
            new ItemOptionsPayload.ModRef(modDirectory, modName),
            collectionId,
            enabled,
            items.ToArray());
    }

    /// <summary>
    /// Apply the item's look to the character in the collection: set every affecting group
    /// to the option that produces the item (first affecting option per group, see
    /// <see cref="ItemOptions.ApplyPlan"/>), and enable the mod when it is disabled there.
    /// Returns the plan that was set, the enable step, and whether the mod was enabled before.
    /// </summary>
    public ApplyResult Apply(string modDirectory, Guid collectionId, string itemName, bool wasEnabled)
    {
        var map = Map(modDirectory);
        var plan = ItemOptions.ApplyPlan(map, itemName);
        var applied = new List<ItemOptions.Pair>(plan.Count);

        // No per-option file data touches this item (mod json is a raw folder / only a
        // default_mod.json / the item's gear model is not in any option's file list): the
        // mapping cannot say which option produces the item's look. The honest fallback is to
        // enable the mod (so it applies at all) and report that the selection could not be
        // made — the caller shows the message instead of pretending it worked.
        var hasOptionData = plan.Count > 0;
        foreach (var pair in plan)
        {
            var ec = _penumbra.SetModSetting(collectionId, modDirectory, pair.Group, pair.Option);
            if (ec != PenumbraApiEc.Success && ec != PenumbraApiEc.NothingChanged)
                return new ApplyResult(false, itemName, applied, wasEnabled, wasEnabled, collectionId,
                    $"Penumbra returned {ec} setting {pair.Group} → {pair.Option}.");
            applied.Add(pair);
        }

        // Enable the mod when it is off in the collection so what was just set is what the
        // character wears. Enabling is idempotent: only call when off.
        var enabled = wasEnabled;
        if (!wasEnabled)
        {
            var ec = _penumbra.SetEnabled(collectionId, modDirectory, true);
            if (ec != PenumbraApiEc.Success && ec != PenumbraApiEc.NothingChanged)
                return new ApplyResult(false, itemName, applied, wasEnabled, wasEnabled, collectionId,
                    $"Penumbra returned {ec} enabling the mod.");
            enabled = true;
        }
        return new ApplyResult(hasOptionData, itemName, applied, enabled, wasEnabled, collectionId, null);
    }
}

/// <summary>The GET /mods/item-options payload: mod, resolved collection, enabled state, items.</summary>
public sealed record ItemOptionsPayload(
    ItemOptionsPayload.ModRef Mod,
    Guid Collection,
    bool Enabled,
    ItemOptionsPayload.Item[] Items)
{
    public sealed record ModRef(string Id, string Name);

    public sealed record GroupInfo(string Group, string[] Options, string[] Selected, string DefaultOption);

    public sealed record Item(string Name, uint? ItemId, string? Slot, List<GroupInfo> Groups);
}

/// <summary>The POST /mods/item-options/apply result.</summary>
public sealed record ApplyResult(
    bool Ok,
    string Item,
    List<ItemOptions.Pair> Applied,
    bool Enabled,
    bool WasEnabled,
    Guid Collection,
    string? Error);
