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

    public AetherLensScreen(ITextureProvider textures, IPluginLog log)
    {
        _textures = textures;
        _log = log;
    }

    public bool IsOpenPost => _openPostId is not null;

    public void ClosePost() => _openPostId = null;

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

            ImGui.InvisibleButton($"##aetherlens-post-{p.Id}", new Vector2(cardW, cardH));
            if (ImGui.IsItemClicked())
                _openPostId = p.Id;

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
}
