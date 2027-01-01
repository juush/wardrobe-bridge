using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.PixelFormats;
using WardrobeBridge.Security;
using Xunit;
using WebpDecode = WardrobeBridge.Security.WebpDecoder;

namespace WardrobeBridge.Tests;

/// <summary>
/// Pure tests for the WebP decoder (the tablet's remote pictures/avatars; Dalamud's stb-based
/// texture loader cannot decode WebP). Fixtures are encoded in-test with ImageSharp's WebP
/// encoder, so no binary assets are checked in.
/// </summary>
public class WebpDecoderTests
{
    /// <summary>A W x H WebP whose pixels are all (r,g,b,a). Lossless so the pixels survive exactly.</summary>
    private static byte[] MakeWebp(int w, int h, byte r, byte g, byte b, byte a)
    {
        using var img = new Image<Rgba32>(w, h);
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
                img[x, y] = new Rgba32(r, g, b, a);
        using var ms = new MemoryStream();
        img.Save(ms, new WebpEncoder { FileFormat = WebpFileFormatType.Lossless });
        return ms.ToArray();
    }

    [Fact]
    public void IsWebp_recognises_the_riff_webp_magic()
    {
        Assert.True(WebpDecode.IsWebp(MakeWebp(4, 4, 10, 20, 30, 255)));
    }

    [Theory]
    [InlineData(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0 })] // PNG
    [InlineData(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0, 0x10, 0x4A, 0x46, 0x49, 0x46, 0, 1 })] // JPEG
    [InlineData(new byte[] { 0x47, 0x49, 0x46, 0x38, 0x39, 0x61, 0, 0, 0, 0, 0, 0 })] // GIF
    [InlineData(new byte[] { 0x52, 0x49, 0x46, 0x46, 1, 2, 3, 4, 0x41, 0x56, 0x49, 0x20 })] // RIFF/AVI
    public void IsWebp_is_false_for_other_containers(byte[] data)
    {
        Assert.False(WebpDecode.IsWebp(data));
    }

    [Fact]
    public void IsWebp_is_false_for_null_and_short_data()
    {
        Assert.False(WebpDecode.IsWebp(null));
        Assert.False(WebpDecode.IsWebp(Array.Empty<byte>()));
        Assert.False(WebpDecode.IsWebp(new byte[] { (byte)'R', (byte)'I', (byte)'F', (byte)'F' }));
    }

    [Fact]
    public void Decodes_a_lossless_webp_to_rgba_pixels()
    {
        var data = MakeWebp(5, 3, 200, 120, 40, 128);
        var img = WebpDecode.Decode(data);
        Assert.NotNull(img);
        Assert.Equal(5, img!.Width);
        Assert.Equal(3, img.Height);
        Assert.Equal(5 * 3 * 4, img.Rgba.Length);
        Assert.Equal((byte)200, img.Rgba[0]);
        Assert.Equal((byte)120, img.Rgba[1]);
        Assert.Equal((byte)40, img.Rgba[2]);
        Assert.Equal((byte)128, img.Rgba[3]);
        // The last pixel too, so the whole buffer (not just the head) is filled.
        var last = img.Rgba.Length - 4;
        Assert.Equal((byte)200, img.Rgba[last]);
        Assert.Equal((byte)128, img.Rgba[last + 3]);
    }

    [Fact]
    public void Decodes_a_lossy_webp_with_the_right_dimensions()
    {
        using var img = new Image<Rgba32>(16, 9);
        for (var y = 0; y < 9; y++)
            for (var x = 0; x < 16; x++)
                img[x, y] = new Rgba32(30, 160, 220, 255);
        using var ms = new MemoryStream();
        img.Save(ms, new WebpEncoder { FileFormat = WebpFileFormatType.Lossy, Quality = 80 });
        var decoded = WebpDecode.Decode(ms.ToArray());
        Assert.NotNull(decoded);
        Assert.Equal(16, decoded!.Width);
        Assert.Equal(9, decoded.Height);
        Assert.Equal(16 * 9 * 4, decoded.Rgba.Length);
    }

    [Fact]
    public void Non_webp_data_returns_null()
    {
        Assert.Null(WebpDecode.Decode(null));
        Assert.Null(WebpDecode.Decode(Array.Empty<byte>()));
        Assert.Null(WebpDecode.Decode(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4 }));
    }

    [Fact]
    public void Truncated_webp_returns_null_not_throws()
    {
        var data = MakeWebp(8, 8, 1, 2, 3, 255);
        var cut = data[..(data.Length / 2)];
        Assert.Null(WebpDecode.Decode(cut));
    }
}
