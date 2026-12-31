namespace WardrobeBridge.Security;

/// <summary>
/// Resolution of Penumbra changed-item entries into vanilla item details for the outfit
/// builder's "Replaces" picker.
///
/// WHY THIS IS NAME-BASED: Penumbra's <c>IPenumbraApi.ChangedItems</c> is keyed by the VANILLA
/// ITEM NAME the mod replaces (e.g. "Gentlebean Parka"), not by a game path. An earlier version
/// of this route assumed asset paths ("chara/equipment/e6001/...") and therefore matched
/// nothing — every mod came back with an empty list. The entries are now matched against the
/// Item Excel sheet (see <see cref="IItemLookup"/>), case-insensitively, first row wins.
///
/// SLOT DECISION: the equip slot comes from the item's <c>EquipSlotCategory</c> row (the
/// authoritative sheet column, not a guessed model-id range). Each per-slot column is an sbyte:
/// positive = that slot is allowed, negative = blocked, zero = unused (same rule AllaganLib's
/// EquipSlotCategoryRow uses). A slot is reported ONLY when exactly one Glamourer slot is
/// positively named: rings (FingerL + FingerR) and combined costume rows (Body + Legs + Feet...)
/// are inherently multi-slot and come back as null rather than a guess. Waist and SoulCrystal
/// are ignored (Waist is not a Glamourer slot; SoulCrystal is a weaponstat holder, not gear).
///
/// This class is pure and unit-testable: <see cref="IItemLookup"/> abstracts the sheet so the
/// tests use a fake with real name shapes, and the bridge passes a lookup backed by
/// <c>IDataManager.Excel</c>.
/// </summary>
public static class ChangedItemSlots
{
    /// <summary>The <c>EquipSlotCategory</c> per-slot bytes as read from the Item sheet row.</summary>
    public readonly record struct EquipSlotBytes(
        sbyte MainHand,
        sbyte OffHand,
        sbyte Head,
        sbyte Body,
        sbyte Gloves,
        sbyte Waist,
        sbyte Legs,
        sbyte Feet,
        sbyte Ears,
        sbyte Neck,
        sbyte Wrists,
        sbyte FingerL,
        sbyte FingerR,
        sbyte SoulCrystal);

    /// <summary>The item sheet row data this resolver needs: the numeric id, the equip slot bytes and the row id of the equip slot category (for the null/empty case).</summary>
    public readonly record struct ItemRecord(uint ItemId, EquipSlotBytes? Slots);

    /// <summary>
    /// Where items come from. Production wraps <c>IDataManager.Excel</c> (see <c>ExcelItemLookup</c>
    /// in HttpBridge.cs); tests supply a fake. Case-insensitive on the item name; return null when
    /// the name is not an item.
    /// </summary>
    public interface IItemLookup
    {
        /// <summary>Look up an item by its display name (case-insensitive). Null when no item has that name.</summary>
        ItemRecord? FindByName(string name);
    }

    /// <summary>One resolved entry of the changed-items response.</summary>
    public readonly record struct Entry(string Name, uint? ItemId, string? Slot);

    /// <summary>
    /// Map one equip-slot-category byte tuple to a single Glamourer slot, or null when the item
    /// is multi-slot or not wearable. Only the columns that correspond to Glamourer's 12 slots
    /// are considered; a slot is claimed only when it is the ONLY positive one (positive =
    /// allowed, negative = blocked, 0 = unused).
    /// </summary>
    public static string? SlotFromEquipCategory(EquipSlotBytes s)
    {
        var hits = new List<string>(2);
        if (s.MainHand > 0) hits.Add("MainHand");
        if (s.OffHand > 0) hits.Add("OffHand");
        if (s.Head > 0) hits.Add("Head");
        if (s.Body > 0) hits.Add("Body");
        if (s.Gloves > 0) hits.Add("Hands");
        if (s.Legs > 0) hits.Add("Legs");
        if (s.Feet > 0) hits.Add("Feet");
        if (s.Ears > 0) hits.Add("Ears");
        if (s.Neck > 0) hits.Add("Neck");
        if (s.Wrists > 0) hits.Add("Wrists");
        if (s.FingerL > 0) hits.Add("LFinger");
        if (s.FingerR > 0) hits.Add("RFinger");
        return hits.Count == 1 ? hits[0] : null;
    }

    /// <summary>
    /// Resolve the raw names Penumbra reports (its ChangedItems keys) into entries: the item id
    /// and single Glamourer slot when the Item sheet knows the name, null item id when it does
    /// not (e.g. "Vfx" is not an item name). Names are de-duplicated case-insensitively (first
    /// occurrence wins) and resolve case-insensitively against the lookup.
    /// </summary>
    public static List<Entry> Resolve(IEnumerable<string> names, IItemLookup lookup)
    {
        var result = new List<Entry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in names)
        {
            var name = raw?.Trim();
            if (string.IsNullOrEmpty(name))
                continue;
            if (!seen.Add(name))
                continue;

            var record = lookup.FindByName(name);
            if (record is not { } rec)
            {
                result.Add(new Entry(name, null, null));
                continue;
            }

            var slot = rec.Slots is { } bytes ? SlotFromEquipCategory(bytes) : null;
            result.Add(new Entry(name, rec.ItemId, slot));
        }
        return result;
    }

    /// <summary>
    /// The Glamourer slot map for the route response: slot -> item id strings (sorted). Only
    /// entries that resolved to a single slot are included; multi-slot and unknown names are
    /// omitted (they remain in the entries list with their null fields).
    /// </summary>
    public static Dictionary<string, List<string>> SlotsByItemId(IEnumerable<Entry> entries)
    {
        var map = new Dictionary<string, SortedSet<uint>>(StringComparer.Ordinal);
        foreach (var e in entries)
        {
            if (e.Slot is not { } slot || e.ItemId is not { } id)
                continue;
            if (!map.TryGetValue(slot, out var set))
            {
                set = new SortedSet<uint>();
                map[slot] = set;
            }
            set.Add(id);
        }
        return map.ToDictionary(
            kv => kv.Key,
            kv => kv.Value.Select(id => id.ToString()).ToList(),
            StringComparer.Ordinal);
    }
}
