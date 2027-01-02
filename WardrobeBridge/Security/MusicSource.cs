namespace WardrobeBridge.Security;

/// <summary>
/// The source-neutral middle of the in-game music stack: a <see cref="MusicPlaybackPlan"/> is
/// what every music source yields once it has resolved something playable — a Twitch VOD/clip,
/// a YouTube Music or YouTube track, and (later) a local file. The audio service consumes the
/// plan and nothing else, so a new source only has to produce one.
///
/// A source is deliberately a DATA SHAPE, not an interface: the planner fills a plan from
/// whatever the source knows, and the decode pipeline routes on <see cref="MusicContainer"/>.
/// No ImGui, no process, no IO — WardrobeBridge.Tests pins the construction from Twitch facts
/// and the local-file shape a future source would produce.
/// </summary>
public sealed record MusicPlaybackPlan(
    string Url,
    MusicContainer Container,
    MusicOrigin Origin)
{
    /// <summary>The plan points at something (a URL, or a local path for a file source).</summary>
    public bool HasUrl => !string.IsNullOrWhiteSpace(Url);

    /// <summary>True when the transport is finite (a track, a VOD, a clip) and should stop at
    /// its end instead of reconnecting. Only a live stream reconnects.</summary>
    public bool IsLive => Origin == MusicOrigin.Live;

    /// <summary>Where a LOCAL-FILES source attaches (a later slice): enumerate the user's music
    /// folder (or a picked file), skip sources the planner cannot route, and build a plan per
    /// file with <see cref="FromLocalFile"/> — the same shape a resolved YouTube track produces,
    /// so the audio service and the row need no change. No file browsing is built in this slice.
    /// </summary>
    public static MusicPlaybackPlan FromLocalFile(string path)
    {
        var ext = Path.GetExtension(path ?? string.Empty).TrimStart('.').ToLowerInvariant();
        var container = ext switch
        {
            "mp3" => MusicContainer.Mp3Stream,
            "m4a" or "mp4" or "aac" => MusicContainer.DirectM4a,
            "ts" => MusicContainer.DirectTs,
            _ => MusicContainer.Unknown,
        };
        return new MusicPlaybackPlan(path ?? string.Empty, container, MusicOrigin.Local);
    }
}

/// <summary>Which transport/decoder family a resolved music stream belongs to. The decode
/// pipeline routes on this; every value except <see cref="Unknown"/> is a route the Twitch
/// pipeline already had (direct file, fMP4 playlist, TS playlist, bare MP3).</summary>
public enum MusicContainer
{
    Unknown = 0,
    /// <summary>An HLS media playlist whose segments are MP4/fMP4 (a VOD): fetch the playlist,
    /// concatenate init + segments into one temp .mp4, decode with Media Foundation.</summary>
    FMp4Playlist = 1,
    /// <summary>An HLS media playlist whose segments are MPEG-TS (a live channel): reload, demux
    /// each segment to ADTS AAC, decode per segment.</summary>
    TsPlaylist = 2,
    /// <summary>A single direct file: download to temp, decode with Media Foundation.</summary>
    DirectMp4 = 3,
    /// <summary>A single direct M4A/AAC audio file (YouTube itag 140 is a direct m4a URL):
    /// download to temp, decode with Media Foundation. Same route as <see cref="DirectMp4"/>,
    /// kept distinct because a local file source uses it too.</summary>
    DirectM4a = 4,
    /// <summary>A bare MP3 byte stream: the radio's managed NLayer reader decodes it
    /// incrementally (no Media Foundation).</summary>
    Mp3Stream = 5,
    /// <summary>A direct MPEG-TS file (rare): demux to ADTS then decode.</summary>
    DirectTs = 6,
}

/// <summary>What kind of source a plan came from — the origin's only job is the live/finite
/// question (<see cref="MusicOrigin.Live"/> reconnects on drop; everything else ends and stops)
/// and a log label.
///
/// Where future sources plug in, without touching this file's shape:
/// - LOCAL FILES: <see cref="MusicPlaybackPlan.FromLocalFile"/> already builds a plan
///   (path + container + <see cref="Local"/>); a future slice only adds the browsing UI / a
///   picker and passes the plan to the same <c>TwitchAudioService.PlayPlan</c>. The decode
///   pipeline needs no change (DirectM4a / Mp3Stream / DirectTs are routed).
/// - SPOTIFY CONTROL (not audio — Spotify's terms forbid piping their audio elsewhere): a
///   future Spotify source would NOT produce a MusicPlaybackPlan at all; it would be a separate
///   control-mode panel (now-playing + transport to the user's own device, the
///   FantasyPlayer/SpotifyHonorific shape) and never enters the audio pipeline. This enum stays
///   audio-only — do not add a Spotify audio origin. (Rule from the user decision, 02 Jan 2027.)</summary>
public enum MusicOrigin
{
    Unknown = 0,
    /// <summary>A Twitch VOD, clip or live channel.</summary>
    Twitch = 1,
    /// <summary>A YouTube or YouTube Music track (resolved through yt-dlp).</summary>
    YouTube = 2,
    /// <summary>A local file (a later slice; see <see cref="MusicPlaybackPlan.FromLocalFile"/>).</summary>
    Local = 3,
    /// <summary>A live stream: finite = false, reconnects with backoff.</summary>
    Live = 4,
}

/// <summary>The plan builders for the existing Twitch source, plus the shared plan → container
/// choice. Twitch's own transport decision stays in <see cref="TwitchStreamRules.TransportFor"/>
/// (it is what the pipeline has always run on); <see cref="FromTwitch"/> maps its result into the
/// source-neutral shape so the service and the music row can consume one type.
/// </summary>
public static class MusicPlans
{
    /// <summary>Build the source-neutral plan for a resolved Twitch link. Identical routing to
    /// what the pipeline has always done: an m3u8 protocol is a TS playlist only for a live
    /// channel, an fMP4 playlist for a VOD; a direct https link is a direct MP4 (clip); an MP3
    /// is the managed stream. Returns null when the resolved record has no URL.</summary>
    public static MusicPlaybackPlan? FromTwitch(TwitchTarget target, TwitchResolved resolved)
    {
        if (resolved is null || !resolved.IsUsable) return null;
        var transport = TwitchStreamRules.TransportFor(target, resolved);
        var origin = target.Kind == TwitchTarget.LinkKind.Live ? MusicOrigin.Live : MusicOrigin.Twitch;
        var container = transport switch
        {
            TwitchStreamRules.Transport.Mp3Stream => MusicContainer.Mp3Stream,
            TwitchStreamRules.Transport.HlsLive => MusicContainer.TsPlaylist,
            TwitchStreamRules.Transport.HlsVod => MusicContainer.FMp4Playlist,
            _ => MusicContainer.DirectMp4,
        };
        return new MusicPlaybackPlan(resolved.Url, container, origin);
    }
}
