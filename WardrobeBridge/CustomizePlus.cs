using System.Text.Json;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Newtonsoft.Json.Linq;
using WardrobeBridge.Security;

namespace WardrobeBridge;

/// <summary>
/// Access to the Customize+ plugin's IPC API (CustomizePlus 2.2.1.3, api version (6, 4); no
/// NuGet package — the labels/signatures below were read from the installed plugin's IL):
///
///   CustomizePlus.General.GetApiVersion                       -> (int Breaking, int Feature)
///   CustomizePlus.Profile.GetActiveProfileIdOnCharacter(ushort) -> (int Ec, Guid? Id)
///   CustomizePlus.Profile.GetByUniqueId(Guid)                 -> (int Ec, string? Json)
///   CustomizePlus.Profile.SetTemporaryProfileOnCharacter(ushort, string json) -> (int Ec, Guid? Id)
///   CustomizePlus.Profile.DeleteTemporaryProfileOnCharacter(ushort) -> int Ec
///
/// GetByUniqueId returns the IPC profile shape { "Bones": { bone: { Translation, Rotation,
/// Scaling, ChildScaling, PropagateTranslation, PropagateRotation, PropagateScale,
/// ChildScaleIndependent } } } (the profile's non-temporary templates merged, last one wins).
/// SetTemporaryProfileOnCharacter deserialises the same shape and replaces the character's
/// temporary profile; DeleteTemporaryProfileOnCharacter removes it.
///
/// Mirrors <see cref="Glamourer"/>'s threading contract: HTTP runs on pool threads while IPC
/// may only be touched on the framework thread, so every call hops there, awaited (never
/// blocked), bounded by a hop timeout, and serialised through a gate. A missing plugin or a
/// failed hop returns ok=false with a reason — nothing throws into the framework thread.
/// </summary>
public sealed class CustomizePlus : IDisposable
{
    private const string ApiVersionLabel = "CustomizePlus.General.GetApiVersion";
    private const string GetActiveProfileLabel = "CustomizePlus.Profile.GetActiveProfileIdOnCharacter";
    private const string GetByUniqueIdLabel = "CustomizePlus.Profile.GetByUniqueId";
    private const string SetTemporaryLabel = "CustomizePlus.Profile.SetTemporaryProfileOnCharacter";
    private const string DeleteTemporaryLabel = "CustomizePlus.Profile.DeleteTemporaryProfileOnCharacter";

    /// <summary>The breaking version this wrapper was written against (api (6, 4)).</summary>
    private const int ExpectedBreaking = 6;

    private static readonly TimeSpan HopTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan GateTimeout = TimeSpan.FromSeconds(10);

    private readonly IObjectTable _objects;
    private readonly IFramework _framework;
    private readonly IPluginLog _log;
    private readonly IDalamudPluginInterface _pi;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public CustomizePlus(IDalamudPluginInterface pi, IObjectTable objects, IFramework framework, IPluginLog log)
    {
        _pi = pi;
        _objects = objects;
        _framework = framework;
        _log = log;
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
            _log.Warning("Atelier: Customize+ framework hop timed out (game thread busy?)");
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

    /// <summary>
    /// The local player's current C+ profile shape (the IPCCharacterProfile JSON) or null when
    /// C+ is absent, no profile is active, or no character is logged in. Availability is
    /// checked by the API version's breaking number (must be 6, the version the wrapper speaks).
    /// </summary>
    public async Task<(bool Available, string? Error, JsonElement? Profile)> CurrentProfileAsync(CancellationToken ct = default)
    {
        var (available, error, profile, _) = await CurrentProfileCoreAsync(ct).ConfigureAwait(false);
        return (available, error, profile);
    }

    private async Task<(bool Available, string? Error, JsonElement? Profile, int Ec)> CurrentProfileCoreAsync(CancellationToken ct)
    {
        using var lease = await EnterGateAsync(ct).ConfigureAwait(false);
        if (lease is null)
            return (false, "Customize+ call timed out (busy).", null, 0);

        try
        {
            var hop = await OnMainAsync<ProfileResult>(() =>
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
                    // Customize+ not loaded: IPC endpoint missing.
                }
                if (!available)
                    return new ProfileResult(false, "Customize+ is not available.", null, 0, null);
                var player = _objects.LocalPlayer;
                if (player is null)
                    return new ProfileResult(true, "No character is logged in.", null, 0, null);
                var idx = (ushort)player.ObjectIndex;
                var active = _pi.GetIpcSubscriber<ushort, (int, Guid?)>(GetActiveProfileLabel);
                var (ecId, profileId) = active.InvokeFunc(idx);
                // ecId 3 = no active profile on the character (not an error: nothing to capture);
                // 1 = not an actor. Only a real profile id is fetched.
                if (ecId != 0 || profileId is null || profileId == Guid.Empty)
                    return new ProfileResult(true, null, null, ecId == 3 ? 3 : ecId, null);
                var byId = _pi.GetIpcSubscriber<Guid, (int, string?)>(GetByUniqueIdLabel);
                var (ec, json) = byId.InvokeFunc(profileId.Value);
                if (ec != 0 || string.IsNullOrWhiteSpace(json))
                {
                    var mapped = ec == 0 ? null : OutfitExtras.CustomizeErrorFor(ec);
                    return new ProfileResult(true, mapped is null ? null : $"Customize+ returned {mapped} reading the active profile.", null, ec, null);
                }
                return new ProfileResult(true, null, json, ec, null);
            }, ct).ConfigureAwait(false);

            if (!hop.Ok)
                return (false, "Customize+ did not answer (game thread busy).", null, 0);
            var r = hop.Value;
            if (r.Error is not null)
                return (r.Available, r.Error, null, r.ErrorCode);
            if (r.Json is null)
            {
                // No active profile on the character is not an error: nothing to capture.
                if (r.ErrorCode == 3) return (r.Available, null, null, 3);
                return (r.Available, r.Error, null, r.ErrorCode);
            }
            try
            {
                using var doc = JsonDocument.Parse(r.Json);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    return (r.Available, "Customize+ returned a non-object profile.", null, 0);
                return (r.Available, null, doc.RootElement.Clone(), 0);
            }
            catch (Exception e)
            {
                return (r.Available, $"Customize+ returned unreadable profile JSON: {e.Message}", null, 0);
            }
        }
        catch (Exception e)
        {
            _log.Warning(e, "Atelier: Customize+ GetProfile failed");
            return (false, $"Customize+ profile read failed: {e.Message}", null, 0);
        }
    }

    private readonly record struct ProfileResult(bool Available, string? Error, string? Json, int ErrorCode, object? Unused);

    /// <summary>
    /// Apply a C+ profile shape to the local player as a temporary profile. `shape` is the
    /// flattened IPCCharacterProfile JSON object (see <see cref="OutfitExtras.FlattenCustomize"/>).
    /// </summary>
    public async Task<(string? Error, bool Ok, bool Available)> ApplyTemporaryAsync(JsonElement shape, CancellationToken ct = default)
    {
        using var lease = await EnterGateAsync(ct).ConfigureAwait(false);
        if (lease is null)
            return ("Customize+ call timed out (busy).", false, false);

        try
        {
            var hop = await OnMainAsync<(string? Error, bool Ok, bool Available)>(() =>
            {
                var available = false;
                try
                {
                    var ver = _pi.GetIpcSubscriber<(int, int)>(ApiVersionLabel);
                    var (breaking, _) = ver.InvokeFunc();
                    available = breaking == ExpectedBreaking;
                }
                catch { }
                if (!available)
                    return ("Customize+ is not available.", false, false);
                var player = _objects.LocalPlayer;
                if (player is null)
                    return ("No character is logged in.", false, true);
                var json = shape.GetRawText();
                var sub = _pi.GetIpcSubscriber<ushort, string, (int, Guid?)>(SetTemporaryLabel);
                var (ec, _) = sub.InvokeFunc((ushort)player.ObjectIndex, json);
                var mapped = OutfitExtras.CustomizeErrorFor(ec);
                return (mapped is null ? null : $"Customize+ returned {mapped}.", mapped is null, true);
            }, ct).ConfigureAwait(false);

            if (!hop.Ok)
                return ("Customize+ did not answer (game thread busy).", false, false);
            return hop.Value;
        }
        catch (Exception e)
        {
            _log.Warning(e, "Atelier: Customize+ SetTemporaryProfile failed");
            return ($"Customize+ apply failed: {e.Message}", false, true);
        }
    }

    /// <summary>Delete the local player's temporary C+ profile. A missing profile (ec 3) is
    /// reported as ok — there is nothing to clear.</summary>
    public async Task<(string? Error, bool Ok, bool Available)> DeleteTemporaryAsync(CancellationToken ct = default)
    {
        using var lease = await EnterGateAsync(ct).ConfigureAwait(false);
        if (lease is null)
            return ("Customize+ call timed out (busy).", false, false);

        try
        {
            var hop = await OnMainAsync<(string? Error, bool Ok, bool Available)>(() =>
            {
                var available = false;
                try
                {
                    var ver = _pi.GetIpcSubscriber<(int, int)>(ApiVersionLabel);
                    var (breaking, _) = ver.InvokeFunc();
                    available = breaking == ExpectedBreaking;
                }
                catch { }
                if (!available)
                    return ("Customize+ is not available.", false, false);
                var player = _objects.LocalPlayer;
                if (player is null)
                    return ("No character is logged in.", false, true);
                var sub = _pi.GetIpcSubscriber<ushort, int>(DeleteTemporaryLabel);
                var ec = sub.InvokeFunc((ushort)player.ObjectIndex);
                if (ec == 0 || ec == 3)
                    return (null, true, true);
                var mapped = OutfitExtras.CustomizeErrorFor(ec);
                return (mapped is null ? null : $"Customize+ returned {mapped}.", false, true);
            }, ct).ConfigureAwait(false);

            if (!hop.Ok)
                return ("Customize+ did not answer (game thread busy).", false, false);
            return hop.Value;
        }
        catch (Exception e)
        {
            _log.Warning(e, "Atelier: Customize+ DeleteTemporaryProfile failed");
            return ($"Customize+ clear failed: {e.Message}", false, true);
        }
    }

    public void Dispose() => _gate.Dispose();
}
