using WardrobeBridge.Security;
using WardrobeBridge.Ui;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// The stage-2 per-app header providers (status-bar relocation): AetherLens only offers the
/// IN-APP back action while a post detail is open, and Penumbra offers back + "Folders" (all
/// mods when filtered) + the "Update" filter toggle — all with the tablet's words and the phone
/// shape's icon-only glyphs.
/// </summary>
public class PerAppHeaderProviderTests
{
    private static AppHeader.IAppHeaderState State(string appId, object state, bool iconsOnly = false)
        => new() { AppId = appId, State = state, IconsOnly = iconsOnly };

    // ---- AetherLens ----------------------------------------------------------------------

    [Fact]
    public void AetherLens_feed_offers_no_actions_and_detail_offers_the_back_action()
    {
        var closed = 0;
        var p = new AetherLensHeaderProvider(new AetherLensHeaderProvider.Callbacks { Back = () => closed++ });

        var feed = AppHeader.Resolve(p.GetActionList(State(AetherLensHeaderProvider.AetherLensAppId,
            new AetherLensHeaderProvider.State { PostOpen = false })));
        Assert.Empty(feed);

        var detail = AppHeader.Resolve(p.GetActionList(State(AetherLensHeaderProvider.AetherLensAppId,
            new AetherLensHeaderProvider.State { PostOpen = true })));
        var back = Assert.Single(detail);
        Assert.Equal(AppHeader.BackId, back.Id);
        Assert.Equal("<", back.Glyph);
        Assert.True(back.Enabled);
        back.Invoked!.Invoke();
        Assert.Equal(1, closed);
    }

    // ---- Penumbra ------------------------------------------------------------------------

    [Fact]
    public void Penumbra_mod_list_offers_folders_and_update_and_no_back()
    {
        var p = new PenumbraHeaderProvider(new PenumbraHeaderProvider.Callbacks());
        var actions = AppHeader.Resolve(p.GetActionList(State(PenumbraHeaderProvider.PenumbraAppId,
            new PenumbraHeaderProvider.State())));

        Assert.Equal(new[] { "folders", "updates" }, actions.Select(a => a.Id));
        Assert.Equal("Folders", actions[0].Label);
        Assert.Equal("Update", actions[1].Label);
        // Right of the name pill (the shell's IsLeftSide only moves the "back" id left).
        Assert.False(AppHeader.IsLeftSide(actions[0].Id));
        Assert.False(AppHeader.IsLeftSide(actions[1].Id));
    }

    [Fact]
    public void Penumbra_folders_screen_adds_the_back_action_and_marks_folders_active()
    {
        var backed = 0;
        var p = new PenumbraHeaderProvider(new PenumbraHeaderProvider.Callbacks { Back = () => backed++ });
        var actions = AppHeader.Resolve(p.GetActionList(State(PenumbraHeaderProvider.PenumbraAppId,
            new PenumbraHeaderProvider.State { FoldersOpen = true })));

        Assert.Equal(new[] { AppHeader.BackId, "folders", "updates" }, actions.Select(a => a.Id));
        Assert.True(AppHeader.IsLeftSide(actions[0].Id));
        Assert.Equal(AppHeader.ActionTone.Emphasised, actions[1].Tone);
        actions[0].Invoked!.Invoke();
        Assert.Equal(1, backed);
    }

    [Fact]
    public void Penumbra_with_a_folder_filter_the_folders_action_reads_all_mods()
    {
        var p = new PenumbraHeaderProvider(new PenumbraHeaderProvider.Callbacks());
        var actions = AppHeader.Resolve(p.GetActionList(State(PenumbraHeaderProvider.PenumbraAppId,
            new PenumbraHeaderProvider.State { FolderFiltered = true })));

        Assert.Equal("All mods", actions.Single(a => a.Id == "folders").Label);
    }

    [Fact]
    public void Penumbra_phone_shape_uses_glyphs_only_with_word_tooltips()
    {
        var p = new PenumbraHeaderProvider(new PenumbraHeaderProvider.Callbacks());
        var actions = AppHeader.Resolve(p.GetActionList(State(PenumbraHeaderProvider.PenumbraAppId,
            new PenumbraHeaderProvider.State { FoldersOpen = true }, iconsOnly: true)));

        foreach (var a in actions)
            Assert.Null(a.Label);
        Assert.Equal("<", actions.Single(a => a.Id == AppHeader.BackId).Glyph);
        Assert.Equal("▤", actions.Single(a => a.Id == "folders").Glyph);
        Assert.Equal("↑", actions.Single(a => a.Id == "updates").Glyph);
        Assert.All(actions, a => Assert.False(string.IsNullOrWhiteSpace(a.Tooltip)));
    }

    [Fact]
    public void Penumbra_update_toggle_reads_active_when_on()
    {
        var p = new PenumbraHeaderProvider(new PenumbraHeaderProvider.Callbacks());
        var off = AppHeader.Resolve(p.GetActionList(State(PenumbraHeaderProvider.PenumbraAppId,
            new PenumbraHeaderProvider.State { OnlyUpdates = false }))).Single(a => a.Id == "updates");
        var on = AppHeader.Resolve(p.GetActionList(State(PenumbraHeaderProvider.PenumbraAppId,
            new PenumbraHeaderProvider.State { OnlyUpdates = true }))).Single(a => a.Id == "updates");

        Assert.Equal(AppHeader.ActionTone.Normal, off.Tone);
        Assert.Equal(AppHeader.ActionTone.Emphasised, on.Tone);
    }
}
