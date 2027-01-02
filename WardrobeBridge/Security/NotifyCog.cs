using System.Numerics;

namespace WardrobeBridge.Security;

/// <summary>
/// Pure geometry for the notifications panel's SETTINGS cog button — the small square button
/// in the panel's header, immediately LEFT of the profile-picture bubble, that opens the
/// tablet's full Settings screen and closes the panel.
///
/// The panel is a draw-list overlay with no ImGui window, so (like the avatar bubble, the
/// Alerts switch and the shape tabs) the bar owns its click and this file is where the draw and
/// the hit test agree on the rect. The button is a square in the header family: side =
/// <c>textHeight + 2 * pad</c> (roughly the avatar bubble's diameter when the text line is
/// ~18px at the design scale), vertically centred on the avatar bubble so the top-right header
/// row reads [cog] [avatar].
///
/// No ImGui, no Dalamud, no colours — WardrobeBridge.Tests drives it directly.
/// </summary>
public static class NotifyCog
{
    /// <summary>The glyph drawn in the cog button: U+2699 GEAR. Inside the font atlas's merged
    /// 0x2600-0x27BF range, so it renders as a real cog rather than the missing-glyph "?" box
    /// (the same atlas-safe family as TabletClosePill.Glyph).</summary>
    public const string Glyph = "\u2699";

    /// <summary>The hover tooltip text.</summary>
    public const string Tooltip = "Settings";

    /// <summary>Inner padding around the glyph, in unscaled units: the button side is the
    /// header's text line height plus this padding on both sides.</summary>
    public const float Pad = 5f;

    /// <summary>Gap between the cog button and the avatar bubble it sits beside, in unscaled
    /// units (the same 6-unit gap the header pills use between each other).</summary>
    public const float Gap = 6f;

    /// <summary>
    /// Where the cog button sits: a square button immediately LEFT of the avatar bubble
    /// (<paramref name="avatarMin"/> / <paramref name="avatarMax"/> — the bubble's
    /// <see cref="ProfileAvatarCache.BubbleRect"/> square), vertically centred on it. The side
    /// is <paramref name="textLineHeight"/> (measured at draw scale) plus <see cref="Pad"/> on
    /// both sides — roughly the avatar's diameter, so the header row reads as one family.
    /// </summary>
    public static (Vector2 Min, Vector2 Max) Rect(Vector2 avatarMin, Vector2 avatarMax,
        float textLineHeight, float scale)
    {
        var pad = Pad * scale;
        var side = MathF.Max(8f * scale, textLineHeight + pad * 2f);
        var avatarMidY = (avatarMin.Y + avatarMax.Y) * 0.5f;
        var max = new Vector2(avatarMin.X - Gap * scale, avatarMidY + side * 0.5f);
        var min = new Vector2(max.X - side, avatarMidY - side * 0.5f);
        return (min, max);
    }

    /// <summary>True when <paramref name="point"/> lies inside the cog's rect (inclusive
    /// edges — the same rule as <see cref="NotifyPanelHit.InRect"/>).</summary>
    public static bool Hit(Vector2 point, Vector2 min, Vector2 max)
        => NotifyPanelHit.InRect(point, min, max);
}
