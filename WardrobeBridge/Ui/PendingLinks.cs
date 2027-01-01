using Newtonsoft.Json;
using WardrobeBridge.Security;

namespace WardrobeBridge.Ui;

/// <summary>
/// The tablet -> app marketplace link queue the messenger serves through the bridge (same
/// static-holder pattern as AetherLensComments / KupoActions). A covered link chip under a
/// chat message calls <see cref="Enqueue"/>; the desktop app drains it with GET /links/pending
/// and acks the ids it opened with POST /links/pending/ack.
///
/// The queue itself is the pure <see cref="PendingLinkQueue"/> (in-memory, drops on plugin
/// reload — a click-to-open affordance, nothing durable). This holder only adapts it to the
/// bridge's JSON shape: { id, url, shared_at } with snake_case names.
/// </summary>
internal static class PendingLinks
{
    private static readonly PendingLinkQueue Queue = new();

    /// <summary>The wire DTO for GET /links/pending: { links: [ { id, url, shared_at } ] }.</summary>
    internal sealed class PendingLinkDto
    {
        [JsonProperty("id")] public string Id { get; init; } = "";
        [JsonProperty("url")] public string Url { get; init; } = "";
        [JsonProperty("shared_at")] public DateTime SharedAt { get; init; }
    }

    /// <summary>Queues a clicked link for the app. Returns the entry (its id is what the app
    /// acks later). A repeat of the tail URL returns the existing entry (no duplicate).</summary>
    public static PendingLink Enqueue(string url) => Queue.Enqueue(url);

    /// <summary>The queued links as wire DTOs, oldest first — a COPY; polling never drains.</summary>
    public static PendingLinkDto[] Snapshot()
        => Queue.Snapshot().Select(p => new PendingLinkDto { Id = p.Id, Url = p.Url, SharedAt = p.SharedAtUtc }).ToArray();

    /// <summary>Removes the acked ids. Returns true when at least one entry was removed.</summary>
    public static bool Ack(IEnumerable<string>? ids) => Queue.Ack(ids);

    /// <summary>Test/reset helper.</summary>
    public static void Clear() => Queue.Clear();
}
