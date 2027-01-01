namespace WardrobeBridge.Security;

/// <summary>One link the tablet queues for the desktop app: the queue id, the URL, and when the
/// user clicked the chip (UTC). Serialised to JSON by the /links/pending route (snake_case
/// names id / url / shared_at).</summary>
public sealed record PendingLink(string Id, string Url, DateTime SharedAtUtc);

/// <summary>
/// Tablet -> app queue of marketplace links clicked in the messenger. The user taps a link
/// chip under a chat message; the tablet has no browser, so the desktop app drains the queue
/// (GET /links/pending), opens the URL in the built-in Browser and acks the ids it consumed
/// (POST /links/pending/ack).
///
/// Pure and in-memory (like AetherLensComments / KupoActions): the queue drops on plugin
/// reload — a link the app never drained is lost, which is fine for a click-to-open affordance.
///
/// Rules:
///  - Capacity <see cref="Capacity"/> (8), ring drop-oldest: a flood of clicks never grows
///    without bound; the newest clicks win.
///  - Consecutive-duplicate dedupe: a repeat click on the same link while the last queue entry
///    is that same URL is a no-op (double-click on a chip must not queue the link twice).
///    A non-consecutive repeat (A, B, A) IS queued — the user may want to reopen it after the
///    app drained the first A.
///  - <see cref="Snapshot"/> returns a COPY and does NOT drain: the app may poll repeatedly
///    before it acks; only <see cref="Ack"/> removes entries.
/// </summary>
public sealed class PendingLinkQueue
{
    /// <summary>Max queued links; the oldest is dropped when a ninth arrives.</summary>
    public const int Capacity = 8;

    private readonly object _gate = new();
    private readonly List<PendingLink> _items = new();

    /// <summary>
    /// Queues <paramref name="url"/> and returns the new entry (id = Guid N). A repeat of the
    /// entry at the tail (the same URL, ordinally) returns that entry unchanged (no duplicate).
    /// </summary>
    public PendingLink Enqueue(string url)
    {
        url ??= string.Empty;
        lock (_gate)
        {
            if (_items.Count > 0 && string.Equals(_items[^1].Url, url, StringComparison.Ordinal))
                return _items[^1];
            var entry = new PendingLink(Guid.NewGuid().ToString("N"), url, DateTime.UtcNow);
            _items.Add(entry);
            if (_items.Count > Capacity)
                _items.RemoveRange(0, _items.Count - Capacity);
            return entry;
        }
    }

    /// <summary>Every queued link, oldest first — a COPY (the app polls this; acking is what
    /// removes entries).</summary>
    public IReadOnlyList<PendingLink> Snapshot()
    {
        lock (_gate)
            return _items.ToArray();
    }

    /// <summary>Removes the queue entries with the given ids. Returns true when at least one
    /// entry was removed (an ack for an already-drained / unknown id is a no-op, false).</summary>
    public bool Ack(IEnumerable<string>? ids)
    {
        if (ids is null)
            return false;
        var set = new HashSet<string>(ids.Where(i => !string.IsNullOrEmpty(i)), StringComparer.Ordinal);
        if (set.Count == 0)
            return false;
        lock (_gate)
            return _items.RemoveAll(p => set.Contains(p.Id)) > 0;
    }

    /// <summary>Convenience for a single id (the ack route takes a list; tests pin both).</summary>
    public bool Ack(string? id) => id is not null && Ack(new[] { id });

    /// <summary>Drops everything (test reset / plugin dispose).</summary>
    public void Clear()
    {
        lock (_gate)
            _items.Clear();
    }
}
