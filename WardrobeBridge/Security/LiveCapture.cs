using System.Text.Json;

namespace WardrobeBridge.Security;

/// <summary>
/// Pure helpers for the LIVE MIRROR sender: turn one worn-state capture (Glamourer state +
/// Customize+ profile + SimpleHeels subset, the exact shape /outfits/capture returns) into the
/// hash-relevant <see cref="TransferOutfit.OutfitLite"/> view, and decide which Glamourer
/// change types should invalidate a capture. No Dalamud, no IO: xUnit drives it; the game-facing
/// tick (MessengerService) supplies the IPC reads.
/// </summary>
public static class LiveCapture
{
    /// <summary>
    /// Build the hash view from a capture: design = the Glamourer state object (as JSON),
    /// customize = the flattened C+ profile, heels = the subset JSON string, job = the current
    /// job id. Any leg that is absent stays null — the hash then differs from a capture that
    /// HAS that leg, which is exactly the "worn state changed" signal.
    /// </summary>
    public static TransferOutfit.OutfitLite ToLite(JsonElement? design, JsonElement? customize, string? heels, string? job)
        => new()
        {
            Design = design,
            Customize = customize,
            Heels = heels,
            Job = job,
        };

    /// <summary>True when a Glamourer change type is one that changes the WORN APPEARANCE and
    /// therefore invalidates the mirror hash. Everything except "Other" (which Glamourer raises
    /// for bookkeeping updates that do not touch the design). The game-facing wrapper maps the
    /// Glamourer.Api.StateChangeType enum onto this predicate.</summary>
    public static bool IsAppearanceChange(string? changeType)
    {
        if (string.IsNullOrEmpty(changeType)) return true; // unknown: be safe, hash again (cheap)
        return !string.Equals(changeType, "Other", StringComparison.Ordinal);
    }

    /// <summary>Compact "gen=hex;chars" marker the sender stamps into the mirror hello.outfit
    /// (a tiny envelope seam: the outfit document's `name` field, which carries no meaning for
    /// the live mirror, is reused as the generation tag). Parsed back by the receiver; null when
    /// the string carries no generation.</summary>
    public const string GenTagPrefix = "live:";

    public static string GenTag(string genHex) => GenTagPrefix + genHex;

    public static string? GenFromName(string? name)
    {
        if (string.IsNullOrEmpty(name) || !name!.StartsWith(GenTagPrefix, StringComparison.Ordinal))
            return null;
        var hex = name[GenTagPrefix.Length..];
        return LiveMirror.Session.TryParseGen(hex, out _) ? hex : null;
    }
}
