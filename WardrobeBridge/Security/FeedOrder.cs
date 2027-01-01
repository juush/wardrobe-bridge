namespace WardrobeBridge.Security;

/// <summary>
/// Deterministic ordering for the home-feed posts (AetherLens + Kupo): the companion app is the
/// source of truth for order, but the app itself orders by <c>created_at</c> alone, and a
/// timestamp TIE has no defined order — Postgres and JS sorts both leave equal-key rows free to
/// come back in a different relative order on every poll (3s hot / 12s idle). Each re-push then
/// replaces the plugin's array wholesale and the cards visibly trade places. Ordering by
/// (createdAt desc, id desc) here makes the rendered order a TOTAL, reproducible function of the
/// pushed content: equal-timestamp pushes always render identically regardless of the order they
/// arrived in. Pure value logic, unit-tested without the game.
/// </summary>
public static class FeedOrder
{
    /// <summary>Stable sort key: newest first; ties broken by id descending (string ordinal),
    /// which is total (ids are unique), so the order never depends on input permutation.</summary>
    public static int Compare(string aId, DateTime aCreated, string bId, DateTime bCreated)
    {
        var byTime = bCreated.CompareTo(aCreated); // desc
        if (byTime != 0) return byTime;
        return string.CompareOrdinal(bId, aId); // desc tiebreak, total
    }

    /// <summary>Returns the posts newest-first with the id-desc tiebreaker applied. Does not
    /// mutate the input; may return the input array itself when already ordered (cheap no-op
    /// path for the common push that is already sorted).</summary>
    public static T[] Ordered<T>(IReadOnlyList<T> posts, Func<T, string> id, Func<T, DateTime> created)
    {
        var n = posts.Count;
        if (n <= 1) return n == 1 ? new[] { posts[0] } : Array.Empty<T>();
        if (posts is T[] alreadyArr)
        {
            // Linear pre-pass on the caller's array: when it is already in the agreed order
            // (the overwhelmingly common case — the app sorts before pushing) return it as-is:
            // no copy, no sort. The input is treated as read-only (callers never mutate a
            // pushed array afterwards), so handing it back is safe and keeps the array's
            // identity stable, which identity-gated consumers rely on.
            for (var i = 1; i < n; i++)
            {
                if (Compare(id(alreadyArr[i - 1]), created(alreadyArr[i - 1]), id(alreadyArr[i]), created(alreadyArr[i])) <= 0)
                    continue;
                var copy = (T[])alreadyArr.Clone();
                Array.Sort(copy, (a, b) => Compare(id(a), created(a), id(b), created(b)));
                return copy;
            }
            return alreadyArr;
        }
        var arr = posts.ToArray();
        // Linear pre-pass: skip the sort when the copy is already in the agreed order.
        for (var i = 1; i < n; i++)
        {
            if (Compare(id(arr[i - 1]), created(arr[i - 1]), id(arr[i]), created(arr[i])) <= 0)
                continue;
            Array.Sort(arr, (a, b) => Compare(id(a), created(a), id(b), created(b)));
            break;
        }
        return arr;
    }
}
