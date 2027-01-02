namespace WardrobeBridge.Security;

/// <summary>
/// Pure state machine for ONE P2P mod transfer (one peer, one offer at a time). Transient:
/// nothing is persisted — a plugin restart drops a pending offer (the peer sees a stall
/// timeout). Lifecycle:
///
///     Idle --local propose--> OfferedOut --accept--> Accepted --> Transferring --> Verified --done--> Idle
///          --peer offer---> OfferedIn --local accept--> Accepted (sender then starts)
///     OfferedOut/OfferedIn --decline/cancel/timeout(60s)--> Failed/Cancelled --> (ack) Idle
///     Transferring --stall 30s--> Failed; --cancel--> Cancelled
///     either side's pair revoke --> Cancelled (caller calls Cancel)
///
/// Injected clock (Func&lt;DateTime&gt;) so xUnit drives timeouts directly; all transitions return
/// an <see cref="Outcome"/> describing the new state and whether a control envelope should
/// be sent to the peer. One active offer per peer + a 30s re-offer cooldown live here too.
/// No ImGui, no Dalamud, no IO.
/// </summary>
public sealed class TransferState
{
    public enum State
    {
        Idle = 0,
        OfferedOut = 1,
        OfferedIn = 2,
        Accepted = 3,
        Transferring = 4,
        Verified = 5,
        Failed = 6,
        Cancelled = 7,
    }

    /// <summary>Offer expiry: an unanswered offer fails after 60s (either direction).</summary>
    public static readonly TimeSpan OfferTimeout = TimeSpan.FromSeconds(60);

    /// <summary>Stall timeout: accepted/transferring without progress for 30s fails.</summary>
    public static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Cooldown between offers to the same peer after one ends (either end).</summary>
    public static readonly TimeSpan ReofferCooldown = TimeSpan.FromSeconds(30);

    /// <summary>What the caller should do after an event.</summary>
    public enum Reply
    {
        None,
        SendOffer,
        SendAccept,
        SendDecline,
        SendCancel,
        SendDone,
    }

    public sealed record Outcome(State State, Reply Reply, State PreviousState);

    public State Current { get; private set; } = State.Idle;

    /// <summary>Bearer of the transfer (null while Idle).</summary>
    public string? TransferId { get; private set; }

    /// <summary>True when THIS side offered (sender); false when the peer offered (receiver).</summary>
    public bool IsSender { get; private set; }

    /// <summary>True when a terminal outcome (Verified/Failed/Cancelled) has not yet been
    /// acknowledged back to Idle — the caller can show a one-line result and call Acknowledge.</summary>
    public bool IsTerminal => Current is State.Verified or State.Failed or State.Cancelled;

    public DateTime StartedAt { get; private set; }
    public DateTime LastProgressAt { get; private set; }
    public DateTime LastEndedAt { get; private set; } = DateTime.MinValue;

    private readonly Func<DateTime> _clock;
    public TransferState(Func<DateTime>? clock = null) => _clock = clock ?? (() => DateTime.UtcNow);

    /// <summary>Current time per the injected clock.</summary>
    public DateTime Now => _clock();

    /// <summary>Cooldown remaining before this side may offer again (zero when allowed).</summary>
    public TimeSpan CooldownRemaining
    {
        get
        {
            var since = Now - LastEndedAt;
            if (LastEndedAt == DateTime.MinValue || since >= ReofferCooldown)
                return TimeSpan.Zero;
            return ReofferCooldown - since;
        }
    }

    /// <summary>Seconds until the current offer/stall times out (null while Idle/terminal).</summary>
    public int? SecondsLeft
    {
        get
        {
            var deadline = Current switch
            {
                State.OfferedOut or State.OfferedIn => StartedAt + OfferTimeout,
                State.Accepted or State.Transferring => LastProgressAt + StallTimeout,
                _ => (DateTime?)null,
            };
            if (deadline is null) return null;
            var left = (int)Math.Ceiling((deadline.Value - Now).TotalSeconds);
            return Math.Max(0, left);
        }
    }

    /// <summary>Local user proposes a transfer (we become the sender). Refused (Idle, no
    /// reply) unless Idle, off cooldown and within the re-offer window.</summary>
    public Outcome Propose(string transferId)
    {
        if (Current != State.Idle || CooldownRemaining > TimeSpan.Zero)
            return new(Current, Reply.None, Current);
        TransferId = transferId;
        IsSender = true;
        StartedAt = LastProgressAt = Now;
        return Move(State.OfferedOut, Reply.SendOffer);
    }

    /// <summary>A peer's offer arrived. Accepted only when we are Idle, off cooldown and the
    /// peer is not on the block list (caller checks Blocked.ModData before calling — a blocked
    /// peer's offer is answered with Decline by the caller, not by this machine). An offer
    /// while we already have an active offer to the same peer is ignored (one active offer).</summary>
    public Outcome ReceiveOffer(string transferId)
    {
        if (Current != State.Idle || CooldownRemaining > TimeSpan.Zero)
            return new(Current, Reply.None, Current);
        TransferId = transferId;
        IsSender = false;
        StartedAt = LastProgressAt = Now;
        return Move(State.OfferedIn, Reply.None);
    }

    /// <summary>Peer declined our offer / we declined theirs.</summary>
    public Outcome Decline()
    {
        return Current switch
        {
            State.OfferedIn => End(State.Cancelled, Reply.SendDecline),
            State.OfferedOut => End(State.Cancelled, Reply.None),
            _ => new(Current, Reply.None, Current),
        };
    }

    /// <summary>Local user declines an incoming offer.</summary>
    public Outcome LocalDecline()
    {
        if (Current != State.OfferedIn)
            return new(Current, Reply.None, Current);
        return End(State.Cancelled, Reply.SendDecline);
    }

    /// <summary>Local user accepts an incoming offer OR the peer accepted ours.</summary>
    public Outcome Accept(bool local)
    {
        if (Current == State.OfferedIn && local)
        {
            LastProgressAt = Now;
            return Move(State.Accepted, Reply.SendAccept);
        }
        if (Current == State.OfferedOut && !local)
        {
            LastProgressAt = Now;
            return Move(State.Accepted, Reply.None);
        }
        return new(Current, Reply.None, Current);
    }

    /// <summary>Data-plane started moving (first verified chunk) -> Transferring.</summary>
    public Outcome BeginTransfer()
    {
        if (Current != State.Accepted && Current != State.Transferring)
            return new(Current, Reply.None, Current);
        LastProgressAt = Now;
        return Move(State.Transferring, Reply.None);
    }

    /// <summary>Progress heartbeat (verified chunk / progress update) — resets the stall timer.</summary>
    public Outcome Progress()
    {
        if (Current is State.Accepted or State.Transferring)
            LastProgressAt = Now;
        return new(Current, Reply.None, Current);
    }

    /// <summary>Receiver verified every file -> Verified; sender is told with sync.tx.done.</summary>
    public Outcome Complete(bool local)
    {
        if (Current is not (State.Accepted or State.Transferring))
            return new(Current, Reply.None, Current);
        return End(State.Verified, local ? Reply.SendDone : Reply.None);
    }

    /// <summary>Either side cancels (user, pair revoke). Sends cancel unless the peer already
    /// sent it (then <paramref name="local"/> is false).</summary>
    public Outcome Cancel(bool local)
    {
        if (Current is State.Idle or State.Verified)
            return new(Current, Reply.None, Current);
        return End(State.Cancelled, local ? Reply.SendCancel : Reply.None);
    }

    /// <summary>Explicit failure (hash mismatch, storage cap, bad manifest).</summary>
    public Outcome Fail(bool local)
    {
        if (Current is State.Idle or State.Verified or State.Failed or State.Cancelled)
            return new(Current, Reply.None, Current);
        return End(State.Failed, local ? Reply.SendCancel : Reply.None);
    }

    /// <summary>Timeouts: offer older than 60s, or accepted/transferring stalled for 30s,
    /// fail the transfer. Returns the outcome (the caller sends cancel to the peer when
    /// Reply == SendCancel).</summary>
    public Outcome Tick()
    {
        var now = Now;
        if (Current is State.OfferedOut or State.OfferedIn && now - StartedAt >= OfferTimeout)
            return End(State.Failed, IsSender || Current == State.OfferedOut ? Reply.SendCancel : Reply.None);
        if (Current is State.Accepted or State.Transferring && now - LastProgressAt >= StallTimeout)
            return End(State.Failed, Reply.SendCancel);
        return new(Current, Reply.None, Current);
    }

    /// <summary>Dismiss a terminal result back to Idle (cooldown still applies).</summary>
    public Outcome Acknowledge()
    {
        if (Current == State.Idle)
            return new(Current, Reply.None, Current);
        if (!IsTerminal)
            return new(Current, Reply.None, Current);
        var prev = Current;
        Current = State.Idle;
        TransferId = null;
        IsSender = false;
        return new(State.Idle, Reply.None, prev);
    }

    /// <summary>Force back to Idle (dispose/revoke), without sending anything.</summary>
    public void Reset()
    {
        Current = State.Idle;
        TransferId = null;
        IsSender = false;
    }

    private Outcome Move(State next, Reply reply)
    {
        var prev = Current;
        Current = next;
        return new(next, reply, prev);
    }

    private Outcome End(State terminal, Reply reply)
    {
        var prev = Current;
        Current = terminal;
        LastEndedAt = Now;
        return new(terminal, reply, prev);
    }
}
