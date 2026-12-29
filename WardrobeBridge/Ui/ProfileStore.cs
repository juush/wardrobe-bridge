namespace WardrobeBridge.Ui;

/// <summary>Public profile data sent by the app for the in-tablet profile card.</summary>
internal sealed class TabletProfile
{
    public string Id { get; init; } = "";
    public string Username { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string Bio { get; init; } = "";
    public string AvatarUrl { get; init; } = "";
    public bool IsCreator { get; init; }
    public bool Tester { get; init; }
    public bool IsFounder { get; init; }
    /// <summary>Profile tags as stored in the database (creator / tester / founder).</summary>
    public string[] Tags { get; init; } = Array.Empty<string>();
    public string StoreName { get; init; } = "";
    public string StoreDescription { get; init; } = "";
    /// <summary>When the account joined (shown as "Joined ..." in the app profile card).</summary>
    public DateTime? JoinedAt { get; init; }
    /// <summary>True when the signed-in app user follows this account.</summary>
    public bool Following { get; init; }
    /// <summary>True when this isn't the signed-in user's own profile (a Follow button can show).</summary>
    public bool CanFollow { get; init; }
    /// <summary>Follower / following counts shown in the profile card header.</summary>
    public int Followers { get; init; }
    public int FollowingCount { get; init; }
}

/// <summary>A follow / unfollow tapped on the tablet's profile card, waiting for the app.</summary>
internal sealed class PendingProfileFollow
{
    [Newtonsoft.Json.JsonProperty("user_id")] public string UserId { get; init; } = "";
    [Newtonsoft.Json.JsonProperty("follow")] public bool Follow { get; init; }
}

/// <summary>
/// Holds profiles pushed by the app (POST /notify tablet_profiles) and which profile the tablet
/// is showing. Tapping a profile picture opens the card for that id (showing a loading state
/// until the app answers with the public profile).
/// </summary>
internal static class ProfileStore
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, TabletProfile> _byId = new(StringComparer.Ordinal);
    private static readonly List<PendingProfileFollow> _follows = new();
    private static string? _openId;

    public static string? OpenId
    {
        get { lock (Gate) return _openId; }
    }

    public static void Open(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        var key = id.Trim();
        lock (Gate) _openId = key;
    }

    public static void Close()
    {
        lock (Gate) _openId = null;
    }

    public static void Set(IEnumerable<TabletProfile> profiles)
    {
        lock (Gate)
        {
            foreach (var p in profiles)
                if (!string.IsNullOrWhiteSpace(p.Id)) _byId[p.Id] = p;
        }
    }

    public static TabletProfile? For(string id)
    {
        lock (Gate) return _byId.TryGetValue(id, out var p) ? p : null;
    }

    /// <summary>Queue a follow toggle for the app and optimistically flip the cached state.</summary>
    public static void ToggleFollow(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        lock (Gate)
        {
            var profile = Find(id);
            if (profile is null || !profile.CanFollow) return;
            var next = !profile.Following;
            _follows.Add(new PendingProfileFollow { UserId = id, Follow = next });
            _byId[id] = Clone(profile, next);
        }
    }

    public static PendingProfileFollow[] TakeFollows()
    {
        lock (Gate)
        {
            var a = _follows.ToArray();
            _follows.Clear();
            return a;
        }
    }

    private static TabletProfile? Find(string id)
    {
        return _byId.TryGetValue(id, out var p) ? p : null;
    }

    private static TabletProfile Clone(TabletProfile p, bool following)
    {
        return new TabletProfile
        {
            Id = p.Id,
            Username = p.Username,
            DisplayName = p.DisplayName,
            Bio = p.Bio,
            AvatarUrl = p.AvatarUrl,
            IsCreator = p.IsCreator,
            Tester = p.Tester,
            IsFounder = p.IsFounder,
            Tags = p.Tags,
            StoreName = p.StoreName,
            StoreDescription = p.StoreDescription,
            Following = following,
            CanFollow = p.CanFollow,
            Followers = p.Followers + (following == p.Following ? 0 : (following ? 1 : -1)),
            FollowingCount = p.FollowingCount,
        };
    }
}
