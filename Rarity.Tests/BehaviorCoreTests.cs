using Rarity.Core.Behavior;
using Xunit;

namespace Rarity.Tests;

public class BehaviorCoreTests
{
    private static readonly BehaviorCapabilities Capabilities = new(
        new HashSet<string>(["idle", "tilt"], StringComparer.Ordinal),
        new HashSet<string>(["neutral", "happy"], StringComparer.Ordinal));

    [Fact]
    public void OfflineCoreDoesNotSelectQueuedWork()
    {
        var core = new BehaviorCore();
        Assert.True(core.Submit(Proposal("idle", BehaviorPriority.Autonomous), TimeSpan.Zero, out _));

        Assert.Null(core.SelectNext(TimeSpan.Zero).Selected);
    }

    [Fact]
    public void HigherPriorityWinsAndEqualPriorityUsesFifo()
    {
        var core = ReadyCore();
        var first = Proposal("tilt", BehaviorPriority.Reactive);
        var second = Proposal("happy", BehaviorPriority.Reactive);
        var urgent = Proposal("idle", BehaviorPriority.System);
        core.Submit(first, TimeSpan.Zero, out _);
        core.Submit(second, TimeSpan.Zero, out _);
        core.Submit(urgent, TimeSpan.Zero, out _);

        Assert.Equal(urgent.Id, core.SelectNext(TimeSpan.Zero).Selected?.Id);
        Assert.Equal(first.Id, core.SelectNext(TimeSpan.Zero).Selected?.Id);
        Assert.Equal(second.Id, core.SelectNext(TimeSpan.Zero).Selected?.Id);
    }

    [Fact]
    public void CooldownHoldsCandidateUntilDeadline()
    {
        var core = ReadyCore();
        var first = Proposal("tilt", BehaviorPriority.Reactive, cooldown: TimeSpan.FromSeconds(2));
        var second = Proposal("happy", BehaviorPriority.Reactive, cooldownKey: "tilt-rule");
        core.Submit(first, TimeSpan.Zero, out _);
        core.Submit(second, TimeSpan.Zero, out _);

        Assert.Equal(first.Id, core.SelectNext(TimeSpan.Zero).Selected?.Id);
        Assert.Null(core.SelectNext(TimeSpan.FromMilliseconds(1999)).Selected);
        Assert.Equal(second.Id, core.SelectNext(TimeSpan.FromSeconds(2)).Selected?.Id);
    }

    [Fact]
    public void BodyActionWaitsUntilAnotherGestureFinishes()
    {
        var core = ReadyCore();
        var queued = Proposal("tilt", BehaviorPriority.UserRequested, ttl: TimeSpan.FromSeconds(5));
        core.Submit(queued, TimeSpan.Zero, out _);

        Assert.Null(core.SelectNext(TimeSpan.FromSeconds(1), bodyChannelAvailable: false).Selected);
        Assert.Equal(queued.Id, core.SelectNext(TimeSpan.FromSeconds(2), bodyChannelAvailable: true).Selected?.Id);
    }

    [Fact]
    public void HigherPriorityBodyActionCanInterruptAnInterruptibleAction()
    {
        var core = ReadyCore();
        var queued = Proposal("tilt", BehaviorPriority.UserDirect);
        core.Submit(queued, TimeSpan.Zero, out _);

        Assert.Equal(queued.Id, core.SelectNext(TimeSpan.Zero, bodyChannelAvailable: false,
            activeBodyPriority: BehaviorPriority.Autonomous, activeBodyInterruptible: true).Selected?.Id);
    }

    [Fact]
    public void NonInterruptibleOrEqualPriorityBodyActionRemainsQueued()
    {
        var core = ReadyCore();
        var queued = Proposal("tilt", BehaviorPriority.UserDirect);
        core.Submit(queued, TimeSpan.Zero, out _);
        Assert.Null(core.SelectNext(TimeSpan.Zero, bodyChannelAvailable: false,
            activeBodyPriority: BehaviorPriority.UserDirect, activeBodyInterruptible: true).Selected);
        Assert.Null(core.SelectNext(TimeSpan.Zero, bodyChannelAvailable: false,
            activeBodyPriority: BehaviorPriority.Autonomous, activeBodyInterruptible: false).Selected);
    }

    [Fact]
    public void ExpiredAndUnsupportedProposalsAreRejectedAndRemoved()
    {
        var core = ReadyCore();
        var expired = Proposal("tilt", BehaviorPriority.Reactive, ttl: TimeSpan.FromSeconds(1));
        var unsupported = Proposal("dance", BehaviorPriority.System);
        core.Submit(expired, TimeSpan.Zero, out _);
        core.Submit(unsupported, TimeSpan.Zero, out _);

        var result = core.SelectNext(TimeSpan.FromSeconds(1));

        Assert.Null(result.Selected);
        Assert.Contains(result.Rejected, item => item.ProposalId == expired.Id && item.Reason == BehaviorRejection.Expired);
        Assert.Contains(result.Rejected, item => item.ProposalId == unsupported.Id && item.Reason == BehaviorRejection.Unsupported);
        Assert.False(core.HasEligibleCandidate(TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void OfflineDropsQueuedWorkButKeepsFocusForRecovery()
    {
        var core = ReadyCore();
        core.SetWindowFocused(true, TimeSpan.Zero);
        core.Submit(Proposal("tilt", BehaviorPriority.UserRequested), TimeSpan.Zero, out _);
        core.SetOffline();
        core.SetAvailable(Capabilities, TimeSpan.FromSeconds(1));

        var recovered = core.SelectNext(TimeSpan.FromSeconds(1));

        Assert.Equal(BehaviorState.Focused, core.State);
        Assert.Equal(BehaviorChannel.Expression, recovered.Selected?.Actions[0].Channel);
        Assert.Equal("happy", recovered.Selected?.Actions[0].Name);
    }

    [Fact]
    public void EmptyAndZeroTtlProposalsAreRejectedAtSubmission()
    {
        var core = new BehaviorCore();
        var empty = Proposal("idle", BehaviorPriority.System) with { Actions = [] };
        var zeroTtl = Proposal("idle", BehaviorPriority.System) with { Ttl = TimeSpan.Zero };

        Assert.False(core.Submit(empty, TimeSpan.Zero, out var invalidReason));
        Assert.Equal(BehaviorRejection.Invalid, invalidReason);
        Assert.False(core.Submit(zeroTtl, TimeSpan.Zero, out var expiredReason));
        Assert.Equal(BehaviorRejection.Expired, expiredReason);
    }

    private static BehaviorCore ReadyCore()
    {
        var core = new BehaviorCore();
        core.SetAvailable(Capabilities, TimeSpan.Zero);
        return core;
    }

    private static BehaviorProposal Proposal(
        string name,
        BehaviorPriority priority,
        TimeSpan? cooldown = null,
        string cooldownKey = "tilt-rule",
        TimeSpan? ttl = null)
    {
        var isExpression = name == "happy";
        return new(
            Guid.NewGuid(),
            Guid.NewGuid(),
            [new(isExpression ? BehaviorChannel.Expression : BehaviorChannel.Body, name)],
            priority,
            Interruptible: true,
            cooldownKey,
            cooldown ?? TimeSpan.Zero,
            ttl ?? TimeSpan.FromSeconds(5));
    }
}
