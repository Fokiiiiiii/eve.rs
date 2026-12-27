using System.Reflection;
using Eve.Data;
using Eve.Dogma;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Planets;
using Eve.Services;
using Eve.Services.Inventory;
using Eve.Services.Planets;
using Eve.Scheduler;
using Eve.Ships;
using Eve.Skills;
using Eve.Space;
using Eve.Sde;
using Eve.Wallet;
using Npgsql;

namespace Eve.Host.Tests;

public partial class HostServerTests
{
    [PgFact]
    public async Task A_launch_remains_a_success_when_space_placement_fails_after_its_database_commit()
    {
        const long owner = 90_091;
        const long planetId = 40_486_618;
        const long commandPinId = 800_091;
        const int commodityTypeId = 2_268;
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var planetSchema = "plp_p" + suffix;
        var inventorySchema = "plp_i" + suffix;
        var skillsSchema = "plp_s" + suffix;
        var spaceSchema = "plp_x" + suffix;
        var schedulerSchema = "plp_j" + suffix;
        var walletSchema = "plp_w" + suffix;
        await PlanetStore.MigrateAsync(source, planetSchema);
        await PgItemStore.MigrateAsync(source, inventorySchema);
        await PgSkillStore.MigrateAsync(source, skillsSchema);
        await PgSpaceItemStore.MigrateAsync(source, spaceSchema);
        await DurableScheduler.MigrateAsync(source, schedulerSchema);
        await PgWalletStore.MigrateAsync(source, walletSchema);
        try
        {
            var catalog = await PlanetCatalogLoader.LoadAsync(source);
            var body = Assert.IsType<PlanetBody>(await PlanetCatalogLoader.PlanetAsync(source, planetId));
            var planets = new PlanetStore(source, planetSchema);
            var items = new PgItemStore(source, inventorySchema);
            var spaceItems = new PgSpaceItemStore(source, spaceSchema);
            var skills = new PgSkillStore(source, skillsSchema);
            var wallets = new WalletTransactions(source, walletSchema);
            var colony = new Colony(catalog, new DeterministicResourceField(), planetId, body.TypeId, body.Radius, owner)
            {
                CurrentSimTime = Py.FileTimeFromUnixMs(FixedNowMs),
            };
            colony.Pins[commandPinId] = new Pin
            {
                Id = commandPinId,
                TypeId = 2_524,
                Kind = PinKind.CommandCenter,
                OwnerId = owner,
                Contents = new Dictionary<int, long> { [commodityTypeId] = 5 },
            };
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await planets.SaveAsync(connection, transaction, owner, planetId, ColonyDocument.From(colony), FixedNowMs);
                await new PgWalletStore(source, walletSchema).OpenAsync(connection, transaction, owner, 1000m, 0);
                await transaction.CommitAsync();
            }

            var simulation = DispatchProxy.Create<ISimulation, PlanetLaunchPlacementProxy>();
            var placement = (PlanetLaunchPlacementProxy)(object)simulation;
            placement.FailFirstPlacements();
            var dogma = await DogmaStatic.LoadAsync(new SdeReader(source));
            var nowMs = FixedNowMs;
            var scheduler = new DurableScheduler(source, () => nowMs, schema: schedulerSchema);
            ClientSession? hostSession = null;
            var launchNotifications = 0;
            var planetNotificationAttempts = 0;
            PlanetMgrService CreateService(DurableScheduler target)
            {
                var created = new PlanetMgrService(source, planets, catalog, new DeterministicResourceField(), items, wallets, skills,
                    () => nowMs, (_, _) =>
                    {
                        if (Interlocked.Increment(ref planetNotificationAttempts) == 1)
                            throw new IOException("injected colony notification failure after commit");
                        return Task.CompletedTask;
                    },
                    _ =>
                    {
                        Interlocked.Increment(ref launchNotifications);
                        hostSession!.SendNotification("OnPILaunchesChange", "clientID");
                        return Task.CompletedTask;
                    }, inventorySchema, simulation, spaceItems, dogma);
                created.RegisterJobs(target);
                return created;
            }

            var service = CreateService(scheduler);
            Start(
                configure: registry => registry.Register(service),
                onProblem: (message, error) => _log.Add($"{message}: {error}"),
                sessionOpened: session =>
                {
                    session.Set("charid", new PyLong(owner));
                    hostSession = session;
                });
            var front = await Handshaken(await ConnectAsync());
            var open = Open();
            await front.SendAsync(open);
            _ = await front.ReceiveAsync();
            var kwargs = new PyDict([
                new KeyValuePair<PyValue, PyValue>(new PyStr("machoVersion"), new PyInt(1)),
            ]);
            await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(Packets.CallWithKwargs(
                open, 1, "planetMgr", "MachoBindObject", new PyTuple([new PyLong(planetId), PyNone.Instance]), kwargs))));
            var bindReply = Assert.IsType<Send>(await front.ReceiveAsync());
            var bound = Assert.IsType<PySubStruct>(Assert.IsType<PyTuple>(Result(MarshalCodec.Decode(bindReply.Payload))).Items[0]);
            var reference = Assert.IsType<PyTuple>(Assert.IsType<PySubStream>(bound.Value).Decoded);
            var objectId = Assert.IsType<string>(JsSemantics.StringValue(reference.Items[0]));
            var commodities = new PyDict([
                new KeyValuePair<PyValue, PyValue>(new PyInt(commodityTypeId), new PyLong(3)),
            ]);
            await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(Packets.BoundCall(
                open, 2, objectId, "UserLaunchCommodities", new PyTuple([new PyLong(commandPinId), commodities]), kwargs))));
            var launchReply = Assert.IsType<Send>(await front.ReceiveAsync());
            var responseType = Assert.IsType<MachoPacket>(MachoPacket.Decode(MarshalCodec.Decode(launchReply.Payload))).Type;
            var launches = await planets.LaunchesOfAsync(owner);
            var saved = Assert.IsType<ColonyDocument>(await planets.ReadAsync(owner, planetId));
            var failures = new List<string>();
            if (responseType != MachoMessage.CallRsp)
                failures.Add($"launch RPC returned Macho type {responseType}, expected success; recent host log: {string.Join(" | ", _log.TakeLast(3))}; wire: {System.Text.Encoding.Latin1.GetString(launchReply.Payload.Span)}");
            if (launches.Count != 1) failures.Add($"database has {launches.Count} committed launch rows, expected one");
            if (saved.Pins.Single().Contents.GetValueOrDefault(commodityTypeId) != 2) failures.Add("committed colony quantity was not decremented once");
            if (planetNotificationAttempts != 1) failures.Add("the post-commit colony notification was not attempted");
            if (launchNotifications != 0) failures.Add("launch notification ran before the launch can was placed");
            if (placement.PlacedWrecks.Count != 0) failures.Add("simulation accepted a can placement despite the injected failure");
            Assert.True(failures.Count == 0, string.Join("\n", failures));

            var launch = Assert.Single(launches);
            Assert.Equal(1, await scheduler.RunDueAsync());
            var pending = Assert.Single(await scheduler.ListAsync(state: "pending"));
            Assert.Equal(nowMs + 5_000, pending.RunAtMs);
            Assert.NotNull(await spaceItems.GetAsync(launch.ItemId));
            Assert.Empty(placement.PlacedWrecks);
            Assert.Equal(0, launchNotifications);

            await scheduler.DisposeAsync();
            nowMs += 5_000;
            await using var restartedScheduler = new DurableScheduler(source, () => nowMs, schema: schedulerSchema);
            var restarted = CreateService(restartedScheduler);
            Assert.Equal(1, await restartedScheduler.RunDueAsync());
            Assert.Single(placement.PlacedWrecks);
            Assert.Equal(1, launchNotifications);
            Assert.Empty(await restartedScheduler.ListAsync());
            var placementNotice = Assert.IsType<Send>(await front.ReceiveAsync());
            var notification = Assert.IsType<MachoPacket>(MachoPacket.Decode(MarshalCodec.Decode(placementNotice.Payload)));
            Assert.Equal(MachoMessage.Notification, notification.Type);
            Assert.Equal("OnPILaunchesChange", notification.Dest.BroadcastId);
            var savedSpaceItem = Assert.IsType<SpaceItem>(await spaceItems.GetAsync(launch.ItemId));
            Assert.Equal((launch.ExpiresTicks - 116_444_736_000_000_000L) / 10_000, savedSpaceItem.ExpiresAtMs);

            nowMs += PlanetRules.LaunchCooldown / TimeSpan.TicksPerMillisecond;
            await restarted.UserLaunchCommodities(new ServiceCall
            {
                Method = "UserLaunchCommodities", Session = hostSession!, BoundObjectParameters = new PyLong(planetId),
                Args = [new PyLong(commandPinId), new PyDict([new(new PyInt(commodityTypeId), new PyLong(1))])],
            });
            Assert.Equal(1, await restartedScheduler.RunDueAsync());
            var history = await planets.LaunchesOfAsync(owner);
            Assert.Equal(2, history.Count);
            Assert.NotEqual((history[0].X, history[0].Y, history[0].Z), (history[1].X, history[1].Y, history[1].Z));
            foreach (var row in history)
            {
                var target = Assert.IsType<PlanetLaunchWarpTarget>(
                    await restarted.ResolveLaunchWarpTargetAsync(owner, row.LaunchId, (int)body.SolarSystemId));
                double[] position = [row.X, row.Y, row.Z];
                Assert.Equal((row.X, row.Y, row.Z), (target.X, target.Y, target.Z));
                Assert.Equal(position, Assert.IsType<SpaceItem>(await spaceItems.GetAsync(row.ItemId)).Position);
                Assert.Equal(position, placement.PlacedWrecks.Single(w => w.WreckId == row.ItemId).Position);
            }

            nowMs += PlanetRules.LaunchCooldown / TimeSpan.TicksPerMillisecond;
            await restarted.UserLaunchCommodities(new ServiceCall
            {
                Method = "UserLaunchCommodities", Session = hostSession!, BoundObjectParameters = new PyLong(planetId),
                Args = [new PyLong(commandPinId), new PyDict([new(new PyInt(commodityTypeId), new PyLong(1))])],
            });
            var delayed = (await planets.LaunchesOfAsync(owner))[^1];
            nowMs += PlanetRules.LaunchLifetime / TimeSpan.TicksPerMillisecond;

            Assert.Equal(1, await restartedScheduler.RunDueAsync());
            Assert.DoesNotContain(placement.PlacedWrecks, wreck => wreck.WreckId == delayed.ItemId);
            Assert.Contains(await spaceItems.DueAsync(nowMs), item => item.ItemId == delayed.ItemId);
            Assert.Null(await restarted.ResolveLaunchWarpTargetAsync(owner, delayed.LaunchId, (int)body.SolarSystemId));
        }
        finally
        {
            foreach (var schema in new[] { planetSchema, inventorySchema, skillsSchema, spaceSchema, schedulerSchema, walletSchema })
            {
                await using var cleanup = source.CreateCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE");
                await cleanup.ExecuteNonQueryAsync();
            }
        }
    }

    [PgFact]
    public async Task Upgraded_colony_routes_extraction_to_a_launchpad_for_launch_and_customs_over_registered_wire()
    {
        const long owner = 90_091, planetId = 40_486_618;
        const int centerType = 2524, padType = 2544, ecuType = 2848, resource = 2268;
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        var prefix = "pir_" + Guid.NewGuid().ToString("N")[..10];
        var planetSchema = prefix + "_planet";
        var inventorySchema = prefix + "_inventory";
        var skillSchema = prefix + "_skills";
        var walletSchema = prefix + "_wallet";
        var spaceSchema = prefix + "_space";
        var schedulerSchema = prefix + "_jobs";
        try
        {
            await PlanetStore.MigrateAsync(source, planetSchema);
            await PgItemStore.MigrateAsync(source, inventorySchema);
            await PgSkillStore.MigrateAsync(source, skillSchema);
            await PgWalletStore.MigrateAsync(source, walletSchema);
            await PgSpaceItemStore.MigrateAsync(source, spaceSchema);
            await DurableScheduler.MigrateAsync(source, schedulerSchema);
            var planets = new PlanetStore(source, planetSchema);
            var items = new PgItemStore(source, inventorySchema);
            var skills = new PgSkillStore(source, skillSchema);
            var spaceItems = new PgSpaceItemStore(source, spaceSchema);
            var catalog = await PlanetCatalogLoader.LoadAsync(source);
            var body = Assert.IsType<PlanetBody>(await PlanetCatalogLoader.PlanetAsync(source, planetId));
            var dogma = await DogmaStatic.LoadAsync(new SdeReader(source));
            long shipId, centerId;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                shipId = await PlanetTestShips.CreateAtAsync(connection, transaction, items, source, owner, planetId);
                centerId = await items.CreateAsync(connection, transaction, new NewItem(centerType, owner, shipId, ItemFlags.Cargo, Singleton: true));
                await skills.GrantAsync(connection, transaction, owner, [new CharacterSkill(2505, 1, 250)]);
                await new PgWalletStore(source, walletSchema).OpenAsync(connection, transaction, owner, 10_000_000m, 0);
                await transaction.CommitAsync();
            }

            var now = FixedNowMs;
            await using var scheduler = new DurableScheduler(source, () => now, schema: schedulerSchema);
            var simulation = DispatchProxy.Create<ISimulation, PlanetLaunchPlacementProxy>();
            var sink = new BoundCallSink();
            var open = Open();
            var session = new ClientSession(sink) { SessionId = (long)open.SessionId, ClientId = (long)open.ClientId, CharacterId = owner };
            session.Set("charid", new PyLong(owner));
            session.Set("shipid", new PyLong(shipId));
            session.Set("solarsystemid", new PyInt(body.SolarSystemId));
            session.Set("solarsystemid2", new PyInt(body.SolarSystemId));
            var service = new PlanetMgrService(source, planets, catalog, new DeterministicResourceField(), items,
                new WalletTransactions(source, walletSchema), skills, () => now, (_, _) => Task.CompletedTask,
                _ => Task.CompletedTask, inventorySchema, simulation, spaceItems, dogma);
            service.RegisterJobs(scheduler);
            var registry = new ServiceRegistry();
            registry.Register(service);
            var dispatcher = new PacketDispatcher(registry, () => now);
            var callId = 0;
            async Task<PyValue> Dispatch(PyValue request)
            {
                sink.Sent.Clear();
                Assert.True(await dispatcher.DispatchAsync(MarshalCodec.Decode(MarshalCodec.Encode(request)), session));
                return MarshalCodec.Decode(MarshalCodec.Encode(sink.Sent[^1]));
            }

            async Task<string> Bind(string name, PyValue location)
            {
                var reply = await Dispatch(Packets.Call(open, ++callId, name, "MachoBindObject", location, PyNone.Instance));
                var bound = Assert.IsType<PySubStruct>(Assert.IsType<PyTuple>(Result(reply)).Items[0]);
                var reference = Assert.IsType<PyTuple>(Assert.IsType<PySubStream>(bound.Value).Decoded);
                return Assert.IsType<string>(JsSemantics.StringValue(reference.Items[0]));
            }

            var planet = await Bind("planetMgr", new PyLong(planetId));
            Task<PyValue> Call(string oid, string method, params PyValue[] args) =>
                Dispatch(Packets.BoundCall(open, ++callId, oid, method, new PyTuple(args), PyNone.Instance));
            Task<PyValue> Submit(params PyValue[] commands) => Call(planet, "UserUpdateNetwork", new PyList(commands));
            static PyTuple Command(int id, params PyValue[] args) => PyTuple.Of(new PyInt(id), new PyTuple(args));
            async Task<ColonyDocument> Saved() => Assert.IsType<ColonyDocument>(await planets.ReadAsync(owner, planetId));

            var center = new PyLong(centerId);
            var pad = PyTuple.Of(new PyInt(1), new PyInt(1));
            var ecu = PyTuple.Of(new PyInt(1), new PyInt(2));
            var placePad = Command(1, pad, new PyInt(padType), new PyReal(0.5), new PyReal(1.02));
            Assert.IsType<PyObject>(Result(await Submit(Command(1, center, new PyInt(centerType), new PyReal(0.5), new PyReal(1)))));
            var rejected = Assert.IsType<MachoPacket>(MachoPacket.Decode(await Submit(placePad)));
            Assert.Equal(MachoMessage.ErrorResponse, rejected.Type);
            var wrapped = Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(rejected.Payload).Items[2]);
            var error = Assert.IsType<PySubStream>(Assert.Single(wrapped.Items));
            Assert.Equal("CannotAddToColonyCPUUsageExceeded", new MachoError(MachoErrorType.WrappedException, error.Decoded!).UserErrorMessage);
            Assert.Equal(centerId, Assert.Single((await Saved()).Pins).Id);

            var snapshot = Assert.IsType<PyObject>(Result(await Submit(
                Command(9, center, new PyInt(1)),
                placePad,
                Command(1, ecu, new PyInt(ecuType), new PyReal(0.5), new PyReal(1.04)),
                Command(3, center, pad, new PyInt(0)),
                Command(3, ecu, pad, new PyInt(0)),
                Command(10, ecu, new PyInt(0), new PyReal(0.5), new PyReal(1.05)),
                Command(13, ecu, new PyInt(resource), new PyReal(0.05)),
                Command(6, PyTuple.Of(new PyInt(2), new PyInt(1)), PyList.Of(ecu, pad), new PyInt(resource), new PyInt(4)))));
            Assert.Equal(1, Number(PlanetLinkField(snapshot, "level")));
            var built = await Saved();
            Assert.Equal(1, built.Level);
            var extractor = Assert.Single(built.Pins, p => p.Kind == PinKind.Ecu);
            var padId = Assert.Single(built.Pins, p => p.Kind == PinKind.Launchpad).Id;
            Assert.Equal(0, Assert.Single(extractor.Heads).Id);
            Assert.Equal(resource, extractor.ProgramType);
            Assert.True(extractor.QtyPerCycle > 0 && extractor.CycleTime > 0);
            var route = Assert.Single(built.Routes);
            Assert.Equal(new[] { extractor.Id, padId }, route.Path);
            Assert.Equal((resource, 4L), (route.TypeId, route.Quantity));
            var wireRoute = Assert.Single(Assert.IsType<PyList>(PlanetLinkField(snapshot, "routes")).Items);
            Assert.Equal(route.Path, Assert.IsType<PyList>(PlanetLinkField(wireRoute, "path")).Items.Select(Number));

            // Run past the first cycle, then use only goods delivered by the route.
            now += extractor.CycleTime / TimeSpan.TicksPerMillisecond + 1;
            var oneUnit = new PyDict([new(new PyInt(resource), new PyLong(1))]);
            var path = PyList.Of(new PyLong(padId), center);
            Assert.IsType<PyTuple>(Result(await Call(planet, "UserTransferCommodities", path, oneUnit)));
            var launched = Assert.IsType<PyLong>(Result(await Call(planet, "UserLaunchCommodities", center, oneUnit)));
            var launch = Assert.Single(await planets.LaunchesOfAsync(owner));
            Assert.Equal(launch.LaunchTime, launched.Value);
            Assert.Equal(1, await scheduler.RunDueAsync());
            Assert.Equal(launch.ItemId, Assert.Single(((PlanetLaunchPlacementProxy)(object)simulation).PlacedWrecks).WreckId);
            Assert.NotNull(await spaceItems.GetAsync(launch.ItemId));
            var cargo = Assert.Single(await items.InContainerAsync(launch.ItemId));
            Assert.Equal((resource, 1L), (cargo.TypeId, cargo.Quantity));
            Assert.Empty((await Saved()).Pins.Single(p => p.Id == centerId).Contents);

            var office = Assert.IsType<Item>(await items.GetAsync(Customs.OfficeId(planetId)));
            registry.Register(new InvBrokerService(items, null!, null!, null!, dogma, () => now,
                new CustomsOfficeHostTests.CustomsOfficeTestSpace(office)) { Customs = service });
            var inventory = await Bind("invbroker", PyTuple.Of(new PyLong(office.Id)));
            var rate = new PyReal(Assert.IsType<double>(await service.TaxRateAsync(office.Id, owner, default)));
            async Task Transfer(PyDict imports, PyDict exports)
            {
                Assert.Equal(PyNone.Instance, Result(await Call(inventory, "ImportExportWithPlanet", new PyLong(padId), imports, exports, rate)));
                Assert.Contains(sink.Sent, packet => MachoPacket.Decode(packet)?.Dest.BroadcastId == "OnRefreshPins");
            }

            await Transfer(new PyDict([]), oneUnit);
            var stock = Assert.Single(await items.InContainerAsync(office.Id));
            Assert.Equal((owner, resource, 1L), (stock.OwnerId, stock.TypeId, stock.Quantity));
            Assert.Equal(2, (await Saved()).Pins.Single(p => p.Id == padId).Contents[resource]);
            await Transfer(new PyDict([new(new PyLong(stock.Id), new PyLong(1))]), new PyDict([]));
            Assert.Empty(await items.InContainerAsync(office.Id));
            Assert.Equal(3, (await Saved()).Pins.Single(p => p.Id == padId).Contents[resource]);
        }
        finally
        {
            foreach (var schema in new[] { planetSchema, inventorySchema, skillSchema, walletSchema, spaceSchema, schedulerSchema })
            {
                await using var cleanup = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
                await cleanup.ExecuteNonQueryAsync();
            }
        }
    }

    public class PlanetLaunchPlacementProxy : DispatchProxy
    {
        private int _failNextPlacement;
        private int _failNextOfficePlacement;

        public void FailFirstPlacements()
        {
            _failNextPlacement = 1;
            _failNextOfficePlacement = 1;
        }

        public List<SimPlaceWreck> PlacedWrecks { get; } = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(ISimulation.PlaceWreck))
            {
                if (Interlocked.Exchange(ref _failNextPlacement, 0) == 1)
                    throw new IOException("injected space placement failure");
                PlacedWrecks.Add((SimPlaceWreck)args![0]!);
                return null;
            }
            if (targetMethod?.Name == nameof(ISimulation.PlaceStructure)
                && Interlocked.Exchange(ref _failNextOfficePlacement, 0) == 1)
                throw new IOException("injected customs office placement failure");
            if (targetMethod?.ReturnType == typeof(Task)) return Task.CompletedTask;
            if (targetMethod?.ReturnType == typeof(ValueTask)) return ValueTask.CompletedTask;
            if (targetMethod?.ReturnType == typeof(void)) return null;
            return targetMethod?.ReturnType?.IsValueType == true ? Activator.CreateInstance(targetMethod.ReturnType) : null;
        }
    }
}
