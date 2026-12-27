using Eve.Dogma;
using Eve.Inventory;
using Eve.Services.Space.Scanning;
using Eve.Marshal;
using Eve.Ships;
using Xunit;

namespace Eve.Services.Space.Tests;

/// <summary>
/// tiers, and the engine's results (no database).
/// </summary>
public class ProbeScanMathTests
{
    private const double Au = ProbeScanMath.AuMeters;

    [Fact]
    public void Core_probes_scan_from_a_quarter_of_an_astronomical_unit_to_32_and_combat_probes_from_half_to_64()
    {

        Assert.Equal(0.25 * Au, ProbeScanMath.ScanRangeMeters(0.25, 2, 1), 0);
        Assert.Equal(32 * Au, ProbeScanMath.ScanRangeMeters(0.25, 2, 8), 0);
        Assert.Equal(0.5 * Au, ProbeScanMath.ScanRangeMeters(0.5, 2, 1), 0);
        Assert.Equal(64 * Au, ProbeScanMath.ScanRangeMeters(0.5, 2, 8), 0);
    }

    [Fact]
    public void A_probe_has_40_strength_at_the_base_range_and_the_wiki_minimum_of_42_with_astrometrics_one()
    {

        Assert.Equal(40, ProbeScanMath.StrengthAtStep(40, 2, 1, 0), 9);
        Assert.Equal(42, ProbeScanMath.StrengthAtStep(40, 2, 1, 5), 9);

        Assert.Equal(20, ProbeScanMath.StrengthAtStep(40, 2, 2, 0), 9);
    }

    [Fact]
    public void The_largest_deviation_follows_the_wiki_table_for_core_and_combat_probes()
    {

        Assert.Equal(0.1188, ProbeScanMath.MaxDeviationMeters(0.125, 0.25, 0.25 * Au, 0.95) / Au, 4);
        Assert.Equal(1.9, ProbeScanMath.MaxDeviationMeters(0.125, 0.25, 4 * Au, 0.95) / Au, 4);
        Assert.Equal(1.5, ProbeScanMath.MaxDeviationMeters(0.125, 0.25, 4 * Au, 0.75) / Au, 4);
        // a combat probe (0.25 AU at 0.5 AU) at 64 AU with astrometrics one: 30.4
        Assert.Equal(30.4, ProbeScanMath.MaxDeviationMeters(0.25, 0.5, 64 * Au, 0.95) / Au, 4);
    }

    [Fact]
    public void The_skills_change_the_deviation_and_the_duration_by_five_percent_a_level_each_as_the_wiki_and_the_SDE_give()
    {
        // SDE: Astrometrics and Astrometric Pinpointing carry maxScanDeviationModifier -5 a level; Astrometrics and Acquisition durationBonus -5 a level
        Assert.Equal(0.75, ProbeScanMath.DeviationFactor(-5, 5), 9);
        Assert.Equal(0.75, ProbeScanMath.DurationFactor(-5, 5), 9);
        Assert.Equal(1.0, ProbeScanMath.DurationFactor(0, 5), 9);
    }

    [Fact]
    public void A_probe_needs_no_more_than_the_signal_of_a_frigate_and_a_bigger_ship_is_easier()
    {
        // the Probe frigate: LADAR 9 points at a 38 m signature (SDE 208 to 211, 552): 9 / 38 x 20
        Assert.Equal(9.0 / 38 * 20, ProbeScanMath.RequiredStrength(9, 38), 9);
        Assert.True(ProbeScanMath.RequiredStrength(9, 400) < ProbeScanMath.RequiredStrength(9, 38));
        // no sensor reads as one point (EVE.js: the sensor strength is at least 1)
        Assert.Equal(1.0 / 38 * 20, ProbeScanMath.RequiredStrength(0, 38), 9);
    }

    [Fact]
    public void The_certainty_is_a_sphere_a_circle_two_dots_or_one_dot_by_the_number_of_probes_that_reach()
    {
        Assert.Equal(0.249, ProbeScanMath.Certainty([1]), 9);
        Assert.Equal(0.499, ProbeScanMath.Certainty([1, 1]), 9);
        Assert.Equal(0.9, ProbeScanMath.Certainty([1, 1, 1]), 9);
        Assert.Equal(1.0, ProbeScanMath.Certainty([1, 1, 1, 1]), 9);
        Assert.Equal(0, ProbeScanMath.Certainty([]));
    }

    [Fact]
    public void A_probe_reaches_only_within_its_range_and_less_as_it_is_further_or_weaker()
    {
        Assert.Equal(0, ProbeScanMath.Coverage(2_000, 1_000, 50, 4.7));
        Assert.Equal(1, ProbeScanMath.Coverage(0, 1_000, 50, 4.7), 9);
        // a strength of 3 against 4 needed, a quarter inside the range: 0.75 x 0.75
        Assert.Equal(0.5625, ProbeScanMath.Coverage(500, 1_000, 3, 4), 9);
        // a probe too weak for the target covers it by its strength ratio
        Assert.Equal(0.5, ProbeScanMath.Coverage(0, 1_000, 2, 4), 9);
    }

    [Fact]
    public void A_target_that_needs_no_strength_is_reached_by_any_probe_in_range()
    {
        // a wormhole signature (WormholeSites.ScanStrength 0): the strength term is 1, so the distance alone decides
        Assert.Equal(1, ProbeScanMath.Coverage(0, 1_000, 0, 0), 9);
        Assert.Equal(0.75, ProbeScanMath.Coverage(500, 1_000, 0, 0), 9);
        Assert.Equal(0, ProbeScanMath.Coverage(1_500, 1_000, 0, 0), 9);
    }

    [Theory]
    [InlineData(1, typeof(ProbeSphere))]
    [InlineData(2, typeof(ProbeCircle))]
    [InlineData(3, typeof(ProbePoints))]
    [InlineData(4, typeof(ProbePoint))]
    public void The_result_geometry_depends_on_probes_that_reach_the_target(int count, Type shape)
    {
        double[][] positions = [[200, 0, 0], [0, 200, 0], [-200, 0, 0], [0, -200, 0]];
        var probes = positions.Take(count).Select((position, index) =>
            new ScanProbe(index + 1, position, 1_000, 5, 50, true)).ToList();
        probes.Add(new ScanProbe(99, [2_000, 0, 0], 1_000, 5, 50, true));
        var target = new ScanTargetSite(123, 1, 1, 4, [0, 0, 0], 10, false);

        var result = Assert.Single(ProbeScanEngine.Compute(probes, [target], new Random(7)).Results);

        Assert.False(result.Perfect);
        Assert.IsType(shape, result.Geometry);
        var fields = Assert.IsType<PyDict>(Assert.IsType<PyObject>(Eve.Services.Space.SpaceProbeScans.ResultRow(result)).Args);
        PyValue Field(string name) => fields.Entries.Single(entry => Assert.IsType<PyStr>(entry.Key).Value == name).Value;
        Assert.Equal(new PyStr("123"), Field("id"));
        Assert.Equal(new PyLong(123), Field("itemID"));
        switch (result.Geometry)
        {
            case ProbeSphere sphere:
                Assert.IsType<PyReal>(Field("data"));
                Assert.Equal(positions[0], sphere.Center);
                Assert.InRange(sphere.Radius, 150, 250);
                break;
            case ProbeCircle circle:
                Assert.IsType<PyObject>(Field("data"));
                Assert.InRange(circle.Radius, 100, 200);
                Assert.Equal(1, ProbeScanMath.Distance(circle.Normal, [0, 0, 0]), 8);
                break;
            case ProbePoints points:
                Assert.Equal(2, Assert.IsType<PyList>(Field("data")).Items.Count);
                Assert.Equal(points.First[0], points.Second[0], 8);
                Assert.Equal(points.First[1], points.Second[1], 8);
                Assert.Equal(-points.First[2], points.Second[2], 8);
                Assert.NotEqual(points.First[2], points.Second[2]);
                break;
            case ProbePoint point:
                Assert.Equal(3, Assert.IsType<PyTuple>(Field("data")).Items.Count);
                Assert.InRange(ProbeScanMath.Distance(point.Position, target.Position), 0.001, 50);
                break;
        }
    }

    [Fact]
    public void Probe_destinations_outside_the_client_boundary_are_projected_onto_it()
    {
        double[] inside = [30 * Au, 40 * Au, 0];
        Assert.Same(inside, ProbeScanMath.ClampDestination(inside));
        var projected = ProbeScanMath.ClampDestination([156 * Au, 208 * Au, 0]);
        Assert.Equal(150, projected[0] / Au, 8);
        Assert.Equal(200, projected[1] / Au, 8);
        Assert.Same(projected, ProbeScanMath.ClampDestination(projected));
    }

    [Fact]
    public void Hull_skills_and_stacked_modules_can_resolve_a_level_five_signature()
    {
        const long pilot = 10, ship = 11;
        const int strength = 1371, bonus = 846;
        var modifyStrength = new Modifier(ModifierFunc.OwnerRequiredSkill, "charID", Operation.PostPercent,
            strength, bonus, SkillTypeId: 3412);
        TypeDef hull = new(1, 1, 6, new Dictionary<int, double> { [bonus] = 37.5 }, [1]);
        TypeDef skill = new(2, 2, 16, new Dictionary<int, double> { [bonus] = 25 }, [1]);
        TypeDef module = new(3, 3, 7, new Dictionary<int, double> { [bonus] = 10 }, [2]);
        TypeDef probe = new(4, 479, 8, new Dictionary<int, double> { [strength] = 44, [182] = 3412 }, []);
        var statics = new DogmaStatic([new(strength, "baseSensorStrength", 0, false, true, 0)],
            [new(1, "passive", EffectDef.Passive, [modifyStrength]), new(2, "online", EffectDef.Online, [modifyStrength])],
            [hull, skill, module, probe]);
        var world = new DogmaWorld(statics, pilot, ship);
        world.Add(new DogmaItem(pilot, 0, pilot, ship));
        world.Add(new DogmaItem(ship, hull.TypeId, pilot, 0));
        world.Add(new DogmaItem(12, skill.TypeId, pilot, pilot, ShipSnapshot.SkillFlag));
        world.Add(new DogmaItem(13, skill.TypeId, pilot, pilot, ShipSnapshot.SkillFlag));
        world.Add(new DogmaItem(14, module.TypeId, pilot, ship, 19, ItemState.Online));
        world.Add(new DogmaItem(15, module.TypeId, pilot, ship, 20, ItemState.Online));
        var snapshot = new ShipSnapshot
        {
            Character = null!,
            Ship = new Item(ship, hull.TypeId, pilot, 0, 0, 1, true, null),
            Fitted = [], Skills = [], World = world,
        };
        var target = new ScanTargetSite(100, 1, 1, 3, [0, 0, 0], ProbeScanMath.SignatureStrength(5), true);
        double[][] positions = [[150, 150, 0], [-150, 150, 0], [-150, -150, 0], [150, -150, 0]];
        ScanResultRow Scan(double signal) => Assert.Single(ProbeScanEngine.Compute(
            positions.Select((position, i) => new ScanProbe(i, position, 1_000, signal, 50, false)).ToArray(), [target], new Random(7)).Results);

        Assert.False(Scan(44 * 1.5).Perfect);
        var profile = ProbeScanProfile.Read(statics, probe, snapshot);
        var moduleFactor = 1.1 * (1 + 0.1 * Math.Exp(-Math.Pow(1 / 2.67, 2)));
        Assert.Equal(44 * 1.375 * 1.25 * 1.25 * moduleFactor, profile.Strength, 8);
        Assert.Equal((moduleFactor - 1) * 100, profile.Bonuses.Strength.Modules, 8);
        var resolved = Scan(profile.Strength);
        Assert.True(resolved.Perfect);
        Assert.Equal(target.Position, resolved.Position);
    }

    private sealed class FixedSites(params ScanTargetSite[] sites) : ICosmicSiteSource
    {
        public Task<IReadOnlyList<ScanTargetSite>> SitesInAsync(int solarSystemId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ScanTargetSite>>(sites);
    }

    private static double[] Vector(Eve.Marshal.PyValue value) =>
        [.. Assert.IsType<Eve.Marshal.PyTuple>(value).Items.Select(item => Assert.IsType<Eve.Marshal.PyReal>(item).Value)];

    [Fact]
    public async Task The_signal_tracker_exposes_a_stable_hint_and_keeps_unscanned_signature_details_hidden()
    {
        double[] first = [1.5e11, -2.0e10, 3.5e11], second = [-4.0e11, 1.0e9, 7.0e10];
        var scans = new Eve.Services.Space.SpaceProbeScans(null!, null!, null!, null!, null!, null!, () => 0,
            new FixedSites(
                new ScanTargetSite(7001, 19728, 502, 3, first, 0, true, Code: "ABC-123",
                    DungeonId: 5164, ArchetypeId: 3),
                new ScanTargetSite(7002, 19728, 502, 3, second, 0, true, Code: "XYZ-987")));

        var state = await scans.ReadSignalTrackerSignaturesAsync(30_000_142, CancellationToken.None);
        var again = await scans.ReadSignalTrackerSignaturesAsync(30_000_142, CancellationToken.None);

        Eve.Marshal.PyValue Field(Eve.Marshal.PyDict dict, long id, string name) =>
            ((Eve.Marshal.PyDict)((Eve.Marshal.PyObject)dict.Entries.Single(
                entry => entry.Key == new Eve.Marshal.PyLong(id)).Value).Args)
                .Entries.Single(field => field.Key == new Eve.Marshal.PyStr(name)).Value;
        double[] Told(Eve.Marshal.PyDict dict, long id) => Vector(Field(dict, id, "position"));

        Assert.Equal(new Eve.Marshal.PyStr("ABC-123"), Field(state, 7001, "targetID"));
        Assert.Same(Eve.Marshal.PyNone.Instance, Field(state, 7001, "dungeonID"));
        Assert.Same(Eve.Marshal.PyNone.Instance, Field(state, 7001, "archetypeID"));
        foreach (var (id, place) in new[] { (7001L, first), (7002L, second) })
        {
            var hint = Told(state, id);
            var away = ProbeScanMath.Distance(hint, place);
            Assert.InRange(away, 0.35 * 4 * Au - 1, 4 * Au + 1);
            Assert.Equal(hint, Told(again, id));
        }
        Assert.NotEqual(Told(state, 7001), Told(state, 7002));
        Assert.NotEqual(
            ProbeScanMath.Distance(Told(state, 7001), first).ToString("R"),
            ProbeScanMath.Distance(Told(state, 7002), second).ToString("R"));
    }
}
