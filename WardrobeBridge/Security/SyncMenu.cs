namespace WardrobeBridge.Security;

/// <summary>
/// Pure model for the per-peer sync menu (the popover behind the header's "Sync" pill on a
/// PAIRED conversation): which rows exist, their block-check state, and what a click means
/// for the peer's <see cref="SyncPairs.Blocked"/> flags. Rows are phrased as BLOCKS — a
/// checked row means that capability is blocked FROM the peer (they can no longer send it to
/// us). No ImGui, no Dalamud: the screen renders <see cref="Item"/>s and routes clicks
/// through <see cref="AfterClick"/> / <see cref="SyncInbox"/>.
/// </summary>
public static class SyncMenu
{
    /// <summary>Menu row ids (also the click-routing keys).</summary>
    public const string IdAnimations = "animations";
    public const string IdSounds = "sounds";
    /// <summary>Refuse P2P mod transfers from this peer (pair stays; binaries are refused).</summary>
    public const string IdModData = "moddata";
    /// <summary>Refuse the automatic live mirror of this peer's worn state (manual outfit
    /// shares still work). Distinct from <see cref="IdModData"/> on purpose.</summary>
    public const string IdLiveMirror = "livemirror";
    public const string IdAll = "all";
    public const string IdUnpair = "unpair";

    /// <summary>Menu header (drawn by the screen above the rows).</summary>
    public const string Title = "Block from them:";

    /// <summary>Second header: the opt-in live mirror toggle (not a block — a checked row
    /// means the mirror is ON for this pair; both sides must enable it).</summary>
    public const string LiveTitle = "Live mirror:";

    /// <summary>One menu row.</summary>
    public sealed record Item(string Id, string Label, bool Checked, bool Disabled, bool Dangerous);

    private static readonly Item[] RowShapes =
    [
        new(IdAnimations, "Animations", false, false, false),
        new(IdSounds, "Sounds", false, false, false),
        new(IdModData, "Mod files", false, false, false),
        new(IdLiveMirror, "Live mirror", false, false, false),
        new(IdAll, "Everything", false, false, false),
        new(IdUnpair, "Unpair", false, false, true),
    ];

    /// <summary>The rows for a peer's current pair state, or null when there is no menu (the
    /// header should not offer one). Only a PAIRED peer gets a menu; pending requests answer
    /// through the header pills instead. <paramref name="mirrorEnabled"/> is the local
    /// live-mirror toggle (the mirror is opt-in, not a block; its row is shown CHECKED when
    /// this side wants the mirror on).</summary>
    public static IReadOnlyList<Item>? ItemsFor(SyncPairs.PairState state, SyncPairs.Blocked blocks, bool mirrorEnabled = false)
    {
        if (state != SyncPairs.PairState.Paired)
            return null;
        var all = blocks == SyncPairs.Blocked.All;
        return
        [
            RowShapes[0] with { Checked = (blocks & SyncPairs.Blocked.Animations) != 0, Disabled = all },
            RowShapes[1] with { Checked = (blocks & SyncPairs.Blocked.Sounds) != 0, Disabled = all },
            RowShapes[2] with { Checked = (blocks & SyncPairs.Blocked.ModData) != 0, Disabled = all },
            // Live mirror: a separate opt-in toggle, not affected by the Everything block (the
            // Everything row only disables the *block* rows; mirror-off is (blocks & LiveMirror)).
            RowShapes[3] with { Checked = mirrorEnabled && (blocks & SyncPairs.Blocked.LiveMirror) == 0, Disabled = false },
            RowShapes[4] with { Checked = all },
            RowShapes[5],
        ];
    }

    /// <summary>The blocks after clicking a row (the screen passes the row id). Unpair is NOT
    /// a blocks change — the caller routes it to <see cref="SyncInbox.LocalAction"/> with
    /// <see cref="SyncPairs.Event.Revoke"/> — and LiveMirror is a mirror TOGGLE, not a block:
    /// both live in the caller (<see cref="SyncInbox.LocalAction"/> / mirror service), so they
    /// (and any unknown id) return the flags unchanged.</summary>
    public static SyncPairs.Blocked AfterClick(SyncPairs.Blocked blocks, string id)
    {
        // While "Everything" is set the fine rows are disabled: clearing one of them would
        // ambiguously mean "unblock the other", so clicks on them are no-ops until the user
        // unchecks Everything first.
        if (blocks == SyncPairs.Blocked.All)
            return id == IdAll ? SyncPairs.Blocked.None : blocks;
        return id switch
        {
            IdAnimations => blocks ^ SyncPairs.Blocked.Animations,
            IdSounds => blocks ^ SyncPairs.Blocked.Sounds,
            IdModData => blocks ^ SyncPairs.Blocked.ModData,
            IdAll => SyncPairs.Blocked.All,
            _ => blocks,
        };
    }

    /// <summary>Click semantics for a whole sync menu row: whether it's the mirror toggle,
    /// a blocks change, or Unpair. The screen routes by this instead of duplicating the ids.</summary>
    public enum RowAction
    {
        ToggleBlock,
        ToggleLiveMirror,
        Unpair,
    }

    public static RowAction ActionFor(string id) => id switch
    {
        IdLiveMirror => RowAction.ToggleLiveMirror,
        IdUnpair => RowAction.Unpair,
        _ => RowAction.ToggleBlock,
    };
}
