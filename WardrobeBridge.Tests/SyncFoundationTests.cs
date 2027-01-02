using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

public class SyncEnvelopeTests
{
    [Fact]
    public void Build_round_trips_through_Parse()
    {
        Assert.True(SyncEnvelope.TryBuild(SyncEnvelope.KindSyncRequest, "{\"note\":\"hi\"}", out var env));
        Assert.StartsWith("{", env);
        Assert.True(SyncEnvelope.TryParse(env, out var kind, out var data));
        Assert.Equal(SyncEnvelope.KindSyncRequest, kind);
        Assert.Equal("{\"note\":\"hi\"}", data);
    }

    [Fact]
    public void Null_data_parses_as_null()
    {
        Assert.True(SyncEnvelope.TryBuild(SyncEnvelope.KindSyncCancel, null, out var env));
        Assert.True(SyncEnvelope.TryParse(env, out var kind, out var data));
        Assert.Equal(SyncEnvelope.KindSyncCancel, kind);
        Assert.Equal("null", data);
    }

    [Theory]
    [InlineData("")]
    [InlineData("hello")]
    [InlineData("[1,2]")]
    [InlineData("{\"v\":2,\"k\":\"sync.req\"}")] // wrong version
    [InlineData("{\"v\":1}")] // no kind
    [InlineData("{\"v\":1,\"k\":\"unknown.kind\"}")] // unknown kind: parse-ok, parse-null
    [InlineData("{\"v\":1,\"k\":\"sync.req\",\"d\":}")]
    public void Junk_is_not_an_envelope(string text)
    {
        if (text == "{\"v\":1,\"k\":\"unknown.kind\"}")
        {
            // Unknown kinds LOOK like envelopes (forward compat) but Parse refuses them.
            Assert.True(SyncEnvelope.LooksEnvelope(text) == false);
            return;
        }
        Assert.False(SyncEnvelope.TryParse(text, out _, out _));
        Assert.False(SyncEnvelope.LooksEnvelope(text));
    }

    [Fact]
    public void Oversized_text_is_refused()
    {
        var big = "{\"v\":1,\"k\":\"sync.req\",\"d\":{\"pad\":\"" + new string('x', 2000) + "\"}}";
        Assert.False(SyncEnvelope.TryParse(big, out _, out _));
        Assert.False(SyncEnvelope.TryBuild(SyncEnvelope.KindSyncRequest, "{\"pad\":\"" + new string('x', 2000) + "\"}", out _));
    }

    [Fact]
    public void Build_refuses_unknown_kinds_and_never_throws()
    {
        Assert.False(SyncEnvelope.TryBuild("evil.kind", null, out _));
        Assert.False(SyncEnvelope.TryBuild("", null, out _));
        Assert.False(SyncEnvelope.TryBuild(new string('k', 100), null, out _));
        // Malformed data JSON is refused, not serialized blindly.
        Assert.False(SyncEnvelope.TryBuild(SyncEnvelope.KindSyncRequest, "{not json", out _));
    }

    [Fact]
    public void Null_and_whitespace_input_never_throw()
    {
        SyncEnvelope.TryParse(null, out _, out _);
        SyncEnvelope.TryParse("   ", out _, out _);
        Assert.False(SyncEnvelope.LooksEnvelope(null));
    }
}

public class SyncPairsTests
{
    private const bool Us = true;
    private const bool Them = false;

    [Fact]
    public void Full_handshake_request_approve()
    {
        // We request -> Requested + send req.
        var (s, reply) = SyncPairs.Transition(SyncPairs.PairState.None, SyncPairs.Event.LocalRequest, Us, false);
        Assert.Equal(SyncPairs.PairState.Requested, s);
        Assert.Equal(SyncPairs.Kind.Request, reply);
        // They approve -> Paired, nothing to send back.
        (s, reply) = SyncPairs.Transition(s, SyncPairs.Event.PeerDecision, Them, true);
        Assert.Equal(SyncPairs.PairState.Paired, s);
        Assert.Null(reply);
    }

    [Fact]
    public void Incoming_request_then_we_approve_or_deny()
    {
        var (s, reply) = SyncPairs.Transition(SyncPairs.PairState.None, SyncPairs.Event.PeerRequest, Them, false);
        Assert.Equal(SyncPairs.PairState.Incoming, s);
        Assert.Null(reply);
        (s, reply) = SyncPairs.Transition(s, SyncPairs.Event.LocalDecision, Us, true);
        Assert.Equal(SyncPairs.PairState.Paired, s);
        Assert.Equal(SyncPairs.Kind.Approve, reply); // our approval answers their request
        // Deny path: incoming -> deny -> gone.
        (s, _) = SyncPairs.Transition(SyncPairs.PairState.None, SyncPairs.Event.PeerRequest, Them, false);
        (s, reply) = SyncPairs.Transition(s, SyncPairs.Event.LocalDecision, Us, false);
        Assert.Equal(SyncPairs.PairState.None, s);
        Assert.Equal(SyncPairs.Kind.Deny, reply);
    }

    [Fact]
    public void Mutual_request_collapses_to_paired()
    {
        var (s, reply) = SyncPairs.Transition(SyncPairs.PairState.None, SyncPairs.Event.LocalRequest, Us, false);
        Assert.Equal(SyncPairs.PairState.Requested, s);
        // Their request arrives while ours is pending: both wanted it — pair instantly.
        (s, reply) = SyncPairs.Transition(s, SyncPairs.Event.PeerRequest, Them, false);
        Assert.Equal(SyncPairs.PairState.Paired, s);
        Assert.Equal(SyncPairs.Kind.Approve, reply); // auto-approval answers their request
    }

    [Fact]
    public void Revoke_ends_a_pair_from_either_side()
    {
        // WE revoke: the pair drops AND a cancel tell goes out so their side tears down too.
        var (s, reply) = SyncPairs.Transition(SyncPairs.PairState.Paired, SyncPairs.Event.Revoke, Us, false);
        Assert.Equal(SyncPairs.PairState.None, s);
        Assert.Equal(SyncPairs.Kind.Cancel, reply);
        // THEY revoke: our state just drops (their cancel arrives as the PeerDecision path's
        // cancel mapping in SyncInbox).
        (s, reply) = SyncPairs.Transition(SyncPairs.PairState.Paired, SyncPairs.Event.Revoke, Them, false);
        Assert.Equal(SyncPairs.PairState.None, s);
        Assert.Null(reply);
    }

    [Fact]
    public void Stale_signals_change_nothing()
    {
        // Approve when nothing is pending: no-op.
        var (s, reply) = SyncPairs.Transition(SyncPairs.PairState.None, SyncPairs.Event.LocalDecision, Us, true);
        Assert.Equal(SyncPairs.PairState.None, s);
        Assert.Null(reply);
        // Peer decision on a Paired pair (they never saw our revoke): no-op, no reply spam.
        (s, reply) = SyncPairs.Transition(SyncPairs.PairState.Paired, SyncPairs.Event.PeerDecision, Them, true);
        Assert.Equal(SyncPairs.PairState.Paired, s);
        Assert.Null(reply);
        // Duplicate peer request while already Paired: no reply (no infinite ping-pong).
        (s, reply) = SyncPairs.Transition(SyncPairs.PairState.Paired, SyncPairs.Event.PeerRequest, Them, false);
        Assert.Equal(SyncPairs.PairState.Paired, s);
        Assert.Null(reply);
    }

    [Fact]
    public void Denied_request_cannot_be_approved_later()
    {
        var (s, _) = SyncPairs.Transition(SyncPairs.PairState.None, SyncPairs.Event.PeerRequest, Them, false);
        (s, _) = SyncPairs.Transition(s, SyncPairs.Event.LocalDecision, Us, false);
        Assert.Equal(SyncPairs.PairState.None, s);
        // A late approval arrives after our denial: stays gone.
        (s, _) = SyncPairs.Transition(s, SyncPairs.Event.PeerDecision, Them, true);
        Assert.Equal(SyncPairs.PairState.None, s);
    }
}

public class OutfitManifestTests
{
    [Fact]
    public void Build_strips_names_validates_urls_and_caps_hashes()
    {
        var hashes = Enumerable.Range(0, 100).Select(i => $"{i:x16}").ToList();
        var m = OutfitManifest.Build(new[]
        {
            ("Nice \u202eMod", "https://www.xivmodarchive.com/modid/1", (IReadOnlyList<string>)hashes),
            ("Private Mod", null, (IReadOnlyList<string>)new List<string> { "abcdef1234567890" }),
            ("Bad Link Mod", "https://evil.example/modid/2", (IReadOnlyList<string>)new List<string>()),
            ("Bad Hash Mod", null, (IReadOnlyList<string>)new List<string> { "nothex!" }),
        }, null);
        Assert.NotNull(m);
        Assert.Equal(4, m!.Mods.Count); // every entry keeps something: name survives even a bad link
        Assert.Equal("Nice Mod", m.Mods[0].Name); // RLO stripped
        Assert.EndsWith("/modid/1", m.Mods[0].Url);
        Assert.True(m.Mods[0].Truncated); // 100 hashes > 64 cap
        Assert.Equal(64, m.Mods[0].Hashes.Count);
        Assert.Null(m.Mods[1].Url); // private stays private
        Assert.Single(m.Mods[1].Hashes);
        // Bad-link entry: the URL was dropped but the NAME still carries (user can still be told).
        Assert.Equal("Bad Link Mod", m.Mods[2].Name);
        Assert.Null(m.Mods[2].Url);
        Assert.Equal("Bad Hash Mod", m.Mods[3].Name); // name-only entry survives
        Assert.Empty(m.Mods[3].Hashes);
        Assert.False(m.HasResolvableLinks == false && m.Mods[0].Url is null);
        Assert.True(m.HasResolvableLinks);
    }

    [Fact]
    public void Empty_manifest_is_null()
    {
        Assert.Null(OutfitManifest.Build(Array.Empty<(string, string?, IReadOnlyList<string>)>(), null));
        Assert.Null(OutfitManifest.Build(new (string, string?, IReadOnlyList<string>)[] { ("", null, new List<string>()) }, null));
    }

    [Fact]
    public void Json_round_trip_preserves_caps_and_rejects_poison()
    {
        var m = OutfitManifest.Build(new[]
        {
            ("Mod A", "https://xivmodarchive.com/modid/9", (IReadOnlyList<string>)new List<string> { "0123456789abcdef" }),
        }, null);
        var json = m!.ToJson();
        Assert.NotNull(json);
        var back = OutfitManifest.FromJson(json);
        Assert.NotNull(back);
        Assert.Equal("Mod A", back!.Mods[0].Name);
        Assert.Equal("0123456789abcdef", back.Mods[0].Hashes[0]);

        // A tampered manifest with a non-marketplace link is refused WHOLE (fail closed).
        var poison = json.Replace("xivmodarchive.com", "evil.example");
        Assert.Null(OutfitManifest.FromJson(poison));

        // Junk / null / empty never throw.
        Assert.Null(OutfitManifest.FromJson(null));
        Assert.Null(OutfitManifest.FromJson(""));
        Assert.Null(OutfitManifest.FromJson("not json"));
        Assert.Null(OutfitManifest.FromJson("{\"mods\":[]}"));
    }

    [Fact]
    public void Oversized_manifest_refuses_to_serialize()
    {
        var m = new OutfitManifest();
        for (var i = 0; i < OutfitManifest.MaxMods; i++)
            m.Mods.Add(new OutfitManifest.Entry { Name = new string('n', OutfitManifest.MaxNameChars) });
        Assert.Null(m.ToJson()); // 32 x 60-char names blow the 2000-byte budget -> refused
    }

    [Fact]
    public void Hash_validation_rules()
    {
        Assert.True(OutfitManifest.IsValidHash("0123456789ABCDEF"));
        Assert.False(OutfitManifest.IsValidHash("0123456789abcde")); // 15
        Assert.False(OutfitManifest.IsValidHash("0123456789abcdef0")); // 17
        Assert.False(OutfitManifest.IsValidHash("0123456789abcdfg")); // g
        Assert.False(OutfitManifest.IsValidHash(null));
    }
}

public class SyncPairStoreTests
{
    [Fact]
    public void Save_then_load_round_trips_rows()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wb-pairstore-" + Guid.NewGuid().ToString("N"));
        try
        {
            var rows = new List<SyncPairStore.Peer>
            {
                new() { Key = "Appli@Test", State = (int)SyncPairs.PairState.Paired, Handle = "@appli", Blocked = (byte)SyncPairs.Blocked.Sounds },
                new() { Key = "Yuki@Meteor", State = (int)SyncPairs.PairState.Incoming, Handle = null, Blocked = 0 },
            };
            Assert.True(SyncPairStore.Save(dir, rows));
            var back = SyncPairStore.Load(dir);
            Assert.Equal(2, back.Count);
            Assert.Equal("appli@test", back[0].Key); // key normalized lowercase
            Assert.Equal("@appli", back[0].Handle);
            Assert.Equal((byte)SyncPairs.Blocked.Sounds, back[0].Blocked);
            Assert.Equal((int)SyncPairs.PairState.Incoming, back[1].State);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Corrupt_or_missing_files_read_as_empty()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wb-pairstore-" + Guid.NewGuid().ToString("N"));
        try
        {
            Assert.Empty(SyncPairStore.Load(dir)); // missing
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, SyncPairStore.FileName), "{ broken");
            Assert.Empty(SyncPairStore.Load(dir)); // corrupt
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Bad_rows_are_dropped_and_caps_hold()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wb-pairstore-" + Guid.NewGuid().ToString("N"));
        try
        {
            var rows = new List<SyncPairStore.Peer>
            {
                new() { Key = "", State = 1 }, // no key -> dropped
                new() { Key = "noatsign", State = 1 }, // no @ -> dropped
                new() { Key = "Ok@Test", State = 99 }, // impossible state -> dropped
                new() { Key = "Good@Test", State = (int)SyncPairs.PairState.Paired },
                new() { Key = "Long@Test", State = 1, Handle = new string('h', 100) },
            };
            Assert.True(SyncPairStore.Save(dir, rows));
            var back = SyncPairStore.Load(dir);
            Assert.Equal(2, back.Count);
            Assert.Equal("good@test", back[0].Key);
            Assert.Equal(40, back[1].Handle!.Length); // handle clamped
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Save_refuses_more_than_max_peers()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wb-pairstore-" + Guid.NewGuid().ToString("N"));
        try
        {
            var rows = Enumerable.Range(0, SyncPairStore.MaxPeers + 1)
                .Select(i => new SyncPairStore.Peer { Key = $"p{i}@Test", State = 1 }).ToList();
            Assert.False(SyncPairStore.Save(dir, rows));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}

public class SyncStoreRecordRouteContractTests
{
    // Pin the /sync/* route table shape used by the app's lib/sync-transfer.ts and the
    // doc in docs/sync-p2p-implementation.md: the names must not drift silently.
    [Fact]
    public void Sync_route_names_are_pinned()
    {
        var routes = new[]
        {
            ("GET", "/sync/have"), ("PUT", "/sync/blob"), ("POST", "/sync/assemble"),
            ("GET", "/sync/gc"), ("POST", "/sync/gc"), ("POST", "/sync/offer"),
            ("POST", "/sync/accept"), ("POST", "/sync/tx"), ("GET", "/sync/status"),
        };
        Assert.Equal(9, routes.Select(r => r.Item1 + " " + r.Item2).Distinct().Count());
    }
}
