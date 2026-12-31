namespace WardrobeBridge.Security;

/// <summary>
/// Customize (BODY section) icon resolution: the same pictures Glamourer's own customize UI
/// draws, resolved from the game's own files (no Glamourer assembly, no bundled assets).
///
/// HOW GLAMOURER DOES IT (verified by decompiling Glamourer 1.6.1.7):
///   - Its <c>CustomizationDrawer</c> calls <c>CustomizeManager.GetIcon(custom.EntryValue.IconId)</c>,
///     i.e. <c>ITextureProvider.GetFromGameIcon(iconId)</c> — the icon is a GAME ICON ID.
///   - That icon id comes from the game's <c>CharaMakeCustomize</c> Excel sheet's <c>Icon</c>
///     column, reached through <c>CharaMakeType.CharaMakeStruct</c> → <c>SubMenuParam[i]</c>
///     (a CharaMakeCustomize RowId) → <c>FeatureID</c> (the design's Value) + <c>Icon</c>.
///   - So an icon is per (race/clan + gender, CustomizeIndex, option value), not per key. The
///     icons are readily available game icons — nothing is bundled in Glamourer's plugin folder
///     and nothing is drawn programmatically (the "Parameters" sliders have no images at all).
///
/// This class holds the pure, unit-testable parts: the CustomizeIndex name → byte-index map
/// (Glamourer's enum names + the app's aliases) and the entry-matching rule (find the option
/// whose Value equals the design value). Excel reading lives in HttpBridge, mirroring
/// Glamourer's <c>ExtractValues</c>/<c>FromValueAndIndex</c> for the straightforward keys.
/// </summary>
public static class CustomizeIcons
{
    /// <summary>The Glamourer CustomizeIndex name → the game's Customize byte index
    /// (Penumbra.GameData's <c>ToByteAndMask().ByteIdx</c>; Glamourer matches CharaMakeStruct.Customize against it).</summary>
    private static readonly Dictionary<string, int> ByteIndexByName = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Race"] = 0,
        ["Gender"] = 1,
        ["BodyType"] = 2,
        ["Height"] = 3,
        ["Clan"] = 4,
        ["Face"] = 5,
        ["Hairstyle"] = 6,
        ["Highlights"] = 7,
        ["SkinColor"] = 8,
        ["EyeColorRight"] = 9,
        ["HairColor"] = 10,
        ["HighlightsColor"] = 11,
        ["FacialFeature1"] = 12,
        ["FacialFeature2"] = 12,
        ["FacialFeature3"] = 12,
        ["FacialFeature4"] = 12,
        ["FacialFeature5"] = 12,
        ["FacialFeature6"] = 12,
        ["FacialFeature7"] = 12,
        ["LegacyTattoo"] = 12,
        ["TattooColor"] = 13,
        ["Eyebrows"] = 14,
        ["EyeColorLeft"] = 15,
        ["EyeShape"] = 16,
        ["SmallIris"] = 16,
        ["Nose"] = 17,
        ["Jaw"] = 18,
        ["Mouth"] = 19,
        ["Lipstick"] = 19,
        ["LipColor"] = 20,
        ["MuscleMass"] = 21,
        ["TailShape"] = 22,
        ["BustSize"] = 23,
        ["FacePaint"] = 24,
        ["FacePaintReversed"] = 24,
        ["FacePaintColor"] = 25,
    };

    /// <summary>App-side aliases (lib/customize-labels.ts uses a few non-Glamourer key names).</summary>
    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["FaceShape"] = "Face",
        ["JawShape"] = "Jaw",
        ["NoseShape"] = "Nose",
        ["MouthShape"] = "Mouth",
        ["LipStyle"] = "Mouth",
        ["EyebrowType"] = "Eyebrows",
        ["EyebrowShape"] = "Eyebrows",
        ["EarShape"] = "TailShape", // GameData has no ear-shape customize; ears live with TailShape.
    };

    /// <summary>
    /// The Customize byte index for a Customize key name, accepting Glamourer's CustomizeIndex
    /// names ("TailShape", "Eyebrows", ...) and the app's aliases ("FaceShape" -> "Face", ...).
    /// Returns null for a name that has no icon-capable customize index.
    /// </summary>
    public static int? ByteIndex(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return null;
        var trimmed = key.Trim();
        if (ByteIndexByName.TryGetValue(trimmed, out var index))
            return index;
        if (Aliases.TryGetValue(trimmed, out var canonical) && ByteIndexByName.TryGetValue(canonical, out var mapped))
            return mapped;
        return null;
    }

    /// <summary>The canonical Glamourer CustomizeIndex name for a key (alias-resolved), or null.</summary>
    public static string? CanonicalName(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return null;
        var trimmed = key.Trim();
        if (ByteIndexByName.ContainsKey(trimmed))
            return Canonical(trimmed);
        return Aliases.TryGetValue(trimmed, out var canonical) ? canonical : null;
    }

    // Canonicalise case (the dictionaries are case-insensitive; return the Glamourer spelling).
    private static string Canonical(string name)
    {
        foreach (var k in ByteIndexByName.Keys)
            if (string.Equals(k, name, StringComparison.OrdinalIgnoreCase))
                return k;
        return name;
    }

    /// <summary>
    /// The keys whose icons come straight from the CharaMakeType submenu → CharaMakeCustomize
    /// chain (icon selector menus). Keys that Glamourer special-cases (hairstyle-per-face,
    /// Hrothgar hacks, color pickers) are NOT supported here: the route answers 404 and the app
    /// keeps its fallback icon. The canonical Glamourer names only.
    /// </summary>
    private static readonly HashSet<string> StraightforwardKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "Face",
        "Eyebrows",
        "EyeShape",
        "Nose",
        "Jaw",
        "Mouth",
        "TailShape",
    };

    /// <summary>True when the canonical key resolves icons through this route's plain path.</summary>
    public static bool IsSupported(string? key)
    {
        var canonical = CanonicalName(key);
        return canonical is not null && StraightforwardKeys.Contains(canonical);
    }

    /// <summary>One option of the menu: the design Value and its game icon id (0 = none).</summary>
    public readonly record struct Option(uint Value, uint IconId);

    /// <summary>
    /// Mirror of Glamourer's <c>CustomizeSet.DataByValue</c> lookup: the icon of the option
    /// whose Value equals the design's value (Glamourer's <c>FromValueAndIndex</c> writes
    /// <c>FeatureID</c> as the Value when a CharaMakeCustomize row matched, otherwise index+1
    /// with icon 0). Returns null when the value is not one of the options.
    /// </summary>
    public static uint? MatchIcon(IReadOnlyList<Option> options, uint value)
    {
        foreach (var o in options)
            if (o.Value == value)
                return o.IconId;
        return null;
    }

    /// <summary>
    /// Build the option list from the raw SubMenuParam rows, mirroring Glamourer's
    /// <c>ExtractValues</c> + <c>FromValueAndIndex</c>: option i has value = the
    /// CharaMakeCustomize row's FeatureID and icon = its Icon when rowId is a valid
    /// CharaMakeCustomize RowId, else value = i + 1 and icon 0.
    /// </summary>
    public static List<Option> BuildOptions(IReadOnlyList<uint> subMenuParams, Func<uint, (byte FeatureId, uint Icon)?> lookUpCustomizeRow)
    {
        var options = new List<Option>(subMenuParams.Count);
        for (var i = 0; i < subMenuParams.Count; i++)
        {
            var row = lookUpCustomizeRow(subMenuParams[i]);
            if (row is { } r)
                options.Add(new Option(r.FeatureId, r.Icon));
            else
                options.Add(new Option((uint)(i + 1), 0));
        }
        return options;
    }
}
