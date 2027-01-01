using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ManagedFontAtlas;
using System.Net.Http;
using System.Text.RegularExpressions;
using WardrobeBridge.Security;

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
    private static bool _baseRequested;

    /// <summary>The user's Settings "Font" pick: a config value ("geist" / "legacy") or null for
    /// the default (Geist). Resolved through Security/TabletFontPolicy.Decide; set at startup
    /// (from the config) and whenever the Settings row changes it (SetUserFont).</summary>
    private static string? _userPick;

    /// <summary>The app-synced family + weight from the last tablet_font beacon, remembering what
    /// the app wants so switching back to Legacy re-applies it without waiting for the next sync.</summary>
    private static (string Family, int Weight)? _appSync;

    /// <summary>The registered font, or null when neither the default nor the startup base font
    /// has been built yet (use Dalamud's default).</summary>
    public static IFontHandle? Handle => _handle;

    public static string? Directory { set => _dir = value; }

    /// <summary>Pushes the current font for the tablet draw; dispose the result to pop it.
    /// Returns null when no font is available (Dalamud's default font stays in use).</summary>
    public static IDisposable? Push()
    {
        var h = _handle;
        return h is not null && h.Available ? h.Push() : null;
    }

    /// <summary>The stored user pick (config value or null = default Geist).</summary>
    public static string? UserPick
    {
        get => _userPick;
        set => _userPick = value;
    }

    /// <summary>The Settings "Font" pick changed: store it, then apply immediately — Geist loads
    /// the Geist face, Legacy restores the app-synced font (if the app synced one) or the
    /// Dalamud-default base font. A failed download leaves the previous font in place.</summary>
    public static void SetUserFont(Security.TabletFontChoice choice)
    {
        _userPick = Security.TabletFontPolicy.ToConfigValue(choice);
        switch (choice)
        {
            case Security.TabletFontChoice.Geist:
                _ = Task.Run(() => LoadAsync(GeistKey, Security.TabletFontPolicy.GeistFamily, Security.TabletFontPolicy.GeistWeight));
                break;
            case Security.TabletFontChoice.Legacy:
                if (_appSync is { } a)
                    _ = Task.Run(() => LoadAsync(KeyOf(a.Family, a.Weight), a.Family, a.Weight));
                else
                    _ = Task.Run(LoadBaseAsync);
                break;
        }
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
        _appSync = (first, weight);
        switch (Security.TabletFontPolicy.Decide(_userPick, isAppSync: true, needsLegacyBase: false))
        {
            case Security.TabletFontSource.Geist:
                // A user pick of Geist wins over the app's sync: load Geist (weight 500).
                _ = Task.Run(() => LoadAsync(GeistKey, Security.TabletFontPolicy.GeistFamily, Security.TabletFontPolicy.GeistWeight));
                break;
            case Security.TabletFontSource.AppSync:
                _ = Task.Run(() => LoadAsync(KeyOf(first, weight), first, weight));
                break;
            default:
                break;
        }
    }

    /// <summary>
    /// Called once at plugin startup: builds a base tablet font so the tablet — and the
    /// messenger's emoji and shortcodes — render even when the desktop app is not running and
    /// never syncs a font. With the default Geist pick this is the Geist Sans face via the same
    /// Google Fonts download/cache/atlas machinery (weight 500, emoji merge kept); with the
    /// Legacy pick it is Dalamud's default face + the BMP emoji merge. A synced app font
    /// replaces this handle (Legacy) — a Geist pick always wins over a sync.
    /// </summary>
    public static void EnsureBaseFont()
    {
        lock (Gate)
        {
            if (_baseRequested || _handle is not null)
                return;
            _baseRequested = true;
        }
        switch (Security.TabletFontPolicy.Decide(_userPick, isAppSync: false, needsLegacyBase: true))
        {
            case Security.TabletFontSource.Geist:
                _ = Task.Run(() => LoadAsync(GeistKey, Security.TabletFontPolicy.GeistFamily, Security.TabletFontPolicy.GeistWeight));
                break;
            case Security.TabletFontSource.BaseDefault:
                _ = Task.Run(LoadBaseAsync);
                break;
            default:
                break;
        }
    }

    private static string GeistKey => KeyOf(Security.TabletFontPolicy.GeistFamily, Security.TabletFontPolicy.GeistWeight);
    private static string KeyOf(string family, int weight) => $"{family}|{weight}";

    private static async Task LoadBaseAsync()
    {
        try
        {
            var dir = _dir ?? Path.Combine(Path.GetTempPath(), "WardrobeBridge");
            var fonts = Path.Combine(dir, "fonts");
            System.IO.Directory.CreateDirectory(fonts);
            var (emojiPath, symbolsPath) = await EnsureEmojiFontAsync(fonts).ConfigureAwait(false);
            await Plugin.Framework.RunOnFrameworkThread(() =>
            {
                // A synced app font may have landed while we were downloading: keep it.
                if (_handle is not null)
                    return;
                var atlas = Plugin.PluginInterface.UiBuilder.FontAtlas;
                const float sizePx = 18f;
                var handle = atlas.NewDelegateFontHandle(step =>
                {
                    step.OnPreBuild(pre =>
                    {
                        var main = pre.AddDalamudDefaultFont(sizePx);
                        MergeEmoji(pre, main, emojiPath, symbolsPath, sizePx);
                    });
                });
                _handle = handle;
                Plugin.Log.Info("Atelier: base tablet font set (Dalamud default + emoji)");
                LogIfFailed(handle, "base font");
            }).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Plugin.Log.Warning(e, "Atelier: could not create the base tablet font");
        }
    }

    /// <summary>Surfaces a font-atlas build failure: Dalamud stores it on the handle
    /// (LoadException) and the handle simply stays unavailable — without reading it back a
    /// failed build would silently fall back to the unmerged default face.</summary>
    private static void LogIfFailed(IFontHandle handle, string what)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await handle.WaitAsync().ConfigureAwait(false);
                var err = handle.LoadException;
                if (err is not null)
                    Plugin.Log.Warning(err, "Atelier: tablet font build failed (" + what + ")");
            }
            catch (Exception e)
            {
                Plugin.Log.Warning(e, "Atelier: tablet font wait failed (" + what + ")");
            }
        });
    }

    /// <summary>Merges the BMP symbol faces into <paramref name="main"/>: Noto Emoji for the
    /// emoji-block glyphs (sword U+2694, sparkles U+2728, star U+2B50, the composer toggle U+263A)
    /// and Noto Sans Symbols 2 for the rest of 2600-27BF / 2B00-2BFF (the outline hearts and
    /// dingbats U+2661, U+2606, U+2727 ... that Noto Emoji's BMP range does not cover). Both are
    /// merged into the same ImFont; glyphs already present from the main face are left alone, so
    /// the two faces only add what the text face lacks.</summary>
    private static void MergeEmoji(IFontAtlasBuildToolkitPreBuild pre, ImFontPtr main, string? emojiPath, string? symbolsPath, float sizePx)
    {
        var hasMain = false;
        unsafe { hasMain = !main.IsNull; }
        if (!hasMain)
            return;
        if (emojiPath is not null)
        {
            var emoji = new SafeFontConfig { SizePx = sizePx, MergeFont = main, GlyphRanges = EmojiRanges };
            pre.AddFontFromFile(emojiPath, in emoji);
        }
        if (symbolsPath is not null)
        {
            var symbols = new SafeFontConfig { SizePx = sizePx, MergeFont = main, GlyphRanges = EmojiRanges };
            pre.AddFontFromFile(symbolsPath, in symbols);
        }
    }

    /// <summary>Codepoints the emoji face (Noto Emoji) must contain before it is merged: the
    /// catalog/picker glyphs it is the source for (sword, sparkles, star, the composer toggle)
    /// and an aggregate that proves this is the full BMP emoji set, not Google Fonts' BMP-only
    /// subset. Verified against Noto Emoji v65's cmap.</summary>
    private static readonly int[] RequiredEmojiCodepoints =
    {
        0x2694, 0x2728, 0x2B50, 0x263A, 0x2764, 0x2665, 0x26A1, 0x2705, 0x274C,
    };

    /// <summary>Codepoints the symbols face (Noto Sans Symbols 2) must contain: it is the source
    /// for the dingbat/arrow part of the merged blocks (outline hearts, stars, arrows U+2727 ...
    /// that Noto Emoji lacks). Verified against its v25 cmap: the emoji-block codepoints it
    /// legitimately does not carry (U+2728, U+2694, U+263A, U+27BF) are the emoji face's job.</summary>
    private static readonly int[] RequiredSymbolsCodepoints =
    {
        0x2661, 0x2665, 0x2606, 0x2726, 0x2727, 0x2B50, 0x2B00, 0x2BFF,
    };

    private static bool IsCovered(byte[] bytes, IReadOnlyList<int> required)
    {
        try
        {
            var missing = SymbolFontCmap.Missing(bytes, required);
            if (missing.Count == 0)
                return true;
            if (SymbolFontCmap.ReadBmpCodepoints(bytes) is { } set)
                Plugin.Log.Info($"Atelier: downloaded face covers {set.Count} BMP codepoints but lacks {string.Join(",", missing.Select(c => "U+" + c.ToString("X4")))}");
            Plugin.Log.Warning($"Atelier: downloaded symbol font lacks {missing.Count} required codepoint(s), e.g. U+{missing[0]:X4}");
            return false;
        }
        catch (Exception e)
        {
            Plugin.Log.Warning(e, "Atelier: could not validate downloaded symbol font");
            return false;
        }
    }

    private static bool IsCovered(string path, IReadOnlyList<int> required)
    {
        try
        {
            var bytes = File.ReadAllBytes(path);
            var missing = SymbolFontCmap.Missing(bytes, required);
            if (missing.Count == 0)
                return true;
            if (SymbolFontCmap.ReadBmpCodepoints(bytes) is { } set)
                Plugin.Log.Info($"Atelier: {Path.GetFileName(path)} covers {set.Count} BMP codepoints but lacks {string.Join(",", missing.Select(c => "U+" + c.ToString("X4")))}");
            Plugin.Log.Warning($"Atelier: symbol font {Path.GetFileName(path)} lacks {missing.Count} required codepoint(s), e.g. U+{missing[0]:X4}");
            return false;
        }
        catch (Exception e)
        {
            Plugin.Log.Warning(e, "Atelier: could not validate symbol font " + Path.GetFileName(path));
            return false;
        }
    }

    /// <summary>
    /// BMP-only emoji ranges for the merged symbol faces. Noto Emoji is a static face in this
    /// build (cmap format 4 + 12, full emoji coverage up to U+1FAFF); ImGui's glyph ranges are
    /// 16-bit (ushort pairs) so only the BMP part can be merged: Misc Symbols/Dingbats (2600-27BF,
    /// which includes the catalog's sword U+2694 and heart U+2764) and Misc Symbols and Arrows
    /// (2B00-2BFF, star U+2B50). VS16 (FE0F) is stripped at draw time instead of being registered,
    /// so it cannot render as a stray box. Must be zero-terminated at an even index — Dalamud
    /// validates that.
    /// NOTE: astral codepoints (U+1F300+) cannot be expressed by Dalamud's ushort ranges; those
    /// keep the game's placeholder box. See Task 4 notes.
    /// </summary>
    private static readonly ushort[] EmojiRanges = { 0x2600, 0x27BF, 0x2B00, 0x2BFF, 0 };

    /// <summary>Ensures the two BMP symbol faces exist in the fonts folder, each validated for
    /// the codepoints it is merged for: Noto Emoji (emoji-block glyphs) and Noto Sans Symbols 2
    /// (the rest of 2600-27BF / 2B00-2BFF — outline hearts, dingbats, arrows that Noto Emoji's
    /// BMP range does not carry). Downloads only what is missing or fails validation. Either
    /// path may be null when its download is not possible: the tablet then simply lacks the
    /// merged glyphs of that face.</summary>
    private static async Task<(string? Emoji, string? Symbols)> EnsureEmojiFontAsync(string fonts)
    {
        var emoji = await EnsureSymbolFaceAsync(fonts,
            "NotoEmoji-400.v2.ttf", "Noto Emoji", "NotoEmoji-400.ttf",
            RequiredEmojiCodepoints, "Noto Emoji").ConfigureAwait(false);
        var symbols = await EnsureSymbolFaceAsync(fonts,
            "NotoSansSymbols2-400.v2.ttf", "Noto Sans Symbols 2", "NotoSansSymbols2-400.ttf",
            RequiredSymbolsCodepoints, "Noto Sans Symbols 2").ConfigureAwait(false);
        return (emoji, symbols);
    }

    /// <summary>One symbol face: reuse the cached file when it passes the cmap coverage gate,
    /// otherwise download the full static vector face from Google Fonts (the CSS endpoint's
    /// truetype URL — the same allowlisted hosts as the app's UI font), validate the bytes, and
    /// cache them. A pre-v2 cache file (the old, BMP-subset NotoEmoji-400.ttf) is deleted so a
    /// stale bad file never wins over a fresh download.</summary>
    private static async Task<string?> EnsureSymbolFaceAsync(string fonts, string fileName, string family,
        string legacyFileName, int[] required, string label)
    {
        var path = Path.Combine(fonts, fileName);
        if (File.Exists(path) && new FileInfo(path).Length > 0
            && IsCovered(path, required))
            return path;

        // Invalidate the old cache name (v1 NotoEmoji-400.ttf): it was the BMP subset.
        var legacy = Path.Combine(fonts, legacyFileName);
        try
        {
            if (File.Exists(legacy))
            {
                File.Delete(legacy);
                Plugin.Log.Info($"Atelier: deleted stale symbol font cache {legacyFileName}");
            }
        }
        catch (Exception e)
        {
            Plugin.Log.Warning(e, "Atelier: could not delete stale symbol font " + legacyFileName);
        }

        try
        {
            var cssUrl = $"https://fonts.googleapis.com/css2?family={Uri.EscapeDataString(family).Replace("%20", "+")}";
            var cssBytes = WardrobeBridge.Security.RemoteFetch.TryGetBytes(Http, cssUrl, WardrobeBridge.Security.UrlValidator.DownloadKind.Css, out var cssErr);
            if (cssBytes is null)
            {
                Plugin.Log.Warning($"Atelier: {label} CSS rejected: " + cssErr);
                return null;
            }
            var css = System.Text.Encoding.UTF8.GetString(cssBytes);
            // A static (non-variable) face: the CSS has one @font-face with a truetype URL. A
            // variable face would list several stops; take the first truetype URL either way.
            var match = Regex.Match(css, @"url\(([^)]+)\)\s*format\('truetype'\)");
            if (!match.Success)
                match = Regex.Match(css, @"url\(([^)]+)\)");
            if (!match.Success)
            {
                Plugin.Log.Warning($"Atelier: no TrueType URL in {label} CSS");
                return null;
            }
            var fontUrl = WardrobeBridge.Security.UrlValidator.ResolveRedirect(
                WardrobeBridge.Security.UrlValidator.Validate(cssUrl, forFonts: true)!, match.Groups[1].Value, forFonts: true);
            if (fontUrl is null)
            {
                Plugin.Log.Warning($"Atelier: {label} file URL rejected");
                return null;
            }
            var bytes = WardrobeBridge.Security.RemoteFetch.TryGetBytes(Http, fontUrl.AbsoluteUri, WardrobeBridge.Security.UrlValidator.DownloadKind.Font, out var fontErr);
            if (bytes is null)
            {
                Plugin.Log.Warning($"Atelier: {label} file rejected: " + fontErr);
                return null;
            }
            if (bytes.Length == 0)
                return null;
            // Coverage gate: the merge is only as good as the face's cmap. Refusing an
            // under-covered file (the old subset would draw "?" boxes for the codepoints it
            // lacks) fails closed — no merge is better than a half-covered one.
            if (!IsCovered(bytes, required))
            {
                Plugin.Log.Warning($"Atelier: {label} download fails BMP symbol coverage — not cached");
                return null;
            }
            await File.WriteAllBytesAsync(path, bytes).ConfigureAwait(false);
            Plugin.Log.Info($"Atelier: cached symbol font {fileName}");
            return path;
        }
        catch (Exception e)
        {
            Plugin.Log.Warning(e, "Atelier: could not download the symbol font " + label);
            return null;
        }
    }

    private static async Task LoadAsync(string key, string family, int weight)
    {
        try
        {
            // Same face+weight already registered and healthy: rebuilding would create a new
            // delegate font handle, rebuild the font atlas and dispose the old handle — a
            // one-frame whole-tablet flicker. The app's periodic tablet_font sync beacon used
            // to trigger exactly that every ~12s ("random" full-tablet redraws), so dedup on
            // the key before any work. A FAILED build leaves the key unset here only if the
            // exception fires before registration; atlas build failures surface later via
            // LogIfFailed and are not retried by beacons (they log a Warning instead).
            lock (Gate)
            {
                if (_currentKey == key && _handle is { Available: true })
                    return;
            }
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
                    Plugin.Log.Warning("Atelier: Google Fonts CSS rejected for " + family + ": " + cssErr);
                    return;
                }
                var css = System.Text.Encoding.UTF8.GetString(cssBytes);
                var match = Regex.Match(css, @"url\(([^)]+)\)\s*format\('truetype'\)");
                if (!match.Success)
                    match = Regex.Match(css, @"url\(([^)]+)\)");
                if (!match.Success)
                {
                    Plugin.Log.Warning("Atelier: no TrueType URL in Google Fonts CSS for " + family);
                    return;
                }
                // The CSS points at a relative or gstatic URL: resolve it against the CSS URL
                // and re-validate (font hosts only) before downloading.
                var fontUrl = WardrobeBridge.Security.UrlValidator.ResolveRedirect(
                    WardrobeBridge.Security.UrlValidator.Validate(cssUrl, forFonts: true)!, match.Groups[1].Value, forFonts: true);
                if (fontUrl is null)
                {
                    Plugin.Log.Warning("Atelier: Google Fonts file URL rejected for " + family);
                    return;
                }
                var bytes = WardrobeBridge.Security.RemoteFetch.TryGetBytes(Http, fontUrl.AbsoluteUri, WardrobeBridge.Security.UrlValidator.DownloadKind.Font, out var fontErr);
                if (bytes is null)
                {
                    Plugin.Log.Warning("Atelier: Google Fonts file rejected for " + family + ": " + fontErr);
                    return;
                }
                await File.WriteAllBytesAsync(path, bytes).ConfigureAwait(false);
            }

            // Emoji fallback: merged into the main face after the base font is built. Astral emoji
            // can't be registered through Dalamud's ushort ranges, so the merge covers the BMP
            // blocks only; failure to fetch it is non-fatal (text simply uses the game fallback).
            var (emojiPath, symbolsPath) = await EnsureEmojiFontAsync(fonts).ConfigureAwait(false);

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
                        var main = pre.AddFontFromFile(path, in config);
                        MergeEmoji(pre, main, emojiPath, symbolsPath, sizePx);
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
                Plugin.Log.Info($"Atelier: tablet font set to {family} {weight}");
                LogIfFailed(handle, $"app font {family} {weight}");
            }).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            lock (Gate)
            {
                if (_pendingKey == key)
                    _pendingKey = null;
            }
            Plugin.Log.Warning(e, "Atelier: could not load tablet font " + family);
        }
    }
}
