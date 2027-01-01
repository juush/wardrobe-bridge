using System.Text;

namespace WardrobeBridge.Security;

/// <summary>
/// Pure rules for the home-screen tiles that draw a raster app image instead of the vector
/// line icon / letter glyph. Mirrors the Kupo! like-icon extraction (Ui/KupoScreen.LikeIcon):
/// the image is bundled as an embedded resource (<c>WardrobeBridge.kupo.png</c>) and extracted
/// to <c>&lt;config&gt;/icons/kupo.png</c> on first use, OVERWRITING a stale cached file when
/// the bundled bytes differ — an icon swap in the repo must reach existing installs too.
///
/// No ImGui, no Dalamud, no IO: the shell reads the streams / file and asks these helpers what
/// to do, so WardrobeBridge.Tests can drive the path, staleness and size logic directly.
/// </summary>
public static class AppTileIcon
{
    /// <summary>The embedded resource name of the Kupo! tile image (same asset the like icon
    /// uses: the "Mooglerein" moogle).</summary>
    public const string KupoResource = "WardrobeBridge.kupo.png";

    /// <summary>The config-folder subdirectory the extracted icon lives in (shared with the
    /// Kupo! screen's like icon — one file, one extraction).</summary>
    public const string IconsFolder = "icons";

    /// <summary>The file name inside <see cref="IconsFolder"/>.</summary>
    public const string KupoFileName = "kupo.png";

    /// <summary>The full path the extracted icon is written to / read from:
    /// <c>&lt;configDir&gt;/icons/kupo.png</c>.</summary>
    public static string FilePath(string configDir)
        => Path.Combine(configDir, IconsFolder, KupoFileName);

    /// <summary>True when the cached file at <see cref="FilePath"/> must be (re)created from the
    /// bundled asset. Extraction is needed when the file is missing/empty, when the bundled
    /// asset's length differs from the file's, or — same length — the bytes differ (the
    /// <paramref name="bytesEqual"/> compare; pass null when it could not run, in which case a
    /// same-length file is trusted and nothing is rewritten).</summary>
    public static bool NeedsExtract(long? fileLength, long embeddedLength, bool? bytesEqual)
    {
        if (fileLength is null || fileLength.Value <= 0) return true;
        if (embeddedLength != fileLength.Value) return true;
        return bytesEqual == false;
    }

    /// <summary>Byte-for-byte comparison of two seekable streams (either may be exhausted;
    /// both are rewound first). Same rule the Kupo! screen uses for the like icon so the two
    /// caches can never disagree about what the bundled asset is.</summary>
    public static bool StreamsEqual(Stream? a, Stream? b)
    {
        if (a is null || b is null) return a is null && b is null;
        if (!a.CanSeek || !b.CanSeek) return false;
        a.Seek(0, SeekOrigin.Begin);
        b.Seek(0, SeekOrigin.Begin);
        if (a.Length != b.Length) return false;
        const int bufLen = 8192;
        var bufA = new byte[bufLen];
        var bufB = new byte[bufLen];
        int nA, nB;
        do
        {
            nA = a.Read(bufA, 0, bufLen);
            nB = b.Read(bufB, 0, bufLen);
            for (var i = 0; i < Math.Min(nA, nB); i++)
                if (bufA[i] != bufB[i]) return false;
        } while (nA > 0 && nB > 0);
        return nA == nB;
    }

    /// <summary>True when the file looks like a PNG: the four leading bytes are 0x89 'P' 'N' 'G'.
    /// A cheap guard against a truncated / foreign cache entry before handing the path to the
    /// texture provider (whose failure would otherwise blank the tile).</summary>
    public static bool HasPngSignature(ReadOnlySpan<byte> head)
        => head.Length >= 4 && head[0] == 0x89 && head[1] == 0x50 && head[2] == 0x4E && head[3] == 0x47;
}
