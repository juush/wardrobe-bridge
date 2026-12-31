using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;

namespace WardrobeBridge;

/// <summary>
/// Reads the local player's current ClassJob (the game's ClassJob sheet row id) straight out of
/// the character struct — the same source <see cref="ModelCapture"/> uses for the character's
/// draw object, so no extra Dalamud service is needed. The app polls the bridge for the job to
/// drive job-change automations; the bridge only reports the id, the app owns all automation
/// logic.
/// </summary>
public sealed unsafe class JobTracker
{
    private readonly IObjectTable _objects;
    private readonly IFramework _framework;

    public JobTracker(IObjectTable objects, IFramework framework)
    {
        _objects = objects;
        _framework = framework;
    }

    /// <summary>The current ClassJob id (ClassJob sheet row id, 1-based), or null when not in game.</summary>
    public uint? CurrentJobId
    {
        get
        {
            try
            {
                return _framework.RunOnFrameworkThread(() =>
                {
                    var player = _objects.LocalPlayer;
                    if (player is null)
                        return (uint?)null;
                    var character = (Character*)player.Address;
                    if (character is null)
                        return null;
                    return character->ClassJob;
                }).GetAwaiter().GetResult();
            }
            catch
            {
                return null;
            }
        }
    }
}
