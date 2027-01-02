namespace WardrobeBridge.Security;

/// <summary>
/// Receiver-side queue of accepted mod offers, waiting for the app's data plane to fetch
/// them: the in-game review card's Accept puts a row here (<see cref="ModSendQueue"/>), the
/// app polls <c>GET /sync/pending</c>, runs the relay receive with the row's tx/key and the
/// storage cap shown on the card, then POSTs <c>/sync/pending/ack</c> and the row is gone.
///
/// The queue is the receiver's only hand-off point: the offer envelope carries the transfer
/// key and channel name, and the accepted row carries them to the app (the control-plane
/// accept told the peer to start). Rows are bounded and one per peer (a newer accept replaces
/// an older one); terminal ack outcomes clear the row. Pure BCL: xUnit drives it, persisted
/// to disk only when a directory is supplied.
/// </summary>
public sealed class ModSendQueue
{
    /// <summary>A pending accepted offer, in the shape the app's GET /sync/pending returns
    /// (camelCase via System.Text.Json property names below) — the offer's summary plus the
    /// per-transfer key + channel the receiver needs to join the relay.</summary>
    public sealed class Row
    {
        public string Tx { get; set; } = "";
        /// <summary>The peer key (name@world) that sent the offer.</summary>
        public string Peer { get; set; } = "";
        /// <summary>The offered mod's display name / author (from the offer envelope).</summary>
        public string Mod { get; set; } = "";
        public string Author { get; set; } = "";
        public int Files { get; set; }
        public long Bytes { get; set; }
        /// <summary>The receiver storage cap shown on the card BEFORE Accept (bytes; 0 = the
        /// plugin default). The app passes this as runReceiver's storageCapBytes — never
        /// silently raised here.</summary>
        public long CapBytes { get; set; }
        /// <summary>Transfer key (32 lowercase hex) for the data plane's AES-GCM framing.</summary>
        public string KeyHex { get; set; } = "";
        /// <summary>The relay channel name the offer named ("txn:&lt;tx&gt;").</summary>
        public string Channel { get; set; } = "";
        /// <summary>The sender's mod folder name for the sender-side file route (empty for a
        /// receiver — the receiver's own pending row only needs the key + channel).</summary>
        public string Folder { get; set; } = "";
        /// <summary>Direction: true = this side is the RECEIVER of the offer (the receiver's
        /// queue row); false = this side is the SENDER (the sender's app-side driver reads the
        /// key + manifest from the sender row).</summary>
        public bool Incoming { get; set; } = true;
    }

    private readonly Dictionary<string, Row> _rows = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    /// <summary>Maximum pending rows (a hostile/buggy peer count cannot grow the queue).</summary>
    public const int MaxRows = 16;

    /// <summary>Add (or replace) a pending row. Returns false when the tx is malformed.</summary>
    public bool Put(Row row)
    {
        if (!TransferEnvelopes.IsValidTransferId(row.Tx))
            return false;
        if (row.Channel != TransferEnvelopes.ChannelPrefix + row.Tx)
            return false;
        lock (_gate)
        {
            // One row per tx (a re-put replaces); cap the queue by dropping the oldest.
            if (!_rows.ContainsKey(row.Tx) && _rows.Count >= MaxRows)
            {
                var oldest = _rows.Values.OrderBy(r => r.Tx, StringComparer.Ordinal).First();
                _rows.Remove(oldest.Tx);
            }
            _rows[row.Tx] = row;
            return true;
        }
    }

    /// <summary>Snapshot of the pending rows (oldest first).</summary>
    public IReadOnlyList<Row> Rows
    {
        get
        {
            lock (_gate)
                return _rows.Values.OrderBy(r => r.Tx, StringComparer.Ordinal).ToList();
        }
    }

    /// <summary>The pending row for a tx, if any.</summary>
    public Row? ForTx(string tx)
    {
        lock (_gate)
            return _rows.TryGetValue(tx, out var r) ? r : null;
    }

    /// <summary>The pending row for a peer (the newest one when several).</summary>
    public Row? ForPeer(string peer)
    {
        lock (_gate)
            return _rows.Values.Where(r => string.Equals(r.Peer, peer, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(r => r.Tx, StringComparer.Ordinal).FirstOrDefault();
    }

    /// <summary>Ack a tx: the row is removed regardless of outcome (done/failed/declined all
    /// end the hand-off). Returns true when a row was removed.</summary>
    public bool Ack(string tx)
    {
        lock (_gate)
            return _rows.Remove(tx);
    }

    /// <summary>Drop every row for a peer (pair revoked, block set).</summary>
    public void RemovePeer(string peer)
    {
        lock (_gate)
            foreach (var tx in _rows.Values.Where(r => string.Equals(r.Peer, peer, StringComparison.OrdinalIgnoreCase)).Select(r => r.Tx).ToList())
                _rows.Remove(tx);
    }
}
