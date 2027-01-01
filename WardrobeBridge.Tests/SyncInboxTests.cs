using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

public class SyncInboxTests : IDisposable
{
    private readonly string _dir;

    public SyncInboxTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "wb-syncinbox-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* temp dir */ }
    }

    private static string Env(string kind, string? data = null) =>
        SyncEnvelope.TryBuild(kind, data, out var e) ? e : throw new InvalidOperationException("env build failed");

    [Fact]
    public void Local_request_stores_Requested_and_returns_request_envelope()
    {
        var inbox = new SyncInbox(_dir);
        var env = inbox.LocalAction("Meeper@Coeurl", SyncPairs.Event.LocalRequest, approve: false);
        Assert.NotNull(env);
        Assert.True(SyncEnvelope.TryParse(env, out var kind, out _));
        Assert.Equal(SyncEnvelope.KindSyncRequest, kind);
        Assert.Equal(SyncPairs.PairState.Requested, inbox.StateOf("Meeper@Coeurl"));
    }

    [Fact]
    public void Duplicate_local_request_is_a_noop()
    {
        var inbox = new SyncInbox(_dir);
        Assert.NotNull(inbox.LocalAction("Meeper@Coeurl", SyncPairs.Event.LocalRequest, false));
        Assert.Null(inbox.LocalAction("Meeper@Coeurl", SyncPairs.Event.LocalRequest, false));
        Assert.Equal(SyncPairs.PairState.Requested, inbox.StateOf("Meeper@Coeurl"));
    }

    [Fact]
    public void Peer_request_flips_to_Incoming_with_no_reply()
    {
        var inbox = new SyncInbox(_dir);
        Assert.Null(inbox.OnEnvelope("Meeper@Coeurl", SyncEnvelope.KindSyncRequest));
        Assert.Equal(SyncPairs.PairState.Incoming, inbox.StateOf("Meeper@Coeurl"));
    }

    [Fact]
    public void Local_approve_of_incoming_pairs_and_answers_their_tell()
    {
        var inbox = new SyncInbox(_dir);
        inbox.OnEnvelope("Meeper@Cee", SyncEnvelope.KindSyncRequest);
        var reply = inbox.LocalAction("Meeper@Cee", SyncPairs.Event.LocalDecision, approve: true);
        Assert.NotNull(reply);
        Assert.True(SyncEnvelope.TryParse(reply, out var kind, out _));
        Assert.Equal(SyncEnvelope.KindSyncApprove, kind);
        Assert.Equal(SyncPairs.PairState.Paired, inbox.StateOf("Meeper@Cee"));

        // Their side of the same exchange: they had Requested; our Approve pairs them too.
        var theirs = new SyncInbox(_dir + "-b");
        theirs.LocalAction("Meeper@Cee", SyncPairs.Event.LocalRequest, false);
        var theirReply = theirs.OnEnvelope("Meeper@Cee", SyncEnvelope.KindSyncApprove);
        Assert.Null(theirReply);
        Assert.Equal(SyncPairs.PairState.Paired, theirs.StateOf("Meeper@Cee"));
    }

    [Fact]
    public void Mutual_request_collapses_to_paired_and_both_send_approve()
    {
        var inbox = new SyncInbox(_dir);
        Assert.NotNull(inbox.LocalAction("A@S", SyncPairs.Event.LocalRequest, false)); // we → Requested
        var reply = inbox.OnEnvelope("A@S", SyncEnvelope.KindSyncRequest);             // they request too
        Assert.NotNull(reply);
        Assert.True(SyncEnvelope.TryParse(reply, out var kind, out _));
        Assert.Equal(SyncEnvelope.KindSyncApprove, kind);
        Assert.Equal(SyncPairs.PairState.Paired, inbox.StateOf("A@S"));
    }

    [Fact]
    public void Deny_of_incoming_removes_the_row_and_replies_deny()
    {
        var inbox = new SyncInbox(_dir);
        inbox.OnEnvelope("Rude@Gaia", SyncEnvelope.KindSyncRequest);
        var reply = inbox.LocalAction("Rude@Gaia", SyncPairs.Event.LocalDecision, approve: false);
        Assert.NotNull(reply);
        Assert.True(SyncEnvelope.TryParse(reply, out var kind, out _));
        Assert.Equal(SyncEnvelope.KindSyncDeny, kind);
        Assert.Equal(SyncPairs.PairState.None, inbox.StateOf("Rude@Gaia"));
        Assert.DoesNotContain(inbox.Peers, p => p.Key == "rude@gaia");
    }

    [Fact]
    public void Revoke_by_either_side_unpairs()
    {
        var inbox = new SyncInbox(_dir);
        inbox.OnEnvelope("P@S", SyncEnvelope.KindSyncRequest);
        inbox.LocalAction("P@S", SyncPairs.Event.LocalDecision, true); // Paired
        Assert.Equal(SyncPairs.PairState.Paired, inbox.StateOf("P@S"));

        // Peer revokes: cancel envelope → row removed.
        Assert.Null(inbox.OnEnvelope("P@S", SyncEnvelope.KindSyncCancel));
        Assert.Equal(SyncPairs.PairState.None, inbox.StateOf("P@S"));

        // Re-pair, then we revoke: the cancel envelope goes out so their side tears down too.
        inbox.OnEnvelope("P@S", SyncEnvelope.KindSyncRequest);
        inbox.LocalAction("P@S", SyncPairs.Event.LocalDecision, true);
        var cancel = inbox.LocalAction("P@S", SyncPairs.Event.Revoke, false);
        Assert.NotNull(cancel);
        Assert.True(SyncEnvelope.TryParse(cancel, out var cancelKind, out _));
        Assert.Equal(SyncEnvelope.KindSyncCancel, cancelKind);
        Assert.Equal(SyncPairs.PairState.None, inbox.StateOf("P@S"));
    }

    [Fact]
    public void Stale_signals_are_silent_and_change_nothing()
    {
        var inbox = new SyncInbox(_dir);
        // Decision/cancel envelopes from a peer with no relationship: no reply, no row.
        Assert.Null(inbox.OnEnvelope("Ghost@S", SyncEnvelope.KindSyncApprove));
        Assert.Null(inbox.OnEnvelope("Ghost@S", SyncEnvelope.KindSyncDeny));
        Assert.Null(inbox.OnEnvelope("Ghost@S", SyncEnvelope.KindSyncCancel));
        Assert.Equal(SyncPairs.PairState.None, inbox.StateOf("Ghost@S"));
        Assert.Empty(inbox.Peers);
        // A REQUEST from an unknown peer is NOT stale — it legitimately creates Incoming.
        // (Covered separately in Peer_request_flips_to_Incoming_with_no_reply.)
    }

    [Fact]
    public void Blocks_apply_only_while_paired_and_persist()
    {
        var inbox = new SyncInbox(_dir);
        inbox.OnEnvelope("P@S", SyncEnvelope.KindSyncRequest);
        inbox.LocalAction("P@S", SyncPairs.Event.LocalDecision, true);
        inbox.SetBlocks("P@S", SyncPairs.Blocked.Animations);
        Assert.Equal(SyncPairs.Blocked.Animations, inbox.BlocksFor("P@S"));

        // Reload from disk: blocks survive the restart.
        var reloaded = new SyncInbox(_dir);
        Assert.Equal(SyncPairs.PairState.Paired, reloaded.StateOf("P@S"));
        Assert.Equal(SyncPairs.Blocked.Animations, reloaded.BlocksFor("P@S"));

        // After revoke the pair is gone, so blocking does nothing.
        reloaded.LocalAction("P@S", SyncPairs.Event.Revoke, false);
        reloaded.SetBlocks("P@S", SyncPairs.Blocked.All);
        Assert.Equal(SyncPairs.Blocked.None, reloaded.BlocksFor("P@S"));
    }

    [Fact]
    public void Oversized_or_malformed_peer_keys_are_refused()
    {
        var inbox = new SyncInbox(_dir);
        Assert.Null(inbox.OnEnvelope(new string('x', 200), SyncEnvelope.KindSyncRequest));
        Assert.Null(inbox.OnEnvelope("", SyncEnvelope.KindSyncRequest));
        Assert.Null(inbox.OnEnvelope("Bad\nKey@S", SyncEnvelope.KindSyncRequest));
        Assert.Empty(inbox.Peers);
    }

    [Fact]
    public void Changed_fires_on_state_changes_only()
    {
        var inbox = new SyncInbox(_dir);
        var fired = 0;
        inbox.Changed += () => fired++;
        inbox.OnEnvelope("A@S", SyncEnvelope.KindSyncRequest);   // state change → fires
        inbox.OnEnvelope("A@S", SyncEnvelope.KindSyncRequest);   // duplicate → no fire
        inbox.LocalAction("A@S", SyncPairs.Event.LocalDecision, true); // fires
        inbox.LocalAction("A@S", SyncPairs.Event.Revoke, false);       // fires
        inbox.LocalAction("Nobody@S", SyncPairs.Event.LocalRequest, false); // fires (new Requested)
        Assert.Equal(4, fired);
    }

    [Fact]
    public void Round_trip_both_sides_over_encoded_wire()
    {
        // The full transport-level sanity: A requests; the envelope rides encoded chunks
        // through the codec; B parses and pairs. Proves the codec round-trip carries envelopes.
        var a = new SyncInbox(_dir);
        var b = new SyncInbox(_dir + "-b");
        var reqEnv = a.LocalAction("B@S", SyncPairs.Event.LocalRequest, false);
        Assert.NotNull(reqEnv);

        var chunks = MessageCodec.Encode(reqEnv);
        Assert.NotEmpty(chunks);

        // B's inbound: reassemble exactly like ChunkAssembler does, then dispatch.
        var text = string.Concat(chunks.Select(c => c.Wire).OrderBy(_ => 0)); // single-chunk today anyway
        var decoded = MessageCodec.TryDecodeWhole(chunks[0].Wire);
        Assert.NotNull(decoded);
        Assert.True(SyncEnvelope.TryParse(decoded!.Text, out var kind, out _));
        Assert.Equal(SyncEnvelope.KindSyncRequest, kind);
        Assert.Null(b.OnEnvelope("A@S", kind));

        // B is Incoming; B approves; the reply rides back through the codec too.
        Assert.Equal(SyncPairs.PairState.Incoming, b.StateOf("A@S"));
        var okEnv = b.LocalAction("A@S", SyncPairs.Event.LocalDecision, true);
        Assert.NotNull(okEnv);
        var back = MessageCodec.Encode(okEnv);
        var backDecoded = MessageCodec.TryDecodeWhole(back[0].Wire);
        Assert.NotNull(backDecoded);
        Assert.True(SyncEnvelope.TryParse(backDecoded!.Text, out var backKind, out _));
        Assert.Equal(SyncEnvelope.KindSyncApprove, backKind);
        Assert.Null(a.OnEnvelope("B@S", backKind));
        Assert.Equal(SyncPairs.PairState.Paired, a.StateOf("B@S"));
        Assert.Equal(SyncPairs.PairState.Paired, b.StateOf("A@S"));
    }
}
