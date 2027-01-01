namespace WardrobeBridge.Security;

/// <summary>
/// "Is the desktop app talking to the bridge right now?" — a monotonic timestamp of the last
/// admitted bridge request, so the tablet can render the messenger's link chips in their
/// waiting state when the app is away (dimmed fill, "Waiting for Wardrobe" subtitle) and the
/// normal state once it is polling again.
///
/// Written from the HTTP bridge's request threads (<see cref="Touch"/>), read from the draw
/// thread — published through Volatile so the draw thread sees the newest value at once.
/// Pure BCL types (no Dalamud, no real clock in the pure test): the caller passes
/// <c>Environment.TickCount64</c> into <see cref="IsRecentlyAlive"/>.
/// </summary>
public static class AppHeartbeat
{
    /// <summary>How recent the last bridge request must be to count as "the app is alive": the
    /// app's bridge poll cadence is ~12s idle / 3s hot, so 30s tolerates two missed ticks.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(30);

    private static long _lastTouchedTicks;

    /// <summary>Marks "the app just talked to us". Called on every admitted bridge request.
    /// (<paramref name="nowTicks"/> is the monotonic ms clock, i.e. Environment.TickCount64.)</summary>
    public static void Touch(long nowTicks = 0)
    {
        if (nowTicks == 0)
            nowTicks = Environment.TickCount64;
        // Single writer-ish: last-writer-wins on a monotonic clock; Interlocked keeps the
        // 64-bit store atomic on 32-bit hosts too (BF round-trip concern: platform is x64).
        Interlocked.Exchange(ref _lastTouchedTicks, nowTicks);
    }

    /// <summary>The last touched tick (0 when never).</summary>
    public static long LastTouchedTicks => Interlocked.Read(ref _lastTouchedTicks);

    /// <summary>True when the app talked to the bridge within <paramref name="maxAge"/> of
    /// <paramref name="nowTicks"/> (default <see cref="MaxAge"/>). Pure: no real clock.</summary>
    public static bool IsRecentlyAlive(long nowTicks, TimeSpan maxAge)
    {
        var last = Interlocked.Read(ref _lastTouchedTicks);
        if (last <= 0)
            return false;
        var age = nowTicks - last;
        // A future timestamp (clock oddity) counts as alive; never render "waiting" on a skew.
        return age <= (long)maxAge.TotalMilliseconds;
    }

    /// <summary>Convenience for the draw path: <see cref="IsRecentlyAlive"/> against the real
    /// monotonic clock with the default 30s window.</summary>
    public static bool IsRecentlyAliveNow() => IsRecentlyAlive(Environment.TickCount64, MaxAge);

    /// <summary>Test/reset helper: forget any touch.</summary>
    public static void Reset() => Interlocked.Exchange(ref _lastTouchedTicks, 0);
}
