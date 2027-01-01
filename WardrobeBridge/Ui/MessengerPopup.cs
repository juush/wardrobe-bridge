using Dalamud.Bindings.ImGui;
using System.Numerics;
using WardrobeBridge.Security;

namespace WardrobeBridge.Ui;

/// <summary>
/// In-tablet new-message popup: a small bubble that zooms into existence when a message
/// arrives while the conversation isn't visible (in / out ease with a slight overshoot,
/// matching the tablet's app-open zoom feel). Lives inside the tablet, drawn over the
/// current screen near the status bar. Click jumps to the conversation; auto-dismisses.
/// Pure view + timing: the message content comes from the caller.
/// </summary>
internal sealed class MessengerPopup
{
    private const double LifeSeconds = 5.0;
    private const double ZoomSeconds = 0.28;

    private string _peer = string.Empty;
    private string _title = string.Empty;
    private string _preview = string.Empty;
    private double _bornAt;
    private bool _closing;

    /// <summary>True while the popup is animating or visible.</summary>
    public bool Active { get; private set; }

    /// <summary>Raised when the user clicks the popup; parameter is the peer key.</summary>
    public event Action<string>? OpenRequested;

    /// <summary>Shows (or re-shows) the popup for a newly arrived message.</summary>
    public void Show(string peer, string title, string preview)
    {
        _peer = peer;
        _title = title;
        _preview = preview.Length > 42 ? preview[..42] + "…" : preview.Replace('\n', ' ');
        _bornAt = ImGui.GetTime();
        _closing = false;
        Active = true;
    }

    /// <summary>Begins the zoom-out (also starts the auto-dismiss timer path).</summary>
    public void Dismiss() => _closing = true;

    /// <summary>Draws the popup over the current screen. Call once per frame when Active.</summary>
    public void Draw(Vector2 anchor, float scale)
    {
        if (!Active) return;
        var now = ImGui.GetTime();
        var age = (float)(now - _bornAt);

        // Lifecycle: zoom in → hold → zoom out. Re-showing resets the clock.
        if (!_closing && age > LifeSeconds) _closing = true;
        // Reduced motion: no zoom — the bubble is full size the moment it appears (zoomT = 1,
        // so e = 1, no scale ramp) and vanishes on the frame the hold ends (the close branch
        // below disposes it, zoomT = 1). The hold still lasts LifeSeconds so it can be read.
        var zoomT = ReducedMotionPolicy.Enabled
            ? 1f
            : (_closing ? Math.Clamp((age - LifeSeconds) / ZoomSeconds, 0f, 1f) : Math.Clamp(age / ZoomSeconds, 0f, 1f));
        if (_closing && zoomT >= 1f)
        {
            Active = false;
            return;
        }
        // Overshoot on the way in, ease-in on the way out (0..1 scale).
        var e = _closing ? 1f - EaseIn((float)zoomT) : EaseOutBack((float)zoomT);
        if (e <= 0.001f) return;

        var pad = 10f * scale;
        var iconR = 12f * scale;
        var titleSize = ImGui.CalcTextSize(_title);
        var prevSize = ImGui.CalcTextSize(_preview);
        var w = MathF.Max(titleSize.X, prevSize.X) + iconR * 2 + pad * 3;
        var h = titleSize.Y + prevSize.Y + pad * 2.2f;
        // Anchor: top-right area under the status bar; scale grows from the anchor point.
        var origin = anchor - new Vector2(w * e, 0f);
        var min = origin;
        var max = origin + new Vector2(w * e, h * e);
        if (max.X - min.X < 2f || max.Y - min.Y < 2f) return;

        var dl = ImGui.GetForegroundDrawList();
        var fill = TabletChrome.GuiColor(TabletChrome.Surface);
        var outline = TabletChrome.GuiColor(TabletChrome.Accent);

        // Clip while zooming so text doesn't spill outside the growing bubble.
        dl.PushClipRect(min, max, true);
        dl.AddRectFilled(min, max, fill, 12f * scale * e, ImDrawFlags.RoundCornersAll);
        dl.AddRect(min, max, outline, 12f * scale * e, ImDrawFlags.RoundCornersAll, 1.2f);

        // Avatar circle + texts, positioned at full-layout coordinates then clipped.
        var c = min + new Vector2(pad + iconR, pad + iconR + 4f * scale);
        dl.AddCircleFilled(c, iconR, TabletChrome.GuiColor(TabletChrome.Accent));
        var initial = _title.Length > 0 ? char.ToUpperInvariant(_title[0]).ToString() : "?";
        var isize = ImGui.CalcTextSize(initial);
        dl.AddText(c - isize * 0.5f, TabletChrome.GuiColor(TabletChrome.Body), initial);

        var tx = min + new Vector2(pad * 2 + iconR * 2, pad * 0.9f);
        dl.AddText(tx, TabletChrome.GuiColor(TabletChrome.Text), _title);
        dl.AddText(tx + new Vector2(0f, titleSize.Y + 2f * scale), TabletChrome.GuiColor(TabletChrome.Muted), _preview);
        dl.PopClipRect();

        // Hit target: full-size invisible rect so the popup is clickable even mid-zoom.
        ImGui.SetNextWindowPos(min);
        ImGui.SetNextWindowSize(max - min);
        ImGui.PushStyleColor(ImGuiCol.WindowBg, TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Surface, 0f)));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        if (ImGui.Begin("##msgs-popup-hit", ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoMove |
            ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoSavedSettings |
            ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoBringToFrontOnFocus))
        {
            if (ImGui.InvisibleButton("##msgs-popup-open", max - min))
            {
                OpenRequested?.Invoke(_peer);
                Dismiss();
            }
        }
        ImGui.End();
        ImGui.PopStyleVar();
        ImGui.PopStyleColor();
    }

    private static float EaseOutBack(float t)
    {
        const float c1 = 1.70158f, c3 = c1 + 1f;
        var x = t - 1f;
        return 1f + c3 * x * x * x + c1 * x * x;
    }

    private static float EaseIn(float t) => t * t;
}
