using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// Reverse lookup for GET /mods/resolve-items: given the worn vanilla item ids, find the
/// enabled mods whose changed items include them. Uses a fake item sheet with real item-name
/// shapes so a regression in the id-intersection or name resolution fails here.
/// </summary>
public class ItemModResolverTests
{
    private sealed class FakeLookup : ChangedItemSlots.IItemLookup
    {
        private readonly Dictionary<string, ChangedItemSlots.ItemRecord> _items;

        public FakeLookup(Dictionary<string, ChangedItemSlots.ItemRecord> items) => _items = items;

        public ChangedItemSlots.ItemRecord? FindByName(string name)
            => _items.TryGetValue(name, out var rec) ? rec : null;
    }

    private static ChangedItemSlots.EquipSlotBytes Bytes(sbyte body = 0) => new(
        0, 0, 0, body, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);

    private static FakeLookup Sheet(params (string Name, uint Id, sbyte Body)[] rows)
    {
        var map = new Dictionary<string, ChangedItemSlots.ItemRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, id, body) in rows)
            map[name] = new ChangedItemSlots.ItemRecord(id, Bytes(body));
        return new FakeLookup(map);
    }

    [Fact]
    public void A_mod_whose_changed_items_name_a_requested_id_is_returned_for_that_id()
    {
        var lookup = Sheet(("Mistwake Halfrobe of Casting", 49403, 1));
        var mods = new[]
        {
            ("Mistwaken", "Mistwaken", "Mistwaken", new[] { "Mistwake Halfrobe of Casting" }),
        };

        var result = ItemModResolver.Resolve(new uint[] { 49403 }, mods, lookup);

        Assert.True(result.ContainsKey("49403"));
        var mod = Assert.Single(result["49403"]);
        Assert.Equal("Mistwaken", mod.Id);
        Assert.Equal("Mistwaken", mod.Name);
        Assert.Equal("Mistwaken", mod.Dir);
    }

    [Fact]
    public void Mods_that_do_not_touch_a_requested_id_are_absent()
    {
        var lookup = Sheet(("Mistwake Halfrobe of Casting", 49403, 1), ("Other Robe", 50000, 1));
        var mods = new[]
        {
            ("other-mod", "Other Mod", "other-mod", new[] { "Other Robe" }),
        };

        var result = ItemModResolver.Resolve(new uint[] { 49403 }, mods, lookup);

        Assert.False(result.ContainsKey("49403"));
    }

    [Fact]
    public void One_mod_touching_several_requested_ids_appears_under_each()
    {
        var lookup = Sheet(("Mistwake Halfrobe of Casting", 49403, 1), ("Mistwake Halfrobe of Healing", 49398, 1));
        var mods = new[]
        {
            ("mashup", "Mashup", "mashup", new[] { "Mistwake Halfrobe of Casting", "Mistwake Halfrobe of Healing" }),
        };

        var result = ItemModResolver.Resolve(new uint[] { 49403, 49398 }, mods, lookup);

        Assert.Single(result["49403"]);
        Assert.Single(result["49398"]);
        Assert.Equal("mashup", result["49403"][0].Id);
    }

    [Fact]
    public void Two_mods_touching_the_same_id_both_appear_in_mod_order()
    {
        var lookup = Sheet(("Mistwake Halfrobe of Casting", 49403, 1));
        var mods = new[]
        {
            ("alpha", "Alpha", "alpha", new[] { "Mistwake Halfrobe of Casting" }),
            ("beta", "Beta", "beta", new[] { "Mistwake Halfrobe of Casting" }),
        };

        var result = ItemModResolver.Resolve(new uint[] { 49403 }, mods, lookup);

        Assert.Equal(new[] { "alpha", "beta" }, result["49403"].Select(m => m.Id).ToArray());
    }

    [Fact]
    public void A_mod_with_a_name_that_is_not_an_item_never_matches()
    {
        var lookup = Sheet(("Mistwake Halfrobe of Casting", 49403, 1));
        var mods = new[]
        {
            ("vfx", "Vfx Mod", "vfx", new[] { "Vfx" }),
        };

        var result = ItemModResolver.Resolve(new uint[] { 49403 }, mods, lookup);

        Assert.Empty(result);
    }

    [Fact]
    public void A_matched_mod_carries_its_full_resolved_entries_for_the_app_prefill_rule()
    {
        // The mod touches two slots: the app's unambiguous-slot rule rejects it, so the entries
        // list must contain both entries (not just the matched one).
        var lookup = Sheet(("Mistwake Halfrobe of Casting", 49403, 1), ("Other Head", 49387, 0));
        var mods = new[]
        {
            ("multi", "Multi", "multi", new[] { "Mistwake Halfrobe of Casting", "Other Head" }),
        };

        var result = ItemModResolver.Resolve(new uint[] { 49403 }, mods, lookup);

        var mod = Assert.Single(result["49403"]);
        Assert.Equal(2, mod.Entries.Count);
        Assert.Contains(mod.Entries, e => e.ItemId == 49403);
        Assert.Contains(mod.Entries, e => e.ItemId == 49387);
    }

    [Fact]
    public void An_empty_wanted_set_returns_nothing_without_touching_the_mods()
    {
        var lookup = Sheet(("Mistwake Halfrobe of Casting", 49403, 1));
        var mods = new[]
        {
            ("m", "M", "m", new[] { "Mistwake Halfrobe of Casting" }),
        };

        var result = ItemModResolver.Resolve(Array.Empty<uint>(), mods, lookup);

        Assert.Empty(result);
    }
}
