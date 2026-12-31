using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// Change detection for the live mod-state sync (GET /mods/version). These exercise the exact
/// ModsWatch logic the bridge's background watcher runs every 2s, so a regression in fingerprint
/// computation or change detection fails here instead of stalling the app's live sync.
/// </summary>
public class ModsWatchTests
{
    private static Dictionary<string, string> Mods(params string[] dirs) =>
        dirs.ToDictionary(d => d, d => $"/mods/{d}", StringComparer.Ordinal);

    private static Dictionary<string, (bool, int)> States(params (string Dir, bool Enabled, int Prio)[] states) =>
        states.ToDictionary(s => s.Dir, s => (s.Enabled, s.Prio), StringComparer.Ordinal);

    [Fact]
    public void Fingerprint_is_null_for_an_empty_mod_list()
    {
        Assert.Null(ModsWatch.Fingerprint(new Dictionary<string, (bool, int)>(), new Dictionary<string, string>()));
    }

    [Fact]
    public void Fingerprint_lists_each_mod_as_dir_enabled_priority()
    {
        var fp = ModsWatch.Fingerprint(
            States(("beta", true, 2), ("alpha", false, 0)),
            Mods("alpha", "beta"));
        Assert.Equal("alpha|0|0\nbeta|1|2\n", fp);
    }

    [Fact]
    public void Fingerprint_is_order_independent()
    {
        var a = ModsWatch.Fingerprint(States(), Mods("b", "a", "c"));
        var b = ModsWatch.Fingerprint(States(), Mods("c", "a", "b"));
        Assert.Equal(a, b);
    }

    [Fact]
    public void Fingerprint_reflects_enabled_state_and_priority_changes()
    {
        var on = ModsWatch.Fingerprint(States(("m", true, 0)), Mods("m"));
        var off = ModsWatch.Fingerprint(States(("m", false, 0)), Mods("m"));
        var reprioritised = ModsWatch.Fingerprint(States(("m", true, 5)), Mods("m"));
        Assert.NotEqual(on, off);
        Assert.NotEqual(on, reprioritised);
        Assert.NotEqual(off, reprioritised);
    }

    [Fact]
    public void Fingerprint_is_stable_when_states_are_missing()
    {
        // A mod with no collection entry counts as disabled/0, deterministically.
        var with = ModsWatch.Fingerprint(States(("m", true, 0)), Mods("m", "orphan"));
        var without = ModsWatch.Fingerprint(States(), Mods("m", "orphan"));
        Assert.NotEqual(with, without);
        Assert.Equal(ModsWatch.Fingerprint(States(), Mods("m", "orphan")), ModsWatch.Fingerprint(States(), Mods("m", "orphan")));
    }

    // ---- Watcher steps -----------------------------------------------------------------

    [Fact]
    public void First_step_bumps_the_version_and_stores_the_fingerprint()
    {
        var (delta, fp) = ModsWatch.Step(null, States(("m", true, 1)), Mods("m"));
        Assert.Equal(1, delta);
        Assert.Equal("m|1|1\n", fp);
    }

    [Fact]
    public void Unchanged_state_produces_no_delta()
    {
        var (_, fp) = ModsWatch.Step(null, States(("m", true, 1)), Mods("m"));
        var (delta2, fp2) = ModsWatch.Step(fp, States(("m", true, 1)), Mods("m"));
        Assert.Equal(0, delta2);
        Assert.Equal(fp, fp2);
    }

    [Fact]
    public void Enabling_a_mod_bumps_exactly_once()
    {
        var (_, fp1) = ModsWatch.Step(null, States(("m", false, 0)), Mods("m"));
        var (delta, _) = ModsWatch.Step(fp1, States(("m", true, 0)), Mods("m"));
        Assert.Equal(1, delta);
    }

    [Fact]
    public void Empty_list_skips_the_tick_without_clearing_the_baseline()
    {
        var (_, fp) = ModsWatch.Step(null, States(("m", true, 0)), Mods("m"));
        // Penumbra temporarily reports nothing (loading?): the watcher must neither bump nor
        // forget the last fingerprint, so a repopulated list still counts as one change.
        var (delta, stored) = ModsWatch.Step(fp, States(), new Dictionary<string, string>());
        Assert.Equal(0, delta);
        Assert.Equal(fp, stored);
    }

    [Fact]
    public void Version_accumulates_across_sequential_changes()
    {
        var version = 0;
        string? baseline = null;
        var states = new Dictionary<string, (bool, int)> { ["m"] = (false, 0) };
        var mods = Mods("m");

        var (d1, f1) = ModsWatch.Step(baseline, states, mods);
        version += d1; baseline = f1;
        states["m"] = (true, 0);
        var (d2, f2) = ModsWatch.Step(baseline, states, mods);
        version += d2; baseline = f2;
        states["m"] = (true, 3);
        var (d3, f3) = ModsWatch.Step(baseline, states, mods);
        version += d3; baseline = f3;
        // Two identical ticks in a row: no further bumps.
        var (d4, _) = ModsWatch.Step(baseline, states, mods);
        version += d4;

        Assert.Equal(3, version);
    }
}
