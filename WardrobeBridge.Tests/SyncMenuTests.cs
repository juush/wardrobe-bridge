using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

public class SyncMenuTests
{
    [Fact]
    public void No_menu_unless_paired()
    {
        Assert.Null(SyncMenu.ItemsFor(SyncPairs.PairState.None, SyncPairs.Blocked.None));
        Assert.Null(SyncMenu.ItemsFor(SyncPairs.PairState.Requested, SyncPairs.Blocked.None));
        Assert.Null(SyncMenu.ItemsFor(SyncPairs.PairState.Incoming, SyncPairs.Blocked.None));
        Assert.NotNull(SyncMenu.ItemsFor(SyncPairs.PairState.Paired, SyncPairs.Blocked.None));
    }

    [Fact]
    public void Paired_menu_rows_and_check_states()
    {
        var rows = SyncMenu.ItemsFor(SyncPairs.PairState.Paired, SyncPairs.Blocked.Animations)!;
        Assert.Equal(new[] { SyncMenu.IdAnimations, SyncMenu.IdSounds, SyncMenu.IdModData, SyncMenu.IdLiveMirror, SyncMenu.IdAll, SyncMenu.IdUnpair },
            rows.Select(r => r.Id));
        Assert.True(rows.Single(r => r.Id == SyncMenu.IdAnimations).Checked);
        Assert.False(rows.Single(r => r.Id == SyncMenu.IdSounds).Checked);
        Assert.False(rows.Single(r => r.Id == SyncMenu.IdAll).Checked);
        Assert.True(rows.Single(r => r.Id == SyncMenu.IdUnpair).Dangerous);
        Assert.False(rows.Single(r => r.Id == SyncMenu.IdAnimations).Dangerous);
    }

    [Fact]
    public void Everything_blocks_the_fine_rows_and_disables_them()
    {
        var rows = SyncMenu.ItemsFor(SyncPairs.PairState.Paired, SyncPairs.Blocked.All)!;
        // The live-mirror row is a separate opt-in toggle (never "checked" by Everything and
        // never disabled by it); every block row is checked + disabled.
        Assert.All(rows.Where(r => r.Id is not (SyncMenu.IdUnpair or SyncMenu.IdLiveMirror)), r => Assert.True(r.Checked));
        Assert.True(rows.Single(r => r.Id == SyncMenu.IdAnimations).Disabled);
        Assert.True(rows.Single(r => r.Id == SyncMenu.IdSounds).Disabled);
        Assert.True(rows.Single(r => r.Id == SyncMenu.IdModData).Disabled);
        Assert.False(rows.Single(r => r.Id == SyncMenu.IdAll).Disabled);
        Assert.False(rows.Single(r => r.Id == SyncMenu.IdLiveMirror).Checked);
    }

    [Fact]
    public void Clicks_toggle_single_blocks()
    {
        Assert.Equal(SyncPairs.Blocked.Animations, SyncMenu.AfterClick(SyncPairs.Blocked.None, SyncMenu.IdAnimations));
        // Toggle off again.
        Assert.Equal(SyncPairs.Blocked.None, SyncMenu.AfterClick(SyncPairs.Blocked.Animations, SyncMenu.IdAnimations));
        Assert.Equal(SyncPairs.Blocked.Sounds, SyncMenu.AfterClick(SyncPairs.Blocked.None, SyncMenu.IdSounds));
        // Animations|Sounds is NOT Everything any more (Blocked.ModData is the third bit):
        // the fine rows stay independently toggleable until Everything is set.
        var both = SyncPairs.Blocked.Animations | SyncPairs.Blocked.Sounds;
        Assert.NotEqual(SyncPairs.Blocked.All, both);
        Assert.Equal(SyncPairs.Blocked.Sounds, SyncMenu.AfterClick(both, SyncMenu.IdAnimations));
        Assert.Equal(SyncPairs.Blocked.Animations, SyncMenu.AfterClick(both, SyncMenu.IdSounds));
        Assert.Equal(SyncPairs.Blocked.ModData, SyncMenu.AfterClick(SyncPairs.Blocked.None, SyncMenu.IdModData));
        // Animations|Sounds has 2 bits of the 4-bit All (ModData + LiveMirror): one click short.
        Assert.NotEqual(SyncPairs.Blocked.All, SyncMenu.AfterClick(both, SyncMenu.IdModData));
        Assert.Equal(SyncPairs.Blocked.All, SyncMenu.AfterClick(both | SyncPairs.Blocked.LiveMirror, SyncMenu.IdModData));
    }

    [Fact]
    public void Everything_click_sets_all_and_unchecking_clears_everything()
    {
        Assert.Equal(SyncPairs.Blocked.All, SyncMenu.AfterClick(SyncPairs.Blocked.Sounds, SyncMenu.IdAll));
        Assert.Equal(SyncPairs.Blocked.None, SyncMenu.AfterClick(SyncPairs.Blocked.All, SyncMenu.IdAll));
    }

    [Fact]
    public void Fine_rows_are_noops_while_everything_is_set()
    {
        Assert.Equal(SyncPairs.Blocked.All, SyncMenu.AfterClick(SyncPairs.Blocked.All, SyncMenu.IdAnimations));
        Assert.Equal(SyncPairs.Blocked.All, SyncMenu.AfterClick(SyncPairs.Blocked.All, SyncMenu.IdSounds));
    }

    [Fact]
    public void Unpair_and_unknown_ids_do_not_touch_blocks()
    {
        Assert.Equal(SyncPairs.Blocked.Sounds, SyncMenu.AfterClick(SyncPairs.Blocked.Sounds, SyncMenu.IdUnpair));
        Assert.Equal(SyncPairs.Blocked.Sounds, SyncMenu.AfterClick(SyncPairs.Blocked.Sounds, "mystery"));
    }
}
