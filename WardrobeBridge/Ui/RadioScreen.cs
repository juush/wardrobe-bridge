using Dalamud.Bindings.ImGui;
using System.Numerics;
using WardrobeBridge.Radio;
using WardrobeBridge.Security;

namespace WardrobeBridge.Ui;

/// <summary>
/// The TV tablet's Overture app: plays the desktop app's Pyre Radio station in game and shows its
/// now-playing line. A pure view over <see cref="RadioService"/> — the service owns the network,
/// decode and playback threads; this class only draws and forwards clicks. Styled with the
/// tablet's palette (TabletChrome) like every other app.
/// </summary>
internal sealed class RadioScreen
{
    private readonly RadioService _radio;
    private readonly RadioSetupPanel? _setup;
    private readonly TwitchTestRow _twitch;
    private readonly MusicRow? _music;
    private readonly TwitchScreen? _twitchScreen;

    // Layout constants in unscaled units, following KupoScreen's U(scale) pattern.
    private const float UnitPx = 1f;
    private const float MarginUnits = 12f;
    private const float GapUnits = 10f;

    public RadioScreen(RadioService radio, RadioSetupPanel? setup = null, TwitchTestRow? twitch = null,
        MusicRow? music = null, TwitchScreen? twitchScreen = null)
    {
        _radio = radio;
        _setup = setup;
        _twitch = twitch ?? new TwitchTestRow(null, null);
        _music = music ?? new MusicRow(null, null);
        _twitchScreen = twitchScreen;
    }

    private static float U(float scale) => UnitPx * scale;
    private static float Margin(float scale) => MarginUnits * U(scale);
    private static float Gap(float scale) => GapUnits * U(scale);

    private static Vector4 TextColor() => TabletChrome.Text;
    private static Vector4 MutedColor() => TabletChrome.Muted;
    private static Vector4 AccentColor() => TabletChrome.Accent;
    private static Vector4 TrackColor() => TabletChrome.Track;
    private static uint Col(Vector4 c) => TabletChrome.GuiColor(c);

    /// <summary>Draws the Radio card inside the app-window content rect. Single vertical layout —
    /// works on the tablet and the narrower phone shape: every width is derived from
    /// contentSize.X, and the vertical rhythm from the scale.</summary>
    public void Draw(Vector2 contentPos, Vector2 contentSize, float scale)
    {
        // Cheap per-frame poll; the service rate-limits to StatusPollInterval.
        _radio.PollStatusIfDue();

        var dl = ImGui.GetWindowDrawList();
        var margin = Margin(scale);
        var gap = Gap(scale);
        var x = contentPos.X + margin;
        var w = MathF.Max(1f, contentSize.X - margin * 2f);
        var y = contentPos.Y + margin;

        var playT = RadioStateMachine.IsActive(_radio.State) ? 1f : 0f;
        // Short fade on the play pill's accent fill (reduced-motion: a fade only, no motion).
        // The global Reduced motion switch makes this a snap too: the fill is at its final
        // colour the frame playback state changes.
        _playFillT = WardrobeBridge.Security.ReducedMotionPolicy.Enabled
            ? playT
            : _playFillT + (playT - _playFillT) * MathF.Min(1f, ImGui.GetIO().DeltaTime / 0.18f);

        // ---- Source tabs: [ Radio | Twitch | Music ] ---------------------------------------
        // Segmented control at the top of the card; the selection snaps instantly (reduced
        // motion — no slide or fade). Radio keeps the player card below; Twitch and Music show
        // their test strips instead.
        y = DrawSourceTabs(dl, x, w, y, scale) + gap;
        if (_tab == 1)
        {
            // ---- Twitch screen --------------------------------------------------------------
            // The full Twitch view (chat column, video card, volume, support pills) when it is
            // wired; without it (a build without the video stack) the old test strip still
            // resolves and plays audio. A paste is forwarded to the screen's own resolve flow.
            if (_twitchScreen is { } screen)
            {
                screen.Draw(new Vector2(x, y), new Vector2(w, contentPos.Y + contentSize.Y - y), scale);
                ImGui.SetCursorScreenPos(new Vector2(contentPos.X, contentPos.Y + contentSize.Y));
                return;
            }
            // Paste a Twitch link, resolve it through the pinned yt-dlp, see the facts.
            y = _twitch.Draw(new Vector2(x, y), w, y, scale);
            y += gap * 0.5f;
            ImGui.SetCursorScreenPos(new Vector2(contentPos.X, MathF.Max(y, contentPos.Y + contentSize.Y)));
            return;
        }
        if (_tab == 2)
        {
            // ---- Music (test) strip ---------------------------------------------------------
            // Paste a YouTube / YouTube Music link, resolve it through the pinned yt-dlp,
            // play the single track through the shared audio pipeline.
            y = (_music ?? new MusicRow(null, null)).Draw(new Vector2(x, y), w, y, scale);
            y += gap * 0.5f;
            ImGui.SetCursorScreenPos(new Vector2(contentPos.X, MathF.Max(y, contentPos.Y + contentSize.Y)));
            return;
        }

        // ---- Optional media setup panel (first Radio open; never gates the player) ---------
        // Additive: rows for the platform's missing components sit above the player; the stream
        // below stays fully usable whether the panel is open, dismissed, or done.
        if (_setup is not null)
            y = _setup.Draw(contentPos, w, y, scale);

        // ---- State line --------------------------------------------------------------------
        // No in-screen "Overture" title (status-bar relocation): the status bar's centre pill
        // already names the app ("radio"), so the state line now starts the card.
        var state = _radio.State;
        dl.AddText(new Vector2(x, y), Col(MutedColor()), RadioStateMachine.StateLine(state));
        y += ImGui.GetTextLineHeight() + gap;

        // ---- Now-playing line (title from status-json.xsl) --------------------------------
        var title = RadioCore.DisplayTitle(_radio.NowPlaying);
        // Truncate with "…" so a long station title never overflows the card width.
        var titleLine = Fit(title, w);
        dl.AddText(new Vector2(x, y), Col(TextColor()), titleLine);
        y += ImGui.GetTextLineHeight() + gap * 0.35f;

        var meta = RadioCore.MetaLine(_radio.NowPlaying);
        if (!string.IsNullOrWhiteSpace(meta))
        {
            dl.AddText(new Vector2(x, y), Col(MutedColor()), Fit(meta, w));
            y += ImGui.GetTextLineHeight() + gap * 0.35f;
        }
        y += gap;

        // ---- Big play/pause pill ----------------------------------------------------------
        var pillH = 44f * U(scale);
        var pillW = MathF.Min(w, 220f * U(scale));
        var pillP = new Vector2(x + (w - pillW) * 0.5f, y);
        var label = RadioStateMachine.IsActive(state) ? "Pause" : "Play";
        DrawPlayPill(dl, pillP, pillW, pillH, label, scale, _playFillT);
        ImGui.SetCursorScreenPos(pillP);
        if (ImGui.InvisibleButton("##radio-play", new Vector2(pillW, pillH)))
        {
            if (RadioStateMachine.IsActive(_radio.State)) _radio.Stop();
            else _radio.Play();
        }
        y += pillH + gap;

        // ---- Volume slider -----------------------------------------------------------------
        var volLabelH = ImGui.GetTextLineHeight();
        dl.AddText(new Vector2(x, y), Col(MutedColor()), "Volume");
        y += volLabelH + gap * 0.25f;

        // The slider + its "%" readout must fit the card width at the narrow phone shape: the
        // readout reserves its own text width plus a gap, the slider takes the rest (capped so it
        // does not stretch ridiculously wide on the tablet).
        var pctSample = "100%";
        var pctW = ImGui.CalcTextSize(pctSample).X + 8f * scale;
        var sliderW = MathF.Min(w - pctW, 260f * U(scale));
        var sliderH = 18f * U(scale);
        var sliderP = new Vector2(x, y);
        DrawVolumeSlider(dl, sliderP, sliderW, sliderH, "##radio-vol", scale);
        y += sliderH + gap;

        // ---- Offline / tuning note ---------------------------------------------------------
        var note = state switch
        {
            RadioState.Stalled => "Couldn't reach the station. Trying again…",
            RadioState.Reconnecting => "Tuning in…",
            RadioState.Connecting => "Tuning in…",
            _ => null,
        };
        if (note is not null)
        {
            dl.AddText(new Vector2(x, y), Col(MutedColor()), Fit(note, w));
            y += ImGui.GetTextLineHeight();
        }

        // ---- Twitch (test) strip (moved into the Twitch tab above) --------------------------
        ImGui.SetCursorScreenPos(new Vector2(contentPos.X, MathF.Max(y, contentPos.Y + contentSize.Y)));
    }

    private int _tab;

    /// <summary>Draws the [ Radio | Twitch | Music ] segmented control and hit-tests a click to
    /// switch tabs. Pure geometry from SegmentedControl; draw uses the shared TabletChrome
    /// tokens. Returns the Y just below the control.</summary>
    private float DrawSourceTabs(ImDrawListPtr dl, float x, float w, float y, float scale)
    {
        const int tabs = 3;
        var h = 26f * U(scale);
        var layout = new SegmentedControl.Layout(new Vector2(x, y), new Vector2(x + w, y + h), tabs);
        var radius = layout.Radius;
        var outline = TabletChrome.OutlineFor();

        // Container: themed track fill + the shared hairline/stroke outline.
        dl.AddRectFilled(layout.Min, layout.Max, Col(TrackColor()), radius);
        dl.AddRect(layout.Min, layout.Max, Col(outline.Hairline), radius, ImDrawFlags.RoundCornersAll, 3f * scale);
        dl.AddRect(layout.Min, layout.Max, Col(outline.Stroke), radius, ImDrawFlags.RoundCornersAll, 1.5f * scale);

        // Highlight on the selected segment (accent tint over the track).
        var (hlMin, hlMax) = layout.Highlight(_tab);
        dl.AddRectFilled(hlMin, hlMax, Col(TabletChrome.WithAlpha(AccentColor(), 0.35f)), h * 0.4f);

        // Dividers between segments (inset quarter-height).
        for (var j = 0; j < tabs - 1; j++)
        {
            var (dvMin, dvMax) = layout.Divider(j);
            dl.AddRectFilled(dvMin, dvMax, Col(TabletChrome.Muted), 0f);
        }

        // Labels centred in each segment.
        var labels = new[] { "Radio", "Twitch", "Music" };
        var th = ImGui.GetTextLineHeight();
        for (var i = 0; i < tabs; i++)
        {
            var (segMin, segMax) = layout.Segment(i);
            var lw = ImGui.CalcTextSize(labels[i]).X;
            dl.AddText(new Vector2(segMin.X + (segMax.X - segMin.X - lw) * 0.5f, y + (h - th) * 0.5f),
                Col(i == _tab ? TextColor() : MutedColor()), labels[i]);
        }

        // Hit-test: click anywhere in the control switches tabs (snap, no animation). The click
        // point is clamped into the rect so a slightly-dragged release still lands on a segment.
        ImGui.SetCursorScreenPos(layout.Min);
        if (ImGui.InvisibleButton("##overture-tabs", new Vector2(w, h)))
        {
            var m = ImGui.GetIO().MousePos;
            var p = new Vector2(Math.Clamp(m.X, layout.Min.X, layout.Max.X), Math.Clamp(m.Y, layout.Min.Y, layout.Max.Y));
            var hit = layout.Hit(p);
            if (hit >= 0 && hit != _tab) _tab = hit;
        }
        return y + h;
    }

    private float _playFillT;

    /// <summary>Truncates <paramref name="text"/> to fit <paramref name="maxWidth"/> with an
    /// ellipsis. Pure measurement via ImGui.CalcTextSize.</summary>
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

    /// <summary>The big play/pause pill: accent fill when active, themed track fill otherwise,
    /// with the shared themed outline (hairline + stroke).</summary>
    private static void DrawPlayPill(ImDrawListPtr dl, Vector2 p, float w, float h, string label, float scale, float accentT)
    {
        var radius = h * 0.5f;
        var outline = TabletChrome.OutlineFor();
        var fill = accentT > 0.01f
            ? TabletChrome.WithAlpha(TabletChrome.Accent, accentT)
            : TabletChrome.Track;
        dl.AddRectFilled(p, p + new Vector2(w, h), Col(fill), radius);
        dl.AddRect(p, p + new Vector2(w, h), Col(outline.Hairline), radius, ImDrawFlags.RoundCornersAll, 3f * scale);
        dl.AddRect(p, p + new Vector2(w, h), Col(outline.Stroke), radius, ImDrawFlags.RoundCornersAll, 1.5f * scale);

        var tw = ImGui.CalcTextSize(label).X;
        var th = ImGui.GetTextLineHeight();
        dl.AddText(new Vector2(p.X + (w - tw) * 0.5f, p.Y + (h - th) * 0.5f), Col(TextColor()), label);
    }

    /// <summary>A themed-volume slider: a track bar with an accent-filled portion and a knob,
    /// driven by an InvisibleButton drag (no native ImGui slider, matching the app's own style).
    /// Click or drag sets the volume 0..1.</summary>
    private void DrawVolumeSlider(ImDrawListPtr dl, Vector2 p, float w, float h, string id, float scale)
    {
        var radius = h * 0.5f;
        ImGui.SetCursorScreenPos(p);
        ImGui.InvisibleButton(id, new Vector2(w, h));

        var vol = _radio.Volume;
        if (ImGui.IsItemActive())
        {
            var mouseX = ImGui.GetIO().MousePos.X;
            var t = Math.Clamp((mouseX - p.X) / MathF.Max(1f, w), 0f, 1f);
            _radio.Volume = t;
            vol = t;
        }
        var hovered = ImGui.IsItemHovered();
        if (hovered) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);

        // Track background
        dl.AddRectFilled(new Vector2(p.X, p.Y + h * 0.5f - 3f * scale), new Vector2(p.X + w, p.Y + h * 0.5f + 3f * scale),
            Col(TrackColor()), 3f * scale);
        // Filled portion in accent
        var fillW = MathF.Max(0f, w * vol);
        if (fillW > 0f)
            dl.AddRectFilled(new Vector2(p.X, p.Y + h * 0.5f - 3f * scale), new Vector2(p.X + fillW, p.Y + h * 0.5f + 3f * scale),
                Col(AccentColor()), 3f * scale);
        // Knob
        var knobR = 6f * scale;
        var knobX = p.X + Math.Clamp(vol * w, 0f, w);
        dl.AddCircleFilled(new Vector2(knobX, p.Y + h * 0.5f), knobR, Col(hovered || ImGui.IsMouseDown(ImGuiMouseButton.Left) ? TextColor() : AccentColor()));

        // Percentage readout to the right of the slider.
        var pct = $"{MathF.Round(vol * 100f)}%";
        dl.AddText(new Vector2(p.X + w + 8f * scale, p.Y + (h - ImGui.GetTextLineHeight()) * 0.5f), Col(MutedColor()), pct);
    }
}
