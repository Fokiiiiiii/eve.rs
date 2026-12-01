namespace Eve.Planets;

/// <summary>Projects the extractor's field onto the real spherical harmonics used by the survey.</summary>
public static class ResourceHarmonics
{
    public const int MaxBands = 30;
    private const int Samples = 64; // Resolves all orders through MaxBands - 1.
    private const double Step = Math.Tau / Samples;
    private static readonly double[,] Polar = BuildPolarWeights();
    private static readonly (double Sin, double Cos)[,] Azimuth = BuildAzimuth();

    public static float[] Project(IResourceField field, long planetId, int resourceTypeId, int bands)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(bands, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(bands, MaxBands);
        var sums = new double[bands * bands];
        Span<double> ring = stackalloc double[Samples];
        for (var row = 0; row < Samples; row++)
        {
            var polar = Math.PI * (row + 0.5) / Samples;
            for (var col = 0; col < Samples; col++)
                ring[col] = field.ValueAt(planetId, resourceTypeId, col * Step, polar);

            for (var order = 0; order < bands; order++)
            {
                double sine = 0, cosine = 0;
                for (var col = 0; col < Samples; col++)
                {
                    var angle = Azimuth[order, col];
                    sine += ring[col] * angle.Sin;
                    cosine += ring[col] * angle.Cos;
                }
                for (var degree = order; degree < bands; degree++)
                {
                    var center = degree * (degree + 1);
                    var weight = Polar[row, center + order];
                    sums[center + order] += weight * cosine;
                    if (order != 0) sums[center - order] += weight * sine;
                }
            }
        }
        return Array.ConvertAll(sums, value => (float)value);
    }

    private static (double, double)[,] BuildAzimuth()
    {
        var table = new (double, double)[MaxBands, Samples];
        for (var order = 0; order < MaxBands; order++)
        for (var col = 0; col < Samples; col++)
            table[order, col] = Math.SinCos(order * col * Step);
        return table;
    }

    private static double[,] BuildPolarWeights()
    {
        var table = new double[Samples, MaxBands * MaxBands];
        for (var row = 0; row < Samples; row++)
        {
            var angle = Math.PI * (row + 0.5) / Samples;
            var (sin, x) = Math.SinCos(angle);
            // Fejer quadrature integrates over x = cos(angle), including the spherical area element.
            var weight = 1.0;
            for (var k = 1; k <= Samples / 2; k++)
                weight -= 2 * Math.Cos(2 * k * angle) / (4 * k * k - 1);
            weight *= 2 * Step / Samples;

            // Associated Legendre recurrence, with the orthonormal real-basis scale.
            var diagonal = 1.0;
            var factorialRatio = 1.0;
            for (var order = 0; order < MaxBands; order++)
            {
                double previous = 0, current = diagonal, ratio = factorialRatio;
                for (var degree = order; degree < MaxBands; degree++)
                {
                    var norm = Math.Sqrt((order == 0 ? 1 : 2) * (2 * degree + 1) * ratio / (4 * Math.PI));
                    table[row, degree * (degree + 1) + order] = weight * norm * current;
                    (previous, current) = (current, ((2 * degree + 1) * x * current - (degree + order) * previous) / (degree - order + 1));
                    ratio *= (double)(degree + 1 - order) / (degree + 1 + order);
                }
                diagonal *= -(2 * order + 1) * sin;
                factorialRatio /= (2 * order + 1) * (2 * order + 2);
            }
        }
        return table;
    }
}
