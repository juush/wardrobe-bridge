using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

public class SyncPromptTests
{
    [Fact]
    public void Pills_per_state()
    {
        // Waiting shows the withdrawable countdown pill ("Requested" without seconds here;
        // the live label gets the countdown from the inbox).
        Assert.Equal(new[] { (SyncPrompt.IdCancel, "Requested") }, SyncPrompt.Pills(SyncPairs.PairState.Requested));
        Assert.Equal(new[] { (SyncPrompt.IdSync, "Sync") }, SyncPrompt.Pills(SyncPairs.PairState.None));
        Assert.Equal(new[] { (SyncPrompt.IdApprove, "Approve"), (SyncPrompt.IdDeny, "Deny") },
            SyncPrompt.Pills(SyncPairs.PairState.Incoming));
        Assert.Equal(new[] { (SyncPrompt.IdSync, "Sync") }, SyncPrompt.Pills(SyncPairs.PairState.Paired));
        Assert.True(SyncPrompt.ShowPrompt(SyncPairs.PairState.Requested));
        Assert.True(SyncPrompt.ShowPrompt(SyncPairs.PairState.Incoming));
    }

    [Fact]
    public void Clicks_map_to_events_and_decisions()
    {
        Assert.Equal(SyncPairs.Event.LocalRequest, SyncPrompt.ClickEvent(SyncPairs.PairState.None, SyncPrompt.IdSync));
        Assert.Equal(SyncPairs.Event.LocalDecision, SyncPrompt.ClickEvent(SyncPairs.PairState.Incoming, SyncPrompt.IdApprove));
        Assert.Equal(SyncPairs.Event.LocalDecision, SyncPrompt.ClickEvent(SyncPairs.PairState.Incoming, SyncPrompt.IdDeny));
        // The Requested pill withdraws: revoke (which now emits the cancel tell).
        Assert.Equal(SyncPairs.Event.Revoke, SyncPrompt.ClickEvent(SyncPairs.PairState.Requested, SyncPrompt.IdCancel));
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
        Assert.NotNull(SyncPrompt.TooltipFor(SyncPairs.PairState.Requested));
        Assert.Equal("Sync", SyncPrompt.LabelFor(SyncPairs.PairState.None));
        Assert.Equal("Approve", SyncPrompt.LabelFor(SyncPairs.PairState.Incoming));
        Assert.Equal("Requested", SyncPrompt.LabelFor(SyncPairs.PairState.Requested));
    }
}

public class SyncRequestTimeoutTests
{
    private static string Dir()
    {
        var d = Path.Combine(Path.GetTempPath(), "wb-timeout-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return d;
    }

    [Fact]
    public void Request_expires_after_30_seconds_and_produces_the_cancel_tell()
    {
        var dir = Dir();
        try
        {
            var t = new DateTime(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            var inbox = new SyncInbox(dir) { Clock = () => t };
            Assert.NotNull(inbox.LocalAction("Slow@S", SyncPairs.Event.LocalRequest, false));
            Assert.Equal(SyncPairs.PairState.Requested, inbox.StateOf("Slow@S"));

            // 29s: still pending, 1s left on the countdown.
            t += TimeSpan.FromSeconds(29);
            Assert.Equal(1, inbox.SecondsLeft("Slow@S"));
            Assert.Empty(inbox.ExpireOverdue());

            // 31s: expired — row dropped, cancel envelope returned for the caller to send.
            t += TimeSpan.FromSeconds(2);
            Assert.Equal(0, inbox.SecondsLeft("Slow@S"));
            var expired = inbox.ExpireOverdue();
            Assert.Single(expired);
            Assert.Equal("slow@s", expired[0].Peer);
            Assert.True(SyncEnvelope.TryParse(expired[0].Envelope, out var kind, out _));
            Assert.Equal(SyncEnvelope.KindSyncCancel, kind);
            Assert.Equal(SyncPairs.PairState.None, inbox.StateOf("Slow@S"));

            // Expiring again finds nothing.
            Assert.Empty(inbox.ExpireOverdue());
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Approving_before_expiry_cancels_the_countdown()
    {
        var dir = Dir();
        try
        {
            var t = new DateTime(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            var inbox = new SyncInbox(dir) { Clock = () => t };
            inbox.OnEnvelope("Fast@S", SyncEnvelope.KindSyncRequest);
            inbox.LocalAction("Fast@S", SyncPairs.Event.LocalDecision, true); // Paired
            t += TimeSpan.FromMinutes(5);
            Assert.Null(inbox.SecondsLeft("Fast@S")); // no pending request anymore
            Assert.Empty(inbox.ExpireOverdue());
            Assert.Equal(SyncPairs.PairState.Paired, inbox.StateOf("Fast@S")); // pairs never expire
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Countdown_label_formats()
    {
        Assert.Equal("Requested 30s", SyncPrompt.RequestedLabel(30));
        Assert.Equal("Requested 1s", SyncPrompt.RequestedLabel(1));
        Assert.Equal("Requested", SyncPrompt.RequestedLabel(null));
        Assert.Equal("Requested", SyncPrompt.RequestedLabel(0));
    }
}
