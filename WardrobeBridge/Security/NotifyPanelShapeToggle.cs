using System.Numerics;

namespace WardrobeBridge.Security;

/// <summary>
/// Pure rules for the notifications panel's device-shape pill tabs ([Tablet | Phone]) — the
/// same segmented-tab family as the desktop app's feed filters, drawn as a compact pill pair
/// right-aligned in the panel header. Clicking a pill switches the tablet's device shape
/// (Configuration.Shape via the shell); the panel itself never moves — only the shell reacts.
///
/// Like the Alerts switch (NotifyPanelHit.Target.Toggle), a pill click is swallowed so nothing
/// underneath reacts, and the panel stays open. Geometry + label + hit test live here so the
/// bar and the tests agree without game assemblies.
/// </summary>
public static class NotifyPanelShapeToggle
{
    /// <summary>The two tabs, drawn and hit-tested in this order (left to right).</summary>
    public static readonly IReadOnlyList<string> Tabs = ["Tablet", "Phone"];

    /// <summary>The pure shape kind a tab index selects (mirrors DeviceShapeKind's order).</summary>
    public static DeviceShapeKind ShapeOf(int tabIndex)
        => tabIndex == 1 ? DeviceShapeKind.Phone : DeviceShapeKind.Tablet;

    /// <summary>The tab index for a shape kind (inverse of <see cref="ShapeOf"/>).</summary>
    public static int TabIndex(DeviceShapeKind shape) => shape == DeviceShapeKind.Phone ? 1 : 0;

    /// <summary>Pill height (scaled at the call site) — a touch shorter than the Alerts pill
    /// because the tabs sit inside a row capsule.</summary>
    public const float PillHeight = 14f;

    /// <summary>Horizontal padding inside each pill.</summary>
    public const float PillPadX = 8f;

    /// <summary>Gap between the two pills.</summary>
    public const float GapBetween = 6f;

    /// <summary>
    /// The tabs row's total size for the given label widths (from CalcTextSize at draw scale).
    /// Height = the row capsule (pill height + vertical padding).
    /// </summary>
    public static Vector2 RowSize(float labelW0, float labelW1, float scale)
    {
        var pillsW = labelW0 + 2f * PillPadX * scale + GapBetween * scale
                   + labelW1 + 2f * PillPadX * scale;
        return new Vector2(pillsW, (PillHeight + 6f) * scale);
    }

    /// <summary>
    /// Hit rect of tab <paramref name="index"/>: laid out right-to-left from
    /// <paramref name="rowMaxX"/> (the row is right-aligned in the header), pill width from the
    /// label width. Index 0 (Tablet) sits LEFT of index 1 (Phone) — tabs keep reading order.
    /// </summary>
    public static (Vector2 Min, Vector2 Max) TabRect(int index, Vector2 rowMin, Vector2 rowMax,
        float labelW0, float labelW1, float scale)
    {
        var pillH = PillHeight * scale;
        var y0 = rowMin.Y + (rowMax.Y - rowMin.Y - pillH) * 0.5f;
        var right = rowMax.X;
        // Walk right-to-left: tab 1 (Phone) is rightmost.
        var w1 = labelW1 + 2f * PillPadX * scale;
        var max1 = new Vector2(right, y0 + pillH);
        var min1 = new Vector2(right - w1, y0);
        if (index == 1)
            return (min1, max1);
        var w0 = labelW0 + 2f * PillPadX * scale;
        var max0 = new Vector2(min1.X - GapBetween * scale, y0 + pillH);
        var min0 = new Vector2(max0.X - w0, y0);
        return (min0, max0);
    }

    /// <summary>Index of the tab containing <paramref name="mouse"/>, or -1 (inclusive edges).</summary>
    public static int TabIndexAt(Vector2 mouse, Vector2 rowMin, Vector2 rowMax,
        float labelW0, float labelW1, float scale)
    {
        for (var i = 0; i < Tabs.Count; i++)
        {
            var (min, max) = TabRect(i, rowMin, rowMax, labelW0, labelW1, scale);
            if (NotifyPanelHit.InRect(mouse, min, max))
                return i;
        }
        return -1;
    }
}
