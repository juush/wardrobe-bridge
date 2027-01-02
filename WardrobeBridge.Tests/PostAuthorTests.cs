using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// The tablet/phone post author credit (Kupo! and AetherLens): the username line renders as
/// "@username" like the app's PostCard, and the avatar disc initial never shows the '@'.
/// </summary>
public class PostAuthorTests
{
    [Fact]
    public void Username_is_prefixed_with_at()
    {
        Assert.Equal("@juuce", PostAuthor.Label("juuce"));
    }

    [Fact]
    public void A_username_already_carrying_the_at_is_not_double_prefixed()
    {
        Assert.Equal("@juuce", PostAuthor.Label("@juuce"));
        Assert.Equal("@juuce", PostAuthor.Label("  @juuce  "));
    }

    [Fact]
    public void Username_wins_over_display_name_and_store_name()
    {
        Assert.Equal("@aria", PostAuthor.Label("aria", "Aria Moonsong", "Willow Wisp"));
    }

    [Fact]
    public void Missing_username_falls_back_to_display_then_store_then_generic()
    {
        Assert.Equal("Aria Moonsong", PostAuthor.Label("", "Aria Moonsong", "Willow Wisp"));
        Assert.Equal("Willow Wisp", PostAuthor.Label(null, "  ", "Willow Wisp"));
        Assert.Equal("Wardrobe user", PostAuthor.Label(null, null, null));
        Assert.Equal("Wardrobe user", PostAuthor.Label("   "));
    }

    [Fact]
    public void Avatar_initial_is_the_first_letter_never_the_at_sign()
    {
        Assert.Equal("J", PostAuthor.Initial("juuce"));
        Assert.Equal("J", PostAuthor.Initial("@juuce"));
        Assert.Equal("A", PostAuthor.Initial("", "aria"));
        Assert.Equal("?", PostAuthor.Initial(null, null, null));
    }

    [Fact]
    public void Avatar_initial_uppercases_the_first_character()
    {
        Assert.Equal("Z", PostAuthor.Initial("zelda"));
    }
}
