using System.Numerics;

namespace WardrobeBridge.Security;

/// <summary>
/// The status bar's app-header actions: when an app is open the pill in the top bar shows the
/// app's name with the app's own actions laid out IN LINE beside it (back to home, add, pop
/// out, close, an options/menu slot). The contract is app-agnostic — the shell asks a provider
/// registered for the open app's id for its action list every frame and paints whatever comes
/// back, so apps migrate one at a time without the shell knowing their screens.
///
/// This file is PURE: no ImGui, no Dalamud, no colours. It owns the action model, the
/// per-action geometry (so the bar and the tests agree on where the hit zones are), the
/// bar-slot resolution that hides the actions while the pill is animating away, and the
/// click-routing decision that composes with the notifications panel. Everything the shell
/// needs to draw is a plain value the caller can feed to ImGui.
/// </summary>
public static class AppHeader
{
    /// <summary>The <see cref="AppHeaderAction.Id"/> the shell treats as the app's BACK action:
    /// the left-side pill that means IN-APP back (close the open screen/conversation, return to
    /// the app's selection) — NOT "close the app"/back-to-home (<see cref="CloseId"/> is that,
    /// and the shell closes an app from the centre pill / strip outside-click). The id only
    /// nominates the left slot; the provider's Invoked callback is the app's own navigation.</summary>
    public const string BackId = "back";

    /// <summary>The <see cref="AppHeaderAction.Id"/> the shell treats as the app's options/menu
    /// slot (a later migration); reserved so the shell can size it consistently.</summary>
    public const string OptionsId = "options";

    /// <summary>The <see cref="AppHeaderAction.Id"/> the shell treats as "close the app"
    /// (back to home). Distinct from <see cref="BackId"/>, which is IN-APP back.</summary>
    public const string CloseId = "close";

    /// <summary>
    /// What an action is for. The shell uses the kind for spacing, default priority (a
    /// tidy-back order) and the pill's at-rest state (e.g. an accent outline when a toggle is
    /// active). The kind is advisory: an app may return any action at any position.
    /// </summary>
    public enum ActionKind
    {
        /// <summary>A navigation/creation action (back to home, new message, ...).</summary>
        Primary,
        /// <summary>The app's options/menu slot.</summary>
        Options,
        /// <summary>A state toggle (pop out, ...).</summary>
        Toggle,
        /// <summary>Closes the app and returns to home.</summary>
        Close,
    }

    /// <summary>Which anchor group an action belongs to (see <see cref="AppHeaderAction.Anchor"/>):
    /// None = the classic left-to-right flow after the app-name pill.</summary>
    public enum Anchor
    {
        None,
        Left,
        Right,
    }

    /// <summary>
    /// The SEMANTIC tone of an action's glyph/label — never a colour. Apps express intent
    /// (normal, destructive, emphasised); the renderer maps each tone to a theme token at
    /// draw time so every action picks up the ACTIVE app's font colour (the shell pushes the
    /// per-app palette via TabletChrome.SetTheme around the app draw, and the status bar
    /// draws inside that scope). A provider can therefore never inject a raw colour through
    /// the contract: tones are the only colour-like knob and they resolve to theme tokens.
    /// </summary>
    public enum ActionTone
    {
        /// <summary>Ordinary action: the app's font colour (TabletChrome.Text, the same ink
        /// the app's own content uses).</summary>
        Normal,
        /// <summary>A destructive action (close, delete): the shared muted/emphasis treatment
        /// the bar already uses — still a theme token, never a hardcoded red.</summary>
        Destructive,
        /// <summary>An emphasised / active action (a toggled-on state): the theme accent.</summary>
        Emphasised,
    }

    /// <summary>
    /// One action an open app contributes to the status bar. Immutable: a provider builds the
    /// list every frame from live state (enabled flags change as the app's state changes).
    /// </summary>
    public sealed class AppHeaderAction
    {
        /// <summary>Stable, unique id (lowercase, no spaces): the shell's widget id, the
        /// routing key, and the test handle. Two actions with the same id are malformed.</summary>
        public required string Id { get; init; }

        /// <summary>The visual glyph or label — the "display" text drawn in the action's pill
        /// (e.g. "+", "Pop out", "&lt;"). Either display OR glyph actually draws it; the
        /// renderer uses <see cref="Text"/> for both, identically to the app's own pills.</summary>
        public string Glyph { get; init; } = "";

        /// <summary>Optional label drawn next to the glyph. Usually empty for icon-only
        /// actions; a toggle whose state changes may set it to the state's name.</summary>
        public string? Label { get; init; }

        public ActionKind Kind { get; init; }

        /// <summary>Whether the action currently does anything. Disabled actions still take
        /// layout space and the slot's hit zone, but a click on them is a no-op (the bar must
        /// not fire, and the click must not fall through to the app underneath).</summary>
        public bool Enabled { get; init; } = true;

        /// <summary>Shown while the action is hovered; empty = no tooltip. The renderer only
        /// passes it to ImGui's SetItemTooltip — no ImGui dependency here.</summary>
        public string? Tooltip { get; init; }

        /// <summary>Sort weight, lower first. Actions with equal order keep the provider's
        /// declaration order (a stable sort: OrderBy in .NET is stable).</summary>
        public int Order { get; init; }

        /// <summary>Invoked when the action fires. Null = nothing to do (still laid out and
        /// hit-tested, so the pill's at-rest geometry never jumps).</summary>
        public Action? Invoked { get; init; }

        /// <summary>Semantic tone of the action's glyph/label (NEVER a colour — the renderer
        /// maps it to a TabletChrome theme token at draw time so the action follows the open
        /// app's font colour). Default <see cref="ActionTone.Normal"/>.</summary>
        public ActionTone Tone { get; init; } = ActionTone.Normal;

        /// <summary>Which side of the strip the action is ANCHORED to instead of flowing after
        /// the app-name pill. <see cref="Anchor.None"/> (default) is the classic flow.
        /// <see cref="Anchor.Left"/>: laid out in <see cref="Layout"/>'s left-anchored group
        /// (the <c>leftLimitX</c> parameter — the x just right of the bar's clock pill), which
        /// STARTS exactly at that limit and grows rightward; the group keeps its relative order
        /// (Order-sorted) and its end is clamped to at most the centre pill's left edge minus a
        /// gap so anchored pills never overlap the app-name pill (or the home close capsule
        /// when one exists). <see cref="Anchor.Right"/> mirrors it at the strip's right limit
        /// (<c>rightLimitX</c>): the group ends exactly at the limit, clamped to stay right of
        /// the flow cursor. E.g. Messages anchors "Send mod" plus the sync/transfer pills to
        /// the LEFT so they sit right of the clock pill at the bar's left side.</summary>
        public Anchor Anchor { get; init; } = Anchor.None;

        /// <summary>The single display string the renderer draws (glyph, or glyph + space +
        /// label). Empty when the action is iconless — the renderer still draws the pill.</summary>
        public string Text => string.IsNullOrEmpty(Label) ? Glyph : (string.IsNullOrEmpty(Glyph) ? Label! : Glyph + " " + Label);
    }

    /// <summary>
    /// A module an app registers with the shell: given the app's live state it returns the
    /// actions the bar should show. <c>RequestedHeaderAction</c> is the action the app wants
    /// this frame (a one-shot): <c>Id</c> is the action to run and <c>Is</c> its kind. The app
    /// asks for one when something outside the action's own click path triggers it (e.g. a
    /// keyboard shortcut or a click-through from the app's own hamburger), and the bar fires
    /// it the same frame the action is drawn.
    ///
    /// GetActionList must be cheap: it runs every frame the tablet is open. Returning an empty
    /// list is legal (an app can contribute no actions this frame — e.g. while a modal is up);
    /// returning null is treated the same way. A provider that throws is skipped (a bad app
    /// must not break the bar).
    /// </summary>
    public interface IAppHeaderProvider
    {
        /// <summary>App id this provider is registered for (one provider per app).</summary>
        string AppId { get; }

        /// <summary>The actions this frame, or null/empty for none.</summary>
        IReadOnlyList<AppHeaderAction>? GetActionList(IAppHeaderState state);

        /// <summary>
        /// Optional: the app's one-shot request this frame (an action to fire before its click
        /// path). Default null. The shell checks it after painting.
        /// </summary>
        AppHeaderAction? RequestedHeaderAction => null;
    }

    /// <summary>
    /// The shell's read-only view of the open app handed to
    /// <see cref="IAppHeaderProvider.GetActionList"/>: the app id and the animation flag the
    /// provider may want to hide its actions behind. Pure data so a provider can be tested
    /// without the game.
    /// </summary>
    public sealed class IAppHeaderState
    {
        public required string AppId { get; init; }
        /// <summary>True while the app window is animating (opening/closing): the bar hides
        /// the actions while a transition is in flight. Reduced motion snaps, so the bar
        /// passes false there instead (see <see cref="ActionsHidden"/>).</summary>
        public bool Animating { get; init; }
        /// <summary>The open app's state: whatever the provider's app uses to decide enabled /
        /// visible (conversation selected, pop out active, ...). The shell only passes it
        /// through; the provider reads it. Opaque here on purpose — one contract for every
        /// app.</summary>
        public object? State { get; init; }
        /// <summary>True when the shell is in a COMPACT shape (the phone device shape): the
        /// strip is narrow, so a provider should render icon-only pills (a glyph, no word label)
        /// — the tooltip keeps the words. The shell sets this from the active shape; the
        /// provider decides which of its actions it applies to.</summary>
        public bool IconsOnly { get; init; }
    }

    /// <summary>
    /// True when the bar should hide the action strip: while the app window animates, unless
    /// the user prefers reduced motion (then it snaps — the actions are simply present, no
    /// slide to hide behind). Pure so the bar and the tests agree on the exact rule.
    /// </summary>
    public static bool ActionsHidden(bool animating, bool reducedMotion)
        => animating && !reducedMotion;

    /// <summary>
    /// One laid-out action slot: the action plus its scaled screen-space rect. The bar builds
    /// these by walking the sorted list and the renderer draws from them — so the tests (which
    /// build the same list with the same inputs) and the bar can never disagree about where
    /// the hit zones are.
    /// </summary>
    public readonly record struct Slot(AppHeaderAction Action, Vector2 Min, Vector2 Max, SlotSide Side = SlotSide.Right)
    {
        public Vector2 Size => Max - Min;
        public float Width => Max.X - Min.X;
        public float Height => Max.Y - Min.Y;
        public Vector2 Centre => (Min + Max) * 0.5f;
    }

    /// <summary>
    /// Where a slot sits relative to the app-name pill: LEFT (the back action, so the strip
    /// reads [‹] [name] [+ …]) or RIGHT (the rest, flowing right from the name). The layout
    /// splits the action list by <see cref="IsLeftSide"/> and lays each side out from the
    /// pill's edge; the renderer and the hit test use the slot rects, so the side is only a
    /// label — the geometry is the source of truth.
    /// </summary>
    public enum SlotSide
    {
        Right,
        Left,
    }

    /// <summary>
    /// True when an action belongs LEFT of the app-name pill: the back action (by the reserved
    /// <see cref="BackId"/>, or a caller-nominated left id). Everything else — "+", pop out,
    /// options, and any future action — flows to the RIGHT of the pill.
    /// </summary>
    public static bool IsLeftSide(string? actionId, string? leftId = null)
        => !string.IsNullOrEmpty(actionId) &&
           string.Equals(actionId, leftId ?? BackId, StringComparison.Ordinal);

    /// <summary>
    /// The bar's slot layout: walks the actions and lays each pill out immediately beside the
    /// centre pill, left to right — the app's actions read as one strip with its name rather
    /// than as a second cluster on the far right. <paramref name="barTop"/> is the bar's top Y
    /// (the caller's anchor; the pills are centred vertically in the bar), and the caller's
    /// measured text widths come from ImGui.CalcTextSize so this file needs no font.
    /// Returns one Slot per action, in the order given; callers clamp with
    /// <see cref="FittingCount"/> against the bar's right inset before painting or hit-testing.
    /// </summary>
    public static IReadOnlyList<Slot> Layout(
        IReadOnlyList<AppHeaderAction> actions,
        IReadOnlyList<float> textWidths,
        float barTop,
        float barHeight,
        float centreMaxX,
        float pillH,
        float pillPad,
        float gap)
        => Layout(actions, textWidths, barTop, barHeight, centreMinX: float.NegativeInfinity,
            centreMaxX, pillH, pillPad, gap, leftId: BackId);

    /// <summary>
    /// The side-aware layout: the action list is split by <see cref="IsLeftSide"/> (the back
    /// action — or <paramref name="leftId"/> — rides LEFT of the app-name pill; everything
    /// else flows RIGHT). The left slots grow leftward from <paramref name="centreMinX"/> (the
    /// pill's left edge) and the right slots grow rightward from <paramref name="centreMaxX"/>
    /// (its right edge), so the strip reads [‹] [name] [+ …]. Both sides are centred vertically
    /// on the bar. Slot order in the returned list is the caller's action order (side is
    /// carried on each Slot), so renderer and tests see the same rects either way.
    ///
    /// A negative-infinity <paramref name="centreMinX"/> means "no left side exists" (the
    /// original right-only layout): any left-designated action then just flows right, so a
    /// caller that has no pill-left geometry degrades to the old behaviour.
    ///
    /// <paramref name="leftLimitX"/> is the strip's LEFT anchor point (the x just right of the
    /// bar's clock pill): actions with <see cref="Anchor.Left"/> form a group that STARTS
    /// exactly at that limit and grows rightward; the group's end is clamped to at most the
    /// centre pill's left edge minus a gap (<c>centreMinX - gap</c>). <paramref name="rightLimitX"/>
    /// is the strip's RIGHT anchor point (the bar's right inset): actions with
    /// <see cref="Anchor.Right"/> form a group that ENDS exactly at that limit, clamped to stay
    /// right of the flow cursor. Positive infinity (the default for both) means "no anchoring
    /// on that side" and reproduces the classic geometry byte-for-byte.
    /// </summary>
    public static IReadOnlyList<Slot> Layout(
        IReadOnlyList<AppHeaderAction> actions,
        IReadOnlyList<float> textWidths,
        float barTop,
        float barHeight,
        float centreMinX,
        float centreMaxX,
        float pillH,
        float pillPad,
        float gap,
        string? leftId = null,
        float leftLimitX = float.PositiveInfinity,
        float rightLimitX = float.PositiveInfinity)
        => Layout(actions, textWidths, barTop, barHeight, centreMinX, centreMaxX, pillH, pillPad, gap,
            leftId, leftLimitX, rightLimitX, capsuleLeftMinX: float.PositiveInfinity);

    /// <summary>
    /// The anchor layout WITH the home-screen close capsule's left edge: when a close segment
    /// exists (<paramref name="capsuleLeftMinX"/> is its left edge) the LEFT-anchored group's
    /// START is clamped to stay right of it plus a gap, so the pills can never overlap the ✖
    /// square even if the anchored group has to slide left to fit before the app-name pill.
    /// While an app is open the close segment does not exist and the caller passes positive
    /// infinity (the plain limit layout).
    /// </summary>
    public static IReadOnlyList<Slot> Layout(
        IReadOnlyList<AppHeaderAction> actions,
        IReadOnlyList<float> textWidths,
        float barTop,
        float barHeight,
        float centreMinX,
        float centreMaxX,
        float pillH,
        float pillPad,
        float gap,
        string? leftId,
        float leftLimitX,
        float rightLimitX,
        float capsuleLeftMinX)
    {
        var result = new List<Slot>(actions.Count);
        if (actions.Count == 0)
            return result;

        var y = barTop + (barHeight - pillH) * 0.5f;
        var haveLeft = !float.IsNegativeInfinity(centreMinX);

        // Measure every pill once (width depends only on its text), then place: the LEFT ones
        // grow leftward from the pill's left edge, the RIGHT ones rightward from its right
        // edge. Results stay in the CALLER'S action order (side is carried on each Slot), so
        // the bar's fitting-prefix/hit-test helpers keep working off one stable list.
        var widths = new float[actions.Count];
        for (var i = 0; i < actions.Count; i++)
        {
            var textW = i < textWidths.Count ? textWidths[i] : 0f;
            widths[i] = MathF.Max(pillH, textW + pillPad * 2f);
        }

        // The right cursor starts just past the pill; the left cursor just before it. Left
        // actions fill from the pill outward (reverse walk), then we emit in action order.
        // ANCHORED actions (Anchor.Left / Anchor.Right) are separate groups, inert unless the
        // matching limit is finite: the LEFT group STARTS exactly at leftLimitX and grows
        // rightward (clamped to end at most at centreMinX - gap); the RIGHT group ENDS exactly
        // at rightLimitX (clamped to start at least at the flow cursor). Both keep the
        // resolved (Order) order. Without limits the anchors are inert (old geometry).
        var haveLeftAnchor = !float.IsPositiveInfinity(leftLimitX) && !float.IsNaN(leftLimitX);
        var haveRightAnchor = !float.IsPositiveInfinity(rightLimitX) && !float.IsNaN(rightLimitX);
        var xRight = centreMaxX + gap;
        var xLeftRightEdge = haveLeft ? centreMinX - gap : 0f;
        var placed = new Slot[actions.Count];
        var have = new bool[actions.Count];
        for (var i = 0; i < actions.Count; i++)
        {
            if (haveLeft && IsLeftSide(actions[i].Id, leftId)) continue;
            if (haveLeftAnchor && actions[i].Anchor == Anchor.Left) continue;
            if (haveRightAnchor && actions[i].Anchor == Anchor.Right) continue;
            var min = new Vector2(xRight, y);
            var max = min + new Vector2(widths[i], pillH);
            placed[i] = new Slot(actions[i], min, max, SlotSide.Right);
            have[i] = true;
            xRight = max.X + gap;
        }
        if (haveLeftAnchor)
        {
            // Place the left-anchored group left-to-right starting at leftLimitX (the clock
            // side), keeping the resolved order. Clamp the group's END to at most the centre
            // pill's left edge minus a gap: if the group would cross it, slide the group left
            // so the last pill stops there — anchored pills never overlap the app-name pill.
            var anchorW = 0f;
            var anchorCount = 0;
            for (var i = 0; i < actions.Count; i++)
            {
                if ((haveLeft && IsLeftSide(actions[i].Id, leftId)) || actions[i].Anchor != Anchor.Left) continue;
                if (anchorCount > 0) anchorW += gap;
                anchorW += widths[i];
                anchorCount++;
            }
            if (anchorCount > 0)
            {
                var xAnchor = leftLimitX;
                if (haveLeft)
                {
                    var maxEnd = centreMinX - gap;
                    xAnchor = MathF.Min(xAnchor, maxEnd - anchorW);
                }
                // The home-screen close (✖) capsule square: never let the group's start
                // overlap it. (While an app is open the segment does not exist — the caller
                // passes +inf — and the clock-anchored start is already right of the clock.)
                if (!float.IsPositiveInfinity(capsuleLeftMinX) && !float.IsNaN(capsuleLeftMinX))
                    xAnchor = MathF.Max(xAnchor, capsuleLeftMinX + gap);
                for (var i = 0; i < actions.Count; i++)
                {
                    var left = haveLeft && IsLeftSide(actions[i].Id, leftId);
                    if (left || actions[i].Anchor != Anchor.Left) continue;
                    var min = new Vector2(xAnchor, y);
                    var max = min + new Vector2(widths[i], pillH);
                    placed[i] = new Slot(actions[i], min, max, SlotSide.Right);
                    have[i] = true;
                    xAnchor = max.X + gap;
                }
            }
        }
        if (haveRightAnchor)
        {
            // Place the right-anchored group so its END sits exactly at rightLimitX.
            var anchorW = 0f;
            var anchorCount = 0;
            for (var i = 0; i < actions.Count; i++)
            {
                if ((haveLeft && IsLeftSide(actions[i].Id, leftId)) || actions[i].Anchor != Anchor.Right) continue;
                anchorW += widths[i];
                anchorCount++;
            }
            if (anchorCount > 0)
            {
                // Never cross the flow: if the group would start left of the end of the flow
                // cursor, clamp it there (a narrow bar shows the flow and the front of the
                // anchored tail; the overflow prefix logic hides the rest).
                var xAnchor = MathF.Max(xRight, rightLimitX - anchorW - gap * (anchorCount - 1));
                for (var i = 0; i < actions.Count; i++)
                {
                    var left = haveLeft && IsLeftSide(actions[i].Id, leftId);
                    if (left || actions[i].Anchor != Anchor.Right) continue;
                    var min = new Vector2(xAnchor, y);
                    var max = min + new Vector2(widths[i], pillH);
                    placed[i] = new Slot(actions[i], min, max, SlotSide.Right);
                    have[i] = true;
                    xAnchor = max.X + gap;
                }
            }
        }
        if (haveLeft)
        {
            for (var i = actions.Count - 1; i >= 0; i--)
            {
                if (!IsLeftSide(actions[i].Id, leftId)) continue;
                var max = new Vector2(xLeftRightEdge, y + pillH);
                var min = new Vector2(max.X - widths[i], y);
                placed[i] = new Slot(actions[i], min, max, SlotSide.Left);
                have[i] = true;
                xLeftRightEdge = min.X - gap;
            }
        }
        for (var i = 0; i < actions.Count; i++)
            if (have[i]) result.Add(placed[i]);
        return result;
    }

    /// <summary>
    /// The visible-and-hittable prefix of a slot list: the bar paints and hit-tests only the
    /// leading slots that fit. Returns the count (0..slots.Count). Never splits a slot.
    /// </summary>
    public static int FittingCount(IReadOnlyList<Slot> slots, float barRightX)
    {
        var n = 0;
        for (var i = 0; i < slots.Count; i++)
        {
            if (slots[i].Max.X > barRightX) break;
            n++;
        }
        return n;
    }

    /// <summary>
    /// The id of the slot containing <paramref name="mouse"/>, or null. Inclusive edges (same
    /// as the shell's other hit tests): a mouse exactly on a pill's edge counts as inside it.
    /// The first matching slot wins; callers pass one slot per action so that is unambiguous.
    /// </summary>
    public static string? HitTest(IReadOnlyList<Slot> slots, Vector2 mouse, int visibleCount)
    {
        var n = Math.Min(visibleCount, slots.Count);
        for (var i = 0; i < n; i++)
        {
            var s = slots[i];
            if (mouse.X >= s.Min.X && mouse.X <= s.Max.X && mouse.Y >= s.Min.Y && mouse.Y <= s.Max.Y)
                return s.Action.Id;
        }
        return null;
    }

    /// <summary>
    /// The full set of actions for an app: a provider's raw list sanitised into the shell's
    /// contract — null/whitespace ids dropped, duplicate ids collapsed (first wins), disabled
    /// ones kept (they hold their space) but order-sorted (stable). A null/empty provider list
    /// returns the empty list, never null: the bar always iterates a materialised list.
    /// </summary>
    public static IReadOnlyList<AppHeaderAction> Resolve(IReadOnlyList<AppHeaderAction>? actions)
    {
        if (actions is null || actions.Count == 0)
            return Array.Empty<AppHeaderAction>();

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var kept = new List<AppHeaderAction>(actions.Count);
        foreach (var a in actions)
        {
            if (a is null || string.IsNullOrWhiteSpace(a.Id)) continue;
            if (!seen.Add(a.Id)) continue;
            kept.Add(a);
        }
        // Stable sort by Order (LINQ OrderBy is stable), so equal orders keep declaration order.
        kept.Sort((x, y) => x.Order.CompareTo(y.Order));
        return kept;
    }

    /// <summary>
    /// What an app's provider should return when it has nothing to say this frame: a shared
    /// empty list (never null, so providers can return it cheaply).
    /// </summary>
    public static readonly IReadOnlyList<AppHeaderAction> NoActions = Array.Empty<AppHeaderAction>();
}

/// <summary>
/// The shell's registry of per-app header providers. Apps register one provider each (the
/// shell wiring is a one-liner per app when it migrates); the bar asks
/// <see cref="ActionsFor"/> for the open app's resolved actions every frame.
/// Pure and testable: the registry holds no ImGui state, so a test can register fake providers
/// and assert what the bar would show.
/// </summary>
public static class AppHeaderRegistry
{
    private static readonly List<AppHeader.IAppHeaderProvider> _providers = new();

    /// <summary>Registers (or replaces) the provider for its <c>AppId</c>. Replacement keeps one
    /// provider per app — a re-registration must not duplicate actions.</summary>
    public static void Register(AppHeader.IAppHeaderProvider provider)
    {
        if (provider is null) return;
        var id = provider.AppId;
        if (string.IsNullOrWhiteSpace(id)) return;
        var idx = _providers.FindIndex(p => string.Equals(p.AppId, id, StringComparison.Ordinal));
        if (idx >= 0) _providers[idx] = provider;
        else _providers.Add(provider);
    }

    /// <summary>Removes the provider for <paramref name="appId"/> (null when none).</summary>
    public static void Unregister(string? appId)
    {
        if (string.IsNullOrWhiteSpace(appId)) return;
        _providers.RemoveAll(p => string.Equals(p.AppId, appId, StringComparison.Ordinal));
    }

    /// <summary>Removes every provider (tests / shell teardown).</summary>
    public static void Clear() => _providers.Clear();

    /// <summary>True when an app has a provider registered.</summary>
    public static bool Has(string? appId)
        => !string.IsNullOrWhiteSpace(appId)
           && _providers.Any(p => string.Equals(p.AppId, appId, StringComparison.Ordinal));

    /// <summary>
    /// The resolved, ordered actions for <paramref name="appId"/> given the app's state; the
    /// bar's answer to "what do I show beside the name this frame?". An unknown app, a null
    /// id, a provider that throws, or a provider returning null all yield the shared empty
    /// list — the bar then shows the name alone, exactly as before.
    /// </summary>
    public static IReadOnlyList<AppHeader.AppHeaderAction> ActionsFor(string? appId, AppHeader.IAppHeaderState state)
    {
        if (string.IsNullOrWhiteSpace(appId)) return AppHeader.NoActions;
        var provider = Find(appId);
        if (provider is null) return AppHeader.NoActions;
        try
        {
            return AppHeader.Resolve(provider.GetActionList(state));
        }
        catch
        {
            // A throwing provider must not break the bar (same rule as status providers) — the bar falls back to the name alone.
            return AppHeader.NoActions;
        }
    }

    /// <summary>
    /// The app's one-shot request this frame (an action to fire before its click path), or
    /// null when none / the provider throws. The shell checks this after painting its actions;
    /// a requested action is fired through the same routing path as a click on it (so it is
    /// subject to the notifications panel's swallow rules too).
    /// </summary>
    public static AppHeader.AppHeaderAction? RequestedFor(string? appId)
    {
        if (string.IsNullOrWhiteSpace(appId)) return null;
        var provider = Find(appId);
        if (provider is null) return null;
        try
        {
            return provider.RequestedHeaderAction;
        }
        catch
        {
            return null;
        }
    }

    private static AppHeader.IAppHeaderProvider? Find(string appId)
    {
        foreach (var p in _providers)
            if (string.Equals(p.AppId, appId, StringComparison.Ordinal))
                return p;
        return null;
    }
}

/// <summary>
/// The bar's click-routing decision for the header actions, composed with the open
/// notifications panel (Security/NotifyPanelHit.cs): a click on a header action while the
/// panel is open must dismiss the panel, not fire the action; the notification chip keeps
/// priority over everything; a click anywhere else keeps its old meaning.
///
/// The rules are the user's spec: the chip is tested before the panel (it overlaps the panel
/// header); the panel is tested before the actions (it covers the right edge of the bar); the
/// actions are tested before the app underneath (a header click never falls through to the
/// widget below a pill). Only a click on the open panel is SWALLOWED; a click on a header
/// action is the action's (not swallowed) — it is the bar's own, not the app's.
/// </summary>
public static class HeaderClickRouting
{
    /// <summary>The layer that owns a left click this frame (extends the panel's answer).</summary>
    public enum Target
    {
        /// <summary>Nothing of the bar's: the click belongs to the app/shell underneath.</summary>
        Underneath,
        /// <summary>The notifications chip: toggles the panel open or closed.</summary>
        Chip,
        /// <summary>The open panel: swallowed — the panel dismisses, the action does not react.</summary>
        Panel,
        /// <summary>The open panel's own switch (the "Alerts" toggle): swallowed like the
        /// panel, but the switch fires and the panel stays open.</summary>
        Toggle,
        /// <summary>The open panel's profile-picture bubble: swallowed like the panel, the
        /// click opens the user's own profile card, the panel stays open.</summary>
        Avatar,
        /// <summary>A notification row in the panel: swallowed like the panel, the row's own
        /// action fires (<see cref="ResolveRow"/> names the index), the panel stays open.</summary>
        Row,
        /// <summary>The panel's device-shape pill tabs ([Tablet | Phone]): swallowed like the
        /// panel, the clicked pill asks the shell to switch shape, the panel stays open.
        /// Mirror of <see cref="WardrobeBridge.Security.NotifyPanelHit.Target.ShapeToggle"/>.</summary>
        ShapeToggle,
        /// <summary>The panel header's settings cog button (left of the avatar bubble):
        /// swallowed like the panel, the click opens the tablet's Settings screen and closes
        /// the panel. Mirror of <see cref="WardrobeBridge.Security.NotifyPanelHit.Target.Cog"/>.</summary>
        Cog,
        /// <summary>Anywhere else while the panel is open: dismisses the panel only.</summary>
        Outside,
        /// <summary>A header action (the bar's own): <see cref="ResolveAction"/> names it.</summary>
        Action,
    }

    /// <summary>
    /// Where a left click at <paramref name="mouse"/> lands, composing the notifications
    /// panel with the header actions:
    /// <list type="number">
    /// <item>a chip hit (if one is drawn) toggles — it overlaps the panel header and the bar's
    /// right edge, so it wins always;</item>
    /// <item>an open, visible, laid-out panel swallows;</item>
    /// <item>an open panel dismissed by a click anywhere else (Outside) — including a header
    /// action: the panel dismisses and the action does NOT fire (the user asked for the panel
    /// to close, not for the app to do something);</item>
    /// <item>the visible prefix of the header actions: the action fires (not swallowed);</item>
    /// <item>otherwise the click belongs to the app/shell underneath.</item>
    /// </list>
    /// </summary>
    /// <param name="actionCount">Slots visible this frame (fits inside the bar; 0 when the
    /// list is empty or the actions are hidden while the pill animates); the first
    /// <see cref="AppHeader.FittingCount"/> entries are hittable.</param>
    public static Target Resolve(bool panelOpen, bool panelVisible, bool hasPanelRect,
        Vector2 mouse, Vector2 chipMin, Vector2 chipMax, bool hasChip,
        Vector2 panelMin, Vector2 panelMax,
        IReadOnlyList<AppHeader.Slot> slots, int visibleCount)
        => Resolve(panelOpen, panelVisible, hasPanelRect, mouse, chipMin, chipMax, hasChip,
            panelMin, panelMax, slots, visibleCount, hasToggleRect: false, toggleMin: default, toggleMax: default);

    /// <summary>
    /// The same composition WITH the open panel's own switch rect (the "Alerts" toggle): a
    /// click on the switch is <see cref="Target.Toggle"/> — the bar's own, swallowed (the app
    /// must not react), and it does NOT dismiss the panel, the switch fires instead. Everything
    /// else keeps the rules above: the chip wins always, the panel swallows and dismisses, an
    /// outside click (including a header action while the panel is open) dismisses the panel
    /// only, and a header action without an open panel fires.
    /// </summary>
    public static Target Resolve(bool panelOpen, bool panelVisible, bool hasPanelRect,
        Vector2 mouse, Vector2 chipMin, Vector2 chipMax, bool hasChip,
        Vector2 panelMin, Vector2 panelMax,
        IReadOnlyList<AppHeader.Slot> slots, int visibleCount,
        bool hasToggleRect, Vector2 toggleMin, Vector2 toggleMax)
    {
        var panelTarget = NotifyPanelHit.Resolve(panelOpen, panelVisible, hasPanelRect,
            mouse, chipMin, chipMax, hasChip, panelMin, panelMax,
            hasToggleRect, toggleMin, toggleMax);
        if (panelTarget != NotifyPanelHit.Target.Underneath)
            return panelTarget switch
            {
                NotifyPanelHit.Target.Chip => Target.Chip,
                NotifyPanelHit.Target.Panel => Target.Panel,
                NotifyPanelHit.Target.Toggle => Target.Toggle,
                NotifyPanelHit.Target.Avatar => Target.Avatar,
                NotifyPanelHit.Target.Row => Target.Row,
                _ => Target.Outside,
            };

        if (AppHeader.HitTest(slots, mouse, visibleCount) is not null)
            return Target.Action;

        return Target.Underneath;
    }

    /// <summary>
    /// The same composition WITH the open panel's profile-picture bubble rect (top-right) and
    /// the notification rows' rects: a click on the bubble is <see cref="Target.Avatar"/> (the
    /// bar opens the user's own profile card); a click on a row is <see cref="Target.Row"/>
    /// (<see cref="ResolveRow"/> names the index, the bar fires that row's action). Both are
    /// swallowed and leave the panel open. Rect-alignment note: mins[i]/maxs[i] must be row i's
    /// rect (newest first, as laid out).
    /// </summary>
    public static Target Resolve(bool panelOpen, bool panelVisible, bool hasPanelRect,
        Vector2 mouse, Vector2 chipMin, Vector2 chipMax, bool hasChip,
        Vector2 panelMin, Vector2 panelMax,
        IReadOnlyList<AppHeader.Slot> slots, int visibleCount,
        bool hasToggleRect, Vector2 toggleMin, Vector2 toggleMax,
        bool hasAvatarRect, Vector2 avatarMin, Vector2 avatarMax,
        IReadOnlyList<Vector2>? rowMins = null, IReadOnlyList<Vector2>? rowMaxs = null)
    {
        var hasRows = rowMins is { Count: > 0 } && rowMaxs is { Count: > 0 };
        return ResolveCore(panelOpen, panelVisible, hasPanelRect, mouse, chipMin, chipMax, hasChip,
            panelMin, panelMax, slots, visibleCount, hasToggleRect, toggleMin, toggleMax,
            hasAvatarRect, avatarMin, avatarMax, hasRows, rowMins, rowMaxs,
            hasCogRect: false, cogMin: default, cogMax: default);
    }

    /// <summary>
    /// The same composition WITH the panel header's settings cog button rect (left of the
    /// avatar bubble): a click on it is <see cref="Target.Cog"/> — swallowed like the panel, and
    /// the bar asks the shell to open Settings and close the panel.
    /// </summary>
    public static Target Resolve(bool panelOpen, bool panelVisible, bool hasPanelRect,
        Vector2 mouse, Vector2 chipMin, Vector2 chipMax, bool hasChip,
        Vector2 panelMin, Vector2 panelMax,
        IReadOnlyList<AppHeader.Slot> slots, int visibleCount,
        bool hasToggleRect, Vector2 toggleMin, Vector2 toggleMax,
        bool hasAvatarRect, Vector2 avatarMin, Vector2 avatarMax,
        IReadOnlyList<Vector2>? rowMins, IReadOnlyList<Vector2>? rowMaxs,
        bool hasCogRect, Vector2 cogMin, Vector2 cogMax)
    {
        var hasRows = rowMins is { Count: > 0 } && rowMaxs is { Count: > 0 };
        return ResolveCore(panelOpen, panelVisible, hasPanelRect, mouse, chipMin, chipMax, hasChip,
            panelMin, panelMax, slots, visibleCount, hasToggleRect, toggleMin, toggleMax,
            hasAvatarRect, avatarMin, avatarMax, hasRows, rowMins, rowMaxs,
            hasCogRect, cogMin, cogMax);
    }

    private static Target ResolveCore(bool panelOpen, bool panelVisible, bool hasPanelRect,
        Vector2 mouse, Vector2 chipMin, Vector2 chipMax, bool hasChip,
        Vector2 panelMin, Vector2 panelMax,
        IReadOnlyList<AppHeader.Slot> slots, int visibleCount,
        bool hasToggleRect, Vector2 toggleMin, Vector2 toggleMax,
        bool hasAvatarRect, Vector2 avatarMin, Vector2 avatarMax,
        bool hasRows, IReadOnlyList<Vector2>? rowMins, IReadOnlyList<Vector2>? rowMaxs,
        bool hasCogRect = false, Vector2 cogMin = default, Vector2 cogMax = default)
    {
        var panelTarget = NotifyPanelHit.Resolve(panelOpen, panelVisible, hasPanelRect,
            mouse, chipMin, chipMax, hasChip, panelMin, panelMax,
            hasToggleRect, toggleMin, toggleMax, hasAvatarRect, avatarMin, avatarMax,
            rowMins, rowMaxs,
            hasShapeToggleRect: false, shapeToggleMin: default, shapeToggleMax: default,
            hasCogRect: hasCogRect, cogMin: cogMin, cogMax: cogMax);
        if (panelTarget != NotifyPanelHit.Target.Underneath)
            return panelTarget switch
            {
                NotifyPanelHit.Target.Chip => Target.Chip,
                NotifyPanelHit.Target.Panel => Target.Panel,
                NotifyPanelHit.Target.Toggle => Target.Toggle,
                NotifyPanelHit.Target.Cog => Target.Cog,
                NotifyPanelHit.Target.Avatar => Target.Avatar,
                NotifyPanelHit.Target.Row => Target.Row,
                _ => Target.Outside,
            };

        if (AppHeader.HitTest(slots, mouse, visibleCount) is not null)
            return Target.Action;

        return Target.Underneath;
    }

    /// <summary>
    /// The notification row a click lands on when the target is <see cref="Target.Row"/>: the
    /// row index into the rect lists the press was resolved against (newest first), or -1 when
    /// the target is not a row. Beside <see cref="Resolve"/> so the press frame already knows
    /// what it owns — the release frame fires the same index.
    /// </summary>
    public static int ResolveRow(Target target, Vector2 mouse,
        IReadOnlyList<Vector2>? rowMins, IReadOnlyList<Vector2>? rowMaxs)
        => target == Target.Row && rowMins is { Count: > 0 } && rowMaxs is { Count: > 0 }
            ? NotifyPanelHit.RowIndex(mouse, rowMins, rowMaxs)
            : -1;

    /// <summary>
    /// The action a click lands on when the target is <see cref="Target.Action"/>: the slot id
    /// (same inclusive geometry as <see cref="AppHeader.HitTest"/>), or null when the target is
    /// not an action / no slot matched. Kept beside <see cref="Resolve"/> so a caller needs no
    /// second hit test.
    /// </summary>
    public static string? ResolveAction(Target target, IReadOnlyList<AppHeader.Slot> slots, int visibleCount, Vector2 mouse)
        => target == Target.Action ? AppHeader.HitTest(slots, mouse, visibleCount) : null;

    /// <summary>
    /// True when a click on the panel / its own switch must be swallowed by the app and shell —
    /// the panel's rule (<see cref="Target.Panel"/> and <see cref="Target.Toggle"/>), unchanged
    /// by the header actions: a header click is the bar's, so it must NOT be swallowed (the
    /// bar's own InvisibleButton owns it; the shell's strip-close must not also run). An
    /// outside click while the panel is open keeps its old click-through the app has always
    /// got. A switch click is the bar's own (like a header action) yet swallowed — nothing
    /// underneath reacts and the panel stays open.
    /// </summary>
    public static bool SwallowsClick(Target target)
        => target is Target.Panel or Target.Toggle or Target.Avatar or Target.Row or Target.ShapeToggle or Target.Cog;

    /// <summary>True when the click dismisses the open panel: the panel itself only. The
    /// switch (Toggle) fires and keeps the panel open.</summary>
    public static bool DismissesPanel(Target target) => target == Target.Panel;

    /// <summary>
    /// Whether a completed click on a header widget fires its action. ImGui reports a button
    /// click (InvisibleButton's default press-on-click-release) on the RELEASE frame, while
    /// <see cref="Resolve"/> is evaluated on the PRESS frame (IsMouseClicked) — the two live in
    /// different frames, so the shell remembers the press's decision and this decides the fire.
    /// Fire only when the PRESS owned an action (<see cref="Target.Action"/>, id from
    /// <see cref="ResolveAction"/>) and the widget that completed the click is that same
    /// action — a press while the notifications panel was open dismissed the panel
    /// (<see cref="Target.Outside"/>) and must NOT fire, even if the release lands on the pill.
    /// </summary>
    public static bool FiresOnRelease(Target pressTarget, string? pressActionId, string? releasedActionId)
        => pressTarget == Target.Action
           && !string.IsNullOrEmpty(pressActionId)
           && string.Equals(pressActionId, releasedActionId, StringComparison.Ordinal);
}
