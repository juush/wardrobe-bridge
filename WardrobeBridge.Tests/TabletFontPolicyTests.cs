using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// The Settings "Font" picker's pure core (Security/TabletFontPolicy.cs): Geist Sans is the
/// default for tablet and phone, the picker offers exactly two choices (Geist (new) / Legacy),
/// a user pick wins over the app's font sync, and Legacy restores the pre-experiment behaviour
/// (app-synced font, else Dalamud default face).
/// </summary>
public class TabletFontPolicyTests
{
    // ---- defaults / parse ---------------------------------------------------------------------

    [Fact]
    public void No_pick_is_the_geist_default()
    {
        Assert.Equal(TabletFontChoice.Geist, TabletFontPolicy.Parse(null));
        Assert.Equal(TabletFontChoice.Geist, TabletFontPolicy.Parse(""));
        Assert.Equal(TabletFontChoice.Geist, TabletFontPolicy.Parse("   "));
    }

    [Fact]
    public void Stored_geist_and_unknown_values_resolve_to_geist()
    {
        Assert.Equal(TabletFontChoice.Geist, TabletFontPolicy.Parse("geist"));
        Assert.Equal(TabletFontChoice.Geist, TabletFontPolicy.Parse("Geist"));
        Assert.Equal(TabletFontChoice.Geist, TabletFontPolicy.Parse("Geist "));
        // Stored as a family name for future families; an unknown value degrades to the default.
        Assert.Equal(TabletFontChoice.Geist, TabletFontPolicy.Parse("Inter"));
    }

    [Fact]
    public void Legacy_is_parsed_case_insensitively()
    {
        Assert.Equal(TabletFontChoice.Legacy, TabletFontPolicy.Parse("legacy"));
        Assert.Equal(TabletFontChoice.Legacy, TabletFontPolicy.Parse("Legacy"));
        Assert.Equal(TabletFontChoice.Legacy, TabletFontPolicy.Parse(" LEGACY "));
    }

    [Fact]
    public void Config_value_round_trips_through_parse()
    {
        foreach (var choice in TabletFontPicker.Options)
            Assert.Equal(choice, TabletFontPolicy.Parse(TabletFontPolicy.ToConfigValue(choice)));
    }

    // ---- the two-choice curated list ----------------------------------------------------------

    [Fact]
    public void The_picker_offers_exactly_geist_and_legacy()
    {
        Assert.Equal(2, TabletFontPicker.Options.Count);
        Assert.Equal(TabletFontChoice.Geist, TabletFontPicker.Options[0]);
        Assert.Equal(TabletFontChoice.Legacy, TabletFontPicker.Options[1]);
        Assert.Equal(new[] { "Geist (new)", "Legacy" }, TabletFontPicker.OptionLabels);
    }

    [Fact]
    public void Click_toggles_between_geist_and_legacy()
    {
        var fromGeist = TabletFontPicker.Click(TabletFontChoice.Geist);
        Assert.Equal(TabletFontChoice.Legacy, fromGeist.Choice);
        Assert.True(fromGeist.Changed);

        var fromLegacy = TabletFontPicker.Click(TabletFontChoice.Legacy);
        Assert.Equal(TabletFontChoice.Geist, fromLegacy.Choice);
        Assert.True(fromLegacy.Changed);
    }

    [Fact]
    public void Label_matches_the_option_names()
    {
        Assert.Equal("Geist (new)", TabletFontPolicy.Label(TabletFontChoice.Geist));
        Assert.Equal("Legacy", TabletFontPolicy.Label(TabletFontChoice.Legacy));
    }

    // ---- precedence ---------------------------------------------------------------------------

    [Fact]
    public void Default_startup_loads_geist()
    {
        Assert.Equal(TabletFontSource.Geist,
            TabletFontPolicy.Decide(userPick: null, isAppSync: false, needsLegacyBase: true));
    }

    [Fact]
    public void Default_ignores_the_app_sync_and_keeps_geist()
    {
        // User never picked anything: the Geist default wins over the app's synced family.
        Assert.Equal(TabletFontSource.Geist,
            TabletFontPolicy.Decide(userPick: null, isAppSync: true, needsLegacyBase: false));
    }

    [Fact]
    public void Geist_pick_wins_over_the_app_sync()
    {
        Assert.Equal(TabletFontSource.Geist,
            TabletFontPolicy.Decide(userPick: "geist", isAppSync: true, needsLegacyBase: false));
        Assert.Equal(TabletFontSource.Geist,
            TabletFontPolicy.Decide(userPick: "Geist", isAppSync: false, needsLegacyBase: true));
    }

    [Fact]
    public void Legacy_pick_restores_the_app_sync_when_the_desktop_app_syncs()
    {
        Assert.Equal(TabletFontSource.AppSync,
            TabletFontPolicy.Decide(userPick: "legacy", isAppSync: true, needsLegacyBase: false));
    }

    [Fact]
    public void Legacy_pick_builds_the_dalamud_default_base_when_nothing_is_built_yet()
    {
        Assert.Equal(TabletFontSource.BaseDefault,
            TabletFontPolicy.Decide(userPick: "legacy", isAppSync: false, needsLegacyBase: true));
    }

    [Fact]
    public void Legacy_pick_ignores_the_base_path_when_a_font_is_already_in_place()
    {
        // The base path runs once (EnsureBaseFont): with Legacy and a font already there (an
        // app-synced handle, or the base already built) there is nothing to build.
        Assert.Equal(TabletFontSource.Ignore,
            TabletFontPolicy.Decide(userPick: "legacy", isAppSync: false, needsLegacyBase: false));
    }
}
