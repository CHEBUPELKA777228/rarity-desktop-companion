using Rarity.Core.Animation;
using Xunit;

namespace Rarity.Tests;

public class FrameAnimationPlayerTests
{
    private static FrameAnimationClip Clip(AnimationPlaybackMode mode = AnimationPlaybackMode.Loop, int priority = 0,
        bool interruptible = true) => new("test", "Test", "Idle", 10,
        [new("1.png", 50), new("2.png", 150), new("3.png", 100)], mode, Priority: priority,
        Interruptible: interruptible, Markers: [new(1, "middle")]);

    [Fact]
    public void PerFrameDurationsAndMarkersAdvanceDeterministically()
    {
        var player = new FrameAnimationPlayer();
        Assert.True(player.Play(Clip(), 1));
        Assert.Equal(0, player.Advance(.049).FrameIndex);
        var update = player.Advance(.002);
        Assert.Equal(1, update.FrameIndex);
        Assert.Contains(update.FiredMarkers, marker => marker.Name == "middle");
        Assert.Equal(1, player.Advance(.148).FrameIndex);
        Assert.Equal(2, player.Advance(.002).FrameIndex);
    }

    [Fact]
    public void LoopAndOnceModesHandleTheEndOfAClip()
    {
        var player = new FrameAnimationPlayer();
        player.Play(Clip(AnimationPlaybackMode.Loop), 0);
        var looped = player.Advance(.301);
        Assert.False(looped.Completed);
        Assert.Equal(0, looped.FrameIndex);

        player.Play(Clip(AnimationPlaybackMode.Once), 0, force: true);
        var completed = player.Advance(.301);
        Assert.True(completed.Completed);
        Assert.Null(player.Clip);
    }

    [Fact]
    public void PauseResumeSeekAndStopKeepPlaybackStateConsistent()
    {
        var player = new FrameAnimationPlayer();
        player.Play(Clip(), 0);
        player.Pause();
        Assert.Equal(0, player.Advance(1).FrameIndex);
        player.Resume();
        Assert.True(player.SeekFrame(2));
        Assert.Equal(2, player.FrameIndex);
        player.Stop();
        Assert.Null(player.Clip);
        Assert.Equal(0, player.FrameIndex);
    }

    [Fact]
    public void PriorityAndInterruptibilityArbitrateNewClips()
    {
        var player = new FrameAnimationPlayer();
        Assert.True(player.Play(Clip(priority: 2), 2));
        Assert.False(player.Play(Clip(priority: 3, interruptible: true), 1));
        Assert.True(player.Play(Clip(priority: 3, interruptible: false), 3));
        Assert.False(player.Play(Clip(priority: 4), 4));
        Assert.True(player.Play(Clip(priority: 4), 4, force: true));
    }
}
