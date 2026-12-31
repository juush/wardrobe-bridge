using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ManagedFontAtlas;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace WardrobeBridge.Ui;

/// <summary>
/// The font the tablet draws with, synced from the Wardrobe desktop app: the app sends its
/// computed UI font family + weight (see bridgeNotify tabletFont), the plugin downloads the
/// matching TrueType file once from Google Fonts (ImGui/stb_truetype can't read the woff2 the
/// app itself uses), caches it in the plugin config folder and registers it on Dalamud's font
/// atlas. The handle is pushed around the tablet's draw, so the tablet text matches the app.
/// </summary>
internal static class TabletFont
{
    private static readonly HttpClient Http = WardrobeBridge.Security.RemoteFetch.NewClient(TimeSpan.FromSeconds(20));
    private static readonly object Gate = new();

    private static IFontHandle? _handle;
    private static string? _currentKey;
    private static string? _pendingKey;
    private static string? _dir;

    /// <summary>The registered font, or null when the app hasn't synced one (use Dalamud's default).</summary>
    public static IFontHandle? Handle => _handle;

    public static string? Directory { set => _dir = value; }

    /// <summary>Pushes the synced font for the tablet draw; dispose the result to pop it.
    /// Returns null when no synced font is available (Dalamud's default font stays in use).</summary>
    public static IDisposable? Push()
    {
        var h = _handle;
        return h is not null && h.Available ? h.Push() : null;
    }

    /// <summary>Called from the HTTP thread with the app's computed font family and weight.</summary>
    public static void Request(string? family, int weight)
    {
        if (string.IsNullOrWhiteSpace(family))
            return;
        // CSS font stacks can be a list ("Cormorant Garamond, ui-serif, ..."): take the first name.
        var first = family.Split(',')[0].Trim().Trim('"', '\'').Trim();
        if (first.Length == 0)
            return;
        weight = Math.Clamp(weight <= 0 ? 500 : weight, 100, 900);
        var key = $"{first}|{weight}";
        lock (Gate)
        {
            if (_currentKey == key || _pendingKey == key)
                return;
            _pendingKey = key;
        }
        _ = Task.Run(() => LoadAsync(key, first, weight));
    }

    private static async Task LoadAsync(string key, string family, int weight)
    {
        try
        {
            var dir = _dir ?? Path.Combine(Path.GetTempPath(), "WardrobeBridge");
            var fonts = Path.Combine(dir, "fonts");
            System.IO.Directory.CreateDirectory(fonts);
            var safe = Regex.Replace(family, "[^A-Za-z0-9]+", "_");
            var path = Path.Combine(fonts, $"{safe}-{weight}.ttf");

            if (!File.Exists(path))
            {
                var cssUrl = $"https://fonts.googleapis.com/css2?family={Uri.EscapeDataString(family).Replace("%20", "+")}:wght@{weight}";
                var cssBytes = WardrobeBridge.Security.RemoteFetch.TryGetBytes(Http, cssUrl, WardrobeBridge.Security.UrlValidator.DownloadKind.Css, out var cssErr);
                if (cssBytes is null)
                {
                    Plugin.Log.Warning("WardrobeBridge: Google Fonts CSS rejected for " + family + ": " + cssErr);
                    return;
                }
                var css = System.Text.Encoding.UTF8.GetString(cssBytes);
                var match = Regex.Match(css, @"url\(([^)]+)\)\s*format\('truetype'\)");
                if (!match.Success)
                    match = Regex.Match(css, @"url\(([^)]+)\)");
                if (!match.Success)
                {
                    Plugin.Log.Warning("WardrobeBridge: no TrueType URL in Google Fonts CSS for " + family);
                    return;
                }
                // The CSS points at a relative or gstatic URL: resolve it against the CSS URL
                // and re-validate (font hosts only) before downloading.
                var fontUrl = WardrobeBridge.Security.UrlValidator.ResolveRedirect(
                    WardrobeBridge.Security.UrlValidator.Validate(cssUrl, forFonts: true)!, match.Groups[1].Value, forFonts: true);
                if (fontUrl is null)
                {
                    Plugin.Log.Warning("WardrobeBridge: Google Fonts file URL rejected for " + family);
                    return;
                }
                var bytes = WardrobeBridge.Security.RemoteFetch.TryGetBytes(Http, fontUrl.AbsoluteUri, WardrobeBridge.Security.UrlValidator.DownloadKind.Font, out var fontErr);
                if (bytes is null)
                {
                    Plugin.Log.Warning("WardrobeBridge: Google Fonts file rejected for " + family + ": " + fontErr);
                    return;
                }
                await File.WriteAllBytesAsync(path, bytes).ConfigureAwait(false);
            }

            await Plugin.Framework.RunOnFrameworkThread(() =>
            {
                var atlas = Plugin.PluginInterface.UiBuilder.FontAtlas;
                // Fixed base size: the tablet scales the font itself (TabletSize), independent of
                // the game's / app's font size.
                const float sizePx = 18f;
                var handle = atlas.NewDelegateFontHandle(step =>
                {
                    step.OnPreBuild(pre =>
                    {
                        var config = new SafeFontConfig { SizePx = sizePx };
                        pre.AddFontFromFile(path, in config);
                    });
                });
                var old = _handle;
                _handle = handle;
                old?.Dispose();
                lock (Gate)
                {
                    _currentKey = key;
                    if (_pendingKey == key)
                        _pendingKey = null;
                }
                Plugin.Log.Info($"WardrobeBridge: tablet font set to {family} {weight}");
            }).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            lock (Gate)
            {
                if (_pendingKey == key)
                    _pendingKey = null;
            }
            Plugin.Log.Warning(e, "WardrobeBridge: could not load tablet font " + family);
        }
    }
}
