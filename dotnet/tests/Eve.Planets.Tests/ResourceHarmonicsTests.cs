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

    [Fact]
    public void An_installed_program_reduces_another_colonys_scan_and_quote_until_the_layer_recovers()
    {
        const int ecuType = 1, resource = 3;
        const long planet = 2, start = PlanetRules.Hour;
        var head = new Head(0, Math.PI / 2, Math.PI / 4);
        var baseline = new DirectionalField();
        var depletion = new ResourceDepletion(baseline, planet, start);
        var catalog = new PlanetCatalog(new Dictionary<int, TypeInfo>
        {
            [ecuType] = new(ecuType, PlanetGroups.Ecu, 0, 0, null,
                new Dictionary<int, double> { [PlanetAttr.EcuMaxVolume] = 10_000 }),
        }, new Dictionary<int, Schematic>());
        var first = new Colony(catalog, depletion, planet, 11, 1, 10) { CurrentSimTime = start };
        var second = new Pin { Id = 20, OwnerId = 20, TypeId = ecuType, Kind = PinKind.Ecu, Heads = [head] };
        first.Pins[10] = new Pin { Id = 10, OwnerId = 10, TypeId = ecuType, Kind = PinKind.Ecu, Heads = [head] };
        long Quote(IResourceField field) =>
            Colony.ProgramResult(catalog, field, planet, [second], second.Id, resource, [head], PlanetRules.RadiusMin).MaxValue;
        var before = Quote(baseline);

        first.InstallProgram(10, resource, PlanetRules.RadiusMin);

        var entry = Assert.Single(depletion.Events);
        var scan = new ResourceDepletion(baseline, planet, entry.ExpiryTime);
        scan.Load(depletion.Events);
        Assert.True(Quote(scan) < before);
        Assert.True(ResourceHarmonics.Project(scan, planet, resource, 4)[0] < ResourceHarmonics.Project(baseline, planet, resource, 4)[0]);
        var theta = Math.Tau - head.Longitude;
        Assert.Equal(entry.Strength, scan.PressureAt(planet, resource, theta, head.Latitude), 8);
        Assert.Equal(0, scan.PressureAt(planet, resource + 1, theta, head.Latitude));
        Assert.Equal(0, scan.PressureAt(planet + 1, resource, theta, head.Latitude));

        var recovering = new ResourceDepletion(baseline, planet, entry.ExpiryTime + 96 * PlanetRules.Hour);
        recovering.Load(depletion.Events);
        Assert.Equal(entry.Strength / Math.E, recovering.PressureAt(planet, resource, theta, head.Latitude), 8);
        Assert.InRange(Quote(recovering), Quote(scan) + 1, before - 1);

        var recovered = new ResourceDepletion(baseline, planet, entry.ExpiryTime + 5 * 96 * PlanetRules.Hour);
        recovered.Load(depletion.Events);
        Assert.Equal(before, Quote(recovered));
    }

    [Fact]
    public void A_staff_simulation_runs_back_to_back_programs_that_end_now()
    {
        const int resource = 3;
        const long planet = 2, now = 1_000 * PlanetRules.Hour, day = 24 * PlanetRules.Hour;
        var extractor = new TypeInfo(1, PlanetGroups.Ecu, 0, 0, null, new Dictionary<int, double> { [PlanetAttr.EcuMaxVolume] = 10 });
        var head = new Head(0, Math.PI / 2, Math.PI / 4);
        var depletion = new ResourceDepletion(new DirectionalField(), planet, now);

        depletion.Simulate(resource, extractor, 3 * day, [(head, 500, day, PlanetRules.RadiusMax)]);

        Assert.True(depletion.Changed);
        Assert.Equal([now - 2 * day, now - day, now], depletion.Events.Select(entry => entry.ExpiryTime));
        Assert.True(depletion.PressureAt(planet, resource, Math.Tau - head.Longitude, head.Latitude) > depletion.Events[2].Strength);

        var tooShort = new ResourceDepletion(new DirectionalField(), planet, now);
        tooShort.Simulate(resource, extractor, day - 1, [(head, 500, day, PlanetRules.RadiusMax)]);
        Assert.False(tooShort.Changed);
    }
}
