using System.Numerics;
using System.Runtime.InteropServices;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace WardrobeBridge;

/// <summary>
/// Reads the local player's live character models (the .mdl blobs the game currently has loaded for
/// the character — body, hair, face, gear, weapons) straight out of game memory and decodes them into
/// plain triangle meshes the Wardrobe app can render in three.js.
///
/// The model format is FFXIV's MDL container; the parser below follows the layout documented by
/// xivModdingFramework (TexTools): header, path block, model data, LoD table, per-mesh vertex stream
/// layouts, mesh headers, mesh parts, then the vertex/index buffers.
/// </summary>
public sealed unsafe class ModelCapture
{
    private readonly IObjectTable _objects;
    private readonly IFramework _framework;
    private readonly IPluginLog _log;
    private readonly Penumbra _penumbra;
    private readonly IDataManager _dataManager;
    private readonly Dictionary<string, (int Width, int Height, byte[] Rgba)?> _textureCache = new();
    private string? _modRoot;

    public ModelCapture(IObjectTable objects, IFramework framework, IPluginLog log, Penumbra penumbra, IDataManager dataManager)
    {
        _objects = objects;
        _framework = framework;
        _log = log;
        _penumbra = penumbra;
        _dataManager = dataManager;
    }

    private T OnMain<T>(Func<T> func) => _framework.RunOnFrameworkThread(func).GetAwaiter().GetResult();

    public sealed class CapturedMesh
    {
        public int Slot;
        public int MaterialIndex;
        public List<float> Positions = new(); // xyz
        public List<float> Normals = new();   // xyz
        public List<float> Uvs = new();       // u,v
        public List<int> Indices = new();
        public byte[]? TextureRgba;           // downscaled rgba pixels
        public int TextureWidth;
        public int TextureHeight;
        public string? Tint;                  // "#rrggbb" colour-set tint, when there is no diffuse map
    }

    /// <summary>A live character material as loaded by the game: its textures and colour-set tint.</summary>
    public sealed class LiveMaterial
    {
        public List<(uint Id, string Path)> Textures = new();
        public string? Tint;
    }

    /// <summary>Capture all loaded models of the local player as meshes. Call from a worker thread.</summary>
    public (string? Error, List<CapturedMesh> Meshes) Capture()
    {
        try
        {
            _textureCache.Clear();
            var (paths, reasons) = OnMain(() => GetModelPaths());
            var result = new List<CapturedMesh>();

            foreach (var (slot, mdlPath, liveMaterials) in paths)
            {
                // All the slow work (Penumbra IPC, archive reads, file reads, parsing) happens on this
                // worker thread — never on the game's main thread.
                var resolved = ResolvePlayerPath(mdlPath);
                byte[]? bytes = null;
                if (resolved is not null && File.Exists(resolved))
                {
                    try { bytes = File.ReadAllBytes(resolved); }
                    catch (Exception e) { reasons.Add($"slot{slot}:read failed {e.Message}"); continue; }
                }
                else
                {
                    // Unmodded game files live in the game's archives (or get served by Penumbra's hooks).
                    try
                    {
                        var file = _dataManager.GetFile(mdlPath);
                        if (file is null || file.Data is null || file.Data.Length == 0) { reasons.Add($"slot{slot}:missing {mdlPath}"); continue; }
                        bytes = file.Data;
                    }
                    catch (Exception e) { reasons.Add($"slot{slot}:GetFile failed {e.Message}"); continue; }
                }

                var before = result.Count;
                var why = "";
                var materials = new List<string>();
                try { why = ParseMdl(bytes, slot, result, materials); }
                catch (Exception e) { why = "parse threw: " + e.Message; }
                if (result.Count == before) reasons.Add($"slot{slot}:{bytes.Length}B {why}");
                else
                {
                    // Only this slot's meshes: MaterialIndex is local to this .mdl, so attaching to the
                    // whole accumulated list would overwrite other slots' textures with these materials.
                    var added = result.GetRange(before, result.Count - before);
                    AttachTextures(mdlPath, resolved, materials, added, liveMaterials);
                    var textured = added.Count(m => m.TextureRgba is not null);
                    _log.Info($"WardrobeBridge: slot {slot} model '{mdlPath}' materials={materials.Count} meshes={added.Count} textured={textured}");
                    if (liveMaterials is not null)
                    {
                        for (var lm = 0; lm < liveMaterials.Count; lm++)
                            _log.Info($"WardrobeBridge: slot {slot} live material[{lm}] tint={liveMaterials[lm].Tint ?? "-"} textures=[{string.Join(", ", liveMaterials[lm].Textures.Select(x => $"0x{x.Id:X8}:{x.Path}"))}]");
                    }
                }
            }

            if (result.Count == 0)
                return ($"No character model is loaded. [{string.Join(" | ", reasons)}]", result);
            return (null, result);
        }
        catch (Exception e)
        {
            _log.Warning(e, "WardrobeBridge: model capture failed");
            return ($"Model capture failed: {e.Message}", new List<CapturedMesh>());
        }
    }

    /// <summary>Main-thread snapshot: the .mdl game path of each loaded character model slot.</summary>
    private (List<(int Slot, string Path, List<LiveMaterial>? Materials)> Paths, List<string> Reasons) GetModelPaths()
    {
        var paths = new List<(int Slot, string Path, List<LiveMaterial>? Materials)>();
        var reasons = new List<string>();
        var player = _objects.LocalPlayer;
        if (player is null) { reasons.Add("no local player"); return (paths, reasons); }

        var character = (Character*)player.Address;
        var cb = (CharacterBase*)character->DrawObject;
        if (cb is null) { reasons.Add("no CharacterBase"); return (paths, reasons); }

        var slotCount = Math.Min(Math.Max(cb->SlotCount, 0), 12);
        reasons.Add($"slots={slotCount}");
        if (cb->Models is null) { reasons.Add("models null"); return (paths, reasons); }

        for (var slot = 0; slot < slotCount; slot++)
        {
            var model = cb->Models[slot];
            if (model is null) { _log.Info($"WardrobeBridge: slot {slot} has no model"); continue; }

            var handle = model->ModelResourceHandle;
            if (handle is null) { _log.Info($"WardrobeBridge: slot {slot} has no resource handle"); continue; }

            var mdlPath = ResolveMdlPath(handle, slot);
            if (mdlPath is null) { _log.Info($"WardrobeBridge: slot {slot} has no path"); continue; }

            // The model's live materials already know which textures the game actually loaded
            // (including Penumbra swaps), and their colour sets hold the real dyed colours.
            List<LiveMaterial>? live = null;
            try
            {
                live = new List<LiveMaterial>();
                for (var m = 0; m < model->MaterialCount; m++)
                {
                    var mat = model->Materials[m];
                    var lm = new LiveMaterial();
                    if (mat is not null && mat->Textures is not null)
                    {
                        for (var t = 0; t < mat->TextureCount; t++)
                        {
                            var tex = mat->Textures[t];
                            if (tex.Texture is null) continue;
                            var name = tex.Texture->ResourceHandle.FileName.ToString();
                            if (!string.IsNullOrWhiteSpace(name)) lm.Textures.Add((tex.Id, name.Replace('\\', '/')));
                        }
                    }
                    // Colour set row 0: diffuse RGB as halves.
                    try
                    {
                        var mh = mat is not null ? mat->MaterialResourceHandle : null;
                        if (mh is not null && mh->ColorTable is not null)
                        {
                            var r = Math.Clamp((float)mh->ColorTable[0], 0f, 1f);
                            var g = Math.Clamp((float)mh->ColorTable[1], 0f, 1f);
                            var b = Math.Clamp((float)mh->ColorTable[2], 0f, 1f);
                            lm.Tint = $"#{ToByte(r):X2}{ToByte(g):X2}{ToByte(b):X2}";
                        }
                    }
                    catch { /* no colour table */ }
                    live.Add(lm);
                }
            }
            catch (Exception e)
            {
                reasons.Add($"slot{slot}:material snapshot failed {e.Message}");
                live = null;
            }

            paths.Add((slot, mdlPath, live));
        }

        return (paths, reasons);
    }

    private static byte ToByte(float v) => (byte)Math.Clamp((int)Math.Round(MathF.Pow(v, 1f / 2.2f) * 255f), 0, 255);

    /// <summary>The model's game path from the loaded resource handle ("chara/human/.../model/...mdl").</summary>
    private static string? ResolveMdlPath(FFXIVClientStructs.FFXIV.Client.System.Resource.Handle.ModelResourceHandle* handle, int slot)
    {
        try
        {
            var s = handle->ResourceHandle.FileName.ToString();
            if (!string.IsNullOrWhiteSpace(s))
                return s.Replace('\\', '/');
        }
        catch
        {
            // fall through
        }
        return null;
    }

    private string? ResolvePlayerPath(string gamePath)
    {
        try
        {
            var resolved = _penumbra.ResolvePlayerPath(gamePath);
            if (!string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved))
                return resolved;
        }
        catch (Exception e)
        {
            _log.Debug($"WardrobeBridge: ResolvePlayerPath failed for {gamePath}: {e.Message}");
        }
        return null;
    }

    /// <summary>
    /// The game-relative path ("chara/equipment/e0656/model/...") of a model path. For modded models
    /// Penumbra hands back the resolved disk path (often a Wine "Z:/..." path) as the resource name, so
    /// the "chara/..." tail has to be recovered before materials can be looked up by game path.
    /// </summary>
    private static string ToGamePath(string path)
    {
        var p = path.Replace('\\', '/');
        var lower = p.ToLowerInvariant();
        foreach (var marker in GamePathMarkers)
        {
            var idx = lower.LastIndexOf(marker, StringComparison.Ordinal);
            if (idx >= 0) return p[idx..];
        }
        return p.TrimStart('/');
    }

    private static readonly string[] GamePathMarkers =
    {
        "chara/", "common/", "bgcommon/", "bg/", "cut/", "music/", "sound/", "ui/", "vfx/", "shader/",
    };

    /// <summary>
    /// Attach each mesh's diffuse colour texture. The .mdl names its materials; each .mtrl names its
    /// textures and which sampler each one feeds (the diffuse sampler is the visible base colour); the
    /// .tex is decoded with Lumina and box-downscaled to keep the bridge payload small.
    /// </summary>
    private void AttachTextures(string mdlPath, string? resolvedMdl, List<string> materials, List<CapturedMesh> meshes, List<LiveMaterial>? liveMaterials = null)
    {
        if (materials.Count == 0 && (liveMaterials is null || liveMaterials.Count == 0)) return;

        // The mod's on-disk root lets us find files inside a Penumbra mod folder even when Penumbra
        // cannot resolve the guessed game path itself (variant folders, etc.).
        _modRoot = null;
        var activeResolved = resolvedMdl;
        if (activeResolved is not null)
        {
            var marker = activeResolved.Replace('\\', '/');
            var idx = marker.IndexOf("chara/", StringComparison.OrdinalIgnoreCase);
            if (idx > 0) _modRoot = marker[..idx];
        }

        var modelDir = ToGamePath(mdlPath);
        var slash = modelDir.LastIndexOf('/');
        var modelFolder = slash > 0 ? modelDir[..slash] : modelDir;          // .../model
        var baseFolder = modelFolder.EndsWith("/model", StringComparison.OrdinalIgnoreCase)
            ? modelFolder[..^6] : modelFolder;                                // chara/equipment/e0656

        foreach (var mesh in meshes)
        {
            if (liveMaterials is not null && mesh.MaterialIndex >= 0 && mesh.MaterialIndex < liveMaterials.Count)
                mesh.Tint = liveMaterials[mesh.MaterialIndex].Tint;

            var texPath = FindTextureFromLiveMaterials(liveMaterials, mesh.MaterialIndex);
            if (texPath is null)
            {
                if (mesh.MaterialIndex < 0 || mesh.MaterialIndex >= materials.Count) continue;
                var mtrlName = materials[mesh.MaterialIndex].Replace('\\', '/');
                var fname = mtrlName[(mtrlName.LastIndexOf('/') + 1)..];

                byte[]? mtrlBytes = null;
                for (var v = 1; v <= 8 && mtrlBytes is null; v++)
                    mtrlBytes = ReadGameFile($"{baseFolder}/material/v{v:0000}/{fname}");
                if (mtrlBytes is null) { _log.Info($"WardrobeBridge: material file missing: {baseFolder}/material/v*/{fname}"); continue; }

                texPath = FindDiffuseTexture(mtrlBytes);
                if (texPath is null) { _log.Info($"WardrobeBridge: no diffuse texture in {mtrlName} (mesh material {mesh.MaterialIndex})"); continue; }
            }

            if (!_textureCache.TryGetValue(texPath, out var tex))
            {
                tex = DecodeTexture(texPath);
                _textureCache[texPath] = tex;
            }
            if (tex is null) continue;
            mesh.TextureRgba = tex.Value.Rgba;
            mesh.TextureWidth = tex.Value.Width;
            mesh.TextureHeight = tex.Value.Height;
        }
    }

    /// <summary>The diffuse texture of a live model material, using the sampler ids the game has loaded.</summary>
    private static string? FindTextureFromLiveMaterials(List<LiveMaterial>? liveMaterials, int materialIndex)
    {
        if (liveMaterials is null || materialIndex < 0 || materialIndex >= liveMaterials.Count) return null;
        var textures = liveMaterials[materialIndex].Textures;
        if (textures.Count == 0) return null;

        // Prefer the diffuse / colour-map sampler, exactly like the .mtrl lookup.
        foreach (var (id, path) in textures)
        {
            if ((id == SamplerDiffuse || id == SamplerColorMap0 || id == SamplerColorMap1)
                && path.EndsWith(".tex", StringComparison.OrdinalIgnoreCase))
                return path;
        }
        // Fall back to any texture that looks like a diffuse map (_d / _base), never _n / _m / _id.
        foreach (var (_, path) in textures)
        {
            var name = path.ToLowerInvariant();
            if (name.EndsWith("_d.tex") || name.Contains("_base."))
                return path;
        }
        // Last resort: a material with only one texture.
        if (textures.Count == 1) return textures[0].Path;
        return null;
    }

    /// <summary>Read a game file: Penumbra's active mod file, the mod folder on disk, or the game archive.</summary>
    private byte[]? ReadGameFile(string gamePath)
    {
        try
        {
            var resolved = ResolvePlayerPath(gamePath);
            if (resolved is not null && File.Exists(resolved)) return File.ReadAllBytes(resolved);
        }
        catch { /* fall through */ }

        if (_modRoot is not null)
        {
            try
            {
                var disk = _modRoot + gamePath;
                if (File.Exists(disk)) return File.ReadAllBytes(disk);
            }
            catch { /* fall through */ }
        }

        try
        {
            var file = _dataManager.GetFile(gamePath);
            if (file is not null && file.Data is not null && file.Data.Length > 0) return file.Data;
        }
        catch { /* missing */ }
        return null;
    }

    // Sampler ids whose texture is a material's visible colour map (ShaderHelpers.ESamplerId).
    private const uint SamplerDiffuse = 0x115306BE;
    private const uint SamplerColorMap0 = 0x1E6FEF9C;
    private const uint SamplerColorMap1 = 0x6968DF0A;

    /// <summary>The diffuse texture path named by a .mtrl, or null.</summary>
    private static string? FindDiffuseTexture(byte[] d)
    {
        try
        {
            if (d.Length < 20) return null;
            var p = 4;
            p += 2; // file size
            var colorSetSize = BitConverter.ToUInt16(d, p); p += 2;
            var stringBlockSize = BitConverter.ToUInt16(d, p); p += 2;
            var shaderNameOffset = BitConverter.ToUInt16(d, p); p += 2;
            var texCount = d[p]; var mapCount = d[p + 1]; var csCount = d[p + 2]; var addSize = d[p + 3]; p += 4;
            var texOffsets = new List<int>();
            for (var i = 0; i < texCount; i++) { texOffsets.Add(BitConverter.ToInt16(d, p)); p += 4; }
            p += mapCount * 4;
            p += csCount * 4;
            var stringBlock = p;
            var texPaths = new List<string>();
            for (var i = 0; i < texCount; i++) texPaths.Add(ReadCString(d, stringBlock + texOffsets[i]));

            var q = stringBlock + stringBlockSize + addSize + colorSetSize;
            q += 2; // shader constants data size
            var keyCount = BitConverter.ToUInt16(d, q); q += 2;
            var constCount = BitConverter.ToUInt16(d, q); q += 2;
            var samplerCount = BitConverter.ToUInt16(d, q); q += 2;
            q += 4; // material flags
            q += keyCount * 8;
            q += constCount * 8;
            for (var i = 0; i < samplerCount; i++)
            {
                if (q + 12 > d.Length) break;
                var id = BitConverter.ToUInt32(d, q);
                var texIndex = d[q + 8];
                q += 12;
                if ((id == SamplerDiffuse || id == SamplerColorMap0 || id == SamplerColorMap1)
                    && texIndex < texPaths.Count && !string.IsNullOrWhiteSpace(texPaths[texIndex]))
                    return texPaths[texIndex];
            }

            // Shaders without a diffuse sampler (some accessories, legacy hair) still name a colour
            // texture; pick the first one that looks like a diffuse map (_d / _base), never a
            // normal (_n), mask (_m) or index (_id) texture.
            foreach (var path in texPaths)
            {
                var name = path.ToLowerInvariant();
                if (name.EndsWith("_d.tex") || name.Contains("_base."))
                    return path;
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Decode raw .tex bytes with Lumina's texture readers (all formats → BGRA pixels).</summary>
    private static Lumina.Data.Files.TexFile? LoadTexFromBytes(byte[] bytes)
    {
        try
        {
            var tex = new Lumina.Data.Files.TexFile();
            // FileResource.Data / .Reader have internal setters; reflection is the intended way for a
            // plugin to hand Lumina an already-loaded file.
            typeof(Lumina.Data.FileResource).GetProperty("Data")!.SetValue(tex, bytes);
            typeof(Lumina.Data.FileResource).GetProperty("Reader")!.SetValue(tex,
                new Lumina.Data.LuminaBinaryReader(new MemoryStream(bytes), Lumina.Data.Structs.PlatformId.Win32));
            tex.LoadFile();
            return tex;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Decode a .tex's top mip to downscaled RGBA pixels (max 512 px on the long side).</summary>
    private (int Width, int Height, byte[] Rgba)? DecodeTexture(string gamePath)
    {
        try
        {
            var bytes = ReadGameFile(gamePath);
            if (bytes is null) { _log.Info($"WardrobeBridge: texture missing: {gamePath}"); return null; }
            // Decode the .tex with Lumina: it handles every texture format the game uses
            // (uncompressed BGRA, BC1/BC3/BC5/BC7 DXT blocks) and yields B8G8R8A8 pixels.
            var tex = LoadTexFromBytes(bytes);
            if (tex is null) { _log.Info($"WardrobeBridge: texture load failed: {gamePath}"); return null; }
            var w = (int)tex.Header.Width;
            var h = (int)tex.Header.Height;
            if (w <= 0 || h <= 0) return null;
            var src = tex.ImageData; // B8G8R8A8
            if (src.Length < w * h * 4) return null;

            const int maxSide = 256;
            var scale = Math.Min(1, (double)maxSide / Math.Max(w, h));
            var dw = Math.Max(1, (int)Math.Round(w * scale));
            var dh = Math.Max(1, (int)Math.Round(h * scale));
            var rgba = new byte[dw * dh * 4];
            for (var y = 0; y < dh; y++)
            {
                var sy0 = y * h / dh; var sy1 = Math.Max(sy0 + 1, (y + 1) * h / dh);
                for (var x = 0; x < dw; x++)
                {
                    var sx0 = x * w / dw; var sx1 = Math.Max(sx0 + 1, (x + 1) * w / dw);
                    long sr = 0, sg = 0, sb = 0, sa = 0; var n = 0;
                    for (var yy = sy0; yy < sy1; yy++)
                    {
                        var row = yy * w * 4;
                        for (var xx = sx0; xx < sx1; xx++)
                        {
                            var o = row + xx * 4;
                            sb += src[o]; sg += src[o + 1]; sr += src[o + 2]; sa += src[o + 3]; n++;
                        }
                    }
                    var di = (y * dw + x) * 4;
                    rgba[di] = (byte)(sr / n); rgba[di + 1] = (byte)(sg / n); rgba[di + 2] = (byte)(sb / n); rgba[di + 3] = (byte)(sa / n);
                }
            }
            return (dw, dh, rgba);
        }
        catch (Exception e)
        {
            _log.Debug($"WardrobeBridge: texture decode failed for {gamePath}: {e.Message}");
            return null;
        }
    }

    /// <summary>The model blob parsed into JSON. Geometry is base64 over little-endian binary
    /// (float32 positions/normals/uvs, uint16 indices) so a whole character is a few MB instead of
    /// tens of MB of JSON numbers.</summary>
    public JObject CaptureJson()
    {
        var (error, meshes) = Capture();
        if (error is not null) return new JObject { ["error"] = error };

        return new JObject
        {
            ["error"] = null,
            ["meshes"] = JArray.FromObject(meshes.Select(m => new
            {
                slot = m.Slot,
                material = m.MaterialIndex,
                positions = EncodeFloats(m.Positions),
                normals = EncodeFloats(m.Normals),
                uvs = EncodeFloats(m.Uvs),
                indices = EncodeUInt16(m.Indices),
                texture = m.TextureRgba is null ? null : Convert.ToBase64String(m.TextureRgba),
                textureWidth = m.TextureWidth,
                textureHeight = m.TextureHeight,
                tint = m.Tint,
            })),
        };
    }

    private static string EncodeFloats(List<float> values)
    {
        var bytes = new byte[values.Count * 4];
        for (var i = 0; i < values.Count; i++)
            BitConverter.TryWriteBytes(bytes.AsSpan(i * 4, 4), values[i]);
        return Convert.ToBase64String(bytes);
    }

    private static string EncodeUInt16(List<int> values)
    {
        var bytes = new byte[values.Count * 2];
        for (var i = 0; i < values.Count; i++)
            BitConverter.TryWriteBytes(bytes.AsSpan(i * 2, 2), (ushort)Math.Clamp(values[i], 0, 65535));
        return Convert.ToBase64String(bytes);
    }

    // ------------------------------------------------------------------------------------------
    // MDL parser
    // ------------------------------------------------------------------------------------------

    private sealed class VertexEntry
    {
        public byte Block;
        public byte Offset;
        public byte Type;
        public byte Usage;
        public byte Count;
    }

    private sealed class MeshHeader
    {
        public int VdsIndex;
        public int LodIndex;
        public int VertexCount;
        public int IndexCount;
        public short MaterialIndex;
        public short MeshPartIndex;
        public short MeshPartCount;
        public short BoneSetIndex;
        public int IndexDataOffset;
        public int VertexDataOffset0;
        public int VertexDataOffset1;
        public int VertexDataOffset2;
        public byte EntrySize0;
        public byte EntrySize1;
        public byte EntrySize2;
        public byte StreamCount;
    }

    private sealed class Lod
    {
        public int VertexDataOffset;
        public int IndexDataOffset;
        public int VertexDataSize;
        public int IndexDataSize;
        public int StandardIndex;
        public int StandardCount;
        public int TotalMeshCount;
    }

    private static int TypeSize(byte type) => type switch
    {
        0x0 => 4,  // Float1
        0x1 => 8,  // Float2
        0x2 => 12, // Float3
        0x3 => 16, // Float4
        0x5 => 4,  // Ubyte4
        0x6 => 4,  // Short2
        0x7 => 8,  // Short4
        0x8 => 4,  // Ubyte4n
        0x9 => 4,  // Short2n
        0xA => 8,  // Short4n
        0xB => 4,  // Ushort2n
        0xC => 8,  // Ushort4n
        0xD => 4,  // Half2
        0xE => 8,  // Half4
        0x11 => 8, // UByte8
        _ => 0,
    };

    private static int UsableType(byte type) => TypeSize(type);

    private static readonly System.Text.Encoding Utf8 = System.Text.Encoding.UTF8;

    private static string ReadCString(ReadOnlySpan<byte> data, int offset)
    {
        var end = offset;
        while (end < data.Length && data[end] != 0) end++;
        return Utf8.GetString(data.Slice(offset, end - offset));
    }

    private static string ParseMdl(byte[] raw, int slot, List<CapturedMesh> result, List<string> materials)
    {
        ReadOnlySpan<byte> data = raw;
        if (data.Length < 0x44) return $"len {data.Length} < 0x44";

        var meshCount = MemoryMarshal.Read<ushort>(data.Slice(12, 2));
        var magic = $"{data[0]:X2} {data[1]:X2} {data[2]:X2} {data[3]:X2} {data[4]:X2} {data[5]:X2} {data[6]:X2} {data[7]:X2} | {data[8]:X2} {data[9]:X2} {data[10]:X2} {data[11]:X2}";
        if (meshCount == 0 || meshCount > 1000)
            return $"magic {magic} meshCount={meshCount}";
        var endOfVertexHeaders = 0x44 + 0x88 * meshCount;
        if (endOfVertexHeaders + 8 > data.Length) return $"meshCount={meshCount} headers past end ({endOfVertexHeaders} > {data.Length})";

        var pos = endOfVertexHeaders;
        var pathCount = MemoryMarshal.Read<int>(data.Slice(pos, 4)); pos += 4;
        var pathBlockSize = MemoryMarshal.Read<int>(data.Slice(pos, 4)); pos += 4;
        if (pathBlockSize < 0 || pos + pathBlockSize > data.Length) return $"pathBlock {pathBlockSize} bad at {pos}";
        // The path block holds the model's attribute, bone, material and shape names; the material
        // entries (e.g. "/mt_c0101e0656_dwn_a.mtrl") are what the app needs to find textures.
        foreach (var entry in Utf8.GetString(data.Slice(pos, pathBlockSize)).Split('\0'))
            if (entry.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase)) materials.Add(entry);
        pos += pathBlockSize;

        // MdlModelData: 56 bytes (see xivModdingFramework MdlModelData.Read)
        //   0 Radius f32 | 4 MeshCount i16 | 6 AttributeCount | 8 MeshPartCount | 10 MaterialCount
        //   12 BoneCount | 14 BoneSetCount | 16 ShapeCount | 18 ShapePartCount | 20 ShapeDataCount u16
        //   22 LoDCount u8 | 23 Flags1 u8 | 24 ElementIdCount u16 | 26 TerrainShadowMeshCount u8
        //   27 Flags2 u8 | 28..35 clip distances | 36 FurniturePartBoundingBoxCount u16
        //   38 TerrainShadowPartCount i16 | 40 Flags3 | 41..43 bg/neck indices
        var modelDataStart = pos;
        if (pos + 56 > data.Length) return $"modelData past end at {pos}";
        var materialCount = MemoryMarshal.Read<short>(data.Slice(pos + 10, 2));
        var elementIdCount = MemoryMarshal.Read<ushort>(data.Slice(pos + 24, 2));
        var flags2 = data[pos + 27];
        pos = modelDataStart + 56;

        // Element id table
        if (elementIdCount > 4096) return $"elementIdCount={elementIdCount} implausible";
        pos += elementIdCount * 32;
        if (pos + 3 * 60 > data.Length) return $"elementIds={elementIdCount} lod table past end at {pos}";

        var lods = new List<Lod>();
        for (var i = 0; i < 3; i++)
        {
            var lodStart = pos;
            // Standard pair, then (f32 ModelLoDRange, f32 TextureLoDRange), then Water, Shadow,
            // TerrainShadow, Fog pairs — 60 bytes per LoD.
            var standardIndex = MemoryMarshal.Read<ushort>(data.Slice(lodStart + 0, 2));
            var standardCount = MemoryMarshal.Read<ushort>(data.Slice(lodStart + 2, 2));
            // pairs: Water +12/+14, Shadow +16/+18, TerrainShadow +20/+22, Fog +24/+26 (index/count)
            var waterCount = MemoryMarshal.Read<ushort>(data.Slice(lodStart + 14, 2));
            var shadowCount = MemoryMarshal.Read<ushort>(data.Slice(lodStart + 18, 2));
            var fogCount = MemoryMarshal.Read<ushort>(data.Slice(lodStart + 26, 2));
            var p = lodStart + 28;
            var edgeGeometrySize = MemoryMarshal.Read<int>(data.Slice(p, 4)); p += 4;
            var edgeGeometryOffset = MemoryMarshal.Read<int>(data.Slice(p, 4)); p += 4;
            var unk6 = MemoryMarshal.Read<int>(data.Slice(p, 4)); p += 4;
            var unk7 = MemoryMarshal.Read<int>(data.Slice(p, 4)); p += 4;
            var vertexDataSize = MemoryMarshal.Read<int>(data.Slice(p, 4)); p += 4;
            var indexDataSize = MemoryMarshal.Read<int>(data.Slice(p, 4)); p += 4;
            var vertexDataOffset = MemoryMarshal.Read<int>(data.Slice(p, 4)); p += 4;
            var indexDataOffset = MemoryMarshal.Read<int>(data.Slice(p, 4)); p += 4;
            lods.Add(new Lod
            {
                StandardIndex = standardIndex,
                StandardCount = standardCount,
                TotalMeshCount = standardCount + waterCount + shadowCount + fogCount,
                VertexDataOffset = vertexDataOffset,
                IndexDataOffset = indexDataOffset,
                VertexDataSize = vertexDataSize,
                IndexDataSize = indexDataSize,
            });
            pos = lodStart + 60;
        }

        if ((flags2 & 0x10) != 0)
            pos += 3 * 10 * 4; // extra mesh types (LightShaft..Shadow), 10 pairs per LoD as per EMeshType range

        // Sanity: a character model has a handful of meshes; a huge count means a misread.
        if (lods[0].TotalMeshCount > 64) return $"lod0 TotalMeshCount={lods[0].TotalMeshCount} implausible (lod0: std={lods[0].StandardCount}) meshCount={meshCount}";

        // Mesh headers: one per mesh per LoD, LoD0 first, then LoD1, LoD2 (TexTools order).
        // Each header is 36 bytes: 2×i32, 4×i16, 4×i32, 4×u8.
        const int HeaderSize = 36;
        var headers = new List<MeshHeader>();
        var lodOffsets = new List<int>(); // 0x44 offset of each LoD's vertex-struct block
        var structPos = 0x44;
        for (var li = 0; li < lods.Count; li++)
        {
            lodOffsets.Add(structPos);
            var lod = lods[li];
            if (lod.TotalMeshCount > 64) continue;
            for (var i = 0; i < lod.TotalMeshCount; i++)
            {
                if (pos + HeaderSize > data.Length) break;
                var h = new MeshHeader
                {
                    VertexCount = MemoryMarshal.Read<int>(data.Slice(pos, 4)),
                    IndexCount = MemoryMarshal.Read<int>(data.Slice(pos + 4, 4)),
                    MaterialIndex = MemoryMarshal.Read<short>(data.Slice(pos + 8, 2)),
                    MeshPartIndex = MemoryMarshal.Read<short>(data.Slice(pos + 10, 2)),
                    MeshPartCount = MemoryMarshal.Read<short>(data.Slice(pos + 12, 2)),
                    BoneSetIndex = MemoryMarshal.Read<short>(data.Slice(pos + 14, 2)),
                    IndexDataOffset = MemoryMarshal.Read<int>(data.Slice(pos + 16, 4)),
                    VertexDataOffset0 = MemoryMarshal.Read<int>(data.Slice(pos + 20, 4)),
                    VertexDataOffset1 = MemoryMarshal.Read<int>(data.Slice(pos + 24, 4)),
                    VertexDataOffset2 = MemoryMarshal.Read<int>(data.Slice(pos + 28, 4)),
                    EntrySize0 = data[pos + 32],
                    EntrySize1 = data[pos + 33],
                    EntrySize2 = data[pos + 34],
                    StreamCount = data[pos + 35],
                    VdsIndex = i,
                    LodIndex = li,
                };
                headers.Add(h);
                pos += HeaderSize;
            }
            structPos += 0x88 * lod.TotalMeshCount;
        }

        // Vertex data struct definitions: 0x88 bytes per mesh, at li's base + mesh index * 0x88.
        var added = 0;
        var skipped = 0;
        var skipReasons = new List<string>();
        for (var mi = 0; mi < headers.Count; mi++)
        {
            var h = headers[mi];
            if (h.LodIndex > 0) continue; // LoD0 only — LoD1/LoD2 are decimations of the same mesh
            if (h.VertexCount <= 0 || h.IndexCount <= 0) { skipped++; skipReasons.Add($"m{mi}:empty v={h.VertexCount} i={h.IndexCount}"); continue; }
            if (h.VertexCount > 200000 || h.IndexCount > 600000) { skipped++; skipReasons.Add($"m{mi}:huge v={h.VertexCount}"); continue; }
            if (h.MaterialIndex < 0 || h.MaterialIndex >= Math.Max((int)materialCount, 1)) { skipped++; skipReasons.Add($"m{mi}:mat {h.MaterialIndex}/{materialCount}"); continue; }

            var vdsOffset = lodOffsets[h.LodIndex] + h.VdsIndex * 0x88;
            if (vdsOffset + 0x88 > data.Length) { skipped++; skipReasons.Add($"m{mi}:vds oob"); continue; }

            var entries = new List<VertexEntry>();
            var epos = vdsOffset;
            var end = vdsOffset + 0x88;
            while (epos < end && data[epos] != 0xFF)
            {
                var block = data[epos];
                var offset = data[epos + 1];
                var type = data[epos + 2];
                var usage = data[epos + 3];
                var count = data[epos + 4];
                entries.Add(new VertexEntry { Block = block, Offset = offset, Type = type, Usage = usage, Count = count });
                epos += 8;
            }

            var stream0 = entries.Where(e => e.Block == 0 && UsableType(e.Type) > 0).OrderBy(e => e.Offset).ToList();
            var stream1 = entries.Where(e => e.Block == 1 && UsableType(e.Type) > 0).OrderBy(e => e.Offset).ToList();
            if (stream0.Count == 0 && stream1.Count == 0) { skipped++; skipReasons.Add($"m{mi}:no streams (entries {entries.Count})"); continue; }

            var lod = lods[h.LodIndex];
            var vertexBase0 = lod.VertexDataOffset + h.VertexDataOffset0;
            var vertexBase1 = lod.VertexDataOffset + h.VertexDataOffset1;
            var indexBase = lod.IndexDataOffset + h.IndexDataOffset * 2;
            if (vertexBase0 < 0 || indexBase < 0) { skipped++; skipReasons.Add($"m{mi}:neg base " + vertexBase0 + "/" + indexBase); continue; }

            var mesh = new CapturedMesh { Slot = slot, MaterialIndex = h.MaterialIndex };
            // TexTools: each stream is read with its own entry size per vertex; the entries are packed
            // sequentially inside the vertex.
            var stride0 = h.EntrySize0 > 0 ? h.EntrySize0 : stream0.Sum(e => UsableType(e.Type));
            if (stride0 <= 0 || vertexBase0 + h.VertexCount * stride0 > data.Length) { skipped++; skipReasons.Add($"m{mi}:stride {stride0} v={h.VertexCount} vb={vertexBase0} len={data.Length}"); continue; }
            var stride1 = h.EntrySize1 > 0 ? h.EntrySize1 : stream1.Sum(e => UsableType(e.Type));
            var hasStream1 = stream1.Count > 0 && stride1 > 0 && vertexBase1 >= 0 && vertexBase1 + h.VertexCount * stride1 <= data.Length;
            if (indexBase + h.IndexCount * 2 > data.Length) { skipped++; skipReasons.Add($"m{mi}:idx oob {indexBase}+{h.IndexCount}"); continue; }

            var hasPos = false;
            var hasUv = false;
            var hasNrm = false;

            // Stream 0 (positions and bone data)
            for (var v = 0; v < h.VertexCount; v++)
            {
                var vpos = vertexBase0 + v * stride0;
                foreach (var e in stream0)
                {
                    var size = UsableType(e.Type);
                    if (vpos + size > data.Length) break;
                    if (e.Usage == 0) // Position
                    {
                        if (e.Type == 0xE) // Half4
                        {
                            mesh.Positions.Add((float)BitConverter.UInt16BitsToHalf(MemoryMarshal.Read<ushort>(data.Slice(vpos, 2))));
                            mesh.Positions.Add((float)BitConverter.UInt16BitsToHalf(MemoryMarshal.Read<ushort>(data.Slice(vpos + 2, 2))));
                            mesh.Positions.Add((float)BitConverter.UInt16BitsToHalf(MemoryMarshal.Read<ushort>(data.Slice(vpos + 4, 2))));
                        }
                        else
                        {
                            mesh.Positions.Add(MemoryMarshal.Read<float>(data.Slice(vpos, 4)));
                            mesh.Positions.Add(MemoryMarshal.Read<float>(data.Slice(vpos + 4, 4)));
                            mesh.Positions.Add(MemoryMarshal.Read<float>(data.Slice(vpos + 8, 4)));
                        }
                        hasPos = true;
                    }
                    vpos += size;
                }
            }

            // Stream 1 (normals, UVs, flow, binormal)
            if (hasStream1)
            {
                for (var v = 0; v < h.VertexCount; v++)
                {
                    var vpos = vertexBase1 + v * stride1;
                    foreach (var e in stream1)
                    {
                        var size = UsableType(e.Type);
                        if (vpos + size > data.Length) break;
                        if (e.Usage == 3) // Normal
                        {
                            if (e.Type == 0xE)
                            {
                                mesh.Normals.Add((float)BitConverter.UInt16BitsToHalf(MemoryMarshal.Read<ushort>(data.Slice(vpos, 2))));
                                mesh.Normals.Add((float)BitConverter.UInt16BitsToHalf(MemoryMarshal.Read<ushort>(data.Slice(vpos + 2, 2))));
                                mesh.Normals.Add((float)BitConverter.UInt16BitsToHalf(MemoryMarshal.Read<ushort>(data.Slice(vpos + 4, 2))));
                            }
                            else
                            {
                                mesh.Normals.Add(MemoryMarshal.Read<float>(data.Slice(vpos, 4)));
                                mesh.Normals.Add(MemoryMarshal.Read<float>(data.Slice(vpos + 4, 4)));
                                mesh.Normals.Add(MemoryMarshal.Read<float>(data.Slice(vpos + 8, 4)));
                            }
                            hasNrm = true;
                        }
                        else if (e.Usage == 4 && e.Count == 0) // TextureCoordinate (first UV set)
                        {
                            if (e.Type == 0xD || e.Type == 0xE) // Half2 / Half4
                            {
                                mesh.Uvs.Add((float)BitConverter.UInt16BitsToHalf(MemoryMarshal.Read<ushort>(data.Slice(vpos, 2))));
                                mesh.Uvs.Add((float)BitConverter.UInt16BitsToHalf(MemoryMarshal.Read<ushort>(data.Slice(vpos + 2, 2))));
                            }
                            else if (e.Type == 0x1 || e.Type == 0x3) // Float2 / Float4
                            {
                                mesh.Uvs.Add(MemoryMarshal.Read<float>(data.Slice(vpos, 4)));
                                mesh.Uvs.Add(MemoryMarshal.Read<float>(data.Slice(vpos + 4, 4)));
                            }
                            hasUv = true;
                        }
                        vpos += size;
                    }
                }
            }

            if (!hasPos) { skipped++; skipReasons.Add($"m{mi}:no pos usage"); continue; }
            if (!hasUv || mesh.Uvs.Count != mesh.Positions.Count / 3 * 2) mesh.Uvs.Clear();
            if (!hasNrm || mesh.Normals.Count != mesh.Positions.Count) mesh.Normals.Clear();

            for (var i = 0; i < h.IndexCount; i++)
            {
                var idx = MemoryMarshal.Read<ushort>(data.Slice(indexBase + i * 2, 2));
                if (idx < h.VertexCount) mesh.Indices.Add(idx);
            }

            if (mesh.Indices.Count >= 3) { result.Add(mesh); added++; } else { skipped++; skipReasons.Add($"m{mi}:indices {mesh.Indices.Count}"); }
        }

        return $"meshes={meshCount} headers={headers.Count} added={added} skipped={skipped} lod0={(lods.Count > 0 ? lods[0].StandardCount : -1)} vcount={(lods.Count > 0 ? lods[0].VertexDataSize : -1)} mat={materialCount} [{string.Join(",", skipReasons)}]";
    }
}
