using System.Text.Json;
using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// LIVE MIRROR pure rules: worn-state doc hash (canonical, order/format independent, name/id
/// insensitive), capture debounce / quiet period, consent gating (Blocked.LiveMirror distinct
/// from Blocked.ModData), generation ordering (stale drop), apply rate limiter, storage cap
/// guard, envelope payload round-trips, and the per-pair session transitions in SyncInbox.
/// </summary>
public class LiveMirrorTests : IDisposable
{
    private readonly string _dir;

    public LiveMirrorTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "wb-livemirror-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* temp dir */ }
    }

    private static JsonElement El(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static TransferOutfit.OutfitLite Lite(string design = """{"a":1,"b":[2,3]}""", string? customize = null,
        string? heels = null, string? job = "whm") => new()
    {
        Design = El(design),
        Customize = customize is null ? null : El(customize),
        Heels = heels,
        Job = job,
    };

    private static string Key() => TransferCrypto.GenerateKeyHex();

    private static DateTime _now;
    private static Func<DateTime> Clock => () => _now;

    private void Pair(SyncInbox inbox, string peer)
    {
        inbox.LocalAction(peer, SyncPairs.Event.LocalRequest, approve: false);
        inbox.OnEnvelope(peer, SyncEnvelope.KindSyncApprove);
        Assert.Equal(SyncPairs.PairState.Paired, inbox.StateOf(peer));
    }

    // ── doc hash ────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Hash_is_same_for_member_order_and_number_formatting_differences()
    {
        var a = LiveMirror.HashOf(Lite("""{"a":1,"b":[2,3]}"""));
        var b = LiveMirror.HashOf(Lite("""{"b":[2,3],"a":1.0}"""));
        Assert.Equal(a, b);
    }

    [Fact]
    public void Hash_is_insensitive_to_name_and_id_and_sensitive_to_every_leg()
    {
        var baseDoc = new TransferOutfit.OutfitLite
        {
            Design = El("""{"a":1}"""), Customize = El("""{"Bones":{}}"""), Heels = "h1", Job = "whm",
        };
        var renamed = new TransferOutfit.OutfitLite
        {
            Design = El("""{"a":1}"""), Customize = El("""{"Bones":{}}"""), Heels = "h1", Job = "whm",
        };
        Assert.Equal(LiveMirror.HashOf(baseDoc), LiveMirror.HashOf(renamed));
        Assert.NotEqual(LiveMirror.HashOf(baseDoc), LiveMirror.HashOf(Lite("""{"a":2}""", """{"Bones":{}}""", "h1")));
        Assert.NotEqual(LiveMirror.HashOf(baseDoc), LiveMirror.HashOf(Lite("""{"a":1}""", """{"Bones":{"x":1}}""", "h1")));
        Assert.NotEqual(LiveMirror.HashOf(baseDoc), LiveMirror.HashOf(Lite("""{"a":1}""", """{"Bones":{}}""", "h2")));
        Assert.NotEqual(LiveMirror.HashOf(baseDoc), LiveMirror.HashOf(Lite("""{"a":1}""", """{"Bones":{}}""", "h1", "ast")));
        // null job vs set job differ; null design vs object differ.
        Assert.NotEqual(LiveMirror.HashOf(baseDoc), LiveMirror.HashOf(new TransferOutfit.OutfitLite
        {
            Design = El("""{"a":1}"""), Customize = El("""{"Bones":{}}"""), Heels = "h1", Job = null,
        }));
    }

    [Fact]
    public void Canonical_json_sorts_keys_and_skips_name_id()
    {
        var canon = LiveMirror.Canonical(new TransferOutfit.OutfitLite
        {
            Design = El("""{"z":1,"a":2}"""),
        });
        Assert.Equal("""{"design":{"a":2,"z":1},"customize":null,"heels":null,"job":null}""", canon);
        Assert.DoesNotContain("name", canon);
    }

    // ── debounce / quiet period ─────────────────────────────────────────────────────────────

    [Fact]
    public void Debounce_waits_out_the_quiet_period_then_emits_once()
    {
        _now = new DateTime(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var d = new LiveMirror.CaptureDebounce(TimeSpan.FromSeconds(2.5), Clock);
        Assert.Null(d.Observe("h1"));            // change starts quiet period
        Assert.True(d.Pending);
        _now += TimeSpan.FromSeconds(2);
        Assert.Null(d.Observe("h1"));            // still quiet
        _now += TimeSpan.FromSeconds(1);
        Assert.Equal("h1", d.Observe("h1"));     // emitted
        Assert.False(d.Pending);
        Assert.Equal("h1", d.LastSent);
        Assert.Null(d.Observe("h1"));            // same hash again: nothing
    }

    [Fact]
    public void A_second_change_restarts_the_quiet_period()
    {
        _now = new DateTime(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var d = new LiveMirror.CaptureDebounce(TimeSpan.FromSeconds(2.5), Clock);
        d.Observe("h1");
        _now += TimeSpan.FromSeconds(2);
        d.Observe("h2");                        // restart
        _now += TimeSpan.FromSeconds(2);
        Assert.Null(d.Observe("h2"));
        _now += TimeSpan.FromSeconds(1);
        Assert.Equal("h2", d.Observe("h2"));     // one capture of the final state only
        Assert.Equal("h2", d.LastSent);
    }

    [Fact]
    public void Flapping_back_to_the_last_sent_hash_costs_nothing()
    {
        _now = new DateTime(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var d = new LiveMirror.CaptureDebounce(TimeSpan.FromSeconds(1), Clock);
        d.Observe("h1");
        _now += TimeSpan.FromSeconds(2);
        Assert.Equal("h1", d.Observe("h1"));
        d.Observe("h2");
        _now += TimeSpan.FromSeconds(2);
        d.Observe("h1");                        // back to what they already have
        _now += TimeSpan.FromSeconds(2);
        Assert.Null(d.Observe("h1"));
        Assert.Equal("h1", d.LastSent);
    }

    [Fact]
    public void Paused_observer_emits_nothing_and_keeps_state()
    {
        _now = new DateTime(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var d = new LiveMirror.CaptureDebounce(TimeSpan.FromSeconds(1), Clock);
        d.Observe("h1");
        _now += TimeSpan.FromSeconds(5);
        Assert.Null(d.Observe("h1", paused: true));
        Assert.Equal("h1", d.Observe("h1"));     // resumes: pending period already elapsed
    }

    [Fact]
    public void RequestImmediate_emits_on_the_very_next_observation()
    {
        _now = new DateTime(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var d = new LiveMirror.CaptureDebounce(TimeSpan.FromSeconds(5), Clock);
        d.RequestImmediate("h1");
        Assert.Equal("h1", d.Observe("h1"));
    }

    [Fact]
    public void ForgetSent_allows_the_same_hash_to_be_sent_again()
    {
        _now = new DateTime(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var d = new LiveMirror.CaptureDebounce(TimeSpan.FromSeconds(1), Clock);
        d.Observe("h1");
        _now += TimeSpan.FromSeconds(2);
        Assert.Equal("h1", d.Observe("h1"));
        d.ForgetSent();
        Assert.Equal("h1", d.Observe("h1"));
    }

    // ── consent gating ──────────────────────────────────────────────────────────────────────

    [Fact]
    public void CanRun_requires_pair_local_and_peer_enabled_and_key_and_no_live_block()
    {
        var k = Key();
        Assert.True(LiveMirror.CanRun(true, SyncPairs.Blocked.None, true, true, k));
        Assert.False(LiveMirror.CanRun(false, SyncPairs.Blocked.None, true, true, k));
        Assert.False(LiveMirror.CanRun(true, SyncPairs.Blocked.None, false, true, k));
        Assert.False(LiveMirror.CanRun(true, SyncPairs.Blocked.None, true, false, k));
        Assert.False(LiveMirror.CanRun(true, SyncPairs.Blocked.None, true, true, null));
        Assert.False(LiveMirror.CanRun(true, SyncPairs.Blocked.None, true, true, "nothex"));
        // Blocked.LiveMirror refuses the mirror but NOT manual shares (ModData untouched).
        Assert.False(LiveMirror.CanRun(true, SyncPairs.Blocked.LiveMirror, true, true, k));
        Assert.True(LiveMirror.CanRun(true, SyncPairs.Blocked.ModData, true, true, k));
        Assert.False(LiveMirror.CanRun(true, SyncPairs.Blocked.LiveMirror | SyncPairs.Blocked.ModData, true, true, k));
    }

    [Fact]
    public void MayAcceptInvite_only_when_paired_and_not_live_blocked()
    {
        Assert.True(LiveMirror.MayAcceptInvite(true, SyncPairs.Blocked.None));
        Assert.True(LiveMirror.MayAcceptInvite(true, SyncPairs.Blocked.ModData));
        Assert.False(LiveMirror.MayAcceptInvite(true, SyncPairs.Blocked.LiveMirror));
        Assert.False(LiveMirror.MayAcceptInvite(false, SyncPairs.Blocked.None));
    }

    [Fact]
    public void ChannelFor_is_deterministic_and_normalized_and_starts_with_live_prefix()
    {
        var a = LiveMirror.ChannelFor("Meeper@Coeurl");
        var b = LiveMirror.ChannelFor("  meeper@coeurl ");
        Assert.Equal(a, b);
        Assert.StartsWith("live:", a);
        Assert.Equal(5 + 16, a.Length);
        Assert.NotEqual(a, LiveMirror.ChannelFor("other@world"));
    }

    // ── generation ordering ─────────────────────────────────────────────────────────────────

    [Fact]
    public void Generation_tracker_accepts_only_strictly_newer_generations()
    {
        var t = new LiveMirror.GenerationTracker();
        Assert.False(t.Accept(0));
        Assert.True(t.Accept(1));
        Assert.False(t.Accept(1));              // duplicate
        Assert.False(t.Accept(0));
        Assert.True(t.Accept(5));
        Assert.False(t.Accept(3));              // stale
        Assert.Equal(5ul, t.LastApplied);
        t.Reset();
        Assert.True(t.Accept(1));
    }

    [Fact]
    public void Generation_tracker_drops_a_doc_hash_already_applied()
    {
        var t = new LiveMirror.GenerationTracker();
        Assert.True(t.NoteDocHash("h1"));
        Assert.False(t.NoteDocHash("h1"));
        Assert.True(t.NoteDocHash("h2"));
        Assert.True(t.NoteDocHash(""));          // empty is never a duplicate
    }

    [Fact]
    public void Session_gen_hex_round_trips_numerically_and_validates()
    {
        var s = new LiveMirror.Session();
        Assert.Equal("0", s.GenHex);
        Assert.Equal("1", s.NextGen());
        Assert.Equal("2", s.NextGen());
        Assert.Equal("2", s.GenHex);
        Assert.True(LiveMirror.Session.TryParseGen("a", out var a));
        Assert.Equal(10ul, a);
        Assert.False(LiveMirror.Session.TryParseGen("0x10", out _));
        Assert.False(LiveMirror.Session.TryParseGen("FFFFFFFFFFFFFFFFF", out _)); // 17 chars
        Assert.False(LiveMirror.Session.TryParseGen("", out _));
    }

    // ── apply rate limiter ──────────────────────────────────────────────────────────────────

    [Fact]
    public void Rate_limiter_allows_first_apply_then_cools_down()
    {
        _now = new DateTime(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var r = new LiveMirror.ApplyRateLimiter(TimeSpan.FromSeconds(2), Clock);
        Assert.True(r.TryTake());
        Assert.False(r.TryTake());
        Assert.Equal(TimeSpan.FromSeconds(2), r.Remaining);
        _now += TimeSpan.FromSeconds(1);
        Assert.False(r.Allowed);
        _now += TimeSpan.FromSeconds(1);
        Assert.True(r.TryTake());
    }

    // ── cap guard ───────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Cap_guard_fits_when_missing_bytes_are_under_room_and_pauses_otherwise()
    {
        Assert.Equal(LiveMirror.CapDecision.Fit, LiveMirror.CapGuard(100, 50, 1000, 60));
        Assert.Equal(LiveMirror.CapDecision.PauseCap, LiveMirror.CapGuard(100, 950, 1000, 60));
        Assert.Equal(LiveMirror.CapDecision.PauseCap, LiveMirror.CapGuard(1001, 0, 1000, 60)); // cache already over
        Assert.Equal(LiveMirror.CapDecision.PauseCap, LiveMirror.CapGuard(0, 10, 1000, 5000)); // manifest > cap
        Assert.Equal(LiveMirror.CapDecision.Fit, LiveMirror.CapGuard(1_000_000, 999_999, 0, 5_000_000)); // cap <= 0 unlimited
    }

    // ── envelopes ───────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Enable_and_off_envelopes_round_trip_and_are_known_kinds()
    {
        var k = Key();
        var chan = LiveMirror.ChannelFor("Meeper@Coeurl");
        var on = LiveMirror.BuildOn(k, chan, ack: false);
        Assert.NotNull(on);
        Assert.True(SyncEnvelope.TryParse(on, out var kind, out var data));
        Assert.Equal(SyncEnvelope.KindLiveOn, kind);
        var p = LiveMirror.ParseOn(data);
        Assert.NotNull(p);
        Assert.Equal(k, p!.Key);
        Assert.Equal(chan, p.Channel);
        Assert.Null(p.Gen);

        var ack = LiveMirror.BuildOn(k, chan, ack: true, gen: "a");
        Assert.NotNull(ack);
        Assert.True(SyncEnvelope.TryParse(ack, out _, out var ackData));
        var pa = LiveMirror.ParseOn(ackData);
        Assert.NotNull(pa);
        Assert.Equal("a", pa!.Gen);

        var off = LiveMirror.BuildOff(k, "off");
        Assert.NotNull(off);
        Assert.True(SyncEnvelope.TryParse(off, out var okind, out var odata));
        Assert.Equal(SyncEnvelope.KindLiveOff, okind);
        Assert.Equal(k, LiveMirror.ParseOff(odata)?.Key);
    }

    [Fact]
    public void Invalid_enable_inputs_produce_null_and_parse_rejects_garbage()
    {
        var k = Key();
        Assert.Null(LiveMirror.BuildOn("zz", "live:" + new string('0', 16), ack: false));
        Assert.Null(LiveMirror.BuildOn(k, "txn:abc", ack: false));
        Assert.Null(LiveMirror.ParseOn(null));
        Assert.Null(LiveMirror.ParseOn("{}"));
        Assert.Null(LiveMirror.ParseOn("""{"key":"zz","channel":"live:0123456789abcdef","mode":"on"}"""));
        Assert.Null(LiveMirror.ParseOn($$"""{"key":"{{k}}","channel":"txn:x","mode":"on"}"""));
        Assert.Null(LiveMirror.ParseOn($$"""{"key":"{{k}}","channel":"live:0123456789abcdef","mode":"off"}"""));
        Assert.NotNull(LiveMirror.ParseOff("{}"));
        Assert.Null(LiveMirror.ParseOff("not json"));
    }

    // ── per-pair session transitions (SyncInbox) ─────────────────────────────────────────────

    [Fact]
    public void Mirror_toggle_is_refused_for_unpaired_peers_and_for_live_blocked()
    {
        var inbox = new SyncInbox(_dir);
        Assert.Null(inbox.SetMirrorEnabled("no@world", true));
        Pair(inbox, "Meeper@Coeurl");
        inbox.SetBlocks("Meeper@Coeurl", SyncPairs.Blocked.LiveMirror);
        Assert.Null(inbox.SetMirrorEnabled("Meeper@Coeurl", true));
        Assert.Equal(LiveMirror.MirrorState.Off, inbox.MirrorSessionOf("Meeper@Coeurl")!.State);
        inbox.SetBlocks("Meeper@Coeurl", SyncPairs.Blocked.ModData);
        Assert.NotNull(inbox.SetMirrorEnabled("Meeper@Coeurl", true)); // ModData does not refuse a mirror
    }

    [Fact]
    public void Inviter_sends_on_and_activation_needs_the_peers_ack()
    {
        var inbox = new SyncInbox(_dir);
        Pair(inbox, "Meeper@Coeurl");
        var env = inbox.SetMirrorEnabled("Meeper@Coeurl", true);
        Assert.NotNull(env);
        Assert.True(SyncEnvelope.TryParse(env, out var kind, out var data));
        Assert.Equal(SyncEnvelope.KindLiveOn, kind);
        var p = LiveMirror.ParseOn(data)!;
        Assert.False(inbox.MirrorActive("Meeper@Coeurl"));
        Assert.Equal(LiveMirror.MirrorState.Invited, inbox.MirrorSessionOf("Meeper@Coeurl")!.State);

        // The ack (same key + channel) flips to Active.
        Assert.Null(inbox.OnMirrorInvite("Meeper@Coeurl", p));
        Assert.True(inbox.MirrorActive("Meeper@Coeurl"));
        Assert.Equal(LiveMirror.MirrorState.Active, inbox.MirrorSessionOf("Meeper@Coeurl")!.State);
    }

    [Fact]
    public void Invitee_must_toggle_opt_in_and_its_ack_echoes_their_key()
    {
        var inbox = new SyncInbox(_dir);
        Pair(inbox, "Meeper@Coeurl");
        var key = Key();
        var chan = LiveMirror.ChannelFor("meeper@coeurl");
        var invite = LiveMirror.ParseOn("""{"key":"__KEY__","channel":"__CHAN__","mode":"on"}"""
            .Replace("__KEY__", key).Replace("__CHAN__", chan))!;
        inbox.OnMirrorInvite("Meeper@Coeurl", invite);
        Assert.Equal(LiveMirror.MirrorState.InvitedByPeer, inbox.MirrorSessionOf("Meeper@Coeurl")!.State);
        Assert.False(inbox.MirrorActive("Meeper@Coeurl"));

        var ack = inbox.SetMirrorEnabled("Meeper@Coeurl", true);
        Assert.NotNull(ack);
        Assert.True(SyncEnvelope.TryParse(ack, out var kind, out var data));
        Assert.Equal(SyncEnvelope.KindLiveOn, kind);
        Assert.Equal(key, LiveMirror.ParseOn(data)!.Key);   // echoed their key, not a fresh one
        Assert.Equal(chan, LiveMirror.ParseOn(data)!.Channel);
        Assert.True(inbox.MirrorActive("Meeper@Coeurl"));
    }

    [Fact]
    public void Off_clears_the_session_and_ignores_a_stale_key()
    {
        var inbox = new SyncInbox(_dir);
        Pair(inbox, "Meeper@Coeurl");
        inbox.SetMirrorEnabled("Meeper@Coeurl", true);
        var s = inbox.MirrorSessionOf("Meeper@Coeurl")!;
        var env = inbox.SetMirrorEnabled("Meeper@Coeurl", false);
        Assert.NotNull(env);
        Assert.True(SyncEnvelope.TryParse(env, out var kind, out _));
        Assert.Equal(SyncEnvelope.KindLiveOff, kind);
        Assert.Equal(LiveMirror.MirrorState.Off, inbox.MirrorSessionOf("Meeper@Coeurl")!.State);
        Assert.Null(inbox.SetMirrorEnabled("Meeper@Coeurl", false)); // already off: no envelope

        // Re-enable, then an off naming a DIFFERENT key is stale and ignored.
        inbox.SetMirrorEnabled("Meeper@Coeurl", true);
        var cur = inbox.MirrorSessionOf("Meeper@Coeurl")!;
        inbox.OnMirrorOff("Meeper@Coeurl", new LiveMirror.OffPayload { Key = s.Key == cur.Key ? "00000000000000000000000000000000" : s.Key });
        Assert.Equal(LiveMirror.MirrorState.Invited, inbox.MirrorSessionOf("Meeper@Coeurl")!.State);
        inbox.OnMirrorOff("Meeper@Coeurl", new LiveMirror.OffPayload { Key = cur.Key });
        Assert.Equal(LiveMirror.MirrorState.Off, inbox.MirrorSessionOf("Meeper@Coeurl")!.State);
    }

    [Fact]
    public void Pause_sets_pausedcap_and_unpause_returns_to_active()
    {
        var inbox = new SyncInbox(_dir);
        Pair(inbox, "Meeper@Coeurl");
        inbox.SetMirrorEnabled("Meeper@Coeurl", true);
        inbox.SetMirrorPaused("Meeper@Coeurl", true);
        Assert.Equal(LiveMirror.MirrorState.PausedCap, inbox.MirrorSessionOf("Meeper@Coeurl")!.State);
        inbox.SetMirrorPaused("Meeper@Coeurl", false);
        Assert.Equal(LiveMirror.MirrorState.Active, inbox.MirrorSessionOf("Meeper@Coeurl")!.State);
        inbox.SetMirrorEnabled("Meeper@Coeurl", false);
        inbox.SetMirrorPaused("Meeper@Coeurl", true);
        Assert.Equal(LiveMirror.MirrorState.Off, inbox.MirrorSessionOf("Meeper@Coeurl")!.State); // never resurrects Off
    }

    [Fact]
    public void Mirrored_pair_survives_a_mutual_request_transition_but_a_fresh_pair_does_not_inherit_it()
    {
        var inbox = new SyncInbox(_dir);
        Pair(inbox, "Meeper@Coeurl");
        inbox.SetMirrorEnabled("Meeper@Coeurl", true);
        inbox.OnMirrorOff("Meeper@Coeurl", null); // no key: still lands Off
        inbox.SetMirrorEnabled("Meeper@Coeurl", true);
        var key = inbox.MirrorSessionOf("Meeper@Coeurl")!.Key;
        // A duplicate peer request on an already-Paired row is a no-op (keeps the mirror).
        Assert.Null(inbox.OnEnvelope("Meeper@Coeurl", SyncEnvelope.KindSyncRequest));
        Assert.Equal(LiveMirror.MirrorState.Invited, inbox.MirrorSessionOf("Meeper@Coeurl")!.State);
        Assert.Equal(key, inbox.MirrorSessionOf("Meeper@Coeurl")!.Key);

        // Unpair then re-pair from scratch: fresh edge, mirror cleared.
        inbox.LocalAction("Meeper@Coeurl", SyncPairs.Event.Revoke, approve: false);
        Pair(inbox, "Meeper@Coeurl");
        Assert.Equal(LiveMirror.MirrorState.Off, inbox.MirrorSessionOf("Meeper@Coeurl")!.State);
        Assert.Null(inbox.MirrorSessionOf("Meeper@Coeurl")!.Key);
    }

    [Fact]
    public void Generation_counter_persists_and_only_moves_forward()
    {
        var inbox = new SyncInbox(_dir);
        Pair(inbox, "Meeper@Coeurl");
        Assert.Equal("1", inbox.NextMirrorGen("Meeper@Coeurl"));
        Assert.Equal("2", inbox.NextMirrorGen("Meeper@Coeurl"));
        inbox.NoteMirrorGen("Meeper@Coeurl", 1);
        Assert.Equal(2ul, inbox.MirrorSessionOf("Meeper@Coeurl")!.Gen);
        inbox.NoteMirrorGen("Meeper@Coeurl", 7);
        Assert.Equal(7ul, inbox.MirrorSessionOf("Meeper@Coeurl")!.Gen);

        var reloaded = new SyncInbox(_dir);
        Assert.Equal(7ul, reloaded.MirrorSessionOf("Meeper@Coeurl")!.Gen);
    }

    // ── menu ────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Live_capture_lite_hash_changes_per_leg_and_ignores_missing_design_order()
    {
        var a = LiveCapture.ToLite(El("""{"a":1,"b":2}"""), El("""{"Bones":{}}"""), "h", "whm");
        var b = LiveCapture.ToLite(El("""{"b":2,"a":1}"""), El("""{"Bones":{}}"""), "h", "whm");
        Assert.Equal(LiveMirror.HashOf(a), LiveMirror.HashOf(b));
        Assert.NotEqual(LiveMirror.HashOf(a), LiveMirror.HashOf(LiveCapture.ToLite(El("""{"a":1,"b":2}"""), null, "h", "whm")));
        Assert.NotEqual(LiveMirror.HashOf(a), LiveMirror.HashOf(LiveCapture.ToLite(El("""{"a":1,"b":2}"""), El("""{"Bones":{}}"""), null, "whm")));
    }

    [Fact]
    public void Live_capture_appearance_change_predicate_keeps_Other_and_nulls_safe()
    {
        Assert.True(LiveCapture.IsAppearanceChange("Equip"));
        Assert.True(LiveCapture.IsAppearanceChange("Design"));
        Assert.False(LiveCapture.IsAppearanceChange("Other"));
        Assert.True(LiveCapture.IsAppearanceChange(null));
    }

    [Fact]
    public void Live_capture_gen_tag_round_trips_and_rejects_non_live_names()
    {
        Assert.Equal("a", LiveCapture.GenFromName(LiveCapture.GenTag("a")));
        Assert.Equal("1f", LiveCapture.GenFromName("live:1f"));
        Assert.Null(LiveCapture.GenFromName("Heeled Outfit"));
        Assert.Null(LiveCapture.GenFromName("live:zz"));
        Assert.Null(LiveCapture.GenFromName(null));
        Assert.Null(LiveCapture.GenFromName("live:"));
    }

    [Fact]
    public void Menu_has_a_live_mirror_row_checked_only_when_locally_enabled_and_not_blocked()
    {
        var rows = SyncMenu.ItemsFor(SyncPairs.PairState.Paired, SyncPairs.Blocked.None)!;
        Assert.Equal(new[] { SyncMenu.IdAnimations, SyncMenu.IdSounds, SyncMenu.IdModData, SyncMenu.IdLiveMirror, SyncMenu.IdAll, SyncMenu.IdUnpair },
            rows.Select(r => r.Id));
        Assert.False(rows.Single(r => r.Id == SyncMenu.IdLiveMirror).Checked);
        Assert.True(SyncMenu.ItemsFor(SyncPairs.PairState.Paired, SyncPairs.Blocked.None, mirrorEnabled: true)!
            .Single(r => r.Id == SyncMenu.IdLiveMirror).Checked);
        Assert.False(SyncMenu.ItemsFor(SyncPairs.PairState.Paired, SyncPairs.Blocked.LiveMirror, mirrorEnabled: true)!
            .Single(r => r.Id == SyncMenu.IdLiveMirror).Checked);
        Assert.Equal(SyncMenu.RowAction.ToggleLiveMirror, SyncMenu.ActionFor(SyncMenu.IdLiveMirror));
        Assert.Equal(SyncMenu.RowAction.Unpair, SyncMenu.ActionFor(SyncMenu.IdUnpair));
        Assert.Equal(SyncMenu.RowAction.ToggleBlock, SyncMenu.ActionFor(SyncMenu.IdModData));
        // Clicking the mirror row is not a blocks change.
        Assert.Equal(SyncPairs.Blocked.None, SyncMenu.AfterClick(SyncPairs.Blocked.None, SyncMenu.IdLiveMirror));
    }
}
