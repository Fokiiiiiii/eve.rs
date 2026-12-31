using System.Text;
using Eve.Content;
using Eve.Dungeons;
using Eve.FactionWarfare;
using Eve.Services.Core;
using Eve.Services.Space.Waves;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Space;
using Eve.Services.Space.Gates;
using Eve.Space;
using Eve.Universe;
using System.Reflection;
using Xunit;

namespace Eve.Host.Tests;

public partial class HostServerTests
{
    [Fact]
    public void A_vacated_complex_publishes_paused_progress_to_all_observers()
    {
        var simulation = DispatchProxy.Create<ISimulation, WarpCommandSimulation>();
        var recorder = (WarpCommandSimulation)(object)simulation;
        var state = new FwComplexCaptureState(1, 2, 3, ComplexSize.Scout, FwFactions.AmarrEmpire, FwFactions.MinmatarRepublic,
            0, 60_000, 300, 1_700_000_000_000, [], false);
        CharacterServicesComposition.PublishComplexCaptureProgress(simulation, 2, state);

        var update = Assert.Single(recorder.SlimUpdates);
        Assert.Equal((2L, "capturePoint"), (update.ItemId, update.Field));
        var fields = Assert.IsType<SimSlimDict>(update.Value).Entries.ToDictionary(entry => entry.Key, entry => entry.Value);
        Assert.Equal(new SimSlimText("contested"), fields["captureID"]);
        Assert.Equal(new SimSlimReal(20), fields["points"]);
    }

    [Fact]
    public async Task Complex_capture_samples_each_eligible_pilot_once_for_all_points()
    {
        var sessions = new[] { new ClientSession { CharacterId = 1 }, new ClientSession { CharacterId = 2 } };
        var points = new Dictionary<long,double[]> { [10] = [0,0,0], [11] = [30_000,0,0], [12] = [60_000,0,0] };
        var reads = 0;
        var pilotReads = 0;
        var x = 0;
        Task<ILookup<long,FwComplexPilot>> Sample() => FwComplexSites.CapturePresenceAsync(7,points,sessions,s => s.CharacterId == 1,
            (_,_) => { reads++; return Task.FromResult<WarpCoordinates?>(new WarpCoordinates(7,x,0,0)); },
            (id,_) => { pilotReads++; return Task.FromResult(new FwComplexPilot(id,4)); },default,
            (_, instanceId) => instanceId != 11);
        var first = await Sample();
        Assert.Equal(new long[] {10},first.Select(group => group.Key).Order());
        x = 60_000;
        var next = await Sample();
        Assert.Equal(new long[] {12},next.Select(group => group.Key).Order());
        Assert.Equal((2,2),(reads,pilotReads));
    }

    [Fact]
    public async Task Missing_guard_blocks_capture_until_its_death_is_resolved()
    {
        Task<WarpCoordinates?> Outside(long _, CancellationToken token) =>
            Task.FromResult<WarpCoordinates?>(new WarpCoordinates(7, 40_000, 0, 0));
        Assert.True(await FwComplexSites.GuardAtPointAsync([10], [0, 0, 0], _ => false, Outside, CancellationToken.None));
        Assert.True(await FwComplexSites.GuardAtPointAsync([10], [0, 0, 0], _ => true,
            (_, _) => Task.FromResult<WarpCoordinates?>(null), CancellationToken.None));
        Assert.False(await FwComplexSites.GuardAtPointAsync([10], [0, 0, 0], _ => true, Outside, CancellationToken.None));
        Assert.False(await FwComplexSites.GuardAtPointAsync([], [0, 0, 0], _ => false, Outside, CancellationToken.None));
    }

    [Fact]
    public async Task Battlefield_presence_excludes_ineligible_pilots_at_the_capture_point()
    {
        var sessions = new[] { new ClientSession { CharacterId = 1 }, new ClientSession { CharacterId = 2 },
            new ClientSession { CharacterId = 3 } };
        var sampled = new List<long>();
        var pilots = await FwComplexSites.BattlefieldPresenceAsync(7, [0, 0, 0], 30_000, sessions,
            session => session.CharacterId == 1,
            (session, _) => { sampled.Add(session.CharacterId!.Value); return Task.FromResult<WarpCoordinates?>(new WarpCoordinates(7, 0, 0, 0)); },
            (id, _) => Task.FromResult(new FwComplexPilot(id, 4)), CancellationToken.None);

        Assert.Equal(1, Assert.Single(pilots).CharacterId);
        Assert.Equal(new long[] { 1 }, sampled);
    }

    [Fact]
    public async Task Beyonce_unresolved_warp_subjects_are_refused_through_the_registered_host_wire()
    {
        const long characterId = 90_000_010;
        const long systemId = 31_000_004;
        const long shipId = 80_000_010;
        var simulation = DispatchProxy.Create<ISimulation, MovementSimulation>();
        var space = new SpaceSessions(simulation, null!, null!, new StationCatalog([]),
            new SolarSystemCatalog([new SolarSystemInfo((int)systemId, "Test", 20_000_001, 10_000_001, 0.5)]), () => FixedNowMs);
        Start(
            configure: registry => registry.Register(new BeyonceService(space, () => FixedNowMs)),
            sessionOpened: session =>
            {
                session.CharacterId = characterId;
                session.Set("solarsystemid", new PyLong(systemId));
                session.Set("solarsystemid2", new PyLong(systemId));
                space.EnterPilotForTest(session, characterId, shipId, 587, (int)systemId);
            });

        var front = await Handshaken(await ConnectAsync());
        var open = Open();
        await front.SendAsync(open);
        _ = await front.ReceiveAsync();
        var kwargs = new PyDict([
            new KeyValuePair<PyValue, PyValue>(new PyStr("machoVersion"), new PyInt(1)),
        ]);
        long callId = 1;

        async Task<string> WarpFailureCode(string subject)
        {
            var nested = Py.Tuple(new PyStr("CmdWarpToStuff"), Py.Tuple(new PyStr(subject), new PyLong(77_000_001)), new PyDict([]));
            var bindArgs = Py.Tuple(Py.Tuple(new PyLong(systemId), new PyInt(6)), nested);
            await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(
                Packets.CallWithKwargs(open, callId++, "beyonce", "MachoBindObject", bindArgs, kwargs))));

            var packet = MachoPacket.Decode(MarshalCodec.Decode(Assert.IsType<Send>(await front.ReceiveAsync()).Payload));
            Assert.NotNull(packet);
            Assert.Equal(MachoMessage.ErrorResponse, packet!.Type);
            var state = Assert.IsType<PyTuple>(packet.Payload).Items;
            Assert.Equal((int)MachoErrorType.WrappedException, Assert.IsType<PyInt>(state[1]).Value);
            var wrapped = Assert.IsType<PyTuple>(state[2]).Items;
            var userError = Assert.IsType<PyObjectEx>(Assert.IsType<PySubStream>(wrapped[0]).Decoded);
            var header = Assert.IsType<PyTuple>(userError.Header).Items;
            Assert.Equal(MachoErrors.UserErrorClass, Assert.IsType<PyToken>(header[0]).Value);
            var args = Assert.IsType<PyTuple>(header[1]).Items;
            return Encoding.UTF8.GetString(Assert.IsType<PyBytes>(args[0]).Value.Span);
        }

        foreach (var subject in new[] { "moonMiningPoint", "operationDungeon", "externalDungeon", "epinstance", "mercenaryDen" })
            Assert.Equal("CustomNotify", await WarpFailureCode(subject));
    }

    [PgFact]
    public Task A_listed_faction_warfare_complex_warps_to_its_published_gate() =>
        CheckFactionWarfareWarpAsync(ComplexSize.Scout, gated: true);

    [PgFact]
    public Task A_listed_faction_warfare_complex_without_a_gate_warps_to_its_site() =>
        CheckFactionWarfareWarpAsync(ComplexSize.Open, gated: false);

    [PgFact]
    public Task A_live_battlefield_is_listed_in_the_battlefield_rpc_and_keeps_its_gate_after_clearance() =>
        CheckFactionWarfareWarpAsync(null, gated: true);

    private async Task CheckFactionWarfareWarpAsync(ComplexSize? size, bool gated)
    {
        var simulation = DispatchProxy.Create<ISimulation, WarpCommandSimulation>();
        var recorder = (WarpCommandSimulation)(object)simulation;
        await using var rig = await AbyssalHostFlowTests.Rig.Create(simulation);
        var run = await rig.CreateRun(enter: false);
        var character = (await rig.Characters.GetAsync(run.Data.CreatorCharacterId))!;
        var system = (int)FwWarzones.SystemsOf(FwWarzones.CaldariGallente)[0];
        var map = (await rig.Sde.ReadAsync("mapSolarSystems", [system])).Single().Doc;
        var catalog = DungeonCatalog.LoadEmbedded();
        var templates = catalog.Dungeons.Where(dungeon => size is { } complexSize
            ? FwComplexVariants.ByDungeon.TryGetValue(dungeon.DungeonID, out var variant) && variant.Size == complexSize
            : dungeon.ArchetypeID == FwBattlefields.SiteArchetypeId).ToArray();
        var radii = templates.SelectMany(dungeon => dungeon.Gates).Select(gate => gate.TypeID)
            .OfType<long>().Distinct().ToDictionary(typeId => typeId, _ => 10_000d);
        double[] origin = [0, 0, 1_000_000_000];
        var candidate = templates.Select(dungeon => (Dungeon: dungeon, Layout: DungeonRoomLayout.Build(dungeon, origin, radii)))
            .First(entry => gated ? entry.Layout.Gates.Count > 0 : entry.Dungeon.Gates.Count == 0);
        var gate = candidate.Layout.Gates.FirstOrDefault();
        var expectedPosition = gate?.Position ?? origin;
        var capturePoint = FwComplexSites.CapturePointPosition(candidate.Dungeon.DungeonID, candidate.Layout, origin);
        var arrival = gate is null ? origin : candidate.Layout.Room(gate.DestinationRoomKey)!.EntryPoint;
        var outside = new WarpCoordinates(system, capturePoint[0] + FwComplexSites.CaptureRadiusMeters + 1, capturePoint[1], capturePoint[2]);
        Assert.False(FwComplexSites.WithinRange(outside, capturePoint, FwComplexSites.CaptureRadiusMeters));
        Assert.True(FwComplexSites.WithinRange(new WarpCoordinates(system, arrival[0], arrival[1], arrival[2]),
            capturePoint, FwComplexSites.CaptureRadiusMeters));
        var schema = "fw_warp_" + Guid.NewGuid().ToString("N");
        try
        {
            await FwStore.MigrateAsync(rig.Source, schema);
            var store = new FwStore(rig.Source, schema);
            var content = rig.Foundations.Content;
            const string definition = "dungeon.fw-warp-test";
            content.Define(new ContentDefinition(DungeonWaveDirector.Kind, definition, []));
            long instance = 0;
            long site = 0;
            await rig.Transaction(async (connection, transaction) =>
            {
                await store.SeedSystemsAsync(connection, transaction, [new FwSystem(system, FwWarzones.CaldariGallente, FwFactions.CaldariState, 0, 0, rig.Now)]);
                instance = (await content.StartAsync(connection, transaction, definition, 0,
                    new DungeonInstanceData(candidate.Dungeon.DungeonID, system, origin, []))).Id;
                if (size is not null)
                {
                    site = await store.InsertComplexAsync(connection, transaction, system, FwComplexVariants.ByDungeon[candidate.Dungeon.DungeonID], rig.Now);
                    await store.SetComplexInstanceAsync(connection, transaction, site, instance);
                }
                else
                {
                    site = await store.InsertBattlefieldAsync(connection, transaction, system, FwFactions.CaldariState, rig.Now);
                    await store.SetBattlefieldInstanceAsync(connection, transaction, site, instance);
                }
                await rig.Characters.SetLocationAsync(connection, transaction, character.Id, system,
                    map.GetProperty("constellationID").GetInt32(), map.GetProperty("regionID").GetInt32());
                await rig.Items.MoveAsync(connection, transaction, character.ShipId!.Value, system, Eve.Ships.CharacterShips.InSpaceFlag);
            });
            var ship = await rig.Ships.LoadAsync(character.Id) ?? throw new InvalidOperationException();
            var placed = new List<(int System, long Id, double[] Position)>();
            var anomalies = new FwComplexAnomalies(rig.Source, store, content, catalog, radii, (systemId, id, _, _, position, _) =>
            {
                Assert.Empty(recorder.Commands);
                placed.Add((systemId, id, position));
                return Task.CompletedTask;
            }, () => rig.Now, _ => Task.FromResult<IReadOnlyDictionary<long, long>>(
                new Dictionary<long, long> { [candidate.Dungeon.DungeonID] = 12345 }));
            var scanner = new IncursionAnomalyService("scanMgr",
                _ => ValueTask.FromResult<IReadOnlyList<System.Text.Json.Nodes.JsonObject>>([]),
                async (systemId, token) => await anomalies.ReadAsync(systemId, token));
            var state = Assert.IsType<PyList>(await scanner.ReadFullStateForSystemAsync(system, default));
            var row = Fields(Assert.IsType<PyObject>(Assert.Single(Assert.IsType<PyDict>(state.Items[0]).Entries).Value));
            var position = Assert.IsType<PyTuple>(row["position"]);
            Assert.Equal(expectedPosition, position.Items.Select(coordinate => Assert.IsType<PyReal>(coordinate).Value).ToArray());
            Assert.Equal(instance, WireInteger(row["siteID"]));
            Assert.Equal(FwFactions.CaldariState, WireInteger(row["factionID"]));
            Assert.Equal(12345, WireInteger(row["dungeonNameID"]));
            Assert.Equal(instance, (await anomalies.ReadAsync(0, default)).Single()["instanceID"]!.GetValue<long>());
            Assert.Null(await anomalies.ResolveAsync(system + 1, instance, null, default));
            var code = Assert.IsType<PyStr>(row["targetID"]).Value;
            Assert.Matches("^[A-Z]{3}-[0-9]{3}$", code);
            Assert.NotNull(await anomalies.ResolveAsync(system, 0, code.ToLowerInvariant(), default));
            Assert.Null(await anomalies.ResolveAsync(system, 0, "ZZZ-999", default));
            placed.Clear();
            var cache = new PersistenceDungeonReadModel((_, _) => Task.FromResult<IReadOnlyList<Eve.Sde.SdeRow>>([]),
                content.ActiveByKindAsync, (_, _) => Task.FromResult(new System.Text.Json.Nodes.JsonObject()), () => rig.Now,
                readFwSites: token => anomalies.ReadAsync(0, token));
            var cacheService = new DungeonInstanceCacheMgrService(cache.ReadCacheSnapshotAsync);
            var grouped = Assert.IsType<PyDict>(await cacheService.CallAsync(new ServiceCall
            {
                Method = size is null ? "GetFactionWarfareBattlefieldInstances" : "GetFactionWarfareInstances",
                Session = new ClientSession(), Args = [],
            }));
            var shared = Fields(Assert.IsType<PyObject>(Assert.IsType<PyList>(Assert.Single(grouped.Entries).Value).Items.Single()));
            Assert.Equal(instance, WireInteger(shared["instanceID"]));
            Assert.Equal(12345, WireInteger(shared["dungeonNameID"]));
            await rig.Transaction(async (connection, transaction) => Assert.True(await content.CompleteAsync(connection, transaction, instance)));
            Assert.Equal(instance, (await anomalies.ClearedOpenSitesAsync(default)).Single().Id);
            if (gate is not null)
            {
                var director = new DungeonWaveDirector(rig.Source, content, rig.Foundations.Scheduler, rig.Foundations.Events,
                    catalog, WaveRules.LoadEmbedded(), new Eve.Npc.NpcSelector(Eve.Npc.NpcAuthority.Load()),
                    new SpaceDungeonNpcs(rig.Space), schema)
                {
                    GateRadii = radii,
                    ClearedSharedSitesAsync = anomalies.ClearedOpenSitesAsync,
                };
                var gates = new SpaceAccelerationGates(director.ActivePocketsAsync, _ => system, director.ClearedRoomKeysAsync,
                    (_, _) => Task.FromResult<ShipClass?>(new(25, checked((int)gate.AllowedRaces.FirstOrDefault())) { BattlefieldAllowed = true }),
                    (_, _, entry, _) =>
                    {
                        Assert.Equal(arrival, entry);
                        return Task.FromResult(new CommandReply(true, 1, null));
                    }, (_, _, _, _) => Task.CompletedTask);
                var gateId = SpaceContainers.AccelerationGateDeployableId(instance, gate.GateIndex);
                Assert.Same(PyNone.Instance, await gates.ActivateAsync(new ClientSession(), gateId, default));
            }

            var service = new BeyonceService(rig.Space, () => rig.Now) { AnomalyEntranceForSystem = anomalies.ResolveAsync };
            Start(configure: registry => registry.Register(service), sessionOpened: session =>
            {
                session.CharacterId = character.Id;
                session.Set("charid", new PyLong(character.Id));
                session.Set("solarsystemid", new PyInt(system));
                session.Set("solarsystemid2", new PyInt(system));
                session.Set("locationid", new PyInt(system));
                session.Set("shipid", new PyLong(ship.Ship.Id));
                rig.Space.EnterPilotForTest(session, character.Id, ship.Ship.Id, ship.Ship.TypeId, system);
            });

            var front = await Handshaken(await ConnectAsync());
            var open = Open();
            await front.SendAsync(open);
            _ = await front.ReceiveAsync();
            var transportKwargs = new PyDict([new KeyValuePair<PyValue, PyValue>(new PyStr("machoVersion"), new PyInt(1))]);
            var nested = Py.Tuple(new PyStr("CmdWarpToStuff"), Py.Tuple(new PyStr("item"), row["siteID"]), new PyDict([]));
            var bindArgs = Py.Tuple(Py.Tuple(new PyInt(system), new PyInt(6)), nested);
            await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(
                Packets.CallWithKwargs(open, 1, "beyonce", "MachoBindObject", bindArgs, transportKwargs))));

            var response = Assert.IsType<PyTuple>(Result(MarshalCodec.Decode(
                Assert.IsType<Send>(await front.ReceiveAsync()).Payload)));
            Assert.Same(PyNone.Instance, response.Items[1]);
            if (gate is not null)
            {
                var warp = Assert.Single(recorder.Commands, item => item.Command == SimCommands.WarpTo);
                var placedGate = Assert.Single(placed);
                Assert.Equal(system, placedGate.System);
                Assert.Equal(expectedPosition, placedGate.Position);
                Assert.Equal(SpaceContainers.AccelerationGateDeployableId(instance, gate.GateIndex), placedGate.Id);
                Assert.Equal(new[] { (double)placedGate.Id, 0d }, warp.Args);
            }
            else
            {
                var warp = Assert.Single(recorder.Commands, item => item.Command == SimCommands.WarpToPoint);
                Assert.Empty(placed);
                Assert.Equal(new[] { origin[0], origin[1], origin[2], 0d }, warp.Args);
            }
            await rig.Transaction(async (connection, transaction) =>
            {
                if (size is not null)
                    await store.CloseComplexAsync(connection, transaction, site, rig.Now);
                else
                    await store.CloseBattlefieldAsync(connection, transaction, site, 0, 0, rig.Now);
            });
            Assert.Empty(await anomalies.ClearedOpenSitesAsync(default));
            Assert.Empty(await anomalies.ReadAsync(0, default));
        }
        finally
        {
            await using var cleanup = rig.Source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [PgFact]
    public async Task Beyonce_moon_mining_point_warp_resolves_the_client_moon_id_through_the_registered_host_wire()
    {
        const long moonId = 40_491_234;
        const int systemId = 30_100_032;
        var simulation = DispatchProxy.Create<ISimulation, WarpCommandSimulation>();
        var recorder = (WarpCommandSimulation)(object)simulation;
        await using var rig = await AbyssalHostFlowTests.Rig.Create(simulation);
        var run = await rig.CreateRun(enter: false);
        var character = await rig.Characters.GetAsync(run.Data.CreatorCharacterId) ?? throw new InvalidOperationException();
        var shipId = character.ShipId ?? throw new InvalidOperationException();
        var mapSystem = (await rig.Sde.ReadAsync("mapSolarSystems", [systemId])).Single().Doc;
        await rig.Transaction(async (connection, transaction) =>
        {
            await rig.Characters.SetLocationAsync(connection, transaction, character.Id, systemId,
                mapSystem.GetProperty("constellationID").GetInt32(), mapSystem.GetProperty("regionID").GetInt32());
            await rig.Items.MoveAsync(connection, transaction, shipId, systemId, Eve.Ships.CharacterShips.InSpaceFlag);
        });
        var ship = await rig.Ships.LoadAsync(character.Id) ?? throw new InvalidOperationException();
        var point = MoonMiningPointCatalog.Resolve(moonId, systemId) ?? throw new InvalidOperationException();
        var service = new BeyonceService(rig.Space, () => rig.Now)
        {
            MoonMiningPointForSystem = async (requestedMoonId, requestedSystemId, token) =>
            {
                Assert.Equal(moonId, requestedMoonId);
                Assert.Equal(systemId, requestedSystemId);
                return await Eve.Host.CharacterServicesComposition.ResolveMoonMiningPointForSystemAsync(
                    rig.Sde, requestedMoonId, requestedSystemId, token);
            },
        };
        Start(
            configure: registry => registry.Register(service),
            sessionOpened: session =>
            {
                session.CharacterId = character.Id;
                session.Set("charid", new PyLong(character.Id));
                session.Set("solarsystemid", new PyInt(systemId));
                session.Set("solarsystemid2", new PyInt(systemId));
                session.Set("locationid", new PyInt(systemId));
                session.Set("shipid", new PyLong(ship.Ship.Id));
                rig.Space.EnterPilotForTest(session, character.Id, ship.Ship.Id, ship.Ship.TypeId, systemId);
            });

        var front = await Handshaken(await ConnectAsync());
        var open = Open();
        await front.SendAsync(open);
        _ = await front.ReceiveAsync();
        var transportKwargs = new PyDict([
            new KeyValuePair<PyValue, PyValue>(new PyStr("machoVersion"), new PyInt(1)),
        ]);
        var warpKwargs = new PyDict([
            new KeyValuePair<PyValue, PyValue>(new PyStr("minRange"), new PyInt(35_000)),
        ]);
        var nested = Py.Tuple(new PyStr("CmdWarpToStuff"), Py.Tuple(new PyStr("moonMiningPoint"), new PyLong(moonId)), warpKwargs);
        var bindArgs = Py.Tuple(Py.Tuple(new PyInt(systemId), new PyInt(6)), nested);
        await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(
            Packets.CallWithKwargs(open, 1, "beyonce", "MachoBindObject", bindArgs, transportKwargs))));

        var response = Assert.IsType<PyTuple>(Result(MarshalCodec.Decode(
            Assert.IsType<Send>(await front.ReceiveAsync()).Payload)));
        Assert.Same(PyNone.Instance, response.Items[1]);
        var command = Assert.Single(recorder.Commands, item => item.Command == SimCommands.WarpToPoint);
        Assert.Equal(new[] { point.X, point.Y, point.Z, 35_000d }, command.Args);
    }

    [Fact]
    public async Task Beyonce_refused_bind_returns_the_bound_pair_expected_by_the_client_moniker()
    {
        const long sessionSystemId = 31_000_006;
        const long requestedSystemId = 31_000_007;
        var service = new BeyonceService(null!, () => FixedNowMs);
        Start(
            configure: registry => registry.Register(service),
            sessionOpened: session => session.Set("solarsystemid", new PyLong(sessionSystemId)));

        var front = await Handshaken(await ConnectAsync());
        var open = Open();
        await front.SendAsync(open);
        _ = await front.ReceiveAsync();

        var kwargs = new PyDict([
            new KeyValuePair<PyValue, PyValue>(new PyStr("machoVersion"), new PyInt(1)),
        ]);
        var nested = Py.Tuple(new PyStr("CmdWarpToStuff"), Py.Tuple(), new PyDict([]));
        var bindArgs = Py.Tuple(Py.Tuple(new PyLong(requestedSystemId), new PyInt(6)), nested);
        await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(
            Packets.CallWithKwargs(open, 1, "beyonce", "MachoBindObject", bindArgs, kwargs))));

        var response = Assert.IsType<PyTuple>(Result(MarshalCodec.Decode(
            Assert.IsType<Send>(await front.ReceiveAsync()).Payload)));
        Assert.Equal(2, response.Items.Count);
        Assert.IsType<PySubStruct>(response.Items[0]);
        Assert.Same(PyNone.Instance, response.Items[1]);
    }

    private class WarpCommandSimulation : DispatchProxy
    {
        public List<(ulong SessionId, byte Command, double[] Args)> Commands { get; } = [];
        public List<(long ItemId, string Field, SimSlimValue Value)> SlimUpdates { get; } = [];

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(method);
            if (method.Name == nameof(ISimulation.SetSlimField) && args is [long item, string field, SimSlimValue value])
            {
                SlimUpdates.Add((item, field, value));
                return null;
            }
            if (method.Name == "CommandAsync" && args is [ulong sessionId, byte command, double[] values, CancellationToken])
            {
                Commands.Add((sessionId, command, values));
                return Task.FromResult(new CommandReply(true, 1, null));
            }
            if (method.Name == "BindAsync") return Task.FromResult(new CommandReply(true, 1, null));
            if (method.Name == "get_IsConnected") return true;
            if (method.Name.StartsWith("add_") || method.Name.StartsWith("remove_")) return null;
            if (method.ReturnType == typeof(void)) return null;
            if (method.ReturnType == typeof(Task)) return Task.CompletedTask;
            if (method.ReturnType == typeof(Task<string>)) return Task.FromResult<string?>(null);
            return method.ReturnType.IsValueType ? Activator.CreateInstance(method.ReturnType) : null;
        }
    }

    private class InertSimulation : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var returnType = targetMethod?.ReturnType ?? typeof(void);
            if (returnType == typeof(void)) return null;
            if (returnType == typeof(Task)) return Task.CompletedTask;
            if (returnType == typeof(Task<CommandReply>)) return Task.FromResult(new CommandReply(true, 1, null));
            return returnType.IsValueType ? Activator.CreateInstance(returnType) : null;
        }
    }

    private class MovementSimulation : DispatchProxy
    {
        public List<(ulong SessionId, byte Command, IReadOnlyList<double> Args)> Commands { get; } = [];

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name == nameof(ISimulation.QueueOneWayAsync) && args is [SimCommand command, CancellationToken token])
            {
                token.ThrowIfCancellationRequested();
                Commands.Add((command.SessionId, command.Code, command.Args));
                return Task.FromResult(true);
            }
            if (method?.Name == "BindAsync") return Task.FromResult(new CommandReply(true, 1, null));
            return method?.ReturnType == typeof(bool) ? true : null;
        }
    }

    [Fact]
    public async Task Beyonce_align_to_resolves_and_issues_the_client_bookmark_command_through_bound_host_wire()
    {
        const long characterId = 90_000_011;
        const long systemId = 31_000_005;
        const long bookmarkId = 41_000_001;
        const long targetItemId = 50_000_122;
        const long shipId = 80_000_011;
        long? resolvedBookmark = null;
        var simulation = DispatchProxy.Create<ISimulation, MovementSimulation>();
        var recorder = (MovementSimulation)(object)simulation;
        var space = new SpaceSessions(simulation, null!, null!, new StationCatalog([]),
            new SolarSystemCatalog([new SolarSystemInfo((int)systemId, "Test", 20_000_001, 10_000_001, 0.5)]), () => FixedNowMs);
        var service = new BeyonceService(space, () => FixedNowMs)
        {
            BookmarkTargetForCharacter = (call, requestedId, _) =>
            {
                Assert.Equal(characterId, call.Session.CharacterId);
                Assert.Equal("CmdAlignTo", call.Method);
                resolvedBookmark = requestedId;
                return Task.FromResult<BookmarkWarpTarget?>(new((int)systemId, targetItemId, null, null, null));
            },
        };
        Start(
            configure: registry => registry.Register(service),
            sessionOpened: session =>
            {
                session.CharacterId = characterId;
                session.Set("charid", new PyLong(characterId));
                session.Set("solarsystemid", new PyLong(systemId));
                session.Set("solarsystemid2", new PyLong(systemId));
                session.Set("locationid", new PyInt(systemId));
                space.EnterPilotForTest(session, characterId, shipId, 587, (int)systemId);
            });

        var front = await Handshaken(await ConnectAsync());
        var open = Open();
        await front.SendAsync(open);
        _ = await front.ReceiveAsync();

        var transportKwargs = new PyDict([
            new KeyValuePair<PyValue, PyValue>(new PyStr("machoVersion"), new PyInt(1)),
        ]);
        var alignKwargs = new PyDict([
            new KeyValuePair<PyValue, PyValue>(new PyStr("dstID"), PyNone.Instance),
            new KeyValuePair<PyValue, PyValue>(new PyStr("bookmarkID"), new PyLong(bookmarkId)),
        ]);
        var nested = Py.Tuple(new PyStr("CmdAlignTo"), Py.Tuple(), alignKwargs);
        var boundArgs = Py.Tuple(Py.Tuple(new PyLong(systemId), new PyInt(6)), nested);

        await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(
            Packets.CallWithKwargs(open, 1, "beyonce", "MachoBindObject", boundArgs, transportKwargs))));

        var response = Assert.IsType<PyTuple>(Result(MarshalCodec.Decode(
            Assert.IsType<Send>(await front.ReceiveAsync()).Payload)));
        Assert.Same(PyNone.Instance, response.Items[1]);
        Assert.Equal(bookmarkId, resolvedBookmark);
        var command = Assert.Single(recorder.Commands);
        Assert.Equal(SimCommands.AlignTo, command.Command);
        Assert.Equal((double)targetItemId, Assert.Single(command.Args));
    }

    [Fact]
    public async Task Audit_movement_bookmark_approach_dispatches_item_and_coordinate_bookmarks()
    {
        const int systemId = 31_000_005;
        const long characterId = 90_000_011;
        const long shipId = 80_000_011;
        const long targetId = 50_000_122;
        var simulation = DispatchProxy.Create<ISimulation, MovementSimulation>();
        var recorder = (MovementSimulation)(object)simulation;
        var space = new SpaceSessions(simulation, null!, null!, new StationCatalog([]),
            new SolarSystemCatalog([new SolarSystemInfo(systemId, "Test", 20_000_001, 10_000_001, 0.5)]), () => FixedNowMs);
        var service = new BeyonceService(space, () => FixedNowMs)
        {
            BookmarkTargetForCharacter = (call, id, _) =>
            {
                Assert.Equal(characterId, call.Session.CharacterId);
                Assert.Equal("CmdGotoBookmark", call.Method);
                return Task.FromResult<BookmarkWarpTarget?>(id switch
                {
                    1 => new(systemId, targetId, null, null, null),
                    2 => new(systemId, null, 100, 200, 300),
                    3 => new(systemId, targetId, 100, 200, 300),
                    _ => null,
                });
            },
        };
        Start(
            configure: registry => registry.Register(service),
            sessionOpened: session =>
            {
                session.CharacterId = characterId;
                session.Set("charid", new PyLong(characterId));
                session.Set("solarsystemid", new PyLong(systemId));
                session.Set("solarsystemid2", new PyLong(systemId));
                session.Set("locationid", new PyInt(systemId));
                space.EnterPilotForTest(session, characterId, shipId, 587, systemId);
            });

        var front = await Handshaken(await ConnectAsync());
        var open = Open();
        await front.SendAsync(open);
        _ = await front.ReceiveAsync();
        var kwargs = new PyDict([new(new PyStr("machoVersion"), new PyInt(1))]);
        for (var bookmarkId = 1; bookmarkId <= 3; bookmarkId++)
        {
            var nested = Py.Tuple(new PyStr("CmdGotoBookmark"), Py.Tuple(new PyLong(bookmarkId)), new PyDict([]));
            var args = Py.Tuple(Py.Tuple(new PyLong(systemId), new PyInt(6)), nested);
            await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(
                Packets.CallWithKwargs(open, bookmarkId, "beyonce", "MachoBindObject", args, kwargs))));
            var response = Assert.IsType<PyTuple>(Result(MarshalCodec.Decode(
                Assert.IsType<Send>(await front.ReceiveAsync()).Payload)));
            Assert.Same(PyNone.Instance, response.Items[1]);
        }

        Assert.Equal(3, recorder.Commands.Count);
        Assert.Equal(new double[] { targetId }, recorder.Commands[0].Args);
        Assert.Equal(new double[] { 100, 200, 300 }, recorder.Commands[1].Args);
        Assert.Equal(new double[] { targetId, 100, 200, 300 }, recorder.Commands[2].Args);
        Assert.All(recorder.Commands, command => Assert.Equal(SimCommands.ApproachBookmark, command.Command));
    }

    [Fact]
    public async Task Beyonce_warp_to_bookmark_without_a_space_pilot_returns_bound_pair_through_host_wire()
    {
        const long characterId = 90_000_012;
        const long systemId = 31_000_006;
        const long bookmarkId = 41_000_002;
        long? resolvedBookmark = null;
        var simulation = DispatchProxy.Create<ISimulation, InertSimulation>();
        var space = new SpaceSessions(simulation, null!, null!, new StationCatalog([]), new SolarSystemCatalog([]), () => FixedNowMs);
        var service = new BeyonceService(space, () => FixedNowMs)
        {
            BookmarkTargetForCharacter = (call, requestedId, _) =>
            {
                Assert.Equal(characterId, call.Session.CharacterId);
                Assert.Equal("CmdWarpToStuff", call.Method);
                resolvedBookmark = requestedId;
                return Task.FromResult<BookmarkWarpTarget?>(null);
            },
        };
        Start(
            configure: registry => registry.Register(service),
            sessionOpened: session =>
            {
                session.CharacterId = characterId;
                session.Set("solarsystemid", new PyLong(systemId));
                session.Set("solarsystemid2", new PyLong(systemId));
            });

        var front = await Handshaken(await ConnectAsync());
        var open = Open();
        await front.SendAsync(open);
        _ = await front.ReceiveAsync();

        var transportKwargs = new PyDict([
            new KeyValuePair<PyValue, PyValue>(new PyStr("machoVersion"), new PyInt(1)),
        ]);
        var warpKwargs = new PyDict([
            new KeyValuePair<PyValue, PyValue>(new PyStr("minRange"), new PyInt(0)),
        ]);
        var nested = Py.Tuple(
            new PyStr("CmdWarpToStuff"),
            Py.Tuple(new PyStr("bookmark"), new PyLong(bookmarkId)),
            warpKwargs);
        var boundArgs = Py.Tuple(Py.Tuple(new PyLong(systemId), new PyInt(6)), nested);

        await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(
            Packets.CallWithKwargs(open, 1, "beyonce", "MachoBindObject", boundArgs, transportKwargs))));

        var response = Assert.IsType<PyTuple>(Result(MarshalCodec.Decode(
            Assert.IsType<Send>(await front.ReceiveAsync()).Payload)));
        Assert.IsType<PySubStruct>(response.Items[0]);
        Assert.Same(PyNone.Instance, response.Items[1]);
        Assert.Null(resolvedBookmark);
    }

}
