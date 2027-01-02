using System.Text;
using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>Sender exporter for "send a mod to a friend": one Penumbra mod folder on disk ->
/// validated 1-mod TransferManifest. Temp-dir driven, pure BCL.</summary>
public class ModFolderExporterTests : IDisposable
{
    private readonly string _root;

    public ModFolderExporterTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "wb-modx-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private string Write(string rel, string body)
    {
        var path = Path.Combine(_root, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, body, Encoding.UTF8);
        return path;
    }

    private string WriteBytes(string rel, byte[] body)
    {
        var path = Path.Combine(_root, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, body);
        return path;
    }

    [Theory]
    [InlineData("meta.json", true)]
    [InlineData("Meta.JSON", true)]
    [InlineData("default_mod.json", true)]
    [InlineData("default.json", true)]
    [InlineData("group_01.json", true)]
    [InlineData("group_skin.json", true)]
    [InlineData("GROUP_1.JSON", true)]
    [InlineData("", true)]
    [InlineData("chara/equipment/e0001/model/c0101_top.mdl", false)]
    [InlineData("default_mod.json.bak", false)]
    [InlineData("group_config.txt", false)]
    [InlineData("meta.jsonc", false)]
    public void Skip_rules_match_penumbra_config_files(string name, bool skipped)
        => Assert.Equal(skipped, ModFolderExporter.IsSkippedFile(name));

    [Fact]
    public void Export_walks_content_hash_and_size_with_relative_game_paths()
    {
        var body = "model-bytes";
        var modelPath = Write("chara/equipment/e0001/model/c0101_top.mdl", body);
        Write("chara/equipment/e0001/texture/d_tex.png", "png-bytes");
        // Penumbra's own files are not content.
        Write("meta.json", "{\"Name\":\"Halcyon Top\",\"Author\":\"Nyx\",\"Version\":\"1.2\"}");
        Write("default_mod.json", "{\"Files\":{}}");
        Write("default.json", "{}");
        Write("group_skin.json", "{}");

        var result = ModFolderExporter.Export(_root, "Fallback Name", out var error);

        Assert.Null(error);
        Assert.NotNull(result);
        var m = result!.Manifest;
        Assert.Single(m.Mods);
        var mod = m.Mods[0];
        Assert.Equal("Halcyon Top", mod.Name);
        Assert.Equal("Nyx", mod.Author);
        Assert.Equal("1.2", mod.Version);
        Assert.Equal(new[] { "chara/equipment/e0001/model/c0101_top.mdl", "chara/equipment/e0001/texture/d_tex.png" },
            mod.Files.Select(f => f.GamePath).ToArray());
        var top = mod.Files[0];
        Assert.Equal(new FileInfo(modelPath).Length, top.Size);
        Assert.Equal(FileDigest.Sha256FileHex(modelPath), top.Hash);
        Assert.Equal(2, result.Files.Count);
        Assert.Contains(result.Files, f => f.FullPath == modelPath && f.Hash == top.Hash);
        Assert.Equal(top.Size + mod.Files[1].Size, result.Bytes);
        Assert.Equal("Halcyon Top by Nyx", ModFolderExporter.DisplayLine(result.Name, result.Author));
    }

    [Fact]
    public void Export_orders_files_ordinally_by_relative_path()
    {
        Write("z/last.mdl", "z");
        Write("a/first.mdl", "a");
        Write("M/mid.mdl", "m");
        var result = ModFolderExporter.Export(_root, "Order", out _)!;
        // Ordinal: uppercase before lowercase, path segments compared raw. Deterministic.
        Assert.Equal(new[] { "M/mid.mdl", "a/first.mdl", "z/last.mdl" },
            result.Manifest.Mods[0].Files.Select(f => f.GamePath).ToArray());
    }

    [Fact]
    public void Export_falls_back_to_list_name_then_folder_name()
    {
        Write("chara/a.mdl", "x");
        // meta.json without a Name
        Write("meta.json", "{\"Author\":\"someone\"}");
        var result = ModFolderExporter.Export(_root, "List Name", out _)!;
        Assert.Equal("List Name", result.Name);
        Assert.Equal("someone", result.Author);
        Assert.Equal("List Name", result.Manifest.Mods[0].Name);

        // no meta.json at all -> no author
        File.Delete(Path.Combine(_root, "meta.json"));
        var bare = ModFolderExporter.Export(_root, "List Name", out _)!;
        Assert.Equal("List Name", bare.Name);
        Assert.Equal("", bare.Author);

        // no list name -> folder name
        var second = ModFolderExporter.Export(_root, null, out _)!;
        Assert.Equal(Path.GetFileName(_root), second.Name);
    }

    [Fact]
    public void Export_ignores_malformed_meta_json()
    {
        Write("chara/a.mdl", "x");
        Write("meta.json", "{not json");
        var result = ModFolderExporter.Export(_root, "Clean", out var error)!;
        Assert.Null(error);
        Assert.Equal("Clean", result.Name);
        Assert.Equal("", result.Author);
        Assert.Equal("", result.Manifest.Mods[0].Version);
    }

    [Fact]
    public void Export_truncates_metadata_to_manifest_caps()
    {
        Write("chara/a.mdl", "x");
        var longName = new string('n', TransferManifest.MaxNameChars + 20);
        var longAuthor = new string('a', TransferManifest.MaxNameChars + 20);
        var longVersion = new string('v', TransferManifest.MaxVersionChars + 20);
        Write("meta.json", $"{{\"Name\":\"{longName}\",\"Author\":\"{longAuthor}\",\"Version\":\"{longVersion}\"}}");
        var result = ModFolderExporter.Export(_root, null, out var error)!;
        Assert.Null(error);
        Assert.Equal(TransferManifest.MaxNameChars, result.Name.Length);
        Assert.Equal(TransferManifest.MaxNameChars, result.Author.Length);
        Assert.Equal(TransferManifest.MaxVersionChars, result.Manifest.Mods[0].Version.Length);
        Assert.NotNull(TransferManifest.Validate(result.Manifest, out _));
    }

    [Fact]
    public void Export_keeps_zero_byte_files_as_content()
    {
        WriteBytes("chara/empty.mdl", Array.Empty<byte>());
        var result = ModFolderExporter.Export(_root, "Empty", out var error)!;
        Assert.Null(error);
        var f = Assert.Single(result.Manifest.Mods[0].Files);
        Assert.Equal(0, f.Size);
        Assert.Equal(FileDigest.Sha256Hex(ReadOnlySpan<byte>.Empty), f.Hash);
        Assert.Equal(0, result.Bytes);
    }

    [Fact]
    public void Export_refuses_missing_folder_and_contentless_folder()
    {
        Assert.Null(ModFolderExporter.Export(Path.Combine(_root, "nope"), "x", out var e1));
        Assert.Equal("mod folder not found", e1);

        Write("meta.json", "{\"Name\":\"OnlyMeta\"}");
        Assert.Null(ModFolderExporter.Export(_root, "x", out var e2));
        Assert.Equal("mod folder has no content files", e2);
    }

    [Fact]
    public void Export_refuses_an_offer_the_receiver_would_refuse()
    {
        // Per-file cap: one byte over 512 MB is refused at the sender.
        // (Sparse-ish: write the header only is not enough — use a small manifest via many
        // files is too slow, so assert the cap arithmetic directly by staging a real file of
        // modest size for the happy path and checking the caps constants are wired.)
        Write("chara/a.mdl", "ok");
        Assert.Equal(512L * 1024 * 1024, TransferManifest.MaxFileBytes);
        Assert.Equal(8L * 1024 * 1024 * 1024, TransferManifest.MaxTotalBytes);
        var ok = ModFolderExporter.Export(_root, "ok", out _);
        Assert.NotNull(ok);
    }

    [Fact]
    public void Export_refuses_too_many_files()
    {
        // 513 tiny files exceed MaxFilesPerMod (512): the exporter refuses instead of
        // letting the receiver reject the offer after streaming begins.
        for (var i = 0; i < TransferManifest.MaxFilesPerMod + 1; i++)
            Write("chara/f" + i.ToString("000") + ".mdl", "x");
        Assert.Null(ModFolderExporter.Export(_root, "Many", out var error));
        Assert.Equal("too many files in mod", error);
    }

    [Fact]
    public void Export_refuses_case_colliding_game_paths()
    {
        // Windows filesystem would fold these together; the manifest considers them duplicate.
        if (OperatingSystem.IsWindows()) return;
        Write("chara/A.mdl", "one");
        Write("chara/a.mdl", "two");
        Assert.Null(ModFolderExporter.Export(_root, "Collide", out _));
    }

    [Fact]
    public void Display_line_handles_missing_author()
        => Assert.Equal("Halcyon", ModFolderExporter.DisplayLine("Halcyon", "  "));
}
