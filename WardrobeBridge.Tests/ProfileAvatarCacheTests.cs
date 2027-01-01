using System.Numerics;
using System.Text;
using WardrobeBridge.Security;
using Xunit;

namespace WardrobeBridge.Tests;

/// <summary>
/// Pure rules for the signed-in user's profile-picture bubble: the on-disk cache key, the
/// refresh rule, the header geometry and the placeholder letter.
/// </summary>
public class ProfileAvatarCacheTests
{
    private const string Url = "https://abc.supabase.co/storage/v1/object/public/avatars/me.webp";

    [Fact]
    public void The_cache_file_name_is_a_stable_url_hash_with_the_extension()
    {
        var a = ProfileAvatarCache.FileName(Url);
        var b = ProfileAvatarCache.FileName(Url);
        Assert.Equal(a, b);
        Assert.EndsWith(".webp", a);
        // 40 hex chars (SHA-1) + ".webp"
        Assert.Equal(45, a.Length);
        Assert.NotEqual(a, ProfileAvatarCache.FileName(Url + "?v=2"));
        Assert.Equal("", ProfileAvatarCache.FileName(""));
        Assert.Equal("", ProfileAvatarCache.FileName("   "));
    }

    [Fact]
    public void A_url_without_a_usable_extension_falls_back_to_img()
    {
        Assert.EndsWith(".img", ProfileAvatarCache.FileName("https://abc.supabase.co/storage/v1/object/public/avatars/me"));
        // The extension comes from the URL's PATH, so a long query suffix never leaks into the name;
        // a path with no extension at all stays ".img".
        Assert.EndsWith(".img", ProfileAvatarCache.FileName("https://abc.supabase.co/avatars/me?x=1"));
        Assert.EndsWith(".jpeg", ProfileAvatarCache.FileName("https://abc.supabase.co/avatars/me.jpeg?x=1"));
    }

    [Fact]
    public void A_never_fetched_avatar_is_stale()
    {
        Assert.True(ProfileAvatarCache.IsStale(null, DateTime.UtcNow));
    }

    [Fact]
    public void A_fresh_avatar_is_not_stale_and_an_old_one_is()
    {
        var now = new DateTime(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        Assert.False(ProfileAvatarCache.IsStale(now.AddHours(-1), now));
        Assert.False(ProfileAvatarCache.IsStale(now.AddHours(-(ProfileAvatarCache.RefreshHours - 1)), now));
        Assert.True(ProfileAvatarCache.IsStale(now.AddHours(-ProfileAvatarCache.RefreshHours), now));
        Assert.True(ProfileAvatarCache.IsStale(now.AddHours(-24), now));
    }

    [Fact]
    public void A_future_timestamp_counts_as_fresh_never_fetch_loops()
    {
        var now = new DateTime(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        Assert.False(ProfileAvatarCache.IsStale(now.AddHours(2), now));
    }

    [Fact]
    public void The_bubble_sits_top_right_of_the_panel_header()
    {
        var (min, max) = ProfileAvatarCache.BubbleRect(new Vector2(555f, 30f), new Vector2(760f, 520f), scale: 1f);
        // Inside the panel, right-anchored at the pad inset.
        Assert.True(min.X > 555f && max.X <= 760f);
        Assert.Equal(760f - 12f, max.X, 3);
        Assert.Equal(min.X + (max.X - min.X), max.X, 3);
        // Square (the inscribed circle is the avatar), 28 units by default.
        Assert.Equal(28f, max.X - min.X, 3);
        Assert.Equal(28f, max.Y - min.Y, 3);
        Assert.True(min.Y >= 30f);
    }

    [Fact]
    public void The_bubble_scales_with_the_panel()
    {
        var (min1, max1) = ProfileAvatarCache.BubbleRect(new Vector2(0f, 0f), new Vector2(760f, 520f), scale: 1f);
        var (min2, max2) = ProfileAvatarCache.BubbleRect(new Vector2(0f, 0f), new Vector2(760f, 520f), scale: 1.5f);
        Assert.Equal(28f * 1.5f, max2.X - min2.X, 3);
        Assert.Equal(12f * 1.5f, 760f - max2.X, 3);
    }

    [Fact]
    public void The_placeholder_letter_is_the_first_non_space_character()
    {
        Assert.Equal("A", ProfileAvatarCache.Initial("alice"));
        Assert.Equal("B", ProfileAvatarCache.Initial("  bob"));
        Assert.Equal("?", ProfileAvatarCache.Initial(""));
        Assert.Equal("?", ProfileAvatarCache.Initial("   "));
        Assert.Equal("?", ProfileAvatarCache.Initial(null));
    }
}
