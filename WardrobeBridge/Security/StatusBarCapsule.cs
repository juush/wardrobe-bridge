using System.Numerics;

namespace WardrobeBridge.Security;

/// <summary>
/// Pure geometry for the status bar's SEGMENTED CONTROL — the home-screen capsule that joins the
/// close (✖) and minimise (➖) controls into ONE rounded container with a shared 1px divider.
///
/// The capsule replaces the two old pills (a standalone ✖ square pill left of a ➖ centre pill,
/// separated by a gap): it is anchored so the RIGHT segment occupies the centre pill's exact
/// rect (<c>[miniMin, miniMax]</c>), so the centre label, its ink centring, and the app-header
/// flow (which lays out from those same edges) do not move. The LEFT segment is a square with
/// side = the bar's pill height, sharing the right segment's left edge — the two segments abut
/// with no gap and the divider line is drawn at the shared edge.
///
/// HOME-ONLY LEFT SEGMENT (user directive, carried over from the close pill): while an app is
/// open the left segment disappears and only the right segment (the app name, click = close
/// app) is drawn — exactly the old close-pill rule. The helper exposes <see cref="HasLeft"/>
/// so the draw site's branch is a pure predicate.
///
/// This file is PURE (no ImGui, no Dalamud, no colours) so the geometry is unit-testable; the
/// draw site passes the centre pill's rect in and reads the segment rects out.
/// </summary>
public static class StatusBarCapsule
{
    /// <summary>Which segment a point hits: <see cref="Segment.Left"/> (✖, close tablet window),
    /// <see cref="Segment.Right"/> (➖ minimise / app name, close app), or none (outside).</summary>
    public enum Segment { None = 0, Left, Right }

    /// <summary>
    /// The capsule layout for one frame. <paramref name="centreMin"/>/<paramref name="centreMax"/>
    /// are the centre pill's rect (the right segment's rect BY DEFINITION); the left square's
    /// side equals the centre pill's height, so the whole capsule's height is unchanged.
    /// </summary>
    public readonly record struct Layout(Vector2 CentreMin, Vector2 CentreMax)
    {
        /// <summary>The capsule's height (both segments share it — the centre pill's height).</summary>
        public float Height => CentreMax.Y - CentreMin.Y;

        /// <summary>The left (✖) segment: a square, side = height, RIGHT edge shared with the
        /// centre pill's left edge (flush join — segmented controls have no gap). Spans the full
        /// capsule height.</summary>
        public Vector2 LeftMin => new(CentreMin.X - Height, CentreMin.Y);
        public Vector2 LeftMax => new(CentreMin.X, CentreMax.Y);

        /// <summary>The right (➖/app-name) segment: the centre pill's own rect, unchanged.</summary>
        public Vector2 RightMin => CentreMin;
        public Vector2 RightMax => CentreMax;

        /// <summary>The whole capsule: from the left square's left edge to the centre pill's
        /// right edge.</summary>
        public Vector2 CapsuleMin => LeftMin;
        public Vector2 CapsuleMax => CentreMax;

        /// <summary>The shared edge: the divider is a thin vertical line ON the segments' joint
        /// (x = CentreMin.X), inset vertically by a small margin so it does not touch the rounded
        /// ends. The capsule's radius is Height/2 (half-height rounding), so a radius-sized inset
        /// would leave no line at all; a fixed quarter-height inset keeps it clear of the curves.</summary>
        public float DividerX => CentreMin.X;
        public Vector2 DividerMin => new(DividerX, CentreMin.Y + Height * 0.25f);
        public Vector2 DividerMax => new(DividerX + 1f, CentreMax.Y - Height * 0.25f);

        /// <summary>Corner radius: the same half-height rounding the old pills used.</summary>
        public float Radius => Height * 0.5f;
    }

    /// <summary>
    /// Whether the left (✖) segment exists this frame — the close control is HOME-ONLY (while
    /// an app is open the capsule is the app-name pill alone, as before).
    /// </summary>
    public static bool HasLeft(bool hasApp) => !hasApp;

    /// <summary>
    /// Which segment contains <paramref name="point"/>. Half-open on the shared edge: a point ON
    /// the divider (x == the left segment's right edge) belongs to the RIGHT segment, so the two
    /// hit zones are disjoint and cover the capsule with no dead pixel. Vertical bounds are
    /// inclusive. Points outside both segments return <see cref="Segment.None"/>.
    /// </summary>
    public static Segment HitSegment(in Layout layout, Vector2 point)
    {
        // Right segment: the centre rect, inclusive all around.
        if (point.X >= layout.CentreMin.X && point.X <= layout.CentreMax.X
            && point.Y >= layout.CentreMin.Y && point.Y <= layout.CentreMax.Y)
            return Segment.Right;
        // Left segment: the square left of the divider, right edge EXCLUSIVE so a divider click
        // falls to the right segment (disjoint union, one pixel one action).
        if (point.X >= layout.LeftMin.X && point.X < layout.CentreMin.X
            && point.Y >= layout.CentreMin.Y && point.Y <= layout.CentreMax.Y)
            return Segment.Left;
        return Segment.None;
    }

    /// <summary>
    /// The text draw origin that ink-centres a glyph inside ONE segment (not the capsule): the
    /// same rule the individual pills used, applied per segment. Passes the scaled ink box
    /// through to <see cref="PillInk.Origin"/>, which falls back to <paramref name="fallback"/>
    /// when the box is degenerate — the draw site's existing line-box centring.
    /// </summary>
    public static Vector2 GlyphOrigin(in Layout layout, Segment segment, PillInk.GlyphBox ink, Vector2 fallback)
        => segment switch
        {
            Segment.Left => PillInk.Origin(layout.LeftMin, layout.LeftMax, ink, fallback),
            Segment.Right => PillInk.Origin(layout.RightMin, layout.RightMax, ink, fallback),
            _ => fallback,
        };
}
