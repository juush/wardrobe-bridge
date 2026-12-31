using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// Resolution for GET /mods/changed-items. Penumbra's ChangedItems is keyed by VANILLA ITEM
/// NAME (e.g. "Gentlebean Parka"), not by a game path: these tests use a fake item lookup with
/// real item-name shapes and EquipSlotCategory byte tuples, so a regression in name matching or
/// slot attribution fails here instead of making the outfit builder offer the wrong vanilla item.
/// </summary>
public class ChangedItemSlotsTests
{
    /// <summary>A fake Item sheet: name -> (item id, equip slot category bytes).</summary>
    private sealed class FakeLookup : ChangedItemSlots.IItemLookup
    {
        private readonly Dictionary<string, ChangedItemSlots.ItemRecord> _items;

        public FakeLookup(Dictionary<string, ChangedItemSlots.ItemRecord> items) => _items = items;

        public ChangedItemSlots.ItemRecord? FindByName(string name)
            => _items.TryGetValue(name, out var rec) ? rec : null;
    }

    private static ChangedItemSlots.EquipSlotBytes Bytes(
        sbyte mainHand = 0, sbyte offHand = 0, sbyte head = 0, sbyte body = 0, sbyte gloves = 0,
        sbyte waist = 0, sbyte legs = 0, sbyte feet = 0, sbyte ears = 0, sbyte neck = 0,
        sbyte wrists = 0, sbyte fingerL = 0, sbyte fingerR = 0, sbyte soulCrystal = 0)
        => new(mainHand, offHand, head, body, gloves, waist, legs, feet, ears, neck, wrists, fingerL, fingerR, soulCrystal);

    private static FakeLookup Sheet(params (string Name, uint Id, ChangedItemSlots.EquipSlotBytes Bytes)[] rows)
    {
        var map = new Dictionary<string, ChangedItemSlots.ItemRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, id, bytes) in rows)
            map[name] = new ChangedItemSlots.ItemRecord(id, bytes);
        return new FakeLookup(map);
    }

    // ---- slot mapping from EquipSlotCategory bytes -------------------------------------------

    [Fact]
    public void Single_slot_equipment_categories_map_to_the_glamourer_slot_name()
    {
        Assert.Equal("Head", ChangedItemSlots.SlotFromEquipCategory(Bytes(head: 1, body: -1, gloves: -1, legs: -1, feet: -1)));
        Assert.Equal("Body", ChangedItemSlots.SlotFromEquipCategory(Bytes(head: -1, body: 1, gloves: -1, legs: -1, feet: -1)));
        Assert.Equal("Hands", ChangedItemSlots.SlotFromEquipCategory(Bytes(gloves: 1))); // sheet calls it Gloves
        Assert.Equal("Legs", ChangedItemSlots.SlotFromEquipCategory(Bytes(legs: 1)));
        Assert.Equal("Feet", ChangedItemSlots.SlotFromEquipCategory(Bytes(feet: 1)));
        Assert.Equal("Ears", ChangedItemSlots.SlotFromEquipCategory(Bytes(ears: 1)));
        Assert.Equal("Neck", ChangedItemSlots.SlotFromEquipCategory(Bytes(neck: 1)));
        Assert.Equal("Wrists", ChangedItemSlots.SlotFromEquipCategory(Bytes(wrists: 1)));
        Assert.Equal("MainHand", ChangedItemSlots.SlotFromEquipCategory(Bytes(mainHand: 1)));
        Assert.Equal("OffHand", ChangedItemSlots.SlotFromEquipCategory(Bytes(offHand: 1)));
    }

    [Fact]
    public void Finger_bytes_map_to_LFinger_and_RFinger()
    {
        // A ring the sheet marks usable on only one hand is attributed; both hands is ambiguous.
        Assert.Equal("LFinger", ChangedItemSlots.SlotFromEquipCategory(Bytes(fingerL: 1, fingerR: -1)));
        Assert.Equal("RFinger", ChangedItemSlots.SlotFromEquipCategory(Bytes(fingerL: -1, fingerR: 1)));
        Assert.Null(ChangedItemSlots.SlotFromEquipCategory(Bytes(fingerL: 1, fingerR: 1)));
    }

    [Fact]
    public void Multi_slot_costume_rows_and_blocked_slots_are_not_attributed()
    {
        // Combined costume items (body + legs + feet allowed) are inherently multi-slot.
        Assert.Null(ChangedItemSlots.SlotFromEquipCategory(Bytes(body: 1, legs: 1, feet: 1)));
        // Everything blocked or unused -> nothing claimed.
        Assert.Null(ChangedItemSlots.SlotFromEquipCategory(Bytes(head: -1, body: -1)));
        Assert.Null(ChangedItemSlots.SlotFromEquipCategory(Bytes()));
    }

    [Fact]
    public void Waist_and_soul_crystal_columns_are_ignored()
    {
        // Waist is not a Glamourer slot; SoulCrystal is a weaponstat holder, not gear.
        Assert.Null(ChangedItemSlots.SlotFromEquipCategory(Bytes(waist: 1)));
        Assert.Null(ChangedItemSlots.SlotFromEquipCategory(Bytes(soulCrystal: 1)));
    }

    // ---- name resolution ---------------------------------------------------------------------

    [Fact]
    public void Real_item_names_resolve_to_item_id_and_single_slot()
    {
        var lookup = Sheet(
            ("Gentlebean Parka", 49403, Bytes(body: 1, head: -1, gloves: -1, legs: -1, feet: -1)),
            ("Gentlebean Shoes", 49387, Bytes(feet: 1)),
            ("Gentlebean Bottoms", 49401, Bytes(legs: 1))
        );
        var entries = ChangedItemSlots.Resolve(new[] { "Gentlebean Parka", "Gentlebean Shoes" }, lookup);
        Assert.Equal(2, entries.Count);
        Assert.Equal(new ChangedItemSlots.Entry("Gentlebean Parka", 49403, "Body"), entries[0]);
        Assert.Equal(new ChangedItemSlots.Entry("Gentlebean Shoes", 49387, "Feet"), entries[1]);
    }

    [Fact]
    public void Name_matching_is_case_insensitive()
    {
        var lookup = Sheet(("Gentlebean Parka", 49403, Bytes(body: 1)));
        var entries = ChangedItemSlots.Resolve(new[] { "gentlebean parka" }, lookup);
        Assert.Equal(new ChangedItemSlots.Entry("gentlebean parka", 49403, "Body"), entries[0]);
    }

    [Fact]
    public void Unknown_names_keep_the_raw_name_with_null_item_id()
    {
        // "Vfx" is a real key from a live mod (Astral Dote) and is not an item name.
        var lookup = Sheet(("Gentlebean Parka", 49403, Bytes(body: 1)));
        var entries = ChangedItemSlots.Resolve(new[] { "Vfx", "Gentlebean Parka" }, lookup);
        Assert.Equal(new ChangedItemSlots.Entry("Vfx", null, null), entries[0]);
        Assert.Equal(new ChangedItemSlots.Entry("Gentlebean Parka", 49403, "Body"), entries[1]);
    }

    [Fact]
    public void Multi_slot_items_resolve_to_null_slot_but_keep_the_item_id()
    {
        var lookup = Sheet(("Peach Blossom Choker", 50123, Bytes(neck: 1, ears: 1)));
        var entries = ChangedItemSlots.Resolve(new[] { "Peach Blossom Choker" }, lookup);
        Assert.Equal(new ChangedItemSlots.Entry("Peach Blossom Choker", 50123, null), entries[0]);
    }

    [Fact]
    public void Duplicate_names_collapse_case_insensitively_first_wins()
    {
        var lookup = Sheet(("Gentlebean Parka", 49403, Bytes(body: 1)));
        var entries = ChangedItemSlots.Resolve(new[] { "Gentlebean Parka", "gentlebean parka", "Gentlebean Parka" }, lookup);
        Assert.Single(entries);
    }

    [Fact]
    public void Blank_names_are_skipped()
    {
        var lookup = Sheet(("Gentlebean Parka", 49403, Bytes(body: 1)));
        var entries = ChangedItemSlots.Resolve(new[] { "", "  ", "Gentlebean Parka" }, lookup);
        Assert.Single(entries);
    }

    // ---- slots map ---------------------------------------------------------------------------

    [Fact]
    public void Slots_by_item_id_groups_only_unambiguous_entries()
    {
        var entries = new[]
        {
            new ChangedItemSlots.Entry("Gentlebean Parka", 49403, "Body"),
            new ChangedItemSlots.Entry("Gentlebean Bottoms", 49401, "Legs"),
            new ChangedItemSlots.Entry("Gentlebean Shoes", 49387, "Feet"),
            new ChangedItemSlots.Entry("Peach Blossom Choker", 50123, null), // multi-slot: omitted
            new ChangedItemSlots.Entry("Vfx", null, null),                   // unknown: omitted
        };
        var slots = ChangedItemSlots.SlotsByItemId(entries);
        Assert.Equal(new[] { "Body", "Feet", "Legs" }, slots.Keys.OrderBy(k => k, StringComparer.Ordinal));
        Assert.Equal(new[] { "49403" }, slots["Body"]);
        Assert.Equal(new[] { "49387" }, slots["Feet"]);
        Assert.Equal(new[] { "49401" }, slots["Legs"]);
    }

    [Fact]
    public void Two_entries_in_the_same_slot_are_both_listed_sorted()
    {
        var entries = new[]
        {
            new ChangedItemSlots.Entry("A", 20, "Body"),
            new ChangedItemSlots.Entry("B", 10, "Body"),
        };
        var slots = ChangedItemSlots.SlotsByItemId(entries);
        Assert.Equal(new[] { "10", "20" }, slots["Body"]);
    }
}
