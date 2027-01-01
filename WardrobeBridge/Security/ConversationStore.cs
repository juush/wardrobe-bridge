using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WardrobeBridge.Security;

/// <summary>One stored messenger line.</summary>
public sealed class ChatMessage
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("out")] public bool Outgoing { get; set; }
    [JsonPropertyName("body")] public string Body { get; set; } = "";
    [JsonPropertyName("at")] public DateTime AtUtc { get; set; } = DateTime.UtcNow;
    /// <summary>Local system note (e.g. "Tell could not be delivered") rather than a player line.</summary>
    [JsonPropertyName("sys")] public bool System { get; set; }
}

/// <summary>One conversation with a peer. Serialised as JSON, one file per peer.</summary>
public sealed class Conversation
{
    [JsonPropertyName("peer")] public string Peer { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("messages")] public List<ChatMessage> Messages { get; set; } = new();
    [JsonPropertyName("unread")] public int Unread { get; set; }
    /// <summary>True when the user closed the conversation from the list (the ✕): the history
    /// file is kept but the conversation stays OFF the list across restarts. A new incoming
    /// or outgoing message re-opens it (closed conversations wake on activity, like every
    /// chat app).</summary>
    [JsonPropertyName("closed")] public bool Closed { get; set; }
}

/// <summary>
/// Local JSON store for messenger history: one file per peer under the plugin config folder's
/// <c>messages</c> subdirectory. Filenames are a sanitised hash of the peer key so any name/world
/// string is safe on Windows and Linux. A conversation is trimmed to the newest
/// <see cref="MaxMessagesPerConversation"/> lines on save so files and memory stay bounded.
/// Pure: no Dalamud/game references.
/// </summary>
public sealed class ConversationStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = false,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>Newest messages kept per conversation.</summary>
    public int MaxMessagesPerConversation { get; init; } = 300;

    /// <summary>Largest file the store will read back (a corrupt/huge file is ignored).</summary>
    public int MaxFileBytes { get; init; } = 4 * 1024 * 1024;

    /// <summary>Directory holding the JSON files (null until configured).</summary>
    public string? Directory { get; private set; }

    public ConversationStore(string? directory = null)
    {
        Directory = directory;
    }

    /// <summary>Sets (and creates) the storage directory.</summary>
    public void Init(string directory)
    {
        Directory = directory;
        System.IO.Directory.CreateDirectory(directory);
    }

    /// <summary>
    /// A deterministic, filesystem-safe filename for a peer key ("Name@World"). The key is
    /// hashed (FNV-1a over UTF-8) to 16 hex chars, so no peer string can inject separators or
    /// traversal sequences into the path, and the name+world stays recoverable from the JSON
    /// inside rather than the filename.
    /// </summary>
    public static string FileNameFor(string peerKey)
    {
        if (peerKey is null)
            throw new ArgumentNullException(nameof(peerKey));
        var hash = Fnv1a64(Encoding.UTF8.GetBytes(peerKey.Trim().ToLowerInvariant()));
        return hash.ToString("x16") + ".json";
    }

    private static ulong Fnv1a64(byte[] data)
    {
        const ulong offset = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        var hash = offset;
        foreach (var b in data)
        {
            hash ^= b;
            hash *= prime;
        }
        return hash;
    }

    /// <summary>Path of the file a peer's history is stored in (or null when the store has no dir).</summary>
    public string? PathFor(string peerKey)
        => Directory is null ? null : Path.Combine(Directory, FileNameFor(peerKey));

    /// <summary>Loads a conversation, or null if none/is unreadable. Never throws.</summary>
    public Conversation? Load(string peerKey)
    {
        var path = PathFor(peerKey);
        if (path is null || !File.Exists(path))
            return null;
        try
        {
            var info = new FileInfo(path);
            if (info.Length > MaxFileBytes)
                return null;
            var json = File.ReadAllText(path);
            var conv = JsonSerializer.Deserialize<Conversation>(json, Options);
            if (conv is null)
                return null;
            conv.Messages ??= new List<ChatMessage>();
            if (string.IsNullOrEmpty(conv.Peer))
                conv.Peer = peerKey;
            return conv;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Trims a conversation to the newest <see cref="MaxMessagesPerConversation"/> lines.</summary>
    public void Trim(Conversation conv)
    {
        var max = Math.Max(1, MaxMessagesPerConversation);
        if (conv.Messages.Count > max)
            conv.Messages.RemoveRange(0, conv.Messages.Count - max);
    }

    /// <summary>Saves a conversation (trimmed). Returns false when no directory/unwritable. Never throws.</summary>
    public bool Save(Conversation conv)
    {
        var path = PathFor(conv.Peer);
        if (path is null)
            return false;
        try
        {
            Trim(conv);
            System.IO.Directory.CreateDirectory(Directory!);
            // Write to a temp file then move over the target so a crash mid-write can't leave a
            // half-written conversation behind.
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(conv, Options));
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Lists every conversation file's peer key (loaded from the file's "peer" field).</summary>
    public IEnumerable<Conversation> LoadAll()
    {
        if (Directory is null || !System.IO.Directory.Exists(Directory))
            yield break;
        foreach (var file in System.IO.Directory.GetFiles(Directory, "*.json"))
        {
            Conversation? conv = null;
            try
            {
                var info = new FileInfo(file);
                if (info.Length <= MaxFileBytes)
                    conv = JsonSerializer.Deserialize<Conversation>(File.ReadAllText(file), Options);
            }
            catch
            {
                // skip corrupt files, keep loading the rest
            }
            if (conv?.Peer is { Length: > 0 })
            {
                conv.Messages ??= new List<ChatMessage>();
                yield return conv;
            }
        }
    }

    /// <summary>Deletes a conversation's file. Returns true when removed.</summary>
    public bool Delete(string peerKey)
    {
        var path = PathFor(peerKey);
        if (path is null || !File.Exists(path))
            return false;
        try
        {
            File.Delete(path);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Adds a message, trimming if needed. Returns the conversation.</summary>
    public Conversation Append(Conversation? conv, string peerKey, ChatMessage message)
    {
        conv ??= new Conversation { Peer = peerKey, Name = peerKey };
        conv.Messages.Add(message);
        Trim(conv);
        return conv;
    }
}
