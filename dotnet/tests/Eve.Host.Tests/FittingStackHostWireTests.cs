using System.Text;
using Eve.Characters;
using Eve.Data;
using Eve.Dogma;
using Eve.Fitting;
using Eve.Host;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Inventory;
using Eve.Sde;
using Eve.Ships;
using Eve.Skills;
using Eve.Universe;
using Npgsql;

namespace Eve.Host.Tests;

public partial class HostServerTests
{
    [PgFact]
    public async Task Docked_container_and_bay_transfers_use_the_bound_inventory_and_publish_item_changes()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")
            ?? throw new InvalidOperationException("EVE_PG_URL is required.");
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        var sde = new SdeReader(source);
        Assert.NotNull(await sde.BuildAsync());
        var statics = await DogmaStatic.LoadAsync(sde);
        var stations = await StationCatalog.LoadAsync(sde);
        var station = stations.Get(60015249) ?? throw new InvalidOperationException("The pinned SDE station is missing.");
        const long corporation = 98_000_001;
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var office = new NpcCorporationOffice(60_010_001, 60_010_002, corporation, station.Id);
        var schemas = new[] { $"movewire_c_{suffix}", $"movewire_i_{suffix}", $"movewire_s_{suffix}", $"movewire_m_{suffix}" };
        try
        {
            await PgCharacterStore.MigrateAsync(source, schemas[0]);
            await PgItemStore.MigrateAsync(source, schemas[1]);
            await PgSkillStore.MigrateAsync(source, schemas[2]);
            await PgModuleStateStore.MigrateAsync(source, schemas[3]);
            var characters = new PgCharacterStore(source, schemas[0]);
            var items = new PgItemStore(source, schemas[1]);
            var skills = new PgSkillStore(source, schemas[2]);
            var modules = new PgModuleStateStore(source, schemas[3]);
            long pilot;
            long ship;
            long droneShip;
            long from;
            long other;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var tx = await connection.BeginTransactionAsync())
            {
                pilot = await characters.InsertAsync(connection, tx, new NewCharacter(
                    1, $"Inventory wire {suffix}", 1, 1, 1, 1, 1, 1, corporation, null, station.Id,
                    station.SolarSystemId, station.ConstellationId, station.RegionId, null, null));
                ship = await items.CreateAsync(connection, tx, new NewItem(23757, pilot, station.Id, ItemFlags.Hangar, 1, Singleton: true));
                droneShip = await items.CreateAsync(connection, tx, new NewItem(626, pilot, station.Id, ItemFlags.Hangar, 1, Singleton: true));
                from = await items.CreateAsync(connection, tx, new NewItem(3293, pilot, station.Id, ItemFlags.Hangar, 1, Singleton: true));
                other = await items.CreateAsync(connection, tx, new NewItem(3293, pilot, station.Id, ItemFlags.Hangar, 1, Singleton: true));
                await characters.SetShipAsync(connection, tx, pilot, ship);
                await tx.CommitAsync();
            }

            async Task<long> GiveAsync(int type, bool singleton, long quantity, long? location = null, int flag = CharacterShips.ContainerFlag)
            {
                await using var connection = await source.OpenConnectionAsync();
                await using var tx = await connection.BeginTransactionAsync();
                var id = await items.CreateAsync(connection, tx, new NewItem(
                    type, pilot, location ?? from, flag, quantity, Singleton: singleton));
                await tx.CommitAsync();
                return id;
            }

            var registry = new ServiceRegistry();
            registry.Register(new InvBrokerService(items, new ItemTypeCatalog(sde), stations,
                new CharacterShips(source, statics, characters, items, skills, modules), statics, () => FixedNowMs,
                corporationHangarAccess: (actor, corp, location, _, _, _) =>
                    ValueTask.FromResult(actor == pilot && corp == corporation && location == station.Id),
                readNpcCorporationOffice: (corp, location, _) => ValueTask.FromResult<NpcCorporationOffice?>(
                    corp == corporation && location == station.Id ? office : null)));
            var capture = new DockedMoveCapture();
            var session = new ClientSession(capture) { SessionId = 44, ClientId = 44, CharacterId = pilot };
            session.Set("charid", new PyInt(pilot));
            session.Set("corpid", new PyInt(corporation));
            session.Set("stationid", new PyInt(station.Id));
            session.Set("stationid2", new PyInt(station.Id));
            session.Set("shipid", new PyLong(ship));
            var dispatcher = new PacketDispatcher(registry, () => FixedNowMs);
            var open = Open();
            var callId = 0;
            async Task<MachoPacket> DispatchAsync(PyValue request)
            {
                capture.Packets.Clear();
                Assert.True(await dispatcher.DispatchAsync(MarshalCodec.Decode(MarshalCodec.Encode(request)), session));
                return Assert.IsType<MachoPacket>(MachoPacket.Decode(capture.Packets[^1]));
            }

            async Task<string> BindAsync(string method, long id)
            {
                var reply = await DispatchAsync(Packets.CallWithKwargs(
                    open, ++callId, "invbroker", method, Py.Tuple(new PyLong(id)), MachoVersion()));
                Assert.Equal(MachoMessage.CallRsp, reply.Type);
                var bound = Assert.IsType<PySubStruct>(Result(capture.Packets[^1]));
                var data = Assert.IsType<PyTuple>(Assert.IsType<PySubStream>(bound.Value).Decoded);
                return Assert.IsType<string>(Eve.Macho.JsSemantics.StringValue(data.Items[0]));
            }

            var hangar = await BindAsync("GetInventory", InvBrokerService.ContainerHangar);
            var cargo = await BindAsync("GetInventoryFromId", ship);
            var container = await BindAsync("GetInventoryFromId", other);
            var division = await BindAsync("GetInventoryFromId", office.OfficeId);
            var destinations = new[]
            {
                (Bound: hangar, Location: (long)station.Id, Owner: pilot, Flag: ItemFlags.Hangar),
                (Bound: cargo, Location: ship, Owner: pilot, Flag: CharacterShips.CargoFlag),
                (Bound: container, Location: other, Owner: pilot, Flag: CharacterShips.ContainerFlag),
                (Bound: division, Location: (long)station.Id, Owner: corporation, Flag: ItemFlags.CorpSAG3),
            };

            foreach (var (bound, location, owner, flag) in destinations)
            {
                foreach (var bulk in new[] { false, true })
                {
                    var singleton = await GiveAsync(2046, true, 1);
                    var stack = await GiveAsync(34, false, 7);
                    var kwargs = Py.Dict(("machoVersion", new PyInt(3396210)), ("flag",
                        flag == CharacterShips.ContainerFlag && !bulk ? PyNone.Instance : (PyValue)new PyInt(flag)));
                    if (bulk)
                    {
                        var reply = await DispatchAsync(Packets.BoundCall(open, ++callId, bound, "MultiAdd",
                            Py.Tuple(new PyList([new PyLong(singleton), new PyLong(stack)]), new PyLong(from)), kwargs));
                        Assert.Equal(MachoMessage.CallRsp, reply.Type);
                        Assert.Equal(PyBool.True, Result(capture.Packets[^1]));
                    }
                    else
                    {
                        foreach (var (id, quantity) in new[] { (singleton, 1), (stack, 7) })
                        {
                            var reply = await DispatchAsync(Packets.BoundCall(open, ++callId, bound, "Add",
                                Py.Tuple(new PyLong(id), new PyLong(from)),
                                new PyDict([.. kwargs.Entries, new(new PyStr("qty"), new PyInt(quantity))])));
                            Assert.Equal(MachoMessage.CallRsp, reply.Type);
                            Assert.Equal(InventoryWire.Id(id), Result(capture.Packets[^1]));
                        }
                    }

                    var movedSingleton = Assert.IsType<Item>(await items.GetAsync(singleton));
                    var movedStack = Assert.IsType<Item>(await items.GetAsync(stack));
                    Assert.Equal((location, owner, flag, 1L, true),
                        (movedSingleton.LocationId, movedSingleton.OwnerId, movedSingleton.Flag, movedSingleton.Quantity, movedSingleton.Singleton));
                    Assert.Equal((location, owner, flag, 7L, false),
                        (movedStack.LocationId, movedStack.OwnerId, movedStack.Flag, movedStack.Quantity, movedStack.Singleton));
                }
            }

            var remainder = await GiveAsync(34, false, 7);
            var partial = await DispatchAsync(Packets.BoundCall(open, ++callId, cargo, "Add",
                Py.Tuple(new PyLong(remainder), new PyLong(from)),
                Py.Dict(("machoVersion", new PyInt(3396210)), ("flag", new PyInt(CharacterShips.CargoFlag)), ("qty", new PyInt(3)))));
            Assert.Equal(MachoMessage.CallRsp, partial.Type);
            var remaining = Assert.IsType<Item>(await items.GetAsync(remainder));
            Assert.Equal((from, 4L), (remaining.LocationId, remaining.Quantity));
            var split = Assert.Single(await items.InLocationAsync(ship, pilot), item => item.TypeId == 34 && item.Quantity == 3);
            Assert.Equal(InventoryWire.Id(split.Id), Result(capture.Packets[^1]));

            var refusal = await DispatchAsync(Packets.BoundCall(open, ++callId, hangar, "Add",
                Py.Tuple(new PyLong(remainder), new PyLong(from)),
                Py.Dict(("machoVersion", new PyInt(3396210)), ("flag", new PyInt(ItemFlags.Hangar)), ("qty", new PyInt(5)))));
            Assert.Equal(MachoMessage.ErrorResponse, refusal.Type);
            Assert.Equal(remaining, await items.GetAsync(remainder));

            var droneCargo = await BindAsync("GetInventoryFromId", droneShip);
            foreach (var (bound, hull, bay, typeId) in new[]
            {
                (cargo, ship, CharacterShips.FighterBayFlag, 23055),
                (droneCargo, droneShip, CharacterShips.DroneBayFlag, 2454),
            })
            {
                var stack = await GiveAsync(typeId, false, 2, hull, bay);
                var reply = await DispatchAsync(Packets.BoundCall(open, ++callId, bound, "Add",
                    Py.Tuple(new PyLong(stack), new PyLong(hull)),
                    Py.Dict(("machoVersion", new PyInt(3396210)), ("flag", new PyInt(CharacterShips.CargoFlag)))));
                Assert.Equal(MachoMessage.CallRsp, reply.Type);
                Assert.Equal(InventoryWire.Id(stack), Result(capture.Packets[^1]));
                var moved = Assert.IsType<Item>(await items.GetAsync(stack));
                Assert.Equal((hull, CharacterShips.CargoFlag, 2L), (moved.LocationId, moved.Flag, moved.Quantity));

                var notice = Assert.IsType<MachoPacket>(MachoPacket.Decode(Assert.Single(capture.Packets.SkipLast(1))));
                Assert.Equal(MachoMessage.Notification, notice.Type);
                Assert.Equal("OnItemChange", notice.Dest.BroadcastId);
                var payload = Assert.IsType<PyTuple>(notice.Payload);
                var bytes = Assert.IsType<PyBuffer>(Assert.IsType<PyTuple>(payload.Items[0]).Items[1]);
                var body = Assert.IsType<PyTuple>(MarshalCodec.Decode(bytes.Value));
                var args = Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(body.Items[1]).Items[1]);
                var row = Assert.IsType<PyPackedRow>(args.Items[0]).Fields();
                Assert.Contains(row, cell => cell.Key == "flagID" && cell.Value == new PyInt(CharacterShips.CargoFlag));
                var change = Assert.Single(Assert.IsType<PyDict>(args.Items[1]).Entries);
                Assert.Equal(new PyInt(4), change.Key);
                Assert.Equal(new PyInt(bay), change.Value);
                Assert.IsType<PyNone>(args.Items[2]);
            }
        }
        finally
        {
            foreach (var schema in schemas)
            {
                await using var drop = source.CreateCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE");
                await drop.ExecuteNonQueryAsync();
            }
        }
    }

    private sealed class DockedMoveCapture : IPacketSink
    {
        public List<PyValue> Packets { get; } = [];

        public void Send(PyValue packet) => Packets.Add(packet);
    }

    [PgFact]
    public async Task Registered_invbroker_fits_one_module_from_a_stack_and_persists_the_remaining_unit()
    {
        const int shipTypeId = 601;
        const int moduleTypeId = 21857;
        const int mediumSlot = 19;
        var connectionString = Environment.GetEnvironmentVariable("EVE_PG_URL");
        Assert.False(string.IsNullOrWhiteSpace(connectionString));
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(connectionString!));
        var sde = new SdeReader(source);
        Assert.NotNull(await sde.BuildAsync());
        var statics = await DogmaStatic.LoadAsync(sde);
        var stations = await StationCatalog.LoadAsync(sde);
        var station = stations.Get(60015249) ?? throw new InvalidOperationException("The pinned SDE station is missing.");
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var schemas = new[] { $"fithost_c_{suffix}", $"fithost_i_{suffix}", $"fithost_s_{suffix}", $"fithost_m_{suffix}" };
        try
        {
            await PgCharacterStore.MigrateAsync(source, schemas[0]);
            await PgItemStore.MigrateAsync(source, schemas[1]);
            await PgSkillStore.MigrateAsync(source, schemas[2]);
            await PgModuleStateStore.MigrateAsync(source, schemas[3]);
            var characters = new PgCharacterStore(source, schemas[0]);
            var items = new PgItemStore(source, schemas[1]);
            var skills = new PgSkillStore(source, schemas[2]);
            var modules = new PgModuleStateStore(source, schemas[3]);
            long characterId;
            long shipId;
            long stackId;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                characterId = await characters.InsertAsync(connection, transaction, new NewCharacter(
                    1, $"Fitting wire {suffix}", 1, 1, 1, 1, 1, 1, 1_000_001, null,
                    station.Id, station.SolarSystemId, station.ConstellationId, station.RegionId, null, null));
                shipId = await items.CreateAsync(connection, transaction,
                    new NewItem(shipTypeId, characterId, station.Id, ItemFlags.Hangar, 1, Singleton: true));
                stackId = await items.CreateAsync(connection, transaction,
                    new NewItem(moduleTypeId, characterId, station.Id, ItemFlags.Hangar, 2, Singleton: false));
                await characters.SetShipAsync(connection, transaction, characterId, shipId);
                await skills.GrantAsync(connection, transaction, characterId,
                    [new CharacterSkill(3386, 1, 0), new CharacterSkill(24241, 1, 0),
                        new CharacterSkill(3436, 1, 0), new CharacterSkill(3425, 1, 0)]);
                await transaction.CommitAsync();
            }

            var ships = new CharacterShips(source, statics, characters, items, skills, modules);
            var service = new InvBrokerService(items, new ItemTypeCatalog(sde), stations, ships, statics, () => FixedNowMs);
            Start(configure: registry => registry.Register(service), strictRpc: true, sessionOpened: session =>
            {
                session.CharacterId = characterId;
                session.Set("charid", new PyInt(characterId));
                session.Set("stationid", new PyInt(station.Id));
                session.Set("stationid2", new PyInt(station.Id));
                session.Set("shipid", new PyInt(shipId));
            });

            var front = await Handshaken(await ConnectAsync());
            var open = Open();
            await front.SendAsync(open);
            _ = await front.ReceiveAsync();
            var machoVersion = new PyDict([new KeyValuePair<PyValue, PyValue>(new PyStr("machoVersion"), new PyInt(3396210))]);
            await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(Packets.CallWithKwargs(
                open, 1, "invbroker", "GetInventoryFromId", new PyTuple([new PyLong(shipId)]), machoVersion))));
            var bindReply = Assert.IsType<Send>(await front.ReceiveAsync());
            Assert.Equal(MachoMessage.CallRsp, Assert.IsType<MachoPacket>(MachoPacket.Decode(MarshalCodec.Decode(bindReply.Payload))).Type);
            var bound = Assert.IsType<PySubStruct>(Result(MarshalCodec.Decode(bindReply.Payload)));
            var boundData = Assert.IsType<PyTuple>(Assert.IsType<PySubStream>(bound.Value).Decoded);
            var objectId = Encoding.UTF8.GetString(Assert.IsType<PyBytes>(boundData.Items[0]).Value.Span);

            var itemsByType = new PyDict([
                new KeyValuePair<PyValue, PyValue>(new PyInt(moduleTypeId), new PyList([new PyLong(stackId)]))]);
            var keyVal = Py.KeyVal(("modulesByFlag", new PyDict([
                new KeyValuePair<PyValue, PyValue>(new PyInt(mediumSlot), new PyInt(moduleTypeId))])));
            var fitArgs = new PyTuple([
                new PyLong(shipId), new PyInt(shipTypeId), itemsByType, new PyLong(station.Id),
                keyVal, new PyDict([]), PyBool.True]);
            await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(Packets.BoundCall(
                open, 2, objectId, "FitFitting", fitArgs, machoVersion))));

            var notificationNames = new List<string>();
            for (var index = 0; index < 3; index++)
            {
                var notification = Assert.IsType<Send>(await front.ReceiveAsync());
                var packet = Assert.IsType<MachoPacket>(MachoPacket.Decode(MarshalCodec.Decode(notification.Payload)));
                Assert.Equal(MachoMessage.Notification, packet.Type);
                notificationNames.Add(packet.Dest.BroadcastId!);
            }
            Assert.Equal(["OnMultiEvent", "OnItemsChanged", "OnItemChange"], notificationNames);

            var fitReply = Assert.IsType<Send>(await front.ReceiveAsync());
            Assert.Equal(MachoMessage.CallRsp, Assert.IsType<MachoPacket>(MachoPacket.Decode(MarshalCodec.Decode(fitReply.Payload))).Type);
            Assert.Empty(Assert.IsType<PyList>(Result(MarshalCodec.Decode(fitReply.Payload))).Items);
            var remainder = (await items.GetAsync(stackId))!;
            Assert.Equal((station.Id, ItemFlags.Hangar, 1L, false),
                (remainder.LocationId, remainder.Flag, remainder.Quantity, remainder.Singleton));
            var fitted = Assert.Single(await items.InLocationAsync(shipId, characterId),
                item => item.TypeId == moduleTypeId && item.Flag == mediumSlot);
            Assert.NotEqual(stackId, fitted.Id);
            Assert.Equal((1L, true), (fitted.Quantity, fitted.Singleton));
            Assert.True((await modules.StatesAsync([fitted.Id]))[fitted.Id] >= ItemState.Online);

            await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(Packets.BoundCall(
                open, 3, objectId, "FitFitting", fitArgs, machoVersion))));
            var retryReply = Assert.IsType<Send>(await front.ReceiveAsync());
            Assert.Equal(MachoMessage.CallRsp, Assert.IsType<MachoPacket>(MachoPacket.Decode(MarshalCodec.Decode(retryReply.Payload))).Type);
            Assert.Empty(Assert.IsType<PyList>(Result(MarshalCodec.Decode(retryReply.Payload))).Items);
            Assert.Equal((station.Id, 1L), ((await items.GetAsync(stackId))!.LocationId, (await items.GetAsync(stackId))!.Quantity));
        }
        finally
        {
            foreach (var schema in schemas)
            {
                await using var drop = source.CreateCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE");
                await drop.ExecuteNonQueryAsync();
            }
        }
    }
}
