using Dalamud.Bindings.ImGui;
using System.Numerics;

namespace WardrobeBridge.Ui;

/// <summary>
/// In-tablet review card for an incoming "send a mod to a friend" offer: the receiver's
/// Accept / Decline sheet, opened from the messenger's transfer pill (never auto-accepted).
///
/// Follows the ProfileCard recipe exactly: centred card over the tablet, drop shadow, the
/// shell theme's card style (liquid 0.74 alpha / glass 0.84 / opaque Surface otherwise), the
/// four dim bands AROUND the card (never over it), FloatingWindowRects so the bezel drag can
/// not start on the card, and a click outside closes it. Shows the offer's name/author, size,
/// file count and the storage-cap line BEFORE Accept: an offer over the receiver's cap says
/// so plainly (the cap is never silently raised; the app's receiver would refuse it).
///
/// The copy comes from the pure <see cref="Security.TransferCardModel"/>; this class only
/// draws it and routes Accept / Decline back to the messenger.
/// </summary>
internal sealed class TransferCard
{
    private const float LiquidCardAlpha = 0.74f;
    private const float GlassCardAlpha = 0.84f;

    /// <summary>The model the draw path reads (peer → open offer).</summary>
    public Security.TransferCardModel Model { get; } = new();

    /// <summary>Live receiver storage facts for the cap line (set each frame by the panel
    /// from Configuration.SyncStorageCapBytes + the sync store's cache bytes).</summary>
    public Func<(long CapBytes, long CacheBytes)> Storage { get; set; } = static () => (0, 0);

    /// <summary>Accept / Decline callbacks: the panel routes them to MessengerService
    /// (AcceptTransfer / DeclineTransfer — the receiver side of the control plane).</summary>
    public Action<string>? Accept { get; set; }
    public Action<string>? Decline { get; set; }

    /// <summary>The messenger, read for the current transfer state (the card closes when the
    /// offer it was opened for is no longer OfferedIn).</summary>
    public MessengerService? Messenger { get; set; }

    /// <summary>Draw the card over the tablet screen (call after the app screen, next to the
    /// profile card). Returns nothing; a card is shown only while a peer has an open card
    /// AND their transfer is still the offer it was opened for.</summary>
    public void Draw(Vector2 screenPos, Vector2 screenSize, float scale)
    {
        foreach (var peer in OpenPeers())
        {
            var offer = Model.ForPeer(peer);
            if (offer is null) continue;
            var state = Messenger?.TransferStateOf(peer) ?? Security.TransferState.State.Idle;
            var currentTx = Messenger?.TransferIdOf(peer);
            if (Model.ShouldClose(peer, state, currentTx))
            {
                Model.Close(peer);
                continue;
            }
            DrawOne(offer, screenPos, screenSize, scale);
            break; // one card at a time (a peer's open offer is the one being reviewed)
        }
    }

    private List<string> OpenPeers()
    {
        // The model is peer-keyed; a card is open for whichever peer the panel last opened.
        // The panel opens via Model.Open(offer) and reads back here.
        var result = new List<string>();
        var open = Model.OpenPeer;
        if (open is not null) result.Add(open);
        return result;
    }

    private void DrawOne(Security.TransferCardModel.Offer offer, Vector2 screenPos, Vector2 screenSize, float scale)
    {
        var previousTheme = TabletChrome.Theme;
        TabletChrome.SetTheme(TabletChrome.ShellTheme);
        try
        {
            var cardW = screenSize.X * 0.66f;
            var cardH = screenSize.Y * 0.62f;
            var cardMin = new Vector2(screenPos.X + (screenSize.X - cardW) * 0.5f, screenPos.Y + (screenSize.Y - cardH) * 0.5f);
            var cardMax = cardMin + new Vector2(cardW, cardH);
            FloatingWindowRects.Add(cardMin, cardMax);

            var mouse = ImGui.GetMousePos();
            var insideCard = mouse.X >= cardMin.X && mouse.X <= cardMax.X && mouse.Y >= cardMin.Y && mouse.Y <= cardMax.Y;
            if (!insideCard && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            {
                Model.Close(offer.Peer);
                return;
            }

            // Dim the rest of the screen behind the card: the foreground list renders above
            // every window, so clip to the four bands AROUND the card (never over the card).
            var dl = ImGui.GetForegroundDrawList();
            var screenMax = screenPos + screenSize;
            dl.PushClipRect(screenPos, new Vector2(screenMax.X, cardMin.Y));
            dl.AddRectFilled(screenPos, screenMax, 0xB0000000u);
            dl.PopClipRect();
            dl.PushClipRect(new Vector2(screenPos.X, cardMax.Y), screenMax);
            dl.AddRectFilled(screenPos, screenMax, 0xB0000000u);
            dl.PopClipRect();
            dl.PushClipRect(new Vector2(screenPos.X, cardMin.Y), new Vector2(cardMin.X, cardMax.Y));
            dl.AddRectFilled(screenPos, screenMax, 0xB0000000u);
            dl.PopClipRect();
            dl.PushClipRect(new Vector2(cardMax.X, cardMin.Y), new Vector2(screenMax.X, cardMax.Y));
            dl.AddRectFilled(screenPos, screenMax, 0xB0000000u);
            dl.PopClipRect();

            DrawCard(offer, scale, cardMin, cardW, cardH);
        }
        finally
        {
            TabletChrome.SetTheme(previousTheme);
        }
    }

    private void DrawCard(Security.TransferCardModel.Offer offer, float scale, Vector2 cardMin, float cardW, float cardH)
    {
        var pad = 22f * scale;
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.SetNextWindowPos(cardMin, ImGuiCond.Always);
        ImGui.SetNextWindowSize(new Vector2(cardW, cardH), ImGuiCond.Always);
        ImGui.PushStyleColor(ImGuiCol.ChildBg, TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Surface, 0f)));
        ImGui.PushStyleColor(ImGuiCol.WindowBg, TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Surface, 0f)));
        ImGui.PushStyleColor(ImGuiCol.Border, TabletChrome.GuiColor(TabletChrome.WithAlpha(TabletChrome.Surface, 0f)));
        var (baseColors, baseVars) = TabletChrome.StyleDepth();
        try
        {
            var open = ImGui.Begin("##transfer-card", ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoSavedSettings
                                                         | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
            var wdl = ImGui.GetWindowDrawList();
            var cardMax = cardMin + new Vector2(cardW, cardH);
            var radius = 16f * scale;

            // Shadow + card surface + border, exactly the ProfileCard recipe.
            wdl.AddRectFilled(cardMin + new Vector2(0f, 6f * scale), cardMax + new Vector2(0f, 6f * scale), 0x77000000u, radius);
            var theme = TabletChrome.Theme;
            if (theme.IsLiquid)
            {
                var surf = theme.Surface;
                wdl.AddRectFilled(cardMin, cardMax, ImGui.ColorConvertFloat4ToU32(new Vector4(surf.X, surf.Y, surf.Z, LiquidCardAlpha)), radius);
                wdl.AddRect(cardMin + new Vector2(1f, 1f), cardMax - new Vector2(1f, 1f), ImGui.ColorConvertFloat4ToU32(new Vector4(0f, 0f, 0f, 0.22f)), radius, ImDrawFlags.RoundCornersBottom, 1.5f * scale);
                wdl.AddRect(cardMin, cardMax, ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 1f, 0.18f)), radius, ImDrawFlags.RoundCornersAll, 1f);
            }
            else if (theme.IsGlass)
            {
                var surf = theme.Surface;
                wdl.AddRectFilled(cardMin, cardMax, ImGui.ColorConvertFloat4ToU32(new Vector4(surf.X, surf.Y, surf.Z, GlassCardAlpha)), radius);
                wdl.AddRectFilledMultiColor(cardMin, cardMax,
                    ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 1f, 0.12f)),
                    ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 1f, 0.06f)),
                    ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 1f, 0f)),
                    ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 1f, 0f)));
                wdl.AddRect(cardMin, cardMax, ImGui.ColorConvertFloat4ToU32(new Vector4(TabletChrome.Track.X, TabletChrome.Track.Y, TabletChrome.Track.Z, 0.5f)), radius, ImDrawFlags.RoundCornersAll, 1f);
            }
            else
            {
                wdl.AddRectFilled(cardMin, cardMax, ImGui.ColorConvertFloat4ToU32(TabletChrome.Surface), radius);
                wdl.AddRect(cardMin, cardMax, ImGui.ColorConvertFloat4ToU32(new Vector4(TabletChrome.Track.X, TabletChrome.Track.Y, TabletChrome.Track.Z, 0.5f)), radius, ImDrawFlags.RoundCornersAll, 1f);
            }

            if (!open)
                return;
            ImGui.SetWindowFontScale(1f);
            var activeFontPx = MathF.Max(1f, ImGui.GetFontSize());
            var baseFs = (20f * (scale / 1.3f)) / activeFontPx;
            ImGui.SetWindowFontScale(baseFs);

            var (cap, cache) = Storage();
            var copy = Security.TransferCardModel.Describe(offer, cap, cache);
            var contentX = cardMin.X + pad;
            var contentW = cardW - pad * 2f;
            var y = cardMin.Y + pad;

            // Header: "Mod transfer" eyebrow.
            ImGui.SetWindowFontScale(baseFs * 0.8f);
            wdl.AddText(new Vector2(contentX, y), TabletChrome.GuiColor(TabletChrome.Muted), "MOD TRANSFER");
            y += ImGui.GetTextLineHeight() + 6f * scale;

            // Mod name + author.
            ImGui.SetWindowFontScale(baseFs * 1.25f);
            wdl.AddText(new Vector2(contentX, y), TabletChrome.GuiColor(TabletChrome.Text), copy.Title);
            y += ImGui.GetTextLineHeight() + 4f * scale;

            // Files + size.
            ImGui.SetWindowFontScale(baseFs);
            wdl.AddText(new Vector2(contentX, y), TabletChrome.GuiColor(TabletChrome.Muted), copy.Detail);
            y += ImGui.GetTextLineHeight() + 14f * scale;

            // Storage line: the requirement BEFORE Accept. Over the cap reads emphatically
            // (a plain warning tone, not a refusal: the user can decline or raise the cap).
            ImGui.SetWindowFontScale(baseFs * 0.9f);
            ImGui.PushTextWrapPos(contentX + contentW);
            var capCol = copy.Fits ? TabletChrome.GuiColor(TabletChrome.Muted) : TabletChrome.GuiColor(TabletChrome.Accent);
            ImGui.SetCursorScreenPos(new Vector2(contentX, y));
            ImGui.PushStyleColor(ImGuiCol.Text, capCol);
            ImGui.TextWrapped(copy.CapLine);
            ImGui.PopStyleColor();
            ImGui.PopTextWrapPos();
            var capLineBottom = ImGui.GetCursorScreenPos().Y;
            y = capLineBottom + 10f * scale;

            // Footer buttons: Decline (ghost) + Accept (accent), bottom row inside the card.
            var btnH = 30f * scale;
            var btnW = (contentW - 10f * scale) * 0.5f;
            var btnY = cardMax.Y - pad - btnH;
            DrawButton(new Vector2(contentX, btnY), new Vector2(btnW, btnH), "Decline", false, scale,
                () =>
                {
                    Model.Close(offer.Peer);
                    Decline?.Invoke(offer.Peer);
                });
            DrawButton(new Vector2(contentX + btnW + 10f * scale, btnY), new Vector2(btnW, btnH), "Accept", true, scale,
                () =>
                {
                    Model.Close(offer.Peer);
                    Accept?.Invoke(offer.Peer);
                });
        }
        finally
        {
            if (ImGui.Begin("##transfer-card"))
                ImGui.End();
            ImGui.PopStyleColor(3);
            ImGui.PopStyleVar();
            TabletChrome.RestoreStyleDepth(baseColors, baseVars, "TransferCard");
        }
    }

    private static void DrawButton(Vector2 pos, Vector2 size, string label, bool accent, float scale, Action onClick)
    {
        var dl = ImGui.GetWindowDrawList();
        ImGui.SetCursorScreenPos(pos);
        var clicked = ImGui.InvisibleButton($"##tc-{label}", size);
        var hovered = ImGui.IsItemHovered();
        if (hovered) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        var r = 8f * scale;
        if (accent)
        {
            var a = TabletChrome.Accent;
            dl.AddRectFilled(pos, pos + size, ImGui.ColorConvertFloat4ToU32(new Vector4(a.X, a.Y, a.Z, hovered ? 0.60f : 0.40f)), r);
            dl.AddRect(pos, pos + size, ImGui.ColorConvertFloat4ToU32(a), r, ImDrawFlags.RoundCornersAll, 1f);
        }
        else
        {
            dl.AddRectFilled(pos, pos + size, ImGui.ColorConvertFloat4ToU32(hovered ? TabletChrome.RowHover : TabletChrome.Surface), r);
            dl.AddRect(pos, pos + size, ImGui.ColorConvertFloat4ToU32(new Vector4(TabletChrome.Track.X, TabletChrome.Track.Y, TabletChrome.Track.Z, 0.8f)), r, ImDrawFlags.RoundCornersAll, 1f);
        }
        var tw = ImGui.CalcTextSize(label).X;
        var lh = ImGui.GetTextLineHeight();
        dl.AddText(new Vector2(pos.X + (size.X - tw) * 0.5f, pos.Y + (size.Y - lh) * 0.5f), TabletChrome.GuiColor(TabletChrome.Text), label);
        if (clicked)
            onClick();
    }
}
