namespace Rarity.Desktop.Animation;

internal static class IdleHeadMotion
{
    internal const int LookAround = 3;
    private readonly record struct Key(double Time, double Amount);
    private static readonly Key[][] Patterns =
    [
        [new(0, 0), new(.38, .38), new(.53, .38), new(1.02, 0)],
        [new(0, 0), new(.48, .72), new(.76, .72), new(1.36, 0)],
        [new(0, 0), new(.58, 1), new(.96, 1), new(1.64, 0)],
        [new(0, 0), new(.58, .91), new(1.17, .91), new(2.16, -1), new(2.87, -1), new(3.57, 0)]
    ];

    internal static double Duration(int pattern) => Patterns[pattern][^1].Time;

    internal static double Sample(int pattern, double time)
    {
        var keys = Patterns[pattern];
        for (var i = 1; i < keys.Length; i++)
        {
            var to = keys[i];
            if (time >= to.Time) continue;
            var from = keys[i - 1];
            var progress = Math.Clamp((time - from.Time) / (to.Time - from.Time), 0, 1);
            var eased = progress * progress * progress * (10 + progress * (-15 + progress * 6));
            return from.Amount + (to.Amount - from.Amount) * eased;
        }
        return 0;
    }
}
