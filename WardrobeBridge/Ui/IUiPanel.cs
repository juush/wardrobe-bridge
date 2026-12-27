namespace WardrobeBridge.Ui;

/// <summary>
/// A self-contained window or widget the plugin can draw. Panels are independent: each owns its
/// ImGui.Begin/End and its own state. Implement this and register with <see cref="UiHost.Add"/> to
/// add UI without touching the plugin entry point.
/// </summary>
public interface IUiPanel
{
    /// <summary>Stable identifier, used for logging and de-duplication.</summary>
    string Id { get; }

    /// <summary>Draw the panel. Called on Dalamud's draw thread only.</summary>
    void Draw();
}
