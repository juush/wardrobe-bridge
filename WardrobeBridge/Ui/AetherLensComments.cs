using System.Numerics;
using Newtonsoft.Json;

namespace WardrobeBridge.Ui;

/// <summary>One comment on an AetherLens post (mirrors the desktop app's store-post comments).</summary>
internal sealed class AetherLensComment
{
    public string Id { get; init; } = "";
    public string Author { get; init; } = "";
    public string Body { get; init; } = "";
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
}

/// <summary>A comment typed on the tablet, waiting for the desktop app to post it to Supabase.</summary>
internal sealed class PendingAetherLensComment
{
    [JsonProperty("id")] public string Id { get; init; } = "";
    [JsonProperty("post_id")] public string PostId { get; init; } = "";
    [JsonProperty("body")] public string Body { get; init; } = "";
}

/// <summary>
/// Comments for AetherLens posts plus the tablet -> app queues. The tablet has no Supabase session,
/// so commenting works through the desktop app:
///   tablet opens a post        -> RequestComments(postId)      [app polls /aetherlens/requests]
///   app pushes the comments    -> SetComments(postId, ...)     [POST /notify aetherlens_comments]
///   user posts a comment       -> AddPending(postId, body)     [app polls /aetherlens/pending]
///   app posts it + acks it     -> AckPending(ids)              [POST /aetherlens/pending/ack]
/// </summary>
internal static class AetherLensComments
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, AetherLensComment[]> _byPost = new(StringComparer.Ordinal);
    private static readonly HashSet<string> _requested = new(StringComparer.Ordinal);
    private static readonly List<PendingAetherLensComment> _pending = new();

    public static AetherLensComment[] For(string postId)
    {
        lock (Gate) return _byPost.TryGetValue(postId, out var c) ? c : Array.Empty<AetherLensComment>();
    }

    public static void Set(string postId, IEnumerable<AetherLensComment> comments)
    {
        lock (Gate)
        {
            _byPost[postId] = comments.ToArray();
            _requested.Remove(postId);
        }
    }

    public static void Request(string postId)
    {
        lock (Gate) _requested.Add(postId);
    }

    public static string[] TakeRequests()
    {
        lock (Gate)
        {
            var ids = _requested.ToArray();
            _requested.Clear();
            return ids;
        }
    }

    public static void AddPending(string postId, string body)
    {
        lock (Gate) _pending.Add(new PendingAetherLensComment
        {
            Id = Guid.NewGuid().ToString("N"),
            PostId = postId,
            Body = body,
        });
    }

    public static PendingAetherLensComment[] Pending
    {
        get { lock (Gate) return _pending.ToArray(); }
    }

    public static void AckPending(IEnumerable<string> ids)
    {
        var set = new HashSet<string>(ids, StringComparer.Ordinal);
        lock (Gate) _pending.RemoveAll(p => set.Contains(p.Id));
    }

    /// <summary>Optimistically show a just-typed comment until the app pushes the real list back.</summary>
    public static void AddLocal(string postId, string author, string body)
    {
        lock (Gate)
        {
            var cur = _byPost.TryGetValue(postId, out var c) ? c.ToList() : new List<AetherLensComment>();
            cur.Add(new AetherLensComment { Id = "local-" + Guid.NewGuid().ToString("N"), Author = author, Body = body, CreatedAt = DateTime.UtcNow });
            _byPost[postId] = cur.ToArray();
        }
    }
}
