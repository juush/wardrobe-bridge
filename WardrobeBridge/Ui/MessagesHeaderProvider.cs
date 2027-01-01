using WardrobeBridge.Security;

namespace WardrobeBridge.Ui;

/// <summary>
/// The Messages app's header-action provider (the pilot of the dynamic status bar): the app's
/// contextual actions appear IN LINE beside the app name in the top bar — back (to home), "+"
/// (new message / focus the composer), pop-out toggle and close.
///
/// Pure decision logic lives here (no ImGui): given the app's state snapshot the provider
/// returns the same resolved, ordered action list the bar paints; the callbacks are wired in
/// by the tablet so the bar needs no knowledge of the Messages screen. One provider per app,
/// registered with <see cref="AppHeaderRegistry"/>.
/// </summary>
internal sealed class MessagesHeaderProvider : AppHeader.IAppHeaderProvider
{
    public string AppId => MessagingGate.AppId;

    /// <summary>The app's state the bar passes through each frame (built by the tablet):
    /// whether the app is animating (actions hidden), and the app's live state (conversation
    /// selected, popped out, messenger available).</summary>
    public sealed class State
    {
        /// <summary>The peer whose chat is open in the tablet, or null (list-only view).</summary>
        public string? SelectedPeer { get; init; }
        /// <summary>True when the selected conversation is floating in its own window.</summary>
        public bool PoppedOut { get; init; }
        /// <summary>True when the messenger is available (a "+" that can do nothing is disabled).</summary>
        public bool CanMessage { get; init; } = true;
    }

    /// <summary>The tablet's callbacks for the pilot actions (wired once at construction).</summary>
    public sealed class Callbacks
    {
        /// <summary>Back to the home screen / close the app.</summary>
        public Action? Back { get; init; }
        /// <summary>"+" — open the new-message picker, or focus the composer when a chat is open.</summary>
        public Action? NewMessage { get; init; }
        /// <summary>Pop the selected conversation out into its own floating window.</summary>
        public Action? PopOut { get; init; }
        /// <summary>Pop a floating conversation back in.</summary>
        public Action? PopIn { get; init; }
        /// <summary>Close the app (same as back today).</summary>
        public Action? Close { get; init; }
    }

    private readonly Callbacks _callbacks;

    public MessagesHeaderProvider(Callbacks callbacks) => _callbacks = callbacks;

    /// <summary>The current state (set by the tablet each frame before the bar draws).</summary>
    public State Current { get; set; } = new();

    /// <summary>
    /// The pilot's actions, in bar order: back (10) · "+" (20) · pop out / pop in (30) ·
    /// close (40). "Pop out" is only enabled while a conversation is selected and not already
    /// floating; when it floats the same slot reads "Pop in" (accent, active) and pops back in.
    /// A disabled action holds its space/zone — the bar paints it muted and a click is a no-op.
    /// </summary>
    public IReadOnlyList<AppHeader.AppHeaderAction>? GetActionList(AppHeader.IAppHeaderState state)
    {
        var st = state.State as State ?? Current;
        var selected = st.SelectedPeer;
        var popped = st.PoppedOut;

        return new[]
        {
            new AppHeader.AppHeaderAction
            {
                Id = AppHeader.BackId,
                Glyph = "<",
                Kind = AppHeader.ActionKind.Primary,
                Order = 10,
                Tooltip = "Back to home",
                Invoked = _callbacks.Back,
            },
            new AppHeader.AppHeaderAction
            {
                Id = "new-message",
                Glyph = "+",
                Kind = AppHeader.ActionKind.Primary,
                Order = 20,
                Enabled = st.CanMessage,
                Tooltip = selected is null ? "New message" : "Write a message",
                Invoked = _callbacks.NewMessage,
            },
            popped
                ? new AppHeader.AppHeaderAction
                {
                    Id = "pop-in",
                    Glyph = "Pop in",
                    Kind = AppHeader.ActionKind.Toggle,
                    Order = 30,
                    Enabled = selected is not null,
                    Tone = AppHeader.ActionTone.Emphasised,
                    Tooltip = "Bring the chat back into the tablet",
                    Invoked = _callbacks.PopIn,
                }
                : new AppHeader.AppHeaderAction
                {
                    Id = "pop-out",
                    Glyph = "Pop out",
                    Kind = AppHeader.ActionKind.Toggle,
                    Order = 30,
                    Enabled = selected is not null,
                    Tooltip = "Open the chat in its own window",
                    Invoked = _callbacks.PopOut,
                },
            new AppHeader.AppHeaderAction
            {
                Id = AppHeader.CloseId,
                Glyph = "x",
                Kind = AppHeader.ActionKind.Close,
                Order = 40,
                Tooltip = "Close",
                Invoked = _callbacks.Close,
            },
        };
    }
}
