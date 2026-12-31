using System.Text;

namespace WardrobeBridge.Security;

/// <summary>
/// Change detection for the live mod-state sync: the exact fingerprint computation the bridge's
/// watcher uses on every tick, factored out of <see cref="HttpBridge"/> so it can be unit-tested
/// without Dalamud / Penumbra (same pattern as <see cref="BridgeGuard"/>). The watcher builds the
/// fingerprint per tick and bumps its version counter only when the string changed — keep the
/// two in sync.
/// </summary>
public static class ModsWatch
{
    /// <summary>
    /// Fingerprint of a mod list and its states: one sorted "dir|enabled|priority" line per mod.
    /// Sorted so list order from Penumbra never causes spurious bumps; null when there is
    /// nothing to watch (no collection / empty mod list), which the watcher treats as "skip".
    /// </summary>
    public static string? Fingerprint(
        IReadOnlyDictionary<string, (bool Enabled, int Priority)> states,
        IReadOnlyDictionary<string, string> modList)
    {
        if (modList.Count == 0)
            return null;
        var sb = new StringBuilder();
        foreach (var dir in modList.Keys.OrderBy(d => d, StringComparer.Ordinal))
        {
            var state = states.TryGetValue(dir, out var s) ? s : default;
            sb.Append(dir).Append('|').Append(state.Enabled ? '1' : '0').Append('|').Append(state.Priority).Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>
    /// One watcher step: compute the fingerprint and decide what to do with it. Returns the
    /// version delta (1 when the fingerprint changed and the counter must bump, else 0) and the
    /// fingerprint to store. Null result means "skip this tick" (no resolvable collection) —
    /// neither the stored fingerprint nor the version moves.
    /// </summary>
    public static (int Delta, string? Fingerprint) Step(
        string? currentFingerprint,
        IReadOnlyDictionary<string, (bool Enabled, int Priority)> states,
        IReadOnlyDictionary<string, string> modList)
    {
        var fp = Fingerprint(states, modList);
        if (fp is null || string.Equals(fp, currentFingerprint, StringComparison.Ordinal))
            return (0, currentFingerprint);
        return (1, fp);
    }
}
