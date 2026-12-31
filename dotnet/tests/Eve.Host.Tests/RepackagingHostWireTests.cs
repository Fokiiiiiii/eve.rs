using Eve.Characters;
using Eve.Data;
using Eve.Dogma;
using Eve.Fitting;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Sde;
using Eve.Services;
using Eve.Services.Inventory;
using Eve.Services.Ships;
using Eve.Ships;
using Eve.Skills;
using Eve.Universe;
using Npgsql;
using Xunit;

namespace Eve.Host.Tests;

public sealed class RepackagingHostWireTests
{
    [PgFact]
    public async Task Repackage_items_persist_and_notify_through_registered_host_for_client_call_shapes()
    {
        const long stationId = 60000001;
        const int shipTypeId = 587;
        const int stackTypeId = 34;
        const int moduleTypeId = 1447;
        const int cargoContainerTypeId = CharacterShips.CargoContainerTypeId;
        const int freightContainerTypeId = 24445;
        const int auditContainerTypeId = 17363;
        const int secureContainerTypeId = 3465;
        const int hpAttributeId = 9;
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")
            ?? throw new InvalidOperationException("EVE_PG_URL is required.");
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var characterSchema = $"rpk_h_{suffix}";
        var skillSchema = $"rpk_s_{suffix}";
        var itemSchema = $"rpk_i_{suffix}";
        var moduleSchema = $"rpk_m_{suffix}";
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        try
        {
            await PgCharacterStore.MigrateAsync(source, characterSchema);
            await PgSkillStore.MigrateAsync(source, skillSchema);
            await PgItemStore.MigrateAsync(source, itemSchema);
            await PgModuleStateStore.MigrateAsync(source, moduleSchema);
            var characters = new PgCharacterStore(source, characterSchema);
            var skills = new PgSkillStore(source, skillSchema);
            var items = new PgItemStore(source, itemSchema);
            var modules = new PgModuleStateStore(source, moduleSchema);
            var statics = new DogmaStatic([], [],
                [
                    new TypeDef(shipTypeId, 25, 6, new Dictionary<int, double>(), [], "Rifter"),
                    new TypeDef(stackTypeId, 18, 18, new Dictionary<int, double>(), [], "Mineral"),
                    new TypeDef(moduleTypeId, 40, 7, new Dictionary<int, double> { [hpAttributeId] = 40 }, [], "Module"),
                    new TypeDef(cargoContainerTypeId, 12, 2, new Dictionary<int, double>(), [], "Cargo Container"),
                    new TypeDef(freightContainerTypeId, 649, 2, new Dictionary<int, double>(), [], "Freight Container"),
                    new TypeDef(auditContainerTypeId, 448, 2, new Dictionary<int, double>(), [], "Audit Log Secure Container"),
                    new TypeDef(secureContainerTypeId, 340, 2, new Dictionary<int, double>(), [], "Secure Cargo Container"),
                ],
                categoryOfGroup: new Dictionary<int, int> { [25] = 6, [18] = 18, [40] = 7 },
                categoryNames: new Dictionary<int, string> { [6] = "Ship", [18] = "Material", [7] = "Module" });
            var ships = new CharacterShips(source, statics, characters, items, skills, modules);
            var station = new Station(stationId, 1531, "Test Station", 0, "", null, "", 0, 0,
                30000142, "", 0, "", 0, "", 0, 0, 0);
            var canTakeContainer = false;
            var inventory = new InvBrokerService(items, new ItemTypeCatalog(new SdeReader(source)),
                new StationCatalog([station]), ships, statics, () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                corporationHangarAccess: (_, _, _, _, operation, _) => ValueTask.FromResult(operation == CorporationHangarOperation.Take ||
                    (operation == CorporationHangarOperation.TakeContainer && canTakeContainer)));
            var service = (IService)new RepackagingService(inventory);
            var registry = new ServiceRegistry();
            registry.Register(service);
            Assert.Same(service, registry.Lookup("repackagingSvc"));

            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long characterId;
            long activeShip;
            long[] stackIds;
            long damagedModule;
            long cleanModule;
            var damagedCondition = new ModuleCondition(0.5, 0, 1, false);
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                characterId = await characters.InsertAsync(connection, transaction, new NewCharacter(1,
                    $"Repackaging Pilot {Guid.NewGuid():N}", 0, 1, 1, 1, 11, 1376, 0, null,
                    stationId, 30000142, 20000142, 10000001, null, null));
                activeShip = await items.CreateAsync(connection, transaction,
                    new NewItem(shipTypeId, characterId, stationId, ItemFlags.Hangar, 1, Singleton: true));
                await characters.SetShipAsync(connection, transaction, characterId, activeShip);
                stackIds =
                [
                    await items.CreateAsync(connection, transaction,
                        new NewItem(stackTypeId, characterId, stationId, ItemFlags.Hangar, 1,
                            Singleton: true, CustomName: "first packaged item")),
                    await items.CreateAsync(connection, transaction,
                        new NewItem(stackTypeId, characterId, stationId, ItemFlags.Hangar, 1,
                            Singleton: true, CustomName: "second packaged item")),
                    await items.CreateAsync(connection, transaction,
                        new NewItem(stackTypeId, characterId, stationId, ItemFlags.Hangar, 1,
                            Singleton: true, CustomName: "third packaged item")),
                ];
                damagedModule = await items.CreateAsync(connection, transaction,
                    new NewItem(moduleTypeId, characterId, stationId, ItemFlags.Hangar, 1, Singleton: true));
                cleanModule = await items.CreateAsync(connection, transaction,
                    new NewItem(moduleTypeId, characterId, stationId, ItemFlags.Hangar, 1, Singleton: true));
                await modules.SetModuleConditionsAsync(connection, transaction,
                    new Dictionary<long, ModuleCondition> { [damagedModule] = damagedCondition });
                await transaction.CommitAsync();
            }

            var capture = new Capture();
            var session = new ClientSession(capture) { SessionId = 71, CharacterId = characterId };
            session.Set("stationid", new PyInt(stationId));
            var dispatcher = new PacketDispatcher(registry, () => now);

            async Task Repackage(long itemId, bool includeDestroyable, string name, long locationId = stationId,
                bool unloadsContents = false)
            {
                var before = capture.Packets.Count;
                var request = new PyDict([new KeyValuePair<PyValue, PyValue>(new PyLong(locationId), Py.List(
                    Py.Tuple(new PyLong(itemId), new PyLong(locationId))))]);
                var extra = includeDestroyable
                    ? new[] { new KeyValuePair<PyValue, PyValue>(new PyStr("destroyable"), PyBool.True) }
                    : [];
                Assert.True(await dispatcher.DispatchAsync(ClientCallPacket(name, request, extra), session));
                var responseIndex = capture.Packets.FindIndex(before, packet =>
                    packet is PyObject { Name: PyStr packetName }
                    && packetName.Value == "carbon.common.script.net.machoNetPacket.CallRsp");
                Assert.True(responseIndex > before);
                var response = Assert.IsType<PyObject>(capture.Packets[responseIndex]);
                Assert.Equal(new PyStr("carbon.common.script.net.machoNetPacket.CallRsp"), response.Name);
                Assert.Equal(PyNone.Instance, Assert.IsType<PySubStream>(Assert.Single(
                    Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(response.Args).Items[4]).Items)).Decoded);
                var notifications = capture.Packets.Skip(before).Take(responseIndex - before)
                    .Select(NotificationName).OfType<string>().ToArray();
                if (unloadsContents)
                    Assert.Equal(["OnItemsChanged", "OnItemChange"], notifications);
                else
                    Assert.Equal(["OnItemChange"], notifications);
                Assert.False((await items.GetAsync(itemId))!.Singleton);
                Assert.Equal(1, (await items.GetAsync(itemId))!.Quantity);
            }

            await Repackage(stackIds[0], false, "itemsByStation");
            await Repackage(stackIds[1], true, "itemsByStation");
            await Repackage(stackIds[2], true, "newItemsByStation");

            async Task AssertDamagedRefusal(params long[] ids)
            {
                var before = capture.Packets.Count;
                var request = new PyDict([new KeyValuePair<PyValue, PyValue>(new PyLong(stationId),
                    new PyList([.. ids.Select(id => Py.Tuple(new PyLong(id), new PyLong(stationId)))]))]);
                Assert.True(await dispatcher.DispatchAsync(ClientCallPacket("itemsByStation", request, []), session));
                AssertUserError(capture.Packets[^1], "CantRepackageDamagedItem");
                var sent = capture.Packets.Skip(before).SkipLast(1).ToArray();
                if (ids.Length == 1)
                    Assert.Empty(sent);
                else
                    Assert.Equal("OnItemChange", NotificationName(Assert.Single(sent)));
                Assert.True((await items.GetAsync(damagedModule))!.Singleton);
                Assert.Equal(damagedCondition, (await modules.ModuleConditionsAsync([damagedModule]))[damagedModule]);
            }

            await AssertDamagedRefusal(damagedModule);
            await AssertDamagedRefusal(damagedModule, cleanModule);
            var packagedModule = (await items.GetAsync(cleanModule))!;
            Assert.False(packagedModule.Singleton);
            Assert.Equal(1, packagedModule.Quantity);

            foreach (var containerTypeId in new[] { cargoContainerTypeId, freightContainerTypeId })
            {
                long container;
                long containerContents;
                await using (var connection = await source.OpenConnectionAsync())
                await using (var transaction = await connection.BeginTransactionAsync())
                {
                    container = await items.CreateAsync(connection, transaction,
                        new NewItem(containerTypeId, characterId, stationId, ItemFlags.Hangar, 1, Singleton: true));
                    containerContents = await items.CreateAsync(connection, transaction,
                        new NewItem(stackTypeId, characterId, container, CharacterShips.ContainerFlag, 2));
                    await transaction.CommitAsync();
                }

                await Repackage(container, false, "itemsByStation", unloadsContents: true);
                var unloadedContents = (await items.GetAsync(containerContents))!;
                Assert.Equal(stationId, unloadedContents.LocationId);
                Assert.Equal(ItemFlags.Hangar, unloadedContents.Flag);
                Assert.Equal(characterId, unloadedContents.OwnerId);
                Assert.Equal(2, unloadedContents.Quantity);
                Assert.Empty(await items.InContainerAsync(container));
            }

            long auditContainer;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                auditContainer = await items.CreateAsync(connection, transaction,
                    new NewItem(auditContainerTypeId, characterId, stationId, ItemFlags.Hangar, 1, Singleton: true));
                await items.AppendSecureLogAsync(connection, transaction, auditContainer,
                    new(0, now, stationId, stationId, ItemFlags.Hangar, characterId, 1, 0, 0, true), CancellationToken.None);
                await transaction.CommitAsync();
            }

            var auditRequest = new PyDict([new KeyValuePair<PyValue, PyValue>(new PyLong(stationId),
                Py.List(Py.Tuple(new PyLong(auditContainer), new PyLong(stationId))))]);
            Assert.True(await dispatcher.DispatchAsync(ClientCallPacket("itemsByStation", auditRequest, []), session));
            Assert.True((await items.GetAsync(auditContainer))!.Singleton);
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                var log = await items.ReadSecureLogAsync(connection, transaction, auditContainer, null, null, false, CancellationToken.None);
                Assert.Contains(log, entry => entry.Action == 2 && !entry.Success);
            }

            long secureContainer;
            var revision = Guid.NewGuid();
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                secureContainer = await items.CreateAsync(connection, transaction,
                    new NewItem(secureContainerTypeId, characterId, stationId, ItemFlags.Hangar, 1, Singleton: true,
                        CustomName: "Named container"));
                await items.SetSecurePasswordAsync(connection, transaction, secureContainer, 1, new byte[48], revision,
                    audit: false, CancellationToken.None);
                await transaction.CommitAsync();
            }
            session.GrantSecureContainerAccess(secureContainer, 1, revision);

            await Repackage(secureContainer, false, "itemsByStation");
            Assert.Null((await items.GetAsync(secureContainer))!.CustomName);
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
                Assert.Null(await items.ReadSecurePasswordAsync(connection, transaction, secureContainer, 1, CancellationToken.None));

            const long corporation = 98_000_001;
            session.Set("corpid", new PyLong(corporation));
            long corporationContainer;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                corporationContainer = await items.CreateAsync(connection, transaction,
                    new NewItem(cargoContainerTypeId, corporation, stationId, ItemFlags.CorpSAG1, 1, Singleton: true));
                await transaction.CommitAsync();
            }
            var corporationRequest = new PyDict([new KeyValuePair<PyValue, PyValue>(new PyLong(stationId),
                Py.List(Py.Tuple(new PyLong(corporationContainer), new PyLong(stationId))))]);
            Assert.True(await dispatcher.DispatchAsync(ClientCallPacket("itemsByStation", corporationRequest, []), session));
            Assert.True((await items.GetAsync(corporationContainer))!.Singleton);

            canTakeContainer = true;
            await Repackage(corporationContainer, false, "itemsByStation");

            const long structureId = 1_990_400_001;
            long structureModule;
            long structureShip;
            long shipCargo;
            long[] upgradeBatch;
            long[] fittedRigs;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await characters.SetStructureAsync(connection, transaction, characterId, structureId);
                await items.MoveAsync(connection, transaction, activeShip,
                    structureId, ItemFlags.Hangar);
                structureModule = await items.CreateAsync(connection, transaction,
                    new NewItem(moduleTypeId, characterId, structureId, ItemFlags.Hangar, 1, Singleton: true));
                structureShip = await items.CreateAsync(connection, transaction,
                    new NewItem(shipTypeId, characterId, structureId, ItemFlags.Hangar, 1, Singleton: true));
                shipCargo = await items.CreateAsync(connection, transaction,
                    new NewItem(stackTypeId, characterId, structureShip, ItemFlags.Cargo, 1));
                upgradeBatch = [
                    await items.CreateAsync(connection, transaction,
                        new NewItem(moduleTypeId, characterId, structureId, ItemFlags.Hangar, 1, Singleton: true)),
                    await items.CreateAsync(connection, transaction,
                        new NewItem(shipTypeId, characterId, structureId, ItemFlags.Hangar, 1, Singleton: true)),
                    await items.CreateAsync(connection, transaction,
                        new NewItem(shipTypeId, characterId, structureId, ItemFlags.Hangar, 1, Singleton: true)),
                ];
                fittedRigs = new long[2];
                for (var i = 0; i < fittedRigs.Length; i++)
                {
                    fittedRigs[i] = await items.CreateAsync(connection, transaction,
                        new NewItem(moduleTypeId, characterId, upgradeBatch[i + 1],
                            Slots.FirstFlag(SlotFamily.Rig), 1, Singleton: true));
                }
                await transaction.CommitAsync();
            }

            session.Set("stationid", PyNone.Instance);
            session.Set("structureid", new PyLong(structureId));
            await Repackage(structureModule, false, "itemsByStation", structureId);
            await Repackage(structureShip, false, "itemsByStation", structureId, unloadsContents: true);
            var unloadedCargo = (await items.GetAsync(shipCargo))!;
            Assert.Equal(structureId, unloadedCargo.LocationId);
            Assert.Equal(ItemFlags.Hangar, unloadedCargo.Flag);

            var upgradeRequest = new PyDict([new KeyValuePair<PyValue, PyValue>(new PyLong(structureId),
                new PyList([.. upgradeBatch.Select(id => Py.Tuple(new PyLong(id), new PyLong(structureId)))]))]);
            var beforeConfirmation = capture.Packets.Count;
            Assert.True(await dispatcher.DispatchAsync(ClientCallPacket("itemsByStation", upgradeRequest, []), session));
            AssertUserError(Assert.Single(capture.Packets.Skip(beforeConfirmation)), "ConfirmRepackageSomethingWithUpgrades");
            foreach (var id in upgradeBatch)
                Assert.True((await items.GetAsync(id))!.Singleton);

            Assert.True(await dispatcher.DispatchAsync(ClientCallPacket("itemsByStation", upgradeRequest,
                [new(new PyStr("destroyable"), PyBool.True)]), session));
            Assert.Equal(MachoMessage.CallRsp, Assert.IsType<MachoPacket>(MachoPacket.Decode(capture.Packets[^1])).Type);
            foreach (var id in upgradeBatch)
                Assert.False((await items.GetAsync(id))!.Singleton);
            foreach (var id in fittedRigs)
                Assert.Null(await items.GetAsync(id));
        }
        finally
        {
            foreach (var schema in new[] { characterSchema, skillSchema, itemSchema, moduleSchema })
            {
                await using var command = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
                await command.ExecuteNonQueryAsync();
            }
        }
    }

    private static void AssertUserError(PyValue packet, string key)
    {
        var response = Assert.IsType<MachoPacket>(MachoPacket.Decode(packet));
        Assert.Equal(MachoMessage.ErrorResponse, response.Type);
        var envelope = Assert.IsType<PyTuple>(response.Payload);
        var wrapped = Assert.IsType<PyTuple>(envelope.Items[2]);
        var error = Assert.IsType<PyObjectEx>(Assert.IsType<PySubStream>(wrapped.Items[0]).Decoded);
        var header = Assert.IsType<PyTuple>(error.Header);
        Assert.Equal(new PyToken(MachoErrors.UserErrorClass), header.Items[0]);
        var args = Assert.IsType<PyTuple>(header.Items[1]);
        Assert.Equal(new PyStr(key), args.Items[0]);
        Assert.Empty(Assert.IsType<PyDict>(args.Items[1]).Entries);
    }

    private sealed class Capture : IPacketSink
    {
        public List<PyValue> Packets { get; } = [];
        public void Send(PyValue packet) => Packets.Add(packet);
    }

    private static PyValue ClientCallPacket(string method, PyValue argument,
        IReadOnlyList<KeyValuePair<PyValue, PyValue>> extraKwargs)
    {
        var source = new MachoAddress(AddressKind.Client, CallId: new PyInt(1), ClientId: new PyInt(1));
        var destination = new MachoAddress(AddressKind.Node, Service: "repackagingSvc",
            CallId: new PyInt(1), NodeId: new PyInt(MachoMessage.ProxyNodeId));
        var kwargs = new PyDict([new KeyValuePair<PyValue, PyValue>(new PyStr("machoVersion"), new PyInt(1)),
            .. extraKwargs]);
        var body = new PyTuple([PyNone.Instance, new PyStr("RepackageItems"), new PyTuple([argument]), kwargs]);
        var payload = new PyTuple([new PyTuple([PyBool.True, new PySubStream(body)])]);
        return new PyObject(new PyStr("carbon.common.script.net.machoNetPacket.CallReq"),
            new PyTuple([new PyInt(MachoMessage.CallReq), source.Encode(), destination.Encode(),
                new PyInt(7), payload, new PyDict([]), PyNone.Instance, PyNone.Instance, PyNone.Instance,
                PyNone.Instance, PyNone.Instance, PyNone.Instance, PyNone.Instance, PyNone.Instance]));
    }

    private static string? NotificationName(PyValue packet)
    {
        if (packet is not PyObject { Name: PyStr name, Args: PyTuple args } ||
            !name.Value.EndsWith("Notification", StringComparison.Ordinal)) return null;
        return MachoAddress.Decode(args.Items[2]).BroadcastId;
    }
}
