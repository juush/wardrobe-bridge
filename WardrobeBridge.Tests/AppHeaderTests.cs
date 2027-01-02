using System.Numerics;
using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// The status bar's app-header actions: the app-agnostic contract (Security/AppHeader.cs) and
/// its composition with the notifications panel's click routing (Security/NotifyPanelHit.cs).
///
/// The bar asks the registry for the open app's actions every frame and paints whatever comes
/// back beside the app name; the pilot app is Messages (back, "+", pop out, close). These tests
/// pin: the model's display/enabled/order semantics, the sanitising resolve, the slot layout
/// and inclusive hit test, the overflow clamp, the hide-while-animating rule (reduced motion
/// snaps), and the click-routing rules that make a header click while the panel is open
/// dismiss the panel instead of firing the action — with the notification chip keeping
/// priority.
/// </summary>
public class AppHeaderTests
{
    private const float Scale = 1f;
    private const float BarTop = 0f;
    private const float BarHeight = 30f;
    private const float PillH = 25f;
    private const float PillPad = 14f;
    private const float Gap = 6f;

    // ---- geometry mirroring the bar's real numbers -------------------------------------------
    // Bar: 760 wide, the app-name pill is centred (about 100 wide): its left edge is CentreMinX,
    // right edge CentreMaxX. The back action rides LEFT of the pill (growing leftward from
    // CentreMinX) and the rest flow RIGHT from CentreMaxX. Three icon-only actions (pillH
    // wide = 25) plus one word action ("Pop out" ~48 wide -> 76) fit comfortably.
    private const float CentreMinX = 330f;
    private const float CentreMaxX = 430f;
    private const float BarRightX = 754f;

    // The chip sits at the far right of the bar (StatusBar: x = pos.X + width - 6 - cw).
    private static readonly Vector2 ChipMin = new(700f, 4f);
    private static readonly Vector2 ChipMax = new(740f, 29f);
    private static readonly Vector2 PanelMin = new(555f, 30f);
    private static readonly Vector2 PanelMax = new(760f, 520f);

    private static AppHeader.AppHeaderAction A(string id, int order = 0, bool enabled = true,
        string glyph = "", string? label = null, AppHeader.ActionKind kind = AppHeader.ActionKind.Primary,
        AppHeader.ActionTone tone = AppHeader.ActionTone.Normal, Action? invoked = null)
        => new()
        {
            Id = id, Order = order, Enabled = enabled, Glyph = glyph, Label = label,
            Kind = kind, Tone = tone, Invoked = invoked,
        };

    /// <summary>The pilot provider's actions with a conversation open: back (left of the app
    /// name), "+" (right of it) and pop out (right). The "×" close pill is gone from the strip
    /// — the app still closes via the strip outside-click / the centre pill.</summary>
    private static AppHeader.AppHeaderAction[] Pilot() => new[]
    {
        A(AppHeader.BackId, order: 10, glyph: "<", kind: AppHeader.ActionKind.Primary),
        A("new-message", order: 20, glyph: "+"),
        A("pop-out", order: 30, glyph: "Pop out", kind: AppHeader.ActionKind.Toggle),
    };

    /// <summary>The pilot provider's actions with NO conversation open: no pop out — absent,
    /// not disabled/muted (no residual slot or gap).</summary>
    private static AppHeader.AppHeaderAction[] PilotNoSelection() => new[]
    {
        A(AppHeader.BackId, order: 10, glyph: "<", kind: AppHeader.ActionKind.Primary),
        A("new-message", order: 20, glyph: "+"),
    };

    private static IReadOnlyList<AppHeader.Slot> SlotsFor(IReadOnlyList<AppHeader.AppHeaderAction> actions, float[]? widths = null)
    {
        widths ??= actions.Select(_ => 0f).ToArray(); // icon-only pills: min width = pillH
        return AppHeader.Layout(actions, widths, BarTop, BarHeight, CentreMinX, CentreMaxX, PillH, PillPad, Gap);
    }

    /// <summary>The old right-only layout (no centre pill left edge): anything that lands
    /// left-designated flows right, so behaviour degrades to the original.</summary>
    private static IReadOnlyList<AppHeader.Slot> SlotsForRightOnly(IReadOnlyList<AppHeader.AppHeaderAction> actions, float[]? widths = null)
    {
        widths ??= actions.Select(_ => 0f).ToArray();
        return AppHeader.Layout(actions, widths, BarTop, BarHeight, CentreMaxX, PillH, PillPad, Gap);
    }

    // ---- the model ----------------------------------------------------------------------------

    [Fact]
    public void An_action_text_is_glyph_or_glyph_plus_label()
    {
        Assert.Equal("+", A("a", glyph: "+").Text);
        Assert.Equal("Pop out", A("b", label: "Pop out").Text);
        Assert.Equal("< Messages", A("c", glyph: "<", label: "Messages").Text);
        Assert.Equal("", A("d").Text);
    }

    [Fact]
    public void Actions_carry_a_stable_id_a_kind_a_tone_an_enabled_flag_and_a_callback()
    {
        var fired = 0;
        var a = A("pop-out", glyph: "Pop out", kind: AppHeader.ActionKind.Toggle, enabled: false,
            tone: AppHeader.ActionTone.Emphasised, invoked: () => fired++);
        Assert.Equal("pop-out", a.Id);
        Assert.Equal(AppHeader.ActionKind.Toggle, a.Kind);
        Assert.Equal(AppHeader.ActionTone.Emphasised, a.Tone);
        Assert.False(a.Enabled);
        a.Invoked!.Invoke();
        Assert.Equal(1, fired);
    }

    [Fact]
    public void The_contract_carries_a_semantic_tone_never_a_colour()
    {
        // The directive: apps must never be able to inject raw colours through the contract.
        // Every colour-like property on the action model is a semantic TONE, resolved to a
        // theme token by the renderer at draw time — the model itself exposes no colour type.
        var a = A("x", tone: AppHeader.ActionTone.Destructive);
        Assert.Equal(AppHeader.ActionTone.Destructive, a.Tone);
        // The enum is a small closed set of intent words, not an ARGB value.
        Assert.All(Enum.GetNames(typeof(AppHeader.ActionTone)),
            n => Assert.Contains(n, new[] { "Normal", "Destructive", "Emphasised" }));
        // No System.Numerics.Vector4 / uint colour field exists on the model: the only public
        // members are ids, text, kind, tone, enabled, tooltip, order, callback and Text.
        var memberNames = typeof(AppHeader.AppHeaderAction)
            .GetProperties().Select(p => p.PropertyType.Name).ToArray();
        Assert.DoesNotContain("Vector4", memberNames);
        // The action model's public surface is exactly the contract (no stray colour property).
        Assert.Equal(
            new[] { "AnchorRight", "Enabled", "Glyph", "Id", "Invoked", "Kind", "Label", "Order", "Text", "Tone", "Tooltip" },
            typeof(AppHeader.AppHeaderAction).GetProperties().Select(p => p.Name).OrderBy(x => x, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void The_shell_state_carries_the_compact_shape_hint_as_a_plain_flag_defaulting_off()
    {
        // The provider never learns the device shape directly: the shell passes a plain
        // IconsOnly flag on the per-frame state (phone shape -> icon-only pills), and it
        // defaults to false so a shell that does not set it keeps the labelled tablet strip.
        Assert.False(new AppHeader.IAppHeaderState { AppId = "messages" }.IconsOnly);
        Assert.True(new AppHeader.IAppHeaderState { AppId = "messages", IconsOnly = true }.IconsOnly);
        // Additive: the flag does not change the opaque per-app state or the animating flag.
        var st = State("messages", animating: true, state: "opaque");
        Assert.False(st.IconsOnly);
        Assert.True(st.Animating);
        Assert.Equal("opaque", st.State);
    }

    [Fact]
    public void An_icon_only_action_pill_is_a_glyph_with_no_word_label()
    {
        // The phone shape's pop-out toggle: a caret glyph alone (no label) -> the pill is the
        // minimum square (pillH wide), not the ~76-wide "Pop out" word pill.
        var glyphOnly = A("pop-out", 30, glyph: "^", kind: AppHeader.ActionKind.Toggle);
        Assert.Equal("^", glyphOnly.Text);
        Assert.Null(glyphOnly.Label);
        var slots = SlotsFor(AppHeader.Resolve(new[] { A(AppHeader.BackId, 10, glyph: "<"), A("new-message", 20, glyph: "+"), glyphOnly }));
        var pop = slots.Single(s => s.Action.Id == "pop-out");
        // Icon-only: the min pill (max(pillH, pad*2) — no label growth), NOT the word pill.
        Assert.Equal(MathF.Max(PillH, PillPad * 2f), pop.Width, 3);
        Assert.True(pop.Width < PillPad * 2f + 20f);
        // A labelled word pill still grows past the minimum.
        var word = A("pop-out", 30, label: "Pop out", kind: AppHeader.ActionKind.Toggle);
        var wordSlots = SlotsFor(AppHeader.Resolve(new[] { word }), new[] { 48f });
        Assert.Equal(48f + PillPad * 2f, wordSlots[0].Width, 3);
    }

    [Fact]
    public void Back_and_close_are_distinct_ids_with_distinct_meanings()
    {
        // "back" is IN-APP back (left side, the app's own navigation); "close" is close-app.
        // Both reserved constants exist and are not the same string; only back nominates the
        // left side by default.
        Assert.NotEqual(AppHeader.BackId, AppHeader.CloseId);
        Assert.True(AppHeader.IsLeftSide("back"));
        Assert.False(AppHeader.IsLeftSide("close"));
        Assert.Equal("back", AppHeader.BackId);
        Assert.Equal("close", AppHeader.CloseId);
    }

    [Fact]
    public void The_kind_enum_covers_the_slots_the_shell_reserves()
    {
        // back/primary, the options/menu slot, a state toggle, close — all four exist and the
        // reserved ids are stable strings the shell and the provider agree on.
        Assert.Equal("back", AppHeader.BackId);
        Assert.Equal("options", AppHeader.OptionsId);
        Assert.Equal("close", AppHeader.CloseId);
        foreach (var k in new[] { AppHeader.ActionKind.Primary, AppHeader.ActionKind.Options, AppHeader.ActionKind.Toggle, AppHeader.ActionKind.Close })
            Assert.True(Enum.IsDefined(k));
    }

    // ---- resolve: the sanitising contract ----------------------------------------------------

    [Fact]
    public void Resolve_sorts_by_order_and_keeps_declaration_order_on_ties()
    {
        // The provider returns a deliberately muddled list: Order decides, ties keep the
        // provider's order (a stable sort, so equal orders are deterministic frame to frame).
        var raw = new[] { A("late", 30), A("first", 10), A("tie-a", 20), A("tie-b", 20) };
        var got = AppHeader.Resolve(raw);
        Assert.Equal(new[] { "first", "tie-a", "tie-b", "late" }, got.Select(x => x.Id));
    }

    [Fact]
    public void Resolve_drops_blank_and_duplicate_ids_but_keeps_disabled_actions()
    {
        var raw = new[]
        {
            A("", 1), A("   ", 2), A("dup", 3), A("dup", 4), A("disabled", 5, enabled: false),
        };
        var got = AppHeader.Resolve(raw);
        Assert.Equal(new[] { "dup", "disabled" }, got.Select(x => x.Id));
        Assert.False(got[1].Enabled); // disabled actions stay in the list: they hold layout space
    }

    [Fact]
    public void Resolve_of_null_or_empty_is_the_shared_empty_list_never_null()
    {
        Assert.NotNull(AppHeader.Resolve(null));
        Assert.Empty(AppHeader.Resolve(null));
        Assert.Same(AppHeader.NoActions, AppHeader.Resolve(null));
        Assert.Same(AppHeader.NoActions, AppHeader.Resolve(Array.Empty<AppHeader.AppHeaderAction>()));
    }

    // ---- layout + hit test --------------------------------------------------------------------

    [Fact]
    public void The_back_action_sits_left_of_the_app_name_and_the_rest_flow_right()
    {
        // The strip reads [<] [app name] [+] [Pop out]: back LEFT of the pill, the rest RIGHT.
        var actions = AppHeader.Resolve(Pilot());
        var slots = SlotsFor(actions);
        Assert.Equal(3, slots.Count);
        Assert.Equal(new[] { "back", "new-message", "pop-out" }, slots.Select(s => s.Action.Id));

        var back = slots[0];
        var plus = slots[1];
        var pop = slots[2];

        Assert.Equal(AppHeader.SlotSide.Left, back.Side);
        Assert.Equal(AppHeader.SlotSide.Right, plus.Side);
        Assert.Equal(AppHeader.SlotSide.Right, pop.Side);

        // Back's right edge sits one gap before the pill's left edge (it hugs the name pill).
        Assert.Equal(CentreMinX - Gap, back.Max.X, 3);
        Assert.True(back.Max.X < CentreMinX, "back must be left of the app-name pill");
        // The right-hand actions start one gap after the pill's right edge and chain rightward.
        Assert.Equal(CentreMaxX + Gap, plus.Min.X, 3);
        Assert.Equal(plus.Max.X + Gap, pop.Min.X, 3);
        Assert.True(plus.Min.X > CentreMaxX, "the + must be right of the app-name pill");

        // All pills share the same vertical band: centred in the bar.
        var expectedY = BarTop + (BarHeight - PillH) * 0.5f;
        foreach (var s in slots)
        {
            Assert.Equal(expectedY, s.Min.Y, 3);
            Assert.Equal(PillH, s.Height, 3);
        }
    }

    [Fact]
    public void Without_a_left_edge_the_layout_degrades_to_right_only()
    {
        // A caller with no centre-pill left geometry gets the original right-only layout: the
        // back action just joins the right-hand chain (no left slot exists).
        var actions = AppHeader.Resolve(Pilot());
        var slots = SlotsForRightOnly(actions);
        Assert.Equal(3, slots.Count);
        Assert.All(slots, s => Assert.Equal(AppHeader.SlotSide.Right, s.Side));
        Assert.Equal(CentreMaxX + Gap, slots[0].Min.X, 3); // back starts at the pill's right edge
        for (var i = 1; i < slots.Count; i++)
            Assert.Equal(slots[i - 1].Max.X + Gap, slots[i].Min.X, 3);
    }

    [Fact]
    public void IsLeftSide_defaults_to_back_and_can_be_nominated()
    {
        Assert.True(AppHeader.IsLeftSide(AppHeader.BackId));
        Assert.False(AppHeader.IsLeftSide("new-message"));
        Assert.False(AppHeader.IsLeftSide("pop-out"));
        Assert.False(AppHeader.IsLeftSide(null));
        // A caller can nominate a different action to ride left.
        Assert.True(AppHeader.IsLeftSide("options", leftId: "options"));
        Assert.False(AppHeader.IsLeftSide(AppHeader.BackId, leftId: "options"));
    }

    [Fact]
    public void A_pop_out_can_be_absent_entirely_with_no_residual_slot_or_gap()
    {
        // The pop-out is only PRESENT while a conversation is open: with no selection the
        // provider emits no pop-out action at all (not a disabled pill), so the strip has no
        // slot for it and the remaining pills close up — no leftover gap where it used to be.
        var withPop = SlotsFor(AppHeader.Resolve(Pilot()));
        var noPop = SlotsFor(AppHeader.Resolve(PilotNoSelection()));
        Assert.Equal(3, withPop.Count);
        Assert.Equal(2, noPop.Count);
        Assert.Equal(new[] { "back", "new-message" }, noPop.Select(s => s.Action.Id));
        Assert.DoesNotContain(noPop, s => s.Action.Id == "pop-out");
        // The "+" keeps the exact same rect whether pop-out is present or not: the absent
        // action leaves no gap behind it.
        Assert.Equal(withPop[1].Min, noPop[1].Min);
        Assert.Equal(withPop[1].Max, noPop[1].Max);
    }

    [Fact]
    public void An_icon_only_pill_is_at_least_pill_height_wide_and_a_labelled_one_grows_with_its_text()
    {
        var actions = AppHeader.Resolve(Pilot());
        var widths = new[] { 8f, 10f, 48f }; // measured text widths, e.g. ImGui.CalcTextSize
        var slots = SlotsFor(actions, widths);
        // An icon-only glyph narrower than pillH - 2*pad (25 - 28 < 0) is text-width driven:
        // 8 + 28 = 36. The floor is pillH, so a glyph-only pill can never be narrower than it is
        // tall — the same max(pillH, text + 14) rule as the bar's own chips.
        Assert.Equal(36f, slots[0].Width, 3);
        Assert.Equal(38f, slots[1].Width, 3);
        // "Pop out": 48 + 28 = 76 — the pill takes the text's width, identically to the app's
        // own header pills (MessagesScreen.DrawHeaderPill).
        Assert.Equal(76f, slots[2].Width, 3);
        // An unglyphed action has text 0 + 2*14 = 28 (still above the pillH=25 floor, since the
        // pad alone exceeds the padding-free glyph case) — the layout keeps max(pillH, text + 28).
        var empty = AppHeader.Layout(AppHeader.Resolve(new[] { A("empty") }), new[] { 0f },
            BarTop, BarHeight, CentreMinX, CentreMaxX, PillH, PillPad, Gap);
        Assert.Equal(28f, empty[0].Width, 3);
    }

    [Fact]
    public void A_click_on_a_slot_hits_its_action_inclusively()
    {
        var slots = SlotsFor(AppHeader.Resolve(Pilot()));
        var pop = slots[2];

        Assert.Equal("pop-out", AppHeader.HitTest(slots, pop.Centre, slots.Count));
        // Inclusive edges: exactly on the pill's edges counts as inside (the shell's rule).
        Assert.Equal("pop-out", AppHeader.HitTest(slots, pop.Min, slots.Count));
        Assert.Equal("pop-out", AppHeader.HitTest(slots, pop.Max, slots.Count));
        Assert.Equal("pop-out", AppHeader.HitTest(slots, new Vector2(pop.Min.X, pop.Centre.Y), slots.Count));
        Assert.Equal("pop-out", AppHeader.HitTest(slots, new Vector2(pop.Max.X, pop.Centre.Y), slots.Count));
        // …and the left-side back slot is hit-tested the same way.
        var back = slots[0];
        Assert.Equal("back", AppHeader.HitTest(slots, back.Centre, slots.Count));
        Assert.Equal("back", AppHeader.HitTest(slots, back.Max, slots.Count)); // its edge nearest the pill
    }

    [Fact]
    public void A_click_in_the_gaps_or_away_from_the_strip_hits_no_action()
    {
        var slots = SlotsFor(AppHeader.Resolve(Pilot()));
        // The gap between the back pill and the app-name pill is a miss.
        var betweenPill = new Vector2((slots[0].Max.X + CentreMinX) * 0.5f, slots[0].Centre.Y);
        Assert.Null(AppHeader.HitTest(slots, betweenPill, slots.Count));
        // The gap between two right-hand pills is a miss.
        var between = new Vector2((slots[1].Max.X + slots[2].Min.X) * 0.5f, slots[1].Centre.Y);
        Assert.Null(AppHeader.HitTest(slots, between, slots.Count));
        // A point left of the strip and a point above the band miss.
        Assert.Null(AppHeader.HitTest(slots, new Vector2(CentreMinX - 200f, slots[0].Centre.Y), slots.Count));
        Assert.Null(AppHeader.HitTest(slots, new Vector2(slots[0].Centre.X, BarTop - 5f), slots.Count));
    }

    [Fact]
    public void A_disabled_action_still_owns_its_hit_zone_but_is_a_no_op()
    {
        // The contract: disabled actions hold layout space and their slot's hit zone (a click
        // on them must not fall through to the app underneath); the shell fires nothing. NB:
        // pop-out is now ABSENT rather than disabled without a selection — this pins the
        // disabled contract itself on a synthetic action.
        var actions = AppHeader.Resolve(new[]
        {
            A("back", 10, glyph: "<"),
            A("options", 20, glyph: "Pop out", enabled: false),
        });
        var slots = SlotsFor(actions);
        var hit = AppHeader.HitTest(slots, slots[1].Centre, slots.Count);
        Assert.Equal("options", hit);
        var action = slots[1].Action;
        Assert.False(action.Enabled);
        // The shell's guard: an action only fires when Enabled.
        var fired = 0;
        if (action.Enabled) action.Invoked?.Invoke();
        Assert.Equal(0, fired);
    }

    // ---- right-anchored tail -----------------------------------------------------------------

    private static AppHeader.AppHeaderAction AnchorA(string id, int order, float glyph = 0f, string? label = null,
        bool anchorRight = true, AppHeader.ActionKind kind = AppHeader.ActionKind.Primary,
        AppHeader.ActionTone tone = AppHeader.ActionTone.Normal)
        => new()
        {
            Id = id, Order = order, Glyph = "", Label = label, Kind = kind, Tone = tone,
            AnchorRight = anchorRight,
        };

    private static IReadOnlyList<AppHeader.Slot> SlotsAnchored(IReadOnlyList<AppHeader.AppHeaderAction> actions,
        float[]? widths = null, float rightLimitX = BarRightX)
    {
        widths ??= actions.Select(_ => 0f).ToArray();
        return AppHeader.Layout(actions, widths, BarTop, BarHeight, CentreMinX, CentreMaxX, PillH, PillPad, Gap,
            rightLimitX: rightLimitX);
    }

    /// <summary>The Messages strip with a conversation open: back, +, cog, pop out in the
    /// flow and Send mod + sync pills anchored right.</summary>
    private static AppHeader.AppHeaderAction[] AnchoredPilot() => AppHeader.Resolve(new[]
    {
        A(AppHeader.BackId, 10, glyph: "<"),
        A("new-message", 20, glyph: "+"),
        A("messages-settings", 25, glyph: "⚙", kind: AppHeader.ActionKind.Options),
        A("pop-out", 30, label: "Pop out", kind: AppHeader.ActionKind.Toggle),
        AnchorA("send-mod", 35, label: "Send mod", kind: AppHeader.ActionKind.Toggle),
        AnchorA("sync-approve", 40, label: "Approve", kind: AppHeader.ActionKind.Toggle),
        AnchorA("sync-deny", 41, label: "Deny", tone: AppHeader.ActionTone.Destructive),
    }).ToArray();

    [Fact]
    public void AnchorRight_defaults_off_and_an_action_without_it_uses_the_classic_flow()
    {
        Assert.False(A("x").AnchorRight);
        Assert.True(AnchorA("y", 1).AnchorRight);
    }

    [Fact]
    public void Anchored_actions_end_exactly_at_the_right_limit_and_keep_their_order()
    {
        var actions = AnchoredPilot();
        var slots = SlotsAnchored(actions);

        // Returned order is the resolved (Order) order: Send mod precedes the sync pills.
        Assert.Equal(new[] { "back", "new-message", "messages-settings", "pop-out", "send-mod", "sync-approve", "sync-deny" },
            slots.Select(s => s.Action.Id));
        var send = slots.Single(s => s.Action.Id == "send-mod");
        var approve = slots.Single(s => s.Action.Id == "sync-approve");
        var deny = slots.Single(s => s.Action.Id == "sync-deny");

        // The anchored group ends exactly at the strip's right limit (the bar's right inset).
        Assert.Equal(BarRightX, deny.Max.X, 3);
        // Anchored pills chain left-to-right with the same gap; Send mod is left of the sync pills.
        Assert.Equal(deny.Min.X - Gap, approve.Max.X, 3);
        Assert.Equal(approve.Min.X - Gap, send.Max.X, 3);
        Assert.True(send.Max.X < approve.Min.X, "Send mod must sit left of the sync pills");
        Assert.True(approve.Max.X < deny.Min.X, "sync pills keep their order");
        // The anchored group is right of the flow pills (pop out ends before Send mod starts).
        var pop = slots.Single(s => s.Action.Id == "pop-out");
        Assert.True(pop.Max.X < send.Min.X, "the anchored tail sits after the flow actions");
        // All anchored pills carry the Right side and the shared vertical band.
        foreach (var s in new[] { send, approve, deny })
        {
            Assert.Equal(AppHeader.SlotSide.Right, s.Side);
            Assert.Equal(BarTop + (BarHeight - PillH) * 0.5f, s.Min.Y, 3);
            Assert.Equal(PillH, s.Height, 3);
        }
        // The flow actions are unchanged by the anchoring: + starts right after the pill.
        Assert.Equal(CentreMaxX + Gap, slots[1].Min.X, 3);
    }

    [Fact]
    public void Without_a_right_limit_the_anchor_flag_is_inert_and_reproduces_todays_geometry()
    {
        var actions = AnchoredPilot();
        var plain = SlotsFor(actions);
        var infinite = SlotsAnchored(actions, rightLimitX: float.PositiveInfinity);
        var anchored = SlotsAnchored(actions);
        for (var i = 0; i < actions.Length; i++)
        {
            Assert.Equal(plain[i].Min, infinite[i].Min);
            Assert.Equal(plain[i].Max, infinite[i].Max);
        }
        // With a finite limit the anchored actions move to the right edge: every ANCHORED pill
        // differs from the plain flow, every flow pill is byte-identical to it.
        for (var i = 0; i < actions.Length; i++)
        {
            if (actions[i].AnchorRight)
                Assert.NotEqual(plain[i].Min, anchored[i].Min);
            else
                Assert.Equal(plain[i].Min, anchored[i].Min);
        }
        // In the un-anchored layout every right pill chains off the flow: no gap left before the limit.
        Assert.Equal(plain[plain.Count - 1].Max.X, plain[plain.Count - 2].Max.X + Gap + plain[plain.Count - 1].Width, 3);
        Assert.True(plain[plain.Count - 1].Max.X < BarRightX - 100f, "un-anchored tail trails far from the right edge");
    }

    [Fact]
    public void With_no_anchored_actions_the_anchored_layout_matches_the_classic_layout()
    {
        var actions = AppHeader.Resolve(Pilot());
        var plain = SlotsFor(actions);
        var limited = SlotsAnchored(actions);
        Assert.Equal(plain.Count, limited.Count);
        for (var i = 0; i < plain.Count; i++)
        {
            Assert.Equal(plain[i].Min, limited[i].Min);
            Assert.Equal(plain[i].Max, limited[i].Max);
        }
    }

    [Fact]
    public void An_anchored_slot_beyond_the_limit_is_not_part_of_the_fitting_prefix()
    {
        // The anchored group is placed at the limit by construction; a narrower right limit
        // (the panel/cog geometry) that the group would cross leaves the crossing slots out
        // of the fitting prefix — FittingCount never splits a slot and never hides a slot that
        // fits. Anchored slots all fit when placed at the limit they were laid out against.
        var actions = AnchoredPilot();
        var slots = SlotsAnchored(actions);
        Assert.Equal(slots.Count, AppHeader.FittingCount(slots, BarRightX));
        // Every slot's Max.X is inside the limit (by construction).
        Assert.All(slots, s => Assert.True(s.Max.X <= BarRightX + 0.001f, $"{s.Action.Id} overflows the limit"));

        // A narrower limit re-lays the anchored group: the group still ends at the new limit,
        // and every slot still fits inside it. (700: the flow pills end at ~666, so the
        // anchored group still has room before the cursor clamp.)
        var narrow = SlotsAnchored(actions, rightLimitX: 700f);
        Assert.Equal(700f, narrow.Single(s => s.Action.Id == "sync-deny").Max.X, 3);
        Assert.Equal(narrow.Count, AppHeader.FittingCount(narrow, 700f));
        // A slot whose Min.X < limit < Max.X is excluded from the prefix: synthetic geometry
        // (a flow layout whose tail crosses the limit) never counts the crossing slot.
        var crossing = slots.Select((s, i) => i == 3
            ? s with { Min = new Vector2(BarRightX - 10f, s.Min.Y), Max = new Vector2(BarRightX + 10f, s.Max.Y) }
            : s).ToList();
        Assert.Equal(3, AppHeader.FittingCount(crossing, BarRightX));
    }

    [Fact]
    public void A_narrow_bar_clamps_the_anchored_tail_right_of_the_flow_cursor()
    {
        // When the flow pills themselves reach past the anchored tail's natural start, the
        // anchored group is clamped to just after the flow so pills never overlap or run backwards.
        var actions = AnchoredPilot();
        var slots = SlotsAnchored(actions, rightLimitX: CentreMaxX + 10f);
        var flow = slots.Where(s => !s.Action.AnchorRight && s.Side == AppHeader.SlotSide.Right).ToArray();
        var anchored = slots.Where(s => s.Action.AnchorRight).ToArray();
        Assert.NotEmpty(flow);
        Assert.NotEmpty(anchored);
        Assert.Equal(flow[^1].Max.X + Gap, anchored[0].Min.X, 3);
        for (var i = 1; i < anchored.Length; i++)
            Assert.Equal(anchored[i - 1].Max.X + Gap, anchored[i].Min.X, 3);
    }

    [Fact]
    public void The_messages_provider_marks_send_mod_and_the_sync_and_transfer_pills_right_anchored()
    {
        // The user directive: Send mod hugs the right side and the sync button sits right
        // after it. The provider marks the whole dynamic tail AnchorRight (flow stays classic).
        var p = new WardrobeBridge.Ui.MessagesHeaderProvider(new WardrobeBridge.Ui.MessagesHeaderProvider.Callbacks
        {
            SendMod = () => { },
            SyncState = _ => SyncPairs.PairState.Incoming,
            TransferState = _ => TransferState.State.OfferedIn,
        });
        var resolved = AppHeader.Resolve(p.GetActionList(new AppHeader.IAppHeaderState
        {
            AppId = MessagingGate.AppId,
            State = new WardrobeBridge.Ui.MessagesHeaderProvider.State { SelectedPeer = "alice" },
        }));
        var ids = resolved.Select(a => a.Id).ToArray();
        Assert.Equal(new[] { "back", "new-message", "pop-out", "send-mod",
            "sync-approve", "sync-deny", "tx-tx-accept", "tx-tx-decline" }, ids);
        foreach (var a in resolved)
        {
            var anchored = a.Id == "send-mod" || a.Id.StartsWith("sync-") || a.Id.StartsWith("tx-");
            Assert.Equal(anchored, a.AnchorRight);
        }
        // Send mod precedes every sync pill in the resolved (and therefore returned) order.
        Assert.True(Array.IndexOf(ids, "send-mod") < Array.IndexOf(ids, "sync-approve"));
        Assert.True(Array.IndexOf(ids, "sync-deny") < Array.IndexOf(ids, "tx-tx-accept"));

        // Laid out against the bar's right inset: the tail ends at the limit, Send mod left of sync.
        var slots = AppHeader.Layout(resolved, new float[resolved.Count], BarTop, BarHeight,
            CentreMinX, CentreMaxX, PillH, PillPad, Gap, rightLimitX: BarRightX);
        Assert.Equal(BarRightX, slots.Single(s => s.Action.Id == "tx-tx-decline").Max.X, 3);
        Assert.True(slots.Single(s => s.Action.Id == "send-mod").Max.X
                    < slots.Single(s => s.Action.Id == "sync-approve").Min.X);
    }

    // ---- overflow clamp ----------------------------------------------------------------------

    [Fact]
    public void Slots_overflowing_the_bar_are_clamped_to_a_leading_prefix()
    {
        // A narrow bar: only the prefix that fits before the right inset is drawn/hittable.
        // FittingCount stops at the first slot that would cross it (never splits a slot); the
        // bar paints and hit tests only that prefix, so an invisible tail can never steal the
        // app's clicks. (The left-side back slot always fits — its Max.X is left of centre.)
        var actions = AppHeader.Resolve(Pilot());
        var slots = SlotsFor(actions);
        var narrow = slots[1].Max.X + 1f; // one px past the "+" slot's right edge
        Assert.Equal(2, AppHeader.FittingCount(slots, narrow));
        Assert.Equal(slots.Count, AppHeader.FittingCount(slots, BarRightX));
        // A click on the overflowing tail is not hittable when only the prefix is visible.
        Assert.Null(AppHeader.HitTest(slots, slots[2].Centre, AppHeader.FittingCount(slots, narrow)));
    }

    [Fact]
    public void A_zero_visible_count_disables_every_slot()
    {
        var slots = SlotsFor(AppHeader.Resolve(Pilot()));
        foreach (var s in slots)
            Assert.Null(AppHeader.HitTest(slots, s.Centre, 0));
    }

    // ---- hide while animating; reduced motion snaps ------------------------------------------

    [Fact]
    public void Actions_are_hidden_while_the_bar_animates_unless_reduced_motion()
    {
        // Default motion: the actions vanish while the pill transitions (they do not slide).
        Assert.True(AppHeader.ActionsHidden(animating: true, reducedMotion: false));
        // Reduced motion: the bar snaps; there is no slide to hide behind, so they are present.
        Assert.False(AppHeader.ActionsHidden(animating: true, reducedMotion: true));
        // Steady state: always visible.
        Assert.False(AppHeader.ActionsHidden(animating: false, reducedMotion: false));
        Assert.False(AppHeader.ActionsHidden(animating: false, reducedMotion: true));
    }

    // ---- the registry ------------------------------------------------------------------------

    private sealed class FakeProvider : AppHeader.IAppHeaderProvider
    {
        public required string AppId { get; init; }
        public IReadOnlyList<AppHeader.AppHeaderAction>? Actions { get; set; }
        public AppHeader.AppHeaderAction? Requested { get; set; }
        public Func<AppHeader.IAppHeaderState, IReadOnlyList<AppHeader.AppHeaderAction>?>? Handler { get; set; }
        public int Calls { get; private set; }
        public AppHeader.IAppHeaderState? LastState { get; private set; }
        public bool Throw { get; set; }

        public IReadOnlyList<AppHeader.AppHeaderAction>? GetActionList(AppHeader.IAppHeaderState state)
        {
            Calls++;
            LastState = state;
            if (Throw) throw new InvalidOperationException("provider blew up");
            return Handler is not null ? Handler(state) : Actions;
        }

        public AppHeader.AppHeaderAction? RequestedHeaderAction => Requested;
    }

    private static AppHeader.IAppHeaderState State(string appId, bool animating = false, object? state = null)
        => new AppHeader.IAppHeaderState { AppId = appId, Animating = animating, State = state };

    public void DisposeRegistry() => AppHeaderRegistry.Clear();

    [Fact]
    public void An_unregistered_app_has_no_actions()
    {
        AppHeaderRegistry.Clear();
        try
        {
            var got = AppHeaderRegistry.ActionsFor("messages", State("messages"));
            Assert.Empty(got);
            Assert.False(AppHeaderRegistry.Has("messages"));
            // Null/blank ids never throw and never resolve.
            Assert.Empty(AppHeaderRegistry.ActionsFor(null, State("")));
            Assert.Empty(AppHeaderRegistry.ActionsFor("  ", State("  ")));
        }
        finally { AppHeaderRegistry.Clear(); }
    }

    [Fact]
    public void A_registered_apps_actions_resolve_through_the_registry()
    {
        AppHeaderRegistry.Clear();
        try
        {
            var provider = new FakeProvider { AppId = "messages", Actions = new[] { A("options", 1, glyph: "o"), A("back", 0, glyph: "<") } };
            AppHeaderRegistry.Register(provider);
            var got = AppHeaderRegistry.ActionsFor("messages", State("messages"));
            Assert.Equal(new[] { "back", "options" }, got.Select(a => a.Id));
            // The provider only sees its own app's id.
            Assert.Equal("messages", provider.LastState!.AppId);
            // Another app does not borrow Messages' actions.
            Assert.Empty(AppHeaderRegistry.ActionsFor("kupo", State("kupo")));
        }
        finally { AppHeaderRegistry.Clear(); }
    }

    [Fact]
    public void The_provider_receives_the_shells_state_every_frame()
    {
        AppHeaderRegistry.Clear();
        try
        {
            object state = new { Peer = "alice", PoppedOut = true };
            var provider = new FakeProvider
            {
                AppId = "messages",
                Handler = s =>
                {
                    var st = (dynamic)s.State!;
                    return st.PoppedOut
                        ? new[] { A("pop-in", 20, glyph: "Pop in", tone: AppHeader.ActionTone.Emphasised) }
                        : new[] { A("pop-out", 20, glyph: "Pop out") };
                },
            };
            AppHeaderRegistry.Register(provider);
            var got = AppHeaderRegistry.ActionsFor("messages", State("messages", state: state));
            Assert.Equal("pop-in", got.Single().Id);
            Assert.Equal(AppHeader.ActionTone.Emphasised, got.Single().Tone);
            Assert.Equal(state, provider.LastState!.State);
            Assert.Equal(1, provider.Calls);
        }
        finally { AppHeaderRegistry.Clear(); }
    }

    [Fact]
    public void Re_registering_an_app_replaces_its_provider_without_duplicating_actions()
    {
        AppHeaderRegistry.Clear();
        try
        {
            AppHeaderRegistry.Register(new FakeProvider { AppId = "messages", Actions = new[] { A("old", 0) } });
            AppHeaderRegistry.Register(new FakeProvider { AppId = "messages", Actions = new[] { A("new", 0) } });
            var got = AppHeaderRegistry.ActionsFor("messages", State("messages"));
            Assert.Equal(new[] { "new" }, got.Select(a => a.Id)); // not old+new, not duplicated
        }
        finally { AppHeaderRegistry.Clear(); }
    }

    [Fact]
    public void A_throwing_provider_never_breaks_the_bar()
    {
        AppHeaderRegistry.Clear();
        try
        {
            AppHeaderRegistry.Register(new FakeProvider { AppId = "messages", Throw = true });
            Assert.Empty(AppHeaderRegistry.ActionsFor("messages", State("messages")));
            Assert.Null(AppHeaderRegistry.RequestedFor("messages"));
        }
        finally { AppHeaderRegistry.Clear(); }
    }

    [Fact]
    public void A_one_shot_request_is_published_by_the_provider_for_the_shell()
    {
        AppHeaderRegistry.Clear();
        try
        {
            var req = A("new-message", glyph: "+");
            AppHeaderRegistry.Register(new FakeProvider { AppId = "messages", Requested = req });
            Assert.Same(req, AppHeaderRegistry.RequestedFor("messages"));
            Assert.Null(AppHeaderRegistry.RequestedFor("kupo")); // no provider, no request
            Assert.Null(AppHeaderRegistry.RequestedFor(null));
        }
        finally { AppHeaderRegistry.Clear(); }
    }

    [Fact]
    public void Unregister_and_clear_drop_the_providers()
    {
        AppHeaderRegistry.Clear();
        try
        {
            AppHeaderRegistry.Register(new FakeProvider { AppId = "a", Actions = new[] { A("x", 0) } });
            AppHeaderRegistry.Register(new FakeProvider { AppId = "b", Actions = new[] { A("y", 0) } });
            AppHeaderRegistry.Unregister("a");
            Assert.False(AppHeaderRegistry.Has("a"));
            Assert.True(AppHeaderRegistry.Has("b"));
            Assert.Empty(AppHeaderRegistry.ActionsFor("a", State("a")));
            AppHeaderRegistry.Clear();
            Assert.False(AppHeaderRegistry.Has("b"));
        }
        finally { AppHeaderRegistry.Clear(); }
    }

    // ---- click routing composed with the notifications panel ---------------------------------

    private static HeaderClickRouting.Target Route(
        Vector2 mouse, IReadOnlyList<AppHeader.Slot> slots, int visibleCount,
        bool panelOpen = false, bool panelVisible = false, bool hasChip = true)
        => HeaderClickRouting.Resolve(
            panelOpen, panelVisible, hasPanelRect: panelVisible,
            mouse, ChipMin, ChipMax, hasChip, PanelMin, PanelMax, slots, visibleCount);

    [Fact]
    public void A_header_action_fires_when_no_panel_is_open()
    {
        var slots = SlotsFor(AppHeader.Resolve(Pilot()));
        var target = Route(slots[2].Centre, slots, slots.Count);
        Assert.Equal(HeaderClickRouting.Target.Action, target);
        Assert.Equal("pop-out", HeaderClickRouting.ResolveAction(target, slots, slots.Count, slots[2].Centre));
        Assert.False(HeaderClickRouting.SwallowsClick(target)); // the bar's own click: never swallowed
    }

    [Fact]
    public void A_header_click_fires_on_the_release_only_when_the_press_owned_the_same_action()
    {
        // ImGui's InvisibleButton reports the click on the RELEASE frame while IsMouseClicked is
        // true only on the PRESS frame; the shell latches the press's decision and fires when
        // the widget completes. These are the exact cases the shell feeds it.
        // 1. Press on "pop-out" with no panel open, the same pill completes the click -> fires.
        Assert.True(HeaderClickRouting.FiresOnRelease(
            HeaderClickRouting.Target.Action, "pop-out", "pop-out"));
        // 2. Press on "pop-out" but a DIFFERENT pill completes the click -> no fire.
        Assert.False(HeaderClickRouting.FiresOnRelease(
            HeaderClickRouting.Target.Action, "pop-out", "new-message"));
        // 3. Press while the notifications panel was open (head press was Outside) -> no fire,
        //    even though the release lands on the pill (the panel dismissal owns the click).
        Assert.False(HeaderClickRouting.FiresOnRelease(
            HeaderClickRouting.Target.Outside, null, "pop-out"));
        // 4. Press off the strip (Underneath) -> never fires.
        Assert.False(HeaderClickRouting.FiresOnRelease(
            HeaderClickRouting.Target.Underneath, null, "pop-out"));
        // 5. A release with no widget id (nothing completed) -> no fire.
        Assert.False(HeaderClickRouting.FiresOnRelease(
            HeaderClickRouting.Target.Action, "pop-out", null));
        // 6. The end-to-end shape: resolve at the press, latch the id, the pill reports on release.
        var slots = SlotsFor(AppHeader.Resolve(Pilot()));
        var pressTarget = Route(slots[2].Centre, slots, slots.Count);
        var pressId = HeaderClickRouting.ResolveAction(pressTarget, slots, slots.Count, slots[2].Centre);
        Assert.True(HeaderClickRouting.FiresOnRelease(pressTarget, pressId, "pop-out"));
    }

    [Fact]
    public void A_click_off_the_strip_and_chip_stays_underneath()
    {
        var slots = SlotsFor(AppHeader.Resolve(Pilot()));
        Assert.Equal(HeaderClickRouting.Target.Underneath, Route(new Vector2(200f, 15f), slots, slots.Count));
    }

    [Fact]
    public void A_click_on_a_header_action_while_the_panel_is_open_dismisses_the_panel_not_the_action()
    {
        // The user's rule: while the notifications panel is open, a click on a header action
        // belongs to the panel — it DISMISSES the panel and the action must NOT fire.
        var slots = SlotsFor(AppHeader.Resolve(Pilot()));
        var click = slots[1].Centre; // the "+"
        var target = Route(click, slots, slots.Count, panelOpen: true, panelVisible: true);
        Assert.Equal(HeaderClickRouting.Target.Outside, target);
        Assert.Null(HeaderClickRouting.ResolveAction(target, slots, slots.Count, click));
        Assert.False(HeaderClickRouting.SwallowsClick(target)); // an outside dismiss keeps click-through
    }

    [Fact]
    public void A_click_on_the_open_panel_rect_is_swallowed_even_over_an_action_slot()
    {
        // Where the panel's rect covers an action slot, the panel wins (swallowed): the
        // action never fires and nothing underneath reacts. The bar's slot band ends at
        // y=27.5 and the panel starts at y=30, so the overlap is tested with a synthetic slot
        // placed under the panel's rect (the real bar never draws one there — the rule still
        // must hold if a future layout lets a slot and the panel overlap).
        var slot = new AppHeader.Slot(
            AppHeader.Resolve(new[] { A("under", 0, glyph: "x") })[0],
            new Vector2(PanelMin.X + 10f, PanelMin.Y),
            new Vector2(PanelMax.X - 10f, PanelMax.Y - 10f));
        var slots = new[] { slot };
        var click = slot.Centre;
        Assert.Equal("under", AppHeader.HitTest(slots, click, 1)); // a slot hit on its own…
        var target = Route(click, slots, 1, panelOpen: true, panelVisible: true);
        Assert.Equal(HeaderClickRouting.Target.Panel, target); // …loses to the open panel
        Assert.True(HeaderClickRouting.SwallowsClick(target));
        Assert.Null(HeaderClickRouting.ResolveAction(target, slots, 1, click));
    }

    [Fact]
    public void The_notification_chip_keeps_priority_over_the_actions_and_the_panel()
    {
        // The chip is drawn before the actions; a click on it toggles the panel regardless of
        // the panel or any slot under the mouse.
        var slots = SlotsFor(AppHeader.Resolve(Pilot()));
        var chipCentre = (ChipMin + ChipMax) * 0.5f;
        foreach (var open in new[] { false, true })
        {
            var target = Route(chipCentre, slots, slots.Count, panelOpen: open, panelVisible: open);
            Assert.Equal(HeaderClickRouting.Target.Chip, target);
            Assert.False(HeaderClickRouting.SwallowsClick(target));
            Assert.Null(HeaderClickRouting.ResolveAction(target, slots, slots.Count, chipCentre));
        }
    }

    [Fact]
    public void A_panel_that_is_closed_leaves_the_header_action_to_fire()
    {
        var slots = SlotsFor(AppHeader.Resolve(Pilot()));
        // panelOpen=false: the panel's own rules return Underneath, so the action owns the click.
        var target = Route(slots[0].Centre, slots, slots.Count, panelOpen: false, panelVisible: false);
        Assert.Equal(HeaderClickRouting.Target.Action, target);
        Assert.Equal("back", HeaderClickRouting.ResolveAction(target, slots, slots.Count, slots[0].Centre));
    }

    [Fact]
    public void A_panel_closed_but_still_sliding_out_never_blocks_a_header_action()
    {
        // BubbleOpen=false with the panel still fading out: the panel owns nothing, the click
        // on a header action fires as normal.
        var slots = SlotsFor(AppHeader.Resolve(Pilot()));
        var target = HeaderClickRouting.Resolve(
            panelOpen: false, panelVisible: true, hasPanelRect: true,
            slots[1].Centre, ChipMin, ChipMax, hasChip: true, PanelMin, PanelMax, slots, slots.Count);
        Assert.Equal(HeaderClickRouting.Target.Action, target);
    }

    [Fact]
    public void Only_the_visible_prefix_of_slots_is_hittable()
    {
        var slots = SlotsFor(AppHeader.Resolve(Pilot()));
        // 2 visible: the third slot's click must not be picked up as an action.
        Assert.Equal(HeaderClickRouting.Target.Underneath,
            Route(slots[2].Centre, slots, visibleCount: 2));
        Assert.Equal(HeaderClickRouting.Target.Action,
            Route(slots[1].Centre, slots, visibleCount: 2));
    }

    [Fact]
    public void Every_combination_resolves_to_a_defined_target()
    {
        var slots = SlotsFor(AppHeader.Resolve(Pilot()));
        foreach (var open in new[] { true, false })
        foreach (var visible in new[] { true, false })
        foreach (var hasChip in new[] { true, false })
        foreach (var count in new[] { 0, slots.Count })
        {
            foreach (var mouse in new[] { slots[0].Centre, slots[2].Centre, (ChipMin + ChipMax) * 0.5f, PanelMin, new Vector2(200f, 15f) })
            {
                var target = HeaderClickRouting.Resolve(open, visible, hasPanelRect: visible,
                    mouse, ChipMin, ChipMax, hasChip, PanelMin, PanelMax, slots, count);
                Assert.True(Enum.IsDefined(target), $"({open},{visible},{hasChip},{count},{mouse}) -> {target}");
            }
        }
    }
}
