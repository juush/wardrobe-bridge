namespace WardrobeBridge.Security;

/// <summary>
/// Pure model of the incoming-mod review card ("send a mod to a friend" — the receiver's
/// Accept/Decline sheet opened from the messenger's transfer pill). The card must show what
/// the user is agreeing to BEFORE Accept:
///   - the mod name and author (from the offer envelope),
///   - the size and file count (the summary the offer carried),
///   - the storage the transfer will take from the receiver's cap — and, when the offer does
///     not fit the cap the user has configured, say so plainly (never silently raise it).
///
/// The card is looked up by peer, only while the transfer state is OfferedIn; the transfer id
/// ties the card to the current offer so a stale sheet never shows for a new offer. Pure:
/// xUnit drives it, the ImGui card (Ui/TransferCard) only draws the strings this builds.
/// </summary>
public sealed class TransferCardModel
{
    /// <summary>A storable transfer offer summary (the values the offer envelope carries).</summary>
    public sealed record Offer(string Peer, string Tx, string Mod, string Author, int Files, long Bytes);

    /// <summary>Card copy: title line, detail line, cap line.</summary>
    public sealed record Copy(string Title, string Detail, string CapLine, bool Fits);

    /// <summary>Peer -&gt; the offer the card is currently showing (null = no card).</summary>
    private readonly Dictionary<string, Offer> _open = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    /// <summary>The peer whose card is open (last opened; one card at a time).</summary>
    public string? OpenPeer
    {
        get
        {
            lock (_gate)
                return _open.Count == 0 ? null : _open.Keys.First();
        }
    }

    /// <summary>Open the card for an incoming offer. Refuses an empty tx. One card at a time:
    /// opening another peer's card replaces the previous one.</summary>
    public bool Open(Offer offer)
    {
        if (string.IsNullOrWhiteSpace(offer.Peer) || string.IsNullOrWhiteSpace(offer.Tx))
            return false;
        lock (_gate)
        {
            _open.Clear();
            _open[offer.Peer] = offer;
        }
        return true;
    }

    /// <summary>The offer the card is showing for a peer (null when closed).</summary>
    public Offer? ForPeer(string peer)
    {
        lock (_gate)
            return _open.TryGetValue(peer, out var o) ? o : null;
    }

    /// <summary>Close the card for a peer (Accept, Decline, outside click, and the offer
    /// vanishing). Returns true when a card was open.</summary>
    public bool Close(string peer)
    {
        lock (_gate)
            return _open.Remove(peer);
    }

    /// <summary>Close the card when the peer's transfer state no longer matches the offer it
    /// was opened for (the offer was answered elsewhere, timed out, or was replaced). Called by
    /// the draw path every frame: returns true when the card must close.</summary>
    public bool ShouldClose(string peer, TransferState.State state, string? currentTx)
    {
        var o = ForPeer(peer);
        if (o is null)
            return false;
        if (state != TransferState.State.OfferedIn)
            return true;
        return !string.Equals(currentTx, o.Tx, StringComparison.Ordinal);
    }

    /// <summary>Build the card copy for an offer under the receiver's storage cap.</summary>
    public static Copy Describe(Offer offer, long capBytes, long currentCacheBytes)
    {
        var name = string.IsNullOrWhiteSpace(offer.Mod) ? "A mod" : offer.Mod.Trim();
        var author = string.IsNullOrWhiteSpace(offer.Author) ? "" : $" by {offer.Author.Trim()}";
        var title = name + author;
        var detailParts = new List<string>();
        if (offer.Files > 0) detailParts.Add($"{offer.Files} file{(offer.Files == 1 ? "" : "s")}");
        if (offer.Bytes > 0) detailParts.Add(TransferFormat.Bytes(offer.Bytes));
        var detail = detailParts.Count > 0 ? string.Join(" \u00b7 ", detailParts) : "No details supplied by the sender";

        var cap = capBytes > 0 ? capBytes : BlobStore.DefaultCapBytes;
        var fits = BlobStore.WithinCap(currentCacheBytes, offer.Bytes, cap);
        string capLine;
        if (fits)
        {
            var after = currentCacheBytes + offer.Bytes;
            capLine = $"Takes {TransferFormat.Bytes(offer.Bytes)} of your {TransferFormat.Bytes(cap)} Lucarne storage "
                      + $"({TransferFormat.Bytes(after)} used after).";
        }
        else
        {
            var over = currentCacheBytes + offer.Bytes - cap;
            capLine = $"Needs {TransferFormat.Bytes(offer.Bytes)} but only {TransferFormat.Bytes(Math.Max(0, cap - currentCacheBytes))} "
                      + $"of your {TransferFormat.Bytes(cap)} Lucarne storage is free — this offer would exceed the limit by "
                      + $"{TransferFormat.Bytes(Math.Max(0, over))}. Raise the limit in Settings first.";
        }
        return new Copy(title, detail, capLine, fits);
    }
}

/// <summary>Human size formatting shared by the transfer card copy (pure; mirrors the app's
/// lib/sync-mod-send.ts formatBytes so both frontends read the same).</summary>
public static class TransferFormat
{
    public static string Bytes(long bytes)
    {
        if (bytes <= 0) return "0 B";
        string[] units = ["B", "KB", "MB", "GB"];
        double v = bytes;
        var i = 0;
        while (v >= 1024 && i < units.Length - 1)
        {
            v /= 1024;
            i++;
        }
        var digits = v >= 100 || i == 0 ? 0 : v >= 10 ? 1 : 2;
        return v.ToString("F" + digits, System.Globalization.CultureInfo.InvariantCulture) + " " + units[i];
    }
}
