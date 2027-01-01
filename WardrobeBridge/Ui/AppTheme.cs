using System.Numerics;
using System.Threading;

namespace WardrobeBridge.Ui;

/// <summary>
/// A colour palette for one app (or for the tablet shell). System apps (Home, Settings) use the
/// Wardrobe desktop app's palette; Penumbra has its own. TabletChrome reads the current one.
/// </summary>
internal sealed class AppTheme
{
    public required Vector4 Body { get; init; }
    public required Vector4 Bezel { get; init; }
    public required Vector4 Text { get; init; }
    public required Vector4 Muted { get; init; }
    public required Vector4 Accent { get; init; }
    public required Vector4 AccentDim { get; init; }
    public required Vector4 RowHover { get; init; }
    public required Vector4 Track { get; init; }
    public required Vector4 Surface { get; init; }

    /// <summary>
    /// The card treatment picked in the app's appearance settings ("elevated", "flat", "glass",
    /// "liquid"). Only the custom theme carries one; built-in palettes default to elevated.
    /// </summary>
    public string CardStyle { get; init; } = "elevated";

    /// <summary>True when cards should be drawn as the translucent/refractive glass panes.</summary>
    public bool IsGlass => CardStyle == "glass" || CardStyle == "liquid";

    /// <summary>The fully liquid variant (stronger blur, sheen and rim highlights).</summary>
    public bool IsLiquid => CardStyle == "liquid";

    /// <summary>The Wardrobe desktop app's palette (app/globals.css).</summary>
    public static AppTheme Wardrobe { get; } = new()
    {
        // background #1c2326, primary #283239, secondary #3e4d56, accent #3a7982, text #6ea2aa
        Body = new Vector4(0.110f, 0.137f, 0.149f, 0.98f),
        Bezel = new Vector4(0.086f, 0.110f, 0.122f, 1f),
        Text = new Vector4(0.431f, 0.635f, 0.667f, 1f),
        Muted = new Vector4(0.431f, 0.635f, 0.667f, 0.60f),
        Accent = new Vector4(0.227f, 0.475f, 0.510f, 1f),
        AccentDim = new Vector4(0.227f, 0.475f, 0.510f, 0.28f),
        RowHover = new Vector4(0.157f, 0.196f, 0.224f, 1f),
        Track = new Vector4(0.243f, 0.302f, 0.337f, 1f),
        Surface = new Vector4(0.157f, 0.196f, 0.224f, 1f),
    };

    /// <summary>Penumbra's own violet theme, used inside the Penumbra app.</summary>
    public static AppTheme Penumbra { get; } = new()
    {
        Body = new Vector4(0.110f, 0.098f, 0.157f, 0.98f),
        Bezel = new Vector4(0.078f, 0.071f, 0.110f, 1f),
        Text = new Vector4(0.773f, 0.729f, 0.929f, 1f),
        Muted = new Vector4(0.773f, 0.729f, 0.929f, 0.60f),
        Accent = new Vector4(0.545f, 0.361f, 0.965f, 1f),
        AccentDim = new Vector4(0.545f, 0.361f, 0.965f, 0.28f),
        RowHover = new Vector4(0.157f, 0.137f, 0.220f, 1f),
        Track = new Vector4(0.220f, 0.196f, 0.310f, 1f),
        Surface = new Vector4(0.157f, 0.137f, 0.220f, 1f),
    };

    /// <summary>AetherLens' warm purple/pink gradient feel, used inside the AetherLens feed app.</summary>
    public static AppTheme AetherLens { get; } = new()
    {
        Body = new Vector4(0.110f, 0.094f, 0.141f, 0.98f),
        Bezel = new Vector4(0.078f, 0.067f, 0.102f, 1f),
        Text = new Vector4(0.929f, 0.878f, 0.961f, 1f),
        Muted = new Vector4(0.929f, 0.878f, 0.961f, 0.60f),
        Accent = new Vector4(0.835f, 0.294f, 0.576f, 1f),
        AccentDim = new Vector4(0.835f, 0.294f, 0.576f, 0.28f),
        RowHover = new Vector4(0.180f, 0.137f, 0.220f, 1f),
        Track = new Vector4(0.243f, 0.188f, 0.298f, 1f),
        Surface = new Vector4(0.165f, 0.129f, 0.212f, 1f),
    };

    /// <summary>
    /// The custom theme pushed from the Wardrobe desktop app's Settings picker (null = use the
    /// built-in palettes above). When set it replaces every tablet screen's palette.
    ///
    /// Written from the HTTP bridge's thread pool (/notify tablet_theme) and read every frame on
    /// the draw thread: a plain auto-property let the draw thread observe the old palette for a
    /// frame after the write, so the tablet flickered between the old and the new colours for a
    /// frame while a theme push landed. Published through <see cref="Volatile"/> so the swap is
    /// visible to the next draw frame at once (the theme object itself is immutable).
    /// </summary>
    public static AppTheme? Custom
    {
        get => _custom;
        set => Volatile.Write(ref _custom, value);
    }

    private static AppTheme? _custom;

    /// <summary>
    /// Builds a tablet palette from the desktop app's derived theme colours (hex "#rrggbb"): the
    /// same role mapping the app uses — background = page base, primary = cards, secondary =
    /// borders/tracks, accent, text.
    /// </summary>
    public static AppTheme? FromHex(string? background, string? primary, string? secondary, string? accent, string? text, string? cardStyle = null)
    {
        if (!TryHex(background, out var bg) || !TryHex(primary, out var card) ||
            !TryHex(secondary, out var border) || !TryHex(accent, out var acc) || !TryHex(text, out var ink))
            return null;

        var bezel = new Vector4(bg.X * 0.78f, bg.Y * 0.78f, bg.Z * 0.78f, 1f);
        var hover = new Vector4(
            card.X * 0.5f + border.X * 0.5f,
            card.Y * 0.5f + border.Y * 0.5f,
            card.Z * 0.5f + border.Z * 0.5f,
            1f);

        return new AppTheme
        {
            Body = new Vector4(bg.X, bg.Y, bg.Z, 0.98f),
            Bezel = bezel,
            Text = new Vector4(ink.X, ink.Y, ink.Z, 1f),
            Muted = new Vector4(ink.X, ink.Y, ink.Z, 0.60f),
            Accent = new Vector4(acc.X, acc.Y, acc.Z, 1f),
            AccentDim = new Vector4(acc.X, acc.Y, acc.Z, 0.28f),
            RowHover = hover,
            Track = new Vector4(border.X, border.Y, border.Z, 1f),
            Surface = new Vector4(card.X, card.Y, card.Z, 1f),
            CardStyle = cardStyle is "glass" or "liquid" or "flat" or "elevated" ? cardStyle : "elevated",
        };
    }

    public static bool TryHex(string? value, out Vector4 color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(value)) return false;
        var hex = value.Trim().TrimStart('#');
        if (hex.Length == 3)
            hex = $"{hex[0]}{hex[0]}{hex[1]}{hex[1]}{hex[2]}{hex[2]}";
        if (hex.Length != 6) return false;
        if (!byte.TryParse(hex.AsSpan(0, 2), System.Globalization.NumberStyles.HexNumber, null, out var r) ||
            !byte.TryParse(hex.AsSpan(2, 2), System.Globalization.NumberStyles.HexNumber, null, out var g) ||
            !byte.TryParse(hex.AsSpan(4, 2), System.Globalization.NumberStyles.HexNumber, null, out var b))
            return false;
        color = new Vector4(r / 255f, g / 255f, b / 255f, 1f);
        return true;
    }
}
