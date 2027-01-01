using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// The home-feed tie-stable ordering: (createdAt desc, id desc) is a TOTAL key, so a push that
/// arrives with equal-timestamp posts in a different order always renders identically — the
/// fix for the home-grid cards trading places between polls.
/// </summary>
public class FeedOrderTests
{
    private static readonly DateTime T0 = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Equal_timestamps_are_ordered_by_id_desc_regardless_of_input_order()
    {
        var a = new Probe("aa", T0);
        var b = new Probe("bb", T0);
        var c = new Probe("cc", T0);

        var r1 = FeedOrder.Ordered(new[] { b, a, c }, p => p.Id, p => p.Created);
        var r2 = FeedOrder.Ordered(new[] { c, a, b }, p => p.Id, p => p.Created);

        Assert.Equal(new[] { "cc", "bb", "aa" }, r1.Select(p => p.Id));
        Assert.Equal(r1.Select(p => p.Id), r2.Select(p => p.Id));
    }

    [Fact]
    public void Newer_first_then_id_desc_tiebreak()
    {
        var old = new Probe("zz", T0);
        var newerTieLow = new Probe("aa", T0.AddSeconds(5));
        var newerTieHigh = new Probe("mm", T0.AddSeconds(5));

        var r = FeedOrder.Ordered(new[] { old, newerTieLow, newerTieHigh }, p => p.Id, p => p.Created);
        Assert.Equal(new[] { "mm", "aa", "zz" }, r.Select(p => p.Id));
    }

    [Fact]
    public void Already_sorted_input_is_returned_in_order_without_resort_churn()
    {
        var posts = new[] { new Probe("b", T0), new Probe("a", T0) }; // b > a, so already ordered
        var r = FeedOrder.Ordered(posts, p => p.Id, p => p.Created);
        Assert.Equal(new[] { "b", "a" }, r.Select(p => p.Id));
    }

    [Fact]
    public void Empty_and_single_are_safe()
    {
        Assert.Empty(FeedOrder.Ordered(Array.Empty<Probe>(), p => p.Id, p => p.Created));
        var one = FeedOrder.Ordered(new[] { new Probe("x", T0) }, p => p.Id, p => p.Created);
        Assert.Single(one);
    }

    [Fact]
    public void Input_array_is_not_mutated()
    {
        var posts = new[] { new Probe("a", T0), new Probe("b", T0) };
        FeedOrder.Ordered(posts, p => p.Id, p => p.Created);
        Assert.Equal(new[] { "a", "b" }, posts.Select(p => p.Id)); // original order preserved
    }

    private sealed record Probe(string Id, DateTime Created);

    [Fact]
    public void Already_ordered_array_input_is_returned_without_a_copy()
    {
        // The no-op fast path returns the CALLER'S array (same reference), so identity-gated
        // consumers see a stable array on unchanged re-pushes; a new empty/singleton array is
        // still allocated fresh (their contents cannot be aliased).
        var ordered = new[] { new Probe("cc", T0), new Probe("bb", T0), new Probe("aa", T0) };
        var same = FeedOrder.Ordered(ordered, p => p.Id, p => p.Created);
        Assert.Same(ordered, same);

        var unordered = new[] { new Probe("aa", T0), new Probe("cc", T0), new Probe("bb", T0) };
        var resorted = FeedOrder.Ordered(unordered, p => p.Id, p => p.Created);
        Assert.NotSame(unordered, resorted);
        Assert.Equal(new[] { "cc", "bb", "aa" }, resorted.Select(p => p.Id));
        // The input was not mutated.
        Assert.Equal(new[] { "aa", "cc", "bb" }, unordered.Select(p => p.Id));
    }
}
