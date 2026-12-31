using Eve.Planets;

namespace Eve.Planets.Tests;

public class SimulationTests
{
    [Fact]
    public void An_ecu_output_without_decay_or_noise_is_the_base_times_the_bar_width()
    {
        // barWidth = 300 s / 900 = 1/3; 1000 * 1/3 = 333
        var output = PlanetRules.EcuOutput(Fixtures.Now + 300 * PlanetRules.Sec, 1000, 300 * PlanetRules.Sec, Fixtures.Now, 0, 0);
        Assert.Equal(333, output);
    }

    [Fact]
    public void An_ecu_output_falls_as_its_program_decays()
    {
        var cycle = 300 * PlanetRules.Sec;
        var early = PlanetRules.EcuOutput(Fixtures.Now + cycle, 1000, cycle, Fixtures.Now, 0.012, 0);
        var late = PlanetRules.EcuOutput(Fixtures.Now + 40 * cycle, 1000, cycle, Fixtures.Now, 0.012, 0);
        Assert.True(early > late, $"early {early} late {late}");
    }

    [Fact]
    public void A_minimal_program_runs_four_quarter_hour_cycles()
    {
        var result = ProgramMath.Create(TestCatalog.PlanetId, TestCatalog.AqueousLiquids, [new Head(0, 0.5, 1.0)], 0.01, 0.5, 9.2,
            new TestCatalog.ConstantField(1.0), []);
        Assert.Equal(4, result.NumCycles);
        Assert.Equal(900 * PlanetRules.Sec, result.CycleTime);
        Assert.Equal(9, result.MaxValue);
    }

    [Fact]
    public void Two_heads_on_one_spot_overlap_and_yield_no_more_than_one_head()
    {
        var one = ProgramMath.Create(TestCatalog.PlanetId, 1, [new Head(0, 0.5, 1.0)], 0.01, 0.5, 9.2, new TestCatalog.ConstantField(1.0), []);
        var same = ProgramMath.Create(TestCatalog.PlanetId, 1, [new Head(0, 0.5, 1.0), new Head(1, 0.5, 1.0)], 0.01, 0.5, 9.2, new TestCatalog.ConstantField(1.0), []);
        var apart = ProgramMath.Create(TestCatalog.PlanetId, 1, [new Head(0, 0.5, 1.0), new Head(1, 0.5, 2.0)], 0.01, 0.5, 9.2, new TestCatalog.ConstantField(1.0), []);
        Assert.Equal(one.MaxValue, same.MaxValue);
        Assert.Equal(18, apart.MaxValue);
    }

    [Theory]
    [InlineData(1.0, 0.25)]
    [InlineData(25.0, 0.5)]
    [InlineData(50.0, 1.0)]
    [InlineData(100.0, 2.0)]
    public void Cycle_hours_double_at_the_client_breakpoints(double length, double hours) =>
        Assert.Equal(hours, PlanetRules.CycleHours(length));

    [Fact]
    public void A_colony_routes_four_extractor_cycles_and_transfers_the_stored_commodities()
    {
        const int resource = TestCatalog.AqueousLiquids;
        var colony = Fixtures.Chain();
        var pin = colony.Pins[3];
        var storage = colony.Pins[2];
        colony.ApplyCommands([
            new UpgradeCommandCenterCommand(1, 5),
            new CreatePinCommand(5, TestCatalog.Launchpad, 0.5, 1.03),
            new CreateLinkCommand(2, 5, TestCatalog.Link, 0),
        ], Fixtures.Ctx());

        // With base 9 and 15-minute cycles, the four bar heights using decay 0.012 and noise 0.8
        // are 9.418, 8.841, 8.738 and 8.637. The extractor outputs 33 units before routing.
        Assert.Equal(9, pin.QtyPerCycle);
        Assert.Equal(new long[] { 9, 8, 8, 8 }, Enumerable.Range(1, 4).Select(cycle =>
            PlanetRules.EcuOutput(Fixtures.Now + cycle * 15 * PlanetRules.Min, 9, 15 * PlanetRules.Min, Fixtures.Now, 0.012, 0.8)));

        // A 12,000 m³ store can hold 2,400,000 units at 0.005 m³ each. The route moves
        // three on the first cycle, two on the second and zero on the last two.
        storage.Contents[resource] = 2_399_995;
        colony.CreateRoute(100, [3, 2], resource, 3);
        colony.RunTo(Fixtures.Now + 15 * PlanetRules.Min + 1);
        Assert.Equal(2_399_998, storage.Contents[resource]);
        colony.RunTo(Fixtures.Now + PlanetRules.Hour + 1);
        Assert.Equal(2_400_000, storage.Contents[resource]);

        // 1,000 units take 5 m³. At 1,250 m³/hour, the transfer takes the five-minute minimum.
        var (time, sourceReady) = colony.ExpeditedTransfer([2, 5], new Dictionary<int, long> { [resource] = 1000 });
        Assert.Equal(5 * PlanetRules.Min, sourceReady - time);
        Assert.Equal(2_399_000, storage.Contents[resource]);

        colony.ImportToLaunchpad(5, resource, 100);
        colony.ExportFromLaunchpad(5, resource, 20);
        Assert.Equal(1080, colony.Pins[5].Contents[resource]);
        Assert.Equal((25d, 10d), Customs.Taxes(colony.Catalog, TestCatalog.Launchpad,
            new Dictionary<int, long> { [resource] = 100 }, new Dictionary<int, long> { [resource] = 20 }, 0.10));
    }

    [Fact]
    public void A_processor_consumes_its_inputs_and_produces_its_schematic_outputs()
    {
        var colony = Fixtures.Chain();
        colony.Pins[2].Contents[TestCatalog.AqueousLiquids] = 3000;
        colony.CreateRoute(101, [2, 4], TestCatalog.AqueousLiquids, 3000);
        colony.CreateRoute(102, [4, 2], TestCatalog.Water, 20);
        colony.RunTo(Fixtures.Now + 1 * PlanetRules.Hour);
        // the inputs were taken at the first run; the 20 units come out at the end of the first cycle (1800 s), and the second cycle ends after the hour
        Assert.Equal(0, colony.Pins[4].Contents.GetValueOrDefault(TestCatalog.AqueousLiquids));
        Assert.Equal(20, colony.Pins[2].Contents.GetValueOrDefault(TestCatalog.Water));
        Assert.Equal(0, colony.Pins[2].Contents.GetValueOrDefault(TestCatalog.AqueousLiquids));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void An_idle_processor_uses_inputs_imported_after_its_routes_were_submitted(int exportDelaySeconds)
    {
        const int input = TestCatalog.AqueousLiquids;
        const int product = TestCatalog.Water;
        const long padId = 2, processorId = 3;
        var colony = Fixtures.NewColony();
        colony.ApplyCommands(
        [
            new CreatePinCommand(1, TestCatalog.CommandCenter, 0.5, 1.0),
            new UpgradeCommandCenterCommand(1, 5),
            new CreatePinCommand(padId, TestCatalog.Launchpad, 0.5, 1.01),
            new CreatePinCommand(processorId, TestCatalog.Processor, 0.52, 1.01),
            new CreateLinkCommand(padId, processorId, TestCatalog.Link, 0),
            new SetSchematicCommand(processorId, TestCatalog.Schematic),
            new CreateRouteCommand(1, [padId, processorId], input, 3000),
            new CreateRouteCommand(2, [processorId, padId], product, 20),
        ], Fixtures.Ctx());

        var importTime = Fixtures.Now + 2 * PlanetRules.Hour;
        colony.RunTo(importTime);
        var processor = colony.Pins[processorId];
        Assert.Equal(0, processor.State);
        Assert.False(processor.HasReceivedInputs);
        Assert.False(processor.ReceivedInputsLastCycle);
        // Preserve the partial batch already in the observed idle processor.
        processor.Contents[input] = 20;

        colony.ImportToLaunchpad(padId, input, 6000);
        colony.RouteLaunchpadImports(padId, new Dictionary<int, long> { [input] = 6000 });
        colony.RunTo(importTime + exportDelaySeconds * PlanetRules.Sec);
        colony.ExportFromLaunchpad(padId, input, 20);
        if (exportDelaySeconds == 0)
        {
            Assert.Equal(3000, colony.Pins[padId].Contents[input]);
            Assert.Equal(3000, processor.Contents[input]);
            Assert.Equal(0, processor.State);
        }

        var loaded = ColonyDocument.FromJson(ColonyDocument.From(colony).ToJson())
            .ToColony(colony.Catalog, new TestCatalog.ConstantField(1));
        var pad = loaded.Pins[padId];
        var cycleEnd = importTime + PlanetRules.Hour / 2;
        loaded.RunTo(cycleEnd - 1);
        Assert.Equal(0, pad.Contents.GetValueOrDefault(product));

        loaded.RunTo(cycleEnd + 1);
        Assert.Equal(20, pad.Contents.GetValueOrDefault(product));
        Assert.Equal(0, pad.Contents.GetValueOrDefault(input));
        Assert.Equal(cycleEnd, loaded.Pins[processorId].LastRunTime);
    }

    [Fact]
    public void A_customs_import_fills_the_next_input_batch_while_the_processor_is_active()
    {
        var colony = Fixtures.Chain();
        const int input = TestCatalog.AqueousLiquids;
        colony.UpgradeCommandCenter(1, 5, Fixtures.Ctx());
        colony.CreatePin(5, TestCatalog.Launchpad, 0.5, 1.02, Fixtures.Ctx());
        colony.CreateLink(5, 4, TestCatalog.Link, 0);
        colony.Pins[5].Contents[input] = 3000;
        colony.CreateRoute(101, [5, 4], input, 3000);
        colony.RunTo(Fixtures.Now + PlanetRules.Sec);
        Assert.Equal(1, colony.Pins[4].State);

        colony.ImportToLaunchpad(5, input, 3000);
        colony.RouteLaunchpadImports(5, new Dictionary<int, long> { [input] = 3000 });
        var loaded = ColonyDocument.FromJson(ColonyDocument.From(colony).ToJson())
            .ToColony(colony.Catalog, colony.Field);

        Assert.Equal(3000, loaded.Pins[4].Contents[input]);
        Assert.Empty(loaded.Pins[5].Contents);
        Assert.Equal(Fixtures.Now, loaded.Pins[4].LastRunTime);
    }

    [Fact]
    public void A_week_of_colony_production_matches_short_steps_and_a_reload()
    {
        const int input = TestCatalog.AqueousLiquids, product = TestCatalog.Water;
        const long interval = PlanetRules.Hour / 4;
        var shortSteps = Fixtures.Chain();
        shortSteps.CreateLink(1, 2, TestCatalog.Link, 0);
        shortSteps.GmForceInstallProgram(3, input, interval, 7 * 24 * PlanetRules.Hour, 6000, 0.01);
        shortSteps.CreateRoute(101, [3, 2], input, 6000);
        shortSteps.CreateRoute(102, [2, 4], input, 3000);
        shortSteps.CreateRoute(103, [4, 2, 1], product, 20);

        Colony Reload(Colony original) => ColonyDocument.FromJson(ColonyDocument.From(original).ToJson())
            .ToColony(original.Catalog, original.Field);
        var oneStep = Reload(shortSteps);
        for (var hour = 1; hour <= 8 * 24; hour++)
        {
            shortSteps.RunTo(Fixtures.Now + hour * PlanetRules.Hour);
            if (hour == 4 * 24)
                shortSteps = Reload(shortSteps);
        }
        oneStep.RunTo(Fixtures.Now + 8 * 24 * PlanetRules.Hour);

        Assert.Equal(0, oneStep.Pins[3].State);
        Assert.Equal(2631, oneStep.Pins[1].Contents[product]);
        Assert.Equal(ColonyDocument.From(oneStep).ToJson(), ColonyDocument.From(shortSteps).ToJson());
    }

    [Fact]
    public void Calls_before_the_next_processor_cycle_do_not_repeat_a_partial_delivery()
    {
        var colony = Fixtures.Chain();
        const int input = TestCatalog.AqueousLiquids;
        colony.Pins[2].Contents[input] = 3000;
        colony.CreateRoute(101, [2, 4], input, 1000);
        colony.Pins[4].LastRunTime = Fixtures.Now;

        var once = ColonyDocument.FromJson(ColonyDocument.From(colony).ToJson())
            .ToColony(colony.Catalog, colony.Field);
        for (var second = 1; second <= 3; second++)
            colony.RunTo(Fixtures.Now + second * PlanetRules.Sec);
        once.RunTo(Fixtures.Now + 3 * PlanetRules.Sec);

        Assert.Equal(1000, colony.Pins[4].Contents[input]);
        Assert.Equal(2000, colony.Pins[2].Contents[input]);
        Assert.Equal(ColonyDocument.From(once).ToJson(), ColonyDocument.From(colony).ToJson());
    }
}
