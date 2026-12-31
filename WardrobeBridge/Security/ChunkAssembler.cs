using System.Linq;

namespace WardrobeBridge.Security;

/// <summary>
/// Collects inbound messenger chunks per peer and reassembles them. Tolerates out-of-order and
/// duplicate chunks, and forgets stale partial messages after a timeout so a lost chunk can't
/// hold memory forever. Pure: no Dalamud/game references.
/// </summary>
public sealed class ChunkAssembler
{
    private sealed class Partial
    {
        public int Total;
        public readonly Dictionary<int, string> Parts = new();
        public DateTime FirstSeenUtc = DateTime.UtcNow;
        public DateTime LastSeenUtc = DateTime.UtcNow;
    }

    private readonly Dictionary<string, Partial> _byKey = new(StringComparer.Ordinal);

    /// <summary>How long an incomplete message waits for its remaining chunks.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>Hard cap: older partials are dropped beyond this so memory stays bounded.</summary>
    public int MaxPartials { get; init; } = 256;

    /// <summary>Number of incomplete messages currently buffered.</summary>
    public int PendingCount => _byKey.Count;

    /// <summary>
    /// Feeds one wire line received from <paramref name="peerKey"/> (caller-normalised from the
    /// tell sender, e.g. "Name@World"). Returns the reassembled message text once complete,
    /// otherwise null. Ordinary (non-marker) text returns null.
    /// </summary>
    public string? Feed(string peerKey, string? wire)
    {
        if (!MessageCodec.TryDecodeChunk(wire, out var chunk))
            return null;
        var part = MessageCodec.WirePayload(wire!);
        if (part is null)
            return null;

        Prune();
        var key = peerKey + "\n" + chunk.Id;
        if (!_byKey.TryGetValue(key, out var partial))
        {
            if (_byKey.Count >= MaxPartials)
                return null; // saturated: drop new partials rather than grow unbounded
            partial = new Partial { Total = chunk.Total };
            _byKey[key] = partial;
        }
        if (partial.Total != chunk.Total)
        {
            // Same id claiming a different size: treat as a fresh message.
            partial.Parts.Clear();
            partial.Total = chunk.Total;
        }
        partial.Parts[chunk.Seq] = part;
        partial.LastSeenUtc = DateTime.UtcNow;

        if (partial.Parts.Count < partial.Total)
            return null;
        _byKey.Remove(key);
        return MessageCodec.Reassemble(partial.Parts, partial.Total);
    }

    /// <summary>Drops partials that have been incomplete for longer than <see cref="Timeout"/>.</summary>
    public void Prune()
    {
        var now = DateTime.UtcNow;
        var stale = _byKey.Where(kv => now - kv.Value.LastSeenUtc > Timeout).Select(kv => kv.Key).ToList();
        foreach (var k in stale)
            _byKey.Remove(k);
    }

    /// <summary>Forgets everything (e.g. logout).</summary>
    public void Clear() => _byKey.Clear();
}
