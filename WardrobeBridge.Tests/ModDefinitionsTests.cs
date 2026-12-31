using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// Definition-file parsing for the conflict scan (ModMeta.AppliedFiles / HasDefinition): the
/// default_mod.json Files plus the selected option's Files in each group. These lock the
/// behavior the conflict scan depends on, and the cache in ModMeta must invalidate on mtime.
/// </summary>
public class ModDefinitionsTests
{
    [Fact]
    public void Default_files_are_the_Files_keys()
    {
        var files = ModDefinitions.DefaultFiles("""{ "Files": { "chara/a.mtrl": 1, "chara/b.tex": 2 } }""");
        Assert.Equal(2, files.Length);
        Assert.Contains("chara/a.mtrl", files);
        Assert.Contains("chara/b.tex", files);
    }

    [Fact]
    public void Default_files_are_empty_for_broken_or_missing_Files()
    {
        Assert.Empty(ModDefinitions.DefaultFiles("{not json"));
        Assert.Empty(ModDefinitions.DefaultFiles("""{ "Name": "x" }"""));
        Assert.Empty(ModDefinitions.DefaultFiles("[]"));
    }

    [Fact]
    public void Group_parses_name_and_option_files()
    {
        var g = ModDefinitions.Group("""
            { "Name": "Color", "Options": [
                { "Name": "Red", "Files": { "a.tex": 1 } },
                { "Name": "Blue", "Files": { "b.tex": 2 } } ] }
            """);
        Assert.NotNull(g);
        Assert.Equal("Color", g!.Value.Name);
        Assert.Equal(2, g.Value.Options.Count);
        Assert.Equal(new[] { "a.tex" }, g.Value.Options["Red"]);
        Assert.Equal(new[] { "b.tex" }, g.Value.Options["Blue"]);
    }

    [Fact]
    public void Group_needs_a_name_and_keeps_first_duplicate_option()
    {
        Assert.Null(ModDefinitions.Group("""{ "Options": [] }"""));
        var g = ModDefinitions.Group("""
            { "Name": "G", "Options": [
                { "Name": "Opt", "Files": { "one.tex": 1 } },
                { "Name": "Opt", "Files": { "two.tex": 1 } } ] }
            """);
        Assert.NotNull(g);
        Assert.Equal(new[] { "one.tex" }, g!.Value.Options["Opt"]);
    }

    [Fact]
    public void Applied_merges_default_and_only_the_selected_options()
    {
        var parsed = new ModDefinitions.Parsed(
            new[] { "default.tex" },
            new Dictionary<string, Dictionary<string, string[]>>
            {
                ["Color"] = new(StringComparer.OrdinalIgnoreCase)
                {
                    ["Red"] = new[] { "red.tex" },
                    ["Blue"] = new[] { "blue.tex" },
                },
            });
        var selected = new Dictionary<string, List<string>>
        {
            ["Color"] = new() { "red" }, // case-insensitive option match
        };
        var files = ModDefinitions.Applied(parsed, selected).OrderBy(f => f, StringComparer.Ordinal).ToArray();
        Assert.Equal(new[] { "default.tex", "red.tex" }, files);
    }

    [Fact]
    public void Applied_contributes_nothing_for_unselected_or_unknown_options()
    {
        var parsed = new ModDefinitions.Parsed(
            Array.Empty<string>(),
            new Dictionary<string, Dictionary<string, string[]>>
            {
                ["Color"] = new(StringComparer.OrdinalIgnoreCase) { ["Red"] = new[] { "red.tex" } },
            });
        Assert.Empty(ModDefinitions.Applied(parsed, new Dictionary<string, List<string>>()));
        Assert.Empty(ModDefinitions.Applied(parsed, new Dictionary<string, List<string>> { ["Other"] = new() { "Red" } }));
        Assert.Empty(ModDefinitions.Applied(parsed, new Dictionary<string, List<string>> { ["Color"] = new() { "Green" } }));
    }
}
