using System.Net;
using System.Net.Sockets;
using Eve.Data;
using Eve.Host;
using Eve.Host.Persistence;
using Eve.Identity;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;
using Eve.Wallet;
using Npgsql;
using Xunit;

namespace Eve.Host.Tests;

public partial class HostServerTests
{
    [Fact]
    public async Task Private_item_exchange_keeps_offered_items_on_the_receive_side_after_settlement()
    {
        var connectionString = Environment.GetEnvironmentVariable("EVE_PG_URL")
            ?? throw new InvalidOperationException("EVE_PG_URL must name the assigned PostgreSQL lane");
        var suffix = Guid.NewGuid().ToString("N");
        var contractsSchema = $"iex_c_{suffix}";
        var inventorySchema = $"iex_i_{suffix}";
        var walletSchema = $"iex_w_{suffix}";
        var schedulerSchema = $"iex_s_{suffix}";
        var eventsSchema = $"iex_e_{suffix}";
        var sdeSchema = $"iex_d_{suffix}";
        const long sellerId = 42, buyerId = 43, stationId = 3001, systemId = 30_000_001, regionId = 10_000_001;
        await using var source = NpgsqlDataSource.Create(PgConnection.ToConnectionString(connectionString));
        try
        {
            await PersistenceContractReadModel.MigrateAsync(source, contractsSchema);
            await PgItemStore.MigrateAsync(source, inventorySchema);
            await PgWalletStore.MigrateAsync(source, walletSchema);
            await Eve.Scheduler.DurableScheduler.MigrateAsync(source, schedulerSchema);
            await Eve.Events.EventBus.MigrateAsync(source, eventsSchema);
            await using (var sde = source.CreateCommand($"""
                CREATE SCHEMA {sdeSchema};
                CREATE TABLE {sdeSchema}."npcStations" (key text PRIMARY KEY, doc jsonb NOT NULL);
                CREATE TABLE {sdeSchema}."mapSolarSystems" (key text PRIMARY KEY, doc jsonb NOT NULL);
                CREATE TABLE {sdeSchema}.types (key text PRIMARY KEY, doc jsonb NOT NULL);
                INSERT INTO {sdeSchema}."npcStations" VALUES ('{stationId}', jsonb_build_object('solarSystemID', {systemId}));
                INSERT INTO {sdeSchema}."mapSolarSystems" VALUES ('{systemId}', jsonb_build_object('regionID', {regionId}));
                INSERT INTO {sdeSchema}.types VALUES ('34', jsonb_build_object('groupID', 18, 'categoryID', 4, 'volume', 0.01));
                """))
                await sde.ExecuteNonQueryAsync();
            var items = new PgItemStore(source, inventorySchema);
            var wallets = new WalletTransactions(source, walletSchema);
            var scheduler = new Eve.Scheduler.DurableScheduler(source, () => FixedNowMs, schema: schedulerSchema);
            var events = new Eve.Events.EventBus(source, scheduler, schema: eventsSchema);
            long itemId;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await wallets.EnsureAsync(connection, transaction, sellerId);
                await wallets.EnsureAsync(connection, transaction, buyerId);
                await using var balance = new NpgsqlCommand($"UPDATE {walletSchema}.balances SET isk=20000", connection, transaction);
                await balance.ExecuteNonQueryAsync();
                itemId = await items.CreateAsync(connection, transaction,
                    new NewItem(34, sellerId, stationId, ItemFlags.Hangar, Quantity: 3), CancellationToken.None);
                await transaction.CommitAsync();
            }

            var writer = new PersistenceContractWriteModel(source, items, wallets, () => FixedNowMs, contractsSchema, events: events);
            var reads = new PersistenceContractReadModel(source, contractsSchema, sdeSchema, inventorySchema);
            StartContractHost(writer, reads, characterIdForAccount: accountId => accountId);
            var (seller, sellerOpen) = await OpenFrontAsync();
            var buyer = await Handshaken(await ConnectAsync());
            var buyerOpen = Open(1_790_646_377_000UL * 15 + 1, (uint)buyerId);
            await buyer.SendAsync(buyerOpen);
            _ = await buyer.ReceiveAsync();

            var info = new PyObjectEx(ObjectExKind.Ex2, Eve.Services.Py.Tuple(
                Eve.Services.Py.Tuple(new PyToken("contracts.contractStruct.ContractStruct")),
                Eve.Services.Py.Dict(
                    ("assignedToID", new PyInt(buyerId)), ("startStationID", new PyInt(stationId)),
                    ("description", new PyStr("")), ("minutesExpire", new PyInt(1440)), ("price", new PyInt(1000)),
                    ("title", new PyStr("")), ("startStationDivision", new PyInt(ItemFlags.Hangar)), ("forCorp", PyBool.False),
                    ("destinationID", PyNone.Instance), ("itemList", new PyList([new PyList([new PyLong(itemId), new PyInt(1)])])),
                    ("isPrivate", PyBool.True), ("requestItemTypeList", new PyList([])), ("contractType", new PyInt(1)),
                    ("reward", new PyInt(0)), ("multiContract", PyBool.False), ("collateral", new PyInt(0)),
                    ("numDays", new PyInt(0)))), [], []);
            await seller.SendAsync(new Packet(sellerOpen.SessionId, MarshalCodec.Encode(Packets.CallWithKwargs(
                sellerOpen, 1, "contractProxy", "CreateContract", new PyTuple([info]),
                Eve.Services.Py.Dict(("machoVersion", new PyInt(1)), ("confirm", PyNone.Instance))))));
            var create = MarshalCodec.Decode(Assert.IsType<Send>(await seller.ReceiveAsync()).Payload);
            Assert.Equal(MachoMessage.CallRsp, Assert.IsType<MachoPacket>(MachoPacket.Decode(create)).Type);
            var contractId = Assert.IsType<PyInt>(Assert.Single(Assert.IsType<PyList>(Result(create)).Items,
                item => item is PyInt { Value: > 0 })).Value;
            var sellerAfterCreation = (await wallets.AccountBalanceAsync(new WalletAccount(sellerId), CancellationToken.None))!.Value;
            Assert.Equal(10_000m, sellerAfterCreation);
            await using (var journal = source.CreateCommand($"SELECT ref_type_id, amount FROM {walletSchema}.journal WHERE owner_id=$1 AND reference_id=$2 ORDER BY id"))
            {
                journal.Parameters.AddWithValue(sellerId);
                journal.Parameters.AddWithValue((long)contractId);
                var entries = new List<(int Type, decimal Amount)>();
                await using var journalReader = await journal.ExecuteReaderAsync();
                while (await journalReader.ReadAsync()) entries.Add((journalReader.GetInt32(0), journalReader.GetDecimal(1)));
                Assert.Equal((72, -10_000m), Assert.Single(entries, entry => entry.Type == 72));
                Assert.Single(entries);
            }

            async Task<PyPackedRow> OfferedRowAsync(long callId)
            {
                var reply = await HostRpcAsync(buyer, buyerOpen, callId, "contractProxy", "GetContract", new PyInt(contractId));
                Assert.Equal(systemId, WireInteger(WireField(reply, "startSolarSystemID")));
                var rows = Assert.IsType<PyList>(WireField(reply, "items")).Items.Cast<PyPackedRow>();
                var offered = Assert.Single(rows, row => row.Fields().Any(field =>
                    field.Key == "itemTypeID" && field.Value == new PyInt(34)));
                Assert.Contains(offered.Fields(), field => field.Key == "inCrate" && field.Value == PyBool.True);
                Assert.Equal(1L, WireInteger(Assert.Single(offered.Fields(), field => field.Key == "quantity").Value));
                return offered;
            }

            var escrowRow = await OfferedRowAsync(2);
            var escrowId = WireInteger(Assert.Single(escrowRow.Fields(), field => field.Key == "itemID").Value);
            var escrow = await items.GetAsync(escrowId, CancellationToken.None);
            Assert.NotNull(escrow);
            Assert.Equal(1L, escrow.OwnerId);
            Assert.Equal(2L, (await items.GetAsync(itemId, CancellationToken.None))!.Quantity);

            var walletChanges = new List<WalletBalanceChange>();
            wallets.BalanceCommitted += walletChanges.Add;
            var accepted = await HostRpcAsync(buyer, buyerOpen, 3, "contractProxy", "AcceptContract", new PyInt(contractId), PyBool.False);
            Assert.Equal(4L, WireInteger(WireField(accepted, "status")));
            Assert.Equal(systemId, WireInteger(WireField(accepted, "startSolarSystemID")));
            _ = await HostRpcAsync(buyer, buyerOpen, 4, "contractProxy", "AcceptContract", new PyInt(contractId), PyBool.False);
            _ = await OfferedRowAsync(5);
            var list = await HostRpcAsync(buyer, buyerOpen, 6, "contractProxy", "GetContractListForOwner",
                new PyInt(buyerId), new PyInt(4), new PyInt(1), new PyInt(0));
            var listing = Assert.Single(Assert.IsType<PyList>(WireField(list, "contracts")).Items,
                row => WireInteger(WireField(row, "contractID")) == contractId);
            Assert.Equal(systemId, WireInteger(WireField(listing, "startSolarSystemID")));
            Assert.Equal(regionId, WireInteger(WireField(listing, "startRegionID")));
            var delivered = await items.GetAsync(escrowId, CancellationToken.None);
            Assert.NotNull(delivered);
            Assert.Equal((buyerId, stationId, ItemFlags.Hangar, 1L),
                (delivered.OwnerId, delivered.LocationId, delivered.Flag, delivered.Quantity));
            Assert.Equal(sellerAfterCreation + 1000m, await wallets.AccountBalanceAsync(new WalletAccount(sellerId), CancellationToken.None));
            Assert.Equal(19000m, await wallets.AccountBalanceAsync(new WalletAccount(buyerId), CancellationToken.None));
            Assert.Equal(new[] { new WalletBalanceChange(buyerId, 1000, 19000m),
                new WalletBalanceChange(sellerId, 1000, sellerAfterCreation + 1000m) }, walletChanges);

            await using var notices = source.CreateCommand($"""
                SELECT payload->>'name', (payload->>'characterId')::bigint, (payload->'inventory'->>'itemId')::bigint,
                       (payload->'inventory'->>'locationId')::bigint
                FROM {eventsSchema}.outbox WHERE topic=$1 ORDER BY id
                """);
            notices.Parameters.AddWithValue(ContractNotifications.Topic);
            var ordered = new List<(string Name, long Recipient, long? Item, long? Location)>();
            await using var reader = await notices.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                ordered.Add((reader.GetString(0), reader.GetInt64(1),
                    reader.IsDBNull(2) ? null : reader.GetInt64(2), reader.IsDBNull(3) ? null : reader.GetInt64(3)));
            Assert.Equal(new[] { "OnItemChange", "OnContractCreated", "OnContractAssigned", "OnItemChange", "OnContractAccepted" },
                ordered.Select(notice => notice.Name));
            var sellerNotice = Assert.Single(ordered, notice => notice.Name == "OnItemChange" && notice.Recipient == sellerId);
            Assert.Equal((sellerId, (long?)itemId, (long?)stationId), (sellerNotice.Recipient, sellerNotice.Item, sellerNotice.Location));
            var itemNotice = Assert.Single(ordered, notice => notice.Name == "OnItemChange" && notice.Recipient == buyerId);
            Assert.Equal((buyerId, (long?)escrowId, (long?)stationId), (itemNotice.Recipient, itemNotice.Item, itemNotice.Location));
            await reader.DisposeAsync();
            await using var sellerChange = source.CreateCommand($"""
                SELECT (payload->'inventory'->>'previousQuantity')::bigint, (payload->'inventory'->>'quantity')::bigint
                FROM {eventsSchema}.outbox WHERE payload->>'name'='OnItemChange' AND (payload->>'characterId')::bigint=$1
                """);
            sellerChange.Parameters.AddWithValue(sellerId);
            await using var changeReader = await sellerChange.ExecuteReaderAsync();
            Assert.True(await changeReader.ReadAsync());
            Assert.Equal((3L, 2L), (changeReader.GetInt64(0), changeReader.GetInt64(1)));
            Assert.False(await changeReader.ReadAsync());
        }
        finally
        {
            foreach (var schema in new[] { contractsSchema, inventorySchema, walletSchema, schedulerSchema, eventsSchema, sdeSchema })
            {
                await using var cleanup = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
                await cleanup.ExecuteNonQueryAsync();
            }
        }
    }

    [Fact]
    public async Task Finish_auction_claims_items_independently_and_caps_minimum_tax_to_the_small_sale()
    {
        var connectionString = Environment.GetEnvironmentVariable("EVE_PG_URL")
            ?? throw new InvalidOperationException("EVE_PG_URL must name the assigned PostgreSQL lane");
        var suffix = Guid.NewGuid().ToString("N");
        var contractsSchema = $"cfac_{suffix}";
        var inventorySchema = $"cfai_{suffix}";
        var walletSchema = $"cfaw_{suffix}";
        var schedulerSchema = $"cfas_{suffix}";
        var eventsSchema = $"cfae_{suffix}";
        var sdeSchema = $"cfad_{suffix}";
        const long nowMs = 1_800_000_000_000;
        var nowFileTime = Eve.Services.Py.FileTimeFromUnixMs(nowMs);
        await using var source = NpgsqlDataSource.Create(PgConnection.ToConnectionString(connectionString));
        await PersistenceContractReadModel.MigrateAsync(source, contractsSchema);
        await PgItemStore.MigrateAsync(source, inventorySchema);
        await PgWalletStore.MigrateAsync(source, walletSchema);
        await Eve.Scheduler.DurableScheduler.MigrateAsync(source, schedulerSchema);
        await Eve.Events.EventBus.MigrateAsync(source, eventsSchema);
        try
        {
            await using (var sde = source.CreateCommand($"""
                CREATE SCHEMA "{sdeSchema}";
                CREATE TABLE "{sdeSchema}"."npcStations" (key text PRIMARY KEY, doc jsonb NOT NULL);
                CREATE TABLE "{sdeSchema}"."mapSolarSystems" (key text PRIMARY KEY, doc jsonb NOT NULL);
                CREATE TABLE "{sdeSchema}".types (key text PRIMARY KEY, doc jsonb NOT NULL);
                """))
                await sde.ExecuteNonQueryAsync();
            var itemStore = new PgItemStore(source, inventorySchema);
            var wallets = new WalletTransactions(source, walletSchema);
            var scheduler = new Eve.Scheduler.DurableScheduler(source, () => nowMs, schema: schedulerSchema);
            var events = new Eve.Events.EventBus(source, scheduler, schema: eventsSchema);
            var expiryJobs = new ContractExpiryJobs(source, itemStore, wallets, scheduler, contractsSchema, events);
            const long contractId = 7301;
            const long bidderId = 42;
            long offeredItemId;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await wallets.EnsureAsync(connection, transaction, bidderId);
                await wallets.EnsureAsync(connection, transaction, 100);
                await using var bidderBalance = new NpgsqlCommand($"""
                    UPDATE {walletSchema}.balances SET isk = 1000000
                    WHERE owner_id = $1 AND account_key = 1000
                    """, connection, transaction);
                bidderBalance.Parameters.AddWithValue(bidderId);
                await bidderBalance.ExecuteNonQueryAsync();
                await using var openingBalance = new NpgsqlCommand($"""
                    UPDATE {walletSchema}.balances SET isk = 110000
                    WHERE owner_id = 100 AND account_key = 1000
                    """, connection, transaction);
                await openingBalance.ExecuteNonQueryAsync();
                await wallets.AdjustAsync(connection, transaction, 100, -10_000m, 0, 72,
                    "Contract auction broker fee", nowMs, $"contract:{contractId}:create:broker",
                    CancellationToken.None, referenceId: contractId);
                await wallets.AdjustAsync(connection, transaction, 100, -100_000m, 0, 74,
                    "Contract auction deposit", nowMs, $"contract:{contractId}:create:deposit",
                    CancellationToken.None, referenceId: contractId);
                await wallets.AdjustAsync(connection, transaction, bidderId, -1_000_000m, 100, 63,
                    "Contract auction bid escrowed", nowMs, $"contract:{contractId}:bid:seed",
                    CancellationToken.None, referenceId: contractId);
                offeredItemId = await itemStore.CreateAsync(connection, transaction,
                    new NewItem(34, 1, 9_300_000_000 + contractId, 0, Quantity: 2), CancellationToken.None);
                await using var seed = new NpgsqlCommand($"""
                    INSERT INTO {contractsSchema}.contract_records
                        (contract_id, issuer_id, issuer_corporation_id, contract_type, status,
                         start_station_id, date_expired_filetime, created_at_filetime, title,
                         price_isk, creation_fee_isk, deposit_isk, auction_accounting_level)
                    VALUES ($1, 100, 84, 2, 0, 3001, $2, $3, 'Auction', 1000000, 10000, 100000, 0)
                    """, connection, transaction);
                seed.Parameters.AddWithValue(contractId);
                seed.Parameters.AddWithValue(nowFileTime - 100);
                seed.Parameters.AddWithValue(nowFileTime - 1000);
                await seed.ExecuteNonQueryAsync();
                await using var bid = new NpgsqlCommand($"""
                    INSERT INTO {contractsSchema}.contract_bids
                        (contract_id, bidder_id, amount, created_at_filetime, bidder_is_corporation)
                    VALUES ($1, $2, 1000000, $3, false)
                    """, connection, transaction);
                bid.Parameters.AddWithValue(contractId);
                bid.Parameters.AddWithValue(bidderId);
                bid.Parameters.AddWithValue(nowFileTime - 500);
                await bid.ExecuteNonQueryAsync();
                await using var offered = new NpgsqlCommand($"""
                    INSERT INTO {contractsSchema}.contract_items
                        (contract_id, item_id, type_id, quantity, in_crate)
                    VALUES ($1, $2, 34, 2, true)
                    """, connection, transaction);
                offered.Parameters.AddWithValue(contractId);
                offered.Parameters.AddWithValue(offeredItemId);
                await offered.ExecuteNonQueryAsync();
                await transaction.CommitAsync();
            }
            var reads = new PersistenceContractReadModel(source, contractsSchema, sdeSchema, inventorySchema);
            var writer = new PersistenceContractWriteModel(source, itemStore, wallets, () => nowMs,
                contractsSchema, expiryJobs, events);
            Assert.False(await expiryJobs.SettleExpiredAsync(contractId, nowMs, CancellationToken.None));
            Assert.Equal(0m, await wallets.AccountBalanceAsync(new WalletAccount(100), CancellationToken.None));
            var escrowed = await itemStore.GetAsync(offeredItemId, CancellationToken.None);
            Assert.NotNull(escrowed);
            Assert.Equal(1L, escrowed.OwnerId);
            StartContractHost(writer, reads);
            var front = await Handshaken(await ConnectAsync());
            var open = Open();
            await front.SendAsync(open);
            _ = await front.ReceiveAsync();
            await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(Packets.CallWithKwargs(
                open, 1, "contractProxy", "FinishAuction", new PyTuple([new PyInt(contractId), PyBool.False]),
                Eve.Services.Py.Dict(("machoVersion", new PyInt(1)))))));
            PyValue? result = null;
            while (result is null)
            {
                var send = Assert.IsType<Send>(await front.ReceiveAsync());
                var response = MarshalCodec.Decode(send.Payload);
                if (response is not PyObject { Args: PyTuple args } || args.Items.Count < 3 ||
                    MachoAddress.Decode(args.Items[2]).CallId != new PyInt(1))
                    continue;
                Assert.True(args.Items[0] is PyInt { Value: 7 },
                    $"Expected CALL_RSP but got {args.Items[0]} {FormatRpcValue(args.Items[4])} {_lastContractRpcProblem}");
                result = Result(response);
            }
            Assert.Same(PyBool.True, result);
            await using (var state = source.CreateCommand($"SELECT status, acceptor_id FROM {contractsSchema}.contract_records WHERE contract_id=$1"))
            {
                state.Parameters.AddWithValue(contractId);
                await using var reader = await state.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal((short)3, reader.GetInt16(0));
                Assert.Equal(bidderId, reader.GetInt64(1));
            }
            var delivered = await itemStore.GetAsync(offeredItemId, CancellationToken.None);
            Assert.NotNull(delivered);
            Assert.Equal((bidderId, 3001L, ItemFlags.Hangar), (delivered.OwnerId, delivered.LocationId, delivered.Flag));
            Assert.Equal(0m, await wallets.AccountBalanceAsync(new WalletAccount(100), CancellationToken.None));
            var issuerClaims = await Task.WhenAll(
                writer.FinishAuctionAsync(contractId, 100, 84, true, false, CancellationToken.None).AsTask(),
                writer.FinishAuctionAsync(contractId, 100, 84, true, false, CancellationToken.None).AsTask());
            Assert.All(issuerClaims, claim => Assert.True(claim));
            await using (var state = source.CreateCommand($"SELECT status, date_completed_filetime FROM {contractsSchema}.contract_records WHERE contract_id=$1"))
            {
                state.Parameters.AddWithValue(contractId);
                await using var reader = await state.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal((short)4, reader.GetInt16(0));
                Assert.True(reader.GetInt64(1) > 0);
            }
            Assert.Equal(1_090_000m, await wallets.AccountBalanceAsync(new WalletAccount(100), CancellationToken.None));
            await using (var sellerJournal = source.CreateCommand($"""
                SELECT ref_type_id, amount FROM {walletSchema}.journal
                WHERE owner_id = 100 AND reference_id = $1 AND ref_type_id IN (67, 73, 82)
                ORDER BY id
                """))
            {
                sellerJournal.Parameters.AddWithValue(contractId);
                var entries = new List<(int RefType, decimal Amount)>();
                await using var reader = await sellerJournal.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                    entries.Add((reader.GetInt32(0), reader.GetDecimal(1)));
                Assert.Equal(new[] { (67, 1_000_000m), (73, -10_000m), (82, 100_000m) }, entries);
            }
            Assert.Equal(0m, await wallets.AccountBalanceAsync(new WalletAccount(bidderId), CancellationToken.None));
            await using (var bidderJournal = source.CreateCommand($"""
                SELECT ref_type_id, amount FROM {walletSchema}.journal
                WHERE owner_id = $1 AND reference_id = $2 AND ref_type_id = 63
                """))
            {
                bidderJournal.Parameters.AddWithValue(bidderId);
                bidderJournal.Parameters.AddWithValue(contractId);
                await using var reader = await bidderJournal.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal((63, -1_000_000m), (reader.GetInt32(0), reader.GetDecimal(1)));
                Assert.False(await reader.ReadAsync());
            }
            await using var notice = source.CreateCommand(
                $"SELECT payload->>'name', payload->>'characterId' FROM {eventsSchema}.outbox WHERE topic=$1 AND payload->>'name' <> 'OnItemChange' ORDER BY id");
            notice.Parameters.AddWithValue(ContractNotifications.Topic);
            await using var notifications = await notice.ExecuteReaderAsync();
            Assert.True(await notifications.ReadAsync());
            Assert.Equal(("OnContractCompleted", "100"), (notifications.GetString(0), notifications.GetString(1)));
            Assert.True(await notifications.ReadAsync());
            Assert.Equal(("OnContractCompleted", "42"), (notifications.GetString(0), notifications.GetString(1)));
            Assert.False(await notifications.ReadAsync());
        }
        finally
        {
            foreach (var schema in new[] { contractsSchema, inventorySchema, walletSchema, schedulerSchema, eventsSchema, sdeSchema })
            {
                await using var cleanup = source.CreateCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE");
                await cleanup.ExecuteNonQueryAsync();
            }
        }
    }

    [Fact]
    public async Task Create_public_and_private_contracts_persists_their_fees_items_expiry_and_notifications_over_host()
    {
        var connectionString = Environment.GetEnvironmentVariable("EVE_PG_URL")
            ?? throw new InvalidOperationException("EVE_PG_URL must name the assigned PostgreSQL lane");
        var suffix = Guid.NewGuid().ToString("N");
        var contractsSchema = $"ccrc_{suffix}";
        var inventorySchema = $"ccri_{suffix}";
        var walletSchema = $"ccrw_{suffix}";
        var schedulerSchema = $"ccrs_{suffix}";
        var eventsSchema = $"ccre_{suffix}";
        const long nowMs = 1_800_000_000_000;
        await using var source = NpgsqlDataSource.Create(PgConnection.ToConnectionString(connectionString));
        await PersistenceContractReadModel.MigrateAsync(source, contractsSchema);
        await PgItemStore.MigrateAsync(source, inventorySchema);
        await PgWalletStore.MigrateAsync(source, walletSchema);
        await Eve.Scheduler.DurableScheduler.MigrateAsync(source, schedulerSchema);
        await Eve.Events.EventBus.MigrateAsync(source, eventsSchema);
        try
        {
            var itemStore = new PgItemStore(source, inventorySchema);
            var wallets = new WalletTransactions(source, walletSchema);
            var scheduler = new Eve.Scheduler.DurableScheduler(source, () => nowMs, schema: schedulerSchema);
            var events = new Eve.Events.EventBus(source, scheduler, schema: eventsSchema);
            var expiryJobs = new ContractExpiryJobs(source, itemStore, wallets, scheduler, contractsSchema, events);
            long offeredItemId;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await wallets.EnsureAsync(connection, transaction, 42);
                await using var balance = new NpgsqlCommand($"UPDATE {walletSchema}.balances SET isk=1000000 WHERE owner_id=42 AND account_key=1000", connection, transaction);
                await balance.ExecuteNonQueryAsync();
                offeredItemId = await itemStore.CreateAsync(connection, transaction,
                    new NewItem(34, 42, 3001, ItemFlags.Hangar, Quantity: 4), CancellationToken.None);
                await transaction.CommitAsync();
            }
            var writer = new PersistenceContractWriteModel(source, itemStore, wallets, () => nowMs,
                contractsSchema, expiryJobs, events);
            StartContractHost(writer, contractSkillLevel: (_, typeId, _) => ValueTask.FromResult(typeId == 25235 ? 1 : 0));
            var front = await Handshaken(await ConnectAsync());
            var open = Open();
            await front.SendAsync(open);
            _ = await front.ReceiveAsync();
            PyValue Creation(long assignedToId, long quantity, string title, decimal reward = 0,
                bool includeOfferedItem = true, decimal price = 10_000_000) =>
                new PyObject(new PyStr("contracts.contractStruct.ContractStruct"), new PyTuple([
                    new PyInt(1), PyBool.False, new PyInt(assignedToId), new PyInt(1440), new PyInt(0),
                    new PyInt(3001), new PyInt(0), new PyLong(decimal.ToInt64(price)), new PyLong(decimal.ToInt64(reward)), new PyInt(0),
                    new PyStr(title), new PyStr(""),
                    includeOfferedItem
                        ? new PyList([new PyTuple([new PyInt(offeredItemId), new PyInt(quantity)])])
                        : new PyList([]),
                    new PyInt(4), new PyList([]), PyBool.False, PyBool.False]));

            async Task<Send> SendCreate(uint callId, long assignedToId, long quantity, string title,
                decimal reward = 0, bool includeOfferedItem = true, decimal price = 10_000_000)
            {
                var creation = Creation(assignedToId,quantity,title,reward,includeOfferedItem,price);
                await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(Packets.CallWithKwargs(
                    open, callId, "contractProxy", "CreateContract", new PyTuple([creation]),
                    Eve.Services.Py.Dict(("machoVersion", new PyInt(1)), ("confirm", PyNone.Instance))))));
                while (true)
                {
                    var send = Assert.IsType<Send>(await front.ReceiveAsync());
                    var response = MarshalCodec.Decode(send.Payload);
                    if (response is not PyObject { Args: PyTuple args } || args.Items.Count < 3 ||
                        MachoAddress.Decode(args.Items[2]).CallId != new PyInt(callId))
                        continue;
                    return send;
                }
            }

            async Task<long> Create(uint callId, long assignedToId, long quantity, string title,
                decimal reward = 0, bool includeOfferedItem = true, decimal price = 10_000_000)
            {
                var send = await SendCreate(callId,assignedToId,quantity,title,reward,includeOfferedItem,price);
                var response = MarshalCodec.Decode(send.Payload);
                var state = Assert.IsType<PyTuple>(Assert.IsType<PyObject>(response).Args);
                Assert.Equal(new PyInt(7), state.Items[0]);
                var result = Result(response);
                return Assert.IsType<PyInt>(Assert.Single(Assert.IsType<PyList>(result).Items)).Value;
            }

            var publicContractId = await Create(1, 0, 2, "public contract");
            var privateContractId = await Create(2, 43, 1, "private contract");
            var rewardOnlyContractId = await Create(3, 43, 0, "private reward only", 20_000,
                includeOfferedItem: false, price: 0);
            async Task<(short Availability, long Assignee, decimal Price, decimal BrokerFee, decimal SalesTax, decimal Deposit)> Terms(long contractId)
            {
                await using var state = source.CreateCommand($"SELECT availability, assignee_id, price_isk, creation_fee_isk, sales_tax_isk, deposit_isk FROM {contractsSchema}.contract_records WHERE contract_id=$1");
                state.Parameters.AddWithValue(contractId);
                await using var reader = await state.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                return (reader.GetInt16(0), reader.GetInt64(1), reader.GetDecimal(2), reader.GetDecimal(3), reader.GetDecimal(4), reader.GetDecimal(5));
            }
            Assert.Equal(((short)0, 0L, 10_000_000m, 40_000m, 100_000m, 100_000m), await Terms(publicContractId));
            Assert.Equal(((short)1, 43L, 10_000_000m, 10_000m, 0m, 0m), await Terms(privateContractId));
            Assert.Equal(((short)1, 43L, 0m, 10_000m, 0m, 0m), await Terms(rewardOnlyContractId));

            await using (var state = source.CreateCommand($"SELECT status, title, reward_escrow FROM {contractsSchema}.contract_records WHERE contract_id=$1"))
            {
                state.Parameters.AddWithValue(publicContractId);
                await using var reader = await state.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal((short)0, reader.GetInt16(0));
                Assert.Equal("public contract", reader.GetString(1));
                Assert.Equal(0m, reader.GetDecimal(2));
            }
            await using (var rewardOnly = source.CreateCommand($"SELECT reward_isk, reward_escrow FROM {contractsSchema}.contract_records WHERE contract_id=$1"))
            {
                rewardOnly.Parameters.AddWithValue(rewardOnlyContractId);
                await using var reader = await rewardOnly.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal((20_000m, 20_000m), (reader.GetDecimal(0), reader.GetDecimal(1)));
            }
            Assert.Equal(720_000m, await wallets.AccountBalanceAsync(new WalletAccount(42), CancellationToken.None));
            await using (var escrowItems = source.CreateCommand($"SELECT contract_id, item_id, quantity FROM {contractsSchema}.contract_items ORDER BY contract_id"))
            await using (var reader = await escrowItems.ExecuteReaderAsync())
            {
                Assert.True(await reader.ReadAsync());
                var publicEscrow = await itemStore.GetAsync(reader.GetInt64(1), CancellationToken.None);
                Assert.NotNull(publicEscrow);
                Assert.Equal(9_300_000_000 + publicContractId, publicEscrow.LocationId);
                Assert.Equal(2, reader.GetInt64(2));
                Assert.True(await reader.ReadAsync());
                var privateEscrow = await itemStore.GetAsync(reader.GetInt64(1), CancellationToken.None);
                Assert.NotNull(privateEscrow);
                Assert.Equal(9_300_000_000 + privateContractId, privateEscrow.LocationId);
                Assert.Equal(1, reader.GetInt64(2));
                Assert.False(await reader.ReadAsync());
            }
            await using (var rewardOnlyItems = source.CreateCommand($"SELECT count(*) FROM {contractsSchema}.contract_items WHERE contract_id=$1"))
            {
                rewardOnlyItems.Parameters.AddWithValue(rewardOnlyContractId);
                Assert.Equal(0L, (long)(await rewardOnlyItems.ExecuteScalarAsync())!);
            }
            await using (var expiry = source.CreateCommand($"SELECT count(*) FROM {schedulerSchema}.jobs WHERE kind=$1"))
            {
                expiry.Parameters.AddWithValue(ContractExpiryJobs.JobKind);
                Assert.Equal(3L, (long)(await expiry.ExecuteScalarAsync())!);
            }
            await using var notice = source.CreateCommand($"SELECT payload->>'name' FROM {eventsSchema}.outbox WHERE topic=$1 AND payload->>'name' <> 'OnItemChange' ORDER BY id");
            notice.Parameters.AddWithValue(ContractNotifications.Topic);
            await using (var reader = await notice.ExecuteReaderAsync())
            {
                Assert.True(await reader.ReadAsync());
                Assert.Equal("OnContractCreated", reader.GetString(0));
                Assert.True(await reader.ReadAsync());
                Assert.Equal("OnContractCreated", reader.GetString(0));
                Assert.True(await reader.ReadAsync());
                Assert.Equal("OnContractAssigned", reader.GetString(0));
                Assert.True(await reader.ReadAsync());
                Assert.Equal("OnContractCreated", reader.GetString(0));
                Assert.True(await reader.ReadAsync());
                Assert.Equal("OnContractAssigned", reader.GetString(0));
                Assert.False(await reader.ReadAsync());
            }

            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            await using (var balance = new NpgsqlCommand(
                $"UPDATE {walletSchema}.balances SET isk=9999 WHERE owner_id=42 AND account_key=1000", connection, transaction))
            {
                Assert.Equal(1, await balance.ExecuteNonQueryAsync());
                await transaction.CommitAsync();
            }
            var insufficient = await SendCreate(4, 43, 1, "private contract without funds");
            Assert.Equal("CustomInfo", UserErrorKey(insufficient));
            Assert.Contains(
                "Contract reward escrow and broker fee requires 10000.00 ISK, but the wallet does not have enough funds.",
                System.Text.Encoding.ASCII.GetString(insufficient.Payload.Span));
            Assert.Equal(9999m, await wallets.AccountBalanceAsync(new WalletAccount(42), CancellationToken.None));
            var remainingItem = await itemStore.GetAsync(offeredItemId, CancellationToken.None);
            Assert.NotNull(remainingItem);
            Assert.Equal((42L, 3001L, ItemFlags.Hangar, 1L),
                (remainingItem.OwnerId, remainingItem.LocationId, remainingItem.Flag, remainingItem.Quantity));
            await using (var state = source.CreateCommand($"SELECT count(*) FROM {contractsSchema}.contract_records"))
                Assert.Equal(3L, (long)(await state.ExecuteScalarAsync())!);
            await using (var expiry = source.CreateCommand($"SELECT count(*) FROM {schedulerSchema}.jobs WHERE kind=$1"))
            {
                expiry.Parameters.AddWithValue(ContractExpiryJobs.JobKind);
                Assert.Equal(3L, (long)(await expiry.ExecuteScalarAsync())!);
            }
            await using var finalNotice = source.CreateCommand(
                $"SELECT count(*) FROM {eventsSchema}.outbox WHERE topic=$1 AND payload->>'name' <> 'OnItemChange'");
            finalNotice.Parameters.AddWithValue(ContractNotifications.Topic);
            Assert.Equal(5L, (long)(await finalNotice.ExecuteScalarAsync())!);
            Assert.True(await writer.DeleteContractAsync(privateContractId, 42, 84, false, CancellationToken.None));
            Assert.True(await expiryJobs.ExpireNowAsync(publicContractId, nowMs, CancellationToken.None));
            await using var returnedNotices = source.CreateCommand($"""
                SELECT (payload->>'contractId')::bigint, (payload->>'characterId')::bigint,
                       (payload->'inventory'->>'ownerId')::bigint, (payload->'inventory'->>'locationId')::bigint
                FROM {eventsSchema}.outbox
                WHERE payload->>'name'='OnItemChange' AND (payload->'inventory'->>'ownerId')::bigint=42
                  AND (payload->'inventory'->>'previousOwnerId')::bigint=1
                ORDER BY id
                """);
            var returned = new List<(long Contract, long Recipient, long Owner, long Location)>();
            await using var returnedReader = await returnedNotices.ExecuteReaderAsync();
            while (await returnedReader.ReadAsync())
                returned.Add((returnedReader.GetInt64(0), returnedReader.GetInt64(1), returnedReader.GetInt64(2), returnedReader.GetInt64(3)));
            Assert.Equal((privateContractId, 42L, 42L, 3001L), Assert.Single(returned, row => row.Contract == privateContractId));
            Assert.Equal((publicContractId, 42L, 42L, 3001L), Assert.Single(returned, row => row.Contract == publicContractId));
        }
        finally
        {
            foreach (var schema in new[] { contractsSchema, inventorySchema, walletSchema, schedulerSchema, eventsSchema })
            {
                await using var cleanup = source.CreateCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE");
                await cleanup.ExecuteNonQueryAsync();
            }
        }
    }

    [Fact]
    public async Task Delete_contract_calls_persist_status_and_batch_keeps_per_contract_failures()
    {
        var connectionString = Environment.GetEnvironmentVariable("EVE_PG_URL")
            ?? throw new InvalidOperationException("EVE_PG_URL must name the assigned PostgreSQL lane");
        var suffix = Guid.NewGuid().ToString("N");
        var contractsSchema = $"cdw_{suffix}";
        var inventorySchema = $"cdi_{suffix}";
        var walletSchema = $"cdwlt_{suffix}";
        const long nowMs = 1_800_000_000_000;
        var nowFileTime = Eve.Services.Py.FileTimeFromUnixMs(nowMs);
        await using var source = NpgsqlDataSource.Create(PgConnection.ToConnectionString(connectionString));
        await PersistenceContractReadModel.MigrateAsync(source, contractsSchema);
        await PgItemStore.MigrateAsync(source, inventorySchema);
        await PgWalletStore.MigrateAsync(source, walletSchema);
        try
        {
            await using (var seed = source.CreateCommand($"""
                INSERT INTO {contractsSchema}.contract_records
                    (contract_id, issuer_id, issuer_corporation_id, contract_type, status,
                     start_station_id, date_expired_filetime, created_at_filetime)
                VALUES (7201, 42, 84, 1, 0, 3001, $1, $2),
                       (7202, 99, 84, 1, 0, 3001, $1, $2),
                       (7203, 42, 84, 1, 0, 3001, $1, $2)
                """))
            {
                seed.Parameters.AddWithValue(nowFileTime + 86_400_000);
                seed.Parameters.AddWithValue(nowFileTime - 1000);
                await seed.ExecuteNonQueryAsync();
            }
            StartContractHost(new PersistenceContractWriteModel(source, new PgItemStore(source, inventorySchema),
                new WalletTransactions(source, walletSchema), () => nowMs, contractsSchema));
            var front = await Handshaken(await ConnectAsync());
            var open = Open();
            await front.SendAsync(open);
            _ = await front.ReceiveAsync();
            async Task<Send> Exchange(uint id, string method, PyValue[] args)
            {
                await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(Packets.CallWithKwargs(
                    open, id, "contractProxy", method, new PyTuple(args),
                    Eve.Services.Py.Dict(("machoVersion", new PyInt(1)))))));
                while (true)
                {
                    var send = Assert.IsType<Send>(await front.ReceiveAsync());
                    var response = MarshalCodec.Decode(send.Payload);
                    if (response is not PyObject { Args: PyTuple callArgs } || callArgs.Items.Count < 3 ||
                        MachoAddress.Decode(callArgs.Items[2]).CallId != new PyInt(id))
                        continue;
                    return send;
                }
            }

            async Task<PyValue> Rpc(uint id, string method, PyValue[] args)
            {
                var response = MarshalCodec.Decode((await Exchange(id, method, args)).Payload);
                Assert.Equal(MachoMessage.CallRsp, Assert.IsType<MachoPacket>(MachoPacket.Decode(response)).Type);
                return Result(response)!;
            }

            var missing = await Exchange(3, "DeleteContract", [new PyInt(7204)]);
            Assert.Equal("ConContractNotFound", UserErrorKey(missing));
            Assert.Same(PyBool.True, await Rpc(1, "DeleteContract", [new PyInt(7201)]));
            var batch = Assert.IsType<PyTuple>(await Rpc(2, "DeleteMultipleContracts",
                [new PyList([new PyInt(7202), new PyLong(7203)])]));
            Assert.Equal([new PyInt(7203)], Assert.IsType<PyList>(batch.Items[0]).Items);
            Assert.Equal([new PyInt(7202)], Assert.IsType<PyList>(batch.Items[1]).Items);
            await using var statuses = source.CreateCommand($"SELECT contract_id, status FROM {contractsSchema}.contract_records ORDER BY contract_id");
            await using var reader = await statuses.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal((7201L, (short)5), (reader.GetInt64(0), reader.GetInt16(1)));
            Assert.True(await reader.ReadAsync());
            Assert.Equal((7202L, (short)0), (reader.GetInt64(0), reader.GetInt16(1)));
            Assert.True(await reader.ReadAsync());
            Assert.Equal((7203L, (short)5), (reader.GetInt64(0), reader.GetInt16(1)));
        }
        finally
        {
            foreach (var schema in new[] { contractsSchema, inventorySchema, walletSchema })
            {
                await using var cleanup = source.CreateCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE");
                await cleanup.ExecuteNonQueryAsync();
            }
        }
    }

    [Fact]
    public async Task Complete_contract_finishes_fails_and_rejects_with_persisted_notifications()
    {
        var connectionString = Environment.GetEnvironmentVariable("EVE_PG_URL")
            ?? throw new InvalidOperationException("EVE_PG_URL must name the assigned PostgreSQL lane");
        var suffix = Guid.NewGuid().ToString("N");
        var contractsSchema = $"ccwc_{suffix}";
        var inventorySchema = $"ccwi_{suffix}";
        var walletSchema = $"ccww_{suffix}";
        var schedulerSchema = $"ccws_{suffix}";
        var eventsSchema = $"ccwe_{suffix}";
        const long nowMs = 1_800_000_000_000;
        var nowFileTime = Eve.Services.Py.FileTimeFromUnixMs(nowMs);
        await using var source = NpgsqlDataSource.Create(PgConnection.ToConnectionString(connectionString));
        await PersistenceContractReadModel.MigrateAsync(source, contractsSchema);
        await PgItemStore.MigrateAsync(source, inventorySchema);
        await PgWalletStore.MigrateAsync(source, walletSchema);
        await Eve.Scheduler.DurableScheduler.MigrateAsync(source, schedulerSchema);
        await Eve.Events.EventBus.MigrateAsync(source, eventsSchema);
        try
        {
            var itemStore = new PgItemStore(source, inventorySchema);
            var wallets = new WalletTransactions(source, walletSchema);
            var scheduler = new Eve.Scheduler.DurableScheduler(source, () => nowMs, schema: schedulerSchema);
            var events = new Eve.Events.EventBus(source, scheduler, schema: eventsSchema);
            var wraps = new Dictionary<long, long>();
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                foreach (var contractId in new long[] { 7101, 7102 })
                    wraps[contractId] = await itemStore.CreateAsync(connection, transaction,
                        new NewItem(3468, 42, 3001, ItemFlags.Hangar, Singleton: true), CancellationToken.None);
                await using var seed = new NpgsqlCommand($"""
                    INSERT INTO {contractsSchema}.contract_records
                        (contract_id, issuer_id, issuer_corporation_id, contract_type, status, acceptor_id, assignee_id,
                         start_station_id, end_station_id, date_accepted_filetime, date_expired_filetime,
                         created_at_filetime, plastic_wrap_item_id, num_days)
                    VALUES
                        (7101, 100, 84, 3, 1, 42, 0, 3001, 3001, $1, $2, $3, $4, 2),
                        (7102, 100, 84, 3, 1, 42, 0, 3001, 3001, $1, $2, $3, $5, 2),
                        (7103, 100, 84, 3, 0, 0, 42, 3001, 3001, 0, $2, $3, 0, 0)
                    """, connection, transaction);
                seed.Parameters.AddWithValue(nowFileTime - 1000);
                seed.Parameters.AddWithValue(nowFileTime + 86_400_000);
                seed.Parameters.AddWithValue(nowFileTime - 2000);
                seed.Parameters.AddWithValue(wraps[7101]);
                seed.Parameters.AddWithValue(wraps[7102]);
                await seed.ExecuteNonQueryAsync();
                await transaction.CommitAsync();
            }

            StartContractHost(new PersistenceContractWriteModel(source, itemStore, wallets, () => nowMs,
                contractsSchema, events: events));
            var front = await Handshaken(await ConnectAsync());
            var open = Open();
            await front.SendAsync(open);
            _ = await front.ReceiveAsync();
            async Task<PyValue> Rpc(uint id, long contractId, int status)
            {
                await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(Packets.CallWithKwargs(
                    open, id, "contractProxy", "CompleteContract",
                    new PyTuple([new PyInt(contractId), new PyInt(status)]),
                    Eve.Services.Py.Dict(("machoVersion", new PyInt(1)))))));
                while (true)
                {
                    var send = Assert.IsType<Send>(await front.ReceiveAsync());
                    var response = MarshalCodec.Decode(send.Payload);
                    if (response is not PyObject { Args: PyTuple args } || args.Items.Count < 3 ||
                        MachoAddress.Decode(args.Items[2]).CallId != new PyInt(id))
                        continue;
                    Assert.Equal(new PyInt(7), args.Items[0]);
                    return Result(response)!;
                }
            }

            Assert.Same(PyBool.True, await Rpc(1, 7101, 4));
            Assert.Same(PyBool.True, await Rpc(2, 7102, 7));
            Assert.Same(PyBool.True, await Rpc(3, 7103, 6));
            await using (var state = source.CreateCommand($"SELECT contract_id, status FROM {contractsSchema}.contract_records ORDER BY contract_id"))
            await using (var reader = await state.ExecuteReaderAsync())
            {
                Assert.True(await reader.ReadAsync());
                Assert.Equal((7101L, (short)4), (reader.GetInt64(0), reader.GetInt16(1)));
                Assert.True(await reader.ReadAsync());
                Assert.Equal((7102L, (short)7), (reader.GetInt64(0), reader.GetInt16(1)));
                Assert.True(await reader.ReadAsync());
                Assert.Equal((7103L, (short)6), (reader.GetInt64(0), reader.GetInt16(1)));
            }
            Assert.Null(await itemStore.GetAsync(wraps[7101], CancellationToken.None));
            Assert.Null(await itemStore.GetAsync(wraps[7102], CancellationToken.None));
            await using var notifications = source.CreateCommand($"SELECT payload->>'name' FROM {eventsSchema}.outbox WHERE topic=$1 AND payload->>'name' <> 'OnItemChange' ORDER BY id");
            notifications.Parameters.AddWithValue(ContractNotifications.Topic);
            var names = new List<string>();
            await using (var reader = await notifications.ExecuteReaderAsync())
                while (await reader.ReadAsync()) names.Add(reader.GetString(0));
            Assert.Equal(["OnContractCompleted", "OnContractFailed", "OnContractRejected", "OnContractRejected"], names);
        }
        finally
        {
            foreach (var schema in new[] { contractsSchema, inventorySchema, walletSchema, schedulerSchema, eventsSchema })
            {
                await using var cleanup = source.CreateCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE");
                await cleanup.ExecuteNonQueryAsync();
            }
        }
    }

    [Fact]
    public async Task Accept_contract_runs_through_host_and_persists_courier_state_and_notification()
    {
        var connectionString = Environment.GetEnvironmentVariable("EVE_PG_URL")
            ?? throw new InvalidOperationException("EVE_PG_URL must name the assigned PostgreSQL lane");
        var suffix = Guid.NewGuid().ToString("N");
        var contractsSchema = $"contract_accept_wire_{suffix}";
        var inventorySchema = $"contract_accept_wire_items_{suffix}";
        var walletSchema = $"contract_accept_wire_wallet_{suffix}";
        var schedulerSchema = $"contract_accept_wire_scheduler_{suffix}";
        var eventsSchema = $"contract_accept_wire_events_{suffix}";
        const long nowMs = 1_800_000_000_000;
        await using var source = NpgsqlDataSource.Create(PgConnection.ToConnectionString(connectionString));
        await PersistenceContractReadModel.MigrateAsync(source, contractsSchema);
        await PgItemStore.MigrateAsync(source, inventorySchema);
        await PgWalletStore.MigrateAsync(source, walletSchema);
        await Eve.Scheduler.DurableScheduler.MigrateAsync(source, schedulerSchema);
        await Eve.Events.EventBus.MigrateAsync(source, eventsSchema);
        try
        {
            var itemStore = new PgItemStore(source, inventorySchema);
            var wallets = new WalletTransactions(source, walletSchema);
            var scheduler = new Eve.Scheduler.DurableScheduler(source, () => nowMs, schema: schedulerSchema);
            var events = new Eve.Events.EventBus(source, scheduler, schema: eventsSchema);
            const long contractId = 7001;
            const long issuerId = 100;
            const long stationId = 3001;
            var expiry = Eve.Services.Py.FileTimeFromUnixMs(nowMs + 86_400_000);
            var created = Eve.Services.Py.FileTimeFromUnixMs(nowMs - 1000);
            long wrapItemId;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                wrapItemId = await itemStore.CreateAsync(connection, transaction,
                    new NewItem(3468, 1, 9_300_000_000 + contractId, ItemFlags.Hangar, Singleton: true), CancellationToken.None);
                await using var seed = new NpgsqlCommand($"""
                    INSERT INTO {contractsSchema}.contract_records
                        (contract_id, issuer_id, issuer_corporation_id, is_corporation_issued,
                         contract_type, status, availability, start_station_id, end_station_id,
                         date_expired_filetime, created_at_filetime, plastic_wrap_item_id, num_days)
                    VALUES ($1, $2, 84, false, 3, 0, 0, $3, 4001, $4, $5, $6, 2)
                    """, connection, transaction);
                seed.Parameters.AddWithValue(contractId);
                seed.Parameters.AddWithValue(issuerId);
                seed.Parameters.AddWithValue(stationId);
                seed.Parameters.AddWithValue(expiry);
                seed.Parameters.AddWithValue(created);
                seed.Parameters.AddWithValue(wrapItemId);
                await seed.ExecuteNonQueryAsync();
                await transaction.CommitAsync();
            }

            var writer = new PersistenceContractWriteModel(source, itemStore, wallets, () => nowMs,
                contractsSchema, events: events);
            StartContractHost(writer);
            var front = await Handshaken(await ConnectAsync());
            var open = Open();
            await front.SendAsync(open);
            _ = await front.ReceiveAsync();
            await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(Packets.CallWithKwargs(
                open, 1, "contractProxy", "AcceptContract", new PyTuple([new PyInt(contractId), PyBool.False]),
                Eve.Services.Py.Dict(("machoVersion", new PyInt(1)))))));

            PyValue? result = null;
            while (result is null)
            {
                var send = Assert.IsType<Send>(await front.ReceiveAsync());
                var response = MarshalCodec.Decode(send.Payload);
                if (response is not PyObject { Args: PyTuple args } || args.Items.Count < 3 ||
                    MachoAddress.Decode(args.Items[2]).CallId != new PyInt(1))
                    continue;
                Assert.Equal(new PyInt(7), args.Items[0]);
                result = Result(response);
            }

            var accepted = Assert.IsType<PyObject>(result);
            var fields = Fields(accepted);
            Assert.Equal(new PyInt(contractId), fields["contractID"]);
            Assert.Equal(new PyInt(3), fields["type"]);
            Assert.Equal(new PyInt(1), fields["status"]);
            Assert.Equal(new PyInt(issuerId), fields["issuerID"]);
            Assert.Equal(new PyInt(42), fields["acceptorID"]);
            Assert.True(((PyLong)fields["dateAccepted"]).Value > 0);

            await using (var state = source.CreateCommand($"SELECT status, acceptor_id, date_accepted_filetime FROM {contractsSchema}.contract_records WHERE contract_id=$1"))
            {
                state.Parameters.AddWithValue(contractId);
                await using var reader = await state.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal((short)1, reader.GetInt16(0));
                Assert.Equal(42L, reader.GetInt64(1));
                Assert.True(reader.GetInt64(2) > 0);
            }
            var movedWrap = await itemStore.GetAsync(wrapItemId, CancellationToken.None);
            Assert.NotNull(movedWrap);
            Assert.Equal((42L, stationId, ItemFlags.Hangar), (movedWrap.OwnerId, movedWrap.LocationId, movedWrap.Flag));
            await using var notification = source.CreateCommand($"SELECT payload->>'name' FROM {eventsSchema}.outbox WHERE topic=$1 AND payload->>'name' <> 'OnItemChange' ORDER BY id");
            notification.Parameters.AddWithValue(ContractNotifications.Topic);
            Assert.Equal("OnContractAccepted", (string?)await notification.ExecuteScalarAsync());
        }
        finally
        {
            foreach (var schema in new[] { contractsSchema, inventorySchema, walletSchema, schedulerSchema, eventsSchema })
            {
                await using var cleanup = source.CreateCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE");
                await cleanup.ExecuteNonQueryAsync();
            }
        }
    }
}
