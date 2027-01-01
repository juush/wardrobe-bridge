using System;
using System.Collections.Generic;
using System.Linq;
using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// The friend picker's cache policy: a good read holds for the cache TTL, an EMPTY read (the
/// picker's "friends list isn't populating" bug) must not pin the empty list for that TTL — it
/// retries after a short backoff, and the picker's open invalidates it for an immediate read.
/// </summary>
public class FriendListCacheTests
{
    private static readonly DateTime T0 = new(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static List<FriendEntry> Friends(params string[] names)
        => names.Select(n =>
        {
            var at = n.IndexOf('@');
            return new FriendEntry(n.ToLowerInvariant(), n[..at], n[(at + 1)..], Online: true);
        }).ToList();

    [Fact]
    public void A_fresh_cache_answers_for_itself_for_the_whole_ttl()
    {
        var cache = new FriendListCache();
        Assert.False(cache.IsFresh(T0)); // never read yet: the first read is due
        cache.Apply(T0, Friends("Aoi@Siren"));

        Assert.True(cache.IsFresh(T0.AddSeconds(FriendListCache.CacheSeconds - 1)));
        Assert.False(cache.IsFresh(T0.AddSeconds(FriendListCache.CacheSeconds + 1)));
    }

    [Fact]
    public void A_good_read_is_cached_and_reported_available()
    {
        var cache = new FriendListCache();
        var applied = cache.Apply(T0, Friends("Aoi@Siren", "Bex@Fenrir"));

        Assert.Equal(2, applied.Count);
        Assert.Equal(2, cache.Cached.Count);
        Assert.False(cache.Unavailable);
    }

    [Fact]
    public void An_empty_read_is_a_failure_but_does_not_pin_the_cache_for_the_ttl()
    {
        var cache = new FriendListCache();
        cache.Apply(T0, null);
        Assert.True(cache.Unavailable);
        Assert.Empty(cache.Cached);

        // Inside the short retry backoff: still considered fresh (no per-frame game reads).
        Assert.True(cache.IsFresh(T0.AddSeconds(FriendListCache.FailureRetrySeconds - 0.5)));

        // Past the backoff the next read is due again — NOT ten minutes later.
        Assert.False(cache.IsFresh(T0.AddSeconds(FriendListCache.FailureRetrySeconds + 0.5)));
        Assert.False(cache.IsFresh(T0.AddSeconds(FriendListCache.CacheSeconds - 1)));
    }

    [Fact]
    public void A_read_that_recovers_after_a_failure_clears_the_failure_state()
    {
        var cache = new FriendListCache();
        cache.Apply(T0, null);
        Assert.True(cache.Unavailable);

        var applied = cache.Apply(T0.AddSeconds(3), Friends("Aoi@Siren"));

        Assert.Single(applied);
        Assert.False(cache.Unavailable);
        Assert.True(cache.IsFresh(T0.AddSeconds(3 + FriendListCache.CacheSeconds - 1)));
    }

    [Fact]
    public void An_empty_read_keeps_whatever_the_cache_already_had()
    {
        var cache = new FriendListCache();
        cache.Apply(T0, Friends("Aoi@Siren"));

        var applied = cache.Apply(T0.AddSeconds(FriendListCache.CacheSeconds + 1), new List<FriendEntry>());

        Assert.Single(applied);
        Assert.True(cache.Unavailable);
    }

    [Fact]
    public void Invalidate_forces_the_next_read_immediately()
    {
        var cache = new FriendListCache();
        cache.Apply(T0, Friends("Aoi@Siren"));
        Assert.True(cache.IsFresh(T0.AddSeconds(1)));

        cache.Invalidate();

        Assert.False(cache.IsFresh(T0.AddSeconds(1)));
        Assert.False(cache.IsFresh(T0.AddSeconds(FriendListCache.CacheSeconds - 1)));
    }

    [Fact]
    public void Invalidate_also_clears_a_failure_backoff()
    {
        var cache = new FriendListCache();
        cache.Apply(T0, null);
        Assert.True(cache.IsFresh(T0.AddSeconds(1)));

        cache.Invalidate();

        Assert.False(cache.IsFresh(T0.AddSeconds(1)));
    }

    [Fact]
    public void Filter_orders_online_first_then_alphabetical()
    {
        var entries = new List<FriendEntry>
        {
            new("zed@aether", "Zed", "Aether", Online: false),
            new("aoi@aether", "Aoi", "Aether", Online: true),
            new("bex@aether", "Bex", "Aether", Online: true),
        };

        var ordered = FriendListCache.Filter(entries, string.Empty);

        Assert.Equal(new[] { "Aoi", "Bex", "Zed" }, ordered.Select(f => f.Name));
    }

    [Fact]
    public void Filter_matches_name_world_and_key_case_insensitively()
    {
        var entries = new List<FriendEntry>
        {
            new("aoi@siren", "Aoi", "Siren", Online: true),
            new("bex@fenrir", "Bex", "Fenrir", Online: true),
        };

        Assert.Equal("Aoi", FriendListCache.Filter(entries, "AOI").Single().Name);
        Assert.Equal("Bex", FriendListCache.Filter(entries, "fenr").Single().Name);
        Assert.Empty(FriendListCache.Filter(entries, "nobody"));
    }

    [Theory]
    [InlineData("Aoi@Siren", true)]
    [InlineData("Aoi @Siren", false)]
    [InlineData("Aoi", false)]
    [InlineData("@Siren", false)]
    [InlineData("Aoi@", false)]
    [InlineData("", false)]
    public void LooksLikeNameAtWorld_only_accepts_a_plausible_nametag(string text, bool expected)
        => Assert.Equal(expected, FriendListCache.LooksLikeNameAtWorld(text));
}
