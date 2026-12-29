using System.Text.Json.Nodes;
using static Eve.Structures.StructureFuel;

namespace Eve.Structures.Tests;

/// <summary>The service fuel on PostgreSQL: onlining needs three days of fuel (SDE 2110), every full hour burns each online service's hourly amount (SDE 2109), and a short hour takes every service offline.</summary>
public class StructureFuelTests
{
    private const long Structure = 1001;

    private sealed class FakeRules : IServiceFuelRules
    {
        public ServiceFuelRule? RuleOf(int serviceId) => serviceId switch
        {
            StructureServiceIds.CynoJammer => new ServiceFuelRule(StructureServiceIds.CynoJammer, 40, 2880),
            StructureServiceIds.Reprocessing => new ServiceFuelRule(StructureServiceIds.Reprocessing, 10, 720),
            StructureServiceIds.Market => new ServiceFuelRule(StructureServiceIds.Market, 2, 144),
            StructureServiceIds.AutoMoonMining => new ServiceFuelRule(StructureServiceIds.AutoMoonMining, 5, 1000),
            _ => null,
        };

        public StructureServiceModuleFuelRule? RuleOfModule(int moduleTypeId, int structureTypeId) =>
            moduleTypeId == 35892 ? new StructureServiceModuleFuelRule(2.5, 2.5) : null;

        public IReadOnlyList<int> ServicesOfModule(int moduleTypeId) =>
            moduleTypeId == 35892 ? [StructureServiceIds.Market] : [];
    }

    private sealed class FakeModuleStates : IStructureServiceModuleStates
    {
        public Dictionary<long, bool> States { get; } = [];

        public Task SetAsync(Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction transaction, long moduleId, bool online, CancellationToken cancellationToken)
        {
            States[moduleId] = online;
            return Task.CompletedTask;
        }
    }

    /// <summary>A bay per structure. The real bay is the item store (the Host's tests cover it); this one only keeps the quantities.</summary>
    private sealed class FakeBay : IStructureFuelBay
    {
        public Dictionary<long, long> Stock { get; } = [];
        public double DailyFuel { get; private set; }

        public Task<long> QuantityAsync(Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction? transaction, long structureId, CancellationToken cancellationToken) =>
            Task.FromResult(Stock.GetValueOrDefault(structureId));

        public Task<StructureFuelTake> TakeAsync(Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction transaction, long structureId, long quantity, bool allowPartial, CancellationToken cancellationToken) =>
            TakeSelectedAsync(connection, transaction, structureId, available => quantity <= available ? quantity : allowPartial ? available : 0, cancellationToken);

        public Task<StructureFuelTake> TakeSelectedAsync(Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction transaction, long structureId,
            Func<long, long> selectQuantity, CancellationToken cancellationToken, double dailyFuel = 0)
        {
            DailyFuel = dailyFuel;
            var have = Stock.GetValueOrDefault(structureId);
            var taken = selectQuantity(have);
            Stock[structureId] = have - taken;
            return Task.FromResult(new StructureFuelTake(taken, []));
        }
    }

    private static StructureFuel Fuel(Rig rig, FakeBay bay, IStructureServiceModuleStates? moduleStates = null)
    {
        var fuel = new StructureFuel(rig.Store, rig.Scheduler, rig.Timers, new FakeRules(), bay, moduleStates);
        fuel.Register();
        return fuel;
    }

    private static async Task<IReadOnlyDictionary<int, int>> Services(Rig rig, long structureId) =>
        await rig.Commit((c, t) => rig.Store.ServicesAsync(c, t, structureId));

    [Fact]
    public void Fuel_expiry_is_the_first_unaffordable_cycle_with_staggered_phases_and_carry()
    {
        const long first = 1_700_000_000_000;
        (long Next, double Rate, double Remainder)[] cycles =
        [
            (first, 2.5, 0.75),
            (first + HourMs / 2, 1, 0),
        ];
        Assert.Equal(first, StructureFuel.EstimateExpiry(cycles, 2));
        Assert.Equal(first + HourMs / 2, StructureFuel.EstimateExpiry(cycles, 3));
        Assert.Equal(first + HourMs, StructureFuel.EstimateExpiry(cycles, 5));
        Assert.Equal(first + HourMs + HourMs / 2, StructureFuel.EstimateExpiry(cycles, 6));
        Assert.Null(StructureFuel.EstimateExpiry([], 6));
    }

    [PgFact]
    public async Task Fuel_expiry_uses_the_module_schedule_without_counting_its_service_twice()
    {
        await using var rig = await Rig.Create();
        var bay = new FakeBay();
        var fuel = Fuel(rig, bay);
        await rig.Working(Structure);
        var next = rig.Scheduler.Now + HourMs;
        var types = new Dictionary<long, int> { [Structure] = 35832 };
        var stock = new Dictionary<long, long> { [Structure] = 3 };
        var expiries = await rig.Commit(async (connection, transaction) =>
        {
            await rig.Store.SetServiceAsync(connection, transaction, Structure, StructureServiceIds.Market,
                ServiceState.Online, next - HourMs, manageFuelCycle: false);
            await rig.Store.SetServiceModuleFuelCycleAsync(connection, transaction, Structure,
                1, 35892, [StructureServiceIds.Market], next - HourMs, next, 0.75);
            return await fuel.EstimateExpiriesAsync(connection, transaction, types, stock, CancellationToken.None);
        });
        Assert.Equal(next + HourMs, expiries[Structure]);
    }

    [PgFact]
    public async Task Imported_online_service_gets_a_fuel_job_and_recovers_it_after_restart()
    {
        await using var rig = await Rig.Create();
        var bay = new FakeBay { Stock = { [Structure] = 4 } };
        var fuel = Fuel(rig, bay);
        var importedAt = rig.Now;
        var legacy = new JsonObject
        {
            ["1001"] = new JsonObject
            {
                ["typeID"] = 35_832, ["solarSystemID"] = 30_000_142, ["ownerCorpID"] = 98_000_001,
                ["state"] = StructureState.ShieldVulnerable, ["upkeepState"] = UpkeepState.FullPower,
                ["services"] = new JsonObject { [StructureServiceIds.Market.ToString()] = ServiceState.Online },
            },
        };
        await rig.Commit((c, t) => rig.Store.ImportAsync(c, t, legacy, importedAt));
        Assert.Null(await rig.Scheduler.FindAsync(JobKind, $"structure:{Structure}"));
        Assert.Equal(1, await rig.Commit((c, t) => fuel.EnsureScheduledAsync(c, t)));
        Assert.Equal(0, await rig.Commit((c, t) => fuel.EnsureScheduledAsync(c, t)));
        Assert.Equal(importedAt + 3_600_000, (await rig.Scheduler.FindAsync(JobKind, $"structure:{Structure}"))!.RunAtMs);

        rig.Now = importedAt + 3_600_000;
        await rig.Tick();
        Assert.Equal(2, bay.Stock[Structure]);
        await rig.Restart();
        fuel = Fuel(rig, bay);
        Assert.Equal(0, await rig.Commit((c, t) => fuel.EnsureScheduledAsync(c, t)));
        rig.Now += 3_600_000;
        await rig.Tick();
        Assert.Equal(0, bay.Stock[Structure]);
        rig.Now += 3_600_000;
        await rig.Tick();
        Assert.Equal(ServiceState.Offline, (await Services(rig, Structure))[StructureServiceIds.Market]);
    }

    [PgFact]
    public async Task Auto_moon_settlement_and_fuel_clock_are_committed_or_retried_together()
    {
        await using var rig = await Rig.Create();
        var bay = new FakeBay { Stock = { [Structure] = 20 } };
        var fail = true;
        var paid = 1L;
        var calls = 0;
        StructureFuel MakeFuel()
        {
            var fuel = new StructureFuel(rig.Store, rig.Scheduler, rig.Timers, new FakeRules(), bay,
                settleAutoMoonCycles: async (connection, transaction, structure, due, rate, remainder, token) =>
                {
                    calls++;
                    Assert.Equal(1L, due);
                    Assert.Equal(5d, rate);
                    Assert.Equal(0d, remainder);
                    if (paid > 0)
                        await rig.Store.SetDescriptionAsync(connection, transaction, structure.Snapshot.StructureId,
                            structure.Bio + "paid", token);
                    if (fail) throw new InvalidOperationException("rollback settlement");
                    return paid;
                });
            fuel.Register();
            return fuel;
        }
        var fuel = MakeFuel();
        var first = rig.Now + HourMs;
        await rig.Commit(async (connection, transaction) =>
        {
            Assert.True(await rig.Store.CreateAsync(connection, transaction,
                new NewStructure(Structure, 81_826, 30_000_142, 0, 0, 0, 0, 98_000_001, 0, "Metenox", "")));
            var structure = (await rig.Store.GetAsync(connection, transaction, Structure, true))!;
            await rig.Store.SaveAsync(connection, transaction, structure.Snapshot with
            {
                State = StructureState.ShieldVulnerable, Upkeep = UpkeepState.FullPower,
                StateStartedMs = rig.Now, CoreInstalled = true,
            });
            await rig.Store.SetServiceAsync(connection, transaction, Structure, StructureServiceIds.AutoMoonMining, ServiceState.Online, rig.Now);
            return await fuel.EnsureScheduledAsync(connection, transaction);
        });
        rig.Now = first;
        await rig.Tick();
        Assert.Equal(1, calls);
        Assert.Equal("", (await rig.Store.GetAsync(Structure))!.Bio);
        Assert.Equal(first, await Next());
        var retry = Assert.IsType<Eve.Scheduler.JobInfo>(await rig.Scheduler.FindAsync(JobKind, $"structure:{Structure}"));
        Assert.Contains("rollback settlement", retry.LastError);
        fail = false;
        rig.Now = retry.RunAtMs;
        await rig.Tick();
        Assert.Equal(2, calls);
        Assert.Equal("paid", (await rig.Store.GetAsync(Structure))!.Bio);
        Assert.Equal(first + HourMs, await Next());
        await rig.Restart();
        fuel = MakeFuel();
        await rig.Tick();
        Assert.Equal(2, calls);
        Assert.Equal("paid", (await rig.Store.GetAsync(Structure))!.Bio);
        paid = 0;
        rig.Now = first + HourMs;
        await rig.Tick();
        Assert.Equal(3, calls);
        Assert.Equal("paid", (await rig.Store.GetAsync(Structure))!.Bio);
        Assert.Equal(20, bay.Stock[Structure]); // special settlement must never also charge the generic bay.
        Assert.Equal(ServiceState.Offline, (await Services(rig, Structure))[StructureServiceIds.AutoMoonMining]);
        Assert.Equal(0L, await Next());

        Task<long> Next() => rig.Commit(async (c, t) =>
            Assert.Single(await rig.Store.ServiceFuelCyclesAsync(c, t, Structure)).NextFuelCycleMs);
    }

    [PgFact]
    public async Task Onlining_is_refused_without_three_days_of_fuel_and_changes_nothing()
    {
        await using var rig = await Rig.Create();
        var bay = new FakeBay { Stock = { [Structure] = 2879 } };
        var fuel = Fuel(rig, bay);
        await rig.Working(Structure);

        var outcome = await rig.Commit((c, t) => fuel.OnlineAsync(c, t, Structure, StructureServiceIds.CynoJammer));

        Assert.Equal(ServiceOnlineOutcome.NotEnoughFuel, outcome);
        Assert.Equal(2879, bay.Stock[Structure]);
        Assert.False((await Services(rig, Structure)).ContainsKey(StructureServiceIds.CynoJammer));
        Assert.Null(await rig.Scheduler.FindAsync(JobKind, $"structure:{Structure}"));
    }

    [PgFact]
    public async Task Onlining_charges_the_online_fuel_and_schedules_the_first_full_hour()
    {
        await using var rig = await Rig.Create();
        var bay = new FakeBay { Stock = { [Structure] = 2880 + 5 } };
        var fuel = Fuel(rig, bay);
        await rig.Working(Structure);

        var outcome = await rig.Commit((c, t) => fuel.OnlineAsync(c, t, Structure, StructureServiceIds.CynoJammer));

        Assert.Equal(ServiceOnlineOutcome.Online, outcome);
        Assert.Equal(5, bay.Stock[Structure]);
        Assert.Equal(ServiceState.Online, (await Services(rig, Structure))[StructureServiceIds.CynoJammer]);
        var job = await rig.Scheduler.FindAsync(JobKind, $"structure:{Structure}");
        Assert.NotNull(job);
        Assert.Equal(rig.Now + HourMs, job.RunAtMs);
    }

    [PgFact]
    public async Task First_cycle_is_one_hour_after_service_online_time()
    {
        await using var rig = await Rig.Create();
        var bay = new FakeBay { Stock = { [Structure] = 2880 } };
        var fuel = Fuel(rig, bay);
        await rig.Working(Structure);
        rig.Now += 7 * 60_000;

        Assert.Equal(ServiceOnlineOutcome.Online, await rig.Commit((c, t) => fuel.OnlineAsync(c, t, Structure, StructureServiceIds.CynoJammer)));

        Assert.Equal(rig.Now + HourMs, (await rig.Scheduler.FindAsync(JobKind, $"structure:{Structure}"))!.RunAtMs);
    }

    [PgFact]
    public async Task Services_started_at_different_times_pay_only_their_due_cycles()
    {
        await using var rig = await Rig.Create();
        var bay = new FakeBay { Stock = { [Structure] = 2880 + 720 + 1000 } };
        var fuel = Fuel(rig, bay);
        await rig.Working(Structure);
        await rig.Commit((c, t) => fuel.OnlineAsync(c, t, Structure, StructureServiceIds.CynoJammer));
        var firstDue = rig.Now + HourMs;

        rig.Now += 15 * 60_000;
        await rig.Commit((c, t) => fuel.OnlineAsync(c, t, Structure, StructureServiceIds.Reprocessing));
        Assert.Equal(firstDue, (await rig.Scheduler.FindAsync(JobKind, $"structure:{Structure}"))!.RunAtMs);

        rig.Now = firstDue;
        await rig.Tick();
        Assert.Equal(1000 - 40, bay.Stock[Structure]);
        Assert.Equal(24d * (40 + 10), bay.DailyFuel);
        var secondDue = firstDue + 15 * 60_000;
        Assert.Equal(secondDue, (await rig.Scheduler.FindAsync(JobKind, $"structure:{Structure}"))!.RunAtMs);

        rig.Now = secondDue;
        await rig.Tick();
        Assert.Equal(1000 - 40 - 10, bay.Stock[Structure]);
    }

    [PgFact]
    public async Task Every_full_hour_burns_the_hourly_fuel_of_each_online_service()
    {
        await using var rig = await Rig.Create();
        var bay = new FakeBay { Stock = { [Structure] = 2880 + 720 + 1000 } };
        var fuel = Fuel(rig, bay);
        await rig.Working(Structure);
        await rig.Commit((c, t) => fuel.OnlineAsync(c, t, Structure, StructureServiceIds.CynoJammer));
        await rig.Commit((c, t) => fuel.OnlineAsync(c, t, Structure, StructureServiceIds.Reprocessing));
        Assert.Equal(1000, bay.Stock[Structure]);

        rig.Now += HourMs;
        await rig.Tick();
        Assert.Equal(1000 - (40 + 10), bay.Stock[Structure]);

        rig.Now += HourMs;
        await rig.Tick();
        Assert.Equal(1000 - 2 * (40 + 10), bay.Stock[Structure]);
        Assert.Equal(ServiceState.Online, (await Services(rig, Structure))[StructureServiceIds.CynoJammer]);
    }

    [PgFact]
    public async Task A_short_hour_takes_every_service_offline_and_the_structure_enters_low_power()
    {
        await using var rig = await Rig.Create();
        var bay = new FakeBay { Stock = { [Structure] = 2880 + 20 } };
        var fuel = Fuel(rig, bay);
        await rig.Working(Structure);
        await rig.Commit((c, t) => fuel.OnlineAsync(c, t, Structure, StructureServiceIds.CynoJammer));

        rig.Now += HourMs;
        await rig.Tick();

        Assert.Equal(20, bay.Stock[Structure]);
        Assert.Equal(ServiceState.Offline, (await Services(rig, Structure))[StructureServiceIds.CynoJammer]);
        Assert.Equal(UpkeepState.LowPower, (await rig.Snapshot(Structure)).Upkeep);
        Assert.Null(await rig.Scheduler.FindAsync(JobKind, $"structure:{Structure}"));
    }

    [PgFact]
    public async Task Fuel_catchup_pays_due_cycles_in_time_order_until_the_first_shortfall()
    {
        await using var rig = await Rig.Create();
        const long module = 901;
        var bay = new FakeBay { Stock = { [Structure] = 2880 + 3 + 50 } };
        var moduleStates = new FakeModuleStates();
        var fuel = Fuel(rig, bay, moduleStates);
        await rig.Working(Structure);
        await rig.Commit((c, t) => fuel.OnlineAsync(c, t, Structure, StructureServiceIds.CynoJammer));
        var start = rig.Now;
        rig.Now += HourMs / 2;
        Assert.Equal(StructureServiceModuleOutcome.Changed,
            await rig.Commit((c, t) => fuel.OnlineModuleAsync(c, t, Structure, module, 35892, [StructureServiceIds.Market])));

        await rig.Restart();
        Fuel(rig, bay, moduleStates);
        rig.Now = start + 4 * HourMs;
        await rig.Tick();
        await rig.Tick();

        // Pay 40 at hour 1 and 2 at hour 1.5. Stop at hour 2, even though later module cycles would fit.
        Assert.Equal(8, bay.Stock[Structure]);
        Assert.False(moduleStates.States[module]);
        var snapshot = await rig.Snapshot(Structure);
        Assert.Equal(UpkeepState.LowPower, snapshot.Upkeep);
        Assert.Equal(start + 2 * HourMs, snapshot.LowPowerSinceMs);
        Assert.Null(await rig.Scheduler.FindAsync(JobKind, $"structure:{Structure}"));
    }

    [PgFact]
    public async Task A_restart_pays_each_hour_once()
    {
        await using var rig = await Rig.Create();
        var bay = new FakeBay { Stock = { [Structure] = 2880 + 1000 } };
        var fuel = Fuel(rig, bay);
        await rig.Working(Structure);
        await rig.Commit((c, t) => fuel.OnlineAsync(c, t, Structure, StructureServiceIds.CynoJammer));

        await rig.Restart();
        fuel = Fuel(rig, bay);
        rig.Now += HourMs;
        await rig.Tick();
        await rig.Tick();

        Assert.Equal(1000 - 40, bay.Stock[Structure]);
    }

    [PgFact]
    public async Task Onlining_an_unknown_service_or_a_missing_structure_is_named_and_charges_nothing()
    {
        await using var rig = await Rig.Create();
        var bay = new FakeBay { Stock = { [Structure] = 5000 } };
        var fuel = Fuel(rig, bay);
        await rig.Working(Structure);

        Assert.Equal(ServiceOnlineOutcome.UnknownService, await rig.Commit((c, t) => fuel.OnlineAsync(c, t, Structure, 999)));
        Assert.Equal(ServiceOnlineOutcome.NoStructure, await rig.Commit((c, t) => fuel.OnlineAsync(c, t, 2002, StructureServiceIds.CynoJammer)));
        Assert.Equal(5000, bay.Stock[Structure]);
    }

    [PgFact]
    public async Task Onlining_an_online_service_again_charges_nothing()
    {
        await using var rig = await Rig.Create();
        var bay = new FakeBay { Stock = { [Structure] = 2880 } };
        var fuel = Fuel(rig, bay);
        await rig.Working(Structure);
        await rig.Commit((c, t) => fuel.OnlineAsync(c, t, Structure, StructureServiceIds.CynoJammer));

        Assert.Equal(ServiceOnlineOutcome.Online, await rig.Commit((c, t) => fuel.OnlineAsync(c, t, Structure, StructureServiceIds.CynoJammer)));
        Assert.Equal(0, bay.Stock[Structure]);
    }

    [PgFact]
    public async Task A_service_module_stays_offline_during_hull_reinforcement_and_vulnerability_after_restart()
    {
        await using var rig = await Rig.Create();
        await rig.Working(Structure);
        var bay = new FakeBay { Stock = { [Structure] = 5000 } };
        var fuel = Fuel(rig, bay);
        const long moduleId = 901;
        const int moduleType = 35892;
        int[] services = [StructureServiceIds.Market];

        foreach (var state in new[] { StructureState.HullReinforce, StructureState.HullVulnerable })
        {
            var snapshot = await rig.Snapshot(Structure);
            await rig.Commit(async (connection, transaction) =>
            {
                await rig.Store.SaveAsync(connection, transaction, snapshot with { State = state });
                return true;
            });
            await rig.Restart();
            fuel = Fuel(rig, bay);
            Assert.Equal(StructureServiceModuleOutcome.Disabled,
                await rig.Commit((c, t) => fuel.OnlineModuleAsync(c, t, Structure, moduleId, moduleType, services)));
            Assert.Equal(ServiceOnlineOutcome.Disabled,
                await rig.Commit((c, t) => fuel.OnlineAsync(c, t, Structure, StructureServiceIds.Market)));
            Assert.Equal(5000, bay.Stock[Structure]);
            Assert.Empty(await rig.Commit((c, t) => rig.Store.ServiceModuleFuelCyclesAsync(c, t, Structure)));
            Assert.False((await Services(rig, Structure)).ContainsKey(StructureServiceIds.Market));
        }
    }

    [PgFact]
    public async Task Service_module_fuel_retries_without_charge_and_survives_restart_with_fractional_cycles()
    {
        await using var rig = await Rig.Create();
        const long module = 901;
        const int moduleType = 35892;
        int[] services = [StructureServiceIds.Market];
        var bay = new FakeBay { Stock = { [Structure] = 2 } };
        var moduleStates = new FakeModuleStates();
        var fuel = Fuel(rig, bay, moduleStates);
        await rig.Working(Structure);

        Assert.Equal(StructureServiceModuleOutcome.NotEnoughFuel,
            await rig.Commit((c, t) => fuel.OnlineModuleAsync(c, t, Structure, module, moduleType, services)));
        Assert.Equal(2, bay.Stock[Structure]);
        Assert.Empty(await rig.Commit((c, t) => rig.Store.ServiceModuleFuelCyclesAsync(c, t, Structure)));
        Assert.False((await Services(rig, Structure)).ContainsKey(StructureServiceIds.Market));

        bay.Stock[Structure] = 23;
        Assert.Equal(StructureServiceModuleOutcome.Changed,
            await rig.Commit((c, t) => fuel.OnlineModuleAsync(c, t, Structure, module, moduleType, services)));
        Assert.Equal(20, bay.Stock[Structure]);
        Assert.Equal(ServiceState.Online, (await Services(rig, Structure))[StructureServiceIds.Market]);
        var first = Assert.Single(await rig.Commit((c, t) => rig.Store.ServiceModuleFuelCyclesAsync(c, t, Structure)));
        Assert.Equal(rig.Now + HourMs, first.NextFuelCycleMs);

        Assert.Equal(StructureServiceModuleOutcome.Unchanged,
            await rig.Commit((c, t) => fuel.OnlineModuleAsync(c, t, Structure, module, moduleType, services)));
        Assert.Equal(20, bay.Stock[Structure]);

        await rig.Restart();
        fuel = Fuel(rig, bay, moduleStates);
        rig.Now += HourMs;
        await rig.Tick();
        await rig.Tick();
        Assert.Equal(18, bay.Stock[Structure]);
        var afterFirstCycle = Assert.Single(await rig.Commit((c, t) => rig.Store.ServiceModuleFuelCyclesAsync(c, t, Structure)));
        Assert.Equal(0.5, afterFirstCycle.FuelRemainder);
        Assert.Equal(rig.Now + HourMs, afterFirstCycle.NextFuelCycleMs);

        rig.Now += HourMs;
        await rig.Tick();
        Assert.Equal(15, bay.Stock[Structure]);

        await rig.Commit((c, t) => fuel.OfflineModuleAsync(c, t, Structure, module));
        Assert.Equal(15, bay.Stock[Structure]);
        Assert.Equal(ServiceState.Offline, (await Services(rig, Structure))[StructureServiceIds.Market]);
        Assert.Empty(await rig.Commit((c, t) => rig.Store.ServiceModuleFuelCyclesAsync(c, t, Structure)));
        Assert.Equal(StructureServiceModuleOutcome.Unchanged,
            await rig.Commit((c, t) => fuel.OfflineModuleAsync(c, t, Structure, module)));
        Assert.Equal(15, bay.Stock[Structure]);
    }
}
