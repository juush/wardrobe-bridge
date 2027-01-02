using System.Numerics;

namespace WardrobeBridge.Security;

/// <summary>
/// Pure model + geometry for a segmented control: a single rounded capsule container holding
/// N abutting segments (one per tab), a hairline divider between neighbours, and a highlight
/// on the selected segment. The status bar's close/minimize capsule is the two-segment
/// special case; this class generalises it for app screens (Overture's [Radio | Twitch] source
/// switch is the first client).
///
/// Geometry: the capsule spans the caller's content width (or a caller-chosen width); each
/// segment is an EQUAL share (total width / N) so labels centre predictably; dividers sit on
/// the joints, inset vertically by a quarter height (the same rule StatusBarCapsule uses for
/// its half-height-rounded capsule). The selected segment gets an inner highlight inset a
/// hair inside the capsule edge so the container outline stays crisp around it.
///
/// Hit testing: a point inside the capsule maps to segment floor((x - min) / segW), clamped
/// into range — every pixel belongs to exactly one segment. This file is PURE (no ImGui, no
/// Dalamud, no colours) so the geometry is unit-testable; the draw site supplies the tokens.
/// </summary>
public static class SegmentedControl
{
    /// <summary>Vertical inset of each divider from the capsule's top/bottom, as a fraction of
    /// the capsule height (quarter-height, matching the status bar capsule's rule).</summary>
    public const float DividerInset = 0.25f;

    /// <summary>Width of one divider (px at scale 1).</summary>
    public const float DividerWidth = 1f;

    /// <summary>How far the selected segment's highlight is inset from the capsule edge, as a
    /// fraction of the capsule height — keeps the container outline visible around it.</summary>
    public const float HighlightInset = 0.12f;

    /// <summary>
    /// The capsule layout: min/max of the whole control plus the per-segment rects. Height is
    /// the caller's choice (draw the labels at the screen's font and pick a comfortable pill
    /// height); segments are equal shares.
    /// </summary>
    public readonly record struct Layout(Vector2 Min, Vector2 Max, int Count)
    {
        public float Height => Max.Y - Min.Y;
        public float Width => Max.X - Min.X;
        public float SegmentWidth => Count <= 0 ? 0f : Width / Count;
        public float Radius => Height * 0.5f;

        /// <summary>Segment <paramref name="index"/>'s rect: equal share, contiguous.</summary>
        public (Vector2 Min, Vector2 Max) Segment(int index)
        {
            var i = Math.Clamp(index, 0, Math.Max(0, Count - 1));
            var x0 = Min.X + i * SegmentWidth;
            return (new Vector2(x0, Min.Y), new Vector2(x0 + SegmentWidth, Max.Y));
        }

        /// <summary>Which segment contains the point (None when outside the capsule). Every
        /// interior pixel maps to exactly one segment; the rightmost includes its right edge.</summary>
        public int Hit(Vector2 point)
        {
            if (Count <= 0 || point.X < Min.X || point.X > Max.X || point.Y < Min.Y || point.Y > Max.Y)
                return -1;
            var i = (int)((point.X - Min.X) / SegmentWidth);
            return Math.Clamp(i, 0, Count - 1);
        }

        /// <summary>Dividers between segments: one per joint (Count-1), each a thin rect on the
        /// joint, inset vertically by a quarter height.</summary>
        public (Vector2 Min, Vector2 Max) Divider(int jointIndex)
        {
            var j = Math.Clamp(jointIndex, 0, Math.Max(0, Count - 2));
            var x = Min.X + (j + 1) * SegmentWidth;
            var inset = Height * DividerInset;
            return (new Vector2(x, Min.Y + inset), new Vector2(x + DividerWidth, Max.Y - inset));
        }

        /// <summary>The selected segment's highlight rect: the segment shrunk by the highlight
        /// inset on top/bottom and by the divider on the inner joints (the capsule's rounded
        /// outer ends keep the highlight clear of the container edge when segment 0/N-1 is
        /// selected, via a horizontal inset on the outer side).</summary>
        public (Vector2 Min, Vector2 Max) Highlight(int selectedIndex)
        {
            var (min, max) = Segment(selectedIndex);
            var insetY = Height * HighlightInset;
            var insetOuter = selectedIndex == 0 || selectedIndex == Count - 1 ? Height * HighlightInset : 0f;
            var y0 = Min.Y + insetY;
            var y1 = Max.Y - insetY;
            var x0 = min.X + (selectedIndex == 0 ? insetOuter : DividerWidth);
            var x1 = max.X - (selectedIndex == Count - 1 ? insetOuter : DividerWidth);
            return (new Vector2(x0, y0), new Vector2(x1, y1));
        }
    }
}
