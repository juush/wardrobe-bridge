namespace WardrobeBridge.Security;

/// <summary>
/// Reverse lookup for the outfit builder: given the vanilla item ids the player is wearing,
/// find the ENABLED Penumbra mods whose changed items include those ids.
///
/// WHY: the outfit modal only knew a mod replaced a slot when the user had picked it for that
/// slot. Opening the builder (or capturing what you're wearing) should show the mod replacing
/// the worn item instead of the vanilla item, so the app asks:
/// GET /mods/resolve-items?ids=49403,49398 -> { items: { "49403": [{ id, name, dir, entries }] } }
/// (each mod's entries are its full resolved changed-item list, so the app can reuse its
/// existing unambiguous-slot prefill rule without another round trip).
///
/// This class is pure and unit-testable: <see cref="IItemLookup"/> abstracts the Item sheet and
/// the mod -> changed-item names map comes from Penumbra's ChangedItems; the route handler passes
/// them in. A mod matches an id only when one of its resolved changed-item entries names that
/// item id (name resolution is <see cref="ChangedItemSlots.Resolve"/>'s, so the same rules apply).
/// </summary>
public static class ItemModResolver
{
    /// <summary>
    /// One mod that replaces a requested item id. <paramref name="Entries"/> is the mod's full
    /// resolved changed-item list (same <see cref="ChangedItemSlots.Entry"/> shape as
    /// /mods/changed-items) so the app can apply its unambiguous-slot rule without a second call.
    /// </summary>
    public readonly record struct ModRef(string Id, string Name, string Dir, IReadOnlyList<ChangedItemSlots.Entry> Entries);

    /// <summary>
    /// For each requested id, the mods whose changed items resolve to it (in the order the mods
    /// were given — the caller sorts by name). Ids with no mod are absent from the map.
    /// </summary>
    public static Dictionary<string, List<ModRef>> Resolve(
        IEnumerable<uint> itemIds,
        IEnumerable<(string Id, string Name, string Dir, string[] ChangedItems)> mods,
        ChangedItemSlots.IItemLookup lookup)
    {
        var wanted = new HashSet<uint>(itemIds);
        var result = new Dictionary<string, List<ModRef>>(StringComparer.Ordinal);
        if (wanted.Count == 0)
            return result;

        foreach (var (id, name, dir, changed) in mods)
        {
            var entries = ChangedItemSlots.Resolve(changed, lookup);
            // A mod can change several items: collect the ids it hits and add it once per id.
            var matched = new HashSet<uint>();
            foreach (var entry in entries)
            {
                if (entry.ItemId is { } itemId && wanted.Contains(itemId))
                    matched.Add(itemId);
            }
            foreach (var itemId in matched)
            {
                var key = itemId.ToString();
                if (!result.TryGetValue(key, out var list))
                {
                    list = new List<ModRef>();
                    result[key] = list;
                }
                if (!list.Exists(m => m.Id == id))
                    list.Add(new ModRef(id, name, dir, entries));
            }
        }
        return result;
    }
}
