using System.Numerics;
using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// The notifications panel header's SETTINGS cog button (Security/NotifyCog): its geometry
/// (a small square immediately left of the profile-picture bubble, vertically centred on it),
/// its hit test, and the routing (Target.Cog — swallowed like the panel, does not dismiss it;
/// the bar closes the panel and asks the shell to open the full Settings screen).
/// </summary>
public class NotifyCogTests
{
    private const float Scale = 1f;

    // The real panel header geometry the bar draws: docked panel + avatar bubble.
    private static readonly Vector2 PanelMin = new(555f, 30f);
    private static readonly Vector2 PanelMax = new(760f, 520f);

    [Fact]
    public void Glyph_and_tooltip_are_the_atlas_safe_gear_and_Settings()
    {
        Assert.Equal("\u2699", NotifyCog.Glyph);
        Assert.Equal("Settings", NotifyCog.Tooltip);
    }

    [Fact]
    public void The_cog_sits_immediately_left_of_the_avatar_bubble_and_is_a_square()
    {
        var (avMin, avMax) = ProfileAvatarCache.BubbleRect(PanelMin, PanelMax, Scale);
        var (min, max) = NotifyCog.Rect(avMin, avMax, textLineHeight: 18f, scale: Scale);
        // Square: text line height + padding on both sides.
        Assert.Equal(18f + 2f * NotifyCog.Pad, max.X - min.X, 3);
        Assert.Equal(max.X - min.X, max.Y - min.Y, 3);
        // Immediately left of the bubble, separated by the shared gap.
        Assert.Equal(avMin.X - NotifyCog.Gap, max.X, 3);
        // Vertically centred on the bubble.
        Assert.Equal((avMin.Y + avMax.Y) * 0.5f, (min.Y + max.Y) * 0.5f, 3);
        // Inside the panel, clear of the title.
        Assert.True(min.X > PanelMin.X + 12f);
        Assert.True(min.Y >= PanelMin.Y);
    }

    [Fact]
    public void The_cog_scales_with_the_panel()
    {
        var (avMin1, avMax1) = ProfileAvatarCache.BubbleRect(PanelMin, PanelMax, 1f);
        var (min1, max1) = NotifyCog.Rect(avMin1, avMax1, textLineHeight: 18f, scale: 1f);
        var (avMin2, avMax2) = ProfileAvatarCache.BubbleRect(PanelMin, PanelMax, 1.5f);
        var (min2, max2) = NotifyCog.Rect(avMin2, avMax2, textLineHeight: 27f, scale: 1.5f);
        Assert.Equal((18f + 2f * NotifyCog.Pad) * 1.5f, max2.X - min2.X, 3);
        Assert.Equal(max1.X - min1.X, (max2.X - min2.X) / 1.5f, 3);
        // The gap scales too.
        Assert.Equal(NotifyCog.Gap * 1.5f, avMin2.X - max2.X, 3);
    }

    [Fact]
    public void The_cog_never_overlaps_the_avatar_bubble_and_its_edges_count_as_hits()
    {
        var (avMin, avMax) = ProfileAvatarCache.BubbleRect(PanelMin, PanelMax, Scale);
        var (min, max) = NotifyCog.Rect(avMin, avMax, textLineHeight: 18f, scale: Scale);
        // Disjoint: the cog's right edge is strictly left of the bubble's left edge.
        Assert.True(max.X < avMin.X);
        Assert.True(NotifyCog.Hit(min, min, max));
        Assert.True(NotifyCog.Hit(max, min, max));
        Assert.True(NotifyCog.Hit(new Vector2(max.X, min.Y), min, max));
        Assert.True(NotifyCog.Hit(new Vector2(min.X, max.Y), min, max));
        // Off the edges: no hit.
        Assert.False(NotifyCog.Hit(new Vector2(min.X - 0.5f, min.Y + 1f), min, max));
        Assert.False(NotifyCog.Hit(new Vector2(max.X + 0.5f, min.Y + 1f), min, max));
        // The avatar bubble's centre is not a cog hit.
        Assert.False(NotifyCog.Hit((avMin + avMax) * 0.5f, min, max));
    }

    [Fact]
    public void Routing_returns_Cog_inside_the_button_and_Panel_elsewhere()
    {
        // Real panel geometry: the cog lands inside it, left of the avatar bubble.
        var (avMin, avMax) = ProfileAvatarCache.BubbleRect(PanelMin, PanelMax, Scale);
        var (cogMin, cogMax) = NotifyCog.Rect(avMin, avMax, textLineHeight: 18f, scale: Scale);
        var mid = (cogMin + cogMax) * 0.5f;

        NotifyPanelHit.Target ResolveAt(Vector2 p, bool hasCog)
            => NotifyPanelHit.Resolve(
                panelOpen: true, panelVisible: true, hasPanelRect: true,
                p, default, default, hasChip: false,
                PanelMin, PanelMax,
                hasToggleRect: false, toggleMin: default, toggleMax: default,
                hasAvatarRect: true, avMin, avMax,
                rowMins: null, rowMaxs: null,
                hasShapeToggleRect: false, shapeToggleMin: default, shapeToggleMax: default,
                hasCogRect: hasCog, cogMin, cogMax);

        var cog = ResolveAt(mid, hasCog: true);
        Assert.Equal(NotifyPanelHit.Target.Cog, cog);
        Assert.True(NotifyPanelHit.SwallowsClick(cog));   // the app underneath must not react
        Assert.False(NotifyPanelHit.DismissesPanel(cog)); // …the bar closes the panel itself

        // The avatar bubble keeps its own target.
        Assert.Equal(NotifyPanelHit.Target.Avatar, ResolveAt((avMin + avMax) * 0.5f, hasCog: true));

        // Without the rect published (panel drawn without the button): a plain panel click.
        Assert.Equal(NotifyPanelHit.Target.Panel, ResolveAt(mid, hasCog: false));

        // Inside the panel but off the button: plain panel (dismisses).
        Assert.Equal(NotifyPanelHit.Target.Panel, ResolveAt(new Vector2(600f, 300f), hasCog: true));
    }

    [Fact]
    public void The_routing_composes_through_the_header_route_to_Cog()
    {
        var (avMin, avMax) = ProfileAvatarCache.BubbleRect(PanelMin, PanelMax, Scale);
        var (cogMin, cogMax) = NotifyCog.Rect(avMin, avMax, textLineHeight: 18f, scale: Scale);
        var target = HeaderClickRouting.Resolve(
            panelOpen: true, panelVisible: true, hasPanelRect: true,
            (cogMin + cogMax) * 0.5f, default, default, hasChip: false,
            PanelMin, PanelMax,
            slots: Array.Empty<AppHeader.Slot>(), visibleCount: 0,
            hasToggleRect: false, toggleMin: default, toggleMax: default,
            hasAvatarRect: true, avMin, avMax,
            rowMins: null, rowMaxs: null,
            hasCogRect: true, cogMin, cogMax);
        Assert.Equal(HeaderClickRouting.Target.Cog, target);
        Assert.True(HeaderClickRouting.SwallowsClick(target));
        Assert.False(HeaderClickRouting.DismissesPanel(target));
    }
}
