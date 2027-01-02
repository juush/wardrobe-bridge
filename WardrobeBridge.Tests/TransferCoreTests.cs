using System.Security.Cryptography;
using System.Text;
using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

public class FileDigestTests
{
    [Fact]
    public void Known_vector_empty()
        => Assert.Equal("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", FileDigest.Sha256Hex(ReadOnlySpan<byte>.Empty));

    [Fact]
    public void Known_vector_abc()
        => Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", FileDigest.Sha256Hex(Encoding.ASCII.GetBytes("abc")));

    [Fact]
    public void Stream_equals_span_and_file_equals_stream()
    {
        var bytes = Encoding.UTF8.GetBytes(new string('x', 100_000));
        using var ms = new MemoryStream(bytes);
        Assert.Equal(FileDigest.Sha256Hex(bytes), FileDigest.Sha256Hex(ms));
        var path = Path.Combine(Path.GetTempPath(), "wb-digest-" + Guid.NewGuid().ToString("n"));
        try
        {
            File.WriteAllBytes(path, bytes);
            Assert.Equal(FileDigest.Sha256Hex(bytes), FileDigest.Sha256FileHex(path));
        }
        finally { File.Delete(path); }
        Assert.Null(FileDigest.Sha256FileHex(path + ".missing"));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("abcd", false)]
    [InlineData("ABCDEF0123456789abcdef0123456789abcdef0123456789abcdef0123456789", false)]
    [InlineData("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", true)]
    public void IsValidHash(string? h, bool ok) => Assert.Equal(ok, FileDigest.IsValidHash(h));
}

public class TransferCryptoTests
{
    [Fact]
    public void Generated_key_is_32_lowercase_hex_and_unique()
    {
        var a = TransferCrypto.GenerateKeyHex();
        var b = TransferCrypto.GenerateKeyHex();
        Assert.True(TransferCrypto.IsValidKeyHex(a));
        Assert.Equal(32, a.Length);
        Assert.NotEqual(a, b);
    }

    [Fact]
    public void DeriveKey_is_deterministic_and_role_separated()
    {
        var key = "00112233445566778899aabbccddeeff";
        var f1 = TransferCrypto.DeriveKey(key, "file");
        var f2 = TransferCrypto.DeriveKey(key, "file");
        var d = TransferCrypto.DeriveKey(key, "dir");
        Assert.Equal(f1, f2);
        Assert.Equal(16, f1.Length);
        Assert.NotEqual(f1, d);
        Assert.NotEqual(f1, TransferCrypto.DeriveKey("ffeeddccbbaa99887766554433221100", "file"));
    }

    [Fact]
    public void DeriveKey_matches_rfc5869_reference_vector()
    {
        // Cross-language vector: HKDF-SHA256(ikm=0b*16, salt=empty, info="wardrobe-tx1:file")[0..16].
        // The TypeScript side (lib/sync-transfer-crypto.ts) must produce the identical bytes;
        // its test asserts the same value so a drift on either side fails its suite.
        var derived = TransferCrypto.DeriveKey("0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b", "file");
        Assert.Equal("4fe3fb4269a646c829c1ab0c5a8bf773", Convert.ToHexString(derived).ToLowerInvariant());
    }

    [Fact]
    public void Encrypt_decrypt_roundtrip_and_aad_binding()
    {
        var key = TransferCrypto.DeriveKey(TransferCrypto.GenerateKeyHex(), "file");
        var pt = Encoding.UTF8.GetBytes("hello blobs");
        var aad = Encoding.UTF8.GetBytes("txn:abc12345|file:0|chunk:3");
        var frame = TransferCrypto.EncryptFrame(key, pt, aad);
        Assert.Equal(TransferCrypto.NonceBytes + pt.Length + TransferCrypto.TagBytes, frame.Length);
        Assert.Equal(pt, TransferCrypto.DecryptFrame(key, frame, aad));
        // Wrong aad / wrong key / tampered tag / truncated frame all yield null, never throw.
        Assert.Null(TransferCrypto.DecryptFrame(key, frame, Encoding.UTF8.GetBytes("other")));
        var wrongKey = TransferCrypto.DeriveKey(TransferCrypto.GenerateKeyHex(), "file");
        Assert.Null(TransferCrypto.DecryptFrame(wrongKey, frame, aad));
        var bad = (byte[])frame.Clone();
        bad[^1] ^= 0x01;
        Assert.Null(TransferCrypto.DecryptFrame(key, bad, aad));
        Assert.Null(TransferCrypto.DecryptFrame(key, frame.AsSpan(0, 10), aad));
    }

    [Fact]
    public void Fresh_nonce_per_frame()
    {
        var key = TransferCrypto.DeriveKey(TransferCrypto.GenerateKeyHex(), "file");
        var aad = Array.Empty<byte>();
        var a = TransferCrypto.EncryptFrame(key, new byte[4], aad);
        var b = TransferCrypto.EncryptFrame(key, new byte[4], aad);
        Assert.NotEqual(a.AsSpan(0, TransferCrypto.NonceBytes).ToArray(), b.AsSpan(0, TransferCrypto.NonceBytes).ToArray());
    }
}

public class TransferManifestTests
{
    private static TransferManifest Sample() => new()
    {
        Mods =
        {
            new TransferManifest.ModEntry
            {
                Name = "Test Mod", Author = "Someone", Version = "1.2",
                Files =
                {
                    new TransferManifest.FileEntry
                    {
                        Hash = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
                        Size = 3,
                        GamePath = "chara/equipment/e0001/model/c0101_top.mdl",
                    },
                },
            },
        },
    };

    [Fact]
    public void Roundtrip_json_validates_and_preserves()
    {
        var m = Sample();
        var json = m.ToJson();
        Assert.NotNull(json);
        var back = TransferManifest.FromJson(json);
        Assert.NotNull(back);
        Assert.Equal("Test Mod", back!.Mods[0].Name);
        Assert.Equal(m.Mods[0].Files[0].GamePath, back.Mods[0].Files[0].GamePath);
        Assert.Equal(3, back.TotalBytes());
        Assert.Contains(m.Mods[0].Files[0].Hash, back.DistinctHashes());
    }

    [Theory]
    [InlineData("chara/equipment/e0001/model/c0101_top.mdl", true)]
    [InlineData("", false)]
    [InlineData("/absolute/path", false)]
    [InlineData("chara/../secret", false)]
    [InlineData("chara\\win\\path", false)]
    [InlineData("c:/drive", false)]
    [InlineData("chara//double", false)]
    [InlineData("trailing/slash/", false)]
    [InlineData("./dot", false)]
    public void Game_path_validation(string path, bool ok)
        => Assert.Equal(ok, TransferManifest.IsSafeGamePath(path));

    [Fact]
    public void Validation_rejects_bad_manifests()
    {
        Assert.Null(TransferManifest.Validate(null, out _));
        var noMods = new TransferManifest();
        Assert.Null(TransferManifest.Validate(noMods, out _));
        var badHash = Sample();
        badHash.Mods[0].Files[0].Hash = "nope";
        Assert.Null(TransferManifest.Validate(badHash, out _));
        var traversal = Sample();
        traversal.Mods[0].Files[0].GamePath = "../x";
        Assert.Null(TransferManifest.Validate(traversal, out _));
        var dup = Sample();
        dup.Mods.Add(new TransferManifest.ModEntry
        {
            Name = "Other",
            Files = { new TransferManifest.FileEntry { Hash = dup.Mods[0].Files[0].Hash, Size = 3, GamePath = dup.Mods[0].Files[0].GamePath } },
        });
        Assert.Null(TransferManifest.Validate(dup, out _));
        var noName = Sample();
        noName.Mods[0].Name = "  ";
        Assert.Null(TransferManifest.Validate(noName, out _));
        Assert.Null(TransferManifest.FromJson("{not json"));
    }

    [Fact]
    public void Matches_checks_hash_and_size()
    {
        var f = Sample().Mods[0].Files[0];
        Assert.True(TransferManifest.Matches(f, Encoding.ASCII.GetBytes("abc")));
        Assert.False(TransferManifest.Matches(f, Encoding.ASCII.GetBytes("abd")));
        Assert.False(TransferManifest.Matches(f, Encoding.ASCII.GetBytes("abcd")));
    }
}

public class TransferEnvelopeTests
{
    [Fact]
    public void Offer_roundtrip_fits_1200_bytes()
    {
        var id = "0123456789abcdef";
        var key = TransferCrypto.GenerateKeyHex();
        var env = TransferEnvelopes.BuildOffer(id, key, "txn:" + id, 12, 480, 12_345_678);
        Assert.NotNull(env);
        Assert.True(Encoding.UTF8.GetByteCount(env!) <= SyncEnvelope.MaxEnvelopeBytes);
        Assert.True(SyncEnvelope.TryParse(env, out var kind, out var data));
        Assert.Equal(SyncEnvelope.KindTxOffer, kind);
        var p = TransferEnvelopes.ParseOffer(data);
        Assert.NotNull(p);
        Assert.Equal(id, p!.Tx);
        Assert.Equal(key, p.Key);
        Assert.Equal("txn:" + id, p.Channel);
        Assert.Equal(480, p.Files);
    }

    [Fact]
    public void Offer_refuses_bad_inputs()
    {
        var id = "0123456789abcdef";
        Assert.Null(TransferEnvelopes.BuildOffer("BAD", TransferCrypto.GenerateKeyHex(), "txn:BAD", 1, 1, 1));
        Assert.Null(TransferEnvelopes.BuildOffer(id, "short", "txn:" + id, 1, 1, 1));
        Assert.Null(TransferEnvelopes.BuildOffer(id, TransferCrypto.GenerateKeyHex(), "txn:other", 1, 1, 1));
        Assert.Null(TransferEnvelopes.ParseOffer(null));
        Assert.Null(TransferEnvelopes.ParseOffer("{\"tx\":\"" + id + "\",\"key\":\"x\",\"channel\":\"txn:" + id + "\"}"));
    }

    [Theory]
    [InlineData(SyncEnvelope.KindTxAccept)]
    [InlineData(SyncEnvelope.KindTxDecline)]
    [InlineData(SyncEnvelope.KindTxCancel)]
    [InlineData(SyncEnvelope.KindTxDone)]
    public void Replies_roundtrip(string kind)
    {
        var env = TransferEnvelopes.BuildReply(kind, "0123456789abcdef");
        Assert.NotNull(env);
        Assert.True(SyncEnvelope.TryParse(env, out var k, out var data));
        Assert.Equal(kind, k);
        Assert.Equal("0123456789abcdef", TransferEnvelopes.ParseReplyTx(data));
    }

    [Fact]
    public void Reply_refuses_unknown_kind()
        => Assert.Null(TransferEnvelopes.BuildReply(SyncEnvelope.KindSyncRequest, "0123456789abcdef"));

    [Fact]
    public void All_tx_kinds_are_whitelisted()
    {
        string[] kinds =
        [
            SyncEnvelope.KindTxOffer, SyncEnvelope.KindTxAccept, SyncEnvelope.KindTxDecline,
            SyncEnvelope.KindTxCancel, SyncEnvelope.KindTxDone,
        ];
        foreach (var k in kinds)
        {
            Assert.True(SyncEnvelope.TryBuild(k, null, out var env), k);
            Assert.True(SyncEnvelope.TryParse(env, out var parsed, out _));
            Assert.Equal(k, parsed);
        }
    }

    // ---- the COMPACT offer (one-line wire budget): array+blob shape -------------------------

    private static bool FitsOneWireLine(string? envelope)
    {
        if (envelope is null) return false;
        var chunks = MessageCodec.Encode(envelope);
        return chunks.Count == 1;
    }

    [Fact]
    public void Compact_offer_roundtrips_and_fits_one_wire_line_for_real_mods()
    {
        var id = "0123456789abcdef";
        var key = TransferCrypto.GenerateKeyHex();
        var env = TransferEnvelopes.BuildOfferCompact(id, key, 1, 20, 168_785, "Circuitry Glow", "Inukii");
        Assert.NotNull(env);
        // THE budget that killed the legacy shape: the encoded offer must be ONE tell line.
        Assert.True(FitsOneWireLine(env!), "the compact offer must fit one wire line");

        Assert.True(SyncEnvelope.TryParse(env!, out var kind, out var data));
        Assert.Equal(SyncEnvelope.KindTxOffer, kind);
        var p = TransferEnvelopes.ParseOffer(data);
        Assert.NotNull(p);
        Assert.Equal(id, p!.Tx);
        Assert.Equal(key, p.Key);
        Assert.Equal("txn:" + id, p.Channel);
        Assert.Equal(1, p.Mods);
        Assert.Equal(20, p.Files);
        Assert.Equal(168_785, p.Bytes);
        Assert.Equal("Circuitry Glow", p.Mod);
        Assert.Equal("Inukii", p.Author);
    }

    [Fact]
    public void Compact_offer_parses_with_random_ids_across_manifest_cap_extremes()
    {
        // Worst legal shapes per TransferManifest caps + 80-char strings must parse (the budget
        // was measured at 145/156 worst-of-1000; these assert acceptance, not a hard number,
        // since randomness varies slightly run to run).
        for (var i = 0; i < 200; i++)
        {
            var id = Guid.NewGuid().ToString("n")[..16];
            var key = TransferCrypto.GenerateKeyHex();
            var env = TransferEnvelopes.BuildOfferCompact(id, key, 64, 32768, 8_589_934_592,
                new string('N', 80), new string('A', 80));
            Assert.NotNull(env);
            Assert.True(FitsOneWireLine(env!), $"iteration {i}: compact offer must fit one wire line");
            var p = TransferEnvelopes.ParseOffer(SyncEnvelope.TryParse(env!, out _, out var d) ? d : null);
            Assert.NotNull(p);
            Assert.Equal(id, p!.Tx);
            Assert.Equal(key, p.Key);
            Assert.Equal(new string('N', 80), p.Mod);
        }
    }

    [Fact]
    public void ParseOffer_accepts_both_shapes_and_derives_the_channel_for_compact()
    {
        var id = "0123456789abcdef";
        var key = TransferCrypto.GenerateKeyHex();
        var compact = TransferEnvelopes.BuildOfferCompact(id, key, 1, 3, 100, "Mod", "Auth");
        Assert.True(SyncEnvelope.TryParse(compact!, out _, out var compactData));
        var p = TransferEnvelopes.ParseOffer(compactData);
        Assert.NotNull(p);
        Assert.Equal("txn:" + id, p!.Channel); // derived, never on the wire

        // The LEGACY object shape still parses (old 0.1.63 senders must keep working).
        var legacy = TransferEnvelopes.BuildOffer(id, key, "txn:" + id, 1, 3, 100, "Mod", "Auth");
        Assert.True(SyncEnvelope.TryParse(legacy!, out _, out var legacyData));
        var lp = TransferEnvelopes.ParseOffer(legacyData);
        Assert.NotNull(lp);
        Assert.Equal(id, lp!.Tx);
        Assert.Equal(key, lp.Key);
        Assert.Equal("txn:" + id, lp.Channel);
    }

    [Fact]
    public void Compact_blob_pack_and_unpack_roundtrip_and_reject_garbage()
    {
        var id = "0123456789abcdef";
        var key = TransferCrypto.GenerateKeyHex();
        Assert.True(TransferEnvelopes.TryPackIdAndKey(id, key, out var blob));
        Assert.Equal(32, blob.Length); // 24 bytes -> 32 unpadded base64url chars
        Assert.DoesNotContain('=', blob);
        var unpacked = TransferEnvelopes.UnpackIdAndKey(blob);
        Assert.NotNull(unpacked);
        Assert.Equal((id, key), unpacked!.Value);

        Assert.False(TransferEnvelopes.TryPackIdAndKey("bad", key, out _));
        Assert.Null(TransferEnvelopes.UnpackIdAndKey("!!!!"));
        Assert.Null(TransferEnvelopes.UnpackIdAndKey(null));
        Assert.Null(TransferEnvelopes.UnpackIdAndKey(""));
        // A truncated blob (wrong byte count) is refused.
        Assert.Null(TransferEnvelopes.UnpackIdAndKey(blob[..^2]));
    }

    [Fact]
    public void Compact_offer_refuses_bad_inputs_and_oversize_strings()
    {
        var key = TransferCrypto.GenerateKeyHex();
        Assert.Null(TransferEnvelopes.BuildOfferCompact("BAD", key, 1, 1, 1, null, null));
        Assert.Null(TransferEnvelopes.BuildOfferCompact("0123456789abcdef", "short", 1, 1, 1, null, null));
        Assert.Null(TransferEnvelopes.BuildOfferCompact("0123456789abcdef", key, 1, 1, 1, new string('N', 81), null));
        Assert.Null(TransferEnvelopes.BuildOfferCompact("0123456789abcdef", key, 1, 1, 1, null, new string('A', 81)));
    }

    [Fact]
    public void Offer_carries_mod_name_and_author_within_the_1200_byte_budget()
    {
        var id = "0123456789abcdef";
        var name = new string('n', TransferEnvelopes.MaxOfferModChars);
        var author = new string('a', TransferEnvelopes.MaxOfferModChars);
        var env = TransferEnvelopes.BuildOffer(id, TransferCrypto.GenerateKeyHex(), "txn:" + id, 1, 512, 8_000_000_000, name, author);
        Assert.NotNull(env);
        Assert.True(Encoding.UTF8.GetByteCount(env!) <= SyncEnvelope.MaxEnvelopeBytes);
        Assert.True(SyncEnvelope.TryParse(env, out var kind, out var data));
        Assert.Equal(SyncEnvelope.KindTxOffer, kind);
        var p = TransferEnvelopes.ParseOffer(data);
        Assert.NotNull(p);
        Assert.Equal(name, p!.Mod);
        Assert.Equal(author, p.Author);
        Assert.Equal(8_000_000_000L, p.Bytes);
    }

    [Fact]
    public void Offer_trims_the_mod_block_and_rejects_oversize()
    {
        var id = "0123456789abcdef";
        var env = TransferEnvelopes.BuildOffer(id, TransferCrypto.GenerateKeyHex(), "txn:" + id, 1, 4, 100, "  Hair  ", "  me  ");
        Assert.NotNull(env);
        Assert.True(SyncEnvelope.TryParse(env, out _, out var data));
        var p = TransferEnvelopes.ParseOffer(data);
        Assert.Equal("Hair", p!.Mod);
        Assert.Equal("me", p.Author);

        var tooLong = new string('x', TransferEnvelopes.MaxOfferModChars + 1);
        Assert.Null(TransferEnvelopes.BuildOffer(id, TransferCrypto.GenerateKeyHex(), "txn:" + id, 1, 4, 100, tooLong, ""));
        Assert.Null(TransferEnvelopes.BuildOffer(id, TransferCrypto.GenerateKeyHex(), "txn:" + id, 1, 4, 100, "Hair", tooLong));
    }

    [Fact]
    public void Offer_without_the_mod_block_still_parses_empty()
    {
        // An older offerer sends the summary-only shape; the additive fields default to "".
        var id = "0123456789abcdef";
        var key = TransferCrypto.GenerateKeyHex();
        var old = "{\"tx\":\"" + id + "\",\"key\":\"" + key + "\",\"channel\":\"txn:" + id + "\",\"mods\":1,\"files\":2,\"bytes\":3}";
        var p = TransferEnvelopes.ParseOffer(old);
        Assert.NotNull(p);
        Assert.Equal("", p!.Mod);
        Assert.Equal("", p.Author);
    }
}

public class BlockedModDataTests
{
    [Fact]
    public void ModData_bit_is_additive_and_included_in_all()
    {
        Assert.Equal(4, (int)SyncPairs.Blocked.ModData);
        Assert.True(SyncPairs.Blocked.All.HasFlag(SyncPairs.Blocked.ModData));
        Assert.True(SyncPairs.Blocked.All.HasFlag(SyncPairs.Blocked.Animations));
        Assert.True(SyncPairs.Blocked.All.HasFlag(SyncPairs.Blocked.Sounds));
    }

    [Fact]
    public void Menu_lists_moddata_row_between_sounds_and_all()
    {
        var rows = SyncMenu.ItemsFor(SyncPairs.PairState.Paired, SyncPairs.Blocked.None)!;
        Assert.Equal(new[] { SyncMenu.IdAnimations, SyncMenu.IdSounds, SyncMenu.IdModData, SyncMenu.IdLiveMirror, SyncMenu.IdAll, SyncMenu.IdUnpair },
            rows.Select(r => r.Id));
        Assert.False(rows.Single(r => r.Id == SyncMenu.IdModData).Checked);
        var blocked = SyncMenu.ItemsFor(SyncPairs.PairState.Paired, SyncPairs.Blocked.ModData)!;
        Assert.True(blocked.Single(r => r.Id == SyncMenu.IdModData).Checked);
        Assert.False(blocked.Single(r => r.Id == SyncMenu.IdAll).Checked);
        Assert.True(SyncMenu.ItemsFor(SyncPairs.PairState.Paired, SyncPairs.Blocked.All)!
            .Single(r => r.Id == SyncMenu.IdModData).Checked);
    }

    [Fact]
    public void Click_toggles_moddata_and_all_covers_it()
    {
        Assert.Equal(SyncPairs.Blocked.ModData, SyncMenu.AfterClick(SyncPairs.Blocked.None, SyncMenu.IdModData));
        Assert.Equal(SyncPairs.Blocked.None, SyncMenu.AfterClick(SyncPairs.Blocked.ModData, SyncMenu.IdModData));
        Assert.Equal(SyncPairs.Blocked.All, SyncMenu.AfterClick(SyncPairs.Blocked.ModData, SyncMenu.IdAll));
        Assert.Equal(SyncPairs.Blocked.None, SyncMenu.AfterClick(SyncPairs.Blocked.All, SyncMenu.IdAll));
        // "Everything" disables the fine rows; clicking one is a no-op.
        Assert.Equal(SyncPairs.Blocked.All, SyncMenu.AfterClick(SyncPairs.Blocked.All, SyncMenu.IdModData));
    }

    [Fact]
    public void Store_persists_moddata_flag_and_drops_unknown_bits()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wb-syncstore-" + Guid.NewGuid().ToString("n"));
        try
        {
            SyncPairStore.Save(dir, new[]
            {
                new SyncPairStore.Peer { Key = "a@w", State = 3, Blocked = (byte)SyncPairs.Blocked.ModData },
                new SyncPairStore.Peer { Key = "b@w", State = 3, Blocked = 0x80 },
            });
            var rows = SyncPairStore.Load(dir);
            Assert.Equal((byte)SyncPairs.Blocked.ModData, rows.Single(r => r.Key == "a@w").Blocked);
            Assert.Equal(0, rows.Single(r => r.Key == "b@w").Blocked);
            // Inbox reads the flag back on a paired row.
            var inbox = new SyncInbox(dir);
            Assert.True(inbox.BlocksFor("a@w").HasFlag(SyncPairs.Blocked.ModData));
            Assert.Equal(SyncPairs.Blocked.None, inbox.BlocksFor("b@w"));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}

public class TransferStateTests
{
    private static (TransferState s, Func<DateTime> now, Action<int> advance) Make()
    {
        var t = new DateTime(2027, 1, 2, 12, 0, 0, DateTimeKind.Utc);
        Func<DateTime> clock = () => t;
        return (new TransferState(clock), clock, sec => t = t.AddSeconds(sec));
    }

    [Fact]
    public void Outgoing_propose_accept_transfer_complete_ack()
    {
        var (s, _, adv) = Make();
        var o = s.Propose("0123456789abcdef");
        Assert.Equal(TransferState.State.OfferedOut, o.State);
        Assert.Equal(TransferState.Reply.SendOffer, o.Reply);
        var a = s.Accept(local: false);
        Assert.Equal(TransferState.State.Accepted, a.State);
        Assert.Equal(TransferState.Reply.None, a.Reply);
        Assert.Equal(TransferState.State.Transferring, s.BeginTransfer().State);
        adv(5);
        Assert.Equal(TransferState.State.Transferring, s.Progress().State);
        var done = s.Complete(local: false);
        Assert.Equal(TransferState.State.Verified, done.State);
        Assert.Equal(TransferState.Reply.None, done.Reply);
        Assert.Equal(TransferState.State.Idle, s.Acknowledge().State);
    }

    [Fact]
    public void Incoming_offer_local_accept_replies_accept_then_complete_sends_done()
    {
        var (s, _, _) = Make();
        Assert.Equal(TransferState.Reply.None, s.ReceiveOffer("0123456789abcdef").Reply);
        Assert.Equal(TransferState.State.OfferedIn, s.Current);
        var acc = s.Accept(local: true);
        Assert.Equal(TransferState.Reply.SendAccept, acc.Reply);
        Assert.Equal(TransferState.State.Accepted, acc.State);
        s.BeginTransfer();
        var done = s.Complete(local: true);
        Assert.Equal(TransferState.State.Verified, done.State);
        Assert.Equal(TransferState.Reply.SendDone, done.Reply);
    }

    [Fact]
    public void One_active_offer_and_reoffer_cooldown()
    {
        var (s, _, adv) = Make();
        s.Propose("0123456789abcdef");
        // A second offer (local or peer) while one is active is ignored.
        Assert.Equal(TransferState.Reply.None, s.Propose("1123456789abcdef").Reply);
        Assert.Equal(TransferState.State.OfferedOut, s.ReceiveOffer("1123456789abcdef").State);
        s.Cancel(local: true);
        Assert.Equal(TransferState.State.Cancelled, s.Current);
        // Cooldown 30s blocks a fresh offer in either direction.
        Assert.Equal(TransferState.Reply.None, s.Propose("2123456789abcdef").Reply);
        s.Acknowledge();
        Assert.Equal(TransferState.Reply.None, s.ReceiveOffer("2123456789abcdef").Reply);
        adv(31);
        Assert.Equal(TransferState.State.OfferedIn, s.ReceiveOffer("2123456789abcdef").State);
    }

    [Fact]
    public void Offer_times_out_after_60s_and_stall_after_30s()
    {
        var (s, _, adv) = Make();
        s.Propose("0123456789abcdef");
        adv(59);
        Assert.Equal(TransferState.Reply.None, s.Tick().Reply);
        adv(1);
        var timedOut = s.Tick();
        Assert.Equal(TransferState.State.Failed, timedOut.State);
        Assert.Equal(TransferState.Reply.SendCancel, timedOut.Reply);
        s.Acknowledge();
        adv(30);
        s.ReceiveOffer("2123456789abcdef");
        s.Accept(local: true);
        adv(29);
        Assert.Equal(TransferState.Reply.None, s.Tick().Reply);
        adv(1);
        var stalled = s.Tick();
        Assert.Equal(TransferState.State.Failed, stalled.State);
        Assert.Equal(TransferState.Reply.SendCancel, stalled.Reply);
    }

    [Fact]
    public void Local_decline_only_answers_incoming()
    {
        var (s, _, _) = Make();
        Assert.Equal(TransferState.Reply.None, s.LocalDecline().Reply);
        s.ReceiveOffer("0123456789abcdef");
        Assert.Equal(TransferState.Reply.SendDecline, s.LocalDecline().Reply);
        Assert.Equal(TransferState.State.Cancelled, s.Current);
    }

    [Fact]
    public void Peer_decline_cancels_outgoing_silently()
    {
        var (s, _, _) = Make();
        s.Propose("0123456789abcdef");
        var o = s.Decline();
        Assert.Equal(TransferState.State.Cancelled, o.State);
        Assert.Equal(TransferState.Reply.None, o.Reply);
    }

    [Fact]
    public void Cancel_and_fail_noop_when_idle()
    {
        var (s, _, _) = Make();
        Assert.Equal(TransferState.State.Idle, s.Cancel(local: true).State);
        Assert.Equal(TransferState.State.Idle, s.Fail(local: true).State);
    }
}

public class BlobStoreTests
{
    private const string H1 = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
    private const string H2 = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    [Fact]
    public void Blob_path_only_for_valid_hashes()
    {
        Assert.EndsWith(Path.Combine("sync", "store", H1), BlobStore.BlobPath("/cfg", H1));
        Assert.Null(BlobStore.BlobPath("/cfg", "../evil"));
        Assert.Null(BlobStore.BlobPath(null, H1));
    }

    [Fact]
    public void Cap_check_counts_only_missing_bytes()
    {
        Assert.True(BlobStore.WithinCap(0, 100, 1000));
        Assert.True(BlobStore.WithinCap(900, 100, 1000));
        Assert.False(BlobStore.WithinCap(900, 101, 1000));
        Assert.False(BlobStore.WithinCap(-1, 1, 1000));
        Assert.False(BlobStore.WithinCap(0, -1, 1000));
        Assert.True(BlobStore.WithinCap(BlobStore.DefaultCapBytes, 0, 0));
    }

    [Fact]
    public void Compact_have_set_roundtrip_and_chunking()
    {
        var set = new[] { H1, H2 };
        var enc = BlobStore.EncodeHave(set);
        var prefixes = BlobStore.DecodeHavePrefixes(enc);
        Assert.Equal(2, prefixes.Count);
        Assert.True(BlobStore.HasCompact(prefixes, H1));
        Assert.True(BlobStore.HasCompact(prefixes, H2));
        Assert.False(BlobStore.HasCompact(prefixes, new string('0', 64)));
        Assert.Empty(BlobStore.DecodeHavePrefixes("junk,,zz"));
        Assert.Equal(new[] { "" }, BlobStore.EncodeHaveChunks(Array.Empty<string>()));
    }

    [Fact]
    public void Have_chunks_respect_payload_cap()
    {
        // ~6000 distinct 32-hex prefixes: 6000 * 33 chars > 96 KiB, so the encoder must split.
        var many = Enumerable.Range(0, 6000).Select(i => RandomNumberGenerator.GetHexString(64, lowercase: true)).ToList();
        many = many.Distinct().ToList();
        Assert.True(many.Count > 4000);
        var chunks = BlobStore.EncodeHaveChunks(many);
        Assert.True(chunks.Count > 1);
        Assert.All(chunks, c => Assert.True(Encoding.UTF8.GetByteCount(c) <= BlobStore.MaxHaveChunkBytes));
        var all = new HashSet<string>();
        foreach (var c in chunks)
            foreach (var p in c.Split(',', StringSplitOptions.RemoveEmptyEntries))
                Assert.True(all.Add(p));
        Assert.Equal(many.Count, all.Count);
    }

    [Fact]
    public void Missing_bytes_skips_have_hashes_and_counts_distinct()
    {
        var m = new TransferManifest
        {
            Mods =
            {
                new TransferManifest.ModEntry
                {
                    Name = "a",
                    Files =
                    {
                        new TransferManifest.FileEntry { Hash = H1, Size = 10, GamePath = "a/b.mdl" },
                        new TransferManifest.FileEntry { Hash = H2, Size = 20, GamePath = "a/c.mdl" },
                    },
                },
                new TransferManifest.ModEntry
                {
                    Name = "b",
                    Files = { new TransferManifest.FileEntry { Hash = H2, Size = 20, GamePath = "b/c.mdl" } },
                },
            },
        };
        var have = new HashSet<string> { H1 };
        Assert.Equal(20, BlobStore.MissingBytes(m, have));
        Assert.Equal(20, BlobStore.IncomingBytes(m, have));
        Assert.Equal(30, BlobStore.MissingBytes(m, new HashSet<string>()));
    }

    [Fact]
    public void Gc_reclaims_only_unreferenced_on_disk_blobs()
    {
        var gc = BlobStore.GcReclaimable(new[] { H1 }, new[] { H1, H2, "junk" });
        Assert.Equal(new[] { H2 }, gc);
        Assert.Empty(BlobStore.GcReclaimable(new[] { H1, H2 }, new[] { H1, H2 }));
    }
}

public class SyncStoreRecordTests
{
    private static string TmpDir()
    {
        var d = Path.Combine(Path.GetTempPath(), "wb-syncrecord-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(d);
        return d;
    }

    private static TransferManifest SampleManifest(string h1, string h2) => new()
    {
        Mods =
        {
            new TransferManifest.ModEntry
            {
                Name = "Test Mod", Author = "Someone", Version = "1.0",
                Files =
                {
                    new TransferManifest.FileEntry { Hash = h1, Size = 3, GamePath = "chara/equipment/e0001/model/a.mdl" },
                    new TransferManifest.FileEntry { Hash = h2, Size = 0, GamePath = "chara/equipment/e0001/texture/b.tex" },
                },
            },
        },
    };

    [Fact]
    public void Blob_store_is_idempotent_and_verifies_digest()
    {
        var dir = TmpDir();
        try
        {
            var bytes = System.Text.Encoding.ASCII.GetBytes("abc");
            var h = FileDigest.Sha256Hex(bytes);
            var n = new SyncStore(dir);
            Assert.Equal(SyncStore.BlobPut.Ok, n.PutBlob(bytes));
            Assert.True(File.Exists(BlobStore.BlobPath(dir, h)!));
            Assert.Equal(SyncStore.BlobPut.Ok, n.PutBlob(bytes)); // idempotent
            // A body that does not hash to its declared key is refused (no file written).
            var bad = new byte[] { 1, 2, 3 };
            Assert.Equal(SyncStore.BlobPut.HashMismatch, n.PutBlob(bad, FileDigest.Sha256Hex(new byte[] { 9 })));
            Assert.False(File.Exists(BlobStore.BlobPath(dir, FileDigest.Sha256Hex(bad))));
            Assert.Equal(SyncStore.BlobPut.Empty, n.PutBlob(Array.Empty<byte>(), FileDigest.Sha256Hex(new byte[0]), declaredSize: 5));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void Cache_bytes_and_have_set()
    {
        var dir = TmpDir();
        try
        {
            var n = new SyncStore(dir);
            var a = System.Text.Encoding.ASCII.GetBytes("abc");
            var b = new byte[50];
            n.PutBlob(a);
            n.PutBlob(b);
            Assert.Equal(53, n.CacheBytes());
            var have = n.HaveHashes();
            Assert.Contains(FileDigest.Sha256Hex(a), have);
            Assert.Contains(FileDigest.Sha256Hex(b), have);
            Assert.Equal(2, n.HaveHashes().Count);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void Assemble_builds_collision_safe_plan_and_refcounts_gc()
    {
        var dir = TmpDir();
        try
        {
            var n = new SyncStore(dir);
            var a = System.Text.Encoding.ASCII.GetBytes("abc");
            var b = new byte[20];
            var h1 = FileDigest.Sha256Hex(a);
            var h2 = FileDigest.Sha256Hex(b);
            var manifest = SampleManifest(h1, h2);
            // Missing blob -> Assemble refuses (fail closed).
            Assert.Null(n.Assemble(manifest, new[] { "Test Mod" }));
            n.PutBlob(a);
            n.PutBlob(b);
            var plan = n.Assemble(manifest, new[] { "Test Mod" });
            Assert.NotNull(plan);
            Assert.Equal("Test Mod (sync)", plan!.FolderName);
            Assert.Equal(2, plan.Files.Count);
            Assert.Equal(plan.Files[0].BlobPath, Path.Combine(dir, "sync", "store", h1));
            // A second assembly collides with the existing name -> numbered variant.
            var plan2 = n.Assemble(manifest, new[] { "Test Mod", "Test Mod (sync)" });
            Assert.Equal("Test Mod (sync) 2", plan2!.FolderName);
            // Names that are not valid folder parts fall back to a safe generic label.
            var weird = n.Assemble(manifest, Array.Empty<string>(), "a/b:c")!;
            Assert.Equal("Wardrobe sync mod (sync)", weird.FolderName);
            // Every manifest mod gets its own plan with distinct folders.
            var two = SampleManifest(h1, h2);
            two.Mods.Add(new TransferManifest.ModEntry
            {
                Name = "Test Mod", Author = "Someone", Version = "1.0",
                Files = { new TransferManifest.FileEntry { Hash = h1, Size = 3, GamePath = "chara/equipment/e0001/model/z.mdl" } },
            });
            var plans = n.AssembleAll(two, new[] { "Test Mod (sync)" })!;
            Assert.Equal(2, plans.Count);
            Assert.NotEqual(plans[0].FolderName, plans[1].FolderName);
            // Both plans reference the same blobs -> nothing reclaimable once registered.
            n.RegisterMod(plan.FolderName, "Test Mod", "", "", plan.BlobHashes);
            Assert.Empty(n.GcPlan().Reclaimable);
            Assert.Contains(h1, n.OnDiskHashes());
            Assert.Equal(new[] { h1, h2 }.OrderBy(x => x), n.OnDiskHashes().OrderBy(x => x));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void Gc_plan_keeps_referenced_blobs_and_sweep_removes_only_reclaimable()
    {
        var dir = TmpDir();
        try
        {
            var n = new SyncStore(dir);
            var a = System.Text.Encoding.ASCII.GetBytes("abc");
            var b = new byte[20];
            var h1 = FileDigest.Sha256Hex(a);
            var h2 = FileDigest.Sha256Hex(b);
            n.PutBlob(a);
            n.PutBlob(b);
            var plan = n.GcPlan(new[] { h1 });
            Assert.Equal(new[] { h2 }, plan.Reclaimable);
            Assert.Equal(20, plan.ReclaimableBytes);
            // Sweep is user-triggered: a second call reports nothing left.
            Assert.Equal(20, n.SweepGc(new[] { h1 }));
            Assert.Equal(new[] { h1 }, n.OnDiskHashes());
            Assert.Equal(0, n.SweepGc(new[] { h1 }));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void Synthetic_mod_files_are_meta_only_with_filereswap_redirects()
    {
        var dir = TmpDir();
        try
        {
            var n = new SyncStore(dir);
            var a = System.Text.Encoding.ASCII.GetBytes("abc");
            var b = new byte[20];
            var h1 = FileDigest.Sha256Hex(a);
            var h2 = FileDigest.Sha256Hex(b);
            n.PutBlob(a);
            n.PutBlob(b);
            var manifest = SampleManifest(h1, h2);
            var plan = n.Assemble(manifest, Array.Empty<string>())!;
            var staging = n.WriteSyntheticMod(plan, "peer@world");
            Assert.Equal(plan.StagingDir, staging);
            var meta = File.ReadAllText(Path.Combine(staging, "meta.json"));
            Assert.Contains("Test Mod", meta);
            var def = File.ReadAllText(Path.Combine(staging, "default_mod.json"));
            Assert.Contains("chara/equipment/e0001/model/a.mdl", def);
            Assert.Equal(new[] { "default.json", "default_mod.json", "meta.json" },
                Directory.GetFiles(staging).Select(Path.GetFileName).OrderBy(x => x, StringComparer.Ordinal).ToArray());
            n.RegisterMod(plan.FolderName, "Test Mod", "Someone", "1.0", plan.BlobHashes);
            Assert.Equal(2, n.ReferencedHashes().Count);
            Assert.Single(n.TrackedMods());
            n.UnregisterMod(plan.FolderName);
            Assert.Empty(n.ReferencedHashes());
            Assert.Equal(new[] { h1, h2 }.OrderBy(x => x), n.GcPlan().Reclaimable.OrderBy(x => x));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

}

public class TransferPillTests
{
    [Fact]
    public void Transfer_pills_by_state()
    {
        Assert.Empty(SyncPrompt.TransferPills(TransferState.State.Idle));
        Assert.Empty(SyncPrompt.TransferPills(TransferState.State.Verified));
        Assert.Equal(new[] { SyncPrompt.IdTxAccept, SyncPrompt.IdTxDecline },
            SyncPrompt.TransferPills(TransferState.State.OfferedIn).Select(p => p.Id));
        var outPill = SyncPrompt.TransferPills(TransferState.State.OfferedOut, 42).Single();
        Assert.Equal(SyncPrompt.IdTxCancel, outPill.Id);
        Assert.Equal("Lucarne offer 42s", outPill.Label);
        Assert.Equal("Lucarne offer", SyncPrompt.TransferPills(TransferState.State.OfferedOut).Single().Label);
        Assert.Equal(SyncPrompt.IdTxCancel, SyncPrompt.TransferPills(TransferState.State.Transferring).Single().Id);
        Assert.NotNull(SyncPrompt.TransferTooltip(SyncPrompt.IdTxAccept));
        Assert.Null(SyncPrompt.TransferTooltip("nope"));
    }
}

public class LocalModIndexTests : IDisposable
{
    private readonly string _cfg;
    private readonly string _root;

    public LocalModIndexTests()
    {
        _cfg = Path.Combine(Path.GetTempPath(), "wb-idx-cfg-" + Guid.NewGuid().ToString("n"));
        _root = Path.Combine(Path.GetTempPath(), "wb-idx-mods-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(_cfg);
        Directory.CreateDirectory(Path.Combine(_root, "Real Mod", "chara"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_cfg, true); } catch { }
        try { Directory.Delete(_root, true); } catch { }
    }

    private string WriteModFile(string rel, string content)
    {
        var p = Path.Combine(_root, "Real Mod", rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, content);
        return p;
    }

    [Fact]
    public void Scan_hashes_mod_files_once_and_persists()
    {
        var a = WriteModFile("chara/a.mdl", "alpha");
        var b = WriteModFile("chara/b.tex", "beta");
        // meta/config files are not indexed.
        File.WriteAllText(Path.Combine(_root, "Real Mod", "meta.json"), "{}");
        var idx = new LocalModIndex(_cfg);
        var cursor = 0;
        var hashed = idx.ScanBatch(_root, 1000, ref cursor, out var complete);
        Assert.Equal(2, hashed);
        Assert.True(complete);
        Assert.Equal(2, idx.Count);
        var ha = FileDigest.Sha256Hex(System.Text.Encoding.UTF8.GetBytes("alpha"));
        var hb = FileDigest.Sha256Hex(System.Text.Encoding.UTF8.GetBytes("beta"));
        Assert.Equal(a, idx.ResolveLive(ha));
        Assert.Equal(b, idx.ResolveLive(hb));
        Assert.True(idx.Save());
        // Reload: entries persist; a second scan re-hashes NOTHING (size+mtime unchanged).
        var idx2 = new LocalModIndex(_cfg);
        Assert.Equal(2, idx2.Count);
        var cursor2 = 0;
        var again = idx2.ScanBatch(_root, 1000, ref cursor2, out var complete2);
        Assert.Equal(0, again);
        Assert.True(complete2);
    }

    [Fact]
    public void Incremental_batch_caps_work_per_tick_and_rehashes_changed_files()
    {
        WriteModFile("chara/1.mdl", "one");
        WriteModFile("chara/2.mdl", "two");
        WriteModFile("chara/3.mdl", "three");
        var idx = new LocalModIndex(_cfg);
        var cursor = 0;
        var h1 = idx.ScanBatch(_root, 1, ref cursor, out var done1);
        Assert.Equal(1, h1);
        Assert.False(done1);
        var h2 = idx.ScanBatch(_root, 10, ref cursor, out var done2);
        Assert.Equal(2, h2);
        Assert.True(done2);
        Assert.Equal(3, idx.Count);
        // Change one file's content + mtime: exactly one re-hash on the next full scan.
        var p = Path.Combine(_root, "Real Mod", "chara/1.mdl");
        File.WriteAllText(p, "ONE-changed");
        File.SetLastWriteTimeUtc(p, DateTime.UtcNow.AddMinutes(5));
        var cursor2 = 0;
        var h3 = idx.ScanBatch(_root, 100, ref cursor2, out var done3);
        Assert.True(done3);
        Assert.Equal(1, h3);
        Assert.Equal(3, idx.Count);
        var newHash = FileDigest.Sha256Hex(System.Text.Encoding.UTF8.GetBytes("ONE-changed"));
        Assert.Equal(p, idx.ResolveLive(newHash));
        Assert.Null(idx.ResolveLive(FileDigest.Sha256Hex(System.Text.Encoding.UTF8.GetBytes("one"))));
    }

    [Fact]
    public void Deleted_file_is_pruned_when_scan_completes()
    {
        var p = WriteModFile("chara/gone.mdl", "gone");
        var idx = new LocalModIndex(_cfg);
        var cursor = 0;
        idx.ScanBatch(_root, 100, ref cursor, out _);
        var h = FileDigest.Sha256Hex(System.Text.Encoding.UTF8.GetBytes("gone"));
        Assert.Equal(p, idx.ResolveLive(h));
        File.Delete(p);
        cursor = 0;
        var h2 = idx.ScanBatch(_root, 100, ref cursor, out var complete);
        Assert.Equal(0, h2);
        Assert.True(complete);
        Assert.Null(idx.Resolve(h));
        Assert.Equal(0, idx.Count);
    }

    [Fact]
    public void Privacy_have_intersection_never_leaks_library_hashes()
    {
        var secretPath = WriteModFile("chara/secret.mdl", "library-only-secret");
        var offered = WriteModFile("chara/offered.mdl", "offered-file");
        var idx = new LocalModIndex(_cfg);
        var cursor = 0;
        idx.ScanBatch(_root, 1000, ref cursor, out _);
        var secretHash = FileDigest.Sha256Hex(System.Text.Encoding.UTF8.GetBytes("library-only-secret"));
        var offeredHash = FileDigest.Sha256Hex(System.Text.Encoding.UTF8.GetBytes("offered-file"));
        Assert.NotNull(idx.Resolve(secretHash));
        var cacheHash = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
        // The offer names ONLY offeredHash; the response must contain only it (plus cache hits
        // that are ALSO in the offer).
        var chunks = idx.IntersectForManifest(new[] { offeredHash, cacheHash }, new[] { cacheHash, secretHash });
        var prefixes = BlobStore.DecodeHavePrefixes(string.Join(",", chunks));
        Assert.True(BlobStore.HasCompact(prefixes, offeredHash));
        // The cache hash is in the offer and in the cache → included.
        Assert.True(BlobStore.HasCompact(prefixes, cacheHash));
        // The library-only hash is NOT in the offer → MUST NOT appear.
        Assert.False(BlobStore.HasCompact(prefixes, secretHash));
        Assert.Equal(2, prefixes.Count);
    }
}

public class LocalResolutionAndSelfHealTests : IDisposable
{
    private readonly string _cfg;
    private readonly string _root;
    private readonly string _modRoot;

    public LocalResolutionAndSelfHealTests()
    {
        _cfg = Path.Combine(Path.GetTempPath(), "wb-res-cfg-" + Guid.NewGuid().ToString("n"));
        _root = Path.Combine(Path.GetTempPath(), "wb-res-mods-" + Guid.NewGuid().ToString("n"));
        _modRoot = Path.Combine(_root, "Installed Mod");
        Directory.CreateDirectory(_cfg);
        Directory.CreateDirectory(_modRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_cfg, true); } catch { }
        try { Directory.Delete(_root, true); } catch { }
    }

    [Fact]
    public void Resolution_prefers_cache_then_local_file_and_references_in_place()
    {
        // One file already in the sync cache (cached), one only in an installed mod (local).
        var n = new SyncStore(_cfg);
        var cachedBytes = System.Text.Encoding.ASCII.GetBytes("cached-body");
        var hCached = FileDigest.Sha256Hex(cachedBytes);
        n.PutBlob(cachedBytes);
        var localText = "local-mod-body";
        var localPath = Path.Combine(_modRoot, "chara", "b.mdl");
        Directory.CreateDirectory(Path.GetDirectoryName(localPath)!);
        File.WriteAllText(localPath, localText);
        var hLocal = FileDigest.Sha256Hex(System.Text.Encoding.UTF8.GetBytes(localText));
        var idx = new LocalModIndex(_cfg);
        var cursor = 0;
        idx.ScanBatch(_root, 100, ref cursor, out _);
        Assert.Equal(localPath, idx.ResolveLive(hLocal));
        var manifest = new TransferManifest
        {
            Mods =
            {
                new TransferManifest.ModEntry
                {
                    Name = "Mixed", Author = "A", Version = "1",
                    Files =
                    {
                        new TransferManifest.FileEntry { Hash = hCached, Size = cachedBytes.Length, GamePath = "chara/a.mdl" },
                        new TransferManifest.FileEntry { Hash = hLocal, Size = localText.Length, GamePath = "chara/b.mdl" },
                    },
                },
            },
        };
        var plans = n.AssembleAll(manifest, Array.Empty<string>(), null, idx)!;
        Assert.NotNull(plans);
        var plan = plans[0];
        var a = plan.Files.Single(f => f.GamePath == "chara/a.mdl");
        var b = plan.Files.Single(f => f.GamePath == "chara/b.mdl");
        Assert.False(a.External);
        Assert.Equal(Path.Combine(_cfg, "sync", "store", hCached), a.BlobPath);
        Assert.True(b.External);
        // Referenced IN PLACE: the redirect points at the installed mod's own file, and NO
        // copy landed in the blob cache.
        Assert.Equal(localPath, b.BlobPath);
        Assert.Equal(new[] { hCached }, plan.BlobHashes);
        Assert.Equal(new[] { hLocal }, plan.ExternalHashes);
        Assert.False(File.Exists(Path.Combine(_cfg, "sync", "store", hLocal)));
        // The synthetic mod folder lists no copied game file either.
        var staging = n.WriteSyntheticMod(plan, "peer");
        var def = File.ReadAllText(Path.Combine(staging, "default_mod.json"));
        Assert.Contains(localPath.Replace("\\", "\\\\"), def.Replace("\\", "\\\\"));
        n.RegisterMod(plan.FolderName, plan.Name, plan.Author, plan.Version, plan.BlobHashes, plan.ExternalHashes);
        // External refs are FREE: GC sees the cached blob referenced and never counts the
        // external hash as a cache reference (it is not in the cache anyway).
        Assert.DoesNotContain(hLocal, n.OnDiskHashes());
        Assert.Contains(hCached, n.ReferencedHashes());
        Assert.DoesNotContain(hLocal, n.ReferencedHashes());
    }

    [Fact]
    public void Missing_blob_and_missing_local_fails_closed()
    {
        var n = new SyncStore(_cfg);
        var manifest = new TransferManifest
        {
            Mods =
            {
                new TransferManifest.ModEntry
                {
                    Name = "Gap", Files = { new TransferManifest.FileEntry { Hash = new string('a', 64), Size = 1, GamePath = "chara/x.mdl" } },
                },
            },
        };
        Assert.Null(n.AssembleAll(manifest, Array.Empty<string>(), null, new LocalModIndex(_cfg)));
    }

    [Fact]
    public void Self_heal_reports_dead_external_refs_and_cache_fallback_takes_over()
    {
        var n = new SyncStore(_cfg);
        var localPath = Path.Combine(_modRoot, "chara", "c.mdl");
        Directory.CreateDirectory(Path.GetDirectoryName(localPath)!);
        File.WriteAllText(localPath, "self-heal-body");
        var h = FileDigest.Sha256Hex(System.Text.Encoding.UTF8.GetBytes("self-heal-body"));
        var idx = new LocalModIndex(_cfg);
        var cursor = 0;
        idx.ScanBatch(_root, 100, ref cursor, out _);
        var manifest = new TransferManifest
        {
            Mods =
            {
                new TransferManifest.ModEntry
                {
                    Name = "Heal", Files = { new TransferManifest.FileEntry { Hash = h, Size = 14, GamePath = "chara/c.mdl" } },
                },
            },
        };
        var plan = n.AssembleAll(manifest, Array.Empty<string>(), null, idx)![0];
        Assert.True(plan.Files[0].External);
        n.RegisterMod(plan.FolderName, plan.Name, plan.Author, plan.Version, plan.BlobHashes, plan.ExternalHashes);
        Assert.Empty(n.SelfHeal(plan.FolderName, idx));
        // The user deletes their installed mod -> the external redirect is dead.
        File.Delete(localPath);
        Assert.Equal(new[] { h }, n.SelfHeal(plan.FolderName, idx));
        // The re-fetch (have-exchange) lands the blob in the cache -> resolution prefers the
        // cache now and the dead external is no longer needed.
        n.PutBlob(System.Text.Encoding.UTF8.GetBytes("self-heal-body"));
        Assert.Empty(n.SelfHeal(plan.FolderName, idx));
        var replan = n.AssembleAll(manifest, Array.Empty<string>(), null, idx)![0];
        Assert.False(replan.Files[0].External);
        Assert.Equal(Path.Combine(_cfg, "sync", "store", h), replan.Files[0].BlobPath);
    }
}
