using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// Pure logic for GET /items/lookup and GET /items/icon: id list parsing (cap, validation,
/// sentinel handling) and icon URL building. The actual Excel sheet read is Dalamud-side and
/// exercised in-game; these pin everything that can regress without a client.
/// </summary>
public class ItemLookupTests
{
    private sealed class FakeLookup : ItemLookup.IItemLookup
    {
        private readonly Dictionary<uint, ItemLookup.ItemRecord> _rows;

        public FakeLookup(params (uint Id, string Name, uint IconId)[] rows)
        {
            _rows = rows.ToDictionary(r => r.Id, r => new ItemLookup.ItemRecord(r.Id, r.Name, r.IconId));
        }

        public ItemLookup.ItemRecord? FindById(uint itemId)
            => _rows.TryGetValue(itemId, out var rec) ? rec : null;
    }

    // ---- ParseIds ---------------------------------------------------------------------------

    [Fact]
    public void Parses_comma_separated_ids_preserving_order_and_deduping()
    {
        Assert.Equal(new List<uint> { 7521, 10342, 39639 }, ItemLookup.ParseIds("7521,10342,39639"));
        Assert.Equal(new List<uint> { 7521, 10342 }, ItemLookup.ParseIds(" 7521 , 10342 , 7521 "));
    }

    [Fact]
    public void Rejects_missing_blank_or_non_numeric_ids()
    {
        Assert.Null(ItemLookup.ParseIds(null));
        Assert.Null(ItemLookup.ParseIds(""));
        Assert.Null(ItemLookup.ParseIds("   "));
        Assert.Null(ItemLookup.ParseIds("abc"));
        Assert.Null(ItemLookup.ParseIds("7521,abc"));
        Assert.Null(ItemLookup.ParseIds("-1"));
        Assert.Null(ItemLookup.ParseIds("7521,,10342".Replace(",,", ",x,"))); // "x" is not numeric
        Assert.Null(ItemLookup.ParseIds("99999999999")); // overflows uint
    }

    [Fact]
    public void Enforces_the_id_cap()
    {
        var hundred = string.Join(",", Enumerable.Range(1, ItemLookup.MaxIds));
        Assert.Equal(ItemLookup.MaxIds, ItemLookup.ParseIds(hundred)!.Count);

        var over = string.Join(",", Enumerable.Range(1, ItemLookup.MaxIds + 1));
        Assert.Null(ItemLookup.ParseIds(over));
    }

    [Fact]
    public void Drops_sentinel_ids_but_keeps_real_ones()
    {
        // Real capture: off-hand empty slot = 4294966911 (near 2^32-1), plus normal ids.
        var parsed = ItemLookup.ParseIds("4294966911,39639,7521,0,49403,10034");
        Assert.Equal(new List<uint> { 39639, 7521, 49403, 10034 }, parsed);
    }

    [Fact]
    public void A_request_of_only_sentinels_is_valid_but_empty()
    {
        // The app should never send this, but if it does the bridge answers with an empty map
        // rather than a 400 — no bogus Excel lookups.
        Assert.Equal(new List<uint>(), ItemLookup.ParseIds("4294966911,0"));
    }

    [Fact]
    public void Sentinel_boundary_is_two_to_the_31()
    {
        Assert.False(ItemLookup.IsRealItemId(0));
        Assert.True(ItemLookup.IsRealItemId(1));
        Assert.True(ItemLookup.IsRealItemId(ItemLookup.SentinelId - 1));
        Assert.False(ItemLookup.IsRealItemId(ItemLookup.SentinelId));
        Assert.False(ItemLookup.IsRealItemId(uint.MaxValue));
    }

    // ---- IconUrl ----------------------------------------------------------------------------

    [Fact]
    public void Icon_url_uses_the_v2_asset_endpoint_with_the_six_digit_padded_bucket_layout()
    {
        // Verified live: v2 asset ui/icon/040000/040925_hr1.tex?format=png -> 200 image/png.
        Assert.Equal(
            "https://v2.xivapi.com/api/asset/ui/icon/040000/040925_hr1.tex?format=png",
            ItemLookup.IconUrl(40925));
        Assert.Equal(
            "https://v2.xivapi.com/api/asset/ui/icon/010000/010101_hr1.tex?format=png",
            ItemLookup.IconUrl(10101));
        Assert.Equal(
            "https://v2.xivapi.com/api/asset/ui/icon/000000/000001_hr1.tex?format=png",
            ItemLookup.IconUrl(1));
        Assert.Equal(
            "https://v2.xivapi.com/api/asset/ui/icon/137000/137905_hr1.tex?format=png",
            ItemLookup.IconUrl(137905));
    }

    [Fact]
    public void Icon_url_serves_newer_dawntrail_era_icons_the_legacy_cdn_404s()
    {
        // iconId 57420 (Story-spinner's Sarouel): the legacy xivapi CDN 404s for it, v2 serves
        // it (verified live: 200 image/png for both base and _hr1).
        Assert.Equal(
            "https://v2.xivapi.com/api/asset/ui/icon/057000/057420_hr1.tex?format=png",
            ItemLookup.IconUrl(57420));
        // The bucket must be the six-digit padded first three digits (057420 -> 057000), not
        // a five-digit pad (which produced 574000 and 404s on the old CDN).
        Assert.DoesNotContain("574000", ItemLookup.IconUrl(57420));
    }

    [Fact]
    public void Icon_url_is_null_for_the_no_icon_sentinel()
    {
        Assert.Null(ItemLookup.IconUrl(0));
    }

    // ---- Resolve ----------------------------------------------------------------------------

    [Fact]
    public void Resolve_returns_name_icon_id_and_url_for_known_rows_and_skips_unknowns()
    {
        var lookup = new FakeLookup(
            (7521, "Artisan's Spectacles", 40925),
            (10342, "Some Coat", 40800),
            (49403, "Gentlebean Parka", 40925));

        var res = ItemLookup.Resolve(new uint[] { 7521, 999999999, 10342, 49403 }, lookup);

        Assert.Equal(3, res.Count);
        Assert.False(res.ContainsKey("999999999"));
        var t = res["7521"];
        dynamic d = t;
        Assert.Equal("Artisan's Spectacles", (string)d.name);
        Assert.Equal(40925u, (uint)d.iconId);
        Assert.Equal(
            "https://v2.xivapi.com/api/asset/ui/icon/040000/040925_hr1.tex?format=png",
            (string)d.icon);
    }

    [Fact]
    public void Resolve_skips_rows_with_a_blank_name()
    {
        var lookup = new FakeLookup((5, "   ", 100));
        Assert.Empty(ItemLookup.Resolve(new uint[] { 5 }, lookup));
    }

    [Fact]
    public void Resolve_omits_the_icon_when_the_row_has_no_icon()
    {
        var lookup = new FakeLookup((7, "No Icon Item", 0));
        var res = ItemLookup.Resolve(new uint[] { 7 }, lookup);
        dynamic d = res["7"];
        Assert.Equal("No Icon Item", (string)d.name);
        Assert.Equal(0u, (uint)d.iconId);
        Assert.Null((string?)d.icon);
    }
}
