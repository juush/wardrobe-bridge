using System.Numerics;
using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// The minimised mini-phone device: its phone proportions and the click-vs-drag rule that turns
/// a clean click into "restore the tablet" and a moved press into a drag. Pure numbers so a
/// regression (pill-shaped, threshold regressed to zero so drags restore) fails here.
/// </summary>
public class MiniDeviceTests
{
    private const float Design = 1.3f;

    [Fact]
    public void Body_is_phone_portrait_proportions()
    {
        Assert.True(MiniDevice.Height > MiniDevice.Width);
        var ratio = MiniDevice.Height / MiniDevice.Width;
        Assert.InRange(ratio, 1.5f, 2.0f);
    }

    [Fact]
    public void Screen_insets_the_body_by_the_bezel_on_each_side()
    {
        var body = new Vector2(MiniDevice.Width, MiniDevice.Height);
        var screen = MiniDevice.ScreenSize(body);
        Assert.Equal(MiniDevice.Width - MiniDevice.Bezel * 2f, screen.X, 3);
        Assert.Equal(MiniDevice.Height - MiniDevice.Bezel * 2f, screen.Y, 3);
    }

    [Fact]
    public void Screen_radius_fits_inside_the_body_radius()
    {
        Assert.True(MiniDevice.ScreenRadius > 0f);
        Assert.True(MiniDevice.ScreenRadius < MiniDevice.Radius);
    }

    [Fact]
    public void Scaled_size_at_the_design_scale_matches_the_brief()
    {
        Assert.Equal(72f * Design, MiniDevice.Width * Design, 3);
        Assert.Equal(124f * Design, MiniDevice.Height * Design, 3);
        Assert.Equal(4f * Design, MiniDevice.DragThreshold * Design, 3);
    }

    [Fact]
    public void Under_the_threshold_is_a_click()
    {
        var threshold = MiniDevice.DragThreshold * Design;
        Assert.False(MiniDevice.IsDrag(0f, threshold));
        Assert.False(MiniDevice.IsDrag(threshold - 0.01f, threshold));
    }

    [Fact]
    public void At_or_over_the_threshold_is_a_drag()
    {
        var threshold = MiniDevice.DragThreshold * Design;
        Assert.True(MiniDevice.IsDrag(threshold, threshold));
        Assert.True(MiniDevice.IsDrag(threshold + 10f, threshold));
    }

    [Fact]
    public void Tablet_mini_is_landscape_and_derived_from_the_same_fraction_as_the_phone_mini()
    {
        // The mini tablet keeps the same scale-down fraction the mini phone applies to the
        // phone body (72/342 wide, 124/612 tall), so both minis read as the same class of object.
        var tablet = MiniDevice.Size(DeviceShapeKind.Tablet);
        Assert.True(tablet.X > tablet.Y, "tablet mini must be landscape");
        Assert.InRange(tablet.X / DeviceLayout.TabletBase.X, 0.18f, 0.25f);
        Assert.InRange(tablet.Y / DeviceLayout.TabletBase.Y, 0.18f, 0.25f);
        // Close to the phone mini's fractions so the two shapes feel consistent.
        Assert.InRange(tablet.X / DeviceLayout.TabletBase.X / (MiniDevice.Width / DeviceLayout.PhoneBase.X), 0.9f, 1.1f);
        Assert.InRange(tablet.Y / DeviceLayout.TabletBase.Y / (MiniDevice.Height / DeviceLayout.PhoneBase.Y), 0.9f, 1.1f);
    }

    [Fact]
    public void Mini_geometry_resolves_per_shape()
    {
        // Phone mini unchanged: portrait 72×124 with the legacy constants.
        Assert.Equal(new Vector2(MiniDevice.Width, MiniDevice.Height), MiniDevice.Size(DeviceShapeKind.Phone));
        Assert.Equal(MiniDevice.Radius, MiniDevice.RadiusFor(DeviceShapeKind.Phone), 3);
        Assert.Equal(MiniDevice.Bezel, MiniDevice.BezelFor(DeviceShapeKind.Phone), 3);
        Assert.Equal(MiniDevice.ScreenRadius, MiniDevice.ScreenRadiusFor(DeviceShapeKind.Phone), 3);
        // Tablet mini: landscape body, own radius, shared 3-unit bezel.
        var tablet = MiniDevice.Size(DeviceShapeKind.Tablet);
        Assert.True(tablet.X > tablet.Y);
        Assert.Equal(9f, MiniDevice.RadiusFor(DeviceShapeKind.Tablet), 3);
        Assert.Equal(MiniDevice.Bezel, MiniDevice.BezelFor(DeviceShapeKind.Tablet), 3);
        Assert.Equal(MiniDevice.RadiusFor(DeviceShapeKind.Tablet) - MiniDevice.Bezel, MiniDevice.ScreenRadiusFor(DeviceShapeKind.Tablet), 3);
    }

    [Fact]
    public void Screen_radius_fits_inside_the_body_radius_per_shape()
    {
        foreach (var shape in new[] { DeviceShapeKind.Tablet, DeviceShapeKind.Phone })
        {
            Assert.True(MiniDevice.ScreenRadiusFor(shape) > 0f);
            Assert.True(MiniDevice.ScreenRadiusFor(shape) < MiniDevice.RadiusFor(shape));
            var body = MiniDevice.Size(shape);
            var screen = MiniDevice.ScreenSize(shape);
            Assert.Equal(body.X - MiniDevice.BezelFor(shape) * 2f, screen.X, 3);
            Assert.Equal(body.Y - MiniDevice.BezelFor(shape) * 2f, screen.Y, 3);
        }
    }

    [Fact]
    public void Clock_matches_the_status_bar_12_24_hour_formats()
    {
        var now = new System.DateTime(2026, 12, 31, 13, 45, 0);
        Assert.Equal("13:45", MiniDevice.FormatClock(now, use24Hour: true));
        Assert.Equal("1:45 PM", MiniDevice.FormatClock(now, use24Hour: false));
    }
}
