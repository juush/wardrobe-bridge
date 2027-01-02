using Dalamud.Bindings.ImGui;
using Dalamud.Plugin.Services;
using System.Numerics;
using WardrobeBridge.Security;

namespace WardrobeBridge.Ui;

/// <summary>
/// The TV tablet's Overture "Music (test)" strip: a paste-the-link input (YouTube / YouTube
/// Music), a Resolve button, a read-only facts line and a Play button — the same harness shape
/// as <see cref="TwitchTestRow"/>, for the single-track YouTube source. Drawn inside the Overture
/// Music tab (see <see cref="RadioScreen"/>).
///
/// The resolve work runs on a background <see cref="Task"/> (never the draw thread) through the
/// shared <see cref="TwitchResolver"/>.ResolveYoutubeAsync (the pinned yt-dlp, the YouTube command
/// line); each press of Resolve swaps the <see cref="CancellationTokenSource"/> and a
/// monotonically increasing request id so a late result from a cancelled request can never
/// overwrite the current one. Background code only publishes a small immutable outcome; the draw
/// thread is the only place row state changes.
///
/// The Play button plugs into the SAME playback service the Twitch row uses
/// (<see cref="ITwitchPlaybackHost"/> via <see cref="TwitchAudioService.PlayPlan"/>) — the
/// resolved track is a <see cref="MusicPlaybackPlan"/> handled by the one decode pipeline.
/// </summary>
internal sealed class MusicRow
{
    private readonly TwitchResolver? _resolver;
    private readonly string _configDir;

    // ---- resolve task lifecycle (all mutated on the draw thread) --------------------------
    private string _draft = string.Empty;
    private MusicRowState _state = MusicRowState.Idle;
    private YtLink _link;
    private YtTrackResolved? _resolved;
    private string _errorCopy = string.Empty;
    private string _facts = string.Empty;
    private CancellationTokenSource? _runCts;
    private int _requestId;
    private TaskCompletionSource<(int Request, YtMusicResolveOutcome Outcome)> _publish =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Unique ImGui id per row instance so a second Overture screen never steals typing focus.</summary>
    private readonly string _inputId = "##music-url-" + Guid.NewGuid().ToString("N")[..8];

    /// <summary>The playback hook — the same host the Twitch row uses (the Twitch audio service
    /// also plays YouTube plans via PlayPlan). Null = Play shows "not wired yet" and is disabled.</summary>
    internal static TwitchTestRow.ITwitchPlaybackHost? PlaybackHost { get; set; }

    /// <summary>The generalized plan-play entry point the host exposes (the service's PlayPlan).
    /// Kept as a delegate so the row keeps no compile-time dependency on the service type.</summary>
    internal static Action<MusicPlaybackPlan, string, bool>? PlayPlan { get; set; }

    private readonly IPluginLog? _log;

    /// <summary>Build the row. <paramref name="configDir"/> is the plugin config directory (the
    /// resolver reads the pinned yt-dlp from its mediadeps folder). Null = resolve attempts fail
    /// cleanly with the yt-dlp-missing copy.</summary>
    public MusicRow(string? configDir, IPluginLog? log)
    {
        _configDir = configDir ?? string.Empty;
        _log = log;
        if (!string.IsNullOrEmpty(_configDir))
        {
            try { _resolver = new TwitchResolver(_configDir); }
            catch (Exception e) { log?.Warning(e, "Atelier: music row could not construct the resolver"); }
        }
    }

    /// <summary>Draw the strip at <paramref name="topY"/>; returns the Y after the section.</summary>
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
        dl.AddText(new Vector2(x, y), TabletChrome.GuiColor(TabletChrome.Muted), MusicRowCore.Heading);
        var headingRuleY = y + lineH * 0.55f;
        dl.AddLine(new Vector2(x + ImGui.CalcTextSize(MusicRowCore.Heading).X + gap, headingRuleY),
            new Vector2(x + w, headingRuleY), TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Track, 0.55f)), 1f * scale);
        y += lineH + gap * 0.4f;

        // ---- Input + Resolve button ---------------------------------------------------------
        var resolving = _state == MusicRowState.Resolving;
        var resolveLabel = MusicRowCore.ResolveButtonLabel(resolving);
        var btnH = lineH + 10f * scale;
        var btnW = MathF.Max(84f * scale, ImGui.CalcTextSize(resolveLabel).X + 24f * scale);
        var inputW = MathF.Max(60f * scale, w - btnW - gap);

        var inputP = new Vector2(x, y);
        var frameH = lineH + 8f * scale;
        ImGui.SetCursorScreenPos(new Vector2(inputP.X, inputP.Y));
        ImGui.SetNextItemWidth(inputW);
        ImGui.PushStyleColor(ImGuiCol.FrameBg, TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Track, 0.55f)));
        ImGui.PushStyleColor(ImGuiCol.FrameBgHovered, TabletChrome.GuiColor(TabletChrome.RowHover));
        ImGui.PushStyleColor(ImGuiCol.FrameBgActive, TabletChrome.GuiColor(TabletChrome.AccentDim));
        ImGui.PushStyleColor(ImGuiCol.Text, TabletChrome.GuiColor(TabletChrome.Text));
        ImGui.PushStyleColor(ImGuiCol.TextDisabled, TabletChrome.GuiColor(TabletChrome.Muted));
        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 8f * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(8f * scale, 4f * scale));
        var entered = ImGui.InputTextWithHint(_inputId, MusicRowCore.UrlHint, ref _draft,
            MusicRowCore.MaxUrlLength, ImGuiInputTextFlags.EnterReturnsTrue);
        ImGui.PopStyleVar(2);
        ImGui.PopStyleColor(5);
        if (entered && _state != MusicRowState.Resolving && MusicRowCore.CanResolve(_draft))
            StartResolve();

        // Resolve button (themed pill with an InvisibleButton hit area; no native button, no toast).
        var btnP = new Vector2(inputP.X + inputW + gap, y);
        ImGui.SetCursorScreenPos(btnP);
        var btnClicked = ImGui.InvisibleButton("##music-resolve", new Vector2(btnW, btnH));
        var btnHover = ImGui.IsItemHovered();
        var btnEnabled = MusicRowCore.CanResolve(_draft);
        if (btnHover && btnEnabled)
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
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
        var stateColor = _state == MusicRowState.Failed ? TabletChrome.Accent : TabletChrome.Muted;
        var stateText = _state switch
        {
            MusicRowState.Idle => MusicRowCore.StateLine(MusicRowState.Idle, YtError.None),
            MusicRowState.Resolving => MusicRowCore.StateLine(MusicRowState.Resolving, YtError.None),
            MusicRowState.Resolved => MusicRowCore.StateLine(MusicRowState.Resolved, YtError.None),
            _ => _errorCopy,
        };
        dl.AddText(new Vector2(x, y), TabletChrome.GuiColor(stateColor), Fit(stateText, w));
        y += lineH + gap * 0.35f;

        // ---- Facts line (only after a successful resolve) -----------------------------------
        if (_state == MusicRowState.Resolved && !string.IsNullOrEmpty(_facts))
        {
            dl.AddText(new Vector2(x, y), TabletChrome.GuiColor(TabletChrome.Text), Fit(_facts, w));
            y += lineH + gap * 0.35f;
        }

        // ---- Play button ---------------------------------------------------------------------
        var host = PlaybackHost;
        var wired = host is { IsAvailable: true } && PlayPlan is not null;
        var key = _resolved is { IsUsable: true } resolvedForKeys
            ? MusicRowCore.PlaybackKey(_link, new YtMusicResolveOutcome(resolvedForKeys, YtError.None, true, false, string.Empty))
            : MusicRowCore.PlaybackKey(_link, null);
        var playing = wired && _state == MusicRowState.Resolved
            && string.Equals(host!.CurrentUrl, key, StringComparison.Ordinal);
        var playLabel = MusicRowCore.PlayButtonLabel(wired, playing);
        var canPlay = MusicRowCore.CanPlay(wired, _state == MusicRowState.Resolved && _resolved is not null);
        var playW = MathF.Max(84f * scale, ImGui.CalcTextSize(playLabel).X + 28f * scale);
        var playP = new Vector2(x, y);
        ImGui.SetCursorScreenPos(playP);
        var playClicked = ImGui.InvisibleButton("##music-play", new Vector2(playW, btnH));
        var playHover = ImGui.IsItemHovered();
        if (playHover && canPlay) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        var playFill = !canPlay ? TabletChrome.WithAlpha(TabletChrome.Track, 0.55f)
            : playHover ? TabletChrome.Accent
            : TabletChrome.Track;
        dl.AddRectFilled(playP, playP + new Vector2(playW, btnH), TabletChrome.GuiColor(playFill), 8f * scale);
        dl.AddText(new Vector2(playP.X + (playW - ImGui.CalcTextSize(playLabel).X) * 0.5f,
            playP.Y + (btnH - lineH) * 0.5f),
            TabletChrome.GuiColor(canPlay ? TabletChrome.Text : TabletChrome.Muted), playLabel);

        if (playHover && !wired)
            ImGui.SetTooltip(MusicRowCore.NotWiredTooltip);
        if (playClicked && canPlay)
        {
            try
            {
                if (playing)
                {
                    host!.Stop();
                }
                else if (_resolved is { } resolved && PlayPlan is { } play)
                {
                    if (TryBuildPlan(resolved, out var plan))
                        play(plan, key, false);
                }
            }
            catch { /* the host owns its errors; the row never throws into the draw */ }
        }
        y += btnH + gap;

        return y;
    }

    /// <summary>Turn a resolved track into the source-neutral plan the service plays: the
    /// container decision is <see cref="YtMusicPlan.ContainerFor"/> (direct m4a/mp4, fMP4
    /// playlist, mp3), the URL is the resolved media URL. False when the format is not routable.</summary>
    private static bool TryBuildPlan(YtTrackResolved resolved, out MusicPlaybackPlan plan)
    {
        var container = YtMusicPlan.ContainerFor("https", resolved.Acodec, resolved.Ext);
        if (container == MusicContainer.Unknown)
        {
            plan = null!;
            return false;
        }
        plan = new MusicPlaybackPlan(resolved.Url, container, MusicOrigin.YouTube);
        return true;
    }

    /// <summary>Start (or restart) a resolve: parse the draft first, and only if it is a YouTube
    /// link hand the normalized URL to the background task. Pressing Resolve while one is in
    /// flight cancels the previous one (CTS swap) — the new request always wins.</summary>
    private void StartResolve()
    {
        var draft = MusicRowCore.NormalizeDraft(_draft);
        if (draft.Length == 0) return;

        CancelCurrent();

        var link = YtLink.Parse(draft);
        if (!link.IsYoutube)
        {
            _state = MusicRowState.Failed;
            _link = YtLink.NotYoutube;
            _resolved = null;
            _facts = string.Empty;
            _errorCopy = MusicRowCore.NotYoutubeCopy;
            return;
        }

        _link = link;
        _resolved = null;
        _facts = string.Empty;
        _errorCopy = string.Empty;
        _state = MusicRowState.Resolving;

        var request = ++_requestId;
        var cts = new CancellationTokenSource();
        _runCts = cts;
        var resolver = _resolver;
        var token = cts.Token;
        var sink = _publish;

        _ = Task.Run(async () =>
        {
            YtMusicResolveOutcome outcome;
            try
            {
                if (resolver is null)
                {
                    outcome = new YtMusicResolveOutcome(null, YtError.YtDlpMissing, false, false,
                        "no resolver (config directory unavailable)");
                }
                else
                {
                    outcome = await resolver.ResolveYoutubeAsync(link.NormalizedUrl, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                return; // superseded: the newer request owns the row's state now
            }
            catch (Exception e)
            {
                outcome = new YtMusicResolveOutcome(null, YtError.ExtractorBroken, false, false,
                    $"resolver threw: {e.Message}");
            }

            sink.TrySetResult((request, outcome));
        });
    }

    /// <summary>Consume a finished background resolve on the draw thread. A result whose request
    /// id is no longer current is dropped.</summary>
    private void PumpPublish()
    {
        var task = _publish;
        if (!task.Task.IsCompleted) return;
        _publish = new TaskCompletionSource<(int Request, YtMusicResolveOutcome Outcome)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var result = task.Task.Result;
        if (result.Request != _requestId) return;

        var outcome = result.Outcome;
        if (outcome.Ok && outcome.Resolved is { } resolved)
        {
            _resolved = resolved;
            _facts = MusicRowCore.DescribeResolved(resolved);
            _errorCopy = string.Empty;
            _state = MusicRowState.Resolved;
            Log($"Atelier: music resolve ok: {_link.NormalizedUrl} -> {_facts}");
        }
        else
        {
            var error = outcome.Error == YtError.None ? YtError.ExtractorBroken : outcome.Error;
            _resolved = null;
            _facts = string.Empty;
            _errorCopy = MusicRowCore.StateLine(MusicRowState.Failed, error);
            _state = MusicRowState.Failed;
            Log($"Atelier: music resolve failed ({error}): {outcome.StderrTail}");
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

    private void CancelCurrent()
    {
        try { _runCts?.Cancel(); } catch { }
        try { _runCts?.Dispose(); } catch { }
        _runCts = null;
        _requestId++;
    }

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
