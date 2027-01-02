using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// The source-neutral music plan layer: a resolved Twitch link maps to the same container
/// routes the pipeline always used, and the local-file shape a future source would produce is
/// already buildable. Pure — no host, no network.
/// </summary>
public class MusicSourceTests
{
    private static TwitchResolved Resolved(string url, string? ext, string? acodec, string? protocol)
        => new(url, acodec, ext, 120, "title", protocol);

    private static readonly TwitchTarget Live = TwitchTarget.Parse("https://www.twitch.tv/kaicenat");
    private static readonly TwitchTarget Vod = TwitchTarget.Parse("https://www.twitch.tv/videos/2967878539");
    private static readonly TwitchTarget Clip = TwitchTarget.Parse("https://clips.twitch.tv/ExpensiveThoughtfulSalamanderJebaited-cWA3Pm0Zq9cil6vQ");

    [Fact]
    public void Twitch_live_hls_is_a_ts_playlist_origin_live()
    {
        var plan = MusicPlans.FromTwitch(Live, Resolved("https://x/index.m3u8", "mp4", "mp4a.40.2", "m3u8_native"));
        Assert.NotNull(plan);
        Assert.Equal(MusicContainer.TsPlaylist, plan!.Container);
        Assert.Equal(MusicOrigin.Live, plan.Origin);
        Assert.True(plan.IsLive);
    }

    [Fact]
    public void Twitch_vod_hls_is_an_fmp4_playlist_finite()
    {
        var plan = MusicPlans.FromTwitch(Vod, Resolved("https://x/index-dvr.m3u8", "mp4", "mp4a.40.2", "m3u8_native"));
        Assert.NotNull(plan);
        Assert.Equal(MusicContainer.FMp4Playlist, plan!.Container);
        Assert.Equal(MusicOrigin.Twitch, plan.Origin);
        Assert.False(plan.IsLive);
    }

    [Fact]
    public void Twitch_clip_direct_mp4_is_direct_mp4()
    {
        var plan = MusicPlans.FromTwitch(Clip, Resolved("https://x/clip.mp4", "mp4", "mp4a.40.2", "https"));
        Assert.NotNull(plan);
        Assert.Equal(MusicContainer.DirectMp4, plan!.Container);
        Assert.Equal(MusicOrigin.Twitch, plan.Origin);
        Assert.False(plan.IsLive);
    }

    [Fact]
    public void Twitch_mp3_is_the_managed_stream()
    {
        var plan = MusicPlans.FromTwitch(Vod, Resolved("https://x/audio.mp3", "mp3", "mp3", "https"));
        Assert.NotNull(plan);
        Assert.Equal(MusicContainer.Mp3Stream, plan!.Container);
    }

    [Fact]
    public void Twitch_unusable_resolved_has_no_plan()
    {
        Assert.Null(MusicPlans.FromTwitch(Live, Resolved("", "mp4", "mp4a.40.2", "https")));
        Assert.Null(MusicPlans.FromTwitch(Live, null!));
    }

    [Fact]
    public void Local_file_plan_builds_from_extension_without_any_io()
    {
        var m4a = MusicPlaybackPlan.FromLocalFile("/music/song.m4a");
        Assert.Equal(MusicContainer.DirectM4a, m4a.Container);
        Assert.Equal(MusicOrigin.Local, m4a.Origin);
        Assert.False(m4a.IsLive);
        Assert.Equal("/music/song.m4a", m4a.Url);

        Assert.Equal(MusicContainer.Mp3Stream, MusicPlaybackPlan.FromLocalFile("/music/song.mp3").Container);
        Assert.Equal(MusicContainer.DirectM4a, MusicPlaybackPlan.FromLocalFile("/music/song.aac").Container);
        Assert.Equal(MusicContainer.DirectTs, MusicPlaybackPlan.FromLocalFile("/music/song.ts").Container);
        Assert.Equal(MusicContainer.Unknown, MusicPlaybackPlan.FromLocalFile("/music/song.ogg").Container);
    }

    [Fact]
    public void Local_file_plan_with_null_or_empty_path_is_unplayable_but_never_throws()
    {
        var plan = MusicPlaybackPlan.FromLocalFile("");
        Assert.Equal(MusicContainer.Unknown, plan.Container);
        Assert.False(plan.HasUrl);
    }
}
