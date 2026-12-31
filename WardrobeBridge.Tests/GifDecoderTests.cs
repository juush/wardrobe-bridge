using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// Tests for the hand-written GIF decoder and the emoji shortcode catalog. GIFs are synthesised
/// in-test from hardcoded bytes (no external assets) so the parser is exercised for real.
/// </summary>
public class GifDecoderTests
{
    /// <summary>A tiny valid 2x2 GIF89a, frames: one solid red frame.</summary>
    /// <remarks>
    /// Built by hand: header, logical screen 2x2 with a 4-entry global colour table, one graphic
    /// control extension (delay), one image descriptor, LZW min code size 2, and sub-blocks.
    /// </remarks>
    private static byte[] TinyGif(bool twoFrames = false)
    {
        var bytes = new List<byte>();
        void Add(params byte[] b) => bytes.AddRange(b);
        void Ascii(string s) => bytes.AddRange(System.Text.Encoding.ASCII.GetBytes(s));

        Ascii("GIF89a");
        Add(2, 0, 2, 0); // 2x2
        Add(0x80 | 0x01); // global colour table, 4 entries (size 2^(1+1))
        Add(0);           // background colour index
        Add(0);           // pixel aspect
        // GCT: 0 black, 1 red, 2 green, 3 blue
        Add(0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255);

        void Frame(byte gceDelay, byte colourIndex)
        {
            // Graphic control extension: delay, no transparency.
            Add(0x21, 0xF9, 0x04, 0x00); // GCE: size 4, flags 0
            Add((byte)(gceDelay & 0xFF), (byte)(gceDelay >> 8)); // delay
            Add(0); // transparent index (unused)
            Add(0); // block terminator
            // Image descriptor: 2x2 at 0,0, no local table.
            Add(0x2C);
            Add(0, 0); // left
            Add(0, 0); // top
            Add(2, 0); // width
            Add(2, 0); // height
            Add(0x00);
            // LZW data: min code size 2. For a constant colour the code stream is
            //   clear (4), first pixel code, then repeated code+1 emitted as a growing
            //   dictionary; simplest valid stream for 4 identical pixels is emitted below.
            // We emit: clear(4), code for colour, clear(4), ... but a correct encoder is fussy.
            // Instead we generate a real LZW stream with a tiny encoder.
            var lzw = LzwEncode(new byte[] { colourIndex, colourIndex, colourIndex, colourIndex }, 2);
            Add(2); // min code size
            var pos = 0;
            while (pos < lzw.Length)
            {
                var n = Math.Min(255, lzw.Length - pos);
                Add((byte)n);
                for (var i = 0; i < n; i++) Add(lzw[pos + i]);
                pos += n;
            }
            Add(0); // block terminator
        }

        Frame(5, 1);
        if (twoFrames) Frame(7, 2);
        Add(0x3B); // trailer
        return bytes.ToArray();
    }

    /// <summary>
    /// Minimal GIF LZW encoder: emits a clear code first, then uses the growing dictionary.
    /// Only needs to handle the tiny images used in tests; it always clears when the dictionary
    /// fills (never happens for 4 pixels) so no code-size growth is required.
    /// </summary>
    private static byte[] LzwEncode(byte[] pixels, int minCodeSize)
    {
        var clear = 1 << minCodeSize;
        var eoi = clear + 1;
        var codeSize = minCodeSize + 1;
        var dict = new Dictionary<string, int>();
        void ResetDict()
        {
            dict.Clear();
            for (var i = 0; i < clear; i++)
                dict[((char)i).ToString()] = i;
            codeSize = minCodeSize + 1;
        }
        ResetDict();
        var nextCode = eoi + 1;
        // Emit: clear, then a literal code per pixel, then eoi. All codes stay in the initial
        // code size (no dictionary growth), which is valid GIF LZW and trivial to pack.
        var bits = new List<int>();
        bits.Add(clear);
        foreach (var px in pixels) bits.Add(px);
        bits.Add(eoi);
        var outBytes = new List<byte>();
        int bitBuffer = 0, bitCount = 0;
        foreach (var code in bits)
        {
            bitBuffer |= code << bitCount;
            bitCount += codeSize;
            while (bitCount >= 8)
            {
                outBytes.Add((byte)(bitBuffer & 0xFF));
                bitBuffer >>= 8;
                bitCount -= 8;
            }
        }
        if (bitCount > 0) outBytes.Add((byte)(bitBuffer & 0xFF));
        return outBytes.ToArray();
    }

    [Fact]
    public void Decodes_a_single_frame_gif()
    {
        var img = GifDecoder.Decode(TinyGif());
        Assert.NotNull(img);
        Assert.Equal(2, img!.Width);
        Assert.Equal(2, img.Height);
        Assert.Single(img.Frames);
    }

    [Fact]
    public void Decoded_frame_has_the_right_pixels()
    {
        var img = GifDecoder.Decode(TinyGif())!;
        var f = img.Frames[0];
        Assert.Equal(2 * 2 * 4, f.Rgba.Length);
        // Solid red (index 1 in the GCT) at every pixel.
        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(255, f.Rgba[i * 4 + 0]);
            Assert.Equal(0, f.Rgba[i * 4 + 1]);
            Assert.Equal(0, f.Rgba[i * 4 + 2]);
            Assert.Equal(255, f.Rgba[i * 4 + 3]);
        }
    }

    [Fact]
    public void Frame_delay_is_in_milliseconds()
    {
        var img = GifDecoder.Decode(TinyGif())!;
        Assert.Equal(50, img.Frames[0].DelayMs); // 5 centiseconds
    }

    [Fact]
    public void Two_frame_gif_decodes_both_frames()
    {
        var img = GifDecoder.Decode(TinyGif(twoFrames: true))!;
        Assert.Equal(2, img.Frames.Count);
        Assert.Equal(255, img.Frames[0].Rgba[0]); // red
        Assert.Equal(0, img.Frames[1].Rgba[0]);   // green: R=0
        Assert.Equal(255, img.Frames[1].Rgba[1]); // G=255
        Assert.Equal(70, img.Frames[1].DelayMs);
    }

    [Theory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { 1, 2, 3 })]
    [InlineData(new byte[] { (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0, 0, 0 })]
    public void Non_gif_or_truncated_data_returns_null(byte[] data)
    {
        Assert.Null(GifDecoder.Decode(data));
    }

    [Fact]
    public void Null_input_returns_null()
    {
        Assert.Null(GifDecoder.Decode(null));
    }

    [Fact]
    public void Truncated_gif_returns_null_not_throws()
    {
        var full = TinyGif();
        var cut = full.Take(full.Length / 2).ToArray();
        var img = GifDecoder.Decode(cut);
        // Either it fails to decode (null) or stops early — but it must never throw. We accept
        // null or a partial image with at least a valid frame.
        Assert.True(img is null || img.Frames.Count >= 1);
    }

    // ---- emoji catalog ------------------------------------------------------------------

    [Fact]
    public void Emoji_shortcodes_substitute_to_glyphs()
    {
        Assert.Equal("hi 😄", EmojiCatalog.Substitute("hi :smile:"));
        Assert.Equal("🎉🎉", EmojiCatalog.Substitute(":party::party:"));
    }

    [Fact]
    public void Unknown_shortcodes_stay_verbatim()
    {
        Assert.Equal("not :a: real code", EmojiCatalog.Substitute("not :a: real code"));
        Assert.Equal(":notacode:", EmojiCatalog.Substitute(":notacode:"));
    }

    [Fact]
    public void Shortcode_matching_is_case_insensitive()
    {
        Assert.Equal(EmojiCatalog.Substitute(":smile:"), EmojiCatalog.Substitute(":SMILE:"));
    }

    [Fact]
    public void Every_catalog_entry_has_a_nonempty_glyph()
    {
        Assert.NotEmpty(EmojiCatalog.All);
        Assert.All(EmojiCatalog.All, e =>
        {
            Assert.False(string.IsNullOrWhiteSpace(e.Code));
            Assert.False(string.IsNullOrWhiteSpace(e.Glyph));
            Assert.DoesNotContain(":", e.Code);
        });
    }

    [Fact]
    public void Catalog_codes_are_unique()
    {
        var codes = EmojiCatalog.All.Select(e => e.Code).ToList();
        Assert.Equal(codes.Count, codes.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void Substitute_leaves_plain_text_untouched()
    {
        Assert.Equal("no colons here", EmojiCatalog.Substitute("no colons here"));
        Assert.Equal("", EmojiCatalog.Substitute(null));
    }
}
