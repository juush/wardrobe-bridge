using Dalamud.Bindings.ImGui;

namespace WardrobeBridge.Ui;

/// <summary>
/// Host for optional UI panels. With no panels registered the host is a no-op, so the plugin runs
/// headless; adding a panel is all that is needed to bring up a window.
/// </summary>
public sealed class UiHost
{
    private readonly List<IUiPanel> _panels = new();

    public IReadOnlyList<IUiPanel> Panels => _panels;

    public void Add(IUiPanel panel)
    {
        if (_panels.Any(p => p.Id == panel.Id))
            return;
        _panels.Add(panel);
    }

    public bool Remove(IUiPanel panel) => _panels.Remove(panel);

    public void Draw()
    {
        if (_panels.Count == 0)
            return;

        foreach (var panel in _panels)
        {
            try
            {
                panel.Draw();
            }
            catch (Exception e)
            {
                Plugin.Log.Error(e, $"WardrobeBridge: panel '{panel.Id}' failed to draw");
            }
        }
    }
}
