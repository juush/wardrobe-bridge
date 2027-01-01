using System.Numerics;
using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// The notifications panel's device-shape pill tabs ([Tablet | Phone]):
/// Security/NotifyPanelShapeToggle (label order, shape mapping, row/tab geometry, hit test)
/// and the NotifyPanelHit routing addition (Target.ShapeToggle — swallowed, panel stays open).
/// </summary>
public class NotifyPanelShapeToggleTests
{
    private const float Scale = 1f;

    private static (Vector2 Min, Vector2 Max) Row => (new(100f, 50f), new(240f, 64f));

    [Fact]
    public void Tabs_are_Tablet_then_Phone()
    {
        Assert.Equal(2, NotifyPanelShapeToggle.Tabs.Count);
        Assert.Equal("Tablet", NotifyPanelShapeToggle.Tabs[0]);
        Assert.Equal("Phone", NotifyPanelShapeToggle.Tabs[1]);
    }

    [Fact]
    public void Shape_mapping_round_trips()
    {
        Assert.Equal(DeviceShapeKind.Tablet, NotifyPanelShapeToggle.ShapeOf(0));
        Assert.Equal(DeviceShapeKind.Phone, NotifyPanelShapeToggle.ShapeOf(1));
        Assert.Equal(0, NotifyPanelShapeToggle.TabIndex(DeviceShapeKind.Tablet));
        Assert.Equal(1, NotifyPanelShapeToggle.TabIndex(DeviceShapeKind.Phone));
        // Out-of-range tab falls back to Tablet, like DeviceLayout.Of's unknown-shape rule.
        Assert.Equal(DeviceShapeKind.Tablet, NotifyPanelShapeToggle.ShapeOf(7));
    }

    [Fact]
    public void Tab_rects_do_not_overlap_and_fill_the_row_width()
    {
        var (min0, max0) = NotifyPanelShapeToggle.TabRect(0, Row.Min, Row.Max, 30f, 26f, Scale);
        var (min1, max1) = NotifyPanelShapeToggle.TabRect(1, Row.Min, Row.Max, 30f, 26f, Scale);
        // Tablet (index 0) sits LEFT of Phone (index 1).
        Assert.True(max0.X <= min1.X);
        // Right-aligned: Phone's right edge is the row's right edge.
        Assert.Equal(Row.Max.X, max1.X);
        // Together with the gap they span the row width RowSize computes.
        var span = (max0.X - min0.X) + (max1.X - min1.X);
        var expectedPills = 30f + 2 * NotifyPanelShapeToggle.PillPadX * Scale
                          + 26f + 2 * NotifyPanelShapeToggle.PillPadX * Scale;
        Assert.Equal(expectedPills, span, 3f);
        // The gap separates the pills: max0 + gap == min1.
        Assert.Equal(min1.X, max0.X + NotifyPanelShapeToggle.GapBetween * Scale, 3f);
        // RowSize's width equals pills + gap; the right-aligned row fits exactly.
        var rowW = NotifyPanelShapeToggle.RowSize(30f, 26f, Scale).X;
        Assert.Equal(expectedPills + NotifyPanelShapeToggle.GapBetween * Scale, rowW, 3f);
        Assert.Equal(Row.Max.X - rowW, min0.X, 3f);
        // Vertical: centred in the row, same for both.
        Assert.Equal(min0.Y, min1.Y);
        Assert.True(min0.Y >= Row.Min.Y && max0.Y <= Row.Max.Y);
    }

    [Fact]
    public void Hit_test_names_the_right_tab_and_misses_outside()
    {
        var (min0, max0) = NotifyPanelShapeToggle.TabRect(0, Row.Min, Row.Max, 30f, 26f, Scale);
        var (min1, max1) = NotifyPanelShapeToggle.TabRect(1, Row.Min, Row.Max, 30f, 26f, Scale);
        Assert.Equal(0, NotifyPanelShapeToggle.TabIndexAt(new((min0.X + max0.X) * 0.5f, (min0.Y + max0.Y) * 0.5f), Row.Min, Row.Max, 30f, 26f, Scale));
        Assert.Equal(1, NotifyPanelShapeToggle.TabIndexAt(new((min1.X + max1.X) * 0.5f, (min1.Y + max1.Y) * 0.5f), Row.Min, Row.Max, 30f, 26f, Scale));
        // Left of both pills, inside the row's own span: no tab.
        Assert.Equal(-1, NotifyPanelShapeToggle.TabIndexAt(new(Row.Min.X + 1f, Row.Min.Y + 4f), Row.Min, Row.Max, 30f, 26f, Scale));
    }

    [Fact]
    public void Routing_returns_ShapeToggle_inside_the_tabs_and_Panel_elsewhere()
    {
        Vector2 panelMin = new(100f, 0f), panelMax = new(300f, 400f);
        Vector2 chipMin = default, chipMax = default;
        var shapeRowMin = new Vector2(150f, 20f);
        var shapeRowMax = new Vector2(290f, 34f);
        (Vector2 t0min, Vector2 t0max) = NotifyPanelShapeToggle.TabRect(0, shapeRowMin, shapeRowMax, 30f, 26f, Scale);
        (Vector2 t1min, Vector2 t1max) = NotifyPanelShapeToggle.TabRect(1, shapeRowMin, shapeRowMax, 30f, 26f, Scale);

        static NotifyPanelHit.Target ResolveAt(Vector2 p, Vector2 sMin, Vector2 sMax, bool hasShape,
            Vector2 pMin, Vector2 pMax, Vector2 cMin, Vector2 cMax)
            => NotifyPanelHit.Resolve(
                panelOpen: true, panelVisible: true, hasPanelRect: true,
                p, cMin, cMax, hasChip: false,
                pMin, pMax,
                hasToggleRect: false, toggleMin: default, toggleMax: default,
                hasAvatarRect: false, avatarMin: default, avatarMax: default,
                rowMins: null, rowMaxs: null,
                hasShape, sMin, sMax);

        var mid0 = ((t0min + t0max) * 0.5f);
        var mid1 = ((t1min + t1max) * 0.5f);
        Assert.Equal(NotifyPanelHit.Target.ShapeToggle, ResolveAt(mid0, shapeRowMin, shapeRowMax, true, panelMin, panelMax, chipMin, chipMax));
        Assert.Equal(NotifyPanelHit.Target.ShapeToggle, ResolveAt(mid1, shapeRowMin, shapeRowMax, true, panelMin, panelMax, chipMin, chipMax));
        // Without the rect published (panel drawn without the row), a click there is a plain panel click.
        Assert.Equal(NotifyPanelHit.Target.Panel, ResolveAt(mid0, shapeRowMin, shapeRowMax, false, panelMin, panelMax, chipMin, chipMax));
        // Inside the panel but off the tabs: plain panel (dismisses).
        Assert.Equal(NotifyPanelHit.Target.Panel, ResolveAt(new(120f, 300f), shapeRowMin, shapeRowMax, true, panelMin, panelMax, chipMin, chipMax));

        Assert.True(NotifyPanelHit.SwallowsClick(NotifyPanelHit.Target.ShapeToggle));
        Assert.False(NotifyPanelHit.DismissesPanel(NotifyPanelHit.Target.ShapeToggle));
    }
}
