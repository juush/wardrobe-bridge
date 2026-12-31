namespace WardrobeBridge.Security;

/// <summary>
/// Vanilla item listing for one equipment slot (GET /items/by-slot): the outfit modal's
/// "Change item" picker. Pure, offline-testable parts: slot-name mapping to the
/// EquipSlotCategory column predicate and the limit parsing.
///
/// SLOT MAPPING: the app speaks Glamourer slot names (MainHand, OffHand, Head, Body, Hands,
/// Legs, Feet, Ears, Neck, Wrists, RFinger, LFinger — see lib/vanilla-replacements.ts
/// GLAMOURER_SLOTS). Each maps to one per-slot byte column of the game's EquipSlotCategory
/// row (same columns <see cref="ChangedItemSlots"/> reads: positive = the slot is allowed,
/// negative = blocked, 0 = unused). An item is "available for the slot" when that column is
/// positive — the authoritative sheet rule for what can go in that slot (multi-slot costume
/// rows legitimately appear under each slot they cover). Ring names also accept the
/// LFinger/RFinger spellings and RingL/RingR aliases.
/// </summary>
public static class ItemsBySlot
{
    /// <summary>Default page size for GET /items/by-slot when no limit is given.</summary>
    public const int DefaultLimit = 200;

    /// <summary>Hard cap: a larger limit is clamped, never an error.</summary>
    public const int MaxLimit = 500;

    /// <summary>The Glamourer slot names this route understands (same set the app renders).</summary>
    public static readonly string[] Slots =
    {
        "MainHand", "OffHand", "Head", "Body", "Hands", "Legs", "Feet",
        "Ears", "Neck", "Wrists", "RFinger", "LFinger",
    };

    /// <summary>
    /// Canonicalise a requested slot name to a Glamourer slot name, or null when unknown.
    /// Case-insensitive; accepts ring aliases RingL/RingR and the full Glamourer spellings
    /// (LFinger/RFinger). Whitespace is trimmed.
    /// </summary>
    public static string? NormalizeSlot(string? slot)
    {
        if (string.IsNullOrWhiteSpace(slot))
            return null;
        var s = slot.Trim();
        if (s.Equals("RingL", StringComparison.OrdinalIgnoreCase) || s.Equals("LFinger", StringComparison.OrdinalIgnoreCase))
            return "LFinger";
        if (s.Equals("RingR", StringComparison.OrdinalIgnoreCase) || s.Equals("RFinger", StringComparison.OrdinalIgnoreCase))
            return "RFinger";
        foreach (var known in Slots)
            if (s.Equals(known, StringComparison.OrdinalIgnoreCase))
                return known;
        return null;
    }

    /// <summary>
    /// True when an EquipSlotCategory byte tuple allows the item in the given canonical slot:
    /// the slot's column is positive (positive = allowed, negative = blocked, 0 = unused).
    /// Unknown slot -> false. Waist/SoulCrystal columns are not app slots and never match.
    /// </summary>
    public static bool MatchesSlot(string? canonicalSlot, ChangedItemSlots.EquipSlotBytes bytes)
    {
        return canonicalSlot switch
        {
            "MainHand" => bytes.MainHand > 0,
            "OffHand" => bytes.OffHand > 0,
            "Head" => bytes.Head > 0,
            "Body" => bytes.Body > 0,
            "Hands" => bytes.Gloves > 0, // sheet calls the Hands slot "Gloves"
            "Legs" => bytes.Legs > 0,
            "Feet" => bytes.Feet > 0,
            "Ears" => bytes.Ears > 0,
            "Neck" => bytes.Neck > 0,
            "Wrists" => bytes.Wrists > 0,
            "LFinger" => bytes.FingerL > 0,
            "RFinger" => bytes.FingerR > 0,
            _ => false,
        };
    }

    /// <summary>
    /// Parse the optional <c>limit</c> query value: null/blank/not-a-number -> DefaultLimit;
    /// a number below 1 -> DefaultLimit; above MaxLimit -> clamped to MaxLimit. Never throws.
    /// </summary>
    public static int ParseLimit(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return DefaultLimit;
        if (!int.TryParse(raw.Trim(), out var value) || value < 1)
            return DefaultLimit;
        return Math.Min(value, MaxLimit);
    }
}
