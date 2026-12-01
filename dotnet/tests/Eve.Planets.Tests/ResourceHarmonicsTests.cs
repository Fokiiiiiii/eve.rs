using Eve.Planets;

namespace Eve.Planets.Tests;

public class ResourceHarmonicsTests
{
    private sealed class DirectionalField : IResourceField
    {
        public double ValueAt(long planetId, int resourceTypeId, double theta, double phi) =>
            1 + 0.1 * planetId * Math.Sin(phi) * Math.Sin(theta)
              + 0.1 * resourceTypeId * Math.Sin(phi) * Math.Cos(theta) + 0.2 * Math.Cos(phi)
              + 0.1 * Math.Pow(Math.Sin(phi), 2) * Math.Sin(2 * theta);
    }

    [Fact]
    public void Scan_preserves_field_strength_orientation_and_shared_bands_at_higher_resolution()
    {
        var field = new DirectionalField();
        var coarse = ResourceHarmonics.Project(field, 2, 3, 2);
        var fine = ResourceHarmonics.Project(field, 2, 3, 30);
        Assert.Equal(900, fine.Length);
        Assert.Equal(coarse, fine[..4]);

        // Analytic projections of the constant and Cartesian y, z, x onto degrees 0 and 1.
        var scale = Math.Sqrt(4 * Math.PI / 3);
        Assert.Equal(Math.Sqrt(4 * Math.PI), coarse[0], 6);
        Assert.Equal(-0.2 * scale, coarse[1], 6);
        Assert.Equal(0.2 * scale, coarse[2], 6);
        Assert.Equal(-0.3 * scale, coarse[3], 6);
        // The azimuthal second harmonic is invisible in the coarse scan.
        Assert.Equal(0.1 * Math.Sqrt(16 * Math.PI / 15), fine[4], 6);
        Assert.All(fine[5..], coefficient => Assert.InRange(coefficient, -1e-6f, 1e-6f));
    }
}
