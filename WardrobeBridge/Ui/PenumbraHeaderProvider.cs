using WardrobeBridge.Security;

namespace WardrobeBridge.Ui;

/// <summary>
/// The Penumbra app's (mods browser) status-bar header provider: the two controls that used to
/// sit on the mod list's own first row now ride in the top bar beside the "penumbra" pill —
/// "Folders" (jump to the folder browser; reads "All mods" while a folder filter is active) and
/// the "Update" filter toggle (only mods with an available update). The search field stays
/// in-screen on both the mod list and the folders screen.
///
/// Pure decision logic (no ImGui): given the state snapshot the provider returns the same
/// resolved, ordered action list the bar paints; the fold-in navigation lives in the tablet's
/// callbacks (<see cref="Callbacks"/>). Registered with <see cref="AppHeaderRegistry"/>.
/// </summary>
internal sealed class PenumbraHeaderProvider : AppHeader.IAppHeaderProvider
{
    /// <summary>App id the tablet publishes while a Penumbra screen (mod list, folders, detail)
    /// is open — the same id the provider registers under.</summary>
    public const string PenumbraAppId = "penumbra";

    public string AppId => PenumbraAppId;

    /// <summary>The app's state the bar passes through each frame (built by the tablet):
    /// which Penumbra screen is open and whether the folder filter / update filter are on.</summary>
    public sealed class State
    {
        /// <summary>True when the folder browser screen is the one on screen (the Folders
        /// action is then active and its click is a no-op — already there).</summary>
        public bool FoldersOpen { get; init; }
        /// <summary>True when a folder filter narrows the mod list (the Folders pill reads
        /// "All mods" and its click clears the filter instead).</summary>
        public bool FolderFiltered { get; init; }
        /// <summary>True while the "only mods with an update" filter is on.</summary>
        public bool OnlyUpdates { get; init; }
    }

    /// <summary>The tablet's callbacks for the actions (wired once at construction).</summary>
    public sealed class Callbacks
    {
        /// <summary>IN-APP back: the folder browser returns to the mod list / a filtered list
        /// clears its folder filter. Never the shell's close-the-app.</summary>
        public Action? Back { get; init; }
        /// <summary>The Folders action: open the folder browser (clearing the filter/search),
        /// or clear an active folder filter back to the full list.</summary>
        public Action? Folders { get; init; }
        /// <summary>The Update toggle: flip the "only mods with an update" filter.</summary>
        public Action? ToggleUpdates { get; init; }
    }

    private readonly Callbacks _callbacks;

    public PenumbraHeaderProvider(Callbacks callbacks) => _callbacks = callbacks;

    /// <summary>The current state (set by the tablet each frame before the bar draws).</summary>
    public State Current { get; set; } = new();

    /// <summary>The actions, in bar order: back (10, LEFT of the name pill, only on the folder
    /// browser or with a folder filter active) · Folders (20) · Update (30), both RIGHT, so at
    /// most two fit before the overflow pill takes over. Compact shape (IconsOnly, phone):
    /// glyph-only pills ("▤" folders / "✦" all mods, "↑" update) with word tooltips; tablet
    /// keeps the words.</summary>
    public IReadOnlyList<AppHeader.AppHeaderAction>? GetActionList(AppHeader.IAppHeaderState state)
    {
        var st = state.State as State ?? Current;
        var iconsOnly = state.IconsOnly;
        var filtered = st.FolderFiltered;

        var actions = new List<AppHeader.AppHeaderAction>();
        // In-app back only where the app has somewhere to go back to inside itself: on the
        // folder browser (-> mod list) or with a folder filter active (-> all mods).
        if (st.FoldersOpen || filtered)
        {
            actions.Add(new AppHeader.AppHeaderAction
            {
                Id = AppHeader.BackId,
                Glyph = "<",
                Kind = AppHeader.ActionKind.Primary,
                Order = 10,
                Enabled = true,
                Tooltip = st.FoldersOpen ? "Back to mods" : "Show all mods",
                Invoked = _callbacks.Back,
            });
        }
        actions.Add(new AppHeader.AppHeaderAction
        {
            Id = "folders",
            Glyph = iconsOnly ? (filtered ? "✦" : "▤") : "",
            Label = iconsOnly ? null : (filtered ? "All mods" : "Folders"),
            Kind = AppHeader.ActionKind.Primary,
            Order = 20,
            Tone = st.FoldersOpen || filtered ? AppHeader.ActionTone.Emphasised : AppHeader.ActionTone.Normal,
            Tooltip = filtered ? "Show all mods" : "Browse folders",
            Invoked = _callbacks.Folders,
        });
        actions.Add(new AppHeader.AppHeaderAction
        {
            Id = "updates",
            Glyph = iconsOnly ? "↑" : "",
            Label = iconsOnly ? null : "Update",
            Kind = AppHeader.ActionKind.Toggle,
            Order = 30,
            Tone = st.OnlyUpdates ? AppHeader.ActionTone.Emphasised : AppHeader.ActionTone.Normal,
            Tooltip = st.OnlyUpdates ? "Show all mods (updates filter on)" : "Show only mods with updates",
            Invoked = _callbacks.ToggleUpdates,
        });
        return actions;
    }
}
