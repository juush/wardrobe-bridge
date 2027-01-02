using System.Globalization;

namespace WardrobeBridge.Security;

/// <summary>One segment of an HLS media playlist: its absolute URI (resolved against the
/// playlist URI), its media sequence number, its duration in seconds, its discontinuity flag,
/// and the init-segment URI (the EXT-X-MAP in effect for it, or null when the playlist has no
/// fMP4 init — Twitch live TS).</summary>
public readonly record struct TwitchHlsSegment(
    Uri Uri,
    long Sequence,
    double Duration,
    bool Discontinuity,
    Uri? InitUri);

/// <summary>A parsed HLS media playlist.</summary>
public sealed class TwitchHlsMediaPlaylist
{
    public required IReadOnlyList<TwitchHlsSegment> Segments { get; init; }
    public required double TargetDuration { get; init; }
    public required bool EndList { get; init; }
    public required bool Encrypted { get; init; }
}

/// <summary>
/// Minimal HLS playlist parser for Twitch's audio_only playlists — live (MPEG-TS segments, no
/// init) and VOD (fMP4 segments with an EXT-X-MAP init). Pure: takes text, returns segments;
/// the service fetches the bytes. Ported from the sibling AetherPhone's HlsPlaylist but kept to
/// the tags Twitch actually uses. Master playlists are recognised and have a variant picked;
/// Twitch audio_only links resolve straight to a media playlist today, so masters are rare.
/// </summary>
public static class TwitchHls
{
    private const string Header = "#EXTM3U";
    private const string StreamInfTag = "#EXT-X-STREAM-INF:";
    private const string TargetDurationTag = "#EXT-X-TARGETDURATION:";
    private const string MediaSequenceTag = "#EXT-X-MEDIA-SEQUENCE:";
    private const string SegmentTag = "#EXTINF:";
    private const string DiscontinuityTag = "#EXT-X-DISCONTINUITY";
    private const string EndListTag = "#EXT-X-ENDLIST";
    private const string KeyTag = "#EXT-X-KEY:";
    private const string MapTag = "#EXT-X-MAP:";
    private const double FallbackTargetDuration = 2;

    /// <summary>A master playlist carries #EXT-X-STREAM-INF; a media playlist does not.</summary>
    public static bool IsMaster(string? text)
        => text is not null && text.Contains(StreamInfTag, StringComparison.Ordinal);

    /// <summary>True when the text starts with #EXTM3U (the playlist magic).</summary>
    public static bool StartsWithHeader(string? text)
    {
        if (text is null) return false;
        var span = text.AsSpan().TrimStart('\uFEFF').TrimStart();
        return span.StartsWith(Header, StringComparison.Ordinal);
    }

    /// <summary>Pick a variant URI from a master playlist: the first STREAM-INF followed by a
    /// URI line. Bandwidth/codec filtering is not needed for Twitch's audio_only (which is a
    /// media playlist), so the simplest correct rule is "first playable variant".</summary>
    public static Uri? PickMasterVariant(string text, Uri baseUri)
    {
        var waiting = false;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith(StreamInfTag, StringComparison.Ordinal))
            {
                waiting = true;
                continue;
            }
            if (line[0] == '#') continue;
            if (waiting && TryResolve(baseUri, line, out var uri)) return uri;
            waiting = false;
        }
        return null;
    }

    /// <summary>Parse a media playlist. Segment URIs are resolved against <paramref name="playlistUri"/>.
    /// The EXT-X-MAP init URI in effect is attached to each segment (relative to the playlist URI
    /// too). Never throws on malformed input — an empty segment list is the result.</summary>
    public static TwitchHlsMediaPlaylist ParseMedia(string text, Uri playlistUri)
    {
        var segments = new List<TwitchHlsSegment>();
        var targetDuration = FallbackTargetDuration;
        var sequence = 0L;
        var pendingDuration = -1d;
        var pendingDiscontinuity = false;
        var endList = false;
        var encrypted = false;
        Uri? currentInit = null;

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;

            if (line.StartsWith(TargetDurationTag, StringComparison.Ordinal))
            {
                targetDuration = Math.Max(1, ParseDouble(line.AsSpan(TargetDurationTag.Length)));
            }
            else if (line.StartsWith(MediaSequenceTag, StringComparison.Ordinal))
            {
                sequence = long.TryParse(line.AsSpan(MediaSequenceTag.Length), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
            }
            else if (line.StartsWith(SegmentTag, StringComparison.Ordinal))
            {
                var value = line.AsSpan(SegmentTag.Length);
                var comma = value.IndexOf(',');
                pendingDuration = ParseDouble(comma >= 0 ? value[..comma] : value);
            }
            else if (line.StartsWith(DiscontinuityTag, StringComparison.Ordinal)
                     && !line.StartsWith("#EXT-X-DISCONTINUITY-SEQUENCE", StringComparison.Ordinal))
            {
                pendingDiscontinuity = true;
            }
            else if (line.StartsWith(EndListTag, StringComparison.Ordinal))
            {
                endList = true;
            }
            else if (line.StartsWith(KeyTag, StringComparison.Ordinal))
            {
                var method = Attribute(line.AsSpan(KeyTag.Length), "METHOD");
                encrypted = !string.Equals(method, "NONE", StringComparison.OrdinalIgnoreCase);
            }
            else if (line.StartsWith(MapTag, StringComparison.Ordinal))
            {
                var mapUri = Attribute(line.AsSpan(MapTag.Length), "URI");
                if (mapUri.Length > 0 && TryResolve(playlistUri, mapUri, out var init))
                    currentInit = init;
            }
            else if (line[0] != '#' && pendingDuration >= 0)
            {
                if (TryResolve(playlistUri, line, out var uri))
                {
                    segments.Add(new TwitchHlsSegment(uri, sequence, pendingDuration,
                        pendingDiscontinuity, currentInit));
                }
                sequence++;
                pendingDuration = -1d;
                pendingDiscontinuity = false;
            }
        }

        return new TwitchHlsMediaPlaylist
        {
            Segments = segments,
            TargetDuration = targetDuration,
            EndList = endList,
            Encrypted = encrypted,
        };
    }

    /// <summary>The segments to play starting from <paramref name="lastQueuedSequence"/>
    /// (the highest sequence already queued, or -1 for the first load). For a live playlist the
    /// first load starts at the last <paramref name="liveStartSegments"/> segments so we join
    /// near the live edge rather than replaying the window; a VOD (ENDLIST) starts from 0.
    /// Reloads only return segments with a sequence above the last queued one.</summary>
    public static IReadOnlyList<TwitchHlsSegment> NextSegments(
        TwitchHlsMediaPlaylist playlist, long lastQueuedSequence, int liveStartSegments)
    {
        var segments = playlist.Segments;
        if (segments.Count == 0) return Array.Empty<TwitchHlsSegment>();

        var first = 0;
        if (lastQueuedSequence < 0)
        {
            first = playlist.EndList ? 0 : Math.Max(0, segments.Count - Math.Max(1, liveStartSegments));
        }
        else
        {
            first = segments.Count;
            for (var i = 0; i < segments.Count; i++)
            {
                if (segments[i].Sequence > lastQueuedSequence) { first = i; break; }
            }
        }

        var result = new List<TwitchHlsSegment>(Math.Max(0, segments.Count - first));
        for (var i = first; i < segments.Count; i++)
            result.Add(segments[i]);
        return result;
    }

    private static string Attribute(ReadOnlySpan<char> attributes, string name)
    {
        // Attributes are NAME=VALUE pairs separated by commas; VALUE may be quoted.
        foreach (var part in attributes.ToString().Split(','))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            if (!part.AsSpan(0, eq).Trim().Equals(name.AsSpan(), StringComparison.OrdinalIgnoreCase)) continue;
            return part[(eq + 1)..].Trim().Trim('"');
        }
        return string.Empty;
    }

    private static bool TryResolve(Uri baseUri, string reference, out Uri uri)
    {
        if (Uri.TryCreate(baseUri, reference, out var resolved))
        {
            uri = resolved;
            return true;
        }
        uri = null!;
        return false;
    }

    private static double ParseDouble(ReadOnlySpan<char> value)
        => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 0;
}
