using WardrobeBridge.Security;

namespace WardrobeBridge.Ui;

/// <summary>
/// The AetherLens app's status-bar header provider: post detail carries the IN-APP back action
/// in the top bar (the "<" left of the "aetherlens" pill), replacing the in-screen "&lt; back"
/// pill the detail view used to draw. On the feed there is nothing to go back to inside the
/// app, so the provider returns no actions at all (no slot, no gap).
///
/// Pure decision logic (no ImGui): given the state snapshot the provider returns the same
/// resolved, ordered action list the bar paints; the detail close lives in the tablet's
/// callback (<see cref="Callbacks"/>). Registered with <see cref="AppHeaderRegistry"/>.
/// </summary>
internal sealed class AetherLensHeaderProvider : AppHeader.IAppHeaderProvider
{
    /// <summary>App id the tablet publishes while the AetherLens screen is open.</summary>
    public const string AetherLensAppId = "aetherlens";

    public string AppId => AetherLensAppId;

    /// <summary>The app's state the bar passes through each frame: whether a post detail
    /// is open (feed = no back action).</summary>
    public sealed class State
    {
        public bool PostOpen { get; init; }
    }

    /// <summary>The tablet's callbacks (wired once at construction).</summary>
    public sealed class Callbacks
    {
        /// <summary>IN-APP back: close the open post detail and return to the feed.</summary>
        public Action? Back { get; init; }
    }

    private readonly Callbacks _callbacks;

    public AetherLensHeaderProvider(Callbacks callbacks) => _callbacks = callbacks;

    /// <summary>The current state (set by the tablet each frame before the bar draws).</summary>
    public State Current { get; set; } = new();

    /// <summary>Only the detail view contributes an action: the "<" back pill (BackId) that
    /// rides LEFT of the app-name pill. The feed returns <see cref="AppHeader.NoActions"/>.</summary>
    public IReadOnlyList<AppHeader.AppHeaderAction>? GetActionList(AppHeader.IAppHeaderState state)
    {
        var st = state.State as State ?? Current;
        if (!st.PostOpen)
            return AppHeader.NoActions;

        return new List<AppHeader.AppHeaderAction>
        {
            new()
            {
                Id = AppHeader.BackId,
                Glyph = "<",
                Kind = AppHeader.ActionKind.Primary,
                Order = 10,
                Enabled = true,
                Tooltip = "Back to the feed",
                Invoked = _callbacks.Back,
            },
        };
    }
}
