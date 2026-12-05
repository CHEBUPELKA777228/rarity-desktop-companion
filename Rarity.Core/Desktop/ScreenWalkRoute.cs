namespace Rarity.Core.Desktop;

public readonly record struct WalkLeg(int X, int Y, ScreenRect Bounds);

public static class ScreenWalkRoute
{
    public static IReadOnlyList<WalkLeg>? Plan(IReadOnlyList<ScreenRect> displays, ScreenRect origin,
        ScreenRect destination, int x, int y, int width, int height)
    {
        if (width <= 0 || height <= 0) return null;
        var target = destination.ClampWindow(x - width / 2, y - height / 2, width, height);
        var final = new WalkLeg(target.Left + width / 2, target.Top + height / 2, destination);
        if (origin == destination) return [final];

        var open = new Queue<ScreenRect>();
        var paths = new Dictionary<ScreenRect, (ScreenRect From, bool Horizontal, ScreenRect Corridor)>
        {
            [origin] = default,
        };
        open.Enqueue(origin);
        while (open.TryDequeue(out var from))
        {
            foreach (var next in displays)
            {
                if (paths.ContainsKey(next) || !TryJoin(from, next, width, height, out var horizontal, out var corridor)) continue;
                paths[next] = (from, horizontal, corridor);
                open.Enqueue(next);
            }
            if (paths.ContainsKey(destination)) break;
        }
        if (!paths.ContainsKey(destination)) return null;

        var route = new Stack<(ScreenRect To, ScreenRect From, bool Horizontal, ScreenRect Corridor)>();
        for (var next = destination; next != origin;)
        {
            var step = paths[next];
            route.Push((next, step.From, step.Horizontal, step.Corridor));
            next = step.From;
        }
        var result = new List<WalkLeg>();
        foreach (var step in route)
        {
            if (step.Horizontal)
            {
                var right = step.To.Left > step.From.Left;
                var crossingY = Math.Clamp(final.Y, step.Corridor.Top + height / 2, step.Corridor.Bottom - (height - height / 2));
                result.Add(new(right ? step.From.Right - (width - width / 2) : step.From.Left + width / 2, crossingY, step.From));
                result.Add(new(right ? step.To.Left + width / 2 : step.To.Right - (width - width / 2), crossingY, step.Corridor));
            }
            else
            {
                var down = step.To.Top > step.From.Top;
                var crossingX = Math.Clamp(final.X, step.Corridor.Left + width / 2, step.Corridor.Right - (width - width / 2));
                result.Add(new(crossingX, down ? step.From.Bottom - (height - height / 2) : step.From.Top + height / 2, step.From));
                result.Add(new(crossingX, down ? step.To.Top + height / 2 : step.To.Bottom - (height - height / 2), step.Corridor));
            }
        }
        result.Add(final);
        return result;
    }

    private static bool TryJoin(ScreenRect a, ScreenRect b, int width, int height, out bool horizontal, out ScreenRect corridor)
    {
        horizontal = a.Right == b.Left || b.Right == a.Left;
        if (horizontal)
        {
            corridor = new(Math.Min(a.Left, b.Left), Math.Max(a.Top, b.Top),
                Math.Max(a.Right, b.Right), Math.Min(a.Bottom, b.Bottom));
            return a.Width >= width && b.Width >= width && corridor.Height >= height;
        }
        corridor = new(Math.Max(a.Left, b.Left), Math.Min(a.Top, b.Top),
            Math.Min(a.Right, b.Right), Math.Max(a.Bottom, b.Bottom));
        return (a.Bottom == b.Top || b.Bottom == a.Top) && a.Height >= height && b.Height >= height && corridor.Width >= width;
    }
}
