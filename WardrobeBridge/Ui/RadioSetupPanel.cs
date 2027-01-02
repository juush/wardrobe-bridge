using Dalamud.Bindings.ImGui;
using Dalamud.Plugin.Services;
using System.Numerics;
using WardrobeBridge.Security;

namespace WardrobeBridge.Ui;

/// <summary>
/// The Radio screen's optional "set up media components" panel: shown on the first Radio open
/// when the platform's plan says a component is missing (see
/// <see cref="MediaSetupRules.ShouldShowPanel"/>). It is an ADDITION above the player, never a
/// gate — the radio stream stays playable while the panel is up or dismissed.
///
/// Per row: the component name, its one-line purpose, the download size "(N MB)" and an Install
/// button; while installing, a determinate progress bar (theme colours, no shimmer; reduced
/// motion just jumps the bar — no animation anyway); when installed, a ✓ glyph (atlas-safe
/// U+2713, else the word "Done"); on failure the retry copy from
/// docs/dependency-components.md §5 plus a Retry button. A distro-supplied component (Linux
/// native mpv) shows "install libmpv via your distro" with no button. "Not now" writes the
/// per-component dismissed flag into <see cref="Configuration"/>.
///
/// The impure downloads run on a background Task; the panel only reads an atomically published
/// snapshot, so nothing here blocks the draw thread.
/// </summary>
internal sealed class RadioSetupPanel
{
    private readonly Configuration _config;
    private readonly MediaComponentInstaller _installer;
    private readonly IPluginLog _log;

    private MediaComponentPlan.Platform? _platform;
    private MediaComponentPlan.Decision[] _decisions = Array.Empty<MediaComponentPlan.Decision>();
    private bool _bootstrapped;

    // Per-component last progress snapshot (background thread -> draw thread).
    private readonly object _gate = new();
    private readonly Dictionary<MediaComponentPlan.Component, MediaComponentInstaller.Progress> _progress = new();
    private readonly HashSet<MediaComponentPlan.Component> _installing = new();

    public RadioSetupPanel(Configuration config, MediaComponentInstaller installer, IPluginLog log)
    {
        _config = config;
        _installer = installer;
        _log = log;
        _installer.ProgressChanged += OnProgress;
    }

    private void OnProgress(MediaComponentInstaller.Progress p)
    {
        lock (_gate)
        {
            _progress[p.Component] = p;
            if (p.Done || p.Failure != MediaSetupRules.FailureKind.None)
                _installing.Remove(p.Component);
        }
    }

    /// <summary>Compute the platform + decisions ONCE, lazily, the first time the panel is asked to
    /// decide visibility. Never throws (the probe degrades to Unknown, which plans nothing).</summary>
    private void Bootstrap()
    {
        if (_bootstrapped) return;
        _bootstrapped = true;
        try
        {
            _platform = MediaPlatformProbe.Current;
            _decisions = MediaComponentPlan.Plan(_platform.Value).ToArray();
        }
        catch (Exception e)
        {
            _log.Warning(e, "Atelier: media setup panel could not plan components");
            _platform = MediaComponentPlan.Platform.Unknown;
            _decisions = Array.Empty<MediaComponentPlan.Decision>();
        }
    }

    private bool IsDismissed(MediaComponentPlan.Component component) => component switch
    {
        MediaComponentPlan.Component.Mpv => _config.MediaDismissedMpv,
        MediaComponentPlan.Component.YtDlp => _config.MediaDismissedYtDlp,
        MediaComponentPlan.Component.Deno => _config.MediaDismissedDeno,
        _ => false,
    };

    private void Dismiss(MediaComponentPlan.Component component)
    {
        switch (component)
        {
            case MediaComponentPlan.Component.Mpv: _config.MediaDismissedMpv = true; break;
            case MediaComponentPlan.Component.YtDlp: _config.MediaDismissedYtDlp = true; break;
            case MediaComponentPlan.Component.Deno: _config.MediaDismissedDeno = true; break;
        }
        try { _config.Save(Plugin.PluginInterface); } catch { /* save is best-effort */ }
    }

    private bool Installed(in MediaComponentPlan.Decision decision) =>
        decision.Pin is { } pin && _installer.IsInstalled(pin);

    /// <summary>The panel's rows that should currently be visible: the plan's decisions filtered
    /// through <see cref="MediaSetupRules.ShouldShowRow"/> (needed, not installed, not dismissed).
    /// Used both by the draw and by the visibility test.</summary>
    private List<MediaComponentPlan.Decision> VisibleRows()
    {
        Bootstrap();
        var rows = new List<(MediaComponentPlan.Decision, bool, bool)>();
        var visible = new List<MediaComponentPlan.Decision>();
        foreach (var decision in _decisions)
        {
            var installed = Installed(decision);
            var dismissed = IsDismissed(decision.Component);
            rows.Add((decision, installed, dismissed));
            if (MediaSetupRules.ShouldShowRow(decision, installed, dismissed))
                visible.Add(decision);
        }
        return MediaSetupRules.ShouldShowPanel(rows) ? visible : new List<MediaComponentPlan.Decision>();
    }

    /// <summary>Should the panel draw at all? Cheap to call every frame (caches the plan).</summary>
    public bool HasVisibleRows() => VisibleRows().Count > 0;

    /// <summary>Draws the setup panel in the Radio card at <paramref name="topY"/>; returns the Y
    /// after the panel (so the caller's player content can start below it). On a platform with
    /// nothing to offer the panel draws nothing and returns <paramref name="topY"/>.</summary>
    public float Draw(Vector2 contentPos, float width, float topY, float scale)
    {
        var visible = VisibleRows();
        if (visible.Count == 0)
            return topY;

        var dl = ImGui.GetWindowDrawList();
        var gap = 6f * scale;
        var x = contentPos.X + 12f * scale;
        var w = MathF.Max(1f, width - 24f * scale);
        var y = topY;

        // Panel title: small and muted, the player stays the hero below it.
        dl.AddText(new Vector2(x, y), TabletChrome.GuiColor(TabletChrome.Muted),
            "Optional media components");
        y += ImGui.GetTextLineHeight() + gap * 0.5f;

        foreach (var decision in visible)
        {
            y = DrawRow(dl, decision, x, y, w, scale, gap);
        }

        return y;
    }

    private float DrawRow(ImDrawListPtr dl, in MediaComponentPlan.Decision decision, float x, float y, float w, float scale, float gap)
    {
        var component = decision.Component;
        var pin = decision.Pin;
        var lineH = ImGui.GetTextLineHeight();

        var rowTop = y;
        var distroRow = pin is null;     // Linux native mpv: needed, but user-installed
        var progress = ReadProgress(component, out var installing);
        var done = progress is { Done: true };
        var failed = progress is { } pf && pf.Failure != MediaSetupRules.FailureKind.None;

        // Row content height: line 1 always; a "Not now" line when idle; a progress bar while
        // installing; a failure copy line on failure.
        var rowH = lineH + gap;
        if (!done && !installing) rowH += lineH * 0.85f;   // "Not now" line under line 1
        if (installing) rowH += 8f * scale + gap * 0.5f;   // progress bar
        if (failed) rowH += lineH + gap * 0.5f;            // failure copy
        rowH += 4f * scale;

        dl.AddRectFilled(new Vector2(x, rowTop), new Vector2(x + w, rowTop + rowH),
            TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Track, 0.35f)), 8f * scale);

        var pad = 8f * scale;
        var ty = rowTop + 4f * scale;

        // ---- line 1: name + purpose, size + action button on the right --------------------
        var name = MediaSetupRules.DisplayName(component);
        var purpose = MediaSetupRules.Purpose(component);
        // ✓ (U+2713) is atlas-safe (merged Dingbats range 0x2600-0x27BF, same rule the sync pills use).
        var actionLabel = done ? "\u2713"
            : distroRow ? ""
            : failed ? "Retry"
            : installing ? ""
            : "Install";
        var actionW = actionLabel.Length > 0
            ? MathF.Max(ImGui.CalcTextSize(actionLabel).X + 20f * scale, 64f * scale)
            : 0f;
        var sizeText = pin is not null ? MediaSetupRules.SizeLabel(pin.SizeBytes) : "";
        var sizeW = sizeText.Length > 0 ? ImGui.CalcTextSize(sizeText).X : 0f;
        // Reserve for the right-hand block: [size] gap [action button], plus a gap on the left.
        var rightW = (sizeW > 0 ? sizeW + gap : 0f) + actionW + gap;
        var textW = MathF.Max(1f, w - pad * 2f - rightW);

        dl.AddText(new Vector2(x + pad, ty), TabletChrome.GuiColor(TabletChrome.Text), Fit(name, textW));
        var afterName = ImGui.CalcTextSize(name).X + gap;
        if (!string.IsNullOrEmpty(purpose) && textW - afterName > 8f * scale)
            dl.AddText(new Vector2(x + pad + afterName, ty), TabletChrome.GuiColor(TabletChrome.Muted),
                Fit(purpose, textW - afterName));

        if (sizeW > 0)
            dl.AddText(new Vector2(x + w - pad - actionW - gap - sizeW, ty),
                TabletChrome.GuiColor(TabletChrome.Muted), sizeText);

        var actionX = x + w - pad - actionW;
        if (actionLabel.Length > 0)
        {
            var btnPos = new Vector2(actionX, ty - 2f * scale);
            var btnSize = new Vector2(actionW, lineH + 4f * scale);
            var hovered = false;
            if (!done && !distroRow)
            {
                ImGui.SetCursorScreenPos(btnPos);
                if (ImGui.InvisibleButton($"##media-install-{component}", btnSize))
                {
                    if (failed) ClearProgress(component);
                    StartInstall(decision);
                }
                hovered = ImGui.IsItemHovered();
                if (hovered) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            }

            if (done)
            {
                // ✓ is atlas-safe (merged Dingbats range 0x2600-0x27BF); "Done" is the fallback word.
                dl.AddText(new Vector2(btnPos.X + (actionW - ImGui.CalcTextSize(actionLabel).X) * 0.5f, ty),
                    TabletChrome.GuiColor(TabletChrome.Green), actionLabel);
            }
            else if (!distroRow)
            {
                var fill = hovered ? TabletChrome.Accent : TabletChrome.Track;
                dl.AddRectFilled(btnPos, btnPos + btnSize, TabletChrome.GuiColor(fill), 6f * scale);
                var tw = ImGui.CalcTextSize(actionLabel).X;
                dl.AddText(new Vector2(btnPos.X + (actionW - tw) * 0.5f, btnPos.Y + (btnSize.Y - lineH) * 0.5f),
                    TabletChrome.GuiColor(TabletChrome.Text), actionLabel);
            }
        }

        var yy = ty + lineH + gap * 0.15f;

        // ---- line 2: "Not now" (a muted text action; hidden once installed/installing) -----
        if (!done && !installing)
        {
            const string dismissLabel = "Not now";
            var dw = ImGui.CalcTextSize(dismissLabel).X;
            ImGui.SetCursorScreenPos(new Vector2(x + pad, yy));
            if (ImGui.InvisibleButton($"##media-dismiss-{component}", new Vector2(dw + 8f * scale, lineH)))
                Dismiss(component);
            var hov = ImGui.IsItemHovered();
            if (hov) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            dl.AddText(new Vector2(x + pad, yy),
                TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Muted, hov ? 1f : 0.7f)),
                dismissLabel);
            yy += lineH * 0.85f;
        }

        // ---- distro-supplied copy -------------------------------------------------------------
        if (distroRow)
        {
            dl.AddText(new Vector2(x + pad, yy), TabletChrome.GuiColor(TabletChrome.Muted),
                Fit(MediaSetupRules.DistroSuppliedCopy, w - pad * 2f));
            yy += lineH + gap * 0.5f;
        }

        // ---- determinate progress bar ---------------------------------------------------------
        if (installing && progress is { } bar)
        {
            DrawProgressBar(dl, new Vector2(x + pad, yy), w - pad * 2f, 6f * scale, bar.Fraction);
            yy += 8f * scale + gap * 0.5f;
        }

        // ---- failure copy -----------------------------------------------------------------------
        if (failed && progress is { } failedProgress)
        {
            var copy = MediaSetupRules.FailureCopy(failedProgress.Failure);
            dl.AddText(new Vector2(x + pad, yy), TabletChrome.GuiColor(TabletChrome.Muted),
                Fit(copy, w - pad * 2f));
            yy += lineH + gap * 0.5f;
        }

        return MathF.Max(yy + 4f * scale, rowTop + rowH + gap * 0.5f);
    }

    /// <summary>A determinate bar: track + accent fill at <paramref name="fraction"/> 0..1, capped
    /// and rounded. No shimmer / animation — the bar only moves as real bytes arrive (reduced
    /// motion changes nothing here).</summary>
    private static void DrawProgressBar(ImDrawListPtr dl, Vector2 p, float w, float h, float fraction)
    {
        var radius = h * 0.5f;
        var track = TabletChrome.Track;
        dl.AddRectFilled(p, new Vector2(p.X + w, p.Y + h), TabletChrome.GuiColor(track), radius);
        var fw = MathF.Max(0f, w * Math.Clamp(fraction, 0f, 1f));
        if (fw > 0.5f)
            dl.AddRectFilled(p, new Vector2(p.X + fw, p.Y + h), TabletChrome.GuiColor(TabletChrome.Accent), radius);
    }

    private MediaComponentInstaller.Progress? ReadProgress(MediaComponentPlan.Component component, out bool installing)
    {
        lock (_gate)
        {
            installing = _installing.Contains(component);
            return _progress.TryGetValue(component, out var p) ? p : null;
        }
    }

    private void ClearProgress(MediaComponentPlan.Component component)
    {
        lock (_gate) { _progress.Remove(component); }
    }

    private void StartInstall(MediaComponentPlan.Decision decision)
    {
        if (decision.Pin is not { } pin) return;
        var component = decision.Component;
        lock (_gate)
        {
            if (_installing.Contains(component)) return;
            _installing.Add(component);
            _progress[component] = new MediaComponentInstaller.Progress(
                component, 0, pin.SizeBytes, MediaSetupRules.FailureKind.None, Done: false);
        }
        // Network work runs on a background task, never the framework thread.
        _ = Task.Run(async () =>
        {
            try { await _installer.InstallAsync(pin).ConfigureAwait(false); }
            catch (Exception e) { _log.Warning(e, $"Atelier: media install {component} threw"); }
            finally
            {
                lock (_gate) { _installing.Remove(component); }
            }
        });
    }

    private static string Fit(string? text, float maxWidth)
    {
        if (string.IsNullOrEmpty(text)) return "";
        if (maxWidth <= 0f) return "";
        if (ImGui.CalcTextSize(text).X <= maxWidth) return text;
        // Trim with an ellipsis (same measurement loop as RadioScreen.Fit).
        var ell = "…";
        var lo = 0;
        var hi = text.Length;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (ImGui.CalcTextSize(text.AsSpan(0, mid).ToString() + ell).X <= maxWidth) lo = mid;
            else hi = mid - 1;
        }
        return text.AsSpan(0, Math.Max(1, lo)).ToString().TrimEnd() + ell;
    }
}
