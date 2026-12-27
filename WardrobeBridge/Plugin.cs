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

    public const string Name = "WardrobeBridge";

    private readonly Configuration _configuration;
    private readonly HttpBridge _bridge;
    private readonly Penumbra _penumbra;
    private readonly ModFolders _folders;
    private readonly Glamourer _glamourer;
    private readonly UiHost _ui;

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
        _glamourer = new Glamourer(PluginInterface, Objects, Framework, Log);
        _bridge = new HttpBridge(_configuration, _penumbra, _glamourer, meta, folders, Log, PluginInterface);
        _bridge.Start();

        // Headless for now: no panels are registered. Future UI modules call _ui.Add(panel).
        _ui = new UiHost();
        PluginInterface.UiBuilder.Draw += _ui.Draw;
    }

    public void Dispose()
    {
        PluginInterface.UiBuilder.Draw -= _ui.Draw;
        _bridge.Dispose();
        _penumbra.Dispose();
    }
}
