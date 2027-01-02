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
        // Pills are DISABLED for now (user directive: sync UX incomplete). ShowPrompt gates the
        // whole sync-pill set off while the machinery underneath keeps working; flip when ready.
        Assert.False(SyncPrompt.ShowPrompt(SyncPairs.PairState.Requested));
        Assert.False(SyncPrompt.ShowPrompt(SyncPairs.PairState.Incoming));
        Assert.False(SyncPrompt.ShowPrompt(SyncPairs.PairState.None));
        Assert.False(SyncPrompt.ShowPrompt(SyncPairs.PairState.Paired));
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
            // Expiry reports the ORIGINAL casing ("Slow@S"), never the lowercased canonical
            // key: the messenger's conversation dictionary is case-sensitive ordinal, so a
            // lowercased peer would fork a SECOND conversation row for the same friend (the
            // "you revoked" system line landing on a duplicate "slow@s" row).
            Assert.Equal("Slow@S", expired[0].Peer);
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
    public void Expiry_reports_the_peer_key_in_its_original_casing()
    {
        // End-to-end case story: request "Coy Fae@Coeurl", let it expire, and the caller
        // must get back the SAME casing it used — the messenger keys conversations with
        // ordinal comparison, so anything else forks a duplicate row ("Coy Fae@Coeurl" vs
        // "coy fae@coeurl").
        var dir = Dir();
        try
        {
            var t = new DateTime(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            var inbox = new SyncInbox(dir) { Clock = () => t };
            Assert.NotNull(inbox.LocalAction("Coy Fae@Coeurl", SyncPairs.Event.LocalRequest, false));
            Assert.Equal(SyncPairs.PairState.Requested, inbox.StateOf("Coy Fae@Coeurl"));

            t += TimeSpan.FromSeconds(31);
            var expired = inbox.ExpireOverdue();
            Assert.Single(expired);
            Assert.Equal("Coy Fae@Coeurl", expired[0].Peer);
            Assert.NotEqual(expired[0].Peer, expired[0].Peer.ToLowerInvariant());
            Assert.Equal(SyncPairs.PairState.None, inbox.StateOf("Coy Fae@Coeurl"));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Re_request_after_expiry_reports_the_casing_of_the_new_request()
    {
        // Display key is dropped with the expired row, so a later request repopulates it with
        // whatever casing the fresh call used (no stale casing carried over).
        var dir = Dir();
        try
        {
            var t = new DateTime(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            var inbox = new SyncInbox(dir) { Clock = () => t };
            Assert.NotNull(inbox.LocalAction("Coy Fae@Coeurl", SyncPairs.Event.LocalRequest, false));
            t += TimeSpan.FromSeconds(31);
            Assert.Single(inbox.ExpireOverdue());

            Assert.NotNull(inbox.LocalAction("COY FAE@Coeurl", SyncPairs.Event.LocalRequest, false));
            t += TimeSpan.FromSeconds(31);
            var expired = inbox.ExpireOverdue();
            Assert.Single(expired);
            Assert.Equal("COY FAE@Coeurl", expired[0].Peer);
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
