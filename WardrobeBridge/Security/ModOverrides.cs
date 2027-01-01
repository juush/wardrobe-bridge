namespace WardrobeBridge.Security;

/// <summary>
/// Summarises WHAT an enabled mod redirects: the resolved game paths and option selections it
/// applies, grouped into friendly categories (animation, model, minion, ...). Pure and unit
/// testable — the tablet passes the paths ModMeta.AppliedFiles already resolves locally
/// (default_mod.json Files + the selected option Files of every group), so no extra IPC or file
/// IO happens on the draw path. Categories derive from the path prefix only.
/// </summary>
public static class ModOverrides
{
    /// <summary>A category label plus the paths that fell into it (path order preserved, de-duplicated case-insensitively).</summary>
    public sealed record Group(string Label, string[] Paths);

    /// <summary>One thing the mod changes, ready to draw: the category and the short name of the in-game asset.</summary>
    public sealed record Item(string Label, string Name, string Path);

    /// <summary>A category for the card: its label, the listed items (capped) and the full path count.</summary>
    public sealed record Bucket(string Label, Item[] Items, int Total)
    {
        public int Hidden => Total - Items.Length;
    }

    /// <summary>Everything the detail card shows above the Enabled indicator.</summary>
    public sealed record Summary(string[] Options, Bucket[] Categories)
    {
        public bool HasAny => Categories.Length > 0 || Options.Length > 0;
        public int Total => Categories.Sum(c => c.Total);
    }

    /// <summary>How many paths per category the summary lists; the rest is counted in <see cref="Summary.Total"/>.</summary>
    public const int MaxItemsPerCategory = 3;

    private static readonly string[] Labels =
    {
        "animation", "model", "minion", "mount", "sound", "vfx", "ui", "skin/material", "other",
    };

    /// <summary>
    /// The friendly category of a game path. VFX (.avfx) is checked first because avfx files
    /// live under chara/, vfx/ and bgcommon/ alike; sound/ui/minion/mount are top-level game
    /// roots; chara/human motion paths are animation while the rest of chara/ is a model (gear
    /// and character assets); loose textures/materials are skin/material; anything else is other.
    /// </summary>
    public static string Category(string path)
    {
        var p = (path ?? string.Empty).Replace('\\', '/').TrimStart('/').ToLowerInvariant();

        if (p.EndsWith(".avfx", StringComparison.Ordinal)) return "vfx";

        if (p.Contains("/motion/") || p.Contains("/animation/") ||
            p.EndsWith(".anim", StringComparison.Ordinal) || p.EndsWith(".tmb", StringComparison.Ordinal) ||
            p.EndsWith(".pap", StringComparison.Ordinal))
            return "animation";

        if (p.StartsWith("sound/", StringComparison.Ordinal)) return "sound";
        if (p.StartsWith("ui/", StringComparison.Ordinal)) return "ui";
        if (p.StartsWith("minion/", StringComparison.Ordinal)) return "minion";
        if (p.StartsWith("mount/", StringComparison.Ordinal)) return "mount";

        if (p.StartsWith("chara/", StringComparison.Ordinal))
        {
            // Textures/materials/looks inside a character folder are skin/material; the rest
            // of chara/ (models, skeletons, imcs) is the character model category.
            if (p.EndsWith(".tex", StringComparison.Ordinal) || p.EndsWith(".mtrl", StringComparison.Ordinal) ||
                p.Contains("/material") || p.Contains("/texture/"))
                return "skin/material";
            return "model";
        }

        if (p.EndsWith(".tex", StringComparison.Ordinal) || p.EndsWith(".mtrl", StringComparison.Ordinal) ||
            p.EndsWith(".imc", StringComparison.Ordinal) || p.Contains("/material"))
            return "skin/material";

        if (p.EndsWith(".mdl", StringComparison.Ordinal)) return "model";

        return "other";
    }

    /// <summary>
    /// The display name for a game path: the file name, minus its extension, leaving the
    /// enclosing folder for the common short shapes so
    /// "chara/human/c0101/obj/body/b0001/model/c0101b0001_top.mdl" reads as "c0101b0001_top".
    /// Returns the trimmed path itself when there is no file name.
    /// </summary>
    public static string Name(string path)
    {
        var p = (path ?? string.Empty).Replace('\\', '/').TrimEnd('/');
        var slash = p.LastIndexOf('/');
        var file = slash >= 0 ? p[(slash + 1)..] : p;
        var dot = file.LastIndexOf('.');
        var stem = dot > 0 ? file[..dot] : file;
        return stem.Length > 0 ? stem : p;
    }

    /// <summary>
    /// Group applied game paths (case-insensitively de-duplicated) into category buckets. Empty
    /// paths are ignored; buckets are returned in the fixed label order of <see cref="Labels"/>.
    /// </summary>
    public static Group[] GroupByCategory(IEnumerable<string> paths)
    {
        var ordered = new List<(string Label, List<string> Paths)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var p = raw.Replace('\\', '/').Trim().TrimStart('/');
            if (!seen.Add(p)) continue;
            var label = Category(p);
            var bucket = ordered.FirstOrDefault(b => b.Label == label);
            if (bucket.Paths is null)
            {
                bucket = (label, new List<string>());
                ordered.Add(bucket);
            }
            bucket.Paths.Add(p);
        }
        // Fixed label order so the card reads consistently.
        return ordered
            .OrderBy(b => Array.IndexOf(Labels, b.Label))
            .Select(b => new Group(b.Label, b.Paths.ToArray()))
            .ToArray();
    }

    /// <summary>
    /// Build the summary the detail card draws: the selected options (group: option strings
    /// for non-empty selections, in dictionary order) and one bucket per category with up to
    /// <see cref="MaxItemsPerCategory"/> items; <see cref="Bucket.Hidden"/> is the remainder.
    /// </summary>
    public static Summary Summarize(
        IEnumerable<string> appliedPaths,
        IReadOnlyDictionary<string, List<string>>? selectedOptions)
    {
        var buckets = new List<Bucket>();
        foreach (var g in GroupByCategory(appliedPaths))
        {
            var items = new List<Item>();
            for (var i = 0; i < g.Paths.Length && i < MaxItemsPerCategory; i++)
                items.Add(new Item(g.Label, Name(g.Paths[i]), g.Paths[i]));
            buckets.Add(new Bucket(g.Label, items.ToArray(), g.Paths.Length));
        }
        var options = new List<string>();
        if (selectedOptions is not null)
        {
            foreach (var (group, chosen) in selectedOptions)
            {
                if (chosen is null || chosen.Count == 0) continue;
                options.Add($"{group}: {string.Join(", ", chosen)}");
            }
        }
        return new Summary(options.ToArray(), buckets.ToArray());
    }
}
