using Dalamud.Plugin;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Dalamud.Plugin.Services;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Penumbra.Api.Enums;

namespace WardrobeBridge;

/// <summary>
/// Localhost HTTP API for the Wardrobe desktop app.
/// Protocol: docs/penumbra-bridge.md in the Wardrobe repo.
///
/// Uses a small TcpListener server instead of HttpListener: .NET's managed HttpListener
/// rejects requests whose header names are not title-cased (e.g. Rust clients send
/// "host:" / "accept-encoding:"), and header names are case-insensitive by RFC 9110.
/// </summary>
public sealed class HttpBridge : IDisposable
{
    private readonly Configuration _config;
    private readonly Penumbra _penumbra;
    private readonly Glamourer _glamourer;
    private readonly ModelCapture _modelCapture;
    private readonly ModMeta _meta;
    private readonly ModFolders _folders;
    private readonly IPluginLog _log;
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;

    public HttpBridge(Configuration config, Penumbra penumbra, Glamourer glamourer, ModelCapture modelCapture, ModMeta meta, ModFolders folders, IPluginLog log, IDalamudPluginInterface pluginInterface)
    {
        _config = config;
        _pluginInterface = pluginInterface;
        _penumbra = penumbra;
        _glamourer = glamourer;
        _modelCapture = modelCapture;
        _meta = meta;
        _folders = folders;
        _log = log;
        _listener = new TcpListener(IPAddress.Loopback, _config.Port);
    }

    /// <summary>
    /// The Penumbra config folder: the configured path, or null for the auto-detected one.
    /// Saving null clears the override so auto-detection takes over again.
    /// </summary>
    public string? PenumbraConfigDir
    {
        get => _config.PenumbraConfigDir;
        set
        {
            _config.PenumbraConfigDir = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            _config.Save(Plugin.PluginInterface);
            _folders.ApplyPenumbraConfigDir(_config.PenumbraConfigDir);
        }
    }

    /// <summary>The Penumbra config folder the bridge is reading from right now.</summary>
    public string? DetectedPenumbraConfigDir => _folders.DetectedConfigDir;

    public void Start()
    {
        try
        {
            _listener.Start();
            _loop = Task.Run(() => AcceptLoopAsync(_cts.Token));
            _log.Information($"WardrobeBridge listening on 127.0.0.1:{_config.Port}");
            LogRing.Info($"Backend started on 127.0.0.1:{_config.Port}");
        }
        catch (Exception e)
        {
            _log.Error(e, $"WardrobeBridge could not listen on 127.0.0.1:{_config.Port}");
            LogRing.Error($"Could not listen on 127.0.0.1:{_config.Port}: {e.Message}");
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (Exception) when (ct.IsCancellationRequested) { break; }
            catch (Exception e)
            {
                _log.Warning(e, "WardrobeBridge: accept error");
                continue;
            }

            _ = Task.Run(() => HandleAsync(client, ct), ct);
        }
    }

    private sealed record HttpRequest(
        string Method,
        string Path,
        Dictionary<string, string> Headers,
        string Body);

    private sealed record HttpResponse(int Status, object Payload, string ContentType = "application/json");

    private async Task HandleAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = 5000;
                client.SendTimeout = 5000;
                using var stream = client.GetStream();

                var req = await ReadRequestAsync(stream, ct).ConfigureAwait(false);
                if (req is null)
                    return;

                HttpResponse resp;
                try
                {
                    // Handlers do blocking filesystem/IPC work; wait for them asynchronously so the
                    // async socket timeouts don't fire on slow scans.
                    resp = await Task.Run(() => Handle(req), ct).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    _log.Warning(e, "WardrobeBridge: handler failed");
                    LogRing.Warn($"Request failed: {e.Message}");
                    resp = new(500, new { error = e.Message });
                }
                await WriteResponseAsync(stream, resp.Status, resp.Payload, resp.ContentType, ct).ConfigureAwait(false);
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                // shutting down
            }
            catch (Exception e)
            {
                _log.Warning(e, "WardrobeBridge: request failed");
            }
        }
    }

    private static async Task<HttpRequest?> ReadRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buf = new byte[4096];
        var headerEnd = -1;

        while (headerEnd < 0)
        {
            var n = await stream.ReadAsync(buf, ct).ConfigureAwait(false);
            if (n <= 0)
                return null;
            ms.Write(buf, 0, n);
            if (ms.Length > 64 * 1024)
                return null;
            headerEnd = IndexOfHeaderEnd(ms.GetBuffer(), (int)ms.Length);
        }

        var raw = ms.GetBuffer();
        var head = Encoding.ASCII.GetString(raw, 0, headerEnd);

        var lines = head.Split("\r\n");
        if (lines.Length == 0)
            return null;

        var requestLine = lines[0].Split(' ');
        if (requestLine.Length < 2)
            return null;

        var method = requestLine[0].ToUpperInvariant();
        var rawTarget = requestLine[1];

        // Strip query string from the routed path; stash decoded params in synthetic headers so
        // handlers can read them without re-parsing.
        var qIndex = rawTarget.IndexOf('?');
        var path = rawTarget;
        var query = string.Empty;
        if (qIndex >= 0)
        {
            path = rawTarget[..qIndex];
            query = rawTarget[(qIndex + 1)..];
        }
        path = path.TrimEnd('/');
        if (path.Length == 0)
            path = "/";

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var key = eq >= 0 ? pair[..eq] : pair;
            var value = eq >= 0 ? pair[(eq + 1)..] : string.Empty;
            headers["x-query-" + Uri.UnescapeDataString(key.Replace('+', ' '))] = value;
        }
        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Length == 0)
                continue;
            var colon = line.IndexOf(':');
            if (colon <= 0)
                continue;
            headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }

        headers.TryGetValue("Content-Length", out var lenStr);
        _ = int.TryParse(lenStr, out var contentLength);
        if (contentLength < 0 || contentLength > 1024 * 1024)
            return null;

        var bodyStart = headerEnd + 4;
        var already = (int)ms.Length - bodyStart;
        var body = new byte[contentLength];
        if (already > 0)
            Array.Copy(raw, bodyStart, body, 0, Math.Min(already, contentLength));

        var read = Math.Min(already, contentLength);
        while (read < contentLength)
        {
            var n = await stream.ReadAsync(body.AsMemory(read, contentLength - read), ct).ConfigureAwait(false);
            if (n <= 0)
                return null;
            read += n;
        }

        return new HttpRequest(method, path, headers, Encoding.UTF8.GetString(body));
    }

    private static int IndexOfHeaderEnd(byte[] data, int length)
    {
        for (var i = 0; i + 3 < length; i++)
        {
            if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
                return i;
        }
        return -1;
    }

    private HttpResponse Handle(HttpRequest req)
    {
        if (!IsAllowedRequest(req))
            return new(403, new { error = "Forbidden." });


        if (req.Method == "GET" && req.Path == "/status")
            return new(200, Status(QueryParam(req, "collection")));
        if (req.Method == "GET" && req.Path == "/config")
            return new(200, ConfigInfo());
        if (req.Method == "POST" && req.Path == "/config")
            return HandleSetConfig(req);
        if (req.Method == "GET" && req.Path == "/mods")
            return new(200, Mods(QueryParam(req, "collection")));
        if (req.Method == "POST" && req.Path == "/mods/rescan")
        {
            // Drop cached metadata so every mod's meta.json and image folders are re-read.
            _meta.ClearCache();
            return new(200, Mods(QueryParam(req, "collection")));
        }
        if (req.Method == "GET" && req.Path == "/mods/duplicates")
            return HandleDuplicates(req);
        if (req.Method == "GET" && req.Path == "/mods/duplicates/progress")
            return HandleDuplicateProgress();
        if (req.Method == "GET" && req.Path == "/mods/duplicates/last")
            return new(200, new { result = _lastDuplicateResult });
        if (req.Method == "GET" && req.Path == "/mods/detail")
            return HandleModDetail(req);
        if (req.Method == "GET" && req.Path == "/mods/image")
            return HandleModImage(req);
        if (req.Method == "POST" && req.Path == "/mods/enabled")
            return HandleSetEnabled(req);
        if (req.Method == "POST" && req.Path == "/mods/setting")
            return HandleSetSetting(req);
        if (req.Method == "GET" && req.Path == "/folders")
            return HandleFolders();
        if (req.Method == "GET" && req.Path == "/folders/open")
            return HandleFolderOpenPath(req);
        if (req.Method == "GET" && req.Path == "/mods/open")
            return HandleModOpenPath(req);
        if (req.Method == "GET" && req.Path == "/collections")
            return HandleCollections(req);
        if (req.Method == "POST" && req.Path == "/folders")
            return HandleCreateFolder(req);
        if (req.Method == "POST" && req.Path == "/folders/delete")
            return HandleDeleteFolder(req);
        if (req.Method == "POST" && req.Path == "/mods/move")
            return HandleMoveMod(req);
        if (req.Method == "POST" && req.Path == "/mods/copy")
            return HandleCopyMod(req);
        if (req.Method == "POST" && req.Path == "/mods/add")
            return HandleAddMod(req);
        if (req.Method == "POST" && req.Path == "/mods/install")
            return HandleInstallMod(req);
        if (req.Method == "POST" && req.Path == "/mods/trash")
            return HandleTrashMods(req);
        if (req.Method == "POST" && req.Path == "/trash/empty")
            return HandleEmptyTrash(req);
        if (req.Method == "POST" && req.Path == "/mods/delete")
            return HandleDeleteMods(req);
        if (req.Method == "POST" && req.Path == "/mods/duplicates/ignore")
            return HandleIgnoreDuplicateGroup(req);
        if (req.Method == "GET" && req.Path == "/glamourer/state")
            return HandleGlamourerState();
        if (req.Method == "GET" && req.Path == "/glamourer/model")
            return new(200, _modelCapture.CaptureJson());
        if (req.Method == "GET" && req.Path == "/logs")
            return new(200, new { lines = LogRing.Snapshot() });
        if (req.Method == "POST" && req.Path == "/notify")
            return HandleNotify(req);
        if (req.Method == "GET" && req.Path == "/aetherlens/feed")
            return new(200, new { posts = Ui.AetherLensFeed.Posts });
        if (req.Method == "GET" && req.Path == "/aetherlens/comments")
            return new(200, new { post_id = QueryParam(req, "post_id"), comments = Ui.AetherLensComments.For(QueryParam(req, "post_id") ?? "") });
        if (req.Method == "GET" && req.Path == "/aetherlens/requests")
            return new(200, new { post_ids = Ui.AetherLensComments.TakeRequests() });
        if (req.Method == "GET" && req.Path == "/profile/requests")
            return new(200, new { user_id = Ui.ProfileStore.OpenId });
        if (req.Method == "GET" && req.Path == "/profile/follows")
            return new(200, new { follows = Ui.ProfileStore.TakeFollows() });
        if (req.Method == "GET" && req.Path == "/kupo/feed")
            return new(200, new { following = Ui.KupoFeed.Get(0), community = Ui.KupoFeed.Get(1), trending = Ui.KupoFeed.Get(2) });
        if (req.Method == "GET" && req.Path == "/kupo/likes")
            return new(200, new { likes = Ui.KupoActions.TakeLikes() });
        if (req.Method == "GET" && req.Path == "/kupo/pending")
            return new(200, new { posts = Ui.KupoActions.PendingPosts });
        if (req.Method == "POST" && req.Path == "/kupo/pending/ack")
        {
            try
            {
                var doc = JObject.Parse(req.Body ?? "{}");
                var ids = (doc["ids"] as JArray)?.Select(t => t.ToString()).Where(s => s.Length > 0) ?? Enumerable.Empty<string>();
                Ui.KupoActions.AckPosts(ids);
            }
            catch { /* ignore malformed body */ }
            return new(200, new { ok = true });
        }
        if (req.Method == "GET" && req.Path == "/aetherlens/pending")
            return new(200, new { comments = Ui.AetherLensComments.Pending });
        if (req.Method == "POST" && req.Path == "/aetherlens/pending/ack")
        {
            try
            {
                var ack = JObject.Parse(req.Body);
                Ui.AetherLensComments.AckPending(ack["ids"]?.Select(t => t.ToString()) ?? Enumerable.Empty<string>());
                return new(200, new { ok = true });
            }
            catch { return new(400, new { error = "Invalid JSON body." }); }
        }
        if (req.Method == "POST" && req.Path == "/logs/clear")
        {
            LogRing.Clear();
            LogRing.Info("Logs cleared");
            return new(200, new { lines = LogRing.Snapshot() });
        }

        return new(404, new { error = "Not found." });
    }

    private HttpResponse HandleNotify(HttpRequest req)
    {
        JObject json;
        try { json = JObject.Parse(req.Body); }
        catch { return new(400, new { error = "Invalid JSON body." }); }

        var message = json["message"]?.ToString();
        if (!string.IsNullOrWhiteSpace(message))
        {
            Ui.NotificationsProvider.Instance.Set(new[] { new Ui.NotificationItem("Wardrobe", message) });
            LogRing.Info($"Notify: message ({message})");
        }
        if (json["notifications"] is JArray notifArray)
        {
            var list = new List<Ui.NotificationItem>();
            foreach (var item in notifArray.OfType<JObject>())
            {
                list.Add(new Ui.NotificationItem(
                    item["actor"]?.ToString() ?? "Wardrobe",
                    item["text"]?.ToString() ?? ""));
            }
            Ui.NotificationsProvider.Instance.Set(list);
            LogRing.Info($"Notify: notifications={list.Count}");
        }
        if (json["tablet_font"] is JObject fontObj)
        {
            var family = fontObj["family"]?.ToString();
            var weight = fontObj["weight"]?.Value<int>() ?? 500;
            Ui.TabletFont.Request(family, weight);
            LogRing.Info($"Notify: tablet_font={family} {weight}");
        }
        if (json["mod_updates"] is { Type: JTokenType.Integer } updatesToken)
        {
            var updates = updatesToken.Value<int>();
            Ui.ModUpdatesProvider.Instance.Count = updates;
            LogRing.Info($"Notify: mod_updates={updates}");
        }
        if (json["mod_update_ids"] is JArray idArray)
        {
            var ids = idArray.Select(t => t.ToString()).Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
            Ui.ModUpdatesProvider.Instance.SetMods(ids);
            if (json["mod_updates"] is null)
                Ui.ModUpdatesProvider.Instance.Count = ids.Count;
            LogRing.Info($"Notify: mod_update_ids={ids.Count}");
        }
        if (json["aetherlens_feed"] is JArray feedArray)
        {
            var posts = new List<Ui.AetherLensPost>();
            foreach (var item in feedArray.OfType<JObject>())
            {
                DateTime.TryParse(item["created_at"]?.ToString(), out var created);
                posts.Add(new Ui.AetherLensPost
                {
                    Id = item["id"]?.ToString() ?? "",
                    AuthorId = item["author_id"]?.ToString() ?? "",
                    Body = item["body"]?.ToString() ?? "",
                    StoreName = item["store_name"]?.ToString() ?? "",
                    Username = item["username"]?.ToString() ?? "",
                    DisplayName = item["display_name"]?.ToString() ?? "",
                    ImageUrl = item["image_url"]?.ToString() ?? "",
                    AvatarUrl = item["avatar_url"]?.ToString() ?? "",
                    CreatedAt = created == default ? DateTime.UtcNow : created.ToUniversalTime(),
                });
            }
            Ui.AetherLensFeed.Set(posts);
            LogRing.Info($"Notify: aetherlens_feed={posts.Count}");
        }
        if (json["tablet_profiles"] is JArray profilesArray)
        {
            var profiles = new List<Ui.TabletProfile>();
            foreach (var item in profilesArray.OfType<JObject>())
            {
                profiles.Add(new Ui.TabletProfile
                {
                    Id = item["id"]?.ToString() ?? "",
                    Username = item["username"]?.ToString() ?? "",
                    DisplayName = item["display_name"]?.ToString() ?? "",
                    Bio = item["bio"]?.ToString() ?? "",
                    AvatarUrl = item["avatar_url"]?.ToString() ?? "",
                    IsCreator = item["is_creator"]?.Value<bool>() ?? false,
                    Tester = item["tester"]?.Value<bool>() ?? false,
                    IsFounder = item["is_founder"]?.Value<bool>() ?? false,
                    Tags = item["tags"] is Newtonsoft.Json.Linq.JArray tagArr
                        ? tagArr.Select(t => t?.ToString() ?? "").Where(t => t.Length > 0).ToArray()
                        : Array.Empty<string>(),
                    StoreName = item["store_name"]?.ToString() ?? "",
                    StoreDescription = item["store_description"]?.ToString() ?? "",
                    Following = item["following"]?.Value<bool>() ?? false,
                    CanFollow = item["can_follow"]?.Value<bool>() ?? false,
                    Followers = item["followers"]?.Value<int>() ?? 0,
                    FollowingCount = item["following_count"]?.Value<int>() ?? 0,
                    JoinedAt = DateTime.TryParse(item["joined_at"]?.ToString(), out var joined)
                        ? joined.ToUniversalTime()
                        : null,
                    CardLayout = item["card_layout"] is JArray layoutArr
                        ? layoutArr.OfType<JObject>().Select(b => new Ui.ProfileCardBlock
                        {
                            Kind = b["kind"]?.ToString() ?? "",
                            Heading = b["heading"]?.ToString() ?? "",
                            Field = b["field"]?.ToString() ?? "",
                            DetailField = b["detailField"]?.ToString() ?? "",
                            Empty = b["empty"]?.ToString() ?? "",
                            EmptyDetail = b["emptyDetail"]?.ToString() ?? "",
                            Emphasise = b["emphasise"]?.Value<bool>() ?? false,
                            Follow = b["follow"]?.Value<bool>() ?? true,
                        }).ToArray()
                        : Array.Empty<Ui.ProfileCardBlock>(),
                });
            }
            Ui.ProfileStore.Set(profiles);
            LogRing.Info($"Notify: tablet_profiles={profiles.Count}");
        }
        if (json["kupo_feed"] is JObject kupoFeedObj)
        {
            var following = ParseKupoPosts(kupoFeedObj["following"] as JArray);
            var community = ParseKupoPosts(kupoFeedObj["community"] as JArray);
            var trending = ParseKupoPosts(kupoFeedObj["trending"] as JArray);
            Ui.KupoFeed.Set(following, community, trending);
            LogRing.Info($"Notify: kupo_feed={following.Length}/{community.Length}/{trending.Length}");
        }
        if (json["aetherlens_comments"] is JObject commentsObj)
        {
            var postId = commentsObj["post_id"]?.ToString() ?? "";
            var list = new List<Ui.AetherLensComment>();
            if (commentsObj["comments"] is JArray commentArray)
            {
                foreach (var item in commentArray.OfType<JObject>())
                {
                    DateTime.TryParse(item["created_at"]?.ToString(), out var created);
                    list.Add(new Ui.AetherLensComment
                    {
                        Id = item["id"]?.ToString() ?? "",
                        Author = item["author"]?.ToString() ?? "",
                        Body = item["body"]?.ToString() ?? "",
                        CreatedAt = created == default ? DateTime.UtcNow : created.ToUniversalTime(),
                    });
                }
            }
            if (postId.Length > 0) Ui.AetherLensComments.Set(postId, list);
            LogRing.Info($"Notify: aetherlens_comments={list.Count} for {postId}");
        }
        if (json.TryGetValue("tablet_theme", out var themeToken))
        {
            if (themeToken.Type == JTokenType.Null)
            {
                Ui.AppTheme.Custom = null;
                _config.TabletThemeBackground = null;
                _config.TabletThemePrimary = null;
                _config.TabletThemeSecondary = null;
                _config.TabletThemeAccent = null;
                _config.TabletThemeText = null;
                _config.Save(_pluginInterface);
                LogRing.Info("Notify: tablet_theme=default");
            }
            else if (themeToken is JObject themeObj)
            {
                var bg = themeObj["background"]?.ToString();
                var primary = themeObj["primary"]?.ToString();
                var secondary = themeObj["secondary"]?.ToString();
                var accent = themeObj["accent"]?.ToString();
                var text = themeObj["text"]?.ToString();
                var custom = Ui.AppTheme.FromHex(bg, primary, secondary, accent, text);
                Ui.AppTheme.Custom = custom;
                if (custom is not null)
                {
                    _config.TabletThemeBackground = bg;
                    _config.TabletThemePrimary = primary;
                    _config.TabletThemeSecondary = secondary;
                    _config.TabletThemeAccent = accent;
                    _config.TabletThemeText = text;
                    _config.Save(_pluginInterface);
                }
                LogRing.Info($"Notify: tablet_theme={(custom is null ? "invalid" : "custom")}");
            }
        }
        return new(200, new { ok = true });
    }

    private static Ui.KupoPost[] ParseKupoPosts(JArray? array)
    {
        if (array is null) return Array.Empty<Ui.KupoPost>();
        var posts = new List<Ui.KupoPost>();
        foreach (var item in array.OfType<JObject>())
        {
            DateTime.TryParse(item["created_at"]?.ToString(), out var created);
            posts.Add(new Ui.KupoPost
            {
                Id = item["id"]?.ToString() ?? "",
                AuthorId = item["author_id"]?.ToString() ?? "",
                Body = item["body"]?.ToString() ?? "",
                StoreName = item["store_name"]?.ToString() ?? "",
                Username = item["username"]?.ToString() ?? "",
                DisplayName = item["display_name"]?.ToString() ?? "",
                AvatarUrl = item["avatar_url"]?.ToString() ?? "",
                CreatedAt = created == default ? DateTime.UtcNow : created.ToUniversalTime(),
                LikeCount = item["like_count"]?.Value<int>() ?? 0,
                CommentCount = item["comment_count"]?.Value<int>() ?? 0,
                LikedByMe = item["liked_by_me"]?.Value<bool>() ?? false,
            });
        }
        return posts.ToArray();
    }

    /// <summary>Parses the body of GET /kupo/feed ({ following, community, trending }) and fills the tablet feed.</summary>
    internal static void ParseKupoFeed(string json)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var root = doc.RootElement;
            static System.Text.Json.JsonElement? Prop(System.Text.Json.JsonElement el, string name) => el.TryGetProperty(name, out var v) ? v : null;
            Ui.KupoPost[] Parse(System.Text.Json.JsonElement? el)
            {
                if (el is not { ValueKind: System.Text.Json.JsonValueKind.Array } arr) return Array.Empty<Ui.KupoPost>();
                var list = new List<Ui.KupoPost>();
                foreach (var item in arr.EnumerateArray())
                {
                    var createdStr = Prop(item, "created_at")?.GetString();
                    DateTime.TryParse(createdStr, out var created);
                    list.Add(new Ui.KupoPost
                    {
                        Id = Prop(item, "id")?.GetString() ?? "",
                        AuthorId = Prop(item, "author_id")?.GetString() ?? "",
                        Body = Prop(item, "body")?.GetString() ?? "",
                        StoreName = Prop(item, "store_name")?.GetString() ?? "",
                        Username = Prop(item, "username")?.GetString() ?? "",
                        DisplayName = Prop(item, "display_name")?.GetString() ?? "",
                        AvatarUrl = Prop(item, "avatar_url")?.GetString() ?? "",
                        CreatedAt = created == default ? DateTime.UtcNow : created.ToUniversalTime(),
                        LikeCount = Prop(item, "like_count")?.GetInt32() ?? 0,
                        CommentCount = Prop(item, "comment_count")?.GetInt32() ?? 0,
                        LikedByMe = Prop(item, "liked_by_me")?.GetBoolean() ?? false,
                    });
                }
                return list.ToArray();
            }
            Ui.KupoFeed.Set(Parse(Prop(root, "following")), Parse(Prop(root, "community")), Parse(Prop(root, "trending")));
        }
        catch
        {
            // malformed payload; ignore
        }
    }

    private HttpResponse HandleGlamourerState()
    {
        var available = _glamourer.IsAvailable;
        if (!available)
            return new(200, new { available = false, character = _glamourer.CharacterName, error = "Glamourer is not available.", state = (JObject?)null });

        try
        {
            var (error, state) = _glamourer.CurrentState();
            return new(200, new { available = true, character = _glamourer.CharacterName, error, state });
        }
        catch (Exception e)
        {
            _log.Warning(e, "WardrobeBridge: glamourer state failed");
            return new(200, new { available = true, character = _glamourer.CharacterName, error = e.Message, state = (JObject?)null });
        }
    }

    private object ConfigInfo() => new
    {
        penumbra_config_dir = _config.PenumbraConfigDir,
        detected_penumbra_config_dir = _folders.DetectedConfigDir,
        auto_detected = string.IsNullOrWhiteSpace(_config.PenumbraConfigDir),
    };

    private HttpResponse HandleSetConfig(HttpRequest req)
    {
        JObject json;
        try { json = JObject.Parse(req.Body); }
        catch { return new(400, new { error = "Invalid JSON body." }); }

        var token = json["penumbra_config_dir"];
        if (token is null)
            return new(400, new { error = "Expected { \"penumbra_config_dir\": string | null }." });

        var value = token.Type == JTokenType.Null ? null : token.Value<string>();
        if (!string.IsNullOrWhiteSpace(value) && !Directory.Exists(value.Trim()))
            return new(400, new { error = $"Folder not found: {value}" });

        PenumbraConfigDir = value;
        return new(200, ConfigInfo());
    }

    private HttpResponse HandleCollections(HttpRequest req)
    {
        var all = _penumbra.Collections();
        var active = ResolveCollection(QueryParam(req, "collection"));
        var list = all.Select(kv => new { id = kv.Key.ToString(), name = kv.Value })
            .OrderBy(c => c.name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return new(200, new { collections = list, active = active?.Name, active_id = active?.Id.ToString() });
    }

    /// <summary>The collection to act in: explicit request override, else the configured one, else the game's.</summary>
    private (Guid Id, string Name)? ResolveCollection(string? requestOverride)
        => _penumbra.ActiveCollection(string.IsNullOrWhiteSpace(requestOverride) ? _config.Collection : requestOverride);

    private HttpResponse HandleFolders()
    {
        try { return new(200, new { folders = _folders.List() }); }
        catch (ModFolders.BridgeException e) { return new(e.Status, new { error = e.Message }); }
    }

    /// <summary>The on-disk directory of a mod (under Penumbra's mod root).</summary>
    private HttpResponse HandleModOpenPath(HttpRequest req)
    {
        var id = QueryParam(req, "id");
        if (string.IsNullOrWhiteSpace(id))
            return new(400, new { error = "Missing mod id." });
        var root = _penumbra.ModRoot();
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            return new(409, new { error = "Penumbra mod directory not available." });
        var rel = id.Replace('\\', '/').Trim('/');
        if (rel.Split('/').Any(part => part == ".."))
            return new(400, new { error = "Invalid mod id." });
        var full = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
        if (!Directory.Exists(full))
            return new(404, new { error = "Mod directory not found on disk." });
        return new(200, new { path = full });
    }

    /// <summary>
    /// The on-disk directory to open for a folder: the mod root for "" or when the folder has no
    /// real directory of its own (Penumbra folders are virtual prefixes), the folder directory
    /// when one exists, else the directory of a mod inside the folder.
    /// </summary>
    private HttpResponse HandleFolderOpenPath(HttpRequest req)
    {
        var root = _penumbra.ModRoot();
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            return new(409, new { error = "Penumbra mod directory not available." });
        string rel;
        try { rel = ModFolders.NormalizeFolder(QueryParam(req, "path")); }
        catch (ModFolders.BridgeException e) { return new(e.Status, new { error = e.Message }); }
        if (rel.Length == 0)
            return new(200, new { path = root });

        var direct = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
        if (Directory.Exists(direct))
            return new(200, new { path = direct });

        foreach (var dir in _penumbra.ModList().Keys)
        {
            var f = _folders.FolderOf(dir);
            if (f.Equals(rel, StringComparison.OrdinalIgnoreCase) ||
                f.StartsWith(rel + "/", StringComparison.OrdinalIgnoreCase))
            {
                var modDir = Path.Combine(root, dir);
                if (Directory.Exists(modDir))
                    return new(200, new { path = modDir });
            }
        }
        // Empty virtual folder: open the mod root instead.
        return new(200, new { path = root });
    }

    private HttpResponse HandleCreateFolder(HttpRequest req)
    {
        try
        {
            var json = ParseBody(req);
            var path = json.Value<string>("path");
            if (string.IsNullOrWhiteSpace(path))
                return new(400, new { error = "Expected { \"path\": string }." });
            _folders.Create(path);
            return new(200, new { folders = _folders.List() });
        }
        catch (ModFolders.BridgeException e) { return new(e.Status, new { error = e.Message }); }
    }

    private HttpResponse HandleDeleteFolder(HttpRequest req)
    {
        try
        {
            var json = ParseBody(req);
            var path = json.Value<string>("path");
            var force = json.Value<bool?>("force") ?? false;
            if (string.IsNullOrWhiteSpace(path))
                return new(400, new { error = "Expected { \"path\": string }." });
            _folders.Delete(path, force);
            return new(200, new { deleted = path, folders = _folders.List(), mods = Mods() });
        }
        catch (ModFolders.BridgeException e) { return new(e.Status, new { error = e.Message }); }
    }

    private HttpResponse HandleMoveMod(HttpRequest req)
    {
        try
        {
            var json = ParseBody(req);
            var id = json.Value<string>("id");
            if (string.IsNullOrWhiteSpace(id))
                return new(400, new { error = "Expected { \"id\": string, \"folder\": string }." });
            var folder = json.Value<string>("folder") ?? string.Empty;
            var moved = _folders.MoveMod(id, folder);
            var collection = json.Value<string>("collection");
            return new(200, new { folders = _folders.List(), mods = Mods(collection), mod = ModById(moved.Directory, collection) });
        }
        catch (ModFolders.BridgeException e) { return new(e.Status, new { error = e.Message }); }
    }

    private HttpResponse HandleCopyMod(HttpRequest req)
    {
        try
        {
            var json = ParseBody(req);
            var ids = json["ids"]?.ToObject<List<string>>() ?? new List<string>();
            if (ids.Count == 0 && json["id"]?.Value<string>() is { Length: > 0 } single)
                ids.Add(single);
            if (ids.Count == 0)
                return new(400, new { error = "Expected { \"ids\": string[] }." });

            var folder = json.Value<string>("folder");
            var copies = new List<string>();
            foreach (var id in ids.Distinct(StringComparer.Ordinal))
            {
                var copy = _folders.CopyMod(id);
                if (!string.IsNullOrEmpty(folder))
                    _folders.MoveMod(copy, folder);
                copies.Add(copy);
            }
            return new(200, new { copies, folders = _folders.List(), mods = Mods(json.Value<string>("collection")) });
        }
        catch (ModFolders.BridgeException e) { return new(e.Status, new { error = e.Message }); }
    }

    private HttpResponse HandleAddMod(HttpRequest req)
    {
        try
        {
            var json = ParseBody(req);
            var directory = json.Value<string>("directory");
            if (string.IsNullOrWhiteSpace(directory))
                return new(400, new { error = "Expected { \"directory\": string }." });

            var root = _penumbra.ModRoot();
            if (string.IsNullOrWhiteSpace(root))
                return new(409, new { error = "Penumbra mod directory not available." });
            if (!Directory.Exists(Path.Combine(root, directory.Trim())))
                return new(404, new { error = $"Mod directory '{directory}' is missing on disk." });

            var ec = _penumbra.AddMod(directory.Trim());
            if (ec != PenumbraApiEc.Success && ec != PenumbraApiEc.NothingChanged)
                return new(409, new { error = $"Penumbra returned {ec} while adding '{directory}'." });

            return new(200, new { added = directory.Trim(), mods = Mods(json.Value<string>("collection")) });
        }
        catch (ModFolders.BridgeException e) { return new(e.Status, new { error = e.Message }); }
    }

    private HttpResponse HandleInstallMod(HttpRequest req)
    {
        try
        {
            var json = ParseBody(req);
            var path = json.Value<string>("path");
            if (string.IsNullOrWhiteSpace(path))
                return new(400, new { error = "Expected { \"path\": string }." });
            if (!File.Exists(path))
                return new(404, new { error = $"Mod package '{path}' not found." });

            var ec = _penumbra.InstallMod(path);
            if (ec != PenumbraApiEc.Success)
                return new(409, new { error = $"Penumbra returned {ec} while installing '{Path.GetFileName(path)}'." });

            return new(200, new { installed = Path.GetFileName(path) });
        }
        catch (ModFolders.BridgeException e) { return new(e.Status, new { error = e.Message }); }
    }

    private HttpResponse HandleTrashMods(HttpRequest req)
    {
        try
        {
            var json = ParseBody(req);
            var ids = json["ids"]?.ToObject<List<string>>() ?? new List<string>();
            if (ids.Count == 0 && json["id"]?.Value<string>() is { Length: > 0 } single)
                ids.Add(single);
            if (ids.Count == 0)
                return new(400, new { error = "Expected { \"ids\": string[] }." });

            var trashed = _folders.TrashMods(ids);
            return new(200, new { trashed, folders = _folders.List(), mods = Mods(json.Value<string>("collection")) });
        }
        catch (ModFolders.BridgeException e) { return new(e.Status, new { error = e.Message }); }
    }

    private HttpResponse HandleEmptyTrash(HttpRequest req)
    {
        try
        {
            var json = ParseBody(req);
            var deleted = _folders.EmptyTrash();
            return new(200, new { deleted, folders = _folders.List(), mods = Mods(json.Value<string>("collection")) });
        }
        catch (ModFolders.BridgeException e) { return new(e.Status, new { error = e.Message }); }
    }

    private HttpResponse HandleDeleteMods(HttpRequest req)
    {
        JObject json;
        try { json = JObject.Parse(req.Body); }
        catch { return new(400, new { error = "Invalid JSON body." }); }

        var ids = json["ids"]?.ToObject<List<string>>() ?? new List<string>();
        if (ids.Count == 0 && json["id"]?.Value<string>() is { Length: > 0 } single)
            ids.Add(single);
        if (ids.Count == 0)
            return new(400, new { error = "Expected { \"ids\": string[] }." });

        var deleted = new List<string>();
        foreach (var id in ids.Distinct(StringComparer.Ordinal))
        {
            if (!_penumbra.ModList().ContainsKey(id)) continue;
            var ec = _penumbra.DeleteMod(id);
            if (ec != PenumbraApiEc.Success && ec != PenumbraApiEc.NothingChanged)
                return new(409, new { error = $"Penumbra returned {ec} while deleting '{id}'.", deleted });
            deleted.Add(id);
        }

        return new(200, new { deleted, folders = _folders.List(), mods = Mods(json.Value<string>("collection")) });
    }

    private static List<string>? ParseFolderScope(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try
        {
            var arr = System.Text.Json.JsonSerializer.Deserialize<List<string>>(raw);
            if (arr is null || arr.Count == 0) return null;
            return arr.Where(f => !string.IsNullOrWhiteSpace(f)).Select(f => f.Trim('/')).ToList();
        }
        catch
        {
            return null;
        }
    }

    private static JObject ParseBody(HttpRequest req)
    {
        try { return JObject.Parse(req.Body); }
        catch { throw new ModFolders.BridgeException("Invalid JSON body.", 400); }
    }

    private static string? QueryParam(HttpRequest req, string name)
    {
        return req.Headers.TryGetValue("x-query-" + name, out var v) ? Uri.UnescapeDataString(v) : null;
    }

    /// <summary>
    /// The host Wardrobe is connecting from, e.g. "127.0.0.1:5731". Requests must use this
    /// exact Host header so another device on the network or a DNS-rebinding page cannot
    /// reach the bridge.
    /// </summary>
    private string ExpectedHost => $"127.0.0.1:{_config.Port}";

    /// <summary>
    /// Only allow loopback callers: Host must be the exact loopback address and port the
    /// bridge listens on, and browser requests (which always send Origin) are refused. Blocks
    /// LAN access, DNS rebinding and drive-by web page requests.
    /// </summary>
    private bool IsAllowedRequest(HttpRequest req)
    {
        if (!req.Headers.TryGetValue("Host", out var host) || string.IsNullOrEmpty(host))
            return false;
        if (!string.Equals(host.Trim(), ExpectedHost, StringComparison.OrdinalIgnoreCase))
            return false;

        // Desktop clients send no Origin; browsers always do.
        return !req.Headers.ContainsKey("Origin");
    }

    private object Status(string? collection = null)
    {
        var penumbra = _penumbra.IsAvailable;
        var mods = penumbra ? _penumbra.ModList() : new Dictionary<string, string>();
        var col = penumbra ? ResolveCollection(collection) : null;
        return new
        {
            ok = true,
            plugin = Plugin.Name,
            version = typeof(Plugin).Assembly.GetName().Version?.ToString(3) ?? "0.1.0",
            penumbra,
            mod_count = mods.Count,
            collection = col?.Name,
        };
    }

    private object Mods(string? collection = null)
    {
        var col = ResolveCollection(collection);
        var states = col is { } c ? _penumbra.ModStates(c.Id) : new();
        var mods = new List<object>();
        foreach (var (dir, name) in _penumbra.ModList())
        {
            var state = states.TryGetValue(dir, out var s) ? s : default;
            var meta = _meta.Get(dir);
            mods.Add(ModDto(dir, name, state.Enabled, state.Priority, meta));
        }
        return new { mods };
    }

    /// <summary>
    /// Find mods whose files are identical on disk. Each mod's folder (under Penumbra's mod root)
    /// is hashed by relative path + file content; meta.json is ignored because duplicate mods
    /// usually carry different names there. Returns one entry per mod with its duplicate siblings.
    /// </summary>
    private HttpResponse HandleDuplicates(HttpRequest req)
    {
        lock (_duplicateScanLock)
        {
            if (_duplicateScanRunning)
                return new(409, new { error = "A duplicate scan is already running." });
            _duplicateScanRunning = true;
        }
        try
        {
        var col = ResolveCollection(QueryParam(req, "collection"));
        var states = col is { } c ? _penumbra.ModStates(c.Id) : new();
        var list = _penumbra.ModList();
        var root = _penumbra.ModRoot();
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            return new(409, new { error = "Penumbra mod directory not available." });

        var byHash = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        // Optional folder scope: mods in the root (unsorted) are always scanned; "folders" is a
        // URL-encoded JSON array of folder paths (a folder includes its subfolders).
        var scope = ParseFolderScope(QueryParam(req, "folders"));
        var dirs = list.Keys
            .Where(d =>
            {
                if (scope is null) return true;
                var folder = _penumbra.ModPathInfo(d)?.Folder ?? string.Empty;
                if (folder.Length == 0) return true; // root / unsorted is always scanned
                return scope.Any(f => folder.Equals(f, StringComparison.OrdinalIgnoreCase) ||
                                       folder.StartsWith(f + "/", StringComparison.OrdinalIgnoreCase));
            })
            .OrderBy(d => d, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        _duplicateScan = new ScanProgress(0, dirs.Length, string.Empty);
        try
        {
            for (var i = 0; i < dirs.Length; i++)
            {
                var dir = dirs[i];
                _duplicateScan = new ScanProgress(i, dirs.Length, dir);
                var modDir = Path.Combine(root, dir);
                if (!Directory.Exists(modDir)) continue;
                var hash = DirectoryFingerprint(modDir);
                if (hash is null) continue;
                if (!byHash.TryGetValue(hash, out var bucket)) byHash[hash] = bucket = new List<string>();
                bucket.Add(dir);
            }
        }
        finally
        {
            _duplicateScan = null;
        }

        var result = new List<(object Primary, int DupCount, object[] Duplicates, string Key)>();
        foreach (var bucket in byHash.Values)
        {
            if (bucket.Count < 2) continue;
            bucket.Sort((a, b) => string.Compare(a, b, StringComparison.OrdinalIgnoreCase));
            if (IsIgnoredDuplicateGroup(bucket)) continue;

            // Primary = the first enabled mod if any, else the first alphabetically.
            var primary = bucket.FirstOrDefault(d => states.TryGetValue(d, out var s) && s.Enabled) ?? bucket[0];
            var duplicates = bucket.Where(d => !string.Equals(d, primary, StringComparison.Ordinal)).ToArray();
            object Dto(string d)
            {
                var st = states.TryGetValue(d, out var s) ? s : default;
                return ModDto(d, list.TryGetValue(d, out var n) ? n : d, st.Enabled, st.Priority, _meta.Get(d));
            }
            result.Add((Dto(primary), duplicates.Length, duplicates.Select(Dto).ToArray(), string.Join("|", bucket)));
        }

        var payload = new
        {
            groups = result
                .OrderByDescending(g => g.DupCount)
                .Select(g => new { primary = g.Primary, duplicates = g.Duplicates, key = g.Key })
                .ToArray(),
        };
        _lastDuplicateResult = payload;
        return new(200, payload);
        }
        finally
        {
            lock (_duplicateScanLock) _duplicateScanRunning = false;
        }
    }

    /// <summary>
    /// Fast fingerprint for a mod folder: relative paths + file sizes (meta.json ignored).
    /// No file contents are read and no timestamps are used — copies have their own write times
    /// — so a large library scans in well under a second.
    /// </summary>
    private string? DirectoryFingerprint(string modDir)
    {
        try
        {
            var files = EnumerateFilesSafe(modDir)
                .Where(f => !string.Equals(Path.GetFileName(f), "meta.json", StringComparison.OrdinalIgnoreCase))
                .Select(f =>
                {
                    var info = new FileInfo(f);
                    var rel = Path.GetRelativePath(modDir, f).Replace('\\', '/');
                    return (Rel: rel, Size: info.Length);
                })
                .OrderBy(f => f.Rel, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            var sb = new StringBuilder();
            foreach (var f in files)
                sb.Append(f.Rel).Append('|').Append(f.Size).Append('\n');
            using var sha = System.Security.Cryptography.SHA256.Create();
            var hash = Convert.ToHexString(sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString())));
            lock (_fingerprintCacheLock)
                _fingerprintCache[modDir] = (files.Length, hash);
            return hash;
        }
        catch (Exception e)
        {
            _log.Warning(e, $"WardrobeBridge: could not fingerprint {modDir}");
            return null;
        }
    }

    /// <summary>
    /// Enumerate all files under <paramref name="root"/> without following junctions/symlinks and
    /// skipping entries that can't be read (Windows long paths, locked or malformed entries).
    /// </summary>
    private static IEnumerable<string> EnumerateFilesSafe(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            string[] entries;
            try { entries = Directory.GetFileSystemEntries(dir); }
            catch (Exception) { continue; }

            foreach (var entry in entries)
            {
                FileAttributes attrs;
                try { attrs = File.GetAttributes(entry); }
                catch (Exception) { continue; } // ignore entries we can't stat

                if ((attrs & FileAttributes.Directory) != 0)
                {
                    if ((attrs & FileAttributes.ReparsePoint) != 0) continue;
                    pending.Push(entry);
                }
                else
                {
                    yield return entry;
                }
            }
        }
    }
    private readonly Dictionary<string, (long Signature, string Hash)> _fingerprintCache = new(StringComparer.Ordinal);
    private readonly object _fingerprintCacheLock = new();
    /// <summary>Serialized result of the most recent completed scan (for clients that navigated away).</summary>
    private volatile object? _lastDuplicateResult;

    /// <summary>Progress of the duplicate scan while it runs (null when idle).</summary>
    private volatile ScanProgress? _duplicateScan;
    private readonly object _duplicateScanLock = new();
    private bool _duplicateScanRunning;

    private sealed record ScanProgress(int Done, int Total, string Current);

    private HttpResponse HandleDuplicateProgress()
    {
        var p = _duplicateScan;
        return new(200, new
        {
            running = p is not null,
            done = p?.Done ?? 0,
            total = p?.Total ?? 0,
            current = p?.Current ?? string.Empty,
        });
    }

    private static string DuplicateGroupKey(IEnumerable<string> modDirs)
        => string.Join("|", modDirs.OrderBy(d => d, StringComparer.OrdinalIgnoreCase));

    private bool IsIgnoredDuplicateGroup(IEnumerable<string> modDirs)
        => _config.IgnoredDuplicateGroups.Contains(DuplicateGroupKey(modDirs));

    private HttpResponse HandleIgnoreDuplicateGroup(HttpRequest req)
    {
        JObject json;
        try { json = JObject.Parse(req.Body); }
        catch { return new(400, new { error = "Invalid JSON body." }); }

        var ids = json["ids"]?.ToObject<List<string>>() ?? new List<string>();
        if (ids.Count == 0)
            return new(400, new { error = "Expected { \"ids\": string[] }." });

        var key = DuplicateGroupKey(ids);
        if (!_config.IgnoredDuplicateGroups.Contains(key))
        {
            _config.IgnoredDuplicateGroups.Add(key);
            _config.Save(_pluginInterface);
        }
        return new(200, new { ignored = key });
    }

    private object? ModById(string id, string? collection = null)
    {
        var list = _penumbra.ModList();
        if (!list.TryGetValue(id, out var name))
            return null;
        var col = ResolveCollection(collection);
        var states = col is { } c ? _penumbra.ModStates(c.Id) : new();
        var state = states.TryGetValue(id, out var s) ? s : default;
        return ModDto(id, name, state.Enabled, state.Priority, _meta.Get(id));
    }

    private string FolderOf(string dir) => _folders.FolderOf(dir);

    private HttpResponse HandleModDetail(HttpRequest req)
    {
        var id = QueryParam(req, "id");
        if (string.IsNullOrWhiteSpace(id))
            return new(400, new { error = "Missing mod id." });

        var mods = _penumbra.ModList();
        if (!mods.TryGetValue(id, out var name))
            return new(404, new { error = $"Mod '{id}' not found." });

        var col = ResolveCollection(QueryParam(req, "collection"));
        var states = col is { } c ? _penumbra.ModStates(c.Id) : new();
        var state = states.TryGetValue(id, out var s) ? s : default;
        var meta = _meta.Get(id);

        var available = _penumbra.AvailableSettings(id);
        var selected = col is { } bc ? _penumbra.CurrentSettings(bc.Id, id) : new();
        var groups = available.Select(kv => new
        {
            name = kv.Key,
            type = kv.Value.Type.ToString(),
            options = kv.Value.Options,
            selected = selected.TryGetValue(kv.Key, out var sel) ? sel.ToArray() : Array.Empty<string>(),
        }).ToArray();

        return new(200, new
        {
            mod = ModDto(id, name, state.Enabled, state.Priority, meta),
            description = meta.Description,
            author = meta.Author,
            version = meta.Version,
            image = meta.Image,
            images = meta.ExtraImages,
            groups,
        });
    }

    /// <summary>
    /// The mod's preview image bytes (from its meta.json image field). Content-Type is set
    /// from the file extension; 404 when the mod has no image.
    /// </summary>
    private HttpResponse HandleModImage(HttpRequest req)
    {
        var id = QueryParam(req, "id");
        if (string.IsNullOrWhiteSpace(id))
            return new(400, new { error = "Missing mod id." });
        var meta = _meta.Get(id);
        var requested = QueryParam(req, "path");
        var relImage = string.IsNullOrWhiteSpace(requested) ? meta.Image : requested;
        if (string.IsNullOrWhiteSpace(relImage))
            return new(404, new { error = "This mod has no image." });
        // A remote image URL is fetched by the app itself; /mods/image only serves local files.
        if (relImage.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            relImage.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return new(404, new { error = "This mod's image is a remote URL." });
        var root = _penumbra.ModRoot();
        if (string.IsNullOrWhiteSpace(root))
            return new(404, new { error = "Mod root not found." });
        var rel = relImage.Replace('\\', '/').TrimStart('/');
        if (rel.Split('/').Any(part => part == ".."))
            return new(400, new { error = "Invalid image path." });
        var full = Path.Combine(root, id, rel.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(full))
            return new(404, new { error = "Image file not found." });
        var ext = Path.GetExtension(full).ToLowerInvariant();
        var contentType = ext switch
        {
            ".png" => "image/png",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".bmp" => "image/bmp",
            _ => "image/jpeg",
        };
        return new HttpResponse(200, File.ReadAllBytes(full), contentType);
    }

    private HttpResponse HandleSetSetting(HttpRequest req)
    {
        JObject json;
        try { json = JObject.Parse(req.Body); }
        catch { return new(400, new { error = "Invalid JSON body." }); }

        var id = json.Value<string>("id");
        var group = json.Value<string>("group");
        var option = json.Value<string>("option");
        var options = json["options"]?.ToObject<List<string>>();
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(group) ||
            (string.IsNullOrWhiteSpace(option) && options is null))
            return new(400, new { error = "Expected { \"id\": string, \"group\": string, \"option\": string } or { ..., \"options\": string[] }." });

        var col = ResolveCollection(json.Value<string>("collection"));
        if (col is not { } c)
            return new(409, new { error = "No active Penumbra collection." });

        var ec = options is not null
            ? _penumbra.SetModSettings(c.Id, id, group, options)
            : _penumbra.SetModSetting(c.Id, id, group, option!);
        if (ec != PenumbraApiEc.Success && ec != PenumbraApiEc.NothingChanged)
            return new(409, new { error = $"Penumbra returned {ec}." });

        var name = _penumbra.ModList().TryGetValue(id, out var n) ? n : id;
        var state = _penumbra.GetState(c.Id, id);
        var meta = _meta.Get(id);
        var selected = _penumbra.CurrentSettings(c.Id, id);
        return new(200, new
        {
            mod = ModDto(id, name, state?.Enabled ?? false, state?.Priority ?? 0, meta),
            group,
            selected = selected.TryGetValue(group, out var sel) ? sel.ToArray() : Array.Empty<string>(),
        });
    }

    private HttpResponse HandleSetEnabled(HttpRequest req)
    {
        JObject json;
        try { json = JObject.Parse(req.Body); }
        catch { return new(400, new { error = "Invalid JSON body." }); }

        var id = json.Value<string>("id");
        var enabled = json.Value<bool?>("enabled");
        if (string.IsNullOrWhiteSpace(id) || enabled is null)
            return new(400, new { error = "Expected { \"id\": string, \"enabled\": bool }." });

        var col = ResolveCollection(json.Value<string>("collection"));
        if (col is not { } c)
            return new(409, new { error = "No active Penumbra collection." });

        // Enable/disable first, then find mods that edit any of the same game files as this mod so
        // the app can warn about conflicts. Only enabling (or changing a setting) can conflict with
        // what is already on; disabling frees files up. Computing this after SetEnabled matters:
        // Penumbra only reports current settings (selected option groups) for enabled mods, and a
        // mod's files usually live in its option groups — asking before enabling returned no
        // applied files and missed the conflict entirely.
        var ec = _penumbra.SetEnabled(c.Id, id, enabled.Value);
        if (ec != PenumbraApiEc.Success && ec != PenumbraApiEc.NothingChanged)
            return new(409, new { error = $"Penumbra returned {ec}." });

        var conflicts = Array.Empty<object>();
        if (enabled.Value)
            conflicts = FindConflicts(c.Id, id);

        var name = _penumbra.ModList().TryGetValue(id, out var n) ? n : id;
        var state = _penumbra.GetState(c.Id, id);
        var meta = _meta.Get(id);
        return new(200, new
        {
            mod = ModDto(id, name, state?.Enabled ?? enabled.Value, state?.Priority ?? 0, meta),
            conflicts,
        });
    }

    /// <summary>
    /// The files a mod actually applies in the collection's current selection: the on-disk
    /// definition (live JSON, or Penumbra's .bak of it) supplies the option->files mapping and
    /// Penumbra's IPC supplies the live selected option names. A mod with no definition file at
    /// all (raw folder mod) falls back to Penumbra's changed-items list, which ignores selection.
    /// </summary>
    private string[] AppliedFiles(string modDirectory, Dictionary<string, List<string>> selected)
    {
        if (_meta.HasDefinition(modDirectory))
            return _meta.AppliedFiles(modDirectory, selected);
        return _penumbra.ChangedItems(modDirectory);
    }

    /// <summary>
    /// Enabled mods in the collection whose actually-applied file redirections overlap the given
    /// mod's. Only the files each mod really contributes (enabled, with its selected options)
    /// count, which matches how Penumbra's own conflict check works; the old
    /// GetChangedItems comparison counted every option and produced false positives.
    /// </summary>
    private object[] FindConflicts(Guid collectionId, string id)
    {
        var mine = AppliedFiles(id, _penumbra.CurrentSettings(collectionId, id));
        if (mine.Length == 0)
            return Array.Empty<object>();

        var mySet = new HashSet<string>(mine, StringComparer.OrdinalIgnoreCase);
        var states = _penumbra.ModStates(collectionId);
        var names = _penumbra.ModList();
        var conflicts = new List<(string Name, object Entry)>();
        foreach (var (otherDir, otherName) in names)
        {
            if (string.Equals(otherDir, id, StringComparison.Ordinal) ||
                !states.TryGetValue(otherDir, out var st) || !st.Enabled)
                continue;

            var otherSelected = _penumbra.CurrentSettings(collectionId, otherDir);
            var theirs = AppliedFiles(otherDir, otherSelected);
            if (theirs.Length == 0)
                continue;
            var shared = theirs.Where(mySet.Contains).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray();
            if (shared.Length == 0)
                continue;

            // The conflict entry only needs name/enabled for the list; the modal loads the
            // conflicting mod's full detail on demand, so skip the meta.json read here.
            conflicts.Add((otherName, new
            {
                mod = ModDto(otherDir, otherName, st.Enabled, st.Priority, new ModMeta.ModMetaEntry(null, null, null, null)),
                shared_items = shared,
            }));
        }

        return conflicts
            .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .Select(c => c.Entry)
            .ToArray();
    }

    private object ModDto(string id, string name, bool enabled, int priority, ModMeta.ModMetaEntry meta) => new
    {
        id,
        name,
        enabled,
        directory = id,
        folder = FolderOf(id),
        version = meta.Version,
        author = meta.Author,
        priority,
        description = meta.Description,
        image = meta.Image,
        images = meta.ExtraImages,
    };

    private static async Task WriteResponseAsync(NetworkStream stream, int status, object payload, string contentType, CancellationToken ct)
    {
        var body = payload is byte[] bytes ? bytes : Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(payload));
        var reason = status switch
        {
            200 => "OK",
            400 => "Bad Request",
            403 => "Forbidden",
            404 => "Not Found",
            409 => "Conflict",
            _ => "Internal Server Error",
        };
        var head =
            $"HTTP/1.1 {status} {reason}\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            "Connection: close\r\n" +
            "\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct).ConfigureAwait(false);
        await stream.WriteAsync(body, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { /* already stopped */ }
        _cts.Dispose();
    }
}
