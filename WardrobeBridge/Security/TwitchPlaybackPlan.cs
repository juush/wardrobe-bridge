namespace WardrobeBridge.Security;

/// <summary>Which container/decoder a resolved Twitch media stream needs. Produced by
/// <see cref="TwitchStreamSniff"/> from the first bytes and by <see cref="TwitchPlaybackPlan"/>
/// from the resolved media facts; the two must agree, and the sniffer wins at runtime.</summary>
public enum TwitchDecoder
{
    Unknown = 0,
    /// <summary>A bare MP3 byte stream — decoded by the radio's managed NLayer reader.</summary>
    Mp3 = 1,
    /// <summary>Raw ADTS AAC frames (0xFFF sync) — MediaFoundation's AAC decoder transform.</summary>
    AacAdts = 2,
    /// <summary>MPEG-TS carrying ADTS AAC (live HLS .ts segments) — MediaFoundation source reader
    /// / demux-to-ADTS path.</summary>
    AacTs = 3,
    /// <summary>An MP4 / fMP4 container carrying AAC (VOD fMP4 segments, clip MP4) —
    /// MediaFoundation source reader over the file.</summary>
    Mp4Aac = 4,
}

/// <summary>The error taxonomy the Overture Twitch row and the service report. Every failure a
/// paste can produce maps to one of these so the UI copy and logs stay consistent.</summary>
public enum TwitchError
{
    None = 0,
    /// <summary>The pasted text is not a Twitch VOD/clip/channel link.</summary>
    NotTwitchUrl = 1,
    /// <summary>The channel is not currently live (or the VOD/clip is gone).</summary>
    Offline = 2,
    /// <summary>The VOD/clip is private or sub-only.</summary>
    Private = 3,
    /// <summary>Twitch refused the request for this region.</summary>
    GeoBlocked = 4,
    /// <summary>yt-dlp's Twitch extractor broke (unexpected output / site change).</summary>
    ExtractorBroken = 5,
    /// <summary>yt-dlp is not installed (or not runnable) on this platform.</summary>
    YtDlpMissing = 6,
    /// <summary>The platform has no decoder for this media (Media Foundation unavailable and the
    /// stream is AAC).</summary>
    DecodeUnavailable = 7,
    /// <summary>The stream's codec/container is not one we can decode (e.g. MP3 on a platform
    /// without a decoder, or an unknown sniff).</summary>
    DecodeUnsupported = 8,
    /// <summary>The media server refused the download (HTTP 403): the resolved URL expired or
    /// the CDN declined this client. Re-resolving usually fixes it.</summary>
    MediaRefused = 9,
}

/// <summary>
/// The pure decision table behind the Overture Twitch audio. Given the link's shape
/// (<see cref="TwitchTarget.LinkKind"/>), the platform (reused <see cref="MediaComponentPlan.Platform"/>)
/// and the media facts the resolver' yt-dlp output carries (protocol / acodec / ext), it answers:
/// which yt-dlp selector to use, which decoder the stream will need, whether live reconnect
/// applies, and which error (if any) stops playback before it starts.
///
/// Everything is deterministic and injected: no OS probes, no IO, no ImGui. WardrobeBridge.Tests
/// walks the matrix.
/// </summary>
public static class TwitchPlaybackPlan
{
    /// <summary>The yt-dlp format selector that yields the audio-only rendition: live/VOD give
    /// the audio_only HLS playlist, clips give the (only) mp4. Tried most-specific first.</summary>
    public const string AudioSelector = "bestaudio/bestaudio*/best";

    /// <summary>The selector passed to yt-dlp for a Twitch link. Same for every kind today.</summary>
    public enum Selector
    {
        AudioOnly = 0,
    }

    /// <summary>What the plan predicts for the media stream from the resolved facts.</summary>
    public readonly record struct Result(
        Selector Selector,
        TwitchDecoder Decoder,
        bool LiveReconnect,
        TwitchError Error)
    {
        public bool Playable => Error == TwitchError.None;
    }

    /// <summary>The inputs the plan keys on. Media facts come from <see cref="TwitchResolved"/>
    /// (protocol / acodec / ext); <paramref name="MfAvailable"/> is the host's Media Foundation
    /// probe result (stock Wine: false; Proton/Windowns: usually true); the platform is the
    /// reused <see cref="MediaComponentPlan.Platform"/>; <paramref name="YtDlpInstalled"/> is the
    /// pinned-trust install check.</summary>
    public readonly record struct Facts(
        TwitchTarget.LinkKind Kind,
        string? Protocol,
        string? Acodec,
        string? Ext,
        MediaComponentPlan.Platform Platform,
        bool MfAvailable,
        bool YtDlpInstalled)
    {
        public static Facts Empty { get; } = new(
            TwitchTarget.LinkKind.NotTwitch, null, null, null,
            MediaComponentPlan.Platform.Unknown, false, false);
    }

    /// <summary>Plan for a resolved link. Checks, in order: not a Twitch link; yt-dlp missing;
    /// then predicts the decoder from the media facts; then whether the platform/host can decode
    /// it. The live-reconnect flag is true only for a live channel (VOD past its end and clips
    /// are finite and end cleanly).</summary>
    public static Result Plan(in Facts facts)
    {
        if (facts.Kind == TwitchTarget.LinkKind.NotTwitch)
            return new Result(Selector.AudioOnly, TwitchDecoder.Unknown, false, TwitchError.NotTwitchUrl);

        if (!facts.YtDlpInstalled)
            return new Result(Selector.AudioOnly, TwitchDecoder.Unknown, false, TwitchError.YtDlpMissing);

        var decoder = PredictDecoder(facts);
        var liveReconnect = facts.Kind == TwitchTarget.LinkKind.Live;

        if (decoder == TwitchDecoder.Unknown)
            return new Result(Selector.AudioOnly, decoder, liveReconnect, TwitchError.DecodeUnsupported);

        if (!CanDecode(decoder, facts.Platform, facts.MfAvailable))
            return new Result(Selector.AudioOnly, decoder, liveReconnect,
                decoder == TwitchDecoder.Mp3 ? TwitchError.DecodeUnsupported : TwitchError.DecodeUnavailable);

        return new Result(Selector.AudioOnly, decoder, liveReconnect, TwitchError.None);
    }

    /// <summary>Predict the decoder from the resolved protocol/codec/ext. The HLS protocol
    /// ("m3u8_native") on a live channel is AAC (Twitch live audio_only is fMP4 with an
    /// EXT-X-MAP init today; older playlists were MPEG-TS — the pipeline routes per segment by
    /// container); on a VOD it is fMP4 (index-dvr.m3u8 with EXT-X-MAP). A clip is a direct MP4.
    /// An explicit MP3 acodec or ext yields Mp3. Anything else is Unknown — the runtime sniffer
    /// is the final word.</summary>
    public static TwitchDecoder PredictDecoder(in Facts facts)
    {
        var protocol = facts.Protocol ?? string.Empty;
        var acodec = facts.Acodec ?? string.Empty;
        var ext = facts.Ext ?? string.Empty;

        if (IsMp3(acodec, ext)) return TwitchDecoder.Mp3;

        if (protocol.Contains("m3u8", StringComparison.OrdinalIgnoreCase))
            return facts.Kind == TwitchTarget.LinkKind.Live ? TwitchDecoder.AacTs : TwitchDecoder.Mp4Aac;

        if (ext.Equals("mp4", StringComparison.OrdinalIgnoreCase)
            || ext.Equals("m4a", StringComparison.OrdinalIgnoreCase)
            || protocol.Equals("https", StringComparison.OrdinalIgnoreCase)
            || protocol.Equals("http", StringComparison.OrdinalIgnoreCase))
            return TwitchDecoder.Mp4Aac;

        if (facts.Kind == TwitchTarget.LinkKind.Clip) return TwitchDecoder.Mp4Aac;
        return TwitchDecoder.Unknown;
    }

    private static bool IsMp3(string acodec, string ext)
        => acodec.Contains("mp3", StringComparison.OrdinalIgnoreCase)
           || ext.Equals("mp3", StringComparison.OrdinalIgnoreCase);

    /// <summary>Can this host decode <paramref name="decoder"/>? MP3 is managed NLayer — works on
    /// every platform. AAC variants need Media Foundation: available on native Windows and on
    /// Wine/Proton when the probe says so; never on a native-Linux process (which is the game
    /// under a Linux-native Dalamud? — practically the game is Wine, so this is the honest
    /// "not on Linux native" cell).</summary>
    public static bool CanDecode(TwitchDecoder decoder, MediaComponentPlan.Platform platform, bool mfAvailable)
    {
        if (decoder == TwitchDecoder.Mp3) return true;
        if (decoder == TwitchDecoder.Unknown) return false;
        if (platform == MediaComponentPlan.Platform.LinuxNative) return false;
        return mfAvailable;
    }

    /// <summary>The user-facing copy for an error state. English, Wardrobe Atelier-facing, no
    /// spinners — the row shows a state word plus this line. Empty for <see cref="TwitchError.None"/>.</summary>
    public static string ErrorCopy(TwitchError error) => error switch
    {
        TwitchError.NotTwitchUrl => "That isn't a Twitch video, clip or channel link.",
        TwitchError.Offline => "That channel isn't live right now.",
        TwitchError.Private => "That video is private or subscriber-only.",
        TwitchError.GeoBlocked => "Twitch won't serve this one in your region.",
        TwitchError.ExtractorBroken => "Couldn't resolve that Twitch link. Try again in a moment.",
        TwitchError.YtDlpMissing => "Install the link resolver to play Twitch audio.",
        TwitchError.DecodeUnavailable => "Twitch audio needs the Media Foundation decoder, which isn't available here.",
        TwitchError.DecodeUnsupported => "This Twitch stream's audio format isn't supported here.",
        TwitchError.MediaRefused => "The media server refused the download (it may have expired) — try again.",
        _ => "",
    };

    /// <summary>Map yt-dlp's stderr to the error taxonomy. Order matters: "not currently live"
    /// must beat the generic extractor case; "does not exist" reads as offline (the VOD/clip is
    /// gone); private/sub-only as private; region as geo; a spawn/exec failure as YtDlpMissing;
    /// anything else yt-dlp complained about is ExtractorBroken.</summary>
    public static TwitchError ClassifyStderr(string? stderr)
    {
        if (string.IsNullOrWhiteSpace(stderr)) return TwitchError.ExtractorBroken;
        var text = stderr!;

        // Exec/spawn failures come first: they are about the resolver binary, not the link.
        if (Contains(text, "no such file") || Contains(text, "cannot execute")
            || Contains(text, "permission denied") || Contains(text, "exec format error")
            || Contains(text, "not runnable") || Contains(text, "spawn failed"))
            return TwitchError.YtDlpMissing;

        if (Contains(text, "not currently live") || Contains(text, "channel is offline"))
            return TwitchError.Offline;
        if (Contains(text, "does not exist") || Contains(text, "no video") || Contains(text, "not found")
            || Contains(text, "no longer available"))
            return TwitchError.Offline;
        if (Contains(text, "region") || Contains(text, "geo") || Contains(text, "country"))
            return TwitchError.GeoBlocked;
        if (Contains(text, "private") || Contains(text, "subscriber") || Contains(text, "sub-only")
            || Contains(text, "requires") || Contains(text, "not available in your"))
            return TwitchError.Private;
        return TwitchError.ExtractorBroken;
    }

    private static bool Contains(string haystack, string needle)
        => haystack.Contains(needle, StringComparison.OrdinalIgnoreCase);
}
