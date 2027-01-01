using SixLabors.ImageSharp.PixelFormats;

namespace WardrobeBridge.Security;

/// <summary>
/// WebP decoder for the tablet's remote images (post pictures and profile pictures). Dalamud's
/// texture loader is stb_image-based and cannot decode WebP, and the desktop app uploads WebP
/// for any picture whose source is PNG/WebP (its post-image downscaler and crop modals re-encode
/// to WebP), so a WebP URL would otherwise draw as the blank placeholder in the tablet's
/// AetherLens post cards and as the fallback avatar disc. Decodes the first frame to straight
/// RGBA8 (R,G,B,A per pixel, row-major) so the caller can upload it as a raw texture.
/// Pure (no Dalamud/game references) so the xUnit suite can drive it.
/// </summary>
public static class WebpDecoder
{
    /// <summary>Decoded image: RGBA8 bytes (W*H*4, row-major) and size.</summary>
    public sealed record Image(byte[] Rgba, int Width, int Height);

    /// <summary>Safety caps so a corrupt/hostile resource can't exhaust memory.</summary>
    public const int MaxDimension = 4096;

    /// <summary>True when the bytes start with the RIFF....WEBP container magic.</summary>
    public static bool IsWebp(byte[]? data)
    {
        if (data is null || data.Length < 12)
            return false;
        return data[0] == (byte)'R' && data[1] == (byte)'I' && data[2] == (byte)'F' && data[3] == (byte)'F'
            && data[8] == (byte)'W' && data[9] == (byte)'E' && data[10] == (byte)'B' && data[11] == (byte)'P';
    }

    /// <summary>Decodes the first frame of a WebP (lossy, lossless, with or without alpha).
    /// Returns null (never throws) when the bytes are not a WebP, cannot be decoded, or the
    /// dimensions exceed <see cref="MaxDimension"/>.</summary>
    public static Image? Decode(byte[]? data)
    {
        if (!IsWebp(data))
            return null;
        try
        {
            // Fully qualified: this class's own nested Image record shadows the ImageSharp one.
            var info = SixLabors.ImageSharp.Image.Identify(data!);
            if (info is null || info.Width <= 0 || info.Height <= 0)
                return null;
            if (info.Width > MaxDimension || info.Height > MaxDimension)
                return null;
            using var img = SixLabors.ImageSharp.Image.Load<Rgba32>(data!);
            var rgba = new byte[img.Width * img.Height * 4];
            img.CopyPixelDataTo(rgba);
            return new Image(rgba, img.Width, img.Height);
        }
        catch
        {
            return null;
        }
    }
}
