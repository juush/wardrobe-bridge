using System.Linq;

namespace WardrobeBridge.Security;

/// <summary>
/// A minimal GIF89a/87a decoder: it produces one or more frames as raw RGBA8 pixels plus the
/// per-frame delay. Written by hand (no image library) so the messenger's GIF path has no extra
/// dependency and the parsing logic is unit-testable without game assemblies. Handles the
/// common case: global/local colour tables, graphic control extensions (delay, transparency),
/// full-frame and sub-frame images with the interlace flag. LZW data is decoded properly.
/// This is a from-scratch implementation based on the public GIF87a/GIF89a specification.
/// </summary>
public static class GifDecoder
{
    /// <summary>A decoded frame: RGBA8 (R,G,B,A per pixel, row-major) and its delay in ms.</summary>
    public sealed record Frame(byte[] Rgba, int Width, int Height, int DelayMs);

    /// <summary>Decoded GIF: canvas size and frames in playback order.</summary>
    public sealed record Image(int Width, int Height, IReadOnlyList<Frame> Frames);

    /// <summary>Safety caps so a hostile/huge GIF can't exhaust memory.</summary>
    public const int MaxDimension = 512;
    /// <summary>Frame-count cap. Past this (or the byte budget) the GIF is truncated to what was
    /// decoded so far instead of refused — a degraded still/short animation beats no image, and it
    /// keeps worst-case draw-thread decode time bounded.</summary>
    public const int MaxFrames = 128;
    /// <summary>Total decoded-RGBA budget across all frames (~64 MiB).</summary>
    public const long MaxDecodedBytes = 64L * 1024 * 1024;

    /// <summary>
    /// Parses a GIF from bytes. Returns null if the data is not a GIF, is truncated, uses a
    /// feature we don't handle (e.g. a frame with an invalid LZW code stream), or exceeds the
    /// size caps. Never throws.
    /// </summary>
    public static Image? Decode(byte[]? data)
    {
        if (data is null || data.Length < 13)
            return null;
        try
        {
            return DecodeCore(data);
        }
        catch
        {
            return null;
        }
    }

    private static Image? DecodeCore(byte[] d)
    {
        // Header: "GIF87a" or "GIF89a".
        if (!(d[0] == 'G' && d[1] == 'I' && d[2] == 'F' && d[3] == '8' && (d[4] == '7' || d[4] == '9') && d[5] == 'a'))
            return null;
        var width = d[6] | (d[7] << 8);
        var height = d[8] | (d[9] << 8);
        if (width <= 0 || height <= 0 || width > MaxDimension || height > MaxDimension)
            return null;
        var packed = d[10];
        var screen = new byte[width * height * 4]; // RGBA canvas, transparent by default
        var p = 13;
        byte[]? globalTable = null;
        if ((packed & 0x80) != 0)
        {
            var gctSize = 1 << ((packed & 0x07) + 1);
            globalTable = new byte[gctSize * 3];
            Array.Copy(d, p, globalTable, 0, gctSize * 3);
            p += gctSize * 3;
        }

        var frames = new List<Frame>();
        long decodedBytes = 0;
        var gceDelay = 0;
        var gceTransparent = -1;
        var gceDispose = 0;
        // Disposal 3 ("restore to previous") needs the canvas as it was before this frame.
        var previous = new byte[width * height * 4];
        var gceTransparencyFlag = false;

        while (p < d.Length)
        {
            var block = d[p++];
            if (block == 0x3B) // trailer
                break;
            if (block == 0x21) // extension
            {
                if (p >= d.Length) break;
                var label = d[p++];
                if (label == 0xF9) // graphic control extension
                {
                    // [block size = 4][packed][delay lo][delay hi][transparent index][terminator]
                    // Layout: [blockSize=4][flags][delay lo][delay hi][transparent index]
                    if (p + 4 > d.Length) break;
                    var gceSize = d[p++];
                    if (gceSize < 4 || p + 4 > d.Length) break;
                    gceTransparencyFlag = (d[p] & 0x01) != 0;
                    gceDispose = (d[p] >> 2) & 0x07;
                    p++;
                    gceDelay = d[p] | (d[p + 1] << 8);
                    p += 2;
                    gceTransparent = d[p++];
                    if (gceSize > 4) p += gceSize - 4;
                    // skip any remaining sub-blocks (the terminator is one zero byte)
                    while (p < d.Length && d[p] != 0) p += d[p] + 1;
                    if (p < d.Length) p++;
                }
                else
                {
                    // application / plain text / comment: skip sub-blocks
                    while (p < d.Length)
                    {
                        var len = d[p++];
                        if (len == 0) break;
                        p += len;
                    }
                }
                continue;
            }
            if (block != 0x2C) // image descriptor
                break;
            if (p + 9 > d.Length) break;
            var ix = d[p] | (d[p + 1] << 8);
            var iy = d[p + 2] | (d[p + 3] << 8);
            var iw = d[p + 4] | (d[p + 5] << 8);
            var ih = d[p + 6] | (d[p + 7] << 8);
            var imgPacked = d[p + 8];
            p += 9;
            if (iw <= 0 || ih <= 0 || iw > width || ih > height || ix + iw > width || iy + ih > height)
                return null; // frame doesn't fit the canvas: refuse (would also be a buffer bomb)
            byte[]? localTable = null;
            if ((imgPacked & 0x80) != 0)
            {
                var lctSize = 1 << ((imgPacked & 0x07) + 1);
                localTable = new byte[lctSize * 3];
                Array.Copy(d, p, localTable, 0, lctSize * 3);
                p += lctSize * 3;
            }
            var interlaced = (imgPacked & 0x40) != 0;
            if (p >= d.Length) break;
            var minCodeSize = d[p++];
            // Collect LZW sub-blocks.
            var chunks = new List<byte[]>();
            while (p < d.Length)
            {
                var len = d[p++];
                if (len == 0) break;
                if (p + len > d.Length) return null;
                var c = new byte[len];
                Array.Copy(d, p, c, 0, len);
                p += len;
                chunks.Add(c);
            }
            var indices = DecodeLzw(chunks, minCodeSize, iw * ih);
            if (indices is null)
                return null;

            // Save the pre-frame canvas for disposal 3.
            Array.Copy(screen, previous, screen.Length);

            var table = localTable ?? globalTable;
            if (table is null)
                return null; // need a palette to paint anything
            var tableEntries = table.Length / 3;
            // Paint the frame onto an RGBA copy.
            for (var row = 0; row < ih; row++)
            {
                var destRow = interlaced ? InterlacedRow(row, ih) : row;
                var srcBase = row * iw;
                for (var col = 0; col < iw; col++)
                {
                    var ci = indices[srcBase + col];
                    if (gceTransparencyFlag && ci == gceTransparent)
                        continue;
                    if (ci >= tableEntries)
                        continue;
                    var di = ((iy + destRow) * width + (ix + col)) * 4;
                    screen[di] = table[ci * 3];
                    screen[di + 1] = table[ci * 3 + 1];
                    screen[di + 2] = table[ci * 3 + 2];
                    screen[di + 3] = 255;
                }
            }

            var outFrame = new byte[width * height * 4];
            Array.Copy(screen, outFrame, screen.Length);
            frames.Add(new Frame(outFrame, width, height, gceDelay <= 0 ? 100 : gceDelay * 10));
            decodedBytes += outFrame.Length;
            // Budget reached: stop decoding and keep what we have (truncate, don't reject).
            if (frames.Count >= MaxFrames || decodedBytes >= MaxDecodedBytes)
                break;

            // Apply disposal for the NEXT frame.
            if (gceDispose == 2) // restore to background (transparent)
            {
                for (var row = 0; row < ih; row++)
                    for (var col = 0; col < iw; col++)
                    {
                        var di = ((iy + row) * width + (ix + col)) * 4;
                        screen[di] = screen[di + 1] = screen[di + 2] = screen[di + 3] = 0;
                    }
            }
            else if (gceDispose == 3) // restore to previous
            {
                Array.Copy(previous, screen, screen.Length);
            }
            gceDelay = 0;
            gceTransparent = -1;
            gceDispose = 0;
        }

        if (frames.Count == 0)
            return null;
        return new Image(width, height, frames);
    }

    /// <summary>Maps an interlaced source row (0-based) to its destination row per the GIF spec.</summary>
    private static int InterlacedRow(int srcRow, int height)
    {
        // Pass 1: every 8th row starting at 0; pass 2: every 8th starting at 4; pass 3: every
        // 4th starting at 2; pass 4: every 2nd starting at 1.
        ReadOnlySpan<int> starts = stackalloc int[] { 0, 4, 2, 1 };
        ReadOnlySpan<int> steps = stackalloc int[] { 8, 8, 4, 2 };
        var row = 0;
        for (var pass = 0; pass < 4; pass++)
        {
            for (var r = starts[pass]; r < height; r += steps[pass])
            {
                if (row == srcRow)
                    return r;
                row++;
            }
        }
        return srcRow;
    }

    /// <summary>Standard GIF LZW decode; returns one palette index per pixel, or null if corrupt.</summary>
    private static byte[]? DecodeLzw(List<byte[]> chunks, int minCodeSize, int pixelCount)
    {
        if (minCodeSize < 2 || minCodeSize > 11)
            return null;
        var clear = 1 << minCodeSize;
        var eoi = clear + 1;
        var codeSize = minCodeSize + 1;
        var nextCode = eoi + 1;
        var maxCode = 1 << codeSize;

        // Dictionary: code -> prefix chain. We keep a simple list of sequences (indices are
        // already small); a full run-length table is unnecessary for bounded messenger GIFs.
        var dict = new List<int[]>(4096);
        for (var i = 0; i < clear; i++)
            dict.Add(new[] { i });
        dict.Add(Array.Empty<int>()); // clear
        dict.Add(Array.Empty<int>()); // eoi

        var output = new byte[pixelCount];
        var outPos = 0;

        // Bit reader over the concatenated sub-block payload.
        var stream = new byte[chunks.Sum(c => c.Length)];
        var sp = 0;
        foreach (var c in chunks)
        {
            Array.Copy(c, 0, stream, sp, c.Length);
            sp += c.Length;
        }
        var bitPos = 0;
        int ReadCode(int bits)
        {
            var value = 0;
            for (var i = 0; i < bits; i++)
            {
                if (bitPos / 8 >= stream.Length)
                    return -1;
                var bit = (stream[bitPos / 8] >> (bitPos % 8)) & 1;
                value |= bit << i;
                bitPos++;
            }
            return value;
        }

        int[]? prev = null;
        while (true)
        {
            var code = ReadCode(codeSize);
            if (code < 0 || code == eoi)
                break;
            if (code == clear)
            {
                dict.RemoveRange(clear + 2, dict.Count - (clear + 2));
                codeSize = minCodeSize + 1;
                nextCode = eoi + 1;
                maxCode = 1 << codeSize;
                prev = null;
                continue;
            }
            int[] seq;
            if (code < dict.Count)
                seq = dict[code];
            else if (code == dict.Count && prev is not null)
                seq = prev.Concat(new[] { prev[0] }).ToArray();
            else
                return null;

            foreach (var idx in seq)
            {
                if (outPos >= pixelCount)
                    break;
                output[outPos++] = (byte)idx;
            }
            if (prev is not null && dict.Count < 4096)
            {
                dict.Add(prev.Concat(new[] { seq[0] }).ToArray());
                nextCode = dict.Count;
                if (nextCode > maxCode && codeSize < 12)
                {
                    codeSize++;
                    maxCode = 1 << codeSize;
                }
            }
            prev = seq;
        }
        // A truncated pixel stream is still usable if we got the full frame; pad missing pixels.
        return outPos == pixelCount ? output : null;
    }
}
