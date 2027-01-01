using System.Text;
using System.Text.Json;

namespace WardrobeBridge.Security;

/// <summary>
/// The OUTFIT MANIFEST: what "I am wearing" means as data a peer can act on. A manifest is a
/// list of mods (display name + optional marketplace link + per-file content hashes) plus the
/// wearer's Glamourer application state. Sizes and caps are the whole design: it must travel in
/// small envelope sequences over tells, so hashes are truncated SHA-256 prefixes (64 bits is
/// plenty to decide "do I already have this file?") and full links only.
///
/// Sources on the owner's side: the link pipeline remembers the marketplace URL of mods
/// installed from chat embed cards; mod names come from Penumbra; the Glamourer state is the
/// same JSON the outfits feature already stores. Everything is OPTIONAL: a manifest may be
/// names-only (nothing resolvable), links-only (fastest to act on), or full. Building and
/// parsing helpers are static and pure — no Dalamud — so xUnit drives them directly.
/// </summary>
public sealed class OutfitManifest
{
    /// <summary>Max mods per manifest. A runway outfit rarely exceeds a dozen; 32 leaves room
    /// and bounds both the message sequence and the apply-side work.</summary>
    public const int MaxMods = 32;

    /// <summary>Max characters of a mod's display name (Penumbra names can be long; the UI
    /// ellipsizes anyway).</summary>
    public const int MaxNameChars = 60;

    /// <summary>Max file-hash entries per mod (big collections are truncated, flagged by
    /// Truncated so the receiver knows the share is partial).</summary>
    public const int MaxFilesPerMod = 64;

    /// <summary>Hex chars retained per file hash (64 bits of SHA-256).</summary>
    public const int HashHexChars = 16;

    /// <summary>Serialized size budget (UTF-8 bytes): fits roughly two maxed envelopes.</summary>
    public const int MaxJsonBytes = 2000;

    /// <summary>One shared mod: identity for display, resolution for install, hashes for delta.</summary>
    public sealed class Entry
    {
        /// <summary>Mod display name (from Penumbra, attacker-influenceable text → strips).</summary>
        public string Name { get; set; } = "";
        /// <summary>Marketplace page URL when the mod was installed via the link pipeline;
        /// null for mods without a public share path (kept private by default).</summary>
        public string? Url { get; set; }
        /// <summary>Truncated file hashes (hex) of the mod's applied files — the receiver's
        /// delta key against its own store. Empty when hashes weren't computable.</summary>
        public List<string> Hashes { get; set; } = new();
        /// <summary>True when the file list was capped (receiver knows the share is partial).</summary>
        public bool Truncated { get; set; }
    }

    /// <summary>The wearer's Glamourer application state (the outfits feature's `design` JSON),
    /// or null when not shared.</summary>
    public JsonElement? Design { get; set; }

    public List<Entry> Mods { get; set; } = new();

    /// <summary>True when any entry carries a resolvable marketplace link.</summary>
    public bool HasResolvableLinks => Mods.Any(m => m.Url is { Length: > 0 });

    /// <summary>True when a hash string is a well-formed truncated hex hash.</summary>
    public static bool IsValidHash(string? h)
        => h is { Length: HashHexChars } && h.All(c => Uri.IsHexDigit(c));

    /// <summary>Build a manifest from raw pieces, enforcing every cap. Names/handles are stripped
    /// of spoofable characters (attacker-influenceable page/text data, audit F-01 rule). URLs
    /// must pass the marketplace policy or are dropped (privacy AND safety: a manifest link is
    /// a chat link in every sense). Returns null when nothing usable remains.</summary>
    public static OutfitManifest? Build(
        IEnumerable<(string Name, string? Url, IReadOnlyList<string> FileHashes)> mods,
        JsonElement? design)
    {
        var m = new OutfitManifest();
        foreach (var (name, url, hashes) in mods)
        {
            if (m.Mods.Count >= MaxMods) break;
            var clean = LinkChip.StripSpoofable(name).Trim();
            var safeUrl = MarketplaceFetchPolicy.ValidatePage(url)?.ToString();
            var entry = new Entry
            {
                Name = clean.Length > MaxNameChars ? clean[..MaxNameChars] : clean,
                Url = safeUrl,
                Hashes = hashes.Where(IsValidHash).Take(MaxFilesPerMod).Select(h => h.ToLowerInvariant()).ToList(),
                Truncated = hashes.Count > MaxFilesPerMod,
            };
            if (entry.Name.Length == 0 && entry.Url is null && entry.Hashes.Count == 0)
                continue; // nothing usable in this entry
            m.Mods.Add(entry);
        }
        m.Design = design;
        return m.Mods.Count == 0 ? null : m;
    }

    /// <summary>Serialize compactly for the wire (fits in one or few envelopes; hard-capped).</summary>
    public string? ToJson()
    {
        try
        {
            var json = JsonSerializer.Serialize(this, SerializerOptions);
            // Hard cap: a manifest that outgrows the wire budget is refused, not truncated
            // silently (the owner drops hash lists / lets the UI say "outfit too large to share").
            return Encoding.UTF8.GetByteCount(json) <= MaxJsonBytes ? json : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Parse a manifest from an envelope's data; null when unusable.</summary>
    public static OutfitManifest? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            var m = JsonSerializer.Deserialize<OutfitManifest>(json, SerializerOptions);
            if (m is null || m.Mods.Count == 0 || m.Mods.Count > MaxMods)
                return null;
            foreach (var e in m.Mods)
            {
                if (e.Url is { Length: > 0 } && MarketplaceFetchPolicy.ValidatePage(e.Url) is null)
                    return null; // one bad link poisons the manifest — refuse whole
                e.Name = LinkChip.StripSpoofable(e.Name).Trim();
                if (e.Name.Length > MaxNameChars) e.Name = e.Name[..MaxNameChars];
                e.Hashes = e.Hashes.Where(IsValidHash).Take(MaxFilesPerMod).Select(h => h.ToLowerInvariant()).ToList();
                if (e.Name.Length == 0 && e.Url is null && e.Hashes.Count == 0)
                    return null;
            }
            return m;
        }
        catch
        {
            return null;
        }
    }

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
    };
}
