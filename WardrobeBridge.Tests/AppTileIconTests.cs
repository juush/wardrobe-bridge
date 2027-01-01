using System.Text;
using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// Rules for the home-tile raster icon (the Kupo! tile draws the "Mooglerein" moogle instead
/// of the letter "K" / the line icon). The shell mirrors the Kupo! like-icon extraction:
/// embedded asset → config/icons/kupo.png, overwritten when the bundled bytes differ. These
/// tests pin the pure pieces: the destination path, the staleness decision (missing, empty,
/// length mismatch, same-length content mismatch, same-length trusted), the shared byte
/// comparison, and the PNG signature guard.
/// </summary>
public class AppTileIconTests
{
    private static Stream Bytes(byte[] b) => new MemoryStream(b, writable: false);

    [Fact]
    public void File_path_is_the_shared_like_icon_location()
    {
        Assert.Equal("icons", AppTileIcon.IconsFolder);
        Assert.Equal("kupo.png", AppTileIcon.KupoFileName);
        Assert.Equal("WardrobeBridge.kupo.png", AppTileIcon.KupoResource);
        var p = AppTileIcon.FilePath(Path.Combine("/cfg", "WardrobeBridge"));
        Assert.EndsWith(Path.Combine("icons", "kupo.png"), p);
        Assert.StartsWith(Path.Combine("/cfg", "WardrobeBridge"), p);
    }

    [Fact]
    public void Missing_or_empty_cache_always_extracts()
    {
        Assert.True(AppTileIcon.NeedsExtract(null, 22462, null));
        Assert.True(AppTileIcon.NeedsExtract(0, 22462, true));
        Assert.True(AppTileIcon.NeedsExtract(0, 0, true));
    }

    [Fact]
    public void Different_length_extracts_even_when_the_caller_could_not_compare_bytes()
    {
        // A stale cached icon (different size) must be overwritten — the whole point of 3f059d8.
        Assert.True(AppTileIcon.NeedsExtract(5513, 22462, null));
        Assert.True(AppTileIcon.NeedsExtract(5513, 22462, true));
    }

    [Fact]
    public void Same_length_extracts_only_when_the_bytes_actually_differ()
    {
        Assert.True(AppTileIcon.NeedsExtract(22462, 22462, false));
        Assert.False(AppTileIcon.NeedsExtract(22462, 22462, true));
    }

    [Fact]
    public void Same_length_with_no_byte_compare_is_trusted_so_the_tile_does_not_re_extract_every_frame()
    {
        Assert.False(AppTileIcon.NeedsExtract(22462, 22462, null));
    }

    [Fact]
    public void Streams_equal_is_length_then_bytes_and_rewinds()
    {
        var a = Bytes(Encoding.ASCII.GetBytes("abcdef"));
        var b = Bytes(Encoding.ASCII.GetBytes("abcdef"));
        Assert.True(AppTileIcon.StreamsEqual(a, b));
        // The compare rewinds so a second call on the same streams still works.
        Assert.True(AppTileIcon.StreamsEqual(a, b));
        var c = Bytes(Encoding.ASCII.GetBytes("abcdeg"));
        Assert.False(AppTileIcon.StreamsEqual(a, c));
        var shorter = Bytes(Encoding.ASCII.GetBytes("abcde"));
        Assert.False(AppTileIcon.StreamsEqual(a, shorter));
        Assert.True(AppTileIcon.StreamsEqual(null, null));
        Assert.False(AppTileIcon.StreamsEqual(a, null));
        Assert.False(AppTileIcon.StreamsEqual(null, b));
    }

    [Fact]
    public void Non_seekable_streams_are_not_claimed_equal()
    {
        // Without seek we cannot rewind; the compare bails to false (=> caller re-extracts)
        // rather than claiming equality it did not verify.
        Stream a = new MemoryStream(new byte[] { 1, 2, 3 });
        var nonSeek = new NonSeekableStream(a);
        Assert.False(AppTileIcon.StreamsEqual(nonSeek, Bytes(new byte[] { 1, 2, 3 })));
    }

    [Fact]
    public void Png_signature_accepts_the_real_magic_and_rejects_junk_or_short_heads()
    {
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        Assert.True(AppTileIcon.HasPngSignature(png));
        Assert.True(AppTileIcon.HasPngSignature(png.AsSpan(0, 4)));
        Assert.False(AppTileIcon.HasPngSignature(new byte[] { 0x89, 0x50, 0x4E })); // too short
        Assert.False(AppTileIcon.HasPngSignature(new byte[] { 0x89, 0x50, 0x4E, 0x48 })); // PNGH not PNG\0
        Assert.False(AppTileIcon.HasPngSignature(ReadOnlySpan<byte>.Empty));
    }

    /// <summary>A stream that refuses seeking — models a generic non-seekable source so the
    /// compare's CanSeek guard is exercised.</summary>
    private sealed class NonSeekableStream : Stream
    {
        private readonly Stream _inner;
        public NonSeekableStream(Stream inner) => _inner = inner;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
