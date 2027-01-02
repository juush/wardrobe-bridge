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

        // Frame-boundary guard: the ImGui style/font stacks are global (shared with every other
        // plugin and Dalamud window). Snapshot them on entry and, whatever a panel did — early
        // return, throw, a missed pop — restore the baseline at exit so bridge styling can never
        // bleed into the rest of the UI. Costs two counter reads per frame.
        var (baseColors, baseVars) = TabletChrome.StyleDepth();
        var baseFonts = TabletChrome.FontStackDepth();
        // Floating windows (chat popout, What's New, profile card, image preview) publish their
        // rects into this registry every frame; the tablet's drag hit-test consults it so a press
        // on a window covering the tablet never starts the tablet drag. Cleared before the panels
        // draw so stale rects can never accumulate.
        FloatingWindowRects.BeginFrame();
        try
        {
            foreach (var panel in _panels)
            {
                try
                {
                    panel.Draw();
                }
                catch (Exception e)
                {
                    Plugin.Log.Error(e, $"Atelier: panel '{panel.Id}' failed to draw");
                    // The failing panel may have left pushes behind: unwind them now so the next
                    // panel does not draw with (or record as baseline) a poisoned stack.
                    TabletChrome.RestoreStyleDepth(baseColors, baseVars, $"panel '{panel.Id}' (exception)");
                    var extraFonts = TabletChrome.FontStackDepth() - baseFonts;
                    for (var i = 0; i < extraFonts; i++)
                    {
                        if (i == 0) Plugin.Log.Warning($"Atelier: unbalanced font pushes after panel '{panel.Id}': {extraFonts} — popped");
                        ImGui.PopFont();
                    }
                }
            }
        }
        finally
        {
            TabletChrome.RestoreStyleDepth(baseColors, baseVars, "UiHost frame");
            var leftoverFonts = TabletChrome.FontStackDepth() - baseFonts;
            for (var i = 0; i < leftoverFonts; i++)
            {
                if (i == 0) Plugin.Log.Warning($"Atelier: unbalanced font pushes at frame end: {leftoverFonts} — popped");
                ImGui.PopFont();
            }
        }
    }
}
