using Rarity.Core.Runtime;
using Xunit;

namespace Rarity.Tests;

public class CharacterRuntimeTests
{
    [Fact]
    public void BodyClipAnimatesPivotAndFadesBackToIdle()
    {
        var clip = new AnimationClip(1000, true, [new AnimationTrack("head", "rotation_deg", [
            new(0, -8, "sine_in_out"), new(500, 8, "sine_in_out"), new(1000, -8)])]);
        var runtime = new CharacterRuntime(new Dictionary<string, AnimationClip> { ["tilt"] = clip }, [], seed: 7);
        runtime.PlayBody("tilt");
        runtime.Update(.1);
        Assert.NotEqual(0, runtime.Poses["head"].RotationDegrees);

        for (var i = 0; i < 20; i++) runtime.Update(.1);
        Assert.Null(runtime.ActiveBodyClip);
        Assert.Equal(0, runtime.Poses["head"].RotationDegrees, 5);
    }

    [Fact]
    public void HeadGestureBlendsWithGazeInsteadOfStackingRotations()
    {
        var clip = new AnimationClip(1000, true, [new AnimationTrack("head", "rotation_deg", [
            new(0, 6), new(1000, 6)])]);
        var runtime = new CharacterRuntime(new Dictionary<string, AnimationClip> { ["tilt"] = clip }, [], seed: 31);
        for (var i = 0; i < 40; i++) runtime.Update(.1, 1, 0);
        Assert.True(runtime.Poses["head"].RotationDegrees > 1);

        runtime.PlayBody("tilt");
        for (var i = 0; i < 5; i++) runtime.Update(.1, 1, 0);

        Assert.Equal(2.2, runtime.Poses["head"].RotationDegrees, 5);
    }

    [Fact]
    public void AmbientControllerProducesBodyAndExpressionEventsAndTracksMouseLook()
    {
        var runtime = new CharacterRuntime(new Dictionary<string, AnimationClip>
        {
            ["tilt"] = new AnimationClip(10, false, [])
        }, ["happy", "sad"], seed: 42);
        var sawBody = false;
        var sawExpression = false;
        for (var i = 0; i < 5000 && (!sawBody || !sawExpression); i++)
        {
            runtime.Update(.1, .5, -.25);
            var action = runtime.TakeAmbientAction();
            sawBody |= action == "tilt";
            sawExpression |= action is "happy" or "sad";
        }

        Assert.True(sawBody);
        Assert.True(sawExpression);
        Assert.InRange(runtime.Poses["pupil"].X, -5, 5);
        Assert.InRange(runtime.Poses["pupil"].Y, -4, 4);
    }

    [Fact]
    public void ClipJsonLoadsTracksAndEasing()
    {
        var clip = CharacterRuntime.ParseClip("""{"duration_ms":1800,"loop":true,"tracks":[{"node":"head","prop":"rotation_deg","keys":[{"t":0,"v":-7,"ease":"sine_in_out"},{"t":900,"v":7},{"t":1800,"v":-7}]}]}""");

        Assert.Equal(1800, clip.DurationMs);
        Assert.True(clip.Loop);
        Assert.Equal("head", Assert.Single(clip.Tracks).Node);
        Assert.Equal(3, clip.Tracks[0].Keys.Count);
    }

    [Fact]
    public void WalkActionAdvancesSourceFramesAndReturnsToIdle()
    {
        var runtime = new CharacterRuntime(new Dictionary<string, AnimationClip>(), [], seed: 9);
        runtime.PlayBody("walk");
        var direction = runtime.WalkDirection;

        runtime.Update(.1);
        Assert.True(runtime.IsWalking);
        Assert.Equal(direction, runtime.WalkDirection);
        Assert.Equal(0, runtime.WalkFrame);
        Assert.Equal(0, runtime.Poses["front_leg_near"].RotationDegrees);
        Assert.Equal(0, runtime.Poses["front_leg_far"].RotationDegrees);

        runtime.Update(.1);
        runtime.Update(.1);
        Assert.Equal(2, runtime.WalkFrame);

        for (var i = 0; i < 70; i++) runtime.Update(.1);
        Assert.False(runtime.IsWalking);
        Assert.Null(runtime.ActiveBodyClip);
    }

    [Fact]
    public void HeldWalkRemainsActiveForPreviewUntilExplicitlyStopped()
    {
        var runtime = new CharacterRuntime(new Dictionary<string, AnimationClip>(), [], seed: 17);
        runtime.PlayBody("walk", hold: true);
        for (var i = 0; i < 100; i++) runtime.Update(.1);

        Assert.True(runtime.IsWalking);
        Assert.Equal("walk", runtime.ActiveBodyClip);
        runtime.ClearBodyAction();
        Assert.False(runtime.IsWalking);
        Assert.Null(runtime.ActiveBodyClip);
    }

    [Fact]
    public void AmbientWalkIsScheduledWithinTheShortenedInterval()
    {
        var runtime = new CharacterRuntime(new Dictionary<string, AnimationClip>(), [], seed: 15);
        string? action = null;
        for (var i = 0; i < 360 && action is null; i++)
        {
            runtime.Update(.1);
            action = runtime.TakeAmbientAction();
        }

        Assert.Equal("walk", action);
    }

    [Fact]
    public void NearbyCursorMovesGazeTowardPointer()
    {
        var runtime = new CharacterRuntime(new Dictionary<string, AnimationClip>(), [], seed: 3);
        for (var i = 0; i < 20; i++) runtime.Update(.05, .8, -.4);

        Assert.True(runtime.Poses["pupil"].X > 1.5);
        Assert.True(runtime.Poses["pupil"].Y < -0.7);
        Assert.True(runtime.Poses["head"].RotationDegrees > 0);
    }

    [Fact]
    public void DragPauseFreezesWalkAndResumesItAfterRelease()
    {
        var runtime = new CharacterRuntime(new Dictionary<string, AnimationClip>(), [], seed: 23);
        runtime.PlayBody("walk");
        runtime.SetWalkPaused(true);
        for (var i = 0; i < 100; i++) runtime.Update(.1);

        Assert.False(runtime.IsWalking);
        Assert.True(runtime.HasWalkPose);
        Assert.Equal("walk", runtime.ActiveBodyClip);
        var pausedFrame = runtime.WalkFrame;
        runtime.SetWalkPaused(false);
        runtime.Update(.1);
        runtime.Update(.1);
        Assert.True(runtime.IsWalking);
        Assert.True(runtime.WalkFrame > pausedFrame);
    }

    [Fact]
    public void BlinkProgressUsesTheConfiguredSourceSequenceDuration()
    {
        var runtime = new CharacterRuntime(new Dictionary<string, AnimationClip>(), [], seed: 11, blinkDurationMs: 700);
        for (var i = 0; i < 1000 && runtime.BlinkProgress is null; i++) runtime.Update(.01);
        Assert.NotNull(runtime.BlinkProgress);
        var start = runtime.BlinkProgress!.Value;
        runtime.Update(.1);
        Assert.True(runtime.BlinkProgress > start);

        for (var i = 0; i < 10 && runtime.BlinkProgress is not null; i++) runtime.Update(.1);
        Assert.Null(runtime.BlinkProgress);
    }
}
