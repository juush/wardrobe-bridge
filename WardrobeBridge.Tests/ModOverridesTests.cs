using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// The enabled-mod override summary on the tablet detail card: game-path categories, display
/// names, grouping and the cap on listed items per category.
/// </summary>
public class ModOverridesTests
{
    [Theory]
    [InlineData("chara/human/c0101/animation/a0001/bt_common/resident/emote/emote_loop.anim", "animation")]
    [InlineData("chara/human/c0101/motion/emote.anim", "animation")]
    [InlineData("chara/monster/m0010/obj/body/b0001/model/m0010b0001.mdl", "model")]
    [InlineData("chara/equipment/e6001/model/c0101e6001_top.mdl", "model")]
    [InlineData("chara/equipment/e6001/texture/c0101e6001_top.tex", "skin/material")]
    [InlineData("chara/weapon/w0101/obj/body/b0001/model/w0101b0001.mdl", "model")]
    [InlineData("chara/human/c0101/obj/body/b0001/texture/texture.tex", "skin/material")]
    [InlineData("chara/human/c0101/material/ma_0001.mtrl", "skin/material")]
    [InlineData("chara/battle_common/monster/minion/minion_001.mdl", "model")]
    [InlineData("minion/minion_001.mdl", "minion")]
    [InlineData("mount/mount_001.mdl", "mount")]
    [InlineData("sound/ffxiv/bgm_001.scd", "sound")]
    [InlineData("ui/uld/icon_001.tex", "ui")]
    [InlineData("vfx/common/eff/eff_001.avfx", "vfx")]
    [InlineData("chara/human/c0101/obj/body/b0001/vfx/eff_001.avfx", "vfx")]
    [InlineData("bgcommon/whatever.dds", "other")]
    public void Category_maps_game_path_prefixes(string path, string expected)
        => Assert.Equal(expected, ModOverrides.Category(path));

    [Fact]
    public void Category_is_case_and_separator_insensitive()
    {
        Assert.Equal("model", ModOverrides.Category(@"\CHARA\Equipment\E6001\Model\Thing.MDL"));
        Assert.Equal("sound", ModOverrides.Category("SOUND/FFXIV/bgm.scd"));
    }

    [Fact]
    public void Name_strips_folders_and_extension()
    {
        Assert.Equal("c0101b0001_top", ModOverrides.Name("chara/human/c0101/obj/body/b0001/model/c0101b0001_top.mdl"));
        Assert.Equal("ffxiv", ModOverrides.Name("sound/ffxiv"));
        Assert.Equal("plain", ModOverrides.Name("plain"));
    }

    [Fact]
    public void GroupByCategory_dedupes_case_insensitively_and_orders_by_fixed_label_order()
    {
        var groups = ModOverrides.GroupByCategory(new[]
        {
            "ui/uld/a.tex",
            "sound/x.scd",
            "chara/human/c0101/obj/body/b0001/model/a.mdl",
            "CHARA/HUMAN/c0101/obj/body/b0001/model/A.MDL",
            "",
        });

        Assert.Equal(new[] { "model", "sound", "ui" }, groups.Select(g => g.Label));
        Assert.Single(groups[0].Paths);
        Assert.Equal(3, groups.Sum(g => g.Paths.Length));
    }

    [Fact]
    public void Summarize_caps_items_per_category_and_reports_the_total()
    {
        var paths = Enumerable.Range(1, 5)
            .Select(i => $"chara/equipment/e600{i}/model/e600{i}.mdl")
            .Concat(new[] { "sound/a.scd", "sound/b.scd", "sound/c.scd", "sound/d.scd" });

        var summary = ModOverrides.Summarize(paths, new Dictionary<string, List<string>>
        {
            ["Style"] = new() { "Red" },
            ["Empty"] = new(),
        });

        Assert.Equal(new[] { "Style: Red" }, summary.Options);
        Assert.Equal(new[] { "model", "sound" }, summary.Categories.Select(c => c.Label));
        Assert.All(summary.Categories, c => Assert.Equal(ModOverrides.MaxItemsPerCategory, c.Items.Length));
        Assert.Equal(2, summary.Categories[0].Hidden);
        Assert.Equal(1, summary.Categories[1].Hidden);
        Assert.Equal(9, summary.Total);
        Assert.True(summary.HasAny);
    }

    [Fact]
    public void Summarize_of_nothing_is_empty()
    {
        var summary = ModOverrides.Summarize(Array.Empty<string>(), null);
        Assert.False(summary.HasAny);
        Assert.Equal(0, summary.Total);
        Assert.Empty(summary.Categories);
        Assert.Empty(summary.Options);
    }
}
