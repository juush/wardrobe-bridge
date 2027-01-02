using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin.Services;
using System.Numerics;
using WardrobeBridge.Security;

namespace WardrobeBridge.Ui;

/// <summary>
/// The TV tablet's Overture TWITCH screen: the composite view over the Twitch video stack
/// (mpv supervisor + video resolver), the anonymous IRC chat service, and the GQL support-link
/// lookup. Drawn inside the Overture app's content rect (see <see cref="RadioScreen"/>).
///
/// Layout (pure <see cref="TwitchScreenLayout"/>): LEFT ~3/4 WIDTH FULL HEIGHT = chat column;
/// TOP-RIGHT QUARTER = the 16:9 video card (BGRA frames from the supervisor, uploaded at most
/// 30 fps as a RGBA texture); BELOW the video = its volume slider; UNDERNEATH = the Subscribe
/// pill + the support-link pills. A "Subscriber-only" chip overlays the card when the channel's
/// stream restriction says so; an honest "video unavailable — playing audio only" line replaces
/// the frame when the supervisor is in AudioOnly/disabled.
///
/// The screen owns NO network or thread work of its own: it forwards to the injected services
/// and draws their immutable snapshots. Resolve work (yt-dlp for the video, yt-dlp for the
/// audio) runs on background tasks exactly like <see cref="TwitchTestRow"/>: cancellation +
/// request-id guards, and a TaskCompletionSource slot the draw thread pumps.
///
/// No toasts, no native selects, no raw hex — TabletChrome tokens only. Reduced motion: the
/// chat autoscroll and pill/state changes snap (no animation).
/// </summary>
internal sealed class TwitchScreen : IDisposable
{
    private readonly ITextureProvider? _textures;
    private readonly IPluginLog? _log;
    private readonly string _configDir;

    // ---- injected services (nullable: a build without them draws the honest unavailable copy)
    private readonly MpvSupervisor? _supervisor;
    private readonly TwitchChatService? _chat;
    private readonly TwitchGqlClient? _gql;
    private readonly TwitchSupportCache _supportCache = new();
    private readonly TwitchVideoResolver? _videoResolver;
    private readonly TwitchResolver? _audioResolver;

    // ---- screen state (draw thread only) ---------------------------------------------------
    private string _draft = string.Empty;
    private TwitchTarget _target = TwitchTarget.NotTwitch;
    private TwitchVideoResolved? _video;
    private TwitchVideoState _videoState = TwitchVideoState.Idle;
    private string _videoError = string.Empty;
    private string _videoFacts = string.Empty;
    private TaskCompletionSource<TwitchVideoResolveOutcome> _videoPublish =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _videoRequestId;
    private CancellationTokenSource? _videoCts;

    // audio (of record) — the same resolved target played by the shared audio service
    private TwitchResolved? _audio;
    private string _audioError = string.Empty;
    private TaskCompletionSource<TwitchResolveOutcome> _audioPublish =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _audioRequestId;
    private CancellationTokenSource? _audioCts;

    // support lookup
    private TwitchSupportResult? _lookup;
    private string _lookupChannel = string.Empty;
    private int _lookupRequestId;
    private CancellationTokenSource? _lookupCts;
    private TaskCompletionSource<(int Request, TwitchSupportResult Result)> _lookupPublish =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    // frame upload
    private IDalamudTextureWrap? _frameTexture;
    private byte[]? _frameUpload;
    private long _lastUploadMs;
    private bool _disposed;

    // volume (the screen owns its own scalar; the audio hookup is the owner's)
    private float _volume = 0.8f;

    /// <summary>The last pasted/normalized link text (what <see cref="ResolveLink"/> was given).</summary>
    public string Draft => _draft;

    /// <summary>The video volume scalar 0..1 (this screen's own control; applied by the owner
    /// through <see cref="TwitchAudioService.Volume"/> when it wires the audio).</summary>
    public float Volume
    {
        get => _volume;
        set => _volume = TwitchScreenLayout.Volume01(value);
    }

    /// <summary>The link currently on the video card (the normalized URL the mpv supervisor was
    /// handed), or null.</summary>
    public string? CurrentVideoUrl => _video is { IsUsable: true } ? _video!.Url : null;

    /// <summary>Build the screen. <paramref name="configDir"/> is the plugin config directory
    /// (the resolver reads the pinned yt-dlp from its mediadeps folder; the supervisor reads
    /// the pinned libmpv and writes its diagnostics there).</summary>
    public TwitchScreen(
        ITextureProvider? textures,
        string? configDir,
        IPluginLog? log,
        MpvSupervisor? supervisor = null,
        TwitchChatService? chat = null,
        TwitchGqlClient? gql = null)
    {
        _textures = textures;
        _log = log;
        _configDir = configDir ?? string.Empty;
        _supervisor = supervisor;
        _chat = chat;
        _gql = gql;

        if (!string.IsNullOrEmpty(_configDir))
        {
            try { _videoResolver = new TwitchVideoResolver(_configDir); }
            catch (Exception e) { log?.Warning(e, "Atelier: twitch screen could not construct the video resolver"); }
            try { _audioResolver = new TwitchResolver(_configDir); }
            catch (Exception e) { log?.Warning(e, "Atelier: twitch screen could not construct the audio resolver"); }
        }
    }

    /// <summary>Draw the screen inside the content rect. <paramref name="contentPos"/> /
    /// <paramref name="contentSize"/> are the app content area (after the tablet's own inset),
    /// <paramref name="scale"/> the tablet font scale. A link input + Resolve row sits at the
    /// top (the same shape as the Music tab's row) because the screen owns its resolve flow:
    /// pressing Resolve (or Enter) calls <see cref="ResolveLink"/> with the typed text.</summary>
    public void Draw(Vector2 contentPos, Vector2 contentSize, float scale)
    {
        PumpVideos();
        PumpLookup();

        var s = MathF.Max(0.01f, scale);
        var lineH = ImGui.GetTextLineHeight();
        var rowH = lineH + 8f * s;
        var gap = 8f * s;

        // ---- Link input + Resolve row (the screen's own entry point) -------------------------
        var inputW = MathF.Max(60f, contentSize.X - 96f * s - gap);
        var inputP = new Vector2(contentPos.X, contentPos.Y);
        ImGui.SetCursorScreenPos(inputP);
        ImGui.SetNextItemWidth(inputW);
        ImGui.PushStyleColor(ImGuiCol.FrameBg, TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Track, 0.55f)));
        ImGui.PushStyleColor(ImGuiCol.FrameBgHovered, TabletChrome.GuiColor(TabletChrome.RowHover));
        ImGui.PushStyleColor(ImGuiCol.FrameBgActive, TabletChrome.GuiColor(TabletChrome.AccentDim));
        ImGui.PushStyleColor(ImGuiCol.Text, TabletChrome.GuiColor(TabletChrome.Text));
        ImGui.PushStyleColor(ImGuiCol.TextDisabled, TabletChrome.GuiColor(TabletChrome.Muted));
        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 8f * s);
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(8f * s, 4f * s));
        var entered = ImGui.InputTextWithHint("##twitch-url", TwitchTestRowCore.UrlHint, ref _draft,
            TwitchTestRowCore.MaxUrlLength, ImGuiInputTextFlags.EnterReturnsTrue);
        ImGui.PopStyleVar(2);
        ImGui.PopStyleColor(5);
        var canResolve = TwitchTestRowCore.CanResolve(_draft);
        if (entered && canResolve)
            ResolveLink(_draft);

        var btnP = new Vector2(inputP.X + inputW + gap, contentPos.Y);
        var btnW = MathF.Min(96f * s, MathF.Max(0f, contentSize.X - inputW - gap * 2f));
        var btnH = rowH;
        ImGui.SetCursorScreenPos(btnP);
        var btnClicked = ImGui.InvisibleButton("##twitch-resolve", new Vector2(btnW, btnH));
        var btnHover = ImGui.IsItemHovered();
        if (btnHover && canResolve) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        var btnFill = !canResolve ? TabletChrome.WithAlpha(TabletChrome.Track, 0.55f)
            : btnHover ? TabletChrome.Accent
            : TabletChrome.Track;
        var dl = ImGui.GetWindowDrawList();
        dl.AddRectFilled(btnP, btnP + new Vector2(btnW, btnH), TabletChrome.GuiColor(btnFill), 8f * s);
        var resolveLabel = TwitchTestRowCore.ResolveButtonLabel(
            _videoState == TwitchVideoState.Resolving
            || _audioPublish.Task.Status == TaskStatus.WaitingForActivation
            || _lookupPublish.Task.Status == TaskStatus.WaitingForActivation);
        var labelW = ImGui.CalcTextSize(resolveLabel).X;
        dl.AddText(new Vector2(btnP.X + (btnW - labelW) * 0.5f, btnP.Y + (btnH - lineH) * 0.5f),
            TabletChrome.GuiColor(canResolve ? TabletChrome.Text : TabletChrome.Muted), resolveLabel);
        if (btnClicked && canResolve)
            ResolveLink(_draft);

        // The layout below starts under the input row.
        var below = contentPos.Y + rowH + gap;
        var remaining = MathF.Max(0f, contentPos.Y + contentSize.Y - below);
        var layout = TwitchScreenLayout.Compute(
            new TwitchRect(contentPos.X, below, contentSize.X, remaining), s);

        DrawChat(layout.Chat, s);
        DrawVideo(layout, s);
        DrawVolume(layout.Volume, s);
        DrawPills(layout.Pills, s);

        // The ImGui cursor ends below everything we drew so the screen's scroll height is sane.
        ImGui.SetCursorScreenPos(new Vector2(contentPos.X, contentPos.Y + contentSize.Y));
    }

    // ---- chat column -----------------------------------------------------------------------

    private void DrawChat(TwitchRect rect, float scale)
    {
        if (rect.W <= 4f || rect.H <= 4f) return;
        var dl = ImGui.GetWindowDrawList();
        var s = MathF.Max(0.01f, scale);
        var pad = 8f * s;
        var lineH = ImGui.GetTextLineHeight();

        // Card background + hairline.
        dl.AddRectFilled(new Vector2(rect.X, rect.Y), new Vector2(rect.Right, rect.Bottom),
            TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Track, 0.35f)), 10f * s);
        var outline = TabletChrome.OutlineFor();
        dl.AddRect(new Vector2(rect.X, rect.Y), new Vector2(rect.Right, rect.Bottom),
            TabletChrome.GuiColor(outline.Hairline), 10f * s, ImDrawFlags.RoundCornersAll, 1.5f * s);

        // Heading: the channel login (or "Chat").
        var heading = TwitchScreenCore.ChatHeading(_target.Kind == TwitchTarget.LinkKind.Live ? _target.Id : _chat?.Channel);
        dl.AddText(new Vector2(rect.X + pad, rect.Y + pad * 0.6f), TabletChrome.GuiColor(TabletChrome.Muted), heading);
        var listTop = rect.Y + pad * 0.6f + lineH + pad * 0.4f;

        // Chat lines: plain text, one line per entry (truncated with an ellipsis to the column
        // width). The ring is a snapshot copy; no allocation beyond the line strings.
        var entries = _chat?.Snapshot() ?? Array.Empty<TwitchChatClient.Entry>();
        if (entries.Length == 0)
        {
            var empty = _chat is null ? "Chat is unavailable in this build." : TwitchScreenCore.ChatEmpty;
            dl.AddText(new Vector2(rect.X + pad, listTop), TabletChrome.GuiColor(TabletChrome.Muted), empty);
            return;
        }

        var lineTexts = new string[entries.Length];
        for (var i = 0; i < entries.Length; i++)
            lineTexts[i] = TwitchScreenCore.FormatLine(entries[i].Line, entries[i].IsBanner);

        // Plain text, newest at the bottom: the visible window is the last N lines that fit the
        // column. Reduced motion: the window snaps as lines arrive (no animation), and with no
        // scrollbar of our own the list always shows the newest lines (the view is at the
        // bottom by construction).
        var listH = MathF.Max(1f, rect.Bottom - listTop - pad * 0.4f);
        var maxLines = Math.Max(1, (int)(listH / lineH));
        var start = Math.Max(0, entries.Length - maxLines);

        for (var row = 0; row < maxLines && start + row < entries.Length; row++)
        {
            var idx = start + row;
            var entry = entries[idx];
            var color = entry.IsBanner ? TabletChrome.Accent
                : entry.Line.IsBroadcaster ? TabletChrome.Accent
                : TabletChrome.Text;
            var y = listTop + row * lineH;
            dl.AddText(new Vector2(rect.X + pad, y), TabletChrome.GuiColor(color),
                Fit(lineTexts[idx], rect.W - pad * 2f));
        }
    }

    // ---- video card + chip + audio-only line ------------------------------------------------

    private void DrawVideo(TwitchScreenLayout.Layout layout, float scale)
    {
        var rect = layout.Video;
        if (rect.W <= 4f || rect.H <= 4f) return;
        var dl = ImGui.GetWindowDrawList();
        var s = MathF.Max(0.01f, scale);
        var min = new Vector2(rect.X, rect.Y);
        var max = new Vector2(rect.Right, rect.Bottom);

        // Card backdrop.
        dl.AddRectFilled(min, max, TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Body, 1f)), 10f * s);

        // A frame when the supervisor has one and the state is Playing.
        var hasFrame = _videoState == TwitchVideoState.Playing && TryUploadFrame();
        if (hasFrame && _frameTexture is { } tex)
        {
            dl.AddImage(tex.Handle, min, max);
        }
        else
        {
            var status = TwitchScreenCore.VideoStatus(_videoState);
            if (TwitchScreenCore.ShouldDrawAudioOnlyLine(_videoState)) status = TwitchScreenCore.AudioOnlyLine;
            if (!string.IsNullOrEmpty(status))
            {
                var tw = ImGui.CalcTextSize(status).X;
                var th = ImGui.GetTextLineHeight();
                dl.AddText(new Vector2(min.X + MathF.Max(8f * s, (rect.W - tw) * 0.5f), min.Y + (rect.H - th) * 0.5f),
                    TabletChrome.GuiColor(TwitchScreenCore.ShouldDrawAudioOnlyLine(_videoState) ? TabletChrome.Accent : TabletChrome.Muted),
                    Fit(status, rect.W - 16f * s));
            }
        }

        // Outline.
        var outline = TabletChrome.OutlineFor();
        dl.AddRect(min, max, TabletChrome.GuiColor(outline.Hairline), 10f * s, ImDrawFlags.RoundCornersAll, 1.5f * s);

        // "Subscriber-only" chip over the top-left of the card.
        if (TwitchScreenCore.ShowsSubscriberChip(_lookup))
        {
            var chipText = TwitchScreenCore.SubscriberOnlyChip;
            var cw = ImGui.CalcTextSize(chipText).X + 12f * s;
            var ch = ImGui.GetTextLineHeight() + 6f * s;
            var cm = new Vector2(rect.X + 8f * s, rect.Y + 8f * s);
            dl.AddRectFilled(cm, cm + new Vector2(cw, ch), TabletChrome.GuiColor(TabletChrome.AccentDim), 6f * s);
            dl.AddText(new Vector2(cm.X + 6f * s, cm.Y + 3f * s), TabletChrome.GuiColor(TabletChrome.Text), chipText);
        }
        else
        {
            // The channel fact line sits at the bottom edge of the card (muted, small): the
            // lookup's display name/viewers/title when it answered, else the resolved video facts.
            var facts = TwitchScreenCore.LookupFacts(_lookup);
            if (facts.Length == 0) facts = _videoFacts;
            if (facts.Length > 0)
            {
                dl.AddText(new Vector2(rect.X + 8f * s, rect.Bottom - ImGui.GetTextLineHeight() - 6f * s),
                    TabletChrome.GuiColor(TabletChrome.Muted), Fit(facts, rect.W - 16f * s));
            }
        }

        // The video error line (a failed resolve) under the card's own status when Failed.
        if (_videoState == TwitchVideoState.Failed && !string.IsNullOrEmpty(_videoError))
        {
            dl.AddText(new Vector2(rect.X, rect.Bottom + 2f * s), TabletChrome.GuiColor(TabletChrome.Accent),
                Fit(_videoError, rect.W));
        }
    }

    /// <summary>Upload a fresh frame when the supervisor has one and the 30 fps budget allows.
    /// Returns true when a texture is ready to draw this frame.</summary>
    private bool TryUploadFrame()
    {
        if (_supervisor is null || _textures is null) return false;
        var now = Environment.TickCount64;
        // At most 30 uploads a second (TwitchVideoPlan.UploadDue); between uploads the last
        // texture is drawn as-is.
        if (!TwitchVideoPlan.UploadDue(now, _lastUploadMs)) return _frameTexture is not null;

        var (w, h) = MpvSupervisor.Canvas;
        if (w <= 0 || h <= 0) return _frameTexture is not null;
        var bytes = w * h * 4;
        if (_frameUpload is null || _frameUpload.Length < bytes) _frameUpload = new byte[bytes];
        if (!_supervisor.TryCopyLatestFrame(_frameUpload)) return _frameTexture is not null;

        try
        {
            // mpv renders BGRA; the raw texture spec is RGBA, so swap R and B in place on the
            // upload copy (the source snapshot is untouched).
            for (var i = 0; i + 3 < bytes; i += 4)
            {
                (_frameUpload[i], _frameUpload[i + 2]) = (_frameUpload[i + 2], _frameUpload[i]);
            }
            var next = _textures.CreateFromRaw(RawImageSpecification.Rgba32(w, h), _frameUpload, "wb-twitch-video");
            _frameTexture?.Dispose();
            _frameTexture = next;
            _lastUploadMs = now;
        }
        catch (Exception e)
        {
            Log($"twitch video frame upload failed: {e.GetType().Name}: {e.Message}");
        }
        return _frameTexture is not null;
    }

    // ---- volume strip -----------------------------------------------------------------------

    private void DrawVolume(TwitchRect rect, float scale)
    {
        if (rect.W <= 4f || rect.H <= 4f) return;
        var dl = ImGui.GetWindowDrawList();
        var s = MathF.Max(0.01f, scale);
        var lineH = ImGui.GetTextLineHeight();
        var label = "Volume";
        dl.AddText(new Vector2(rect.X, rect.Y + (rect.H - lineH) * 0.5f), TabletChrome.GuiColor(TabletChrome.Muted), label);
        var labelW = ImGui.CalcTextSize(label).X + 8f * s;
        var pctSample = "100%";
        var pctW = ImGui.CalcTextSize(pctSample).X + 8f * s;
        var sliderW = MathF.Max(20f, rect.W - labelW - pctW);
        var sliderP = new Vector2(rect.X + labelW, rect.Y);
        DrawVolumeSlider(dl, sliderP, sliderW, rect.H, "##twitch-volume", s);
    }

    private void DrawVolumeSlider(ImDrawListPtr dl, Vector2 p, float w, float h, string id, float scale)
    {
        ImGui.SetCursorScreenPos(p);
        ImGui.InvisibleButton(id, new Vector2(w, h));
        if (ImGui.IsItemActive())
        {
            var mouseX = ImGui.GetIO().MousePos.X;
            Volume = Math.Clamp((mouseX - p.X) / MathF.Max(1f, w), 0f, 1f);
        }
        var hovered = ImGui.IsItemHovered();
        if (hovered) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);

        var y0 = p.Y + h * 0.5f - 3f * scale;
        var y1 = p.Y + h * 0.5f + 3f * scale;
        dl.AddRectFilled(new Vector2(p.X, y0), new Vector2(p.X + w, y1), TabletChrome.GuiColor(TabletChrome.Track), 3f * scale);
        var fillW = MathF.Max(0f, w * _volume);
        if (fillW > 0f)
            dl.AddRectFilled(new Vector2(p.X, y0), new Vector2(p.X + fillW, y1), TabletChrome.GuiColor(TabletChrome.Accent), 3f * scale);
        var knobR = 6f * scale;
        var knobX = p.X + Math.Clamp(_volume * w, 0f, w);
        dl.AddCircleFilled(new Vector2(knobX, p.Y + h * 0.5f), knobR,
            TabletChrome.GuiColor(hovered || ImGui.IsMouseDown(ImGuiMouseButton.Left) ? TabletChrome.Text : TabletChrome.Accent));

        var pct = $"{MathF.Round(_volume * 100f)}%";
        dl.AddText(new Vector2(p.X + w + 8f * scale, p.Y + (h - ImGui.GetTextLineHeight()) * 0.5f),
            TabletChrome.GuiColor(TabletChrome.Muted), pct);
    }

    // ---- support pills ----------------------------------------------------------------------

    private void DrawPills(TwitchRect row, float scale)
    {
        var s = MathF.Max(0.01f, scale);
        var login = _target.Kind == TwitchTarget.LinkKind.Live ? _target.Id
            : string.IsNullOrEmpty(_lookupChannel) ? null : _lookupChannel;
        var pills = TwitchScreenCore.Pills(login ?? string.Empty, _lookup);
        if (pills.Count == 0) return;

        var dl = ImGui.GetWindowDrawList();
        var lineH = ImGui.GetTextLineHeight();
        var labels = new float[pills.Count];
        for (var i = 0; i < pills.Count; i++)
            labels[i] = ImGui.CalcTextSize(pills[i].ShortLabel).X;

        var rects = TwitchScreenLayout.PillRects(row, labels, s);
        for (var i = 0; i < rects.Count; i++)
        {
            var r = rects[i];
            var pMin = new Vector2(r.X, r.Y);
            var pMax = new Vector2(r.Right, r.Bottom);
            var hovered = row.Contains(ImGui.GetIO().MousePos.X, ImGui.GetIO().MousePos.Y)
                && r.Contains(ImGui.GetIO().MousePos.X, ImGui.GetIO().MousePos.Y);
            var fill = hovered ? TabletChrome.Accent : TabletChrome.Track;
            dl.AddRectFilled(pMin, pMax, TabletChrome.GuiColor(fill), r.H * 0.5f);
            var outline = TabletChrome.OutlineFor();
            dl.AddRect(pMin, pMax, TabletChrome.GuiColor(outline.Hairline), r.H * 0.5f, ImDrawFlags.RoundCornersAll, 1.5f * s);
            var tw = ImGui.CalcTextSize(pills[i].ShortLabel).X;
            dl.AddText(new Vector2(r.X + (r.W - tw) * 0.5f, r.Y + (r.H - lineH) * 0.5f),
                TabletChrome.GuiColor(TabletChrome.Text), pills[i].ShortLabel);
        }

        // Click-to-open: ONE InvisibleButton over the row, hit-tested against the pill rects.
        // The link is opened with the shell (click only — never auto-opened).
        ImGui.SetCursorScreenPos(new Vector2(row.X, row.Y));
        if (ImGui.InvisibleButton("##twitch-support-pills", new Vector2(MathF.Max(1f, row.W), MathF.Max(1f, row.H))))
        {
            var m = ImGui.GetIO().MousePos;
            var hit = TwitchScreenLayout.PillHit(rects, m.X, m.Y);
            if (hit >= 0 && hit < pills.Count)
                OpenExternalLink(pills[hit].Url);
        }
    }

    // ---- resolve + lookup pump ----------------------------------------------------------------

    private void PumpVideos()
    {
        // Video resolve result (background → draw thread).
        var videoTask = _videoPublish;
        if (videoTask.Task.IsCompleted)
        {
            _videoPublish = new TaskCompletionSource<TwitchVideoResolveOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (videoTask.Task.IsCompletedSuccessfully)
            {
                var outcome = videoTask.Task.Result;
                if (outcome.Ok && outcome.Resolved is { } resolved)
                {
                    _video = resolved;
                    _videoFacts = TwitchTestRowCore.DescribeResolved(_target,
                        new TwitchResolved(resolved.Url, resolved.Acodec, resolved.Ext, resolved.DurationSeconds,
                            resolved.Title, resolved.Protocol));
                    _videoState = TwitchVideoState.Loading;
                    try { _supervisor?.Start(); _supervisor?.Play(resolved.Url); } catch (Exception e) { Log($"twitch video play threw: {e.Message}"); }
                }
                else
                {
                    _video = null;
                    _videoState = TwitchVideoState.Failed;
                    _videoError = TwitchTestRowCore.OutcomeCopy(outcome.Error);
                    Log($"twitch video resolve failed: {outcome.Error} {outcome.StderrTail}");
                }
            }
        }

        // Reflect the supervisor's state into the card's state machine.
        if (_supervisor is not null && _videoState != TwitchVideoState.Failed)
        {
            if (_supervisor.IsAudioOnly) _videoState = TwitchVideoState.AudioOnly;
            else if (_supervisor.IsAvailable && _video is not null && _videoState is TwitchVideoState.Loading or TwitchVideoState.Playing)
                _videoState = _supervisor.State == MpvCore.SupervisorState.Starting ? TwitchVideoState.Loading : TwitchVideoState.Playing;
            else if (!_supervisor.IsAvailable && _supervisor.State == MpvCore.SupervisorState.Disabled && _video is not null)
                _videoState = TwitchVideoState.Unavailable;
        }
        else if (_supervisor is null && _video is not null)
        {
            _videoState = TwitchVideoState.Unavailable;
        }

        // Audio resolve result (of record).
        var audioTask = _audioPublish;
        if (audioTask.Task.IsCompleted)
        {
            _audioPublish = new TaskCompletionSource<TwitchResolveOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (audioTask.Task.IsCompletedSuccessfully)
            {
                var outcome = audioTask.Task.Result;
                if (outcome.Ok && outcome.Resolved is { } resolved)
                {
                    _audio = resolved;
                    try
                    {
                        if (TwitchTestRow.PlaybackHost is { IsAvailable: true } host) host.Play(_target, resolved);
                    }
                    catch (Exception e) { Log($"twitch audio play threw: {e.Message}"); }
                }
                else
                {
                    _audio = null;
                    _audioError = TwitchTestRowCore.OutcomeCopy(outcome.Error);
                }
            }
        }
    }

    private void PumpLookup()
    {
        var task = _lookupPublish;
        if (!task.Task.IsCompleted) return;
        _lookupPublish = new TaskCompletionSource<(int Request, TwitchSupportResult Result)>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!task.Task.IsCompletedSuccessfully) return;
        var (request, result) = task.Task.Result;
        if (request != _lookupRequestId) return;
        _lookup = result;
        _supportCache.Put(_lookupChannel, result);
    }

    /// <summary>Start resolving the pasted link: parse it, run the video resolve (yt-dlp video
    /// selector), the audio resolve (the shared audio resolver) and the channel lookup (GQL)
    /// in parallel on background tasks; each publishes its immutable outcome to its slot and
    /// the draw thread applies it (request-id guarded).</summary>
    public void ResolveLink(string draft)
    {
        var normalized = TwitchTestRowCore.NormalizeDraft(draft);
        _draft = normalized;
        if (normalized.Length == 0) return;

        CancelResolves();
        var target = TwitchTarget.Parse(normalized);
        if (target.Kind == TwitchTarget.LinkKind.NotTwitch)
        {
            _target = TwitchTarget.NotTwitch;
            _video = null;
            _videoState = TwitchVideoState.Failed;
            _videoError = TwitchTestRowCore.NotTwitchCopy;
            _audio = null;
            _audioError = TwitchTestRowCore.NotTwitchCopy;
            return;
        }

        _target = target;
        _video = null;
        _videoState = TwitchVideoState.Resolving;
        _videoError = string.Empty;
        _videoFacts = string.Empty;
        _audio = null;
        _audioError = string.Empty;
        _lookup = null;

        // Stop whatever the previous link was playing on the video card (the supervisor keeps
        // the player alive for the next load); the audio of record is replaced by the new one.
        try { _supervisor?.Stop(); } catch { }

        // 1. Audio resolve (the audio of record) — starts FIRST so the channel joins after it.
        var audioRequest = ++_audioRequestId;
        var audioCts = new CancellationTokenSource();
        _audioCts = audioCts;
        var audioResolver = _audioResolver;
        var audioToken = audioCts.Token;
        var audioSink = _audioPublish;
        _ = Task.Run(async () =>
        {
            TwitchResolveOutcome outcome;
            try
            {
                outcome = audioResolver is null
                    ? new TwitchResolveOutcome(null, TwitchError.YtDlpMissing, false, false, "no audio resolver")
                    : await audioResolver.ResolveAsync(target, audioToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception e)
            {
                outcome = new TwitchResolveOutcome(null, TwitchError.ExtractorBroken, false, false, $"resolver threw: {e.Message}");
            }
            audioSink.TrySetResult(outcome);
        });

        // 2. Video resolve (video selector).
        var videoRequest = ++_videoRequestId;
        var videoCts = new CancellationTokenSource();
        _videoCts = videoCts;
        var videoResolver = _videoResolver;
        var videoToken = videoCts.Token;
        var videoSink = _videoPublish;
        _ = Task.Run(async () =>
        {
            TwitchVideoResolveOutcome outcome;
            try
            {
                outcome = videoResolver is null
                    ? new TwitchVideoResolveOutcome(null, TwitchError.YtDlpMissing, false, false, "no video resolver")
                    : await videoResolver.ResolveAsync(target, videoToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception e)
            {
                outcome = new TwitchVideoResolveOutcome(null, TwitchError.ExtractorBroken, false, false, $"resolver threw: {e.Message}");
            }
            videoSink.TrySetResult(outcome);
        });


        // 3. Join the chat for a live channel (anonymous IRC read; the chat column shows
        // nothing useful for a VOD/clip). Leaving a previous channel first is the service's job.
        var login = target.Kind == TwitchTarget.LinkKind.Live ? target.Id.ToLowerInvariant() : null;
        if (login is not null)
        {
            try { _chat?.Join(login); } catch (Exception e) { Log($"twitch chat join threw: {e.Message}"); }

            if (_supportCache.TryGet(login, out var cached) && cached is not null)
            {
                _lookup = cached;
                _lookupChannel = login;
            }
            else
            {
                var lookupRequest = ++_lookupRequestId;
                var lookupCts = new CancellationTokenSource();
                _lookupCts = lookupCts;
                var gql = _gql;
                var lookupToken = lookupCts.Token;
                var lookupSink = _lookupPublish;
                _lookupChannel = login;
                _ = Task.Run(async () =>
                {
                    TwitchSupportResult result;
                    try
                    {
                        result = gql is null
                            ? TwitchSupportResult.Failed(login, "no lookup client")
                            : await gql.LookupAsync(login, lookupToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { return; }
                    catch (Exception e)
                    {
                        result = TwitchSupportResult.Failed(login, $"lookup threw: {e.GetType().Name}");
                    }
                    lookupSink.TrySetResult((lookupRequest, result));
                });
            }
        }
    }

    private void CancelResolves()
    {
        try { _videoCts?.Cancel(); } catch { }
        try { _videoCts?.Dispose(); } catch { }
        _videoCts = null;
        _videoRequestId++;

        try { _audioCts?.Cancel(); } catch { }
        try { _audioCts?.Dispose(); } catch { }
        _audioCts = null;
        _audioRequestId++;

        try { _lookupCts?.Cancel(); } catch { }
        try { _lookupCts?.Dispose(); } catch { }
        _lookupCts = null;
        _lookupRequestId++;
    }

    // ---- helpers -----------------------------------------------------------------------------

    /// <summary>Open a link in the system browser via the shell. Click-triggered only (never
    /// called from a draw/auto path). The URL is always an https link that came through
    /// <see cref="TwitchSupportLinks"/> (allowlisted) or the Subscribe route.</summary>
    private void OpenExternalLink(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo { FileName = url, UseShellExecute = true };
            System.Diagnostics.Process.Start(psi);
            Log($"twitch support link opened: {url}");
        }
        catch (Exception e)
        {
            Log($"twitch support link open failed: {e.GetType().Name}: {e.Message}");
        }
    }

    private void Log(string message)
    {
        try { _log?.Info(message); } catch { }
    }

    /// <summary>Truncate to fit the pixel width with an ellipsis.</summary>
    private static string Fit(string? text, float maxWidth)
    {
        if (string.IsNullOrEmpty(text)) return "—";
        if (ImGui.CalcTextSize(text!).X <= maxWidth) return text!;
        const string ell = "…";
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

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelResolves();
        try { _frameTexture?.Dispose(); } catch { }
        _frameTexture = null;
        try { _chat?.Leave(); } catch { }
        try { _supervisor?.Stop(); } catch { }
    }
}
