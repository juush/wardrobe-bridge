namespace WardrobeBridge.Security;

/// <summary>
/// Per-message flow animation for the chat views: every message owns an element whose drawn
/// position eases toward its settled layout slot, so a new arrival gently slides in at the
/// composer while all older messages glide up to make room — nothing snaps. Pure value math
/// (no ImGui, no Dalamud) so the easing, eviction and echo-replacement rules are unit-testable.
///
/// Coordinates are child-local Y pixels. The caller supplies, per frame: the visible message
/// ids (oldest first, already capped), each slot's settled height, the item spacing, the
/// viewport height and the frame delta; it gets back one draw offset per message
/// (<c>Current − Target</c>, to be added to that message's draw position only — never to the
/// layout, so the scroll geometry never changes mid-animation).
/// </summary>
public sealed class ChatFlow
{
    /// <summary>How many messages the chat view shows. Older ones pop off the end (they sit
    /// above the fold when the view is bottom-pinned, so the eviction is never seen).</summary>
    public const int MaxMessages = 50;

    /// <summary>Ease rate, 1/s: higher = snappier. Chosen so a bubble settles in well under
    /// half a second without reading as a snap.</summary>
    public const float EaseRate = 12f;

    /// <summary>Clamp for the frame delta so a hitch (lag spike, alt-tab) cannot fling the
    /// elements or stall the ease entirely.</summary>
    public const float MaxDt = 0.1f;

    private readonly List<Entry> _entries = new();

    /// <summary>Live entries, oldest first, mirroring the last Step's ids.</summary>
    public IReadOnlyList<Entry> Entries => _entries;

    /// <summary>One animated element: the message id and its current vs settled Y.</summary>
    public sealed class Entry
    {
        public string Id = "";
        public float Current;
        public float Target;

        /// <summary>True while the element is still playing its birth slide (a genuine new
        /// arrival). Old elements merely gliding to new slots never set this, so UI effects
        /// meant only for arrivals (fade-in) can key off it.</summary>
        public bool Fresh;

        /// <summary>|Current − Target| on the frame the element was born; drives the arrival
        /// fade progress. Meaningless when <see cref="Fresh"/> is false.</summary>
        public float BirthDrop;

        /// <summary>Draw offset for this frame: add to the message's draw Y only. Positive =
        /// drawn lower than its slot (rising toward it); negative = drawn higher.</summary>
        public float Offset => Current - Target;
    }

    /// <summary>
    /// Advances the flow one frame and returns the draw offsets aligned with
    /// <paramref name="ids"/>. Targets are the settled stacked positions (the caller lays the
    /// slots out at exactly these Ys); currents ease toward them exponentially, so any change —
    /// a new arrival pushing everything up, an eviction, a resize — reads as one gentle slide.
    /// </summary>
    /// <param name="ids">Visible message ids, oldest first (the caller caps to MaxMessages).</param>
    /// <param name="heights">Each message's settled slot height, aligned with ids.</param>
    /// <param name="itemSpacing">Flow spacing between consecutive slots.</param>
    /// <param name="viewportH">Chat viewport height (targets anchor to its bottom when the
    /// stack is shorter than it — the bottom-anchor rule).</param>
    /// <param name="dt">Frame delta in seconds (clamped to <see cref="MaxDt"/>).</param>
    /// <param name="reducedMotion">The global Settings "Reduced motion" preference
    /// (Security/ReducedMotionPolicy.Enabled). True: every element is at its settled slot the
    /// same frame — new arrivals appear in place with no birth slide and no fade ramp (the
    /// older messages do not glide up to make room), and the caller's alphas read as opaque
    /// because Fresh is cleared on the arrival frame.</param>
    public float[] Step(IReadOnlyList<string> ids, IReadOnlyList<float> heights, float itemSpacing, float viewportH, float dt, bool reducedMotion = false)
    {
        var n = Math.Min(ids.Count, heights.Count);
        var take = Math.Min(n, MaxMessages);
        var first = n - take; // evict from the FRONT (oldest pop off the end)

        // Replacement rule (the send echo): the optimistic local message acquires its real id
        // a beat later — same count, newest id changed. That is the SAME element, not a new
        // arrival: carry the old element's current position into the new id so the running
        // slide continues instead of restarting (a restart would snap every mid-flight bubble).
        var carryLastFrom = -1;
        if (take > 0 && _entries.Count > 0
                     && _entries.Count == take
                     && !string.Equals(_entries[_entries.Count - 1].Id, ids[n - 1], StringComparison.Ordinal))
        {
            // Every prior id must match for it to be a pure echo swap; otherwise it is a real
            // history change and the normal new/removed rules below handle it.
            var allMatch = true;
            for (var i = 0; i < take - 1; i++)
            {
                if (!string.Equals(_entries[i].Id, ids[first + i], StringComparison.Ordinal))
                {
                    allMatch = false;
                    break;
                }
            }
            if (allMatch)
                carryLastFrom = _entries.Count - 1;
        }

        // Capture the echo-carried entry up front: the reconcile loop below mutates _entries
        // (RemoveAt shifts indices), so an index captured now would dangle by loop's end.
        Entry? carryEntry = carryLastFrom >= 0 ? _entries[carryLastFrom] : null;

        // Reconcile the entry list with the visible ids: keep matching entries (preserving
        // their current position), carry the echo-swapped last one, create fresh entries for
        // genuinely new ids, drop the rest.
        // Pooled buffer (cleared, capacity retained): a per-frame `new List<Entry>(take)`
        // here allocated on every chat frame just to be filled and moved into _entries.
        _fresh.Clear();
        var fresh = _fresh;
        for (var i = 0; i < take; i++)
        {
            var id = ids[first + i];
            Entry? e;
            if (i == take - 1 && carryEntry is not null)
            {
                e = carryEntry;
                e.Id = id;
            }
            else
            {
                e = null;
                for (var j = 0; j < _entries.Count; j++)
                {
                    if (!string.Equals(_entries[j].Id, id, StringComparison.Ordinal)) continue;
                    e = _entries[j];
                    _entries.RemoveAt(j);
                    break;
                }
            }
            if (e is null)
            {
                // Genuine new arrival: born at the composer line (viewport bottom) and eased
                // up to its slot by the same animation that glides the older ones.
                e = new Entry { Id = id, Current = viewportH, Target = viewportH, Fresh = true };
            }
            fresh.Add(e);
        }

        // Wholesale replacement (history reloaded, app reopened with different ids): none of
        // the old ids match, so snapping currents to targets avoids a pointless mass fly-in.
        var allFresh = true;
        for (var i = 0; i < fresh.Count; i++)
        {
            if (fresh[i].Fresh) continue;
            allFresh = false;
            break;
        }
        var wholesale = take > 0 && _entries.Count > 0 && allFresh && carryLastFrom < 0;
        _entries.Clear();
        _entries.AddRange(fresh);
        // Any genuinely new element (incl. the very first draw of a conversation — the birth
        // pose is only wanted for arrivals into an ALREADY-VISIBLE chat, see BirthOnOpen) ?
        var anyBorn = !allFresh && fresh.Count > 0 && carryLastFrom < 0;
        if (!anyBorn)
            for (var i = 0; i < fresh.Count; i++)
            {
                if (!fresh[i].Fresh) continue;
                anyBorn = true;
                break;
            }

        // Settled targets: the stack anchors to the BOTTOM of the viewport (free space above
        // the first bubble), exactly like the layout it mirrors.
        var flowH = 0f;
        for (var i = 0; i < take; i++)
            flowH += heights[first + i] + (i > 0 ? itemSpacing : 0f);
        var y = MathF.Max(0f, viewportH - flowH);
        for (var i = 0; i < take; i++)
        {
            _entries[i].Target = y;
            y += heights[first + i] + itemSpacing;
        }
        // The stack's bottom edge in child coords: the composer line. Overflowing stacks put
        // it below the fold (clipped); that is still the correct birth point.
        var stackBottom = y - itemSpacing;

        if (wholesale || reducedMotion)
            foreach (var e in _entries)
            {
                e.Current = e.Target;
                e.Fresh = false; // snapped, not slid: no arrival fade
                e.BirthDrop = 0f;
            }
        else
        {
            // Birth placement for genuinely new elements: at the COMPOSER LINE (the stack's
            // bottom edge), NOT at the viewport bottom. Spawning at viewportH made every
            // arrival into an overflowing stack start ABOVE its slot (the newest slot's top
            // sits below the fold) and slide DOWN into place — the reported "up to down".
            // From the stack bottom the bubble always rises by ~its own height, the same
            // distance the older bubbles rise: one cohesive upward slide.
            foreach (var e in _entries)
            {
                if (!e.Fresh || e.BirthDrop > 0f) continue; // birth placement happens once
                e.Current = stackBottom;
                e.BirthDrop = MathF.Max(0f, e.Current - e.Target);
            }
        }

        // Exponential ease toward target: frame-rate independent, monotonic, no overshoot —
        // the "gently slides up" motion. Clamped dt keeps a hitch from teleporting elements.
        var k = 1f - MathF.Exp(-EaseRate * Math.Clamp(dt, 0f, MaxDt));
        // Double-buffered return (grown on demand): each Step fills the buffer NOT returned
        // last frame, so a caller may still hold the previous frame's offsets for comparison
        // while steady-state frames allocate nothing. Contract: the returned array is valid
        // until the Step AFTER next; Length is always exactly take.
        _offsetsFlip = !_offsetsFlip;
        var offsets = _offsetsFlip ? _offsetsA : _offsetsB;
        if (offsets.Length != take)
        {
            offsets = new float[take];
            if (_offsetsFlip) _offsetsA = offsets; else _offsetsB = offsets;
        }
        for (var i = 0; i < take; i++)
        {
            var e = _entries[i];
            e.Current += (e.Target - e.Current) * k;
            // Deadband: once within half a pixel the element IS settled (stops sub-pixel churn
            // and guarantees the offset reaches exactly 0, so the settled frame is identical
            // to the layout).
            if (MathF.Abs(e.Target - e.Current) < 0.5f)
                e.Current = e.Target;
            // Fresh arrivals fade in over their birth slide; once the slide is done (or the
            // element is an old one merely gliding) it is fully opaque. Driving the fade off
            // |offset| alone was wrong: an OLD element gliding up mid-arrival would have been
            // wrongly faded too.
            if (e.Fresh)
            {
                var birth = MathF.Max(1f, e.BirthDrop);
                e.Fresh = MathF.Abs(e.Offset) > birth * 0.02f && e.BirthDrop > 1f;
            }
            offsets[i] = e.Offset;
        }
        // Grow stamp: marks the Step in which any element was born (or evicted/reconciled in),
        // so the caller can skip one latch re-measure across the stale-geometry frame.
        LastGrowStamp = anyBorn ? Environment.TickCount64 : LastGrowStamp;
        return offsets;
    }

    /// <summary>TickCount64 of the last Step in which an element was born; the caller compares
    /// it to its own clock to detect "content changed this frame" without extra state.</summary>
    public long LastGrowStamp { get; private set; }

    /// <summary>Reconcile scratch list (cleared each Step, capacity retained).</summary>
    private readonly List<Entry> _fresh = new();

    /// <summary>Returned-offset buffer, grown on demand so steady-state frames allocate nothing.
    /// <summary>Double-buffered offset returns: Step N fills the buffer NOT returned at step
    /// N-1, so the previous frame's offsets stay valid one extra Step (steady state is
    /// allocation-free). Buffers are grown on demand; contents before a Step are meaningless.</summary>
    private float[] _offsetsA = Array.Empty<float>();
    private float[] _offsetsB = Array.Empty<float>();
    private bool _offsetsFlip;
}
