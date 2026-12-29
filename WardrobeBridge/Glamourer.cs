using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Newtonsoft.Json.Linq;

namespace WardrobeBridge;

/// <summary>
/// Read-only access to the Glamourer plugin's IPC API (https://github.com/Ottermandias/Glamourer).
/// Uses raw IPC labels instead of referencing Glamourer.Api.dll so the bridge does not depend on
/// the plugin's install path or version.
///
/// HTTP requests are handled on a worker thread, while Dalamud's ObjectTable (and the plugins'
/// IPC endpoints) may only be touched on the game's framework thread, so every call here hops
/// there via IFramework.RunOnFrameworkThread.
/// </summary>
public sealed class Glamourer
{
    private const string GetStateLabel = "Glamourer.GetState";
    private const string ApiVersionLabel = "Glamourer.ApiVersion.V2";

    private readonly IObjectTable _objects;
    private readonly IFramework _framework;
    private readonly IPluginLog _log;
    private readonly IDalamudPluginInterface _pi;

    public Glamourer(IDalamudPluginInterface pi, IObjectTable objects, IFramework framework, IPluginLog log)
    {
        _pi = pi;
        _objects = objects;
        _framework = framework;
        _log = log;
    }

    /// <summary>Run on the game's framework thread and wait for the result (caller is a worker thread).</summary>
    private T OnMain<T>(Func<T> func)
        => _framework.RunOnFrameworkThread(func).GetAwaiter().GetResult();

    /// <summary>True when Glamourer's IPC answers.</summary>
    public bool IsAvailable
    {
        get
        {
            try
            {
                return OnMain(() =>
                {
                    var sub = _pi.GetIpcSubscriber<(int, int)>(ApiVersionLabel);
                    var (major, _) = sub.InvokeFunc();
                    return major != -1;
                });
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    /// <summary>Name of the logged-in character, or null if not in game.</summary>
    public string? CharacterName
    {
        get
        {
            try
            {
                return OnMain(() => _objects.LocalPlayer?.Name.TextValue);
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>
    /// The current Glamourer state of the local player as a JSON object, or null when Glamourer is
    /// not available / no character is logged in / Glamourer has no state for the player.
    /// </summary>
    public (string? Error, JObject? State) CurrentState()
    {
        if (!IsAvailable)
            return ("Glamourer is not available.", null);

        try
        {
            return OnMain(() =>
            {
                var player = _objects.LocalPlayer;
                if (player is null)
                    return ("No character is logged in.", (JObject?)null);

                var sub = _pi.GetIpcSubscriber<int, uint, (int Ec, JObject? State)>(GetStateLabel);
                var (ec, state) = sub.InvokeFunc(player.ObjectIndex, 0u);
                // GlamourerApiEc: 0 = Success, 2 = ActorNotFound, 6 = InvalidKey
                if (ec != 0 || state is null)
                    return ($"Glamourer returned {(ec == 2 ? "ActorNotFound" : ec == 6 ? "InvalidKey" : $"error {ec}")}.", null);
                return ((string?)null, state);
            });
        }
        catch (Exception e)
        {
            _log.Warning(e, "WardrobeBridge: Glamourer GetState failed");
            return ($"Glamourer GetState failed: {e.Message}", null);
        }
    }
}
