using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin.Services;
using WardrobeBridge.Security;

namespace WardrobeBridge.Ui;

/// <summary>
/// The signed-in user's profile picture for the notifications panel's header bubble.
///
/// CACHED LOCALLY in the plugin config folder (<c>avatars/</c>): the file is named by the URL's
/// SHA-1 (Security/ProfileAvatarCache.FileName) next to a small meta sidecar holding the fetch
/// time, so the picture is available immediately on later panel opens / plugin reloads without a
/// download. The URL is the invalidation key (a changed URL is a new cache entry); the same URL
/// is re-fetched at most once per ProfileAvatarCache.RefreshHours. Fetch + decode happen on a
/// worker; the texture is created on the framework thread by <see cref="Pump"/> (called once a
/// frame from the bar) — <see cref="Texture"/> is null until then and callers draw their
/// placeholder. Only the app's own URL (pushed in the /notify "user" object) is ever fetched,
/// and it goes through the same RemoteFetch allowlist/size rules as every other remote image.
///
/// Formats: WebP is decoded here (WebpDecoder -> raw RGBA uploaded with CreateFromRaw, the GIF
/// path's pattern); PNG/JPEG/GIF are handed to Dalamud's shared file texture loader
/// (<c>GetFromFile</c>), exactly like Ui/RemoteImages does for post pictures.
/// </summary>
internal sealed class ProfileAvatar
{
    /// <summary>The signed-in account's display name (the placeholder disc's initial).</summary>
    public static string DisplayName { get; private set; } = "";

    /// <summary>The signed-in account's id (the app's profile id) — the profile bubble click
    /// opens the user's own profile card through it. Empty until the app sends the user object.</summary>
    public static string UserId { get; private set; } = "";

    private static readonly object Gate = new();
    private static string _url = "";
    private static string _dir = "";
    private static ITextureProvider? _textures;

    // The background worker's result: either raw RGBA (WebP) or a file path for Dalamud's file
    // loader (PNG/JPEG/GIF), plus the URL it belongs to.
    private static string _resultKey = "";
    private static byte[]? _decodedRgba;   // WebP only; consumed by Pump
    private static int _decodedW, _decodedH;
    private static bool _pending;
    private static string _pendingFile = "";

    // The uploaded/loaded texture for _resultKey, and the last failure (retried after a pause).
    private static string _loadedKey = "";
    private static IDalamudTextureWrap? _rawTexture;       // owned (WebP)
    private static ISharedImmediateTexture? _fileTexture;  // Dalamud-owned (PNG/JPEG/GIF)
    private static string _failedKey = "";
    private static DateTime _failedAtUtc = DateTime.MinValue;

    /// <summary>One fetch/decode at a time; the latest URL wins when the worker finishes.</summary>
    private static int _workerBusy;

    /// <summary>Sets (or clears) the signed-in user's avatar URL from the bridge. Blank clears
    /// the bubble to the placeholder. The URL is only fetched when it passes the same allowlist
    /// the bridge already enforces on notify payloads (defence in depth).</summary>
    public static void Set(string? url, string? displayName)
    {
        var next = (url ?? "").Trim();
        if (UrlValidator.Validate(next) is null) next = "";
        lock (Gate)
        {
            _url = next;
            DisplayName = (displayName ?? "").Trim();
            if (!string.Equals(next, _loadedKey, StringComparison.Ordinal))
            {
                // A new URL is a new cache entry: drop the in-memory texture (the disk cache is
                // keyed by URL hash, so the old entry is simply never asked for again).
                _rawTexture?.Dispose();
                _rawTexture = null;
                _fileTexture = null;
                _loadedKey = "";
                _pending = false;
                _decodedRgba = null;
            }
        }
    }

    /// <summary>Records the signed-in user's profile id (the app's profile id) so the bubble
    /// click can open the user's own profile card. Kept separate from Set so the URL/refetch
    /// logic is untouched by id changes.</summary>
    public static void SetUser(string? userId)
    {
        lock (Gate) UserId = (userId ?? "").Trim();
    }

    /// <summary>The avatar texture, or null while it is loading / unavailable (draw the
    /// placeholder disc). Never blocks the draw thread.</summary>
    public static IDalamudTextureWrap? Texture
    {
        get
        {
            lock (Gate)
            {
                if (_rawTexture is not null) return _rawTexture;
                return _fileTexture?.GetWrapOrDefault();
            }
        }
    }

    /// <summary>The cache folder under the plugin config dir: <c>config/avatars</c> and the
    /// Dalamud texture provider the upload runs on. Set once at startup (Plugin), before any
    /// draw; the bar is a draw-list overlay with no provider plumbing of its own.</summary>
    public static void Configure(string pluginConfigDirectory, ITextureProvider textures)
    {
        lock (Gate)
        {
            _dir = Path.Combine(pluginConfigDirectory, "avatars");
            _textures = textures;
        }
    }

    /// <summary>Kicks the load/refresh for the current URL if needed (the draw thread calls
    /// this once a frame from the bar, then <see cref="Pump"/> to upload).</summary>
    public static void EnsureLoaded()
    {
        string url, dir;
        lock (Gate)
        {
            url = _url;
            dir = _dir;
            if (url.Length == 0 || dir.Length == 0) return;
            if (_loadedKey == url) return; // loaded (may still be refreshing on disk)
            if (_failedKey == url && (DateTime.UtcNow - _failedAtUtc).TotalSeconds < 30) return;
        }
        if (Interlocked.CompareExchange(ref _workerBusy, 1, 0) != 0) return;
        _ = Task.Run(() =>
        {
            try { Work(url, dir); }
            catch { /* a broken avatar never breaks the bar */ }
            finally { Interlocked.Exchange(ref _workerBusy, 0); }
        });
    }

    /// <summary>The background half: read the cached file (or download when missing/stale), then
    /// decode off-thread into raw RGBA and hand it to <see cref="Pump"/> to upload. The meta
    /// sidecar records the fetch time; a same-URL refresh is attempted at most once per
    /// ProfileAvatarCache.RefreshHours.</summary>
    private static void Work(string url, string dir)
    {
        var name = ProfileAvatarCache.FileName(url);
        if (name.Length == 0) return;
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, name);
        var meta = file + ".meta";
        var now = DateTime.UtcNow;
        DateTime? fetched = File.Exists(meta) && DateTime.TryParse(File.ReadAllText(meta).Trim(), null,
            System.Globalization.DateTimeStyles.RoundtripKind, out var t) ? t.ToUniversalTime() : null;
        var haveFile = File.Exists(file) && new FileInfo(file).Length > 0;
        if (!haveFile || ProfileAvatarCache.IsStale(fetched, now))
        {
            using var http = RemoteFetch.NewClient(TimeSpan.FromSeconds(15));
            var bytes = RemoteFetch.TryGetBytes(http, url, UrlValidator.DownloadKind.Image, out _);
            if (bytes is not null && bytes.Length > 0)
            {
                try
                {
                    File.WriteAllBytes(file, bytes);
                    File.WriteAllText(meta, now.ToString("o", System.Globalization.CultureInfo.InvariantCulture));
                }
                catch { /* cache write failed: the in-memory decode below still works */ }
            }
            // A failed re-fetch keeps the old file (if any): the stale picture beats none.
        }
        if (!File.Exists(file)) return;

        byte[]? rgba = null;
        int w = 0, h = 0;
        var path = "";
        var bytesOnDisk = ReadBytes(file);
        if (bytesOnDisk is not null && WebpDecoder.IsWebp(bytesOnDisk))
        {
            var img = WebpDecoder.Decode(bytesOnDisk);
            if (img is not null) { rgba = img.Rgba; w = img.Width; h = img.Height; }
        }
        else if (LooksLikeSupportedFile(bytesOnDisk))
        {
            path = file; // Dalamud's file texture loader handles PNG/JPEG/GIF
        }

        lock (Gate)
        {
            // The URL may have changed while the worker ran: drop a mismatched result.
            if (!string.Equals(_url, url, StringComparison.Ordinal)) return;
            if (rgba is null && path.Length == 0)
            {
                _failedKey = url; _failedAtUtc = DateTime.UtcNow; _loadedKey = url;
                return;
            }
            _resultKey = url;
            _decodedRgba = rgba;
            _decodedW = w;
            _decodedH = h;
            _pendingFile = path;
            _pending = true;
        }
    }

    private static byte[]? ReadBytes(string file)
    {
        try { return File.ReadAllBytes(file); }
        catch { return null; }
    }

    /// <summary>True when the bytes look like a format Dalamud's file texture loader decodes
    /// (PNG / JPEG / GIF); anything else is refused here so the placeholder stays rather than a
    /// broken texture.</summary>
    private static bool LooksLikeSupportedFile(byte[]? b)
    {
        if (b is null || b.Length < 8) return false;
        if (b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47) return true;           // PNG
        if (b[0] == 0xFF && b[1] == 0xD8) return true;                                            // JPEG
        if (b[0] == (byte)'G' && b[1] == (byte)'I' && b[2] == (byte)'F' && b[3] == (byte)'8') return true; // GIF
        return false;
    }

    /// <summary>Creates the framework-thread texture for the worker's last result (CreateFromRaw
    /// must stay on the framework thread). Called once a frame by the bar before drawing.</summary>
    public static void Pump()
    {
        ITextureProvider? textures;
        byte[]? rgba;
        int w, h;
        var file = "";
        string url;
        lock (Gate)
        {
            if (!_pending) return;
            textures = _textures;
            rgba = _decodedRgba;
            w = _decodedW; h = _decodedH;
            file = _pendingFile;
            url = _resultKey;
            _decodedRgba = null;
            _pendingFile = "";
            _pending = false;
        }
        if (textures is null) return;
        try
        {
            if (rgba is not null && w > 0 && h > 0)
            {
                var wrap = textures.CreateFromRaw(RawImageSpecification.Rgba32(w, h), rgba, "wb-avatar");
                lock (Gate)
                {
                    if (!string.Equals(_url, url, StringComparison.Ordinal)) { wrap.Dispose(); return; }
                    _rawTexture?.Dispose();
                    _rawTexture = wrap;
                    _fileTexture = null;
                    _loadedKey = url;
                }
            }
            else if (file.Length > 0)
            {
                var shared = textures.GetFromFile(file);
                lock (Gate)
                {
                    if (!string.Equals(_url, url, StringComparison.Ordinal)) return;
                    _rawTexture?.Dispose();
                    _rawTexture = null;
                    _fileTexture = shared;
                    _loadedKey = url;
                }
            }
        }
        catch { /* upload failed: placeholder stays */ }
    }
}
