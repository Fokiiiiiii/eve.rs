using System.Text;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;
using Eve.Services.Inventory;

namespace Eve.Host.Tests;

public partial class HostServerTests
{
    [Fact]
    public void Asset_safety_recovery_charges_only_the_published_value_of_the_contents()
    {
        Eve.Inventory.Item[] items = [
            new(1, 34, 1, 99, 0, 1000, false, null),
            new(2, 35, 1, 99, 0, -1, true, null),
            new(3, 36, 1, 99, 0, 1000, false, null),
        ];
        var sales = new Dictionary<long, decimal> { [34] = 10m, [35] = 2m };
        Assert.Equal(50.01m, PersistenceStructureAssetSafetyReadModel.RecoveryFee(items, sales, sameSystem: true));
        Assert.Equal(1500.30m, PersistenceStructureAssetSafetyReadModel.RecoveryFee(items, sales, sameSystem: false));
    }

    [PgFact]
    public async Task Asset_safety_while_docked_leaves_the_active_ship_and_its_cargo_in_place()
    {
        await using var rig = await AssetSafetyPgRig.CreateAsync();
        const long characterId = 910002;
        var systemId = rig.SameSystemStation.SolarSystemId;
        var structureId = rig.AddStructure(systemId, "Asset safety source");
        var hangarItem = await rig.AddAssetAsync(characterId, structureId, 10);
        long shipId;
        long cargoId;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            shipId = await rig.Items.CreateAsync(connection, transaction,
                new Eve.Inventory.NewItem(587, characterId, structureId, Eve.Inventory.ItemFlags.Hangar, 1, Singleton: true));
            cargoId = await rig.Items.CreateAsync(connection, transaction,
                new Eve.Inventory.NewItem(rig.AssetTypeId, characterId, shipId, Eve.Inventory.ItemFlags.Cargo, 1));
            await transaction.CommitAsync();
        }

        var session = new ClientSession { CharacterId = characterId };
        session.Set("structureid", new PyLong(structureId));
        session.Set("shipid", new PyLong(shipId));
        var service = new StructureAssetSafetyService(rig.Store);
        var result = await service.CallAsync(new ServiceCall
        {
            Session = session,
            Method = "MovePersonalAssetsToSafety",
            Args = [new PyLong(systemId), new PyLong(structureId)],
        });

        Assert.Same(PyNone.Instance, result);
        var wrapId = await rig.WrapIdAsync(characterId, 1, structureId);
        Assert.Equal(1, await rig.ItemLocationCountAsync(hangarItem, wrapId, characterId));
        Assert.Equal(1, await rig.ItemLocationCountAsync(shipId, structureId, characterId));
        Assert.Equal(1, await rig.ItemLocationCountAsync(cargoId, shipId, characterId));
    }

    [PgFact]
    public async Task Asset_safety_client_rpcs_reach_the_real_host_and_persist_wire_visible_state()
    {
        await using var rig = await AssetSafetyPgRig.CreateAsync();
        const long characterId = 910002;
        const long corporationId = 980001;
        await rig.CreateCorporationAsync(corporationId, 910001, characterId, 910003);
        var structureId = rig.AddStructure(rig.SameSystemStation.SolarSystemId, "Asset safety wire source");
        var firstDestination = rig.AddStructure(rig.SameSystemStation.SolarSystemId, "Asset safety wire destination");
        var personalItemId = await rig.AddAssetAsync(characterId, structureId, 10);
        var secondPersonalItemId = await rig.AddAssetAsync(characterId, structureId, 20);
        var corporationItemId = await rig.AddAssetAsync(corporationId, structureId, 2);
        await rig.OpenWalletAsync(characterId, 1_000_000_000m);
        await rig.OpenWalletAsync(corporationId, 1_000_000_000m);

        var connected = new ConnectedSessions();
        void NotifyOwner(ClientSession actor, long ownerId, bool corporation, string name, IReadOnlyList<PyValue> arguments)
        {
            foreach (var recipient in connected.Snapshot())
            {
                if ((corporation ? recipient.GetInt("corpid") : recipient.CharacterId) != ownerId)
                    continue;
                var args = arguments.ToArray();
                if (ReferenceEquals(recipient, actor))
                    recipient.AfterResponse(() => recipient.SendNotification(name, "clientID", args));
                else
                    recipient.SendNotification(name, "clientID", args);
            }
        }
        var statics = new Eve.Dogma.DogmaStatic([], [], [], sde: rig.Sde);
        var ships = new Eve.Ships.CharacterShips(rig.Source, statics, new Eve.Characters.PgCharacterStore(rig.Source),
            rig.Items, new Eve.Skills.PgSkillStore(rig.Source), new Eve.Fitting.PgModuleStateStore(rig.Source));
        var inventory = new InvBrokerService(rig.Items, new Eve.Inventory.ItemTypeCatalog(rig.Sde), rig.Stations,
            ships, statics, () => rig.Now) { AssetSafety = rig.Store, AssetSafetySelectionPriceAsync = rig.Store.AssetSafetySelectionPriceAsync };
        Start(
            configure: registry =>
            {
                registry.Register(new StructureAssetSafetyService(rig.Store, NotifyOwner));
                registry.Register(inventory);
            },
            sessionOpened: session =>
            {
                session.CharacterId = characterId;
                session.Set("corpid", new PyLong(corporationId));
                session.Set("stationid", new PyLong(rig.SameSystemStation.Id));
                session.Set("accountRole", new PyLong(GameMasterRoles.Gml));
                connected.Add(session);
            });
        var front = await Handshaken(await ConnectAsync());
        var open = Open();
        await front.SendAsync(open);
        await front.ReceiveAsync();

        var transport = Py.Dict(("machoVersion", new PyInt(1)));
        async Task<Send> SendCall(long id, string method, PyValue args, PyValue kwargs)
        {
            await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(
                Packets.CallWithKwargs(open, id, "structureAssetSafety", method, args, kwargs))));
            return Assert.IsType<Send>(await front.ReceiveAsync());
        }
        async Task<PyValue> Call(long id, string method, params PyValue[] args)
        {
            var reply = await SendCall(id, method, new PyTuple(args), transport);
            return Result(MarshalCodec.Decode(reply.Payload))
                ?? throw new InvalidOperationException("The Host returned no RPC value.");
        }

        Assert.Same(PyNone.Instance, await Call(1, "MovePersonalAssetsToSafety",
            new PyLong(rig.SameSystemStation.SolarSystemId), new PyLong(structureId)));
        var personalCreated = ReadNotification(Assert.IsType<Send>(await front.ReceiveAsync()));
        Assert.Equal("OnAssetSafetyCreated", personalCreated.Name);
        Assert.Equal(characterId, Number(personalCreated.Args[0]));

        Assert.Same(PyNone.Instance, await Call(2, "MoveCorpAssetsToSafety",
            new PyLong(rig.SameSystemStation.SolarSystemId), new PyLong(structureId)));
        var corporationCreated = ReadNotification(Assert.IsType<Send>(await front.ReceiveAsync()));
        Assert.Equal("OnAssetSafetyCreated", corporationCreated.Name);
        Assert.Equal(corporationId, Number(corporationCreated.Args[0]));

        var personalWrapId = await rig.WrapIdAsync(characterId, 1, structureId);
        var corporationWrapId = await rig.WrapIdAsync(corporationId, 2, structureId);
        var names = Assert.IsType<PyDict>(await Call(3, "GetWrapNames",
            new PyList([new PyLong(personalWrapId), new PyLong(corporationWrapId)])));
        Assert.Equal(2, names.Entries.Count);

        foreach (var (method, wrapId, callId) in new[] {
            ("GetItemsInSafetyForCharacter", personalWrapId, 8), ("GetItemsInSafetyForCorp", corporationWrapId, 9) })
        {
            var row = Assert.Single(Assert.IsType<PyList>(await Call(callId, method)).Items);
            Assert.Equal(wrapId, WireInteger(WireField(row, "assetWrapID")));
            Assert.Equal(5, WireInteger(WireField(row, "daysUntilCanDeliver")));
            Assert.Equal(20, WireInteger(WireField(row, "daysUntilAutoMove")));
            Assert.Equal(rig.StructureTypeId, WireInteger(WireField(row, "structureTypeID")));
            var defaultStation = WireField(row, "defaultDestinationInfo");
            var station = rig.Stations.Get(WireInteger(WireField(defaultStation, "itemID")));
            Assert.NotNull(station);
            Assert.Equal(station.TypeId, WireInteger(WireField(defaultStation, "typeID")));
            Assert.Equal(station.SolarSystemId, WireInteger(WireField(defaultStation, "solarSystemID")));
        }

        var targets = Assert.IsType<PyList>(await Call(4, "GetStructuresICanDeliverTo",
            new PyInt(rig.SameSystemStation.SolarSystemId), new PyInt(rig.StructureTypeId)));
        var target = Assert.Single(targets.Items, row => WireInteger(WireField(row, "itemID")) == rig.SameSystemStation.Id);
        var system = WireField(target, "solarSystemID");
        var destination = new PyLong(firstDestination);
        Assert.Contains(targets.Items, row => WireInteger(WireField(row, "itemID")) == firstDestination);
        Assert.Equal(rig.SameSystemStation.SolarSystemId, WireInteger(system));

        Assert.Same(PyNone.Instance, await Call(5, "MoveEjectTimeGM",
            new PyLong(personalWrapId), new PyInt(5)));
        var earlyDelivery = await SendCall(6, "MoveSafetyWrapToStructure",
            new PyTuple([new PyLong(personalWrapId), system]),
            Py.Dict(("destinationID", destination), ("machoVersion", new PyInt(1))));
        var earlyError = Encoding.ASCII.GetString(earlyDelivery.Payload.Span);
        Assert.Equal(15, ((PyInt)((PyTuple)((PyObject)MarshalCodec.Decode(earlyDelivery.Payload)).Args).Items[0]).Value);
        Assert.Contains("eveexceptions.UserError", earlyError);
        Assert.Contains("That asset safety wrap is not ready for manual delivery yet.", earlyError);

        rig.Now += 10 * AssetSafetyPgRig.DayMs + 1;
        var delivered = await SendCall(7, "MoveSafetyWrapToStructure",
            new PyTuple([new PyLong(personalWrapId), system]),
            Py.Dict(("destinationID", destination), ("machoVersion", new PyInt(1))));
        Assert.Same(PyNone.Instance, Result(MarshalCodec.Decode(delivered.Payload)));
        var deliveredNotice = ReadNotification(Assert.IsType<Send>(await front.ReceiveAsync()));
        Assert.Equal("OnAssetSafetyDelivered", deliveredNotice.Name);
        Assert.Equal(characterId, Number(deliveredNotice.Args[0]));
        Assert.Equal(1_000_000_000m, (await rig.WalletStore.GetAsync(characterId))!.Isk);
        var deliveredWrap = Assert.IsType<Eve.Inventory.Item>(await rig.Items.GetAsync(personalWrapId));
        Assert.Equal(InvBrokerService.AssetSafetyWrapTypeId, deliveredWrap.TypeId);
        Assert.Equal(Eve.Inventory.ItemFlags.AssetSafety, deliveredWrap.Flag);
        Assert.Equal(firstDestination, deliveredWrap.LocationId);
        Assert.Equal(1, await rig.ItemLocationCountAsync(personalItemId, personalWrapId, characterId));

        rig.MarkStructureDestroyed(firstDestination);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Store.WrapDestroyedOwnerAsync(connection, transaction, firstDestination,
                rig.SameSystemStation.SolarSystemId, characterId, false, CancellationToken.None);
            await transaction.CommitAsync();
        }
        Assert.Equal(0, await rig.ItemLocationAsync(personalWrapId));
        await rig.Store.ProcessDueAutomaticDeliveriesAsync(CancellationToken.None);
        var finalStation = Assert.IsType<Eve.Universe.Station>(rig.Stations.Get(await rig.WrapDestinationAsync(personalWrapId)));
        Assert.Equal(finalStation.Id, await rig.ItemLocationAsync(personalWrapId));
        Assert.Equal(1, await rig.ItemLocationCountAsync(personalItemId, personalWrapId, characterId));
        Assert.Equal(1_000_000_000m, (await rig.WalletStore.GetAsync(characterId))!.Isk);
        Assert.Single(connected.Snapshot()).Set("stationid", new PyLong(finalStation.Id));
        var tax = finalStation.SolarSystemId == rig.SameSystemStation.SolarSystemId ? 0.005m : 0.15m;
        Assert.Equal(1, await rig.ItemLocationCountAsync(corporationItemId, corporationWrapId, corporationId));

        var deliveredNames = Assert.IsType<PyDict>(await Call(10, "GetWrapNames", new PyList([new PyLong(personalWrapId)])));
        Assert.Equal(Assert.Single(deliveredNames.Entries).Value,
            Assert.Single(names.Entries, entry => WireInteger(entry.Key) == personalWrapId).Value);

        async Task<string> BindInventory(long id, string method, long argument)
        {
            await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(Packets.CallWithKwargs(
                open, id, "invbroker", method, new PyTuple([new PyLong(argument)]), transport))));
            var packet = Assert.IsType<Send>(await front.ReceiveAsync());
            var bound = Assert.IsType<PySubStruct>(Result(MarshalCodec.Decode(packet.Payload)));
            var data = Assert.IsType<PyTuple>(Assert.IsType<PySubStream>(bound.Value).Decoded);
            return Encoding.UTF8.GetString(Assert.IsType<PyBytes>(data.Items[0]).Value.Span);
        }
        var notices = new List<string>();
        async Task<PyValue> BoundCall(long id, string objectId, string method, PyValue kwargs, params PyValue[] args)
        {
            await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(Packets.BoundCall(
                open, id, objectId, method, new PyTuple(args), kwargs))));
            while (true)
            {
                var packet = Assert.IsType<Send>(await front.ReceiveAsync());
                var value = MarshalCodec.Decode(packet.Payload);
                var message = Assert.IsType<Eve.Macho.MachoPacket>(Eve.Macho.MachoPacket.Decode(value));
                if (message.Type == Eve.Macho.MachoMessage.Notification)
                {
                    notices.Add(ReadNotification(packet).Name);
                    continue;
                }
                Assert.Equal(Eve.Macho.MachoMessage.CallRsp, message.Type);
                return Assert.IsAssignableFrom<PyValue>(Result(value));
            }
        }

        var wrapInventory = await BindInventory(11, "GetInventoryFromId", personalWrapId);
        var hangar = await BindInventory(12, "GetInventory", InvBrokerService.ContainerHangar);
        Assert.Single(Assert.IsType<PyList>(await BoundCall(13, hangar, "List", transport,
            new PyInt(Eve.Inventory.ItemFlags.AssetSafety))).Items);
        Assert.Equal(2, Assert.IsType<PyList>(await BoundCall(14, wrapInventory, "List", transport)).Items.Count);
        Assert.Equal(new PyReal((double)(100m * tax)), await BoundCall(15, wrapInventory, "GetPriceForItems", transport,
            new PyList([new PyLong(personalItemId)])));

        var partialArgs = Py.Dict(("machoVersion", new PyInt(1)), ("qty", new PyInt(4)), ("flag", new PyInt(4)));
        var split = WireInteger(await BoundCall(16, hangar, "Add", partialArgs,
            new PyLong(personalItemId), new PyLong(personalWrapId)));
        Assert.Equal(4, (await rig.Items.GetAsync(split))!.Quantity);
        Assert.Equal(6, (await rig.Items.GetAsync(personalItemId))!.Quantity);
        Assert.Equal(1, await rig.ItemLocationCountAsync(split, finalStation.Id, characterId));
        Assert.Equal(1_000_000_000m - 40m * tax, (await rig.WalletStore.GetAsync(characterId))!.Isk);
        Assert.NotNull(await rig.Items.GetAsync(personalWrapId));

        Assert.True(Assert.IsType<PyBool>(await BoundCall(17, hangar, "MultiAdd",
            Py.Dict(("machoVersion", new PyInt(1)), ("flag", new PyInt(4))),
            new PyList([new PyLong(personalItemId), new PyLong(secondPersonalItemId)]), new PyLong(personalWrapId))).Value);
        Assert.Null(await rig.Items.GetAsync(personalWrapId));
        Assert.Equal(1, await rig.ItemLocationCountAsync(personalItemId, finalStation.Id, characterId));
        Assert.Equal(1, await rig.ItemLocationCountAsync(secondPersonalItemId, finalStation.Id, characterId));
        Assert.Equal(1_000_000_000m - 300m * tax, (await rig.WalletStore.GetAsync(characterId))!.Isk);
        Assert.Contains("OnItemChange", notices);
    }
}
