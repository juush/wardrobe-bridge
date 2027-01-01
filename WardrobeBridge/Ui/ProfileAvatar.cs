using System.Numerics;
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
/// worker; the raw-RGBA texture is uploaded on the framework thread by <see cref="Pump"/> (called
/// once a frame from the bar) — <see cref="Texture"/> is null until then and callers draw their
/// placeholder. Only the app's own URL (pushed in the /notify "user" object) is ever fetched,
/// and it goes through the same RemoteFetch allowlist/size rules as every other remote image.
/// </summary>
internal sealed class ProfileAvatar
{
    /// <summary>The <c>POST /notify</c> "user" object: the signed-in account's own profile.
    /// Only the display name + avatar URL are read (values the app already has).</summary>
    public static string DisplayName { get; private set; } = "";

    private static readonly object Gate = new();
    private static string _url = "";
    private static string _dir = "";
    private static byte[]? _decodedRgba;
    private static int _decodedW, _decodedH;
    private static bool _pending;
    private static string? _loadedKey;
    private static IDalamudTextureWrap? _texture;
    private static DateTime _failedAtUtc = DateTime.MinValue;
    private static string _failedKey = "";

    /// <summary>Serialises the background work (one fetch/decode at a time, latest URL wins).</summary>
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
            // A new URL is a new cache entry: drop the in-memory texture (the disk cache is
            // keyed by URL hash, so the old entry is simply never asked for again).
            if (!string.Equals(next, _loadedKey, StringComparison.Ordinal))
            {
                _texture?.Dispose();
                _texture = null;
                _loadedKey = null;
                _decodedRgba = null;
            }
        }
    }

    /// <summary>The avatar texture, or null while it is loading / unavailable (draw the
    /// placeholder disc). Never blocks the draw thread.</summary>
    public static IDalamudTextureWrap? Texture
    {
        get { lock (Gate) return _texture; }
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

    private static ITextureProvider? _textures;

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
            if (_texture is not null) return; // loaded (may still be refreshing on disk)
            if (_loadedKey == url) return;    // already loaded this URL (or its fetch failed)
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
        var raw = Decode(File.ReadAllBytes(file));
        lock (Gate)
        {
            // The URL may have changed while the worker ran: drop a mismatched result.
            if (!string.Equals(_url, url, StringComparison.Ordinal)) return;
            if (raw is null)
            {
                _failedKey = url; _failedAtUtc = DateTime.UtcNow; _loadedKey = url;
                return;
            }
            _decodedRgba = raw.Value.Rgba;
            _decodedW = raw.Value.Width;
            _decodedH = raw.Value.Height;
            _pending = true;
        }
    }

    /// <summary>Decodes the cached avatar bytes to raw RGBA (WebP via the bundled ImageSharp
    /// decoder, PNG via the pure decoder; anything else returns null and the bubble shows the
    /// placeholder — avatars are tiny, a small raw upload is cheaper than the file-texture path
    /// and needs no PNG/JPEG/WebP branch in the draw).</summary>
    private static (byte[] Rgba, int Width, int Height)? Decode(byte[] bytes)
    {
        if (bytes.Length < 8) return null;
        // WebP: "RIFF"…"WEBP"
        if (bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F'
            && bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P')
        {
            var img = WebpDecoder.Decode(bytes);
            return img is null ? null : (img.Rgba, img.Width, img.Height);
        }
        // PNG (8-bit RGB/RGBA, non-interlaced)
        if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
        {
            var img = PngDecoder.Decode(bytes);
            return img is null ? null : (img.Rgba, img.Width, img.Height);
        }
        return null;
    }

    /// <summary>Uploads a background-decoded avatar on the framework thread (CreateFromRaw must
    /// stay on it). Called once a frame by the bar before drawing.</summary>
    public static void Pump()
    {
        ITextureProvider? textures;
        byte[]? rgba = null;
        int w = 0, h = 0;
        string url = "";
        lock (Gate)
        {
            if (!_pending || _decodedRgba is null) return;
            textures = _textures;
            rgba = _decodedRgba; w = _decodedW; h = _decodedH; url = _url;
            _decodedRgba = null; _pending = false;
        }
        if (textures is null || rgba is null || w <= 0 || h <= 0) return;
        try
        {
            var wrap = textures.CreateFromRaw(RawImageSpecification.Rgba32(w, h), rgba, "wb-avatar");
            lock (Gate)
            {
                if (!string.Equals(_url, url, StringComparison.Ordinal))
                {
                    wrap.Dispose();
                    return;
                }
                _texture?.Dispose();
                _texture = wrap;
                _loadedKey = url;
            }
        }
        catch { /* upload failed: placeholder stays */ }
    }
}
