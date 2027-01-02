using System;
using System.Collections.Generic;
using System.Linq;

namespace WardrobeBridge.Security;

/// <summary>
/// One selectable mod in the Messages "send a mod" picker: the folder the exporter reads
/// (<see cref="Directory"/>), the name the list shows and the name the exporter falls back to
/// when meta.json has none (the tablet's own <c>TabletModRow</c> fields, copied so the pure
/// logic stays free of the Ui layer).
/// </summary>
public sealed record ModPickerRow(string Directory, string Name, string? Author, string? Version);

/// <summary>
/// Pure decision logic for the Messages "send a mod to a friend" picker (the second entry
/// point beside the mod drawer's block): which mods the search text keeps, how the list is
/// ordered, and the one-line summary under each row. No ImGui — the screen only paints.
///
/// Search is a case-insensitive substring match over the mod's name, author and folder name:
/// the user types "hair" or "nya" and expects the mods that say so, not a scored fuzzy list.
/// Ordering is name (ordinal ignore-case), then folder, so the list is stable across frames and
/// snapshots.
/// </summary>
public static class ModSendPickerModel
{
    /// <summary>The rows matching <paramref name="query"/> (null/whitespace = everything), in
    /// stable name-then-folder order. A missing/empty snapshot yields an empty list.</summary>
    public static IReadOnlyList<ModPickerRow> Filter(IReadOnlyList<ModPickerRow>? rows, string? query)
    {
        if (rows is null || rows.Count == 0)
            return Array.Empty<ModPickerRow>();
        var q = query?.Trim() ?? string.Empty;
        IEnumerable<ModPickerRow> src = rows;
        if (q.Length > 0)
            src = src.Where(r => Matches(r, q));
        return src
            .OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.Directory, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>True when the row's name, author or folder name contains <paramref name="query"/>
    /// (case-insensitive). The folder name is the last path segment — the part users see on
    /// disk, not the whole Mods directory prefix every row shares.</summary>
    public static bool Matches(ModPickerRow row, string query)
    {
        if (string.IsNullOrEmpty(query))
            return true;
        if (Contains(row.Name, query))
            return true;
        if (Contains(row.Author, query))
            return true;
        return Contains(FolderName(row.Directory), query);
    }

    /// <summary>The last path segment of a mod directory ('Mods/Foo Bar' -> 'Foo Bar').</summary>
    public static string FolderName(string? directory)
    {
        if (string.IsNullOrEmpty(directory))
            return string.Empty;
        var trimmed = directory.TrimEnd('/', '\\');
        var cut = trimmed.LastIndexOfAny(new[] { '/', '\\' });
        return cut < 0 ? trimmed : trimmed[(cut + 1)..];
    }

    /// <summary>The muted line under a picker row: author (when known) and version (when
    /// known). Empty when neither is present (the row then shows only its name).</summary>
    public static string Subtitle(ModPickerRow row)
    {
        var author = row.Author?.Trim();
        var version = row.Version?.Trim();
        if (string.IsNullOrEmpty(author) && string.IsNullOrEmpty(version))
            return string.Empty;
        if (string.IsNullOrEmpty(version))
            return author!;
        if (string.IsNullOrEmpty(author))
            return "v" + version;
        return $"{author} · v{version}";
    }

    /// <summary>The one-line outcome for a refused offer, in words the user can act on
    /// ("They are offline right now.", "You two are not paired yet — pair in Messages first.",
    /// …). Unknown codes still surface the raw reason rather than a generic apology.</summary>
    public static string RejectLine(string? reject, string peerLabel)
    {
        if (reject == "offline")
            return $"{peerLabel} is offline right now.";
        if (reject == "not paired")
            return "You two are not paired yet — pair in Messages first.";
        if (reject == "blocked")
            return "Mod data is blocked with this friend.";
        if (reject is not null && reject.StartsWith("cooldown", StringComparison.Ordinal))
            return "Just sent one — give it half a minute before offering again.";
        if (reject == "busy")
            return "Another transfer with them is still active.";
        if (string.IsNullOrWhiteSpace(reject))
            return "Could not send the offer.";
        return char.ToUpperInvariant(reject[0]) + reject[1..] + ".";
    }

    private static bool Contains(string? text, string query)
        => !string.IsNullOrEmpty(text) && text.Contains(query, StringComparison.OrdinalIgnoreCase);
}
