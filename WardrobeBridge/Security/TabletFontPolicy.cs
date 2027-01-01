namespace WardrobeBridge.Security;

/// <summary>
/// Pure decision logic for the Settings "Font" picker and the tablet font sources. Kept free of
/// ImGui and Dalamud (and of any <see cref="Configuration"/>/Dalamud type) so WardrobeBridge.Tests
/// can exercise it without the game, matching MessagingGate / TabletDrawMode.
///
/// The user's directive: the tablet and the phone default to the new font (Geist Sans); the
/// Settings picker offers exactly two choices — "Geist (new)" or "Legacy" (the pre-experiment
/// behaviour: the desktop app's synced font, falling back to the Dalamud default face). A user
/// pick, once made, wins over the app's font sync.
///
/// Two independent pure pieces live here:
///  - <see cref="Decide"/> — the precedence policy: which source wins for an explicit user pick
///    (<c>Configuration.TabletFontFamily</c>), an app sync (the desktop app's tablet_font
///    beacon), and the base-font startup path.
///  - <see cref="TabletFontPicker.Run"/> — the two-way pick the Settings row's click performs,
///    and the labels the row draws.
/// </summary>
public enum TabletFontChoice
{
    /// <summary>The default Geist Sans face (the new font). <c>Configuration.TabletFontFamily</c>
    /// null/empty, "geist" (case-insensitive) or any unknown value all resolve to this.</summary>
    Geist,
    /// <summary>The pre-experiment behaviour: the app's synced font, else the Dalamud default
    /// face + emoji merge.</summary>
    Legacy,
}

/// <summary>Which source actually provides the tablet's font for one request.</summary>
public enum TabletFontSource
{
    /// <summary>The Geist Sans default face (weight 500), via the existing Google Fonts loader.
    /// The app's sync is ignored while the user's pick is Geist.</summary>
    Geist,
    /// <summary>The desktop app's synced family/weight (legacy behaviour, and the default while
    /// the base font is being built).</summary>
    AppSync,
    /// <summary>The startup base font: Dalamud's default face + BMP emoji merge (no app sync,
    /// legacy pick).</summary>
    BaseDefault,
    /// <summary>Nothing to do: the app sync is ignored because the user picked Legacy and the
    /// legacy base font is already the one in use.</summary>
    Ignore,
}

public static class TabletFontPolicy
{
    /// <summary>The default family name (the Geist Sans face on Google Fonts).</summary>
    public const string GeistFamily = "Geist";

    /// <summary>The Geist weight (the preview override used 500).</summary>
    public const int GeistWeight = 500;

    /// <summary>The stored value for the Legacy pick in <c>Configuration.TabletFontFamily</c>.</summary>
    public const string LegacyValue = "legacy";

    /// <summary>Resolves a stored family value to a pick: null/empty/unknown = Geist (the
    /// default), "legacy" (case-insensitive, trimmed) = Legacy. The config stores a family name
    /// so further curated families can be added later without a migration.</summary>
    public static TabletFontChoice Parse(string? family)
    {
        var v = family?.Trim();
        if (string.IsNullOrEmpty(v))
            return TabletFontChoice.Geist;
        return string.Equals(v, LegacyValue, StringComparison.OrdinalIgnoreCase)
            ? TabletFontChoice.Legacy
            : TabletFontChoice.Geist;
    }

    /// <summary>What the Settings row's click does: toggles between the two choices. Geist ->
    /// Legacy, Legacy -> Geist.</summary>
    public static TabletFontChoice Toggle(TabletFontChoice current)
        => current == TabletFontChoice.Geist ? TabletFontChoice.Legacy : TabletFontChoice.Geist;

    /// <summary>The value to store in <c>Configuration.TabletFontFamily</c> for a choice.</summary>
    public static string ToConfigValue(TabletFontChoice choice)
        => choice == TabletFontChoice.Legacy ? LegacyValue : GeistFamily.ToLowerInvariant();

    /// <summary>The choice's display name in the Settings "Font" row (see the curated list in
    /// <see cref="TabletFontPicker"/>).</summary>
    public static string Label(TabletFontChoice choice)
        => TabletFontPicker.Label(choice);

    /// <summary>
    /// The precedence decision for ONE font request. <paramref name="userPick"/> is the stored
    /// pick trimmed and resolved through <see cref="Parse"/> (null = no pick = Geist), and
    /// <paramref name="isAppSync"/> distinguishes the app's tablet_font beacon (true) from the
    /// startup base-font path (false).
    ///
    /// Rules:
    ///  - Geist pick: ALWAYS Geist — both the app sync and the base path are forced to Geist,
    ///    so a syncing app cannot override the user's explicit Geist pick.
    ///  - Legacy pick: the app sync wins (AppSync); the base path builds the Dalamud-default
    ///    base font (BaseDefault), unless the base font was already built or a current font
    ///    exists — <paramref name="needsLegacyBase"/>, in which case Ignore.
    ///  - app sync with Legacy pick: AppSync (the app's family/weight, legacy behaviour).
    /// </summary>
    public static TabletFontSource Decide(string? userPick, bool isAppSync, bool needsLegacyBase)
    {
        if (Parse(userPick) == TabletFontChoice.Geist)
            return TabletFontSource.Geist;
        if (isAppSync)
            return TabletFontSource.AppSync;
        return needsLegacyBase ? TabletFontSource.BaseDefault : TabletFontSource.Ignore;
    }
}

/// <summary>
/// The Settings "Font" row's two-way choice: exactly two options, in display order, and the
/// click result. Pure, so the row's labels and the toggle are pinned by tests.
/// </summary>
public static class TabletFontPicker
{
    /// <summary>The curated choices (user narrowed to two for now). Order = display order.</summary>
    public static readonly IReadOnlyList<TabletFontChoice> Options =
        new[] { TabletFontChoice.Geist, TabletFontChoice.Legacy };

    /// <summary>The label for each option in display order.</summary>
    public static readonly IReadOnlyList<string> OptionLabels =
        new[] { "Geist (new)", "Legacy" };

    /// <summary>Result of a click on the Font row: the new choice + whether it changed (a
    /// click always swaps, but the shape lets the row be a no-op when nothing changed).</summary>
    public static (TabletFontChoice Choice, bool Changed) Click(TabletFontChoice current)
    {
        var next = TabletFontPolicy.Toggle(current);
        return (next, next != current);
    }

    /// <summary>The display label for a choice (the row title "Font" shows the current pick's
    /// label, and the two option names are the same strings).</summary>
    public static string Label(TabletFontChoice choice)
    {
        for (var i = 0; i < Options.Count; i++)
            if (Options[i] == choice)
                return OptionLabels[i];
        return OptionLabels[0];
    }
}
