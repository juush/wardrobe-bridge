using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Plugin.Services;
using System.Numerics;

namespace WardrobeBridge.Ui;

/// <summary>One AetherLens post shown in the tablet's feed app (mirrors the desktop app's AetherLens column).</summary>
internal sealed class AetherLensPost
{
    public string Id { get; init; } = "";
    public string Body { get; init; } = "";
    public string StoreName { get; init; } = "";
    public string Username { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string ImageUrl { get; init; } = "";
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
    private readonly System.Net.Http.HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };

    private readonly Dictionary<string, ISharedImmediateTexture?> _texturesByUrl = new(StringComparer.Ordinal);
    private readonly HashSet<string> _failed = new(StringComparer.Ordinal);
    private string? _openPostId;
    private string? _modalPostId;

    public AetherLensScreen(ITextureProvider textures, IPluginLog log)
    {
        _textures = textures;
        _log = log;
    }

    public bool IsOpenPost => _openPostId is not null || _modalPostId is not null;

    public void ClosePost()
    {
        if (_modalPostId is not null) { _modalPostId = null; return; }
        _openPostId = null;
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
                var bytes = _http.GetByteArrayAsync(url).GetAwaiter().GetResult();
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

    private static string AuthorOf(AetherLensPost p)
    {
        if (!string.IsNullOrWhiteSpace(p.StoreName)) return p.StoreName;
        if (!string.IsNullOrWhiteSpace(p.DisplayName)) return p.DisplayName;
        return p.Username;
    }

    public void Draw(Vector2 contentPos, Vector2 contentSize, float scale)
    {
        var posts = AetherLensFeed.Posts;
        if (_modalPostId is not null)
        {
            var modalPost = posts.FirstOrDefault(p => p.Id == _modalPostId);
            if (modalPost is null) _modalPostId = null;
            else
            {
                DrawFeed(posts, contentPos, contentSize, scale);
                DrawModal(modalPost, contentPos, contentSize, scale);
                return;
            }
        }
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

            // Avatar dot + author line.
            var av = cardMin + new Vector2(20f * scale, 22f * scale);
            dl.AddCircleFilled(av, 12f * scale, TabletChrome.GuiColor(TabletChrome.Accent));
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
            var tex = ImageFor(p.ImageUrl);
            var wrap = tex?.GetWrapOrDefault();
            if (wrap is not null)
                dl.AddImageRounded(wrap.Handle, tMin, tMin + new Vector2(thumb, thumb), Vector2.Zero, Vector2.One, 0xFFFFFFFFu, 8f * scale);
            else
                dl.AddRectFilled(tMin, tMin + new Vector2(thumb, thumb), TabletChrome.GuiColor(TabletChrome.Track), 8f * scale);

            // Notch: small expand tab in the bottom-right corner of the card.
            var notch = 26f * scale;
            var nMin = new Vector2(cardMax.X - notch, cardMax.Y - notch);
            var nMax = cardMax;
            var nHover = ImGui.IsMouseHoveringRect(nMin, nMax);
            dl.AddRectFilled(nMin, nMax, TabletChrome.GuiColor(nHover ? TabletChrome.Accent : TabletChrome.AccentDim), 10f * scale, ImDrawFlags.RoundCornersBottomRight);
            // expand glyph: two diagonal arrows (⤢) drawn with lines
            var gc = TabletChrome.GuiColor(nHover ? TabletChrome.Body : TabletChrome.Text);
            var g0 = nMin + new Vector2(8f * scale, 18f * scale);
            var g1 = nMin + new Vector2(18f * scale, 8f * scale);
            dl.AddLine(g0, g1, gc, 1.5f * scale);
            dl.AddLine(g1, g1 + new Vector2(-6f * scale, 0f), gc, 1.5f * scale);
            dl.AddLine(g1, g1 + new Vector2(0f, 6f * scale), gc, 1.5f * scale);
            dl.AddLine(g0, g0 + new Vector2(6f * scale, 0f), gc, 1.5f * scale);
            dl.AddLine(g0, g0 + new Vector2(0f, -6f * scale), gc, 1.5f * scale);

            ImGui.InvisibleButton($"##aetherlens-post-{p.Id}", new Vector2(cardW, cardH));
            if (ImGui.IsItemClicked())
                _openPostId = p.Id;

            // Declared after the card so it wins the hover/click when the cursor is over the notch.
            ImGui.SetCursorScreenPos(nMin);
            if (ImGui.InvisibleButton($"##aetherlens-expand-{p.Id}", new Vector2(notch, notch)))
            {
                _modalPostId = p.Id;
            }

            ImGui.Dummy(new Vector2(0f, 10f * scale));
        }

        ImGui.EndChild();
    }

    private void DrawPost(AetherLensPost post, Vector2 contentPos, Vector2 contentSize, float scale)
    {
        var dl = ImGui.GetWindowDrawList();

        // Back row + author.
        ImGui.SetCursorScreenPos(new Vector2(contentPos.X + 4f * scale, contentPos.Y + 2f * scale));
        if (ImGui.InvisibleButton("##aetherlens-back", new Vector2(64f * scale, 22f * scale)))
        {
            _openPostId = null;
            return;
        }
        var backHovered = ImGui.IsItemHovered();
        dl.AddText(new Vector2(contentPos.X + 4f * scale, contentPos.Y + 2f * scale), TabletChrome.GuiColor(backHovered ? TabletChrome.Text : TabletChrome.Accent), "< back");
        dl.AddText(new Vector2(contentPos.X + 76f * scale, contentPos.Y + 2f * scale), TabletChrome.GuiColor(TabletChrome.Text), AuthorOf(post));

        var top = contentPos.Y + 30f * scale;
        ImGui.SetCursorScreenPos(new Vector2(contentPos.X, top));
        ImGui.BeginChild("##aetherlens-post-detail", new Vector2(contentSize.X, contentSize.Y - 30f * scale), false, ImGuiWindowFlags.None);
        dl = ImGui.GetWindowDrawList();

        // Image: full width square.
        var size = MathF.Min(contentSize.X, contentSize.Y * 0.75f);
        var imgMin = ImGui.GetCursorScreenPos();
        var imgMax = imgMin + new Vector2(contentSize.X, size);
        var tex = ImageFor(post.ImageUrl);
        var wrap = tex?.GetWrapOrDefault();
        if (wrap is not null)
            dl.AddImageRounded(wrap.Handle, imgMin, imgMax, Vector2.Zero, Vector2.One, 0xFFFFFFFFu, 12f * scale);
        else
            dl.AddRectFilled(imgMin, imgMax, TabletChrome.GuiColor(TabletChrome.Track), 12f * scale);
        ImGui.Dummy(new Vector2(contentSize.X, size));

        ImGui.PushStyleColor(ImGuiCol.Text, TabletChrome.GuiColor(TabletChrome.Text));
        ImGui.TextWrapped(post.Body);
        ImGui.PopStyleColor();
        ImGui.TextDisabled(post.CreatedAt.ToLocalTime().ToString("MMM d, yyyy H:mm"));

        ImGui.EndChild();
    }

    /// <summary>A centered pop-up card over a dimmed feed showing the entire post (image, full text, date).</summary>
    private void DrawModal(AetherLensPost post, Vector2 contentPos, Vector2 contentSize, float scale)
    {
        var dl = ImGui.GetWindowDrawList();
        // Dim the whole content behind the modal.
        dl.AddRectFilled(contentPos, contentPos + contentSize, 0x99000000u);

        var pad = 18f * scale;
        var modalW = MathF.Min(contentSize.X * 0.78f, 420f * scale);
        var modalH = contentSize.Y * 0.82f;
        var mMin = new Vector2(contentPos.X + (contentSize.X - modalW) * 0.5f, contentPos.Y + (contentSize.Y - modalH) * 0.5f);
        var mMax = mMin + new Vector2(modalW, modalH);
        dl.AddRectFilled(mMin, mMax, TabletChrome.GuiColor(TabletChrome.Surface), 14f * scale);
        dl.AddRect(mMin, mMax, TabletChrome.GuiColor(TabletChrome.Track), 14f * scale, 0, 1f);

        // Header: author + close x.
        var headH = 30f * scale;
        dl.AddText(new Vector2(mMin.X + pad, mMin.Y + 8f * scale), TabletChrome.GuiColor(TabletChrome.Text), AuthorOf(post));
        var closeSize = 24f * scale;
        var cMin = new Vector2(mMax.X - closeSize - 8f * scale, mMin.Y + 4f * scale);
        ImGui.SetCursorScreenPos(cMin);
        if (ImGui.InvisibleButton("##aetherlens-modal-close", new Vector2(closeSize, closeSize)))
        {
            _modalPostId = null;
            return;
        }
        var cHover = ImGui.IsItemHovered();
        var cc = TabletChrome.GuiColor(cHover ? TabletChrome.Text : TabletChrome.Muted);
        dl.AddLine(cMin + new Vector2(6f * scale, 6f * scale), cMin + new Vector2(closeSize - 6f * scale, closeSize - 6f * scale), cc, 1.8f * scale);
        dl.AddLine(cMin + new Vector2(closeSize - 6f * scale, 6f * scale), cMin + new Vector2(6f * scale, closeSize - 6f * scale), cc, 1.8f * scale);

        // Inner content area.
        var innerX = mMin.X + pad;
        var innerY = mMin.Y + headH + 4f * scale;
        var innerW = modalW - pad * 2f;
        var innerH = modalH - headH - pad;
        ImGui.SetCursorScreenPos(new Vector2(innerX, innerY));
        ImGui.BeginChild("##aetherlens-modal-body", new Vector2(innerW, innerH), false, ImGuiWindowFlags.None);
        var bodyDl = ImGui.GetWindowDrawList();

        // Image: cover the top of the modal body.
        var imgW = innerW;
        var imgH = innerH * 0.55f;
        var imgMin = ImGui.GetCursorScreenPos();
        var imgMax = imgMin + new Vector2(imgW, imgH);
        var tex = ImageFor(post.ImageUrl);
        var wrap = tex?.GetWrapOrDefault();
        if (wrap is not null)
            bodyDl.AddImageRounded(wrap.Handle, imgMin, imgMax, Vector2.Zero, Vector2.One, 0xFFFFFFFFu, 10f * scale);
        else
            bodyDl.AddRectFilled(imgMin, imgMax, TabletChrome.GuiColor(TabletChrome.Track), 10f * scale);
        ImGui.Dummy(new Vector2(imgW, imgH));

        ImGui.Spacing();
        ImGui.PushStyleColor(ImGuiCol.Text, TabletChrome.GuiColor(TabletChrome.Text));
        ImGui.TextWrapped(post.Body);
        ImGui.PopStyleColor();
        ImGui.TextDisabled(post.CreatedAt.ToLocalTime().ToString("MMM d, yyyy H:mm"));

        ImGui.EndChild();

        // Clicking outside the modal closes it.
        var mouse = ImGui.GetIO().MousePos;
        ImGui.SetCursorScreenPos(contentPos);
        if (ImGui.InvisibleButton("##aetherlens-modal-backdrop", contentSize) && !(mouse.X >= mMin.X && mouse.X <= mMax.X && mouse.Y >= mMin.Y && mouse.Y <= mMax.Y))
            _modalPostId = null;
    }
}
