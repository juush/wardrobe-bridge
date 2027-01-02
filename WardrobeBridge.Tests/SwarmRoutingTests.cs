using System.Text.Json;
using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// Pure rules for SWARM SEEDING (a verified blob makes its holder a seeder for other peers of
/// the same transfer): request-id validation, reply first-wins + duplicate suppression,
/// per-peer have-set bookkeeping, bounded-concurrency planning, chunk arithmetic, and the
/// per-peer acceptance gate (a peer that did not accept the offer never serves or is served).
/// </summary>
public class SwarmRoutingTests
{
    private static readonly string H = FileDigest.Sha256Hex(new byte[] { 1, 2, 3 });

    [Fact]
    public void Request_ids_are_lowercase_hex_within_bounds()
    {
        Assert.True(SwarmRouting.IsValidReqId("0123456789abcdef"));
        Assert.False(SwarmRouting.IsValidReqId("0123456")); // < 8
        Assert.True(SwarmRouting.IsValidReqId("01234567"));
        Assert.False(SwarmRouting.IsValidReqId(new string('a', 33)));
        Assert.False(SwarmRouting.IsValidReqId("ABCDEF0123456789")); // uppercase
        Assert.False(SwarmRouting.IsValidReqId("zzzzzzzzzzzzzzzz"));
        Assert.False(SwarmRouting.IsValidReqId(null));
    }

    [Fact]
    public void Per_peer_gate_requires_both_the_key_and_an_accepted_offer()
    {
        // Only a peer that accepted this transfer's offer holds the per-transfer key.
        Assert.True(SwarmRouting.MayServe(holdsTheKey: true, acceptedTheOffer: true));
        Assert.False(SwarmRouting.MayServe(holdsTheKey: true, acceptedTheOffer: false));
        Assert.False(SwarmRouting.MayServe(holdsTheKey: false, acceptedTheOffer: true));
        Assert.False(SwarmRouting.MayServe(holdsTheKey: false, acceptedTheOffer: false));
    }

    [Fact]
    public void Reply_matcher_first_wins_and_suppresses_duplicates()
    {
        var m = new SwarmRouting.ReplyMatcher();
        var t0 = new DateTime(2027, 1, 2, 12, 0, 0, DateTimeKind.Utc);
        Assert.True(m.Register("aaaaaaaaaaaaaaaa", t0));
        Assert.False(m.Register("aaaaaaaaaaaaaaaa", t0)); // same id twice refused
        Assert.True(m.IsPending("aaaaaaaaaaaaaaaa"));

        // First reply wins; a duplicate from another peer is ignored.
        Assert.True(m.Accept("aaaaaaaaaaaaaaaa", t0.AddSeconds(1)));
        Assert.False(m.Accept("aaaaaaaaaaaaaaaa", t0.AddSeconds(1)));
        Assert.False(m.Accept("aaaaaaaaaaaaaaaa", t0.AddSeconds(2)));
        Assert.False(m.IsPending("aaaaaaaaaaaaaaaa"));
        Assert.Equal(1, m.ResolvedCount);
        // Unknown id never wins.
        Assert.False(m.Accept("bbbbbbbbbbbbbbbb", t0));
    }

    [Fact]
    public void Late_reply_past_the_window_is_rejected_and_pending_ids_expire()
    {
        var m = new SwarmRouting.ReplyMatcher();
        var t0 = new DateTime(2027, 1, 2, 12, 0, 0, DateTimeKind.Utc);
        Assert.True(m.Register("cccccccccccccccc", t0));
        var late = t0 + SwarmRouting.ReplyWindow + TimeSpan.FromSeconds(1);
        Assert.Equal(new[] { "cccccccccccccccc" }, m.Expired(late));
        Assert.False(m.Accept("cccccccccccccccc", late));

        Assert.True(m.Register("dddddddddddddddd", t0));
        m.Abandon("dddddddddddddddd");
        Assert.False(m.IsPending("dddddddddddddddd"));
        Assert.False(m.Accept("dddddddddddddddd", t0));
    }

    [Fact]
    public void Reply_matcher_stays_bounded_under_many_requests()
    {
        var m = new SwarmRouting.ReplyMatcher();
        var t0 = new DateTime(2027, 1, 2, 12, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < SwarmRouting.MaxTrackedReqs + 50; i++)
        {
            var id = i.ToString("x16");
            Assert.True(m.Register(id, t0));
            m.Accept(id, t0);
        }
        Assert.True(m.ResolvedCount <= SwarmRouting.MaxTrackedReqs);
    }

    [Fact]
    public void Bounded_concurrency_plan_respects_the_in_flight_cap()
    {
        // Nothing in flight → request up to MaxInFlight (3) in order.
        Assert.Equal(new[] { 0, 1, 2 }, SwarmRouting.NextToRequest(new[] { 0, 1, 2, 3, 4 }, 0));
        // 2 in flight → exactly one more.
        Assert.Equal(new[] { 0 }, SwarmRouting.NextToRequest(new[] { 0, 1, 2 }, 2));
        // At the cap → nothing.
        Assert.Empty(SwarmRouting.NextToRequest(new[] { 0, 1 }, 3));
        // Over the cap → nothing.
        Assert.Empty(SwarmRouting.NextToRequest(new[] { 0, 1 }, 5));
        // Empty needed / null → nothing.
        Assert.Empty(SwarmRouting.NextToRequest(Array.Empty<int>(), 0));
        Assert.Empty(SwarmRouting.NextToRequest(null!, 0));
        // Duplicates collapse; negatives dropped.
        Assert.Equal(new[] { 4, 5 }, SwarmRouting.NextToRequest(new[] { 4, 4, 5, -1 }, 0));
    }

    [Fact]
    public void Chunk_arithmetic_matches_frame_file()
    {
        // 200 KB at 32 KB chunks → 7 frames (6 full + 1 partial).
        const int cs = 32 * 1024;
        long size = 200 * 1024;
        var total = SwarmRouting.ChunkCount(size, cs);
        Assert.Equal(7, total);
        Assert.Equal(cs, SwarmRouting.ChunkLength(size, cs, 0, total));
        Assert.Equal(cs, SwarmRouting.ChunkLength(size, cs, 6 - 1, total));
        Assert.Equal(200 * 1024 - 6 * cs, SwarmRouting.ChunkLength(size, cs, 6, total));
        // Out of range → 0; empty file → 1 chunk.
        Assert.Equal(0, SwarmRouting.ChunkLength(size, cs, 7, total));
        Assert.Equal(1, SwarmRouting.ChunkCount(0, cs));
    }

    [Fact]
    public void Peer_haves_are_monotonic_and_answer_peers_with_a_hash()
    {
        var haves = new SwarmRouting.PeerHaves();
        haves.NoteHave("peerA", H);
        haves.NoteHave("peerA", H); // duplicate harmless
        haves.NoteHave("peerB", H);
        haves.NoteHave("peerC", FileDigest.Sha256Hex(new byte[] { 9 }));
        Assert.Equal(new[] { "peerA", "peerB" }, haves.PeersWith(H));
        Assert.Equal(2, haves.SeederCount(H));
        Assert.Empty(haves.PeersWith("notahash"));
        Assert.Empty(haves.PeersWith(FileDigest.Sha256Hex(new byte[] { 42 })));

        // NoteHaveSet adds a batch.
        haves.NoteHaveSet("peerD", new[] { H });
        Assert.Contains("peerD", haves.PeersWith(H));
        // Remove forgets a peer (unpair).
        haves.Remove("peerB");
        Assert.Equal(new[] { "peerA", "peerD" }, haves.PeersWith(H));
    }

    [Fact]
    public void Swarm_message_validation_and_round_trip()
    {
        var req = new SwarmRouting.SwarmMessage
        {
            Type = "swarm-req", Tx = "0123456789abcdef", Req = "abcdef0123456789", Hash = H, Index = 2,
        };
        Assert.True(SwarmRouting.IsValidRequest(req));
        Assert.False(SwarmRouting.IsValidRequest(null));
        var reqBad = new SwarmRouting.SwarmMessage
        {
            Type = "swarm-req", Tx = "BAD", Req = "abcdef0123456789", Hash = H, Index = 0,
        };
        Assert.False(SwarmRouting.IsValidRequest(reqBad));

        var rep = new SwarmRouting.SwarmMessage
        {
            Type = "swarm-rep", Tx = "0123456789abcdef", Req = "abcdef0123456789", Hash = H, Index = 2, Total = 7, Frame = "AAAA",
        };
        Assert.True(SwarmRouting.IsValidReply(rep));
        Assert.False(SwarmRouting.IsValidReply(new SwarmRouting.SwarmMessage
        {
            Type = "swarm-rep", Tx = "0123456789abcdef", Req = "abcdef0123456789", Hash = H, Index = 2, Total = 7, Frame = null,
        }));
        Assert.False(SwarmRouting.IsValidReply(new SwarmRouting.SwarmMessage
        {
            Type = "swarm-rep", Tx = "0123456789abcdef", Req = "abcdef0123456789", Hash = H, Index = 2, Total = 0, Frame = "AA",
        }));

        var json = SwarmRouting.ToJson(rep)!;
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        Assert.Equal("swarm-rep", r.GetProperty("type").GetString());
        Assert.Equal("abcdef0123456789", r.GetProperty("req").GetString());
        Assert.Equal(7, r.GetProperty("total").GetInt32());
        Assert.Equal("AAAA", r.GetProperty("frame").GetString());
        var back = SwarmRouting.FromJson(json);
        Assert.NotNull(back);
        Assert.Equal(rep.Tx, back!.Tx);
        Assert.Equal(rep.Hash, back.Hash);
        Assert.Equal(rep.Index, back.Index);
        Assert.Null(SwarmRouting.FromJson("not json"));
    }
}
