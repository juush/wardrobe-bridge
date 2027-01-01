using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// The tablet -> app marketplace link queue: capacity ring (8, drop-oldest), consecutive-
/// duplicate dedupe, Snapshot is a non-draining copy, Ack removes by id. Pure BCL, no clock.
/// </summary>
public class PendingLinkQueueTests
{
    private const string Xma = "https://xivmodarchive.com/modid/1";
    private const string Helio = "https://heliosphere.app/mod/2";
    private const string Glam = "https://glamourdresser.com/guides/x";

    [Fact]
    public void Enqueue_returns_an_entry_and_snapshot_shows_it_without_draining()
    {
        var q = new PendingLinkQueue();
        var entry = q.Enqueue(Xma);
        Assert.Equal(Xma, entry.Url);
        Assert.False(string.IsNullOrEmpty(entry.Id));
        Assert.True(entry.SharedAtUtc <= DateTime.UtcNow);

        var first = q.Snapshot();
        Assert.Single(first);
        Assert.Equal(entry, first[0]);
        // A second poll before any ack still sees the link — Snapshot never drains.
        Assert.Single(q.Snapshot());
    }

    [Fact]
    public void Consecutive_duplicate_enqueue_is_a_no_op()
    {
        var q = new PendingLinkQueue();
        var a = q.Enqueue(Xma);
        var b = q.Enqueue(Xma);
        Assert.Equal(a.Id, b.Id);
        Assert.Single(q.Snapshot());
    }

    [Fact]
    public void Non_consecutive_repeat_is_queued_again()
    {
        var q = new PendingLinkQueue();
        q.Enqueue(Xma);
        q.Enqueue(Helio);
        q.Enqueue(Xma);
        var snap = q.Snapshot();
        Assert.Equal(3, snap.Count);
        Assert.Equal(Xma, snap[0].Url);
        Assert.Equal(Xma, snap[2].Url);
    }

    [Fact]
    public void Capacity_drops_the_oldest_when_full()
    {
        var q = new PendingLinkQueue();
        for (var i = 0; i < PendingLinkQueue.Capacity; i++)
            q.Enqueue($"https://xivmodarchive.com/modid/{i}");
        Assert.Equal(PendingLinkQueue.Capacity, q.Snapshot().Count);

        q.Enqueue("https://unvaulted.lol/mod/99");
        var snap = q.Snapshot();
        Assert.Equal(PendingLinkQueue.Capacity, snap.Count);
        // The oldest (modid/0) was evicted; the newest is at the tail.
        Assert.DoesNotContain(snap, p => p.Url.EndsWith("/modid/0"));
        Assert.Equal("https://unvaulted.lol/mod/99", snap[^1].Url);
    }

    [Fact]
    public void Ack_removes_the_given_ids_and_reports_whether_anything_changed()
    {
        var q = new PendingLinkQueue();
        var a = q.Enqueue(Xma);
        var b = q.Enqueue(Helio);
        Assert.True(q.Ack(new[] { a.Id }));
        Assert.False(q.Ack(new[] { a.Id })); // already drained: no-op
        var snap = q.Snapshot();
        Assert.Equal(b.Id, Assert.Single(snap).Id);
        Assert.True(q.Ack(b.Id));
        Assert.Empty(q.Snapshot());
    }

    [Fact]
    public void Ack_of_unknown_or_empty_ids_is_false_and_changes_nothing()
    {
        var q = new PendingLinkQueue();
        q.Enqueue(Xma);
        Assert.False(q.Ack(Array.Empty<string>()));
        Assert.False(q.Ack(new[] { "nope" }));
        Assert.False(q.Ack((IEnumerable<string>?)null));
        Assert.Single(q.Snapshot());
    }

    [Fact]
    public void Snapshot_is_a_copy_the_caller_cannot_use_to_mutate_the_queue()
    {
        var q = new PendingLinkQueue();
        q.Enqueue(Xma);
        var snap = q.Snapshot();
        Assert.IsNotType<List<PendingLink>>(snap);
        Assert.Single(q.Snapshot());
    }
}

/// <summary>
/// The app-alive heartbeat: Touch stamps a monotonic clock, IsRecentlyAlive is a pure age test
/// with no real clock, a never-touched heartbeat is not alive, a future stamp counts as alive.
/// </summary>
public class AppHeartbeatTests
{
    [Fact]
    public void Never_touched_is_not_alive()
    {
        AppHeartbeat.Reset();
        Assert.False(AppHeartbeat.IsRecentlyAlive(1_000_000, TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public void A_recent_touch_is_alive_and_an_old_one_is_not()
    {
        AppHeartbeat.Reset();
        AppHeartbeat.Touch(1_000_000);
        Assert.True(AppHeartbeat.IsRecentlyAlive(1_000_000 + 29_000, TimeSpan.FromSeconds(30)));
        Assert.False(AppHeartbeat.IsRecentlyAlive(1_000_000 + 31_000, TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public void The_window_default_is_thirty_seconds()
    {
        Assert.Equal(TimeSpan.FromSeconds(30), AppHeartbeat.MaxAge);
    }

    [Fact]
    public void A_future_stamp_counts_as_alive()
    {
        AppHeartbeat.Reset();
        AppHeartbeat.Touch(2_000_000);
        Assert.True(AppHeartbeat.IsRecentlyAlive(1_999_000, TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public void Touch_twice_keeps_the_latest_stamp()
    {
        AppHeartbeat.Reset();
        AppHeartbeat.Touch(100);
        AppHeartbeat.Touch(500);
        Assert.Equal(500, AppHeartbeat.LastTouchedTicks);
        Assert.True(AppHeartbeat.IsRecentlyAlive(1_000, TimeSpan.FromSeconds(30)));
    }
}
