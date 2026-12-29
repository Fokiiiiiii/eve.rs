using Eve.Calendar;
using Eve.Characters;
using Eve.Dogma;
using Eve.Fitting;
using Eve.Macho;
using Eve.Services.Space;
using Eve.Ships;
using Eve.Skills;
using Eve.Space;
using Eve.Universe;
using Eve.Events;
using Eve.Scheduler;
using Eve.Inventory;
using Eve.Marshal;
using Eve.Sde;
using Eve.Services;
using Eve.Services.Core;
using Eve.Structures;
using Npgsql;
using System.Text.Json.Nodes;

namespace Eve.Host.Tests;

/// <summary>
/// <c>StartNewExtraction</c> through the moon service and the Host's authority, on the real stores and the pinned SDE (skipped without EVE_PG_URL): the start and its
/// notice to the pilot, each named refusal (the gate of the structure and the drill, the moon, the duration, Pochven), the running extraction answered as it is, and the
/// record read back by the moon service in the client's shape.
/// </summary>
public sealed class MoonExtractionStartHostTests
{
    private const long Corporation = 98_000_001, OtherCorporation = 98_000_002, Structure = 1_000_000_000_301, Character = 20;
    private const long SolarSystem = 30_000_142, PochvenSystem = 30_000_021;
    private const int Athanor = 35835, MoonDrillTypeId = 45_009;

    private sealed class Route : IAsyncDisposable
    {
        private readonly string _schema;
        private readonly string _inventorySchema;

        private Route(string schema, string inventorySchema, NpgsqlDataSource source, StructureStore structures, PgItemStore items,
            MoonExtractionStore store, MoonExtractionsRpcService moon, Sink packets, DurableScheduler scheduler, TestClock clock,
            EventBus bus, MoonResourceProfiles? profiles)
        {
            _schema = schema;
            _inventorySchema = inventorySchema;
            Scheduler = scheduler;
            Clock = clock;
            Bus = bus;
            Profiles = profiles;
            Source = source;
            Structures = structures;
            Items = items;
            Store = store;
            Moon = moon;
            Packets = packets;
            Session = DockedAt(Structure);
        }

        public NpgsqlDataSource Source { get; }
        public string EventsSchema => _schema + "_evt";
        public string CalendarSchema => _schema + "_cal";
        public DurableScheduler Scheduler { get; }
        public TestClock Clock { get; }
        public EventBus Bus { get; }
        public MoonResourceProfiles? Profiles { get; }
        public StructureStore Structures { get; }
        public PgItemStore Items { get; }
        public MoonExtractionStore Store { get; }
        public MoonExtractionsRpcService Moon { get; }
        public Sink Packets { get; }
        public ClientSession Session { get; }
        public bool MoonAccessAllowed { get; set; } = true;
        public Func<ValueTask>? BeforeMoonAccess { get; set; }

        public static async Task<Route> CreateAsync(string pgUrl, bool withMoonSetup = false)
        {
            var source = NpgsqlDataSource.Create(Eve.Data.PgConnection.ForTest(pgUrl));
            var sde = new SdeReader(source);
            Assert.NotNull(await sde.BuildAsync());
            var rules = await MoonRulesSource.LoadAsync(sde);
            var schema = "moon_host_" + Guid.NewGuid().ToString("N")[..12];
            var inventorySchema = "moon_inventory_" + Guid.NewGuid().ToString("N")[..12];
            await StructureStore.MigrateAsync(source, schema);
            await PgItemStore.MigrateAsync(source, inventorySchema);
            var structures = new StructureStore(source, schema);
            var items = new PgItemStore(source, inventorySchema);
            var store = new MoonExtractionStore(source, schema);
            var profiles = withMoonSetup ? await MoonResourceProfiles.LoadAsync(sde, store, await StructureRulesSource.LoadAsync(sde),
                await PersistenceMarketStructureDirectory.ReadRefineryTypeIdsAsync(sde), await DogmaStatic.LoadAsync(sde)) : null;
            await DurableScheduler.MigrateAsync(source, schema + "_sch");
            await EventBus.MigrateAsync(source, schema + "_evt");
            var clock = new TestClock();
            var scheduler = new DurableScheduler(source, () => clock.Now, new SchedulerOptions { Concurrency = 1 }, schema + "_sch", _ => { });
            var bus = new EventBus(source, scheduler, new EventBusOptions(), schema + "_evt", _ => { });
            await Eve.Data.Migrations.ApplyAsync(source, schema + "_cal", CalendarStore.MigrationSet());
            var sessions = new CharacterSessions();
            var calendar = new MoonExtractionCalendar(new CalendarStore(source, schema + "_cal"), bus, () => clock.Now);
            calendar.Subscribe(sessions);
            var moons = new MoonExtractions(structures, store, scheduler, bus, rules) { SyncCalendarAsync = calendar.SyncAsync };
            moons.Register();
            Route? route = null;
            var authority = new StructureMoonAuthority(source, structures, items, moons, rules, new StructurePilotStore(structures),
                async (_, _, _) =>
                {
                    if (route?.BeforeMoonAccess is { } before) await before();
                    return route?.MoonAccessAllowed == true;
                }, profiles);
            var sink = new Sink();
            route = new Route(schema, inventorySchema, source, structures, items, store, new MoonExtractionsRpcService(
                readState: async () => (JsonObject?)await store.ReadLegacyAsync(),
                mutationBackend: authority.CallAsync,
                readAccess: authority.ValidateReadAccessAsync), sink, scheduler, clock, bus, profiles);
            sessions.Enter(Character, route.Session);
            return route;
        }

        /// <summary>The clock of the route: the scheduler reads it, and a test moves it.</summary>
        public sealed class TestClock
        {
            public long Now { get; set; } = 1_700_006_400_000;
        }

        /// <summary>A refinery of the corporation with its moon drill online (or not), and the moon's resources (or none).</summary>
        public async Task RefineryAsync(bool drillOnline = true, bool withMoon = true, long structure = Structure, long owner = Corporation,
            long solarSystem = SolarSystem, bool onlineMoonDrill = true)
        {
            await using var connection = await Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await Structures.CreateAsync(connection, transaction, new NewStructure(structure, Athanor, (int)solarSystem, 0, 0, 0, 0, owner, 0, "Refinery", ""));
            await Structures.SetServiceAsync(connection, transaction, structure, StructureServiceIds.MoonMining, drillOnline ? ServiceState.Online : ServiceState.Offline, 0);
            if (drillOnline && onlineMoonDrill)
            {
                var moduleId = await Items.CreateAsync(connection, transaction,
                    new NewItem(MoonDrillTypeId, owner, structure, 164, 1, true));
                await Structures.SetServiceModuleFuelCycleAsync(connection, transaction, structure, moduleId, MoonDrillTypeId,
                    [StructureServiceIds.MoonMining], Clock.Now, Clock.Now + StructureFuel.HourMs, 0);
            }
            var pilot = await new StructurePilotStore(Structures).AcquireAsync(connection, transaction,
                new StructurePilotRequest(structure, Character + structure - Structure, 100 + structure - Structure,
                    500 + structure - Structure, structure, false), false);
            Assert.Equal(StructurePilotAcquireStatus.Acquired, pilot.Status);
            if (withMoon)
            {
                await Store.ImportAsync(connection, transaction, new JsonObject
                {
                    ["resourcesByStructureID"] = new JsonObject
                    {
                        [structure.ToString()] = new JsonObject { ["moonID"] = 40_000_001, ["solarSystemID"] = solarSystem, ["ownerID"] = owner, ["resources"] = new JsonObject { ["34"] = 0.75, ["20"] = 0.25 } },
                    },
                });
            }
            await transaction.CommitAsync();
        }

        /// <summary>A pilot of the corporation docked at the structure (the gate of the start).</summary>
        public ClientSession DockedAt(long structure)
        {
            var offset = structure - Structure;
            var session = new ClientSession(Packets) { SessionId = 100 + offset, ClientId = Character + offset };
            session.Set("charid", new PyInt(Character + offset));
            session.Set("shipid", new PyLong(structure));
            session.Set("corpid", new PyInt(Corporation));
            session.Set("structureid", new PyLong(structure));
            return session;
        }

        public ServiceCall Start(ClientSession? session = null, PyValue? structure = null, double duration = 518_460, bool calendar = false) => new()
        {
            Method = "StartNewExtraction",
            Args = [structure ?? new PyLong(Structure), new PyReal(duration), calendar ? PyBool.True : PyBool.False],
            Session = session ?? Session,
        };

        public async ValueTask DisposeAsync()
        {
            await using var connection = await Source.OpenConnectionAsync();
            await using (var command = new NpgsqlCommand($"DROP SCHEMA IF EXISTS \"{_schema}\" CASCADE", connection)) await command.ExecuteNonQueryAsync();
            await using (var command = new NpgsqlCommand($"DROP SCHEMA IF EXISTS \"{_inventorySchema}\" CASCADE", connection)) await command.ExecuteNonQueryAsync();
            await using (var command = new NpgsqlCommand($"DROP SCHEMA IF EXISTS \"{_schema}_sch\" CASCADE", connection)) await command.ExecuteNonQueryAsync();
            await using (var command = new NpgsqlCommand($"DROP SCHEMA IF EXISTS \"{_schema}_evt\" CASCADE", connection)) await command.ExecuteNonQueryAsync();
            await using (var command = new NpgsqlCommand($"DROP SCHEMA IF EXISTS \"{CalendarSchema}\" CASCADE", connection)) await command.ExecuteNonQueryAsync();
            if (Profiles is not null)
            {
                foreach (var suffix in new[] { "_chr", "_skl", "_mod" })
                {
                    await using var command = new NpgsqlCommand($"DROP SCHEMA IF EXISTS \"{EventsSchema}{suffix}\" CASCADE", connection);
                    await command.ExecuteNonQueryAsync();
                }
            }
            await Source.DisposeAsync();
        }
    }

    /// <summary>The packets a session was sent, in order.</summary>
    private sealed class Sink : IPacketSink
    {
        public List<PyValue> Sent { get; } = [];
        public void Send(PyValue packet) => Sent.Add(packet);
    }

    /// <summary>The names of the notifications among the packets (<c>OnMoonExtractionUpdate</c> and the rest).</summary>
    private static List<string> NotificationNames(Sink sink)
    {
        var names = new List<string>();
        foreach (var packet in sink.Sent.OfType<PyObject>())
        {
            var state = ((PyTuple)packet.Args).Items;
            if (state[0] is not PyInt { Value: MachoMessage.Notification }) continue;
            var address = ((PyTuple)((PyObject)state[2]).Args).Items;
            names.Add(JsSemantics.StringValue(address[1]) ?? "");
        }
        return names;
    }

    /// <summary>The text of a named <c>CustomNotify</c> refusal.</summary>
    private static string Notice(Exception exception)
    {
        var error = Assert.IsType<MachoWrappedException>(exception).Error;
        Assert.Equal("CustomNotify", error.UserErrorMessage);
        var arguments = ((PyTuple)((PyTuple)((PyObjectEx)error.Payload).Header).Items[1]).Items;
        return ((PyStr)((PyDict)arguments[1]).Entries.Single(e => JsSemantics.StringValue(e.Key) == "notify").Value).Value;
    }

    private static string PgUrl() => Environment.GetEnvironmentVariable("EVE_PG_URL") ?? throw new InvalidOperationException("EVE_PG_URL is not set");

    private static PyValue Field(PyValue payload, string name) => Assert.IsType<PyDict>(Assert.IsType<PyObject>(payload).Args).Entries
        .Single(entry => Assert.IsType<PyStr>(entry.Key).Value == name).Value;

    private static PyValue RpcPacket(string service, string method, int callId, params PyValue[] args)
    {
        var source = new MachoAddress(AddressKind.Client, CallId: new PyInt(callId), ClientId: new PyLong(Character));
        var destination = new MachoAddress(AddressKind.Node, Service: service, CallId: new PyInt(callId), NodeId: new PyInt(MachoMessage.ProxyNodeId));
        var body = new PyTuple([new PyInt(1), new PyStr(method), new PyTuple(args), new PyDict([])]);
        var payload = new PyTuple([new PyTuple([new PyInt(0), new PySubStream(body)])]);
        return new PyObject(new PyStr("carbon.common.script.net.machoNetPacket.CallReq"), new PyTuple([
            new PyInt(MachoMessage.CallReq), source.Encode(), destination.Encode(), new PyLong(Character), payload, PyNone.Instance,
        ]));
    }

    private static PyValue LastResponse(Sink sink) => sink.Sent.Last(packet => MachoPacket.Decode(packet)?.Type == MachoMessage.CallRsp);

    private static PyValue Result(PyValue response)
    {
        var fields = Assert.IsType<PyTuple>(Assert.IsType<PyObject>(response).Args).Items;
        Assert.Equal(MachoMessage.CallRsp, Assert.IsType<PyInt>(fields[0]).Value);
        return Assert.IsType<PySubStream>(Assert.IsType<PyTuple>(fields[4]).Items[0]).Decoded!;
    }

    [PgFact]
    public Task An_anchored_refinery_fits_and_onlines_its_drill_and_receives_a_chunk() =>
        RunMoonMiningSetupAsync(alreadyAnchored: false);

    [PgFact]
    public Task An_existing_refinery_at_the_moon_mining_point_can_extract_without_reanchoring() =>
        RunMoonMiningSetupAsync(alreadyAnchored: true);

    [PgFact]
    public async Task Metenox_seeds_its_moon_profile_when_anchored_and_keeps_it_on_replay()
    {
        const long moonId = 40_089_181;
        const int systemId = 30_001_400;
        var point = Assert.IsType<WarpCoordinates>(MoonMiningPointCatalog.Resolve(moonId, systemId));
        await using var route = await Route.CreateAsync(PgUrl(), withMoonSetup: true);
        var profiles = Assert.IsType<MoonResourceProfiles>(route.Profiles);
        var structure = new NewStructure(Structure, 81_826, systemId, point.X, point.Y, point.Z, 0,
            Corporation, 0, "Mining structure", "");
        await using (var connection = await route.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            Assert.True(await route.Structures.CreateAsync(connection, transaction, structure));
            await profiles.SeedAsync(connection, transaction, structure, CancellationToken.None);
            await transaction.CommitAsync();
        }

        await using var reopened = await route.Source.OpenConnectionAsync();
        var profile = Assert.IsType<MoonResourceProfile>(await route.Store.ProfileAsync(reopened, null, Structure));
        Assert.Equal(moonId, profile.MoonId);
        Assert.Equal(systemId, profile.SolarSystemId);
        Assert.NotEmpty(profile.Resources);
        await using (var transaction = await reopened.BeginTransactionAsync())
        {
            await profiles.SeedAsync(reopened, transaction, structure, CancellationToken.None);
            await transaction.CommitAsync();
        }
        var replayed = Assert.IsType<MoonResourceProfile>(await route.Store.ProfileAsync(reopened, null, Structure));
        Assert.Equal(profile.Resources.OrderBy(pair => pair.Key), replayed.Resources.OrderBy(pair => pair.Key));
    }

    private static async Task RunMoonMiningSetupAsync(bool alreadyAnchored)
    {
        const long moonId = 40_089_181;
        const int systemId = 30_001_400;
        const long duration = 7 * 86_400;
        var point = Assert.IsType<WarpCoordinates>(MoonMiningPointCatalog.Resolve(moonId, systemId));
        await using var route = await Route.CreateAsync(PgUrl(), withMoonSetup: true);
        var source = route.Source;
        var sde = new SdeReader(source);
        var dogma = await DogmaStatic.LoadAsync(sde);
        var rules = await StructureRulesSource.LoadAsync(sde);
        var timers = new StructureTimers(route.Structures, route.Scheduler, route.Bus, rules);
        timers.Register();
        var profiles = Assert.IsType<MoonResourceProfiles>(route.Profiles);
        var characters = new PgCharacterStore(source, route.EventsSchema + "_chr");
        var skills = new PgSkillStore(source, route.EventsSchema + "_skl");
        var modules = new PgModuleStateStore(source, route.EventsSchema + "_mod");
        await PgCharacterStore.MigrateAsync(source, route.EventsSchema + "_chr");
        await PgSkillStore.MigrateAsync(source, route.EventsSchema + "_skl");
        await PgModuleStateStore.MigrateAsync(source, route.EventsSchema + "_mod");
        var fuel = new StructureFuel(route.Structures, route.Scheduler, timers, await ServiceFuelRulesSource.LoadAsync(dogma, sde),
            new InventoryStructureFuelBay(route.Items, dogma, route.Bus), new PgStructureServiceModuleStates(modules));
        fuel.Register();
        var pilots = new StructurePilotStore(route.Structures);
        var ships = new CharacterShips(source, dogma, characters, route.Items, skills, modules);
        var systems = new SolarSystemCatalog([]);
        var sim = System.Reflection.DispatchProxy.Create<ISimulation, StructureControlBackendTests.ControlSim>();
        using var space = new SpaceSessions(sim, ships, dogma, new StationCatalog([]), systems, () => route.Clock.Now);
        var controlRead = new StructureControlReadModel(source, route.Structures, pilots, route.Items, modules, dogma,
            (_, _, _, _) => ValueTask.FromResult(true));
        var fitting = new StructureControlBackend(source, route.Structures, pilots, route.Items, dogma, space,
            (_, _, _, _) => ValueTask.FromResult(true), new ConnectedSessions(), moonProfiles: profiles);
        var anchor = new StructureAnchorAuthority(source, route.Structures, timers, rules, route.Scheduler, route.Bus, route.Items, dogma,
            (_, _, _, _) => Task.FromResult<long?>(route.Clock.Now - 30 * StructureTimes.Day),
            (_, _, _) => Task.FromResult<WarpCoordinates?>(point),
            _ => false, _ => Task.CompletedTask, (_, _) => ValueTask.FromResult<IReadOnlyList<StructureProfileRecord>>([new(41, "Default", "", true)]),
            moonProfiles: profiles);

        await dogma.EnsureTypesAsync([Athanor]);
        var coreType = StructureCoreInventoryAuthority.RequiredCoreType(dogma.Type(Athanor)) ?? throw new InvalidOperationException();
        long structureId, characterId, shipId, drillId, coreId;
        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            structureId = await route.Items.CreateAsync(connection, transaction, new NewItem(Athanor, Character, 1, ItemFlags.Cargo, 1, true));
            characterId = await characters.InsertAsync(connection, transaction,
                new NewCharacter(1, "Moon Mining Test", 1, 1, 1, 1, 1, 1, Corporation, null, structureId, systemId, 20_000_020, 10_000_002, null, null));
            shipId = await route.Items.CreateAsync(connection, transaction, new NewItem(587, characterId, structureId, ItemFlags.Hangar, 1, true));
            await characters.SetShipAsync(connection, transaction, characterId, shipId);
            await route.Items.MoveToOwnerAsync(connection, transaction, structureId, characterId, shipId, ItemFlags.Cargo);
            drillId = await route.Items.CreateAsync(connection, transaction, new NewItem(MoonDrillTypeId, characterId, structureId, ItemFlags.Hangar, 1, true));
            coreId = await route.Items.CreateAsync(connection, transaction, new NewItem(coreType, characterId, structureId, ItemFlags.Hangar, 1, true));
            _ = await route.Items.CreateAsync(connection, transaction, new NewItem(4_246, Corporation, structureId, 172, 50_000, false));
            if (alreadyAnchored)
            {
                await route.Items.DeleteAsync(connection, transaction, structureId);
                Assert.True(await route.Structures.CreateAsync(connection, transaction, new NewStructure(
                    structureId, Athanor, systemId, point.X, point.Y, point.Z, 0, Corporation, 0, "Legacy Athanor", "")));
                await route.Structures.SaveAsync(connection, transaction, new StructureSnapshot
                {
                    StructureId = structureId, State = StructureState.ShieldVulnerable, CoreInstalled = true,
                });
            }
            await transaction.CommitAsync();
        }
        var session = new ClientSession(route.Packets) { SessionId = 100, ClientId = characterId };
        session.Set("charid", new PyLong(characterId));
        session.Set("corpid", new PyLong(Corporation));
        session.Set("corprole", new PyInt(2048));
        session.Set("solarsystemid2", new PyInt(systemId));
        session.Set("shipid", new PyLong(shipId));

        if (!alreadyAnchored)
        {
            await anchor.AnchorAsync(new ServiceCall { Method = "Anchor", Args = [], Session = session },
                new StructureAnchorRequest(structureId, 0, 0, 0, 41, "Moon Athanor", "", 2, 10, PyNone.Instance));
            Assert.Single((await route.Store.ReadLegacyAsync())["resourcesByStructureID"]!.AsObject());
            await AdvanceStructureAsync(StructureState.AnchorVulnerable);
            await AdvanceStructureAsync(StructureState.Anchoring);
        }
        else
        {
            Assert.Empty((await route.Store.ReadLegacyAsync())["resourcesByStructureID"]!.AsObject());
        }

        session.Set("structureid", new PyLong(structureId));
        if (!alreadyAnchored)
        {
            var core = new StructureCoreInventoryAuthority(source, route.Structures, route.Items, ships, dogma, timers, route.Scheduler, route.Bus);
            Assert.Equal(coreId, await core.InstallAsync(session, structureId, structureId, [coreId], default));
            await AdvanceStructureAsync(StructureState.OnliningVulnerable);
        }
        Assert.Equal(StructureState.ShieldVulnerable, (await route.Structures.GetAsync(structureId))!.Snapshot.State);

        await fitting.MoveFittingAsync(session, structureId, drillId, StructureServiceIds.ServiceSlotFirst, ships, controlRead, systems, default);
        var fitted = Assert.IsType<Item>(await route.Items.GetAsync(drillId));
        Assert.Equal((Corporation, StructureServiceIds.ServiceSlotFirst), (fitted.OwnerId, fitted.Flag));

        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var pilot = await pilots.AcquireAsync(connection, transaction,
                new StructurePilotRequest(structureId, characterId, session.SessionId, shipId, structureId, false), false);
            Assert.Equal(StructurePilotAcquireStatus.Acquired, pilot.Status);
            await transaction.CommitAsync();
        }
        session.Set("shipid", new PyLong(structureId));
        session.Set("corprole", new PyInt(0)); // The read uses the controller's access even with the drill offline.
        var resourcesCall = new ServiceCall { Method = "GetMoonResourcesForStructure", Args = [new PyLong(structureId)], Session = session };
        var resources = Assert.IsType<PyDict>(await route.Moon.CallAsync(resourcesCall));
        Assert.Equal(2, resources.Entries.Count);
        Assert.All(resources.Entries, entry => Assert.InRange(Assert.IsType<PyInt>(entry.Key).Value, 45_490L, 45_493L));
        Assert.Equal(1d, resources.Entries.Sum(entry => Assert.IsType<PyReal>(entry.Value).Value), 12);
        Assert.Equal("An online Standup Moon Drill is required.", Notice(await Assert.ThrowsAsync<MachoWrappedException>(() =>
            route.Moon.CallAsync(route.Start(session, new PyLong(structureId), duration)).AsTask())));

        var toggle = new StructureServiceModuleAuthority(source, route.Structures, pilots, controlRead, route.Items, modules, dogma, fuel);
        var onlined = await toggle.ToggleAsync(session, structureId, structureId, drillId, true, default);
        Assert.NotNull(onlined);
        Assert.Null(onlined.Error);

        var started = await route.Moon.CallAsync(route.Start(session, new PyLong(structureId), duration));
        Assert.Equal(new PyInt(moonId), Field(started, "moonID"));
        Assert.Equal(new PyInt(duration), Field(started, "durationSeconds"));
        Assert.Equal(Field(started, "extractionID"),
            Field(await route.Moon.CallAsync(route.Start(session, new PyLong(structureId), duration)), "extractionID"));
        Assert.Single(NotificationNames(route.Packets), name => name == "OnMoonExtractionUpdate");
        var extraction = await ReadExtractionAsync();
        Assert.Equal(route.Clock.Now + duration * 1000, extraction.ChunkAvailableMs);
        Assert.Equal(resources.Entries.Count, extraction.OreVolumeM3.Count);
        Assert.Equal(0, extraction.ReadyNotifiedMs);

        route.Clock.Now = extraction.ChunkAvailableMs;
        await route.Scheduler.RunDueAsync();
        Assert.Equal(route.Clock.Now, (await ReadExtractionAsync()).ReadyNotifiedMs);
        await using (var connection = await source.OpenConnectionAsync())
        await using (var arrived = new NpgsqlCommand($"SELECT count(*) FROM {route.EventsSchema}.outbox WHERE topic = 'moon.chunk_arrived'", connection))
            Assert.Equal(1L, (long)(await arrived.ExecuteScalarAsync())!);

        async Task AdvanceStructureAsync(int expectedState)
        {
            var snapshot = (await route.Structures.GetAsync(structureId))!.Snapshot;
            Assert.Equal(expectedState, snapshot.State);
            route.Clock.Now = snapshot.StateEndsMs;
            await route.Scheduler.RunDueAsync();
        }

        async Task<MoonExtraction> ReadExtractionAsync()
        {
            await using var connection = await source.OpenConnectionAsync();
            return Assert.IsType<MoonExtraction>(await route.Store.ActiveForStructureAsync(connection, null, structureId));
        }
    }

    [PgFact]
    public async Task Starting_a_chunk_answers_the_extraction_and_tells_the_pilot()
    {
        await using var route = await Route.CreateAsync(PgUrl());
        await route.RefineryAsync();

        var payload = await route.Moon.CallAsync(route.Start());

        Assert.Equal(new PyInt(518_460), Field(payload, "durationSeconds"));
        Assert.Equal(new PyLong(Structure), Field(payload, "structureID"));
        Assert.Equal(new PyInt(Corporation), Field(payload, "ownerID"));
        Assert.Equal(new[] { "OnMoonExtractionUpdate" }, NotificationNames(route.Packets));
    }

    [PgFact]
    public async Task Registered_moon_service_dispatches_the_client_rpc_and_persists_its_start()
    {
        await using var route = await Route.CreateAsync(PgUrl());
        await route.RefineryAsync();
        var registry = new ServiceRegistry();
        registry.Register(route.Moon);
        var dispatcher = new PacketDispatcher(registry, () => route.Clock.Now) { StrictRpc = true };

        Assert.True(await dispatcher.DispatchAsync(RpcPacket("moonExtractions", "StartNewExtraction", 72,
            new PyLong(Structure), new PyReal(518_460), PyBool.False), route.Session));

        var response = LastResponse(route.Packets);
        Assert.Equal(MachoMessage.CallRsp, Assert.IsType<MachoPacket>(MachoPacket.Decode(response)).Type);
        var payload = Result(response);
        Assert.Equal(new PyInt(518_460), Field(payload, "durationSeconds"));
        Assert.Equal(new PyLong(Structure), Field(payload, "structureID"));
        Assert.Equal(new PyInt(Corporation), Field(payload, "ownerID"));
        Assert.Single((await route.Store.ReadLegacyAsync())["extractions"]!.AsObject());
        Assert.Equal(new[] { "OnMoonExtractionUpdate" }, NotificationNames(route.Packets));
    }

    [PgFact]
    public async Task Registered_moon_service_refuses_start_when_the_online_service_has_no_fitted_drill()
    {
        await using var route = await Route.CreateAsync(PgUrl());
        await route.RefineryAsync(onlineMoonDrill: false);
        var registry = new ServiceRegistry();
        registry.Register(route.Moon);
        var dispatcher = new PacketDispatcher(registry, () => route.Clock.Now) { StrictRpc = true };

        Assert.True(await dispatcher.DispatchAsync(RpcPacket("moonExtractions", "StartNewExtraction", 73,
            new PyLong(Structure), new PyReal(518_460), PyBool.False), route.Session));

        var response = Assert.IsType<PyObject>(route.Packets.Sent.Last(packet => packet is PyObject value &&
            JsSemantics.StringValue(value.Name) == ResponseBuilder.ErrorResponseClass));
        Assert.Equal(MachoMessage.ErrorResponse, Assert.IsType<PyInt>(Assert.IsType<PyTuple>(response.Args).Items[0]).Value);
        Assert.Equal("An online Standup Moon Drill is required.", Notice(await Assert.ThrowsAsync<MachoWrappedException>(() =>
            route.Moon.CallAsync(route.Start()).AsTask())));
        Assert.Empty((await route.Store.ReadLegacyAsync())["extractions"]!.AsObject());
        Assert.Empty(NotificationNames(route.Packets));
    }

    [PgFact]
    public async Task Registered_moon_mutations_put_the_real_actor_in_durable_lifecycle_events()
    {
        await using var route = await Route.CreateAsync(PgUrl());
        await route.RefineryAsync();
        await route.Moon.CallAsync(route.Start());
        await using var connection = await route.Source.OpenConnectionAsync();
        await using (var started = new NpgsqlCommand($"SELECT payload::text FROM {route.EventsSchema}.outbox WHERE topic = 'moon.extraction_started'", connection))
        {
            var json = JsonNode.Parse((string)(await started.ExecuteScalarAsync())!)!.AsObject();
            Assert.Equal(Character, json["actorCharacterId"]!.GetValue<long>());
            Assert.Equal(Structure, json["structureId"]!.GetValue<long>());
        }
        route.Session.Set("corprole", new PyLong(2048));
        await route.Moon.CallAsync(Mutation("CancelExtraction", route.Session));
        await using var cancelled = new NpgsqlCommand($"SELECT payload::text FROM {route.EventsSchema}.outbox WHERE topic = 'moon.extraction_ended'", connection);
        var ended = JsonNode.Parse((string)(await cancelled.ExecuteScalarAsync())!)!.AsObject();
        Assert.Equal(Character, ended["actorCharacterId"]!.GetValue<long>());
        Assert.Equal("cancelled", ended["reason"]!.GetValue<string>());
    }

    [PgFact]
    public async Task A_forged_control_session_and_a_revoked_moon_profile_change_nothing()
    {
        await using var route = await Route.CreateAsync(PgUrl());
        await route.RefineryAsync();
        route.MoonAccessAllowed = false;
        Assert.Equal("StructureDefenseDenied", (await Assert.ThrowsAsync<MachoWrappedException>(() =>
            route.Moon.CallAsync(route.Start()).AsTask())).Error.UserErrorMessage);
        route.MoonAccessAllowed = true;
        var forged = new ClientSession(route.Packets) { SessionId = route.Session.SessionId + 1 };
        foreach (var (key, value) in route.Session.SnapshotAttributes()) forged.Set(key, value);
        Assert.Equal("StructureDefenseDenied", (await Assert.ThrowsAsync<MachoWrappedException>(() =>
            route.Moon.CallAsync(route.Start(forged)).AsTask())).Error.UserErrorMessage);
        var pilots = new StructurePilotStore(route.Structures);
        await using var connection = await route.Source.OpenConnectionAsync();
        var pilot = (await pilots.GetBySessionAsync(connection, null, route.Session.SessionId))!;
        Assert.True(await pilots.ReleaseAsync(connection, null, pilot));
        Assert.Equal("StructureDefenseDenied", (await Assert.ThrowsAsync<MachoWrappedException>(() =>
            route.Moon.CallAsync(route.Start()).AsTask())).Error.UserErrorMessage);
        Assert.Empty((await route.Store.ReadLegacyAsync())["extractions"]!.AsObject());
        Assert.Empty(NotificationNames(route.Packets));
    }

    [PgFact]
    public async Task A_profile_authorized_controller_from_another_corporation_can_start_an_extraction()
    {
        await using var route = await Route.CreateAsync(PgUrl());
        await route.RefineryAsync();
        route.Session.Set("corpid", new PyInt(OtherCorporation));
        Assert.IsType<PyObject>(await route.Moon.CallAsync(route.Start()));
        Assert.Single((await route.Store.ReadLegacyAsync())["extractions"]!.AsObject());
    }

    [PgFact]
    public async Task A_controller_release_cannot_pass_the_moon_mutations_transaction_lock()
    {
        await using var route = await Route.CreateAsync(PgUrl());
        await route.RefineryAsync();
        var checkedOwner = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        route.BeforeMoonAccess = () => { checkedOwner.TrySetResult(); return new ValueTask(resume.Task); };
        var mutation = route.Moon.CallAsync(route.Start()).AsTask();
        try
        {
            await checkedOwner.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await using var connection = await route.Source.OpenConnectionAsync();
            var pilots = new StructurePilotStore(route.Structures);
            var owner = (await pilots.GetBySessionAsync(connection, null, route.Session.SessionId))!;
            await using var transaction = await connection.BeginTransactionAsync();
            await using var timeout = new NpgsqlCommand("SET LOCAL lock_timeout = '100ms'", connection, transaction);
            await timeout.ExecuteNonQueryAsync();
            var blocked = await Assert.ThrowsAsync<PostgresException>(() => pilots.ReleaseAsync(connection, transaction, owner));
            Assert.Equal(PostgresErrorCodes.LockNotAvailable, blocked.SqlState);
            await transaction.RollbackAsync();
        }
        finally { resume.TrySetResult(); }
        Assert.NotNull(await mutation);
        Assert.Single((await route.Store.ReadLegacyAsync())["extractions"]!.AsObject());
    }

    [PgFact]
    public async Task Each_refusal_is_a_named_notice_and_changes_nothing()
    {
        await using var route = await Route.CreateAsync(PgUrl());
        await route.RefineryAsync(drillOnline: false);
        await route.RefineryAsync(withMoon: false, structure: Structure + 1);
        await route.RefineryAsync(structure: Structure + 2, solarSystem: PochvenSystem);

        var notDocked = new ClientSession(route.Packets);
        notDocked.Set("corpid", new PyInt(Corporation));
        Assert.Equal("You must be controlling this structure.", Notice(await Assert.ThrowsAsync<MachoWrappedException>(() =>
            route.Moon.CallAsync(route.Start(notDocked)).AsTask())));

        var otherCorp = new ClientSession(route.Packets);
        otherCorp.Set("corpid", new PyInt(OtherCorporation));
        otherCorp.Set("structureid", new PyLong(Structure));
        Assert.Equal("You must be controlling this structure.", Notice(await Assert.ThrowsAsync<MachoWrappedException>(() =>
            route.Moon.CallAsync(route.Start(otherCorp)).AsTask())));

        Assert.Equal("An online Standup Moon Drill is required.", Notice(await Assert.ThrowsAsync<MachoWrappedException>(() =>
            route.Moon.CallAsync(route.Start()).AsTask())));
        Assert.Equal("This structure has no moon to mine.", Notice(await Assert.ThrowsAsync<MachoWrappedException>(() =>
            route.Moon.CallAsync(route.Start(route.DockedAt(Structure + 1), new PyLong(Structure + 1))).AsTask())));
        Assert.Equal("Moon mining is not available in Pochven.", Notice(await Assert.ThrowsAsync<MachoWrappedException>(() =>
            route.Moon.CallAsync(route.Start(route.DockedAt(Structure + 2), new PyLong(Structure + 2))).AsTask())));
        Assert.Equal("MoonminingEventTooShort", Assert.IsType<MachoWrappedException>(await Assert.ThrowsAsync<MachoWrappedException>(() =>
            route.Moon.CallAsync(route.Start(duration: 0.4)).AsTask())).Error.UserErrorMessage);

        Assert.Empty(NotificationNames(route.Packets));
        var legacy = await route.Store.ReadLegacyAsync();
        Assert.Empty(legacy["extractions"]!.AsObject());
    }

    [PgFact]
    public async Task A_second_start_answers_the_running_extraction_without_a_new_notice()
    {
        await using var route = await Route.CreateAsync(PgUrl());
        await route.RefineryAsync();
        var first = await route.Moon.CallAsync(route.Start());
        Assert.Single(NotificationNames(route.Packets));

        var second = await route.Moon.CallAsync(route.Start(duration: 4_838_400));

        Assert.Equal(Field(first, "extractionID"), Field(second, "extractionID"));
        Assert.Equal(new PyInt(518_460), Field(second, "durationSeconds"));
        Assert.Single(NotificationNames(route.Packets));
    }

    [PgFact]
    public async Task The_moon_rpc_links_the_corporation_calendar_event_and_cancels_it_after_reopening()
    {
        await using var route = await Route.CreateAsync(PgUrl());
        await route.RefineryAsync();
        var calendar = new CalendarStore(route.Source, route.CalendarSchema);
        var unrelated = await calendar.CreateEventAsync(new CalendarEventInput(Character, Character, CalendarTags.Personal,
            Py.FileTimeFromUnixMs(route.Clock.Now), null, "Existing event", "", 0), []);
        var started = await route.Moon.CallAsync(route.Start(calendar: true));
        await route.Bus.PumpAsync();
        Assert.Contains("OnNewCalendarEvent", NotificationNames(route.Packets));

        async Task<JsonObject?> ReadLegacy() => await route.Store.ReadLegacyAsync();
        var reader = new MoonExtractionsRpcService(ReadLegacy);
        var pair = Assert.IsType<PyTuple>(await reader.CallAsync(new ServiceCall
        {
            Method = "GetExtractionAndEventIDFromStructureID",
            Args = [],
            Session = route.Session,
        }));

        Assert.Equal(Field(started, "extractionID"), Field(pair.Items[0], "extractionID"));
        var id = Assert.IsType<PyInt>(pair.Items[1]).Value;
        Assert.NotEqual(unrelated, (long)id);
        var reopened = new CalendarStore(route.Source, route.CalendarSchema);
        var calendarEvent = Assert.IsType<CalendarEvent>(await reopened.GetEventAsync(id, Corporation));
        Assert.Equal(CalendarTags.Corporation, calendarEvent.Tag);
        Assert.Equal(2, calendarEvent.AutoEventType);
        Assert.Equal(Py.FileTimeFromUnixMs(route.Clock.Now + 518_460_000), calendarEvent.EventDateTime);
        Assert.False(calendarEvent.IsDeleted);

        route.Session.Set("corprole", new PyLong(2048));
        await route.Moon.CallAsync(Mutation("CancelExtraction", route.Session));
        await route.Bus.PumpAsync();
        Assert.Contains("OnRemoveCalendarEvent", NotificationNames(route.Packets));
        Assert.True((await reopened.GetEventByIdAsync(id))!.IsDeleted);
        Assert.False((await reopened.GetEventByIdAsync(unrelated))!.IsDeleted);
    }

    [PgFact]
    public async Task Moon_reads_reject_other_corporations_and_uncontrolled_structures()
    {
        await using var route = await Route.CreateAsync(PgUrl());
        await route.RefineryAsync();
        await route.RefineryAsync(structure: Structure + 1, owner: OtherCorporation);
        await route.Moon.CallAsync(route.Start());

        var own = Assert.IsType<PyTuple>(await route.Moon.CallAsync(new ServiceCall
        {
            Method = "GetExtractionAndEventIDFromStructureID",
            Args = [],
            Session = route.Session,
        }));
        Assert.IsType<PyObject>(own.Items[0]);

        Assert.Equal("StructureDefenseDenied", Assert.IsType<MachoWrappedException>(await Assert.ThrowsAsync<MachoWrappedException>(() =>
            route.Moon.CallAsync(new ServiceCall
            {
                Method = "GetMoonResourcesForStructure",
                Args = [new PyLong(Structure + 1)],
                Session = route.Session,
            }).AsTask())).Error.UserErrorMessage);

        Assert.Equal("Station Manager role is required.", Notice(await Assert.ThrowsAsync<MachoWrappedException>(() =>
            route.Moon.CallAsync(new ServiceCall
            {
                Method = "GetExtractionsForCorp",
                Args = [new PyLong(OtherCorporation)],
                Session = route.Session,
            }).AsTask())));

        route.Session.Set("corprole", new PyLong(2048));
        Assert.Single(Assert.IsType<PyList>(await route.Moon.CallAsync(new ServiceCall
        {
            Method = "GetExtractionsForCorp",
            Args = [],
            Session = route.Session,
        })).Items);
        Assert.Equal("Station Manager role is required.", Notice(await Assert.ThrowsAsync<MachoWrappedException>(() =>
            route.Moon.CallAsync(new ServiceCall
            {
                Method = "GetExtractionsForCorp",
                Args = [new PyLong(OtherCorporation)],
                Session = route.Session,
            }).AsTask())));
    }

    private static ServiceCall Mutation(string method, ClientSession session) => new()
    {
        Method = method,
        Args = [],
        Session = session,
    };

    [PgFact]
    public async Task A_fracture_before_the_chunk_is_ready_is_refused_by_name()
    {
        await using var route = await Route.CreateAsync(PgUrl());
        await route.RefineryAsync();
        await route.Moon.CallAsync(route.Start());

        Assert.Equal("The moon chunk is not ready to fracture.", Notice(await Assert.ThrowsAsync<MachoWrappedException>(() =>
            route.Moon.CallAsync(Mutation("FractureChunkWithStructure", route.Session)).AsTask())));
    }

    [PgFact]
    public async Task A_fracture_by_a_pilot_not_docked_at_the_structure_is_refused()
    {
        await using var route = await Route.CreateAsync(PgUrl());
        await route.RefineryAsync();
        await route.Moon.CallAsync(route.Start());

        Assert.Equal("StructureDefenseDenied", Assert.IsType<MachoWrappedException>(await Assert.ThrowsAsync<MachoWrappedException>(() =>
            route.Moon.CallAsync(Mutation("FractureChunkWithStructure", new ClientSession(route.Packets))).AsTask())).Error.UserErrorMessage);
    }

    [PgFact]
    public async Task A_ready_chunk_fires_and_the_drill_completes_it_as_fractured_when_its_time_comes()
    {
        await using var route = await Route.CreateAsync(PgUrl());
        await route.RefineryAsync();
        await route.Moon.CallAsync(route.Start());
        route.Clock.Now += 518_460_000;
        await route.Scheduler.RunDueAsync();

        Assert.Equal(PyNone.Instance, await route.Moon.CallAsync(Mutation("FractureChunkWithStructure", route.Session)));
        route.Clock.Now += 30_000;
        await route.Scheduler.RunDueAsync();

        var legacy = await route.Store.ReadLegacyAsync();
        Assert.Empty(legacy["extractions"]!.AsObject());
        var pair = Assert.IsType<PyTuple>(await route.Moon.CallAsync(new ServiceCall
        {
            Method = "GetExtractionAndEventIDFromStructureID",
            Args = [],
            Session = route.Session,
        }));
        Assert.Equal(PyNone.Instance, pair.Items[0]);
    }

    [PgFact]
    public async Task A_cancel_needs_the_station_manager_role_and_then_ends_the_chunk()
    {
        await using var route = await Route.CreateAsync(PgUrl());
        await route.RefineryAsync();
        await route.Moon.CallAsync(route.Start());

        Assert.Equal("Station Manager role is required.", Notice(await Assert.ThrowsAsync<MachoWrappedException>(() =>
            route.Moon.CallAsync(Mutation("CancelExtraction", route.Session)).AsTask())));
        Assert.Single(NotificationNames(route.Packets));

        route.Session.Set("corprole", new PyLong(2048));
        Assert.Equal(PyNone.Instance, await route.Moon.CallAsync(Mutation("CancelExtraction", route.Session)));

        var legacy = await route.Store.ReadLegacyAsync();
        Assert.Empty(legacy["extractions"]!.AsObject());
    }

    [PgFact]
    public async Task An_owner_director_can_cancel_but_another_corporations_manager_cannot()
    {
        await using var route = await Route.CreateAsync(PgUrl());
        await route.RefineryAsync();
        await route.Moon.CallAsync(route.Start());
        route.Session.Set("corpid", new PyLong(OtherCorporation));
        route.Session.Set("corprole", new PyLong(2048));
        await Assert.ThrowsAsync<MachoWrappedException>(() => route.Moon.CallAsync(Mutation("CancelExtraction", route.Session)).AsTask());
        Assert.Single((await route.Store.ReadLegacyAsync())["extractions"]!.AsObject());
        route.Session.Set("corpid", new PyLong(Corporation));
        route.Session.Set("corprole", new PyLong(1));
        Assert.Equal(PyNone.Instance, await route.Moon.CallAsync(Mutation("CancelExtraction", route.Session)));
        Assert.Empty((await route.Store.ReadLegacyAsync())["extractions"]!.AsObject());
    }
}
