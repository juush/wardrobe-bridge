namespace WardrobeBridge.Security;

/// <summary>
/// The author credit shown on the tablet/phone post surfaces (Kupo! and AetherLens): the
/// username line always renders as "@username" (the app's PostCard convention) — the app's
/// PostCard/PostModal show the handle with a leading '@', and the tablet mirrors that. Falls
/// back to the display name, then the store name, then "Wardrobe user" when a post carries no
/// username. Pure: no Dalamud, shared by the screens and the tests.
/// </summary>
public static class PostAuthor
{
    public const string Fallback = "Wardrobe user";

    /// <summary>The author credit text: "@username" when a username exists, else the display
    /// name / store name / fallback (trimmed, never double-prefixed).</summary>
    public static string Label(string? username, string? displayName = null, string? storeName = null)
    {
        var handle = (username ?? "").Trim().TrimStart('@').Trim();
        if (handle.Length > 0) return "@" + handle;
        var display = (displayName ?? "").Trim();
        if (display.Length > 0) return display;
        var store = (storeName ?? "").Trim();
        if (store.Length > 0) return store;
        return Fallback;
    }

    /// <summary>The first character shown in the avatar disc when there is no picture: the
    /// name's initial, never the '@' of the handle. '?' when there is nothing to show.</summary>
    public static string Initial(string? username, string? displayName = null, string? storeName = null)
    {
        // Only a real name gives an initial — an anonymous post shows '?', not the 'W' of the
        // generic fallback text.
        var name = (username ?? "").Trim().TrimStart('@').Trim();
        if (name.Length == 0) name = (displayName ?? "").Trim();
        if (name.Length == 0) name = (storeName ?? "").Trim();
        if (name.Length == 0) return "?";
        return name.Substring(0, 1).ToUpperInvariant();
    }
}
