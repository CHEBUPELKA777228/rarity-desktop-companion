namespace Rarity.Core.Desktop;

public enum PointerGestureKind { Click, DoubleClick, Hold, Drag }

public static class PointerGesture
{
    public static PointerGestureKind Classify(int startX, int startY, int endX, int endY,
        int dragThresholdX, int dragThresholdY, TimeSpan heldFor)
    {
        if (Math.Abs((long)endX - startX) >= Math.Max(1, dragThresholdX) ||
            Math.Abs((long)endY - startY) >= Math.Max(1, dragThresholdY))
            return PointerGestureKind.Drag;
        return heldFor.TotalMilliseconds >= 650 ? PointerGestureKind.Hold : PointerGestureKind.Click;
    }

    public static bool IsDoubleClick(int previousX, int previousY, int currentX, int currentY,
        int extentX, int extentY, TimeSpan elapsed, TimeSpan maximumInterval) =>
        elapsed >= TimeSpan.Zero && elapsed <= maximumInterval &&
        Math.Abs((long)currentX - previousX) < Math.Max(1, extentX) &&
        Math.Abs((long)currentY - previousY) < Math.Max(1, extentY);
}
