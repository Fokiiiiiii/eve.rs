using Eve.Marshal;
using Eve.Macho;
using Eve.Services;
using Npgsql;

namespace Eve.Host.Tests;

public partial class HostServerTests
{
    [PgFact]
    public async Task Repair_service_binds_quotes_and_commits_station_repairs_over_host_wire()
    {
        await using var source = NpgsqlDataSource.Create(Eve.Data.PgConnection.ToConnectionString(
            Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var itemTable = $"rhi_{suffix}";
        var walletTable = $"rhw_{suffix}";
        var moduleTable = $"rhm_{suffix}";
        var marketTable = $"rhk_{suffix}";
        await Eve.Inventory.PgItemStore.MigrateAsync(source, itemTable);
        await Eve.Wallet.PgWalletStore.MigrateAsync(source, walletTable);
        await Eve.Fitting.PgModuleStateStore.MigrateAsync(source, moduleTable);
        await Eve.Market.MarketStore.MigrateAsync(source, marketTable);

        var sde = new Eve.Sde.SdeReader(source);
        var statics = await Eve.Dogma.DogmaStatic.LoadAsync(sde);
        var stations = new Eve.Universe.StationCatalog([
            new Eve.Universe.Station(60_000_011, 1531, "Repair Station", 1_000_002, "Owner", null, "", 0, 0, 30_000_142, "Jita", 20_000_020, "Kimotoro", 10_000_002, "The Forge", 0.9, 0.05, 4),
        ]);
        var items = new Eve.Inventory.PgItemStore(source, itemTable);
        var modules = new Eve.Fitting.PgModuleStateStore(source, moduleTable);
        var wallets = new Eve.Wallet.PgWalletStore(source, walletTable);
        var prices = new Eve.Market.AdjustedPriceStore(source, marketTable);
        var now = FixedNowMs;
        await prices.ReplaceAsync([
            new Eve.Market.AdjustedPriceRow(587, 1000.18, null),
            new Eve.Market.AdjustedPriceRow(1447, 2000, null),
        ], now);
        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await wallets.OpenAsync(connection, transaction, 9411, 1000m, 0);
            var ship = await items.CreateAsync(connection, transaction,
                new Eve.Inventory.NewItem(587, 9411, 60_000_011, Eve.Inventory.ItemFlags.Hangar, 1, Singleton: true));
            var module = await items.CreateAsync(connection, transaction,
                new Eve.Inventory.NewItem(1447, 9411, ship, Eve.Inventory.ItemFlags.MedSlot0, 1, Singleton: true));
            var shieldOnly = await items.CreateAsync(connection, transaction,
                new Eve.Inventory.NewItem(587, 9411, 60_000_011, Eve.Inventory.ItemFlags.Hangar, 1, Singleton: true));
            await items.CreateAsync(connection, transaction,
                new Eve.Inventory.NewItem(1447, 9411, ship, Eve.Inventory.ItemFlags.MedSlot0 + 1, 1, Singleton: true));
            var healthy = await items.CreateAsync(connection, transaction,
                new Eve.Inventory.NewItem(1447, 9411, 60_000_011, Eve.Inventory.ItemFlags.Hangar, 1, Singleton: true));
            var foreign = await items.CreateAsync(connection, transaction,
                new Eve.Inventory.NewItem(587, 9412, 60_000_011, Eve.Inventory.ItemFlags.Hangar, 1, Singleton: true));
            var away = await items.CreateAsync(connection, transaction,
                new Eve.Inventory.NewItem(587, 9411, 60_000_012, Eve.Inventory.ItemFlags.Hangar, 1, Singleton: true));
            var damage = new Eve.Fitting.ShipCondition(0.5, 1.0, 0.5, 0.2, false);
            await modules.SetShipConditionAsync(connection, transaction, ship, damage);
            await modules.SetShipConditionAsync(connection, transaction, shieldOnly, Eve.Fitting.ShipCondition.Full with { ShieldCharge = 0 });
            await modules.SetShipConditionAsync(connection, transaction, foreign, damage);
            await modules.SetShipConditionAsync(connection, transaction, away, damage);
            await modules.SetModuleConditionsAsync(connection, transaction, new Dictionary<long, Eve.Fitting.ModuleCondition>
            {
                [module] = new(0.5, 0, 1, false),
            });
            await transaction.CommitAsync();

            var service = new Eve.Services.Station.RepairService(
                source, items, new Eve.Inventory.ItemTypeCatalog(sde), stations, statics, modules,
                new Eve.Market.AdjustedPriceCache(prices, esi: null, () => now),
                new Eve.Wallet.WalletTransactions(source, walletTable), wallets, () => now);
            Start(
                configure: registry => registry.Register(service),
                sessionOpened: session =>
                {
                    session.CharacterId = 9411;
                    session.Set("stationid", new PyInt(60_000_011));
                });
            var front = await Handshaken(await ConnectAsync());
            var open = Open();
            await front.SendAsync(open);
            _ = await front.ReceiveAsync();

            async Task<PyValue> Receive()
                => MarshalCodec.Decode(Assert.IsType<Send>(await front.ReceiveAsync()).Payload);
            async Task<PyValue> Call(PyValue request)
            {
                await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(request)));
                var response = await Receive();
                Assert.Equal(MachoMessage.CallRsp, Assert.IsType<MachoPacket>(MachoPacket.Decode(response)).Type);
                return Assert.IsAssignableFrom<PyValue>(Result(response));
            }

            var parameters = Py.Tuple(new PyInt(60_000_011), new PyInt(60_000_011), new PyInt(15));
            var version = Py.Dict(("machoVersion", new PyInt(1)));
            var node = await Call(Packets.CallWithKwargs(open, 1, "repairSvc", "MachoResolveObject", Py.Tuple(parameters), version));
            Assert.Equal(new PyInt(MachoMessage.ProxyNodeId), node);

            var selection = new PyList([new PyLong(ship), new PyLong(shieldOnly), new PyLong(healthy), new PyLong(foreign), new PyLong(away)]);
            var firstCall = Py.Tuple(new PyStr("GetRepairQuotes"), Py.Tuple(selection), new PyDict([]));
            var bindResult = Assert.IsType<PyTuple>(await Call(Packets.CallWithKwargs(
                open, 2, "repairSvc", "MachoBindObject", Py.Tuple(parameters, firstCall), version)));
            Assert.Equal(2, bindResult.Items.Count);
            var bound = Assert.IsType<PySubStruct>(bindResult.Items[0]);
            var reference = Assert.IsType<PyTuple>(Assert.IsType<PySubStream>(bound.Value).Decoded);
            var objectId = Assert.IsType<string>(JsSemantics.StringValue(reference.Items[0]));
            Assert.StartsWith($"N={MachoMessage.ProxyNodeId}:", objectId);
            Assert.Equal(new PyLong(Py.FileTimeFromUnixMs(now)), reference.Items[1]);

            static long Id(PyValue value) => value switch
            {
                PyInt number => number.Value,
                PyLong number => number.Value,
                _ => throw new InvalidOperationException("Expected a numeric item ID."),
            };
            static PyValue Field(PyValue row, string key)
            {
                var quote = Assert.IsType<PyObject>(row);
                Assert.Equal("util.KeyVal", JsSemantics.PlainText(quote.Name));
                return Assert.Single(Assert.IsType<PyDict>(quote.Args).Entries, entry => JsSemantics.PlainText(entry.Key) == key).Value;
            }
            static double Number(PyValue row, string key) => Assert.IsType<PyReal>(Field(row, key)).Value;
            static Dictionary<long, PyList> Quotes(PyValue value) => Assert.IsType<PyDict>(value).Entries
                .ToDictionary(entry => Id(entry.Key), entry => Assert.IsType<PyList>(entry.Value));

            var quotes = Quotes(bindResult.Items[1]);
            Assert.Equal(5, quotes.Count);
            Assert.Empty(quotes[healthy].Items);
            Assert.Empty(quotes[foreign].Items);
            Assert.Empty(quotes[away].Items);
            var shipRows = quotes[ship].Items.ToDictionary(row => Id(Field(row, "itemID")));
            Assert.Equal(2, shipRows.Count);
            Assert.Equal(490, Number(shipRows[ship], "damage"), 6);
            Assert.Equal(1250, Number(shipRows[ship], "maxHealth"), 6);
            Assert.Equal(0.080014, Number(shipRows[ship], "costToRepairOneUnitOfDamage"), 6);
            Assert.Equal(7L, Id(Field(shipRows[module], "categoryID")));
            Assert.Equal(1447L, Id(Field(shipRows[module], "typeID")));
            Assert.True(Number(shipRows[module], "damage") > 0);
            var shieldRow = Assert.Single(quotes[shieldOnly].Items);
            Assert.Equal(shieldOnly, Id(Field(shieldRow, "itemID")));
            Assert.Equal(450, Number(shieldRow, "damage"), 6);

            // The client sends the sum of the displayed HP times the unit prices, without rounding each row.
            var selectedRows = new[] { shipRows[ship], shipRows[module], shieldRow };
            double Cost(PyValue row) => Math.Ceiling(Number(row, "damage")) * Number(row, "costToRepairOneUnitOfDamage");
            var payment = selectedRows.Sum(Cost);
            var expectedCharge = Math.Round((decimal)payment, 2, MidpointRounding.AwayFromZero);
            Assert.True(selectedRows.Sum(row => Math.Round((decimal)Cost(row), 2, MidpointRounding.AwayFromZero)) > expectedCharge);
            var repairIds = new PyList([.. selectedRows.Select(row => Field(row, "itemID"))]);
            await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(Packets.BoundCall(
                open, 3, objectId, "RepairItemsInStation",
                Py.Tuple(repairIds, new PyReal(payment)), version))));
            var damagePacket = Assert.IsType<MachoPacket>(MachoPacket.Decode(await Receive()));
            Assert.Equal(MachoMessage.Notification, damagePacket.Type);
            Assert.Equal("OnModuleAttributeChanges", damagePacket.Dest.BroadcastId);
            foreach (var _ in selectedRows)
            {
                var itemPacket = Assert.IsType<MachoPacket>(MachoPacket.Decode(await Receive()));
                Assert.Equal(MachoMessage.Notification, itemPacket.Type);
                Assert.Equal("OnItemChange", itemPacket.Dest.BroadcastId);
            }
            var repairReply = await Receive();
            Assert.Equal(MachoMessage.CallRsp, Assert.IsType<MachoPacket>(MachoPacket.Decode(repairReply)).Type);
            Assert.Same(PyNone.Instance, Result(repairReply));

            var after = Quotes(await Call(Packets.BoundCall(open, 4, objectId, "GetRepairQuotes", Py.Tuple(selection), version)));
            Assert.Equal(5, after.Count);
            Assert.All(after.Values, rows => Assert.Empty(rows.Items));
            var unavailableIds = new PyList([new PyLong(foreign), new PyLong(away)]);
            Assert.Same(PyNone.Instance, await Call(Packets.BoundCall(
                open, 5, objectId, "RepairItemsInStation", Py.Tuple(unavailableIds, new PyReal(payment)), version)));

            Assert.Equal(Eve.Fitting.ShipCondition.Full, await modules.ShipConditionAsync(ship));
            Assert.Equal(Eve.Fitting.ShipCondition.Full, await modules.ShipConditionAsync(shieldOnly));
            Assert.Equal(Eve.Fitting.ModuleCondition.Mended, (await modules.ModuleConditionsAsync([module]))[module]);
            Assert.Equal(damage, await modules.ShipConditionAsync(foreign));
            Assert.Equal(damage, await modules.ShipConditionAsync(away));
            Assert.Equal(1000m - expectedCharge, (await wallets.GetAsync(9411))!.Isk);
            await using var check = await source.OpenConnectionAsync();
            await using var journal = new NpgsqlCommand($"SELECT count(*) FROM {walletTable}.journal WHERE owner_id = $1 AND ref_type_id = $2", check);
            journal.Parameters.AddWithValue(9411L);
            journal.Parameters.AddWithValue(Eve.Services.Station.RepairService.RepairBillRefType);
            Assert.Equal(1L, (long)(await journal.ExecuteScalarAsync())!);

            long fallbackHull;
            long unpricedHull;
            await using (var fallbackConnection = await source.OpenConnectionAsync())
            await using (var fallbackTransaction = await fallbackConnection.BeginTransactionAsync())
            {
                fallbackHull = await items.CreateAsync(fallbackConnection, fallbackTransaction,
                    new Eve.Inventory.NewItem(582, 9411, 60_000_011, Eve.Inventory.ItemFlags.Hangar, 1, Singleton: true));
                unpricedHull = await items.CreateAsync(fallbackConnection, fallbackTransaction,
                    new Eve.Inventory.NewItem(670, 9411, 60_000_011, Eve.Inventory.ItemFlags.Hangar, 1, Singleton: true));
                var lightDamage = Eve.Fitting.ShipCondition.Full with { ShieldCharge = 0.998 };
                await modules.SetShipConditionAsync(fallbackConnection, fallbackTransaction, fallbackHull, lightDamage);
                await modules.SetShipConditionAsync(fallbackConnection, fallbackTransaction, unpricedHull, lightDamage);
                await fallbackTransaction.CommitAsync();
            }

            var fallbackIds = new PyList([new PyLong(fallbackHull), new PyLong(unpricedHull)]);
            var fallbackQuotes = Quotes(await Call(Packets.BoundCall(open, 6, objectId, "GetRepairQuotes", Py.Tuple(fallbackIds), version)));
            var fallbackQuote = Assert.Single(fallbackQuotes[fallbackHull].Items);
            Assert.True(Number(fallbackQuote, "costToRepairOneUnitOfDamage") > 0);
            Assert.Empty(fallbackQuotes[unpricedHull].Items);
            var fallbackPayment = Cost(fallbackQuote);
            var beforeFallback = (await wallets.GetAsync(9411))!.Isk;
            await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(Packets.BoundCall(
                open, 7, objectId, "RepairItemsInStation", Py.Tuple(fallbackIds, new PyReal(fallbackPayment)), version))));
            Assert.Equal("OnModuleAttributeChanges", Assert.IsType<MachoPacket>(MachoPacket.Decode(await Receive())).Dest.BroadcastId);
            Assert.Equal("OnItemChange", Assert.IsType<MachoPacket>(MachoPacket.Decode(await Receive())).Dest.BroadcastId);
            Assert.Same(PyNone.Instance, Result(await Receive()));
            Assert.Equal(Eve.Fitting.ShipCondition.Full, await modules.ShipConditionAsync(fallbackHull));
            Assert.NotEqual(Eve.Fitting.ShipCondition.Full, await modules.ShipConditionAsync(unpricedHull));
            Assert.Equal(beforeFallback - Math.Round((decimal)fallbackPayment, 2, MidpointRounding.AwayFromZero),
                (await wallets.GetAsync(9411))!.Isk);
        }
    }
}
