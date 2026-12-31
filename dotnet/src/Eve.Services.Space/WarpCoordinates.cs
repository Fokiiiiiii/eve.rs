using Eve.Macho;
using Eve.Marshal;
using Eve.Space;

namespace Eve.Services.Space;

public readonly record struct WarpCoordinates(int SolarSystemId, double X, double Y, double Z)
{
    public IReadOnlyList<double>? Direction { get; init; }

    public double? Radius { get; init; }

    internal bool WithinSurfaceRange(WarpCoordinates other, double range)
    {
        var dx = X - other.X;
        var dy = Y - other.Y;
        var dz = Z - other.Z;
        var distance = Math.Sqrt(dx * dx + dy * dy + dz * dz);
        var reach = range + Math.Max(0, Radius ?? 0) + Math.Max(0, other.Radius ?? 0);
        return double.IsFinite(reach) && distance <= reach;
    }
}
