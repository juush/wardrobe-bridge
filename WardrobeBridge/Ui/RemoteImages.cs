using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin.Services;

namespace WardrobeBridge.Ui;

/// <summary>
/// Remote images for the tablet apps (AetherLens post pictures, Kupo/profile avatars): downloads
/// each URL once, keeps the bytes on disk in a temp folder keyed by the SHA-1 of the URL (so a
/// plugin reload does not re-download) and caches the texture in memory, keyed by URL, with a
/// cap. PNG/JPEG/GIF go through Dalamud's shared file textures; WebP is decoded here (Dalamud's
/// stb-based loader cannot decode it) and uploaded as a raw RGBA texture. The draw thread calls
/// <see cref="Get"/> every frame; a null result means "not available (yet)" and callers draw
/// their placeholder.
/// </summary>
internal sealed class RemoteImages
{
    private readonly ITextureProvider _textures;
    private readonly IPluginLog _log;
    private readonly System.Net.Http.HttpClient _http;
    private readonly string _dirName;
    private readonly string _tag;

    /// <summary>Cap on cached entries (textures + failed URLs), so a long session with a
    /// rotating feed cannot grow the dictionary without bound. Oldest entries are evicted.</summary>
    internal const int MaxEntries = 256;

    private sealed class Entry
    {
        /// <summary>PNG/JPEG/GIF: Dalamud's shared texture (loaded asynchronously by Dalamud).</summary>
        public ISharedImmediateTexture? Shared;
        /// <summary>WebP: the raw texture we uploaded ourselves (owned; disposed on eviction).</summary>
        public IDalamudTextureWrap? Raw;

        public IDalamudTextureWrap? Resolve() => Raw ?? Shared?.GetWrapOrDefault();
    }

    private readonly Dictionary<string, Entry> _byUrl = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _order = new(); // insertion order, oldest first
    private readonly HashSet<string> _failed = new(StringComparer.Ordinal);

    /// <summary>Optional custom bytes fetcher (URL -> bytes): when set, it replaces the default
    /// RemoteFetch/UrlValidator download (used by the link cards, whose thumbnails come from
    /// marketplace CDNs — outside the tablet's Supabase/fonts allowlist). Signature mirrors
    /// RemoteFetch.TryGetBytes. Throws/returns null on failure as before.</summary>
    public delegate byte[]? BytesFetcher(string url, out string? error);

    private readonly BytesFetcher? bytesFetcher;

    public RemoteImages(ITextureProvider textures, IPluginLog log, System.Net.Http.HttpClient http, string dirName, string tag, BytesFetcher? fetcher = null)
    {
        _textures = textures;
        _log = log;
        _http = http;
        _dirName = dirName;
        _tag = tag;
        bytesFetcher = fetcher;
    }

    /// <summary>The cached texture for the URL, downloading the file once when needed; null when
    /// the URL is empty, failed, or the texture is not decoded yet.</summary>
    public IDalamudTextureWrap? Get(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (_byUrl.TryGetValue(url, out var cached)) return cached.Resolve();
        if (_failed.Contains(url)) return null;

        try
        {
            var file = FileFor(url);
            if (!File.Exists(file) || new FileInfo(file).Length == 0)
            {
                byte[]? bytes;
                string? fetchErr;
                if (bytesFetcher is not null)
                {
                    bytes = bytesFetcher(url, out fetchErr);
                }
                else
                {
                    bytes = WardrobeBridge.Security.RemoteFetch.TryGetBytes(_http, url, WardrobeBridge.Security.UrlValidator.DownloadKind.Image, out var err);
                    fetchErr = err;
                }
                if (bytes is null) throw new InvalidOperationException("image download rejected: " + fetchErr);
                File.WriteAllBytes(file, bytes);
            }
            var entry = Load(file) ?? throw new InvalidOperationException("image could not be decoded");
            Store(url, entry);
            return entry.Resolve();
        }
        catch (Exception e)
        {
            Fail(url);
            _log.Debug(e, $"{_tag} could not load image {url}");
            return null;
        }
    }

    /// <summary>Temp file for the URL: SHA-1 of the URL plus the URL's own extension (so the
    /// file name hints the format; the decoder sniffs the bytes anyway).</summary>
    private string FileFor(string url)
    {
        var dir = Path.Combine(Path.GetTempPath(), _dirName);
        Directory.CreateDirectory(dir);
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(url))).ToLowerInvariant();
        var ext = Path.GetExtension(new Uri(url).AbsolutePath);
        if (string.IsNullOrEmpty(ext) || ext.Length > 5) ext = ".img";
        return Path.Combine(dir, hash + ext);
    }

    /// <summary>Builds a texture entry for a file on disk: WebP is decoded to RGBA and uploaded
    /// as a raw texture; everything else is handed to Dalamud's file texture loader.</summary>
    private Entry? Load(string file)
    {
        if (IsWebpFile(file))
        {
            var img = WardrobeBridge.Security.WebpDecoder.Decode(File.ReadAllBytes(file));
            if (img is null) return null;
            var wrap = _textures.CreateFromRaw(
                RawImageSpecification.Rgba32(img.Width, img.Height), img.Rgba, "wb-webp-" + Path.GetFileNameWithoutExtension(file));
            return new Entry { Raw = wrap };
        }
        return new Entry { Shared = _textures.GetFromFile(file) };
    }

    private static bool IsWebpFile(string file)
    {
        try
        {
            using var fs = File.OpenRead(file);
            Span<byte> head = stackalloc byte[12];
            var n = fs.Read(head);
            if (n < 12) return false;
            return head[0] == (byte)'R' && head[1] == (byte)'I' && head[2] == (byte)'F' && head[3] == (byte)'F'
                && head[8] == (byte)'W' && head[9] == (byte)'E' && head[10] == (byte)'B' && head[11] == (byte)'P';
        }
        catch
        {
            return false;
        }
    }

    private void Store(string url, Entry entry)
    {
        if (!_byUrl.ContainsKey(url))
        {
            _order.AddLast(url);
            if (_order.Count > MaxEntries && _order.First is { } oldest)
            {
                _order.RemoveFirst();
                if (_byUrl.Remove(oldest.Value, out var evicted))
                    evicted.Raw?.Dispose();
            }
        }
        _byUrl[url] = entry;
    }

    private void Fail(string url)
    {
        if (_failed.Count >= MaxEntries)
            _failed.Clear();
        _failed.Add(url);
    }
}
