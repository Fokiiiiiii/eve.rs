using Eve.Content;
using Eve.Data;
using Eve.Dungeons;
using Eve.Events;
using Eve.Marshal;
using Eve.Npc;
using Eve.Scheduler;
using Eve.Services.Space.Homefront;
using Eve.Services.Space.Sites;
using Eve.Services.Space.Waves;
using Eve.Ships;
using Eve.Universe;
using Npgsql;
using Xunit;

namespace Eve.Services.Space.Tests;

/// <summary>The Homefront operations over the real content runtime, scheduler and event bus; only the space (pilots, ships, rocks, messages) and the wallet are fakes.</summary>
public sealed class HomefrontDirectorTests
{
    private const int AmarrSystem = 30_000_001, ExordiumSystem = 30_000_002;
    private const long AmarrDungeon = 10312, CaldariDungeon = 10387;
    private const long Miner = 91, Wingman = 92, Stranger = 93;

    [Fact]
    public void A_gate_reward_is_the_row_of_the_number_of_pilots_and_exordium_pays_by_its_own_table()
    {
        var catalog = HomefrontCatalog.Load();
        Assert.Equal(24, catalog.Operations.Count());
        var operation = catalog.Of(AmarrDungeon)!;
        var table = catalog.RewardOf(operation, 1);
        Assert.Equal([0L, 4_915_200, 12_000_000, 0], new[] { 0, 1, 5, 11 }.Select(table.Each));
        Assert.True(catalog.RewardOf(operation, HomefrontCatalog.ExordiumRegionId).Each(5) < table.Each(5));
        Assert.Equal([0, 500_003, 500_003, 0], new[] { (0.4, 500_003), (0.5, 500_003), (0.9, 500_008), (0.9, 500_010) }.Select(system => HomefrontCatalog.EmpireOf(system.Item1, system.Item2)));
    }

    [PgFact]
    public async Task A_mined_out_rock_pays_once_those_who_took_part_and_are_there()
    {
        await using var rig = await HomefrontRig.CreateAsync();
        var (instance, state) = await rig.OperationAsync(AmarrSystem);
        Assert.Null(state.StartedMs);
        Assert.Empty(rig.Spawner.Alive);

        rig.Place(AmarrSystem, instance, Miner, Wingman, Stranger);
        await rig.TickAsync();
        state = (await rig.OperationAsync(AmarrSystem)).State;
        Assert.NotNull(state.StartedMs);
        Assert.Equal(15, rig.Spawner.Alive.Count);
        Assert.Equal(rig.Spawner.Alive.Order(), state.Ships.Select(ship => ship.ShipId).Order());
        Assert.Equal(5_000, state.RockUnits);
        Assert.Contains(rig.Space.Told, told => told is (Miner, "OnEnteringDungeonRoom"));

        // the wingman shoots a hostile, which is replaced after its time; the stranger only watches
        var dead = state.Ships[0].ShipId;
        await rig.KillAsync(AmarrSystem, dead, Wingman, 5_000);
        await rig.TickAsync();
        Assert.Equal(14, rig.Spawner.Alive.Count);
        for (var step = 0; step < 6; step++)
            await rig.TickAsync();
        Assert.Equal(15, rig.Spawner.Alive.Count);

        await rig.MineAsync(AmarrSystem, state.RockId, Miner, 2_000);
        Assert.Empty(rig.Paid);
        await rig.MineAsync(AmarrSystem, state.RockId, Miner, 0);
        Assert.Equal([(Miner, 6_144_000L), (Wingman, 6_144_000L)], rig.Paid.Select(pay => (pay.CharacterId, pay.Amount)));
        Assert.All(rig.Paid, pay => Assert.Equal((1_000_082L, instance), (pay.CorporationId, pay.InstanceId)));
        Assert.Contains(rig.Space.Told, told => told is (Stranger, "OnIncomingTransmission"));

        // the hostiles and the rock are gone, nothing is paid again, and another operation takes the place
        await rig.TickAsync();
        Assert.Empty(rig.Spawner.Alive);
        Assert.Contains(instance, rig.Space.Removed);
        Assert.Equal(2, rig.Paid.Count);
        await rig.TickAsync(HomefrontDirector.Refill);
        Assert.NotEqual(instance, (await rig.OperationAsync(AmarrSystem)).Instance);
    }

    [PgFact]
    public async Task A_raid_is_complete_when_the_freight_of_four_haulers_is_in_the_container()
    {
        await using var rig = await HomefrontRig.CreateAsync(HomefrontRules.Raid);
        var (instance, _) = await rig.OperationAsync(AmarrSystem);
        rig.Place(AmarrSystem, instance, Miner, Wingman, Stranger);
        await rig.TickAsync();
        Assert.Equal(11, rig.Spawner.Alive.Count);
        long Hauler(HomefrontState state) => Assert.Single(state.Ships, ship => ship.Role == HomefrontRules.Hauler).ShipId;
        var state = (await rig.OperationAsync(AmarrSystem)).State;
        var first = Hauler(state);
        Assert.NotEqual(0, state.ContainerId);

        // only a hauler's wreck has the freight
        Assert.Equal((HomefrontRules.FreightTypeId, 1L), Assert.Single((await rig.Director.CargoOfAsync(AmarrSystem, first, default)).Select(item => (item.TypeId, item.Quantity))));
        Assert.Empty(await rig.Director.CargoOfAsync(AmarrSystem, state.Ships.First(ship => ship.Role != HomefrontRules.Hauler).ShipId, default));

        // a hauler nobody destroys leaves after 90 seconds, and the next one comes 75 seconds later
        for (var step = 0; step < 17; step++)
            await rig.TickAsync();
        Assert.Contains(first, rig.Spawner.Alive);
        await rig.TickAsync();
        Assert.DoesNotContain(first, rig.Spawner.Alive);
        Assert.Equal(10, rig.Spawner.Alive.Count);
        for (var step = 0; step < 14; step++)
            await rig.TickAsync();
        Assert.Equal(10, rig.Spawner.Alive.Count);
        await rig.TickAsync();
        Assert.Equal(11, rig.Spawner.Alive.Count);

        // a hauler that is destroyed is replaced after the same time
        await rig.KillAsync(AmarrSystem, Hauler((await rig.OperationAsync(AmarrSystem)).State), Wingman, 5_000);
        for (var step = 0; step < 14; step++)
            await rig.TickAsync();
        Assert.Equal(0, Hauler((await rig.OperationAsync(AmarrSystem)).State));
        await rig.TickAsync();
        Assert.NotEqual(0, Hauler((await rig.OperationAsync(AmarrSystem)).State));

        rig.Space.Freight.Add((Miner, 3));
        await rig.TickAsync();
        Assert.Equal(3, (await rig.OperationAsync(AmarrSystem)).State.Delivered);
        Assert.Empty(rig.Paid);
        rig.Space.Freight.Add((Miner, 1));
        await rig.TickAsync();
        Assert.Equal(HomefrontRules.Done, await rig.OutcomeAsync(instance));
        Assert.Equal([Miner, Wingman], rig.Paid.Select(pay => pay.CharacterId));
        Assert.Contains(instance, rig.Space.Removed);
        Assert.Empty(rig.Spawner.Alive);
    }

    [PgFact]
    public async Task An_operation_goes_on_after_a_restart_and_the_time_the_host_was_down_does_not_count()
    {
        await using var rig = await HomefrontRig.CreateAsync();
        var (instance, _) = await rig.OperationAsync(AmarrSystem);
        rig.Place(AmarrSystem, instance, Miner);
        await rig.TickAsync();
        await rig.TickAsync();
        var before = (await rig.OperationAsync(AmarrSystem)).State;
        await rig.MineAsync(AmarrSystem, before.RockId, Miner, 1_000);

        rig.Advance(TimeSpan.FromHours(2));
        rig.Spawner.Alive.Clear(); // the scene is made anew
        await rig.RestartAsync();
        await rig.TickAsync();

        var (same, after) = await rig.OperationAsync(AmarrSystem);
        Assert.Equal((instance, before.RockId, 1_000L), (same, after.RockId, after.RockUnits));
        Assert.InRange(after.ElapsedMs - before.ElapsedMs, 1, 2 * HomefrontRules.MaximumStepMs);
        Assert.Equal(15, rig.Spawner.Alive.Count);
        await rig.MineAsync(AmarrSystem, after.RockId, Miner, 0);
        Assert.Equal((Miner, 4_915_200L), Assert.Single(rig.Paid.Select(pay => (pay.CharacterId, pay.Amount))));
    }

    [PgFact]
    public async Task An_operation_left_alone_or_out_of_time_fails_and_pays_nobody()
    {
        await using var rig = await HomefrontRig.CreateAsync();
        var (left, _) = await rig.OperationAsync(AmarrSystem);
        rig.Place(AmarrSystem, left, Miner);
        await rig.TickAsync();
        rig.Space.Pilots.Clear();
        for (var step = 0; step < 14; step++)
            await rig.TickAsync();
        Assert.Equal(HomefrontRules.Abandoned, await rig.OutcomeAsync(left));

        var (late, state) = await rig.OperationAsync(ExordiumSystem);
        rig.Place(ExordiumSystem, late, Miner);
        await rig.TickAsync();
        await rig.MineAsync(ExordiumSystem, (await rig.OperationAsync(ExordiumSystem)).State.RockId, Miner, 1);
        for (var step = 0; step < 122 && await rig.OutcomeAsync(late) is null; step++)
            await rig.TickAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(HomefrontRules.Deadline, await rig.OutcomeAsync(late));
        Assert.Empty(rig.Paid);
    }

    [PgFact]
    public async Task An_operation_is_the_fleets_of_its_first_pilot()
    {
        await using var rig = await HomefrontRig.CreateAsync();
        (rig.Fleets[Miner], rig.Fleets[Wingman]) = (5, 5);
        var (amarr, _) = await rig.OperationAsync(AmarrSystem);
        var (exordium, _) = await rig.OperationAsync(ExordiumSystem);
        foreach (var instance in new[] { amarr, exordium })
        {
            Assert.Null(await rig.Director.RefusalAsync(instance, Stranger, default));
            await rig.Director.EnteredAsync(instance, Miner, default);
            Assert.Null(await rig.Director.RefusalAsync(instance, Miner, default));
            Assert.Null(await rig.Director.RefusalAsync(instance, Wingman, default));
        }
        // in Exordium nobody else comes in; elsewhere one who does is a suspect, if the safety allows it
        Assert.NotNull(await rig.Director.RefusalAsync(exordium, Stranger, default));
        Assert.Null(await rig.Director.RefusalAsync(amarr, Stranger, default));
        await rig.Director.EnteredAsync(amarr, Wingman, default);
        Assert.Empty(rig.Suspects);
        await rig.Director.EnteredAsync(amarr, Stranger, default);
        Assert.Equal([Stranger], rig.Suspects);
        rig.SafetyOn = true;
        Assert.NotNull(await rig.Director.RefusalAsync(amarr, Stranger, default));
    }

    private sealed class HomefrontRig : IAsyncDisposable
    {
        private static readonly DungeonCatalog Dungeons = DungeonCatalog.LoadEmbedded();
        private static readonly Dictionary<long, double> Radii = new() { [DungeonRoomLayout.AccelerationGateTypeId] = 12_706 };
        private readonly NpgsqlDataSource _source;
        private readonly string[] _schemas;
        private readonly HomefrontCatalog _catalog = HomefrontCatalog.Load();
        private long _now = 1_790_000_000_000;

        private HomefrontRig(NpgsqlDataSource source, string[] schemas) => (_source, _schemas) = (source, schemas);

        public FakeSpawner Spawner { get; } = new();
        public FakeSpace Space { get; } = new();
        public Dictionary<long, long> Fleets { get; } = [];
        public List<HomefrontPayment> Paid { get; } = [];
        public List<long> Suspects { get; } = [];
        public bool SafetyOn { get; set; }
        public HomefrontDirector Director { get; private set; } = null!;
        private DurableScheduler Scheduler { get; set; } = null!;
        private EventBus Bus { get; set; } = null!;
        private ContentRuntime Content { get; set; } = null!;

        private string _family = HomefrontRules.MetaliminalMeteoroid;

        public static async Task<HomefrontRig> CreateAsync(string family = HomefrontRules.MetaliminalMeteoroid)
        {
            var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
            var id = Guid.NewGuid().ToString("N")[..12];
            string[] schemas = ["hf_sch_" + id, "hf_evt_" + id, "hf_cnt_" + id];
            await DurableScheduler.MigrateAsync(source, schemas[0]);
            await EventBus.MigrateAsync(source, schemas[1]);
            await ContentRuntime.MigrateAsync(source, schemas[2]);
            var rig = new HomefrontRig(source, schemas) { _family = family };
            await rig.RestartAsync();
            await rig.TickAsync(HomefrontDirector.Refill); // the first operations come with the first run of the population
            return rig;
        }

        /// <summary>New runtime objects over the same records.</summary>
        public async Task RestartAsync()
        {
            Scheduler = new DurableScheduler(_source, () => _now, null, _schemas[0]);
            Bus = new EventBus(_source, Scheduler, null, _schemas[1]);
            Content = new ContentRuntime(_source, Scheduler, Bus, _schemas[2]);
            var systems = new SolarSystemCatalog(
            [
                new SolarSystemInfo(AmarrSystem, "Amarr", 1, 10, 0.9, 500_003),
                new SolarSystemInfo(ExordiumSystem, "Exordium", 2, HomefrontCatalog.ExordiumRegionId, 0.9, 500_001),
                new SolarSystemInfo(30_000_003, "Low", 3, 11, 0.3, 500_002),
            ]);
            Director = new HomefrontDirector(_source, Content, Scheduler, Bus, _catalog, Dungeons, systems, new StarAnchor(), new NpcSelector(NpcAuthority.Load()), Spawner, Space,
                message => throw new InvalidOperationException(message), new HashSet<string> { _family })
            {
                GateRadii = Radii,
                PayAsync = (_, _, payment, _) =>
                {
                    if (Paid.All(paid => paid.OperationKey != payment.OperationKey))
                        Paid.Add(payment);
                    return Task.FromResult<Action?>(null);
                },
                FleetOfAsync = (characterId, _) => Task.FromResult<long?>(Fleets.TryGetValue(characterId, out var fleet) ? fleet : null),
                ForbidsSuspectActAsync = (_, _) => Task.FromResult(SafetyOn),
                FlagSuspectAsync = (characterId, _, _) =>
                {
                    Suspects.Add(characterId);
                    return Task.CompletedTask;
                },
            };
            await Director.AttachAsync();
            await Content.AttachAsync();
            await RunDueAsync();
        }

        public void Advance(TimeSpan span) => _now += (long)span.TotalMilliseconds;

        public Task TickAsync() => TickAsync(HomefrontDirector.Tick);

        public async Task TickAsync(TimeSpan span)
        {
            Advance(span);
            await RunDueAsync();
        }

        private async Task RunDueAsync()
        {
            for (var round = 0; round < 10; round++)
            {
                var ran = await Scheduler.RunDueAsync();
                var delivered = (await Bus.PumpAsync()).Delivered;
                if (ran == 0 && delivered == 0)
                    return;
            }
        }

        public async Task<(long Instance, HomefrontState State)> OperationAsync(int system) => Assert.Single(await Director.ActiveAsync(system));

        public async Task<string?> OutcomeAsync(long instance) => (await Content.GetAsync(instance))!.Data<HomefrontState>()!.Outcome;

        /// <summary>Puts pilots into the operation room.</summary>
        public void Place(int system, long instance, params long[] pilots)
        {
            var state = Content.GetAsync(instance).GetAwaiter().GetResult()!.Data<HomefrontState>()!;
            var room = DungeonRoomLayout.Build(((DungeonFound)Dungeons.GetDungeon(state.DungeonId)).Dungeon, state.Origin, Radii).Room(_catalog.Of(state.DungeonId)!.RoomKey)!;
            Space.Pilots[system] = [.. pilots.Select(pilot => new HomefrontPilot(pilot, room.Anchor))];
        }

        public async Task KillAsync(int system, long shipId, long killer, double damage)
        {
            Spawner.Alive.Remove(shipId);
            await Bus.PublishAsync(ShipKillmailEvent.Topic, new ShipKillmailEvent(null, 0, 0, 0, shipId, 597, system, _now, damage, 1,
                [new ShipKillmailAttacker(killer, 0, 0, 0, 0, 0, 0, damage, null, 0)], []));
            await RunDueAsync();
        }

        public async Task MineAsync(int system, long rockId, long miner, long remaining)
        {
            await Bus.PublishAsync(OreMinedEvent.Topic, new OreMinedEvent(miner, 0, system, 1, 1, 1, 1, default, 1, "ore", 1, 0, 0, AsteroidId: rockId, AsteroidRemaining: remaining));
            await RunDueAsync();
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var schema in _schemas)
            {
                await using var command = _source.CreateCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE");
                await command.ExecuteNonQueryAsync();
            }
            await _source.DisposeAsync();
        }
    }

    private sealed class StarAnchor : ISiteAnchors
    {
        public Task<IReadOnlyList<SiteAnchor>> OfAsync(int solarSystemId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SiteAnchor>>([]);
    }

    private sealed class FakeSpace : IHomefrontSpace
    {
        private long _next = 700;

        public Dictionary<int, IReadOnlyList<HomefrontPilot>> Pilots { get; } = [];
        public Dictionary<long, long> Rocks { get; } = [];
        public List<long> Removed { get; } = [];
        public List<(long CharacterId, long Quantity)> Freight { get; } = [];
        public List<(long CharacterId, string Name)> Told { get; } = [];

        public Task<IReadOnlyList<HomefrontPilot>> PilotsAsync(int solarSystemId, CancellationToken cancellationToken) =>
            Task.FromResult(Pilots.GetValueOrDefault(solarSystemId) ?? []);

        public Task<long> PlaceRockAsync(int solarSystemId, long instanceId, int typeId, long quantity, double[] position)
        {
            if (!Rocks.TryGetValue(instanceId, out var rock))
                Rocks[instanceId] = rock = ++_next;
            return Task.FromResult(rock);
        }

        public Task<long> PlaceContainerAsync(int solarSystemId, long instanceId, int typeId, double[] position) => PlaceRockAsync(solarSystemId, instanceId, typeId, 1, position);

        public Task<IReadOnlyList<(long CharacterId, long Quantity)>> TakeFreightAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long containerId, int typeId,
            CancellationToken cancellationToken)
        {
            IReadOnlyList<(long, long)> taken = [.. Freight];
            Freight.Clear();
            return Task.FromResult(taken);
        }

        public Task RemoveObjectAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, int solarSystemId, long instanceId)
        {
            Removed.Add(instanceId);
            return Task.CompletedTask;
        }

        public void Tell(long characterId, string notification, string idType, params PyValue[] arguments) => Told.Add((characterId, notification));
    }

    private sealed class FakeSpawner : IDungeonNpcSpawner
    {
        private long _next = 4_400_000_000_000_000;

        public HashSet<long> Alive { get; } = [];

        public async Task<DungeonSpawnResult> SpawnAsync(int solarSystemId, double[] origin, NpcSelection selection, int amount, CancellationToken cancellationToken,
            Func<IReadOnlyList<long>, CancellationToken, Task<bool>>? register = null)
        {
            var ships = Enumerable.Range(0, amount).Select(_ => ++_next).ToList();
            if (register is not null && !await register(ships, cancellationToken))
                return new([], null);
            Alive.UnionWith(ships);
            return new(ships, null);
        }

        public bool HasPilotsInSystem(int solarSystemId) => true;
        public bool IsPilotInSystem(long characterId, int solarSystemId) => false;
        public bool IsNpcTracked(int solarSystemId, long shipId) => Alive.Contains(shipId);
        public void Remove(IReadOnlyList<long> shipIds) => Alive.ExceptWith(shipIds);
    }
}
