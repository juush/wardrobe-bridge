using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// Pure state for the popped-out messenger chats: any number of conversations may float at
/// once (at most one window per peer), popping back in returns one to the tablet, closing
/// drops it, and visibility covers both the tablet-selected peer and every floating peer
/// (holds the popup/unread suppression).
/// </summary>
public class MessagePopoutTests
{
    [Fact]
    public void Starts_closed()
    {
        var p = new MessagePopout();
        Assert.Empty(p.Peers);
        Assert.False(p.IsOpen);
        Assert.Equal(0, p.Count);
    }

    [Fact]
    public void PopOut_shows_the_peer()
    {
        var p = new MessagePopout();
        Assert.Equal("A@World", p.PopOut("A@World"));
        Assert.Equal(new[] { "A@World" }, p.Peers);
        Assert.True(p.IsOpen);
        Assert.Equal(1, p.Count);
        Assert.True(p.Shows("A@World"));
        Assert.False(p.Shows("B@World"));
    }

    [Fact]
    public void Multiple_conversations_float_at_once()
    {
        var p = new MessagePopout();
        Assert.Equal("A@World", p.PopOut("A@World"));
        Assert.Equal("B@World", p.PopOut("B@World"));
        Assert.Equal(new[] { "A@World", "B@World" }, p.Peers);
        Assert.Equal(2, p.Count);
        Assert.True(p.Shows("A@World"));
        Assert.True(p.Shows("B@World"));
        Assert.False(p.Shows("C@World"));
    }

    [Fact]
    public void Same_peer_cannot_be_popped_out_twice()
    {
        var p = new MessagePopout();
        Assert.Equal("A@World", p.PopOut("A@World"));
        Assert.Null(p.PopOut("A@World"));
        Assert.Equal(new[] { "A@World" }, p.Peers);
        Assert.Equal(1, p.Count);
    }

    [Fact]
    public void PopOut_null_or_blank_opens_nothing()
    {
        var p = new MessagePopout();
        Assert.Null(p.PopOut(null));
        Assert.False(p.IsOpen);
        Assert.Null(p.PopOut("   "));
        Assert.False(p.IsOpen);
        Assert.Empty(p.Peers);
    }

    [Fact]
    public void PopIn_is_the_only_dismiss()
    {
        // A float has no close control: the only way out is popping back in, which returns the
        // peer to the tablet. The pure state still exposes remove-by-peer for logout-style
        // bulk closes, but nothing in the UI calls it.
        var p = new MessagePopout();
        p.PopOut("A@World");
        p.PopOut("B@World");
        Assert.Null(p.PopIn("C@World"));
        Assert.Equal("A@World", p.PopIn("A@World"));
        Assert.False(p.Shows("A@World"));
        Assert.True(p.Shows("B@World"));
        Assert.Equal(new[] { "B@World" }, p.Peers);
    }

    [Fact]
    public void Remove_only_the_named_float()
    {
        var p = new MessagePopout();
        p.PopOut("A@World");
        p.PopOut("B@World");
        Assert.Equal("A@World", p.Close("A@World"));
        Assert.Null(p.Close("A@World"));
        Assert.True(p.IsOpen);
        Assert.Equal("B@World", p.Close("B@World"));
        Assert.False(p.IsOpen);
        Assert.Null(p.Close("B@World"));
    }

    [Fact]
    public void IsVisible_covers_tablet_and_every_float()
    {
        var p = new MessagePopout();
        // Nothing open: only the tablet-selected peer is visible.
        Assert.True(p.IsVisible("A@World", "A@World"));
        Assert.False(p.IsVisible("A@World", null));

        // Floating peers count as visible even with the tablet closed/other screen.
        p.PopOut("A@World");
        p.PopOut("B@World");
        Assert.True(p.IsVisible("A@World", null));
        Assert.True(p.IsVisible("B@World", null));
        Assert.True(p.IsVisible("A@World", "C@World"));

        // Another peer is still not visible.
        Assert.False(p.IsVisible("C@World", "A@World"));
        Assert.False(p.IsVisible(null, null));
    }

    [Fact]
    public void Popped_collection_follows_the_removals()
    {
        var p = new MessagePopout();
        p.PopOut("A@World");
        p.PopOut("B@World");
        p.PopOut("C@World");
        p.PopIn("B@World");
        Assert.Equal(new[] { "A@World", "C@World" }, p.Peers);
        // Re-popping a previously popped peer puts it back.
        Assert.Equal("B@World", p.PopOut("B@World"));
        Assert.Equal(new[] { "A@World", "C@World", "B@World" }, p.Peers);
    }
}
