namespace WardrobeBridge.Security;

/// <summary>
/// The one global "Reduced motion" preference (Settings → Accessibility). When it is on every
/// animation in the tablet, the phone and the floating panels SNAPS to its end state instead of
/// easing, sliding or zooming — the feature still works, just without the intermediate frames.
///
/// This file is PURE (no ImGui, no Dalamud, no Configuration type) so the tests can pin the
/// snap/keep rule, matching MessagingGate / RadioGate / TabletDrawMode.
///
/// <see cref="Enabled"/> is the live preference: TabletPanel publishes the stored config value
/// (<c>Configuration.ReducedMotion</c>) every frame, so every UI class — app screens, the status
/// bar, the pop-outs — can read one static without a config dependency. The same pattern the
/// 24-hour clock follows through <c>StatusBar.Use24Hour</c> / <see cref="ClockFormat"/>.
/// </summary>
public static class ReducedMotionPolicy
{
    /// <summary>The default of <c>Configuration.ReducedMotion</c>: motion is on unless the user
    /// turns it off, matching every other global in Settings.</summary>
    public const bool DefaultEnabled = false;

    /// <summary>The live preference. TabletPanel writes it from the config every frame and
    /// immediately when the Settings switch flips; the screens read it every frame.</summary>
    public static bool Enabled { get; set; } = DefaultEnabled;

    /// <summary>
    /// The duration an eased timer runs for: the caller's own <paramref name="duration"/>
    /// normally, but ZERO when reduced motion is on. Every <c>Approach(t, target, dt, duration)</c>
    /// divides the frame delta by the duration, so a zero duration combines with
    /// <see cref="Step"/> to land on the target in the same frame — the snap.
    /// </summary>
    public static float Duration(float duration, bool reducedMotion)
        => reducedMotion ? 0f : duration;

    /// <summary>
    /// One frame of a 0..1 eased timer: moves toward <paramref name="target"/> by
    /// <c>dt / duration</c> when motion is allowed, and lands ON the target immediately when
    /// <paramref name="reducedMotion"/> is true (or the duration is non-positive — the same
    /// "snap, no intermediate" convention the caller's own Approach already ends on).
    /// Pure and frame-rate independent, so the tests can exercise it without ImGui.
    /// </summary>
    public static float Step(float t, float target, float dt, float duration, bool reducedMotion)
    {
        if (reducedMotion || duration <= 0f)
            return target;
        if (t < target) return MathF.Min(target, t + dt / duration);
        if (t > target) return MathF.Max(target, t - dt / duration);
        return t;
    }

    /// <summary>The Settings row subtitle: short and concrete, like every other Settings
    /// switch ("Snaps animations instead of sliding"). Pure so the row and tests agree.</summary>
    public static string Subtitle(bool enabled)
        => enabled ? "On — animations snap instead of sliding" : "Off — animations slide and zoom";
}
