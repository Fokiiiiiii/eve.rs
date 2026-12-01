using System.Text;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;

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
    public async Task Asset_safety_client_rpcs_reach_the_real_host_and_persist_wire_visible_state()
    {
        await using var rig = await AssetSafetyPgRig.CreateAsync();
        const long characterId = 910002;
        const long corporationId = 980001;
        await rig.CreateCorporationAsync(corporationId, 910001, characterId, 910003);
        var structureId = rig.AddStructure(rig.SameSystemStation.SolarSystemId, "Asset safety wire source");
        var personalItemId = await rig.AddAssetAsync(characterId, structureId, 1);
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
        Start(
            configure: registry => registry.Register(new StructureAssetSafetyService(rig.Store, NotifyOwner)),
            sessionOpened: session =>
            {
                session.CharacterId = characterId;
                session.Set("corpid", new PyLong(corporationId));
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
        var destination = WireField(target, "itemID");
        Assert.Equal(rig.SameSystemStation.SolarSystemId, WireInteger(system));

        Assert.Same(PyNone.Instance, await Call(5, "MoveEjectTimeGM",
            new PyLong(personalWrapId), new PyInt(5)));
        var earlyDelivery = await SendCall(6, "MoveSafetyWrapToStructure",
            new PyTuple([new PyLong(personalWrapId), system]),
            Py.Dict(("destinationID", destination), ("machoVersion", new PyInt(1))));
        var earlyError = Encoding.ASCII.GetString(earlyDelivery.Payload.Span);
        Assert.Equal(15, ((PyInt)((PyTuple)((PyObject)MarshalCodec.Decode(earlyDelivery.Payload)).Args).Items[0]).Value);
        Assert.Contains("eveexceptions.UserError", earlyError);

        rig.Now += 10 * AssetSafetyPgRig.DayMs + 1;
        var delivered = await SendCall(7, "MoveSafetyWrapToStructure",
            new PyTuple([new PyLong(personalWrapId), system]),
            Py.Dict(("destinationID", destination), ("machoVersion", new PyInt(1))));
        Assert.Same(PyNone.Instance, Result(MarshalCodec.Decode(delivered.Payload)));
        var deliveredNotice = ReadNotification(Assert.IsType<Send>(await front.ReceiveAsync()));
        Assert.Equal("OnAssetSafetyDelivered", deliveredNotice.Name);
        Assert.Equal(characterId, Number(deliveredNotice.Args[0]));
        Assert.Equal(1, await rig.ItemLocationCountAsync(personalItemId, rig.SameSystemStation.Id, characterId));
        Assert.Equal(1, await rig.ItemLocationCountAsync(corporationItemId, corporationWrapId, corporationId));
    }
}
