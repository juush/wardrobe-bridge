using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Plugin.Services;
using System.Numerics;

namespace WardrobeBridge.Ui;

/// <summary>
/// In-tablet profile card for a user tapped in Kupo! / AetherLens (pfp or author name).
/// Mirrors the Wardrobe app's ProfileCardModal layout: centred header (big avatar, display name,
/// @username, lower-case tags), About and Store sections separated by rules, and a Close footer —
/// drawn in ImGui with the tablet's shell theme (or the app's custom theme).
/// </summary>
internal sealed class ProfileCard
{
    private readonly ITextureProvider _textures;
    private readonly IPluginLog _log;
    private readonly System.Net.Http.HttpClient _http = WardrobeBridge.Security.RemoteFetch.NewClient(TimeSpan.FromSeconds(15));
    private readonly Dictionary<string, ISharedImmediateTexture?> _avatarCache = new(StringComparer.Ordinal);
    private readonly HashSet<string> _failedAvatars = new(StringComparer.Ordinal);

    public ProfileCard(ITextureProvider textures, IPluginLog log)
    {
        _textures = textures;
        _log = log;
    }

    private ISharedImmediateTexture? AvatarFor(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (_avatarCache.TryGetValue(url, out var cached)) return cached;
        if (_failedAvatars.Contains(url)) return null;
        _avatarCache[url] = null;
        try
        {
            var dir = Path.Combine(Path.GetTempPath(), "wardrobe-profiles");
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
            _log.Debug(e, "[Profile] could not load avatar");
            return null;
        }
    }

    /// <summary>Draws the profile card over the tablet screen. Call after the app screen is drawn.</summary>
    public void Draw(Vector2 screenPos, Vector2 screenSize, float scale)
    {
        var openId = ProfileStore.OpenId;
        if (openId is null) return;

        var profile = ProfileStore.For(openId);
        // Use the tablet shell palette (or the app's custom theme), not whatever per-app palette
        // the screen underneath used (Penumbra/AetherLens are much darker).
        var previousTheme = TabletChrome.Theme;
        TabletChrome.SetTheme(AppTheme.Custom ?? AppTheme.Wardrobe);
        try
        {
            var cardW = screenSize.X * 0.62f;
            var cardH = screenSize.Y * 0.86f;
            var cardMin = new Vector2(screenPos.X + (screenSize.X - cardW) * 0.5f, screenPos.Y + (screenSize.Y - cardH) * 0.5f);
            var cardMax = cardMin + new Vector2(cardW, cardH);

            // Click outside the card (on the dimmed area) closes it, like the app's backdrop.
            // Checked before the card window is begun so clicks inside it never reach this.
            var mouse = ImGui.GetMousePos();
            var insideCard = mouse.X >= cardMin.X && mouse.X <= cardMax.X && mouse.Y >= cardMin.Y && mouse.Y <= cardMax.Y;
            if (!insideCard && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            {
                ProfileStore.Close();
                return;
            }

            // Dim the rest of the screen behind the card. The foreground list renders above every
            // window, so the dim goes there — clipped to the four bands AROUND the card so it
            // never covers the card itself.
            var dl = ImGui.GetForegroundDrawList();
            var screenMax = screenPos + screenSize;
            dl.PushClipRect(screenPos, new Vector2(screenMax.X, cardMin.Y));
            dl.AddRectFilled(screenPos, screenMax, 0xB0000000u);
            dl.PopClipRect();
            dl.PushClipRect(new Vector2(screenPos.X, cardMax.Y), screenMax);
            dl.AddRectFilled(screenPos, screenMax, 0xB0000000u);
            dl.PopClipRect();
            dl.PushClipRect(new Vector2(screenPos.X, cardMin.Y), new Vector2(cardMin.X, cardMax.Y));
            dl.AddRectFilled(screenPos, screenMax, 0xB0000000u);
            dl.PopClipRect();
            dl.PushClipRect(new Vector2(cardMax.X, cardMin.Y), new Vector2(screenMax.X, cardMax.Y));
            dl.AddRectFilled(screenPos, screenMax, 0xB0000000u);
            dl.PopClipRect();

            DrawCard(screenPos, screenSize, scale, cardMin, cardW, cardH, profile);
        }
        finally
        {
            TabletChrome.SetTheme(previousTheme);
        }
    }

    private void DrawCard(Vector2 screenPos, Vector2 screenSize, float scale, Vector2 cardMin, float cardW, float cardH, TabletProfile? profile)
    {
        var pad = 22f * scale;

        // Own window so its widgets/scroll receive the mouse above the app windows.
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.SetNextWindowPos(cardMin, ImGuiCond.Always);
        ImGui.SetNextWindowSize(new Vector2(cardW, cardH), ImGuiCond.Always);
        ImGui.PushStyleColor(ImGuiCol.ChildBg, TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Surface, 0f)));
        ImGui.PushStyleColor(ImGuiCol.WindowBg, TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Surface, 0f)));
        ImGui.PushStyleColor(ImGuiCol.Border, TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Surface, 0f)));
        ImGui.PushStyleColor(ImGuiCol.ScrollbarBg, TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Surface, 0f)));
        ImGui.PushStyleColor(ImGuiCol.ScrollbarGrab, ImGui.ColorConvertFloat4ToU32(TabletChrome.Track));
        var (baseColors, baseVars) = TabletChrome.StyleDepth();
        var cardOpen = false;
        try
        {
            cardOpen = ImGui.Begin("##profile-card", ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoSavedSettings
                                     | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
            var wdl = ImGui.GetWindowDrawList();
            var cardMax = cardMin + new Vector2(cardW, cardH);
            var radius = 16f * scale;

            // Shadow + card surface + secondary border (app: bg-primary, border-secondary/50, rounded-2xl).
            // With the theme's glass card style the card becomes a translucent pane; the liquid
            // style adds the refractive sheen + rim highlights from the app's CSS.
            var theme = TabletChrome.Theme;
            wdl.AddRectFilled(cardMin + new Vector2(0f, 6f * scale), cardMax + new Vector2(0f, 6f * scale), 0x77000000u, radius);
            if (theme.IsLiquid)
            {
                var surf = theme.Surface;
                wdl.AddRectFilled(cardMin, cardMax, ImGui.ColorConvertFloat4ToU32(new Vector4(surf.X, surf.Y, surf.Z, 0.46f)), radius);
                // Subtle dark inner bottom edge and brightened refracting border (no top-left highlight).
                wdl.AddRect(cardMin + new Vector2(1f, 1f), cardMax - new Vector2(1f, 1f), ImGui.ColorConvertFloat4ToU32(new Vector4(0f, 0f, 0f, 0.22f)), radius, ImDrawFlags.RoundCornersBottom, 1.5f * scale);
                wdl.AddRect(cardMin, cardMax, ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 1f, 0.18f)), radius, ImDrawFlags.RoundCornersAll, 1f);
            }
            else if (theme.IsGlass)
            {
                var surf = theme.Surface;
                wdl.AddRectFilled(cardMin, cardMax, ImGui.ColorConvertFloat4ToU32(new Vector4(surf.X, surf.Y, surf.Z, 0.58f)), radius);
                wdl.AddRectFilledMultiColor(cardMin, cardMax,
                    ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 1f, 0.12f)),
                    ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 1f, 0.06f)),
                    ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 1f, 0f)),
                    ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 1f, 0f)));
                wdl.AddRect(cardMin, cardMax, ImGui.ColorConvertFloat4ToU32(new Vector4(TabletChrome.Track.X, TabletChrome.Track.Y, TabletChrome.Track.Z, 0.5f)), radius, ImDrawFlags.RoundCornersAll, 1f);
            }
            else
            {
                wdl.AddRectFilled(cardMin, cardMax, ImGui.ColorConvertFloat4ToU32(TabletChrome.Surface), radius);
                wdl.AddRect(cardMin, cardMax, ImGui.ColorConvertFloat4ToU32(new Vector4(TabletChrome.Track.X, TabletChrome.Track.Y, TabletChrome.Track.Z, 0.5f)), radius, ImDrawFlags.RoundCornersAll, 1f);
            }

            // Match the tablet's text scale.
            ImGui.SetWindowFontScale(1f);
            var activeFontPx = MathF.Max(1f, ImGui.GetFontSize());
            var baseFs = (20f * (scale / 1.3f)) / activeFontPx;
            ImGui.SetWindowFontScale(baseFs);
            var lineH = ImGui.GetTextLineHeight();

            var closeCol = TabletChrome.GuiColor(TabletChrome.Muted);

            // Close X (top-right, absolute like the app's header button).
            var closeS = 26f * scale;
            var closeP = new Vector2(cardMax.X - 14f * scale - closeS, cardMin.Y + 14f * scale);
            var closeRect = new Vector2(closeS, closeS);
            var closeHover = ImGui.IsMouseHoveringRect(closeP, closeP + closeRect);
            if (closeHover && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            {
                ProfileStore.Close();
                return;
            }
            if (closeHover) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            wdl.AddRectFilled(closeP, closeP + closeRect, ImGui.ColorConvertFloat4ToU32(closeHover ? TabletChrome.RowHover : new Vector4(TabletChrome.Surface.X, TabletChrome.Surface.Y, TabletChrome.Surface.Z, 0.8f)), 8f * scale);
            wdl.AddRect(closeP, closeP + closeRect, ImGui.ColorConvertFloat4ToU32(new Vector4(TabletChrome.Track.X, TabletChrome.Track.Y, TabletChrome.Track.Z, 0.6f)), 8f * scale, ImDrawFlags.RoundCornersAll, 1f);
            var cx = closeP.X + closeS * 0.5f;
            var cy = closeP.Y + closeS * 0.5f;
            var xr = 5f * scale;
            var xCol = closeHover ? TabletChrome.GuiColor(TabletChrome.Text) : closeCol;
            wdl.AddLine(new Vector2(cx - xr, cy - xr), new Vector2(cx + xr, cy + xr), xCol, 1.5f * scale);
            wdl.AddLine(new Vector2(cx - xr, cy + xr), new Vector2(cx + xr, cy - xr), xCol, 1.5f * scale);

            if (profile is null)
            {
                var loadText = "Loading profile…";
                var loadY = cardMin.Y + (cardH - lineH) * 0.5f;
                wdl.AddText(new Vector2(cardMin.X + (cardW - ImGui.CalcTextSize(loadText).X) * 0.5f, loadY), TabletChrome.GuiColor(TabletChrome.Muted), loadText);
                return;
            }

            // ---------------- Layout blocks (from the app, or the built-in default) ----------------
            // The app sends the card's ordered block list (lib/tablet-profile-card.ts) so layout
            // changes there reach the tablet without a plugin update. Blocks before the first
            // divider form the fixed header; the rest scroll in the body.
            var contentX = cardMin.X + pad;
            var contentW = cardW - pad * 2f;
            var blocks = profile.CardLayout.Length > 0 ? profile.CardLayout : DefaultLayout(profile);
            var firstDiv = Array.FindIndex(blocks, b => b.Kind == "divider");
            var headerCount = firstDiv < 0 ? blocks.Length : firstDiv;
            var y = cardMin.Y + pad;
            var avatarS = 80f * scale;

            void BlockAvatar()
            {
                var avatarX = cardMin.X + (cardW - avatarS) * 0.5f;
                var avTex = AvatarFor(profile.AvatarUrl)?.GetWrapOrDefault();
                var avatarCentre = new Vector2(avatarX + avatarS * 0.5f, y + avatarS * 0.5f);
                if (avTex is not null && avTex.Width > 0 && avTex.Height > 0)
                {
                    var aspect = (float)avTex.Width / avTex.Height;
                    var u0 = 0f;
                    var u1 = 1f;
                    var v0 = 0f;
                    var v1 = 1f;
                    if (aspect > 1f) { u0 = (1f - 1f / aspect) * 0.5f; u1 = 1f - u0; }
                    else if (aspect < 1f) { v0 = (1f - aspect) * 0.5f; v1 = 1f - v0; }
                    wdl.AddImageRounded(avTex.Handle, new Vector2(avatarX, y), new Vector2(avatarX + avatarS, y + avatarS),
                        new Vector2(u0, v0), new Vector2(u1, v1), 0xFFFFFFFFu, avatarS * 0.5f);
                    wdl.AddCircle(avatarCentre, avatarS * 0.5f, ImGui.ColorConvertFloat4ToU32(new Vector4(TabletChrome.Accent.X, TabletChrome.Accent.Y, TabletChrome.Accent.Z, 0.40f)), 0, 1f);
                }
                else
                {
                    wdl.AddCircleFilled(avatarCentre, avatarS * 0.5f, ImGui.ColorConvertFloat4ToU32(new Vector4(TabletChrome.Accent.X, TabletChrome.Accent.Y, TabletChrome.Accent.Z, 0.15f)));
                    wdl.AddCircle(avatarCentre, avatarS * 0.5f, ImGui.ColorConvertFloat4ToU32(new Vector4(TabletChrome.Accent.X, TabletChrome.Accent.Y, TabletChrome.Accent.Z, 0.40f)), 0, 1f);
                    ImGui.SetWindowFontScale(baseFs * 1.5f);
                    var letter = string.IsNullOrEmpty(profile.DisplayName) ? "?" : profile.DisplayName[..1].ToUpperInvariant();
                    var lw = ImGui.CalcTextSize(letter).X;
                    var lh = ImGui.GetTextLineHeight();
                    wdl.AddText(new Vector2(avatarCentre.X - lw * 0.5f, avatarCentre.Y - lh * 0.5f), TabletChrome.GuiColor(TabletChrome.Text), letter);
                    ImGui.SetWindowFontScale(baseFs);
                    lineH = ImGui.GetTextLineHeight();
                }
                y += avatarS + 10f * scale;
            }

            void BlockName(bool showFollow)
            {
                ImGui.SetWindowFontScale(baseFs * 1.35f);
                var nameLineH = ImGui.GetTextLineHeight();
                var displayName = string.IsNullOrWhiteSpace(profile.DisplayName) ? profile.Username : profile.DisplayName;
                var nameSize = ImGui.CalcTextSize(displayName);
                // Measure the Follow button at its own (smaller) font scale.
                ImGui.SetWindowFontScale(baseFs * 0.85f);
                var followLabelText = profile.Following ? "Following" : "Follow";
                var followLabelSize = ImGui.CalcTextSize(followLabelText);
                var canFollow = showFollow && profile.CanFollow;
                var followBtnW = canFollow ? followLabelSize.X + 16f * scale : 0f;
                var followBtnH = 18f * scale;
                var followGap = canFollow ? 8f * scale : 0f;
                // Centre the name + button pair as one group.
                var groupW = nameSize.X + followGap + followBtnW;
                var nameX = cardMin.X + (cardW - groupW) * 0.5f;
                var followX = nameX + nameSize.X + followGap;
                var followY = y + (nameLineH - followBtnH) * 0.5f;
                // Draw the name at its big scale first.
                ImGui.SetWindowFontScale(baseFs * 1.35f);
                wdl.AddText(new Vector2(nameX, y), TabletChrome.GuiColor(TabletChrome.Text), displayName);
                if (canFollow)
                {
                    ImGui.SetWindowFontScale(baseFs * 0.85f);
                    var fp = new Vector2(followX, followY);
                    var fHover = ImGui.IsMouseHoveringRect(fp, fp + new Vector2(followBtnW, followBtnH));
                    if (fHover && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
                        ProfileStore.ToggleFollow(profile.Id);
                    if (fHover) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
                    var fRadius = 6f * scale;
                    var accent = TabletChrome.Accent;
                    if (profile.Following)
                    {
                        wdl.AddRectFilled(fp, fp + new Vector2(followBtnW, followBtnH), ImGui.ColorConvertFloat4ToU32(fHover ? TabletChrome.RowHover : new Vector4(TabletChrome.Body.X, TabletChrome.Body.Y, TabletChrome.Body.Z, 0.5f)), fRadius);
                        wdl.AddRect(fp, fp + new Vector2(followBtnW, followBtnH), ImGui.ColorConvertFloat4ToU32(new Vector4(TabletChrome.Track.X, TabletChrome.Track.Y, TabletChrome.Track.Z, 0.8f)), fRadius, ImDrawFlags.RoundCornersAll, 1f);
                    }
                    else
                    {
                        // Follow: accent fill with a soft glow (app: bg-accent/40 + shadow glow).
                        for (var g = 2; g >= 1; g--)
                        {
                            var sp = g * 1.5f * scale;
                            wdl.AddRect(fp - new Vector2(sp), fp + new Vector2(followBtnW + sp, followBtnH + sp), ImGui.ColorConvertFloat4ToU32(new Vector4(accent.X, accent.Y, accent.Z, 0.08f * (3 - g))), fRadius + sp, ImDrawFlags.RoundCornersAll, 1f);
                        }
                        wdl.AddRectFilled(fp, fp + new Vector2(followBtnW, followBtnH), ImGui.ColorConvertFloat4ToU32(new Vector4(accent.X, accent.Y, accent.Z, fHover ? 0.60f : 0.40f)), fRadius);
                        wdl.AddRect(fp, fp + new Vector2(followBtnW, followBtnH), ImGui.ColorConvertFloat4ToU32(accent), fRadius, ImDrawFlags.RoundCornersAll, 1f);
                    }
                    wdl.AddText(new Vector2(fp.X + (followBtnW - followLabelSize.X) * 0.5f, fp.Y + (followBtnH - lineH * 0.85f) * 0.5f), TabletChrome.GuiColor(TabletChrome.Text), followLabelText);
                }
                ImGui.SetWindowFontScale(baseFs);
                y += nameLineH + 2f * scale;
            }

            void BlockUsername()
            {
                if (string.IsNullOrWhiteSpace(profile.Username)) return;
                var handle = "@" + profile.Username;
                var hw = ImGui.CalcTextSize(handle).X;
                wdl.AddText(new Vector2(cardMin.X + (cardW - hw) * 0.5f, y), TabletChrome.GuiColor(TabletChrome.Muted), handle);
                y += lineH + 6f * scale;
            }

            void BlockCounts()
            {
                // Follower / following counts (app: "N followers · N following").
                if (profile.Followers > 0 || profile.FollowingCount > 0)
                {
                    var countLine = $"{profile.Followers} followers  \u00b7  {profile.FollowingCount} following";
                    var cw = ImGui.CalcTextSize(countLine).X;
                    wdl.AddText(new Vector2(cardMin.X + (cardW - cw) * 0.5f, y), TabletChrome.GuiColor(TabletChrome.Muted), countLine);
                    y += lineH + 4f * scale;
                }
            }

            void BlockTags()
            {
                // Lower-case tags come from the database (profiles.tags); founder is pastel pink with a
                // glow, tester gets the emerald glow, like the app.
                var tags = profile.Tags is { Length: > 0 }
                    ? profile.Tags.Select(t => t.ToLowerInvariant()).Where(t => t.Length > 0).ToList()
                    : new List<string>();
                if (tags.Count == 0)
                {
                    if (profile.IsCreator) tags.Add("creator");
                    if (profile.Tester) tags.Add("tester");
                    if (profile.IsFounder) tags.Add("founder");
                }
                if (tags.Count == 0) return;
                // A little breathing room above and below the tag row (it looked cramped under the counts).
                y += 5f * scale;
                var gap = 6f * scale;
                var tagH = 22f * scale;
                // Wrap tags into centred rows within the card width: a peer with several tags
                // would otherwise push the row wider than the card. Cap at 3 rows; anything
                // beyond is dropped (the tags stay visible on the user's app profile).
                var rows = new List<List<(string Tag, float W)>> { new() };
                var rowW = 0f;
                const int maxRows = 3;
                foreach (var t in tags)
                {
                    var tw = ImGui.CalcTextSize(t).X + 18f * scale;
                    var cur = rows[^1];
                    if (cur.Count > 0 && rowW + gap + tw > contentW && rows.Count < maxRows)
                    {
                        cur = new List<(string, float)>();
                        rows.Add(cur);
                        rowW = 0f;
                    }
                    if (cur.Count > 0) rowW += gap;
                    cur.Add((t, tw));
                    rowW += tw;
                }
                foreach (var row in rows)
                {
                    if (row.Count == 0) continue;
                    var total = row.Sum(r => r.W) + gap * (row.Count - 1);
                    var tx = cardMin.X + (cardW - total) * 0.5f;
                    foreach (var (t, tw) in row)
                    {
                        var tMin = new Vector2(tx, y);
                        var tMax = new Vector2(tx + tw, y + tagH);
                        Vector4 border, fill, text;
                    if (t == "founder")
                    {
                        // Community-tag palette derived from the theme accents (no raw hues):
                        // AetherLens' warm pink for founder, Penumbra's violet for staff, the
                        // shared emerald Green for tester. Alpha stays per-tag so each reads as
                        // a soft tinted chip with a matching glow.
                        var c = AppTheme.AetherLens.Accent;
                        border = TabletChrome.WithAlpha(c, 0.7f);
                        fill = TabletChrome.WithAlpha(c, 0.18f);
                        text = TabletChrome.WithAlpha(TabletChrome.Text, 1f);
                        for (var g = 4; g >= 1; g--)
                        {
                            var sp = g * 1.5f * scale;
                            wdl.AddRect(tMin - new Vector2(sp), tMax + new Vector2(sp), ImGui.ColorConvertFloat4ToU32(TabletChrome.WithAlpha(c, 0.09f * (5 - g))),
                                11f * scale + sp, ImDrawFlags.RoundCornersAll, 1.5f * scale);
                        }
                    }
                    else if (t == "staff")
                    {
                        var c = AppTheme.Penumbra.Accent;
                        border = TabletChrome.WithAlpha(c, 0.7f);
                        fill = TabletChrome.WithAlpha(c, 0.18f);
                        text = TabletChrome.WithAlpha(TabletChrome.Text, 1f);
                        for (var g = 4; g >= 1; g--)
                        {
                            var sp = g * 1.5f * scale;
                            wdl.AddRect(tMin - new Vector2(sp), tMax + new Vector2(sp), ImGui.ColorConvertFloat4ToU32(TabletChrome.WithAlpha(c, 0.09f * (5 - g))),
                                11f * scale + sp, ImDrawFlags.RoundCornersAll, 1.5f * scale);
                        }
                    }
                    else if (t == "creator")
                    {
                        border = TabletChrome.WithAlpha(TabletChrome.Accent, 0.6f);
                        fill = TabletChrome.WithAlpha(TabletChrome.Accent, 0.15f);
                        text = TabletChrome.Text;
                    }
                    else // tester: emerald with a soft glow
                    {
                        var c = TabletChrome.Green;
                        border = TabletChrome.WithAlpha(c, 0.5f);
                        fill = TabletChrome.WithAlpha(c, 0.12f);
                        text = TabletChrome.WithAlpha(TabletChrome.Text, 1f);
                        for (var g = 4; g >= 1; g--)
                        {
                            var sp = g * 1.5f * scale;
                            wdl.AddRect(tMin - new Vector2(sp), tMax + new Vector2(sp), ImGui.ColorConvertFloat4ToU32(TabletChrome.WithAlpha(c, 0.08f * (5 - g))),
                                11f * scale + sp, ImDrawFlags.RoundCornersAll, 1.5f * scale);
                        }
                    }
                    wdl.AddRectFilled(tMin, tMax, ImGui.ColorConvertFloat4ToU32(fill), 11f * scale);
                    wdl.AddRect(tMin, tMax, ImGui.ColorConvertFloat4ToU32(border), 11f * scale, ImDrawFlags.RoundCornersAll, 1f);
                    wdl.AddText(new Vector2(tx + 9f * scale, y + (tagH - lineH) * 0.5f), ImGui.ColorConvertFloat4ToU32(text), t);
                    tx += tw + gap;
                }
                    // The next row starts one tag height down (+ the row gap).
                    y += tagH + gap;
                }
                y += 13f * scale - gap;
            }

            for (var bi = 0; bi < headerCount; bi++)
            {
                var b = blocks[bi];
                switch (b.Kind)
                {
                    case "avatar": BlockAvatar(); break;
                    case "name": BlockName(b.Follow); break;
                    case "username": BlockUsername(); break;
                    case "tags": BlockTags(); break;
                    case "counts": BlockCounts(); break;
                }
            }

            // Header border-b (app: border-secondary/50) — drawn at the first divider, if the
            // layout has one (it always ends the header when present).
            y = MathF.Min(y, cardMax.Y - 54f * scale);
            wdl.AddLine(new Vector2(cardMin.X, y), new Vector2(cardMax.X, y), ImGui.ColorConvertFloat4ToU32(new Vector4(TabletChrome.Track.X, TabletChrome.Track.Y, TabletChrome.Track.Z, 0.5f)), 1f);
            var bodyTop = y + 1f;

            // ---------------- Body (scrollable): the remaining blocks ----------------
            var footerH = 46f * scale;
            var bodyH = MathF.Max(20f, cardMax.Y - footerH - bodyTop);
            ImGui.SetCursorScreenPos(new Vector2(contentX, bodyTop));
            var bodyOpen = ImGui.BeginChild("##profile-card-body", new Vector2(contentW, bodyH), false, ImGuiWindowFlags.None);
            try
            {
                ImGui.SetWindowFontScale(baseFs);
                // Section heading: small, uppercase, muted, centred (app: text-xs uppercase tracking-widest).
                void Heading(string text)
                {
                    ImGui.SetWindowFontScale(baseFs * 0.8f);
                    var w = ImGui.CalcTextSize(text).X;
                    var cur = ImGui.GetCursorScreenPos();
                    ImGui.GetWindowDrawList().AddText(new Vector2(cur.X + (contentW - w) * 0.5f, cur.Y), ImGui.ColorConvertFloat4ToU32(TabletChrome.Muted), text);
                    ImGui.Dummy(new Vector2(0f, ImGui.GetTextLineHeight() + 6f * scale));
                    ImGui.SetWindowFontScale(baseFs);
                }

                void Centred(string text, Vector4 col)
                {
                    CentredWrapped(ImGui.GetWindowDrawList(), text, contentX, contentW, col);
                }

                var bodyStart = firstDiv < 0 ? headerCount : firstDiv + 1;
                for (var bi = bodyStart; bi < blocks.Length; bi++)
                {
                    var b = blocks[bi];
                    switch (b.Kind)
                    {
                        case "divider":
                            ImGui.Dummy(new Vector2(0f, 10f * scale));
                            ImGui.GetWindowDrawList().AddLine(new Vector2(ImGui.GetCursorScreenPos().X, ImGui.GetCursorScreenPos().Y),
                                new Vector2(ImGui.GetCursorScreenPos().X + contentW, ImGui.GetCursorScreenPos().Y),
                                ImGui.ColorConvertFloat4ToU32(new Vector4(TabletChrome.Track.X, TabletChrome.Track.Y, TabletChrome.Track.Z, 0.4f)), 1f);
                            ImGui.Dummy(new Vector2(0f, 10f * scale));
                            break;
                        case "joined":
                            if (profile.JoinedAt is { } joined)
                            {
                                ImGui.Dummy(new Vector2(0f, 4f * scale));
                                Centred($"Joined {joined.ToLocalTime():MMM yyyy}", TabletChrome.Muted);
                            }
                            break;
                        case "section":
                            Heading(b.Heading.ToUpperInvariant());
                            var main = profile.FieldValue(b.Field);
                            if (!string.IsNullOrWhiteSpace(main))
                            {
                                if (b.Emphasise) ImGui.SetWindowFontScale(baseFs * 1.1f);
                                Centred(main, TabletChrome.Text);
                                if (b.Emphasise) ImGui.SetWindowFontScale(baseFs);
                            }
                            else if (!string.IsNullOrEmpty(b.Empty))
                            {
                                Centred(b.Empty, TabletChrome.Muted);
                            }
                            if (!string.IsNullOrEmpty(b.DetailField))
                            {
                                var detail = profile.FieldValue(b.DetailField);
                                if (!string.IsNullOrWhiteSpace(detail))
                                    Centred(detail, new Vector4(TabletChrome.Text.X, TabletChrome.Text.Y, TabletChrome.Text.Z, 0.85f));
                                else if (!string.IsNullOrEmpty(b.EmptyDetail))
                                    Centred(b.EmptyDetail, TabletChrome.Muted);
                            }
                            break;
                    }
                }
                ImGui.Dummy(new Vector2(0f, 8f * scale));
            }
            finally
            {
                if (bodyOpen)
                    ImGui.EndChild();
            }

            // ---------------- Footer (border-t + centred Close button) ----------------
            var footerTop = cardMax.Y - footerH;
            wdl.AddLine(new Vector2(cardMin.X, footerTop), new Vector2(cardMax.X, footerTop), ImGui.ColorConvertFloat4ToU32(new Vector4(TabletChrome.Track.X, TabletChrome.Track.Y, TabletChrome.Track.Z, 0.5f)), 1f);
            var closeLabel = "Close";
            var btnW = ImGui.CalcTextSize(closeLabel).X + 44f * scale;
            var btnH = 30f * scale;
            var btnP = new Vector2(cardMin.X + (cardW - btnW) * 0.5f, footerTop + (footerH - btnH) * 0.5f);
            var btnHover = ImGui.IsMouseHoveringRect(btnP, btnP + new Vector2(btnW, btnH));
            if (btnHover && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            {
                ProfileStore.Close();
                return;
            }
            if (btnHover) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            wdl.AddRectFilled(btnP, btnP + new Vector2(btnW, btnH), ImGui.ColorConvertFloat4ToU32(btnHover ? TabletChrome.RowHover : TabletChrome.Track), 8f * scale);
            wdl.AddRect(btnP, btnP + new Vector2(btnW, btnH), TabletChrome.GuiColor(TabletChrome.Track), 8f * scale, ImDrawFlags.RoundCornersAll, 1f);
            wdl.AddText(new Vector2(btnP.X + (btnW - ImGui.CalcTextSize(closeLabel).X) * 0.5f, btnP.Y + (btnH - lineH) * 0.5f), TabletChrome.GuiColor(TabletChrome.Text), closeLabel);
        }
        finally
        {
            if (cardOpen)
                ImGui.End();
            ImGui.PopStyleColor(5);
            ImGui.PopStyleVar();
        }
        TabletChrome.RestoreStyleDepth(baseColors, baseVars, "ProfileCard");
    }

    /// <summary>The card's built-in layout, used as a fallback when an older app doesn't send
    /// `card_layout` blocks (mirrors lib/tablet-profile-card.ts).</summary>
    private static ProfileCardBlock[] DefaultLayout(TabletProfile profile)
    {
        var blocks = new List<ProfileCardBlock>
        {
            new() { Kind = "avatar" },
            new() { Kind = "name", Follow = true },
        };
        if (!string.IsNullOrWhiteSpace(profile.Username)) blocks.Add(new ProfileCardBlock { Kind = "username" });
        blocks.Add(new ProfileCardBlock { Kind = "tags" });
        blocks.Add(new ProfileCardBlock { Kind = "counts" });
        blocks.Add(new ProfileCardBlock { Kind = "divider" });
        blocks.Add(new ProfileCardBlock { Kind = "section", Heading = "About", Field = "bio", Empty = "No bio yet." });
        if (profile.JoinedAt is not null) blocks.Add(new ProfileCardBlock { Kind = "joined" });
        if (profile.IsCreator || !string.IsNullOrWhiteSpace(profile.StoreName))
        {
            blocks.Add(new ProfileCardBlock { Kind = "divider" });
            blocks.Add(new ProfileCardBlock
            {
                Kind = "section",
                Heading = "Store",
                Field = "store_name",
                DetailField = "store_description",
                EmptyDetail = profile.IsCreator ? "No creator description yet." : "",
                Emphasise = true,
            });
        }
        return blocks.ToArray();
    }

    /// <summary>Draws wrapped text centred horizontally inside the body child at the current cursor Y.</summary>
    private static void CentredWrapped(ImDrawListPtr wdl, string text, float x, float width, Vector4 color)
    {
        var lineH = ImGui.GetTextLineHeight();
        var cur = ImGui.GetCursorScreenPos();
        var wrapped = WrapText(text, width);
        var y = cur.Y;
        foreach (var line in wrapped.Split('\n'))
        {
            var w = ImGui.CalcTextSize(line).X;
            wdl.AddText(new Vector2(x + (width - w) * 0.5f, y), ImGui.ColorConvertFloat4ToU32(color), line);
            y += lineH;
        }
        // Advance the layout cursor past the drawn lines.
        ImGui.Dummy(new Vector2(0f, y - cur.Y));
    }

    private static string WrapText(string text, float width)
    {
        if (width <= 10f) return text;
        var result = new List<string>();
        foreach (var paragraph in text.Replace("\r\n", "\n").Split('\n'))
        {
            var words = paragraph.Split(' ');
            var cur = string.Empty;
            foreach (var w in words)
            {
                var attempt = cur.Length == 0 ? w : cur + " " + w;
                if (ImGui.CalcTextSize(attempt).X <= width || cur.Length == 0)
                    cur = attempt;
                else
                {
                    result.Add(cur);
                    cur = w;
                }
            }
            result.Add(cur);
        }
        return string.Join("\n", result);
    }
}
