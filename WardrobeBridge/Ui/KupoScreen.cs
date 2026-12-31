using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Plugin.Services;
using System.Numerics;

namespace WardrobeBridge.Ui;

/// <summary>One text post shown in the tablet's Kupo! app (mirrors the desktop app's Kupo! column).</summary>
internal sealed class KupoPost
{
    public string Id { get; init; } = "";
    public string Body { get; init; } = "";
    public string AuthorId { get; init; } = "";
    public string Username { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string StoreName { get; init; } = "";
    public string AvatarUrl { get; init; } = "";
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
    public int LikeCount { get; set; }
    public int CommentCount { get; set; }
    public bool LikedByMe { get; set; }
    public bool IsLocal { get; init; }
}

/// <summary>
/// In-memory Kupo! feeds (following / community / trending), pushed by the desktop app through
/// POST /notify (`kupo_feed`).
/// </summary>
internal static class KupoFeed
{
    private static readonly object Gate = new();
    private static KupoPost[] _following = Array.Empty<KupoPost>();
    private static KupoPost[] _community = Array.Empty<KupoPost>();
    private static KupoPost[] _trending = Array.Empty<KupoPost>();

    public static KupoPost[] Get(int tab)
    {
        lock (Gate) return tab switch { 1 => _community, 2 => _trending, _ => _following };
    }

    public static void Set(KupoPost[] following, KupoPost[] community, KupoPost[] trending)
    {
        lock (Gate)
        {
            _following = following;
            _community = community;
            _trending = trending;
        }
    }

    /// <summary>Prepend a locally posted (not yet confirmed) post to the following/community tabs.</summary>
    public static void AddLocal(KupoPost post)
    {
        lock (Gate)
        {
            _following = new[] { post }.Concat(_following.Where(p => p.Id != post.Id)).ToArray();
            _community = new[] { post }.Concat(_community.Where(p => p.Id != post.Id)).ToArray();
        }
    }

    /// <summary>Apply a like/unlike locally so the tablet updates without waiting for the next push.</summary>
    public static void SetLike(string id, bool liked, int count)
    {
        lock (Gate)
        {
            foreach (var list in new[] { _following, _community, _trending })
                foreach (var p in list)
                    if (p.Id == id) { p.LikedByMe = liked; p.LikeCount = count; }
        }
    }

    public static void BumpComment(string id)
    {
        lock (Gate)
        {
            // The same post instance can appear in more than one tab (the app shares items when
            // the community feed falls back to the following one), so bump it once per post.
            var seen = new HashSet<KupoPost>();
            foreach (var list in new[] { _following, _community, _trending })
                foreach (var p in list)
                    if (p.Id == id && seen.Add(p)) p.CommentCount++;
        }
    }
}

/// <summary>A like tapped on the tablet, waiting for the desktop app to apply it to Supabase.</summary>
internal sealed class PendingKupoLike
{
    [Newtonsoft.Json.JsonProperty("id")] public string Id { get; init; } = "";
    [Newtonsoft.Json.JsonProperty("post_id")] public string PostId { get; init; } = "";
}

/// <summary>A Kupo! post typed on the tablet, waiting for the desktop app to publish it.</summary>
internal sealed class PendingKupoPost
{
    [Newtonsoft.Json.JsonProperty("id")] public string Id { get; init; } = "";
    [Newtonsoft.Json.JsonProperty("body")] public string Body { get; init; } = "";
}

/// <summary>Tablet -> app queues for Kupo! likes and new posts (same pattern as AetherLensComments).</summary>
internal static class KupoActions
{
    private static readonly object Gate = new();
    private static readonly List<PendingKupoLike> _likes = new();
    private static readonly List<PendingKupoPost> _posts = new();

    public static void AddLike(string postId)
    {
        lock (Gate) _likes.Add(new PendingKupoLike { Id = Guid.NewGuid().ToString("N"), PostId = postId });
    }

    public static PendingKupoLike[] TakeLikes()
    {
        lock (Gate)
        {
            var a = _likes.ToArray();
            _likes.Clear();
            return a;
        }
    }

    public static void AddPost(string body)
    {
        lock (Gate) _posts.Add(new PendingKupoPost { Id = Guid.NewGuid().ToString("N"), Body = body });
    }

    public static PendingKupoPost[] PendingPosts
    {
        get { lock (Gate) return _posts.ToArray(); }
    }

    public static void AckPosts(IEnumerable<string> ids)
    {
        var set = new HashSet<string>(ids, StringComparer.Ordinal);
        lock (Gate) _posts.RemoveAll(p => set.Contains(p.Id));
    }
}

/// <summary>
/// The Kupo! app: text posts in three tabs (Following, Community, Trending), long rounded cards in a
/// scrolling list with the author's profile picture, a relative age ("5m", "3h", "2d") and like /
/// comment buttons. Commenting opens the bottom compose bar; the Post button sits bottom-left and
/// fades in/out when there is something to send. A newly posted item expands at the top of the
/// list, pushing the older cards down.
/// </summary>
internal sealed class KupoScreen
{
    private readonly ITextureProvider _textures;
    private readonly IPluginLog _log;
    private readonly System.Net.Http.HttpClient _http = WardrobeBridge.Security.RemoteFetch.NewClient(TimeSpan.FromSeconds(15));
    private readonly Configuration _config;
    private readonly Dictionary<string, ISharedImmediateTexture?> _avatarCache = new(StringComparer.Ordinal);
    private readonly HashSet<string> _failedAvatars = new(StringComparer.Ordinal);
    private ISharedImmediateTexture? _likeIcon;
    private bool _likeIconTried;

    private int _tab; // 0 = Following, 1 = Community, 2 = Trending
    private string _draft = string.Empty;
    private string? _replyPostId;
    private string? _replyAuthor;
    private bool _composeOpen;
    private float _composeT;
    private string? _openPostId;
    private bool _postModalExpanded;
    private string? _glideId;
    private float _glideT;
    private float _scrollToTop;
    private DateTime _lastPull = DateTime.MinValue;

    public KupoScreen(ITextureProvider textures, IPluginLog log, Configuration config)
    {
        _textures = textures;
        _log = log;
        _config = config;
    }

    private static string AuthorOf(KupoPost p)
    {
        if (!string.IsNullOrWhiteSpace(p.StoreName)) return p.StoreName;
        if (!string.IsNullOrWhiteSpace(p.DisplayName)) return p.DisplayName;
        return string.IsNullOrWhiteSpace(p.Username) ? "Wardrobe user" : p.Username;
    }

    /// <summary>Relative age: "5m" under an hour, "3h" under a day, "2d" beyond.</summary>
    internal static string FormatAge(DateTime createdAt)
    {
        var ago = DateTime.UtcNow - createdAt.ToUniversalTime();
        if (ago < TimeSpan.Zero) ago = TimeSpan.Zero;
        if (ago.TotalMinutes < 60) return $"{Math.Max(1, (int)ago.TotalMinutes)}m";
        if (ago.TotalHours < 24) return $"{(int)ago.TotalHours}h";
        return $"{(int)ago.TotalDays}d";
    }

    /// <summary>Draws the Like heart (the desktop app's 24x24 heart path, scaled to size): filled
    /// when liked, an outline otherwise.</summary>
    private static void DrawHeart(ImDrawListPtr dl, Vector2 min, float size, uint col, bool filled)
    {
        // Heart path from the app (lucide Heart, 24x24 viewBox), scaled into min..min+size.
        ReadOnlySpan<(float X, float Y)> pts = stackalloc (float, float)[]
        {
            (19f, 14f), (20.49f, 12.54f), (22f, 10.79f), (22f, 8.5f),
            (22f, 5.46f), (19.54f, 3f), (16.5f, 3f),
            (14.74f, 3f), (13.5f, 3.5f), (12f, 5f),
            (10.5f, 3.5f), (9.26f, 3f), (7.5f, 3f),
            (4.46f, 3f), (2f, 5.46f), (2f, 8.5f),
            (2f, 10.79f), (3.51f, 12.54f), (5f, 14f),
            (12f, 21f),
        };
        var sc = size / 24f;
        if (filled)
        {
            // Filled: two lobe circles + a convex body polygon (the path is concave at the top
            // notch, and this build of ImGui has no concave fill).
            var r = 5.5f * sc;
            dl.AddCircleFilled(min + new Vector2(7.5f * sc, 8.5f * sc), r, col, 20);
            dl.AddCircleFilled(min + new Vector2(16.5f * sc, 8.5f * sc), r, col, 20);
            var body = new Vector2[]
            {
                min + new Vector2(7.5f * sc, 8.5f * sc),
                min + new Vector2(16.5f * sc, 8.5f * sc),
                min + new Vector2(19f * sc, 14f * sc),
                min + new Vector2(12f * sc, 21f * sc),
                min + new Vector2(5f * sc, 14f * sc),
            };
            dl.AddConvexPolyFilled(ref body[0], body.Length, col);
            return;
        }
        var path = new Vector2[pts.Length];
        for (var i = 0; i < pts.Length; i++)
            path[i] = min + new Vector2(pts[i].X * sc, pts[i].Y * sc);
        dl.AddPolyline(ref path[0], path.Length, col, ImDrawFlags.Closed, MathF.Max(1.5f, 2f * sc));
    }

    /// <summary>The Kupo! icon (cat with a red balloon): bundled as an embedded resource
    /// (Assets/kupo.png) and extracted to the plugin config folder on first use.</summary>
    private ISharedImmediateTexture? LikeIcon()
    {
        if (_likeIconTried) return _likeIcon;
        _likeIconTried = true;
        try
        {
            var dir = Path.Combine(Plugin.PluginInterface.ConfigDirectory.FullName, "icons");
            var file = Path.Combine(dir, "kupo.png");
            if (!File.Exists(file) || new FileInfo(file).Length == 0)
            {
                Directory.CreateDirectory(dir);
                using var stream = typeof(KupoScreen).Assembly.GetManifestResourceStream("WardrobeBridge.kupo.png");
                if (stream is null) return null;
                using var outStream = File.Create(file);
                stream.CopyTo(outStream);
            }
            _likeIcon = _textures.GetFromFile(file);
            return _likeIcon;
        }
        catch (Exception e)
        {
            _log.Debug(e, "[Kupo] could not load the like icon");
            return null;
        }
    }

    private ISharedImmediateTexture? AvatarFor(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (_avatarCache.TryGetValue(url, out var cached)) return cached;
        if (_failedAvatars.Contains(url)) return null;
        _avatarCache[url] = null;
        try
        {
            var dir = Path.Combine(Path.GetTempPath(), "wardrobe-kupo");
            Directory.CreateDirectory(dir);
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(url))).ToLowerInvariant();
            var ext = Path.GetExtension(new Uri(url).AbsolutePath);
            if (string.IsNullOrEmpty(ext) || ext.Length > 5) ext = ".img";
            var file = Path.Combine(dir, hash + ext);
            if (!File.Exists(file) || new FileInfo(file).Length == 0)
            {
                var bytes = WardrobeBridge.Security.RemoteFetch.TryGetBytes(_http, url, WardrobeBridge.Security.UrlValidator.DownloadKind.Image, out var err);
                if (bytes is null) throw new InvalidOperationException("avatar download rejected: " + err);
                File.WriteAllBytes(file, bytes);
            }
            var tex = _textures.GetFromFile(file);
            _avatarCache[url] = tex;
            return tex;
        }
        catch (Exception e)
        {
            _failedAvatars.Add(url);
            _log.Debug(e, $"[Kupo] could not load avatar {url}");
            return null;
        }
    }

    /// <summary>Fallback: GET /kupo/feed from the bridge (the app also pushes the same data).</summary>
    private void PullFeedFromBridge()
    {
        try
        {
            var resp = _http.GetStringAsync($"http://127.0.0.1:{_config.Port}/kupo/feed").GetAwaiter().GetResult();
            HttpBridge.ParseKupoFeed(resp);
        }
        catch
        {
            // bridge not reachable; the pushed feed will show up when the app sends it
        }
    }

    public void Draw(Vector2 contentPos, Vector2 contentSize, float scale)
    {
        if (KupoFeed.Get(0).Length == 0 && KupoFeed.Get(1).Length == 0 && (DateTime.UtcNow - _lastPull).TotalSeconds > 10)
        {
            _lastPull = DateTime.UtcNow;
            PullFeedFromBridge();
        }

        var dl = ImGui.GetWindowDrawList();
        var tabsH = 30f * scale;
        var x = contentPos.X;
        var y = contentPos.Y;
        var dt = ImGui.GetIO().DeltaTime;
        var bottomY = contentPos.Y + contentSize.Y;

        // Tabs: Following / Community / Trending, centred across the app width, with the "Kupo!"
        // compose button (text label) at the top-left. Tapping it reveals the compose bar, which
        // fades in (same t² curve as the notification bubble) from the bottom edge.
        var btnH = 26f * scale;
        var postLabel = "Kupo!";
        var btnW = ImGui.CalcTextSize(postLabel).X + 16f * scale;
        var btnP = new Vector2(x + 2f * scale, y + 2f * scale);
        ImGui.SetCursorScreenPos(btnP);
        if (ImGui.InvisibleButton("##kupo-post-toggle", new Vector2(btnW, btnH)))
        {
            _composeOpen = !_composeOpen;
            if (!_composeOpen)
            {
                _replyPostId = null;
                _replyAuthor = null;
            }
        }
        var btnHover = ImGui.IsItemHovered();
        dl.AddRectFilled(btnP, btnP + new Vector2(btnW, btnH), ImGui.ColorConvertFloat4ToU32(btnHover ? TabletChrome.Accent : TabletChrome.AccentDim), 8f * scale);
        var plW = ImGui.CalcTextSize(postLabel).X;
        dl.AddText(new Vector2(btnP.X + (btnW - plW) * 0.5f, btnP.Y + (btnH - ImGui.GetTextLineHeight()) * 0.5f), ImGui.ColorConvertFloat4ToU32(TabletChrome.Text), postLabel);

        // Compose bubble fade animation (t² curve, same duration as the notification bubble).
        var composeTarget = _composeOpen ? 1f : 0f;
        if (_composeT < composeTarget) _composeT = MathF.Min(composeTarget, _composeT + dt / 0.38f);
        else if (_composeT > composeTarget) _composeT = MathF.Max(composeTarget, _composeT - dt / 0.38f);

        // Tab strip: Following / Community / Trending, centred across the app width.
        string[] names = { "Following", "Community", "Trending" };
        var tabGap = 6f * scale;
        var totalW = 0f;
        for (var i = 0; i < names.Length; i++)
            totalW += ImGui.CalcTextSize(names[i]).X + 20f * scale;
        totalW += tabGap * (names.Length - 1);
        var tx = x + MathF.Max(0f, (contentSize.X - totalW) * 0.5f);
        for (var i = 0; i < names.Length; i++)
        {
            var tw = ImGui.CalcTextSize(names[i]).X + 20f * scale;
            var tp = new Vector2(tx, y + 2f * scale);
            ImGui.SetCursorScreenPos(tp);
            if (ImGui.InvisibleButton($"##kupo-tab-{i}", new Vector2(tw, tabsH - 4f * scale)))
                _tab = i;
            var hovered = ImGui.IsItemHovered();
            var active = _tab == i;
            dl.AddRectFilled(tp, tp + new Vector2(tw, tabsH - 4f * scale),
                ImGui.ColorConvertFloat4ToU32(active ? TabletChrome.Accent : hovered ? TabletChrome.RowHover : TabletChrome.Surface), 8f * scale);
            dl.AddText(new Vector2(tp.X + 10f * scale, tp.Y + (tabsH - 4f * scale - ImGui.GetTextLineHeight()) * 0.5f),
                ImGui.ColorConvertFloat4ToU32(active ? TabletChrome.Body : TabletChrome.Text), names[i]);
            tx += tw + tabGap;
        }

        // Card list (scrollable), below the tabs, down to the bottom of the app.
        var listY = y + tabsH + 4f * scale;
        var listH = MathF.Max(20f, bottomY - listY - 4f * scale);
        ImGui.SetCursorScreenPos(new Vector2(x, listY));
        ImGui.PushStyleColor(ImGuiCol.ChildBg, new Vector4(0f, 0f, 0f, 0f));
        ImGui.BeginChild("##kupo-list", new Vector2(contentSize.X, listH), false, ImGuiWindowFlags.None);
        if (_scrollToTop > 0.5f)
        {
            ImGui.SetScrollY(0f);
            _scrollToTop = 0f;
        }
        var listDl = ImGui.GetWindowDrawList();
        var posts = KupoFeed.Get(_tab);
        if (posts.Length == 0)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, ImGui.ColorConvertFloat4ToU32(TabletChrome.Muted));
            ImGui.TextUnformatted(_tab == 0 ? "No posts from people you follow yet." : "No posts yet.");
            ImGui.PopStyleColor();
        }
        var cardW = contentSize.X - 8f * scale;
        var pad = 10f * scale;
        var avatarS = 22f * scale;
        var lineH = ImGui.GetTextLineHeight();

        // Detailed post modal: shown over the list after everything else is drawn.
        var modalPost = _openPostId is not null ? posts.FirstOrDefault(p => p.Id == _openPostId) : null;
        if (modalPost is not null)
        {
            var modalPostId = modalPost.Id;
            ImGui.EndChild();
            ImGui.PopStyleColor();
            DrawComposeOverlay(dl, btnP, btnW, btnH, _composeT, scale);
            DrawPostModal(contentPos, contentSize, modalPost, scale);
            if (_openPostId is not null)
                AetherLensComments.Request(modalPostId);
            return;
        }

        foreach (var post in posts)
        {
            var wrapped = WrapText(post.Body, cardW - pad * 2f);
            var lines = wrapped.Split('\n');
            var maxLines = 3;
            var truncated = lines.Length > maxLines;
            var shownLines = truncated ? lines.Take(maxLines).ToArray() : lines;
            if (truncated)
            {
                var last = shownLines[maxLines - 1];
                shownLines[maxLines - 1] = last.Length > 1 ? last[..^1] + "…" : last + "…";
            }
            var bodyText = string.Join("\n", shownLines);
            var cardH = pad + avatarS + 4f * scale + shownLines.Length * lineH + pad + 18f * scale;

            // Expand animation for the just-posted card: its height grows from 0 so the older cards
            // below glide down to make room.
            var animT = 1f;
            if (post.Id == _glideId)
            {
                _glideT = MathF.Min(1f, _glideT + dt / 0.45f);
                animT = 1f - (1f - _glideT) * (1f - _glideT);
                if (_glideT >= 1f) _glideId = null;
            }
            var shownH = cardH * animT;
            var cardMin = ImGui.GetCursorScreenPos();
            var cardMax = cardMin + new Vector2(cardW, shownH);
            ImGui.Dummy(new Vector2(cardW, shownH + 10f * scale));
            if (animT <= 0.01f) continue;

            listDl.PushClipRect(cardMin, cardMax, true);
            var cardRect = new Vector2(cardW, cardH);
            var cardRadius = 12f * scale;
            // AetherLens-style card: flat Surface fill, 12px rounded corners, no border/shadow.
            listDl.AddRectFilled(cardMin, cardMin + cardRect, TabletChrome.GuiColor(TabletChrome.Surface), cardRadius);

            // Profile picture thumbnail (cropped to fill the square, preserving aspect ratio).
            var ap = cardMin + new Vector2(pad, pad);
            var tex = AvatarFor(post.AvatarUrl)?.GetWrapOrDefault();
            if (tex is not null && tex.Width > 0 && tex.Height > 0)
            {
                var uv = CoverUv(tex.Width, tex.Height);
                listDl.AddImageRounded(tex.Handle, ap, ap + new Vector2(avatarS, avatarS), uv.Item1, uv.Item2, 0xFFFFFFFFu, avatarS * 0.5f);
            }
            else
            {
                listDl.AddCircleFilled(ap + new Vector2(avatarS, avatarS) * 0.5f, avatarS * 0.5f, TabletChrome.GuiColor(TabletChrome.Track));
                var initial = AuthorOf(post).Substring(0, 1).ToUpperInvariant();
                var iw = ImGui.CalcTextSize(initial).X;
                listDl.AddText(ap + new Vector2((avatarS - iw) * 0.5f, (avatarS - lineH) * 0.5f), TabletChrome.GuiColor(TabletChrome.Text), initial);
            }

            // Author + age.
            var nameX = ap.X + avatarS + 6f * scale;
            var authorNameW = ImGui.CalcTextSize(AuthorOf(post)).X;
            listDl.AddText(new Vector2(nameX, ap.Y + (avatarS - lineH) * 0.5f), TabletChrome.GuiColor(TabletChrome.Text), AuthorOf(post));
            var age = FormatAge(post.CreatedAt);
            listDl.AddText(new Vector2(nameX + authorNameW + 8f * scale, ap.Y + (avatarS - lineH) * 0.5f), TabletChrome.GuiColor(TabletChrome.Muted), age);

            // Body text (clipped to 3 lines with an ellipsis; tap the card to open the detail card).
            var bodyY = ap.Y + avatarS + 4f * scale;
            listDl.AddText(new Vector2(cardMin.X + pad, bodyY), TabletChrome.GuiColor(TabletChrome.Text), bodyText);

            // Like / comment buttons (app card style).
            var actionsY = cardMin.Y + cardH - pad - 14f * scale;
            var ax = cardMin.X + pad;
            // Like: the cat-with-balloon icon + count.
            var likeCountText = post.LikeCount.ToString();
            var iconS = 16f * scale;
            var likeW = iconS + 4f * scale + ImGui.CalcTextSize(likeCountText).X + 14f * scale;
            ImGui.SetCursorScreenPos(new Vector2(ax, actionsY));
            if (ImGui.InvisibleButton($"##kupo-like-{post.Id}", new Vector2(likeW, iconS)))
            {
                post.LikedByMe = !post.LikedByMe;
                post.LikeCount += post.LikedByMe ? 1 : -1;
                KupoFeed.SetLike(post.Id, post.LikedByMe, post.LikeCount);
                if (!post.IsLocal && !post.Id.StartsWith("local-", StringComparison.Ordinal))
                    KupoActions.AddLike(post.Id);
            }
            var likeHover = ImGui.IsItemHovered();
            // Heart, matching the desktop app's post heart (filled when liked, outline otherwise).
            DrawHeart(listDl, new Vector2(ax, actionsY), iconS,
                post.LikedByMe ? ImGui.ColorConvertFloat4ToU32(TabletChrome.Accent) : ImGui.ColorConvertFloat4ToU32(likeHover ? TabletChrome.Text : TabletChrome.Muted), post.LikedByMe);
            listDl.AddText(new Vector2(ax + iconS + 4f * scale, actionsY + (iconS - lineH) * 0.5f),
                ImGui.ColorConvertFloat4ToU32(post.LikedByMe || likeHover ? TabletChrome.Accent : TabletChrome.Muted), likeCountText);
            ax += likeW + 10f * scale;

            // Comment
            var commentText = "Comment " + post.CommentCount;
            var commentW = ImGui.CalcTextSize(commentText).X + 14f * scale;
            ImGui.SetCursorScreenPos(new Vector2(ax, actionsY));
            if (ImGui.InvisibleButton($"##kupo-comment-{post.Id}", new Vector2(commentW, 16f * scale)))
            {
                _composeOpen = true;
                _replyPostId = post.Id;
                _replyAuthor = AuthorOf(post);
                _draft = string.Empty;
            }
            var commentHover = ImGui.IsItemHovered();
            listDl.AddText(new Vector2(ax + 4f * scale, actionsY + (16f * scale - lineH) * 0.5f),
                ImGui.ColorConvertFloat4ToU32(_replyPostId == post.Id || commentHover ? TabletChrome.Accent : TabletChrome.Muted), commentText);

            // Profile picture / author name tap: ask the desktop app to open its always-on-top
            // profile popup. Drawn BEFORE the open-card button below — ImGui gives the click to
            // the first overlapping item, so the open button would otherwise swallow it.
            ImGui.SetCursorScreenPos(ap);
            if (ImGui.InvisibleButton($"##kupo-pfp-{post.Id}", new Vector2(avatarS + 6f * scale + authorNameW, avatarS)))
                ProfileStore.Open(post.AuthorId);
            if (ImGui.IsItemHovered())
                ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);

            // Open the detailed card when the card itself is clicked (not the buttons above).
            ImGui.SetCursorScreenPos(cardMin);
            if (ImGui.InvisibleButton($"##kupo-open-{post.Id}", new Vector2(cardW, cardH - 26f * scale)))
            {
                _openPostId = post.Id;
                _postModalExpanded = false;
            }

            listDl.PopClipRect();

            // Lay the next card out below this one with the same 10px gap as AetherLens: the
            // buttons above moved the cursor, so reposition it instead of relying on the Dummy.
            ImGui.SetCursorScreenPos(new Vector2(cardMin.X, cardMin.Y + cardH + 10f * scale));
        }
        ImGui.EndChild();
        ImGui.PopStyleColor();

        DrawComposeOverlay(dl, btnP, btnW, btnH, _composeT, scale);
    }

    /// <summary>Compose bubble: a fixed-size speech bubble that fades in to the right of the
    /// Kupo! button, in the same style as the notification bubble (Surface fill, soft shadow,
    /// no outline, tail pointing at the button). Not the full width of the app.</summary>
    private void DrawComposeOverlay(ImDrawListPtr dl, Vector2 btnP, float btnW, float btnH, float composeT, float scale)
    {
        if (composeT <= 0.001f)
            return;
        var alpha = composeT * composeT;
        var A = (uint)(int)Math.Clamp(alpha * 255f, 0f, 255f) << 24;
        uint Col(uint rgb) => (rgb & 0x00FFFFFFu) | A;

        var pad = 10f * scale;
        var sendW = 40f * scale;
        var minTextW = ImGui.CalcTextSize("Write a post...").X;
        var bubbleW = MathF.Max(260f * scale, minTextW + pad * 2f + sendW + 8f * scale);
        var bubbleH = 34f * scale;
        var btnMidX = btnP.X + btnW * 0.5f;
        // Top-left button: the bubble hangs below it, left-aligned, tail pointing up at the button.
        var min = new Vector2(btnP.X, btnP.Y + btnH + 8f * scale);
        var max = new Vector2(min.X + bubbleW, min.Y + bubbleH);
        var radius = 12f * scale;

        // Shadow + body (no outline), same look as the notification bubble.
        var bodyCol = Col(ImGui.ColorConvertFloat4ToU32(TabletChrome.Surface));
        dl.AddRectFilled(min + new Vector2(0f, 3f * scale), max + new Vector2(0f, 3f * scale), Col(0x000000), radius);
        dl.AddRectFilled(min, max, bodyCol, radius);

        // Speech-bubble tail pointing up at the Kupo! button.
        var tail = new[]
        {
            new Vector2(btnMidX - 7f * scale, min.Y + 1f),
            new Vector2(btnMidX, min.Y - 8f * scale),
            new Vector2(btnMidX + 7f * scale, min.Y + 1f),
        };
        dl.AddTriangleFilled(tail[0], tail[1], tail[2], bodyCol);

        // Text box + plain "Post" label inside the bubble.
        var inputX = min.X + pad;
        var inputW = bubbleW - pad * 2f - sendW - 6f * scale;
        var inputY = min.Y + (bubbleH - ImGui.GetFrameHeight()) * 0.5f;
        ImGui.SetCursorScreenPos(new Vector2(inputX, inputY));
        ImGui.SetNextItemWidth(inputW);
        var hint = _replyPostId is null ? "Write a post..." : $"Reply to {_replyAuthor}...";
        ImGui.PushStyleColor(ImGuiCol.FrameBg, 0x00000000u);
        ImGui.PushStyleColor(ImGuiCol.Text, Col(ImGui.ColorConvertFloat4ToU32(TabletChrome.Text)));
        ImGui.InputTextWithHint("##kupo-compose", hint, ref _draft, 300);
        ImGui.PopStyleColor(2);

        var canSend = !string.IsNullOrWhiteSpace(_draft);
        var sendP = new Vector2(inputX + inputW + 6f * scale, inputY);
        ImGui.SetCursorScreenPos(sendP);
        var sendClicked = ImGui.InvisibleButton("##kupo-send", new Vector2(sendW, ImGui.GetFrameHeight())) && canSend;
        var sendHover = ImGui.IsItemHovered();
        var sendLabel = "Post";
        var sw = ImGui.CalcTextSize(sendLabel).X;
        dl.AddText(new Vector2(sendP.X + (sendW - sw) * 0.5f, sendP.Y + (ImGui.GetFrameHeight() - ImGui.GetTextLineHeight()) * 0.5f),
            Col(ImGui.ColorConvertFloat4ToU32(sendHover ? TabletChrome.Accent : TabletChrome.Text)), sendLabel);

        if (sendClicked)
        {
            var body = _draft.Trim();
            _draft = string.Empty;
            if (_replyPostId is not null)
            {
                AetherLensComments.AddPending(_replyPostId, body);
                AetherLensComments.AddLocal(_replyPostId, "You", body);
                KupoFeed.BumpComment(_replyPostId);
                _replyPostId = null;
                _replyAuthor = null;
            }
            else
            {
                var local = new KupoPost
                {
                    Id = "local-" + Guid.NewGuid().ToString("N"),
                    Body = body,
                    Username = "You",
                    DisplayName = "You",
                    StoreName = "You",
                    CreatedAt = DateTime.UtcNow,
                    IsLocal = true,
                };
                KupoActions.AddPost(body);
                if (_tab != 2)
                    KupoFeed.AddLocal(local);
                _glideId = local.Id;
                _glideT = 0f;
                _scrollToTop = 1f;
            }
            _composeOpen = false;
        }
    }

    /// <summary>The opened post as a centred modal (~75% of the tablet screen): header with the
    /// author and date + X close, the full body, Like/Comments row, a comment box (Enter posts)
    /// and the comments below — the same layout as the Wardrobe app's feed post modal.
    /// Drawn in its own ImGui window so its buttons and input capture the mouse above the list.</summary>
    private void DrawPostModal(Vector2 contentPos, Vector2 contentSize, KupoPost post, float scale)
    {
        var lineH = ImGui.GetTextLineHeight();

        // Dim backdrop over the whole tablet screen (drawn on the tablet's draw list, below the modal).
        ImGui.GetWindowDrawList().AddRectFilled(contentPos, contentPos + contentSize, 0xB0000000u);

        // Modal: 75% of the screen, centred, but grows to fit the content within that box. When
        // expanded it shifts into the right half of the screen at full height.
        var comments = AetherLensComments.For(post.Id);
        var expanded = _postModalExpanded;
        var pad = 16f * scale;
        var headerH = 44f * scale;
        var actionsH = 34f * scale;
        var inputH = 34f * scale;
        var mw = expanded ? contentSize.X * 0.5f - 12f * scale : contentSize.X * 0.75f;
        var innerW = mw - pad * 2f;
        var bodyWrapped = WrapText(post.Body, innerW);
        var bodyLines = bodyWrapped.Split('\n').Length;
        float mh;
        Vector2 mMin;
        if (expanded)
        {
            mh = contentSize.Y - 20f * scale;
            mMin = new Vector2(contentPos.X + contentSize.X * 0.5f + 4f * scale, contentPos.Y + 10f * scale);
        }
        else
        {
            var shownCount = Math.Min(3, comments.Length);
            var commentsH = 24f * scale;
            for (var i = Math.Max(0, comments.Length - shownCount); i < comments.Length; i++)
            {
                var c = comments[i];
                var authorW = ImGui.CalcTextSize(c.Author).X;
                var cLines = WrapText(c.Body, MathF.Max(40f, innerW - authorW - 6f * scale)).Split('\n').Length;
                commentsH += cLines * lineH + 4f * scale;
            }
            if (comments.Length > 3) commentsH += 24f * scale;
            var naturalH = headerH + pad + bodyLines * lineH + pad + 1f + actionsH + pad + inputH + pad + commentsH + pad;
            mh = MathF.Min(contentSize.Y * 0.75f, naturalH);
            mMin = new Vector2(contentPos.X + (contentSize.X - mw) * 0.5f, contentPos.Y + (contentSize.Y - mh) * 0.5f);
        }
        var mMax = mMin + new Vector2(mw, mh);

        // Clicking outside the modal card closes it.
        if (ImGui.IsMouseClicked(ImGuiMouseButton.Left) && !ImGui.IsMouseHoveringRect(mMin, mMax))
        {
            _openPostId = null;
            _postModalExpanded = false;
            return;
        }

        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.SetNextWindowPos(mMin, ImGuiCond.Always);
        ImGui.SetNextWindowSize(new Vector2(mw, mh), ImGuiCond.Always);
        var modalFlags = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoSavedSettings
                         | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse;
        ImGui.Begin("##kupo-post-modal", modalFlags);
        try
        {
            // Match the tablet's font scale inside this window so the text measured above
            // (line height, wrapped body width) is the size actually drawn here — otherwise the
            // modal used the unscaled font and the wrapped body spilled past the right padding.
            ImGui.SetWindowFontScale(1f);
            var activeFontPx = MathF.Max(1f, ImGui.GetFontSize());
            ImGui.SetWindowFontScale((20f * (scale / 1.3f)) / activeFontPx);

            var dl = ImGui.GetWindowDrawList();
            // Shadow + card.
            dl.AddRectFilled(mMin + new Vector2(0f, 4f * scale), mMax + new Vector2(0f, 4f * scale), 0x66000000u, 14f * scale);
            dl.AddRectFilled(mMin, mMax, ImGui.ColorConvertFloat4ToU32(TabletChrome.Surface), 14f * scale);
            dl.AddRect(mMin, mMax, TabletChrome.GuiColor(TabletChrome.Track), 14f * scale, ImDrawFlags.RoundCornersAll, 1f);

            // Header: "AUTHOR · 5m ago" on the left, X close on the right.
            var headerY = mMin.Y + headerH * 0.5f;
            var headerText = $"{AuthorOf(post).ToUpperInvariant()} · {FormatAge(post.CreatedAt)} ago";
            dl.AddText(new Vector2(mMin.X + pad, headerY - lineH * 0.5f), TabletChrome.GuiColor(TabletChrome.Accent), headerText);
            var closeS = 26f * scale;
            var closeP = new Vector2(mMax.X - pad - closeS, mMin.Y + (headerH - closeS) * 0.5f);
            // Hit-test the X directly in screen space instead of an InvisibleButton: the button
            // could lose the click to the card buttons underneath on the first frame.
            var closeRectMax = closeP + new Vector2(closeS, closeS);
            var closeInside = ImGui.IsMouseHoveringRect(closeP, closeRectMax);
            if (closeInside && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            {
                _openPostId = null;
                _postModalExpanded = false;
            }
            var closeHover = closeInside;
            dl.AddRectFilled(closeP, closeP + new Vector2(closeS, closeS), ImGui.ColorConvertFloat4ToU32(closeHover ? TabletChrome.RowHover : TabletChrome.Track), 8f * scale);
            var cx = closeP.X + closeS * 0.5f;
            var cy = closeP.Y + closeS * 0.5f;
            var xr = 5f * scale;
            var closeCol = TabletChrome.GuiColor(TabletChrome.Text);
            dl.AddLine(new Vector2(cx - xr, cy - xr), new Vector2(cx + xr, cy + xr), closeCol, 1.5f * scale);
            dl.AddLine(new Vector2(cx - xr, cy + xr), new Vector2(cx + xr, cy - xr), closeCol, 1.5f * scale);
            dl.AddLine(new Vector2(mMin.X + pad, mMin.Y + headerH), new Vector2(mMax.X - pad, mMin.Y + headerH), TabletChrome.GuiColor(TabletChrome.Track), 1f);

            // Body.
            var y = mMin.Y + headerH + pad;
            dl.AddText(new Vector2(mMin.X + pad, y), TabletChrome.GuiColor(TabletChrome.Text), bodyWrapped);
            y += bodyLines * lineH + pad;
            dl.AddLine(new Vector2(mMin.X + pad, y), new Vector2(mMax.X - pad, y), TabletChrome.GuiColor(TabletChrome.Track), 1f);
            y += 1f + 8f * scale;

            // Like (cat-with-balloon icon) / Comments pill buttons.
            var likeCountText = post.LikeCount.ToString();
            var likeIconS = 16f * scale;
            var likeW = likeIconS + 4f * scale + ImGui.CalcTextSize(likeCountText).X + 24f * scale;
            var buttonH = 24f * scale;
            var likeP = new Vector2(mMin.X + pad, y);
            ImGui.SetCursorScreenPos(likeP);
            if (ImGui.InvisibleButton($"##kupo-modal-like-{post.Id}", new Vector2(likeW, buttonH)))
            {
                post.LikedByMe = !post.LikedByMe;
                post.LikeCount += post.LikedByMe ? 1 : -1;
                KupoFeed.SetLike(post.Id, post.LikedByMe, post.LikeCount);
                if (!post.IsLocal && !post.Id.StartsWith("local-", StringComparison.Ordinal))
                    KupoActions.AddLike(post.Id);
            }
            var likeHover = ImGui.IsItemHovered();
            dl.AddRectFilled(likeP, likeP + new Vector2(likeW, buttonH), ImGui.ColorConvertFloat4ToU32(post.LikedByMe || likeHover ? TabletChrome.RowHover : TabletChrome.Track), 8f * scale);
            var likeIconP = new Vector2(likeP.X + 12f * scale, likeP.Y + (buttonH - likeIconS) * 0.5f);
            DrawHeart(dl, likeIconP, likeIconS,
                ImGui.ColorConvertFloat4ToU32(post.LikedByMe ? TabletChrome.Accent : TabletChrome.Text), post.LikedByMe);
            dl.AddText(new Vector2(likeIconP.X + likeIconS + 4f * scale, likeP.Y + (buttonH - lineH) * 0.5f),
                ImGui.ColorConvertFloat4ToU32(post.LikedByMe ? TabletChrome.Accent : TabletChrome.Text), likeCountText);

            var commentText = $"Comments {post.CommentCount}";
            var commentW = ImGui.CalcTextSize(commentText).X + 24f * scale;
            var commentP = new Vector2(likeP.X + likeW + 8f * scale, y);
            ImGui.SetCursorScreenPos(commentP);
            ImGui.InvisibleButton($"##kupo-modal-comments-{post.Id}", new Vector2(commentW, buttonH));
            var commentHover = ImGui.IsItemHovered();
            dl.AddRectFilled(commentP, commentP + new Vector2(commentW, buttonH), ImGui.ColorConvertFloat4ToU32(commentHover ? TabletChrome.RowHover : TabletChrome.Track), 8f * scale);
            dl.AddText(new Vector2(commentP.X + 12f * scale, commentP.Y + (buttonH - lineH) * 0.5f), TabletChrome.GuiColor(TabletChrome.Text), commentText);
            y += buttonH + 10f * scale;

            // Comment box: "Write a comment..." — Enter posts the comment.
            ImGui.SetCursorScreenPos(new Vector2(mMin.X + pad, y));
            ImGui.SetNextItemWidth(innerW);
            ImGui.PushStyleColor(ImGuiCol.FrameBg, ImGui.ColorConvertFloat4ToU32(TabletChrome.Track));
            ImGui.PushStyleColor(ImGuiCol.Text, ImGui.ColorConvertFloat4ToU32(TabletChrome.Text));
            var submitted = ImGui.InputTextWithHint("##kupo-modal-comment", "Write a comment...", ref _draft, 500, ImGuiInputTextFlags.EnterReturnsTrue);
            ImGui.PopStyleColor(2);
            if (submitted)
            {
                var body = _draft.Trim();
                if (body.Length > 0)
                {
                    _draft = string.Empty;
                    AetherLensComments.AddPending(post.Id, body);
                    AetherLensComments.AddLocal(post.Id, "You", body);
                    // Bump the count once (KupoFeed.BumpComment updates the shared feed arrays,
                    // which already hold this same post instance — so don't increment again here).
                    KupoFeed.BumpComment(post.Id);
                }
            }
            // After submitting, return focus to the tablet window (not the box).
            if (submitted) ImGui.SetKeyboardFocusHere(-1);
            y += inputH + 10f * scale;

            // Comments list.
            if (!expanded)
            {
                if (comments.Length == 0)
                {
                    dl.AddText(new Vector2(mMin.X + pad, y), TabletChrome.GuiColor(TabletChrome.Muted), "No comments yet.");
                }
                else
                {
                    // Only the latest 3 comments in the compact modal; Expand shows the rest.
                    var first = Math.Max(0, comments.Length - 3);
                    for (var i = first; i < comments.Length; i++)
                    {
                        var c = comments[i];
                        if (y + lineH > mMax.Y - pad) break;
                        dl.AddText(new Vector2(mMin.X + pad, y), TabletChrome.GuiColor(TabletChrome.Muted), c.Author);
                        var authorW = ImGui.CalcTextSize(c.Author).X;
                        var cBodyWrapped = WrapText(c.Body, MathF.Max(40f, innerW - authorW - 6f * scale));
                        dl.AddText(new Vector2(mMin.X + pad + authorW + 6f * scale, y), TabletChrome.GuiColor(TabletChrome.Text), cBodyWrapped);
                        y += cBodyWrapped.Split('\n').Length * lineH + 4f * scale;
                    }
                    if (comments.Length > 0)
                    {
                        var expandLabel = "Expand";
                        var expandW = ImGui.CalcTextSize(expandLabel).X + 24f * scale;
                        var expY = MathF.Min(y + 2f * scale, mMax.Y - pad - 22f * scale);
                        var expP = new Vector2(mMin.X + pad, expY);
                        ImGui.SetCursorScreenPos(expP);
                        if (ImGui.InvisibleButton($"##kupo-modal-expand-{post.Id}", new Vector2(expandW, 22f * scale)))
                            _postModalExpanded = true;
                        var expHover = ImGui.IsItemHovered();
                        dl.AddRectFilled(expP, expP + new Vector2(expandW, 22f * scale), ImGui.ColorConvertFloat4ToU32(expHover ? TabletChrome.RowHover : TabletChrome.Track), 8f * scale);
                        dl.AddText(new Vector2(expP.X + 12f * scale, expP.Y + (22f * scale - lineH) * 0.5f), TabletChrome.GuiColor(TabletChrome.Text), expandLabel);
                    }
                }
            }
            else
            {
                // Expanded: the post stays at the top, comments scroll below it.
                var listH = MathF.Max(20f, mMax.Y - pad - y);
                ImGui.SetCursorScreenPos(new Vector2(mMin.X + pad, y));
                ImGui.PushStyleColor(ImGuiCol.ChildBg, new Vector4(0f, 0f, 0f, 0f));
                ImGui.BeginChild($"##kupo-modal-comments-list-{post.Id}", new Vector2(innerW, listH), false, ImGuiWindowFlags.None);
                if (comments.Length == 0)
                {
                    ImGui.PushStyleColor(ImGuiCol.Text, ImGui.ColorConvertFloat4ToU32(TabletChrome.Muted));
                    ImGui.TextUnformatted("No comments yet.");
                    ImGui.PopStyleColor();
                }
                else
                {
                    foreach (var c in comments)
                    {
                        ImGui.PushStyleColor(ImGuiCol.Text, ImGui.ColorConvertFloat4ToU32(TabletChrome.Muted));
                        ImGui.TextUnformatted(c.Author);
                        ImGui.PopStyleColor();
                        ImGui.PushStyleColor(ImGuiCol.Text, ImGui.ColorConvertFloat4ToU32(TabletChrome.Text));
                        ImGui.TextWrapped(c.Body);
                        ImGui.PopStyleColor();
                        ImGui.Dummy(new Vector2(0f, 4f * scale));
                    }
                }
                ImGui.EndChild();
                ImGui.PopStyleColor();
            }
        }
        finally
        {
            ImGui.End();
            ImGui.PopStyleVar();
        }
    }

    /// <summary>UV range that crops a texture to a square (cover), preserving its aspect ratio.</summary>
    private static (Vector2, Vector2) CoverUv(int w, int h)
    {
        if (w <= 0 || h <= 0) return (Vector2.Zero, Vector2.One);
        var aspect = (float)w / h;
        if (aspect > 1f)
        {
            var u = (1f - 1f / aspect) * 0.5f;
            return (new Vector2(u, 0f), new Vector2(1f - u, 1f));
        }
        if (aspect < 1f)
        {
            var v = (1f - aspect) * 0.5f;
            return (new Vector2(0f, v), new Vector2(1f, 1f - v));
        }
        return (Vector2.Zero, Vector2.One);
    }

    private static string WrapText(string text, float width)
    {
        if (width <= 10f) return text;
        var words = text.Split(' ');
        var lines = new List<string>();
        var cur = string.Empty;
        foreach (var w in words)
        {
            var attempt = cur.Length == 0 ? w : cur + " " + w;
            if (ImGui.CalcTextSize(attempt).X <= width || cur.Length == 0)
                cur = attempt;
            else
            {
                lines.Add(cur);
                cur = w;
            }
        }
        if (cur.Length > 0) lines.Add(cur);
        return string.Join("\n", lines);
    }
}
