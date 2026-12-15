using Eve.Characters;
using Eve.Corporations;
using Eve.Data;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Corporations;
using Eve.Skills;
using Eve.Wallet;
using Npgsql;
using Xunit;

namespace Eve.Host.Tests;

public sealed class CorporationAssetInventoryHostWireTests
{
    [PgFact]
    public async Task Corporation_asset_locations_read_persisted_items_through_registered_host()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")
            ?? throw new InvalidOperationException("EVE_PG_URL is required.");
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var corpSchema = $"cai_c_{suffix}";
        var characterSchema = $"cai_h_{suffix}";
        var walletSchema = $"cai_w_{suffix}";
        var skillSchema = $"cai_s_{suffix}";
        var itemSchema = $"cai_i_{suffix}";
        var safetySchema = $"cai_a_{suffix}";
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        try
        {
            await PgCharacterStore.MigrateAsync(source, characterSchema);
            await PgWalletStore.MigrateAsync(source, walletSchema);
            await PgSkillStore.MigrateAsync(source, skillSchema);
            await CorporationStore.MigrateAsync(source, corpSchema);
            await CorporationOfficeStore.MigrateAsync(source, corpSchema);
            await PgItemStore.MigrateAsync(source, itemSchema);
            await PersistenceStructureAssetSafetyReadModel.MigrateAsync(source, safetySchema);

            var characters = new PgCharacterStore(source, characterSchema);
            var wallets = new PgWalletStore(source, walletSchema);
            var skills = new PgSkillStore(source, skillSchema);
            var items = new PgItemStore(source, itemSchema);
            var offices = new CorporationOfficeStore(source, corpSchema);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var corporations = new CorporationStore(source, characters, wallets,
                new WalletTransactions(source, walletSchema), skills, () => now, corpSchema);
            long founder;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                founder = await characters.InsertAsync(connection, transaction, new NewCharacter(1,
                    $"Asset Pilot {Guid.NewGuid():N}", 0, 1, 1, 1, 11, 1376, 1000004, null,
                    60000001, 30000001, 20000001, 10000001, null, null));
                await skills.GrantAsync(connection, transaction, founder, [new CharacterSkill(3363, 1, 0)]);
                await wallets.OpenAsync(connection, transaction, founder, 5_000_000m, 10);
                await transaction.CommitAsync();
            }

            var corporation = await corporations.CreateAsync(founder,
                new NewCorporation("Asset Wire Corp", $"AW{suffix[..3]}", "", "", 0.05m),
                $"asset-wire:{founder}");
            const long stationId = 60000001;
            const long structureId = 1_990_400_001;
            const int solarSystemId = 30000142;
            const int otherSolarSystemId = 30000143;
            const int wrapTypeId = 60;
            var otherCorporationId = corporation.Id + 1;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await offices.RentAsync(connection, transaction, corporation.Id, stationId + 1000,
                    new CorporationOfficeStation(stationId, 1531, 1000004, 30000142, 0.8), 1000m, now);
                await offices.RentAsync(connection, transaction, corporation.Id, structureId + 1000,
                    new CorporationOfficeStation(structureId, 0, 0, solarSystemId, 0), 1000m, now);
                await transaction.CommitAsync();
            }
            long propertyItemId;
            long stationPropertyItemId;
            long officeItemId;
            long impoundedItemId;
            long deliveryItemId;
            long nestedOfficeItemId;
            long stationHangarContainerId;
            long stationHangarContentId;
            long structureItemId;
            long wrapId;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                propertyItemId = await items.CreateAsync(connection, transaction,
                    new NewItem(34, corporation.Id, stationId + 1, ItemFlags.CorpSAG3, 5,
                        CustomName: "corporate stack"));
                stationPropertyItemId = await items.CreateAsync(connection, transaction,
                    new NewItem(34, corporation.Id, stationId, ItemFlags.Hangar, 4));
                officeItemId = await items.CreateAsync(connection, transaction,
                    new NewItem(3293, corporation.Id, stationId + 1000, ItemFlags.CorpSAG3, Singleton: true,
                        CustomName: "office hangar"));
                impoundedItemId = await items.CreateAsync(connection, transaction,
                    new NewItem(34, corporation.Id, stationId, CorporationOfficeStore.ImpoundedFlag, 4,
                        CustomName: "impounded stack"));
                deliveryItemId = await items.CreateAsync(connection, transaction,
                    new NewItem(34, corporation.Id, stationId, 62, 2, CustomName: "corporate delivery"));
                stationHangarContainerId = await items.CreateAsync(connection, transaction,
                    new NewItem(3293, corporation.Id, stationId, ItemFlags.CorpSAG2, Singleton: true));
                stationHangarContentId = await items.CreateAsync(connection, transaction,
                    new NewItem(35, corporation.Id, stationHangarContainerId, ItemFlags.Cargo, 2));
                structureItemId = await items.CreateAsync(connection, transaction,
                    new NewItem(34, corporation.Id, structureId, ItemFlags.CorpSAG4, 2));
                nestedOfficeItemId = await items.CreateAsync(connection, transaction,
                    new NewItem(35, corporation.Id, officeItemId, ItemFlags.Cargo, 2));
                await items.CreateAsync(connection, transaction,
                    new NewItem(35, founder, officeItemId, ItemFlags.Cargo));
                wrapId = await items.CreateAsync(connection, transaction,
                    new NewItem(wrapTypeId, corporation.Id, 0, 0, Singleton: true, CustomName: "Stored wrap"));
                var foreignWrapId = await items.CreateAsync(connection, transaction,
                    new NewItem(wrapTypeId, otherCorporationId, 0, 0, Singleton: true));
                var ejectedWrapId = await items.CreateAsync(connection, transaction,
                    new NewItem(wrapTypeId, 0, solarSystemId, 0, Singleton: true));
                await using var seedWraps = new NpgsqlCommand($"""
                    INSERT INTO {safetySchema}.asset_safety_wraps
                        (wrap_id, scope, owner_id, corporation_id, source_structure_id, source_system_id,
                         source_type_id, source_name, system_name, wrap_name, created_at_ms, state)
                    VALUES ($1, 2, $2, $2, 1, $3, 1, '', '', 'Stored wrap', $4, 0),
                           ($5, 2, $6, $6, 1, $7, 1, '', '', 'Foreign wrap', $4, 0),
                           ($8, 2, $2, $2, 1, $3, 1, '', '', 'Ejected wrap', $4, 2)
                    """, connection, transaction)
                {
                    Parameters = { new() { Value = wrapId }, new() { Value = corporation.Id },
                        new() { Value = solarSystemId }, new() { Value = now }, new() { Value = foreignWrapId },
                        new() { Value = otherCorporationId }, new() { Value = otherSolarSystemId }, new() { Value = ejectedWrapId } },
                };
                await seedWraps.ExecuteNonQueryAsync();
                await transaction.CommitAsync();
            }

            var resolvedLocations = new HashSet<long>();
            static Task<System.Text.Json.Nodes.JsonObject> ReadTable(string _, CancellationToken __) =>
                Task.FromResult(new System.Text.Json.Nodes.JsonObject());
            static Task<Eve.Relations.Affiliation> Affiliation(long _, CancellationToken __) =>
                Task.FromResult(new Eve.Relations.Affiliation(null, null, null));
            var assetSafety = new PersistenceStructureAssetSafetyReadModel(
                source, items, new Eve.Ships.PgSpaceItemStore(source), new WalletTransactions(source, walletSchema),
                new Eve.Sde.SdeReader(source), ReadTable, Affiliation, () => now, itemSchema, corpSchema, safetySchema,
                new PersistenceStructureDirectoryReadModel(ReadTable, Affiliation), (_, _) => throw new InvalidOperationException());
            var service = (IService)new CorpMgrService(corporations, characters, items, offices: offices,
                resolveAssetLocation: id =>
                {
                    resolvedLocations.Add(id);
                    return id == stationId || id == stationId + 1 ? (solarSystemId, 1531) :
                        id == solarSystemId || id == otherSolarSystemId ? (id, null) : null;
                }, readAssetWraps: assetSafety.ReadStoredCorporationAssetWrapsAsync);
            var registry = new ServiceRegistry();
            registry.Register(service);
            Assert.Same(service, registry.Lookup("corpmgr"));

            var capture = new Capture();
            var session = new ClientSession(capture) { SessionId = 44, CharacterId = founder };
            await new CorporationLoginHook(corporations, characters)
                .OnCharacterEnteredAsync(session, founder, default);
            Assert.Equal(corporation.Id, session.GetInt("corpid"));
            Assert.Equal(new PyStr("carbon.common.script.net.machoNetPacket.SessionChangeNotification"),
                Assert.IsType<PyObject>(Assert.Single(capture.Packets)).Name);
            var dispatcher = new PacketDispatcher(registry, () => now);

            Assert.True(await dispatcher.DispatchAsync(
                ClientCallPacket("GetAssetInventory", new PyInt(corporation.Id), new PyStr("offices")), session));
            Assert.Collection(capture.Packets, _ => { }, _ => { });
            var officeLocations = Rowset(Result(capture.Packets[1]));
            Assert.Equal(new PyValue[]
            {
                Py.Tuple(new PyStr("locationID"), new PyInt(0x14)),
                Py.Tuple(new PyStr("solarsystemID"), new PyInt(0x14)),
                Py.Tuple(new PyStr("typeID"), new PyInt(0x03)),
            }, Descriptor.DescriptorColumns(Field(officeLocations, "header")));
            var officeLocationRows = Lines(officeLocations).Select(RowValues).ToArray();
            Assert.Equal(2, officeLocationRows.Length);
            Assert.Contains(officeLocationRows, row => Assert.IsType<PyLong>(row[0]).Value == structureId);
            var officeValues = Assert.Single(officeLocationRows,
                row => Assert.IsType<PyLong>(row[0]).Value == stationId);
            Assert.Equal(new PyValue[] { new PyLong(stationId), new PyLong(30000142), new PyInt(1531) }, officeValues);

            Assert.True(await dispatcher.DispatchAsync(
                ClientCallPacket("GetAssetInventory", new PyInt(corporation.Id), new PyStr("property")), session));
            Assert.Collection(capture.Packets, _ => { }, _ => { }, _ => { });
            Assert.Equal(new PyStr("carbon.common.script.net.machoNetPacket.CallRsp"),
                Assert.IsType<PyObject>(capture.Packets[2]).Name);
            var propertyLocations = Rowset(Result(capture.Packets[2]));
            Assert.Equal(new PyValue[]
            {
                Py.Tuple(new PyStr("locationID"), new PyInt(0x14)),
                Py.Tuple(new PyStr("solarsystemID"), new PyInt(0x14)),
                Py.Tuple(new PyStr("typeID"), new PyInt(0x03)),
            }, Descriptor.DescriptorColumns(Field(propertyLocations, "header")));
            var propertyRows = Lines(propertyLocations).Select(RowValues).ToArray();
            Assert.Equal(2, propertyRows.Length);
            Assert.Contains(propertyRows, row => Assert.IsType<PyLong>(row[0]).Value == stationId + 1);
            Assert.Contains(propertyRows, row => Assert.IsType<PyLong>(row[0]).Value == stationId);

            Assert.True(await dispatcher.DispatchAsync(
                ClientCallPacket("GetAssetInventory", new PyInt(corporation.Id), new PyStr("deliveries")), session));
            Assert.Collection(capture.Packets, _ => { }, _ => { }, _ => { }, _ => { });
            Assert.Equal(new PyStr("carbon.common.script.net.machoNetPacket.CallRsp"),
                Assert.IsType<PyObject>(capture.Packets[3]).Name);
            var deliveryLocations = Rowset(Result(capture.Packets[3]));
            Assert.Equal(new PyValue[]
            {
                Py.Tuple(new PyStr("locationID"), new PyInt(0x14)),
                Py.Tuple(new PyStr("solarsystemID"), new PyInt(0x14)),
                Py.Tuple(new PyStr("typeID"), new PyInt(0x03)),
                Py.Tuple(new PyStr("itemCount"), new PyInt(0x03)),
            }, Descriptor.DescriptorColumns(Field(deliveryLocations, "header")));
            var deliveryValues = RowValues(Assert.Single(Lines(deliveryLocations)));
            Assert.Equal(new PyValue[]
            {
                new PyLong(stationId), new PyLong(30000142), new PyInt(1531), new PyInt(1)
            }, deliveryValues);

            Assert.True(await dispatcher.DispatchAsync(
                ClientCallPacket("GetAssetInventoryForLocation", new PyInt(corporation.Id),
                    new PyLong(stationId + 1), new PyStr("property")), session));
            Assert.Equal(5, capture.Packets.Count);
            Assert.Equal(new PyStr("carbon.common.script.net.machoNetPacket.CallRsp"),
                Assert.IsType<PyObject>(capture.Packets[4]).Name);
            var propertyItems = Rowset(Result(capture.Packets[4]));
            Assert.Equal(new PyValue[]
            {
                Py.Tuple(new PyStr("itemID"), new PyInt(0x14)),
                Py.Tuple(new PyStr("typeID"), new PyInt(0x03)),
                Py.Tuple(new PyStr("ownerID"), new PyInt(0x03)),
                Py.Tuple(new PyStr("locationID"), new PyInt(0x14)),
                Py.Tuple(new PyStr("flagID"), new PyInt(0x02)),
                Py.Tuple(new PyStr("quantity"), new PyInt(0x03)),
                Py.Tuple(new PyStr("groupID"), new PyInt(0x03)),
                Py.Tuple(new PyStr("categoryID"), new PyInt(0x03)),
                Py.Tuple(new PyStr("customInfo"), new PyInt(0x81)),
                Py.Tuple(new PyStr("stacksize"), new PyInt(0x03)),
                Py.Tuple(new PyStr("singleton"), new PyInt(0x03)),
            }, Descriptor.DescriptorColumns(Field(propertyItems, "header")));
            var propertyItem = RowValues(Assert.Single(Lines(propertyItems)));
            Assert.Equal(new PyValue[]
            {
                new PyLong(propertyItemId), new PyInt(34), new PyInt(corporation.Id),
                new PyLong(stationId + 1), new PyInt(ItemFlags.CorpSAG3), new PyInt(5)
            }, propertyItem.Take(6));
            Assert.Equal(new PyWString("corporate stack"), propertyItem[8]);
            Assert.Equal(new PyInt(5), propertyItem[9]);
            Assert.Equal(new PyInt(0), propertyItem[10]);

            resolvedLocations.Clear();
            Assert.True(await dispatcher.DispatchAsync(
                ClientCallPacket("GetAssetInventoryForLocation", new PyInt(corporation.Id),
                    new PyLong(stationId), new PyStr("offices")), session));
            Assert.Equal(6, capture.Packets.Count);
            Assert.DoesNotContain(stationId + 1, resolvedLocations);
            var officeItems = Lines(Rowset(Result(capture.Packets[5]))).Select(RowValues)
                .OrderBy(row => Assert.IsType<PyLong>(row[0]).Value).ToArray();
            Assert.Equal(new[] { officeItemId, nestedOfficeItemId, stationHangarContainerId, stationHangarContentId }.Order(),
                officeItems.Select(row => Assert.IsType<PyLong>(row[0]).Value).Order());
            var officeItem = Assert.Single(officeItems, row => Assert.IsType<PyLong>(row[0]).Value == officeItemId);
            Assert.Equal(new PyLong(officeItemId), officeItem[0]);
            Assert.Equal(new PyLong(stationId + 1000), officeItem[3]);
            Assert.Equal(new PyWString("office hangar"), officeItem[8]);
            var nestedOfficeItem = Assert.Single(officeItems, row => Assert.IsType<PyLong>(row[0]).Value == nestedOfficeItemId);
            Assert.Equal(new PyLong(officeItemId), nestedOfficeItem[3]);
            var stationHangarContainer = Assert.Single(officeItems,
                row => Assert.IsType<PyLong>(row[0]).Value == stationHangarContainerId);
            Assert.Equal(new PyLong(stationId), stationHangarContainer[3]);
            var stationHangarContent = Assert.Single(officeItems,
                row => Assert.IsType<PyLong>(row[0]).Value == stationHangarContentId);
            Assert.Equal(new PyLong(stationHangarContainerId), stationHangarContent[3]);

            Assert.True(await dispatcher.DispatchAsync(
                ClientCallPacket("GetAssetInventoryForLocation", new PyInt(corporation.Id),
                    new PyLong(stationId), new PyStr("impounded")), session));
            Assert.Equal(7, capture.Packets.Count);
            var impoundedItems = Rowset(Result(capture.Packets[6]));
            var impoundedItem = RowValues(Assert.Single(Lines(impoundedItems)));
            Assert.Equal(new PyLong(impoundedItemId), impoundedItem[0]);
            Assert.Equal(new PyInt(CorporationOfficeStore.ImpoundedFlag), impoundedItem[4]);
            Assert.Equal(new PyWString("impounded stack"), impoundedItem[8]);

            Assert.True(await dispatcher.DispatchAsync(
                ClientCallPacket("GetAssetInventoryForLocation", new PyInt(corporation.Id),
                    new PyLong(stationId), new PyStr("property")), session));
            Assert.Equal(8, capture.Packets.Count);
            var stationPropertyItems = Lines(Rowset(Result(capture.Packets[7]))).Select(RowValues).ToArray();
            var stationProperty = Assert.Single(stationPropertyItems);
            Assert.Equal(new PyLong(stationPropertyItemId), stationProperty[0]);
            Assert.Equal(new PyInt(ItemFlags.Hangar), stationProperty[4]);

            Assert.True(await dispatcher.DispatchAsync(
                ClientCallPacket("GetAssetInventoryForLocation", new PyInt(corporation.Id),
                    new PyLong(stationId), new PyStr("deliveries")), session));
            Assert.Equal(9, capture.Packets.Count);
            var deliveryItems = Rowset(Result(capture.Packets[8]));
            var deliveryItem = RowValues(Assert.Single(Lines(deliveryItems)));
            Assert.Equal(new PyLong(deliveryItemId), deliveryItem[0]);
            Assert.Equal(new PyLong(stationId), deliveryItem[3]);
            Assert.Equal(new PyInt(62), deliveryItem[4]);
            Assert.Equal(new PyWString("corporate delivery"), deliveryItem[8]);

            Assert.Equal(propertyItemId, (await items.GetAsync(propertyItemId))!.Id);
            Assert.Equal(deliveryItemId, (await items.GetAsync(deliveryItemId))!.Id);
            Assert.Equal(9, capture.Packets.Count);

            Assert.True(await dispatcher.DispatchAsync(ClientCallPacket("SearchAssets",
                new PyStr("property"), new PyInt(0), new PyInt(0), new PyInt(34), new PyInt(5)), session));
            var matchingLocations = Rowset(Result(capture.Packets[9]));
            Assert.Equal(new PyValue[]
            {
                Py.Tuple(new PyStr("locationID"), new PyInt(0x14)),
            }, Descriptor.DescriptorColumns(Field(matchingLocations, "header")));
            Assert.Equal(new PyLong(stationId + 1), RowValues(Assert.Single(Lines(matchingLocations)))[0]);

            Assert.True(await dispatcher.DispatchAsync(ClientCallPacket("SearchAssets",
                new PyStr("property"), new PyInt(0), new PyInt(0), new PyInt(34), new PyInt(6)), session));
            var noMatches = Rowset(Result(capture.Packets[10]));
            Assert.Empty(Lines(noMatches));
            Assert.Equal(11, capture.Packets.Count);

            Assert.True(await dispatcher.DispatchAsync(ClientCallPacket("SearchAssets",
                new PyStr("assetwraps"), PyNone.Instance, PyNone.Instance, PyNone.Instance, PyNone.Instance), session));
            var safetyLocations = Rowset(Result(capture.Packets[^1]));
            Assert.Equal(new PyLong(solarSystemId), RowValues(Assert.Single(Lines(safetyLocations)))[0]);

            Assert.True(await dispatcher.DispatchAsync(ClientCallPacket("SearchAssets",
                new PyStr("assetwraps"), PyNone.Instance, PyNone.Instance, new PyInt(wrapTypeId), new PyInt(1)), session));
            var filteredSafety = Rowset(Result(capture.Packets[^1]));
            Assert.Equal(new PyLong(solarSystemId), RowValues(Assert.Single(Lines(filteredSafety)))[0]);

            Assert.True(await dispatcher.DispatchAsync(ClientCallPacket("GetAssetInventoryForLocation",
                new PyInt(corporation.Id), new PyLong(solarSystemId), new PyStr("assetwraps")), session));
            var safetyItem = RowValues(Assert.Single(Lines(Rowset(Result(capture.Packets[^1])))));
            Assert.Equal(new PyValue[]
            {
                new PyLong(wrapId), new PyInt(wrapTypeId), new PyInt(corporation.Id),
                new PyLong(solarSystemId), new PyInt(36), new PyInt(-1),
            }, safetyItem.Take(6));
            Assert.Equal(new PyWString("Stored wrap"), safetyItem[8]);
            Assert.Equal(new PyInt(1), safetyItem[9]);
            Assert.Equal(new PyInt(1), safetyItem[10]);

            var packetCount = capture.Packets.Count;
            Assert.True(await dispatcher.DispatchAsync(ClientCallPacket("GetAssetInventory",
                new PyInt(corporation.Id), new PyStr("impounded")), session));
            Assert.Equal(packetCount + 1, capture.Packets.Count);
            var impoundedLocations = Lines(Rowset(Result(capture.Packets[^1]))).Select(RowValues).ToArray();
            Assert.Equal(stationId, Assert.IsType<PyLong>(Assert.Single(impoundedLocations)[0]).Value);

            resolvedLocations.Clear();
            Assert.True(await dispatcher.DispatchAsync(ClientCallPacket("GetAssetInventoryForLocation",
                new PyInt(corporation.Id), new PyLong(structureId), new PyStr("offices")), session));
            Assert.Contains(structureId, resolvedLocations);
            var structureItems = Lines(Rowset(Result(capture.Packets[^1]))).Select(RowValues).ToArray();
            Assert.Equal(structureItemId, Assert.IsType<PyLong>(Assert.Single(structureItems)[0]).Value);
        }
        finally
        {
            foreach (var schema in new[] { corpSchema, characterSchema, walletSchema, skillSchema, itemSchema, safetySchema })
            {
                await using var command = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
                await command.ExecuteNonQueryAsync();
            }
        }
    }

    private sealed class Capture : IPacketSink
    {
        public List<PyValue> Packets { get; } = [];
        public void Send(PyValue packet) => Packets.Add(packet);
    }

    private static PyValue ClientCallPacket(string method, params PyValue[] arguments)
    {
        var source = new MachoAddress(AddressKind.Client, CallId: new PyInt(1), ClientId: new PyInt(1));
        var destination = new MachoAddress(AddressKind.Node, Service: "corpmgr",
            CallId: new PyInt(1), NodeId: new PyInt(MachoMessage.ProxyNodeId));
        var kwargs = new PyDict([new KeyValuePair<PyValue, PyValue>(new PyStr("machoVersion"), new PyInt(1))]);
        var body = new PyTuple([PyNone.Instance, new PyStr(method), new PyTuple(arguments), kwargs]);
        var payload = new PyTuple([new PyTuple([PyBool.True, new PySubStream(body)])]);
        return new PyObject(
            new PyStr("carbon.common.script.net.machoNetPacket.CallReq"),
            new PyTuple([
                new PyInt(MachoMessage.CallReq), source.Encode(), destination.Encode(),
                new PyInt(7), payload, new PyDict([]),
                PyNone.Instance, PyNone.Instance, PyNone.Instance, PyNone.Instance,
                PyNone.Instance, PyNone.Instance, PyNone.Instance, PyNone.Instance,
            ]));
    }

    private static PyValue Result(PyValue response)
    {
        var packet = Assert.IsType<PyTuple>(Assert.IsType<PyObject>(response).Args).Items;
        Assert.Equal(MachoMessage.CallRsp, Assert.IsType<PyInt>(packet[0]).Value);
        return Assert.IsType<PySubStream>(Assert.IsType<PyTuple>(packet[4]).Items[0]).Decoded!;
    }

    private static PyValue Rowset(PyValue cached)
    {
        var cachedResult = Assert.IsType<PyObject>(cached);
        Assert.Equal(new PyStr(ObjectCaching.ResultClass), cachedResult.Name);
        var rowset = Assert.IsType<PyObjectEx>(
            Assert.IsType<PySubStream>(Assert.IsType<PyTuple>(cachedResult.Args).Items[1]).Decoded!);
        var decoded = Assert.IsType<PyObjectEx>(MarshalCodec.Decode(MarshalCodec.Encode(rowset)));
        Assert.Equal(ObjectExKind.Ex2, decoded.Kind);
        var constructor = Assert.IsType<PyTuple>(decoded.Header).Items;
        Assert.Equal(new PyToken("carbon.common.script.sys.crowset.CRowset"), Assert.Single(Assert.IsType<PyTuple>(constructor[0]).Items));
        Assert.Equal(rowset.List.Count, decoded.List.Count);
        Assert.All(decoded.List, row => Assert.IsType<PyPackedRow>(row));
        return rowset;
    }

    private static IReadOnlyList<PyValue> Lines(PyValue rowset) =>
        Assert.IsType<PyObjectEx>(rowset).List;

    private static IReadOnlyList<PyValue> RowValues(PyValue row) =>
        Assert.IsType<PyPackedRow>(row).Values;

    private static PyValue Field(PyValue value, string name) =>
        Assert.IsType<PyDict>(Assert.IsType<PyTuple>(Assert.IsType<PyObjectEx>(value).Header).Items[1]).Entries
            .Single(entry => entry.Key == new PyStr(name)).Value;
}
