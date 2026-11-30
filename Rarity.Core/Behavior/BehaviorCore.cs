namespace Rarity.Core.Behavior;

/// <summary>High-level availability of the local behavior engine.</summary>
public enum BehaviorState
{
    Offline,
    Idle,
    Focused,
}

public enum BehaviorChannel
{
    Body,
    Expression,
}

public enum BehaviorRejection
{
    Expired,
    Invalid,
    Unsupported,
}

public readonly record struct BehaviorPriority(int Authority)
{
    public static BehaviorPriority Autonomous => new(0);
    public static BehaviorPriority Reactive => new(1);
    public static BehaviorPriority UserRequested => new(2);
    public static BehaviorPriority UserDirect => new(3);
    public static BehaviorPriority System => new(4);
    public static BehaviorPriority Unknown => new(-1);
}

public sealed record BehaviorAction(BehaviorChannel Channel, string Name);

public sealed record BehaviorProposal(
    Guid Id,
    Guid RequestId,
    IReadOnlyList<BehaviorAction> Actions,
    BehaviorPriority Priority,
    bool Interruptible,
    string CooldownKey,
    TimeSpan Cooldown,
    TimeSpan Ttl);

public sealed record BehaviorCapabilities(
    IReadOnlySet<string> BodyClips,
    IReadOnlySet<string> Expressions)
{
    public bool Supports(BehaviorAction action) => action.Channel switch
    {
        BehaviorChannel.Body => BodyClips.Contains(action.Name),
        BehaviorChannel.Expression => Expressions.Contains(action.Name),
        _ => false,
    };
}

public sealed record RejectedProposal(Guid ProposalId, BehaviorRejection Reason);

public sealed record BehaviorSelection(
    BehaviorProposal? Selected,
    IReadOnlyList<RejectedProposal> Rejected)
{
    public static BehaviorSelection Empty { get; } = new(null, []);
}

/// <summary>
/// Local proposal arbitration. It keeps only durable window focus across an offline period;
/// queued proposals are discarded when the character runtime is unloaded.
/// </summary>
public sealed class BehaviorCore
{
    private readonly List<Candidate> _candidates = [];
    private readonly Dictionary<string, TimeSpan> _cooldowns = new(StringComparer.Ordinal);
    private BehaviorCapabilities? _capabilities;
    private bool? _windowFocused;
    private bool _hasBeenAvailable;
    private long _nextOrder;

    public BehaviorState State { get; private set; } = BehaviorState.Offline;

    /// <summary>Publishes the loaded character's available clips and expressions.</summary>
    public void SetAvailable(BehaviorCapabilities capabilities, TimeSpan now)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        var recovering = _hasBeenAvailable;
        _candidates.Clear();
        _capabilities = capabilities;
        _hasBeenAvailable = true;
        State = _windowFocused == true ? BehaviorState.Focused : BehaviorState.Idle;

        if (recovering)
            QueueDesiredFocusState(now);
    }

    /// <summary>Unloads runtime capabilities and drops work tied to that runtime instance.</summary>
    public void SetOffline()
    {
        _candidates.Clear();
        _capabilities = null;
        State = BehaviorState.Offline;
    }

    /// <summary>Updates durable focus and queues a small expression reaction when available.</summary>
    public void SetWindowFocused(bool focused, TimeSpan now)
    {
        if (_windowFocused == focused) return;
        _windowFocused = focused;
        if (_capabilities is null) return;

        State = focused ? BehaviorState.Focused : BehaviorState.Idle;
        QueueDesiredFocusState(now);
    }

    public bool Submit(BehaviorProposal proposal, TimeSpan receivedAt, out BehaviorRejection rejection)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        if (proposal.Id == Guid.Empty || proposal.RequestId == Guid.Empty ||
            proposal.Actions.Count == 0 || proposal.Actions.Any(action => string.IsNullOrWhiteSpace(action.Name)))
        {
            rejection = BehaviorRejection.Invalid;
            return false;
        }
        if (proposal.Ttl <= TimeSpan.Zero)
        {
            rejection = BehaviorRejection.Expired;
            return false;
        }

        _nextOrder = _nextOrder == long.MaxValue ? 1 : _nextOrder + 1;
        _candidates.Add(new Candidate(proposal, receivedAt, _nextOrder));
        rejection = default;
        return true;
    }

    /// <summary>Selects one supported, unexpired proposal by priority and then FIFO order.</summary>
    public BehaviorSelection SelectNext(TimeSpan now, bool bodyChannelAvailable = true,
        BehaviorPriority? activeBodyPriority = null, bool activeBodyInterruptible = true)
    {
        if (State == BehaviorState.Offline || _capabilities is null)
            return BehaviorSelection.Empty;

        List<RejectedProposal> rejected = [];
        List<Candidate> eligible = [];
        for (var index = _candidates.Count - 1; index >= 0; index--)
        {
            var candidate = _candidates[index];
            if (Remaining(candidate, now) <= TimeSpan.Zero)
            {
                rejected.Add(new(candidate.Proposal.Id, BehaviorRejection.Expired));
                _candidates.RemoveAt(index);
                continue;
            }
            if (!candidate.Proposal.Actions.All(_capabilities.Supports))
            {
                rejected.Add(new(candidate.Proposal.Id, BehaviorRejection.Unsupported));
                _candidates.RemoveAt(index);
                continue;
            }
            if (!bodyChannelAvailable && candidate.Proposal.Actions.Any(action => action.Channel == BehaviorChannel.Body) &&
                !(activeBodyInterruptible && activeBodyPriority is { } current &&
                  candidate.Proposal.Priority.Authority > current.Authority)) continue;
            if (!_cooldowns.TryGetValue(candidate.Proposal.CooldownKey, out var until) || now >= until)
                eligible.Add(candidate);
        }

        var winner = eligible
            .OrderByDescending(candidate => candidate.Proposal.Priority.Authority)
            .ThenBy(candidate => candidate.Order)
            .FirstOrDefault();
        if (winner is null)
            return new(null, rejected);

        _candidates.Remove(winner);
        if (winner.Proposal.Cooldown > TimeSpan.Zero)
            _cooldowns[winner.Proposal.CooldownKey] = now + winner.Proposal.Cooldown;
        return new(winner.Proposal with { Ttl = Remaining(winner, now) }, rejected);
    }

    public bool HasEligibleCandidate(TimeSpan now)
    {
        if (State == BehaviorState.Offline || _capabilities is null) return false;
        return _candidates.Any(candidate =>
            Remaining(candidate, now) > TimeSpan.Zero &&
            candidate.Proposal.Actions.All(_capabilities.Supports) &&
            (!_cooldowns.TryGetValue(candidate.Proposal.CooldownKey, out var until) || now >= until));
    }

    private void QueueDesiredFocusState(TimeSpan now)
    {
        if (_capabilities is null) return;
        BehaviorAction? action;
        if (_windowFocused == true)
        {
            var expression = _capabilities.Expressions.FirstOrDefault(name => !string.Equals(name, "neutral", StringComparison.Ordinal));
            action = expression is null ? null : new(BehaviorChannel.Expression, expression);
        }
        else
        {
            action = _capabilities.Expressions.Contains("neutral")
                ? new(BehaviorChannel.Expression, "neutral")
                : null;
        }

        if (action is null) return;
        var focused = _windowFocused == true;
        Submit(new BehaviorProposal(
            Guid.NewGuid(),
            Guid.NewGuid(),
            [action],
            focused ? BehaviorPriority.Reactive : BehaviorPriority.System,
            Interruptible: true,
            CooldownKey: focused ? "window-focus-reaction" : "return-to-neutral",
            Cooldown: focused ? TimeSpan.FromSeconds(1) : TimeSpan.FromMilliseconds(250),
            Ttl: TimeSpan.FromSeconds(3)), now, out _);
    }

    private static TimeSpan Remaining(Candidate candidate, TimeSpan now) =>
        candidate.Proposal.Ttl - (now > candidate.ReceivedAt ? now - candidate.ReceivedAt : TimeSpan.Zero);

    private sealed record Candidate(BehaviorProposal Proposal, TimeSpan ReceivedAt, long Order);
}
