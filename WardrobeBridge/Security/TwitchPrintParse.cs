namespace WardrobeBridge.Security;

/// <summary>
/// The TV tablet's Overture app Twitch audio: pure, testable half. No Dalamud, no process, no
/// ImGui — WardrobeBridge.Tests pins the URL grammar, the playback plan table, the yt-dlp
/// --print parser, the stream sniff and the HLS playlist parser.
/// </summary>
public static class TwitchCore
{
    /// <summary>The Twitch stream's PCM shape: AAC-LC 48 kHz stereo everywhere we resolve today
    /// (live TS, VOD fMP4, clip MP4 — all verified with ffprobe). The sink is Dalamud's
    /// <c>PlayLive</c>, whose <c>RawAudioSpecification</c> takes the rate as a parameter; the
    /// radio's 44.1 kHz constant is deliberately not reused.</summary>
    public const int SampleRate = 48000;
    public const int Channels = 2;

    /// <summary>Bytes per sample frame of the sink format: 2 channels × 4-byte float32.</summary>
    public const int BytesPerFrame = Channels * 4;

    /// <summary>Default volume for the Twitch volume slider (same default as the radio).</summary>
    public const float DefaultVolume = RadioCore.DefaultVolume;

    /// <summary>Config/MediaSetupRules subfolder the resolver's temp files live under.</summary>
    public const string TempFolder = "twitch-tmp";

    /// <summary>The maximum PCM buffered ahead of the player before the decoder waits for the
    /// sink to catch up (10 MB ≈ 27 seconds of 48 kHz stereo float32). Bounded so a paused or
    /// stopped player never lets the decoder run away and eat memory.</summary>
    public const int MaxBufferedPcmBytes = 10 * 1024 * 1024;

    /// <summary>The live HLS reload cadence: half the target duration (the HLS spec's figure
    /// for a client that found nothing new). Twitch live target duration is 2 s, so this is 1 s
    /// and matches the real segment cadence.</summary>
    public const int DefaultTargetDurationSeconds = 2;

    /// <summary>Clamps a volume scalar to 0..1, mapping NaN to the default. Reuses the radio's
    /// clamp so both apps agree on the boundary behaviour.</summary>
    public static float ClampVolume(float volume) => RadioCore.ClampVolume(volume);
}

/// <summary>
/// What yt-dlp printed for a resolved link: one field per line written with
/// <c>--print-to-file</c> (or burned to stdout by the Windows/native runners). "NA" (or an empty
/// line) means the field was absent and comes back as null. The parser is deliberately
/// tolerant: CRLF or LF line endings, trailing blank lines, and a title that itself contains
/// newlines (the title is the last field and swallows the rest of the output joined by a space).
/// </summary>
public sealed record TwitchResolved(
    string Url,
    string? Acodec,
    string? Ext,
    double? DurationSeconds,
    string Title,
    string? Protocol = null)
{
    /// <summary>The URL is the one field that must be present for the record to mean anything;
    /// everything else is best-effort metadata.</summary>
    public bool IsUsable => !string.IsNullOrWhiteSpace(Url);
}

public static class TwitchPrintParse
{
    /// <summary>The line yt-dlp prints for a field it could not fill.</summary>
    public const string NotAvailable = "NA";

    /// <summary>The --print field list, in the order the parser expects them. Passed to yt-dlp
    /// as repeatable <c>--print-to-file "TEMPLATE" FILE</c> (or <c>--print</c> on the pipe
    /// runners): url, acodec, ext, duration, title, protocol.</summary>
    public static readonly IReadOnlyList<string> Fields =
        ["%(url)s", "%(acodec)s", "%(ext)s", "%(duration)s", "%(title)s", "%(protocol)s"];

    /// <summary>Field names for the same order, for docs and logs.</summary>
    public static readonly IReadOnlyList<string> FieldNames =
        ["url", "acodec", "ext", "duration", "title", "protocol"];

    /// <summary>Parse yt-dlp's --print output. Returns null when the output is empty or has no
    /// usable URL. Accepts the 5-field form (url, acodec, ext, duration, title) and the 6-field
    /// form that also prints protocol; a title with embedded newlines is the remainder of the
    /// text and is collapsed back onto one line.</summary>
    public static TwitchResolved? Parse(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;

        // Split on '\n' and trim the '\r' of a CRLF pair from each line; drop trailing blanks.
        var raw = output!.Split('\n');
        var lines = new List<string>(raw.Length);
        foreach (var line in raw)
            lines.Add(line.TrimEnd('\r'));
        while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1]))
            lines.RemoveAt(lines.Count - 1);
        if (lines.Count < 5) return null;

        var url = Clean(lines[0] ?? string.Empty);
        if (url is null) return null;

        var acodec = Clean(lines[1] ?? string.Empty);
        var ext = Clean(lines[2] ?? string.Empty);
        var duration = ParseDuration(lines[3]);
        // The 5-field form is the primary contract (url, acodec, ext, duration, title). The
        // optional 6th field (protocol) is only read when the line count is exactly 6 AND the
        // sixth line is a yt-dlp protocol token; otherwise the 6th line is a multi-line title
        // continuation and the title swallows the remainder (so a title containing a newline
        // does not get mistaken for a protocol).
        var hasProtocol = lines.Count == 6 && IsProtocolToken(lines[5]);
        var titleEnd = hasProtocol ? 5 : lines.Count;
        var title = JoinTitle(lines, 4, titleEnd);
        var protocol = hasProtocol ? Clean(lines[5] ?? string.Empty) ?? string.Empty : null;

        return new TwitchResolved(url, acodec, ext, duration, title, protocol);
    }

    /// <summary>The yt-dlp "protocol" values Twitch resolvers report: https (clips), the m3u8
    /// family (live + VOD HLS). Used only to disambiguate a 6th line as protocol vs a
    /// multi-line title.</summary>
    public static bool IsProtocolToken(string? line)
    {
        var token = Clean(line ?? string.Empty);
        if (token is not { } value) return false;
        return value.Equals("https", StringComparison.OrdinalIgnoreCase)
            || value.Equals("http", StringComparison.OrdinalIgnoreCase)
            || value.Equals("rtmp", StringComparison.OrdinalIgnoreCase)
            || value.Equals("rtmpe", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("m3u8", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("http_dash", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The title is field index 4 (to <paramref name="end"/> exclusive): yt-dlp prints
    /// a field's embedded newlines verbatim, so a multi-line title is the remaining lines
    /// collapsed back onto one line.</summary>
    private static string JoinTitle(List<string> lines, int start, int end)
    {
        var parts = new List<string>();
        for (var i = start; i < end; i++)
        {
            var line = lines[i].Trim();
            if (line.Length > 0) parts.Add(line);
        }
        return string.Join(" ", parts).Trim();
    }

    /// <summary>One --print field: "NA", empty, or whitespace → null; otherwise the trimmed
    /// value.</summary>
    private static string? Clean(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.Length == 0) return null;
        if (string.Equals(trimmed, NotAvailable, StringComparison.OrdinalIgnoreCase)) return null;
        return trimmed;
    }

    private static double? ParseDuration(string? line)
    {
        var clean = Clean(line ?? string.Empty);
        if (clean is null) return null;
        if (!double.TryParse(clean, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var value))
            return null;
        if (double.IsNaN(value) || double.IsInfinity(value) || value < 0) return null;
        return value;
    }
}
