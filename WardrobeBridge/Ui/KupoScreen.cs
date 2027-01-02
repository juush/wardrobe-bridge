using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Plugin.Services;
using System.Numerics;
using WardrobeBridge.Security;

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
        // Tie-stable order (createdAt desc, id desc) per tab: see Security/FeedOrder.cs — the
        // app's created_at-only sort lets equal-timestamp posts trade places between polls.
        lock (Gate)
        {
            _following = FeedOrder.Ordered(following, p => p.Id, p => p.CreatedAt);
            _community = FeedOrder.Ordered(community, p => p.Id, p => p.CreatedAt);
            _trending = FeedOrder.Ordered(trending, p => p.Id, p => p.CreatedAt);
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
/// The Kupo! app: a flat feed of text posts in three tabs (Following / Community / Trending).
/// One design system drives everything below (see the constants block): a 4-px grid at the
/// tablet scale, one type scale, one radius scale, one easing family.
///
/// Composition, top to bottom: a single top bar with the "Kupo!" wordmark on the left and the
/// three tabs right-of-centre (sliding accent underline measured to the label), one full-width
/// hairline, the scrolling feed (avatar column + indented text column, quiet glyph+count
/// actions), and the compose layer: a rounded input bar docked to the bottom of the content
/// area that slides up when the round FAB is toggled. Tapping a row opens the post modal
/// (centred card, right-half expanded variant) with its comment input docked at the bottom.
///
/// Interaction rule: every clickable is an InvisibleButton placed with SetCursorScreenPos, all
/// overlays live in their own transparent child windows created after the feed child (ImGui
/// draws a parent's draw list before its children's, so the overlays paint on top and own the
/// mouse over their rects), and every style push is unwound through a try/finally plus the
/// StyleDepth restore guard.
/// </summary>
internal sealed class KupoScreen
{
    // =====================================================================================
    // DESIGN SYSTEM — the only numbers the renderer is allowed to use.
    // =====================================================================================

    // Grid: one unit = 4 px at scale. Margins are 2 units, row gaps 1 unit, section padding 2.
    private const float UnitPx = 4f;
    private const float MarginUnits = 2f;      // page side/bottom margin
    private const float GapUnits = 1f;         // gap between stacked pieces
    private const float SectionPadUnits = 2f;  // padding inside panels / cards

    // Type scale: line-height factors on the scaled font's line height. Author line and titles
    // are full (1.0); post bodies and comments read at 0.95; meta (ages, counts, hints) at 0.65.
    private const float TitleLine = 1.0f;
    private const float BodyLine = 0.95f;
    private const float MetaLine = 0.65f;
    private const float BodyAdvance = 1.18f;    // wrapped body line advance relative to BodyLine
    private const float MetaAlpha = 0.60f;      // muted-role alpha for meta text

    // Radii: panels 12, controls 9, pills = height/2.
    private const float PanelRadiusPx = 12f;
    private const float ControlRadiusPx = 9f;
    private const float PillFactor = 0.5f;

    // Chrome heights.
    private const float BarHeightPx = 40f;     // top bar (wordmark + tabs in one row, hairline under)
    private const float RowMinHeightPx = 64f;  // feed row minimum
    private const float UnderlinePx = 2.5f;    // active tab underline thickness
    private const float ComposeBarHeightPx = 36f;
    private const float ComposeFabPx = 27.5f;
    private const float AvatarPx = 30f;
    private const float ActionHitPx = 26f;     // clickable height of the quiet glyph+count actions
    private const float HeartPx = 15f;
    private const float ClosePx = 26f;
    private const float ExpandPx = 26f;

    // Hairline thickness (rules, dividers, control outlines).
    private const float HairlinePx = 1f;

    // Animation family: t² only. Durations in seconds.
    private const float MicroSeconds = 0.15f;   // underline, label lift, hover wash
    private const float StandardSeconds = 0.30f; // tab slide, compose bar, hover fades, modal
    private const float SlowSeconds = 0.45f;    // newly posted row glide
    private const float LikePulseCap = 0.2f;    // heart pop scale (1 + cap)

    // Fill alphas (derived locally from theme colours; the shared palette stays untouched).
    private const float HairlineAlpha = 0.50f;  // faint Track rule
    private const float RowHoverAlpha = 0.55f;  // row hover wash
    private const float BackdropAlpha = 0.69f;  // modal dim (0xB0)
    private const float EmptyIconAlpha = 0.22f;

    // =====================================================================================
    // State
    // =====================================================================================

    private readonly ITextureProvider _textures;
    private readonly IPluginLog _log;
    private readonly System.Net.Http.HttpClient _http = WardrobeBridge.Security.RemoteFetch.NewClient(TimeSpan.FromSeconds(15));
    private readonly Configuration _config;
    /// <summary>Author avatars, downloaded once and cached by URL.</summary>
    private readonly RemoteImages _avatars;
    private ISharedImmediateTexture? _likeIcon;
    private bool _likeIconTried;

    // Per-post presentation state, keyed by post Id and pruned whenever the post leaves the feed.
    private readonly Dictionary<string, float> _rowHoverT = new(StringComparer.Ordinal);   // hover wash 0..1
    private readonly Dictionary<string, float> _likePulseT = new(StringComparer.Ordinal);  // heart pulse 0..1

    // Last-pruned feed array identities: steady frames (same three references) skip the
    // rebuild entirely — see PruneFeedState.
    private KupoPost[]? _prunedFollowing;
    private KupoPost[]? _prunedCommunity;
    private KupoPost[]? _prunedTrending;

    private int _tab; // 0 = Following, 1 = Community, 2 = Trending
    private float _underlineT; // underline slide travel timer 0..1 between _underlineFrom and _tab
    private float _underlineFrom; // tab-index the underline is sliding FROM
    private int _underlineLastTab;
    private bool _underlineInit;
    private readonly float[] _tabFade = { 0f, 0f, 0f }; // per-tab label activation fade 0..1
    private string _draft = string.Empty;
    private string? _replyPostId;
    private string? _replyAuthor;
    private bool _composeOpen;
    private float _composeT;
    private float _sendT; // send pill disabled->enabled crossfade 0..1
    private string? _openPostId;
    private bool _postModalExpanded;
    private float _modalT; // post modal entrance 0..1
    private float _fabPressT; // FAB pressed scale 0..1
    private string? _hoverPostId;
    private string? _glideId;
    private float _glideT;
    private float _scrollToTop;
    private DateTime _lastPull = DateTime.MinValue;

    // Tab labels live in one place so the layout and the hit targets measure the same strings.
    private static readonly string[] TabNames = { "Following", "Community", "Trending" };
    private const string Wordmark = "Kupo!";
    private const string EmptyTitle = "No posts from people you follow yet.";

    public KupoScreen(ITextureProvider textures, IPluginLog log, Configuration config)
    {
        _textures = textures;
        _log = log;
        _config = config;
        _avatars = new RemoteImages(textures, log, _http, "wardrobe-kupo", "[Kupo]");
    }

    // =====================================================================================
    // Scale helpers — every measurement below comes from the constants above.
    // =====================================================================================

    /// <summary>One grid unit at the tablet scale.</summary>
    private static float U(float scale) => UnitPx * scale;
    private static float Margin(float scale) => MarginUnits * U(scale);
    private static float Gap(float scale) => GapUnits * U(scale);
    private static float SectionPad(float scale) => SectionPadUnits * U(scale);
    private static float PanelRadius(float scale) => PanelRadiusPx * scale;
    private static float ControlRadius(float scale) => ControlRadiusPx * scale;
    private static float PillRadius(float height) => height * PillFactor;

    /// <summary>Padding around a FAB host child: enough for the Track rim (HairlinePx*scale beyond
    /// the disc radius) plus its anti-aliased edge, so the child's clip rect never squares the disc.</summary>
    private static float HostPad(float scale) => HairlinePx * scale * 2f + 2f * scale;

    /// <summary>The app card's corner radius at the given scale (TabletPanel's appWinRadius);
    /// the FAB must stay fully outside the MaskAppCorners arc band.</summary>
    private static float AppCardCornerRadius(float scale) => 14f * scale;

    /// <summary>Line height of a type-scale row: factor × the current font's text line height.</summary>
    private static float LineH(float factor) => ImGui.GetTextLineHeight() * factor;

    /// <summary>Truthy blend of two colours (alpha included) — used for the muted↔text lifts and
    /// the send pill's disabled→enabled crossfade.</summary>
    private static Vector4 Blend(Vector4 a, Vector4 b, float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, a.Z + (b.Z - a.Z) * t, a.W + (b.W - a.W) * t);
    }

    /// <summary>Meta-role colour: the theme's Text at the meta alpha, or the palette's own Muted
    /// when a theme supplies one below that (meets the lower alpha so meta text never reads loud).</summary>
    private static Vector4 MetaColor()
    {
        var m = TabletChrome.Muted;
        var t = TabletChrome.Text;
        return m.W < MetaAlpha ? new Vector4(t.X, t.Y, t.Z, MetaAlpha) : m;
    }

    private static Vector4 TextColor() => TabletChrome.Text;
    private static Vector4 AccentColor() => TabletChrome.Accent;
    private static Vector4 TrackColor() => TabletChrome.Track;
    private static Vector4 SurfaceColor() => TabletChrome.Surface;
    private static Vector4 RowHoverColor() => TabletChrome.RowHover;

    private static uint Col(Vector4 c) => TabletChrome.GuiColor(c);
    private static uint ACol(Vector4 c, float alpha) => TabletChrome.GuiColor(TabletChrome.WithAlpha(c, alpha));

    /// <summary>Advances a 0..1 timer toward its target, linear in time (the caller applies t²).
    /// Honours the global "Reduced motion" preference (Security/ReducedMotionPolicy.Enabled):
    /// when it is on the timer lands ON its target the same frame — a snap, never a slide —
    /// so every eased transition in Kupo (underline, tab lift, compose bar, hover wash, FAB
    /// press, send pill, modal entrance) snaps together.</summary>
    private static float Approach(float t, float target, float dt, float duration)
        => ReducedMotionPolicy.Step(t, target, dt, duration, ReducedMotionPolicy.Enabled);

    /// <summary>The animation family's easing: t² on the way in (the only curve in this app).</summary>
    private static float EaseIn(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return t * t;
    }

    /// <summary>The author credit line: "@username" (the app's PostCard convention), falling
    /// back to the display name / store name / "Wardrobe user" when no username is present.</summary>
    private static string AuthorOf(KupoPost p)
        => PostAuthor.Label(p.Username, p.DisplayName, p.StoreName);

    /// <summary>Relative age: "5m" under an hour, "3h" under a day, "2d" beyond.</summary>
    internal static string FormatAge(DateTime createdAt)
    {
        var ago = DateTime.UtcNow - createdAt.ToUniversalTime();
        if (ago < TimeSpan.Zero) ago = TimeSpan.Zero;
        if (ago.TotalMinutes < 60) return $"{Math.Max(1, (int)ago.TotalMinutes)}m";
        if (ago.TotalHours < 24) return $"{(int)ago.TotalHours}h";
        return $"{(int)ago.TotalDays}d";
    }

    /// <summary>Drops the per-post animation state for posts that are no longer in any feed tab
    /// (keeps the dictionaries bounded as the app pushes fresh feeds). Gated on feed-array
    /// identity: the feed setters publish fresh immutable arrays, so identical references mean
    /// identical ids — the per-frame HashSet rebuild is skipped on steady frames.</summary>
    private void PruneFeedState(KupoPost[] following, KupoPost[] community, KupoPost[] trending)
    {
        if (ReferenceEquals(following, _prunedFollowing)
            && ReferenceEquals(community, _prunedCommunity)
            && ReferenceEquals(trending, _prunedTrending))
            return;
        _prunedFollowing = following;
        _prunedCommunity = community;
        _prunedTrending = trending;

        var live = new HashSet<string>(StringComparer.Ordinal);
        foreach (var list in new[] { following, community, trending })
            foreach (var p in list) live.Add(p.Id);
        if (live.Count == 0) return;
        var gone = new List<string>();
        foreach (var id in _rowHoverT.Keys) if (!live.Contains(id)) gone.Add(id);
        foreach (var id in _likePulseT.Keys) if (!live.Contains(id)) gone.Add(id);
        if (_glideId is string gliding && !live.Contains(gliding)) gone.Add(gliding);
        foreach (var id in gone)
        {
            _rowHoverT.Remove(id);
            _likePulseT.Remove(id);
            if (id == _glideId) _glideId = null;
        }
    }

    // =====================================================================================
    // Glyph + asset helpers
    // =====================================================================================

    /// <summary>Draws the Like heart (the desktop app's 24x24 heart path, scaled to size): filled
    /// when liked, an outline otherwise. `pop` scales the glyph around its centre (1 = normal).</summary>
    private static void DrawHeart(ImDrawListPtr dl, Vector2 min, float size, uint col, bool filled, float pop = 1f)
    {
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
        var popSc = size * pop / 24f;
        var anchor = min + new Vector2(size * 0.5f, size * 0.6f);
        Vector2 Pt(float x, float y) => anchor + new Vector2((x - 12f) * popSc, (y - 14.4f) * popSc);
        if (filled)
        {
            // Filled: two lobe circles + a convex body polygon (this build of ImGui has no
            // concave fill, and the path is concave at the top notch).
            var r = 5.5f * popSc;
            dl.AddCircleFilled(Pt(7.5f, 8.5f), r, col, 20);
            dl.AddCircleFilled(Pt(16.5f, 8.5f), r, col, 20);
            var body = new Vector2[]
            {
                Pt(7.5f, 8.5f),
                Pt(16.5f, 8.5f),
                Pt(19f, 14f),
                Pt(12f, 21f),
                Pt(5f, 14f),
            };
            dl.AddConvexPolyFilled(ref body[0], body.Length, col);
            return;
        }
        var path = new Vector2[pts.Length];
        for (var i = 0; i < pts.Length; i++)
            path[i] = Pt(pts[i].X, pts[i].Y);
        dl.AddPolyline(ref path[0], path.Length, col, ImDrawFlags.Closed, MathF.Max(1.5f, 2f * popSc));
    }

    /// <summary>An X glyph drawn from two lines inside the box at min + size (the close control).</summary>
    private static void DrawX(ImDrawListPtr dl, Vector2 min, float size, uint col, float thickness)
    {
        var half = size * 0.5f;
        var c = min + new Vector2(half, half);
        var r = size * 0.19f;
        dl.AddLine(new Vector2(c.X - r, c.Y - r), new Vector2(c.X + r, c.Y + r), col, thickness);
        dl.AddLine(new Vector2(c.X - r, c.Y + r), new Vector2(c.X + r, c.Y - r), col, thickness);
    }

    /// <summary>Round avatar disc: cover-cropped image with a hairline ring for definition over
    /// busy wallpapers, or a Track disc with the author's initial when there is no image.</summary>
    private void DrawAvatar(ImDrawListPtr dl, KupoPost post, string author, Vector2 ap, float avatarS, float scale)
    {
        var tex = _avatars.Get(post.AvatarUrl);
        if (tex is not null && tex.Width > 0 && tex.Height > 0)
        {
            var uv = CoverUv(tex.Width, tex.Height);
            dl.AddImageRounded(tex.Handle, ap, ap + new Vector2(avatarS, avatarS), uv.Item1, uv.Item2, 0xFFFFFFFFu, avatarS * 0.5f);
        }
        else
        {
            dl.AddCircleFilled(ap + new Vector2(avatarS, avatarS) * 0.5f, avatarS * 0.5f, Col(TrackColor()));
            var initial = PostAuthor.Initial(post.Username, post.DisplayName, post.StoreName);
            var iw = ImGui.CalcTextSize(initial).X;
            dl.AddText(ap + new Vector2((avatarS - iw) * 0.5f, (avatarS - ImGui.GetTextLineHeight()) * 0.5f), Col(TextColor()), initial);
        }
        dl.AddCircle(ap + new Vector2(avatarS, avatarS) * 0.5f, avatarS * 0.5f, ACol(TrackColor(), 0.9f), 32, HairlinePx * scale);
    }

    /// <summary>The Kupo! icon (the "Mooglerein" moogle — replaced the old cat-with-red-
    /// balloon): bundled as an embedded resource (Assets/kupo.png) and extracted to the plugin
    /// config folder on first use. The extraction OVERWRITES a stale file when the bundled
    /// asset differs: an icon swap in the repo must reach existing installs too (this bit us
    /// when the icon was replaced — the file existed, so extraction never ran).</summary>
    private ISharedImmediateTexture? LikeIcon()
    {
        if (_likeIconTried) return _likeIcon;
        _likeIconTried = true;
        try
        {
            var dir = Path.Combine(Plugin.PluginInterface.ConfigDirectory.FullName, "icons");
            var file = Path.Combine(dir, "kupo.png");
            var needsExtract = !File.Exists(file) || new FileInfo(file).Length == 0;
            if (!needsExtract)
            {
                // Size-check the existing file against the embedded asset (cheap staleness
                // test; a changed icon has a different length in practice).
                using var embedded = typeof(KupoScreen).Assembly.GetManifestResourceStream("WardrobeBridge.kupo.png");
                needsExtract = embedded is null
                    || embedded.Length != new FileInfo(file).Length
                    || (embedded.Length > 0 && (embedded.Length < 4 ||
                        embedded.ReadByte() != 0x89 || embedded.ReadByte() != 0x50));
                if (needsExtract && embedded is not null)
                {
                    // Lengths equal but content differs is possible; verify bytes before
                    // extracting (embedded stream is consumed above, so reopen it).
                    embedded.Dispose();
                    using var fresh = typeof(KupoScreen).Assembly.GetManifestResourceStream("WardrobeBridge.kupo.png");
                    using var disk = File.OpenRead(file);
                    needsExtract = !StreamsEqual(fresh, disk);
                }
            }
            if (needsExtract)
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

    /// <summary>Byte-for-byte comparison of two seekable streams (either may be exhausted;
    /// both are rewound first).</summary>
    private static bool StreamsEqual(Stream? a, Stream? b)
    {
        if (a is null || b is null) return a is null && b is null;
        a.Seek(0, SeekOrigin.Begin);
        b.Seek(0, SeekOrigin.Begin);
        if (a.Length != b.Length) return false;
        const int bufLen = 8192;
        var bufA = new byte[bufLen];
        var bufB = new byte[bufLen];
        int nA, nB;
        do
        {
            nA = a.Read(bufA, 0, bufLen);
            nB = b.Read(bufB, 0, bufLen);
            for (var i = 0; i < Math.Min(nA, nB); i++)
                if (bufA[i] != bufB[i]) return false;
        } while (nA > 0 && nB > 0);
        return nA == nB;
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

    // =====================================================================================
    // Geometry: the layout is computed once per frame from the content rect, then painted.
    // =====================================================================================

    /// <summary>The tab cells: the strip is split into even thirds, one cell per tab, and each
    /// label is centred inside its own third. Tabs sit right-of-centre in the bar.</summary>
    private readonly struct TabGeometry
    {
        public readonly int Count;
        public readonly float[] CellX;   // absolute x of each cell's left edge
        public readonly float[] CellW;   // per-cell width (even thirds, or label-proportional on narrow phones)
        public readonly float[] LabelW;  // text width of each label
        public readonly float StripW;    // full width of the tab strip (three cells)
        public readonly float BarY;
        public readonly float BarH;
        public readonly float UnderlineY;

        public TabGeometry(float[] cellX, float[] cellW, float[] labelW, float stripW, float barY, float barH, float underlineY)
        {
            Count = cellX.Length;
            CellX = cellX;
            CellW = cellW;
            LabelW = labelW;
            StripW = stripW;
            BarY = barY;
            BarH = barH;
            UnderlineY = underlineY;
        }

        /// <summary>The cell's slice of the strip (even third, or proportional on phone).</summary>
        public float CellWidth(int i) => CellW[i];

        /// <summary>The underline rect for a fractional tab position (0..count-1): it slides so it
        /// stays centred under the interpolated target cell, and its width eases between the two
        /// cells' widths (equal on the even-thirds layout, different only on the phone fallback).</summary>
        public (float X, float W) UnderlineAt(float pos)
        {
            pos = Math.Clamp(pos, 0f, Count - 1f);
            var from = (int)MathF.Floor(pos);
            var to = Math.Min(Count - 1, from + 1);
            var frac = pos - from;
            // Width and centre both track the interpolation so the bar lands exactly on the
            // target cell (fixed-width when the cells are equal).
            var w = CellW[from] + (CellW[to] - CellW[from]) * frac;
            var c0 = CellX[from] + CellW[from] * 0.5f;
            var c1 = CellX[to] + CellW[to] * 0.5f;
            var cx = c0 + (c1 - c0) * frac;
            return (cx - w * 0.5f, w);
        }
    }

    private static TabGeometry MeasureTabs(Vector2 contentPos, float contentWidth, float scale)
    {
        var barY = contentPos.Y;
        var barH = BarHeightPx * scale;
        var labelW = new float[TabNames.Length];
        var totalLabelW = 0f;
        for (var i = 0; i < TabNames.Length; i++)
        {
            labelW[i] = ImGui.CalcTextSize(TabNames[i]).X;
            totalLabelW += labelW[i];
        }
        var stripStart = contentPos.X + Margin(scale);
        var stripEnd = contentPos.X + contentWidth - Margin(scale);
        var stripW = MathF.Max(stripEnd - stripStart, U(scale));
        var cellX = new float[TabNames.Length];
        var cellW = new float[TabNames.Length];
        // Even thirds whenever every label fits its third with room to spare (tablet and wide
        // phone shapes): each tab owns one slice, label centred — the established format. On
        // narrow phones a third can be narrower than its label, so the labels crowd and read
        // off-centre; there the cells divide the strip PROPORTIONALLY to label width with a
        // shared breathing gap, keeping the same centred-label / full-cell-hit format.
        var evenThird = stripW / TabNames.Length;
        var evenFits = true;
        for (var i = 0; i < TabNames.Length; i++)
            if (labelW[i] > evenThird - U(scale) * 1.5f)
                evenFits = false;
        if (evenFits)
        {
            for (var i = 0; i < TabNames.Length; i++)
            {
                cellX[i] = stripStart + evenThird * i;
                cellW[i] = evenThird;
            }
        }
        else
        {
            var gap = U(scale) * 0.75f;
            var usable = MathF.Max(stripW - gap * (TabNames.Length - 1), U(scale));
            var sum = MathF.Max(totalLabelW, U(scale));
            var x = stripStart;
            for (var i = 0; i < TabNames.Length; i++)
            {
                cellW[i] = usable * (labelW[i] / sum);
                cellX[i] = x;
                x += cellW[i] + gap;
            }
        }
        // Underline sits on the bar hairline: the bar's bottom edge is at barY + barH, the rule
        // is drawn just inside it and the 2.5px accent bar is centred on the row's baseline.
        var underlineY = barY + barH - UnderlinePx * scale;
        return new TabGeometry(cellX, cellW, labelW, stripW, barY, barH, underlineY);
    }

    /// <summary>The feed row column geometry shared by the row painter and the empty state.</summary>
    private readonly struct FeedColumns
    {
        public readonly float RowPadX, RowPadY, AvatarS, AvatarGap, TextX, TextW, ActionH;
        public readonly float ItemMinX, ItemMaxX;

        public FeedColumns(float contentPosX, float contentWidth, float scale)
        {
            RowPadX = Margin(scale);
            RowPadY = SectionPad(scale);
            AvatarS = AvatarPx * scale;
            AvatarGap = Gap(scale);
            TextX = RowPadX + AvatarS + AvatarGap;
            TextW = MathF.Max(U(scale) * 10f, contentWidth - TextX - RowPadX);
            ActionH = ActionHitPx * scale;
            ItemMinX = contentPosX;
            ItemMaxX = contentPosX + contentWidth;
        }
    }

    // =====================================================================================
    // Draw — the frame
    // =====================================================================================

    public void Draw(Vector2 contentPos, Vector2 contentSize, float scale)
    {
        if (KupoFeed.Get(0).Length == 0 && KupoFeed.Get(1).Length == 0 && (DateTime.UtcNow - _lastPull).TotalSeconds > 10)
        {
            _lastPull = DateTime.UtcNow;
            PullFeedFromBridge();
        }
        PruneFeedState(KupoFeed.Get(0), KupoFeed.Get(1), KupoFeed.Get(2));

        var dl = ImGui.GetWindowDrawList();
        var dt = ImGui.GetIO().DeltaTime;
        var bottomY = contentPos.Y + contentSize.Y;
        var rightX = contentPos.X + contentSize.X;

        // ---- Top bar: wordmark left, tabs right-of-centre, one hairline beneath -------------
        var tabs = MeasureTabs(contentPos, contentSize.X, scale);
        DrawTopBar(dl, tabs, contentPos, contentSize, scale, dt);

        // ---- Compose layer geometry (docked bar + FAB), computed before the list so the list can
        // reserve the bottom inset it needs while the bar is open.
        var composeTarget = _composeOpen ? 1f : 0f;
        _composeT = Approach(_composeT, composeTarget, dt, StandardSeconds);
        var fabD = ComposeFabPx * scale;
        var barH = ComposeBarHeightPx * scale;
        var barGap = Gap(scale);
        // The FAB's outer edge must clear the app card's rounded corner by the MaskAppCorners
        // radius plus a couple of pixels (TabletPanel repaints the corner band over the card, so
        // anything inside that arc gets shaved). fabInset = corner radius + two gaps: one inset
        // drives both the right and the bottom clearance so the FAB sits symmetric in the corner.
        var barMargin = MathF.Max(Margin(scale), AppCardCornerRadius(scale) + 2f * barGap);
        var fabInset = barMargin;
        var barW = contentSize.X - barMargin * 2f;
        var barP = ComputeComposeBarPos(contentPos, contentSize, scale, barMargin);
        // FAB right/bottom edges sit fabInset from the content edge — equal to the bar's own
        // margin, so the bar's left margin and the FAB's right margin are the same line.
        var fabOpen = new Vector2(rightX - fabD - fabInset, bottomY - barMargin * 2f - barH - barGap - fabD);
        var fabClosed = new Vector2(rightX - fabD - fabInset, bottomY - fabD - fabInset);
        var fabP = Vector2.Lerp(fabClosed, fabOpen, EaseIn(_composeT));

        // ---- The open post + modal geometry: the modal owns the interaction when it is up.
        var posts = KupoFeed.Get(_tab);
        var modalPost = _openPostId is not null ? posts.FirstOrDefault(p => p.Id == _openPostId) : null;

        // ---- Feed list (own scrolling child, transparent background)
        var listY = contentPos.Y + tabs.BarH + Gap(scale);
        var listBottomPad = barMargin + barH + barMargin; // keep the last row clear of the docked bar
        var listH = MathF.Max(U(scale) * 3f, bottomY - listY - Gap(scale));
        ImGui.SetCursorScreenPos(new Vector2(contentPos.X, listY));
        ImGui.PushStyleColor(ImGuiCol.ChildBg, TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Surface, 0f)));
        ImGui.BeginChild("##kupo-list", new Vector2(contentSize.X, listH), false, ImGuiWindowFlags.None);
        {
            if (_scrollToTop > 0.5f)
            {
                ImGui.SetScrollY(0f);
                _scrollToTop = 0f;
            }
            var listDl = ImGui.GetWindowDrawList();
            var cols = new FeedColumns(contentPos.X, contentSize.X, scale);
            if (posts.Length == 0)
            {
                DrawEmptyState(listDl, contentPos, contentSize.X, listY, listH, scale);
            }
            else
            {
                DrawFeed(listDl, posts, cols, contentPos.X, listY, scale, dt, listBottomPad);
            }
        }
        ImGui.EndChild();
        ImGui.PopStyleColor();

        // ---- Overlays (own transparent child windows, created AFTER the list so they paint on
        // top and claim the mouse over their rects). The bar is created before the FAB so the
        // FAB's host stays the topmost hit target where the open bar passes under it.
        DrawComposeBar(barP, barW, scale, dt);
        DrawFab(fabP, fabD, scale, dt);

        if (modalPost is not null)
        {
            var modalPostId = modalPost.Id;
            if (_openPostId is not null)
                AetherLensComments.Request(modalPostId);
            DrawPostModal(contentPos, contentSize, modalPost, scale, dt);
        }
        else
        {
            // Modal closed: restart the entrance animation next time it opens.
            _modalT = 0f;
        }
    }

    // =====================================================================================
    // Top bar
    // =====================================================================================

    private void DrawTopBar(ImDrawListPtr dl, TabGeometry tabs, Vector2 contentPos, Vector2 contentSize, float scale, float dt)
    {
        var lineH = ImGui.GetTextLineHeight();
        var margin = Margin(scale);

        // The "Kupo!" wordmark is gone (user request): the tabs now own the full bar. The
        // Wordmark const stays referenced only by layout history; no text is drawn.
        var wordmarkW = 0f;
        var _ = wordmarkW;

        // Underline slide (standard, t²): animate a 0..1 travel timer between tab indices, then
        // ease THAT so targets past index 1 still land under the selected tab (t clamps to 0..1).
        if (!_underlineInit)
        {
            _underlineFrom = _tab;
            _underlineT = 1f;
            _tabFade[_tab] = 1f;
            _underlineLastTab = _tab;
            _underlineInit = true;
        }
        if (_tab != _underlineLastTab)
        {
            // Restart the slide from wherever the underline visually is, not from a stale origin.
            var cur = Math.Clamp(_underlineFrom + (_underlineLastTab - _underlineFrom) * EaseIn(_underlineT), 0f, tabs.Count - 1f);
            _underlineFrom = cur;
            _underlineT = 0f;
            _underlineLastTab = _tab;
        }
        _underlineT = Approach(_underlineT, 1f, dt, StandardSeconds);
        var slideE = _underlineFrom + (_tab - _underlineFrom) * EaseIn(_underlineT);

        // Hairline rule under the bar, full width.
        var ruleY = tabs.BarY + tabs.BarH;
        dl.AddLine(new Vector2(contentPos.X, ruleY), new Vector2(contentPos.X + contentSize.X, ruleY), ACol(TrackColor(), HairlineAlpha), HairlinePx * scale);

        // Underline indicator: Accent, 2.5px, spans the active label's measured width. Drawn
        // below the labels but clipped horizontally to the bar so it can never paint elsewhere.
        var (ux, uw) = tabs.UnderlineAt(slideE);
        dl.PushClipRect(new Vector2(contentPos.X, tabs.BarY), new Vector2(contentPos.X + contentSize.X, ruleY + HairlinePx * scale), true);
        dl.AddRectFilled(new Vector2(ux, tabs.UnderlineY), new Vector2(ux + uw, tabs.UnderlineY + UnderlinePx * scale), Col(AccentColor()), UnderlinePx * scale * 0.5f);
        dl.PopClipRect();

        // Tabs: full-cell hit targets; labels lift muted→text over the micro fade.
        for (var i = 0; i < tabs.Count; i++)
        {
            var cellMin = new Vector2(tabs.CellX[i], tabs.BarY);
            ImGui.SetCursorScreenPos(cellMin);
            ImGui.InvisibleButton($"##kupo-tab-{i}", new Vector2(tabs.CellWidth(i), tabs.BarH));
            var hovered = ImGui.IsItemHovered();
            if (hovered)
                ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            if (ImGui.IsItemClicked())
                SelectTab(i);
            _tabFade[i] = Approach(_tabFade[i], _tab == i ? 1f : 0f, dt, MicroSeconds);
            var lift = EaseIn(_tabFade[i]);
            var labelCol = hovered ? TextColor() : Blend(MetaColor(), TextColor(), lift);
            // Label centred in its own third (same slice the 1/3 underline spans).
            dl.AddText(new Vector2(cellMin.X + (tabs.CellWidth(i) - ImGui.CalcTextSize(TabNames[i]).X) * 0.5f, cellMin.Y + (tabs.BarH - lineH) * 0.5f), Col(labelCol), TabNames[i]);
        }
    }

    private void SelectTab(int tab)
    {
        if (tab == _tab) return;
        _tab = tab;
        _scrollToTop = 1f;
    }

    // =====================================================================================
    // Empty state
    // =====================================================================================

    private void DrawEmptyState(ImDrawListPtr listDl, Vector2 contentPos, float contentWidth, float listY, float listH, float scale)
    {
        var title = _tab == 0 ? EmptyTitle : "No posts yet.";
        var hint = _tab == 0
            ? "Posts from people you follow will appear here."
            : _tab == 1
                ? "Posts from the community will appear here."
                : "What's getting love right now will appear here.";
        var lineH = ImGui.GetTextLineHeight();
        var iconS = 48f * scale;
        var gapT = SectionPad(scale);
        var gapH = Gap(scale);
        var titleW = ImGui.CalcTextSize(title).X;
        var hintW = ImGui.CalcTextSize(hint).X;
        var blockH = iconS + gapT + lineH + gapH + lineH;
        var cx = contentPos.X + contentWidth * 0.5f;
        var top = listY + MathF.Max(Gap(scale), (listH - blockH) * 0.5f);
        var icon = LikeIcon()?.GetWrapOrDefault();
        if (icon is not null && icon.Width > 0 && icon.Height > 0)
            listDl.AddImage(icon.Handle, new Vector2(cx - iconS * 0.5f, top), new Vector2(cx + iconS * 0.5f, top + iconS),
                new Vector2(0f, 0f), new Vector2(1f, 1f), ACol(TextColor(), EmptyIconAlpha));
        var titleY = top + iconS + gapT;
        listDl.AddText(new Vector2(cx - titleW * 0.5f, titleY), Col(TextColor()), title);
        listDl.AddText(new Vector2(cx - hintW * 0.5f, titleY + lineH + gapH), Col(MetaColor()), hint);
    }

    // =====================================================================================
    // Feed
    // =====================================================================================

    private void DrawFeed(ImDrawListPtr listDl, KupoPost[] posts, FeedColumns cols, float contentX, float listY, float scale, float dt, float bottomPad)
    {
        // Hovered-row state is only valid for the frame the open-row hit target reported it; it is
        // refreshed by the open-row button below (which is always the last hit target of a row, so
        // action buttons stay on top of it and win the click where they overlap).
        var hoverThisFrame = _hoverPostId;
        _hoverPostId = null;

        var lineH = LineH(TitleLine);
        var bodyLineH = LineH(BodyLine);
        var bodyAdvance = bodyLineH * BodyAdvance;
        var rowPadY = cols.RowPadY;
        var rowPadX = cols.RowPadX;

        for (var postIndex = 0; postIndex < posts.Length; postIndex++)
        {
            var post = posts[postIndex];
            var author = AuthorOf(post);
            var age = FormatAge(post.CreatedAt);
            var nameRowH = MathF.Max(cols.AvatarS, lineH);

            // Body: wrapped to the text column, at most 4 lines, ellipsised without breaking a word.
            var wrapped = WrapText(post.Body, cols.TextW);
            var lines = wrapped.Split('\n');
            var maxLines = 4;
            var truncated = lines.Length > maxLines;
            var shownLines = truncated ? lines.Take(maxLines).ToArray() : lines;
            if (truncated)
            {
                var last = shownLines[maxLines - 1];
                while (last.Length > 1 && ImGui.CalcTextSize(last + "…").X > cols.TextW)
                    last = last[..^1];
                shownLines[maxLines - 1] = last.TrimEnd() + "…";
            }
            var bodyGap = Gap(scale);            // author row -> body
            var actionGap = SectionPad(scale);   // body -> action row
            var naturalH = rowPadY + nameRowH + bodyGap + (shownLines.Length - 1) * bodyAdvance + bodyLineH + actionGap + cols.ActionH + rowPadY;
            var rowH = MathF.Max(RowMinHeightPx * scale, naturalH);
            var dividerX = contentX + cols.TextX;

            // Expand animation for the just-posted post: its height grows from 0 so the older
            // posts below glide down to make room (slow, t²). Clip the row to its animated height.
            // Reduced motion: the row is at its full height immediately (no glide, no clip ramp).
            var animT = 1f;
            if (post.Id == _glideId)
            {
                _glideT = ReducedMotionPolicy.Step(_glideT, 1f, dt, SlowSeconds, ReducedMotionPolicy.Enabled);
                animT = EaseIn(_glideT);
                if (_glideT >= 1f) _glideId = null;
            }
            var shownH = rowH * animT;
            var rowMin = ImGui.GetCursorScreenPos();
            var rowMax = rowMin + new Vector2(cols.ItemMaxX - cols.ItemMinX, shownH);
            ImGui.Dummy(new Vector2(cols.ItemMaxX - cols.ItemMinX, shownH));
            if (animT <= 0.01f) continue;

            listDl.PushClipRect(rowMin, rowMax, true);
            var rowHovered = hoverThisFrame == post.Id;
            var hasHover = _rowHoverT.TryGetValue(post.Id, out var ht);
            var hoverT = hasHover || rowHovered
                ? Approach(hasHover ? ht : 0f, rowHovered ? 1f : 0f, dt, StandardSeconds)
                : 0f;
            if (hoverT > 0.001f) _rowHoverT[post.Id] = hoverT;
            else if (hasHover) _rowHoverT.Remove(post.Id);
            var hoverE = EaseIn(hoverT);
            if (hoverE > 0.001f)
                listDl.AddRectFilled(rowMin, rowMin + new Vector2(cols.ItemMaxX - cols.ItemMinX, rowH), ACol(RowHoverColor(), RowHoverAlpha * hoverE), 0f);

            // Avatar: round, top-left of the text column's row.
            var ap = rowMin + new Vector2(rowPadX, rowPadY);
            DrawAvatar(listDl, post, author, ap, cols.AvatarS, scale);

            // Author line: name (full Text) then the age (Meta) right-aligned at the row's edge
            // when there is room, else immediately after the name (clamped inside the row).
            var nameX = rowMin.X + cols.TextX;
            var nameY = ap.Y + (nameRowH - lineH) * 0.5f;
            var authorNameW = ImGui.CalcTextSize(author).X;
            listDl.AddText(new Vector2(nameX, nameY), Col(TextColor()), author);
            var ageText = "· " + age;
            var ageW = ImGui.CalcTextSize(ageText).X;
            var ageRightX = cols.ItemMaxX - rowPadX - ageW;
            var ageX = ageRightX >= contentX + cols.TextX + authorNameW + Gap(scale)
                ? ageRightX
                : contentX + cols.TextX + authorNameW + Gap(scale);
            ageX = MathF.Min(ageX, MathF.Max(rowPadX, cols.ItemMaxX - rowPadX - ageW));
            listDl.AddText(new Vector2(contentX + ageX, nameY), Col(MetaColor()), ageText);

            // Body: the wrapped lines, below the author row, indented to the text column.
            var bodyY = ap.Y + nameRowH + bodyGap;
            for (var li = 0; li < shownLines.Length; li++)
                listDl.AddText(new Vector2(nameX, bodyY + li * bodyAdvance), Col(TextColor()), shownLines[li]);

            // Author tap (avatar + name) = profile popup. Drawn BEFORE the open-row button.
            ImGui.SetCursorScreenPos(ap);
            if (ImGui.InvisibleButton($"##kupo-pfp-av-{post.Id}", new Vector2(cols.AvatarS, cols.AvatarS)))
                ProfileStore.Open(post.AuthorId);
            if (ImGui.IsItemHovered())
                ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            // The name hit target is EXACTLY the drawn "@username" text (no overshoot toward
            // the age or the row body): only the name and the avatar open the profile, every
            // other spot on the row opens the post modal.
            var nameHitW = MathF.Max(0f, MathF.Min(authorNameW, contentX + cols.TextW - nameX));
            ImGui.SetCursorScreenPos(new Vector2(nameX, nameY));
            if (ImGui.InvisibleButton($"##kupo-pfp-name-{post.Id}", new Vector2(nameHitW, lineH)))
                ProfileStore.Open(post.AuthorId);
            if (ImGui.IsItemHovered())
                ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);

            // Quiet action row: heart+count first, then a plain "Comments N" text button. No
            // pills or backgrounds — glyph+count only; counts turn Accent when liked/hovered.
            var actionsY = rowMin.Y + rowH - rowPadY - cols.ActionH;
            var ax = nameX;
            var likeCountText = post.LikeCount.ToString();
            var likeIconS = HeartPx * scale;
            var likeW = likeIconS + Gap(scale) + ImGui.CalcTextSize(likeCountText).X + Gap(scale) * 3f;
            ImGui.SetCursorScreenPos(new Vector2(ax, actionsY));
            if (ImGui.InvisibleButton($"##kupo-like-{post.Id}", new Vector2(likeW, cols.ActionH)))
                ToggleLike(post);
            var likeHover = ImGui.IsItemHovered();
            if (likeHover)
                ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            var likePop = LikePopFor(post.Id, dt);
            var likeCol = post.LikedByMe ? AccentColor() : likeHover ? TextColor() : MetaColor();
            DrawHeart(listDl, new Vector2(ax, actionsY + (cols.ActionH - likeIconS) * 0.5f), likeIconS, Col(likeCol), post.LikedByMe, likePop);
            listDl.AddText(new Vector2(ax + likeIconS + Gap(scale), actionsY + (cols.ActionH - lineH) * 0.5f), Col(likeCol), likeCountText);
            ax += likeW + Gap(scale) * 2.5f;

            var commentText = "Comments " + post.CommentCount;
            var commentW = ImGui.CalcTextSize(commentText).X + Gap(scale) * 2f;
            ImGui.SetCursorScreenPos(new Vector2(ax, actionsY));
            if (ImGui.InvisibleButton($"##kupo-comment-{post.Id}", new Vector2(commentW, cols.ActionH)))
            {
                _composeOpen = true;
                _replyPostId = post.Id;
                _replyAuthor = author;
                _draft = string.Empty;
            }
            var commentHover = ImGui.IsItemHovered();
            if (commentHover)
                ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            listDl.AddText(new Vector2(ax + Gap(scale), actionsY + (cols.ActionH - lineH) * 0.5f),
                Col(_replyPostId == post.Id || commentHover ? AccentColor() : MetaColor()), commentText);

            // Open the post modal when the row body (the text column) is clicked; the author hit
            // and the action buttons above win the click where they overlap.
            var openTop = bodyY - Gap(scale);
            var openH = MathF.Max(0f, rowMin.Y + rowH - rowPadY - openTop);
            ImGui.SetCursorScreenPos(new Vector2(rowMin.X, openTop));
            if (ImGui.InvisibleButton($"##kupo-open-{post.Id}", new Vector2(cols.ItemMaxX - cols.ItemMinX, openH)))
            {
                _openPostId = post.Id;
                _postModalExpanded = false;
                _modalT = 0f;
            }
            if (ImGui.IsItemHovered())
            {
                _hoverPostId = post.Id;
                ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            }

            // Hairline divider from the text-column indent to the right margin, between posts.
            if (postIndex < posts.Length - 1)
                listDl.AddLine(new Vector2(dividerX, rowMin.Y + rowH - HairlinePx * scale * 0.5f),
                    new Vector2(cols.ItemMaxX - rowPadX, rowMin.Y + rowH - HairlinePx * scale * 0.5f),
                    ACol(TrackColor(), HairlineAlpha), HairlinePx * scale);

            listDl.PopClipRect();

            // Lay the next row out below this one: the buttons above moved the cursor, so reposition.
            ImGui.SetCursorScreenPos(new Vector2(rowMin.X, rowMin.Y + rowH));
        }

        // Bottom inset: the last row stays reachable above the docked compose bar.
        ImGui.Dummy(new Vector2(cols.ItemMaxX - cols.ItemMinX, bottomPad));
    }

    /// <summary>The heart's pulse scale for a post: 1.2 → 1.0 over ~200ms (t²) after a like;
    /// the timer survives a frame where the post is not drawn.</summary>
    private float LikePopFor(string postId, float dt)
    {
        if (!_likePulseT.TryGetValue(postId, out var t))
            return 1f;
        t = Approach(t, 1f, dt, 0.2f);
        if (t >= 1f)
        {
            _likePulseT.Remove(postId);
            return 1f;
        }
        _likePulseT[postId] = t;
        var e = 1f - (1f - t) * (1f - t);
        return MathF.Min(1f + LikePulseCap, 1f + LikePulseCap * (1f - e));
    }

    /// <summary>Flips a post's like state and queues the bridge action for non-local posts.</summary>
    private void ToggleLike(KupoPost post)
    {
        post.LikedByMe = !post.LikedByMe;
        post.LikeCount += post.LikedByMe ? 1 : -1;
        KupoFeed.SetLike(post.Id, post.LikedByMe, post.LikeCount);
        if (post.LikedByMe)
            _likePulseT[post.Id] = 0f;
        if (!post.IsLocal && !post.Id.StartsWith("local-", StringComparison.Ordinal))
            KupoActions.AddLike(post.Id);
    }

    // =====================================================================================
    // Compose layer: the docked input bar + the FAB. Each in its own transparent child window,
    // created after the feed list.
    // =====================================================================================

    /// <summary>Top-left of the docked compose bar: content width minus one margin each side,
    /// one margin above the content bottom edge, 36·scale tall. The margin is passed in (it is
    /// the corner-clearing inset, shared with the FAB so both share the same side margin). The
    /// FAB sits one gap above the bar when open, so the bar and FAB read as one layer.</summary>
    private static Vector2 ComputeComposeBarPos(Vector2 contentPos, Vector2 contentSize, float scale, float margin)
    {
        var barH = ComposeBarHeightPx * scale;
        return new Vector2(contentPos.X + margin, contentPos.Y + contentSize.Y - margin - barH);
    }

    /// <summary>Draws the round compose FAB (Accent disc, a white-ish "+" from two 2px lines,
    /// Track rim, press scale). Toggling the FAB is the only compose opener; the bar slides in
    /// and out with the same standard t² curve.</summary>
    private void DrawFab(Vector2 fabP, float diameter, float scale, float dt)
    {
        var flags = ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse
            | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoBringToFrontOnFocus;
        var (baseColors, baseVars) = TabletChrome.StyleDepth();
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        var childBegan = false;
        try
        {
            // The host child is padded by a few pixels so the rim (radius + HairlinePx*scale, i.e.
            // larger than the disc) is not shaved by the child's clip rect — the old exact
            // diameter×diameter host clipped the rim on all four sides and squared the "circle".
            var hostPad = HostPad(scale);
            var hostPos = fabP - new Vector2(hostPad, hostPad);
            var hostSize = new Vector2(diameter, diameter) + new Vector2(hostPad * 2f, hostPad * 2f);
            ImGui.SetCursorScreenPos(hostPos);
            childBegan = true;
            ImGui.BeginChild("##kupo-fab-host", hostSize, false, flags);
            var dl = ImGui.GetWindowDrawList();
            ImGui.SetCursorScreenPos(fabP);
            if (ImGui.InvisibleButton("##kupo-fab", new Vector2(diameter, diameter)))
            {
                _composeOpen = !_composeOpen;
                if (!_composeOpen)
                {
                    _replyPostId = null;
                    _replyAuthor = null;
                }
            }
            var hovered = ImGui.IsItemHovered();
            var fabDown = ImGui.IsItemActive();
            if (hovered)
                ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            _fabPressT = Approach(_fabPressT, fabDown ? 1f : 0f, dt, MicroSeconds);
            var pressE = EaseIn(_fabPressT);
            var radius = diameter * 0.5f * (1f - 0.04f * pressE);
            var center = fabP + new Vector2(diameter, diameter) * 0.5f;
            // Track rim under an Accent disc; the rim reads as the control's edge over the list.
            dl.AddCircleFilled(center, radius + HairlinePx * scale, Col(TrackColor()), 32);
            dl.AddCircleFilled(center, radius, Col(AccentColor()), 32);
            if (hovered)
                dl.AddCircle(center, radius - HairlinePx * scale, ACol(RowHoverColor(), 0.9f), 32, 1.5f * scale);
            var plusR = diameter * 0.21f * (1f - 0.04f * pressE);
            // On-Accent ink: the theme's Text lifted almost opaque (the file's on-Accent
            // convention — avatar initials, the Post pill label), never a raw white.
            var plusCol = ACol(TextColor(), 0.92f);
            var plusT = 2f * scale;
            dl.AddLine(new Vector2(center.X - plusR, center.Y), new Vector2(center.X + plusR, center.Y), plusCol, plusT);
            dl.AddLine(new Vector2(center.X, center.Y - plusR), new Vector2(center.X, center.Y + plusR), plusCol, plusT);
        }
        finally
        {
            if (childBegan)
                ImGui.EndChild();
            ImGui.PopStyleVar();
        }
        TabletChrome.RestoreStyleDepth(baseColors, baseVars, "KupoScreen.Fab");
    }

    /// <summary>The docked compose bar: slides up + fades in (standard, t²) when the FAB opens it.
    /// An opaque outlined-solid input bar (Surface fill, OutlineFor() hairline + stroke, control
    /// radius; the text box inside gets a Track 0.55 wash) spanning the content width minus the
    /// margins, with an optional "in reply to" meta line above the input, and a "Post" pill at
    /// its right end (Accent when the draft is non-empty, Track otherwise). Lives in its own
    /// transparent child window created after the list, so its input and button take the mouse.</summary>
    private void DrawComposeBar(Vector2 barPos, float barW, float scale, float dt)
    {
        if (_composeT <= 0.001f)
            return;
        var alpha = EaseIn(_composeT);
        var slide = (1f - alpha) * (2f * U(scale) + Gap(scale)); // rises 2 units + a gap into place
        var barH = ComposeBarHeightPx * scale;
        var barX = barPos.X;
        var barY = barPos.Y + slide;
        var pad = Gap(scale);
        var innerH = barH - pad * 2f;
        var replyH = _replyPostId is not null ? LineH(MetaLine) + Gap(scale) : 0f;
        var hostMin = new Vector2(barX, barY);
        var hostSize = new Vector2(barW, barH + replyH);

        var radius = ControlRadius(scale);
        var flags = ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse
            | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoBringToFrontOnFocus;
        var (baseColors, baseVars) = TabletChrome.StyleDepth();
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        var hostBegan = false;
        try
        {
            ImGui.SetCursorScreenPos(hostMin);
            hostBegan = true;
            ImGui.BeginChild("##kupo-compose-host", hostSize, false, flags);
            var dl = ImGui.GetWindowDrawList();
            uint Fade(uint c) => ((uint)(int)Math.Clamp(((c >> 24) & 0xFFu) * alpha, 0f, 255f) << 24) | (c & 0x00FFFFFFu);

            // Reply header (above the bar): "Replying to <author>" in the meta role.
            var fy = barY;
            if (_replyPostId is not null)
            {
                var replyLine = $"Replying to {_replyAuthor}";
                dl.AddText(new Vector2(barX + pad, fy), Fade(Col(MetaColor())), replyLine);
                fy += LineH(MetaLine) + Gap(scale);
            }

            // Bar shell: opaque Surface with the shared outlined-solid recipe (outer dark hairline
            // + OutlineFor() stroke), matching the Messages composer; the text box inside gets a
            // Track wash (0.55) like the friend-dropdown filter box, so the input reads as an
            // input rather than a hole in the bar.
            var barMin = new Vector2(barX, fy);
            var barMax = barMin + new Vector2(barW, barH);
            var barOutline = TabletChrome.OutlineFor();
            dl.AddRectFilled(barMin, barMax, Fade(Col(SurfaceColor())), radius);
            dl.AddRect(barMin, barMax, Fade(Col(barOutline.Hairline)), radius, ImDrawFlags.RoundCornersAll, 3f * scale);
            dl.AddRect(barMin, barMax, Fade(Col(barOutline.Stroke)), radius, ImDrawFlags.RoundCornersAll, 1.5f * scale);

            // Text input inside the bar.
            var sendW = MathF.Max(44f * scale, ImGui.CalcTextSize("Post").X + pad * 2f);
            var inputX = barMin.X + SectionPad(scale);
            var inputW = barW - SectionPad(scale) * 2f - sendW - Gap(scale);
            var inputY = barMin.Y + (barH - innerH) * 0.5f;
            ImGui.SetCursorScreenPos(new Vector2(inputX, inputY));
            ImGui.SetNextItemWidth(inputW);
            var hint = _replyPostId is null ? "Write a post..." : $"Reply to {_replyAuthor}...";
            ImGui.PushStyleColor(ImGuiCol.FrameBg, Fade(ACol(TrackColor(), 0.55f)));
            ImGui.PushStyleColor(ImGuiCol.Text, Fade(Col(TextColor())));
            var entered = ImGui.InputTextWithHint("##kupo-compose", hint, ref _draft, 300, ImGuiInputTextFlags.EnterReturnsTrue);
            ImGui.PopStyleColor(2);

            // "Post" pill at the right end: Track when idle, Accent when the draft is non-empty.
            var canSend = !string.IsNullOrWhiteSpace(_draft);
            _sendT = Approach(_sendT, canSend ? 1f : 0f, dt, MicroSeconds);
            var sendE = EaseIn(_sendT);
            var pillH = innerH;
            var pillR = PillRadius(pillH);
            var pillP = new Vector2(barMin.X + barW - SectionPad(scale) - sendW, barMin.Y + pad);
            ImGui.SetCursorScreenPos(pillP);
            var clicked = ImGui.InvisibleButton("##kupo-send", new Vector2(sendW, pillH));
            var sendHover = ImGui.IsItemHovered();
            if (sendHover)
                ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            var sendFill = Blend(TrackColor(), sendHover && canSend ? AccentColor() : AccentColor(), sendE);
            var sendInk = Blend(MetaColor(), TextColor(), sendE);
            dl.AddRectFilled(pillP, pillP + new Vector2(sendW, pillH), Fade(Col(sendFill)), pillR);
            var labelW = ImGui.CalcTextSize("Post").X;
            dl.AddText(new Vector2(pillP.X + (sendW - labelW) * 0.5f, pillP.Y + (pillH - ImGui.GetTextLineHeight()) * 0.5f),
                Fade(Col(sendInk)), "Post");

            if ((clicked || entered) && canSend)
                SubmitDraft();
        }
        finally
        {
            if (hostBegan)
                ImGui.EndChild();
            ImGui.PopStyleVar();
        }
        TabletChrome.RestoreStyleDepth(baseColors, baseVars, "KupoScreen.Compose");
    }

    /// <summary>Posts the draft: replies go to the comment queue on the open post, new posts go to
    /// the Kupo! queue and expand at the top of the feed (slide/glide). Clears the compose state.</summary>
    private void SubmitDraft()
    {
        var body = _draft.Trim();
        if (body.Length == 0) return;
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

    // =====================================================================================
    // Post modal
    // =====================================================================================

    /// <summary>The opened post as a centred modal (~75% of the screen): header with the author
    /// avatar + name + age + close control, the full body, the quiet action row, a comment input
    /// docked at the bottom spanning the inner width, and the comments list between. Expanded
    /// shows the card in the right half at full height with a scrolling comment list.
    /// Entrance: fades in and scales 0.97 → 1 around its centre (standard, t²).
    /// Own window above the list so its buttons and input capture the mouse.</summary>
    private void DrawPostModal(Vector2 contentPos, Vector2 contentSize, KupoPost post, float scale, float dt)
    {
        _modalT = Approach(_modalT, 1f, dt, StandardSeconds);
        var enterE = 1f - (1f - _modalT) * (1f - _modalT); // 0 -> 1, t²
        var enterAlpha = Math.Clamp(enterE, 0f, 1f);

        var lineH = LineH(TitleLine);
        var pad = SectionPad(scale);
        var gap = Gap(scale);
        var radius = PanelRadius(scale);
        var comments = AetherLensComments.For(post.Id);
        var expanded = _postModalExpanded;

        var headerH = 48f * scale;
        var inputH = ComposeBarHeightPx * scale;
        var footerH = inputH + pad;
        var mw = expanded ? contentSize.X * 0.5f - pad : contentSize.X * 0.75f;
        var innerW = mw - pad * 2f;
        var bodyWrapped = WrapText(post.Body, innerW);
        var bodyLines = bodyWrapped.Split('\n').Length;
        var bodyLineH = LineH(BodyLine);
        var bodyAdvance = bodyLineH * BodyAdvance;
        float mh;
        Vector2 mMin;
        if (expanded)
        {
            mh = contentSize.Y - pad * 2f;
            mMin = new Vector2(contentPos.X + contentSize.X * 0.5f + pad * 0.5f, contentPos.Y + pad);
        }
        else
        {
            var shownCount = Math.Min(3, comments.Length);
            var commentsH = LineH(MetaLine);
            for (var i = Math.Max(0, comments.Length - shownCount); i < comments.Length; i++)
            {
                var c = comments[i];
                var cBodyWrapped = WrapText(c.Body, innerW);
                commentsH += LineH(MetaLine) + cBodyWrapped.Split('\n').Length * bodyAdvance + gap;
            }
            if (comments.Length > 3) commentsH += ExpandPx * scale;
            var naturalH = pad + headerH + gap + (bodyLines - 1) * bodyAdvance + bodyLineH + pad + gap
                           + ActionHitPx * scale + gap + commentsH + pad + footerH;
            // The compact card must actually fit its content. When the 0.75·screen cap would
            // cut it below its natural height (short screens / the phone shape), the docked
            // composer rode up into the comments area ("Write a comment..." folded into
            // "No comments yet."). Switch to the expanded layout instead: its comment list
            // scrolls in its own child, so nothing can overlap the docked input.
            if (naturalH > contentSize.Y * 0.75f)
            {
                expanded = true;
                mw = contentSize.X * 0.5f - pad;
                mh = contentSize.Y - pad * 2f;
                mMin = new Vector2(contentPos.X + contentSize.X * 0.5f + pad * 0.5f, contentPos.Y + pad);
            }
            else
            {
                mh = naturalH;
                mMin = new Vector2(contentPos.X + (contentSize.X - mw) * 0.5f, contentPos.Y + (contentSize.Y - mh) * 0.5f);
            }
            mMin = new Vector2(contentPos.X + (contentSize.X - mw) * 0.5f, contentPos.Y + (contentSize.Y - mh) * 0.5f);
        }
        var mMax = mMin + new Vector2(mw, mh);

        // Entrance: scale the painted card from 0.97 to 1 around its centre (final rect keeps the
        // layout measured above; the window rect stays at the final box).
        var sc = 0.97f + 0.03f * enterE;
        var finalMin = mMin;
        var finalMax = mMax;

        // Backdrop: the dim goes on the foreground list, clipped to the four bands AROUND the
        // card so it never covers the card itself (the app's other modal uses the same trick).
        var dimCol = ACol(new Vector4(0f, 0f, 0f, 1f), BackdropAlpha * enterAlpha);
        var screenMax = contentPos + contentSize;
        var bgDl = ImGui.GetForegroundDrawList();
        void DimBand(Vector2 a, Vector2 b)
        {
            if (b.X <= a.X || b.Y <= a.Y) return;
            bgDl.PushClipRect(a, b, true);
            bgDl.AddRectFilled(contentPos, screenMax, dimCol);
            bgDl.PopClipRect();
        }
        DimBand(contentPos, new Vector2(screenMax.X, finalMin.Y));
        DimBand(new Vector2(contentPos.X, finalMax.Y), screenMax);
        DimBand(new Vector2(contentPos.X, finalMin.Y), new Vector2(finalMin.X, finalMax.Y));
        DimBand(new Vector2(finalMax.X, finalMin.Y), new Vector2(screenMax.X, finalMax.Y));

        if (ImGui.IsMouseClicked(ImGuiMouseButton.Left) && !ImGui.IsMouseHoveringRect(finalMin, finalMax))
        {
            _openPostId = null;
            _postModalExpanded = false;
            return;
        }

        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.SetNextWindowPos(finalMin, ImGuiCond.Always);
        ImGui.SetNextWindowSize(new Vector2(mw, mh), ImGuiCond.Always);
        var modalFlags = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoSavedSettings
                         | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse
                         | ImGuiWindowFlags.NoNav;
        var (baseColors, baseVars) = TabletChrome.StyleDepth();
        var modalOpen = false;
        try
        {
            modalOpen = ImGui.Begin("##kupo-post-modal", modalFlags);
            if (MathF.Abs(sc - 1f) > 0.0005f)
            {
                var center = (finalMin + finalMax) * 0.5f;
                var half = new Vector2(mw, mh) * 0.5f * sc;
                mMin = center - half;
                mMax = center + half;
            }
            // Match the tablet's font scale inside this window so the text measured above (line
            // height, wrapped body width) is the size actually drawn here — the modal window has
            // its own font scale state and would otherwise draw with the unscaled face.
            ImGui.SetWindowFontScale(1f);
            var activeFontPx = MathF.Max(1f, ImGui.GetFontSize());
            ImGui.SetWindowFontScale(20f * (scale / 1.3f) / activeFontPx);

            uint Fade(uint c) => ((uint)(int)Math.Clamp(((c >> 24) & 0xFFu) * enterAlpha, 0f, 255f) << 24) | (c & 0x00FFFFFFu);
            var dl = ImGui.GetWindowDrawList();

            // Card surface uses the ProfileCard recipe (drop shadow, then the theme's
            // CardStyle branch — liquid / glass / otherwise opaque Surface) so the in-app
            // modal sits at the profile card's opacity. Translucent fills lifted toward
            // readable for the modal: over a busy app window, the card-level alphas
            // (liquid 0.46 / glass 0.58) wash out — the user-visible complaint
            // "too transparent in tablet mode". Phone keeps the fully opaque branch.
            dl.AddRectFilled(mMin + new Vector2(0f, 6f * scale), mMax + new Vector2(0f, 6f * scale), Fade(ACol(new Vector4(0f, 0f, 0f, 1f), 0.47f)), radius);
            var theme = TabletChrome.Theme;
            var opaqueModal = TabletPanel.NarrowLayout;
            if (theme.IsLiquid && !opaqueModal)
            {
                var surf = TabletChrome.Surface;
                dl.AddRectFilled(mMin, mMax, Fade(ACol(surf, 0.74f)), radius);
                // Subtle dark inner bottom edge and brightened refracting border (no top-left highlight).
                dl.AddRect(mMin + new Vector2(1f, 1f), mMax - new Vector2(1f, 1f), Fade(ACol(new Vector4(0f, 0f, 0f, 1f), 0.22f)), radius, ImDrawFlags.RoundCornersBottom, 1.5f * scale);
                dl.AddRect(mMin, mMax, Fade(ACol(new Vector4(1f, 1f, 1f, 1f), 0.18f)), radius, ImDrawFlags.RoundCornersAll, 1f);
            }
            else if (theme.IsGlass && !opaqueModal)
            {
                var surf = TabletChrome.Surface;
                dl.AddRectFilled(mMin, mMax, Fade(ACol(surf, 0.84f)), radius);
                dl.AddRectFilledMultiColor(mMin, mMax,
                    Fade(ACol(new Vector4(1f, 1f, 1f, 1f), 0.12f)),
                    Fade(ACol(new Vector4(1f, 1f, 1f, 1f), 0.06f)),
                    Fade(ACol(new Vector4(1f, 1f, 1f, 1f), 0f)),
                    Fade(ACol(new Vector4(1f, 1f, 1f, 1f), 0f)));
                dl.AddRect(mMin, mMax, Fade(ACol(TrackColor(), 0.5f)), radius, ImDrawFlags.RoundCornersAll, 1f);
            }
            else
            {
                dl.AddRectFilled(mMin, mMax, Fade(Col(SurfaceColor())), radius);
                dl.AddRect(mMin, mMax, Fade(ACol(TrackColor(), 0.5f)), radius, ImDrawFlags.RoundCornersAll, 1f);
            }

            // Header: avatar + author name (Text) + "· 5m ago" (Meta) on the left, X close right.
            var headerY = mMin.Y + pad + headerH * 0.5f;
            var avatarS = AvatarPx * scale;
            var ap = new Vector2(mMin.X + pad, mMin.Y + pad + (headerH - avatarS) * 0.5f);
            DrawAvatar(dl, post, AuthorOf(post), ap, avatarS, scale);
            var hx = ap.X + avatarS + gap;
            var authorName = AuthorOf(post);
            var headerNameW = ImGui.CalcTextSize(authorName).X;
            var ageText = "· " + FormatAge(post.CreatedAt) + " ago";
            var nameY = headerY - lineH * 0.5f;
            dl.AddText(new Vector2(hx, nameY), Fade(Col(TextColor())), authorName);
            dl.AddText(new Vector2(hx + headerNameW + gap, nameY), Fade(Col(MetaColor())), ageText);
            // The avatar and the "@username" are the profile links in the detail view too:
            // tapping either opens the author's profile card; the rest of the modal is not a
            // profile target.
            if (post.AuthorId.Length > 0)
            {
                ImGui.SetCursorScreenPos(ap);
                if (ImGui.InvisibleButton($"##kupo-modal-pfp-av-{post.Id}", new Vector2(avatarS, avatarS)))
                    ProfileStore.Open(post.AuthorId);
                if (ImGui.IsItemHovered())
                    ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
                ImGui.SetCursorScreenPos(new Vector2(hx, nameY));
                if (ImGui.InvisibleButton($"##kupo-modal-pfp-name-{post.Id}", new Vector2(headerNameW, lineH)))
                    ProfileStore.Open(post.AuthorId);
                if (ImGui.IsItemHovered())
                    ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            }

            var closeS = ClosePx * scale;
            var closeP = new Vector2(mMax.X - pad - closeS, mMin.Y + pad + (headerH - closeS) * 0.5f);
            var closeRectMax = closeP + new Vector2(closeS, closeS);
            var closeInside = ImGui.IsMouseHoveringRect(closeP, closeRectMax);
            if (closeInside && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            {
                _openPostId = null;
                _postModalExpanded = false;
            }
            dl.AddRectFilled(closeP, closeRectMax, Fade(Col(closeInside ? RowHoverColor() : TrackColor())), ControlRadius(scale));
            DrawX(dl, closeP, closeS, Fade(Col(TextColor())), 1.5f * scale);

            var ruleY = mMin.Y + pad + headerH + gap;
            dl.AddLine(new Vector2(mMin.X + pad, ruleY), new Vector2(mMax.X - pad, ruleY), Fade(ACol(TrackColor(), HairlineAlpha)), HairlinePx * scale);

            // Body: wrapped at the type scale (Body 0.95), full width of the inner column.
            var y = ruleY + pad;
            dl.AddText(new Vector2(mMin.X + pad, y), Fade(Col(TextColor())), bodyWrapped);
            y += (bodyLines - 1) * bodyAdvance + bodyLineH + pad;
            dl.AddLine(new Vector2(mMin.X + pad, y), new Vector2(mMax.X - pad, y), Fade(ACol(TrackColor(), HairlineAlpha)), HairlinePx * scale);
            y += gap + pad;

            // Quiet action row, matching the feed: heart+count first, then "Comments N".
            var likeCountText = post.LikeCount.ToString();
            var likeIconS = HeartPx * scale;
            var buttonH = ActionHitPx * scale;
            var likeW = likeIconS + gap + ImGui.CalcTextSize(likeCountText).X + gap * 3f;
            var likeP = new Vector2(mMin.X + pad, y);
            ImGui.SetCursorScreenPos(likeP);
            if (ImGui.InvisibleButton($"##kupo-modal-like-{post.Id}", new Vector2(likeW, buttonH)))
                ToggleLike(post);
            var likeHover = ImGui.IsItemHovered();
            if (likeHover)
                ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            var likePop = LikePopFor(post.Id, dt);
            var likeCol = post.LikedByMe ? AccentColor() : likeHover ? TextColor() : MetaColor();
            var likeIconP = new Vector2(likeP.X, likeP.Y + (buttonH - likeIconS) * 0.5f);
            DrawHeart(dl, likeIconP, likeIconS, Fade(Col(likeCol)), post.LikedByMe, likePop);
            dl.AddText(new Vector2(likeIconP.X + likeIconS + gap, likeP.Y + (buttonH - lineH) * 0.5f), Fade(Col(likeCol)), likeCountText);

            var commentText = $"Comments {post.CommentCount}";
            var commentW = ImGui.CalcTextSize(commentText).X + gap * 2f;
            var commentP = new Vector2(likeP.X + likeW + gap * 2.5f, y);
            ImGui.SetCursorScreenPos(commentP);
            var focusInput = ImGui.InvisibleButton($"##kupo-modal-comments-{post.Id}", new Vector2(commentW, buttonH));
            var commentHover = ImGui.IsItemHovered();
            if (commentHover)
                ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            dl.AddText(new Vector2(commentP.X + gap, commentP.Y + (buttonH - lineH) * 0.5f),
                Fade(Col(commentHover ? AccentColor() : MetaColor())), commentText);
            y += buttonH + gap;

            // Comments area between the action row and the docked comment input. The input is
            // anchored to the card's bottom edge HERE (draw time), and the comments clamp
            // against it — precomputed footer math drifted from the drawn font metrics and let
            // the composer fold up into "No comments yet.".
            var inputY = mMax.Y - pad - inputH;
            var footerY = inputY - gap * 0.75f; // separator line between comments and the input
            if (!expanded)
            {
                if (comments.Length == 0)
                {
                    // Only draw the empty note when it truly fits above the composer.
                    if (y + lineH <= footerY - gap)
                        dl.AddText(new Vector2(mMin.X + pad, y), Fade(Col(MetaColor())), "No comments yet.");
                }
                else
                {
                    // Only the latest 3 comments in the compact modal; Expand shows the rest.
                    var first = Math.Max(0, comments.Length - 3);
                    for (var i = first; i < comments.Length; i++)
                    {
                        var c = comments[i];
                        var cBodyWrapped = WrapText(c.Body, innerW);
                        var cLines = cBodyWrapped.Split('\n').Length;
                        if (y + LineH(MetaLine) + cLines * bodyAdvance > footerY - gap) break;
                        dl.AddText(new Vector2(mMin.X + pad, y), Fade(Col(MetaColor())), c.Author);
                        dl.AddText(new Vector2(mMin.X + pad, y + LineH(MetaLine)), Fade(Col(TextColor())), cBodyWrapped);
                        y += LineH(MetaLine) + cLines * bodyAdvance + gap;
                    }
                    if (comments.Length > 3)
                    {
                        var expandLabel = "Expand";
                        var expandLabelW = ImGui.CalcTextSize(expandLabel).X;
                        var expandH = ExpandPx * scale;
                        var chev = ImGui.CalcTextSize("v").X;
                        var expandW = gap + expandLabelW + gap + chev + gap;
                        var expY = MathF.Min(y, MathF.Max(mMin.Y + pad, footerY - gap - expandH));
                        var expP = new Vector2(mMin.X + pad, expY);
                        ImGui.SetCursorScreenPos(expP);
                        if (ImGui.InvisibleButton($"##kupo-modal-expand-{post.Id}", new Vector2(expandW, expandH)))
                            _postModalExpanded = true;
                        var expHover = ImGui.IsItemHovered();
                        if (expHover)
                            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
                        var expCol = Fade(Col(expHover ? TextColor() : MetaColor()));
                        dl.AddText(new Vector2(expP.X + gap, expP.Y + (expandH - lineH) * 0.5f), expCol, expandLabel);
                        dl.AddText(new Vector2(expP.X + gap + expandLabelW + gap, expP.Y + (expandH - lineH) * 0.5f), expCol, "v");
                    }
                }
            }
            else
            {
                // Expanded: the post stays at the top, comments scroll below it.
                var listH = MathF.Max(U(scale) * 2f, footerY - gap - y);
                ImGui.SetCursorScreenPos(new Vector2(mMin.X + pad, y));
                ImGui.PushStyleColor(ImGuiCol.ChildBg, TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Surface, 0f)));
                ImGui.BeginChild($"##kupo-modal-comments-list-{post.Id}", new Vector2(innerW, listH), false, ImGuiWindowFlags.None);
                if (comments.Length == 0)
                {
                    ImGui.PushStyleColor(ImGuiCol.Text, Fade(Col(MetaColor())));
                    ImGui.TextUnformatted("No comments yet.");
                    ImGui.PopStyleColor();
                }
                else
                {
                    foreach (var c in comments)
                    {
                        ImGui.PushStyleColor(ImGuiCol.Text, Fade(Col(MetaColor())));
                        ImGui.TextUnformatted(c.Author);
                        ImGui.PopStyleColor();
                        ImGui.PushStyleColor(ImGuiCol.Text, Fade(Col(TextColor())));
                        ImGui.TextWrapped(c.Body);
                        ImGui.PopStyleColor();
                        ImGui.Dummy(new Vector2(0f, gap));
                    }
                }
                ImGui.EndChild();
                ImGui.PopStyleColor();
            }

            // Docked comment input at the modal bottom (inputY/footerY computed above at draw
            // time), spanning the inner width, with a "Post" pill at its right end. Enter posts
            // the comment.
            var sendW = MathF.Max(44f * scale, ImGui.CalcTextSize("Post").X + gap * 2f);
            var inputW = innerW - sendW - gap;
            ImGui.SetCursorScreenPos(new Vector2(mMin.X + pad, inputY));
            ImGui.SetNextItemWidth(inputW);
            ImGui.PushStyleColor(ImGuiCol.FrameBg, Fade(ACol(TrackColor(), 0.55f)));
            ImGui.PushStyleColor(ImGuiCol.Text, Fade(Col(TextColor())));
            if (focusInput) ImGui.SetKeyboardFocusHere();
            var submitted = ImGui.InputTextWithHint("##kupo-modal-comment", "Write a comment...", ref _draft, 500, ImGuiInputTextFlags.EnterReturnsTrue);
            ImGui.PopStyleColor(2);
            if (submitted)
                SubmitComment(post.Id);
            if (submitted) ImGui.SetKeyboardFocusHere(-1);

            var canPost = !string.IsNullOrWhiteSpace(_draft);
            var pillP = new Vector2(mMin.X + pad + inputW + gap, inputY);
            ImGui.SetCursorScreenPos(pillP);
            var clickedPost = ImGui.InvisibleButton($"##kupo-modal-send-{post.Id}", new Vector2(sendW, inputH));
            var postHover = ImGui.IsItemHovered();
            if (postHover)
                ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            var pillH = inputH;
            var pillR = PillRadius(pillH);
            dl.AddRectFilled(pillP, pillP + new Vector2(sendW, pillH), Fade(Col(canPost ? AccentColor() : TrackColor())), pillR);
            var postLabelW = ImGui.CalcTextSize("Post").X;
            dl.AddText(new Vector2(pillP.X + (sendW - postLabelW) * 0.5f, pillP.Y + (pillH - lineH) * 0.5f),
                Fade(Col(canPost ? TextColor() : MetaColor())), "Post");
            if (clickedPost && canPost)
                SubmitComment(post.Id);

            // Hairline separating comments from the docked footer.
            dl.AddLine(new Vector2(mMin.X + pad, footerY), new Vector2(mMax.X - pad, footerY), Fade(ACol(TrackColor(), HairlineAlpha)), HairlinePx * scale);
        }
        finally
        {
            if (modalOpen)
                ImGui.End();
            ImGui.PopStyleVar();
        }
        TabletChrome.RestoreStyleDepth(baseColors, baseVars, "KupoScreen.Modal");
    }

    /// <summary>Posts the modal's comment draft on a post: queued for the desktop app and shown
    /// optimistically; the count bumps once (KupoFeed.BumpComment updates the shared feed arrays,
    /// which already hold this same post instance, so it must not be incremented again here).</summary>
    private void SubmitComment(string postId)
    {
        var body = _draft.Trim();
        if (body.Length == 0) return;
        _draft = string.Empty;
        AetherLensComments.AddPending(postId, body);
        AetherLensComments.AddLocal(postId, "You", body);
        KupoFeed.BumpComment(postId);
    }

    // =====================================================================================
    // Image/text helpers
    // =====================================================================================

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
