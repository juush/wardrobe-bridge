using System.Text.Json;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using WardrobeBridge.Security;

namespace WardrobeBridge;

/// <summary>
/// Access to the SimpleHeels plugin's IPC API (SimpleHeels 0.11.1.14, api version (2, 5); no
/// NuGet package — the labels/signatures below were read from the installed plugin's IL):
///
///   SimpleHeels.ApiVersion                       -> (int Breaking, int Feature) = (2, 5)
///   SimpleHeels.GetLocalPlayer                   -> string (IpcCharacterConfig JSON: the
///                                                    PORTABLE subset DefaultOffset +
///                                                    EmoteConfigs + TempOffset + Tags; the
///                                                    plugin's ShouldSerializeHeelsConfig()
///                                                    returns false, so per-model HeelsConfig is
///                                                    NOT in this JSON)
///   SimpleHeels.RegisterPlayer(int objectIndex, string json)   (action)
///   SimpleHeels.UnregisterPlayer(int objectIndex)               (action)
///
/// KEY ASSUMPTION (needs in-game verification): SimpleHeels' IpcCharacterConfig suppresses
/// HeelsConfig when SERIALISING, but its deserialiser is Newtonsoft JsonConvert.DeserializeObject
/// <IpcCharacterConfig> and CharacterConfig.HeelsConfig is a public field with no JsonIgnore,
/// so a HeelsConfig array INJECTED into the RegisterPlayer JSON is deserialised onto the
/// applied config. SimpleHeels does not read the config file again after startup (and saves it
/// on unload / IdentifyAs edits), so the IPC path is preferred; the file-write fallback writes
/// <c>pluginConfigs/SimpleHeels.json</c> and is marked pending_restart.
///
/// Authoritative offsets live per model in SimpleHeels.json's WorldCharacterDictionary
/// ([worldId][characterName].HeelsConfig). Capture reads that file (read-only) and attaches the
/// character's HeelsConfig entries to the portable IPC snapshot — see
/// <see cref="HeelsExtras.ResolveCharacter"/> (honours IdentifyAs). No entry is ever created
/// for an unknown character.
///
/// Mirrors <see cref="Glamourer"/>: framework hops awaited and bounded, gate serialised,
/// missing plugin -> ok=false reason, never throws into the framework thread.
/// </summary>
public sealed class SimpleHeels : IDisposable
{
    private const string ApiVersionLabel = "SimpleHeels.ApiVersion";
    private const string GetLocalPlayerLabel = "SimpleHeels.GetLocalPlayer";
    private const string RegisterPlayerLabel = "SimpleHeels.RegisterPlayer";
    private const string UnregisterPlayerLabel = "SimpleHeels.UnregisterPlayer";

    private const int ExpectedBreaking = 2;

    private static readonly TimeSpan HopTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan GateTimeout = TimeSpan.FromSeconds(10);

    private readonly IObjectTable _objects;
    private readonly IFramework _framework;
    private readonly IPluginLog _log;
    private readonly IDalamudPluginInterface _pi;
    private readonly string _pluginConfigsDir;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>The SimpleHeels config JSON path: <c>&lt;pluginConfigs&gt;/SimpleHeels.json</c>,
    /// the sibling of the bridge's own pluginConfigs/WardrobeBridge directory.</summary>
    public string ConfigPath => Path.Combine(_pluginConfigsDir, "SimpleHeels.json");

    public SimpleHeels(IDalamudPluginInterface pi, IObjectTable objects, IFramework framework, IPluginLog log)
    {
        _pi = pi;
        _objects = objects;
        _framework = framework;
        _log = log;
        // ConfigDirectory = .../pluginConfigs/WardrobeBridge; SimpleHeels' config is its sibling.
        _pluginConfigsDir = pi.ConfigDirectory.Parent?.FullName
            ?? pi.ConfigDirectory.FullName;
    }

    private async Task<(bool Ok, T? Value)> OnMainAsync<T>(Func<T> func, CancellationToken ct = default)
    {
        try
        {
            var task = _framework.RunOnFrameworkThread(func);
            var value = await task.WaitAsync(HopTimeout, ct).ConfigureAwait(false);
            return (true, value);
        }
        catch (TimeoutException)
        {
            _log.Warning("Atelier: SimpleHeels framework hop timed out (game thread busy?)");
            return (false, default);
        }
        catch (OperationCanceledException)
        {
            return (false, default);
        }
    }

    private async Task<IDisposable?> EnterGateAsync(CancellationToken ct)
    {
        if (!await _gate.WaitAsync(GateTimeout, ct).ConfigureAwait(false))
            return null;
        return new Releaser(_gate);
    }

    private sealed class Releaser : IDisposable
    {
        private readonly SemaphoreSlim _gate;
        private bool _released;
        public Releaser(SemaphoreSlim gate) => _gate = gate;
        public void Dispose()
        {
            if (_released) return;
            _released = true;
            _gate.Release();
        }
    }

    /// <summary>Identity used to find the character's SimpleHeels.json entry.</summary>
    public readonly record struct CharacterIdentity(string Name, uint WorldId, ulong ContentId);

    private (bool Available, CharacterIdentity? Identity) ProbeOnMain()
    {
        var available = false;
        try
        {
            var ver = _pi.GetIpcSubscriber<(int, int)>(ApiVersionLabel);
            var (breaking, _) = ver.InvokeFunc();
            available = breaking == ExpectedBreaking;
        }
        catch
        {
            // SimpleHeels not loaded.
        }
        if (!available) return (false, null);
        CharacterIdentity? id = null;
        try
        {
            var player = _objects.LocalPlayer;
            if (player is not null)
            {
                var name = player.Name.TextValue;
                var world = (uint)player.HomeWorld.RowId;
                var cid = player.ContentId;
                if (!string.IsNullOrWhiteSpace(name))
                    id = new CharacterIdentity(name, world, cid);
            }
        }
        catch
        {
            // not in game
        }
        return (true, id);
    }

    /// <summary>
    /// Capture the local player's heels subset: the portable GetLocalPlayer IPC snapshot plus
    /// the character's HeelsConfig entries read from SimpleHeels.json (read-only; no entry is
    /// created). Returns the subset JSON (capped at 8KB) or null when SimpleHeels is absent or
    /// the local player cannot be read. `Error` is non-null only for availability problems.
    /// </summary>
    public async Task<(bool Available, string? Error, string? SubsetJson)> CaptureAsync(CancellationToken ct = default)
    {
        using var lease = await EnterGateAsync(ct).ConfigureAwait(false);
        if (lease is null)
            return (false, "SimpleHeels call timed out (busy).", null);

        try
        {
            var hop = await OnMainAsync<(bool Available, string? Error, string? Snapshot, CharacterIdentity? Identity)>(() =>
            {
                var (available, identity) = ProbeOnMain();
                if (!available)
                    return (false, "SimpleHeels is not available.", null, null);
                if (identity is null)
                    return (true, "No character is logged in.", null, null);
                try
                {
                    var sub = _pi.GetIpcSubscriber<string>(GetLocalPlayerLabel);
                    var json = sub.InvokeFunc();
                    return (true, null, string.IsNullOrWhiteSpace(json) ? null : json, identity);
                }
                catch (Exception e)
                {
                    return (true, $"SimpleHeels GetLocalPlayer failed: {e.Message}", null, identity);
                }
            }, ct).ConfigureAwait(false);

            if (!hop.Ok)
                return (false, "SimpleHeels did not answer (game thread busy).", null);
            var r = hop.Value;
            if (r.Error is not null || r.Snapshot is null || r.Identity is null)
                return (r.Available, r.Error, null);

            // Read the saved config for the character's per-model HeelsConfig entries (read-only).
            JsonElement? snapshot = null;
            try
            {
                using var snapDoc = JsonDocument.Parse(r.Snapshot);
                if (snapDoc.RootElement.ValueKind == JsonValueKind.Object)
                    snapshot = snapDoc.RootElement.Clone();
            }
            catch
            {
                // unreadable snapshot -> capture the config half only
            }
            JsonElement? entries = null;
            try
            {
                if (File.Exists(ConfigPath))
                {
                    var configJson = File.ReadAllText(ConfigPath);
                    var id = r.Identity.Value;
                    entries = HeelsExtras.HeelsConfigOf(HeelsExtras.ResolveCharacter(configJson, id.Name, id.WorldId, id.ContentId));
                }
            }
            catch (Exception e)
            {
                _log.Warning(e, "Atelier: SimpleHeels.json read failed during capture");
            }

            var subset = new HeelsExtras.Subset
            {
                Snapshot = snapshot,
                HeelsConfig = entries,
                Character = $"{r.Identity.Value.Name}@{r.Identity.Value.WorldId}",
            };
            var err = HeelsExtras.ValidateSubset(subset);
            if (err is not null)
                return (true, err, null);
            return (true, null, HeelsExtras.ToJson(subset));
        }
        catch (Exception e)
        {
            _log.Warning(e, "Atelier: SimpleHeels capture failed");
            return (true, $"SimpleHeels capture failed: {e.Message}", null);
        }
    }

    /// <summary>
    /// Apply a heels subset to the local player via SimpleHeels.RegisterPlayer (the preferred
    /// path: captured portable snapshot + injected HeelsConfig array, see the class remarks for
    /// the deserialise assumption). When IPC is unavailable or the call fails and the config
    /// file exists, falls back to an atomic write of SimpleHeels.json with the entries merged
    /// into the character's saved config entry — reported as State="pending_restart" (SimpleHeels
    /// reads the file only at startup). Never creates an entry for an unknown character.
    /// </summary>
    public async Task<(string? Error, bool Ok, string? State)> ApplyAsync(string subsetJson, CancellationToken ct = default)
    {
        var result = await ApplyCoreAsync(subsetJson, ct).ConfigureAwait(false);
        return result;
    }

    private async Task<(string? Error, bool Ok, string? State)> ApplyCoreAsync(string subsetJson, CancellationToken ct)
    {
        var subset = HeelsExtras.FromJson(subsetJson);
        if (subset is null)
            return ("Heels data is malformed or oversize.", false, null);
        var err = HeelsExtras.ValidateSubset(subset);
        if (err is not null)
            return (err, false, null);
        var payload = HeelsExtras.BuildRegisterPayload(subset.Snapshot, subset.HeelsConfig);
        if (payload is null)
            return ("Heels data has no usable payload.", false, null);

        using var lease = await EnterGateAsync(ct).ConfigureAwait(false);
        if (lease is null)
            return ("SimpleHeels call timed out (busy).", false, null);

        string? ipcError = null;
        try
        {
            var hop = await OnMainAsync<(bool Available, bool Ok, string? Error, int Index)>(() =>
            {
                var (available, identity) = ProbeOnMain();
                if (!available)
                    return (false, false, "SimpleHeels is not available.", -1);
                if (identity is null)
                    return (true, false, "No character is logged in.", -1);
                try
                {
                    var sub = _pi.GetIpcSubscriber<int, string, object>(RegisterPlayerLabel);
                    sub.InvokeAction(_objects.LocalPlayer!.ObjectIndex, payload);
                    return (true, true, null, _objects.LocalPlayer.ObjectIndex);
                }
                catch (Exception e)
                {
                    return (true, false, $"SimpleHeels RegisterPlayer failed: {e.Message}", -1);
                }
            }, ct).ConfigureAwait(false);

            if (!hop.Ok)
                return ("SimpleHeels did not answer (game thread busy).", false, null);
            if (hop.Value.Ok)
            {
                _log.Info("Atelier: SimpleHeels RegisterPlayer applied (HeelsConfig injected into the restored snapshot — deserialise assumption).");
                return (null, true, "ipc");
            }
            ipcError = hop.Value.Error;
        }
        catch (Exception e)
        {
            _log.Warning(e, "Atelier: SimpleHeels RegisterPlayer failed");
            ipcError = $"SimpleHeels RegisterPlayer failed: {e.Message}";
        }

        // Fallback: atomic write to SimpleHeels.json, marked pending_restart. Only merges into
        // an EXISTING character entry (never creates one for an unknown character).
        var (wrote, writeError) = TryWriteConfigFallback(subset);
        if (wrote)
            return (null, true, "pending_restart");
        return (ipcError is null ? writeError ?? "SimpleHeels apply failed." : $"{ipcError} (config fallback: {writeError ?? "failed"})", false, null);
    }

    /// <summary>Clear the local player's IPC-assigned heels config (SimpleHeels.UnregisterPlayer).</summary>
    public async Task<(string? Error, bool Ok)> ClearAsync(CancellationToken ct = default)
    {
        using var lease = await EnterGateAsync(ct).ConfigureAwait(false);
        if (lease is null)
            return ("SimpleHeels call timed out (busy).", false);

        try
        {
            var hop = await OnMainAsync<(bool Available, bool Ok, string? Error)>(() =>
            {
                var (available, identity) = ProbeOnMain();
                if (!available)
                    return (false, false, "SimpleHeels is not available.");
                if (identity is null)
                    return (true, false, "No character is logged in.");
                try
                {
                    var sub = _pi.GetIpcSubscriber<int, object>(UnregisterPlayerLabel);
                    sub.InvokeAction(_objects.LocalPlayer!.ObjectIndex);
                    return (true, true, null);
                }
                catch (Exception e)
                {
                    return (true, false, $"SimpleHeels UnregisterPlayer failed: {e.Message}");
                }
            }, ct).ConfigureAwait(false);

            if (!hop.Ok)
                return ("SimpleHeels did not answer (game thread busy).", false);
            return (hop.Value.Error, hop.Value.Ok);
        }
        catch (Exception e)
        {
            _log.Warning(e, "Atelier: SimpleHeels UnregisterPlayer failed");
            return ($"SimpleHeels clear failed: {e.Message}", false);
        }
    }

    /// <summary>
    /// Fallback: atomic write of SimpleHeels.json with the captured HeelsConfig array merged
    /// into the character's EXISTING WorldCharacterDictionary entry (resolved honouring
    /// IdentifyAs). No entry is created for an unknown character. Returns (true, null) on write,
    /// (false, reason) otherwise. The caller reports pending_restart because SimpleHeels reads
    /// its config file only at startup.
    /// </summary>
    private (bool Wrote, string? Error) TryWriteConfigFallback(HeelsExtras.Subset subset)
    {
        if (subset.HeelsConfig is not { ValueKind: JsonValueKind.Array } entries)
            return (false, "Heels data has no per-model entries to write.");
        if (!File.Exists(ConfigPath))
            return (false, "SimpleHeels.json not found.");
        try
        {
            // Resolve the character identity off the config text itself: the subset stores
            // "Name@WorldId"; an unknown character (no existing entry) is refused.
            var (name, worldId) = ParseCharacter(subset.Character);
            var raw = File.ReadAllText(ConfigPath);
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return (false, "SimpleHeels.json is not an object.");
            // We need to modify the DOM: Newtonsoft JObject keeps the $type fields intact.
            var root = Newtonsoft.Json.Linq.JObject.Parse(raw);
            var resolve = HeelsExtras.ResolveCharacter(raw, name, worldId, 0);
            if (resolve is null)
                return (false, "No SimpleHeels config entry for this character; not creating one.");
            var worldKey = worldId.ToString();
            if (root["WorldCharacterDictionary"] is not Newtonsoft.Json.Linq.JObject dict
                || dict[worldKey] is not Newtonsoft.Json.Linq.JObject worldDict
                || worldDict[name] is not Newtonsoft.Json.Linq.JObject cfg)
                return (false, "SimpleHeels config entry could not be located for writing.");
            cfg["HeelsConfig"] = Newtonsoft.Json.Linq.JToken.Parse(entries.GetRawText());
            var tmp = ConfigPath + ".wardrobe.tmp";
            File.WriteAllText(tmp, root.ToString(Newtonsoft.Json.Formatting.Indented));
            File.Move(tmp, ConfigPath, overwrite: true);
            LogRing.Info("Heels: wrote HeelsConfig to SimpleHeels.json (pending restart)");
            return (true, null);
        }
        catch (Exception e)
        {
            _log.Warning(e, "Atelier: SimpleHeels.json fallback write failed");
            return (false, $"SimpleHeels.json write failed: {e.Message}");
        }
    }

    private static (string Name, uint WorldId) ParseCharacter(string? character)
    {
        if (string.IsNullOrWhiteSpace(character)) return ("", 0);
        var at = character.LastIndexOf('@');
        if (at <= 0) return (character, 0);
        var name = character[..at];
        var world = uint.TryParse(character[(at + 1)..], out var w) ? w : 0;
        return (name, world);
    }

    public void Dispose() => _gate.Dispose();
}
