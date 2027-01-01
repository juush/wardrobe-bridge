using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// The item->option mapping behind the "Changed Items" tab: option -> manipulated game files
/// -> gear (model id, slot token) -> item, then item -> affecting (group, option) pairs and
/// the deterministic apply plan. Penumbra's IPC has no per-option ChangedItems, so this is
/// derived from the mod's on-disk definition (ModDefinitions.Parsed) plus the Item sheet's
/// ModelMain + EquipSlotCategory (the identities are passed in by the caller).
/// </summary>
public class ItemOptionsTests
{
    private static ItemOptions.ItemIdentity Item(string name, string? model, string? slot)
        => new(name, model, slot);

    private static ModDefinitions.Parsed Def(params (string Group, (string Option, string[] Files)[] Options)[] groups)
    {
        var dict = new Dictionary<string, Dictionary<string, string[]>>(StringComparer.Ordinal);
        foreach (var (group, options) in groups)
        {
            var opts = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
            foreach (var (option, files) in options)
                opts[option] = files;
            dict[group] = opts;
        }
        return new ModDefinitions.Parsed(Array.Empty<string>(), dict);
    }

    [Fact]
    public void Identity_from_a_gear_model_path()
    {
        Assert.True(ItemOptions.TryIdentityFromPath("chara/equipment/e6001/model/c0101_top.mdl", out var id, out var slot));
        Assert.Equal("0101", id);
        Assert.Equal("top", slot);

        // Backslashes and upper case are normalised.
        Assert.True(ItemOptions.TryIdentityFromPath(@"Chara\Equipment\E6001\Model\C0101_TOP.MDL", out id, out slot));
        Assert.Equal("0101", id);
        Assert.Equal("top", slot);
    }

    [Fact]
    public void Non_model_paths_are_not_identities()
    {
        Assert.False(ItemOptions.TryIdentityFromPath("chara/equipment/e6001/texture/c0101_top_d.tex", out _, out _));
        Assert.False(ItemOptions.TryIdentityFromPath("chara/equipment/e6001/model/c0101_top.mtrl", out _, out _));
        Assert.False(ItemOptions.TryIdentityFromPath("vfx/common/eff/c0101_top.avfx", out _, out _));
        Assert.False(ItemOptions.TryIdentityFromPath("ui/icon/040000/040925.tex", out _, out _));
        Assert.False(ItemOptions.TryIdentityFromPath(null, out _, out _));
        Assert.False(ItemOptions.TryIdentityFromPath("", out _, out _));
        Assert.False(ItemOptions.TryIdentityFromPath("chara/model/c_top.mdl", out _, out _));
    }

    [Fact]
    public void Sheet_model_id_and_slot_token()
    {
        Assert.Equal("0101", ItemOptions.ModelIdFromSheet("c0101"));
        Assert.Equal("0101", ItemOptions.ModelIdFromSheet("0101"));
        Assert.Equal("6201", ItemOptions.ModelIdFromSheet("C6201"));
        Assert.Null(ItemOptions.ModelIdFromSheet(null));
        Assert.Null(ItemOptions.ModelIdFromSheet(""));
        Assert.Null(ItemOptions.ModelIdFromSheet("abc"));

        Assert.Equal("top", ItemOptions.SlotTokenForSlot("Body"));
        Assert.Equal("dwn", ItemOptions.SlotTokenForSlot("Legs"));
        Assert.Equal("sho", ItemOptions.SlotTokenForSlot("Feet"));
        Assert.Equal("glv", ItemOptions.SlotTokenForSlot("Hands"));
        Assert.Equal("met", ItemOptions.SlotTokenForSlot("Head"));
        Assert.Equal("wpn", ItemOptions.SlotTokenForSlot("MainHand"));
        Assert.Equal("wpn", ItemOptions.SlotTokenForSlot("OffHand"));
        Assert.Null(ItemOptions.SlotTokenForSlot(null));
        Assert.Null(ItemOptions.SlotTokenForSlot("Necklace")); // not a Glamourer slot name
    }

    [Fact]
    public void Map_pairs_an_item_with_the_group_and_option_that_manipulates_its_model()
    {
        var def = Def(
            ("Top Variant", new[]
            {
                ("Gentlebean Parka", new[] { "chara/equipment/e6001/model/c0101_top.mdl", "chara/equipment/e6001/texture/c0101_top_d.tex" }),
                ("Other Tunic", new[] { "chara/equipment/e6001/model/c0102_top.mdl" }),
            }));
        var map = ItemOptions.Map(new[] { Item("Gentlebean Parka", "0101", "top"), Item("Other Tunic", "0102", "top") }, def);

        Assert.Equal(2, map.Count);
        Assert.Equal(new[] { "Top Variant" }, map["Gentlebean Parka"].Select(g => g.Group));
        Assert.Equal(new[] { "Gentlebean Parka" }, map["Gentlebean Parka"][0].Options);
        Assert.Equal(new[] { "Other Tunic" }, map["Other Tunic"][0].Options);
    }

    [Fact]
    public void An_item_affected_by_several_groups_lists_them_all_with_their_options()
    {
        var def = Def(
            ("Color", new[]
            {
                ("Red", new[] { "chara/equipment/e6001/model/c0101_top.mdl" }),
                ("Blue", new[] { "chara/equipment/e6001/model/c0101_top.mdl" }),
            }),
            ("Detail", new[]
            {
                ("Plain", new[] { "chara/equipment/e6001/model/c0101_top.mdl" }),
                ("Ribbon", new[] { "chara/equipment/e6001/model/c0101_top.mdl" }),
            }));
        var map = ItemOptions.Map(new[] { Item("Gentlebean Parka", "0101", "top") }, def);

        Assert.Equal(2, map["Gentlebean Parka"].Count);
        Assert.Equal("Color", map["Gentlebean Parka"][0].Group);
        Assert.Equal(new[] { "Red", "Blue" }, map["Gentlebean Parka"][0].Options);
        Assert.Equal("Detail", map["Gentlebean Parka"][1].Group);
        Assert.Equal(new[] { "Plain", "Ribbon" }, map["Gentlebean Parka"][1].Options);
    }

    [Fact]
    public void One_group_with_options_for_different_items_only_lists_this_items_option()
    {
        var def = Def(
            ("Variants", new[]
            {
                ("Gentlebean Parka", new[] { "chara/equipment/e6001/model/c0101_top.mdl" }),
                ("Other Tunic", new[] { "chara/equipment/e6001/model/c0102_top.mdl" }),
            }));
        var map = ItemOptions.Map(new[] { Item("Gentlebean Parka", "0101", "top") }, def);

        Assert.Single(map["Gentlebean Parka"]);
        Assert.Equal(new[] { "Gentlebean Parka" }, map["Gentlebean Parka"][0].Options);
    }

    [Fact]
    public void Items_without_gear_identity_are_not_mapped_and_neither_are_non_item_names()
    {
        var def = Def(("Color", new[] { ("Red", new[] { "chara/equipment/e6001/model/c0101_top.mdl" }) }));
        // "Vfx" is not an item; an item with no model (non-wearable) has null model/slot.
        var map = ItemOptions.Map(new[]
        {
            Item("Vfx", null, null),
            Item("Some Emote", null, null),
            Item("Gentlebean Parka", "0101", "top"),
        }, def);

        Assert.False(map.ContainsKey("Vfx"));
        Assert.False(map.ContainsKey("Some Emote"));
        Assert.True(map.ContainsKey("Gentlebean Parka"));
    }

    [Fact]
    public void Apply_plan_picks_the_first_affecting_option_per_group_in_group_order()
    {
        var def = Def(
            ("Color", new[]
            {
                ("Red", new[] { "chara/equipment/e6001/model/c0101_top.mdl" }),
                ("Blue", new[] { "chara/equipment/e6001/model/c0101_top.mdl" }),
            }),
            ("Detail", new[]
            {
                ("Ribbon", new[] { "chara/equipment/e6001/model/c0101_top.mdl" }),
            }));
        var map = ItemOptions.Map(new[] { Item("Gentlebean Parka", "0101", "top") }, def);
        var plan = ItemOptions.ApplyPlan(map, "Gentlebean Parka");

        Assert.Equal(2, plan.Count);
        Assert.Equal(new ItemOptions.Pair("Color", "Red"), plan[0]);
        Assert.Equal(new ItemOptions.Pair("Detail", "Ribbon"), plan[1]);
    }

    [Fact]
    public void Apply_plan_for_an_unknown_or_unaffected_item_is_empty()
    {
        var def = Def(("Color", new[] { ("Red", new[] { "chara/equipment/e6001/model/c0101_top.mdl" }) }));
        var map = ItemOptions.Map(new[] { Item("Gentlebean Parka", "0101", "top") }, def);

        Assert.Empty(ItemOptions.ApplyPlan(map, "Unknown Thing"));
        Assert.Empty(ItemOptions.ApplyPlan(map, ""));
        Assert.Empty(ItemOptions.ApplyPlan(map, null));
        Assert.Empty(ItemOptions.ApplyPlan(new Dictionary<string, List<ItemOptions.GroupHit>>(), "Gentlebean Parka"));
    }

    [Fact]
    public void Map_is_case_insensitive_on_the_item_name_and_keeps_first_duplicate()
    {
        var def = Def(("Color", new[] { ("Red", new[] { "chara/equipment/e6001/model/c0101_top.mdl" }) }));
        var map = ItemOptions.Map(new[]
        {
            Item("gentlebean parka", "0101", "top"),
            Item("GENTLEBEAN PARKA", "0101", "top"),
        }, def);

        Assert.Single(map);
        Assert.Equal(1, map["Gentlebean Parka"].Count);
    }
}
