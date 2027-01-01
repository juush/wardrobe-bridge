namespace WardrobeBridge.Security;

/// <summary>
/// Per-item option mapping for the mod detail card's "Changed Items" tab: given the vanilla
/// items a mod changes and the mod's on-disk definition (group -> option -> manipulated game
/// files, parsed by <see cref="ModDefinitions"/>), derive which (group, option) pairs affect
/// each vanilla item, and the apply plan that puts the item's look on the character.
///
/// WHY GAME FILES: Penumbra's ChangedItems is keyed by vanilla ITEM NAME for the mod as a
/// whole — the IPC has no per-option breakdown. Penumbra's own definition JSONs do: every
/// option lists the game files it redirects (e.g. "chara/equipment/e6001/model/c0101_top.mdl"),
/// and a vanilla item maps to its gear model through the Item sheet: its <c>ModelMain</c>
/// value (the "c&lt;model&gt;" id in the model file name) plus its slot. So the chain is
///   option -> file keys -> (model id, slot token) -> item (sheet ModelMain + EquipSlotCategory).
///
/// This class is pure and unit-testable: <see cref="ItemIdentity"/> is built by the caller
/// (HttpBridge's ExcelItemLookup reads the Item sheet's ModelMain + EquipSlotCategory bytes;
/// tests supply identities directly), and the definition is the same
/// <see cref="ModDefinitions.Parsed"/> the conflict scan uses. The bridge only does the IO.
/// </summary>
public static class ItemOptions
{
    /// <summary>
    /// One group that touches an item, with the option names whose files affect it, in
    /// definition order (the first is the deterministic choice — see <see cref="ApplyPlan"/>).
    /// </summary>
    public readonly record struct GroupHit(string Group, string[] Options);

    /// <summary>
    /// The gear identity of a vanilla item for path matching: <paramref name="ModelId"/> is the
    /// 4-digit model number in a gear model file name ("c0101_top.mdl" -> "0101"; from the Item
    /// sheet's ModelMain value, "c0101" -> "0101"), <paramref name="Slot"/> is the file-type
    /// token ("top", "dwn", "sho", "glv", "met", "leg", "feet", "wpn", "ear", "nek", "wrs",
    /// "rir", "ril"). A null ModelId or Slot means the item cannot be matched by path (not
    /// wearable / multi-slot — never a false positive).
    /// </summary>
    public readonly record struct ItemIdentity(string Name, string? ModelId, string? Slot);

    /// <summary>One (group, option) pair the apply flow sets.</summary>
    public readonly record struct Pair(string Group, string Option);

    /// <summary>
    /// Extract the gear identity from a game path: the "c&lt;digits&gt;_&lt;token&gt;.mdl" model
    /// file name. Returns false for paths that are not gear model files (textures, materials,
    /// VFX, UI — they cannot identify an item on their own; textures ride along with the model
    /// in the same option, so the model check already covers them). Paths are matched
    /// case-insensitively and with either separator.
    /// </summary>
    public static bool TryIdentityFromPath(string? gamePath, out string modelId, out string slot)
    {
        modelId = string.Empty;
        slot = string.Empty;
        if (string.IsNullOrWhiteSpace(gamePath))
            return false;
        var p = gamePath.Replace('\\', '/').Trim().ToLowerInvariant();
        var slash = p.LastIndexOf('/');
        var file = slash >= 0 ? p[(slash + 1)..] : p;
        if (!file.EndsWith(".mdl", StringComparison.Ordinal))
            return false;
        if (file.Length <= 4 || file[0] != 'c')
            return false;
        var us = file.IndexOf('_');
        if (us <= 1)
            return false;
        var digits = file[1..us];
        if (digits.Length == 0 || digits.Any(ch => ch < '0' || ch > '9'))
            return false;
        var token = file[(us + 1)..^4]; // strip ".mdl"
        if (token.Length == 0)
            return false;
        modelId = digits;
        slot = token;
        return true;
    }

    /// <summary>
    /// The gear identities a definition option manipulates: every file key that is a gear
    /// model file, mapped to (model id, slot). Non-model files contribute nothing.
    /// </summary>
    public static HashSet<(string ModelId, string Slot)> OptionIdentities(IEnumerable<string> files)
    {
        var set = new HashSet<(string, string)>();
        foreach (var f in files)
            if (TryIdentityFromPath(f, out var id, out var slot))
                set.Add((id, slot));
        return set;
    }

    /// <summary>
    /// The model id of a sheet <c>ModelMain</c> value ("c0101" -> "0101"), or null when the
    /// value is empty / not in that shape. Digits-only values are accepted as-is.
    /// </summary>
    public static string? ModelIdFromSheet(string? modelMain)
    {
        if (string.IsNullOrWhiteSpace(modelMain))
            return null;
        var s = modelMain.Trim().ToLowerInvariant();
        if (s.Length > 1 && s[0] == 'c')
            s = s[1..];
        if (s.Length == 0 || s.Any(ch => ch < '0' || ch > '9'))
            return null;
        return s;
    }

    /// <summary>
    /// The gear model file-type token for a single Glamourer equip slot (the Item sheet's
    /// EquipSlotCategory resolves to one of these through <see cref="ChangedItemSlots.SlotFromEquipCategory"/>).
    /// Returns null for slots with no gear model file (unknown / multi-slot).
    /// </summary>
    public static string? SlotTokenForSlot(string? slot) => slot switch
    {
        "MainHand" => "wpn",
        "OffHand" => "wpn",
        "Head" => "met",
        "Body" => "top",
        "Hands" => "glv",
        "Legs" => "dwn",
        "Feet" => "sho",
        "Ears" => "ear",
        "Neck" => "nek",
        "Wrists" => "wrs",
        "LFinger" => "ril",
        "RFinger" => "rir",
        _ => null,
    };

    /// <summary>
    /// Derive the item -> affecting groups map for a mod definition: for each item identity,
    /// every group with at least one option whose manipulated gear model matches the item.
    /// Groups keep definition order (ModMeta inserts group files in filename order) and each
    /// group's options keep the group file's declaration order. Groups with no matching option
    /// are omitted for that item; items with no group are omitted from the map (the app then
    /// shows the honest "no option data" result). Keys are case-insensitive on the item name.
    /// </summary>
    public static Dictionary<string, List<GroupHit>> Map(
        IEnumerable<ItemIdentity> items,
        ModDefinitions.Parsed definition)
    {
        // Flatten the definition once: (group, option, identity set) rows, option order kept.
        var rows = new List<(string Group, string Option, HashSet<(string, string)> Ids)>();
        foreach (var (groupName, options) in definition.Groups)
        {
            foreach (var (optionName, files) in options)
            {
                var ids = OptionIdentities(files);
                if (ids.Count > 0)
                    rows.Add((groupName, optionName, ids));
            }
        }

        var result = new Dictionary<string, List<GroupHit>>(StringComparer.OrdinalIgnoreCase);
        var seenItem = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            var name = item.Name?.Trim();
            if (string.IsNullOrEmpty(name) || !seenItem.Add(name))
                continue;
            if (item.ModelId is not { Length: > 0 } modelId || item.Slot is not { Length: > 0 } slot)
                continue;

            var byGroup = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var (groupName, optionName, ids) in rows)
            {
                if (!ids.Contains((modelId, slot)))
                    continue;
                if (!byGroup.TryGetValue(groupName, out var list))
                {
                    list = new List<string>();
                    byGroup[groupName] = list;
                }
                if (!list.Contains(optionName))
                    list.Add(optionName);
            }
            if (byGroup.Count == 0)
                continue;
            result[name] = byGroup.Select(kv => new GroupHit(kv.Key, kv.Value.ToArray())).ToList();
        }
        return result;
    }

    /// <summary>
    /// The apply plan for a chosen item: the (group, option) pairs to set so the item's look is
    /// what the character wears. For every affecting group take its options in definition order
    /// and pick the FIRST — the dropdown cannot express a second dimension, and the app/phone
    /// shows the chosen pairs so the user can sanity-check. A group listed for an item always
    /// has at least one affecting option by construction of <see cref="Map"/>. Pairs are in
    /// group order; empty when the item is unknown or has no groups.
    /// </summary>
    public static List<Pair> ApplyPlan(IReadOnlyDictionary<string, List<GroupHit>> map, string? itemName)
    {
        var plan = new List<Pair>();
        if (string.IsNullOrWhiteSpace(itemName))
            return plan;
        if (!map.TryGetValue(itemName.Trim(), out var hits))
            return plan;
        foreach (var hit in hits)
        {
            if (hit.Options.Length == 0)
                continue;
            plan.Add(new Pair(hit.Group, hit.Options[0]));
        }
        return plan;
    }
}
