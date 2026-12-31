using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// Offline tests for the Glamourer status cache + work guard (0.1.56 fix). GET /status and
/// GET /job serve these cached values synchronously — they must never need a live framework hop,
/// and overlapping Glamourer work must not multiply hops onto the game thread.
/// </summary>
public class GlamourerStatusCacheTests
{
    private static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(3);

    [Fact]
    public void Fresh_cache_is_unavailable_unknown_and_stale()
    {
        var cache = new GlamourerStatusCache();
        Assert.False(cache.Available);
        Assert.Null(cache.Character);
        Assert.False(cache.HasSnapshot);
        Assert.Equal(default, cache.UpdatedUtc);
        Assert.True(cache.IsStale(DateTime.UtcNow, MaxAge));
    }

    [Fact]
    public void UpdateAvailability_stores_both_values_and_marks_not_stale()
    {
        var cache = new GlamourerStatusCache();
        cache.UpdateAvailability(true, "Y'shtola");

        Assert.True(cache.Available);
        Assert.Equal("Y'shtola", cache.Character);
        Assert.True(cache.HasSnapshot);
        Assert.NotEqual(default, cache.UpdatedUtc);
        Assert.False(cache.IsStale(cache.UpdatedUtc, MaxAge));
    }

    [Fact]
    public void Unavailable_poll_keeps_the_previous_character_name()
    {
        var cache = new GlamourerStatusCache();
        cache.UpdateAvailability(true, "Y'shtola");
        cache.UpdateAvailability(false);

        Assert.False(cache.Available);
        Assert.Equal("Y'shtola", cache.Character);
        Assert.True(cache.HasSnapshot);
    }

    [Fact]
    public void UpdateCharacter_does_not_change_availability()
    {
        var cache = new GlamourerStatusCache();
        cache.UpdateAvailability(true, "A");
        cache.UpdateCharacter("B");

        Assert.True(cache.Available);
        Assert.Equal("B", cache.Character);
    }

    [Fact]
    public void UpdateCharacter_with_null_is_a_noop()
    {
        var cache = new GlamourerStatusCache();
        cache.UpdateAvailability(true, "A");
        cache.UpdateCharacter(null);

        Assert.Equal("A", cache.Character);
    }

    [Fact]
    public void Cache_goes_stale_after_max_age()
    {
        var cache = new GlamourerStatusCache();
        cache.UpdateAvailability(true, "A");

        var justUnder = cache.UpdatedUtc + TimeSpan.FromMilliseconds(2999);
        var at = cache.UpdatedUtc + MaxAge;
        Assert.False(cache.IsStale(justUnder, MaxAge));
        Assert.True(cache.IsStale(at, MaxAge));
    }

    [Fact]
    public void Refresh_claim_is_exclusive_and_released()
    {
        var cache = new GlamourerStatusCache();
        var now = DateTime.UtcNow;

        Assert.True(cache.TryBeginRefresh(now, MaxAge));   // first claim wins
        Assert.False(cache.TryBeginRefresh(now, MaxAge));  // concurrent claim refused
        cache.ReleaseRefresh();
        Assert.True(cache.TryBeginRefresh(now, MaxAge));   // claimable again
        cache.ReleaseRefresh();
    }

    [Fact]
    public void Fresh_cache_refuses_a_refresh_claim()
    {
        var cache = new GlamourerStatusCache();
        cache.UpdateAvailability(true, "A");
        Assert.False(cache.TryBeginRefresh(cache.UpdatedUtc + TimeSpan.FromSeconds(1), MaxAge));
        Assert.True(cache.TryBeginRefresh(cache.UpdatedUtc + MaxAge, MaxAge));
    }

    [Fact]
    public void Work_guard_allows_one_holder_at_a_time()
    {
        using var guard = new GlamourerWorkGuard();
        Assert.False(guard.IsBusy);

        var lease = guard.TryEnter();
        Assert.NotNull(lease);
        Assert.True(guard.IsBusy);
        Assert.Null(guard.TryEnter());   // second concurrent caller is refused

        lease!.Dispose();
        Assert.False(guard.IsBusy);

        using var again = guard.TryEnter();
        Assert.True(guard.IsBusy);
    }

    [Fact]
    public async Task Work_guard_EnterAsync_waits_then_succeeds()
    {
        using var guard = new GlamourerWorkGuard();
        var first = guard.TryEnter();
        Assert.NotNull(first);

        var waiter = guard.EnterAsync(TimeSpan.FromSeconds(2));
        Assert.False(waiter.IsCompleted);   // held by `first`

        first!.Dispose();
        var lease = await waiter;
        Assert.NotNull(lease);
        Assert.True(guard.IsBusy);
        lease!.Dispose();
        Assert.False(guard.IsBusy);
    }

    [Fact]
    public async Task Work_guard_EnterAsync_times_out_when_held()
    {
        using var guard = new GlamourerWorkGuard();
        using var held = guard.TryEnter();
        Assert.NotNull(held);

        var lease = await guard.EnterAsync(TimeSpan.FromMilliseconds(50));
        Assert.Null(lease);
    }

    [Fact]
    public async Task Work_guard_concurrent_enter_serialises_all_holders()
    {
        using var guard = new GlamourerWorkGuard();
        var active = 0;
        var maxActive = 0;
        var order = new List<int>();

        var tasks = Enumerable.Range(0, 8).Select(i => Task.Run(async () =>
        {
            using var lease = await guard.EnterAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(lease);
            var n = Interlocked.Increment(ref active);
            lock (order)
            {
                maxActive = Math.Max(maxActive, n);
                order.Add(i);
            }
            await Task.Delay(10);
            Interlocked.Decrement(ref active);
        })).ToArray();

        await Task.WhenAll(tasks);
        Assert.Equal(1, maxActive);
        Assert.Equal(8, order.Count);
    }
}
