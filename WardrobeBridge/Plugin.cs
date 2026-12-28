using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using WardrobeBridge.Ui;

namespace WardrobeBridge;

public sealed class Plugin : IDalamudPlugin
{
    [PluginService]
    internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;

    [PluginService]
    internal static IPluginLog Log { get; private set; } = null!;

    [PluginService]
    internal static IObjectTable Objects { get; private set; } = null!;

    [PluginService]
    internal static IFramework Framework { get; private set; } = null!;

    [PluginService]
    internal static ICommandManager Commands { get; private set; } = null!;

    [PluginService]
    internal static ITextureProvider Textures { get; private set; } = null!;

    public const string Name = "WardrobeBridge";

    private readonly Configuration _configuration;
    private readonly HttpBridge _bridge;
    private readonly Penumbra _penumbra;
    private readonly ModFolders _folders;
    private readonly Glamourer _glamourer;
    private readonly UiHost _ui;
    private readonly TabletPanel _tablet;
    private readonly ModMeta _meta;

    public Plugin()
    {
        _configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        _configuration.Save(PluginInterface);

        _penumbra = new Penumbra(PluginInterface, Objects, Framework, Log);
        // The bridge's own config dir is pluginConfigs/WardrobeBridge; Penumbra's is a sibling.
        var folders = new ModFolders(_penumbra, PluginInterface.ConfigDirectory.FullName, Log);
        folders.ApplyPenumbraConfigDir(_configuration.PenumbraConfigDir);
        _folders = folders;
        var meta = new ModMeta(_penumbra, Log);
        _meta = meta;
        _glamourer = new Glamourer(PluginInterface, Objects, Framework, Log);
        _bridge = new HttpBridge(_configuration, _penumbra, _glamourer, meta, folders, Log, PluginInterface);
        _bridge.Start();

        // Headless for now: no panels are registered. Future UI modules call _ui.Add(panel).
        _ui = new UiHost();
        _tablet = new TabletPanel(_penumbra, _folders, _meta, _configuration, Log, Textures);
        _ui.Add(_tablet);
        PluginInterface.UiBuilder.Draw += _ui.Draw;
        PluginInterface.UiBuilder.OpenConfigUi += ToggleTablet;
        PluginInterface.UiBuilder.OpenMainUi += ToggleTablet;
        Commands.AddHandler("/wr", new Dalamud.Game.Command.CommandInfo((_, _) => ToggleTablet()) { HelpMessage = "Toggle the Wardrobe tablet" });
        Commands.AddHandler("/wardrobe", new Dalamud.Game.Command.CommandInfo((_, _) => ToggleTablet()) { HelpMessage = "Toggle the Wardrobe tablet" });
    }

    private void ToggleTablet()
    {
        _tablet.Toggle();
        _configuration.Save(PluginInterface);
    }

    public void Dispose()
    {
        PluginInterface.UiBuilder.Draw -= _ui.Draw;
        PluginInterface.UiBuilder.OpenConfigUi -= ToggleTablet;
        PluginInterface.UiBuilder.OpenMainUi -= ToggleTablet;
        Commands.RemoveHandler("/wr");
        Commands.RemoveHandler("/wardrobe");
        _bridge.Dispose();
        _penumbra.Dispose();
    }
}
