using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using System.Text.Json;
using Eve.AccessGroups;
using Eve.Data;
using Eve.Dogma;
using Eve.GameStore;
using Eve.Identity;
using Eve.Macho;
using Eve.Marshal;
using Eve.Characters;
using Eve.Corporations;
using Eve.Inventory;
using Eve.Services;
using Eve.Sde;
using Eve.Scheduler;
using Eve.Ships;
using Eve.Space;
using Eve.Structures;
using Eve.Universe;
using Npgsql;

namespace Eve.Host.Tests;

/// <summary>
/// The structures schema through the real host composition (HostComposition.BuildAsync, the path eve-host runs), on scratch PostgreSQL schemas. The game
/// store's table is seeded before the host starts, so the start-up copy (ST-0) is what the host reads; the calls go through the registry the dispatcher uses.
/// </summary>
[Collection("host-composition")]
public sealed class StructureCompositionTests : IAsyncLifetime
{
    private const long Corporation = 98_000_001;
    private const long StructureId = 1_001;
    private const long Jita = 30_000_142;
    private const int Astrahus = 35_832;
    private const int Metenox = 81_826;

    /// <summary>The environment the host reads: every schema on its own scratch name, plus the no-simulation switch.</summary>
    private static readonly string[] SchemaVariables =
    [
        "EVE_IDENTITY_SCHEMA", "EVE_GLOBAL_CONFIG_SCHEMA", "EVE_CHARACTERS_SCHEMA", "EVE_INVENTORY_SCHEMA", "EVE_SKILLS_SCHEMA", "EVE_WALLET_SCHEMA",
        "EVE_FITTING_SCHEMA", "EVE_NPC_SCHEMA", "EVE_SPACE_SCHEMA", "EVE_GAMESTORE_SCHEMA", "EVE_ASSET_SAFETY_SCHEMA", "EVE_CORPORATIONS_SCHEMA",
        "EVE_MARKET_SCHEMA", "EVE_FLEET_SCHEMA", "EVE_INDUSTRY_SCHEMA", "EVE_SCHEDULER_SCHEMA", "EVE_EVENTS_SCHEMA", "EVE_RELATIONS_SCHEMA",
        "EVE_CONTENT_SCHEMA", "EVE_CRIMEWATCH_SCHEMA", "EVE_STRUCTURES_SCHEMA", "EVE_ACCESS_GROUPS_SCHEMA",
        "EVE_TRADE_SCHEMA", "EVE_BOOKMARKS_SCHEMA", "EVE_ESS_SCHEMA",
    ];

    private readonly string _prefix = "sc" + Guid.NewGuid().ToString("N")[..10];
    private readonly Dictionary<string, string?> _saved = [];
    private readonly List<string> _schemas = [];

    private string Schema(string variable) => variable["EVE_".Length..^"_SCHEMA".Length].ToLowerInvariant() is var name ? $"{_prefix}_{name}" : "";

    public Task InitializeAsync()
    {
        foreach (var variable in SchemaVariables)
        {
            _saved[variable] = Environment.GetEnvironmentVariable(variable);
            var schema = Schema(variable);
            _schemas.Add(schema);
            Environment.SetEnvironmentVariable(variable, schema);
        }
        // no simulation, and no market seed from ESI: the host would fetch the live market when it starts (as MarketHostTests skips it)
        foreach (var (name, value) in new[] { ("EVE_SIM", "off"), ("EVE_MARKET_SEED", "skip"), ("EVE_WORMHOLES", "off") })
        {
            _saved[name] = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, value);
        }
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL");
        if (url is not null)
        {
            await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
            foreach (var schema in _schemas)
            {
                await using var command = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
                await command.ExecuteNonQueryAsync();
            }
        }
        foreach (var (name, value) in _saved) Environment.SetEnvironmentVariable(name, value);
    }

    private sealed class Sink : IPacketSink
    {
        public List<PyValue> Packets { get; } = [];
        public void Send(PyValue packet) => Packets.Add(packet);
    }

    private sealed class FakeSimulationLink : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly TaskCompletionSource _connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task _serve;

        private FakeSimulationLink()
        {
            _listener.Start();
            _serve = ServeAsync();
        }

        public string Endpoint => $"tcp:127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

        public Task Connected => _connected.Task;

        public static FakeSimulationLink Start() => new();

        private async Task ServeAsync()
        {
            try
            {
                using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                await using var stream = client.GetStream();
                var length = new byte[sizeof(uint)];
                await stream.ReadExactlyAsync(length, _stop.Token);
                var payload = new byte[BinaryPrimitives.ReadUInt32LittleEndian(length)];
                await stream.ReadExactlyAsync(payload, _stop.Token);
                Assert.IsType<SimHello>(SimCodec.Decode(payload));
                var response = SimCodec.Encode(new SimHelloAck(SimCodec.ProtocolVersion, 30));
                await stream.WriteAsync(response, _stop.Token);
                _connected.TrySetResult();
                while (!_stop.IsCancellationRequested)
                {
                    await stream.ReadExactlyAsync(length, _stop.Token);
                    var commandPayload = new byte[BinaryPrimitives.ReadUInt32LittleEndian(length)];
                    await stream.ReadExactlyAsync(commandPayload, _stop.Token);
                    if (SimCodec.Decode(commandPayload) is not SimCommand { Code: SimCommands.Measure } command) continue;
                    var measured = SimCodec.Encode(new SimMeasured(command.SessionId, command.Code, 0));
                    await stream.WriteAsync(measured, _stop.Token);
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
            }
            catch (Exception error)
            {
                _connected.TrySetException(error);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            await _serve;
            _stop.Dispose();
        }
    }

    private static HostSettings Settings() => HostTestDatabase.Settings();

    private static ServiceCall Call(ClientSession session, string method, long id, params PyValue[] args) =>
        new() { Session = session, Method = method, Args = args, CallId = new PyInt(id) };

    /// <summary>A station manager of the corporation, the role the description and the profile calls ask for (2048).</summary>
    private static ClientSession ManagerSession(long characterId)
    {
        var session = new ClientSession(new Sink()) { SessionId = 401 };
        session.Set("charid", new PyInt(characterId));
        session.Set("corpid", new PyInt(Corporation));
        session.Set("corprole", new PyInt(2048));
        return session;
    }

    /// <summary>A structure in the game store's legacy shape: a working Astrahus in Jita, shield stage, full power.</summary>
    private static JsonObject SeededRow(long structureId, int state, long stateStartedMs, long stateEndsMs, int upkeep, int typeId = Astrahus) => new()
    {
        ["structureID"] = structureId,
        ["typeID"] = typeId,
        ["solarSystemID"] = Jita,
        ["ownerCorpID"] = Corporation,
        ["itemName"] = "Seeded " + structureId,
        ["position"] = new JsonObject { ["x"] = 1.0, ["y"] = 2.0, ["z"] = 3.0 },
        ["state"] = state,
        ["upkeepState"] = upkeep,
        ["stateStartedAt"] = stateStartedMs,
        ["stateEndsAt"] = stateEndsMs,
        ["hasQuantumCore"] = true,
    };

    [PgFact]
    public async Task PosMgr_production_cycle_is_restored_and_executed_by_the_real_host_scheduler()
    {
        const long corporationId = Corporation;
        const int towerTypeId = 12_235;
        const int materialTypeId = 34;
        const int systemId = (int)Jita;
        var nowMs = 1_790_646_377_000L;
        var firstHost = await HostComposition.BuildAsync(Settings(), () => nowMs);
        await firstHost.ShutdownAsync();

        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        var spaceSchema = Schema("EVE_SPACE_SCHEMA");
        var inventorySchema = Schema("EVE_INVENTORY_SCHEMA");
        var items = new PgItemStore(source, inventorySchema);
        var deployed = new PgDeployedStore(source, spaceSchema);
        var sde = new SdeReader(source);
        var dogma = await DogmaStatic.LoadAsync(sde);
        var (towerGroupId, siloTypeId, siloGroupId) = await ReadPosTypesAsync(source, towerTypeId);
        await dogma.EnsureTypesAsync([towerTypeId, siloTypeId, materialTypeId]);
        var periodAttribute = Assert.IsType<int>(dogma.AttributeId("posControlTowerPeriod"));
        var periodMs = checked((long)dogma.Type(towerTypeId)!.Attributes[periodAttribute]);
        var onliningDelayAttribute = Assert.IsType<int>(dogma.AttributeId("onliningDelay"));
        var moduleOnliningDelayMs = checked((long)dogma.Type(siloTypeId)!.Attributes[onliningDelayAttribute]);
        var moduleOnlineDueMs = nowMs + 1_000;
        var moduleOnlineStartedAtMs = moduleOnlineDueMs - moduleOnliningDelayMs;
        long towerItem;
        long sourceItem;
        long destinationItem;
        long pendingModuleItem;
        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            towerItem = await items.CreateAsync(connection, transaction, new NewItem(towerTypeId, corporationId, systemId, 0, Singleton: true));
            sourceItem = await items.CreateAsync(connection, transaction, new NewItem(siloTypeId, corporationId, systemId, 0, Singleton: true));
            destinationItem = await items.CreateAsync(connection, transaction, new NewItem(siloTypeId, corporationId, systemId, 0, Singleton: true));
            pendingModuleItem = await items.CreateAsync(connection, transaction, new NewItem(siloTypeId, corporationId, systemId, 0, Singleton: true));
            _ = await items.CreateAsync(connection, transaction, new NewItem(materialTypeId, corporationId, sourceItem, 0, 3));
            await transaction.CommitAsync();
        }
        var position = new[] { 1.0, 2.0, 3.0 };
        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await deployed.SaveAsync(connection, transaction, new DeployedRecord(towerItem, "control_tower", systemId, "Composition test tower", towerTypeId,
                towerGroupId, position, 1_000, corporationId, checked((int)corporationId), 0, 0, long.MaxValue, ActivateAtMs: 0));
            await deployed.SaveAsync(connection, transaction, new DeployedRecord(sourceItem, "starbase_module", systemId, "Composition source silo", siloTypeId,
                siloGroupId, position, 100, corporationId, checked((int)corporationId), 0, 0, long.MaxValue, ActivateAtMs: 0, ControlTowerId: towerItem));
            await deployed.SaveAsync(connection, transaction, new DeployedRecord(destinationItem, "starbase_module", systemId, "Composition destination silo", siloTypeId,
                siloGroupId, position, 100, corporationId, checked((int)corporationId), 0, 0, long.MaxValue, ActivateAtMs: 0, ControlTowerId: towerItem));
            await deployed.SaveAsync(connection, transaction, new DeployedRecord(pendingModuleItem, "starbase_module", systemId, "Composition onlining silo", siloTypeId,
                siloGroupId, position, 100, corporationId, checked((int)corporationId), 0, 0, long.MaxValue, ActivateAtMs: 0, ControlTowerId: towerItem));
            await deployed.SetTowerStateAsync(connection, transaction, towerItem, "online");
            await deployed.SetTowerStateAsync(connection, transaction, sourceItem, "offline");
            await deployed.SetTowerStateAsync(connection, transaction, destinationItem, "online");
            await deployed.SetTowerStateAsync(connection, transaction, pendingModuleItem, "onlining", moduleOnlineStartedAtMs);
            await transaction.CommitAsync();
        }
        var schedulerSchema = Schema("EVE_SCHEDULER_SCHEMA");
        await using (var seedScheduler = new DurableScheduler(source, () => nowMs, null, schedulerSchema))
            await seedScheduler.ScheduleAsync(new JobSpec("space.starbase_module.online", moduleOnlineDueMs)
            {
                Key = $"module:{pendingModuleItem}",
                Payload = new Eve.Services.Space.SpaceContainers.StarbaseModuleOnlineDue(pendingModuleItem, moduleOnlineStartedAtMs),
            });
        var configuration = JsonSerializer.Serialize(new
        {
            provisionTypes = new Dictionary<long, int?> { [sourceItem] = materialTypeId, [destinationItem] = materialTypeId },
            links = new[] { new { fromItemId = sourceItem, toItemId = destinationItem, typeId = materialTypeId } },
            production = new { nextCycleAtMs = (long?)null, cyclesCompleted = 0, status = "waiting" },
        });
        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            Assert.True(await deployed.SetTowerConfigurationAsync(connection, transaction, towerItem, configuration));
            await transaction.CommitAsync();
        }

        var previousSimulation = Environment.GetEnvironmentVariable("EVE_SIM");
        var previousSimulationSocket = Environment.GetEnvironmentVariable("EVE_SIM_SOCKET");
        await using var simulation = FakeSimulationLink.Start();
        Environment.SetEnvironmentVariable("EVE_SIM", "on");
        Environment.SetEnvironmentVariable("EVE_SIM_SOCKET", simulation.Endpoint);
        HostRuntime host = null!;
        try
        {
            host = await HostComposition.BuildAsync(Settings(), () => nowMs);
            try
            {
                await simulation.Connected.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(await WaitForAsync(() => Task.FromResult(host.Simulation?.IsConnected == true), TimeSpan.FromSeconds(5)));
                var posMgr = host.Registry.Lookup("posMgr");
                Assert.NotNull(posMgr);
                var scheduler = Assert.IsType<DurableScheduler>(host.Scheduler);
                var key = $"tower:{towerItem}";
                var restored = await scheduler.FindAsync("space.control_tower.production_cycle", key);
                Assert.NotNull(restored);
                Assert.Equal(nowMs + periodMs + 1, restored.RunAtMs);
                var moduleOnlineJob = await scheduler.FindAsync("space.starbase_module.online", $"module:{pendingModuleItem}");
                Assert.NotNull(moduleOnlineJob);
                Assert.Equal(moduleOnlineDueMs, moduleOnlineJob.RunAtMs);
                Assert.Equal("onlining", await deployed.TowerStateAsync(pendingModuleItem));

                var observerId = await SeedManagerAsync("POS Inventory Observer");
                var observerSink = new Sink();
                const long observerShipId = 9_900_001;
                var observer = new ClientSession(observerSink)
                {
                    SessionId = 9_900_002,
                    ClientId = 9_900_003,
                    UserId = 1,
                    CharacterId = observerId,
                };
                observer.Set("corpid", new PyLong(corporationId));
                observer.Set("corprole", new PyLong(2048));
                observer.Set("isCEO", PyBool.True);
                observer.Set("shipid", new PyLong(observerShipId));
                observer.Set("solarsystemid", new PyInt(systemId));
                observer.Set("solarsystemid2", new PyInt(systemId));
                (host.CharacterSessions ?? throw new InvalidOperationException("Character sessions are unavailable"))
                    .Enter(observerId, observer);
                (host.Space ?? throw new InvalidOperationException("Space sessions are unavailable"))
                    .EnterPilotForTest(observer, observerId, observerShipId, 606, systemId);
                var inventoryBroker = host.Registry.Lookup("invbroker")
                    ?? throw new InvalidOperationException("invbroker is not registered");
                var inventoryReference = Assert.IsType<PySubStruct>(await inventoryBroker.CallAsync(
                    Call(observer, "GetInventoryFromId", 1, new PyLong(sourceItem))));
                var inventoryReferenceFields = Assert.IsType<PyTuple>(Assert.IsType<PySubStream>(inventoryReference.Value).Decoded);
                var inventoryOid = Assert.IsType<PyStr>(inventoryReferenceFields.Items[0]).Value;
                var initialSiloContents = Assert.IsType<PyObjectEx>(await inventoryBroker.CallAsync(new ServiceCall
                {
                    Session = observer,
                    Method = "List",
                    Args = [new PyInt(1)],
                    CallId = new PyInt(2),
                    BoundObjectId = inventoryOid,
                }));
                Assert.Empty(initialSiloContents.List);
                observerSink.Packets.Clear();
                await deployed.SetTowerStateAsync(sourceItem, "online");

                // Run the registered Host handler at a controlled due time. Keeping the SDE interval above
                // verifies startup restoration separately from the explicit scheduler execution.
                await scheduler.StopAsync();
                var configNode = JsonNode.Parse(configuration)!;
                configNode["production"]!["nextCycleAtMs"] = nowMs;
                await using (var connection = await source.OpenConnectionAsync())
                await using (var transaction = await connection.BeginTransactionAsync())
                {
                    Assert.True(await deployed.SetTowerConfigurationAsync(connection, transaction, towerItem, configNode.ToJsonString()));
                    await transaction.CommitAsync();
                }
                await scheduler.ScheduleAsync(new JobSpec("space.control_tower.production_cycle", nowMs)
                {
                    Key = key,
                    Payload = new Eve.Services.Space.SpaceContainers.ControlTowerProductionCycleDue(towerItem),
                    OnDuplicate = OnDuplicate.Replace,
                });
                Assert.True(await scheduler.RunDueAsync() >= 1);

                Assert.Empty(await items.InContainerAsync(sourceItem));
                var output = Assert.Single(await items.InContainerAsync(destinationItem));
                Assert.Equal(materialTypeId, output.TypeId);
                Assert.Equal(3, output.Quantity);
                var notifications = observerSink.Packets
                    .Select(packet => Assert.IsType<MachoPacket>(MachoPacket.Decode(packet)))
                    .Where(packet => packet.Type == MachoMessage.Notification).ToArray();
                // Production runs only while the silos are online, when the V24 inventory access
                // path denies the silo window. EveJS therefore filters the bound inventory update;
                // OnMoonProcessChange refreshes the production panel.
                Assert.Equal(new[] { "OnMoonProcessChange" },
                    notifications.Select(packet => packet.Dest.BroadcastId).ToArray());
                Assert.All(notifications, packet => Assert.Equal("clientID", packet.Dest.IdType));
                static long Number(PyValue value) => value switch
                {
                    PyInt number => number.Value,
                    PyLong number => number.Value,
                    _ => throw new InvalidOperationException("Expected an integer notification value"),
                };
                var refreshArguments = NotificationArguments(notifications[0]);
                Assert.Equal(towerItem, Number(refreshArguments[0]));
                Assert.IsType<PyList>(refreshArguments[1]);
                string persistedConfiguration;
                await using (var connection = await source.OpenConnectionAsync())
                    persistedConfiguration = (await deployed.TowerConfigurationAsync(connection, null, towerItem))!;
                using var cycleState = JsonDocument.Parse(persistedConfiguration);
                var production = cycleState.RootElement.GetProperty("production");
                Assert.Equal(1, production.GetProperty("cyclesCompleted").GetInt64());
                Assert.Equal("operating", production.GetProperty("status").GetString());
                Assert.Equal(nowMs, production.GetProperty("lastCycleAtMs").GetInt64());
                Assert.Equal(nowMs + periodMs + 1, production.GetProperty("nextCycleAtMs").GetInt64());

                nowMs = moduleOnlineDueMs;
                Assert.True(await scheduler.RunDueAsync() >= 1);
                Assert.Equal("online", await deployed.TowerStateAsync(pendingModuleItem));
                Assert.Null(await scheduler.FindAsync("space.starbase_module.online", $"module:{pendingModuleItem}"));
            }
            finally
            {
                await host.ShutdownAsync();
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("EVE_SIM", previousSimulation);
            Environment.SetEnvironmentVariable("EVE_SIM_SOCKET", previousSimulationSocket);
        }
    }

    private static async Task<(int TowerGroupId, int SiloTypeId, int SiloGroupId)> ReadPosTypesAsync(NpgsqlDataSource source, int towerTypeId)
    {
        await using var command = source.CreateCommand($"""
            SELECT (tower.doc->>'groupID')::int, silo.key, (silo.doc->>'groupID')::int
            FROM sde."types" tower
            CROSS JOIN LATERAL (
                SELECT key, doc FROM sde."types"
                WHERE (doc->>'groupID')::int = 404 AND doc->>'published' = 'true'
                ORDER BY key LIMIT 1
            ) silo
            WHERE tower.key = '{towerTypeId}'
            """);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetInt32(0), int.Parse(reader.GetString(1), System.Globalization.CultureInfo.InvariantCulture), reader.GetInt32(2));
    }

    private static IReadOnlyList<PyValue> NotificationArguments(MachoPacket packet)
    {
        var envelope = Assert.IsType<PyTuple>(packet.Payload).Items[0];
        var buffer = Assert.IsType<PyBuffer>(Assert.IsType<PyTuple>(envelope).Items[1]);
        var decoded = Assert.IsType<PyTuple>(MarshalCodec.DecodeExact(buffer.Value));
        var eventCall = Assert.IsType<PyTuple>(decoded.Items[1]);
        return Assert.IsType<PyTuple>(eventCall.Items[1]).Items;
    }

    /// <summary>Writes the game store's structures table (the legacy table the host reads), then lets the writer go so the host can own it.</summary>
    private async Task SeedStructuresAsync(NpgsqlDataSource source, params JsonObject[] rows)
    {
        await using var store = new PersistenceStore(source, Schema("EVE_GAMESTORE_SCHEMA"));
        await store.EnsureSchemaAsync();
        await using var owner = await OwnerSession.StartAsync(store, PersistenceRoles.World, "structure-composition-" + _prefix);
        await using var cache = new GameStoreCache(store, owner,
            new GameStoreCacheOptions { ProcessRole = PersistenceRoles.World, FlushDelay = TimeSpan.FromHours(1) });
        await cache.RecoverAsync();
        await cache.LoadAsync("structures");
        foreach (var row in rows)
        {
            Assert.True(cache.Write("structures", "/" + row["structureID"]!.GetValue<long>(), row).Success);
        }
        await cache.FlushTableAsync("structures");
    }

    /// <summary>Writes the structure profile table with the corporation's default profile (7) and the structures above.</summary>
    private async Task SeedGameStoreAsync(NpgsqlDataSource source, params JsonObject[] rows)
    {
        await SeedStructuresAsync(source, rows);
        await using var store = new PersistenceStore(source, Schema("EVE_GAMESTORE_SCHEMA"));
        await using var owner = await OwnerSession.StartAsync(store, PersistenceRoles.World, "structure-composition-" + _prefix);
        await using var cache = new GameStoreCache(store, owner,
            new GameStoreCacheOptions { ProcessRole = PersistenceRoles.World, FlushDelay = TimeSpan.FromHours(1) });
        await cache.RecoverAsync();
        // the corporation already has its default profile (7): the change reuses it
        await cache.LoadAsync("structureProfiles");
        Assert.True(cache.Write("structureProfiles", "/", new JsonObject
        {
            ["meta"] = new JsonObject { ["version"] = 1 },
            ["nextProfileID"] = 8,
            ["profilesByID"] = new JsonObject
            {
                ["7"] = new JsonObject { ["profileID"] = 7, ["corporationID"] = Corporation, ["name"] = "Default Profile", ["description"] = "", ["isDefault"] = true },
            },
        }).Success);
        await cache.FlushTableAsync("structureProfiles");
    }

    /// <summary>A character of the corporation, in the characters schema: the host reconciles corporation membership from it at start-up.</summary>
    private async Task<long> SeedManagerAsync(string name = "Structure Manager", long corporationId = Corporation)
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        await PgCharacterStore.MigrateAsync(source, Schema("EVE_CHARACTERS_SCHEMA"));
        await Eve.Corporations.CorporationStore.MigrateAsync(source, Schema("EVE_CORPORATIONS_SCHEMA"));
        var station = (await HostTestDatabase.StationsAsync(source)).All.First();
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var characterId = await new PgCharacterStore(source, Schema("EVE_CHARACTERS_SCHEMA")).InsertAsync(connection, transaction,
            new NewCharacter(1, name, 0, 1, 1, 1, 11, 1376, corporationId, null, station.Id, station.SolarSystemId, station.ConstellationId, station.RegionId, null, null));
        await transaction.CommitAsync();
        await using (var owner = source.CreateCommand($"INSERT INTO {Schema("EVE_CORPORATIONS_SCHEMA")}.owner_names(owner_id,name_key,ticker_key) VALUES ($1,$2,$3) ON CONFLICT(owner_id) DO NOTHING"))
        {
            owner.Parameters.AddWithValue(corporationId);
            owner.Parameters.AddWithValue($"structure-test-{corporationId}");
            owner.Parameters.AddWithValue($"s{corporationId}");
            await owner.ExecuteNonQueryAsync();
        }
        await using (var corporation = source.CreateCommand($"INSERT INTO {Schema("EVE_CORPORATIONS_SCHEMA")}.corporations(id,name,ticker,ceo_id,creator_id,station_id,solar_system_id,tax_rate,lp_tax_rate,description,url,member_limit,created_ms) VALUES ($1,$2,$3,$4,$4,$5,$6,0,0,'','',1000,0) ON CONFLICT(id) DO NOTHING"))
        {
            corporation.Parameters.AddWithValue(corporationId);
            corporation.Parameters.AddWithValue($"Structure Test {corporationId}");
            corporation.Parameters.AddWithValue($"S{corporationId}");
            corporation.Parameters.AddWithValue(characterId + 1);
            corporation.Parameters.AddWithValue(station.Id);
            corporation.Parameters.AddWithValue(station.SolarSystemId);
            await corporation.ExecuteNonQueryAsync();
        }
        await using (var member = source.CreateCommand($"INSERT INTO {Schema("EVE_CORPORATIONS_SCHEMA")}.members(character_id,corporation_id,started_ms,roles) VALUES ($1,$2,0,2048) ON CONFLICT(character_id) DO UPDATE SET corporation_id=EXCLUDED.corporation_id, roles=EXCLUDED.roles"))
        {
            member.Parameters.AddWithValue(characterId);
            member.Parameters.AddWithValue(corporationId);
            await member.ExecuteNonQueryAsync();
        }
        return characterId;
    }

    private static async Task<bool> WaitForAsync(Func<Task<bool>> condition, TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until)
        {
            if (await condition()) return true;
            await Task.Delay(200);
        }
        return await condition();
    }

    [PgFact]
    public async Task A_subscriber_receives_an_event_published_before_subscription_once()
    {
        var host = await BuildWithSpaceServicesAsync();
        try
        {
            var events = host.Events ?? throw new InvalidOperationException("Event bus is unavailable");
            const string topic = "test.structure.pre-subscription";
            var received = 0;
            await events.PublishAsync(topic, null, "before-subscribe");
            events.Subscribe("test.structure.pre-subscription", [topic], (context, _) =>
            {
                Assert.Equal("before-subscribe", context.Event.Key);
                Interlocked.Increment(ref received);
                return Task.CompletedTask;
            }, Eve.Events.StartAt.Beginning);

            Assert.True(await WaitForAsync(async () =>
            {
                await events.PumpAsync();
                return Volatile.Read(ref received) > 0;
            }, TimeSpan.FromSeconds(10)));
            await Task.Delay(TimeSpan.FromSeconds(1));
            await events.PumpAsync();
            Assert.Equal(1, Volatile.Read(ref received));
        }
        finally
        {
            await host.ShutdownAsync();
        }
    }

    [PgFact]
    public async Task Registered_tower_anchor_job_publishes_eligibility_event()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        var host = await BuildWithSpaceServicesAsync();
        try
        {
            var events = host.Events ?? throw new InvalidOperationException("Event bus is unavailable");
            var scheduler = host.Scheduler ?? throw new InvalidOperationException("Scheduler is unavailable");
            await scheduler.StopAsync();
            await events.StopAsync();

            const long towerId = 1001;
            var received = new List<Eve.Services.Space.SpaceContainers.ControlTowerEligibilityChanged>();
            events.Subscribe("test.registered.tower", [Eve.Services.Space.SpaceContainers.ControlTowerEligibilityChangedTopic], (context, _) =>
            {
                if (context.Event.Key == $"tower:{towerId}")
                {
                    var change = context.Event.Payload<Eve.Services.Space.SpaceContainers.ControlTowerEligibilityChanged>()!;
                    context.AfterCommit(_ => { received.Add(change); return Task.CompletedTask; });
                }
                return Task.CompletedTask;
            }, Eve.Events.StartAt.Beginning);
            var due = scheduler.Now - 1;
            var schema = Schema("EVE_SPACE_SCHEMA");
            await using (var command = source.CreateCommand($"""
                INSERT INTO {schema}.deployed(deployable_id,kind,solar_system_id,name,type_id,group_id,x,y,z,radius,corporation_id,expires_at_ms,activate_at_ms,tower_state)
                VALUES ({towerId},'control_tower',{Jita},'Tower',12235,365,0,0,0,1,{Corporation},{long.MaxValue},{due},'anchoring')
                """))
                await command.ExecuteNonQueryAsync();
            const string anchorJob = Eve.Services.Space.SpaceContainers.AnchorJob;
            var key = $"deployable:{towerId}";
            await scheduler.ScheduleAsync(new JobSpec(anchorJob, due)
            {
                Key = key,
                Payload = new Eve.Services.Space.SpaceContainers.DisruptorAnchorDue(towerId),
            });

            Assert.True(await scheduler.RunNowAsync(anchorJob, key));
            var deployed = new PgDeployedStore(source, schema);
            Assert.Equal(Eve.Services.Space.SpaceContainers.TowerOffline, await deployed.TowerStateAsync(towerId));
            await events.PumpAsync();
            Assert.Equal(Corporation, Assert.Single(received).CorporationId);
            await events.PumpAsync();
            Assert.Single(received);
        }
        finally
        {
            await host.ShutdownAsync();
        }
    }

    [PgFact]
    public async Task Registered_war_declaration_refuses_ineligible_defender_without_bill_or_relation()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        var actor = await SeedManagerAsync();
        const long target = Corporation + 1;
        await SeedManagerAsync("Target Manager", target);
        var session = ManagerSession(actor);
        session.CharacterId = actor;
        await StructureStore.MigrateAsync(source, Schema("EVE_STRUCTURES_SCHEMA"));
        await using (var command = source.CreateCommand($"""
            UPDATE {Schema("EVE_CORPORATIONS_SCHEMA")}.corporations SET ceo_id={actor} WHERE id={Corporation};
            INSERT INTO {Schema("EVE_STRUCTURES_SCHEMA")}.structures(structure_id,type_id,solar_system_id,owner_corporation_id,state,destroyed_ms)
                VALUES (1001,35832,30000142,98000001,110,0),
                       (1002,35832,30000012,98000001,110,0),
                       (1003,37534,30000142,98000001,110,0),
                       (1004,35832,30000142,98000001,110,1);
            """))
            await command.ExecuteNonQueryAsync();
        var host = await HostComposition.BuildAsync(Settings());
        try
        {
            var directory = host.Registry.Lookup("structureDirectory") ?? throw new InvalidOperationException("structureDirectory is not registered");
            var hqs = Assert.IsType<PyList>(await directory.CallAsync(Call(session,"GetValidWarHQs",1,new PyInt(Corporation))));
            var hq = Assert.IsType<PyObject>(Assert.Single(hqs.Items));
            var fields = Assert.IsType<PyDict>(hq.Args);
            Assert.Equal(new PyInt(1001), fields.Entries.Single(entry => entry.Key == new PyStr("structureID")).Value);
            var registry = host.Registry.Lookup("corpRegistry") ?? throw new InvalidOperationException("corpRegistry is not registered");
            var refusal = await Assert.ThrowsAsync<MachoWrappedException>(async () =>
                await registry.CallAsync(Call(session,"DeclareWarAgainst",2,new PyInt(target),new PyInt(StructureId))));
            var header = Assert.IsType<PyTuple>(Assert.IsType<PyObjectEx>(refusal.Error.Payload).Header);
            var args = Assert.IsType<PyTuple>(header.Items[1]);
            Assert.Equal(new PyStr("CustomNotify"), args.Items[0]);
            var values = Assert.IsType<PyDict>(args.Items[1]);
            Assert.Equal(new PyStr("Both sides must be eligible for war."),
                values.Entries.Single(entry => entry.Key == new PyStr("notify")).Value);
            await using var bill = source.CreateCommand($"SELECT count(*) FROM {Schema("EVE_CORPORATIONS_SCHEMA")}.corporation_bills");
            Assert.Equal(0L, (long)(await bill.ExecuteScalarAsync())!);
            await using var relation = source.CreateCommand($"SELECT count(*) FROM {Schema("EVE_RELATIONS_SCHEMA")}.relations WHERE kind='war'");
            Assert.Equal(0L, (long)(await relation.ExecuteScalarAsync())!);
            await using (var makeTargetEligible = source.CreateCommand($"INSERT INTO {Schema("EVE_STRUCTURES_SCHEMA")}.structures(structure_id,type_id,solar_system_id,owner_corporation_id,state,destroyed_ms) VALUES (2001,35832,30000142,{target},110,0)"))
                await makeTargetEligible.ExecuteNonQueryAsync();
            await using (var emptyWallet = source.CreateCommand($"""
                INSERT INTO {Schema("EVE_WALLET_SCHEMA")}.balances(owner_id,account_key,isk,plex)
                VALUES ({Corporation},1000,0,0)
                ON CONFLICT (owner_id,account_key) DO UPDATE SET isk=0
                """))
                await emptyWallet.ExecuteNonQueryAsync();
            var insufficient = await Assert.ThrowsAsync<MachoWrappedException>(async () =>
                await registry.CallAsync(Call(session, "DeclareWarAgainst", 3, new PyInt(target), new PyInt(StructureId))));
            Assert.Equal("NotEnoughMoneyCorp", insufficient.Error.UserErrorMessage);
            Assert.Equal(0L, (long)(await bill.ExecuteScalarAsync())!);
            Assert.Equal(0L, (long)(await relation.ExecuteScalarAsync())!);

            await using (var fund = source.CreateCommand($"""
                INSERT INTO {Schema("EVE_WALLET_SCHEMA")}.balances(owner_id,account_key,isk,plex)
                VALUES ({Corporation},1000,500000005,0)
                ON CONFLICT (owner_id,account_key) DO UPDATE SET isk=excluded.isk
                """))
                await fund.ExecuteNonQueryAsync();
            var declaration = await registry.CallAsync(Call(session,"DeclareWarAgainst",4,new PyInt(target),new PyInt(StructureId)));
            static PyValue Field(PyValue row, string name) =>
                Assert.IsType<PyDict>(Assert.IsType<PyObject>(row).Args).Entries.Single(entry => entry.Key == new PyStr(name)).Value;
            var warId = Assert.IsType<PyInt>(Field(declaration, "warID")).Value;
            Assert.Equal(new PyInt(StructureId), Field(declaration, "warHQ"));
            var info = await directory.CallAsync(Call(session, "GetStructureInfo", 4, new PyInt(StructureId)));
            Assert.Equal(new PyInt(warId), Assert.Single(Assert.IsType<PyList>(Field(info, "wars")).Items));
            Assert.Equal(1L, (long)(await bill.ExecuteScalarAsync())!);
            await using var amount = source.CreateCommand($"SELECT amount_isk FROM {Schema("EVE_CORPORATIONS_SCHEMA")}.corporation_bills");
            Assert.Equal(500_000_000m, (decimal)(await amount.ExecuteScalarAsync())!);
            Assert.Equal(1L, (long)(await relation.ExecuteScalarAsync())!);

            var events = host.Events ?? throw new InvalidOperationException("Event bus is unavailable");
            await using (var remove = source.CreateCommand($"""
                UPDATE {Schema("EVE_STRUCTURES_SCHEMA")}.structures SET destroyed_ms=1 WHERE structure_id={StructureId}
                """))
                await remove.ExecuteNonQueryAsync();
            await events.PublishAsync(StructureTimers.StateChangedTopic,
                new StructureStateChanged(StructureId, (int)Jita, StructureState.Unanchored, 0,
                    new StructureTimerInfo(0, 0, 0), false, "unanchored"));

            await using var ended = source.CreateCommand($"""
                SELECT count(*) FROM {Schema("EVE_RELATIONS_SCHEMA")}.relations
                WHERE kind='war' AND attrs->>'reasonEnded'='3' AND until_ms IS NOT NULL
                """);
            Assert.True(await WaitForAsync(async () =>
            {
                await events.PumpAsync();
                return (long)(await ended.ExecuteScalarAsync())! == 1;
            }, TimeSpan.FromSeconds(10)));
            await using var treaty = source.CreateCommand($"""
                SELECT count(*) FROM {Schema("EVE_CORPORATIONS_SCHEMA")}.peace_treaties WHERE peace_reason=1
                """);
            Assert.Equal(2L, (long)(await treaty.ExecuteScalarAsync())!);
            await using var inactive = source.CreateCommand($"""
                SELECT count(*) FROM {Schema("EVE_CORPORATIONS_SCHEMA")}.corporation_bills
                WHERE processing_status='inactive' AND NOT paid
                """);
            Assert.Equal(1L, (long)(await inactive.ExecuteScalarAsync())!);
        }
        finally
        {
            await host.ShutdownAsync();
        }
    }

    [PgFact]
    public async Task Alliance_headquarters_and_permit_follow_current_membership_and_executor_state()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        var actor = await SeedManagerAsync();
        const long allianceId = 99_000_001;
        await StructureStore.MigrateAsync(source, Schema("EVE_STRUCTURES_SCHEMA"));
        var corporations = Schema("EVE_CORPORATIONS_SCHEMA");
        var structures = Schema("EVE_STRUCTURES_SCHEMA");
        await using (var seed = source.CreateCommand($"""
            INSERT INTO {corporations}.owner_names (owner_id,name_key,ticker_key)
            VALUES ({allianceId},'test alliance','ta');
            INSERT INTO {corporations}.alliances
                (id,name,short_name,description,url,executor_corporation_id,creator_corporation_id,creator_character_id,created_ms,founding_key)
            VALUES ({allianceId},'Test Alliance','TA','','',{Corporation},{Corporation},{actor},1,'test-alliance');
            INSERT INTO {structures}.structures(structure_id,type_id,solar_system_id,owner_corporation_id,alliance_id,state)
            VALUES ({StructureId},{Astrahus},{Jita},{Corporation},0,110);
            """))
            await seed.ExecuteNonQueryAsync();

        var host = await HostComposition.BuildAsync(Settings());
        try
        {
            var session = ManagerSession(actor);
            session.CharacterId = actor;
            session.Set("allianceid", new PyInt(allianceId));
            var directory = host.Registry.Lookup("structureDirectory")!;
            var registry = host.Registry.Lookup("allianceRegistry")!;
            async Task<PyList> Candidates() => Assert.IsType<PyList>(await directory.CallAsync(
                Call(session, "GetValidWarHQs", 1, new PyInt(allianceId))));
            async Task<PyValue> AllianceField(string key)
            {
                var result = await registry.CallAsync(Call(session, "GetAlliance", 2, new PyInt(allianceId)));
                return Assert.IsType<PyDict>(Assert.IsType<PyObject>(result).Args).Entries
                    .Single(entry => entry.Key == new PyStr(key)).Value;
            }

            Assert.Empty((await Candidates()).Items);
            Assert.Equal(new PyInt(0), await AllianceField("allowWar"));
            await using (var join = source.CreateCommand($"""
                INSERT INTO {corporations}.alliance_members(alliance_id,corporation_id,started_ms,chosen_executor_id)
                VALUES ({allianceId},{Corporation},2,{Corporation});
                UPDATE {corporations}.corporations SET alliance_id={allianceId} WHERE id={Corporation};
                """))
                await join.ExecuteNonQueryAsync();
            Assert.Single((await Candidates()).Items);
            Assert.Equal(new PyInt(1), await AllianceField("allowWar"));
            Assert.Equal(new PyInt(Corporation), await AllianceField("executorCorpID"));

            await using (var suspend = source.CreateCommand($"UPDATE {corporations}.alliances SET suspended=true WHERE id={allianceId}"))
                await suspend.ExecuteNonQueryAsync();
            Assert.Same(PyNone.Instance, await AllianceField("executorCorpID"));

            await using (var leave = source.CreateCommand($"""
                DELETE FROM {corporations}.alliance_members WHERE corporation_id={Corporation};
                UPDATE {corporations}.corporations SET alliance_id=NULL WHERE id={Corporation};
                """))
                await leave.ExecuteNonQueryAsync();
            Assert.Empty((await Candidates()).Items);
            Assert.Equal(new PyInt(0), await AllianceField("allowWar"));
        }
        finally
        {
            await host.ShutdownAsync();
        }
    }

    [PgFact]
    public async Task Registered_corporation_and_lookup_services_read_the_same_live_war_eligibility()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        var session = ManagerSession(await SeedManagerAsync());
        await StructureStore.MigrateAsync(source, Schema("EVE_STRUCTURES_SCHEMA"));
        await using (var command = source.CreateCommand($"INSERT INTO {Schema("EVE_STRUCTURES_SCHEMA")}.structures(structure_id,type_id,solar_system_id,owner_corporation_id,state,destroyed_ms) VALUES (1001,35832,30000142,98000001,110,0)"))
            await command.ExecuteNonQueryAsync();
        var host = await HostComposition.BuildAsync(Settings());
        try
        {
            var corpMgr = host.Registry.Lookup("corpmgr") ?? throw new InvalidOperationException("corpmgr is not registered");
            var lookup = host.Registry.Lookup("lookupSvc") ?? throw new InvalidOperationException("lookupSvc is not registered");
            static PyValue Field(PyValue row, string name) => Assert.IsType<PyDict>(Assert.IsType<PyObject>(row).Args)
                .Entries.Single(pair => JsSemantics.StringValue(pair.Key) == name).Value;
            async Task AssertEligibility(bool expected)
            {
                var corp = await corpMgr.CallAsync(Call(session, "GetPublicInfo", 1, new PyInt(Corporation)));
                Assert.Equal(expected ? PyBool.True : PyBool.False, Field(corp, "allowWar"));
                var rows = Assert.IsType<PyList>(await lookup.CallAsync(Call(session, "LookupWarableCorporationsOrAlliances", 2,
                    new PyStr("Structure Test"), PyBool.False)));
                var row = Assert.Single(rows.Items, item => Field(item, "ownerID") is PyInt id && id.Value == Corporation);
                Assert.Equal(new PyInt(expected ? 1 : 0), Field(row, "warPermit"));
            }
            await AssertEligibility(true);
            await using (var command = source.CreateCommand($"UPDATE {Schema("EVE_STRUCTURES_SCHEMA")}.structures SET destroyed_ms=1 WHERE structure_id=1001"))
                await command.ExecuteNonQueryAsync();
            await AssertEligibility(false);
        }
        finally
        {
            await host.ShutdownAsync();
        }
    }

    [PgFact]
    public async Task A_description_and_a_profile_set_through_the_composition_are_read_back_after_a_restart()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        await SeedGameStoreAsync(source, SeededRow(StructureId, StructureState.ShieldVulnerable, 0, 0, UpkeepState.FullPower));
        var session = ManagerSession(await SeedManagerAsync());

        var host = await HostComposition.BuildAsync(Settings());
        var directory = host.Registry.Lookup("structureDirectory") ?? throw new InvalidOperationException("structureDirectory is not registered");
        var profiles = host.Registry.Lookup("structureProfiles") ?? throw new InvalidOperationException("structureProfiles is not registered");
        await directory.CallAsync(Call(session, "SetStructureDescription", 1, new PyInt(StructureId), new PyStr("a new description")));
        await profiles.CallAsync(Call(session, "ChangeProfiles", 2, new PyList([new PyInt(StructureId)]), new PyInt(0)));
        await host.ShutdownAsync();

        // a new host reads the schema: the description comes back through the directory, the profile is in the row
        var restarted = await HostComposition.BuildAsync(Settings());
        var again = restarted.Registry.Lookup("structureDirectory") ?? throw new InvalidOperationException("structureDirectory is not registered after the restart");
        Assert.Equal("a new description", Assert.IsType<PyStr>(await again.CallAsync(Call(session, "GetStructureDescription", 3, new PyInt(StructureId)))).Value);
        var row = (await new StructureStore(source, Schema("EVE_STRUCTURES_SCHEMA")).ReadLegacyTableAsync())[StructureId.ToString()]!.AsObject();
        Assert.Equal(7, row["profileID"]!.GetValue<long>());
        await restarted.ShutdownAsync();
    }

    /// <summary>The first profile change of a corporation on a store with no structureProfiles table: the default profile is created and kept across a restart.</summary>
    [PgFact]
    public async Task A_fresh_store_creates_the_corporations_default_profile_on_the_first_profile_change_and_keeps_it_after_a_restart()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        await SeedStructuresAsync(source, SeededRow(StructureId, StructureState.ShieldVulnerable, 0, 0, UpkeepState.FullPower));
        var session = ManagerSession(await SeedManagerAsync());

        var host = await HostComposition.BuildAsync(Settings());
        var profiles = host.Registry.Lookup("structureProfiles") ?? throw new InvalidOperationException("structureProfiles is not registered");
        await profiles.CallAsync(Call(session, "ChangeProfiles", 1, new PyList([new PyInt(StructureId)]), new PyInt(0)));
        await host.ShutdownAsync();

        var restarted = await HostComposition.BuildAsync(Settings());
        var again = restarted.Registry.Lookup("structureProfiles") ?? throw new InvalidOperationException("structureProfiles is not registered after the restart");
        var listed = Assert.IsType<PyList>(await again.CallAsync(Call(session, "GetProfiles", 2)));
        Assert.Single(listed.Items);
        var table = await new PersistenceStore(source, Schema("EVE_GAMESTORE_SCHEMA")).LoadTableAsync("structureProfiles", createIfMissing: false, default);
        var defaults = table["profilesByID"]!.AsObject().Select(entry => entry.Value!.AsObject()).Where(profile => profile["isDefault"]!.GetValue<bool>()).ToArray();
        Assert.Single(defaults);
        Assert.Equal(Corporation, defaults[0]["corporationID"]!.GetValue<long>());
        var row = (await new StructureStore(source, Schema("EVE_STRUCTURES_SCHEMA")).ReadLegacyTableAsync())[StructureId.ToString()]!.AsObject();
        Assert.Equal(defaults[0]["profileID"]!.GetValue<long>(), row["profileID"]!.GetValue<long>());
        await restarted.ShutdownAsync();
    }

    [PgFact]
    public async Task Restart_clears_stale_structure_controller_records_without_removing_the_structure()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        await using var source = NpgsqlDataSource.Create(PgConnection.ToConnectionString(url));
        await SeedGameStoreAsync(source, SeededRow(StructureId, StructureState.ShieldVulnerable, 0, 0, UpkeepState.FullPower));
        var host = await HostComposition.BuildAsync(Settings());
        var structures = new StructureStore(source, Schema("EVE_STRUCTURES_SCHEMA"));
        var pilots = new StructurePilotStore(structures);
        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var result = await pilots.AcquireAsync(connection, transaction,
                new StructurePilotRequest(StructureId, 90000001, 1001, 10000001, StructureId, false), true);
            Assert.Equal(StructurePilotAcquireStatus.Acquired, result.Status);
            await transaction.CommitAsync();
        }
        await host.ShutdownAsync();

        var restarted = await HostComposition.BuildAsync(Settings());
        try
        {
            await using var connection = await source.OpenConnectionAsync();
            Assert.Null(await pilots.GetByStructureAsync(connection, null, StructureId));
            Assert.NotNull(await structures.GetAsync(StructureId));
        }
        finally { await restarted.ShutdownAsync(); }
    }

    [PgFact]
    public async Task Registered_delivery_moves_items_and_persists_one_inbox_notification_across_retry_and_restart()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ToConnectionString(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        await SeedGameStoreAsync(source, SeededRow(StructureId, StructureState.ShieldVulnerable, 0, 0, UpkeepState.FullPower));
        var sender = await SeedManagerAsync();
        var recipient = await SeedManagerAsync("Structure Recipient");
        var session = ManagerSession(sender);
        session.Set("structureid", new PyLong(StructureId));
        session.Set("locationid", new PyLong(StructureId));
        var host = await HostComposition.BuildAsync(Settings());
        try
        {
            var items = new PgItemStore(source, Schema("EVE_INVENTORY_SCHEMA"));
            long itemId;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                itemId = await items.CreateAsync(connection, transaction, new NewItem(34, sender, StructureId, ItemFlags.Hangar, 25, false));
                await transaction.CommitAsync();
            }
            var service = host.Registry.Lookup("structureDeliveries") ?? throw new InvalidOperationException("structureDeliveries is not registered");
            var args = new PyValue[] { new PyLong(StructureId), new PyLong(recipient), new PyList([new PyLong(itemId), new PyLong(itemId)]) };
            Assert.IsType<PyNone>(await service.CallAsync(Call(session, "Deliver", 1, args)));
            Assert.IsType<PyNone>(await service.CallAsync(Call(session, "Deliver", 2, args)));
            var moved = await items.GetAsync(itemId);
            Assert.Equal(recipient, moved!.OwnerId);
            Assert.Equal(173, moved.Flag);
            await using var persisted = new PersistenceStore(source, Schema("EVE_GAMESTORE_SCHEMA"));
            var table = await persisted.LoadTableAsync("notifications");
            var box = table["boxes"]![recipient.ToString()]!["byID"]!.AsObject();
            var notification = Assert.Single(box).Value!.AsObject();
            Assert.Equal(199, notification["typeID"]!.GetValue<int>());
            Assert.Equal(sender, notification["senderID"]!.GetValue<long>());
            Assert.Equal(25, notification["data"]!["listOfTypesAndQty"]![0]![0]!.GetValue<long>());
        }
        finally { await host.ShutdownAsync(); }
        var restarted = await HostComposition.BuildAsync(Settings());
        try
        {
            await using var persisted = new PersistenceStore(source, Schema("EVE_GAMESTORE_SCHEMA"));
            var table = await persisted.LoadTableAsync("notifications");
            Assert.Single(table["boxes"]![recipient.ToString()]!["byID"]!.AsObject());
        }
        finally { await restarted.ShutdownAsync(); }
    }

    [PgFact]
    public async Task Registered_corporation_office_delivery_checks_division_take_and_persists_the_recipient_inbox()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ToConnectionString(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        await SeedGameStoreAsync(source, SeededRow(StructureId, StructureState.ShieldVulnerable, 0, 0, UpkeepState.FullPower));
        var sender = await SeedManagerAsync("Corporation Delivery Sender");
        var recipient = await SeedManagerAsync("Corporation Delivery Recipient");
        var session = ManagerSession(sender);
        session.Set("structureid", new PyLong(StructureId));
        session.Set("locationid", new PyLong(StructureId));
        var host = await HostComposition.BuildAsync(Settings());
        try
        {
            var items = new PgItemStore(source, Schema("EVE_INVENTORY_SCHEMA"));
            long folderId, itemId, elsewhere, mixedContainer, privateContents;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                var characters = new PgCharacterStore(source, Schema("EVE_CHARACTERS_SCHEMA"));
                await characters.SetStructureAsync(connection, transaction, sender, StructureId);
                folderId = await items.CreateAsync(connection, transaction,
                    new NewItem(CorporationOfficeStore.OfficeFolderTypeId, Corporation, StructureId, ItemFlags.Hangar, Singleton: true));
                await using var office = new NpgsqlCommand($"""
                    INSERT INTO {Schema("EVE_CORPORATIONS_SCHEMA")}.office_rentals
                        (office_folder_id,corporation_id,station_id,solar_system_id,rent_isk,rented_at_ms,expires_at_ms)
                    VALUES ($1,$2,$3,30000142,10000,1,9999999999999)
                    """, connection, transaction);
                office.Parameters.AddWithValue(folderId);
                office.Parameters.AddWithValue(Corporation);
                office.Parameters.AddWithValue(StructureId);
                await office.ExecuteNonQueryAsync();
                itemId = await items.CreateAsync(connection, transaction, new NewItem(34, Corporation, folderId, ItemFlags.CorpSAG1, 25));
                elsewhere = await items.CreateAsync(connection, transaction, new NewItem(34, Corporation, StructureId + 1, ItemFlags.CorpSAG1, 11));
                mixedContainer = await items.CreateAsync(connection, transaction,
                    new NewItem(3293, Corporation, folderId, ItemFlags.CorpSAG1, Singleton: true));
                privateContents = await items.CreateAsync(connection, transaction, new NewItem(34, sender, mixedContainer, 0, 12));
                await transaction.CommitAsync();
            }
            var service = host.Registry.Lookup("structureDeliveries") ?? throw new InvalidOperationException("structureDeliveries is not registered");
            var args = new PyValue[] { new PyLong(StructureId), new PyLong(recipient),
                new PyList([new PyLong(itemId), new PyLong(elsewhere), new PyLong(mixedContainer)]) };
            Assert.IsType<PyNone>(await service.CallAsync(Call(session, "Deliver", 1, args)));
            Assert.Equal(folderId, (await items.GetAsync(itemId))!.LocationId);

            await using (var roles = source.CreateCommand($"UPDATE {Schema("EVE_CORPORATIONS_SCHEMA")}.members SET roles=$2 WHERE character_id=$1"))
            {
                roles.Parameters.AddWithValue(sender);
                roles.Parameters.AddWithValue(CorporationRoles.Director);
                Assert.Equal(1, await roles.ExecuteNonQueryAsync());
            }

            Assert.IsType<PyNone>(await service.CallAsync(Call(session, "Deliver", 2, args)));
            Assert.IsType<PyNone>(await service.CallAsync(Call(session, "Deliver", 3, args)));
            var delivered = (await items.GetAsync(itemId))!;
            Assert.Equal((recipient, (long)StructureId, 173, 25L), (delivered.OwnerId, delivered.LocationId, delivered.Flag, delivered.Quantity));
            Assert.Equal(StructureId + 1, (await items.GetAsync(elsewhere))!.LocationId);
            Assert.Equal(folderId, (await items.GetAsync(mixedContainer))!.LocationId);
            Assert.Equal(mixedContainer, (await items.GetAsync(privateContents))!.LocationId);
            await using var persisted = new PersistenceStore(source, Schema("EVE_GAMESTORE_SCHEMA"));
            var table = await persisted.LoadTableAsync("notifications");
            var notice = Assert.Single(table["boxes"]![recipient.ToString()]!["byID"]!.AsObject()).Value!.AsObject();
            Assert.Equal(199, notice["typeID"]!.GetValue<int>());
            Assert.Equal(25, notice["data"]!["listOfTypesAndQty"]![0]![0]!.GetValue<long>());
        }
        finally { await host.ShutdownAsync(); }
    }

    [PgFact]
    public async Task Registered_personal_delivery_can_be_trashed_from_its_structure()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ToConnectionString(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        await SeedGameStoreAsync(source, SeededRow(StructureId, StructureState.ShieldVulnerable, 0, 0, UpkeepState.FullPower));
        var sender = await SeedManagerAsync("Personal Delivery Sender");
        var recipient = await SeedManagerAsync("Personal Delivery Recipient");
        var senderSession = ManagerSession(sender);
        var recipientSession = ManagerSession(recipient);
        foreach (var session in new[] { senderSession, recipientSession })
        {
            session.Set("structureid", new PyLong(StructureId));
            session.Set("locationid", new PyLong(StructureId));
        }

        var host = await HostComposition.BuildAsync(Settings());
        try
        {
            var items = new PgItemStore(source, Schema("EVE_INVENTORY_SCHEMA"));
            long delivery, projectGoods;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                var characters = new PgCharacterStore(source, Schema("EVE_CHARACTERS_SCHEMA"));
                await characters.SetStructureAsync(connection, transaction, recipient, StructureId);
                delivery = await items.CreateAsync(connection, transaction, new NewItem(34, sender, StructureId, ItemFlags.Hangar, 25));
                projectGoods = await items.CreateAsync(connection, transaction, new NewItem(34, recipient, StructureId, 184, 11));
                await transaction.CommitAsync();
            }
            var service = host.Registry.Lookup("structureDeliveries") ?? throw new InvalidOperationException("structureDeliveries is not registered");
            var broker = host.Registry.Lookup("invbroker") ?? throw new InvalidOperationException("invbroker is not registered");
            Assert.IsType<PyNone>(await service.CallAsync(Call(senderSession, "Deliver", 1,
                new PyLong(StructureId), new PyLong(recipient), new PyList([new PyLong(delivery)]))));
            Assert.Equal(173, (await items.GetAsync(delivery))!.Flag);

            Assert.IsType<PyNone>(await broker.CallAsync(Call(recipientSession, "TrashItems", 2,
                new PyList([new PyLong(delivery)]), new PyLong(StructureId))));
            Assert.Null(await items.GetAsync(delivery));
            var refusal = Assert.IsType<PyList>(await broker.CallAsync(Call(recipientSession, "TrashItems", 3,
                new PyList([new PyLong(projectGoods)]), new PyLong(StructureId))));
            Assert.Equal(new PyStr("CannotTrashItem"), Assert.Single(refusal.Items));
            Assert.Equal(184, (await items.GetAsync(projectGoods))!.Flag);
        }
        finally { await host.ShutdownAsync(); }
    }

    [PgFact]
    public async Task An_imported_structure_with_an_elapsed_deadline_advances_once_after_start_and_a_replay_changes_nothing()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        var deadline = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - StructureTimes.Hour;
        // the anchoring repair ended an hour ago: the timeline's next step is the anchoring, a day from that deadline
        await SeedGameStoreAsync(source, SeededRow(StructureId, StructureState.AnchorVulnerable, deadline - StructureTimes.RepairMs, deadline, UpkeepState.LowPower));
        var store = new StructureStore(source, Schema("EVE_STRUCTURES_SCHEMA"));

        var host = await HostComposition.BuildAsync(Settings());
        Assert.True(await WaitForAsync(async () => (await store.GetAsync(StructureId))!.Snapshot.State == StructureState.Anchoring, TimeSpan.FromSeconds(30)));
        var advanced = (await store.GetAsync(StructureId))!;
        Assert.Equal(deadline + StructureTimes.AnchoringMs, advanced.Snapshot.StateEndsMs);
        Assert.Equal(3, advanced.Version); // import, one-time sampled abandonment deadline, then exactly one state transition
        await using (var connection = await source.OpenConnectionAsync())
        await using (var eventCommand = new NpgsqlCommand($"SELECT count(*) FROM {Schema("EVE_EVENTS_SCHEMA")}.outbox WHERE topic = 'structure.state_changed' AND key = 'structure:{StructureId}'", connection))
        {
            Assert.Equal(1L, (long)(await eventCommand.ExecuteScalarAsync())!);
        }
        await Task.Delay(TimeSpan.FromSeconds(2));
        await host.ShutdownAsync();

        // a restart copies nothing new and replays nothing: the step is not applied again
        var restarted = await HostComposition.BuildAsync(Settings());
        await Task.Delay(TimeSpan.FromSeconds(2));
        await restarted.ShutdownAsync();
        var again = (await store.GetAsync(StructureId))!;
        Assert.Equal(StructureState.Anchoring, again.Snapshot.State);
        Assert.Equal(deadline + StructureTimes.AnchoringMs, again.Snapshot.StateEndsMs);
        Assert.Equal(3, again.Version);
        await using (var connection = await source.OpenConnectionAsync())
        await using (var eventCommand = new NpgsqlCommand($"SELECT count(*) FROM {Schema("EVE_EVENTS_SCHEMA")}.outbox WHERE topic = 'structure.state_changed' AND key = 'structure:{StructureId}'", connection))
        {
            Assert.Equal(1L, (long)(await eventCommand.ExecuteScalarAsync())!);
        }
    }

    private static ClientSession RoleSession(long characterId, long corporationId, int roles)
    {
        var session = new ClientSession(new Sink()) { SessionId = 402 };
        session.Set("charid", new PyInt(characterId));
        session.Set("corpid", new PyInt(corporationId));
        session.Set("corprole", new PyInt(roles));
        return session;
    }

    /// <summary>The user error a call was refused with: its name, and the notice it carries when it is a CustomNotify.</summary>
    private static (string Name, string? Notice) Refusal(Exception exception)
    {
        var error = Assert.IsType<MachoWrappedException>(exception).Error;
        if (error.Payload is not PyObjectEx payload || payload.Header is not PyTuple header || header.Items.Count < 2 || header.Items[1] is not PyTuple arguments
            || arguments.Items.Count < 2 || arguments.Items[1] is not PyDict dict)
        {
            return (error.UserErrorMessage, null);
        }
        var notice = dict.Entries.SingleOrDefault(e => JsSemantics.StringValue(e.Key) == "notify").Value is PyStr text ? text.Value : null;
        return (error.UserErrorMessage, notice);
    }

    [PgFact]
    public async Task A_reinforcement_time_is_pending_for_thirty_days_and_a_request_for_the_current_time_clears_it()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        await SeedGameStoreAsync(source, SeededRow(StructureId, StructureState.ShieldVulnerable, 0, 0, UpkeepState.FullPower));
        var session = ManagerSession(await SeedManagerAsync());
        var store = new StructureStore(source, Schema("EVE_STRUCTURES_SCHEMA"));

        var host = await HostComposition.BuildAsync(Settings());
        var vulnerability = host.Registry.Lookup("structureVulnerability") ?? throw new InvalidOperationException("structureVulnerability is not registered");
        var before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await vulnerability.CallAsync(Call(session, "UpdateReinforceTimesFromClient", 1, new PyList([new PyInt(StructureId)]), new PyInt(2), new PyInt(10)));
        var after = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var pending = (await store.GetAsync(StructureId))!.Snapshot;
        Assert.Equal((5, 18), (pending.ReinforceWeekday, pending.ReinforceHour));
        Assert.Equal((2, 10), (pending.PendingWeekday, pending.PendingHour));
        Assert.InRange(pending.PendingEffectiveMs, before + StructureTimes.ReinforceChangeDelayMs, after + StructureTimes.ReinforceChangeDelayMs);

        // the structure's own time asked for again: the pending change is withdrawn
        await vulnerability.CallAsync(Call(session, "UpdateReinforceTimesFromClient", 2, new PyList([new PyInt(StructureId)]), new PyInt(5), new PyInt(18)));
        var cleared = (await store.GetAsync(StructureId))!.Snapshot;
        Assert.Equal((-1, -1, 0L), (cleared.PendingWeekday, cleared.PendingHour, cleared.PendingEffectiveMs));
        Assert.Equal((5, 18), (cleared.ReinforceWeekday, cleared.ReinforceHour));
        await host.ShutdownAsync();
    }


    [PgFact]
    public async Task Reinforcement_change_notice_is_durable_formatted_and_scoped_to_the_owner_corporation()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        await SeedGameStoreAsync(source,
            SeededRow(StructureId, StructureState.ShieldVulnerable, 0, 0, UpkeepState.FullPower),
            SeededRow(StructureId + 1, StructureState.ShieldVulnerable, 0, 0, UpkeepState.FullPower));
        var sender = await SeedManagerAsync();
        var member = await SeedManagerAsync("Structure Member");
        var foreign = await SeedManagerAsync("Foreign Corporation Member", Corporation + 1);
        var store = new StructureStore(source, Schema("EVE_STRUCTURES_SCHEMA"));
        async Task<long> ReinforcementEventCountAsync()
        {
            await using var connection = await source.OpenConnectionAsync();
            await using var command = new NpgsqlCommand(
                $"SELECT count(*) FROM {Schema("EVE_EVENTS_SCHEMA")}.outbox WHERE topic = $1", connection);
            command.Parameters.Add(new NpgsqlParameter { Value = "structure.reinforcement_changed" });
            return (long)(await command.ExecuteScalarAsync())!;
        }
        async Task<JsonObject?> ReadBoxAsync(long characterId)
        {
            await using var persisted = new PersistenceStore(source, Schema("EVE_GAMESTORE_SCHEMA"));
            var notifications = await persisted.LoadTableAsync("notifications");
            return (notifications["boxes"] as JsonObject)?[characterId.ToString(System.Globalization.CultureInfo.InvariantCulture)] as JsonObject;
        }
        async Task<int> RecordCountAsync(long characterId)
        {
            var box = await ReadBoxAsync(characterId);
            return (box?["byID"] as JsonObject)?.Count ?? 0;
        }
        async Task<bool> OwnerMembersHaveOneNoticeAsync() =>
            await RecordCountAsync(sender) == 1 && await RecordCountAsync(member) == 1;

        var host = await HostComposition.BuildAsync(Settings());
        try
        {
            var vulnerability = host.Registry.Lookup("structureVulnerability") ?? throw new InvalidOperationException("structureVulnerability is not registered");
            async Task ChangeAsync(int callId, ClientSession session, long[] ids, int weekday, int hour)
            {
                await vulnerability.CallAsync(Call(session, "UpdateReinforceTimesFromClient", callId,
                    new PyList(ids.Select(id => (PyValue)new PyInt(id)).ToArray()), new PyInt(weekday), new PyInt(hour)));
            }

            var before = (await store.GetAsync(StructureId))!.Snapshot;
            var secondBefore = (await store.GetAsync(StructureId + 1))!.Snapshot;
            var otherCorporation = await Assert.ThrowsAsync<MachoWrappedException>(async () =>
                await ChangeAsync(1, RoleSession(sender, Corporation + 1, 2048), [StructureId], 2, 10));
            Assert.Equal("CrpAccessDenied", Refusal(otherCorporation).Name);
            var noRole = await Assert.ThrowsAsync<MachoWrappedException>(async () =>
                await ChangeAsync(2, RoleSession(sender, Corporation, 0), [StructureId], 2, 10));
            Assert.Equal("CrpAccessDenied", Refusal(noRole).Name);
            var unknownStructure = await Assert.ThrowsAsync<MachoWrappedException>(async () =>
                await ChangeAsync(3, ManagerSession(sender), [StructureId, StructureId + 9], 2, 10));
            Assert.Equal("TargetingAttemptCancelled", Refusal(unknownStructure).Name);
            Assert.Equal(before, (await store.GetAsync(StructureId))!.Snapshot);
            Assert.Equal(secondBefore, (await store.GetAsync(StructureId + 1))!.Snapshot);
            Assert.Equal(0L, await ReinforcementEventCountAsync());

            await ChangeAsync(4, ManagerSession(sender), [StructureId, StructureId + 1], 2, 10);
            Assert.Equal(1L, await ReinforcementEventCountAsync());
            await ChangeAsync(5, ManagerSession(sender), [StructureId, StructureId + 1], 2, 10);
            Assert.Equal(1L, await ReinforcementEventCountAsync());
            var pending = (await store.GetAsync(StructureId))!.Snapshot;
            Assert.Equal((2, 10), (pending.PendingWeekday, pending.PendingHour));
            Assert.True(await WaitForAsync(OwnerMembersHaveOneNoticeAsync, TimeSpan.FromSeconds(5)));

            var senderBox = Assert.IsType<JsonObject>(await ReadBoxAsync(sender));
            var senderRecords = Assert.IsType<JsonObject>(senderBox["byID"]);
            var notice = Assert.IsType<JsonObject>(Assert.Single(senderRecords).Value);
            Assert.Equal(209, notice["typeID"]!.GetValue<int>());
            Assert.Equal(Corporation, notice["senderID"]!.GetValue<long>());
            Assert.Equal(sender, notice["receiverID"]!.GetValue<long>());
            Assert.Equal(7, notice["groupID"]!.GetValue<int>());
            Assert.False(notice["processed"]!.GetValue<bool>());
            var data = Assert.IsType<JsonObject>(notice["data"]);
            Assert.Equal(2, data["numStructures"]!.GetValue<int>());
            Assert.Equal(2, data["weekday"]!.GetValue<int>());
            Assert.Equal(10, data["hour"]!.GetValue<int>());
            Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(pending.PendingEffectiveMs).UtcDateTime.ToFileTimeUtc(), data["timestamp"]!.GetValue<long>());
            var allStructureInfo = Assert.IsType<JsonArray>(data["allStructureInfo"]);
            Assert.Equal(2, allStructureInfo.Count);
            var structureInfo = Assert.IsType<JsonArray>(allStructureInfo[0]);
            Assert.Equal(StructureId, structureInfo[0]!.GetValue<long>());
            Assert.Equal("Seeded " + StructureId, structureInfo[1]!.GetValue<string>());
            Assert.Equal(Astrahus, structureInfo[2]!.GetValue<int>());
            var secondStructureInfo = Assert.IsType<JsonArray>(allStructureInfo[1]);
            Assert.Equal(StructureId + 1, secondStructureInfo[0]!.GetValue<long>());
            Assert.Equal("Seeded " + (StructureId + 1), secondStructureInfo[1]!.GetValue<string>());
            Assert.Equal(Astrahus, secondStructureInfo[2]!.GetValue<int>());

            var memberBox = Assert.IsType<JsonObject>(await ReadBoxAsync(member));
            var memberRecords = Assert.IsType<JsonObject>(memberBox["byID"]);
            var memberNotice = Assert.IsType<JsonObject>(Assert.Single(memberRecords).Value);
            Assert.Equal(data.ToJsonString(), memberNotice["data"]!.ToJsonString());
            Assert.Null(await ReadBoxAsync(foreign));

            await ChangeAsync(6, ManagerSession(sender), [StructureId, StructureId + 1], 5, 18);
            var cleared = (await store.GetAsync(StructureId))!.Snapshot;
            Assert.Equal((-1, -1, 0L), (cleared.PendingWeekday, cleared.PendingHour, cleared.PendingEffectiveMs));
            var secondCleared = (await store.GetAsync(StructureId + 1))!.Snapshot;
            Assert.Equal((-1, -1, 0L), (secondCleared.PendingWeekday, secondCleared.PendingHour, secondCleared.PendingEffectiveMs));
            Assert.Equal(1L, await ReinforcementEventCountAsync());
        }
        finally
        {
            await host.ShutdownAsync();
        }

        // a redelivery of the committed event (the subscriber's cursor rewound before the restart) writes no second notice
        await using (var rewind = source.CreateCommand(
            $"UPDATE {Schema("EVE_EVENTS_SCHEMA")}.subscribers SET cursor_id = 0 WHERE name = 'structure.reinforcement_changed.notifications'"))
        {
            Assert.Equal(1, await rewind.ExecuteNonQueryAsync());
        }
        var restarted = await HostComposition.BuildAsync(Settings());
        try
        {
            async Task<bool> RedeliveredAsync()
            {
                await using var connection = await source.OpenConnectionAsync();
                await using var command = new NpgsqlCommand(
                    $"SELECT (SELECT cursor_id FROM {Schema("EVE_EVENTS_SCHEMA")}.subscribers WHERE name = 'structure.reinforcement_changed.notifications') >= (SELECT max(id) FROM {Schema("EVE_EVENTS_SCHEMA")}.outbox)",
                    connection);
                return (bool)(await command.ExecuteScalarAsync())!;
            }
            Assert.True(await WaitForAsync(RedeliveredAsync, TimeSpan.FromSeconds(60)));
            Assert.Equal(1, await RecordCountAsync(sender));
            Assert.Equal(1, await RecordCountAsync(member));
            Assert.Equal(0, await RecordCountAsync(foreign));
        }
        finally
        {
            await restarted.ShutdownAsync();
        }
    }

    [PgFact]
    public async Task A_reinforcement_request_is_refused_for_another_corporation_a_pilot_without_a_role_or_an_unknown_structure_and_changes_nothing()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        await SeedGameStoreAsync(source, SeededRow(StructureId, StructureState.ShieldVulnerable, 0, 0, UpkeepState.FullPower));
        var characterId = await SeedManagerAsync();
        var store = new StructureStore(source, Schema("EVE_STRUCTURES_SCHEMA"));

        var host = await HostComposition.BuildAsync(Settings());
        var vulnerability = host.Registry.Lookup("structureVulnerability") ?? throw new InvalidOperationException("structureVulnerability is not registered");
        // a Director may ask (the role set is Station Manager, Director or CEO)
        await vulnerability.CallAsync(Call(RoleSession(characterId, Corporation, 1), "UpdateReinforceTimesFromClient", 1, new PyList([new PyInt(StructureId)]), new PyInt(2), new PyInt(10)));
        Assert.Equal(2, (await store.GetAsync(StructureId))!.Snapshot.PendingWeekday);

        var stranger = await Assert.ThrowsAsync<MachoWrappedException>(async () => await vulnerability.CallAsync(
            Call(RoleSession(characterId, Corporation + 1, 2048), "UpdateReinforceTimesFromClient", 2, new PyList([new PyInt(StructureId)]), new PyInt(3), new PyInt(11))));
        Assert.Equal("CrpAccessDenied", Refusal(stranger).Name);
        var roleless = await Assert.ThrowsAsync<MachoWrappedException>(async () => await vulnerability.CallAsync(
            Call(RoleSession(characterId, Corporation, 0), "UpdateReinforceTimesFromClient", 3, new PyList([new PyInt(StructureId)]), new PyInt(3), new PyInt(11))));
        Assert.Equal("CrpAccessDenied", Refusal(roleless).Name);
        var unknown = await Assert.ThrowsAsync<MachoWrappedException>(async () => await vulnerability.CallAsync(
            Call(RoleSession(characterId, Corporation, 2048), "UpdateReinforceTimesFromClient", 4, new PyList([new PyInt(StructureId), new PyInt(StructureId + 9)]), new PyInt(3), new PyInt(11))));
        Assert.Equal("TargetingAttemptCancelled", Refusal(unknown).Name);

        var unchanged = (await store.GetAsync(StructureId))!.Snapshot;
        Assert.Equal((2, 10), (unchanged.PendingWeekday, unchanged.PendingHour));
        await host.ShutdownAsync();
    }

    [PgFact]
    public async Task Anchor_outside_space_is_refused_by_name_through_the_registered_service()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        await SeedGameStoreAsync(source, SeededRow(StructureId, StructureState.ShieldVulnerable, 0, 0, UpkeepState.FullPower));
        var characterId = await SeedManagerAsync();
        var session = ManagerSession(characterId);

        var host = await HostComposition.BuildAsync(Settings());
        var deployment = host.Registry.Lookup("structureDeployment") ?? throw new InvalidOperationException("structureDeployment is not registered");
        // no simulation in this host: the pilot is not in space, so the anchor is refused by name before any item is read
        var args = new PyValue[] { new PyInt(9_001), PyNone.Instance, PyNone.Instance, PyNone.Instance, PyNone.Instance, new PyStr("Anchored"), new PyStr(""), PyNone.Instance, PyNone.Instance, PyNone.Instance };
        var refused = await Assert.ThrowsAsync<MachoWrappedException>(async () => await deployment.CallAsync(Call(session, "Anchor", 1, args)));
        var error = refused.Error;
        Assert.Equal("CustomNotify", error.UserErrorMessage);
        Assert.Equal("You must be in space to deploy a structure.", Assert.IsType<PyStr>(((PyDict)((PyTuple)((PyTuple)((PyObjectEx)error.Payload!).Header).Items[1]).Items[1]).Entries.Single(e => JsSemantics.StringValue(e.Key) == "notify").Value).Value);
        await host.ShutdownAsync();
    }

    [PgFact]
    public async Task Unanchor_starts_a_seven_day_timer_for_a_director_and_cancelling_stops_it()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        await SeedGameStoreAsync(source, SeededRow(StructureId, StructureState.ShieldVulnerable, 0, 0, UpkeepState.FullPower));
        var characterId = await SeedManagerAsync();
        var store = new StructureStore(source, Schema("EVE_STRUCTURES_SCHEMA"));

        var host = await HostComposition.BuildAsync(Settings());
        var deployment = host.Registry.Lookup("structureDeployment") ?? throw new InvalidOperationException("structureDeployment is not registered");
        // a Station Manager may manage the structure but not unanchor it (EVE.js requireStructureDecommissionSession: Director or CEO)
        var manager = await Assert.ThrowsAsync<MachoWrappedException>(async () => await deployment.CallAsync(Call(RoleSession(characterId, Corporation, 2048), "Unanchor", 1, new PyInt(StructureId))));
        Assert.Equal("CrpAccessDenied", Refusal(manager).Name);

        var noCorporation = await Assert.ThrowsAsync<MachoWrappedException>(async () => await deployment.CallAsync(
            Call(RoleSession(characterId, 0, 1), "Unanchor", 2, new PyInt(StructureId))));
        Assert.Equal("CrpAccessDenied", Refusal(noCorporation).Name);
        Assert.Equal(0, (await store.GetAsync(StructureId))!.Snapshot.UnanchorEndsMs);

        var director = RoleSession(characterId, Corporation, 1);
        var before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await deployment.CallAsync(Call(director, "Unanchor", 3, new PyInt(StructureId)));
        var after = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var unanchoring = (await store.GetAsync(StructureId))!.Snapshot.UnanchorEndsMs;
        Assert.InRange(unanchoring, before + StructureTimes.UnanchoringMs, after + StructureTimes.UnanchoringMs);

        // asking again while it runs changes nothing (EVE.js answers success)
        await deployment.CallAsync(Call(director, "Unanchor", 4, new PyInt(StructureId)));
        Assert.Equal(unanchoring, (await store.GetAsync(StructureId))!.Snapshot.UnanchorEndsMs);

        await deployment.CallAsync(Call(director, "CancelUnanchor", 5, new PyInt(StructureId)));
        Assert.Equal(0, (await store.GetAsync(StructureId))!.Snapshot.UnanchorEndsMs);
        // nothing to cancel is not an error
        await deployment.CallAsync(Call(director, "CancelUnanchor", 6, new PyInt(StructureId)));
        await host.ShutdownAsync();
    }

    [PgFact]
    public async Task Metenox_unanchoring_uses_three_days_through_the_registered_deployment_service()
    {
        const long metenoxUnanchoringMs = 259_200_000;
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        await SeedGameStoreAsync(source, SeededRow(StructureId, StructureState.ShieldVulnerable, 0, 0, UpkeepState.FullPower, Metenox));
        var characterId = await SeedManagerAsync();
        var store = new StructureStore(source, Schema("EVE_STRUCTURES_SCHEMA"));

        var host = await HostComposition.BuildAsync(Settings());
        try
        {
            var deployment = host.Registry.Lookup("structureDeployment") ?? throw new InvalidOperationException("structureDeployment is not registered");
            var director = RoleSession(characterId, Corporation, 1);
            var before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            await deployment.CallAsync(Call(director, "Unanchor", 1, new PyInt(StructureId)));
            var after = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            var unanchorEnds = (await store.GetAsync(StructureId))!.Snapshot.UnanchorEndsMs;
            Assert.InRange(unanchorEnds, before + metenoxUnanchoringMs, after + metenoxUnanchoringMs);

            await using var connection = await source.OpenConnectionAsync();
            await using var command = new NpgsqlCommand($"SELECT run_at_ms FROM {Schema("EVE_SCHEDULER_SCHEMA")}.jobs WHERE kind = 'structure.timer' AND key = 'structure:{StructureId}'", connection);
            Assert.Equal(unanchorEnds, (long?)await command.ExecuteScalarAsync());
            await using var eventCommand = new NpgsqlCommand($"SELECT count(*) FROM {Schema("EVE_EVENTS_SCHEMA")}.outbox WHERE topic = 'structure.state_changed' AND key = 'structure:{StructureId}'", connection);
            Assert.Equal(1L, (long)(await eventCommand.ExecuteScalarAsync())!);
        }
        finally
        {
            await host.ShutdownAsync();
        }
    }

    [PgFact]
    public async Task Unanchor_is_refused_by_name_in_a_state_that_cancels_it_and_changes_nothing()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        await SeedGameStoreAsync(source, SeededRow(StructureId, StructureState.ArmorReinforce, 0, 0, UpkeepState.FullPower));
        var characterId = await SeedManagerAsync();
        var store = new StructureStore(source, Schema("EVE_STRUCTURES_SCHEMA"));

        var host = await HostComposition.BuildAsync(Settings());
        var deployment = host.Registry.Lookup("structureDeployment") ?? throw new InvalidOperationException("structureDeployment is not registered");
        var refused = await Assert.ThrowsAsync<MachoWrappedException>(async () => await deployment.CallAsync(Call(RoleSession(characterId, Corporation, 1), "Unanchor", 1, new PyInt(StructureId))));
        Assert.Equal(("CustomNotify", "Failed to unanchor structure: STRUCTURE_CANNOT_UNANCHOR_IN_STATE."), Refusal(refused));
        Assert.Equal(0, (await store.GetAsync(StructureId))!.Snapshot.UnanchorEndsMs);
        await host.ShutdownAsync();
    }

    [PgFact]
    public async Task Rename_normalizes_the_name_the_directory_shows_refuses_a_short_name_and_survives_a_restart()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        await SeedGameStoreAsync(source, SeededRow(StructureId, StructureState.ShieldVulnerable, 0, 0, UpkeepState.FullPower));
        var characterId = await SeedManagerAsync();
        var session = ManagerSession(characterId);
        var store = new StructureStore(source, Schema("EVE_STRUCTURES_SCHEMA"));

        var host = await HostComposition.BuildAsync(Settings());
        var deployment = host.Registry.Lookup("structureDeployment") ?? throw new InvalidOperationException("structureDeployment is not registered");
        await deployment.CallAsync(Call(session, "RenameStructure", 1, new PyInt(StructureId), new PyStr("  Fort   Knox\n Two  ")));
        Assert.Equal("Fort Knox Two", (await store.GetAsync(StructureId))!.Name);
        Assert.Equal("Fort Knox Two", (await store.ReadLegacyTableAsync())[StructureId.ToString()]!["itemName"]!.GetValue<string>());

        var tooShort = await Assert.ThrowsAsync<MachoWrappedException>(async () => await deployment.CallAsync(Call(session, "RenameStructure", 2, new PyInt(StructureId), new PyStr(" ab "))));
        Assert.Equal("CharNameTooShort", Refusal(tooShort).Name);
        var stranger = await Assert.ThrowsAsync<MachoWrappedException>(async () => await deployment.CallAsync(Call(RoleSession(characterId, Corporation + 1, 2048), "RenameStructure", 3, new PyInt(StructureId), new PyStr("Stolen name"))));
        Assert.Equal("CrpAccessDenied", Refusal(stranger).Name);
        await host.ShutdownAsync();

        var restarted = await HostComposition.BuildAsync(Settings());
        Assert.Equal("Fort Knox Two", (await new StructureStore(source, Schema("EVE_STRUCTURES_SCHEMA")).GetAsync(StructureId))!.Name);
        await restarted.ShutdownAsync();
    }

    /// <summary>The Pharolux cynosural beacon (SDE 35840) and the Jita sovereignty row, the hub of which runs the Cynosural Suppression upgrade (81619) online or not.</summary>
    private const int PharoluxBeacon = 35_840, SuppressionUpgrade = 81_619;
    private const long HubId = 1_000_200_001, ForeignCorporation = 98_000_002, OtherSystem = 30_000_001;

    private async Task SeedSovereigntyAsync(NpgsqlDataSource source, bool suppressionOnline, long? legacyFuelUpdatedMs = null)
    {
        var definition = (await PersistenceSovHubGateway.LoadDefinitionsAsync(new SdeReader(source)))[SuppressionUpgrade];
        var reagents = new JsonObject
        {
            [definition.FuelTypeId.ToString(System.Globalization.CultureInfo.InvariantCulture)] =
                (long)definition.StartupFuel + 24L * definition.HourlyFuel + 1,
        };
        await using var store = new PersistenceStore(source, Schema("EVE_GAMESTORE_SCHEMA"));
        await store.EnsureSchemaAsync();
        await using var owner = await OwnerSession.StartAsync(store, PersistenceRoles.World, "structure-composition-sov-" + _prefix);
        await using var cache = new GameStoreCache(store, owner,
            new GameStoreCacheOptions { ProcessRole = PersistenceRoles.World, FlushDelay = TimeSpan.FromHours(1) });
        await cache.RecoverAsync();
        await cache.LoadAsync("sovereignty");
        Assert.True(cache.Write("sovereignty", "/", new JsonObject
        {
            // an active skyhook of the system gives the workforce the upgrade draws (ST-17 c: the online state is derived from the budget)
            ["skyhooks"] = new JsonObject
            {
                ["1"] = new JsonObject { ["skyhookID"] = 1, ["typeID"] = 81080, ["solarSystemID"] = Jita, ["planetID"] = 40_000_001, ["corporationID"] = 1,
                    ["productionActive"] = true, ["workforce"] = 5_000 },
            },
            ["systems"] = new JsonObject
            {
                [Jita.ToString(System.Globalization.CultureInfo.InvariantCulture)] = new JsonObject
                {
                    ["solarSystemID"] = Jita,
                    ["infrastructureHubID"] = HubId,
                    ["hubReagents"] = reagents,
                    ["hubUpgradeConfiguration"] = new JsonArray(new JsonObject
                    {
                        ["itemID"] = 1,
                        ["typeID"] = SuppressionUpgrade,
                        ["online"] = suppressionOnline,
                        ["priority"] = 0,
                    }),
                },
            },
        }).Success);
        if (legacyFuelUpdatedMs is { } updatedAt)
            Assert.True(cache.Write("sovereignty", $"/systems/{Jita}/hubReagentsUpdatedMs", JsonValue.Create(updatedAt)).Success);
        await cache.FlushTableAndWaitAsync("sovereignty");
    }

    /// <summary>Puts a service of the structure online at the specified time or offline, in the structure tables.</summary>
    private async Task SetServiceAsync(NpgsqlDataSource source, int serviceId, int state, long onlineSinceMs = 1_000)
    {
        var structures = new StructureStore(source, Schema("EVE_STRUCTURES_SCHEMA"));
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await structures.SetServiceAsync(connection, transaction, StructureId, serviceId, state, onlineSinceMs);
        await transaction.CommitAsync();
    }

    private static ClientSession PilotIn(long solarSystemId, long characterId, long corporationId, int sessionId)
    {
        var session = new ClientSession(new Sink()) { SessionId = sessionId };
        session.Set("charid", new PyInt(characterId));
        session.Set("corpid", new PyInt(corporationId));
        session.Set("solarsystemid2", new PyInt(solarSystemId));
        return session;
    }

    /// <summary>The text of the CustomNotify refusal a service answered with.</summary>
    private static string NoticeOf(Exception exception)
    {
        var error = Assert.IsType<MachoWrappedException>(exception).Error;
        Assert.Equal("CustomNotify", error.UserErrorMessage);
        var arguments = ((PyTuple)((PyTuple)((PyObjectEx)error.Payload).Header).Items[1]).Items;
        return ((PyStr)((PyDict)arguments[1]).Entries.Single(e => JsSemantics.StringValue(e.Key) == "notify").Value).Value;
    }

    /// <summary>
    /// The host with the simulation switched on at a socket nobody listens on: the space services (beyonce, structureCynoBeaconMgr) are registered only with a
    /// simulation client. These checks read the structure store and refuse before the simulation is asked, so no simulation answers in these tests.
    /// </summary>
    private static async Task<HostRuntime> BuildWithSpaceServicesAsync(Func<long>? clockOverride = null)
    {
        var previousSimulation = Environment.GetEnvironmentVariable("EVE_SIM");
        var previousSocket = Environment.GetEnvironmentVariable("EVE_SIM_SOCKET");
        Environment.SetEnvironmentVariable("EVE_SIM", "on");
        Environment.SetEnvironmentVariable("EVE_SIM_SOCKET", Path.Combine(Path.GetTempPath(), "eve-no-sim-" + Guid.NewGuid().ToString("N") + ".sock"));
        try
        {
            return await HostComposition.BuildAsync(Settings(), clockOverride);
        }
        finally
        {
            Environment.SetEnvironmentVariable("EVE_SIM", previousSimulation);
            Environment.SetEnvironmentVariable("EVE_SIM_SOCKET", previousSocket);
        }
    }

    [PgFact]
    public async Task The_cyno_jammer_of_a_system_is_answered_through_the_registry_only_with_the_suppression_upgrade_online()
    {
        const long testNow = 1_790_646_377_000L;
        // The jammer is already warmed up, but its first hourly fuel cycle is not yet due.
        const long onlineSince = testNow - StructureJammer.WarmupMs - 60_000;
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        await SeedGameStoreAsync(source, SeededRow(StructureId, StructureState.ShieldVulnerable, 0, 0, UpkeepState.FullPower));
        await SeedSovereigntyAsync(source, suppressionOnline: false);
        var host = await BuildWithSpaceServicesAsync(() => testNow);
        try
        {
            var beyonce = host.Registry.Lookup("beyonce") ?? throw new InvalidOperationException("beyonce is not registered");
            // the jammer runs in the structure, but the hub of the system has no suppression upgrade online: no jammer state (EveJS isCynoSuppressionUpgradeOnline)
            await SetServiceAsync(source, StructureServiceIds.CynoJammer, ServiceState.Online, onlineSince);
            Assert.IsType<PyNone>(await beyonce.CallAsync(Call(PilotIn(Jita, 1, Corporation, 404), "GetCynoJammerState", 1)));
        }
        finally { await host.ShutdownAsync(); }

        const long legacyTimestamp = 1_000;
        await SeedSovereigntyAsync(source, suppressionOnline: true, legacyFuelUpdatedMs: legacyTimestamp);
        var restarted = await BuildWithSpaceServicesAsync(() => testNow);
        try
        {
            await using var store = new PersistenceStore(source, Schema("EVE_GAMESTORE_SCHEMA"));
            var saved = Assert.IsType<JsonObject>(await store.ReadGroupEntityAsync("sovereignty", "systems",
                Jita.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            Assert.True(Assert.IsAssignableFrom<JsonValue>(saved["hubReagentsSettledMs"]).GetValue<long>() > legacyTimestamp);

            // the upgrade is online on the next start: the warm-up is over, so the state is 0 (the jammer runs)
            var again = restarted.Registry.Lookup("beyonce") ?? throw new InvalidOperationException("beyonce is not registered after the restart");
            Assert.Equal(new PyLong(0), await again.CallAsync(Call(PilotIn(Jita, 1, Corporation, 405), "GetCynoJammerState", 2)));
        }
        finally { await restarted.ShutdownAsync(); }
    }

    [PgFact]
    public async Task A_structure_cyno_beacon_jump_is_refused_by_name_through_the_registry_for_a_jammed_system_and_for_no_access()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        var beacon = SeededRow(StructureId, StructureState.ShieldVulnerable, 0, 0, UpkeepState.FullPower);
        beacon["typeID"] = PharoluxBeacon;
        await SeedGameStoreAsync(source, beacon);
        await SeedSovereigntyAsync(source, suppressionOnline: true);
        var pilotId = await SeedManagerAsync("Beacon Pilot", ForeignCorporation);
        var pilot = PilotIn(OtherSystem, pilotId, ForeignCorporation, 406);

        var host = await BuildWithSpaceServicesAsync();
        try
        {
            var travel = host.Registry.Lookup("structureCynoBeaconMgr") ?? throw new InvalidOperationException("structureCynoBeaconMgr is not registered");
            await SetServiceAsync(source, StructureServiceIds.CynoBeacon, ServiceState.Online);
            await SetServiceAsync(source, StructureServiceIds.CynoJammer, ServiceState.Online);

            // the beacon is online and its system jammed: the jammer check refuses before the access check
            Assert.Equal("That solar system is cynosural jammed.",
                NoticeOf(await Assert.ThrowsAsync<MachoWrappedException>(() => travel.CallAsync(Call(pilot, "CmdJumpToStructureBeacon", 2, new PyLong(StructureId), new PyInt(Jita))).AsTask())));

            // the jammer goes offline: the pilot has no access to the beacon Cyno Beacon service
            await SetServiceAsync(source, StructureServiceIds.CynoJammer, ServiceState.Offline);
            Assert.Equal("You do not have access to use that cynosural beacon.",
                NoticeOf(await Assert.ThrowsAsync<MachoWrappedException>(() => travel.CallAsync(Call(pilot, "CmdJumpToStructureBeacon", 3, new PyLong(StructureId), new PyInt(Jita))).AsTask())));

            // the beacon service goes offline: its check comes first
            await SetServiceAsync(source, StructureServiceIds.CynoBeacon, ServiceState.Offline);
            Assert.Equal("That cynosural beacon service is offline.",
                NoticeOf(await Assert.ThrowsAsync<MachoWrappedException>(() => travel.CallAsync(Call(pilot, "CmdJumpToStructureBeacon", 4, new PyLong(StructureId), new PyInt(Jita))).AsTask())));
        }
        finally { await host.ShutdownAsync(); }
    }

    [PgFact]
    public async Task Registered_owner_group_RPCs_preserve_everyone_zero_validate_roles_and_notify_listeners()
    {
        const long invalidMember = -98_000_001;
        const long observerId = 98_000_099;
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        var actor = await SeedManagerAsync("Access Group Manager");
        var session = ManagerSession(actor);
        session.CharacterId = actor;
        var observerSink = new Sink();
        var observer = new ClientSession(observerSink) { CharacterId = observerId };
        var host = await BuildWithSpaceServicesAsync();
        try
        {
            var sessions = host.CharacterSessions ?? throw new InvalidOperationException("Character sessions are unavailable");
            sessions.Enter(observerId, observer);
            var service = host.Registry.Lookup("ownerGroupManager") ?? throw new InvalidOperationException("ownerGroupManager is not registered");
            long callId = 1;
            async Task<PyValue> Rpc(string method, params PyValue[] args)
            {
                var result = await service.CallAsync(Call(session, method, callId++, args));
                session.RunAfterResponse();
                return result;
            }
            static long Number(PyValue value) => value switch
            {
                PyInt number => number.Value,
                PyLong number => number.Value,
                _ => throw new InvalidOperationException("Expected an integer wire value"),
            };
            (long MemberId, string Reason)[] Failures(PyValue value) => Assert.IsType<PyList>(value).Items.Select(item =>
            {
                var pair = Assert.IsType<PyTuple>(item);
                return (Number(pair.Items[0]), Assert.IsType<PyStr>(pair.Items[1]).Value);
            }).ToArray();
            static PyValue Field(PyValue value, string name) => Assert.IsType<PyDict>(Assert.IsType<PyObject>(value).Args)
                .Entries.Single(entry => JsSemantics.StringValue(entry.Key) == name).Value;
            static PyDict MemberEntries(params (PyValue Id, int Type)[] entries) => new(entries.Select(entry =>
                new KeyValuePair<PyValue, PyValue>(entry.Id, new PyInt(entry.Type))).ToArray());

            var created = await Rpc("Create", new PyWString("Everyone access"), new PyWString("Public list"));
            var groupId = Number(Field(created, "groupID"));
            var groups = Assert.IsType<PyList>(await Rpc("GetGroupsMany", new PyList([new PyLong(0), new PyLong(groupId)])));
            Assert.Single(groups.Items);
            Assert.Equal(groupId, Number(Field(Assert.Single(groups.Items), "groupID")));
            var memberGroups = Assert.IsType<PyDict>(await Rpc("GetMembersForMultipleGroups",
                new PyList([new PyLong(0), new PyLong(groupId)])));
            Assert.Equal(groupId, Number(Assert.Single(memberGroups.Entries).Key));

            foreach (var type in new[] { (int)MembershipType.None, (int)MembershipType.Manager, (int)MembershipType.Admin,
                         (int)MembershipType.Excluded, 4 })
            {
                Assert.Equal([(0L, "NotAllowed")], Failures(await Rpc("AddMembers", new PyLong(groupId),
                    MemberEntries((new PyLong(0), type)))));
            }
            var store = new AccessGroupStore(source, Schema("EVE_ACCESS_GROUPS_SCHEMA"), () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            Assert.DoesNotContain(await store.MembersAsync(new Affiliation(actor, Corporation, 0), groupId), member => member.MemberId == 0);

            await Assert.ThrowsAsync<MachoWrappedException>(async () => await Rpc("AddMembers", new PyLong(groupId),
                MemberEntries((new PyStr("zero"), (int)MembershipType.Member))));
            await Assert.ThrowsAsync<MachoWrappedException>(async () => await Rpc("AddMembers", new PyLong(groupId),
                new PyDict([
                    new KeyValuePair<PyValue, PyValue>(new PyLong(0), new PyInt((int)MembershipType.Member)),
                    new KeyValuePair<PyValue, PyValue>(new PyInt(0), new PyInt((int)MembershipType.Member)),
                ])));

            Assert.Equal([(invalidMember, "InvalidMember")], Failures(await Rpc("AddMembers", new PyLong(groupId),
                MemberEntries((new PyLong(0), (int)MembershipType.Member), (new PyLong(invalidMember), (int)MembershipType.Member)))));
            Assert.Contains(new AccessMember(0, MemberKind.Everyone, MembershipType.Member),
                await store.MembersAsync(new Affiliation(actor, Corporation, 0), groupId));
            var routedMembers = Assert.IsType<PyList>(await Rpc("GetMembers", new PyLong(groupId)));
            Assert.Contains(routedMembers.Items, member => Number(Field(member, "memberID")) == 0);
            var addedNotice = Assert.Single(OwnerGroupNotifications(observerSink));
            Assert.Equal(groupId, addedNotice.GroupId);
            Assert.Equal([AccessGroupChanges.MemberAdded, AccessGroupChanges.ChangedForListener], addedNotice.Codes);

            Assert.Empty(Failures(await Rpc("UpdateMembershipTypes", new PyLong(groupId),
                new PyList([new PyLong(0), new PyLong(0)]), new PyInt((int)MembershipType.Member))));
            foreach (var type in new[] { (int)MembershipType.None, (int)MembershipType.Manager, (int)MembershipType.Admin,
                         (int)MembershipType.Excluded, 4 })
            {
                Assert.Equal([(0L, "NotAllowed")], Failures(await Rpc("UpdateMembershipTypes", new PyLong(groupId),
                    new PyList([new PyLong(0), new PyLong(0)]), new PyInt(type))));
            }
            await Assert.ThrowsAsync<MachoWrappedException>(async () => await Rpc("DeleteMembers", new PyLong(groupId),
                new PyList([new PyStr("zero")])));
            Assert.Equal([(invalidMember, "NotAMember")], Failures(await Rpc("DeleteMembers", new PyLong(groupId),
                new PyList([new PyLong(invalidMember), new PyLong(invalidMember)]))));
            Assert.Contains(new AccessMember(0, MemberKind.Everyone, MembershipType.Member),
                await store.MembersAsync(new Affiliation(actor, Corporation, 0), groupId));
            Assert.Single(OwnerGroupNotifications(observerSink));

            Assert.Empty(Failures(await Rpc("DeleteMembers", new PyLong(groupId), new PyList([new PyLong(0), new PyLong(0)]))));
            Assert.DoesNotContain(await store.MembersAsync(new Affiliation(actor, Corporation, 0), groupId), member => member.MemberId == 0);
            var notifications = OwnerGroupNotifications(observerSink);
            Assert.Equal(2, notifications.Count);
            Assert.All(notifications, notice => Assert.Equal(groupId, notice.GroupId));
            Assert.Equal([AccessGroupChanges.MemberAdded, AccessGroupChanges.ChangedForListener], notifications[0].Codes);
            Assert.Equal([AccessGroupChanges.MemberRemoved, AccessGroupChanges.ChangedForListener], notifications[1].Codes);
        }
        finally { await host.ShutdownAsync(); }
    }

    private static List<(long GroupId, int[] Codes)> OwnerGroupNotifications(Sink sink)
    {
        var heard = new List<(long GroupId, int[] Codes)>();
        foreach (var packet in sink.Packets)
        {
            var nodes = Walk(packet).ToList();
            if (!nodes.OfType<PyStr>().Any(node => node.Value == "OnOwnerGroupsUpdated")) continue;
            var stream = Assert.IsType<PyTuple>(MarshalCodec.Decode(nodes.OfType<PyBuffer>().Single().Value));
            var args = Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(stream.Items[1]).Items[1]);
            foreach (var entry in Assert.IsType<PyDict>(args.Items[0]).Entries)
            {
                var groupId = entry.Key switch
                {
                    PyInt number => number.Value,
                    PyLong number => number.Value,
                    _ => throw new InvalidOperationException("Expected an integer group ID"),
                };
                heard.Add((groupId, Assert.IsType<PyList>(entry.Value).Items.Select(code => code switch
                {
                    PyInt number => (int)number.Value,
                    PyLong number => (int)number.Value,
                    _ => throw new InvalidOperationException("Expected an integer change code"),
                }).ToArray()));
            }
        }
        return heard;
    }

    private static IEnumerable<PyValue> Walk(PyValue value)
    {
        yield return value;
        switch (value)
        {
            case PyTuple tuple:
                foreach (var item in tuple.Items) foreach (var node in Walk(item)) yield return node;
                break;
            case PyList list:
                foreach (var item in list.Items) foreach (var node in Walk(item)) yield return node;
                break;
            case PyObject obj:
                foreach (var node in Walk(obj.Args)) yield return node;
                break;
        }
    }
}
