namespace WardrobeBridge.Security;

/// <summary>
/// Pure version logic for the "what's new" popup: should it show for this plugin version, and
/// how is a version string normalised before it is written to the config. Kept free of ImGui and
/// Dalamud so WardrobeBridge.Tests can exercise it without the game. The changelog copy itself
/// lives in <c>Ui/WhatsNewScreen.cs</c>.
/// </summary>
public static class WhatsNew
{
    /// <summary>The <c>Assembly.GetName().Version</c> of the running plugin as a normalised
    /// version string ("0.1.58"), or null when the assembly carries no usable version. The
    /// config's <c>WhatsNewSeenVersion</c> and the changelog's <see cref="Entry.Version"/> use
    /// this same shape, so the three compare with a plain ordinal match.</summary>
    public static string? CurrentVersion(Version? assemblyVersion)
    {
        if (assemblyVersion is null)
            return null;
        // The SDK stamps Major.Minor.Patch from <Version>; a Revision only appears if the
        // version is four-part, and then it is part of the identity.
        return assemblyVersion.Revision > 0
            ? $"{assemblyVersion.Major}.{assemblyVersion.Minor}.{assemblyVersion.Build}.{assemblyVersion.Revision}"
            : $"{assemblyVersion.Major}.{assemblyVersion.Minor}.{assemblyVersion.Build}";
    }

    /// <summary>True when the popup should show: we know which version is running and it has not
    /// been acknowledged yet. A null/empty current version (unreadable assembly) or a config
    /// from before this field existed (null/empty seen version) is a one-time prompt, not a
    /// re-prompt on every load; an empty current version never shows at all.</summary>
    public static bool ShouldShow(string? currentVersion, string? seenVersion)
    {
        if (string.IsNullOrWhiteSpace(currentVersion))
            return false;
        return !string.Equals(currentVersion.Trim(), seenVersion?.Trim(), StringComparison.Ordinal);
    }
}
