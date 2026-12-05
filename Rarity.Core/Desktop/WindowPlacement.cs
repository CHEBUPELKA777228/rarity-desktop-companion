namespace Rarity.Core.Desktop;

/// <summary>Physical-pixel screen/work-area bounds reported by Windows.</summary>
public readonly record struct ScreenRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Math.Max(0, Right - Left);
    public int Height => Math.Max(0, Bottom - Top);
    public bool IsEmpty => Width == 0 || Height == 0;
    public bool Intersects(ScreenRect other) => Left < other.Right && Right > other.Left && Top < other.Bottom && Bottom > other.Top;

    public ScreenRect ClampWindow(int left, int top, int width, int height)
    {
        var boundedLeft = Math.Clamp(left, Left, Math.Max(Left, Right - width));
        var boundedTop = Math.Clamp(top, Top, Math.Max(Top, Bottom - height));
        return new(boundedLeft, boundedTop, boundedLeft + width, boundedTop + height);
    }

    public long DistanceSquaredTo(int x, int y)
    {
        var dx = x < Left ? (long)Left - x : x > Right ? (long)x - Right : 0;
        var dy = y < Top ? (long)Top - y : y > Bottom ? (long)y - Bottom : 0;
        return dx * dx + dy * dy;
    }
}

public sealed record DisplayWorkArea(string DeviceName, bool IsPrimary, ScreenRect Bounds);
public sealed record SavedWindowPosition(int Left, int Top, string? MonitorDevice, bool FittedViewport = false);
public sealed record WindowPosition(int Left, int Top, string MonitorDevice);

public static class WindowPlacement
{
    public static WindowPosition Restore(SavedWindowPosition? saved, int width, int height,
        IReadOnlyList<DisplayWorkArea> displays)
    {
        if (displays.Count == 0) throw new ArgumentException("At least one display is required.", nameof(displays));

        DisplayWorkArea target;
        int left;
        int top;
        if (saved is null)
        {
            target = displays.FirstOrDefault(display => display.IsPrimary) ?? displays[0];
            left = target.Bounds.Right - width - 24;
            top = target.Bounds.Bottom - height - 48;
        }
        else
        {
            var centerX = saved.Left + width / 2;
            var centerY = saved.Top + height / 2;
            target = displays.FirstOrDefault(display => string.Equals(display.DeviceName, saved.MonitorDevice, StringComparison.OrdinalIgnoreCase))
                ?? displays.OrderBy(display => display.Bounds.DistanceSquaredTo(centerX, centerY)).First();
            left = saved.Left;
            top = saved.Top;
        }

        var bounded = target.Bounds.ClampWindow(left, top, width, height);
        // Positions from a removed monitor are clamped onto the nearest remaining display.
        if (saved is not null && !target.Bounds.Intersects(new ScreenRect(left, top, left + width, top + height)))
        {
            var centerX = left + width / 2;
            var centerY = top + height / 2;
            target = displays.OrderBy(display => display.Bounds.DistanceSquaredTo(centerX, centerY)).First();
            bounded = target.Bounds.ClampWindow(target.Bounds.Right - width, target.Bounds.Bottom - height, width, height);
        }

        return new(bounded.Left, bounded.Top, target.DeviceName);
    }

    public static WindowPosition KeepVisible(ScreenRect current, int width, int height,
        IReadOnlyList<DisplayWorkArea> displays)
    {
        if (displays.Count == 0) throw new ArgumentException("At least one display is required.", nameof(displays));
        var target = displays.FirstOrDefault(display => display.Bounds.Intersects(current))
            ?? displays.OrderBy(display => display.Bounds.DistanceSquaredTo(current.Left + width / 2, current.Top + height / 2)).First();
        var bounded = target.Bounds.ClampWindow(current.Left, current.Top, width, height);
        return new(bounded.Left, bounded.Top, target.DeviceName);
    }
}
