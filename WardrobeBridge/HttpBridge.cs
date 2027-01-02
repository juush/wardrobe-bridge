using Dalamud.Plugin;
using System.Net;
using System.Net.Sockets;
using System.Text;
using WardrobeBridge.Security;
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
    private readonly JobTracker _jobTracker;
    private readonly ModelCapture _modelCapture;
    private readonly ModMeta _meta;
    private readonly ModFolders _folders;
    private readonly IPluginLog _log;
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly IDataManager _dataManager;
    /// <summary>The shared item-option mapper both the desktop app routes and the phone drawer use.</summary>
    private readonly ItemOptionService _itemOptions;
    /// <summary>The C+ and SimpleHeels legs of an outfit capture/apply (optional; null -> the
    /// legacy 1-leg Glamourer apply and no extra capture data).</summary>
    private readonly CustomizePlus? _customize;
    private readonly SimpleHeels? _heels;
    /// <summary>P2P mod-sync blob cache + synthetic mod ledger (plugin config dir).</summary>
    private readonly SyncStore _syncStore;
    /// <summary>Lazy persistent index of existing Penumbra mod files (have-exchange + local-file resolution).</summary>
    private readonly LocalModIndex _localIndex;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly string? _token;
    private Task? _loop;
    private Task? _modsWatch;

    /// <summary>How often the mod-state watcher compares the default collection's mod list/states.</summary>
    private const int ModsWatchIntervalMs = 2000;

    /// <summary>
    /// Bumped whenever the default collection's mod list or states change (detected by the
    /// background watcher). GET /mods/version reports it so the app can poll cheaply.
    /// </summary>
    private int _modsVersion;
    private string? _modsFingerprint;
    private int _modsWatchErrorLogged;
    /// <summary>Guards the synced outfit list (GET/POST /outfits read/write the same file).</summary>
    private readonly object _outfitsLock = new();
    /// <summary>
    /// The mod list count from the watcher's latest successful tick, or -1 before the watcher
    /// has ever produced one (no watcher, Penumbra absent at startup, or every tick failed).
    /// GET /mods/version reuses it instead of making its own ModList IPC call; -1 falls back
    /// to querying Penumbra directly so the endpoint still works when the watcher is off.
    /// </summary>
    private int _modsWatchCount = -1;
    /// <summary>0 until the tablet's mod-list snapshot has been published once (forces a first
    /// publish even when the fingerprint hasn't changed yet).</summary>
    private int _modsSnapshotBuilt;

    public HttpBridge(Configuration config, Penumbra penumbra, Glamourer glamourer, JobTracker jobTracker, ModelCapture modelCapture, ModMeta meta, ModFolders folders, IPluginLog log, IDalamudPluginInterface pluginInterface, IDataManager dataManager, ItemOptionService? itemOptions = null, CustomizePlus? customize = null, SimpleHeels? heels = null)
    {
        _config = config;
        _pluginInterface = pluginInterface;
        _penumbra = penumbra;
        _glamourer = glamourer;
        _jobTracker = jobTracker;
        _modelCapture = modelCapture;
        _meta = meta;
        _folders = folders;
        _log = log;
        _dataManager = dataManager;
        _itemOptions = itemOptions ?? new ItemOptionService(penumbra, meta, dataManager, log);
        _customize = customize;
        _heels = heels;
        _syncStore = new SyncStore(pluginInterface.ConfigDirectory.FullName);
        _localIndex = new LocalModIndex(pluginInterface.ConfigDirectory.FullName);
        _listener = new TcpListener(IPAddress.Loopback, _config.Port);
        // Per-install API token: persisted in the plugin config folder (and mirrored to
        // <Penumbra config>/wardrobe_token.txt on start / config change so the app can read it).
        _token = BridgeToken.LoadOrCreate(pluginInterface.ConfigDirectory.FullName);
        if (_token is null)
        {
            _log.Warning("Atelier: could not persist the API token; authenticated routes are disabled until the config folder is writable");
            LogRing.Warn("Bridge token could not be persisted — restart the plugin from a writable config folder");
        }
        PublishTokenFile();
    }

    /// <summary>The messenger service (set by the Plugin after both exist): the /sync/pending
    /// + /sync/modfile routes read the mod-send queue and the sender's exported index.</summary>
    private Ui.MessengerService? _messenger;
    internal void AttachMessenger(Ui.MessengerService? messenger) => _messenger = messenger;

    /// <summary>Mirror the token into the Penumbra config folder for the desktop app.</summary>
    private void PublishTokenFile()
    {
        if (_token is null)
            return;
        var dir = _folders.DetectedConfigDir;
        if (string.IsNullOrWhiteSpace(dir))
            return;
        if (!BridgeToken.WriteToFile(dir, _token))
            LogRing.Warn($"Could not write {BridgeToken.FileName} to {dir}");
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
            PublishTokenFile();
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
            // Live mod-state sync: only worth watching when Penumbra is there to talk to.
            if (_penumbra.IsAvailable)
                _modsWatch = Task.Run(() => ModsWatchLoopAsync(_cts.Token));
            // Glamourer status for /status + /job: refreshed off-request (timer) so those routes
            // never touch the framework thread. Opportunistic updates from the Glamourer routes
            // feed the same cache; the timer only covers idle periods.
            _ = Task.Run(() => GlamourerStatusLoopAsync(_cts.Token));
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
                _log.Warning(e, "Atelier: accept error");
                continue;
            }

            _ = Task.Run(() => HandleAsync(client, ct), ct);
        }
    }

    private sealed record HttpRequest(
        string Method,
        string Path,
        Dictionary<string, string> Headers,
        string Body)
    {
        /// <summary>Raw request body bytes (X-Wardrobe-Body-B64: base64 JSON-decoded — the
        /// /sync/blob PUT path; {} when the header is absent or malformed).</summary>
        public byte[] RawBody
        {
            get
            {
                if (!Headers.TryGetValue("X-Wardrobe-Body-B64", out var b64) || string.IsNullOrWhiteSpace(b64))
                    return Array.Empty<byte>();
                try { return Convert.FromBase64String(b64); }
                catch { return Array.Empty<byte>(); }
            }
        }
    }

    private sealed record HttpResponse(int Status, object Payload, string ContentType = "application/json", string? Location = null);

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
                    // async socket timeouts don't fire on slow scans. The Glamourer routes are the
                    // exception: they must not block a pool thread on the framework queue (that
                    // was what made /status + /job time out while a capture ran), so they are
                    // awaited here rather than inside Task.Run.
                    if (TryGetAsyncRoute(req, out var asyncHandler))
                        resp = await asyncHandler().ConfigureAwait(false);
                    else
                        resp = await Task.Run(() => Handle(req), ct).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    _log.Warning(e, "Atelier: handler failed");
                    LogRing.Warn($"Request failed: {e.Message}");
                    resp = new(500, new { error = e.Message });
                }
                await WriteResponseAsync(stream, resp.Status, resp.Payload, resp.ContentType, resp.Location, ct).ConfigureAwait(false);
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                // shutting down
            }
            catch (Exception e)
            {
                _log.Warning(e, "Atelier: request failed");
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

        var parsed = WardrobeBridge.Security.BridgeGuard.ParseRequestHead(head);
        if (parsed is null)
            return null;
        var (method, path, headers) = parsed.Value;

        headers.TryGetValue("Content-Length", out var lenStr);
        if (!WardrobeBridge.Security.BridgeGuard.IsAcceptableContentLength(lenStr, out var contentLength))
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

    /// <summary>
    /// Routes that must be awaited instead of being run inside Task.Run: the Glamourer routes
    /// hop to the game's framework thread and block a pool thread on that hop otherwise. The
    /// admission checks run here exactly as in <see cref="Handle"/> (same order, same replies).
    /// </summary>
    private bool TryGetAsyncRoute(HttpRequest req, out Func<Task<HttpResponse>> handler)
    {
        handler = null!;
        if (!IsAllowedRequest(req))
        {
            handler = () => Task.FromResult(new HttpResponse(403, new { error = "Forbidden." }));
            return true;
        }
        if (_admissionStatus(req) == 401)
        {
            handler = () => Task.FromResult(Unauthorized());
            return true;
        }
        // Same heartbeat touch as the sync path: an admitted async request (Glamourer routes)
        // also proves the app is alive.
        AppHeartbeat.Touch();

        if (req.Method == "GET" && req.Path == "/glamourer/state")
        {
            handler = HandleGlamourerStateAsync;
            return true;
        }
        if (req.Method == "POST" && req.Path == "/glamourer/apply")
        {
            handler = () => HandleGlamourerApplyAsync(req);
            return true;
        }
        if (req.Method == "POST" && req.Path == "/glamourer/revert")
        {
            handler = HandleGlamourerRevertAsync;
            return true;
        }
        if (req.Method == "POST" && req.Path == "/outfits/capture")
        {
            handler = HandleOutfitsCaptureAsync;
            return true;
        }
        if (req.Method == "POST" && req.Path == "/sync/live/capture")
        {
            handler = HandleSyncLiveCaptureAsync;
            return true;
        }
        return false;
    }

    private HttpResponse Handle(HttpRequest req)
    {
        if (!IsAllowedRequest(req))
            return new(403, new { error = "Forbidden." });

        // The token gate: everything except GET /status and GET /token needs the
        // X-Wardrobe-Token header. A local process without the user's config folder cannot
        // call mod/glamourer/notify routes. 401 (not 403) so the app can tell "stale token"
        // apart from a Host/Origin refusal and re-read the token file.
        if (_admissionStatus(req) == 401)
            return Unauthorized();
        // Admitted request -> the desktop app is talking to us right now. The messenger reads
        // this heartbeat so link chips render their waiting state when the app is away.
        AppHeartbeat.Touch();

        if (req.Method == "GET" && req.Path == "/token")
            return new(200, new { token = _token ?? string.Empty });
        if (req.Method == "GET" && req.Path == "/status")
            return new(200, Status(QueryParam(req, "collection")));
        if (req.Method == "GET" && req.Path == "/config")
            return new(200, ConfigInfo());
        if (req.Method == "POST" && req.Path == "/config")
            return HandleSetConfig(req);
        if (req.Method == "GET" && req.Path == "/mods")
            return new(200, Mods(QueryParam(req, "collection")));
        if (req.Method == "GET" && req.Path == "/mods/version")
            return new(200, ModsVersion());
        if (req.Method == "POST" && req.Path == "/mods/rescan")
        {
            // Drop cached metadata so every mod's meta.json and image folders are re-read.
            _meta.ClearCache();
            _itemOptions.Refresh();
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
        if (req.Method == "GET" && req.Path == "/mods/changed-items")
            return HandleModChangedItems(req);
        if (req.Method == "GET" && req.Path == "/mods/item-options")
            return HandleModItemOptions(req);
        if (req.Method == "POST" && req.Path == "/mods/item-options/apply")
            return HandleApplyModItemOption(req);
        if (req.Method == "GET" && req.Path == "/mods/resolve-items")
            return HandleModResolveItems(req);
        if (req.Method == "GET" && req.Path == "/mods/image")
            return HandleModImage(req);
        if (req.Method == "GET" && req.Path == "/items/lookup")
            return HandleItemsLookup(req);
        if (req.Method == "GET" && req.Path == "/items/icon")
            return HandleItemIcon(req);
        if (req.Method == "GET" && req.Path == "/items/customize-icon")
            return HandleCustomizeIcon(req);
        if (req.Method == "GET" && req.Path == "/items/by-slot")
            return HandleItemsBySlot(req);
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
        if (req.Method == "POST" && req.Path == "/mods/reload")
            return HandleReloadMod(req);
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
        // The three /glamourer/{state,apply,revert} routes never reach here: TryGetAsyncRoute
        // claims them first so they can be awaited without blocking a pool thread.
        if (req.Method == "GET" && req.Path == "/glamourer/model")
            return new(200, _modelCapture.CaptureJson());
        if (req.Method == "GET" && req.Path == "/job")
            return HandleJob();
        if (req.Method == "GET" && req.Path == "/logs")
            return new(200, new { lines = LogRing.Snapshot() });
        if (req.Method == "GET" && req.Path == "/ffxiv/logs")
            return new(200, FfxivLogs.Build(_pluginInterface));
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
        // Messenger marketplace links clicked on the tablet -> the desktop app drains them,
        // opens each in the built-in Browser and acks the ids it consumed. Same shape as the
        // /kupo/pending pair: GET returns a COPY (polling never drains), POST /ack removes.
        if (req.Method == "GET" && req.Path == "/links/pending")
            return new(200, new { links = Ui.PendingLinks.Snapshot() });
        if (req.Method == "POST" && req.Path == "/links/pending/ack")
        {
            try
            {
                var doc = JObject.Parse(req.Body ?? "{}");
                var ids = (doc["ids"] as JArray)?.Select(t => t.ToString()).Where(s => s.Length > 0) ?? Enumerable.Empty<string>();
                Ui.PendingLinks.Ack(ids);
                return new(200, new { ok = true });
            }
            catch { return new(400, new { error = "Invalid JSON body." }); }
        }
        // The desktop app resolved a queued link in the background (page title from the page's
        // OG tags) — feed it to the chip's metadata cache so the chip shows the title without
        // the plugin fetching the page itself. Each entry's URL is validated against the
        // marketplace policy before anything reaches the cache; the image URL is validated too
        // (audit F-07) so the cache only ever holds marketplace-host image strings, and the
        // entry count is capped (audit F-08) so a runaway push can't grow the dictionary.
        if (req.Method == "POST" && req.Path == "/links/meta")
        {
            try
            {
                var doc = JObject.Parse(req.Body ?? "{}");
                var entries = (doc["entries"] as JArray) ?? new JArray();
                var batch = entries.Select(e =>
                    ((string? Url, string? Title, string? Image))(e["url"]?.ToString(), e["title"]?.ToString(), e["image"]?.ToString()));
                foreach (var (url, title, image) in LinkMetaCache.SanitizeBatch(batch))
                    LinkMetaCache.Shared.AbsorbExternal(url, title, image, DateTime.UtcNow);
                return new(200, new { ok = true });
            }
            catch { return new(400, new { error = "Invalid JSON body." }); }
        }
        // Embed card "Download with Wardrobe" requests: GET returns a COPY (polling never
        // drains), POST /ack removes. The app stages the archive and shows its confirm modal.
        if (req.Method == "GET" && req.Path == "/downloads/pending")
            return new(200, new { downloads = Ui.PendingLinks.DownloadSnapshot() });
        if (req.Method == "POST" && req.Path == "/downloads/pending/ack")
        {
            try
            {
                var doc = JObject.Parse(req.Body ?? "{}");
                var ids = (doc["ids"] as JArray)?.Select(t => t.ToString()).Where(s => s.Length > 0) ?? Enumerable.Empty<string>();
                Ui.PendingLinks.AckDownloads(ids);
                return new(200, new { ok = true });
            }
            catch { return new(400, new { error = "Invalid JSON body." }); }
        }
        if (req.Method == "GET" && req.Path == "/outfits")
            return HandleOutfitsList();
        if (req.Method == "POST" && req.Path == "/outfits")
            return HandleOutfitsUpsert(req);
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
        // P2P mod-sync storage routes (app data plane hands verified blobs + manifests here).
        if (req.Method == "GET" && req.Path == "/sync/have")
            return HandleSyncHave(req);
        if (req.Method == "GET" && req.Path == "/sync/index")
            return HandleSyncIndex(req);
        if (req.Method == "PUT" && req.Path == "/sync/blob")
            return HandleSyncBlob(req);
        if (req.Method == "POST" && req.Path == "/sync/assemble")
            return HandleSyncAssemble(req);
        if (req.Method == "POST" && req.Path == "/sync/receive-outfit")
            return HandleSyncReceiveOutfit(req);
        if (req.Method == "GET" && req.Path == "/sync/gc")
            return new(200, new { ok = true, reclaimable = _syncStore.GcPlan().Reclaimable, bytes = _syncStore.GcPlan().ReclaimableBytes });
        if (req.Method == "POST" && req.Path == "/sync/gc")
            return HandleSyncGc(req);
        if (req.Method == "GET" && req.Path == "/sync/status")
            return new(200, new { ok = true, blobs = _syncStore.OnDiskHashes().Count, bytes = _syncStore.CacheBytes(), cap_bytes = _config.SyncStorageCapBytes > 0 ? _config.SyncStorageCapBytes : BlobStore.DefaultCapBytes, mods = _syncStore.TrackedMods().Count });
        if (req.Method == "GET" && req.Path == "/sync/live/state")
            return HandleSyncLiveState();
        if (req.Method == "GET" && req.Path == "/sync/pending")
            return HandleSyncPending();
        if (req.Method == "POST" && req.Path == "/sync/pending/ack")
            return HandleSyncPendingAck(req);
        if (req.Method == "GET" && req.Path == "/sync/modfile")
            return HandleSyncModFile(req);
        if (req.Method == "GET" && req.Path == "/sync/modfile/sender")
            return HandleSyncModFileSender(req);

        return new(404, new { error = "Not found." });
    }

    /// <summary>
    /// Rejects the whole /notify with 400 when any URL the tablet would fetch is not an
    /// allowlisted https URL. The tablet's own downloaders re-validate as a second layer, but
    /// refusing the payload up front keeps a bad URL out of the feed/profile/font stores.
    /// </summary>
    private static string? InvalidNotifyUrl(JObject json)
    {
        var fields = new List<(string, string, string?)>();
        foreach (var key in new[] { "aetherlens_feed", "tablet_profiles" })
        {
            if (json[key] is not JArray arr) continue;
            foreach (var item in arr.OfType<JObject>())
            {
                fields.Add((key, "image_url", item["image_url"]?.ToString()));
                fields.Add((key, "avatar_url", item["avatar_url"]?.ToString()));
            }
        }
        if (json["kupo_feed"] is JObject kupo)
        {
            foreach (var tab in new[] { "following", "community", "trending" })
            {
                if (kupo[tab] is not JArray arr) continue;
                foreach (var item in arr.OfType<JObject>())
                    fields.Add(($"kupo_feed.{tab}", "avatar_url", item["avatar_url"]?.ToString()));
            }
        }
        // The signed-in user's own picture: the /notify "user" object carries the avatar URL the
        // notification panel's header bubble shows (Ui/ProfileAvatar).
        if (json[ProfileAvatarCache.NotifyKey] is JObject userObj)
            fields.Add((ProfileAvatarCache.NotifyKey, "avatar_url", userObj["avatar_url"]?.ToString()));
        var bad = UrlValidator.FirstInvalidNotifyUrl(Array.Empty<string>(), fields);
        if (bad is not null)
            return bad;
        if (json["tablet_font"] is JObject fontObj)
        {
            var family = fontObj["family"]?.ToString();
            if (!string.IsNullOrWhiteSpace(family))
            {
                var first = family.Split(',')[0].Trim().Trim('"', '\'').Trim();
                if (first.Length > 64 || first.Any(c => char.IsControl(c)))
                    return $"tablet_font.family: {family}";
            }
        }
        return null;
    }

    private HttpResponse HandleNotify(HttpRequest req)
    {
        JObject json;
        try { json = JObject.Parse(req.Body); }
        catch { return new(400, new { error = "Invalid JSON body." }); }

        var badUrl = InvalidNotifyUrl(json);
        if (badUrl is not null)
        {
            LogRing.Warn($"Notify rejected: URL not allowed: {badUrl}");
            return new(400, new { error = $"URL not allowed: {badUrl}" });
        }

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
        // The signed-in user's own profile: only the picture bubble's inputs (the display
        // name + avatar URL the app already has for the account) — no new collection.
        if (json[ProfileAvatarCache.NotifyKey] is JObject userObj)
        {
            var avatarUrl = userObj["avatar_url"]?.ToString() ?? "";
            var displayName = userObj["display_name"]?.ToString() ?? "";
            Ui.ProfileAvatar.Set(avatarUrl, displayName);
            // The user's own profile id: the panel's profile-bubble click opens the user's own
            // profile card through it (ProfileStore.Open -> /profile/requests).
            Ui.ProfileAvatar.SetUser(userObj["id"]?.ToString());
            LogRing.Info($"Notify: user avatar={(avatarUrl.Length > 0 ? "set" : "none")}");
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
                    CropX = NotifyFloat(item, "crop_x"),
                    CropY = NotifyFloat(item, "crop_y"),
                    CropW = NotifyFloat(item, "crop_w"),
                    CropH = NotifyFloat(item, "crop_h"),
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
                _config.TabletThemeCardStyle = null;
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
                var cardStyle = themeObj["cardStyle"]?.ToString();
                var custom = Ui.AppTheme.FromHex(bg, primary, secondary, accent, text, cardStyle);
                Ui.AppTheme.Custom = custom;
                if (custom is not null)
                {
                    _config.TabletThemeBackground = bg;
                    _config.TabletThemePrimary = primary;
                    _config.TabletThemeSecondary = secondary;
                    _config.TabletThemeAccent = accent;
                    _config.TabletThemeText = text;
                    _config.TabletThemeCardStyle = cardStyle;
                    _config.Save(_pluginInterface);
                }
                LogRing.Info($"Notify: tablet_theme={(custom is null ? "invalid" : "custom")}");
            }
        }
        return new(200, new { ok = true });
    }

    /// <summary>The normalized property name: case and underscores ignored, so snake_case
    /// (notify push: crop_x) and PascalCase (GET /aetherlens/feed serialised by Newtonsoft:
    /// CropX) both resolve.</summary>
    private static string NormalizeNotifyKey(string name) => name.Replace("_", "").ToLowerInvariant();

    /// <summary>A nullable float property on a notify item by its snake_case name (null when
    /// absent, JSON null, or not a number). The crop fractions (crop_x/crop_y/crop_w/crop_h)
    /// are omitted/null for posts without a crop; validity is checked at draw time by
    /// Security/ImageCrop.UvRect.</summary>
    private static float? NotifyFloat(JObject item, string name)
    {
        var wanted = NormalizeNotifyKey(name);
        foreach (var prop in item.Properties())
        {
            if (NormalizeNotifyKey(prop.Name) != wanted) continue;
            var token = prop.Value;
            if (token.Type == JTokenType.Integer || token.Type == JTokenType.Float)
                return token.Value<float>();
            return null;
        }
        return null;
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

    /// <summary>
    /// POST /glamourer/apply -> { state: JObject, lock?: bool, outfit_id?: string, customize?:
    /// object, heels?: string, clear_heels?: bool, clear_customize?: bool } is the outfit apply
    /// pipeline, three legs in <see cref="OutfitExtras.ApplyOrder"/> order: Glamourer ->
    /// Customize+ -> SimpleHeels. Each leg reports its own result under "legs"; the top-level
    /// "ok" is true when every leg that ran succeeded.
    ///
    /// Leg 1 (Glamourer) requires "state" as before. Legs 2/3 get their payload from the
    /// request's "customize"/"heels" keys when present, else from the stored outfit identified
    /// by "outfit_id" (OutfitStore's optional v2 keys). Old outfits without those keys skip
    /// those legs gracefully (ok:true, skipped:true, reason:"no_*_data").
    ///
    /// C+ leg: skipped when there is no shape / it is empty (no bones); applied via
    /// SetTemporaryProfileOnCharacter; clear_customize (opt-in) deletes the temporary profile.
    /// Heels leg: skipped when no heels data and clear_heels is false; applied via
    /// SimpleHeels.RegisterPlayer (captured portable snapshot + injected HeelsConfig); the
    /// config-file fallback reports state:"pending_restart" (SimpleHeels reads its file only at
    /// startup); clear_heels (opt-in, default false) calls UnregisterPlayer instead.
    ///
    /// Response: { ok, available, error, legs: [ { leg, ok, skipped, error, state, reason } ],
    ///   glamourer: { ok, available, error }, customize: {...}, heels: {...} }.
    /// The top-level "error" is the first failed leg's error; "available" is Glamourer's.
    /// Awaited (never blocks a pool thread on the framework hop).
    /// </summary>
    private async Task<HttpResponse> HandleGlamourerApplyAsync(HttpRequest req)
    {
        JObject json;
        try { json = JObject.Parse(req.Body); }
        catch { return new(400, new { error = "Invalid JSON body." }); }

        if (json["state"] is not JObject state)
            return new(400, new { error = "Expected { \"state\": { ... } }." });

        var lockState = json.Value<bool?>("lock") ?? false;
        var clearHeels = json.Value<bool?>("clear_heels") ?? false;
        var clearCustomize = json.Value<bool?>("clear_customize") ?? false;

        // Extras: request payload wins over the stored outfit (outfit_id) for each leg.
        System.Text.Json.JsonElement? reqCustomize = null;
        string? reqHeels = null;
        var hasReqCustomize = false;
        var hasReqHeels = false;
        if (json["customize"] is JToken czToken && czToken.Type != JTokenType.Null)
        {
            reqCustomize = OutfitExtras.ParseCustomize(czToken.ToString(Formatting.None));
            hasReqCustomize = true;
        }
        if (json["heels"] is JToken hToken && hToken.Type != JTokenType.Null)
        {
            reqHeels = hToken.Type == JTokenType.String ? hToken.Value<string>() : hToken.ToString(Formatting.None);
            hasReqHeels = true;
        }
        System.Text.Json.JsonElement? storedCustomize = null;
        string? storedHeels = null;
        var outfitId = json.Value<string>("outfit_id");
        if (!string.IsNullOrWhiteSpace(outfitId) && (!hasReqCustomize || !hasReqHeels))
        {
            List<OutfitStore.Outfit> storedOutfits;
            lock (_outfitsLock) storedOutfits = OutfitStore.Load(ConfigDir);
            var stored = storedOutfits.FirstOrDefault(o => string.Equals(o.Id, outfitId, StringComparison.Ordinal));
            if (stored is not null)
            {
                if (!hasReqCustomize) storedCustomize = stored.Customize;
                if (!hasReqHeels) storedHeels = stored.Heels;
            }
        }
        var customize = hasReqCustomize ? reqCustomize : storedCustomize;
        var heelsJson = hasReqHeels ? reqHeels : storedHeels;

        // Leg 1: Glamourer.
        var (gError, gOk, gAvailable) = await _glamourer.ApplyStateAsync(state, lockState).ConfigureAwait(false);
        var gLeg = new OutfitExtras.LegResult(gOk, gError);

        // Leg 2: Customize+ (decide first, then apply; the decision encodes skip/validate/clear).
        var cLeg = OutfitExtras.LegResult.Skip("no_customize_data");
        if (clearCustomize)
        {
            if (_customize is null)
                cLeg = OutfitExtras.LegResult.Fail("Customize+ is not available.");
            else
            {
                var (ce, co, _) = await _customize.DeleteTemporaryAsync().ConfigureAwait(false);
                cLeg = new OutfitExtras.LegResult(co, ce, co ? "clear" : null);
            }
        }
        else
        {
            // Decide with pluginAvailable=true so the shape is validated and the shape checks
            // run before touching IPC; the wrapper reports availability itself.
            var decision = OutfitExtras.DecideCustomize(customize, pluginAvailable: true);
            if (!decision.Skipped && decision.Ok && customize is { ValueKind: System.Text.Json.JsonValueKind.Object } czShape)
            {
                if (_customize is null)
                    cLeg = OutfitExtras.LegResult.Fail("Customize+ is not available.");
                else
                {
                    var flat = OutfitExtras.FlattenCustomize(czShape);
                    if (flat is null)
                        cLeg = OutfitExtras.LegResult.Fail("Customize shape could not be flattened.");
                    else
                    {
                        var (ce, co, _) = await _customize.ApplyTemporaryAsync(flat.Value).ConfigureAwait(false);
                        cLeg = new OutfitExtras.LegResult(co, ce, co ? "ipc" : null);
                    }
                }
            }
            else
            {
                cLeg = decision;
            }
        }
        var customizeAvailable = _customize is not null;

        // Leg 3: SimpleHeels. pluginAvailable=true here so the decision only encodes the path
        // and validation; the wrapper reports availability itself (and the file fallback).
        var hd = OutfitExtras.DecideHeels(heelsJson, clearHeels, pluginAvailable: true);
        var heelsAvailable = _heels is not null;
        var hLeg = hd.Ok
            ? (hd.Path == OutfitExtras.HeelsPath.Skip
                ? OutfitExtras.LegResult.Skip(hd.Reason)
                : OutfitExtras.LegResult.Success())
            : OutfitExtras.LegResult.Fail(hd.Error!);
        if (hd.Ok && hd.Path != OutfitExtras.HeelsPath.Skip)
        {
            if (_heels is null)
                hLeg = OutfitExtras.LegResult.Fail("SimpleHeels is not available.");
            else if (hd.Path == OutfitExtras.HeelsPath.IpcUnregister)
            {
                var (he, ho) = await _heels.ClearAsync().ConfigureAwait(false);
                hLeg = new OutfitExtras.LegResult(ho, he, ho ? "clear" : null);
            }
            else if (heelsJson is not null)
            {
                var (he, ho, heelsState) = await _heels.ApplyAsync(heelsJson).ConfigureAwait(false);
                hLeg = new OutfitExtras.LegResult(ho, he, heelsState);
            }
        }

        var legs = new (string Leg, OutfitExtras.LegResult R)[]
        {
            (OutfitExtras.ApplyOrder[0], gLeg),
            (OutfitExtras.ApplyOrder[1], cLeg),
            (OutfitExtras.ApplyOrder[2], hLeg),
        };
        var allOk = legs.All(l => l.R.Ok);
        // A skipped heels leg with a reason but no error is an unavailable/skip: ok already true.
        var firstError = legs.FirstOrDefault(l => !l.R.Ok).R.Error;
        return new(200, new
        {
            ok = allOk,
            available = gAvailable,
            error = firstError,
            legs = legs.Select(l => new
            {
                leg = l.Leg,
                ok = l.R.Ok,
                skipped = l.R.Skipped,
                error = l.R.Error,
                state = l.R.State,
                reason = l.R.Skipped ? l.R.State : null,
            }).ToArray(),
            glamourer = new { ok = gLeg.Ok, available = gAvailable, error = gLeg.Error },
            customize = new { ok = cLeg.Ok, skipped = cLeg.Skipped, available = customizeAvailable, error = cLeg.Error, state = cLeg.State },
            heels = new { ok = hLeg.Ok, skipped = hLeg.Skipped, available = heelsAvailable, error = hLeg.Error, state = hLeg.State, pending_restart = hLeg.State == "pending_restart" },
        });
    }

    /// <summary>
    /// POST /outfits/capture -> captures the local player's full outfit state in one call:
    /// { ok, available, character, state: JObject|null, customize: object|null, heels: string|null,
    ///   errors: { glamourer?, customize?, heels? } }. Glamourer's state is the same shape
    /// GET /glamourer/state returns; the C+ shape is the flattened IPC profile (null when no
    /// active profile); heels is the portable subset + HeelsConfig JSON string (<see
    /// cref="HeelsExtras"/>, null when SimpleHeels is absent or the character has no entry —
    /// never creates one). Each leg's error is non-fatal: a capture succeeds with whatever
    /// legs answered. The app attaches customize/heels to the outfit it saves via POST /outfits.
    /// </summary>
    private async Task<HttpResponse> HandleOutfitsCaptureAsync()
    {
        var errors = new Dictionary<string, string?>();
        var (gAvailable, character, gError, state) = await _glamourer.CurrentStateAsync().ConfigureAwait(false);
        if (gError is not null) errors["glamourer"] = gError;
        System.Text.Json.JsonElement? customize = null;
        if (_customize is not null)
        {
            var (cAvail, cError, profile) = await _customize.CurrentProfileAsync().ConfigureAwait(false);
            if (cError is not null) errors["customize"] = cError;
            if (profile is not null)
            {
                var flat = OutfitExtras.FlattenCustomize(profile.Value);
                if (flat is not null && !OutfitExtras.IsEmptyCustomize(flat))
                    customize = flat;
            }
            else if (!cAvail && !errors.ContainsKey("customize"))
            {
                errors["customize"] = "Customize+ is not available.";
            }
        }
        string? heels = null;
        if (_heels is not null)
        {
            var (hAvail, hError, subsetJson) = await _heels.CaptureAsync().ConfigureAwait(false);
            if (hError is not null) errors["heels"] = hError;
            heels = subsetJson;
        }
        return new(200, new
        {
            ok = state is not null,
            available = gAvailable,
            character,
            state,
            // Newtonsoft (JsonConvert.SerializeObject) would serialise a System.Text.Json
            // JsonElement as its .NET shape ({"ValueKind":1}); convert the flattened C+
            // profile to a JObject so the response carries the real profile JSON.
            customize = OutfitExtras.ToNewtonsoft(customize),
            heels,
            errors = errors is { Count: > 0 } ? errors : null,
        });
    }

    /// <summary>
    /// POST /sync/live/capture → the live-mirror SENDER's worn-state capture: behaves like
    /// POST /outfits/capture (Glamourer state + flattened Customize+ profile + SimpleHeels
    /// subset) and additionally returns the hash of the hash-relevant view
    /// (<see cref="LiveMirror.HashOf"/>) plus the current job abbreviation and the cache cap
    /// facts the app needs for its cap guard. The app's live-mirror sender compares the hash and
    /// only emits a generation when it changed.
    /// </summary>
    private async Task<HttpResponse> HandleSyncLiveCaptureAsync()
    {
        var errors = new Dictionary<string, string?>();
        var (gAvailable, character, gError, state) = await _glamourer.CurrentStateAsync().ConfigureAwait(false);
        if (gError is not null) errors["glamourer"] = gError;
        System.Text.Json.JsonElement? customize = null;
        if (_customize is not null)
        {
            var (cAvail, cError, profile) = await _customize.CurrentProfileAsync().ConfigureAwait(false);
            if (cError is not null) errors["customize"] = cError;
            if (profile is not null)
            {
                var flat = OutfitExtras.FlattenCustomize(profile.Value);
                if (flat is not null && !OutfitExtras.IsEmptyCustomize(flat))
                    customize = flat;
            }
            else if (!cAvail && !errors.ContainsKey("customize"))
            {
                errors["customize"] = "Customize+ is not available.";
            }
        }
        string? heels = null;
        if (_heels is not null)
        {
            var (hAvail, hError, subsetJson) = await _heels.CaptureAsync().ConfigureAwait(false);
            if (hError is not null) errors["heels"] = hError;
            heels = subsetJson;
        }
        var jobId = _jobTracker.CurrentJobId;
        var job = jobId.HasValue ? Security.Jobs.Abbreviation(jobId.Value) : null;
        string? hash = null;
        if (state is not null)
        {
            try
            {
                var design = System.Text.Json.JsonDocument.Parse(state.ToString(Formatting.None)).RootElement.Clone();
                var designEl = (System.Text.Json.JsonElement?)design;
                hash = LiveMirror.HashOf(LiveCapture.ToLite(designEl, customize, heels, job));
            }
            catch (Exception e)
            {
                errors["hash"] = e.Message;
            }
        }
        return new(200, new
        {
            ok = state is not null,
            available = gAvailable,
            character,
            state,
            // Same JsonElement -> JObject conversion as /outfits/capture: the response is
            // serialized by Newtonsoft, which would otherwise emit {"ValueKind":1} here.
            customize = OutfitExtras.ToNewtonsoft(customize),
            heels,
            job,
            hash,
            errors = errors is { Count: > 0 } ? errors : null,
        });
    }

    /// <summary>GET /sync/live/state → the live-mirror receiver's cap facts: cache bytes so
    /// far, the effective cap (config cap, or the BlobStore default when 0), and whether a
    /// pair mirror is paused by the cap. Pushed by the plugin when a cap pause flips.</summary>
    /// <summary>GET /sync/pending -> the mod-send queue rows (receiver offers the user accepted
    /// in game + sender offers the peer accepted). The app polls this, runs the relay data
    /// plane per row and acks. Camel-case row shape matches lib/sync-mod-send.ts PendingModSend.</summary>
    private HttpResponse HandleSyncPending()
    {
        var q = _messenger?.ModSendQueue;
        if (q is null)
            return new(200, new { ok = true, pending = Array.Empty<object>() });
        var rows = q.Rows.Select(r => new
        {
            tx = r.Tx,
            peer = r.Peer,
            mod = r.Mod,
            author = r.Author,
            files = r.Files,
            bytes = r.Bytes,
            capBytes = r.CapBytes,
            channel = r.Channel,
            keyHex = r.KeyHex,
            folder = r.Folder,
            incoming = r.Incoming,
        }).ToList();
        return new(200, new { ok = true, pending = rows });
    }

    /// <summary>POST /sync/pending/ack { tx, outcome } -> the app is done with a row (done,
    /// failed, declined, cancelled all clear it; the plugin never re-offers an acked tx).</summary>
    private HttpResponse HandleSyncPendingAck(HttpRequest req)
    {
        JObject json;
        try { json = JObject.Parse(req.Body); }
        catch { return new(400, new { error = "Invalid JSON body." }); }
        var tx = json.Value<string>("tx");
        if (string.IsNullOrWhiteSpace(tx) || !TransferEnvelopes.IsValidTransferId(tx))
            return new(400, new { error = "Expected { tx: transfer id, outcome?: string }." });
        var removed = _messenger?.ModSendQueue.Ack(tx!) ?? false;
        return new(200, new { ok = true, removed });
    }

    /// <summary>GET /sync/modfile?mod=&lt;folder&gt;&amp;hash=&lt;sha256&gt; -> the SENDER's file
    /// bytes (the sender-side app driver's readFile). Resolution is hash-only through the
    /// sender's exported index (<see cref="ModSendStore"/>): the plugin never reads a path a
    /// request names, only hashes of the mod it actually offered. 404 unknown hash/folder.</summary>
    private HttpResponse HandleSyncModFile(HttpRequest req)
    {
        var folder = QueryParam(req, "mod");
        var hash = QueryParam(req, "hash");
        var path = _messenger?.ModSend.ResolvePath(folder, hash);
        if (path is null)
            return new(404, new { error = "no such offered file" });
        try
        {
            var bytes = File.ReadAllBytes(path);
            return new(200, bytes, "application/octet-stream");
        }
        catch (Exception e)
        {
            _log.Warning(e, "Atelier: mod file read failed");
            return new(410, new { error = "mod file unavailable" });
        }
    }

    /// <summary>GET /sync/modfile/sender?tx=&lt;tx&gt; -> the sender-side key + manifest for an
    /// outgoing offer the peer accepted: { keyHex, manifest: {mods:[...]}, folder }. The app's
    /// runSender reads each file through /sync/modfile by hash and folder. 404 when the offer
    /// is gone (ended/cancelled).</summary>
    private HttpResponse HandleSyncModFileSender(HttpRequest req)
    {
        var tx = QueryParam(req, "tx");
        if (string.IsNullOrWhiteSpace(tx) || !TransferEnvelopes.IsValidTransferId(tx))
            return new(400, new { error = "Expected ?tx=<transfer id>." });
        var row = _messenger?.ModSendQueue.ForTx(tx!);
        if (row is null || row.Incoming)
            return new(404, new { error = "no outgoing offer for that transfer." });
        var entry = _messenger!.ModSend.ForPeer(row.Peer);
        if (entry is null)
            return new(404, new { error = "no exported mod for that transfer." });
        // The manifest the exporter produced is rebuilt from the exported index (same files,
        // same hashes/sizes/game paths); the app needs the file list to drive the have-exchange.
        var manifest = new TransferManifest();
        var mod = new TransferManifest.ModEntry { Name = entry.Name, Author = entry.Author };
        foreach (var (hash, fullPath) in entry.PathByHash)
        {
            long size;
            try { size = new FileInfo(fullPath).Length; }
            catch { return new(410, new { error = "mod file unavailable" }); }
            var gamePath = entry.GamePaths.TryGetValue(hash, out var gp) ? gp : "";
            if (string.IsNullOrEmpty(gamePath)) continue;
            mod.Files.Add(new TransferManifest.FileEntry { Hash = hash, Size = size, GamePath = gamePath });
        }
        manifest.Mods.Add(mod);
        var validated = TransferManifest.Validate(manifest, out var error);
        if (validated is null)
            return new(409, new { error = error ?? "invalid manifest" });
        return new(200, new
        {
            ok = true,
            keyHex = row.KeyHex,
            folder = entry.FolderName,
            manifest = new
            {
                versionNumber = TransferManifest.Version,
                mods = validated.Mods.Select(m => new
                {
                    name = m.Name,
                    author = m.Author,
                    version = m.Version,
                    files = m.Files.Select(f => new { hash = f.Hash, size = f.Size, gamePath = f.GamePath }).ToList(),
                }).ToList(),
            },
        });
    }

    private HttpResponse HandleSyncLiveState()
    {
        var cap = _config.SyncStorageCapBytes > 0 ? _config.SyncStorageCapBytes : BlobStore.DefaultCapBytes;
        return new(200, new
        {
            ok = true,
            cache_bytes = _syncStore.CacheBytes(),
            cap_bytes = cap,
        });
    }

    /// <summary>POST /glamourer/revert -> reverts the local player's Glamourer state to the game's own gear.</summary>
    private async Task<HttpResponse> HandleGlamourerRevertAsync()
    {
        var (error, ok, available) = await _glamourer.RevertStateAsync().ConfigureAwait(false);
        if (!ok)
            return new(200, new { ok = false, available, error });
        return new(200, new { ok = true, available = true, error = (string?)null });
    }

    /// <summary>
    /// GET /job -> { ok, job_id, job, available }. ClassJob sheet row id of the local player.
    /// `available` is the cached Glamourer status — no framework hop from this route.
    /// </summary>
    private HttpResponse HandleJob()
    {
        var jobId = _jobTracker.CurrentJobId;
        return new(200, new
        {
            ok = jobId.HasValue,
            job_id = jobId,
            job = jobId.HasValue ? Security.Jobs.Abbreviation(jobId.Value) : null,
            available = _glamourer.StatusCache.Available,
        });
    }

    /// <summary>
    /// GET /glamourer/state -> the local player's current Glamourer state. One serialised,
    /// asynchronous framework hop for availability + character + state (no double-hop, no
    /// blocking wait). The availability/character result feeds the status cache so /status and
    /// /job never need this route to have run first.
    /// </summary>
    private async Task<HttpResponse> HandleGlamourerStateAsync()
    {
        try
        {
            var (available, character, error, state) = await _glamourer.CurrentStateAsync().ConfigureAwait(false);
            return new(200, new { available, character, error, state });
        }
        catch (Exception e)
        {
            _log.Warning(e, "Atelier: glamourer state failed");
            return new(200, new { available = true, character = _glamourer.StatusCache.Character, error = e.Message, state = (JObject?)null });
        }
    }

    /// <summary>
    /// GET /outfits -> the synced outfit list as a bare JSON array of Outfit objects (the desktop
    /// app's localStorage shape: id, name, mods, design, job, autoApply, createdAt, updatedAt).
    /// The desktop app owns outfits; this is its bridge-side mirror, persisted in the plugin config
    /// directory so it survives a plugin reload.
    /// </summary>
    private HttpResponse HandleOutfitsList()
    {
        lock (_outfitsLock)
        {
            var list = OutfitStore.Load(ConfigDir);
            // Written as pre-serialised JSON bytes: WriteResponseAsync passes byte[] through
            // untouched, so the bare array reaches the client without a second encode.
            return new(200, Encoding.UTF8.GetBytes(OutfitStore.ToJson(list)));
        }
    }

    /// <summary>
    /// POST /outfits -> upsert one outfit by id (body = one outfit object), or several (body = an
    /// array). Returns the merged list as { outfits: [...] } so the caller sees what was kept.
    /// Malformed payloads are rejected with 400 ({ error }) rather than silently dropped: an
    /// outfit without a non-empty string id, or with wrong-typed fields, fails the request.
    /// </summary>
    private HttpResponse HandleOutfitsUpsert(HttpRequest req)
    {
        System.Text.Json.JsonDocument doc;
        try { doc = System.Text.Json.JsonDocument.Parse(string.IsNullOrWhiteSpace(req.Body) ? "null" : req.Body); }
        catch { return new(400, new { error = "Invalid JSON body." }); }
        using (doc)
        {
            var root = doc.RootElement;
            var incoming = new List<Security.OutfitStore.Outfit>();
            if (root.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var item in root.EnumerateArray())
                {
                    var parsed = OutfitStore.TryParse(item);
                    if (parsed is null)
                        return new(400, new { error = "Expected outfit objects with a non-empty string id." });
                    incoming.Add(parsed);
                }
            }
            else if (root.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                var parsed = OutfitStore.TryParse(root);
                if (parsed is null)
                    return new(400, new { error = "Expected outfit objects with a non-empty string id." });
                incoming.Add(parsed);
            }
            else
            {
                return new(400, new { error = "Expected an outfit object or an array of outfit objects." });
            }

            lock (_outfitsLock)
            {
                var existing = OutfitStore.Load(ConfigDir);
                var merged = OutfitStore.Merge(existing, incoming);
                if (!OutfitStore.Save(ConfigDir, merged))
                {
                    _log.Warning("Atelier: could not save the synced outfit list");
                    return new(500, new { error = "Could not save outfits." });
                }
                LogRing.Info($"Outfits: upserted {incoming.Count}, total {merged.Count}");
                return new(200, Encoding.UTF8.GetBytes(OutfitStore.ToResponseJson(merged)));
            }
        }
    }

    /// <summary>The plugin config directory the synced outfit list lives in.</summary>
    private string ConfigDir => _pluginInterface.ConfigDirectory.FullName;

    private object ConfigInfo() => new
    {
        penumbra_config_dir = _config.PenumbraConfigDir,
        detected_penumbra_config_dir = _folders.DetectedConfigDir,
        auto_detected = string.IsNullOrWhiteSpace(_config.PenumbraConfigDir),
        sync_storage_cap_bytes = _config.SyncStorageCapBytes > 0 ? _config.SyncStorageCapBytes : BlobStore.DefaultCapBytes,
    };

    private HttpResponse HandleSetConfig(HttpRequest req)
    {
        JObject json;
        try { json = JObject.Parse(req.Body); }
        catch { return new(400, new { error = "Invalid JSON body." }); }

        // Optional sync storage cap (bytes): checked before accepting transfer offers.
        var capNode = json["sync_storage_cap_bytes"];
        if (capNode is not null)
        {
            var cap = capNode.Type == JTokenType.Null ? 0 : capNode.Value<long>();
            if (cap < 0)
                return new(400, new { error = "sync_storage_cap_bytes must be >= 0." });
            _config.SyncStorageCapBytes = cap > 0 ? cap : BlobStore.DefaultCapBytes;
            _config.Save(_pluginInterface);
            if (json["penumbra_config_dir"] is null)
                return new(200, ConfigInfo());
        }

        var token = json["penumbra_config_dir"];
        if (token is null)
            return new(400, new { error = "Expected { \"penumbra_config_dir\": string | null } or { \"sync_storage_cap_bytes\": number }." });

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
        string rel;
        try { rel = BridgeGuard.SafeImageRelativePath(id.Trim()); }
        catch (ArgumentException) { return new(400, new { error = "Invalid mod id." }); }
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

    private HttpResponse HandleReloadMod(HttpRequest req)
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

            var ec = _penumbra.ReloadMod(directory.Trim());
            if (ec != PenumbraApiEc.Success && ec != PenumbraApiEc.NothingChanged)
                return new(409, new { error = $"Penumbra returned {ec} while reloading '{directory}'." });

            return new(200, new { reloaded = directory.Trim() });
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
    private string ExpectedHost => WardrobeBridge.Security.BridgeGuard.ExpectedHost(_config.Port);

    /// <summary>
    /// Only allow loopback callers: Host must be the exact loopback address and port the
    /// bridge listens on, and browser requests (which always send Origin) are refused. Blocks
    /// LAN access, DNS rebinding and drive-by web page requests.
    /// </summary>
    private bool IsAllowedRequest(HttpRequest req)
        => WardrobeBridge.Security.BridgeGuard.IsAllowedRequest(req.Headers, _config.Port);

    /// <summary>
    /// Token admission check for every route except the exempt GET /status and GET /token.
    /// Split out from <see cref="Handle"/> so the contract test can pin the rule without
    /// spinning up a listener.
    /// </summary>
    private int _admissionStatus(HttpRequest req)
        => BridgeToken.AdmissionStatus(req.Headers, req.Method, req.Path, _token);

    /// <summary>
    /// The 401 reply for a missing/wrong token. Logged to the ring once per rejection (with
    /// the header name, never the token value) so a desynced app/plugin pair is visible in
    /// Settings → Logs and the plugin log instead of failing silently.
    /// </summary>
    private HttpResponse Unauthorized()
    {
        _log.Warning("Atelier: request without a valid X-Wardrobe-Token header rejected");
        LogRing.Warn("Bridge request rejected: missing or invalid X-Wardrobe-Token (the app and plugin must come from the same install)");
        return new(401, new { error = "Missing or invalid X-Wardrobe-Token." });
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
            // Cached Glamourer status — never a live framework hop from this route (that was
            // what made /status pile up behind captures).
            glamourer = _glamourer.StatusCache.Available,
            character = _glamourer.StatusCache.Character,
        };
    }

    private object Mods(string? collection = null)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var col = ResolveCollection(collection);
        var resolveMs = sw.ElapsedMilliseconds;
        var states = col is { } c ? _penumbra.ModStates(c.Id) : new();
        var statesMs = sw.ElapsedMilliseconds;
        var mods = new List<object>();
        var modCount = 0;
        foreach (var (dir, name) in _penumbra.ModList())
        {
            var state = states.TryGetValue(dir, out var s) ? s : default;
            var meta = _meta.Get(dir);
            mods.Add(ModDto(dir, name, state.Enabled, state.Priority, meta));
            modCount++;
        }
        sw.Stop();
        LogRing.Info($"GET /mods collection={collection ?? "(active)"} mods={modCount} resolve={resolveMs}ms states={statesMs - resolveMs}ms meta+images={sw.ElapsedMilliseconds - statesMs}ms total={sw.ElapsedMilliseconds}ms");
        return new { mods };
    }

    /// <summary>
    /// Find mods whose files are identical on disk. Each mod's folder (under Penumbra's mod root)
    /// is hashed by relative path + file content; meta.json is ignored because duplicate mods
    /// usually carry different names there. Returns one entry per mod with its duplicate siblings.
    /// </summary>
    // ---- P2P mod-sync storage routes -----------------------------------------------------

    /// <summary>GET /sync/have → the receiver's cached blob hashes as compact chunks (the
    /// have-exchange payload: 32-hex prefixes, ≤ 96 KiB per chunk).</summary>
    private HttpResponse HandleSyncHave(HttpRequest req)
    {
        // PRIVACY: when the app passes the offer's manifest hashes (?hashes=<comma list> via
        // the x-query-hashes header), the response is the INTERSECTION of the cache + the
        // local mod index with those offered hashes only — the library index never leaves the
        // plugin. Without the parameter the cache hashes are returned (the previous contract).
        var offeredParam = req.Headers.TryGetValue("x-query-hashes", out var v) ? v : null;
        if (!string.IsNullOrWhiteSpace(offeredParam))
        {
            var offered = offeredParam.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToList();
            var chunks = _localIndex.IntersectForManifest(offered, _syncStore.HaveHashes());
            return new(200, new { ok = true, chunks, count = BlobStore.DecodeHavePrefixes(string.Join(",", chunks)).Count });
        }
        var cacheChunks = BlobStore.EncodeHaveChunks(_syncStore.HaveHashes());
        return new(200, new { ok = true, chunks = cacheChunks, count = _syncStore.HaveHashes().Count });
    }

    /// <summary>GET /sync/index — the local mod index (hashes + paths count, no raw paths,
    /// for the future UI) and the drive of one idle pacing tick: GET /sync/index?tick=N scans
    /// at most N files and returns {scanned, complete, entries}.</summary>
    private HttpResponse HandleSyncIndex(HttpRequest req)
    {
        var tickStr = req.Headers.TryGetValue("x-query-tick", out var t) ? t : null;
        if (int.TryParse(tickStr, out var tick) && tick > 0)
        {
            var root = _penumbra.ModRoot();
            var skip = new HashSet<string>(_penumbra.ModList().Keys.Where(k => k.EndsWith(SyncStore.SyntheticSuffix, StringComparison.OrdinalIgnoreCase)
                || k.Contains(SyncStore.SyntheticSuffix + " ", StringComparison.OrdinalIgnoreCase)).Select(k => Path.Combine(root ?? "", k)), StringComparer.OrdinalIgnoreCase);
            var cursor = _indexCursor;
            var hashed = _localIndex.ScanBatch(root, tick, ref cursor, out var complete, skip);
            _indexCursor = complete ? 0 : cursor;
            if (complete) _localIndex.Save();
            return new(200, new { ok = true, scanned = hashed, complete, entries = _localIndex.Count });
        }
        return new(200, new { ok = true, entries = _localIndex.Count, hashes = _localIndex.Hashes().Count });
    }

    private int _indexCursor;

    /// <summary>PUT /sync/blob — body bytes arrive as base64 JSON: {"hash":"&lt;sha256&gt;","size":N,
    /// "b64":"..."} (POST /sync/blob with the same JSON is accepted too; the body stays under the
    /// bridge's 1 MiB body cap so blobs are sent as sequential &lt;1 MiB pieces). Idempotent
    /// content-addressed write; the digest + size are verified before anything hits disk.</summary>
    private HttpResponse HandleSyncBlob(HttpRequest req)
    {
        JObject json;
        try { json = JObject.Parse(req.Body); }
        catch { return new(400, new { error = "Invalid JSON body." }); }
        var hash = json.Value<string>("hash");
        var b64 = json.Value<string>("b64");
        var size = json.Value<long?>("size");
        if (!FileDigest.IsValidHash(hash) || string.IsNullOrEmpty(b64))
            return new(400, new { error = "Expected { hash: sha256 hex, b64: base64 bytes, size?: number }." });
        byte[] body;
        try { body = Convert.FromBase64String(b64!); }
        catch { return new(400, new { error = "Invalid base64 body." }); }
        var put = _syncStore.PutBlob(body, hash, size);
        return put == SyncStore.BlobPut.Ok
            ? new(200, new { ok = true, hash, size = body.Length })
            : new(409, new { error = put.ToString() });
    }

    /// <summary>POST /sync/assemble { manifest: {...}, source?: string, name?: string } —
    /// builds the synthetic Penumbra mod from cached blobs: writes the meta.json +
    /// default_mod.json (FileSwaps game path → blob path) folder under the sync staging dir,
    /// copies it into Penumbra's mod root and AddMod's it (never auto-enabled). Refuses when
    /// any blob is missing.</summary>
    private HttpResponse HandleSyncAssemble(HttpRequest req)
    {
        JObject json;
        try { json = JObject.Parse(req.Body); }
        catch { return new(400, new { error = "Invalid JSON body." }); }
        var manifest = TransferManifest.FromJson(json["manifest"]?.ToString());
        if (manifest is null)
            return new(400, new { error = "Invalid manifest." });
        var root = _penumbra.ModRoot();
        if (string.IsNullOrWhiteSpace(root))
            return new(409, new { error = "Penumbra mod directory not available." });
        var source = json.Value<string>("source");
        var nameOverride = json.Value<string>("name");
        var built = new List<object>();
        var plans = _syncStore.AssembleAll(manifest, _penumbra.ModList().Keys, nameOverride, _localIndex);
        if (plans is null)
            return new(409, new { error = "A blob in the manifest is not cached." });
        try
        {
            var rootFull = Path.GetFullPath(root);
            foreach (var plan in plans)
            {
                var staging = _syncStore.WriteSyntheticMod(plan, source);
                var target = Path.GetFullPath(Path.Combine(rootFull, plan.FolderName));
                // Folders are collision-safe (UniqueFolderName) and must stay under the root.
                if (!target.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase) || Directory.Exists(target))
                    return new(409, new { error = $"Mod folder '{plan.FolderName}' already exists." });
                CopyDir(staging, target);
                var ec = _penumbra.AddMod(plan.FolderName);
                if (ec != PenumbraApiEc.Success && ec != PenumbraApiEc.NothingChanged)
                {
                    try { Directory.Delete(target, true); } catch { /* best effort */ }
                    return new(409, new { error = $"Penumbra returned {ec} while adding '{plan.FolderName}'." });
                }
                _syncStore.RegisterMod(plan.FolderName, plan.Name, plan.Author, plan.Version, plan.BlobHashes, plan.ExternalHashes);
                built.Add(new { folder = plan.FolderName, files = plan.Files.Count, external = plan.Files.Count(f => f.External) });
            }
            return new(200, new { ok = true, mods = built });
        }
        catch (Exception e)
        {
            return new(500, new { error = e.Message });
        }
    }

    /// <summary>
    /// POST /sync/receive-outfit { outfit: {...}, mods?: [folder...], source?: string } —
    /// stores a received outfit (name/design + optional Customize+ and SimpleHeels legs) into
    /// the plugin's OutfitStore as a normal v2 outfit, with the assembled synthetic mod folders
    /// attached as its mods. The document is normalized with the same caps the outfit capture
    /// path enforces (<see cref="TransferOutfit"/>): a malformed/oversize leg is OMITTED with an
    /// honest per-leg note (never a failed store), the outfit itself is always kept. Returns
    /// { ok, outfit: { id, name }, legs: [ { leg, ok, error } ] }.
    /// </summary>
    private HttpResponse HandleSyncReceiveOutfit(HttpRequest req)
    {
        JObject json;
        try { json = JObject.Parse(req.Body); }
        catch { return new(400, new { error = "Invalid JSON body." }); }
        var outfitToken = json["outfit"] as JObject;
        if (outfitToken is null)
            return new(400, new { error = "Expected { outfit: {...}, mods?: [folder], source?: string }." });
        TransferOutfit.TransferOutfitDoc? raw;
        try
        {
            raw = outfitToken.ToObject<TransferOutfit.TransferOutfitDoc>();
        }
        catch { return new(400, new { error = "Invalid outfit document." }); }
        var norm = TransferOutfit.Normalize(raw, out var notes);
        if (norm is null)
            return new(400, new { error = "Outfit document has no usable name." });
        var mods = json["mods"] is JArray arr
            ? arr.Select(t => t.ToString()).Where(s => !string.IsNullOrWhiteSpace(s)).ToList()
            : new List<string>();
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var outfit = TransferOutfit.ToStoredOutfit(norm, mods, nowMs);
        List<OutfitStore.Outfit> merged;
        lock (_outfitsLock)
        {
            var existing = OutfitStore.Load(ConfigDir);
            merged = OutfitStore.Merge(existing, new[] { outfit });
            if (!OutfitStore.Save(ConfigDir, merged))
                return new(500, new { error = "Could not save outfits." });
        }
        var stored = merged.FirstOrDefault(o => string.Equals(o.Id, outfit.Id, StringComparison.Ordinal)) ?? outfit;
        LogRing.Info($"Outfits: received outfit '{stored.Name}' from {json.Value<string>("source") ?? "peer"} (mods {mods.Count})");
        return new(200, new
        {
            ok = true,
            outfit = new { id = stored.Id, name = stored.Name },
            legs = notes.Select(n => new { leg = n.Leg, ok = n.Ok, error = n.Error }).ToArray(),
        });
    }

    private static void CopyDir(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.GetFiles(source))
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: false);
    }

    /// <summary>POST /sync/gc { confirm: true } — the user-triggered cleanup: sweeps every
    /// blob no synthetic mod references. Without { confirm: true } it only REPORTS (same as
    /// GET) and never deletes.</summary>
    private HttpResponse HandleSyncGc(HttpRequest req)
    {
        var confirm = false;
        try { confirm = JObject.Parse(req.Body)["confirm"]?.Value<bool>() == true; }
        catch { return new(400, new { error = "Invalid JSON body." }); }
        var plan = _syncStore.GcPlan();
        if (!confirm)
            return new(200, new { ok = true, reclaimed = false, reclaimable = plan.Reclaimable, bytes = plan.ReclaimableBytes });
        var freed = _syncStore.SweepGc();
        return new(200, new { ok = true, reclaimed = true, reclaimable = plan.Reclaimable, bytes = freed });
    }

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
            _log.Warning(e, $"Atelier: could not fingerprint {modDir}");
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
    /// The vanilla items a mod changes, for the outfit builder's "Replaces" picker. Penumbra's
    /// ChangedItems is keyed by vanilla ITEM NAME (not a game path), so each name is resolved
    /// against the Item Excel sheet into { name, item_id, slot }: item_id is the sheet row id
    /// (null when the name is not an item — e.g. "Vfx"), slot is the single Glamourer slot the
    /// item's EquipSlotCategory row allows (null when multi-slot or unknown). `items` stays the
    /// raw name list; `slots` is finally the slot -> item id map. See ChangedItemSlots for the
    /// pure resolution logic. No per-request file IO: ChangedItems is a Penumbra IPC call and the
    /// Item sheet is Dalamud's cached Excel data.
    /// </summary>
    private HttpResponse HandleModChangedItems(HttpRequest req)
    {
        var id = QueryParam(req, "id");
        if (string.IsNullOrWhiteSpace(id))
            return new(400, new { error = "Missing mod id." });

        var mods = _penumbra.ModList();
        if (!mods.TryGetValue(id, out var name))
            return new(404, new { error = $"Mod '{id}' not found." });

        var items = _penumbra.ChangedItems(id);
        var entries = ChangedItemSlots.Resolve(items, ItemSheet.FromExcel(_dataManager, _log));
        var slots = ChangedItemSlots.SlotsByItemId(entries);

        return new(200, new
        {
            mod = new { id, name },
            items,
            entries = entries.Select(e => new { name = e.Name, item_id = e.ItemId, slot = e.Slot }).ToArray(),
            slots,
        });
    }

    /// <summary>
    /// GET /mods/item-options?id=&lt;modId&gt;[&amp;collection=] -> the per-item option mapping for
    /// the mod detail card's Changed Items tab:
    ///   { mod: { id, name }, collection: "&lt;guid&gt;", enabled: bool,
    ///     items: [ { name, item_id, slot,
    ///                groups: [ { group, options: [option...], selected: [option...], default_option } ] } ] }
    /// One entry per vanilla item the mod changes (Penumbra ChangedItems names resolved through
    /// the Item sheet, same as /mods/changed-items); `groups` lists the option groups whose
    /// options manipulate the item's gear model files (see <see cref="ItemOptions"/>), with the
    /// option(s) affecting it in definition order (options[0] is what an Apply sets), the
    /// group's current selection in the collection, and `default_option` = options[0] (mirrored
    /// for the app's convenience). A group with no option touching the item is absent; an item
    /// with no affecting group has an empty groups array (the UI then degrades to "enable the
    /// mod" and says so honestly). `enabled` is the mod's state in the RESOLVED collection
    /// (HandleModDetail's ResolveCollection rule), and `collection` is that collection's id.
    /// 400 missing id; 404 unknown mod; 409 no active collection.
    /// </summary>
    private HttpResponse HandleModItemOptions(HttpRequest req)
    {
        var id = QueryParam(req, "id");
        if (string.IsNullOrWhiteSpace(id))
            return new(400, new { error = "Missing mod id." });

        var mods = _penumbra.ModList();
        if (!mods.TryGetValue(id, out var name))
            return new(404, new { error = $"Mod '{id}' not found." });

        var col = ResolveCollection(QueryParam(req, "collection"));
        if (col is not { } c)
            return new(409, new { error = "No active Penumbra collection." });

        var state = _penumbra.GetState(c.Id, id);
        var payload = _itemOptions.Describe(id, name, c.Id, state?.Enabled ?? false);
        return new(200, new
        {
            mod = new { id = payload.Mod.Id, name = payload.Mod.Name },
            collection = payload.Collection,
            enabled = payload.Enabled,
            items = payload.Items.Select(i => new
            {
                name = i.Name,
                item_id = i.ItemId,
                slot = i.Slot,
                groups = i.Groups.Select(g => new
                {
                    group = g.Group,
                    options = g.Options,
                    selected = g.Selected,
                    default_option = g.DefaultOption,
                }).ToArray(),
            }).ToArray(),
        });
    }

    /// <summary>
    /// POST /mods/item-options/apply { id, item, collection? } -> performs the apply transaction
    /// SERVER-SIDE so both frontends share it: every affecting group is set to the option that
    /// produces the item (the first option in the group's affecting list, see
    /// <see cref="ItemOptions.ApplyPlan"/>), and the mod is enabled in the resolved collection
    /// when it was disabled. Returns
    ///   { ok: true, item, applied: [ { group, option } ], enabled: bool, was_enabled: bool, collection: "&lt;guid&gt;" }
    /// or, when the item has no affecting group data,
    ///   { ok: false, item, applied: [], enabled, was_enabled, collection, error: "&lt;why&gt;" }
    /// (ok=false when the mod's definition carries no per-option file data for the item — the
    /// app then degrades to enabling the mod and shows that message). 400 missing id/item,
    /// 404 unknown mod, 409 no active collection or Penumbra rejected a set, 409 "no option data
    /// for this item" is NOT an error status — the caller gets 200 with ok=false so the app can
    /// show the honest message and still enable.
    /// </summary>
    private HttpResponse HandleApplyModItemOption(HttpRequest req)
    {
        JObject json;
        try { json = JObject.Parse(req.Body); }
        catch { return new(400, new { error = "Invalid JSON body." }); }

        var id = json.Value<string>("id");
        var item = json.Value<string>("item");
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(item))
            return new(400, new { error = "Expected { \"id\": string, \"item\": string }." });

        var mods = _penumbra.ModList();
        if (!mods.TryGetValue(id, out var name))
            return new(404, new { error = $"Mod '{id}' not found." });

        var col = ResolveCollection(json.Value<string>("collection"));
        if (col is not { } c)
            return new(409, new { error = "No active Penumbra collection." });

        var state = _penumbra.GetState(c.Id, id);
        var wasEnabled = state?.Enabled ?? false;
        var result = _itemOptions.Apply(id, c.Id, item, wasEnabled);
        if (!result.Ok && result.Error is not null)
            return new(409, new { error = result.Error });

        return new(200, new
        {
            ok = result.Ok,
            item = result.Item,
            applied = result.Applied.Select(p => new { group = p.Group, option = p.Option }).ToArray(),
            enabled = result.Enabled,
            was_enabled = result.WasEnabled,
            collection = result.Collection,
            error = result.Ok ? null : $"No option data for '{item}' in this mod — enable it and pick an option in Options.",
        });
    }

    /// <summary>
    /// GET /mods/resolve-items?ids=49403,49398 -> { items: { "49403": [{ id, name, dir }] } }:
    /// the ENABLED Penumbra mods whose changed items include each requested vanilla item id.
    /// The outfit builder asks this after a capture (one call, after the single
    /// /glamourer/state call) so a mod replacing the worn item shows in the slot instead of the
    /// vanilla item. Iterates the active collection's enabled mods and resolves each mod's
    /// ChangedItems through the same Item sheet name->id rules as /mods/changed-items (see
    /// <see cref="ItemModResolver"/>); ids with no matching mod are absent from the map. 400
    /// when ids is missing or malformed (see <see cref="ItemLookup.ParseIds"/>). Authenticated
    /// like every route except GET /status and GET /token.
    /// </summary>
    private HttpResponse HandleModResolveItems(HttpRequest req)
    {
        var parsed = WardrobeBridge.Security.ItemLookup.ParseIds(QueryParam(req, "ids"));
        if (parsed is null)
            return new(400, new
            {
                error = $"Expected ids=<comma-separated positive integers> with at most {WardrobeBridge.Security.ItemLookup.MaxIds} ids.",
            });

        // The active collection's enabled mods; their ChangedItems is the Penumbra IPC call.
        var col = ResolveCollection(QueryParam(req, "collection"));
        var states = col is { } c ? _penumbra.ModStates(c.Id) : new Dictionary<string, (bool Enabled, int Priority)>();
        var list = _penumbra.ModList();
        var lookup = ItemSheet.FromExcel(_dataManager, _log);

        var mods = list
            .Where(kv => states.TryGetValue(kv.Key, out var st) && st.Enabled)
            .OrderBy(kv => kv.Value, StringComparer.OrdinalIgnoreCase)
            .Select(kv => (Id: kv.Key, Name: kv.Value, Dir: kv.Key, ChangedItems: _penumbra.ChangedItems(kv.Key)));

        var resolved = ItemModResolver.Resolve(parsed, mods, lookup);
        var items = resolved.ToDictionary(
            kv => kv.Key,
            kv => kv.Value.Select(m => new
            {
                id = m.Id,
                name = m.Name,
                dir = m.Dir,
                entries = m.Entries.Select(e => new { name = e.Name, item_id = e.ItemId, slot = e.Slot }).ToArray(),
            }).ToArray(),
            StringComparer.Ordinal);
        return new(200, new { items });
    }

    /// <summary>
    /// <see cref="ChangedItemSlots.IItemLookup"/> backed by Dalamud's Excel data: the Item sheet
    /// (current game language) read in full, matched case-insensitively on the display name.
    /// First row with a given name wins. The sheet is static per client; building the map on each
    /// call is cheap enough for this route and avoids caching stale data across game data reloads.
    /// </summary>

    /// <summary>
    /// GET /items/lookup?ids=7521,10342,... -> { items: { "&lt;id&gt;": { name, iconId, icon } } }.
    /// Resolves the rows against the game's Excel Item sheet (current game language) and builds
    /// the icon URL from the validated icon id only. 400 when ids is missing, contains more
    /// than <see cref="WardrobeBridge.Security.ItemLookup.MaxIds"/> entries, or has any
    /// non-numeric entry; unknown ids are simply absent from the map (the app then labels them
    /// "Unknown item (id)"). Authenticated like every route except GET /status and GET /token.
    /// </summary>
    private HttpResponse HandleItemsLookup(HttpRequest req)
    {
        var parsed = WardrobeBridge.Security.ItemLookup.ParseIds(QueryParam(req, "ids"));
        if (parsed is null)
            return new(400, new
            {
                error = $"Expected ids=<comma-separated positive integers> with at most {WardrobeBridge.Security.ItemLookup.MaxIds} ids.",
            });

        // The Item sheet is Dalamud's cached Excel data (loaded once by the game client); each
        // lookup reads the requested rows directly instead of building a full by-name map.
        var lookup = new ExcelItemByIdLookup(_dataManager, _log);
        var items = WardrobeBridge.Security.ItemLookup.Resolve(parsed, lookup);
        return new(200, new { items });
    }

    /// <summary>
    /// GET /items/by-slot?slot=Body&amp;limit=200 -> { items: [{ id, name, iconId, icon }] }:
    /// the vanilla items that can go in one equipment slot, for the outfit modal's "Change
    /// item" picker. Resolved from the game's Excel Item sheet (current game language): rows
    /// whose EquipSlotCategory allows the slot (positive per-slot column — same rule as
    /// ChangedItemSlots), blank-name rows excluded (unreleased/placeholder), ordered by item id
    /// ascending and truncated to the limit (default 200, clamped to 500).
    ///
    /// Slot names are the app's Glamourer slot names (MainHand, OffHand, Head, Body, Hands,
    /// Legs, Feet, Ears, Neck, Wrists, RFinger, LFinger; RingL/RingR aliases accepted) — see
    /// <see cref="WardrobeBridge.Security.ItemsBySlot"/>. 400 on a missing/unknown slot.
    /// Authenticated like every route except GET /status and GET /token.
    /// </summary>
    private HttpResponse HandleItemsBySlot(HttpRequest req)
    {
        var slot = WardrobeBridge.Security.ItemsBySlot.NormalizeSlot(QueryParam(req, "slot"));
        if (slot is null)
            return new(400, new
            {
                error = "Expected slot=<" + string.Join("|", WardrobeBridge.Security.ItemsBySlot.Slots) + ">.",
            });
        var limit = WardrobeBridge.Security.ItemsBySlot.ParseLimit(QueryParam(req, "limit"));

        var items = new List<object>();
        try
        {
            var sheet = _dataManager.Excel.GetSheet<Lumina.Excel.Sheets.Item>();
            // The sheet enumerates rows in RowId order, but sort explicitly so the response is
            // stable regardless of the sheet's internal order.
            var rows = new List<(uint Id, string Name, uint IconId)>();
            foreach (var row in sheet)
            {
                var cat = row.EquipSlotCategory;
                if (cat.RowId == 0 || !cat.IsValid)
                    continue;
                var c = cat.Value;
                var bytes = new ChangedItemSlots.EquipSlotBytes(
                    c.MainHand, c.OffHand, c.Head, c.Body, c.Gloves, c.Waist, c.Legs, c.Feet,
                    c.Ears, c.Neck, c.Wrists, c.FingerL, c.FingerR, c.SoulCrystal);
                if (!WardrobeBridge.Security.ItemsBySlot.MatchesSlot(slot, bytes))
                    continue;
                var name = row.Name.ExtractText();
                if (string.IsNullOrWhiteSpace(name))
                    continue;
                rows.Add((row.RowId, name, row.Icon));
            }
            foreach (var r in rows.OrderBy(r => r.Id).Take(limit))
            {
                items.Add(new
                {
                    id = r.Id,
                    name = r.Name,
                    iconId = r.IconId,
                    icon = WardrobeBridge.Security.ItemLookup.IconUrl(r.IconId),
                });
            }
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Could not read the Item Excel sheet for the slot item list.");
            return new(500, new { error = "Could not read the Item sheet." });
        }

        return new(200, new { slot, items });
    }

    /// <summary>
    /// GET /items/icon?id=40925 -> 302 to the game icon PNG. Only the numeric id is accepted; the
    /// URL is derived from the validated id (the game's ui/icon/&lt;bucket&gt;/&lt;id&gt; layout,
    /// see <see cref="WardrobeBridge.Security.ItemLookup.IconUrl"/>), never from the request
    /// path, so this route cannot be used as an open redirect.
    ///
    /// WHY A REDIRECT: Dalamud exposes textures as GPU/ImGui bindings, not a .tex byte stream,
    /// and decoding a .tex to PNG inside the plugin would add a decoder dependency. The v2 asset
    /// endpoint serves every icon (the legacy CDN 404s for newer ones) and is best-effort: the
    /// app renders its themed placeholder box when an icon 404s, so an offline client is not a
    /// break.
    /// </summary>
    private HttpResponse HandleItemIcon(HttpRequest req)
    {
        var raw = QueryParam(req, "id");
        if (!uint.TryParse(raw?.Trim(), out var iconId) || iconId == 0)
            return new(400, new { error = "Expected id=<positive icon id>." });
        var url = WardrobeBridge.Security.ItemLookup.IconUrl(iconId);
        if (url is null)
            return new(400, new { error = "Expected id=<positive icon id>." });
        return new HttpResponse(302, new { url }, "application/json", url);
    }

    /// <summary>
    /// <see cref="WardrobeBridge.Security.ItemLookup.IItemLookup"/> backed by Dalamud's Excel
    /// data: reads the requested Item sheet rows by row id (current game language). The sheet is
    /// static per client; reading a row is cheap and needs no cache across game data reloads.
    /// </summary>
    private sealed class ExcelItemByIdLookup : WardrobeBridge.Security.ItemLookup.IItemLookup
    {
        private readonly IDataManager _dataManager;
        private readonly IPluginLog _log;

        public ExcelItemByIdLookup(IDataManager dataManager, IPluginLog log)
        {
            _dataManager = dataManager;
            _log = log;
        }

        public WardrobeBridge.Security.ItemLookup.ItemRecord? FindById(uint itemId)
        {
            try
            {
                var sheet = _dataManager.Excel.GetSheet<Lumina.Excel.Sheets.Item>();
                if (itemId == 0 || itemId > sheet.Count)
                    return null;
                var row = sheet.GetRow(itemId);
                var name = row.Name.ExtractText();
                if (string.IsNullOrWhiteSpace(name))
                    return null;
                return new WardrobeBridge.Security.ItemLookup.ItemRecord(row.RowId, name, row.Icon);
            }
            catch (Exception ex)
            {
                _log.Error(ex, $"Could not read the Item sheet row {itemId}.");
                return null;
            }
        }
    }

    /// <summary>
    /// GET /items/customize-icon?key=TailShape&amp;value=3&amp;race=4&amp;gender=0 -> 302 to the
    /// game icon PNG Glamourer's own customize UI draws for that option. Resolved from the game
    /// files the same way Glamourer does: the CharaMakeType row for the character's race/gender
    /// -> the CharaMakeStruct whose Customize byte index matches the key -> SubMenuParam[value]
    /// -> the CharaMakeCustomize row's Icon (a game icon id).
    ///
    /// 404 when the key has no straightforward icon (unsupported key: color pickers, per-face
    /// hairstyles, Hrothgar special cases) or when the value is not one of the options — the app
    /// keeps its fallback body-part icon. 400 only when the request itself is malformed.
    /// Accepts Glamourer CustomizeIndex names and the app's aliases ("FaceShape" etc.).
    /// </summary>
    private HttpResponse HandleCustomizeIcon(HttpRequest req)
    {
        var key = QueryParam(req, "key")?.Trim();
        if (!WardrobeBridge.Security.CustomizeIcons.IsSupported(key))
            return new(404, new { error = "No customize icon for this key." });

        var raw = QueryParam(req, "value");
        if (!uint.TryParse(raw?.Trim(), out var value))
            return new(400, new { error = "Expected value=<non-negative integer>." });

        var raceRaw = QueryParam(req, "race")?.Trim();
        var genderRaw = QueryParam(req, "gender")?.Trim();
        if (!uint.TryParse(raceRaw, out var race) || race < 1 || race > 8)
            return new(400, new { error = "Expected race=<1..8>." });
        if (!int.TryParse(genderRaw, out var gender) || (gender != 0 && gender != 1))
            return new(400, new { error = "Expected gender=<0|1>." });

        var iconId = ResolveCustomizeIcon(
            WardrobeBridge.Security.CustomizeIcons.ByteIndex(key)!.Value,
            WardrobeBridge.Security.CustomizeIcons.CanonicalName(key)!,
            value, race, (uint)gender);
        if (iconId is null or 0)
            return new(404, new { error = "No icon for this customize option." });

        var url = WardrobeBridge.Security.ItemLookup.IconUrl(iconId.Value);
        if (url is null)
            return new(404, new { error = "No icon for this customize option." });

        // JSON by default (the app wants the URL value, not to follow a redirect to the CDN —
        // an offline client would fail the follow). `redirect=1` gives a browser-style 302.
        if (QueryParam(req, "redirect") == "1")
            return new HttpResponse(302, new { iconId = iconId.Value, url }, "application/json", url);
        return new(200, new { iconId = iconId.Value, url });
    }

    /// <summary>
    /// The Glamourer-equivalent resolution from the game sheets: CharaMakeType row matching
    /// race + gender, its CharaMakeStruct with Customize == byteIdx, SubMenuParam[i] as
    /// CharaMakeCustomize RowId (FeatureID is the design Value, Icon the game icon id), then
    /// <see cref="WardrobeBridge.Security.CustomizeIcons.MatchIcon"/> for the design value.
    /// Mirrors Glamourer's CustomizeSetFactory.ExtractValues + FromValueAndIndex + DataByValue.
    /// </summary>
    private uint? ResolveCustomizeIcon(int byteIndex, string canonicalKey, uint value, uint race, uint gender)
    {
        try
        {
            var makeSheet = _dataManager.Excel.GetSheet<Lumina.Excel.Sheets.CharaMakeType>();
            var customizeSheet = _dataManager.Excel.GetSheet<Lumina.Excel.Sheets.CharaMakeCustomize>();

            // CharaMakeType rows are per race/gender; use the sheet's own Race/Gender columns
            // rather than the index formula so no single off-by-one can break every lookup.
            Lumina.Excel.Sheets.CharaMakeType? row = null;
            foreach (var candidate in makeSheet)
            {
                if (candidate.Race.RowId == race && candidate.Gender == gender)
                {
                    row = candidate;
                    break;
                }
            }
            if (row is null)
                return null;

            foreach (var menu in row.Value.CharaMakeStruct)
            {
                if (menu.Customize != byteIndex)
                    continue;
                var subCount = Math.Min((int)menu.SubMenuNum, menu.SubMenuParam.Count);
                var count = Math.Min(subCount, menu.SubMenuNum);
                if (count <= 0)
                    return null;
                var paramsList = new List<uint>(count);
                for (var i = 0; i < count; i++)
                    paramsList.Add(menu.SubMenuParam[i]);

                var options = WardrobeBridge.Security.CustomizeIcons.BuildOptions(paramsList, rowId =>
                {
                    if (rowId == 0 || rowId > customizeSheet.Count)
                        return null;
                    var c = customizeSheet.GetRow(rowId);
                    return (c.FeatureID, c.Icon);
                });
                return WardrobeBridge.Security.CustomizeIcons.MatchIcon(options, value);
            }
            return null;
        }
        catch (Exception ex)
        {
            _log.Error(ex, $"Could not resolve the customize icon for {canonicalKey}.");
            return null;
        }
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
        try { rel = WardrobeBridge.Security.BridgeGuard.SafeImageRelativePath(relImage); }
        catch (ArgumentException) { return new(400, new { error = "Invalid image path." }); }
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

    private static async Task WriteResponseAsync(NetworkStream stream, int status, object payload, string contentType, string? location, CancellationToken ct)
    {
        var body = payload is byte[] bytes ? bytes : Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(payload));
        var reason = status switch
        {
            200 => "OK",
            302 => "Found",
            400 => "Bad Request",
            401 => "Unauthorized",
            403 => "Forbidden",
            404 => "Not Found",
            409 => "Conflict",
            _ => "Internal Server Error",
        };
        var head =
            $"HTTP/1.1 {status} {reason}\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            (string.IsNullOrEmpty(location) ? string.Empty : $"Location: {location}\r\n") +
            "Connection: close\r\n" +
            "\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct).ConfigureAwait(false);
        await stream.WriteAsync(body, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Background change detection for the mod list / enabled states: every ~2s computes a
    /// fingerprint of the default collection's mods (directory, enabled, priority) and bumps
    /// <see cref="_modsVersion"/> when it changed. Cheap: one ModList + one ModStates IPC call,
    /// no meta.json/image IO.
    /// </summary>
    /// <summary>How often the Glamourer status cache is refreshed while idle.</summary>
    private static readonly TimeSpan GlamourerStatusInterval = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Slow (<= once per few seconds) refresh of the cached Glamourer availability + character
    /// name. Runs off-request so GET /status and GET /job serve the cache synchronously and never
    /// queue a framework hop behind an in-flight capture. The ClaimRefresh-style guard keeps the
    /// timer and the Glamourer routes from stacking overlapping probes.
    /// </summary>
    private async Task GlamourerStatusLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(GlamourerStatusInterval, ct).ConfigureAwait(false);
                try
                {
                    await _glamourer.RefreshStatusAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
                catch (Exception e)
                {
                    _log.Warning(e, "Atelier: glamourer status refresh failed");
                }
            }
        }
        catch (OperationCanceledException) { /* shutting down */ }
    }

    private async Task ModsWatchLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(ModsWatchIntervalMs, ct).ConfigureAwait(false);
                try
                {
                    var list = ListForWatch();
                    var (delta, fingerprint) = ModsWatch.Step(_modsFingerprint, StatesForWatch(), list);
                    // Publish the count before the version bump: a client that sees the new
                    // version can then read the matching count from this tick.
                    Interlocked.Exchange(ref _modsWatchCount, list.Count);
                    if (delta != 0)
                    {
                        _modsFingerprint = fingerprint;
                        Interlocked.Add(ref _modsVersion, delta);
                    }
                    // Keep the tablet's mod-list snapshot fresh (the Mods screen draws from this
                    // cache instead of calling Penumbra IPC while rendering). Only rebuilt when
                    // something actually changed, so steady-state ticks stay cheap.
                    if (delta != 0 || Volatile.Read(ref _modsSnapshotBuilt) == 0)
                    {
                        PublishTabletModSnapshot();
                        Volatile.Write(ref _modsSnapshotBuilt, 1);
                    }
                    Interlocked.Exchange(ref _modsWatchErrorLogged, 0);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception e)
                {
                    // Skip the tick silently; log once per error streak so the log ring doesn't fill up.
                    if (Interlocked.Exchange(ref _modsWatchErrorLogged, 1) == 0)
                        LogRing.Warn($"Mods watcher: {e.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
    }

    /// <summary>Adapter for <see cref="ModsWatch.Step"/>: IPC calls kept outside the pure helper.</summary>
    private IReadOnlyDictionary<string, (bool Enabled, int Priority)> StatesForWatch()
    {
        var col = ResolveCollection(null);
        return col is { } c ? _penumbra.ModStates(c.Id) : new Dictionary<string, (bool, int)>();
    }

    private IReadOnlyDictionary<string, string> ListForWatch() => _penumbra.ModList();

    /// <summary>
    /// Build the tablet's immutable mod-list snapshot (same rows the Mods screen draws) and
    /// publish it to <see cref="Ui.TabletModCache"/>. Runs on the watcher's background thread;
    /// metadata and folder lookups happen here, never in the tablet draw path.
    /// </summary>
    private void PublishTabletModSnapshot()
    {
        try
        {
            var col = ResolveCollection(null);
            var states = col is { } c ? _penumbra.ModStates(c.Id) : new Dictionary<string, (bool, int)>();
            var rows = new List<Ui.TabletModRow>();
            foreach (var (dir, name) in _penumbra.ModList())
            {
                var state = states.TryGetValue(dir, out var s) ? s : default;
                var meta = _meta.Get(dir);
                rows.Add(new Ui.TabletModRow(dir, name, state.Item1, meta.Author, meta.Version, _folders.FolderOf(dir)));
            }
            rows.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
            Ui.TabletModCache.Publish(rows.ToArray());
        }
        catch (Exception e)
        {
            // Non-fatal: the tablet keeps drawing the last snapshot (or its loading state).
            LogRing.Warn($"Tablet mod snapshot: {e.Message}");
        }
    }

    /// <summary>GET /mods/version -> { version, mods }. Cheap: no metadata or image IO.</summary>
    private object ModsVersion()
    {
        // The watcher refreshes the count every ~2s; reuse it instead of paying another
        // ModList IPC call per poll. When the watcher never ran (no Penumbra at startup or
        // its ticks all failed) fall back to querying Penumbra here, as before.
        var cached = Volatile.Read(ref _modsWatchCount);
        var count = cached >= 0
            ? cached
            : (_penumbra.IsAvailable ? _penumbra.ModList().Count : 0);
        return new
        {
            version = Volatile.Read(ref _modsVersion),
            mods = count,
        };
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { /* already stopped */ }
        _cts.Dispose();
    }
}
