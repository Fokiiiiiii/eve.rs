namespace Eve.Planets.Tests;

public sealed class LaunchPositionTests
{
    [Fact]
    public void Two_launches_from_one_planet_have_distinct_pickup_positions_at_the_same_altitude()
    {
        var body = new PlanetBody(1, 2, 3, 3_000_000, 1, 1.2e11, -2.3e10, 3.4e11);
        var random = new Random(17);
        var first = body.LaunchPosition(random);
        var second = body.LaunchPosition(random);
        Assert.NotEqual(first, second);
        foreach (var (x, y, z) in new[] { first, second })
        {
            var distance = Math.Sqrt(Math.Pow(x - body.X, 2) + Math.Pow(y - body.Y, 2) + Math.Pow(z - body.Z, 2));
            Assert.InRange(distance, 2 * body.Radius - 0.001, 2 * body.Radius + 0.001);
        }
    }
}
