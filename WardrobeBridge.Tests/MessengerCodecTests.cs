using System.Text;
using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// Tests for the messenger's tell-channel wire format: marker codec, chunking and reassembly.
/// These drive the pure helpers directly so no Dalamud/game assembly is needed.
/// </summary>
public class MessengerCodecTests
{
    private static string ReassembleAll(IReadOnlyList<MessageCodec.Chunk> chunks)
    {
        var assembler = new ChunkAssembler();
        string? result = null;
        foreach (var c in chunks)
            result = assembler.Feed("Peer@World", c.Wire) ?? result;
        return result ?? string.Empty;
    }

    // ---- marker / shape -----------------------------------------------------------------

    [Fact]
    public void Marker_is_non_ascii_and_unlikely_in_normal_chat()
    {
        Assert.All(MessageCodec.Marker.Take(3), c => Assert.True(c > 127)); // the three symbols are non-ASCII
        Assert.False(MessageCodec.LooksEncoded("hello there"));
        Assert.False(MessageCodec.LooksEncoded(""));
        Assert.False(MessageCodec.LooksEncoded(null));
        Assert.True(MessageCodec.LooksEncoded(MessageCodec.Marker + "x"));
    }

    [Fact]
    public void Encode_emits_a_wire_line_starting_with_the_marker()
    {
        var chunks = MessageCodec.Encode("hello world");
        Assert.Single(chunks);
        Assert.StartsWith(MessageCodec.Marker, chunks[0].Wire);
        Assert.Equal(1, chunks[0].Seq);
        Assert.Equal(1, chunks[0].Total);
    }

    [Fact]
    public void Empty_or_whitespace_message_encodes_to_nothing()
    {
        Assert.Empty(MessageCodec.Encode(""));
        Assert.Empty(MessageCodec.Encode("   "));
        Assert.Empty(MessageCodec.Encode(null));
    }

    // ---- round-trip ---------------------------------------------------------------------

    [Theory]
    [InlineData("hello world")]
    [InlineData("Hi!\nSecond line")]
    [InlineData("unicode: héllo wörld 日本語")]
    [InlineData("emoji: 😄🎉👍 family: 👨‍👩‍👧‍👦")]
    [InlineData("marker lookalike: ‹│•WG1│abc│1│1│rAAAA")]
    public void Single_message_round_trips(string text)
    {
        var chunks = MessageCodec.Encode(text);
        Assert.NotEmpty(chunks);
        Assert.Equal(text, ReassembleAll(chunks));
    }

    [Fact]
    public void Message_round_trips_through_TryDecodeWhole_when_single_chunk()
    {
        var chunks = MessageCodec.Encode("quick one");
        Assert.Single(chunks);
        var decoded = MessageCodec.TryDecodeWhole(chunks[0].Wire);
        Assert.NotNull(decoded);
        Assert.Equal("quick one", decoded!.Text);
        Assert.Equal(chunks[0].Id, decoded.Id);
    }

    [Fact]
    public void Long_message_chunks_and_reassembles()
    {
        // Incompressible-ish long text (varying words + unicode) forces multiple chunks.
        var text = NoisyText(260);
        var chunks = MessageCodec.Encode(text);
        Assert.True(chunks.Count > 1, $"expected multiple chunks, got {chunks.Count}");
        Assert.All(chunks, c => Assert.Equal(chunks.Count, c.Total));
        Assert.All(chunks, c => Assert.Equal(chunks[0].Id, c.Id));
        Assert.Equal(text, ReassembleAll(chunks));
    }

    [Fact]
    public void Mixed_text_chunks_and_reassembles()
    {
        var text = string.Concat(Enumerable.Repeat("The quick brown fox jumps over the lazy dog. 😄 ", 12));
        var chunks = MessageCodec.Encode(text);
        Assert.NotEmpty(chunks);
        Assert.Equal(text, ReassembleAll(chunks));
    }

    [Fact]
    public void Highly_repetitive_text_deflates_and_still_round_trips()
    {
        // 900 chars: under the MaxMessageChars cap, but raw base64 would need ~10 chunks (and
        // 1000+ chars would exceed MaxChunks); deflate compresses it to a small handful.
        var text = string.Concat(Enumerable.Repeat("la la la la la la ", 45));
        var chunks = MessageCodec.Encode(text);
        Assert.NotEmpty(chunks);
        Assert.True(chunks.Count <= 5, $"expected <=5 chunks, got {chunks.Count}");
        Assert.Equal(text, ReassembleAll(chunks));
    }

    [Fact]
    public void Every_chunk_stays_within_the_chat_length_budget()
    {
        var text = string.Concat(Enumerable.Repeat("some fairly long words here to force chunking ", 30));
        var chunks = MessageCodec.Encode(text);
        Assert.NotEmpty(chunks);
        Assert.All(chunks, c => Assert.True(c.Wire.Length <= MessageCodec.MaxChunkChars,
            $"chunk wire length {c.Wire.Length} exceeds cap {MessageCodec.MaxChunkChars}"));
    }

    [Fact]
    public void MaxMessageChars_is_capped()
    {
        var text = new string('x', MessageCodec.MaxMessageChars + 500);
        var chunks = MessageCodec.Encode(text);
        // The cap may itself be too big to fit in MaxChunks when incompressible: then nothing.
        if (chunks.Count > 0) // chunks exist only if the whole capped text fit
        {
            var decoded = ReassembleAll(chunks);
            Assert.True(decoded.Length <= MessageCodec.MaxMessageChars);
        }
        // A message shorter than the cap always fits.
        Assert.NotEmpty(MessageCodec.Encode(new string('y', MessageCodec.MaxMessageChars / 2)));
    }

    [Fact]
    public void Message_needing_more_than_MaxChunks_is_rejected()
    {
        // ~1000 random unicode chars won't compress; at our chunk budget this must exceed MaxChunks.
        var sb = new StringBuilder();
        var rng = new Random(1234);
        for (var i = 0; i < 1000; i++)
            sb.Append((char)rng.Next(0x4E00, 0x9FFF));
        var chunks = MessageCodec.Encode(sb.ToString());
        Assert.Empty(chunks);
    }

    // ---- reassembly tolerance -----------------------------------------------------------

    /// <summary>A pseudo-random (incompressible) long string that reliably needs several chunks.</summary>
    private static string NoisyText(int chars, int seed = 99)
    {
        var rng = new Random(seed);
        var sb = new StringBuilder();
        for (var i = 0; i < chars; i++)
            sb.Append((char)rng.Next(0x4E00, 0x9FFF));
        return sb.ToString();
    }

    [Fact]
    public void Out_of_order_chunks_reassemble()
    {
        var text = NoisyText(260);
        var chunks = MessageCodec.Encode(text);
        Assert.True(chunks.Count >= 3, $"chars={chunks.Count}");
        var reversed = chunks.AsEnumerable().Reverse().ToList();
        Assert.Equal(text, ReassembleAll(reversed));
    }

    [Fact]
    public void Duplicate_chunks_are_ignored()
    {
        var text = NoisyText(260, 7);
        var chunks = MessageCodec.Encode(text);
        Assert.True(chunks.Count >= 2);
        var assembler = new ChunkAssembler();
        // Feed the first chunk twice, then the rest.
        Assert.Null(assembler.Feed("Peer@World", chunks[0].Wire));
        Assert.Null(assembler.Feed("Peer@World", chunks[0].Wire));
        string? result = null;
        foreach (var c in chunks.Skip(1))
            result = assembler.Feed("Peer@World", c.Wire) ?? result;
        Assert.Equal(text, result);
    }

    [Fact]
    public void Missing_chunk_keeps_message_pending_and_returns_null()
    {
        var text = NoisyText(260, 11);
        var chunks = MessageCodec.Encode(text);
        Assert.True(chunks.Count >= 2);
        var assembler = new ChunkAssembler();
        foreach (var c in chunks.Skip(1)) // drop the first
            Assert.Null(assembler.Feed("Peer@World", c.Wire));
        Assert.True(assembler.PendingCount >= 1);
    }

    [Fact]
    public void Chunks_for_two_peers_do_not_collide()
    {
        var text = NoisyText(260, 13);
        var chunks = MessageCodec.Encode(text);
        Assert.True(chunks.Count >= 2);
        var assembler = new ChunkAssembler();
        // Split the chunks between two different peer keys.
        var half = chunks.Count / 2;
        foreach (var c in chunks.Take(half))
            Assert.Null(assembler.Feed("Alice@World", c.Wire));
        foreach (var c in chunks.Skip(half))
            Assert.Null(assembler.Feed("Bob@World", c.Wire));
        // No message completed because each peer only got part of the same message.
        Assert.True(assembler.PendingCount >= 2);
    }

    [Fact]
    public void Stale_partials_are_pruned_after_timeout()
    {
        var chunks = MessageCodec.Encode(NoisyText(260, 17));
        Assert.True(chunks.Count >= 2);
        var assembler = new ChunkAssembler { Timeout = TimeSpan.FromMilliseconds(1) };
        assembler.Feed("Peer@World", chunks[0].Wire);
        Thread.Sleep(20);
        assembler.Prune();
        Assert.Equal(0, assembler.PendingCount);
    }

    // ---- ordinary tells must not decode ------------------------------------------------

    [Theory]
    [InlineData("hello")]
    [InlineData("/tell Someone hi")]
    [InlineData("‹‹‹ not the marker")]
    [InlineData("‹│•WG1")] // marker only
    [InlineData("‹│•WG1│bad id│1│1│rAAAA")]
    [InlineData("‹│•WG1│abc│9│2│rAAAA")] // seq > total
    [InlineData("‹│•WG1│abc│1│0│rAAAA")] // total 0
    [InlineData("‹│•WG1│abc│1│1│")] // empty payload
    [InlineData("‹│•WG1│abc│1│1│not*valid*base64")]
    [InlineData("‹│•WG1│abc│1│1│r!!!notbase64")]
    public void Non_packet_tells_do_not_decode(string wire)
    {
        Assert.False(MessageCodec.TryDecodeChunk(wire, out _));
        Assert.Null(MessageCodec.TryDecodeWhole(wire));
        Assert.Null(new ChunkAssembler().Feed("Peer@World", wire));
    }

    [Fact]
    public void Corrupt_payload_fails_gracefully_not_throws()
    {
        // An unknown encoding tag inside a structurally valid chunk must not decode to text.
        var bad = MessageCodec.Marker + "│abcd1234│1│1│zAAA"; // 'z' is not a tag (tags are A/Q)
        Assert.True(MessageCodec.TryDecodeChunk(bad, out _)); // structurally valid, so it's caught as a packet
        Assert.Null(MessageCodec.TryDecodeWhole(bad)); // ...but the payload refuses to decode
    }

    [Fact]
    public void Chunk_id_only_permits_alphanumerics()
    {
        var chunks = MessageCodec.Encode("id check");
        Assert.Matches("^[a-z0-9]{8}$", chunks[0].Id);
    }

    // ---- conversation store -------------------------------------------------------------

    private static string TempDir()
    {
        var d = Path.Combine(Path.GetTempPath(), "wb-messenger-tests-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(d);
        return d;
    }

    [Fact]
    public void File_name_is_safe_for_any_peer_key()
    {
        foreach (var peer in new[] { "Y'shtola@Carbuncle", "../../etc/passwd", "a/b\\c", "name with spaces", "日本語@World" })
        {
            var name = ConversationStore.FileNameFor(peer);
            Assert.Matches("^[0-9a-f]{16}\\.json$", name);
            Assert.DoesNotContain("/", name);
            Assert.DoesNotContain("\\", name);
            Assert.DoesNotContain("..", name);
        }
    }

    [Fact]
    public void File_name_is_deterministic_and_case_insensitive()
    {
        var a = ConversationStore.FileNameFor("Y'shtola@Carbuncle");
        var b = ConversationStore.FileNameFor("Y'shtola@Carbuncle");
        var c = ConversationStore.FileNameFor("y'shtola@carbuncle");
        Assert.Equal(a, b);
        Assert.Equal(a, c);
        Assert.NotEqual(a, ConversationStore.FileNameFor("Y'shtola@Ramuh"));
    }

    [Fact]
    public void Conversation_saves_and_loads()
    {
        var dir = TempDir();
        var store = new ConversationStore(dir);
        var conv = new Conversation { Peer = "Y'shtola@Carbuncle", Name = "Y'shtola" };
        conv.Messages.Add(new ChatMessage { Id = "m1", Outgoing = false, Body = "hello", AtUtc = DateTime.UtcNow });
        conv.Messages.Add(new ChatMessage { Id = "m2", Outgoing = true, Body = "hi back", AtUtc = DateTime.UtcNow });
        Assert.True(store.Save(conv));

        var loaded = store.Load("Y'shtola@Carbuncle");
        Assert.NotNull(loaded);
        Assert.Equal("Y'shtola", loaded!.Name);
        Assert.Equal(2, loaded.Messages.Count);
        Assert.Equal("hello", loaded.Messages[0].Body);
        Assert.False(loaded.Messages[0].Outgoing);
        Assert.Equal("hi back", loaded.Messages[1].Body);
        Assert.True(loaded.Messages[1].Outgoing);
    }

    [Fact]
    public void Conversation_load_returns_null_for_missing_or_corrupt_file()
    {
        var dir = TempDir();
        var store = new ConversationStore(dir);
        Assert.Null(store.Load("Nobody@World"));
        File.WriteAllText(store.PathFor("Broken@World")!, "{ not json");
        Assert.Null(store.Load("Broken@World"));
    }

    [Fact]
    public void Conversation_is_trimmed_to_max_messages_on_save()
    {
        var dir = TempDir();
        var store = new ConversationStore(dir) { MaxMessagesPerConversation = 5 };
        var conv = new Conversation { Peer = "Trim@World", Name = "Trim" };
        for (var i = 0; i < 12; i++)
            conv.Messages.Add(new ChatMessage { Id = i.ToString(), Body = "msg " + i, AtUtc = DateTime.UtcNow });
        Assert.True(store.Save(conv));
        var loaded = store.Load("Trim@World")!;
        Assert.Equal(5, loaded.Messages.Count);
        // Newest kept: messages 7..11.
        Assert.Equal("msg 7", loaded.Messages[0].Body);
        Assert.Equal("msg 11", loaded.Messages[^1].Body);
    }

    [Fact]
    public void Load_all_returns_every_saved_conversation()
    {
        var dir = TempDir();
        var store = new ConversationStore(dir);
        foreach (var peer in new[] { "A@World", "B@World", "C@World" })
        {
            var conv = new Conversation { Peer = peer, Name = peer.Split('@')[0] };
            conv.Messages.Add(new ChatMessage { Id = "x", Body = "from " + peer, AtUtc = DateTime.UtcNow });
            Assert.True(store.Save(conv));
        }
        var all = store.LoadAll().ToList();
        Assert.Equal(3, all.Count);
        Assert.Contains(all, c => c.Peer == "B@World");
    }

    [Fact]
    public void Append_adds_and_returns_the_conversation()
    {
        var store = new ConversationStore();
        var conv = store.Append(null, "Peer@World", new ChatMessage { Id = "1", Body = "one" });
        Assert.Single(conv.Messages);
        conv = store.Append(conv, "Peer@World", new ChatMessage { Id = "2", Body = "two" });
        Assert.Equal(2, conv.Messages.Count);
        Assert.Equal("Peer@World", conv.Peer);
    }

    [Fact]
    public void Delete_removes_the_conversation_file()
    {
        var dir = TempDir();
        var store = new ConversationStore(dir);
        var conv = new Conversation { Peer = "Gone@World", Name = "Gone" };
        store.Save(conv);
        Assert.True(store.Delete("Gone@World"));
        Assert.False(store.Delete("Gone@World"));
        Assert.Null(store.Load("Gone@World"));
    }

    [Fact]
    public void Oversized_file_is_not_read()
    {
        var dir = TempDir();
        var store = new ConversationStore(dir) { MaxFileBytes = 32 };
        var conv = new Conversation { Peer = "Big@World", Name = "Big" };
        conv.Messages.Add(new ChatMessage { Id = "1", Body = new string('x', 200) });
        Assert.True(store.Save(conv));
        Assert.Null(store.Load("Big@World"));
    }
}

// ---- case-insensitive conversation identity ---------------------------------------------

public class MessengerCaseForkTests
{
    [Fact]
    public void Store_filename_is_case_insensitive_so_disk_never_forks_a_conversation()
    {
        // Regression guard for the duplicate "Coy Fae" rows: the in-memory dictionary was
        // ordinal and a lowercased sync key forked a second conversation. Disk was ALWAYS
        // case-insensitive (FNV over the lowercased key) — this pins that property, and the
        // in-memory fix (OrdinalIgnoreCase dictionary in MessengerService, an UI file that
        // cannot link here) is verified by the plugin build.
        Assert.Equal(ConversationStore.FileNameFor("Coy Fae@Coeurl"),
                     ConversationStore.FileNameFor("coy fae@coeurl"));
        Assert.Equal(ConversationStore.FileNameFor("MIXED@World"),
                     ConversationStore.FileNameFor("mixed@world"));
        // Different peers still map to different files.
        Assert.NotEqual(ConversationStore.FileNameFor("Coy Fae@Coeurl"),
                        ConversationStore.FileNameFor("Coy Fae@Gilgamesh"));
    }

    [Fact]
    public void History_saved_under_one_casing_loads_under_another()
    {
        var d = Path.Combine(Path.GetTempPath(), "wb-msgcasefork-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(d);
            var store = new ConversationStore(d);
            var conv = new Conversation { Peer = "Coy Fae@Coeurl", Name = "Coy Fae" };
            conv.Messages.Add(new ChatMessage { Id = "1", Body = "kept?" });
            store.Save(conv);

            var reloaded = store.Load("COY FAE@COEURL");
            Assert.NotNull(reloaded);
            Assert.Single(reloaded!.Messages);
            Assert.Equal("kept?", reloaded.Messages[0].Body);
        }
        finally { Directory.Delete(d, true); }
    }
}

// ---- closed conversations persist across restarts ---------------------------------------

public class ClosedConversationPersistenceTests
{
    private static string Dir()
    {
        var d = Path.Combine(Path.GetTempPath(), "wb-closedconv-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return d;
    }

    [Fact]
    public void Closed_flag_round_trips_through_the_store()
    {
        var d = Dir();
        try
        {
            var store = new ConversationStore(d);
            var conv = new Conversation { Peer = "Coy Fae@Coeurl", Name = "Coy Fae", Closed = true };
            conv.Messages.Add(new ChatMessage { Id = "1", Body = "history kept" });
            store.Save(conv);

            var reloaded = store.Load("Coy Fae@Coeurl");
            Assert.NotNull(reloaded);
            Assert.True(reloaded!.Closed);
            Assert.Single(reloaded.Messages);
        }
        finally { Directory.Delete(d, true); }
    }

    [Fact]
    public void Unclosed_files_load_unchanged_and_missing_field_defaults_to_open()
    {
        var d = Dir();
        try
        {
            var store = new ConversationStore(d);
            var conv = new Conversation { Peer = "Open@World", Name = "Open" };
            store.Save(conv);
            // The serializer emits closed:false for open conversations (default binding);
            // the important property is the LOAD: a missing field on older files must parse
            // as open. Prove it by stripping the field entirely and reloading from raw JSON.
            var path = Path.Combine(d, ConversationStore.FileNameFor("Open@World"));
            var json = File.ReadAllText(path).Replace("\"closed\":false,", "");
            File.WriteAllText(path, json);
            Assert.False(store.Load("Open@World")!.Closed);
        }
        finally { Directory.Delete(d, true); }
    }
}
