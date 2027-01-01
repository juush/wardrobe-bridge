using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin.Services;
using System.Numerics;
using WardrobeBridge.Security;

namespace WardrobeBridge.Ui;

/// <summary>
/// Baked texture atlas for the messenger's astral catalog emoji (U+1F300+). ImGui's glyph
/// ranges are 16-bit, so the tablet font atlas can only carry BMP emoji; the astral ones draw
/// as "?" boxes. This atlas sidesteps the font entirely: the glyphs are pre-rendered offline by
/// <c>tools/emoji_atlas.py</c> from the bundled Noto Emoji face into <c>Assets/emoji-atlas.png</c>
/// plus a small manifest (<c>Assets/emoji-atlas.txt</c>, codepoint -> cell), both embedded in the
/// assembly. At runtime the PNG is decoded once, uploaded as a Dalamud texture via
/// <see cref="ITextureProvider.CreateFromRaw"/> (the same path the GIF frames use) and drawn
/// with <c>dl.AddImage</c>.
///
/// Failure mode: a missing/invalid resource leaves the atlas unavailable — every call is a
/// no-op returning false, so draw paths fall back to text without throwing. Loading is lazy:
/// nothing happens until the first draw asks for a glyph.
/// </summary>
internal sealed class EmojiAtlas
{
    private const string ManifestResource = "WardrobeBridge.emoji-atlas.txt";
    private const string PngResource = "WardrobeBridge.emoji-atlas.png";

    private readonly object _gate = new();
    private readonly ITextureProvider _textures;
    private readonly IPluginLog? _log;

    private bool _tried;
    private IDalamudTextureWrap? _texture;
    private EmojiAtlasData _data = EmojiAtlasData.Empty;

    /// <summary>A per-glyph lookup result is a cell in the atlas; the UV rect is derived on draw.</summary>
    public EmojiAtlas(ITextureProvider textures, IPluginLog? log = null)
    {
        _textures = textures;
        _log = log;
    }

    /// <summary>True when the manifest parsed and the texture is uploaded: the atlas can draw.</summary>
    public bool Ready
    {
        get
        {
            EnsureLoaded();
            return _texture is not null && _texture.Width > 0 && _texture.Height > 0 && _data.Count > 0;
        }
    }

    /// <summary>The atlas texture (null until loaded / when unavailable).</summary>
    public IDalamudTextureWrap? Texture
    {
        get
        {
            EnsureLoaded();
            return _texture;
        }
    }

    /// <summary>The parsed manifest (codepoint -> cell), or <see cref="EmojiAtlasData.Empty"/>.</summary>
    public EmojiAtlasData Data
    {
        get
        {
            EnsureLoaded();
            return _data;
        }
    }

    /// <summary>True when <paramref name="glyph"/> (first codepoint) has an atlas cell.</summary>
    public bool Has(string? glyph)
    {
        EnsureLoaded();
        return _texture is not null && _data.TryGetGlyph(glyph, out _);
    }

    /// <summary>Looks up a glyph string's atlas cell and returns its normalised UV rect
    /// (U0,V0,U1,V1). False (and a zero rect) when the atlas is unavailable or the glyph has
    /// no cell. Dictionary-based, no allocation.</summary>
    public bool TryGet(string? glyph, out Vector4 uvRect)
    {
        uvRect = default;
        EnsureLoaded();
        if (_texture is null && _data.Count == 0)
            return false;
        if (!_data.TryGetGlyph(glyph, out var cell))
            return false;
        var (u0, v0, u1, v1) = _data.UvFor(cell);
        uvRect = new Vector4(u0, v0, u1, v1);
        return true;
    }

    /// <summary>Draws the atlas cell for <paramref name="glyph"/> centred in a square of
    /// <paramref name="size"/> at <paramref name="pos"/> (top-left), tinted. Returns false (and
    /// draws nothing) when the atlas is unavailable or the glyph has no cell — the caller keeps
    /// its text path. No allocation in the success path.</summary>
    public bool Draw(ImDrawListPtr dl, Vector2 pos, float size, string? glyph, uint tint)
    {
        var tex = Texture;
        if (tex is null || size <= 0f || !_data.TryGetGlyph(glyph, out var cell))
            return false;
        var (u0, v0, u1, v1) = _data.UvFor(cell);
        dl.AddImage(tex.Handle, pos, pos + new Vector2(size, size), new Vector2(u0, v0), new Vector2(u1, v1), tint);
        return true;
    }

    /// <inheritdoc cref="Draw(ImDrawListPtr,Vector2,float,string?,uint)"/>
    public bool Draw(ImDrawListPtr dl, Vector2 pos, float size, string? glyph, Vector4 tint)
        => Draw(dl, pos, size, glyph, TabletChrome.GuiColor(tint));

    /// <summary>Drops the uploaded texture (call on plugin dispose).</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _texture?.Dispose();
            _texture = null;
            _data = EmojiAtlasData.Empty;
            _tried = false;
        }
    }

    private void EnsureLoaded()
    {
        if (_tried) return;
        lock (_gate)
        {
            if (_tried) return;
            _tried = true;
            try
            {
                var asm = typeof(EmojiAtlas).Assembly;
                string? manifest = null;
                using (var ms = asm.GetManifestResourceStream(ManifestResource))
                {
                    if (ms is not null)
                    {
                        using var sr = new StreamReader(ms);
                        manifest = sr.ReadToEnd();
                    }
                }
                _data = EmojiAtlasData.Parse(manifest);
                if (_data.Count == 0)
                {
                    _log?.Debug("Atelier: emoji atlas manifest missing or empty — astral emoji stay text");
                    return;
                }
                byte[]? png = null;
                using (var ms = asm.GetManifestResourceStream(PngResource))
                {
                    if (ms is not null)
                    {
                        using var mem = new MemoryStream();
                        ms.CopyTo(mem);
                        png = mem.ToArray();
                    }
                }
                var img = PngDecoder.Decode(png);
                if (img is null || img.Width != _data.Columns * _data.CellSize || img.Height != _data.Rows * _data.CellSize)
                {
                    _log?.Debug("Atelier: emoji atlas PNG missing or does not match the manifest — astral emoji stay text");
                    return;
                }
                var spec = RawImageSpecification.Rgba32(img.Width, img.Height);
                _texture = _textures.CreateFromRaw(spec, img.Rgba, "wb-emoji-atlas");
            }
            catch (Exception e)
            {
                _log?.Debug(e, "Atelier: emoji atlas load failed — astral emoji stay text");
                _texture = null;
                _data = EmojiAtlasData.Empty;
            }
        }
    }
}
