namespace WardrobeBridge.Security;

/// <summary>The state of one link's metadata lookup (the chip's progress circle is the
/// <see cref="Loading"/> state). <see cref="WaitingForApp"/> is not a metadata state — the
/// chip overlays the app-away dimming using <see cref="AppHeartbeat"/>.</summary>
public enum LinkMetaState { Loading, Ready, Failed }

/// <summary>One metadata lookup's outcome: the state, the OG title (Ready), the og:image URL
/// (Ready, may be null), and a short failure reason (Failed: "Timed out", "Not found",
/// "Unavailable"). Immutable snapshot — safe to hand across threads.</summary>
public sealed record LinkMeta(LinkMetaState State, string? Title = null, string? ImageUrl = null, string? Reason = null)
{
    public static readonly LinkMeta Loading = new(LinkMetaState.Loading);
    public static LinkMeta Failed(string reason) => new(LinkMetaState.Failed, Reason: reason);
    public static LinkMeta Ready(string? title, string? imageUrl) => new(LinkMetaState.Ready, Title: title, ImageUrl: imageUrl);
}

/// <summary>
/// In-memory, session-scoped metadata cache for messenger link chips: ONE fetch per URL per
/// session, keyed by URL (a ConcurrentDictionary; the fetch runs on a pool thread and the draw
/// thread reads every frame). Reads are lock-free (Volatile via ConcurrentDictionary); the
/// store is the single write point for a URL's state.
///
/// <see cref="Shared"/> is the instance the bridge's POST /links/meta route writes into when
/// the desktop app resolves a queued link in the background — so the same cache backs the
/// plugin's own fetches and the app-fed results (one source of truth for the chips).
///
/// Rules:
///  - <see cref="Begin"/>: the draw thread claims a URL for fetching — returns true only when
///    the URL is unknown (never fetched) or a FAILED entry is older than
///    <see cref="MarketplaceFetchPolicy.FailureTtl"/> (a transient failure may retry later, a
///    404 does not hammer the site). The state flips to <see cref="LinkMetaState.Loading"/>
///    at claim time so the chip draws its progress circle.
///  - <see cref="Complete"/>: the fetch thread publishes the outcome (Ready/Failed with a
///    short reason). Ready wins over a concurrent re-claim; failures carry a timestamp for TTL.
///  - <see cref="AbsorbExternal"/>: the desktop app pushed a resolved title (POST /links/meta).
///    Overwrites absent/Loading/Failed entries with Ready but never a plugin-side Ready result.
///  - Failures stay Failed for <see cref="MarketplaceFetchPolicy.FailureTtl"/>; a successful
///    entry stays Ready for the session (never re-fetched on re-render).
/// Pure BCL (ConcurrentDictionary) so WardrobeBridge.Tests can drive it with a fake clock.
/// </summary>
public sealed class LinkMetaCache
{
    /// <summary>The process-wide cache backing the messenger's chips (plugin fetches and the
    /// bridge's POST /links/meta app-fed results share it).</summary>
    public static LinkMetaCache Shared { get; } = new();

    private sealed record Entry(LinkMeta Meta, DateTime CompletedUtc)
    {
        public bool IsFailedExpired(DateTime nowUtc, TimeSpan ttl)
            => Meta.State == LinkMetaState.Failed && nowUtc - CompletedUtc >= ttl;
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Entry> _byUrl = new(StringComparer.Ordinal);

    /// <summary>Current snapshot for <paramref name="url"/>: null when nothing is known yet (the
    /// caller treats null as "not started" -> claim via <see cref="Begin"/>).</summary>
    public LinkMeta? Peek(string url)
        => _byUrl.TryGetValue(url, out var e) ? e.Meta : null;

    /// <summary>
    /// Claims a fetch for <paramref name="url"/> if needed: unknown URL, or a failed entry older
    /// than the TTL. Returns true when THIS call should start the background fetch (the state
    /// is immediately <see cref="LinkMetaState.Loading"/>); false when a fetch is in flight or a
    /// fresh Ready/Failed result is cached.
    /// </summary>
    public bool Begin(string url, DateTime nowUtc)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;
        if (_byUrl.TryGetValue(url, out var existing))
        {
            if (existing.Meta.State == LinkMetaState.Loading)
                return false;
            if (existing.Meta.State == LinkMetaState.Ready)
                return false;
            if (!existing.IsFailedExpired(nowUtc, MarketplaceFetchPolicy.FailureTtl))
                return false;
        }
        _byUrl[url] = new Entry(LinkMeta.Loading, default);
        return true;
    }

    /// <summary>Monotonic write-stamp: bumped on every Complete/AbsorbExternal. The draw thread
    /// compares it against its last-seen value to catch ALL metadata changes — including the
    /// bridge-thread app-fed results (POST /links/meta), which never pass through the
    /// ConcurrentQueue the plugin's own fetches use. Without this the slot-height memo keeps
    /// pre-card heights and the bottom-pin scroll target undershoots (snap/lag on arrival).</summary>
    private long _version;

    /// <summary>The current write-stamp (compare-and-remember on the draw thread).</summary>
    public long Version => System.Threading.Volatile.Read(ref _version);

    private void Bump()
    {
        System.Threading.Interlocked.Increment(ref _version);
    }

    /// <summary>Publishes a fetch outcome for <paramref name="url"/> (from the fetch thread).
    /// A Ready result is kept; a Failed result is stamped with <paramref name="nowUtc"/> so the
    /// TTL can let a later retry through.</summary>
    public void Complete(string url, LinkMeta meta, DateTime nowUtc)
    {
        if (string.IsNullOrWhiteSpace(url))
            return;
        _byUrl[url] = new Entry(meta, nowUtc);
        Bump();
    }

    /// <summary>Absorbs a title (and optional og:image URL) the desktop app resolved in the
    /// background (POST /links/meta): strips control characters, clamps to 200 characters, and
    /// stores Ready — but ONLY when the entry is absent, Loading, or Failed (a plugin-side Ready
    /// result is never overwritten). A title that is empty after cleanup is ignored (the
    /// plugin's own fetch can still try). Returns true when the entry was absorbed.</summary>
    public bool AbsorbExternal(string? url, string? title, DateTime nowUtc)
    {
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(title))
            return false;
        var cleaned = LinkChip.StripSpoofable(title).Trim();
        if (cleaned.Length > 200) cleaned = cleaned[..200];
        if (cleaned.Length == 0)
            return false;
        if (_byUrl.TryGetValue(url, out var existing) && existing.Meta.State == LinkMetaState.Ready)
            return false;
        _byUrl[url] = new Entry(LinkMeta.Ready(cleaned, null), nowUtc);
        Bump();
        return true;
    }

    /// <summary>AbsorbExternal overload carrying the app-resolved og:image URL. The image URL is
    /// NOT validated here (the caller validates against the marketplace policy before posting;
    /// the plugin's draw side validates again before fetching) — an invalid URL simply never
    /// produces a texture and the card keeps its placeholder.</summary>
    public bool AbsorbExternal(string? url, string? title, string? imageUrl, DateTime nowUtc)
    {
        if (string.IsNullOrWhiteSpace(imageUrl))
            return AbsorbExternal(url, title, nowUtc);
        if (_byUrl.TryGetValue(url!, out var existing) && existing.Meta.State == LinkMetaState.Ready)
        {
            // A plugin-side Ready result wins on title, but a card with no image can still gain
            // one from the app.
            if (existing.Meta.ImageUrl is { Length: > 0 })
                return false;
            _byUrl[url!] = existing with { Meta = existing.Meta with { ImageUrl = imageUrl } };
            Bump();
            return true;
        }
        var cleaned = LinkChip.StripSpoofable(title).Trim();
        if (cleaned.Length > 200) cleaned = cleaned[..200];
        _byUrl[url!] = new Entry(LinkMeta.Ready(cleaned.Length > 0 ? cleaned : null, imageUrl), nowUtc);
        Bump();
        return true;
    }

    /// <summary>Max entries accepted per POST /links/meta batch (audit F-08): the app's drain
    /// sends a handful at a time; anything beyond this is a runaway push, not a real workload.</summary>
    public const int MaxAbsorbBatch = 32;

    /// <summary>Pure admission rules for an app-pushed metadata batch (POST /links/meta): at
    /// most <see cref="MaxAbsorbBatch"/> entries (first-come, audit F-08), each kept only when
    /// its page URL passes <see cref="MarketplaceFetchPolicy.ValidatePage"/> AND its image URL —
    /// when present — passes <see cref="MarketplaceFetchPolicy.ValidateImage"/> (invalid images
    /// are dropped to null, not the whole entry, audit F-07). The bridge maps JSON to tuples
    /// and feeds the result to <see cref="AbsorbExternal"/>; this method is pure so the
    /// boundary can be tested without sockets.</summary>
    public static IReadOnlyList<(string Url, string? Title, string? Image)> SanitizeBatch(
        IEnumerable<(string? Url, string? Title, string? Image)> entries)
    {
        var kept = new List<(string, string?, string?)>();
        foreach (var (url, title, image) in entries.Take(MaxAbsorbBatch))
        {
            if (MarketplaceFetchPolicy.ValidatePage(url) is null)
                continue;
            var imageUri = MarketplaceFetchPolicy.ValidateImage(image);
            kept.Add((url!, title, imageUri?.ToString()));
        }
        return kept;
    }

    /// <summary>Drops everything (test reset / session end).</summary>
    public void Clear() => _byUrl.Clear();
}
