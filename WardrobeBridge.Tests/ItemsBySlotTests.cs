using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// Vanilla slot item listing for GET /items/by-slot: slot-name canonicalisation, the
/// EquipSlotCategory column predicate (positive = allowed) and the limit parsing.
/// </summary>
public class ItemsBySlotTests
{
    private static ChangedItemSlots.EquipSlotBytes Only(string slot)
    {
        sbyte f(string name) => slot == name ? (sbyte)1 : (sbyte)0;
        return new ChangedItemSlots.EquipSlotBytes(
            f("MainHand"), f("OffHand"), f("Head"), f("Body"), f("Gloves"), f("Waist"),
            f("Legs"), f("Feet"), f("Ears"), f("Neck"), f("Wrists"), f("FingerL"),
            f("FingerR"), f("SoulCrystal"));
    }

    [Theory]
    [InlineData("MainHand", "MainHand")]
    [InlineData("mainhand", "MainHand")]
    [InlineData("  Body  ", "Body")]
    [InlineData("HANDS", "Hands")]
    [InlineData("Ears", "Ears")]
    [InlineData("Neck", "Neck")]
    [InlineData("Wrists", "Wrists")]
    [InlineData("RFinger", "RFinger")]
    [InlineData("LFinger", "LFinger")]
    [InlineData("RingL", "LFinger")]
    [InlineData("ringr", "RFinger")]
    public void Slot_names_are_canonicalised_case_insensitively_with_ring_aliases(string raw, string expected)
    {
        Assert.Equal(expected, ItemsBySlot.NormalizeSlot(raw));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Waist")]
    [InlineData("SoulCrystal")]
    [InlineData("Back")]
    [InlineData("Ring")]
    [InlineData("Hand")]
    [InlineData("123")]
    public void Unknown_or_non_app_slot_names_are_rejected(string? raw)
    {
        Assert.Null(ItemsBySlot.NormalizeSlot(raw));
    }

    [Fact]
    public void Every_canonical_slot_matches_its_own_positive_column()
    {
        foreach (var slot in ItemsBySlot.Slots)
        {
            var column = slot == "Hands" ? "Gloves"
                : slot == "LFinger" ? "FingerL"
                : slot == "RFinger" ? "FingerR"
                : slot;
            Assert.True(ItemsBySlot.MatchesSlot(slot, Only(column)), $"{slot} should match {column}");
        }
        Assert.True(ItemsBySlot.MatchesSlot("Hands", Only("Gloves")));
        Assert.True(ItemsBySlot.MatchesSlot("LFinger", Only("FingerL")));
        Assert.True(ItemsBySlot.MatchesSlot("RFinger", Only("FingerR")));
    }

    [Fact]
    public void Zero_and_negative_columns_never_match_and_multislot_rows_match_each_slot_they_cover()
    {
        var zero = new ChangedItemSlots.EquipSlotBytes(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        foreach (var slot in ItemsBySlot.Slots)
            Assert.False(ItemsBySlot.MatchesSlot(slot, zero));

        // negative = blocked (e.g. a two-handed weapon blocks the off-hand)
        var blocked = new ChangedItemSlots.EquipSlotBytes(1, -1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        Assert.True(ItemsBySlot.MatchesSlot("MainHand", blocked));
        Assert.False(ItemsBySlot.MatchesSlot("OffHand", blocked));

        // a costume row covering Body + Legs + Feet is listed under all three
        var costume = new ChangedItemSlots.EquipSlotBytes(0, 0, 0, 1, 0, 0, 1, 1, 0, 0, 0, 0, 0, 0);
        Assert.True(ItemsBySlot.MatchesSlot("Body", costume));
        Assert.True(ItemsBySlot.MatchesSlot("Legs", costume));
        Assert.True(ItemsBySlot.MatchesSlot("Feet", costume));
        Assert.False(ItemsBySlot.MatchesSlot("Head", costume));
    }

    [Fact]
    public void Waist_and_soul_crystal_columns_are_not_app_slots()
    {
        var waist = new ChangedItemSlots.EquipSlotBytes(0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0);
        var soul = new ChangedItemSlots.EquipSlotBytes(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1);
        foreach (var slot in ItemsBySlot.Slots)
        {
            Assert.False(ItemsBySlot.MatchesSlot(slot, waist));
            Assert.False(ItemsBySlot.MatchesSlot(slot, soul));
        }
        Assert.False(ItemsBySlot.MatchesSlot("Waist", waist));
        Assert.False(ItemsBySlot.MatchesSlot("SoulCrystal", soul));
        Assert.False(ItemsBySlot.MatchesSlot(null, waist));
    }

    [Theory]
    [InlineData(null, 200)]
    [InlineData("", 200)]
    [InlineData("  ", 200)]
    [InlineData("abc", 200)]
    [InlineData("0", 200)]
    [InlineData("-5", 200)]
    [InlineData("1", 1)]
    [InlineData(" 50 ", 50)]
    [InlineData("500", 500)]
    [InlineData("501", 500)]
    [InlineData("99999999999", 200)]
    public void Limit_parsing_defaults_to_200_and_clamps_to_500(string? raw, int expected)
    {
        Assert.Equal(expected, ItemsBySlot.ParseLimit(raw));
    }

    [Fact]
    public void Defaults_and_caps_are_what_the_contract_says()
    {
        Assert.Equal(200, ItemsBySlot.DefaultLimit);
        Assert.Equal(500, ItemsBySlot.MaxLimit);
        Assert.Equal(12, ItemsBySlot.Slots.Length);
    }
}
