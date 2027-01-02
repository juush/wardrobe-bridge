using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Plugin.Services;
using System.Numerics;
using WardrobeBridge.Security;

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
    /// <summary>"Crop as geometry" from the desktop app: the image is the ORIGINAL picture and
    /// the card's 4:3 crop is four normalized fractions (0..1 of the original's width/height;
    /// crop_x/crop_y = top-left, crop_w/crop_h = size). All null = no crop (draw the whole
    /// image cover-fit). See Security/ImageCrop.cs for the validity rules.</summary>
    public float? CropX { get; init; }
    public float? CropY { get; init; }
    public float? CropW { get; init; }
    public float? CropH { get; init; }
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
        // Tie-stable order (createdAt desc, id desc): the app sorts by created_at alone, so an
        // equal-timestamp tie can arrive in a different order every poll and the cards would
        // visibly trade places. See Security/FeedOrder.cs.
        var list = posts as IReadOnlyList<AetherLensPost> ?? posts.ToArray();
        lock (Gate) _posts = FeedOrder.Ordered(list, p => p.Id, p => p.CreatedAt);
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
    private readonly IPluginLog _log;
    private readonly System.Net.Http.HttpClient _http = WardrobeBridge.Security.RemoteFetch.NewClient(TimeSpan.FromSeconds(15));

    // The feed is pushed by the desktop app via /notify; if the app isn't running (or hadn't had
    // the feed yet when it last ran), pull it once directly from the bridge on first open.
    private DateTime _lastPull = DateTime.MinValue;
    private readonly Configuration _config;

    /// <summary>Post pictures and author avatars, downloaded once and cached by URL.</summary>
    private readonly RemoteImages _images;

    private string? _openPostId;
    private string? _hoverPostId;
    private string _commentDraft = string.Empty;

    public AetherLensScreen(ITextureProvider textures, IPluginLog log, Configuration config)
    {
        _log = log;
        _config = config;
        _images = new RemoteImages(textures, log, _http, "wardrobe-aetherlens", "[AetherLens]");
    }

    public bool IsOpenPost => _openPostId is not null;

    public void ClosePost()
    {
        _openPostId = null;
        _commentDraft = string.Empty;
    }

    /// <summary>Fallback: GET /aetherlens/feed from the bridge (the app also pushes the same data).
    /// The bridge serializes AetherLensPost with Newtonsoft's default names (PascalCase) while the
    /// notify payload is snake_case, so property names are compared normalised (case and
    /// underscores ignored) to accept either shape.</summary>
    private void PullFeedFromBridge()
    {
        try
        {
            var port = _config.Port;
            var resp = _http.GetStringAsync($"http://127.0.0.1:{port}/aetherlens/feed").GetAwaiter().GetResult();
            var json = System.Text.Json.JsonDocument.Parse(resp);
            if (Prop(json.RootElement, "posts") is not { } arr || arr.ValueKind != System.Text.Json.JsonValueKind.Array) return;
            var posts = new List<AetherLensPost>();
            foreach (var item in arr.EnumerateArray())
            {
                DateTime.TryParse(Str(item, "created_at"), out var created);
                posts.Add(new AetherLensPost
                {
                    Id = Str(item, "id"),
                    AuthorId = Str(item, "author_id"),
                    Body = Str(item, "body"),
                    StoreName = Str(item, "store_name"),
                    Username = Str(item, "username"),
                    DisplayName = Str(item, "display_name"),
                    ImageUrl = Str(item, "image_url"),
                    AvatarUrl = Str(item, "avatar_url"),
                    CropX = Num(item, "crop_x"),
                    CropY = Num(item, "crop_y"),
                    CropW = Num(item, "crop_w"),
                    CropH = Num(item, "crop_h"),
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

    private static string NormalizeName(string name) => name.Replace("_", "").ToLowerInvariant();

    /// <summary>The property named <paramref name="name"/> (snake_case) on any casing/spelling of
    /// the same name (camelCase, PascalCase), or null when absent.</summary>
    private static System.Text.Json.JsonElement? Prop(System.Text.Json.JsonElement obj, string name)
    {
        if (obj.ValueKind != System.Text.Json.JsonValueKind.Object) return null;
        var wanted = NormalizeName(name);
        foreach (var p in obj.EnumerateObject())
            if (NormalizeName(p.Name) == wanted) return p.Value;
        return null;
    }

    private static string Str(System.Text.Json.JsonElement obj, string name)
        => Prop(obj, name) is { ValueKind: System.Text.Json.JsonValueKind.String } v ? v.GetString() ?? "" : "";

    /// <summary>The numeric property by its snake_case name (null when absent/null/not a number;
    /// the app omits or nulls crop fractions for posts without a crop). Uses the same normalised
    /// lookup as <see cref="Str"/>, so the bridge's PascalCase (CropX) is accepted too.</summary>
    private static float? Num(System.Text.Json.JsonElement obj, string name)
        => Prop(obj, name) is { ValueKind: System.Text.Json.JsonValueKind.Number } v && v.TryGetDouble(out var d)
            ? (float)d
            : null;

    /// <summary>The author credit line: "@username" (the app's PostCard convention), falling
    /// back to the display name / store name / "Wardrobe user" when no username is present.</summary>
    private static string AuthorOf(AetherLensPost p)
        => PostAuthor.Label(p.Username, p.DisplayName, p.StoreName);

    /// <summary>
    /// Draws the texture cover-fit into [min,max] (scaled up to fill, centered, excess cropped) so it
    /// is never squished; the clip rect keeps it inside the box with the given corner radius.
    /// Falls back to a placeholder rect when the texture is missing.
    /// When <paramref name="post"/> carries valid "crop as geometry" fractions, only that
    /// normalized sub-rect of the original is fitted: the UVs are the crop rect and the fit math
    /// runs on the crop's own pixel size (crop_w*W × crop_h*H), so the card shape is unchanged
    /// and matches the app's 4:3 card crop. No/null/invalid geometry = whole texture, full UVs,
    /// the original cover-fit path exactly as before.
    /// </summary>
    private static void DrawImageCover(ImDrawListPtr dl, Dalamud.Interface.Textures.TextureWraps.IDalamudTextureWrap? wrap, AetherLensPost? post, Vector2 min, Vector2 max, float rounding)
    {
        if (wrap is null || wrap.Width <= 0 || wrap.Height <= 0)
        {
            dl.AddRectFilled(min, max, TabletChrome.GuiColor(TabletChrome.Track), rounding);
            return;
        }
        var box = max - min;
        var uv = post is null ? null : WardrobeBridge.Security.ImageCrop.UvRect(post.CropX, post.CropY, post.CropW, post.CropH);
        if (uv is { } rect)
        {
            // The crop's pixel size in the source texture; fit that sub-rect cover-style into
            // the box and sample only the crop's UVs.
            var cropPxW = MathF.Max(1f, (rect.Uv1.X - rect.Uv0.X) * wrap.Width);
            var cropPxH = MathF.Max(1f, (rect.Uv1.Y - rect.Uv0.Y) * wrap.Height);
            var (cropPos, cropSize) = WardrobeBridge.Security.ImageCrop.CoverFit(min, box, cropPxW, cropPxH);
            dl.PushClipRect(min, max, true);
            dl.AddImageRounded(wrap.Handle, cropPos, cropPos + cropSize, rect.Uv0, rect.Uv1, 0xFFFFFFFFu, rounding);
            dl.PopClipRect();
            return;
        }
        var scale = MathF.Max(box.X / wrap.Width, box.Y / wrap.Height);
        var drawSize = new Vector2(wrap.Width * scale, wrap.Height * scale);
        var drawPos = min + (box - drawSize) * 0.5f;
        dl.PushClipRect(min, max, true);
        dl.AddImageRounded(wrap.Handle, drawPos, drawPos + drawSize, Vector2.Zero, Vector2.One, 0xFFFFFFFFu, rounding);
        dl.PopClipRect();
    }

    /// <summary>The visible rect of the feed list, recorded each frame by DrawFeed. Cards are
    /// taller than the app (the feed scrolls), so ImGui's own item hover can be true for an item
    /// clipped away above the header or below the app — the hit-tests AND this rect to keep the
    /// card outline/hover and the open-on-click honest.</summary>
    private static Vector2 _feedViewportMin, _feedViewportMax;

    /// <summary>True when the point lies inside the visible feed list (not the header or below the app).</summary>
    private static bool InsideFeed(Vector2 point)
        => point.X >= _feedViewportMin.X && point.X <= _feedViewportMax.X && point.Y >= _feedViewportMin.Y && point.Y <= _feedViewportMax.Y;

    /// <summary>Feed card media height, derived from the real content width handed to DrawFeed:
    /// 62% of it (a 16:10-ish box on the default 700·scale column), clamped to 240–340·scale so
    /// one card always fills most of the app's visible height on the 760×520 (1.46:1) tablet
    /// without ever running past it. Grows with the tablet scale, never with the window alone.</summary>
    private static float MediaHeight(float cardW, float scale)
        => Math.Clamp(cardW * 0.62f, 240f * scale, 340f * scale);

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
        // Header: app title, vertically centred in a frame-height row like the messenger header.
        var titleH = ImGui.GetFrameHeight();
        ImGui.GetWindowDrawList().AddText(new Vector2(contentPos.X + 4f * scale, contentPos.Y + (titleH - ImGui.GetTextLineHeight()) * 0.5f),
            TabletChrome.GuiColor(TabletChrome.Text), "AetherLens");

        ImGui.SetCursorScreenPos(new Vector2(contentPos.X, contentPos.Y + titleH));
        ImGui.PushStyleColor(ImGuiCol.ChildBg, TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Surface, 0f)));
        ImGui.BeginChild("##aetherlens-feed", new Vector2(contentSize.X, contentSize.Y - titleH), false, ImGuiWindowFlags.None);

        if (posts.Length == 0)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, TabletChrome.GuiColor(TabletChrome.Muted));
            ImGui.TextWrapped("No AetherLens posts yet. New posts from the app will show up here.");
            ImGui.PopStyleColor();
            ImGui.EndChild();
            ImGui.PopStyleColor();
            return;
        }

        var dl = ImGui.GetWindowDrawList();
        var cardW = contentSize.X - 8f * scale;
        var cardH = MediaHeight(cardW, scale);
        var cardRadius = 12f * scale;
        var rowH = 38f * scale;
        var avatarS = 22f * scale;
        var outline = TabletChrome.OutlineFor();
        _hoverPostId = null;
        // The visible list rect bounds the card hit-test: cards are taller than the app (the feed
        // scrolls), and ImGui items that run past a child's clip would otherwise report hover from
        // outside the pane.
        _feedViewportMin = ImGui.GetCursorScreenPos();
        _feedViewportMax = contentPos + contentSize;

        foreach (var p in posts)
        {
            var cardMin = ImGui.GetCursorScreenPos();
            var cardMax = cardMin + new Vector2(cardW, cardH);

            // Instagram-style image card: the media IS the card. It bleeds to the rounded card
            // edge (cropped cover, never squished), with the author row overlaid on top and the
            // caption overlaid at the bottom on a scrim so text never fights a bright image.
            var hovered = _hoverPostId == p.Id;
            dl.PushClipRect(cardMin, cardMax, true);
            DrawImageCover(dl, _images.Get(p.ImageUrl), p, cardMin, cardMax, cardRadius);
            // Top scrim: a short fade behind the author row so the name stays readable on a
            // bright image header; the media itself is untouched everywhere else.
            dl.AddRectFilled(cardMin, new Vector2(cardMax.X, cardMin.Y + rowH), 0x4D000000u, cardRadius, ImDrawFlags.RoundCornersTop);
            dl.PopClipRect();

            // Glass ring in the messenger language (same as Kupo): lifted Track outline with an
            // outer dark hairline so the card reads on dark and bright backdrops, brightening to
            // Accent on hover. The Hovered fill adds a faint accent wash so the whole card reads
            // as one tap target.
            dl.AddRect(cardMin, cardMax, TabletChrome.GuiColor(outline.Hairline), cardRadius, ImDrawFlags.RoundCornersAll, 3f * scale);
            dl.AddRect(cardMin, cardMax, TabletChrome.GuiColor(hovered ? TabletChrome.Accent : outline.Stroke), cardRadius, ImDrawFlags.RoundCornersAll, 1.5f * scale);
            if (hovered)
                dl.AddRectFilled(cardMin, cardMax, TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Text, 0.06f)), cardRadius);

            // Author row overlaid at the top: avatar (the author's profile picture when the app
            // sent one, an accent disc with the name's initial otherwise), name, age on the right.
            var lineH = ImGui.GetTextLineHeight();
            var author = AuthorOf(p);
            var ap = new Vector2(cardMin.X + 10f * scale, cardMin.Y + (rowH - avatarS) * 0.5f);
            var avatarCentre = ap + new Vector2(avatarS, avatarS) * 0.5f;
            var avTex = _images.Get(p.AvatarUrl);
            if (avTex is not null && avTex.Width > 0 && avTex.Height > 0)
            {
                DrawImageCover(dl, avTex, null, ap, ap + new Vector2(avatarS, avatarS), avatarS * 0.5f);
            }
            else
            {
                dl.AddCircleFilled(avatarCentre, avatarS * 0.5f, TabletChrome.GuiColor(TabletChrome.Accent));
                var initial = PostAuthor.Initial(p.Username, p.DisplayName, p.StoreName);
                var iw = ImGui.CalcTextSize(initial).X;
                dl.AddText(avatarCentre - new Vector2(iw * 0.5f, lineH * 0.5f), TabletChrome.GuiColor(TabletChrome.Text), initial);
            }
            var authorNameX = ap.X + avatarS + 8f * scale;
            var authorNameY = cardMin.Y + (rowH - lineH) * 0.5f;
            var authorNameW = ImGui.CalcTextSize(author).X;
            dl.AddText(new Vector2(authorNameX, authorNameY), TabletChrome.GuiColor(TabletChrome.Text), author);
            var date = p.CreatedAt.ToLocalTime().ToString("MMM d");
            var dw = ImGui.CalcTextSize(date).X;
            dl.AddText(new Vector2(cardMax.X - 12f * scale - dw, cardMin.Y + (rowH - lineH) * 0.5f), TabletChrome.GuiColor(TabletChrome.Text), date);

            // Caption overlaid at the bottom: one line, wrapped-then-ellipsised to the card width
            // (WrapText does the greedy measuring in the same face ImGui draws with), sitting on a
            // scrim so it stays readable over a bright image and never leaves the card.
            var capX = cardMin.X + 12f * scale;
            var capW = cardW - 24f * scale;
            var capText = p.Body.Replace('\n', ' ').Replace("\r", "").Trim();
            var allLines = WrapText(capText, capW).Split('\n');
            var capLine = allLines[0];
            if (allLines.Length > 1)
                capLine = (capLine.Length > 1 ? capLine[..^1] : capLine) + "...";
            var capY = cardMax.Y - 8f * scale - lineH;
            dl.AddRectFilled(new Vector2(cardMin.X, capY - 6f * scale), cardMax, 0x8C000000u, cardRadius, ImDrawFlags.RoundCornersBottom);
            dl.AddText(new Vector2(capX, capY), TabletChrome.GuiColor(TabletChrome.Text), capLine);

            // Profile picture / author tap: ONLY the avatar disc and the "@username" text open
            // the profile (registered as two exact rects BEFORE the open-card button below —
            // ImGui gives the click to the first overlapping item, so the open button would
            // otherwise swallow it). Every other spot on the card, including the top scrim
            // right of the name, stays an open-the-post target.
            if (p.AuthorId.Length > 0)
            {
                ImGui.SetCursorScreenPos(ap);
                if (ImGui.InvisibleButton($"##aetherlens-pfp-av-{p.Id}", new Vector2(avatarS, avatarS)))
                    ProfileStore.Open(p.AuthorId);
                if (ImGui.IsItemHovered() && InsideFeed(ImGui.GetIO().MousePos))
                    ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
                ImGui.SetCursorScreenPos(new Vector2(authorNameX, authorNameY));
                if (ImGui.InvisibleButton($"##aetherlens-pfp-name-{p.Id}", new Vector2(authorNameW, lineH)))
                    ProfileStore.Open(p.AuthorId);
                if (ImGui.IsItemHovered() && InsideFeed(ImGui.GetIO().MousePos))
                    ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            }

            // Whole card opens the post detail; the card reports hover for the outline/wash.
            ImGui.SetCursorScreenPos(cardMin);
            ImGui.InvisibleButton($"##aetherlens-post-{p.Id}", new Vector2(cardW, cardH));
            var cardHovered = ImGui.IsItemHovered() && InsideFeed(ImGui.GetIO().MousePos);
            if (ImGui.IsItemClicked() && InsideFeed(ImGui.GetIO().MousePos))
                _openPostId = p.Id;
            if (cardHovered)
                _hoverPostId = p.Id;

            // 14px rhythm between cards (scaled).
            ImGui.SetCursorScreenPos(new Vector2(cardMin.X, cardMin.Y + cardH + 14f * scale));
        }

        ImGui.EndChild();
        ImGui.PopStyleColor();
    }

    private void DrawPost(AetherLensPost post, Vector2 contentPos, Vector2 contentSize, float scale)
    {
        EnsureCommentsRequested(post.Id);

        var dl = ImGui.GetWindowDrawList();

        // Back row: "< back" pill (frame-height, same pill treatment as the messenger controls)
        // with the author name to its right, vertically centred.
        var backH = ImGui.GetFrameHeight();
        var backLabel = "< back";
        var backW = ImGui.CalcTextSize(backLabel).X + 20f * scale;
        var backP = new Vector2(contentPos.X + 2f * scale, contentPos.Y);
        ImGui.SetCursorScreenPos(backP);
        if (ImGui.InvisibleButton("##aetherlens-back", new Vector2(backW, backH)))
        {
            ClosePost();
            return;
        }
        var backHovered = ImGui.IsItemHovered();
        dl.AddRectFilled(backP, backP + new Vector2(backW, backH),
            TabletChrome.GuiColor(backHovered ? TabletChrome.RowHover : TabletChrome.WithAlpha(TabletChrome.Surface, 0.72f)), 8f * scale);
        dl.AddRect(backP, backP + new Vector2(backW, backH),
            TabletChrome.GuiColor(backHovered ? TabletChrome.Accent : TabletChrome.OutlineFor().Stroke), 8f * scale, ImDrawFlags.RoundCornersAll, 1f * scale);
        dl.AddText(new Vector2(backP.X + (backW - ImGui.CalcTextSize(backLabel).X) * 0.5f, backP.Y + (backH - ImGui.GetTextLineHeight()) * 0.5f),
            TabletChrome.GuiColor(TabletChrome.Text), backLabel);
        // The "@username" next to the back pill is a link to the author's profile card; the
        // rest of the detail view is not a profile target.
        var detailAuthor = AuthorOf(post);
        var detailAuthorW = ImGui.CalcTextSize(detailAuthor).X;
        var detailAuthorX = backP.X + backW + 10f * scale;
        var detailAuthorY = backP.Y + (backH - ImGui.GetTextLineHeight()) * 0.5f;
        dl.AddText(new Vector2(detailAuthorX, detailAuthorY), TabletChrome.GuiColor(TabletChrome.Text), detailAuthor);
        if (post.AuthorId.Length > 0)
        {
            ImGui.SetCursorScreenPos(new Vector2(detailAuthorX, detailAuthorY));
            if (ImGui.InvisibleButton($"##aetherlens-author-{post.Id}", new Vector2(detailAuthorW, ImGui.GetTextLineHeight())))
                ProfileStore.Open(post.AuthorId);
            if (ImGui.IsItemHovered())
                ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        }

        var top = contentPos.Y + backH + 4f * scale;
        var bodyH = contentSize.Y - (top - contentPos.Y);
        var gap = 10f * scale;

        // The panes are glass panels in the messenger language: translucent Surface,
        // lifted Track outline + outer dark hairline (no opaque fill, no drop shadow).
        var outline = TabletChrome.OutlineFor();
        var paneRadius = 12f * scale;
        void GlassPane(Vector2 min, Vector2 max)
        {
            dl.AddRectFilled(min, max, TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Surface, 0.72f)), paneRadius);
            dl.AddRect(min, max, TabletChrome.GuiColor(outline.Hairline), paneRadius, ImDrawFlags.RoundCornersAll, 3f * scale);
            dl.AddRect(min, max, TabletChrome.GuiColor(outline.Stroke), paneRadius, ImDrawFlags.RoundCornersAll, 1.5f * scale);
        }

        if (TabletPanel.NarrowLayout)
        {
            // Phone shape: stack the panes — media on top at full width, comments below filling
            // the rest of the card. The two-column split collapses to a 150px-wide comments
            // column on a phone, which is the bug this branch fixes; give the comments pane at
            // least 55% of the body height so the list and composer stay usable.
            var mediaH = bodyH * 0.42f;
            var commentsH = bodyH - mediaH - gap;
            if (commentsH < bodyH * 0.55f)
                commentsH = bodyH * 0.55f;
            mediaH = MathF.Max(40f * scale, bodyH - commentsH - gap);
            GlassPane(new Vector2(contentPos.X, top), new Vector2(contentPos.X + contentSize.X, top + mediaH));
            DrawPostMedia(post, new Vector2(contentPos.X, top), new Vector2(contentSize.X, mediaH), scale);
            var cTop = top + mediaH + gap;
            GlassPane(new Vector2(contentPos.X, cTop), new Vector2(contentPos.X + contentSize.X, cTop + commentsH));
            DrawPostComments(post, new Vector2(contentPos.X, cTop), new Vector2(contentSize.X, commentsH), scale, outline);
            return;
        }

        var leftW = MathF.Max(contentSize.X * 0.55f, contentSize.X - 300f * scale);
        leftW = MathF.Min(leftW, contentSize.X - 160f * scale);
        var rightW = contentSize.X - leftW - gap;

        // Left: image fills the column; caption pinned at the bottom under it.
        var leftPane = new Vector2(leftW, bodyH);
        GlassPane(new Vector2(contentPos.X, top), new Vector2(contentPos.X, top) + leftPane);
        DrawPostMedia(post, new Vector2(contentPos.X, top), leftPane, scale);

        // Right: comments list (scrolling) + comment box at the bottom.
        var rx = contentPos.X + leftW + gap;
        GlassPane(new Vector2(rx, top), new Vector2(rx, top) + new Vector2(rightW, bodyH));
        DrawPostComments(post, new Vector2(rx, top), new Vector2(rightW, bodyH), scale, outline);
    }

    /// <summary>The post's image pane: cover-cropped image filling the pane above, caption
    /// wrapped under it. Shared by the tablet's left column and the phone's stacked top pane.</summary>
    private void DrawPostMedia(AetherLensPost post, Vector2 panePos, Vector2 paneSize, float scale)
    {
        var panePad = 10f * scale;
        var (paneW, paneH) = (paneSize.X, paneSize.Y);
        ImGui.SetCursorScreenPos(panePos);
        ImGui.PushStyleColor(ImGuiCol.ChildBg, TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Surface, 0f)));
        ImGui.BeginChild("##aetherlens-post-left", paneSize, false, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        var ldl = ImGui.GetWindowDrawList();
        var imgW = paneW - panePad * 2f;
        var capH = 46f * scale;
        var imgH = MathF.Max(40f, paneH - panePad - capH - panePad);
        var leftX = panePos.X + panePad;
        var imgMin = new Vector2(leftX, panePos.Y + panePad);
        var imgMax = imgMin + new Vector2(imgW, imgH);
        // Detail/preview pane: the FULL original picture, no crop — the stored image is the
        // original and the crop only defines the feed card's thumbnail.
        DrawImageCover(ldl, _images.Get(post.ImageUrl), null, imgMin, imgMax, 12f * scale);
        ImGui.Dummy(new Vector2(imgW, imgH));

        ImGui.SetCursorScreenPos(new Vector2(leftX, panePos.Y + panePad + imgH + 4f * scale));
        ImGui.PushStyleColor(ImGuiCol.Text, TabletChrome.GuiColor(TabletChrome.Text));
        ImGui.TextWrapped(post.Body);
        ImGui.PopStyleColor();
        ImGui.EndChild();
        ImGui.PopStyleColor();
    }

    /// <summary>The post's comments pane: scrolling comment list (with its "No comments yet."
    /// empty text inside the list child, so it follows the pane in both layouts) and the comment
    /// box + Send pill docked at the bottom. Shared by the tablet's right column and the phone's
    /// stacked bottom pane.</summary>
    private void DrawPostComments(AetherLensPost post, Vector2 panePos, Vector2 paneSize, float scale, (Vector4 Hairline, Vector4 Stroke) outline)
    {
        var panePad = 10f * scale;
        var (paneW, paneH) = (paneSize.X, paneSize.Y);
        ImGui.SetCursorScreenPos(panePos);
        ImGui.PushStyleColor(ImGuiCol.ChildBg, TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Surface, 0f)));
        ImGui.BeginChild("##aetherlens-comments", paneSize, false, ImGuiWindowFlags.None);
        var rdl = ImGui.GetWindowDrawList();
        var comments = AetherLensComments.For(post.Id);
        var headerH = 22f * scale;
        var cursor = ImGui.GetCursorScreenPos();
        rdl.AddText(new Vector2(cursor.X + 4f * scale, cursor.Y), TabletChrome.GuiColor(TabletChrome.Text), $"Comments ({comments.Length})");
        ImGui.Dummy(new Vector2(0f, headerH));

        var boxH = ImGui.GetFrameHeight() + 6f * scale;
        var listH = MathF.Max(20f, paneH - headerH - boxH);
        ImGui.PushStyleColor(ImGuiCol.ChildBg, TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Surface, 0f)));
        ImGui.BeginChild("##aetherlens-comment-list", new Vector2(paneW - panePad * 2f, listH), false, ImGuiWindowFlags.NoScrollbar);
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
            // Comment card in the pane: translucent Surface with the same readable outline.
            cdl.AddRectFilled(cardMin, cardMax, TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Surface, 0.72f)), 10f * scale);
            cdl.AddRect(cardMin, cardMax, TabletChrome.GuiColor(TabletChrome.WithAlpha(outline.Stroke, 0.70f)), 10f * scale, ImDrawFlags.RoundCornersAll, 1f * scale);
            cdl.AddText(cardMin + new Vector2(8f * scale, 5f * scale), TabletChrome.GuiColor(TabletChrome.Accent), c.Author);
            cdl.AddText(cardMin + new Vector2(8f * scale, 5f * scale + lineH), TabletChrome.GuiColor(TabletChrome.Text), wrapped);
        }
        ImGui.EndChild();
        ImGui.PopStyleColor();

        // Comment box pinned under the list: frame-height input + Send pill (Accent when
        // sendable, Track when idle, RowHover on hover; label centred).
        var boxY = panePos.Y + paneH - ImGui.GetFrameHeight() - 4f * scale;
        var inputW = paneW - 62f * scale - panePad;
        ImGui.SetCursorScreenPos(new Vector2(panePos.X + panePad, boxY));
        ImGui.SetNextItemWidth(inputW);
        ImGui.InputTextWithHint("##aetherlens-comment-input", "Write a comment...", ref _commentDraft, 500);
        var canSend = !string.IsNullOrWhiteSpace(_commentDraft);
        var sendW = 46f * scale;
        ImGui.SetCursorScreenPos(new Vector2(panePos.X + panePad + inputW + 6f * scale, boxY));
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
        sdl.AddText(new Vector2(sendMin.X + (sendMax.X - sendMin.X - sw) * 0.5f, sendMin.Y + (sendMax.Y - sendMin.Y - ImGui.GetTextLineHeight()) * 0.5f),
            TabletChrome.GuiColor(canSend ? TabletChrome.Text : TabletChrome.Muted), "Send");

        ImGui.EndChild();
        ImGui.PopStyleColor();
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
