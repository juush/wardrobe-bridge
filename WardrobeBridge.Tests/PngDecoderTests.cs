using System.IO.Compression;
using System.Text;
using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// Pure tests for the minimal atlas PNG decoder, driven by hand-built PNG byte streams (stored
/// zlib blocks) — no external image library, no game assemblies.
/// </summary>
public class PngDecoderTests
{
    private static byte[] Crc(byte[] data)
    {
        // PNG chunk CRC: standard CRC-32 over type+data.
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        crc ^= 0xFFFFFFFFu;
        return BitConverter.GetBytes(crc).Reverse().ToArray();
    }

    private static byte[] Chunk(string type, byte[] data)
    {
        using var ms = new MemoryStream();
        var len = BitConverter.GetBytes(data.Length).Reverse().ToArray();
        ms.Write(len);
        var td = Encoding.ASCII.GetBytes(type).Concat(data).ToArray();
        ms.Write(td);
        ms.Write(Crc(td));
        return ms.ToArray();
    }

    /// <summary>A W x H RGBA PNG whose pixels are all (r,g,b,a); stored (uncompressed) zlib.</summary>
    private static byte[] MakePng(int w, int h, byte r, byte g, byte b, byte a, byte colorType = 6)
    {
        var bpp = colorType == 6 ? 4 : 3;
        var raw = new byte[(w * bpp + 1) * h];
        for (var y = 0; y < h; y++)
        {
            raw[y * (w * bpp + 1)] = 0; // filter None
            for (var x = 0; x < w; x++)
            {
                var o = y * (w * bpp + 1) + 1 + x * bpp;
                raw[o] = r;
                raw[o + 1] = g;
                raw[o + 2] = b;
                if (bpp == 4) raw[o + 3] = a;
            }
        }
        byte[] z;
        using (var zms = new MemoryStream())
        {
            using (var zs = new ZLibStream(zms, CompressionLevel.NoCompression, leaveOpen: true))
                zs.Write(raw);
            z = zms.ToArray();
        }
        var ihdr = new byte[13];
        ihdr[0] = (byte)(w >> 24); ihdr[1] = (byte)(w >> 16); ihdr[2] = (byte)(w >> 8); ihdr[3] = (byte)w;
        ihdr[4] = (byte)(h >> 24); ihdr[5] = (byte)(h >> 16); ihdr[6] = (byte)((h >> 8) & 0xFF); ihdr[7] = (byte)(h & 0xFF);
        ihdr[8] = 8;                 // bit depth
        ihdr[9] = colorType;         // 6 = RGBA, 2 = RGB
        ihdr[10] = 0; ihdr[11] = 0;  // compression, filter
        ihdr[12] = 0;                // interlace: none
        var sig = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        return sig.Concat(Chunk("IHDR", ihdr)).Concat(Chunk("IDAT", z)).Concat(Chunk("IEND", Array.Empty<byte>())).ToArray();
    }

    [Fact]
    public void Decode_reads_rgba_pixels()
    {
        var img = PngDecoder.Decode(MakePng(2, 2, 10, 20, 30, 200));
        Assert.NotNull(img);
        Assert.Equal(2, img!.Width);
        Assert.Equal(2, img.Height);
        Assert.Equal(2 * 2 * 4, img.Rgba.Length);
        Assert.Equal(10, img.Rgba[0]);
        Assert.Equal(20, img.Rgba[1]);
        Assert.Equal(30, img.Rgba[2]);
        Assert.Equal(200, img.Rgba[3]);
        // Last pixel identical.
        var o = img.Rgba.Length - 4;
        Assert.Equal(10, img.Rgba[o]);
        Assert.Equal(200, img.Rgba[o + 3]);
    }

    [Fact]
    public void Decode_reads_rgb_png_and_alpha_is_opaque()
    {
        var img = PngDecoder.Decode(MakePng(1, 1, 1, 2, 3, 0, colorType: 2));
        Assert.NotNull(img);
        Assert.Equal(4, img!.Rgba.Length);
        Assert.Equal(1, img.Rgba[0]);
        Assert.Equal(2, img.Rgba[1]);
        Assert.Equal(3, img.Rgba[2]);
        Assert.Equal(255, img.Rgba[3]);
    }

    [Fact]
    public void Decode_null_on_non_png_or_truncated()
    {
        Assert.Null(PngDecoder.Decode(null));
        Assert.Null(PngDecoder.Decode(Array.Empty<byte>()));
        Assert.Null(PngDecoder.Decode(Encoding.ASCII.GetBytes("not a png at all, but long enough to pass the length guard...........")));
        var good = MakePng(4, 4, 0, 0, 0, 0);
        Assert.Null(PngDecoder.Decode(good.Take(good.Length / 2).ToArray()));
    }

    [Fact]
    public void Decode_rejects_unsupported_bit_depth_or_interlace()
    {
        // Flip IHDR bit depth / interlace bytes inside a valid file.
        var png = MakePng(1, 1, 0, 0, 0, 255);
        var badDepth = (byte[])png.Clone();
        badDepth[8 + 8 + 8] = 16; // IHDR body starts at 16; bit depth is body byte 8
        Assert.Null(PngDecoder.Decode(badDepth));
        var badInterlace = (byte[])png.Clone();
        badInterlace[8 + 8 + 12] = 1;
        Assert.Null(PngDecoder.Decode(badInterlace));
    }
}
