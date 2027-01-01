using ChangedItemSlots = WardrobeBridge.Security.ChangedItemSlots;

namespace WardrobeBridge;

/// <summary>
/// The one Item Excel sheet reader the bridge uses: name -> (item id, EquipSlotCategory bytes,
/// ModelMain value). Implemented on <c>IDataManager.Excel</c> by the bridge (both the
/// changed-items route and <see cref="ItemOptionService"/> use it), so the per-route
/// Chromium-free "build the map on every call" code in HttpBridge is replaced by one shared
/// table. Building costs one full sheet pass; the service caches the instance for its
/// lifetime and drops it on /mods/rescan.
/// </summary>
public sealed class ItemSheet : ChangedItemSlots.IItemLookup
{
    /// <summary>The sheet fields a row contributes beyond the slot bytes: ModelMain is the gear
    /// model id (the Item sheet stores it numerically; the gear model file name is
    /// "c&lt;4-digit id&gt;_&lt;slot&gt;.mdl", so 101 -> "c0101"). Null when the sheet has no
    /// model (non-wearable items).</summary>
    public readonly record struct Row(uint ItemId, ChangedItemSlots.EquipSlotBytes? Slots, string? ModelMain);

    private readonly Dictionary<string, Row> _byName;
    private readonly Dictionary<uint, Row> _byId;

    public ItemSheet(IEnumerable<(string Name, uint ItemId, ChangedItemSlots.EquipSlotBytes? Slots, string? ModelMain)> rows)
    {
        _byName = new Dictionary<string, Row>(StringComparer.OrdinalIgnoreCase);
        _byId = new Dictionary<uint, Row>();
        foreach (var (name, itemId, slots, modelMain) in rows)
        {
            if (string.IsNullOrWhiteSpace(name))
                continue;
            var row = new Row(itemId, slots, string.IsNullOrWhiteSpace(modelMain) ? null : modelMain);
            // First match on ambiguity: only insert when the name is still free.
            _byName.TryAdd(name, row);
            _byId.TryAdd(itemId, row);
        }
    }

    /// <summary>Build from the game's Item sheet (current game language). Errors are logged, not thrown:
    /// an unreadable sheet degrades to an empty table (every name resolves to null).</summary>
    public static ItemSheet FromExcel(Dalamud.Plugin.Services.IDataManager dataManager, Dalamud.Plugin.Services.IPluginLog log)
    {
        var rows = new List<(string, uint, ChangedItemSlots.EquipSlotBytes?, string?)>();
        try
        {
            var sheet = dataManager.Excel.GetSheet<Lumina.Excel.Sheets.Item>();
            foreach (var row in sheet)
            {
                var display = row.Name.ExtractText();
                if (string.IsNullOrWhiteSpace(display))
                    continue;
                var slots = SlotsOf(row);
                rows.Add((display, row.RowId, slots, ModelMainOf(row)));
            }
        }
        catch (Exception ex)
        {
            log.Error(ex, "Could not read the Item Excel sheet for changed-item resolution.");
        }
        return new ItemSheet(rows);
    }

    /// <summary>The gear model id of a sheet row as the definition-path stem ("c0101"): the
    /// numeric ModelMain column zero-padded to 4 digits, null when the row has no model.
    /// The wear-slot model can sit in a per-slot column (Head/Body/...) on some rows — those
    /// items are still caught by the definition path's own slot token, so ModelMain is enough
    /// for the identity (a path's token is matched against the item's equip slot separately).</summary>
    private static string? ModelMainOf(Lumina.Excel.Sheets.Item row)
    {
        var id = row.ModelMain;
        if (id == 0)
            return null;
        return "c" + id.ToString("D4");
    }

    private static ChangedItemSlots.EquipSlotBytes? SlotsOf(Lumina.Excel.Sheets.Item row)
    {
        var refCat = row.EquipSlotCategory;
        if (refCat.RowId == 0 || !refCat.IsValid)
            return null;
        var c = refCat.Value;
        return new ChangedItemSlots.EquipSlotBytes(
            c.MainHand, c.OffHand, c.Head, c.Body, c.Gloves, c.Waist, c.Legs, c.Feet,
            c.Ears, c.Neck, c.Wrists, c.FingerL, c.FingerR, c.SoulCrystal);
    }

    public ChangedItemSlots.ItemRecord? FindByName(string name)
        => TryGetByName(name, out var row) ? new ChangedItemSlots.ItemRecord(row.ItemId, row.Slots) : null;

    /// <summary>Full row by display name (case-insensitive), including ModelMain.</summary>
    public bool TryGetByName(string? name, out Row row)
    {
        row = default;
        if (string.IsNullOrWhiteSpace(name))
            return false;
        return _byName.TryGetValue(name.Trim(), out row);
    }

    /// <summary>Full row by sheet row id.</summary>
    public bool TryGetById(uint itemId, out Row row) => _byId.TryGetValue(itemId, out row);
}
