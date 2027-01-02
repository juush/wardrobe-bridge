using Dalamud.Bindings.ImGui;
using Dalamud.Plugin.Services;
using System.Numerics;
using WardrobeBridge.Security;

namespace WardrobeBridge.Ui;

/// <summary>
/// The TV tablet's Overture "Twitch (test)" strip: a paste-the-link input, a Resolve button, a
/// read-only facts line and a Play button — a small harness for the Twitch audio feature while
/// it is being wired up. Drawn BELOW the radio card (see <see cref="RadioScreen"/>).
///
/// The resolve work runs on a background <see cref="Task"/> (never the draw thread): a
/// <see cref="TwitchResolver"/> is created once per row (the config dir is fixed for the
/// process's lifetime) and each press of Resolve swaps the <see cref="CancellationTokenSource"/>
/// — the old task is cancelled and a new one started, with a monotonically increasing request
/// id so a late result from a cancelled request can never overwrite the current one. All the
/// state is published through fields guarded by the draw thread: the background task only
/// writes a small immutable result record.
///
/// The Play button is WIRED BUT DEFERRED: the slice-3 playback service is not in this build
/// yet, so <see cref="PlaybackHost"/> is a static hook the slice-3 wiring can register. With no
/// host registered the button reads "Play (not wired yet)" and is disabled, with the tooltip
/// explaining that. When a host IS registered the button plays the resolved link (or stops an
/// in-flight playback) — the row never needs to change for the decoder to arrive.
/// </summary>
internal sealed class TwitchTestRow
{
    /// <summary>The playback hook the slice-3 audio service plugs into. The row calls
    /// <see cref="Play"/> with the target + resolved facts; the host owns the decode/service
    /// lifecycle. Register it from the plugin wiring (<c>TwitchTestRow.PlaybackHost = ...</c>).
    /// Kept as a tiny interface so the UI has no compile-time dependency on the service type: a
    /// future <c>TwitchAudioService</c> just adapts to this and the row works unchanged.</summary>
    internal interface ITwitchPlaybackHost
    {
        /// <summary>True when this host can play right now (its service was constructed). The
        /// row's Play button is disabled while false.</summary>
        bool IsAvailable { get; }

        /// <summary>The link the host is currently playing, or null. The row uses this only to
        /// label the button Play/Stop.</summary>
        string? CurrentUrl { get; }

        /// <summary>Start playing <paramref name="target"/> with the resolver's facts. Called on
        /// the draw thread; the host must marshal its own network/decode work off it. Must not
        /// throw into the row (the row also guards the call).</summary>
        void Play(TwitchTarget target, TwitchResolved resolved);

        /// <summary>Stop whatever the host is playing. Called on the draw thread.</summary>
        void Stop();
    }

    /// <summary>Registered once by the plugin wiring (or by slice 3). Null in a build without
    /// the playback service — the Play button then reads "not wired yet" and is disabled.</summary>
    internal static ITwitchPlaybackHost? PlaybackHost { get; set; }

    private readonly TwitchResolver? _resolver;
    private readonly string _configDir;

    // ---- resolve task lifecycle ----------------------------------------------------------
    // All state below is mutated on the draw thread only. The background resolve publishes its
    // outcome into the TaskCompletionSource slot and PumpPublish applies it on the next draw.
    private string _draft = string.Empty;
    private TwitchTestState _state = TwitchTestState.Idle;
    private TwitchTarget _target;
    private TwitchResolved? _resolved;
    private string _errorCopy = string.Empty;
    private string _facts = string.Empty;
    private CancellationTokenSource? _runCts;
    private int _requestId;
    /// <summary>The published outcome of the in-flight resolve, written by the background task
    /// and consumed on the draw thread (the draw thread is the only place row state changes).</summary>
    private TaskCompletionSource<(int Request, TwitchResolveOutcome Outcome)> _publish =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    // The input's ImGui id is unique per row instance so a second radio screen on another frame
    // never steals typing focus.
    private readonly string _inputId = "##twitch-test-url-" + Guid.NewGuid().ToString("N")[..8];

    private readonly IPluginLog? _log;

    /// <summary>Build the row. <paramref name="configDir"/> is the same plugin config directory
    /// the media setup panel uses (<c>PluginInterface.ConfigDirectory.FullName</c>); the resolver
    /// reads the pinned yt-dlp from its mediadeps folder. Null resolver = resolve attempts fail
    /// cleanly with the yt-dlp-missing copy (used when the config dir is unavailable).</summary>
    public TwitchTestRow(string? configDir, IPluginLog? log)
    {
        _configDir = configDir ?? string.Empty;
        _log = log;
        if (!string.IsNullOrEmpty(_configDir))
        {
            try { _resolver = new TwitchResolver(_configDir); }
            catch (Exception e) { log?.Warning(e, "Atelier: Twitch test row could not construct the resolver"); }
        }
    }

    /// <summary>Draw the strip below the radio card at <paramref name="topY"/>; returns the Y
    /// after the section (so the screen's scroll height accounts for it).</summary>
    public float Draw(Vector2 contentPos, float width, float topY, float scale)
    {
        PumpPublish();

        var dl = ImGui.GetWindowDrawList();
        var gap = 8f * scale;
        var x = contentPos.X;
        var w = MathF.Max(1f, width);
        var y = topY;

        var lineH = ImGui.GetTextLineHeight();

        // ---- Heading ------------------------------------------------------------------------
        // Small muted section title so the harness reads as a separate strip under the radio card.
        dl.AddText(new Vector2(x, y), TabletChrome.GuiColor(TabletChrome.Muted), TwitchTestRowCore.Heading);
        var headingRuleY = y + lineH * 0.55f;
        dl.AddLine(new Vector2(x + ImGui.CalcTextSize(TwitchTestRowCore.Heading).X + gap, headingRuleY),
            new Vector2(x + w, headingRuleY), TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Track, 0.55f)), 1f * scale);
        y += lineH + gap * 0.4f;

        // ---- Input + Resolve button ---------------------------------------------------------
        var resolving = _state == TwitchTestState.Resolving;
        var resolveLabel = TwitchTestRowCore.ResolveButtonLabel(resolving);
        var btnH = lineH + 10f * scale;
        var btnW = MathF.Max(84f * scale, ImGui.CalcTextSize(resolveLabel).X + 24f * scale);
        var inputW = MathF.Max(60f * scale, w - btnW - gap);

        var inputP = new Vector2(x, y);
        var frameH = lineH + 8f * scale;
        // The input draws its own frame (ImGuiCol.FrameBg) inside the tablet palette; give the
        // box the Track wash the other inputs use so it reads as an input in both themes.
        ImGui.SetCursorScreenPos(new Vector2(inputP.X, inputP.Y));
        ImGui.SetNextItemWidth(inputW);
        ImGui.PushStyleColor(ImGuiCol.FrameBg, TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Track, 0.55f)));
        ImGui.PushStyleColor(ImGuiCol.FrameBgHovered, TabletChrome.GuiColor(TabletChrome.RowHover));
        ImGui.PushStyleColor(ImGuiCol.FrameBgActive, TabletChrome.GuiColor(TabletChrome.AccentDim));
        ImGui.PushStyleColor(ImGuiCol.Text, TabletChrome.GuiColor(TabletChrome.Text));
        ImGui.PushStyleColor(ImGuiCol.TextDisabled, TabletChrome.GuiColor(TabletChrome.Muted));
        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 8f * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(8f * scale, 4f * scale));
        var entered = ImGui.InputTextWithHint(_inputId, TwitchTestRowCore.UrlHint, ref _draft,
            TwitchTestRowCore.MaxUrlLength, ImGuiInputTextFlags.EnterReturnsTrue);
        ImGui.PopStyleVar(2);
        ImGui.PopStyleColor(5);
        if (entered && _state != TwitchTestState.Resolving && TwitchTestRowCore.CanResolve(_draft))
            StartResolve();

        // Resolve button (drawn as a themed pill with an InvisibleButton hit area, matching the
        // other app buttons; no native ImGui button, no toasts).
        var btnP = new Vector2(inputP.X + inputW + gap, y);
        ImGui.SetCursorScreenPos(btnP);
        var btnClicked = ImGui.InvisibleButton("##twitch-test-resolve", new Vector2(btnW, btnH));
        var btnHover = ImGui.IsItemHovered();
        if (btnHover && TwitchTestRowCore.CanResolve(_draft))
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        var btnEnabled = TwitchTestRowCore.CanResolve(_draft);
        var btnFill = !btnEnabled ? TabletChrome.WithAlpha(TabletChrome.Track, 0.55f)
            : btnHover ? TabletChrome.Accent
            : TabletChrome.Track;
        dl.AddRectFilled(btnP, btnP + new Vector2(btnW, btnH), TabletChrome.GuiColor(btnFill), 8f * scale);
        var labelW = ImGui.CalcTextSize(resolveLabel).X;
        dl.AddText(new Vector2(btnP.X + (btnW - labelW) * 0.5f, btnP.Y + (btnH - lineH) * 0.5f),
            TabletChrome.GuiColor(btnEnabled ? TabletChrome.Text : TabletChrome.Muted), resolveLabel);
        if (btnClicked && btnEnabled)
            StartResolve();

        y += MathF.Max(btnH, frameH) + gap * 0.6f;

        // ---- State line (word-based; no spinner) --------------------------------------------
        var stateColor = _state == TwitchTestState.Failed ? TabletChrome.Accent : TabletChrome.Muted;
        var stateText = _state switch
        {
            TwitchTestState.Idle => TwitchTestRowCore.StateLine(TwitchTestState.Idle, TwitchError.None),
            TwitchTestState.Resolving => TwitchTestRowCore.StateLine(TwitchTestState.Resolving, TwitchError.None),
            TwitchTestState.Resolved => TwitchTestRowCore.StateLine(TwitchTestState.Resolved, TwitchError.None),
            _ => _errorCopy,
        };
        dl.AddText(new Vector2(x, y), TabletChrome.GuiColor(stateColor), Fit(stateText, w));
        y += lineH + gap * 0.35f;

        // ---- Facts line (only after a successful resolve) -----------------------------------
        if (_state == TwitchTestState.Resolved && !string.IsNullOrEmpty(_facts))
        {
            dl.AddText(new Vector2(x, y), TabletChrome.GuiColor(TabletChrome.Text), Fit(_facts, w));
            y += lineH + gap * 0.35f;
        }

        // ---- Play button (wired-but-deferred) ------------------------------------------------
        var host = PlaybackHost;
        var wired = host is { IsAvailable: true };
        var playing = wired && _state == TwitchTestState.Resolved
            && string.Equals(host!.CurrentUrl, _target.NormalizedUrl, StringComparison.Ordinal);
        var playLabel = TwitchTestRowCore.PlayButtonLabel(wired, playing);
        var canPlay = TwitchTestRowCore.CanPlay(wired, _state == TwitchTestState.Resolved && _resolved is not null);
        var playW = MathF.Max(84f * scale, ImGui.CalcTextSize(playLabel).X + 28f * scale);
        var playP = new Vector2(x, y);
        ImGui.SetCursorScreenPos(playP);
        var playClicked = ImGui.InvisibleButton("##twitch-test-play", new Vector2(playW, btnH));
        var playHover = ImGui.IsItemHovered();
        if (playHover && canPlay) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        var playFill = !canPlay ? TabletChrome.WithAlpha(TabletChrome.Track, 0.55f)
            : playHover ? TabletChrome.Accent
            : TabletChrome.Track;
        dl.AddRectFilled(playP, playP + new Vector2(playW, btnH), TabletChrome.GuiColor(playFill), 8f * scale);
        dl.AddText(new Vector2(playP.X + (playW - ImGui.CalcTextSize(playLabel).X) * 0.5f,
            playP.Y + (btnH - lineH) * 0.5f),
            TabletChrome.GuiColor(canPlay ? TabletChrome.Text : TabletChrome.Muted), playLabel);

        // Tooltip for the disabled state (ImGui tooltip: a normal themed tooltip, no toast).
        if (playHover && !wired)
            ImGui.SetTooltip(TwitchTestRowCore.NotWiredTooltip);  // themed tooltip; no toast
        if (playClicked)
        {
            if (canPlay)
            {
                try
                {
                    if (playing) host!.Stop();
                    else host!.Play(_target, _resolved!);
                }
                catch { /* the host owns its errors; the row never throws into the draw */ }
            }
        }
        y += btnH + gap;

        return y;
    }

    /// <summary>Start (or restart) a resolve: parse the draft first, and only if it is a Twitch
    /// link hand the target to the background task. Pressing Resolve while one is in flight
    /// cancels the previous one (CTS swap) — the new request always wins.</summary>
    private void StartResolve()
    {
        var draft = TwitchTestRowCore.NormalizeDraft(_draft);
        if (draft.Length == 0) return;

        // Cancel any in-flight resolve before parsing: the user pressed the button again, so the
        // old answer is stale whatever this one turns out to be.
        CancelCurrent();

        var target = TwitchTarget.Parse(draft);
        if (target.Kind == TwitchTarget.LinkKind.NotTwitch)
        {
            // Inline parse failure — never call the resolver for an obviously-not-Twitch string.
            _state = TwitchTestState.Failed;
            _target = TwitchTarget.NotTwitch;
            _resolved = null;
            _facts = string.Empty;
            _errorCopy = TwitchTestRowCore.NotTwitchCopy;
            return;
        }

        _target = target;
        _resolved = null;
        _facts = string.Empty;
        _errorCopy = string.Empty;
        _state = TwitchTestState.Resolving;

        var request = ++_requestId;
        var cts = new CancellationTokenSource();
        _runCts = cts;
        var resolver = _resolver;
        var token = cts.Token;
        var sink = _publish;

        _ = Task.Run(async () =>
        {
            TwitchResolveOutcome outcome;
            try
            {
                if (resolver is null)
                {
                    outcome = new TwitchResolveOutcome(null, TwitchError.YtDlpMissing, false, false,
                        "no resolver (config directory unavailable)");
                }
                else
                {
                    outcome = await resolver.ResolveAsync(target, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                return; // superseded: the newer request owns the row's state now
            }
            catch (Exception e)
            {
                outcome = new TwitchResolveOutcome(null, TwitchError.ExtractorBroken, false, false,
                    $"resolver threw: {e.Message}");
            }

            // Hand the outcome to the draw thread. Nothing here touches the row's state: the
            // state changes happen in PumpPublish on the draw thread, and only when the request
            // id is still the current one.
            sink.TrySetResult((request, outcome));
        });
    }

    /// <summary>Consume a finished background resolve on the draw thread. A result whose request
    /// id is no longer current (the user pressed Resolve again) is dropped.</summary>
    private void PumpPublish()
    {
        var task = _publish;
        if (!task.Task.IsCompleted) return;
        // Fresh slot before touching anything, so the next resolve has its own sink.
        _publish = new TaskCompletionSource<(int Request, TwitchResolveOutcome Outcome)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var result = task.Task.Result;
        if (result.Request != _requestId) return;

        var outcome = result.Outcome;
        if (outcome.Ok && outcome.Resolved is { } resolved)
        {
            _resolved = resolved;
            _facts = TwitchTestRowCore.DescribeResolved(_target, resolved);
            _errorCopy = string.Empty;
            _state = TwitchTestState.Resolved;
            Log($"Atelier: twitch test resolve ok: {_target.NormalizedUrl} -> {_facts}");
        }
        else
        {
            var error = outcome.Error == TwitchError.None ? TwitchError.ExtractorBroken : outcome.Error;
            _resolved = null;
            _facts = string.Empty;
            _errorCopy = TwitchTestRowCore.StateLine(TwitchTestState.Failed, error);
            _state = TwitchTestState.Failed;
            Log($"Atelier: twitch test resolve failed ({error}): {outcome.StderrTail}");
        }
    }

    private void Log(string message)
    {
        try
        {
            if (_log is { } log) log.Info(message);
            else LogRing.Info(message);
        }
        catch
        {
            // logging must never take the row down
        }
    }

    /// <summary>Cancel the in-flight resolve (if any) and mark the CTS slot empty. Incrementing
    /// the request id makes a late completion from the cancelled task a no-op.</summary>
    private void CancelCurrent()
    {
        try { _runCts?.Cancel(); } catch { }
        try { _runCts?.Dispose(); } catch { }
        _runCts = null;
        _requestId++;
    }

    /// <summary>Truncate the text to fit <paramref name="maxWidth"/> pixels with an ellipsis
    /// (same measurement loop as <see cref="RadioScreen.Fit"/>).</summary>
    private static string Fit(string? text, float maxWidth)
    {
        if (string.IsNullOrEmpty(text)) return "—";
        if (ImGui.CalcTextSize(text!).X <= maxWidth) return text!;
        var ell = "…";
        var lo = 0;
        var hi = text!.Length;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (ImGui.CalcTextSize(text.AsSpan(0, mid).ToString() + ell).X <= maxWidth) lo = mid;
            else hi = mid - 1;
        }
        return text.AsSpan(0, Math.Max(1, lo)).ToString().TrimEnd() + ell;
    }
}
