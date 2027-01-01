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
        Assert.Equal(new[] { SyncMenu.IdAnimations, SyncMenu.IdSounds, SyncMenu.IdAll, SyncMenu.IdUnpair },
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
        Assert.All(rows.Where(r => r.Id != SyncMenu.IdUnpair), r => Assert.True(r.Checked));
        Assert.True(rows.Single(r => r.Id == SyncMenu.IdAnimations).Disabled);
        Assert.True(rows.Single(r => r.Id == SyncMenu.IdSounds).Disabled);
        Assert.False(rows.Single(r => r.Id == SyncMenu.IdAll).Disabled);
    }

    [Fact]
    public void Clicks_toggle_single_blocks()
    {
        Assert.Equal(SyncPairs.Blocked.Animations, SyncMenu.AfterClick(SyncPairs.Blocked.None, SyncMenu.IdAnimations));
        // Toggle off again.
        Assert.Equal(SyncPairs.Blocked.None, SyncMenu.AfterClick(SyncPairs.Blocked.Animations, SyncMenu.IdAnimations));
        Assert.Equal(SyncPairs.Blocked.Sounds, SyncMenu.AfterClick(SyncPairs.Blocked.None, SyncMenu.IdSounds));
        // With only two capabilities, Animations|Sounds IS Blocked.All (same bits) — so the
        // "combined flags" case is by definition the Everything case: fine-row clicks are
        // no-ops there, and only the Everything row toggles them off.
        var both = SyncPairs.Blocked.Animations | SyncPairs.Blocked.Sounds;
        Assert.Equal(SyncPairs.Blocked.All, both);
        Assert.Equal(SyncPairs.Blocked.All, SyncMenu.AfterClick(both, SyncMenu.IdAnimations));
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
