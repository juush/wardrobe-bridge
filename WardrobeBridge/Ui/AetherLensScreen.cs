using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Plugin.Services;
using System.Numerics;

namespace WardrobeBridge.Ui;

/// <summary>One AetherLens post shown in the tablet's feed app (mirrors the desktop app's AetherLens column).</summary>
internal sealed class AetherLensPost
{
    public string Id { get; init; } = "";
    public string AuthorId { get; init; } = "";
    public string Body { get; init; } = "";
    public string StoreName { get; init; } = "";
    public string Username { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string ImageUrl { get; init; } = "";
    public string AvatarUrl { get; init; } = "";
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
}

/// <summary>
/// In-memory AetherLens feed, filled by the desktop app through POST /notify (`aetherlens_feed`).
/// The tablet app reads it every frame, so keep it small (the app sends the latest posts).
/// </summary>
internal static class AetherLensFeed
{
    private static readonly object Gate = new();
    private static AetherLensPost[] _posts = Array.Empty<AetherLensPost>();

    public static AetherLensPost[] Posts
    {
        get { lock (Gate) return _posts; }
    }

    public static void Set(IEnumerable<AetherLensPost> posts)
    {
        lock (Gate) _posts = posts.ToArray();
    }

    public static void Clear()
    {
        lock (Gate) _posts = Array.Empty<AetherLensPost>();
    }
}

/// <summary>
/// AetherLens tablet app: an Instagram-style feed — a scrollable column of posts with a header
/// (store · date), a thumbnail, and the caption. Clicking a post opens it full width with its
/// image and caption; the back button (or the tablet's Back) returns to the feed.
/// </summary>
internal sealed class AetherLensScreen
{
    private readonly ITextureProvider _textures;
    private readonly IPluginLog _log;
    private readonly System.Net.Http.HttpClient _http = WardrobeBridge.Security.RemoteFetch.NewClient(TimeSpan.FromSeconds(15));

    // The feed is pushed by the desktop app via /notify; if the app isn't running (or hadn't had
    // the feed yet when it last ran), pull it once directly from the bridge on first open.
    private DateTime _lastPull = DateTime.MinValue;
    private readonly Configuration _config;

    private readonly Dictionary<string, ISharedImmediateTexture?> _texturesByUrl = new(StringComparer.Ordinal);
    private readonly HashSet<string> _failed = new(StringComparer.Ordinal);
    private string? _openPostId;
    private string _commentDraft = string.Empty;

    public AetherLensScreen(ITextureProvider textures, IPluginLog log, Configuration config)
    {
        _textures = textures;
        _log = log;
        _config = config;
    }

    public bool IsOpenPost => _openPostId is not null;

    public void ClosePost()
    {
        _openPostId = null;
        _commentDraft = string.Empty;
    }

    /// <summary>Downloads (once) a local file for the remote image URL and returns it as a texture.</summary>
    private ISharedImmediateTexture? ImageFor(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (_texturesByUrl.TryGetValue(url, out var cached)) return cached;
        if (_failed.Contains(url)) return null;
        _texturesByUrl[url] = null; // mark in-flight

        try
        {
            var dir = Path.Combine(Path.GetTempPath(), "wardrobe-aetherlens");
            Directory.CreateDirectory(dir);
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(url))).ToLowerInvariant();
            var ext = Path.GetExtension(new Uri(url).AbsolutePath);
            if (string.IsNullOrEmpty(ext) || ext.Length > 5) ext = ".img";
            var file = Path.Combine(dir, hash + ext);
            if (!File.Exists(file) || new FileInfo(file).Length == 0)
            {
                var bytes = WardrobeBridge.Security.RemoteFetch.TryGetBytes(_http, url, WardrobeBridge.Security.UrlValidator.DownloadKind.Image, out var err);
                if (bytes is null) throw new InvalidOperationException("image download rejected: " + err);
                File.WriteAllBytes(file, bytes);
            }
            var tex = _textures.GetFromFile(file);
            _texturesByUrl[url] = tex;
            return tex;
        }
        catch (Exception e)
        {
            _failed.Add(url);
            _log.Debug(e, $"[AetherLens] could not load image {url}");
            return null;
        }
    }

    /// <summary>Fallback: GET /aetherlens/feed from the bridge (the app also pushes the same data).</summary>
    private void PullFeedFromBridge()
    {
        try
        {
            var port = _config.Port;
            var resp = _http.GetStringAsync($"http://127.0.0.1:{port}/aetherlens/feed").GetAwaiter().GetResult();
            var json = System.Text.Json.JsonDocument.Parse(resp);
            if (!json.RootElement.TryGetProperty("posts", out var arr) || arr.ValueKind != System.Text.Json.JsonValueKind.Array) return;
            var posts = new List<AetherLensPost>();
            foreach (var item in arr.EnumerateArray())
            {
                DateTime.TryParse(item.TryGetProperty("created_at", out var c) ? c.GetString() : null, out var created);
                posts.Add(new AetherLensPost
                {
                    Id = item.TryGetProperty("id", out var id) ? id.GetString() ?? "" : "",
                    Body = item.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "",
                    StoreName = item.TryGetProperty("store_name", out var sn) ? sn.GetString() ?? "" : "",
                    Username = item.TryGetProperty("username", out var un) ? un.GetString() ?? "" : "",
                    DisplayName = item.TryGetProperty("display_name", out var dn) ? dn.GetString() ?? "" : "",
                    ImageUrl = item.TryGetProperty("image_url", out var iu) ? iu.GetString() ?? "" : "",
                    CreatedAt = created == default ? DateTime.UtcNow : created.ToUniversalTime(),
                });
            }
            if (posts.Count > 0) AetherLensFeed.Set(posts);
        }
        catch
        {
            // bridge not reachable; the pushed feed will show up when the app sends it
        }
    }

    private static string AuthorOf(AetherLensPost p)
    {
        if (!string.IsNullOrWhiteSpace(p.StoreName)) return p.StoreName;
        if (!string.IsNullOrWhiteSpace(p.DisplayName)) return p.DisplayName;
        return p.Username;
    }

    /// <summary>
    /// Draws the texture cover-fit into [min,max] (scaled up to fill, centered, excess cropped) so it
    /// is never squished; the clip rect keeps it inside the box with the given corner radius.
    /// Falls back to a placeholder rect when the texture is missing.
    /// </summary>
    private static void DrawImageCover(ImDrawListPtr dl, ISharedImmediateTexture? tex, Vector2 min, Vector2 max, float rounding)
    {
        var wrap = tex?.GetWrapOrDefault();
        if (wrap is null || wrap.Width <= 0 || wrap.Height <= 0)
        {
            dl.AddRectFilled(min, max, TabletChrome.GuiColor(TabletChrome.Track), rounding);
            return;
        }
        var box = max - min;
        var scale = MathF.Max(box.X / wrap.Width, box.Y / wrap.Height);
        var drawSize = new Vector2(wrap.Width * scale, wrap.Height * scale);
        var drawPos = min + (box - drawSize) * 0.5f;
        dl.PushClipRect(min, max, true);
        dl.AddImageRounded(wrap.Handle, drawPos, drawPos + drawSize, Vector2.Zero, Vector2.One, 0xFFFFFFFFu, rounding);
        dl.PopClipRect();
    }

    public void Draw(Vector2 contentPos, Vector2 contentSize, float scale)
    {
        if (AetherLensFeed.Posts.Length == 0 && (DateTime.UtcNow - _lastPull).TotalSeconds > 10)
        {
            _lastPull = DateTime.UtcNow;
            PullFeedFromBridge();
        }

        var posts = AetherLensFeed.Posts;
        if (_openPostId is not null)
        {
            var post = posts.FirstOrDefault(p => p.Id == _openPostId);
            if (post is null)
            {
                _openPostId = null;
            }
            else
            {
                DrawPost(post, contentPos, contentSize, scale);
                return;
            }
        }
        DrawFeed(posts, contentPos, contentSize, scale);
    }

    private void DrawFeed(AetherLensPost[] posts, Vector2 contentPos, Vector2 contentSize, float scale)
    {
        // Header: app title.
        var titleH = 30f * scale;
        ImGui.SetCursorScreenPos(new Vector2(contentPos.X + 4f * scale, contentPos.Y + 2f * scale));
        ImGui.PushStyleColor(ImGuiCol.Text, TabletChrome.GuiColor(TabletChrome.Text));
        ImGui.TextUnformatted("AetherLens");
        ImGui.PopStyleColor();

        ImGui.SetCursorScreenPos(new Vector2(contentPos.X, contentPos.Y + titleH));
        ImGui.BeginChild("##aetherlens-feed", new Vector2(contentSize.X, contentSize.Y - titleH), false, ImGuiWindowFlags.None);

        if (posts.Length == 0)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, TabletChrome.GuiColor(TabletChrome.Muted));
            ImGui.TextWrapped("No AetherLens posts yet. New posts from the app will show up here.");
            ImGui.PopStyleColor();
            ImGui.EndChild();
            return;
        }

        var dl = ImGui.GetWindowDrawList();
        var cardW = contentSize.X - 8f * scale;
        var cardH = 96f * scale;

        foreach (var p in posts)
        {
            var cardMin = ImGui.GetCursorScreenPos();
            var cardMax = cardMin + new Vector2(cardW, cardH);
            dl.AddRectFilled(cardMin, cardMax, TabletChrome.GuiColor(TabletChrome.Surface), 12f * scale);

            // Avatar + author line (real profile picture when the app sent one).
            var av = cardMin + new Vector2(20f * scale, 22f * scale);
            var avTex = ImageFor(p.AvatarUrl)?.GetWrapOrDefault();
            if (avTex is not null && avTex.Width > 0 && avTex.Height > 0)
            {
                DrawImageCover(dl, ImageFor(p.AvatarUrl), av - new Vector2(12f * scale, 12f * scale), av + new Vector2(12f * scale, 12f * scale), 12f * scale);
            }
            else
            {
                dl.AddCircleFilled(av, 12f * scale, TabletChrome.GuiColor(TabletChrome.Accent));
            }
            var author = AuthorOf(p);
            dl.AddText(new Vector2(av.X + 20f * scale, cardMin.Y + 12f * scale), TabletChrome.GuiColor(TabletChrome.Text), author);
            var date = p.CreatedAt.ToLocalTime().ToString("MMM d");
            var dw = ImGui.CalcTextSize(date).X;
            dl.AddText(new Vector2(cardMax.X - 14f * scale - dw, cardMin.Y + 12f * scale), TabletChrome.GuiColor(TabletChrome.Muted), date);

            var cap = p.Body;
            if (cap.Length > 46) cap = cap[..46] + "...";
            dl.AddText(new Vector2(cardMin.X + 14f * scale, cardMin.Y + 44f * scale), TabletChrome.GuiColor(TabletChrome.Muted), cap);

            // Thumbnail square on the right.
            var thumb = 60f * scale;
            var tMin = new Vector2(cardMax.X - thumb - 12f * scale, cardMin.Y + (cardH - thumb) * 0.5f);
            DrawImageCover(dl, ImageFor(p.ImageUrl), tMin, tMin + new Vector2(thumb, thumb), 8f * scale);

            // Profile picture / author tap: ask the desktop app to open its always-on-top profile
            // popup. Registered BEFORE the open-card button below — ImGui gives the click to the
            // first overlapping item, so the open button would otherwise swallow it.
            var authorNameW = ImGui.CalcTextSize(AuthorOf(p)).X;
            ImGui.SetCursorScreenPos(cardMin + new Vector2(8f * scale, 10f * scale));
            if (ImGui.InvisibleButton($"##aetherlens-pfp-{p.Id}", new Vector2(24f * scale + 20f * scale + authorNameW, 24f * scale)))
                ProfileStore.Open(p.AuthorId);
            if (ImGui.IsItemHovered())
                ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);

            ImGui.InvisibleButton($"##aetherlens-post-{p.Id}", new Vector2(cardW, cardH));
            if (ImGui.IsItemClicked())
                _openPostId = p.Id;

            ImGui.Dummy(new Vector2(0f, 10f * scale));
        }

        ImGui.EndChild();
    }

    private void DrawPost(AetherLensPost post, Vector2 contentPos, Vector2 contentSize, float scale)
    {
        EnsureCommentsRequested(post.Id);

        var dl = ImGui.GetWindowDrawList();

        // Back row + author.
        ImGui.SetCursorScreenPos(new Vector2(contentPos.X + 4f * scale, contentPos.Y + 2f * scale));
        if (ImGui.InvisibleButton("##aetherlens-back", new Vector2(64f * scale, 22f * scale)))
        {
            ClosePost();
            return;
        }
        var backHovered = ImGui.IsItemHovered();
        dl.AddText(new Vector2(contentPos.X + 4f * scale, contentPos.Y + 2f * scale), TabletChrome.GuiColor(backHovered ? TabletChrome.Text : TabletChrome.Accent), "< back");
        dl.AddText(new Vector2(contentPos.X + 76f * scale, contentPos.Y + 2f * scale), TabletChrome.GuiColor(TabletChrome.Text), AuthorOf(post));

        var top = contentPos.Y + 30f * scale;
        var bodyH = contentSize.Y - 30f * scale;
        var gap = 10f * scale;
        var leftW = MathF.Max(contentSize.X * 0.55f, contentSize.X - 300f * scale);
        leftW = MathF.Min(leftW, contentSize.X - 160f * scale);
        var rightW = contentSize.X - leftW - gap;

        // Left: image fills the column; caption + timestamp pinned at the bottom under it.
        ImGui.SetCursorScreenPos(new Vector2(contentPos.X, top));
        ImGui.BeginChild("##aetherlens-post-left", new Vector2(leftW, bodyH), false, ImGuiWindowFlags.None);
        var ldl = ImGui.GetWindowDrawList();
        var imgW = leftW - 8f * scale;
        var capH = 46f * scale;
        var imgH = MathF.Max(40f, bodyH - capH);
        var leftX = contentPos.X;
        var imgMin = new Vector2(leftX, top);
        var imgMax = imgMin + new Vector2(imgW, imgH);
        DrawImageCover(ldl, ImageFor(post.ImageUrl), imgMin, imgMax, 12f * scale);
        ImGui.Dummy(new Vector2(imgW, imgH));

        ImGui.SetCursorScreenPos(new Vector2(leftX, top + imgH + 4f * scale));
        ImGui.PushStyleColor(ImGuiCol.Text, TabletChrome.GuiColor(TabletChrome.Text));
        ImGui.TextWrapped(post.Body);
        ImGui.PopStyleColor();
        ImGui.EndChild();

        // Right: comments list (scrolling) + comment box at the bottom.
        var rx = contentPos.X + leftW + gap;
        ImGui.SetCursorScreenPos(new Vector2(rx, top));
        ImGui.BeginChild("##aetherlens-comments", new Vector2(rightW, bodyH), false, ImGuiWindowFlags.None);
        var rdl = ImGui.GetWindowDrawList();
        var comments = AetherLensComments.For(post.Id);
        var headerH = 22f * scale;
        rdl.AddText(new Vector2(ImGui.GetCursorScreenPos().X, ImGui.GetCursorScreenPos().Y), TabletChrome.GuiColor(TabletChrome.Muted), $"Comments ({comments.Length})");
        ImGui.Dummy(new Vector2(0f, headerH));

        var boxH = ImGui.GetFrameHeight() + 6f * scale;
        var listH = MathF.Max(20f, bodyH - headerH - boxH);
        ImGui.BeginChild("##aetherlens-comment-list", new Vector2(rightW, listH), false, ImGuiWindowFlags.NoScrollbar);
        var cdl = ImGui.GetWindowDrawList();
        if (comments.Length == 0)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, TabletChrome.GuiColor(TabletChrome.Muted));
            ImGui.TextWrapped("No comments yet.");
            ImGui.PopStyleColor();
        }
        foreach (var c in comments)
        {
            var cardMin = ImGui.GetCursorScreenPos();
            var cardW = ImGui.GetContentRegionAvail().X;
            // Wrap the body to the card width so the height fits the text.
            var wrapped = WrapText(c.Body, cardW - 16f * scale);
            var lineH = ImGui.GetTextLineHeight();
            var cardH = 12f * scale + lineH + wrapped.Length * lineH + 8f * scale;
            var cardMax = cardMin + new Vector2(cardW, cardH);
            ImGui.Dummy(new Vector2(cardW, cardH));
            cdl.AddRectFilled(cardMin, cardMax, TabletChrome.GuiColor(TabletChrome.Surface), 10f * scale);
            cdl.AddText(cardMin + new Vector2(8f * scale, 5f * scale), TabletChrome.GuiColor(TabletChrome.Accent), c.Author);
            cdl.AddText(cardMin + new Vector2(8f * scale, 5f * scale + lineH), TabletChrome.GuiColor(TabletChrome.Text), wrapped);
        }
        ImGui.EndChild();

        // Comment box pinned under the list.
        ImGui.SetCursorScreenPos(new Vector2(rx, top + bodyH - ImGui.GetFrameHeight() - 4f * scale));
        var inputW = rightW - 62f * scale;
        ImGui.SetNextItemWidth(inputW);
        ImGui.InputTextWithHint("##aetherlens-comment-input", "Write a comment...", ref _commentDraft, 500);
        ImGui.SameLine(0f, 4f * scale);
        var canSend = !string.IsNullOrWhiteSpace(_commentDraft);
        var sendW = rightW - inputW - 8f * scale;
        ImGui.SetCursorScreenPos(new Vector2(rx + inputW + 6f * scale, top + bodyH - ImGui.GetFrameHeight() - 4f * scale));
        if (ImGui.InvisibleButton("##aetherlens-send", new Vector2(sendW, ImGui.GetFrameHeight())) && canSend)
        {
            var body = _commentDraft.Trim();
            AetherLensComments.AddPending(post.Id, body);
            AetherLensComments.AddLocal(post.Id, "You", body);
            _commentDraft = string.Empty;
        }
        var sendHover = ImGui.IsItemHovered();
        var sendMin = ImGui.GetItemRectMin();
        var sendMax = ImGui.GetItemRectMax();
        var sdl = ImGui.GetWindowDrawList();
        sdl.AddRectFilled(sendMin, sendMax, TabletChrome.GuiColor(canSend ? (sendHover ? TabletChrome.Accent : TabletChrome.AccentDim) : TabletChrome.Track), 8f * scale);
        var sw = ImGui.CalcTextSize("Send").X;
        sdl.AddText(new Vector2(sendMin.X + (sendMax.X - sendMin.X - sw) * 0.5f, sendMin.Y + 2f * scale), TabletChrome.GuiColor(TabletChrome.Text), "Send");

        ImGui.EndChild();
    }

    private void EnsureCommentsRequested(string postId)
    {
        if (_requestedPostId == postId) return;
        _requestedPostId = postId;
        AetherLensComments.Request(postId);
    }

    private string? _requestedPostId;

    /// <summary>Simple greedy word wrap: joins lines that fit into the given pixel width.</summary>
    private string WrapText(string text, float width)
    {
        if (width <= 10f) return text;
        var words = text.Split(' ');
        var lines = new List<string>();
        var cur = string.Empty;
        foreach (var w in words)
        {
            var attempt = cur.Length == 0 ? w : cur + " " + w;
            if (ImGui.CalcTextSize(attempt).X <= width || cur.Length == 0)
            {
                cur = attempt;
            }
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
