using Dalamud.Game.Text;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.System.String;
using FFXIVClientStructs.FFXIV.Client.UI;
using System.Linq;
using WardrobeBridge.Security;

namespace WardrobeBridge.Ui;

/// <summary>
/// The tablet messenger's in-game side. Hooks the game's chat messages, routes the marker-encoded
/// tells into conversations, stores history locally (JSON per peer under the plugin config
/// directory) and sends messages by submitting a "/tell Name@World text" chat-box entry.
///
/// Sending goes through the game's UI module (UIModule.ProcessChatBoxEntry): the same call the
/// game's chat box makes when the player presses Enter, and the same thing ECommons'
/// Chat.SendMessage does. (ICommandManager.ProcessCommand only queues into the chat-log
/// processor and never actually sends.) One entry is dispatched at a time, paced, so a
/// multi-chunk message doesn't trip the game's tell throttle.
/// </summary>
internal sealed class MessengerService
{
    private readonly IPluginLog _log;
    /// <summary>The Settings "Messaging" switch (live read, no restart): false gates off the chat
    /// hook, the outbox, Send, and AddMessage's inbound recording. Default true so a service built
    /// without the connection (tests) keeps its old behaviour.</summary>
    private readonly Func<bool> _messagingEnabled;
    private readonly ConversationStore _store;
    private readonly ChunkAssembler _assembler = new();
    private readonly Dictionary<string, Conversation> _conversations = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();
    private readonly object _saveGate = new();

    /// <summary>Outgoing wire chunks waiting to be typed into the chat box, in order.</summary>
    private readonly Queue<(string Peer, string Wire)> _outbox = new();

    /// <summary>Sync-handshake inbox: pair rows + consent transitions, persisted under the
    /// plugin config dir. Inbound sync envelopes dispatch here; local UI decisions enter
    /// through <see cref="SendEnvelope"/> after <see cref="SyncInbox.LocalAction"/>.</summary>
    private readonly SyncInbox _sync;

    /// <summary>The sync-pair inbox (UI binds request/approve/block controls to it).</summary>
    public SyncInbox Sync => _sync;

    /// <summary>Per-peer P2P mod-transfer machines (control plane: sync.tx.* envelopes).</summary>
    private readonly Dictionary<string, TransferState> _transfers = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _txGate = new();

    /// <summary>Game friend list (online flags for the mod-send gate). Read-only game proxy
    /// wrapper; the pure cache policy lives in <see cref="FriendListService"/>.</summary>
    private readonly FriendListService _friends = new();

    /// <summary>Sender-side file index of the mod currently offered per peer (the app's
    /// /sync/modfile route resolves hashes through it).</summary>
    private readonly ModSendStore _modSend = new();

    /// <summary>Penumbra's mod root on disk (live read). The mod-send flow receives a Penumbra
    /// mod directory NAME and must resolve it under this root before the exporter can walk
    /// the folder; null → the name can't be resolved ("mod folder not found").</summary>
    private Func<string?>? _modRoot;

    /// <summary>Receiver-side queue of accepted mod offers awaiting the app's data plane
    /// (GET /sync/pending); also the sender's per-tx key/manifest ledger the app reads to
    /// stream an accepted outgoing offer.</summary>
    private readonly ModSendQueue _modSendQueue = new();

    /// <summary>The mod-send pending queue (the HttpBridge /sync/pending routes read it).</summary>
    public ModSendQueue ModSendQueue => _modSendQueue;

    /// <summary>The incoming offer's review-card summary for a peer (the header's Accept pill
    /// opens the card with this; null when there is no pending incoming offer). The transfer
    /// id ties the card to the current offer.</summary>
    public TransferCardModel.Offer? TransferOfferOf(string peer)
    {
        lock (_txGate)
        {
            if (!_transfers.TryGetValue(peer, out var tx) || tx.Current != TransferState.State.OfferedIn)
                return null;
            if (!_offerInfo.TryGetValue(peer, out var info))
                return null;
            return new TransferCardModel.Offer(peer, tx.TransferId ?? "", info.Mod, info.Author, info.Files, info.Bytes);
        }
    }

    /// <summary>Live receiver storage cap (from Configuration.SyncStorageCapBytes): the
    /// accepted-row snapshot records it so the app shows the same number the card showed and
    /// never silently raises it.</summary>
    private Func<long>? _capBytes;
    public void SetTransferCapProvider(Func<long> capBytes) => _capBytes = capBytes;

    /// <summary>Penumbra's mod root on disk for the mod-send exporter (resolves the Penumbra
    /// mod directory name the UI hands over to its absolute folder).</summary>
    public void SetModRootProvider(Func<string?> modRoot) => _modRoot = modRoot;

    /// <summary>Per-peer offer details from the last offer either direction: the key, the
    /// summary and the mod name/author the offer envelope carried. Kept for the accepted
    /// transfer's data plane: the receiver's accepted row needs the key + channel; the sender's
    /// outgoing row needs the key + manifest to stream once the peer accepts. In memory only.</summary>
    private sealed class OfferInfo
    {
        public string KeyHex = "";
        public string Channel = "";
        public string Mod = "";
        public string Author = "";
        public int Files;
        public long Bytes;
        public bool Incoming;
    }
    private readonly Dictionary<string, OfferInfo> _offerInfo = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The current transfer state for a peer (Idle when none).</summary>
    public TransferState.State TransferStateOf(string peer)
    {
        lock (_txGate)
            return _transfers.TryGetValue(peer, out var t) ? t.Current : TransferState.State.Idle;
    }

    /// <summary>Seconds until the peer's current offer/stall times out (countdown pill).</summary>
    public int? TransferSecondsLeft(string peer)
    {
        lock (_txGate)
            return _transfers.TryGetValue(peer, out var t) ? t.SecondsLeft : null;
    }

    /// <summary>Bearer of the peer's current transfer (null while Idle).</summary>
    public string? TransferIdOf(string peer)
    {
        lock (_txGate)
            return _transfers.TryGetValue(peer, out var t) ? t.TransferId : null;
    }

    /// <summary>True when the peer is the SENDER of the active transfer.</summary>
    public bool TransferIsSender(string peer)
    {
        lock (_txGate)
            return _transfers.TryGetValue(peer, out var t) && t.IsSender;
    }

    /// <summary>Raised whenever a transfer's state changes (the Messages screen refreshes).</summary>
    public event Action<string>? TransferChanged;

    private TransferState TxFor(string peer)
    {
        if (!_transfers.TryGetValue(peer, out var t))
        {
            t = new TransferState();
            _transfers[peer] = t;
        }
        return t;
    }

    /// <summary>Send a transfer reply envelope (accept/decline/cancel/done) for a tx id and
    /// note it as a system line for the sender. Returns false when the peer is not paired.</summary>
    private bool SendTxReply(string peer, string name, string kind, string txId, string? note)
    {
        var env = TransferEnvelopes.BuildReply(kind, txId);
        if (env is null)
            return false;
        var ok = SendEnvelopeQuiet(peer, env);
        if (ok && note is not null)
            AddMessage(peer, name, outgoing: false, body: note, system: true);
        return ok;
    }

    /// <summary>Quiet envelope send: like <see cref="SendEnvelope"/> but no generic SyncNote.</summary>
    private bool SendEnvelopeQuiet(string peer, string envelope)
    {
        if (!_messagingEnabled() || Plugin.Objects.LocalPlayer is null)
            return false;
        var chunks = MessageCodec.Encode(envelope);
        if (chunks.Count == 0)
            return false;
        lock (_gate)
            foreach (var c in chunks)
                _outbox.Enqueue((peer, c.Wire));
        return true;
    }

    /// <summary>Why the local gates refuse a mod offer right now, for the log (the
    /// user-facing line stays a plain "refused").</summary>
    private string ProposeCoreReason(string peer, int mods, int files, long bytes)
    {
        if (_sync.StateOf(peer) != SyncPairs.PairState.Paired)
            return $"pair state is {_sync.StateOf(peer)}, not Paired";
        if (_sync.BlocksFor(peer).HasFlag(SyncPairs.Blocked.ModData))
            return "peer has ModData blocked";
        lock (_txGate)
        {
            var tx = TxFor(peer);
            var probe = tx.Propose(Guid.NewGuid().ToString("n")[..16]);
            if (probe.Reply != TransferState.Reply.SendOffer)
            {
                var left = tx.CooldownRemaining;
                var fsm = $"FSM refused from {probe.State}"
                    + (left > TimeSpan.Zero ? $" (cooldown {Math.Ceiling(left.TotalSeconds)}s left)" : "");
                tx.Reset();
                return fsm;
            }
            tx.Reset();
        }
        if (!_messagingEnabled())
            return "messaging is disabled";
        if (Plugin.Objects.LocalPlayer is null)
            return "local player is null (not logged in / login race)";
        var chunkCount = MessageCodec.Encode(TransferEnvelopes.BuildOffer(
            Guid.NewGuid().ToString("n")[..16], TransferCrypto.GenerateKeyHex(),
            TransferEnvelopes.ChannelPrefix + "probe", mods, files, bytes) ?? string.Empty).Count;
        return chunkCount == 0 ? $"envelope does not fit the wire budget ({mods} mod(s), {files} file(s), {bytes} B)" : "envelope send produced no error (retry)";
    }

    /// <summary>Why a quiet envelope send would fail right now, for the log.</summary>
    private string SendBlockReason()
    {
        if (!_messagingEnabled()) return "messaging is disabled";
        if (Plugin.Objects.LocalPlayer is null) return "local player is null (not logged in / login race)";
        return "unknown (messaging enabled, player present)";
    }

    /// <summary>Local user proposes a mod transfer to a paired peer (the sender side of the
    /// control plane). The manifest summary + per-transfer key + relay channel travel in the
    /// sync.tx.offer envelope; the app data plane (relay) streams the files once accepted.</summary>
    public bool ProposeTransfer(string peer, int mods, int files, long bytes)
        => ProposeCore(peer, mods, files, bytes, null, null);

    /// <summary>Local user proposes sending ONE mod to a friend (the "Send a mod to a friend"
    /// flow). Gates, in order: the peer must be a paired, unblocked peer (the same rules as
    /// <see cref="ProposeTransfer"/>), the peer must be ONLINE in the game friend list (a
    /// transfer offer is a live handshake: an offline friend times the 60 s offer timer out and
    /// the sender is left staring at a dead pill), the mod folder must export to a valid 1-mod
    /// manifest (validated caps fail closed at the sender), and the transfer FSM must accept
    /// the offer (Idle, off the re-offer cooldown, one offer per peer). The offer envelope
    /// carries the mod name + author alongside the summary; the exported file index is kept in
    /// <see cref="ModSend"/> so the app's sender route can read the bytes by hash.</summary>
    public bool ProposeModTransfer(string peer, string modDir, string? fallbackName, out string? reject)
    {
        reject = null;
        if (_sync.StateOf(peer) != SyncPairs.PairState.Paired)
        {
            reject = "not paired";
            return false;
        }
        if (_sync.BlocksFor(peer).HasFlag(SyncPairs.Blocked.ModData))
        {
            reject = "blocked";
            return false;
        }
        if (!IsFriendOnline(peer))
        {
            reject = "offline";
            return false;
        }
        // The caller hands us the Penumbra mod directory NAME (the GetModList key, e.g.
        // "Halcyon Top" — relative to the mod root), not an absolute folder path: every other
        // disk read resolves it under Penumbra's mod root (ModMeta.Get, HandleAddMod, CopyMod).
        // Passing the bare name to the exporter made Directory.Exists() check the plugin's
        // working directory and fail with "mod folder not found".
        var resolvedDir = ModFolderExporter.ResolveModDir(_modRoot?.Invoke(), modDir);
        if (resolvedDir is null)
        {
            reject = "mod folder not found";
            return false;
        }
        var exported = ModFolderExporter.Export(resolvedDir, fallbackName, out var exportError);
        if (exported is null)
        {
            reject = exportError ?? "could not export mod";
            return false;
        }
        var folderName = Path.GetFileName(resolvedDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var entry = new ModSendStore.Entry
        {
            Peer = peer,
            FolderName = folderName,
            Name = exported.Name,
            Author = exported.Author,
            Files = exported.Files.Count,
            Bytes = exported.Bytes,
            PathByHash = exported.Files.ToDictionary(f => f.Hash, f => f.FullPath, StringComparer.OrdinalIgnoreCase),
            GamePaths = exported.Files.ToDictionary(f => f.Hash, f => f.GamePath, StringComparer.OrdinalIgnoreCase),
        };
        if (!ProposeCore(peer, exported.Manifest.Mods.Count, exported.Files.Count, exported.Bytes, exported.Name, exported.Author, entry))
        {
            _log.Info("Atelier: mod offer refused locally: " + ProposeCoreReason(peer, exported.Manifest.Mods.Count, exported.Files.Count, exported.Bytes));
            reject = TransferStateOf(peer) == TransferState.State.Idle ? TransferCooldownReason(peer) ?? "refused" : "busy";
            return false;
        }
        return true;
    }

    /// <summary>Per-peer sender file index for the mod-send flow (the app's /sync/modfile
    /// route resolves hashes through it).</summary>
    public ModSendStore ModSend => _modSend;

    /// <summary>True when the peer key ('name@world') is ONLINE in the game friend list. The
    /// friend list is a live game read through <see cref="FriendListService"/>; a refresh is
    /// forced when the peer is not found in the cached list (the friend may have logged on
    /// since the last read). Peers whose list entry is unknown (not a game friend, or the
    /// list could not be read) are NOT considered online.</summary>
    private bool IsFriendOnline(string peer)
    {
        var key = (peer ?? "").Trim().ToLowerInvariant();
        if (key.Length == 0) return false;
        var friends = _friends.Get();
        var hit = friends.FirstOrDefault(f => string.Equals(f.Key, key, StringComparison.OrdinalIgnoreCase));
        if (hit is null)
            hit = _friends.Refresh().FirstOrDefault(f => string.Equals(f.Key, key, StringComparison.OrdinalIgnoreCase));
        return hit?.Online == true;
    }

    /// <summary>Why a proposal was refused for friendliness (cooldown remaining), or null.</summary>
    private string? TransferCooldownReason(string peer)
    {
        lock (_txGate)
        {
            if (!_transfers.TryGetValue(peer, out var tx)) return null;
            var left = tx.CooldownRemaining;
            return left > TimeSpan.Zero ? $"cooldown {(int)Math.Ceiling(left.TotalSeconds)}s" : null;
        }
    }

    /// <summary>Shared proposal core: the pair gate, the FSM proposal (Idle + one offer per
    /// peer + re-offer cooldown), the offer envelope build (summary plus optional mod name and
    /// author) and the send. When the send fails the FSM is reset.</summary>
    private bool ProposeCore(string peer, int mods, int files, long bytes, string? modName, string? author,
        ModSendStore.Entry? modEntry = null)
    {
        if (_sync.StateOf(peer) != SyncPairs.PairState.Paired)
            return false;
        if (_sync.BlocksFor(peer).HasFlag(SyncPairs.Blocked.ModData))
            return false;
        lock (_txGate)
        {
            var tx = TxFor(peer);
            var id = Guid.NewGuid().ToString("n")[..16];
            var o = tx.Propose(id);
            if (o.Reply != TransferState.Reply.SendOffer)
                return false;
            var keyHex = TransferCrypto.GenerateKeyHex();
            // Compact-first: the array+blob shape squeezes the offer into the codec's one-line
            // budget (the legacy object shape overflowed it for real mods — see the measured
            // budget in TransferEnvelopes.BuildOfferCompact). Legacy stays as the fallback for
            // inputs the compact shape refuses.
            var env = TransferEnvelopes.BuildOfferCompact(id, keyHex, mods, files, bytes, modName, author)
                ?? TransferEnvelopes.BuildOffer(id, keyHex, TransferEnvelopes.ChannelPrefix + id, mods, files, bytes, modName, author);
            if (env is null)
            {
                _log.Info("Atelier: mod offer too large to send (the offer summary does not fit the tell wire budget)");
                tx.Reset();
                return false;
            }
            _offerInfo[peer] = new OfferInfo
            {
                KeyHex = keyHex,
                Channel = TransferEnvelopes.ChannelPrefix + id,
                Mod = modName ?? "",
                Author = author ?? "",
                Files = files,
                Bytes = bytes,
                Incoming = false,
            };
            if (modEntry is not null)
                _modSend.Put(new ModSendStore.Entry
                {
                    Peer = modEntry.Peer,
                    TxId = id,
                    FolderName = modEntry.FolderName,
                    Name = modEntry.Name,
                    Author = modEntry.Author,
                    Files = modEntry.Files,
                    Bytes = modEntry.Bytes,
                    PathByHash = modEntry.PathByHash,
                    GamePaths = modEntry.GamePaths,
                });
            TransferChanged?.Invoke(peer);
            var sent = SendEnvelopeQuiet(peer, env);
            if (!sent)
            {
                _log.Info("Atelier: mod offer send failed: " + SendBlockReason());
                tx.Reset();
                if (modEntry is not null)
                    _modSend.Remove(peer);
                return false;
            }
            AddMessage(peer, null, outgoing: false, body: modName is null ? "you offered a Lucarne transfer" : $"you offered {ModFolderExporter.DisplayLine(modName, author ?? "")}", system: true);
            return true;
        }
    }

    /// <summary>Local user accepts an incoming transfer offer (the receiver side): replies
    /// sync.tx.accept; the app data plane then joins the relay channel named in the offer.</summary>
    public bool AcceptTransfer(string peer)
    {
        lock (_txGate)
        {
            var tx = TxFor(peer);
            if (tx.Current != TransferState.State.OfferedIn)
                return false;
            var id = tx.TransferId!;
            var o = tx.Accept(local: true);
            if (o.Reply != TransferState.Reply.SendAccept)
                return false;
            if (_offerInfo.TryGetValue(peer, out var info) && info.Channel == TransferEnvelopes.ChannelPrefix + id)
            {
                _modSendQueue.Put(new ModSendQueue.Row
                {
                    Tx = id,
                    Peer = peer,
                    Mod = info.Mod,
                    Author = info.Author,
                    Files = info.Files,
                    Bytes = info.Bytes,
                    CapBytes = _capBytes is not null ? _capBytes() : 0,
                    KeyHex = info.KeyHex,
                    Channel = info.Channel,
                    Incoming = true,
                });
            }
            TransferChanged?.Invoke(peer);
            return SendTxReply(peer, "", SyncEnvelope.KindTxAccept, id, "you accepted the Lucarne transfer");
        }
    }

    /// <summary>Local user declines an incoming transfer offer.</summary>
    public bool DeclineTransfer(string peer)
    {
        lock (_txGate)
        {
            var tx = TxFor(peer);
            if (tx.Current != TransferState.State.OfferedIn)
                return false;
            var id = tx.TransferId!;
            var o = tx.LocalDecline();
            if (o.Reply != TransferState.Reply.SendDecline)
                return false;
            _modSend.Remove(peer);
            _offerInfo.Remove(peer);
            TransferChanged?.Invoke(peer);
            return SendTxReply(peer, "", SyncEnvelope.KindTxDecline, id, "you declined the Lucarne transfer");
        }
    }

    /// <summary>Either side cancels the current transfer (also used when the pair is revoked).</summary>
    public bool CancelTransfer(string peer, bool local = true)
    {
        lock (_txGate)
        {
            var tx = TxFor(peer);
            if (tx.Current == TransferState.State.Idle)
                return false;
            var id = tx.TransferId ?? "";
            var o = tx.Cancel(local);
            _modSend.Remove(peer);
            _offerInfo.Remove(peer);
            _modSendQueue.RemovePeer(peer);
            TransferChanged?.Invoke(peer);
            return o.Reply == TransferState.Reply.SendCancel && TransferEnvelopes.IsValidTransferId(id)
                && SendTxReply(peer, "", SyncEnvelope.KindTxCancel, id, "Lucarne transfer cancelled");
        }
    }

    /// <summary>Dismiss a terminal transfer result back to Idle.</summary>
    public void AcknowledgeTransfer(string peer)
    {
        lock (_txGate)
        {
            if (_transfers.TryGetValue(peer, out var tx) && tx.IsTerminal)
            {
                tx.Acknowledge();
                _modSend.Remove(peer);
                _offerInfo.Remove(peer);
                _modSendQueue.RemovePeer(peer);
                TransferChanged?.Invoke(peer);
            }
        }
    }

    /// <summary>Human system line for a transfer state transition.</summary>
    private static string? TxNote(TransferState.State s, string? name)
    {
        var who = string.IsNullOrWhiteSpace(name) ? "they" : name;
        return s switch
        {
            TransferState.State.OfferedIn => "offered a Lucarne transfer (answer it in the Whisper header)",
            TransferState.State.Accepted => "accepted the Lucarne transfer",
            TransferState.State.Transferring => "Lucarne transfer started",
            TransferState.State.Verified => "Lucarne transfer finished",
            TransferState.State.Cancelled => "Lucarne transfer cancelled",
            TransferState.State.Failed => "Lucarne transfer failed",
            _ => null,
        };
    }

    /// <summary>Handles a sync.tx.* envelope arrived from the peer. Mirrors the pair machine:
    /// only PAIRED peers may propose; a peer with Blocked.ModData is refused silently (no
    /// reply, no state). Every transition that moves state lands a system line.</summary>
    private void HandleTransferEnvelope(string peer, string name, string kind, string? data)
    {
        var paired = _sync.StateOf(peer) == SyncPairs.PairState.Paired;
        lock (_txGate)
        {
            var tx = TxFor(peer);
            string? txId = null;
            TransferEnvelopes.OfferPayload? offer = null;
            if (kind == SyncEnvelope.KindTxOffer)
            {
                offer = TransferEnvelopes.ParseOffer(data);
                if (offer is null) return;
                txId = offer.Tx;
            }
            else
            {
                txId = TransferEnvelopes.ParseReplyTx(data);
                if (txId is null) return;
            }

            // Only a live pair may transfer; a blocked ModData peer's offer is refused (their
            // side times out / sees the lack of accept; no reply keeps the block silent).
            if (!paired)
                return;
            if (tx.Current == TransferState.State.Idle && _sync.BlocksFor(peer).HasFlag(SyncPairs.Blocked.ModData))
                return;

            var before = tx.Current;
            switch (kind)
            {
                case SyncEnvelope.KindTxOffer:
                    if (tx.Current != TransferState.State.Idle)
                        return; // one active offer per peer
                    var ro = tx.ReceiveOffer(txId!);
                    if (ro.State != before)
                    {
                        _offerInfo[peer] = new OfferInfo
                        {
                            KeyHex = offer!.Key,
                            Channel = offer.Channel,
                            Mod = offer.Mod,
                            Author = offer.Author,
                            Files = offer.Files,
                            Bytes = offer.Bytes,
                            Incoming = true,
                        };
                        AddMessage(peer, name, outgoing: false, body: TxNote(ro.State, name)!, system: true);
                    }
                    break;
                case SyncEnvelope.KindTxAccept:
                    if (tx.TransferId != txId) return;
                    var ao = tx.Accept(local: false);
                    if (ao.State != before)
                    {
                        // Our offer was accepted: the sender's app driver can now stream. The
                        // queue row carries the key + channel; the manifest comes from the
                        // ModSendStore index (the app builds it from GET /sync/modfile/sender).
                        if (_offerInfo.TryGetValue(peer, out var outInfo) && outInfo.Channel == TransferEnvelopes.ChannelPrefix + txId)
                        {
                            _modSendQueue.Put(new ModSendQueue.Row
                            {
                                Tx = txId,
                                Peer = peer,
                                Mod = outInfo.Mod,
                                Author = outInfo.Author,
                                Files = outInfo.Files,
                                Bytes = outInfo.Bytes,
                                KeyHex = outInfo.KeyHex,
                                Channel = outInfo.Channel,
                                Folder = _modSend.ForPeer(peer)?.FolderName ?? "",
                                Incoming = false,
                            });
                        }
                        AddMessage(peer, name, outgoing: false, body: "accepted the Lucarne transfer", system: true);
                    }
                    break;
                case SyncEnvelope.KindTxDecline:
                    if (tx.TransferId != txId) return;
                    var dox = tx.Decline();
                    if (dox.State != before)
                    {
                        _modSend.Remove(peer);
                        AddMessage(peer, name, outgoing: false, body: "declined the Lucarne transfer", system: true);
                    }
                    break;
                case SyncEnvelope.KindTxCancel:
                    if (tx.TransferId != txId) return;
                    var co = tx.Cancel(local: false);
                    if (co.State != before)
                    {
                        _modSend.Remove(peer);
                        AddMessage(peer, name, outgoing: false, body: "cancelled the Lucarne transfer", system: true);
                    }
                    break;
                case SyncEnvelope.KindTxDone:
                    if (tx.TransferId != txId) return;
                    var fo = tx.Complete(local: false);
                    if (fo.State != before)
                        AddMessage(peer, name, outgoing: false, body: "Lucarne transfer finished", system: true);
                    break;
                default:
                    return;
            }
            TransferChanged?.Invoke(peer);
        }
    }

    // ── live mirror (the flagship Lucarne mode) ────────────────────────────────────────────

    /// <summary>Per-peer sender debounce machines: each mirrored peer has its own quiet-period
    /// state machine (the hash it last SENT to that peer). In memory only — a restart resets it,
    /// the first new capture re-sends the worn state (harmless: the receiver drops an unchanged
    /// doc hash). Guarded by <see cref="_mirrorGate"/>.</summary>
    private readonly Dictionary<string, LiveMirror.CaptureDebounce> _mirrorDebounce = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _mirrorGate = new();

    /// <summary>Last worn-state hash we observed (sender side); null = unknown. The capture
    /// tick compares it against the freshly captured hack so a state that did not change does
    /// not restart the quiet period on every tick.</summary>
    private string? _lastObservedMirrorHash;
    private DateTime _lastMirrorCaptureAt = DateTime.MinValue;

    /// <summary>True when the pair's mirror is live (paired, not blocked, both sides enabled,
    /// key present). The sender captures and ships a generation; the receiver auto-applies.</summary>
    public bool MirrorActive(string peer) => _sync.MirrorActive(peer);

    /// <summary>True when this side's mirror toggle is on for the pair (checked mirror row).</summary>
    public bool MirrorEnabledByUs(string peer)
    {
        var s = _sync.MirrorSessionOf(peer);
        return s is not null && s.LocalEnabled && s.State != LiveMirror.MirrorState.Off;
    }

    /// <summary>The local user's live-mirror toggle (the sync menu row). Returns true when the
    /// toggle changed something; the invite/off envelope is sent via the encoded tell path and
    /// a system line records the local action.</summary>
    public bool ToggleMirror(string peer)
    {
        var enabling = !MirrorEnabledByUs(peer);
        var env = _sync.SetMirrorEnabled(peer, enabling);
        if (enabling)
        {
            if (env is not null)
                SendEnvelopeQuiet(peer, env);
            AddMessage(peer, null, outgoing: false, body: "you enabled the live mirror", system: true);
            return env is not null;
        }
        if (env is not null)
            SendEnvelopeQuiet(peer, env);
        AddMessage(peer, null, outgoing: false, body: "you disabled the live mirror", system: true);
        ForgetMirror(peer);
        return true;
    }

    /// <summary>An inbound sync.live.on / sync.live.off arrived. Runs the session transition,
    /// sends any reply (the invitee's ack), and lands an honest system line for every state
    /// change. Silent for stale/duplicate signals (the inbox decides).</summary>
    private void HandleMirrorEnvelope(string peer, string name, string kind, string? data)
    {
        if (kind == SyncEnvelope.KindLiveOn)
        {
            var invite = LiveMirror.ParseOn(data);
            if (invite is null) return;
            var before = _sync.MirrorSessionOf(peer)?.State ?? LiveMirror.MirrorState.Off;
            var reply = _sync.OnMirrorInvite(peer, invite);
            if (reply is not null)
                SendEnvelopeQuiet(peer, reply);
            var after = _sync.MirrorSessionOf(peer)?.State ?? LiveMirror.MirrorState.Off;
            if (after == before) return;
            switch (after)
            {
                case LiveMirror.MirrorState.Active:
                    AddMessage(peer, name, outgoing: false, body: "live mirror enabled", system: true);
                    break;
                case LiveMirror.MirrorState.InvitedByPeer:
                    AddMessage(peer, name, outgoing: false, body: "invited you to a live mirror (toggle it in the sync menu)", system: true);
                    break;
            }
            return;
        }
        // sync.live.off: disable or decline. Only a state change lands a line.
        var wasBefore = _sync.MirrorSessionOf(peer)?.State ?? LiveMirror.MirrorState.Off;
        _sync.OnMirrorOff(peer, LiveMirror.ParseOff(data));
        var now = _sync.MirrorSessionOf(peer)?.State ?? LiveMirror.MirrorState.Off;
        if (now == wasBefore) return;
        AddMessage(peer, name, outgoing: false, body: "live mirror disabled", system: true);
        ForgetMirror(peer);
    }

    /// <summary>Drop the per-peer sender state (mirror off / paused / revoked). Public: the
    /// Messages screen calls it when the user unpairs.</summary>
    public void ForgetMirrorFor(string peer) => ForgetMirror(peer);

    /// <summary>Drop the per-peer sender state (mirror off / paused / revoked).</summary>
    private void ForgetMirror(string peer)
    {
        lock (_mirrorGate)
            _mirrorDebounce.Remove(peer);
    }

    /// <summary>
    /// One framework-tick capture step for the live mirror (sender side). Called by the tick
    /// loop when any pair's mirror is active: captures the worn state once (bounded cadence),
    /// hashes it, and asks each mirrored peer's debounce machine whether a generation is due.
    /// Nothing is captured while no mirror is live. The IPC reads are awaited off the tick
    /// thread (the caller fire-and-forgets the returned task).
    /// </summary>
    private async Task TickMirrorCaptureAsync(Glamourer glamourer, CustomizePlus? customize, SimpleHeels? heels, JobTracker jobTracker)
    {
        // Cheap gate first: no active mirror → no capture at all.
        var active = _sync.Peers
            .Where(p => (SyncPairs.PairState)p.State == SyncPairs.PairState.Paired && MirrorActive(p.Key))
            .Select(p => p.Key)
            .ToList();
        if (active.Count == 0) return;

        var now = DateTime.UtcNow;
        if ((now - _lastMirrorCaptureAt).TotalMilliseconds < 1000) return;
        _lastMirrorCaptureAt = now;

        var (gAvailable, _, _, state) = await glamourer.CurrentStateAsync().ConfigureAwait(false);
        if (state is null) return;
        System.Text.Json.JsonElement? customizeEl = null;
        string? heelsJson = null;
        try
        {
            if (customize is not null)
            {
                var (_, _, profile) = await customize.CurrentProfileAsync().ConfigureAwait(false);
                if (profile is not null)
                {
                    var flat = OutfitExtras.FlattenCustomize(profile.Value);
                    if (flat is not null && !OutfitExtras.IsEmptyCustomize(flat)) customizeEl = flat;
                }
            }
            if (heels is not null)
                (_, _, heelsJson) = await heels.CaptureAsync().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _log.Warning(e, "Atelier: live mirror capture failed");
        }
        string? job = null;
        try
        {
            var jobId = jobTracker.CurrentJobId;
            if (jobId.HasValue) job = Jobs.Abbreviation(jobId.Value);
        }
        catch { /* job is informational in the hash; a failure just drops it */ }
        var design = System.Text.Json.JsonDocument.Parse(state.ToString(Newtonsoft.Json.Formatting.None)).RootElement.Clone();
        var hash = LiveMirror.HashOf(LiveCapture.ToLite(design, customizeEl, heelsJson, job));

        // Observe the hash against every mirrored peer's debounce machine (a no-op for a peer
        // whose machine already saw this hash; the quiet period decides when a generation ships).
        var due = new List<string>();
        lock (_mirrorGate)
        {
            if (hash != _lastObservedMirrorHash)
                _lastObservedMirrorHash = hash;
            foreach (var peer in active)
            {
                if (!_mirrorDebounce.TryGetValue(peer, out var machine))
                {
                    machine = new LiveMirror.CaptureDebounce();
                    _mirrorDebounce[peer] = machine;
                }
                if (machine.Observe(hash) is not null)
                    due.Add(peer);
            }
        }
        foreach (var peer in due)
        {
            // The capture document is what the app sender streams; it is stamped with a fresh
            // generation in its `name` (LiveCapture.GenTag) for the receiver's ordering.
            var handler = MirrorGenerationReady;
            if (handler is null)
            {
                // No app sender attached (app closed): the peer never gets this generation.
                // Allow the same hash to be captured again later instead of swallowing it.
                lock (_mirrorGate)
                    if (_mirrorDebounce.TryGetValue(peer, out var m)) m.ForgetSent();
                continue;
            }
            var gen = _sync.NextMirrorGen(peer);
            handler(peer, gen, state.ToString(Newtonsoft.Json.Formatting.None), customizeEl?.GetRawText(), heelsJson, job);
        }
    }

    /// <summary>Raised by the capture tick when a generation is due for a mirrored peer: (peer,
    /// generation hex, design JSON, customize JSON?, heels JSON?, job). The app's live-mirror
    /// sender (which holds the relay channel) turns this into a `live` message.</summary>
    public event Action<string, string, string, string?, string?, string?>? MirrorGenerationReady;

    /// <summary>The game-facing services the live-mirror capture tick reads (Glamourer state,
    /// Customize+ profile, SimpleHeels subset, current job). Null in tests without the game;
    /// wired from Plugin after construction.</summary>
    public (Glamourer Glamourer, CustomizePlus? Customize, SimpleHeels? Heels, JobTracker Jobs)? MirrorCapture { get; set; }

    /// <summary>Framework tick hook for transfer timeouts: expires overdue offers/stalls,
    /// tells the peer via sync.tx.cancel and lands a "failed" system line.</summary>
    private void TickTransfers()
    {
        List<(string Peer, TransferState.Outcome Outcome)>? expired = null;
        lock (_txGate)
        {
            foreach (var (peer, tx) in _transfers)
            {
                if (tx.Current is TransferState.State.Idle or TransferState.State.Verified
                    or TransferState.State.Failed or TransferState.State.Cancelled)
                    continue;
                var o = tx.Tick();
                if (o.State == TransferState.State.Failed && o.PreviousState != TransferState.State.Failed)
                    (expired ??= new()).Add((peer, o));
            }
        }
        if (expired is null) return;
        foreach (var (peer, o) in expired)
        {
            TransferChanged?.Invoke(peer);
            var id = TransferIdOf(peer);
            if (o.Reply == TransferState.Reply.SendCancel && id is not null)
                SendTxReply(peer, "", SyncEnvelope.KindTxCancel, id, "Lucarne transfer failed (timed out)");
            else
                AddMessage(peer, null, outgoing: false, body: "Lucarne transfer failed (timed out)", system: true);
        }
    }

    /// <summary>Seconds until a pending outgoing sync request expires (null when not waiting).
    /// Drives the header's "Requested Ns" countdown pill.</summary>
    public int? SyncRequestSecondsLeft(string peer) => _sync.SecondsLeft(peer);

    /// <summary>Earliest time the next command may be sent (pacing for the game's tell throttle).</summary>
    private DateTime _nextSendAllowed = DateTime.MinValue;

    /// <summary>The peer whose chat is open in the tablet, or null. Inbound messages from any
    /// other peer bump the unread count.</summary>
    public string? ActivePeer { get; set; }

    /// <summary>Set by the tablet: returns true when the given peer's chat is actually on screen
    /// (tablet open, not minimized, Messages screen showing, that conversation selected). When
    /// false for an inbound message, a new-message popup is raised.</summary>
    public Func<string, bool>? IsPeerVisible { get; set; }

    /// <summary>Raised when a new inbound message lands (for the status-bar popup).</summary>
    public event Action<Conversation, ChatMessage>? Inbound;

    /// <summary>Raised when conversations change, so the screen can refresh ordering.</summary>
    public event Action? Changed;

    public MessengerService(IPluginLog log, Func<bool>? messagingEnabled = null)
    {
        _log = log;
        _messagingEnabled = messagingEnabled ?? (() => true);
        var root = Path.Combine(Plugin.PluginInterface.ConfigDirectory.FullName, "messages");
        _store = new ConversationStore(root);
        try { _store.Init(root); } catch (Exception e) { _log.Warning(e, "Atelier: could not create messaging directory"); }
        _sync = new SyncInbox(Path.Combine(Plugin.PluginInterface.ConfigDirectory.FullName, "sync"));
        LoadAllIntoMemory();

        Plugin.ChatGui.ChatMessage += OnChatMessage;
        Plugin.Framework.Update += OnFrameworkUpdate;
    }

    private void LoadAllIntoMemory()
    {
        foreach (var conv in _store.LoadAll())
        {
            if (string.IsNullOrEmpty(conv.Peer)) continue;
            // Closed conversations (user ✕'d them) stay on disk but OFF the list — persisting
            // through restarts. They re-open when a message arrives (AddMessage).
            if (conv.Closed)
                continue;
            conv.Unread = 0; // unread is a per-session concept (nobody wants yesterday's badge on login)
            _conversations[conv.Peer] = conv;
        }
    }

    public IEnumerable<Conversation> Conversations
    {
        get
        {
            lock (_gate)
                return _conversations.Values
                    .OrderByDescending(c => c.Messages.Count == 0 ? DateTime.MinValue : c.Messages[^1].AtUtc)
                    .ToList();
        }
    }

    public int TotalUnread
    {
        get
        {
            lock (_gate) return _conversations.Values.Sum(c => c.Unread);
        }
    }

    public Conversation? Get(string peer)
    {
        lock (_gate)
            return _conversations.TryGetValue(peer, out var c) ? c : null;
    }

    /// <summary>Removes a conversation from the in-memory list (the list's ✕ slide-out).
    /// The history file is KEPT and marked closed, so the conversation stays hidden across
    /// plugin restarts — but a new message to/from the peer re-opens it (closed conversations
    /// wake on activity). False when the peer had no conversation in memory.</summary>
    public bool Remove(string peer)
    {
        lock (_gate)
        {
            if (!_conversations.Remove(peer, out var conv))
                return false;
            conv.Closed = true;
            lock (_saveGate)
                _store.Save(conv);
            Changed?.Invoke();
            return true;
        }
    }

    /// <summary>Gets or creates the conversation for a peer key ("Name@World"). Remembers a
    /// previously CLOSED conversation: before creating a fresh one, a persisted history file on
    /// disk is reloaded (closing a chat in the list hides it without erasing it — the history
    /// comes straight back when the user opens the chat again). Reopening also CLEARS the
    /// closed flag and saves it, so the chat is back on the list without waiting for a message.</summary>
    public Conversation GetOrCreate(string peer, string? displayName = null)
    {
        lock (_gate)
        {
            if (_conversations.TryGetValue(peer, out var existing))
            {
                if (!string.IsNullOrWhiteSpace(displayName))
                    existing.Name = displayName!;
                return existing;
            }
            var conv = _store.Load(peer);
            if (conv is not null)
            {
                if (!string.IsNullOrWhiteSpace(displayName))
                    conv.Name = displayName!;
                else if (string.IsNullOrWhiteSpace(conv.Name))
                    conv.Name = NameOnly(peer);
                // Deliberately reopening a closed chat from the picker brings it back to the
                // list — the user chose it, so it should not stay hidden waiting for activity.
                if (conv.Closed)
                {
                    conv.Closed = false;
                    lock (_saveGate)
                        _store.Save(conv);
                }
                _conversations[peer] = conv;
                return conv;
            }
            conv = new Conversation { Peer = peer, Name = displayName ?? NameOnly(peer) };
            _conversations[peer] = conv;
            return conv;
        }
    }

    /// <summary>Short one-line preview for a notification (first 60 chars, newlines flattened).</summary>
    public static string TruncatePreview(string? body)
    {
        var t = (body ?? string.Empty).Replace('\n', ' ').Replace('\r', ' ').Trim();
        return t.Length <= 60 ? t : t[..60] + "…";
    }

    public static string NameOnly(string peer)
    {
        var at = peer.IndexOf('@');
        return at > 0 ? peer[..at] : peer;
    }

    /// <summary>Marks everything in a conversation read (called when it's opened).</summary>
    public void MarkRead(string peer)
    {
        lock (_gate)
            if (_conversations.TryGetValue(peer, out var conv))
                conv.Unread = 0;
    }

    /// <summary>Appends a line to a conversation, persists it, and signals the UI/popup.</summary>
    public ChatMessage AddMessage(string peer, string? displayName, bool outgoing, string body, bool system = false)
    {
        ChatMessage message;
        // The chat hook and the outbox both gate on the switch above, but a direct caller (the
        // screen's composer, or a send that raced the toggle) must not slip through either:
        // while messaging is disabled nothing gets recorded or persisted.
        if (!_messagingEnabled())
        {
            return new ChatMessage
            {
                Id = string.Empty,
                Outgoing = outgoing,
                Body = body,
                AtUtc = DateTime.UtcNow,
                System = system,
            };
        }
        Conversation conv;
        lock (_gate)
        {
            conv = GetOrCreate(peer, displayName);
            // A message to/from a closed conversation re-opens it: the ✕ hides the chat, it
            // does not mute the peer.
            if (conv.Closed)
            {
                conv.Closed = false;
                lock (_saveGate)
                    _store.Save(conv);
            }
            message = new ChatMessage
            {
                Id = Guid.NewGuid().ToString("n")[..12],
                Outgoing = outgoing,
                Body = body,
                AtUtc = DateTime.UtcNow,
                System = system,
            };
            conv.Messages.Add(message);
            _store.Trim(conv);
            if (!outgoing && !system
                && !string.Equals(ActivePeer, peer, StringComparison.OrdinalIgnoreCase)
                && IsPeerVisible?.Invoke(peer) != true)
                conv.Unread++;
        }
        lock (_saveGate)
            _store.Save(conv);
        Changed?.Invoke();
        if (!outgoing && !system)
        {
            Inbound?.Invoke(conv, message);
            // DMs deliberately do NOT raise status-bar notifications (user request): a message
            // shows as an unread badge in the Messages app only, never as a notification chip.
        }
        return message;
    }

    /// <summary>
    /// Queues ONE outgoing message for a peer as a single /tell on the next framework tick. The
    /// text is emoji-substituted and capped/trimmed to the one-line tell budget (a message is
    /// never split into several tells). Returns false when nothing is left to send (empty or
    /// whitespace) or when not logged in.
    /// </summary>
    public bool Send(string peer, string? displayName, string text)
    {
        if (!_messagingEnabled())
            return false;
        if (Plugin.Objects.LocalPlayer is null)
            return false;
        // Plain text (default): the text travels verbatim as the tell body, so a player without
        // the plugin reads "T-T" as "T-T" — no marker, no base64 (user request).
        var glyphs = EmojiCatalog.Substitute(text);

        // Encoding is TODO (user-pinned backlog): when BOTH sides run the plugin, wire-encoding
        // messages would be worth restoring — it obfuscates the content from other chat readers
        // (security) and carries emoji/length beyond one plain tell. The sync handshake IS the
        // capability probe: both sides speak envelopes once paired, but chat stays plain.
        var chunks = PlainChunks(glyphs);
        if (chunks.Count == 0)
            return false;
        lock (_gate)
        {
            foreach (var c in chunks)
                _outbox.Enqueue((peer, c));
        }
        AddMessage(peer, displayName, outgoing: true, body: glyphs);
        return true;
    }

    /// <summary>
    /// Sends ONE sync envelope to a peer over the ENCODED tell path (marker chunks): the
    /// counterpart of plain <see cref="Send"/> for structured Wardrobe-to-Wardrobe signals.
    /// Envelopes never appear in the conversation transcript — they are protocol, not chat —
    /// but <see cref="SyncNote"/> records what the user did as a system line so the SENDER has
    /// feedback too. False when messaging is off, the player is not logged in, or the
    /// envelope does not fit the codec's budget (it must; SyncEnvelope caps it far below).
    /// </summary>
    public bool SendEnvelope(string peer, string envelope)
    {
        if (!_messagingEnabled())
            return false;
        if (Plugin.Objects.LocalPlayer is null)
            return false;
        var chunks = MessageCodec.Encode(envelope);
        if (chunks.Count == 0)
            return false;
        lock (_gate)
        {
            foreach (var c in chunks)
                _outbox.Enqueue((peer, c.Wire));
        }
        SyncNote(peer, envelope);
        return true;
    }

    /// <summary>Sender-side feedback: a system line noting the sync signal WE just sent (the
    /// recipient sees their own line from <see cref="HandleSyncEnvelope"/>). Kept terse and
    /// action-shaped ("you asked X to sync") rather than protocol-shaped.</summary>
    private void SyncNote(string peer, string envelope)
    {
        if (!SyncEnvelope.TryParse(envelope, out var kind, out _))
            return;
        var note = kind switch
        {
            SyncEnvelope.KindSyncRequest => "you asked them to sync",
            SyncEnvelope.KindSyncApprove => "you approved the sync",
            SyncEnvelope.KindSyncDeny => "you declined the sync request",
            SyncEnvelope.KindSyncCancel => "you revoked the sync pair",
            SyncEnvelope.KindLiveOn => null, // the mirror toggle lands its own "you enabled/disabled" line
            SyncEnvelope.KindLiveOff => null,
            _ => null,
        };
        if (note is not null)
            AddMessage(peer, null, outgoing: false, body: note, system: true);
    }

    /// <summary>
    /// Turns a plain-text message into its single tell line. Multi-message support is gone, so
    /// this never splits: the text is capped at <see cref="MessageCodec.MaxMessageChars"/>, new
    /// lines collapse to spaces, and anything beyond the one-line tell budget is cut. Returns an
    /// empty list for empty/whitespace-only text (nothing to send). The tell budget is the
    /// game's ~180-char line minus the "/tell Name@World " prefix; request the send in
    /// <see cref="Send"/> — a message that does not fit comes back empty there rather than
    /// being split.
    /// </summary>
    private static IReadOnlyList<string> PlainChunks(string text)
    {
        var t = text.Trim();
        if (t.Length == 0)
            return Array.Empty<string>();
        if (t.Length > MessageCodec.MaxMessageChars)
            t = t[..MessageCodec.MaxMessageChars];
        // Tell budget: /tell "Name@World " eats some of the game's ~180-char line, so keep the
        // body comfortably under it.
        const int maxBody = 150;
        var single = t.Replace("\n", " ").Replace("\r", " ").Trim();
        if (single.Length > maxBody)
            single = single[..maxBody].TrimEnd();
        return single.Length == 0 ? Array.Empty<string>() : new[] { single };
    }

    /// <summary>Frees the messenger (plugin unload): unhooks events and flushes history.</summary>
    public void Dispose()
    {
        Plugin.ChatGui.ChatMessage -= OnChatMessage;
        Plugin.Framework.Update -= OnFrameworkUpdate;
        foreach (var conv in _conversations.Values)
            _store.Save(conv);
    }

    // ---- inbound: chat hook -------------------------------------------------------------

    /// <summary>
    /// Every game chat message passes here. Tells are inspected: marker-encoded ones become
    /// messenger items, ordinary ones become plain conversation lines (the fallback a player
    /// without the plugin uses). Non-tells are ignored.
    /// </summary>
    private void OnChatMessage(Dalamud.Game.Chat.IHandleableChatMessage cm)
    {
        try
        {
            if (!_messagingEnabled())
                return;
            if (cm.LogKind != XivChatType.TellIncoming && cm.LogKind != XivChatType.TellOutgoing)
                return;
            var outgoing = cm.LogKind == XivChatType.TellOutgoing;
            // The sender payload is a PlayerPayload for tells (name + world). Fall back to the
            // text sender when a message carries none.
            var payload = cm.Sender.Payloads.OfType<PlayerPayload>().FirstOrDefault();
            string peer;
            string name;
            if (payload is not null)
            {
                name = payload.PlayerName;
                var world = payload.World.Value.Name.ToString();
                peer = string.IsNullOrEmpty(world) ? name : $"{name}@{world}";
            }
            else
            {
                name = cm.Sender.TextValue;
                peer = name;
            }
            if (string.IsNullOrWhiteSpace(peer))
                return;

            var text = cm.Message.TextValue;
            if (string.IsNullOrEmpty(text))
                return;

            // Our own tells come back as TellOutgoing echoes. Encoded chunks (legacy send path):
            // the outgoing line is already in the conversation, so skip it. Plain tells: the
            // local AddMessage at send time already recorded the exact text, so an outgoing
            // plain echo that matches the conversation's latest outgoing body is skipped too.
            if (outgoing && MessageCodec.LooksEncoded(text))
                return;
            if (outgoing && IsRecentOutgoingEcho(peer, text))
                return;

            if (MessageCodec.LooksEncoded(text))
            {
                // Marker packet: feed the assembler; only a complete message becomes a chat line.
                var decoded = _assembler.Feed(peer, text);
                if (decoded is not null)
                {
                    // Structured sync signals ride inside encoded tells. A parse-behind-envelope
                    // goes to the handshake service, NOT the transcript; everything else falls
                    // through as an ordinary (encoded) message. Outgoing envelopes are echoed
                    // back by the game, but our own tell was already processed at send time, so
                    // the echo hits the outgoing guard above and never reaches here.
                    if (SyncEnvelope.TryParse(decoded, out var kind, out var data))
                        HandleSyncEnvelope(peer, name, outgoing, kind, data);
                    else
                        AddMessage(peer, name, outgoing, decoded);
                }
                return;
            }

            // Ordinary tell: display as a normal message (the non-plugin fallback path).
            AddMessage(peer, name, outgoing, text);
        }
        catch (Exception e)
        {
            _log.Warning(e, "Atelier: messenger chat hook failed");
        }
    }

    /// <summary>
    /// One parsed sync envelope arrived (inbound or our own outgoing echo — the outgoing echo
    /// cannot happen because the send-side guard skips encoded outgoing lines before this).
    /// Runs the pair-state transition, sends the machine's reply via the encoded path, and
    /// surfaces only the human-meaningful moments as system lines in the conversation: an
    /// incoming request, an approval pairing us, a denial and a revoke. Silent for stale or
    /// hostile replays (the inbox decides): a system line only lands when the envelope
    /// actually moved the pair state, so duplicates never spam the transcript.
    /// </summary>
    private void HandleSyncEnvelope(string peer, string name, bool outgoing, string kind, string? data = null)
    {
        // Outgoing echoes were already excluded upstream; treat everything here as inbound.
        if (outgoing)
            return;
        if (kind.StartsWith("sync.tx.", StringComparison.Ordinal))
        {
            HandleTransferEnvelope(peer, name, kind, data);
            return;
        }
        if (kind is SyncEnvelope.KindLiveOn or SyncEnvelope.KindLiveOff)
        {
            HandleMirrorEnvelope(peer, name, kind, data);
            return;
        }
        var before = _sync.StateOf(peer);
        var reply = _sync.OnEnvelope(peer, kind);
        if (reply is not null)
            SendEnvelope(peer, reply);
        var after = _sync.StateOf(peer);
        if (after == before)
            return; // stale/duplicate signal: the machine ignored it, so do we
        switch ((before, kind))
        {
            case (SyncPairs.PairState.None, SyncEnvelope.KindSyncRequest):
                AddMessage(peer, name, outgoing: false,
                    body: "sent a sync request (answer it in the Whisper header)", system: true);
                break;
            case (SyncPairs.PairState.Requested, SyncEnvelope.KindSyncRequest):
                // Mutual requests collapsed straight to Paired: say that, not "they asked".
                AddMessage(peer, name, outgoing: false, body: "requested sync too — you are paired", system: true);
                break;
            case (SyncPairs.PairState.Requested, SyncEnvelope.KindSyncApprove):
            case (SyncPairs.PairState.Incoming, SyncEnvelope.KindSyncApprove):
                AddMessage(peer, name, outgoing: false, body: "approved the sync — you are paired", system: true);
                break;
            case (SyncPairs.PairState.Requested, SyncEnvelope.KindSyncDeny):
                AddMessage(peer, name, outgoing: false, body: "declined the sync request", system: true);
                break;
            case (SyncPairs.PairState.Paired, SyncEnvelope.KindSyncCancel):
                AddMessage(peer, name, outgoing: false, body: "revoked the sync pair", system: true);
                CancelTransfer(peer, local: false);
                break;
        }
    }

    /// <summary>
    /// True when `text` equals the newest outgoing message body of this conversation AND that
    /// message was added in the last few seconds — i.e. the game's echo of a tell we ourselves
    /// just sent (queued locally in Send, then reflected back as TellOutgoing). Matching only
    /// the newest + recent keeps a genuine repeat tell from being dropped: an INCOMING message
    /// is never an echo candidate, and an outgoing echo only dedupes against our own last
    /// transmission.
    /// </summary>
    private bool IsRecentOutgoingEcho(string peer, string text)
    {
        lock (_gate)
        {
            if (!_conversations.TryGetValue(peer, out var conv) || conv.Messages.Count == 0)
                return false;
            for (var i = conv.Messages.Count - 1; i >= 0 && i >= conv.Messages.Count - 3; i--)
            {
                var m = conv.Messages[i];
                if (!m.Outgoing || m.System) continue;
                return m.Body == text && (DateTime.UtcNow - m.AtUtc).TotalSeconds < 10;
            }
            return false;
        }
    }

    // ---- outbound: paced /tell command dispatch -----------------------------------------

    /// <summary>Runs on the framework thread; drains the outbox one tell per tick when the
    /// pacing allows, and sends it with /tell.</summary>
    private void OnFrameworkUpdate(IFramework framework)
    {
        try
        {
            if (!_messagingEnabled())
            {
                // Drop anything queued before the switch went off: a stale tell must never be
                // typed into the chat box later (not even after messaging is turned back on).
                if (_outbox.Count > 0)
                {
                    lock (_gate)
                        _outbox.Clear();
                }
                return;
            }
            // Pending sync requests time out: drop overdue rows and tell the peer (paced by
            // the same outbox queue as every other tell).
            foreach (var (peer, env) in _sync.ExpireOverdue())
                SendEnvelope(peer, env);
            TickTransfers();
            // Live mirror: when any pair's mirror is live, capture the worn state on a bounded
            // cadence and let each peer's debounce machine decide when a generation is due.
            // The tick fire-and-forgets the async capture; the cadence gate keeps it single-flight.
            if (MirrorCapture != null)
                _ = TickMirrorCaptureAsync(MirrorCapture.Value.Glamourer, MirrorCapture.Value.Customize, MirrorCapture.Value.Heels, MirrorCapture.Value.Jobs);
            if (_outbox.Count == 0)
                return;
            var now = DateTime.UtcNow;
            if (now < _nextSendAllowed)
                return;
            (string Peer, string Wire) item;
            lock (_gate)
            {
                if (!_outbox.TryDequeue(out item))
                    return;
            }
            _nextSendAllowed = now + TimeSpan.FromMilliseconds(600 + item.Wire.Length * 4);
            SendTellCommand(item.Peer, item.Wire);
        }
        catch (Exception e)
        {
            _log.Warning(e, "Atelier: messenger send failed");
        }
    }

    /// <summary>The literal command the game sends: /tell Name@World &lt;wire&gt;. Submitted the
    /// way the game's own chat box submits an entry (UIModule.ProcessChatBoxEntry, the same call
    /// ECommons' Chat.SendMessage makes) — ICommandManager.ProcessCommand only queues into the
    /// chat-log processor and never actually sends the tell.</summary>
    private unsafe void SendTellCommand(string peer, string wire)
    {
        // Escape newlines: a wire chunk is always single-line ASCII, but be defensive.
        var line = "/tell " + peer + " " + wire.Replace("\n", "").Replace("\r", "");
        try
        {
            var uiModule = UIModule.Instance();
            if (uiModule == null)
                throw new InvalidOperationException("game UI is not ready");
            var message = Utf8String.FromString(line);
            if (message == null)
                throw new InvalidOperationException("could not encode the tell");
            try
            {
                uiModule->ProcessChatBoxEntry(message, 0, false);
            }
            finally
            {
                message->Dtor(true);
            }
        }
        catch (Exception e)
        {
            _log.Warning(e, "Atelier: could not send tell");
            AddMessage(peer, null, outgoing: true, body: "(tell not sent: " + e.Message + ")", system: true);
        }
    }
}
