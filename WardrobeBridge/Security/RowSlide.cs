namespace WardrobeBridge.Security;

/// <summary>
/// Pure model for the Messages list's ✕ slide-out dismissal: a clicked conversation plays a
/// short left-slide (with fade) and is removed when it exits — the row itself communicates the
/// close instead of vanishing instantly. Kept PURE (no ImGui, no Dalamud) so the xUnit suite
/// pins the timing, the removal gate and the reduced-motion snap; the screen feeds it events
/// and applies the offsets to the draw list.
/// </summary>
public sealed class RowSlide
{
    /// <summary>Animation length in seconds.</summary>
    public const float DurationSeconds = 0.25f;

    /// <summary>How far (px, at scale 1) the row travels left by the end.</summary>
    public const float TravelPx = 260f;

    private readonly Dictionary<string, float> _slides = new(StringComparer.Ordinal);
    private readonly HashSet<string> _dismissed = new(StringComparer.Ordinal);

    /// <summary>Rows currently animating (snapshot for the screen's per-row lookup).</summary>
    public IReadOnlyCollection<string> Active
    {
        get
        {
            lock (_slides)
                return _slides.Keys.ToArray();
        }
    }

    /// <summary>Begins the slide-out for a peer (idempotent: a second ✕ on the same row is a
    /// no-op). Snap-to-done when reduced motion is on — the row disappears immediately.</summary>
    public void Begin(string peer, bool reducedMotion)
    {
        lock (_slides)
        {
            if (_dismissed.Contains(peer) || _slides.ContainsKey(peer))
                return;
            _slides[peer] = reducedMotion ? 1f : 0f;
            if (reducedMotion)
                _dismissed.Add(peer); // snap: skip the animation, go straight to removable
        }
    }

    /// <summary>Advances all running slides by <paramref name="dt"/> seconds and returns the
    /// peers that FINISHED this frame (their rows are now removable).</summary>
    public IReadOnlyList<string> Advance(float dt)
    {
        List<string>? done = null;
        lock (_slides)
        {
            foreach (var key in _slides.Keys.ToArray())
            {
                var t = MathF.Min(1f, _slides[key] + dt / DurationSeconds);
                _slides[key] = t;
                if (t >= 1f)
                {
                    _slides.Remove(key);
                    _dismissed.Add(key);
                    (done ??= new List<string>()).Add(key);
                }
            }
        }
        return done ?? (IReadOnlyList<string>)Array.Empty<string>();
    }

    /// <summary>The row's current slide state: normalized progress 0..1 (0 = just clicked,
    /// 1 = fully out), its leftward px offset at the list's scale, and its fade factor
    /// (1 → 0 across the slide). (0, 0, 1) when the peer is not animating.</summary>
    public (float Progress, float OffsetPx, float Alpha) StateOf(string peer, float scale)
    {
        lock (_slides)
        {
            if (!_slides.TryGetValue(peer, out var t))
                return (0f, 0f, 1f);
            // Cubic ease-in: slow start, quick exit — reads as the row "slipping away".
            var eased = t * t;
            return (t, eased * TravelPx * scale, 1f - eased);
        }
    }

    /// <summary>True once the peer's slide finished (or snapped) and its row may be removed
    /// from the list. Cleared when the peer is actually dropped (or a new conversation with
    /// the same peer appears later).</summary>
    public bool IsDone(string peer)
    {
        lock (_dismissed)
            return _dismissed.Contains(peer);
    }

    /// <summary>Forget a peer's finished state (called when the row is actually removed, or
    /// when a conversation with the peer is re-created).</summary>
    public void Forget(string peer)
    {
        lock (_dismissed)
            _dismissed.Remove(peer);
        lock (_slides)
            _slides.Remove(peer);
    }
}
