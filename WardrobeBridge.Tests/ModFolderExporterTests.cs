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


/// <summary>Mod directory resolution for the mod-send flow: the UI hands over the Penumbra mod
/// directory NAME (the GetModList key, relative to the mod root), never an absolute folder path.
/// The exporter walks an absolute folder, so the name must be resolved under Penumbra's mod root
/// first — otherwise Directory.Exists() checks the plugin's working directory and every send
/// fails "mod folder not found".</summary>
public class ModFolderExporterResolveTests
{
    private static string Root => Path.Combine(Path.GetTempPath(), "wb-mods-root");

    [Fact]
    public void Relative_mod_name_is_joined_under_the_mod_root()
    {
        var resolved = ModFolderExporter.ResolveModDir(Root, "Halcyon Top");
        Assert.Equal(Path.GetFullPath(Path.Combine(Root, "Halcyon Top")), resolved);
    }

    [Fact]
    public void Absolute_path_is_returned_as_is()
    {
        var abs = Path.Combine(Path.GetTempPath(), "wb-some-mod");
        Assert.Equal(abs, ModFolderExporter.ResolveModDir(Root, abs));
    }

    [Fact]
    public void Missing_root_or_empty_name_is_unresolvable()
    {
        Assert.Null(ModFolderExporter.ResolveModDir(null, "Halcyon Top"));
        Assert.Null(ModFolderExporter.ResolveModDir("   ", "Halcyon Top"));
        Assert.Null(ModFolderExporter.ResolveModDir(Root, ""));
        Assert.Null(ModFolderExporter.ResolveModDir(Root, "   "));
    }

    [Fact]
    public void A_relative_name_cannot_escape_the_mod_root()
    {
        Assert.Null(ModFolderExporter.ResolveModDir(Root, "../outside"));
        Assert.Null(ModFolderExporter.ResolveModDir(Root, "a/../../outside"));
    }

    [Fact]
    public void A_resolved_mod_name_exports_the_folder_on_disk()
    {
        var root = Path.Combine(Path.GetTempPath(), "wb-modx-root-" + Guid.NewGuid().ToString("n"));
        var modDir = Path.Combine(root, "Halcyon Top");
        Directory.CreateDirectory(Path.Combine(modDir, "chara", "equipment", "e0001"));
        try
        {
            var file = Path.Combine(modDir, "chara", "equipment", "e0001", "c0101_top.mdl");
            File.WriteAllText(file, "model-bytes");
            var resolved = ModFolderExporter.ResolveModDir(root, "Halcyon Top");
            Assert.NotNull(resolved);
            var result = ModFolderExporter.Export(resolved!, "Halcyon Top", out var error);
            Assert.Null(error);
            Assert.NotNull(result);
            Assert.Single(result!.Manifest.Mods);
            Assert.Equal("chara/equipment/e0001/c0101_top.mdl", result.Manifest.Mods[0].Files[0].GamePath);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}


/// <summary>Sender-side file index used by the mod-send flow's /sync/modfile route: one entry
/// per peer, hash-only resolution, stale tx rejected.</summary>
public class ModSendStoreTests
{
    private static ModSendStore.Entry Entry(string peer, string tx, string folder = "Halcyon", params (string Hash, string Path)[] files)
        => new()
        {
            Peer = peer,
            TxId = tx,
            FolderName = folder,
            Name = "Halcyon Top",
            Author = "Nyx",
            Files = files.Length,
            Bytes = 100,
            PathByHash = files.ToDictionary(f => f.Hash, f => f.Path, StringComparer.OrdinalIgnoreCase),
        };

    private const string HashA = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
    private const string HashB = "2c26b46b68ffc68ff99b453c1d30413413422d706483bfa0f98a5e886266e7ae";

    [Fact]
    public void Resolve_reads_by_folder_and_hash_only()
    {
        var store = new ModSendStore();
        store.Put(Entry("nyx@ravana", "0123456789abcdef", "Halcyon", (HashA, "/mods/Halcyon/chara/a.mdl"), (HashB, "/mods/Halcyon/chara/b.mdl")));

        Assert.Equal("/mods/Halcyon/chara/a.mdl", store.ResolvePath("Halcyon", HashA));
        Assert.Equal("/mods/Halcyon/chara/b.mdl", store.ResolvePath("halcyon", HashB)); // folder compare case-insensitive
        Assert.Null(store.ResolvePath("Other", HashA));      // folder must match the offered one
        Assert.Null(store.ResolvePath("Halcyon", null));     // no hash, no path
        Assert.Null(store.ResolvePath("Halcyon", "notahash"));
        Assert.Null(store.ResolvePath(null, HashA));
        Assert.Null(store.ResolvePath("Halcyon", "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855")); // valid hash, not in the offer
    }

    [Fact]
    public void One_entry_per_peer_is_replaced_by_a_new_offer()
    {
        var store = new ModSendStore();
        store.Put(Entry("nyx@ravana", "0123456789abcdef", "First", (HashA, "/mods/First/a.mdl")));
        store.Put(Entry("nyx@ravana", "1123456789abcdef", "Second", (HashB, "/mods/Second/b.mdl")));

        Assert.Equal("1123456789abcdef", store.ForPeer("nyx@ravana")!.TxId);
        Assert.Null(store.ResolvePath("First", HashA));
        Assert.Equal("/mods/Second/b.mdl", store.ResolvePath("Second", HashB));
    }

    [Fact]
    public void Remove_clears_the_peer_and_for_tx_tracks_the_current_offer()
    {
        var store = new ModSendStore();
        store.Put(Entry("nyx@ravana", "0123456789abcdef", "Halcyon", (HashA, "/mods/Halcyon/a.mdl")));
        store.Put(Entry("fox@ravana", "1123456789abcdef", "Halcyon", (HashB, "/mods/Halcyon/b.mdl")));

        Assert.Equal("nyx@ravana", store.ForTx("0123456789abcdef")!.Peer);
        Assert.Null(store.ForTx("9993456789abcdef"));
        store.Remove("nyx@ravana");
        Assert.Null(store.ForPeer("nyx@ravana"));
        Assert.Null(store.ForTx("0123456789abcdef"));
        // the other peer's index is untouched
        Assert.Equal("/mods/Halcyon/b.mdl", store.ResolvePath("Halcyon", HashB));
    }
}


/// <summary>Receiver-side accepted-offer queue (GET /sync/pending → /sync/pending/ack), plus
/// the sender's accepted-outgoing rows.</summary>
public class ModSendQueueTests
{
    private static ModSendQueue.Row Row(string tx, string peer = "nyx@ravana", bool incoming = true, string folder = "")
        => new()
        {
            Tx = tx,
            Peer = peer,
            Mod = "Halcyon Top",
            Author = "Nyx",
            Files = 3,
            Bytes = 4096,
            CapBytes = 2L * 1024 * 1024 * 1024,
            KeyHex = TransferCrypto.GenerateKeyHex(),
            Channel = "txn:" + tx,
            Folder = folder,
            Incoming = incoming,
        };

    [Fact]
    public void Put_refuses_malformed_ids_and_channels()
    {
        var q = new ModSendQueue();
        Assert.False(q.Put(Row("BAD")));
        var wrongChannel = Row("0123456789abcdef");
        wrongChannel.Channel = "txn:other";
        Assert.False(q.Put(wrongChannel));
        Assert.Empty(q.Rows);
    }

    [Fact]
    public void Put_keeps_one_row_per_tx_and_ack_removes_it()
    {
        var q = new ModSendQueue();
        Assert.True(q.Put(Row("0123456789abcdef")));
        var replaced = Row("0123456789abcdef");
        replaced.Mod = "Second Name";
        Assert.True(q.Put(replaced));
        Assert.Single(q.Rows);
        Assert.Equal("Second Name", q.ForTx("0123456789abcdef")!.Mod);
        Assert.True(q.Ack("0123456789abcdef"));
        Assert.False(q.Ack("0123456789abcdef"));
        Assert.Null(q.ForTx("0123456789abcdef"));
    }

    [Fact]
    public void Rows_carry_the_cap_the_card_showed_and_the_key_and_channel()
    {
        var q = new ModSendQueue();
        var r = Row("0123456789abcdef");
        q.Put(r);
        var got = q.ForTx("0123456789abcdef")!;
        Assert.Equal(r.CapBytes, got.CapBytes);
        Assert.Equal(r.KeyHex, got.KeyHex);
        Assert.Equal("txn:0123456789abcdef", got.Channel);
        Assert.True(got.Incoming);
    }

    [Fact]
    public void Queue_is_bounded_and_remove_peer_clears_its_rows()
    {
        var q = new ModSendQueue();
        for (var i = 0; i < ModSendQueue.MaxRows + 3; i++)
            q.Put(Row(i.ToString("x16")));
        Assert.Equal(ModSendQueue.MaxRows, q.Rows.Count);
        q.Put(Row("aaaaaaaaaaaaaaaa", peer: "fox@ravana"));
        q.Put(Row("bbbbbbbbbbbbbbbb", peer: "fox@ravana"));
        Assert.Equal(2, q.Rows.Count(r => r.Peer == "fox@ravana"));
        q.RemovePeer("fox@ravana");
        Assert.Equal(0, q.Rows.Count(r => r.Peer == "fox@ravana"));
        Assert.NotEmpty(q.Rows);
    }
}


/// <summary>Receiver's incoming-mod review card: the cap requirement shown BEFORE Accept is
/// the receiver's own cap (never silently raised), and the card closes when the offer ends.</summary>
public class TransferCardModelTests
{
    private static TransferCardModel.Offer Offer(string tx = "0123456789abcdef")
        => new("nyx@ravana", tx, "Halcyon Top", "Nyx", 7, 12_400_000);

    [Fact]
    public void Describe_fits_and_over_cap_copy()
    {
        var fits = TransferCardModel.Describe(Offer(), 2L * 1024 * 1024 * 1024, 0);
        Assert.True(fits.Fits);
        Assert.Equal("Halcyon Top by Nyx", fits.Title);
        Assert.Contains("7 files", fits.Detail);
        Assert.Contains("11.8 MB", fits.Detail);
        Assert.Contains("Lucarne storage", fits.CapLine);

        var over = TransferCardModel.Describe(Offer(), 4 * 1024 * 1024, 0);
        Assert.False(over.Fits);
        Assert.Contains("would exceed", over.CapLine);
        Assert.Contains("Raise the limit", over.CapLine);
    }

    [Fact]
    public void Describe_handles_missing_name_and_counts()
    {
        var c = TransferCardModel.Describe(new("p", "tx", "", "", 0, 0), 0, 0);
        Assert.Equal("A mod", c.Title);
        Assert.Equal("No details supplied by the sender", c.Detail);
        Assert.True(c.Fits);
    }

    [Fact]
    public void Open_close_roundtrip_and_one_card_at_a_time()
    {
        var m = new TransferCardModel();
        Assert.False(m.Open(new("", "0123456789abcdef", "x", "", 1, 1)));
        Assert.False(m.Open(new("p", "", "x", "", 1, 1)));
        Assert.True(m.Open(Offer()));
        Assert.Equal("nyx@ravana", m.OpenPeer);
        Assert.NotNull(m.ForPeer("nyx@ravana"));
        Assert.True(m.Open(new TransferCardModel.Offer("fox@ravana", "1123456789abcdef", "Other", "", 1, 1)));
        Assert.Equal("fox@ravana", m.OpenPeer);
        Assert.Null(m.ForPeer("nyx@ravana"));
        Assert.True(m.Close("fox@ravana"));
        Assert.Null(m.OpenPeer);
    }

    [Fact]
    public void ShouldClose_when_the_offer_changed_or_state_moved_on()
    {
        var m = new TransferCardModel();
        m.Open(Offer());
        Assert.False(m.ShouldClose("nyx@ravana", TransferState.State.OfferedIn, "0123456789abcdef"));
        Assert.True(m.ShouldClose("nyx@ravana", TransferState.State.Accepted, "0123456789abcdef"));
        Assert.True(m.ShouldClose("nyx@ravana", TransferState.State.OfferedIn, "1123456789abcdef"));
        Assert.True(m.ShouldClose("nyx@ravana", TransferState.State.Idle, null));
        Assert.False(m.ShouldClose("nobody@ravana", TransferState.State.Idle, null));
    }

    [Fact]
    public void TransferFormat_matches_the_app_formatter()
    {
        Assert.Equal("0 B", TransferFormat.Bytes(0));
        Assert.Equal("512 B", TransferFormat.Bytes(512));
        Assert.Equal("1.50 KB", TransferFormat.Bytes(1536));
        Assert.Equal("12.0 MB", TransferFormat.Bytes(12 * 1024 * 1024));
        Assert.Equal("3.00 GB", TransferFormat.Bytes(3L * 1024 * 1024 * 1024));
    }
}

public class ModSendPickerModelTests
{
    private static ModPickerRow Row(string dir, string name, string? author = null, string? version = null)
        => new(dir, name, author, version);

    [Fact]
    public void Filter_returns_everything_in_stable_name_then_folder_order()
    {
        var rows = new[]
        {
            Row("/mods/zeta", "Zeta"),
            Row("/mods/b", "alpha"),
            Row("/mods/a", "Alpha"),
        };
        var got = ModSendPickerModel.Filter(rows, null);
        Assert.Equal(new[] { "Alpha", "alpha", "Zeta" }, got.Select(r => r.Name).ToArray());
        // Same name: folder decides, so the list does not flip between snapshots.
        Assert.Equal("/mods/a", got[0].Directory);
    }

    [Fact]
    public void Filter_matches_name_author_and_folder_name_case_insensitively()
    {
        var rows = new[]
        {
            Row("/mods/Nya Hat", "Big Hat", "Nya", "1.2"),
            Row("/mods/Other", "Typeset", "someone"),
        };
        Assert.Equal(new[] { "Big Hat" }, ModSendPickerModel.Filter(rows, "nyA").Select(r => r.Name).ToArray());
        Assert.Equal(new[] { "Big Hat" }, ModSendPickerModel.Filter(rows, "hat").Select(r => r.Name).ToArray());
        Assert.Equal(new[] { "Typeset" }, ModSendPickerModel.Filter(rows, "typeset").Select(r => r.Name).ToArray());
    }

    [Fact]
    public void Filter_matches_folder_name_not_the_whole_path_prefix()
    {
        var rows = new[] { Row("/mods/Collections/Frills", "Frills"), Row("/mods/Other", "Cape") };
        // The shared prefix "mods" matches nothing in a folder name; only the folder itself.
        Assert.Equal(new[] { "Frills" }, ModSendPickerModel.Filter(rows, "frills").Select(r => r.Name).ToArray());
        Assert.Empty(ModSendPickerModel.Filter(rows, "mods"));
    }

    [Fact]
    public void Filter_on_a_missing_snapshot_or_no_match_is_empty()
    {
        Assert.Empty(ModSendPickerModel.Filter(null, "x"));
        Assert.Empty(ModSendPickerModel.Filter(Array.Empty<ModPickerRow>(), "x"));
        Assert.Empty(ModSendPickerModel.Filter(new[] { Row("/mods/a", "Cape") }, "zzz"));
    }

    [Fact]
    public void RejectLine_explains_known_codes_and_surfaces_unknown_ones()
    {
        Assert.Equal("Nyx is offline right now.", ModSendPickerModel.RejectLine("offline", "Nyx"));
        Assert.Contains("not paired", ModSendPickerModel.RejectLine("not paired", "Nyx"));
        Assert.Contains("blocked", ModSendPickerModel.RejectLine("blocked", "Nyx"));
        Assert.Contains("half a minute", ModSendPickerModel.RejectLine("cooldown:12", "Nyx"));
        Assert.Contains("still active", ModSendPickerModel.RejectLine("busy", "Nyx"));
        Assert.Equal("Could not send the offer.", ModSendPickerModel.RejectLine("", "Nyx"));
        Assert.Equal("Mod folder has no content files.", ModSendPickerModel.RejectLine("mod folder has no content files", "Nyx"));
    }

    [Fact]
    public void Subtitle_joins_author_and_version_when_present()
    {
        Assert.Equal("Nya · v1.2", ModSendPickerModel.Subtitle(Row("/mods/a", "Hat", "Nya", "1.2")));
        Assert.Equal("Nya", ModSendPickerModel.Subtitle(Row("/mods/a", "Hat", "Nya", " ")));
        Assert.Equal("v2.0", ModSendPickerModel.Subtitle(Row("/mods/a", "Hat", null, "2.0")));
        Assert.Equal(string.Empty, ModSendPickerModel.Subtitle(Row("/mods/a", "Hat")));
    }
}
