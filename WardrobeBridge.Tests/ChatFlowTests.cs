using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// The chat flow's pure per-message slide logic: a new arrival glides up from the composer line
/// while older elements glide up to make room (no snap), the send echo's id swap carries the
/// running slide instead of restarting it, and eviction pops the oldest beyond MaxMessages.
/// </summary>
public class ChatFlowTests
{
    private static float[] Offsets(ChatFlow f, string[] ids, float[] heights, float dt = 1f / 60f, float viewport = 300f)
        => f.Step(ids, heights, 4f, viewport, dt);

    [Fact]
    public void New_arrival_starts_at_viewport_bottom_and_eases_up()
    {
        var f = new ChatFlow();
        // One message: its settled slot is anchored to the bottom (viewport 300, slot 60).
        var o1 = Offsets(f, new[] { "a" }, new[] { 60f });
        // Born at the composer line: current == viewport -> offset = 300 - 240 = +60 down
        // (eased a little on frame 1, so in-range rather than exact).
        Assert.InRange(o1[0], 40f, 70f);

        var o2 = Offsets(f, new[] { "a" }, new[] { 60f });
        Assert.True(o2[0] > 0f && o2[0] < o1[0], $"should ease up monotonically: {o2[0]}");

        // Settles exactly at 0 (deadband) after enough frames.
        for (var i = 0; i < 200; i++) Offsets(f, new[] { "a" }, new[] { 60f });
        var oN = Offsets(f, new[] { "a" }, new[] { 60f });
        Assert.Equal(0f, oN[0], 3);
    }

    [Fact]
    public void Older_messages_glide_up_together_with_the_arrival()
    {
        var f = new ChatFlow();
        Offsets(f, new[] { "a" }, new[] { 60f });
        for (var i = 0; i < 200; i++) Offsets(f, new[] { "a" }, new[] { 60f });
        Assert.Equal(0f, Offsets(f, new[] { "a" }, new[] { 60f })[0], 3);

        // A second message arrives below "a": "a"'s settled slot moves UP by the new slot's
        // height + spacing; the drawn position (stale current) is now BELOW that slot, so the
        // offset is POSITIVE — the old bubble is drawn low and rises with the same ease.
        var o = Offsets(f, new[] { "a", "b" }, new[] { 60f, 60f });
        Assert.True(o[0] > 1f, $"old message should glide up (positive = drawn below slot, rising), got {o[0]}");
        Assert.True(o[1] > 1f, $"new message should start near the composer, got {o[1]}");
        for (var i = 0; i < 300; i++) Offsets(f, new[] { "a", "b" }, new[] { 60f, 60f });
        var settled = Offsets(f, new[] { "a", "b" }, new[] { 60f, 60f });
        Assert.Equal(0f, settled[0], 3);
        Assert.Equal(0f, settled[1], 3);
    }

    [Fact]
    public void Echo_id_swap_carries_the_running_slide_instead_of_restarting()
    {
        var f = new ChatFlow();
        // Element "tmp" is mid-slide…
        var o1 = Offsets(f, new[] { "tmp" }, new[] { 60f });
        var mid = Offsets(f, new[] { "tmp" }, new[] { 60f });
        Assert.True(mid[0] < o1[0], "should be easing up");
        // Returned offsets are a pooled snapshot valid through the NEXT Step only; the
        // first frame's array is refilled on the third Step, so hold the VALUE, not the array.
        var first = o1[0];

        // …then the echo swaps the id with the same count: the offset must CONTINUE from
        // where it was (smaller than the first frame), not reset to the birth offset.
        var swapped = Offsets(f, new[] { "real" }, new[] { 60f });
        Assert.True(swapped[0] < first, $"echo swap must carry the slide: got {swapped[0]} vs first {first}");
        var entries = f.Entries;
        Assert.Single(entries);
        Assert.Equal("real", entries[0].Id);
    }

    [Fact]
    public void Messages_beyond_max_pop_off_the_front()
    {
        var f = new ChatFlow();
        var ids = new string[ChatFlow.MaxMessages + 5];
        var hs = new float[ids.Length];
        for (var i = 0; i < ids.Length; i++) { ids[i] = $"m{i}"; hs[i] = 20f; }
        // Enough steps to settle the initial flood.
        for (var i = 0; i < 400; i++) Offsets(f, ids, hs);
        var offsets = Offsets(f, ids, hs);
        Assert.Equal(ChatFlow.MaxMessages, offsets.Length); // capped
        // Only the NEWEST MaxMessages are alive as entries: the evicted ids must be gone.
        var liveIds = f.Entries.Select(e => e.Id).ToHashSet();
        for (var i = 0; i < 5; i++)
            Assert.DoesNotContain($"m{i}", liveIds);
        Assert.Contains($"m{ids.Length - 1}", liveIds);
    }

    [Fact]
    public void Wholesale_history_change_snaps_instead_of_mass_fly_in()
    {
        var f = new ChatFlow();
        for (var i = 0; i < 200; i++) Offsets(f, new[] { "a" }, new[] { 60f });
        // Conversation replaced by a completely different id set: nothing should animate.
        var o = Offsets(f, new[] { "x", "y" }, new[] { 50f, 50f });
        Assert.Equal(0f, o[0], 3);
        Assert.Equal(0f, o[1], 3);
    }

    [Fact]
    public void Reduced_motion_snaps_arrivals_into_place_with_no_slide_or_fade()
    {
        // The global Settings "Reduced motion" preference: a new arrival is at its settled
        // slot on the very first frame (offset exactly 0 — no birth slide from the composer
        // line) and is not Fresh (no arrival fade ramp: the caller's alpha reads as opaque).
        var f = new ChatFlow();
        var ids = new[] { "a", "b" };
        var heights = new[] { 60f, 60f };
        var first = f.Step(ids, heights, 4f, 300f, 1f / 60f, reducedMotion: true);
        Assert.Equal(0f, first[0], 3);
        Assert.Equal(0f, first[1], 3);
        Assert.All(f.Entries, e => Assert.False(e.Fresh));

        // A later arrival into the open chat also lands exactly in place (the older element
        // does not glide up to make room).
        var second = f.Step(new[] { "a", "b", "c" }, new[] { 60f, 60f, 60f }, 4f, 300f, 1f / 60f, reducedMotion: true);
        Assert.All(second, o => Assert.Equal(0f, o, 3));

        // And the toggle is live per call: the same flow eases again when motion is allowed.
        var eased = f.Step(new[] { "a", "b", "c", "d" }, new[] { 60f, 60f, 60f, 60f }, 4f, 300f, 1f / 60f, reducedMotion: false);
        Assert.Contains(eased, o => MathF.Abs(o) > 0.5f);
    }

    [Fact]
    public void Frame_hitch_is_clamped_so_elements_cannot_teleport()
    {
        var f = new ChatFlow();
        Offsets(f, new[] { "a" }, new[] { 60f });
        // A 5-second hitch (dt=5s) must move the element no further than MaxDt's worth.
        var before = f.Entries[0].Current;
        Offsets(f, new[] { "a" }, new[] { 60f }, dt: 5f);
        var after = f.Entries[0].Current;
        // Slot target is the bottom anchor: viewport 300 - slot 60 = 240.
        var k = 1f - MathF.Exp(-ChatFlow.EaseRate * ChatFlow.MaxDt);
        Assert.Equal(before + (240f - before) * k, after, 2);
    }
}
