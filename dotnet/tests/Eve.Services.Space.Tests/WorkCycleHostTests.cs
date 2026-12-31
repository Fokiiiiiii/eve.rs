using Eve.Services.Core;
using Eve.Ships;
using Eve.Macho;
using Eve.Marshal;
using Eve.Space;

namespace Eve.Services.Space.Tests;

/// <summary>
/// PostgreSQL (so a repeat is answered from it after a restart), and a module the simulation ends is taken out of the ship the host sends (FP-C1).
/// </summary>
public class WorkCycleHostTests
{
    private const byte Mine = SimDroneCommands.MineRepeatedly;

    [PgFact]
    public async Task A_module_cycle_for_a_module_that_is_not_running_is_refused_as_not_controlled()
    {
        await using var rig = await Rig.CreateAsync();
        var (flying, rock) = await MiningPilotAsync(rig);

        var result = await SettleAsync(rig, ModuleCycle(flying, flying.Module, rock, 1));

        Assert.False(result.Accepted);
        Assert.Equal("NOT_CONTROLLED", result.Reason);
    }

    [PgFact]
    public async Task A_module_cycle_from_a_session_that_is_not_in_space_is_refused_as_no_pilot()
    {
        await using var rig = await Rig.CreateAsync();

        var result = await SettleAsync(rig, new SimModuleWorkCycle(999, 1, 2, 3, 4, 5, 6, Mine, 20, 1.0, 0.1, 0.05, 2.0, 0, 0.25, 0.5, 0.75));

        Assert.Equal("NO_PILOT", result.Reason);
    }

    [PgFact]
    public async Task A_module_cycle_whose_target_is_not_there_is_refused_as_no_target()
    {
        await using var rig = await Rig.CreateAsync();
        var (flying, _) = await MiningPilotAsync(rig);
        StartModule(rig, flying);

        var result = await SettleAsync(rig, ModuleCycle(flying, flying.Module, 987_654_321, 2));

        Assert.Equal("NO_TARGET", result.Reason);
    }

    [PgFact]
    public async Task Mining_outside_the_one_meter_tolerance_is_refused_before_start_and_inside_it_pays_yield()
    {
        await using var rig = await Rig.CreateAsync();
        var (flying, rock) = await MiningPilotAsync(rig, asteroidQuantity: 1000);
        var snapshot = Assert.IsType<ShipSnapshot>(await rig.Ships.LoadAsync(flying.Character));
        var range = snapshot.World.Get(flying.Module, 54);
        rig.Sim.MeasureAnswer = range + 1.01;

        var result = await rig.Space.ActivateAsync(flying.Session, flying.Module, "miningLaser", rock, 1000, CancellationToken.None);

        var refused = Assert.IsType<ModuleResult>(result);
        Assert.Equal("TARGET_OUT_OF_RANGE", refused.Reason);
        Assert.Equal("miningLaser", refused.EffectName);
        Assert.Equal(range, refused.DesiredRange);
        Assert.Equal(range + 1.01, refused.ActualDistance);
        Assert.Equal((await rig.Items.GetAsync(rock))!.TypeId, refused.TargetType);
        Assert.DoesNotContain(rig.Sim.Heard, message => message is SimActivate);

        rig.Sim.MeasureAnswer = range + 1;
        StartModule(rig, flying);
        var cycle = await SettleAsync(rig, ModuleCycle(flying, flying.Module, rock, 1));
        Assert.True(cycle.Accepted, cycle.Reason);
        Assert.True(cycle.DeliveredUnits > 0);
    }

    [PgFact]
    public async Task A_module_cycle_whose_rock_is_beyond_the_module_reach_is_refused_as_out_of_range()
    {
        await using var rig = await Rig.CreateAsync();
        var (flying, rock) = await MiningPilotAsync(rig);
        StartModule(rig, flying);
        rig.Sim.MeasureAnswer = 1e9;

        var result = await SettleAsync(rig, ModuleCycle(flying, flying.Module, rock, 3));

        Assert.Equal("OUT_OF_RANGE", result.Reason);
    }

    [PgFact]
    public async Task A_mining_cycle_uses_the_range_of_the_current_fleet_boost()
    {
        await using var rig = await Rig.CreateAsync();
        var (flying, rock) = await MiningPilotAsync(rig, asteroidQuantity: 1000);
        StartModule(rig, flying);
        var snapshot = Assert.IsType<ShipSnapshot>(await rig.Ships.LoadAsync(flying.Character));
        var range = snapshot.World.Get(flying.Module, 54);
        Assert.True(range > 0);
        rig.Sim.MeasureAnswer = range * 1.1;

        Assert.Equal("OUT_OF_RANGE", (await SettleAsync(rig, ModuleCycle(flying, flying.Module, rock, 301))).Reason);

        rig.Space.Buffs.Apply(snapshot.Ship.Id, rig.Statics.BuffCollections[23], 20, rig.Now, 60_000);
        var boosted = await SettleAsync(rig, ModuleCycle(flying, flying.Module, rock, 302));
        Assert.True(boosted.Accepted, boosted.Reason);
        Assert.True(boosted.DeliveredUnits > 0);

        rig.Now += 60_001;
        Assert.Equal("OUT_OF_RANGE", (await SettleAsync(rig, ModuleCycle(flying, flying.Module, rock, 303))).Reason);
        Assert.Equal(boosted.UnitsRemaining, (await rig.Items.GetAsync(rock))!.Quantity);
    }

    [PgFact]
    public async Task A_cloud_that_ignores_mining_waste_only_loses_the_yield_reported_to_the_client_and_ledger()
    {
        await using var rig = await Rig.CreateAsync();
        var cloudType = await TypeIdAsync(rig, "Chartreuse Cytoserocin");
        var minerType = await TypeIdAsync(rig, "Gas Cloud Scoop II");
        var (flying, cloud) = await MiningPilotAsync(rig, asteroidQuantity: 1000,
            asteroidTypeId: cloudType, minerTypeId: minerType);
        var facts = await MiningFactsAsync(rig);
        StartModule(rig, flying);

        var result = await SettleAsync(rig, ModuleCycle(flying, flying.Module, cloud, 304,
            miningAmountM3: 100, wasteProbability: 34, critProbability: 0, wasteRoll: 0));
        await rig.Events.PumpAsync();

        Assert.True(result.Accepted, result.Reason);
        Assert.True(result.DeliveredUnits > 0);
        Assert.Equal(1000 - result.DeliveredUnits, (await rig.Items.GetAsync(cloud))!.Quantity);
        var notice = SingleOreMinedNotice(flying);
        Assert.Equal(result.DeliveredUnits, Number(notice, "quantity_removed"));
        Assert.Equal(0, Number(notice, "amountWasted"));
        Assert.Equal(0, Assert.Single(facts).QuantityWasted);
    }

    [PgFact]
    public async Task A_module_cycle_in_reach_is_granted_its_yield_from_the_rock_and_recorded()
    {
        await using var rig = await Rig.CreateAsync();
        var (flying, rock) = await MiningPilotAsync(rig);
        StartModule(rig, flying);
        var before = (await rig.Items.GetAsync(rock))!.Quantity;

        var result = await SettleAsync(rig, ModuleCycle(flying, flying.Module, rock, 4));

        Assert.True(result.Accepted, result.Reason);
        Assert.True(result.DeliveredUnits > 0, $"{result.DeliveredUnits}");
        Assert.Equal(result.UnitsRemaining, (await rig.Items.GetAsync(rock))!.Quantity);
        Assert.True(result.UnitsRemaining < before);
        var recorded = await new PgWorkCycleLedger(rig.Source, rig.SpaceSchema).LastAsync(flying.Module);
        Assert.Equal(4L, recorded?.CycleId);
        Assert.True(recorded?.Accepted);
        Assert.Equal(result.DeliveredUnits, recorded?.DeliveredUnits);
    }

    [PgFact]
    public async Task Character_logs_include_depleted_and_hold_limited_deliveries_before_the_event_pump_and_only_once()
    {
        await using var rig = await Rig.CreateAsync();
        var (flying, rock) = await MiningPilotAsync(rig, asteroidQuantity: 23);
        var ore = await TypeIdAsync(rig, "Veldspar");
        await LeaveHoldUnitsAsync(rig, flying, 182, ore, 100);
        var next = await rig.Ships.CreateAsteroidAsync(ore, flying.System, 0, 1000, [0d, 0d, 0d], [0d, 0d, 1d], 10d, rig.SpaceItems);
        var recorder = new Eve.Host.MiningLedgerRecorder(rig.SpaceSchema);
        rig.Events.Subscribe("mining.ledger", [OreMinedEvent.Topic], recorder.RecordAsync);
        await rig.Events.PumpAsync();
        var reads = MiningLedgerQueries.Register(new Eve.ReadSide.ReadSide(rig.Source,
            new Dictionary<string, string> { [MiningLedgerQueries.SpaceSchema] = rig.SpaceSchema }));
        var service = new CharacterMiningLedgerService(reads, () => MiningLedgerStore.FileTimeOf(rig.Now));

        async Task<long[]> QuantitiesAsync()
        {
            var result = await service.CallAsync(new ServiceCall { Method = "GetCharacterLogs", Args = [], Session = flying.Session });
            return Assert.IsType<PyList>(result).Items.Select(row =>
                Number(Assert.IsType<PyDict>(Assert.IsType<PyObject>(row).Args), "quantity")).ToArray();
        }

        StartModule(rig, flying);
        var last = await SettleAsync(rig, ModuleCycle(flying, flying.Module, rock, 1, wasteProbability: 0, critProbability: 0));
        Assert.Equal((0L, 23L), (last.UnitsRemaining, last.DeliveredUnits));
        Assert.Equal(new long[] { 23 }, await QuantitiesAsync());

        StartModule(rig, flying);
        var cycle = ModuleCycle(flying, flying.Module, next.Item.Id, 2, wasteProbability: 0, critProbability: 0);
        var clamped = await SettleAsync(rig, cycle);
        Assert.Equal((923L, 77L), (clamped.UnitsRemaining, clamped.DeliveredUnits));
        Assert.Equal(new long[] { 77, 23 }, await QuantitiesAsync());
        Assert.Equal(77L, (await SettleAsync(rig, cycle)).DeliveredUnits);
        await rig.Events.PumpAsync();
        Assert.Equal(new long[] { 77, 23 }, await QuantitiesAsync());
    }

    [PgFact]
    public async Task A_partial_hold_clamps_a_module_cycle_to_the_units_that_fit()
    {
        await using var rig = await Rig.CreateAsync();
        var (flying, rock) = await MiningPilotAsync(rig, asteroidQuantity: 1000);
        var oreTypeId = await TypeIdAsync(rig, "Veldspar");
        await LeaveHoldUnitsAsync(rig, flying, 182, oreTypeId, 3);
        var holdBefore = (await rig.Items.InContainerAsync(flying.Session.GetInt("shipid")!.Value))
            .Where(item => item.TypeId == oreTypeId && item.Flag == 182)
            .Sum(item => item.Quantity);
        var facts = await MiningFactsAsync(rig);
        StartModule(rig, flying);

        var result = await SettleAsync(rig, ModuleCycle(flying, flying.Module, rock, 51,
            wasteProbability: 0, critProbability: 0, critQuantityMultiplier: 0));
        await rig.Events.PumpAsync();

        Assert.True(result.Accepted, result.Reason);
        Assert.Equal((997L, 3L), (result.UnitsRemaining, result.DeliveredUnits));
        Assert.Equal(holdBefore + 3, (await rig.Items.InContainerAsync(flying.Session.GetInt("shipid")!.Value))
            .Where(item => item.TypeId == oreTypeId && item.Flag == 182)
            .Sum(item => item.Quantity));
        var notice = SingleOreMinedNotice(flying);
        Assert.Equal((oreTypeId, 3L, 3L, 0L, 0L),
            (Number(notice, "oreType"), Number(notice, "quantity_added"), Number(notice, "quantity_removed"),
                Number(notice, "amountWasted"), Number(notice, "amountCritBonus")));
        var fact = Assert.Single(facts);
        Assert.Equal((3L, 0L, 0L), (fact.Quantity, fact.QuantityWasted, fact.QuantityCritical));
        Assert.Equal(new[] { "OnItemChange", "OnOreMined" },
            Events.Of(flying.Session, clear: false).TakeLast(2).Select(e => e.Name));
    }

    [PgFact]
    public async Task A_module_cycle_with_no_whole_unit_of_hold_space_refuses_without_mining_or_notifying()
    {
        await using var rig = await Rig.CreateAsync();
        var (flying, rock) = await MiningPilotAsync(rig, asteroidQuantity: 1000);
        var oreTypeId = await TypeIdAsync(rig, "Veldspar");
        await LeaveHoldUnitsAsync(rig, flying, 182, oreTypeId, 0);
        var holdBefore = (await rig.Items.InContainerAsync(flying.Session.GetInt("shipid")!.Value))
            .Where(item => item.TypeId == oreTypeId && item.Flag == 182)
            .ToArray();
        var facts = await MiningFactsAsync(rig);
        StartModule(rig, flying);

        var result = await SettleAsync(rig, ModuleCycle(flying, flying.Module, rock, 52));
        await rig.Events.PumpAsync();

        Assert.False(result.Accepted);
        Assert.Equal("CARGO_FULL", result.Reason);
        Assert.Equal(1000L, (await rig.Items.GetAsync(rock))!.Quantity);
        var holdAfter = (await rig.Items.InContainerAsync(flying.Session.GetInt("shipid")!.Value))
            .Where(item => item.TypeId == oreTypeId && item.Flag == 182)
            .ToArray();
        Assert.Equal((holdBefore.Length, holdBefore.Sum(item => item.Quantity)), (holdAfter.Length, holdAfter.Sum(item => item.Quantity)));
        Assert.DoesNotContain(await rig.Items.InContainerAsync(flying.Session.GetInt("shipid")!.Value), item => item.TypeId == oreTypeId && item.Flag == 5);
        Assert.Empty(facts);
        Assert.Empty(Events.Of(flying.Session, clear: false));
        var recorded = await new PgWorkCycleLedger(rig.Source, rig.SpaceSchema).LastAsync(flying.Module);
        Assert.Equal((false, "CARGO_FULL", 1000L, 0L),
            (recorded!.Accepted, recorded.Reason, recorded.UnitsRemaining, recorded.DeliveredUnits));
    }

    [PgFact]
    public async Task A_module_cycle_with_exactly_one_unit_of_hold_space_mines_one_unit()
    {
        await using var rig = await Rig.CreateAsync();
        var (flying, rock) = await MiningPilotAsync(rig, asteroidQuantity: 1000);
        var oreTypeId = await TypeIdAsync(rig, "Veldspar");
        await LeaveHoldUnitsAsync(rig, flying, 182, oreTypeId, 1);
        var holdBefore = (await rig.Items.InContainerAsync(flying.Session.GetInt("shipid")!.Value))
            .Where(item => item.TypeId == oreTypeId && item.Flag == 182)
            .Sum(item => item.Quantity);
        StartModule(rig, flying);

        var result = await SettleAsync(rig, ModuleCycle(flying, flying.Module, rock, 53,
            wasteProbability: 0, critProbability: 0, critQuantityMultiplier: 0));

        Assert.True(result.Accepted, result.Reason);
        Assert.Equal((999L, 1L), (result.UnitsRemaining, result.DeliveredUnits));
        Assert.Equal(holdBefore + 1, (await rig.Items.InContainerAsync(flying.Session.GetInt("shipid")!.Value))
            .Where(item => item.TypeId == oreTypeId && item.Flag == 182)
            .Sum(item => item.Quantity));
    }

    [PgFact]
    public async Task Waste_depletes_the_rock_and_critical_bonus_uses_only_the_hold_space_left_after_normal_yield()
    {
        await using var rig = await Rig.CreateAsync();
        var (flying, rock) = await MiningPilotAsync(rig, asteroidQuantity: 1000);
        var oreTypeId = await TypeIdAsync(rig, "Veldspar");
        await LeaveHoldUnitsAsync(rig, flying, 182, oreTypeId, 150);
        var holdBefore = (await rig.Items.InContainerAsync(flying.Session.GetInt("shipid")!.Value))
            .Where(item => item.TypeId == oreTypeId && item.Flag == 182)
            .Sum(item => item.Quantity);
        var facts = await MiningFactsAsync(rig);
        StartModule(rig, flying);

        var result = await SettleAsync(rig, ModuleCycle(flying, flying.Module, rock, 54, miningAmountM3: 10,
            wasteProbability: 100, critProbability: 1, critQuantityMultiplier: 2,
            wasteRoll: 0, roundingRoll: 0, critRoll: 0));
        await rig.Events.PumpAsync();

        Assert.True(result.Accepted, result.Reason);
        Assert.Equal((800L, 150L), (result.UnitsRemaining, result.DeliveredUnits));
        Assert.Equal(holdBefore + 150, (await rig.Items.InContainerAsync(flying.Session.GetInt("shipid")!.Value))
            .Where(item => item.TypeId == oreTypeId && item.Flag == 182)
            .Sum(item => item.Quantity));
        var notice = SingleOreMinedNotice(flying);
        Assert.Equal((150L, 100L, 100L, 50L),
            (Number(notice, "quantity_added"), Number(notice, "quantity_removed"), Number(notice, "amountWasted"), Number(notice, "amountCritBonus")));
        var fact = Assert.Single(facts);
        Assert.Equal((150L, 100L, 50L), (fact.Quantity, fact.QuantityWasted, fact.QuantityCritical));
    }

    [PgFact]
    public async Task Ice_falls_back_to_the_general_mining_hold_when_the_hull_has_no_ice_hold()
    {
        await using var rig = await Rig.CreateAsync();
        await AssertGeneralMiningHoldFallbackAsync(rig, "Endurance", "Clear Icicle", "Ice Mining Laser I", 181, "ice");
    }

    [PgFact]
    public async Task Gas_falls_back_to_the_general_mining_hold_when_the_hull_has_no_gas_hold()
    {
        await using var rig = await Rig.CreateAsync();
        await AssertGeneralMiningHoldFallbackAsync(rig, "Venture", "Amber Cytoserocin", "Gas Cloud Harvester I", 135, "gas");
    }

    [PgFact]
    public async Task A_repeat_of_a_granted_module_cycle_is_answered_from_the_record_and_is_not_granted_again()
    {
        await using var rig = await Rig.CreateAsync();
        var (flying, rock) = await MiningPilotAsync(rig);
        var oreTypeId = await TypeIdAsync(rig, "Veldspar");
        var facts = await MiningFactsAsync(rig);
        StartModule(rig, flying);
        var granted = await SettleAsync(rig, ModuleCycle(flying, flying.Module, rock, 5));
        await rig.Events.PumpAsync();
        var after = (await rig.Items.GetAsync(rock))!.Quantity;

        var repeat = await SettleAsync(rig, ModuleCycle(flying, flying.Module, rock, 5));
        await rig.Events.PumpAsync();

        Assert.Equal((granted.Accepted, granted.DeliveredUnits, granted.UnitsRemaining), (repeat.Accepted, repeat.DeliveredUnits, repeat.UnitsRemaining));
        Assert.Equal(after, (await rig.Items.GetAsync(rock))!.Quantity);
        Assert.Equal(granted.DeliveredUnits, Assert.Single(await rig.Items.InContainerAsync(flying.Session.GetInt("shipid")!.Value), item => item.TypeId == oreTypeId).Quantity);
        Assert.Single(facts);
        Assert.Single(Events.Of(flying.Session, clear: false), e => e.Name == "OnItemChange");
        Assert.Single(Events.Of(flying.Session, clear: false), e => e.Name == "OnOreMined");
    }

    [PgFact]
    public async Task A_repeat_of_the_owners_last_cycle_is_answered_from_the_record_and_never_settled_again()
    {
        await using var rig = await Rig.CreateAsync();
        var (flying, rock) = await MiningPilotAsync(rig);
        StartModule(rig, flying);
        rig.Sim.MeasureAnswer = 1e9;
        var first = await SettleAsync(rig, ModuleCycle(flying, flying.Module, rock, 31));
        Assert.Equal("OUT_OF_RANGE", first.Reason);

        // the rock is in reach now, but the cycle was settled: the repeat gets the same answer
        rig.Sim.MeasureAnswer = 100;
        var repeat = await SettleAsync(rig, ModuleCycle(flying, flying.Module, rock, 31));
        Assert.Equal("OUT_OF_RANGE", repeat.Reason);

        // a new cycle of the same module is settled afresh, and in reach it is granted
        var next = await SettleAsync(rig, ModuleCycle(flying, flying.Module, rock, 32));
        Assert.True(next.Accepted, next.Reason);
    }

    [PgFact]
    public async Task A_restarted_host_answers_a_repeat_from_the_ledger_in_postgresql()
    {
        await using var rig = await Rig.CreateAsync();
        var (flying, rock) = await MiningPilotAsync(rig);
        StartModule(rig, flying);
        rig.Sim.MeasureAnswer = 1e9;
        Assert.Equal("OUT_OF_RANGE", (await SettleAsync(rig, ModuleCycle(flying, flying.Module, rock, 41))).Reason);

        // the host restarts: the old dispatcher goes, a new one reads the same schema
        rig.Containers.Dispose();
        using var restarted = new SpaceContainers(
            rig.Sim, rig.Ships, rig.Items, rig.SpaceItems, new PgWorkCycleLedger(rig.Source, rig.SpaceSchema), new EventBusFacts(rig.Events), rig.Statics, rig.Space, () => rig.Now);
        rig.Sim.MeasureAnswer = 100;

        var repeat = await SettleAsync(rig, ModuleCycle(flying, flying.Module, rock, 41));

        Assert.Equal("OUT_OF_RANGE", repeat.Reason);
    }

    [PgFact]
    public async Task A_module_the_simulation_ends_is_taken_out_of_the_ship_the_host_sends()
    {
        await using var rig = await Rig.CreateAsync();
        var (flying, _) = await MiningPilotAsync(rig);
        var session = (ulong)flying.Session.SessionId;
        StartModule(rig, flying);
        var sent = rig.Sim.Heard.OfType<SimShipChanged>().Count();

        rig.Sim.Say(new SimModuleEnded(session, flying.Module, SimModuleEndReasons.Done));

        await Rig.UntilAsync(() => rig.Sim.Heard.OfType<SimShipChanged>().Count() > sent);
        Assert.False(rig.Space.IsModuleActive(session, flying.Module));
    }

    [PgFact]
    public async Task A_salvager_cycle_on_a_wreck_is_granted_its_product_into_the_hold()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Ships.SalvageRewardRoll = () => 0.99;
        var types = await new Eve.Sde.SdeReader(rig.Source).ReadTypeSummariesAsync();
        var salvagerTypeId = DroneHostTests.SdeTypeId(types, "Salvager I");
        // a wreck type is not published, as the drone salvage test finds it
        var wreckTypeId = Assert.Single(types, type => type.Name == "Amarr Frigate Wreck").TypeId;
        await rig.Statics.EnsureTypesAsync([salvagerTypeId, wreckTypeId]);
        var flying = await DroneHostTests.FlyingWithADroneAsync(rig, minerTypeId: salvagerTypeId);
        var wreckId = await WreckInSpaceAsync(rig, flying, wreckTypeId);
        StartModule(rig, flying);

        var result = await SettleAsync(rig, SalvageCycle(flying, flying.Module, wreckId, 6));

        Assert.True(result.Accepted, result.Reason);
        await Rig.UntilAsync(() => rig.Sim.Heard.OfType<SimRemoveWreck>().Any(message => message.WreckId == wreckId));
        var heard = rig.Sim.Heard.ToArray();
        var removal = Assert.Single(heard.OfType<SimRemoveWreck>(), message => message.WreckId == wreckId);
        Assert.Equal(0, removal.Effect);
        Assert.True(Array.IndexOf(heard, result) < Array.IndexOf(heard, removal));
        var product = Assert.Single(await rig.Items.InContainerAsync(flying.Session.GetInt("shipid")!.Value), item =>
            rig.Statics.GroupName(rig.Statics.Type(item.TypeId)!.GroupId) == "Salvaged Materials");
        Assert.Equal(1L, product.Quantity);
        var recorded = await new PgWorkCycleLedger(rig.Source, rig.SpaceSchema).LastAsync(flying.Module);
        Assert.Equal((6L, true), (recorded?.CycleId, recorded?.Accepted));
    }

    /// <summary>A salvage cycle of a module: the access bonus is the module's, and the roll decides the chance (0 is a success at any chance).</summary>
    private static SimModuleWorkCycle SalvageCycle(DroneHostTests.Flying flying, long moduleId, long targetId, ulong cycleId, double roll = 0.0) => new(
        (ulong)flying.Session.SessionId, flying.Character, flying.Session.GetInt("shipid")!.Value, flying.System, moduleId, targetId, cycleId,
        SimDroneCommands.Salvage, 0, 0, 0, 0, 0, 3, roll, 0.5, 0.75);

    /// <summary>A pilot in space with a Salvager I fitted and online, and an Amarr Frigate Wreck in its system: the pilot, the wreck and the wreck's type.</summary>
    private static async Task<(DroneHostTests.Flying Flying, long Wreck, int WreckType)> SalvagerOnWreckAsync(Rig rig)
    {
        var types = await new Eve.Sde.SdeReader(rig.Source).ReadTypeSummariesAsync();
        var salvagerTypeId = DroneHostTests.SdeTypeId(types, "Salvager I");
        var wreckTypeId = Assert.Single(types, type => type.Name == "Amarr Frigate Wreck").TypeId;
        await rig.Statics.EnsureTypesAsync([salvagerTypeId, wreckTypeId]);
        var flying = await DroneHostTests.FlyingWithADroneAsync(rig, minerTypeId: salvagerTypeId);
        return (flying, await WreckInSpaceAsync(rig, flying, wreckTypeId), wreckTypeId);
    }

    /// <summary>Subscribes to the salvage facts on the rig's bus; the list fills when the bus is pumped.</summary>
    private static async Task<List<(string Topic, string Json)>> SalvageFactsAsync(Rig rig)
    {
        var facts = new List<(string Topic, string Json)>();
        rig.Events.Subscribe("test.salvage_facts", [Eve.Ships.SalvageWreckedEvent.Topic, Eve.Ships.SalvageFailedEvent.Topic], (context, _) =>
        {
            facts.Add((context.Event.Topic, context.Event.PayloadJson));
            return Task.CompletedTask;
        });
        await rig.Events.PumpAsync();   // the subscriber starts here
        return facts;
    }

    /// <summary>The <c>OnRemoteMessage</c> the pilot was sent: its name and the dict it carries.</summary>
    private static IEnumerable<(string Name, PyDict Body)> RemoteMessagesOf(DroneHostTests.Flying flying) =>
        Events.Of(flying.Session, clear: false).Where(e => e.Name == "OnRemoteMessage")
            .Select(e =>
            {
                Assert.Equal(2, e.Args.Length);
                return (JsSemantics.StringValue(e.Args[0])!, Assert.IsType<PyDict>(e.Args[1]));
            });

    [PgFact]
    public async Task A_salvager_checks_reach_before_start_and_reports_an_empty_wreck_once()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Ships.SalvageRewardRoll = () => 0;
        var (flying, wreck, wreckType) = await SalvagerOnWreckAsync(rig);
        var snapshot = Assert.IsType<ShipSnapshot>(await rig.Ships.LoadAsync(flying.Character));
        var range = snapshot.World.Get(flying.Module, 54);
        rig.Sim.MeasureAnswer = range + 2;

        var result = await rig.Space.ActivateAsync(flying.Session, flying.Module, "salvaging", wreck, 1000, CancellationToken.None);

        var refused = Assert.IsType<ModuleResult>(result);
        Assert.Equal("TARGET_OUT_OF_RANGE", refused.Reason);
        Assert.Equal(wreckType, refused.TargetType);
        Assert.Equal(snapshot.Ship.TypeId, refused.ShipType);
        Assert.DoesNotContain(rig.Sim.Heard, message => message is SimActivate);

        rig.Sim.MeasureAnswer = range + 1;
        StartModule(rig, flying);
        var cycle = SalvageCycle(flying, flying.Module, wreck, 6);
        Assert.True((await SettleAsync(rig, cycle)).Accepted);
        Assert.True((await SettleAsync(rig, cycle)).Accepted);
        var (name, body) = Assert.Single(RemoteMessagesOf(flying));
        Assert.Equal("CustomNotify", name);
        Assert.Equal("Salvaging succeeded, but nothing of value was found.", JsSemantics.StringValue(Assert.Single(body.Entries).Value));
    }

    [PgFact]
    public async Task A_granted_salvage_tells_the_pilot_what_it_recovered_and_announces_the_wreck_salvaged()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Ships.SalvageRewardRoll = () => 0.99;
        var (flying, wreck, _) = await SalvagerOnWreckAsync(rig);
        var facts = await SalvageFactsAsync(rig);
        StartModule(rig, flying);

        var result = await SettleAsync(rig, SalvageCycle(flying, flying.Module, wreck, 6));
        await rig.Events.PumpAsync();

        Assert.True(result.Accepted, result.Reason);
        var told = RemoteMessagesOf(flying).ToArray();
        var (name, body) = Assert.Single(told);
        var text = JsSemantics.StringValue(body.Entries.Single().Value)!;
        Assert.Equal("CustomNotify", name);
        Assert.StartsWith("Salvaging succeeded. Recovered 1 x ", text);
        Assert.EndsWith(" and placed it in your cargo hold.", text);
        Assert.Equal(new[] { Eve.Ships.SalvageWreckedEvent.Topic }, facts.Select(fact => fact.Topic));

        var replay = await SettleAsync(rig, SalvageCycle(flying, flying.Module, wreck, 6));
        await rig.Events.PumpAsync();
        Assert.True(replay.Accepted, replay.Reason);
        Assert.Equal(1L, Assert.Single(await rig.Items.InContainerAsync(flying.Session.GetInt("shipid")!.Value), item =>
            rig.Statics.GroupName(rig.Statics.Type(item.TypeId)!.GroupId) == "Salvaged Materials").Quantity);
        Assert.Single(RemoteMessagesOf(flying));
        Assert.Single(facts);
        Assert.Null(await new Eve.Ships.PgWreckSalvageStore(rig.Source, rig.SpaceSchema).GetAsync(wreck));
    }

    [PgFact]
    public async Task A_failed_salvage_roll_tells_the_pilot_the_wreck_is_not_salvaged_and_is_recorded_with_its_fact()
    {
        await using var rig = await Rig.CreateAsync();
        var (flying, wreck, wreckType) = await SalvagerOnWreckAsync(rig);
        var facts = await SalvageFactsAsync(rig);
        StartModule(rig, flying);

        var result = await SettleAsync(rig, SalvageCycle(flying, flying.Module, wreck, 7, roll: 0.999));
        await rig.Events.PumpAsync();

        Assert.Equal((true, "", 1L, 0L, false), (result.Accepted, result.Reason, result.UnitsRemaining, result.DeliveredUnits, result.Complete));
        Assert.DoesNotContain(rig.Sim.Heard.OfType<SimRemoveWreck>(), message => message.WreckId == wreck);
        var (name, body) = Assert.Single(RemoteMessagesOf(flying));
        Assert.Equal("SalvagingFailure", name);
        var type = Events.Items(body.Entries.Single(entry => JsSemantics.StringValue(entry.Key) == "type").Value);
        Assert.Equal((wreck, 4L, (long)wreckType), (Events.Number(body.Entries.Single(entry => JsSemantics.StringValue(entry.Key) == "itemID").Value),
            Events.Number(type[0]), Events.Number(type[1])));
        Assert.Equal(7L, (await new PgWorkCycleLedger(rig.Source, rig.SpaceSchema).LastAsync(flying.Module))?.CycleId);
        Assert.NotNull(await new Eve.Ships.PgWreckSalvageStore(rig.Source, rig.SpaceSchema).GetAsync(wreck));
        Assert.Equal(new[] { Eve.Ships.SalvageFailedEvent.Topic }, facts.Select(fact => fact.Topic));
    }

    /// <summary>A salvage cycle of a module: the access bonus is the module's, and the roll decides the chance (0 is a success at any chance).</summary>
    [PgFact]
    public async Task A_missing_salvage_outcome_is_refused_and_logged()
    {
        await using var rig = await Rig.CreateAsync();
        var (flying, wreck, _) = await SalvagerOnWreckAsync(rig);
        var outcomes = new Eve.Ships.PgWreckSalvageStore(rig.Source, rig.SpaceSchema);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            Assert.True(await outcomes.DeleteAsync(connection, transaction, wreck));
            await transaction.CommitAsync();
        }
        StartModule(rig, flying);

        var result = await SettleAsync(rig, SalvageCycle(flying, flying.Module, wreck, 8));

        Assert.False(result.Accepted);
        Assert.Equal("NO_SALVAGE_OUTCOME", result.Reason);
        Assert.Contains(rig.Log, message => message.Contains($"salvage outcome missing for wreck {wreck}", StringComparison.Ordinal));
        Assert.NotNull(await rig.Items.GetAsync(wreck));
    }

    /// <summary>A wreck of an Amarr frigate in the pilot's system, with no contents: the salvager reaches it and the answer takes its product.</summary>
    private static async Task<long> WreckInSpaceAsync(Rig rig, DroneHostTests.Flying flying, int wreckTypeId)
    {
        var factions = await new Eve.Sde.SdeReader(rig.Source).ReadAsync("factions");
        var amarr = (int)Assert.Single(factions, faction =>
            faction.Doc.TryGetProperty("name", out var name)
            && Eve.Sde.SdeReader.English(name).Equals("Amarr Empire", StringComparison.OrdinalIgnoreCase)).Key;
        var wreckType = rig.Statics.Type(wreckTypeId)!;
        var made = await rig.Ships.LeaveWreckAsync(wreckTypeId, flying.Character, flying.System, [], warFactionId: amarr);
        var wreckId = made.Wreck.Id;
        await rig.SpaceItems.SaveAsync(new Eve.Ships.SpaceItem(
            wreckId, flying.System, [1000, 2000, 3000], [1, 0, 0], 14, wreckType.GroupId, flying.Session.GetInt("shipid")!.Value,
            flying.Character, 0, 0, amarr, long.MaxValue));
        return wreckId;
    }

    /// <summary>A pilot in space with a mining module fitted and online, and a mineable item in its system.</summary>
    private static async Task<(DroneHostTests.Flying Flying, long Rock)> MiningPilotAsync(
        Rig rig, long asteroidQuantity = 1, int? asteroidTypeId = null, int? minerTypeId = null, int? shipTypeId = null)
    {
        var types = await new Eve.Sde.SdeReader(rig.Source).ReadTypeSummariesAsync();
        var miner = minerTypeId ?? DroneHostTests.SdeTypeId(types, "Miner I");
        var ore = asteroidTypeId ?? DroneHostTests.SdeTypeId(types, "Veldspar");
        await rig.Statics.EnsureTypesAsync([miner, ore]);
        var flying = await DroneHostTests.FlyingWithADroneAsync(rig, minerTypeId: miner, shipTypeId: shipTypeId);
        var rock = await rig.Ships.CreateAsteroidAsync(ore, flying.System, 0, asteroidQuantity, [0d, 0d, 0d], [0d, 0d, 1d], 10d, rig.SpaceItems);
        return (flying, rock.Item.Id);
    }

    private static async Task<int> TypeIdAsync(Rig rig, string name) =>
        DroneHostTests.SdeTypeId(await new Eve.Sde.SdeReader(rig.Source).ReadTypeSummariesAsync(), name);

    private static async Task LeaveHoldUnitsAsync(Rig rig, DroneHostTests.Flying flying, int holdFlag, int typeId, long availableUnits)
    {
        var shipId = flying.Session.GetInt("shipid")!.Value;
        var unitVolumeAttribute = rig.Statics.AttributeId("volume")!.Value;
        var unitVolume = rig.Statics.Type(typeId)!.Attributes[unitVolumeAttribute];
        var initial = await rig.Ships.RoomAsync(flying.Character, shipId, holdFlag);
        Assert.True(initial.HasValue);
        var fillQuantity = (long)Math.Floor(Math.Max(0d, initial.Value.Free - availableUnits * unitVolume) / unitVolume);
        long? fillItemId = null;
        if (fillQuantity > 0)
        {
            await using var connection = await rig.Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            fillItemId = await rig.Items.CreateAsync(connection, transaction,
                new Eve.Inventory.NewItem(typeId, flying.Character, shipId, holdFlag, fillQuantity, false));
            await transaction.CommitAsync();
        }
        var remaining = await rig.Ships.RoomAsync(flying.Character, shipId, holdFlag);
        Assert.True(remaining.HasValue);
        var usableUnits = (long)Math.Floor((remaining.Value.Free + 1e-7) / unitVolume);
        if (usableUnits > availableUnits)
        {
            var correction = usableUnits - availableUnits;
            await using var connection = await rig.Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await rig.Items.CreateAsync(connection, transaction,
                new Eve.Inventory.NewItem(typeId, flying.Character, shipId, holdFlag, correction, false));
            await transaction.CommitAsync();
        }
        else if (usableUnits < availableUnits)
        {
            var correction = availableUnits - usableUnits;
            Assert.True(fillItemId.HasValue && fillQuantity > correction);
            await using var connection = await rig.Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await rig.Items.SetQuantityAsync(connection, transaction, fillItemId!.Value, fillQuantity - correction);
            await transaction.CommitAsync();
        }
        remaining = await rig.Ships.RoomAsync(flying.Character, shipId, holdFlag);
        Assert.True(remaining.HasValue);
        Assert.Equal((double)availableUnits, Math.Floor((remaining.Value.Free + 1e-7) / unitVolume));
    }

    private static async Task<List<Eve.Ships.OreMinedEvent>> MiningFactsAsync(Rig rig)
    {
        var facts = new List<Eve.Ships.OreMinedEvent>();
        rig.Events.Subscribe("test.mining_clamp", [Eve.Ships.OreMinedEvent.Topic], (context, _) =>
        {
            facts.Add(context.Event.Payload<Eve.Ships.OreMinedEvent>()!);
            return Task.CompletedTask;
        });
        await rig.Events.PumpAsync();
        return facts;
    }

    private static async Task AssertGeneralMiningHoldFallbackAsync(
        Rig rig, string shipName, string asteroidName, string minerName, int specializedHoldFlag, string yieldKind)
    {
        var shipTypeId = await TypeIdAsync(rig, shipName);
        var asteroidTypeId = await TypeIdAsync(rig, asteroidName);
        var minerTypeId = await TypeIdAsync(rig, minerName);
        var (flying, rock) = await MiningPilotAsync(
            rig, asteroidQuantity: 10, asteroidTypeId: asteroidTypeId, minerTypeId: minerTypeId, shipTypeId: shipTypeId);
        var shipId = flying.Session.GetInt("shipid")!.Value;
        var specialized = await rig.Ships.RoomAsync(flying.Character, shipId, specializedHoldFlag);
        var general = await rig.Ships.RoomAsync(flying.Character, shipId, 134);
        Assert.True(specialized.HasValue);
        Assert.True(general.HasValue);
        Assert.Equal(0d, specialized.Value.Capacity);
        Assert.True(general.Value.Capacity > 0);
        var yieldTypeId = asteroidTypeId;
        await rig.Statics.EnsureTypesAsync([yieldTypeId]);
        var unitVolume = rig.Statics.Type(yieldTypeId)!.Attributes[rig.Statics.AttributeId("volume")!.Value];
        var facts = await MiningFactsAsync(rig);
        StartModule(rig, flying);

        var result = await SettleAsync(rig, ModuleCycle(flying, flying.Module, rock, 55,
            miningAmountM3: unitVolume, wasteProbability: 0, critProbability: 0, critQuantityMultiplier: 0));
        await rig.Events.PumpAsync();

        Assert.True(result.Accepted, result.Reason);
        Assert.Equal((9L, 1L), (result.UnitsRemaining, result.DeliveredUnits));
        var output = Assert.Single(await rig.Items.InContainerAsync(shipId), item => item.TypeId == yieldTypeId);
        Assert.Equal((1L, 134), (output.Quantity, output.Flag));
        var fact = Assert.Single(facts);
        Assert.Equal((yieldTypeId, yieldKind, 1L), (fact.OreTypeId, fact.YieldKind, fact.Quantity));
        var notice = SingleOreMinedNotice(flying);
        Assert.Equal((yieldTypeId, 1L, 1L),
            (Number(notice, "oreType"), Number(notice, "quantity_added"), Number(notice, "quantity_removed")));
    }

    private static PyDict SingleOreMinedNotice(DroneHostTests.Flying flying) =>
        Assert.IsType<PyDict>(Assert.Single(Events.Of(flying.Session, clear: false), e => e.Name == "OnOreMined").Args[0]);

    private static long Number(PyDict notice, string name) =>
        Events.Number(notice.Entries.Single(entry => JsSemantics.StringValue(entry.Key) == name).Value);

    /// <summary>The pilot's module runs, as an activation the simulation accepted leaves it.</summary>
    internal static void StartModule(Rig rig, DroneHostTests.Flying flying) =>
        rig.Space.StartModuleForTest((ulong)flying.Session.SessionId, flying.Module);

    private static SimModuleWorkCycle ModuleCycle(
        DroneHostTests.Flying flying, long moduleId, long targetId, ulong cycleId,
        double miningAmountM3 = 20, double wasteVolumeMultiplier = 1, double wasteProbability = 0.1,
        double critProbability = 0.05, double critQuantityMultiplier = 2, double accessDifficultyBonus = 0,
        double wasteRoll = 0.25, double roundingRoll = 0.5, double critRoll = 0.75) => new(
        (ulong)flying.Session.SessionId, flying.Character, flying.Session.GetInt("shipid")!.Value, flying.System, moduleId, targetId, cycleId, Mine,
        miningAmountM3, wasteVolumeMultiplier, wasteProbability, critProbability, critQuantityMultiplier,
        accessDifficultyBonus, wasteRoll, roundingRoll, critRoll);

    /// <summary>Sends a cycle and waits for the answer to it (a repeat waits for a second answer).</summary>
    internal static async Task<SimModuleWorkResult> SettleAsync(Rig rig, SimModuleWorkCycle cycle)
    {
        var answered = rig.Sim.Heard.OfType<SimModuleWorkResult>().Count(result => result.CycleId == cycle.CycleId);
        rig.Sim.Say(cycle);
        await Rig.UntilAsync(() => rig.Sim.Heard.OfType<SimModuleWorkResult>().Count(result => result.CycleId == cycle.CycleId) > answered);
        return rig.Sim.Heard.OfType<SimModuleWorkResult>().Last(result => result.CycleId == cycle.CycleId);
    }
}
