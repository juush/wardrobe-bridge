using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// Minimal HLS playlist parsing for Twitch's audio_only playlists: live (MPEG-TS, no init, no
/// ENDLIST) and VOD (fMP4 with EXT-X-MAP, ENDLIST). Also the reload window logic (which segments
/// are new after a reload, EXT-X-MEDIA-SEQUENCE dedup). Pure.
/// </summary>
public class TwitchHlsTests
{
    private static readonly Uri Base = new("https://d2vi6trrdongqn.cloudfront.net/abc/audio_only/index-dvr.m3u8");

    private const string VodPlaylist = """
        #EXTM3U
        #EXT-X-VERSION:6
        #EXT-X-TARGETDURATION:10
        #EXT-X-PLAYLIST-TYPE:EVENT
        #EXT-X-MEDIA-SEQUENCE:0
        #EXT-X-MAP:URI="init-0.mp4"
        #EXTINF:10.000,
        0.mp4
        #EXTINF:10.000,
        1.mp4
        #EXTINF:7.846,
        2.mp4
        #EXT-X-ENDLIST
        """;

    private const string LivePlaylist = """
        #EXTM3U
        #EXT-X-VERSION:3
        #EXT-X-TARGETDURATION:6
        #EXT-X-MEDIA-SEQUENCE:9151
        #EXTINF:2.000,live
        https://seg.example/1.ts
        #EXTINF:2.000,live
        https://seg.example/2.ts
        #EXTINF:2.000,live
        https://seg.example/3.ts
        """;

    [Fact]
    public void Master_is_detected_by_stream_inf()
    {
        Assert.True(TwitchHls.IsMaster("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=128000\naudio.m3u8\n"));
        Assert.False(TwitchHls.IsMaster(VodPlaylist));
        Assert.False(TwitchHls.IsMaster(null));
    }

    [Fact]
    public void Header_check()
    {
        Assert.True(TwitchHls.StartsWithHeader("#EXTM3U\n"));
        Assert.True(TwitchHls.StartsWithHeader("\uFEFF#EXTM3U\n"));
        Assert.False(TwitchHls.StartsWithHeader("<html>"));
    }

    [Fact]
    public void Vod_playlist_parses_segments_init_and_endlist()
    {
        var parsed = TwitchHls.ParseMedia(VodPlaylist, Base);
        Assert.Equal(3, parsed.Segments.Count);
        Assert.True(parsed.EndList);
        Assert.False(parsed.Encrypted);
        Assert.Equal(10, parsed.TargetDuration);

        var first = parsed.Segments[0];
        Assert.Equal(0, first.Sequence);
        Assert.Equal(10.0, first.Duration);
        Assert.Equal("https://d2vi6trrdongqn.cloudfront.net/abc/audio_only/0.mp4", first.Uri.ToString());
        Assert.Equal("https://d2vi6trrdongqn.cloudfront.net/abc/audio_only/init-0.mp4", first.InitUri!.ToString());
        Assert.Equal(2, parsed.Segments[2].Sequence);
        Assert.Equal(7.846, parsed.Segments[2].Duration);
    }

    [Fact]
    public void Live_playlist_has_no_init_and_starts_at_its_media_sequence()
    {
        var parsed = TwitchHls.ParseMedia(LivePlaylist, Base);
        Assert.Equal(3, parsed.Segments.Count);
        Assert.False(parsed.EndList);
        Assert.Null(parsed.Segments[0].InitUri);
        Assert.Equal(9151, parsed.Segments[0].Sequence);
        Assert.Equal(9153, parsed.Segments[2].Sequence);
        Assert.Equal("https://seg.example/1.ts", parsed.Segments[0].Uri.ToString());
    }

    [Fact]
    public void First_load_of_a_live_playlist_starts_near_the_live_edge()
    {
        var parsed = TwitchHls.ParseMedia(LivePlaylist, Base);
        var next = TwitchHls.NextSegments(parsed, lastQueuedSequence: -1, liveStartSegments: 2);
        Assert.Equal(2, next.Count);
        Assert.Equal(9152, next[0].Sequence); // last two, not all three
        Assert.Equal(9153, next[1].Sequence);
    }

    [Fact]
    public void First_load_of_a_vod_playlist_starts_from_zero()
    {
        var parsed = TwitchHls.ParseMedia(VodPlaylist, Base);
        var next = TwitchHls.NextSegments(parsed, lastQueuedSequence: -1, liveStartSegments: 2);
        Assert.Equal(3, next.Count);
        Assert.Equal(0, next[0].Sequence);
    }

    [Fact]
    public void Reload_returns_only_segments_after_the_last_queued_sequence()
    {
        var parsed = TwitchHls.ParseMedia(LivePlaylist, Base);
        var next = TwitchHls.NextSegments(parsed, lastQueuedSequence: 9152, liveStartSegments: 2);
        Assert.Single(next);
        Assert.Equal(9153, next[0].Sequence);
    }

    [Fact]
    public void Reload_with_nothing_new_returns_empty()
    {
        var parsed = TwitchHls.ParseMedia(LivePlaylist, Base);
        Assert.Empty(TwitchHls.NextSegments(parsed, lastQueuedSequence: 9153, liveStartSegments: 2));
    }

    [Fact]
    public void An_encrypted_playlist_is_flagged()
    {
        var text = "#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXT-X-MEDIA-SEQUENCE:1\n" +
                   "#EXT-X-KEY:METHOD=AES-128,URI=\"k\"\n#EXTINF:2.0,\na.ts\n";
        Assert.True(TwitchHls.ParseMedia(text, Base).Encrypted);
    }

    [Fact]
    public void Empty_or_garbage_text_yields_no_segments()
    {
        Assert.Empty(TwitchHls.ParseMedia("", Base).Segments);
        Assert.Empty(TwitchHls.ParseMedia("not a playlist", Base).Segments);
    }

    [Fact]
    public void Master_variant_pick_returns_the_first_uri()
    {
        const string master = "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=128000\naudio.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH=256000\nother.m3u8\n";
        var variant = TwitchHls.PickMasterVariant(master, Base);
        Assert.Equal("https://d2vi6trrdongqn.cloudfront.net/abc/audio_only/audio.m3u8", variant!.ToString());
    }
}
