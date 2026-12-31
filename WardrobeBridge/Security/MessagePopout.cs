namespace WardrobeBridge.Security;

/// <summary>
/// Pure state for the messenger's popped-out chats: any number of conversations may float in
/// their own windows, separate from the tablet, at most one float per peer. Holds no UI and no
/// game references so the transitions (pop out, pop back in, close, which peers count as
/// visible) can be unit-tested.
/// </summary>
public sealed class MessagePopout
{
    private readonly List<string> _peers = new();

    /// <summary>The peers floating in their own windows, in the order they were popped out.</summary>
    public IReadOnlyList<string> Peers => _peers;

    public bool IsOpen => _peers.Count > 0;

    public int Count => _peers.Count;

    /// <summary>Pops the given peer out into its own floating window. Empty/null input opens
    /// nothing; a peer that is already floating is not added a second time. Returns the peer
    /// that ended up floating (null when nothing was popped).</summary>
    public string? PopOut(string? peer)
    {
        if (string.IsNullOrWhiteSpace(peer) || _peers.Contains(peer))
            return null;
        _peers.Add(peer);
        return peer;
    }

    /// <summary>Pops the given conversation back into the tablet (only if it floats). Returns
    /// the peer to reselect in the tablet, or null when it wasn't popped.</summary>
    public string? PopIn(string? peer) => Remove(peer);

    /// <summary>Closes the given float without returning anywhere (the tablet stays as it is).
    /// Returns the peer that was closed, or null when it wasn't floating.</summary>
    public string? Close(string? peer) => Remove(peer);

    /// <summary>Closes every float (e.g. logout).</summary>
    public void CloseAll() => _peers.Clear();

    /// <summary>True when the given peer is floating (its chat is on screen even if the tablet
    /// is closed/minimized on another screen).</summary>
    public bool Shows(string? peer)
        => peer is not null && _peers.Contains(peer);

    /// <summary>True when the peer's chat is visible either in the tablet (the tablet-selected
    /// peer) or in one of the floating windows. Used to suppress unread bumps and new-message
    /// popups.</summary>
    public bool IsVisible(string? peer, string? tabletPeer)
        => peer is not null
           && (Shows(peer) || string.Equals(tabletPeer, peer, StringComparison.Ordinal));

    private string? Remove(string? peer)
    {
        if (peer is null || !_peers.Remove(peer))
            return null;
        return peer;
    }
}
