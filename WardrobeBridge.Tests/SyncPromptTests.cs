using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

public class SyncPromptTests
{
    [Fact]
    public void Pills_per_state()
    {
        Assert.Empty(SyncPrompt.Pills(SyncPairs.PairState.Requested)); // waiting: no pill
        Assert.Equal(new[] { (SyncPrompt.IdSync, "Sync") }, SyncPrompt.Pills(SyncPairs.PairState.None));
        Assert.Equal(new[] { (SyncPrompt.IdApprove, "Approve"), (SyncPrompt.IdDeny, "Deny") },
            SyncPrompt.Pills(SyncPairs.PairState.Incoming));
        Assert.Equal(new[] { (SyncPrompt.IdSync, "Sync") }, SyncPrompt.Pills(SyncPairs.PairState.Paired));
        Assert.False(SyncPrompt.ShowPrompt(SyncPairs.PairState.Requested));
        Assert.True(SyncPrompt.ShowPrompt(SyncPairs.PairState.Incoming));
    }

    [Fact]
    public void Clicks_map_to_events_and_decisions()
    {
        Assert.Equal(SyncPairs.Event.LocalRequest, SyncPrompt.ClickEvent(SyncPairs.PairState.None, SyncPrompt.IdSync));
        Assert.Equal(SyncPairs.Event.LocalDecision, SyncPrompt.ClickEvent(SyncPairs.PairState.Incoming, SyncPrompt.IdApprove));
        Assert.Equal(SyncPairs.Event.LocalDecision, SyncPrompt.ClickEvent(SyncPairs.PairState.Incoming, SyncPrompt.IdDeny));
        // Paired pill opens the menu, it does not transition; unknown pills are ignored.
        Assert.Null(SyncPrompt.ClickEvent(SyncPairs.PairState.Paired, SyncPrompt.IdSync));
        Assert.True(SyncPrompt.OpensMenu(SyncPairs.PairState.Paired));
        Assert.False(SyncPrompt.OpensMenu(SyncPairs.PairState.None));
        Assert.Null(SyncPrompt.ClickEvent(SyncPairs.PairState.None, "mystery"));
    }

    [Fact]
    public void Tooltips_and_labels_are_nonempty_where_pills_show()
    {
        Assert.NotNull(SyncPrompt.TooltipFor(SyncPairs.PairState.None));
        Assert.NotNull(SyncPrompt.TooltipFor(SyncPairs.PairState.Incoming));
        Assert.NotNull(SyncPrompt.TooltipFor(SyncPairs.PairState.Paired));
        Assert.Null(SyncPrompt.TooltipFor(SyncPairs.PairState.Requested));
        Assert.Equal("Sync", SyncPrompt.LabelFor(SyncPairs.PairState.None));
        Assert.Equal("Approve", SyncPrompt.LabelFor(SyncPairs.PairState.Incoming));
        Assert.Equal("", SyncPrompt.LabelFor(SyncPairs.PairState.Requested));
    }
}
