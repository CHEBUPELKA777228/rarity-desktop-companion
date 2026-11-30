using Rarity.Core.Desktop;
using Xunit;

namespace Rarity.Tests;

public class WindowPlacementTests
{
    private static readonly DisplayWorkArea Primary = new("DISPLAY1", true, new(0, 0, 1920, 1040));
    private static readonly DisplayWorkArea Left = new("DISPLAY2", false, new(-1600, 0, 0, 900));

    [Fact]
    public void RestoreKeepsSavedPositionOnExistingMonitor()
    {
        var position = WindowPlacement.Restore(new(350, 240, "DISPLAY1"), 260, 325, [Primary, Left]);

        Assert.Equal(new WindowPosition(350, 240, "DISPLAY1"), position);
    }

    [Fact]
    public void RestoreClampsPositionAfterMonitorDisconnect()
    {
        var position = WindowPlacement.Restore(new(-1450, 700, "DISPLAY2"), 260, 325, [Primary]);

        Assert.Equal("DISPLAY1", position.MonitorDevice);
        Assert.InRange(position.Left, 0, 1920 - 260);
        Assert.InRange(position.Top, 0, 1040 - 325);
    }

    [Fact]
    public void KeepVisibleRelocatesWindowWhenItsDisplayIsRemoved()
    {
        var position = WindowPlacement.KeepVisible(new(-1500, 500, -1240, 825), 260, 325, [Primary]);

        Assert.Equal("DISPLAY1", position.MonitorDevice);
        Assert.Equal(0, position.Left);
        Assert.Equal(500, position.Top);
    }

    [Theory]
    [InlineData(100, 0, PointerGestureKind.Click)]
    [InlineData(700, 0, PointerGestureKind.Hold)]
    [InlineData(100, 8, PointerGestureKind.Drag)]
    public void PointerGestureClassificationPreventsDragFromBecomingClick(int heldMs, int deltaX, PointerGestureKind expected)
    {
        var actual = PointerGesture.Classify(10, 20, 10 + deltaX, 20, 8, 8, TimeSpan.FromMilliseconds(heldMs));

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void DoubleClickRequiresBothTimeAndDistanceBounds()
    {
        Assert.True(PointerGesture.IsDoubleClick(100, 100, 105, 104, 8, 8,
            TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(500)));
        Assert.False(PointerGesture.IsDoubleClick(100, 100, 120, 104, 8, 8,
            TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(500)));
        Assert.False(PointerGesture.IsDoubleClick(100, 100, 105, 104, 8, 8,
            TimeSpan.FromMilliseconds(600), TimeSpan.FromMilliseconds(500)));
    }
}
