using System.Text.Json.Nodes;
using Eve.Data;
using Eve.GameStore;
using Eve.Host.MercenaryDens;
using Eve.Host.PublicGateway;
using Eve.Inventory;
using Npgsql;

namespace Eve.Host.Tests;

public sealed class SovHubGatewayTests
{
    [Fact]
    public async Task Workforce_state_requires_an_authenticated_member_with_hub_access()
    {
        const string type = "eve_public.sovereignty.hub.workforce.api.GetStateRequest";
        var checks = new List<SovHubCommand>();
        var handlers = new SovHubGateway(new Dictionary<int, SovHubUpgradeDefinition>(), (command, _) =>
        {
            checks.Add(command);
            return Task.FromResult(command.HubId == 7
                ? new SovHubResult(200)
                : new SovHubResult(403, "sovereignty hub access denied"));
        }, readWorkforce: hub => hub == 7
            ? new SovWorkforce("export", 42, 300, true, 125, new Dictionary<long, ulong>())
            : null,
            mayReadAccount: (account, character) => account == 1 && character == 42).Handlers();

        Task<GatewayAnswer> Read(long account, long hub) => handlers[type](
            new GatewayRequest([], type, Identifier(1, hub), 42) { AuthenticatedAccountId = account }, CancellationToken.None);
        var accepted = await Read(1, 7);
        Assert.Equal(200u, accepted.StatusCode);
        Assert.Equal("eve_public.sovereignty.hub.workforce.api.GetStateResponse", accepted.ResponseTypeName);
        var connected = Field(Field(Field(accepted.Payload, 1).Bytes, 3).Bytes, 5).Bytes;
        Assert.Equal(125ul, Field(connected, 2).Scalar);
        Assert.Equal(SovHubAction.ReadResources, Assert.Single(checks).Action);
        const string configurationType = "eve_public.sovereignty.hub.workforce.api.GetConfigurationRequest";
        var configuration = await handlers[configurationType](
            new GatewayRequest([], configurationType, Identifier(1, 7), 42) { AuthenticatedAccountId = 1 }, CancellationToken.None);
        Assert.Equal(200u, configuration.StatusCode);
        Assert.Equal(300ul, Field(Field(Field(configuration.Payload, 1).Bytes, 3).Bytes, 2).Scalar);
        Assert.Equal(403u, (await Read(2, 7)).StatusCode);
        Assert.Equal(403u, (await Read(1, 8)).StatusCode);
        Assert.Equal(3, checks.Count);
    }

    [Fact]
    public async Task Hub_gateway_uses_the_client_configuration_and_fuel_fields()
    {
        const long character = 90_000_001, hub = 10_200_002, source = 1_001_000_000_007;
        const int type = 81_619;
        var definition = new SovHubUpgradeDefinition(type, 250, 4500, 81_143, 205, 82_600, "test", 0, 0);
        var state = new SovHubView(hub, 30_000_142, 98_000_001, 0,
            [new(definition, 1)], 1_800_000_000_123, new Dictionary<int, uint>(), 0,
            500, 7_974, 500, 7_974, 0, 0);
        var commands = new List<SovHubCommand>();
        var handlers = new SovHubGateway(new Dictionary<int, SovHubUpgradeDefinition> { [type] = definition }, (command, _) =>
        {
            commands.Add(command);
            return Task.FromResult(new SovHubResult(200, State: state));
        }).Handlers();

        var response = await Send(handlers, "upgrade.api.ProcessConfiguration", character,
            Join(Identifier(1, source), Configuration(type, false), Identifier(3, hub)));
        Assert.Equal("eve_public.sovereignty.hub.upgrade.api.ProcessConfigurationResponse", response.ResponseTypeName);
        Assert.Equal(new long[] { type }, UpgradeTypes(response));
        var config = Assert.Single(commands);
        Assert.Equal(hub, config.HubId);
        Assert.Equal(source, Assert.Single(config.NewItems));
        Assert.False(Assert.Single(config.Configuration).Online);
        var stamp = Field(Field(response.Payload, 1).Bytes, 3).Bytes;
        Assert.Equal(123_000_000ul, Field(stamp, 2).Scalar);

        var fuel = await Send(handlers, "fuel.api.Add", character, Join(Identifier(1, source), Varint(2, 17), Identifier(3, hub)));
        Assert.Equal("eve_public.sovereignty.hub.fuel.api.AddResponse", fuel.ResponseTypeName);
        Assert.Empty(fuel.Payload);
        Assert.Equal((hub, source, 17u), (commands[1].HubId, commands[1].FuelItemId, commands[1].FuelAmount));
        Assert.Equal(400u, (await Send(handlers, "fuel.api.Add", character, Join(Identifier(1, source), Identifier(3, hub)))).StatusCode);
        Assert.Equal(2, commands.Count);
        var uninstall = await Send(handlers, "upgrade.api.Uninstall", character,
            Message(1, Join(Identifier(1, hub), Identifier(3, type))));
        Assert.Equal(200u, uninstall.StatusCode);
        Assert.Equal("eve_public.sovereignty.hub.upgrade.api.UninstallResponse", uninstall.ResponseTypeName);
        Assert.Empty(uninstall.Payload);
        Assert.Equal((SovHubAction.Uninstall, hub, type),
            (commands[2].Action, commands[2].HubId, commands[2].UninstallTypeId));
        Assert.Equal(400u, (await Send(handlers, "upgrade.api.Uninstall", character,
            Message(1, Identifier(1, hub)))).StatusCode);
        Assert.Equal(3, commands.Count);
        var notice = SovHubGateway.ResourcesNotice(state);
        Assert.Equal((ulong)hub, Field(Field(notice, 1).Bytes, 1).Scalar);
        Assert.Equal((ulong)state.SystemId, Field(Field(notice, 2).Bytes, 1).Scalar);
        Assert.Equal(7_974ul, Field(Field(notice, 4).Bytes, 1).Scalar);
        Assert.Equal(7_974ul, Field(Field(notice, 4).Bytes, 3).Scalar);
    }

    [Fact]
    public async Task Fuel_settlement_is_independent_of_checkpoint_frequency_and_stops_at_exhaustion()
    {
        const int fuel = 81_143, otherFuel = 81_144, type = 81615, dependent = 81619;
        const long start = 1_800_000_000_000;
        var definitions = new Dictionary<int, SovHubUpgradeDefinition>
        {
            [type] = new(type, 0, 0, fuel, 3, 2, "", 100, 0),
            [dependent] = new(dependent, 550, 0, otherFuel, 5, 0, "", 0, 0),
        };
        var system = new JsonObject
        {
            ["hubReagents"] = new JsonObject { ["81143"] = 7, ["81144"] = 20 },
            ["hubReagentsSettledMs"] = start,
            ["hubUpgradeConfiguration"] = new JsonArray(
                new JsonObject { ["typeID"] = type, ["online"] = true },
                new JsonObject { ["typeID"] = dependent, ["online"] = true }),
        };
        SovHubView Settle(JsonObject row, long at) =>
            PersistenceSovHubGateway.SettleFuel(1, 2, row, definitions, 500, 0, 0, at);

        var once = Settle((JsonObject)system.DeepClone(), start + 7_200_000);
        var initial = Settle(system, start);
        Assert.Equal(5u, initial.Fuel[fuel]);
        var handlers = new SovHubGateway(definitions, (_, _) =>
            Task.FromResult(new SovHubResult(200, State: initial))).Handlers();
        var response = await Send(handlers, "fuel.api.Get", 3, Identifier(1, 1));
        var entry = Assert.Single(ProtoReader.Fields(response.Payload), field =>
            field.Number == 1 && Field(Field(field.Bytes, 1).Bytes, 1).Scalar == fuel);
        Assert.Equal(3ul, Field(entry.Bytes, 3).Scalar);

        for (var i = 1; i <= 59; i++)
        {
            Settle(system, start + i * 60_000);
            system = JsonNode.Parse(system.ToJsonString())!.AsObject();
        }
        Assert.Equal(2u, Settle(system, start + 3_600_000).Fuel[fuel]);
        var stepped = Settle(system, start + 7_200_000);
        Assert.Equal(0u, stepped.Fuel.GetValueOrDefault(fuel));
        Assert.Equal(12u, stepped.Fuel[otherFuel]);
        Assert.Equal(once.Fuel.OrderBy(pair => pair.Key), stepped.Fuel.OrderBy(pair => pair.Key));
        Assert.Equal(once.Upgrades, stepped.Upgrades);
        Assert.DoesNotContain(stepped.Upgrades, upgrade => upgrade.PowerState == 2);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(1_000L)]
    public void Legacy_fuel_timestamps_do_not_charge_upkeep_before_accounting_started(long? legacyTimestamp)
    {
        const int fuel = 81_143, upgrade = 81_615;
        const long start = 1_800_000_000_000;
        var definitions = new Dictionary<int, SovHubUpgradeDefinition>
        {
            [upgrade] = new(upgrade, 0, 0, fuel, 2, 0, "", 0, 0),
        };
        var system = new JsonObject
        {
            ["hubReagents"] = new JsonObject { ["81143"] = 5 },
            ["hubUpgradesUpdatedMs"] = 1_000L,
            ["hubUpgradeConfiguration"] = new JsonArray(new JsonObject { ["typeID"] = upgrade, ["online"] = true }),
        };
        if (legacyTimestamp is { } timestamp)
            system["hubReagentsUpdatedMs"] = timestamp;

        var initial = PersistenceSovHubGateway.SettleFuel(1, 2, system, definitions, 500, 0, 0, start);
        Assert.Equal(5u, initial.Fuel[fuel]);
        Assert.Equal(Eve.Services.Core.SovUpgradeBudget.PowerStateOnline, Assert.Single(initial.Upgrades).PowerState);

        var reloaded = JsonNode.Parse(system.ToJsonString())!.AsObject();
        var afterAnHour = PersistenceSovHubGateway.SettleFuel(1, 2, reloaded, definitions, 500, 0, 0, start + 3_600_000);
        Assert.Equal(3u, afterAnHour.Fuel[fuel]);
    }

    [Fact]
    public void Den_workforce_changes_at_the_anarchy_threshold_after_a_reinforcement_pause()
    {
        const long started = 1_800_000_000_000;
        const int system = 30_000_142;
        var den = new MercenaryDen(1, 85_230, system, 40_000_001, 11, 2, 90_000_001, 98_000_001, 0,
            [0, 0, 0], started - 1, 1_000, started)
        {
            Active = true, Paused = true, State = OrbitalState.ArmorReinforce,
            Anarchy = 39, AnarchyAtMs = started, PausedAtMs = started + 7_200_000,
            TimerEndMs = started + 18_000_000,
        };
        var crossing = started + 28_080_000;
        Assert.Equal(crossing, Assert.Single(MercenaryDenRules.WorkforceChanges(den, started, crossing)));
        Assert.Equal(0, MercenaryDenRules.WorkforceAt(den, crossing - 1));
        Assert.Equal(100, MercenaryDenRules.WorkforceAt(den, crossing));
    }

    [PgFact]
    public async Task Den_workforce_reduces_upkeep_only_after_the_threshold_and_reloads_after_removal()
    {
        const int system = 30_000_142, upgrade = 81_615, fuel = 81_143;
        const long hub = 10_200_002, hook = 10_200_003, denId = 10_200_004, hour = 3_600_000;
        const long start = 1_800_000_000_000;
        var now = start + 2 * hour;
        var schema = "sov_den_fuel_" + Guid.NewGuid().ToString("N")[..10];
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        try
        {
            await SovDevelopmentIndex.MigrateAsync(source, schema);
            await using var store = new PersistenceStore(source, schema);
            await store.EnsureSchemaAsync();
            await using var owner = await OwnerSession.StartAsync(store, PersistenceRoles.World, schema);
            await using var cache = new GameStoreCache(store, owner, new GameStoreCacheOptions { ProcessRole = PersistenceRoles.World });
            await cache.LoadAsync("sovereignty");
            Assert.True(cache.Write("sovereignty", null, new JsonObject
            {
                ["systems"] = new JsonObject
                {
                    ["30000142"] = new JsonObject
                    {
                        ["infrastructureHubID"] = hub,
                        ["hubReagentsSettledMs"] = start,
                        ["hubReagents"] = new JsonObject { ["81143"] = 20 },
                        ["hubUpgradeConfiguration"] = new JsonArray(new JsonObject { ["typeID"] = upgrade, ["online"] = true }),
                    },
                },
                ["skyhooks"] = new JsonObject
                {
                    ["10200003"] = new JsonObject
                    {
                        ["itemID"] = hook, ["typeID"] = SkyhookRules.TypeId, ["solarSystemID"] = system,
                        ["workforce"] = 1_000, ["productionActive"] = true,
                    },
                },
            }).Success);
            await cache.FlushTableAndWaitAsync("sovereignty");

            var dens = new OrbitalStore<MercenaryDen>(source, schema, "mercenary_dens");
            var den = new MercenaryDen(denId, 85_230, system, 40_000_001, 11, hook, 90_000_001,
                98_000_001, 0, [0, 0, 0], start - hour, 1_000, start)
            {
                Active = true, Paused = false, Anarchy = 39, AnarchyAtMs = start + hour - 17_280_000,
            };
            await dens.AddAsync(den);
            using var gate = new SemaphoreSlim(1);
            PersistenceSovHubGateway Hubs(GameStoreCache current, OrbitalStore<MercenaryDen> orbitals) => new(
                source, store, owner, current, gate, new PgItemStore(source),
                new Dictionary<int, SovHubUpgradeDefinition> { [upgrade] = new(upgrade, 0, 950, fuel, 4, 0, "", 0, 0) },
                new Eve.Universe.StargateGraph([]), () => now, (_, _) => ValueTask.FromResult((0L, 0L)),
                (_, _, _, _) => ValueTask.FromResult(false), (_, _, _, _) => Task.FromResult(0L), (_, _) => { })
            {
                ReadDens = () => orbitals.All,
            };
            var gateway = Hubs(cache, dens);
            JsonObject SystemRow(GameStoreCache current) =>
                Assert.IsType<JsonObject>(current.Read("sovereignty", "/systems/30000142").Data);
            Assert.Equal(16u, gateway.ReadView(hub, system, SystemRow(cache)).Fuel[fuel]);

            Action? committed = null;
            Assert.True(await dens.RemoveAsync(denId, beforeCommit: async (connection, transaction) =>
                committed = await gateway.StageSkyhookProjectionsAsync(connection, transaction, system, [], now,
                    CancellationToken.None, dens.All, [])));
            committed!();
            await using var reopened = new GameStoreCache(store, owner, new GameStoreCacheOptions { ProcessRole = PersistenceRoles.World });
            await reopened.LoadAsync("sovereignty");
            var reloaded = new OrbitalStore<MercenaryDen>(source, schema, "mercenary_dens");
            await reloaded.LoadAsync();
            Assert.Empty(reloaded.All);
            now += hour;
            Assert.Equal(12u, Hubs(reopened, reloaded).ReadView(hub, system, SystemRow(reopened)).Fuel[fuel]);
        }
        finally
        {
            await using var command = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await command.ExecuteNonQueryAsync();
        }
    }

    [PgFact]
    public async Task Hub_gateway_installs_reorders_and_deposits_from_the_ship_then_reads_committed_state()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var sovSchema = $"sov_hub_{suffix}";
        var inventorySchema = $"sov_items_{suffix}";
        var eventsSchema = $"sov_events_{suffix}";
        const long character = 90_000_001, corporation = 98_000_001, hub = 10_200_002, system = 30_000_142;
        const long alliance = 98_000_002, peerHub = 10_200_005;
        const int peerSystem = (int)system + 1;
        const int firstType = 81_615, secondType = 81_619, fuelType = 81_143;
        const long skyhook = 10_200_003, denId = 10_200_004;
        long now = 1_800_000_000_000;

        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        try
        {
            await PgItemStore.MigrateAsync(source, inventorySchema);
            await SovDevelopmentIndex.MigrateAsync(source, sovSchema);
            await Eve.Events.EventBus.MigrateAsync(source, eventsSchema);
            await Eve.Scheduler.DurableScheduler.MigrateAsync(source, eventsSchema);
            await using var scheduler = new Eve.Scheduler.DurableScheduler(source, () => now, null, eventsSchema);
            var bus = new Eve.Events.EventBus(source, scheduler, null, eventsSchema);
            var suppressionChanges = new List<(long System, bool Online)>();
            bus.Subscribe("test.suppression", [PersistenceSovHubGateway.CynoSuppressionChangedTopic], (context, _) =>
            {
                var change = context.Event.Payload<PersistenceSovHubGateway.CynoSuppressionChanged>()!;
                suppressionChanges.Add((change.SolarSystemId, change.Online));
                return Task.CompletedTask;
            }, startAt: Eve.Events.StartAt.Beginning);
            await bus.PumpAsync();
            var items = new PgItemStore(source, inventorySchema);
            await using var store = new PersistenceStore(source, sovSchema);
            await store.EnsureSchemaAsync();
            await using var owner = await OwnerSession.StartAsync(store, PersistenceRoles.World, suffix);
            await using var cache = new GameStoreCache(store, owner, new GameStoreCacheOptions { ProcessRole = PersistenceRoles.World });
            await cache.LoadAsync("sovereignty");
            Assert.True(cache.Write("sovereignty", null, new JsonObject
            {
                ["skyhooks"] = new JsonObject
                {
                    [skyhook.ToString(System.Globalization.CultureInfo.InvariantCulture)] = new JsonObject
                    {
                        ["itemID"] = skyhook,
                        ["typeID"] = SkyhookRules.TypeId,
                        ["solarSystemID"] = system,
                        ["productionActive"] = true,
                        ["workforce"] = 8_860,
                    },
                },
                ["systems"] = new JsonObject
                {
                    [system.ToString(System.Globalization.CultureInfo.InvariantCulture)] = new JsonObject
                    {
                        ["infrastructureHubID"] = hub,
                        ["corporationID"] = corporation,
                    },
                },
            }).Success);
            await cache.FlushTableAndWaitAsync("sovereignty");

            long ship, first, second, fuel;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var tx = await connection.BeginTransactionAsync())
            {
                ship = await items.CreateAsync(connection, tx, new NewItem(587, character, system, 0, Singleton: true));
                first = await items.CreateAsync(connection, tx, new NewItem(firstType, character, ship, 5, Quantity: 2));
                second = await items.CreateAsync(connection, tx, new NewItem(secondType, character, ship, 185));
                fuel = await items.CreateAsync(connection, tx, new NewItem(fuelType, character, ship, 185, Quantity: 40));
                await tx.CommitAsync();
            }

            using var gate = new SemaphoreSlim(1);
            var definitions = new Dictionary<int, SovHubUpgradeDefinition>
            {
                [firstType] = new(firstType, 30, 0, fuelType, 2, 10, "A", 0, 0),
                [secondType] = new(secondType, 30, 8_000, 0, 0, 0, "B", 0, 0),
            };
            var changes = new List<Eve.Ships.ItemChanged>();
            var dens = new OrbitalStore<MercenaryDen>(source, sovSchema, "mercenary_dens");
            PersistenceSovHubGateway Hubs(GameStoreCache snapshot) => new(
                source, store, owner, snapshot, gate, items, definitions,
                new Eve.Universe.StargateGraph([((int)system, peerSystem)]), () => now,
                (id, _) => ValueTask.FromResult((id == character ? corporation : 0L, 0L)),
                (_, _, _, _) => ValueTask.FromResult(false),
                (id, _, _, _) => Task.FromResult(id == character ? ship : 0L),
                (_, changed) => changes.AddRange(changed),
                denWorkforceOf: id => MercenaryDenRules.WorkforceBySkyhook(dens.All, id, now), events: bus)
            {
                MayManageAsync = (_, _, actor, corp, _) => Task.FromResult(actor == character && corp == corporation),
            };
            SovHubGateway Gateway(GameStoreCache snapshot)
            {
                var persistence = Hubs(snapshot);
                return new(definitions, persistence.ExecuteAsync, readWorkforce: persistence.ReadWorkforce,
                    mayReadAccount: (account, actor) => account == 1 && actor == character);
            }
            var handlers = Gateway(cache).Handlers();

            var firstSave = await Send(handlers, "upgrade.api.ProcessConfiguration", character,
                Join(Identifier(1, first), Configuration(firstType, true), Identifier(3, hub)));
            Assert.Equal(new long[] { firstType }, UpgradeTypes(firstSave));
            var invalidSave = await Send(handlers, "upgrade.api.ProcessConfiguration", character,
                Join(Identifier(1, second), Configuration(secondType + 1, true), Identifier(3, hub)));
            Assert.Equal(404u, invalidSave.StatusCode);
            Assert.Equal(1, Assert.IsType<Item>(await items.GetAsync(second)).Quantity);
            Assert.Single(changes);
            var secondSave = await Send(handlers, "upgrade.api.ProcessConfiguration", character,
                Join(Identifier(1, first), Identifier(1, second), Configuration(secondType, false), Configuration(firstType, true), Identifier(3, hub)));
            Assert.Equal(new long[] { secondType, firstType }, UpgradeTypes(secondSave));
            Assert.Null(await items.GetAsync(second));
            Assert.Equal(1, Assert.IsType<Item>(await items.GetAsync(first)).Quantity);

            var reorder = await Send(handlers, "upgrade.api.ProcessConfiguration", character,
                Join(Configuration(firstType, false), Configuration(secondType, true), Identifier(3, hub)));
            Assert.Equal(new long[] { firstType, secondType }, UpgradeTypes(reorder));
            await bus.PumpAsync();
            Assert.Equal([(system, true)], suppressionChanges);
            Assert.Equal(200u, (await Send(handlers, "upgrade.api.ProcessConfiguration", character,
                Join(Configuration(firstType, false), Configuration(secondType, false), Identifier(3, hub)))).StatusCode);
            await bus.PumpAsync();
            Assert.Equal([(system, true), (system, false)], suppressionChanges);
            Assert.Equal(200u, (await Send(handlers, "upgrade.api.ProcessConfiguration", character,
                Join(Configuration(firstType, false), Configuration(secondType, true), Identifier(3, hub)))).StatusCode);
            await bus.PumpAsync();
            Assert.Equal([(system, true), (system, false), (system, true)], suppressionChanges);
            var deposit = Join(Identifier(1, fuel), Varint(2, 15), Identifier(3, hub));
            Assert.Equal(403u, (await Send(handlers, "fuel.api.Add", character + 1, deposit)).StatusCode);
            Assert.Equal(400u, (await Send(handlers, "fuel.api.Add", character,
                Join(Identifier(1, fuel), Varint(2, 41), Identifier(3, hub)))).StatusCode);
            Assert.Equal(200u, (await Send(handlers, "fuel.api.Add", character, deposit)).StatusCode);
            Assert.Equal(25, Assert.IsType<Item>(await items.GetAsync(fuel)).Quantity);
            Assert.Equal(new long[] { first, second, fuel }, changes.Select(change => change.After.Id));

            await using var reopened = new GameStoreCache(store, owner, new GameStoreCacheOptions { ProcessRole = PersistenceRoles.World });
            await reopened.LoadAsync("sovereignty");
            var reads = Gateway(reopened).Handlers();
            var readback = await Send(reads, "upgrade.api.GetHubUpgrades", character, Identifier(1, hub));
            Assert.Equal(reorder.Payload, readback.Payload);
            var fuelRead = await Send(reads, "fuel.api.Get", character, Identifier(1, hub));
            Assert.Equal(200u, fuelRead.StatusCode);
            var row = Field(fuelRead.Payload, 1).Bytes;
            Assert.Equal((ulong)fuelType, Field(Field(row, 1).Bytes, 1).Scalar);
            Assert.Equal(15ul, Field(row, 2).Scalar);

            // what the sites of the upgrades are placed by: only what runs, not what is installed
            Assert.Equal([secondType], Hubs(reopened).OnlineUpgrades((int)system));
            Assert.Equal([((int)system, secondType)], Hubs(reopened).OnlineUpgradesOf(new HashSet<int> { firstType, secondType }));
            Assert.Empty(Hubs(reopened).OnlineUpgradesOf(new HashSet<int> { firstType }));
            Assert.Empty(Hubs(reopened).OnlineUpgrades((int)system + 1));

            async Task AssertWorkforce(ulong expected)
            {
                var resources = await Send(reads, "api.GetResources", character, Identifier(1, hub));
                Assert.Equal(200u, resources.StatusCode);
                var workforce = Field(resources.Payload, 2).Bytes;
                Assert.Equal(expected, Field(workforce, 1).Scalar);
                Assert.Equal(expected, Field(workforce, 3).Scalar);
            }

            await AssertWorkforce(8_860);
            var den = new MercenaryDen(denId, 85_230, (int)system, 40_000_001, 11, skyhook, character, corporation, 0,
                [0, 0, 0], now + 1, 8_860, now + 1) { Anarchy = 40, AnarchyAtMs = now };
            await dens.AddAsync(den);
            await AssertWorkforce(8_860);
            await dens.ChangeAsync(denId, saved => saved with { Active = true, ActivateAtMs = now });
            await AssertWorkforce(7_974);
            Assert.Empty(Hubs(reopened).OnlineUpgrades((int)system));

            dens = new OrbitalStore<MercenaryDen>(source, sovSchema, "mercenary_dens");
            await dens.LoadAsync();
            await AssertWorkforce(7_974);

            Assert.True(await dens.RemoveAsync(denId));
            await AssertWorkforce(8_860);
            Assert.Equal([secondType], Hubs(reopened).OnlineUpgrades((int)system));

            // Both resource views and the installed upgrade use the same workforce budget.
            Assert.True(reopened.Write("sovereignty", $"/systems/{system}/allianceID", JsonValue.Create(alliance)).Success);
            Assert.True(reopened.Write("sovereignty", $"/systems/{system}/workforceConfiguration", new JsonObject
            {
                ["mode"] = "export",
                ["destinationSystemID"] = peerSystem,
                ["amount"] = 1_000,
            }).Success);
            Assert.True(reopened.Write("sovereignty", $"/systems/{peerSystem}", new JsonObject
            {
                ["infrastructureHubID"] = peerHub,
                ["corporationID"] = corporation,
                ["allianceID"] = alliance,
                ["workforceConfiguration"] = new JsonObject
                {
                    ["mode"] = "import",
                    ["sourceSystemIDs"] = new JsonArray(JsonValue.Create(system)),
                },
            }).Success);
            await reopened.FlushTableAndWaitAsync("sovereignty");

            async Task CheckResources(IReadOnlyDictionary<string, GatewayHandler> gateways, long hubId, ulong total, ulong local)
            {
                var response = await Send(gateways, "api.GetResources", character, Identifier(1, hubId));
                Assert.Equal(200u, response.StatusCode);
                var workforce = Field(response.Payload, 2).Bytes;
                var fields = ProtoReader.Fields(workforce);
                Assert.Equal(total, fields.SingleOrDefault(field => field.Number == 1).Scalar);
                Assert.Equal(local, fields.SingleOrDefault(field => field.Number == 3).Scalar);
            }
            await CheckResources(reads, hub, 7_860, 8_860);
            await CheckResources(reads, peerHub, 1_000, 0);
            Assert.Empty(Hubs(reopened).OnlineUpgrades((int)system));

            Assert.Equal(200u, (await Send(reads, "upgrade.api.ProcessConfiguration", character,
                Join(Configuration(firstType, true), Configuration(secondType, true), Identifier(3, hub)))).StatusCode);
            now += 900_000;
            Assert.Equal(200u, (await Send(reads, "fuel.api.Add", character,
                Join(Identifier(1, fuel), Varint(2, 1), Identifier(3, hub)))).StatusCode);
            now += 900_000;
            await using var restarted = new GameStoreCache(store, owner, new GameStoreCacheOptions { ProcessRole = PersistenceRoles.World });
            await restarted.LoadAsync("sovereignty");
            var restartedReads = Gateway(restarted).Handlers();
            var afterRestart = await Send(restartedReads, "fuel.api.Get", character, Identifier(1, hub));
            var fuelRow = Field(afterRestart.Payload, 1).Bytes;
            Assert.Equal(5ul, Field(fuelRow, 2).Scalar);
            Assert.Equal(2ul, Field(fuelRow, 3).Scalar);
            await CheckResources(restartedReads, hub, 7_860, 8_860);
            await CheckResources(restartedReads, peerHub, 1_000, 0);
            var network = await Send(restartedReads, "workforce.api.GetNetworkableHubs", character, Identifier(1, hub));
            Assert.Equal(200u, network.StatusCode);
            var networked = Field(network.Payload, 1).Bytes;
            Assert.Equal((ulong)peerHub, Field(Field(networked, 1).Bytes, 1).Scalar);
            Assert.Equal((ulong)peerSystem, Field(Field(networked, 2).Bytes, 1).Scalar);
            Assert.Equal(1_000ul, Field(Field(Field(Field(networked, 4).Bytes, 2).Bytes, 1).Bytes, 2).Scalar);

            var export = Message(2, Message(3, Join(Varint(2, 2_000), Identifier(3, peerSystem))));
            Assert.Equal(403u, (await Send(restartedReads, "workforce.api.Configure", character + 1,
                Join(Identifier(1, hub), export))).StatusCode);
            Assert.Equal(200u, (await Send(restartedReads, "workforce.api.Configure", character,
                Join(Identifier(1, hub), export))).StatusCode);
            await using var afterWorkforce = new GameStoreCache(store, owner, new GameStoreCacheOptions { ProcessRole = PersistenceRoles.World });
            await afterWorkforce.LoadAsync("sovereignty");
            var afterWorkforceReads = Gateway(afterWorkforce).Handlers();
            await CheckResources(afterWorkforceReads, hub, 6_860, 8_860);
            await CheckResources(afterWorkforceReads, peerHub, 2_000, 0);

            var uninstall = Message(1, Join(Identifier(1, hub), Identifier(3, firstType)));
            Assert.Equal(403u, (await Send(afterWorkforceReads, "upgrade.api.Uninstall", character + 1, uninstall)).StatusCode);
            Assert.Equal(200u, (await Send(afterWorkforceReads, "upgrade.api.Uninstall", character, uninstall)).StatusCode);
            await using var afterUninstall = new GameStoreCache(store, owner, new GameStoreCacheOptions { ProcessRole = PersistenceRoles.World });
            await afterUninstall.LoadAsync("sovereignty");
            var afterUninstallReads = Gateway(afterUninstall).Handlers();
            Assert.Equal(new long[] { secondType }, UpgradeTypes(await Send(afterUninstallReads, "upgrade.api.GetHubUpgrades", character, Identifier(1, hub))));
            Assert.Equal(404u, (await Send(afterUninstallReads, "upgrade.api.Uninstall", character, uninstall)).StatusCode);
            var settledFuel = Field((await Send(afterUninstallReads, "fuel.api.Get", character, Identifier(1, hub))).Payload, 1).Bytes;
            Assert.Equal(5ul, Field(settledFuel, 2).Scalar);
            Assert.Equal(0ul, ProtoReader.Fields(settledFuel).SingleOrDefault(field => field.Number == 3).Scalar);

            // Reconcile an old active projection for a hook whose deployed record already has production paused.
            var projectionPath = $"/skyhooks/{skyhook}";
            var previous = Assert.IsType<JsonObject>(afterUninstall.Read("sovereignty", projectionPath).Data);
            var paused = (JsonObject)previous.DeepClone();
            paused["productionActive"] = false;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                var committed = await Hubs(afterUninstall).StageSkyhookProjectionAsync(
                    connection, transaction, skyhook, (int)system, previous, paused, now, CancellationToken.None);
                await transaction.CommitAsync();
                committed();
            }
            await using var repaired = new GameStoreCache(store, owner, new GameStoreCacheOptions { ProcessRole = PersistenceRoles.World });
            await repaired.LoadAsync("sovereignty");
            await CheckResources(Gateway(repaired).Handlers(), hub, 0, 0);
            await CheckResources(Gateway(repaired).Handlers(), peerHub, 0, 0);

            Assert.True(afterUninstall.Write("sovereignty", $"/systems/{system}/infrastructureHubID", JsonValue.Create(0L)).Success);
            await afterUninstall.FlushTableAndWaitAsync("sovereignty");
            await CheckResources(afterUninstallReads, peerHub, 0, 0);
        }
        finally
        {
            await using var connection = await source.OpenConnectionAsync();
            await using var command = new NpgsqlCommand($"DROP SCHEMA IF EXISTS {sovSchema} CASCADE; DROP SCHEMA IF EXISTS {inventorySchema} CASCADE; DROP SCHEMA IF EXISTS {eventsSchema} CASCADE", connection);
            await command.ExecuteNonQueryAsync();
        }
    }

    private static Task<GatewayAnswer> Send(IReadOnlyDictionary<string, GatewayHandler> handlers, string method, long character, byte[] payload)
    {
        var type = $"eve_public.sovereignty.hub.{method}Request";
        return handlers[type](new GatewayRequest([], type, payload, character) { AuthenticatedAccountId = 1 }, CancellationToken.None);
    }

    private static long[] UpgradeTypes(GatewayAnswer answer)
    {
        Assert.Equal(200u, answer.StatusCode);
        return ProtoReader.Fields(Field(answer.Payload, 1).Bytes).Where(field => field.Number == 2)
            .Select(field => (long)Field(Field(Field(Field(field.Bytes, 2).Bytes, 1).Bytes, 1).Bytes, 1).Scalar)
            .ToArray();
    }

    private static ProtoField Field(ReadOnlyMemory<byte> message, int number) =>
        Assert.Single(ProtoReader.Fields(message), field => field.Number == number);

    private static byte[] Configuration(long type, bool online) =>
        Message(2, Join(Identifier(1, type), Varint(2, online ? 1ul : 0)));

    private static byte[] Identifier(int field, long id) => Message(field, Varint(1, (ulong)id));
    private static byte[] Message(int field, byte[] body)
    {
        var writer = new ProtoWriter();
        writer.Message(field, body);
        return writer.ToArray();
    }

    private static byte[] Varint(int field, ulong value)
    {
        var writer = new ProtoWriter();
        writer.Uint(field, value);
        return writer.ToArray();
    }

    private static byte[] Join(params byte[][] fields) => fields.SelectMany(field => field).ToArray();
}
