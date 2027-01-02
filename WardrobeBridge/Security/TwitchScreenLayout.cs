namespace WardrobeBridge.Security;

/// <summary>A rectangle in screen space (the same float pairs ImGui draws with).</summary>
public readonly record struct TwitchRect(float X, float Y, float W, float H)
{
    public float Right => X + W;
    public float Bottom => Y + H;

    /// <summary>True when the point is inside the rect (inclusive edges).</summary>
    public bool Contains(float px, float py)
        => px >= X && px <= Right && py >= Y && py <= Bottom;

    /// <summary>Clamp a point into the rect (used to keep a dragged release on a pill).</summary>
    public (float X, float Y) Clamp(float px, float py)
        => (Math.Clamp(px, X, Right), Math.Clamp(py, Y, Bottom));
}

/// <summary>
/// Pure geometry for the Overture TWITCH screen: from the app content rect it derives the
/// video card (top-right corner, 16:9, about a quarter of the window's AREA), the volume strip
/// under the video, the support pill row under the volume, and the chat column in the remaining
/// space (left of the video, squished to whatever the card leaves). No ImGui, no IO —
/// WardrobeBridge.Tests pins the numbers so the view only draws these rects.
///
/// The approved shape: the video card fills the top-right corner up to about a quarter of the
/// window (half the free height, at most three fifths of the width, 16:9), BELOW the video =
/// volume slider, UNDERNEATH = the Subscribe + support link pills, and the chat column gets
/// the rest. Plus a "Subscriber-only" chip over the video when the stream restriction says so.
/// </summary>
public static class TwitchScreenLayout
{
    /// <summary>How much of the free height (content height minus the volume strip, pill row
    /// and gaps) the video card takes: about half, so the card covers roughly a quarter of
    /// the window's area and the chat is visibly squished.</summary>
    public const float VideoHeightShare = 0.55f;

    /// <summary>The video card's width never exceeds this fraction of the content width, so on
    /// a short, wide window the card cannot starve the chat entirely.</summary>
    public const float VideoMaxWidthShare = 0.6f;

    /// <summary>The gap between the chat column and the right column, and between stacked right
    /// column elements (in unscaled units; the caller scales).</summary>
    public const float GapUnits = 10f;

    /// <summary>The video card's maximum width as a fraction of the right column (it is capped
    /// so a wide tablet does not produce a giant card; the 16:9 height follows the width).</summary>
    public const float VideoMaxWidthFraction = 1f;

    /// <summary>The volume strip's height and the pill row's height in unscaled units.</summary>
    public const float VolumeStripUnits = 22f;
    public const float PillRowUnits = 26f;

    /// <summary>The pill row's horizontal gap and the pill's max width in unscaled units.</summary>
    public const float PillGapUnits = 8f;
    public const float PillMaxWidthUnits = 120f;

    /// <summary>The computed layout for one content rect.</summary>
    public readonly record struct Layout(
        TwitchRect Content,
        TwitchRect Chat,
        TwitchRect Video,
        TwitchRect Volume,
        TwitchRect Pills,
        TwitchRect Chip,
        bool IsStacked)
    {
        /// <summary>True when the right column is too narrow to hold a usable video card: the
        /// view then stacks video-above-chat (narrow/phone shape) instead of side-by-side.</summary>
        public bool Stacked => IsStacked;
    }

    /// <summary>Compute the layout for a content rect at <paramref name="scale"/>. A narrow
    /// content (<c>contentW &lt; 480*scale</c>) stacks: the video card on top at full width
    /// (16:9), volume + pills under it, then the chat column below.</summary>
    public static Layout Compute(TwitchRect content, float scale)
    {
        var s = MathF.Max(0.01f, scale);
        var gap = GapUnits * s;
        var w = MathF.Max(0f, content.W);
        var h = MathF.Max(0f, content.H);

        if (w < 480f * s)
            return StackedLayout(content, w, h, gap, s);

        // The video card: a corner quarter driven by height — about half the free height
        // (content minus the volume strip, pill row and gaps), 16:9, capped at 60% of the
        // content width so a short wide window cannot starve the chat. It sits flush in the
        // top-right corner of the content rect.
        var reserved = VolumeStripUnits * s + PillRowUnits * s + gap * 2f;
        var freeH = MathF.Max(0f, h - reserved);
        var videoH = MathF.Min(freeH * VideoHeightShare, h);
        var videoW = MathF.Min(videoH * 16f / 9f, w * VideoMaxWidthShare);
        videoH = videoW * 9f / 16f;
        var rightX = MathF.Max(content.X, content.Right - videoW);
        var video = new TwitchRect(rightX, content.Y, videoW, videoH);

        var volume = new TwitchRect(rightX, video.Bottom + gap, videoW, VolumeStripUnits * s);
        var pills = new TwitchRect(rightX, volume.Bottom + gap, videoW, PillRowUnits * s);
        var chatRight = MathF.Max(content.X, rightX - gap);
        var chatW = MathF.Max(0f, chatRight - content.X);
        var chat = new TwitchRect(content.X, content.Y, chatW, h);

        // The chip sits over the video's top-left corner, sized by the caller's text; the layout
        // gives its anchor rect (the view shrinks it to the measured text).
        var chip = new TwitchRect(video.X + 6f * s, video.Y + 6f * s, 0f, 0f);

        return new Layout(content, chat, video, volume, pills, chip, false);
    }

    private static Layout StackedLayout(TwitchRect content, float w, float h, float gap, float s)
    {
        var videoW = w;
        var videoH = videoW * 9f / 16f;
        var video = new TwitchRect(content.X, content.Y, videoW, videoH);
        var volume = new TwitchRect(content.X, video.Bottom + gap, w, VolumeStripUnits * s);
        var pills = new TwitchRect(content.X, volume.Bottom + gap, w, PillRowUnits * s);
        var chatTop = pills.Bottom + gap;
        var chat = new TwitchRect(content.X, chatTop, w, MathF.Max(0f, content.Bottom - chatTop));
        var chip = new TwitchRect(video.X + 6f * s, video.Y + 6f * s, 0f, 0f);
        return new Layout(content, chat, video, volume, pills, chip, true);
    }

    /// <summary>Layout of the pills in a row: pill widths are the measured label + padding,
    /// capped, wrapping is NOT done (one row, clipped by the rect — the view shows as many as
    /// fit and drops the rest). Returns the pill rects in order.</summary>
    public static IReadOnlyList<TwitchRect> PillRects(TwitchRect row, IReadOnlyList<float> measuredLabelWidths, float scale)
    {
        var s = MathF.Max(0.01f, scale);
        var gap = PillGapUnits * s;
        var pad = 12f * s;
        var maxW = PillMaxWidthUnits * s;
        var result = new List<TwitchRect>(measuredLabelWidths.Count);
        var x = row.X;
        for (var i = 0; i < measuredLabelWidths.Count; i++)
        {
            var labelW = MathF.Max(0f, measuredLabelWidths[i]);
            var pillW = MathF.Min(maxW, labelW + pad * 2f);
            if (x + pillW > row.Right + 0.5f) break;
            result.Add(new TwitchRect(x, row.Y, pillW, row.H));
            x += pillW + gap;
        }
        return result;
    }

    /// <summary>Clamp the volume readout for the strip: 0..1, NaN → 0.</summary>
    public static float Volume01(float volume)
        => float.IsNaN(volume) ? 0f : Math.Clamp(volume, 0f, 1f);

    /// <summary>Hit-test a click against the pill rects: the first rect containing the point,
    /// or -1.</summary>
    public static int PillHit(IReadOnlyList<TwitchRect> pills, float px, float py)
    {
        for (var i = 0; i < pills.Count; i++)
        {
            if (pills[i].Contains(px, py)) return i;
        }
        return -1;
    }
}
