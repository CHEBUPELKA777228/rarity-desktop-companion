using Rarity.Core.World;
using Xunit;

namespace Rarity.Tests;

public class Transform2DTests
{
    [Fact]
    public void ParentTransformMapsPivotAndChildCoordinates()
    {
        var parent = Transform2D.Around(10, 20, 0, 0, 90);
        var child = Transform2D.Translation(5, 0);

        var point = (parent * child).Map(0, 0);

        Assert.Equal(30, point.X, 8);
        Assert.Equal(15, point.Y, 8);
    }

    [Fact]
    public void ScaleAndRotationComposeInExpectedOrder()
    {
        var transform = Transform2D.RotationDegrees(90) * Transform2D.Scale(2, 1);
        var point = transform.Map(3, 0);

        Assert.Equal(0, point.X, 8);
        Assert.Equal(6, point.Y, 8);
    }
}
