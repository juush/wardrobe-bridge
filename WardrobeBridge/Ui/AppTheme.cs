using System.Numerics;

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
}
