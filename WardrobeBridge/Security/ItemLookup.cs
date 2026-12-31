namespace WardrobeBridge.Security;

/// <summary>
/// Item name/icon resolution for the outfit builder's Base tab (GET /items/lookup).
///
/// WHY GAME FILES: the Wardrobe desktop app must stay fully offline-capable, so item names and
/// icons come from the game's own data through the bridge (Dalamud's Excel Item sheet and the
/// game's icon textures), never from a third-party web API. The sheet is the same one
/// <see cref="ChangedItemSlots"/> already reads for the "Replaces" picker.
///
/// This class is pure and unit-testable: <see cref="IItemLookup"/> abstracts the sheet so the
/// tests use a fake with real name/icon shapes, and HttpBridge passes a lookup backed by
/// <c>IDataManager.Excel</c>. Icon URLs are built from the validated icon id only (the game's
/// ui/icon/&lt;bucket&gt;/&lt;id&gt; layout), never an arbitrary URL from the sheet.
///
/// ICON HOST: the v2 asset endpoint (https://v2.xivapi.com/api/asset/ui/icon/..._hr1.tex?format=png)
/// is used because the legacy CDN 404s for newer (Dawntrail-era) icons, e.g. iconId 57420
/// (Story-spinner's Sarouel) — verified live: v2 returns 200 image/png for both old and new,
/// base and _hr1. The _hr1 (hi-res) variant is preferred: it is what item tooltips show.
/// </summary>
public static class ItemLookup
{
    /// <summary>Hard cap on ids in one GET /items/lookup request (also the batch size the app chunks by).</summary>
    public const int MaxIds = 100;

    /// <summary>
    /// Ids at or above this (2^31) are sentinel values, not real items: Glamourer writes an
    /// unset/empty slot as a near-0xFFFFFFFF marker (e.g. 4294966911 = 0xFFFFFCFF). They must
    /// never be looked up: the app renders such slots as empty/None, and the lookup route
    /// silently drops them instead of reading a bogus Excel row.
    /// </summary>
    public const uint SentinelId = 0x80000000;

    /// <summary>True when <paramref name="itemId"/> is a real, resolvable item row id.</summary>
    public static bool IsRealItemId(uint itemId) => itemId != 0 && itemId < SentinelId;

    /// <summary>The <c>Name</c> and <c>Icon</c> columns of an Item sheet row, as read from level.</summary>
    public readonly record struct ItemRecord(uint ItemId, string Name, uint IconId);

    /// <summary>One resolved entry as the desktop app consumes it.</summary>
    public readonly record struct Entry(uint ItemId, string Name, uint IconId, string Icon);

    /// <summary>The Excel Item sheet abstraction (id -> row). Implemented in HttpBridge on IDataManager.</summary>
    public interface IItemLookup
    {
        ItemRecord? FindById(uint itemId);
    }

    /// <summary>
    /// Parse the comma-separated <c>ids</c> query value. Returns null when the value is missing,
    /// empty, has more than <see cref="MaxIds"/> entries, or contains a token that is not a
    /// non-negative integer. Words must parse as uint (so a 2^32 sentinel still arrives as a
    /// number); sentinel ids (<see cref="IsRealItemId"/> false — 0 or >= 2^31) are DROPPED
    /// rather than rejected: they are Glamourer's "slot empty" markers, and the app renders
    /// those slots as None. Duplicates are collapsed, order preserved.
    /// </summary>
    public static List<uint>? ParseIds(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        var parts = raw.Split(',', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts.Length > MaxIds)
            return null;

        var seen = new HashSet<uint>();
        var ids = new List<uint>(parts.Length);
        foreach (var part in parts)
        {
            var token = part.Trim();
            if (token.Length == 0 || !uint.TryParse(token, out var id))
                return null;
            if (!IsRealItemId(id))
                continue; // sentinel: never a sheet lookup
            if (seen.Add(id))
                ids.Add(id);
        }
        return ids;
    }

    /// <summary>
    /// The v2 asset URL for an icon id: zero-pad to 6 digits and take the first 3 as the bucket
    /// ("040925" -> bucket "040000", file "040925_hr1.tex"), served as PNG. Returns null for
    /// id 0 (the sheet's "no icon").
    ///
    /// The legacy xivapi CDN (https://xivapi.com/i/040000/040925.png) 404s for newer
    /// (Dawntrail-era) icons — e.g. iconId 57420 — while v2 serves them all. The legacy CDN is
    /// therefore NOT used. This is still best-effort: the app must keep working with no
    /// internet, and an absent icon renders the themed placeholder box.
    /// </summary>
    public static string? IconUrl(uint iconId)
    {
        if (iconId == 0)
            return null;
        var padded = iconId.ToString("D6");
        var bucket = padded[..3] + "000";
        return $"https://v2.xivapi.com/api/asset/ui/icon/{bucket}/{padded}_hr1.tex?format=png";
    }

    /// <summary>
    /// Resolve the parsed ids against the sheet. Ids the sheet does not know (or whose Name is
    /// blank) are omitted from the result map so the app falls back to "Unknown item (id)".
    /// </summary>
    public static Dictionary<string, object> Resolve(IEnumerable<uint> ids, IItemLookup lookup)
    {
        var result = new Dictionary<string, object>();
        foreach (var id in ids)
        {
            var rec = lookup.FindById(id);
            if (rec is null)
                continue;
            var name = rec.Value.Name?.Trim() ?? string.Empty;
            if (name.Length == 0)
                continue;
            result[id.ToString()] = new
            {
                name,
                iconId = rec.Value.IconId,
                icon = IconUrl(rec.Value.IconId),
            };
        }
        return result;
    }
}
