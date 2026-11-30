namespace Rarity.Core.World;

public readonly record struct Transform2D(double A, double B, double C, double D, double Tx, double Ty)
{
    public static Transform2D Identity => new(1, 0, 0, 1, 0, 0);
    public static Transform2D Translation(double x, double y) => new(1, 0, 0, 1, x, y);
    public static Transform2D Scale(double x, double y) => new(x, 0, 0, y, 0, 0);

    public static Transform2D RotationDegrees(double degrees)
    {
        var radians = degrees * Math.PI / 180;
        var cos = Math.Cos(radians);
        var sin = Math.Sin(radians);
        return new(cos, sin, -sin, cos, 0, 0);
    }

    public static Transform2D operator *(Transform2D m, Transform2D n) => new(
        m.A * n.A + m.C * n.B,
        m.B * n.A + m.D * n.B,
        m.A * n.C + m.C * n.D,
        m.B * n.C + m.D * n.D,
        m.A * n.Tx + m.C * n.Ty + m.Tx,
        m.B * n.Tx + m.D * n.Ty + m.Ty);

    public (double X, double Y) Map(double x, double y) => (A * x + C * y + Tx, B * x + D * y + Ty);

    public static Transform2D Around(double pivotX, double pivotY, double x, double y, double rotationDegrees, double scaleX = 1, double scaleY = 1) =>
        Translation(pivotX + x, pivotY + y) * RotationDegrees(rotationDegrees) * Scale(scaleX, scaleY) * Translation(-pivotX, -pivotY);
}
