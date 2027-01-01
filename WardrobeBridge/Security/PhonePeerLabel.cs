using System;

namespace WardrobeBridge.Security;

/// <summary>
/// The phone chat's top-right peer annotation: the small, muted "Name@World" label that
/// replaces the old inline peer text on the name row. Pure so the text rule and the geometry
/// (right-aligned in the header band, left-clamped against the name) can be tested without
/// ImGui.
///
/// Rules:
///  - The label is the peer key itself ("Name@World") when it is a both-halves key; a bare
///    name (no '@') reads as just that name — never a trailing, dangling '@'.
///  - Trimming keeps the WHOLE key readable where it fits, otherwise it shortens the WORLD
///    half (the realm is the least identifying part of the key) with a leading ellipsis on the
///    cut so the name and '@' stay visible: "Coy Fae@Ultro…" rather than "Coy F…".
///  - The label is right-aligned at the right edge of the header band and, when the name is
///    long enough that the two would collide, it is clamped left of the name's right edge
///    (the name always wins — it is the primary identity).
/// </summary>
internal static class PhonePeerLabel
{
    /// <summary>The label text for <paramref name="peer"/>: the peer key with any empty
    /// trailing '@' dropped. Whitespace-only or empty peers yield an empty string (nothing
    /// drawn).</summary>
    public static string Text(string? peer)
    {
        var t = (peer ?? string.Empty).Trim();
        if (t.Length == 0) return string.Empty;
        // A dangling '@' (or '@World' with no name) is not a Name@World key: drop the cut.
        var at = t.IndexOf('@');
        if (at <= 0) return t.TrimEnd('@');
        if (at == t.Length - 1) return t[..at];
        return t;
    }

    /// <summary>
    /// Truncates <paramref name="label"/> to fit <paramref name="maxTextW"/> using
    /// <paramref name="measureX"/>: when it does not fit, the WORLD half shrinks first and a
    /// single leading ellipsis marks the cut ("Name@Wor…"); the name half is only shortened
    /// when the name alone already exceeds the width ("Na…"). Returns "" when nothing fits.
    /// </summary>
    public static string Fit(string label, float maxTextW, Func<string, float> measureX)
    {
        if (label.Length == 0) return string.Empty;
        if (maxTextW <= 0f) return string.Empty;
        if (measureX(label) <= maxTextW) return label;

        var at = label.IndexOf('@');
        if (at <= 0) return CutTail(label, maxTextW, measureX);
        var name = label[..at];
        var world = label[(at + 1)..];
        var head = name + "@";
        if (measureX(head + "…") > maxTextW) return CutTail(name, maxTextW, measureX);
        // Shrink the world from the right until "Name@wor…" fits (a binary search over the
        // prefix length, measured with the caller's ImGui string-width oracle).
        var lo = 0;
        var hi = world.Length;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (measureX(head + world[..mid] + "…") <= maxTextW) lo = mid; else hi = mid - 1;
        }
        return lo <= 0 ? head + "…" : head + world[..lo] + "…";
    }

    private static string CutTail(string text, float maxTextW, Func<string, float> measureX)
    {
        var lo = 0;
        var hi = text.Length;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (measureX(text[..mid] + "…") <= maxTextW) lo = mid; else hi = mid - 1;
        }
        return lo <= 0 ? string.Empty : text[..lo] + "…";
    }

    /// <summary>
    /// The label's top-left draw position: right-aligned to <paramref name="bandRight"/> and
    /// vertically centred on the name row (centred in the band height <paramref name="bandH"/>
    /// starting at <paramref name="bandTop"/>). <paramref name="labelW"/> is the measured label
    /// width; the caller clamps it against the name (see <see cref="LeftLimit"/>).
    /// </summary>
    public static float X(float bandRight, float labelW, float minX)
        => MathF.Max(minX, bandRight - labelW);

    /// <summary>Vertical position for the smaller label: centred in the header band so it
    /// reads as an annotation level with the name.</summary>
    public static float Y(float bandTop, float bandH, float lineH)
        => bandTop + (bandH - lineH) * 0.5f;
}
