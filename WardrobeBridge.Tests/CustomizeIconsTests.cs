using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// Customize (BODY section) icon resolution for GET /items/customize-icon: the CustomizeIndex
/// byte-index map, the app alias map, the supported-key gate and the option matching
/// (mirrors Glamourer's CharaMakeType -> CharaMakeCustomize -> Icon chain, minus the Excel read).
/// </summary>
public class CustomizeIconsTests
{
    [Fact]
    public void Glamourer_customize_index_names_map_to_the_game_byte_indices()
    {
        Assert.Equal(5, CustomizeIcons.ByteIndex("Face"));
        Assert.Equal(14, CustomizeIcons.ByteIndex("Eyebrows"));
        Assert.Equal(16, CustomizeIcons.ByteIndex("EyeShape"));
        Assert.Equal(17, CustomizeIcons.ByteIndex("Nose"));
        Assert.Equal(18, CustomizeIcons.ByteIndex("Jaw"));
        Assert.Equal(19, CustomizeIcons.ByteIndex("Mouth"));
        Assert.Equal(22, CustomizeIcons.ByteIndex("TailShape"));
        Assert.Equal(6, CustomizeIcons.ByteIndex("Hairstyle"));
    }

    [Fact]
    public void Byte_index_lookup_is_case_insensitive_and_accepts_whitespace()
    {
        Assert.Equal(22, CustomizeIcons.ByteIndex("tailshape"));
        Assert.Equal(16, CustomizeIcons.ByteIndex("  EyeShape "));
    }

    [Fact]
    public void App_aliases_resolve_to_their_glamourer_equivalents()
    {
        Assert.Equal(5, CustomizeIcons.ByteIndex("FaceShape"));
        Assert.Equal(18, CustomizeIcons.ByteIndex("JawShape"));
        Assert.Equal(17, CustomizeIcons.ByteIndex("NoseShape"));
        Assert.Equal(19, CustomizeIcons.ByteIndex("MouthShape"));
        Assert.Equal(19, CustomizeIcons.ByteIndex("LipStyle"));
        Assert.Equal(14, CustomizeIcons.ByteIndex("EyebrowType"));
        Assert.Equal(22, CustomizeIcons.ByteIndex("EarShape"));
        Assert.Equal("Face", CustomizeIcons.CanonicalName("FaceShape"));
        Assert.Equal("Jaw", CustomizeIcons.CanonicalName("JawShape"));
    }

    [Fact]
    public void Unknown_names_have_no_byte_index()
    {
        Assert.Null(CustomizeIcons.ByteIndex("SomethingNew"));
        Assert.Null(CustomizeIcons.ByteIndex(""));
        Assert.Null(CustomizeIcons.ByteIndex(null));
        Assert.Null(CustomizeIcons.CanonicalName("Nope"));
    }

    [Fact]
    public void Only_straightforward_option_menus_are_supported()
    {
        foreach (var key in new[] { "Face", "Eyebrows", "EyeShape", "Nose", "Jaw", "Mouth", "TailShape" })
            Assert.True(CustomizeIcons.IsSupported(key), $"{key} should be supported");

        // Aliases resolve before the supported check.
        Assert.True(CustomizeIcons.IsSupported("FaceShape"));
        Assert.True(CustomizeIcons.IsSupported("EarShape"));

        // Colour pickers, hairstyles (per-face in Glamourer), chance/boolean fields -> 404/fallback.
        foreach (var key in new[] { "SkinColor", "HairColor", "Hairstyle", "Highlights", "Height", "MuscleMass", "BustSize", "Nope" })
            Assert.False(CustomizeIcons.IsSupported(key), $"{key} should not be supported");
    }

    [Fact]
    public void Options_are_built_from_the_submenu_rows_with_FeatureID_values_and_icons()
    {
        // SubMenuParam = CharaMakeCustomize RowIds; the sheet gives FeatureID (the design Value)
        // and Icon. Rows that do not exist fall back to value = index + 1 and icon 0
        // (Glamourer's FromValueAndIndex fallback).
        var options = CustomizeIcons.BuildOptions(
            new uint[] { 100, 200, 300 },
            rowId => rowId switch
            {
                100 => ((byte)1, 2500u),
                200 => ((byte)4, 2504u),
                _ => null,
            });

        Assert.Equal(3, options.Count);
        Assert.Equal(new CustomizeIcons.Option(1, 2500), options[0]);
        Assert.Equal(new CustomizeIcons.Option(4, 2504), options[1]);
        Assert.Equal(new CustomizeIcons.Option(3, 0), options[2]); // index+1, no icon
    }

    [Fact]
    public void Match_icon_finds_the_option_whose_value_equals_the_design_value()
    {
        var options = new List<CustomizeIcons.Option>
        {
            new(1, 2500),
            new(4, 2504),
            new(6, 0),
        };

        Assert.Equal(2500u, CustomizeIcons.MatchIcon(options, 1));
        Assert.Equal(2504u, CustomizeIcons.MatchIcon(options, 4));
        Assert.Equal(0u, CustomizeIcons.MatchIcon(options, 6));
        Assert.Null(CustomizeIcons.MatchIcon(options, 99));
        Assert.Null(CustomizeIcons.MatchIcon(Array.Empty<CustomizeIcons.Option>(), 1));
    }
}
