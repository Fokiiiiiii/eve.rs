using Eve.Data;
using Eve.Host.Persistence;
using Eve.Inventory;
using Eve.Services.Core;
using Eve.Wallet;
using Npgsql;
using Xunit;

namespace Eve.Host.Tests;

public sealed class ContractReadModelTests
{
    [PgFact]
    public async Task Contract_split_persists_both_inventory_changes_with_the_split()
    {
        const long location = 1_000_000_000_001;
        var suffix = Guid.NewGuid().ToString("N");
        var inventorySchema = $"split_i_{suffix}";
        var eventsSchema = $"split_e_{suffix}";
        var schedulerSchema = $"split_s_{suffix}";
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        await PgItemStore.MigrateAsync(source, inventorySchema);
        await Eve.Scheduler.DurableScheduler.MigrateAsync(source, schedulerSchema);
        await Eve.Events.EventBus.MigrateAsync(source, eventsSchema);
        try
        {
            var items = new PgItemStore(source, inventorySchema);
            long itemId, corporateItemId;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                itemId = await items.CreateAsync(connection, transaction,
                    new NewItem(34, 100, location, ItemFlags.Hangar, Quantity: 5), CancellationToken.None);
                corporateItemId = await items.CreateAsync(connection, transaction,
                    new NewItem(34, 200, location, ItemFlags.CorpSAG1, Quantity: 5), CancellationToken.None);
                await transaction.CommitAsync();
            }
            var scheduler = new Eve.Scheduler.DurableScheduler(source, () => 1000, schema: schedulerSchema);
            var events = new Eve.Events.EventBus(source, scheduler, schema: eventsSchema);
            var writer = new PersistenceContractWriteModel(source, items, new WalletTransactions(source), () => 1000, events: events,
                hangarAccess: (_, _, _, _, _, _) => ValueTask.FromResult(false));
            await Assert.ThrowsAsync<ContractUserErrorException>(() => writer.SplitStackAsync(
                corporateItemId, 2, 100, 200, location, true, ItemFlags.CorpSAG1, default).AsTask());
            Assert.Equal(5, (await items.GetAsync(corporateItemId))!.Quantity);
            Assert.True(await writer.SplitStackAsync(itemId, 2, 100, 200, location, false, ItemFlags.Hangar, default));

            var stacks = await new PgItemStore(source, inventorySchema).InLocationAsync(location, 100);
            Assert.Equal(new long[] { 2, 3 }, stacks.Select(item => item.Quantity).Order().ToArray());
            await using var command = source.CreateCommand($"SELECT payload::text FROM {eventsSchema}.outbox WHERE topic=$1");
            command.Parameters.AddWithValue(ContractNotifications.SplitTopic);
            var json = Assert.IsType<string>(await command.ExecuteScalarAsync());
            var payload = System.Text.Json.JsonSerializer.Deserialize<ContractNotifications.SplitPayload>(json,
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
            Assert.NotNull(payload);
            Assert.Equal(100, payload.CharacterId);
            Assert.Equal(2, payload.Changes.Length);
            Assert.Equal((itemId, 5L, 3L), (payload.Changes[0].After.Id, payload.Changes[0].PreviousQuantity, payload.Changes[0].After.Quantity));
            Assert.Equal(2L, payload.Changes[1].After.Quantity);
        }
        finally
        {
            foreach (var schema in new[] { eventsSchema, schedulerSchema, inventorySchema })
            {
                await using var cleanup = source.CreateCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE");
                await cleanup.ExecuteNonQueryAsync();
            }
        }
    }

    [PgFact]
    public async Task Forced_auction_expiry_leaves_the_corporate_winner_to_claim_with_its_bid_wallet_division()
    {
        var schema = $"contract_bid_wallet_{Guid.NewGuid():N}";
        var schedulerSchema = schema + "_jobs";
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        await PersistenceContractReadModel.MigrateAsync(source, schema);
        await Eve.Scheduler.DurableScheduler.MigrateAsync(source, schedulerSchema);
        try
        {
            const long nowMs = 1_800_000_000_000;
            var now = Eve.Services.Py.FileTimeFromUnixMs(nowMs);
            await using (var seed = source.CreateCommand($"""
                WITH auction AS (
                    INSERT INTO {schema}.contract_records
                        (contract_id, issuer_id, contract_type, status, start_station_id, date_expired_filetime, created_at_filetime)
                    VALUES (1, 100, 2, 0, 600, $1, $2) RETURNING contract_id
                )
                INSERT INTO {schema}.contract_bids
                    (contract_id, bidder_id, amount, created_at_filetime, bidder_is_corporation, wallet_account_key)
                SELECT contract_id, 200, 5000, $2, true, 1002 FROM auction;
                """))
            {
                seed.Parameters.AddWithValue(now + TimeSpan.TicksPerDay);
                seed.Parameters.AddWithValue(now - 2);
                await seed.ExecuteNonQueryAsync();
            }
            var jobs = new ContractExpiryJobs(source, new PgItemStore(source, schema),
                new WalletTransactions(source, schema), new Eve.Scheduler.DurableScheduler(source, () => nowMs, schema: schedulerSchema), schema);
            Assert.True(await jobs.ExpireNowAsync(1, nowMs, default));
            await using (var read = source.CreateCommand($"SELECT date_expired_filetime, status, acceptor_id FROM {schema}.contract_records WHERE contract_id = 1"))
            await using (var expired = await read.ExecuteReaderAsync())
            {
                Assert.True(await expired.ReadAsync());
                Assert.Equal((now - 1, (short)0, 0L), (expired.GetInt64(0), expired.GetInt16(1), expired.GetInt64(2)));
            }
            Assert.True(await jobs.ClaimAuctionAsync(1, nowMs, 300, 200, false, true, default));
            await using var record = source.CreateCommand($"""
                SELECT acceptor_id, acceptor_wallet_account_key FROM {schema}.contract_records WHERE contract_id = 1
                """);
            await using var row = await record.ExecuteReaderAsync();
            Assert.True(await row.ReadAsync());
            Assert.Equal((200L, 1002), (row.GetInt64(0), row.GetInt32(1)));
        }
        finally
        {
            await using var cleanup = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema}, {schedulerSchema} CASCADE");
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [PgFact]
    public async Task Login_notices_find_corporation_issues_by_corporation_even_when_another_member_issued_them()
    {
        var schema = $"contract_login_{Guid.NewGuid():N}";
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        try
        {
            await PersistenceContractReadModel.MigrateAsync(source, schema);
            await using var seed = source.CreateCommand($"""
                INSERT INTO {schema}.contract_records
                    (contract_id, issuer_id, issuer_corporation_id, is_corporation_issued, contract_type,
                     status, start_station_id, date_expired_filetime, created_at_filetime)
                VALUES (1, 101, 200, true, 1, 0, 600, 99, 1),
                       (2, 101, 300, true, 1, 0, 600, 99, 1),
                       (3, 101, 200, false, 1, 0, 600, 99, 1);
                """);
            await seed.ExecuteNonQueryAsync();
            var login = await new PersistenceContractReadModel(source, schema).GetLoginInfoAsync(100, 200, 0, 100, CancellationToken.None);
            Assert.Equal(new ContractNeedsAttentionRow(1, 1), Assert.Single(login.NeedsAttention));
            await using var index = source.CreateCommand($"SELECT to_regclass('{schema}.contract_records_corporation_issuer') IS NOT NULL");
            Assert.Equal(true, await index.ExecuteScalarAsync());
        }
        finally
        {
            await using var cleanup = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task Dismissed_contract_notifications_stay_hidden_after_reopening_the_read_model()
    {
        var connectionString = Environment.GetEnvironmentVariable("EVE_PG_URL")
            ?? throw new InvalidOperationException("EVE_PG_URL must name the assigned PostgreSQL lane");
        var suffix = Guid.NewGuid().ToString("N");
        var contractsSchema = $"contract_dismiss_{suffix}";
        await using var source = NpgsqlDataSource.Create(PgConnection.ToConnectionString(connectionString));
        await PersistenceContractReadModel.MigrateAsync(source, contractsSchema);
        var nowMs = 1_800_000_000_000L;
        var nowFileTime = Eve.Services.Py.FileTimeFromUnixMs(nowMs);
        await using (var seed = source.CreateCommand($"""
            INSERT INTO {contractsSchema}.contract_records
                (contract_id, issuer_id, issuer_corporation_id, is_corporation_issued, contract_type,
                 status, start_station_id, date_expired_filetime, created_at_filetime)
            VALUES
                (1, 100, 200, false, 1, 0, 600, $1, $2),
                (2, 100, 200, true, 2, 0, 600, $1, $2)
            """))
        {
            seed.Parameters.AddWithValue(nowFileTime - 1);
            seed.Parameters.AddWithValue(nowFileTime - 100);
            await seed.ExecuteNonQueryAsync();
        }

        var writer = new PersistenceContractWriteModel(source, new PgItemStore(source, $"contract_dismiss_items_{suffix}"),
            new WalletTransactions(source, $"contract_dismiss_wallet_{suffix}"), () => nowMs, contractsSchema);
        Assert.True(await writer.DismissNotificationAsync(1, 100, 200, false, false, CancellationToken.None));
        Assert.True(await writer.DismissNotificationAsync(2, 100, 200, true, true, CancellationToken.None));
        Assert.True(await writer.DismissNotificationAsync(1, 100, 200, false, false, CancellationToken.None));

        var reopened = new PersistenceContractReadModel(source, contractsSchema);
        var login = await reopened.GetLoginInfoAsync(100, 200, 0, nowFileTime, CancellationToken.None);
        Assert.Empty(login.NeedsAttention);
        Assert.Empty((await reopened.GetMyExpiredContractListAsync(100, 200, false, nowFileTime, CancellationToken.None)).Contracts);
        Assert.Empty((await reopened.GetMyExpiredContractListAsync(100, 200, true, nowFileTime, CancellationToken.None)).Contracts);
        Assert.Empty((await reopened.GetContractListForOwnerAsync(
            100, 200, 100, -1, 0, null, 100, null, nowFileTime, CancellationToken.None)).Contracts);
        Assert.Empty((await reopened.GetContractListForOwnerAsync(
            100, 200, 200, -1, 0, null, 100, null, nowFileTime, CancellationToken.None)).Contracts);
    }

    [PgFact]
    public async Task Item_exchange_creation_stages_stack_and_wallet_charges_in_one_transaction()
    {
        var connectionString = Environment.GetEnvironmentVariable("EVE_PG_URL")
            ?? throw new InvalidOperationException("EVE_PG_URL must name the assigned PostgreSQL lane");
        var suffix = Guid.NewGuid().ToString("N");
        var contractsSchema = $"contract_write_{suffix}";
        var inventorySchema = $"contract_items_{suffix}";
        var walletSchema = $"contract_wallet_{suffix}";
        var schedulerSchema = $"contract_scheduler_{suffix}";
        var eventsSchema = $"contract_events_{suffix}";
        await using var source = NpgsqlDataSource.Create(PgConnection.ToConnectionString(connectionString));
        await PersistenceContractReadModel.MigrateAsync(source, contractsSchema);
        await PgItemStore.MigrateAsync(source, inventorySchema);
        await PgWalletStore.MigrateAsync(source, walletSchema);
        await Eve.Scheduler.DurableScheduler.MigrateAsync(source, schedulerSchema);
        await Eve.Events.EventBus.MigrateAsync(source, eventsSchema);
        var scheduler = new Eve.Scheduler.DurableScheduler(source, () => 1_800_000_000_000, schema: schedulerSchema);
        var events = new Eve.Events.EventBus(source, scheduler, schema: eventsSchema);
        try
        {
            var itemStore = new PgItemStore(source, inventorySchema);
            var wallets = new WalletTransactions(source, walletSchema);
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await wallets.EnsureAsync(connection, transaction, 100);
                await using var seed = new NpgsqlCommand($"UPDATE {walletSchema}.balances SET isk=1000 WHERE owner_id=100 AND account_key=1000", connection, transaction);
                await seed.ExecuteNonQueryAsync();
                await transaction.CommitAsync();
            }
            long itemId;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                itemId = await itemStore.CreateAsync(connection, transaction,
                    new NewItem(34, 100, 600, ItemFlags.Hangar, Quantity: 5), CancellationToken.None);
                await transaction.CommitAsync();
            }

            var writer = new PersistenceContractWriteModel(source, itemStore, wallets, () => 1_800_000_000_000, contractsSchema, events: events);
            var created = await writer.CreateItemExchangeAsync(new Eve.Services.Core.CreateItemExchangeRequest(
                IssuerCharacterId: 100,
                IssuerCorporationId: 200,
                IsCorporationIssued: false,
                StartStationId: 600,
                StartStationDivision: ItemFlags.Hangar,
                Availability: 0,
                AssigneeId: 0,
                ExpiryMinutes: 1440,
                Price: 100,
                Reward: 50,
                BrokerFee: 1,
                Deposit: 1,
                SalesTax: 1,
                WalletAccountKey: 1000,
                Title: "Test exchange",
                Description: "",
                OutstandingLimit: 500,
                Items: [new Eve.Services.Core.ContractOfferedItem(itemId, 2)]), CancellationToken.None);

            Assert.Single(created.EscrowItemIds);
            var sourceItem = await itemStore.GetAsync(itemId, CancellationToken.None);
            Assert.NotNull(sourceItem);
            Assert.Equal(3, sourceItem.Quantity);
            var escrowItem = await itemStore.GetAsync(created.EscrowItemIds[0], CancellationToken.None);
            Assert.NotNull(escrowItem);
            Assert.Equal((long)1, escrowItem.OwnerId);
            Assert.Equal(9_300_000_000 + created.ContractId, escrowItem.LocationId);
            Assert.Equal(2, escrowItem.Quantity);
            await using (var read = source.CreateCommand($"SELECT contract_type, price_isk, reward_escrow, collateral_isk, end_station_id, num_days FROM {contractsSchema}.contract_records WHERE contract_id=$1"))
            {
                read.Parameters.AddWithValue(created.ContractId);
                await using var reader = await read.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal((short)1, reader.GetInt16(0));
                Assert.Equal(100m, reader.GetDecimal(1));
                Assert.Equal(50m, reader.GetDecimal(2));
                Assert.Equal(0m, reader.GetDecimal(3));
                Assert.Equal(0L, reader.GetInt64(4));
                Assert.Equal(0, reader.GetInt32(5));
            }
            Assert.Equal(947m, await wallets.AccountBalanceAsync(new WalletAccount(100), CancellationToken.None));
            var creationJournal = await wallets.JournalForAccountAsync(100, 1000, cancellationToken: CancellationToken.None);
            Assert.Equal("Contract broker's fee", Assert.Single(creationJournal,
                entry => entry.RefTypeId == 72 && entry.ReferenceId == created.ContractId).Reason);
            Assert.Equal("Contract sales tax", Assert.Single(creationJournal,
                entry => entry.RefTypeId == 73 && entry.ReferenceId == created.ContractId).Reason);
            Assert.Equal("Contract deposit", Assert.Single(creationJournal,
                entry => entry.RefTypeId == 74 && entry.ReferenceId == created.ContractId).Reason);
            await using (var journal = source.CreateCommand($"SELECT count(*) FROM {walletSchema}.journal WHERE operation_key LIKE $1"))
            {
                journal.Parameters.AddWithValue($"contract:{created.ContractId}:create:%");
                Assert.Equal(4L, (long)(await journal.ExecuteScalarAsync())!);
            }
            await using (var notices = source.CreateCommand($"SELECT payload->>'name' FROM {eventsSchema}.outbox WHERE topic = $1 AND payload->>'name' <> 'OnItemChange' ORDER BY id"))
            {
                notices.Parameters.AddWithValue(Eve.Host.Persistence.ContractNotifications.Topic);
                Assert.Equal("OnContractCreated", (string?)await notices.ExecuteScalarAsync());
            }

            long foreignItemId;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                foreignItemId = await itemStore.CreateAsync(connection, transaction,
                    new NewItem(34, 101, 600, ItemFlags.Hangar, Quantity: 1), CancellationToken.None);
                await transaction.CommitAsync();
            }
            await Assert.ThrowsAsync<Eve.Services.Core.ContractUserErrorException>(() => writer.CreateItemExchangeAsync(
                new Eve.Services.Core.CreateItemExchangeRequest(
                    IssuerCharacterId: 100,
                    IssuerCorporationId: 200,
                    IsCorporationIssued: false,
                    StartStationId: 600,
                    StartStationDivision: ItemFlags.Hangar,
                    Availability: 0,
                    AssigneeId: 0,
                    ExpiryMinutes: 1440,
                    Price: 10,
                    Reward: 0,
                    BrokerFee: 1,
                    Deposit: 0,
                    SalesTax: 0,
                    WalletAccountKey: 1000,
                    Title: "Foreign item",
                    Description: "",
                    OutstandingLimit: 500,
                    Items: [new Eve.Services.Core.ContractOfferedItem(foreignItemId, 1)]), CancellationToken.None).AsTask());
            Assert.Equal(947m, await wallets.AccountBalanceAsync(new WalletAccount(100), CancellationToken.None));
            Assert.Equal((long)101, (await itemStore.GetAsync(foreignItemId, CancellationToken.None))!.OwnerId);
            await using (var read = source.CreateCommand($"SELECT count(*) FROM {contractsSchema}.contract_records"))
                Assert.Equal(1L, (long)(await read.ExecuteScalarAsync())!);

            await Assert.ThrowsAsync<Eve.Services.Core.ContractUserErrorException>(() => writer.CreateItemExchangeAsync(
                new Eve.Services.Core.CreateItemExchangeRequest(
                    IssuerCharacterId: 100,
                    IssuerCorporationId: 200,
                    IsCorporationIssued: false,
                    StartStationId: 600,
                    StartStationDivision: ItemFlags.Hangar,
                    Availability: 0,
                    AssigneeId: 0,
                    ExpiryMinutes: 1440,
                    Price: 10,
                    Reward: 0,
                    BrokerFee: 1,
                    Deposit: 0,
                    SalesTax: 0,
                    WalletAccountKey: 1000,
                    Title: "Rollback exchange",
                    Description: "",
                    OutstandingLimit: 500,
                    Items: [new Eve.Services.Core.ContractOfferedItem(itemId, 5)]), CancellationToken.None).AsTask());
            Assert.Equal(947m, await wallets.AccountBalanceAsync(new WalletAccount(100), CancellationToken.None));
            await using (var read = source.CreateCommand($"SELECT count(*) FROM {contractsSchema}.contract_records"))
                Assert.Equal(1L, (long)(await read.ExecuteScalarAsync())!);
            Assert.Equal(3, (await itemStore.GetAsync(itemId, CancellationToken.None))!.Quantity);

            await Assert.ThrowsAsync<InsufficientFundsException>(() => writer.CreateItemExchangeAsync(
                new Eve.Services.Core.CreateItemExchangeRequest(
                    IssuerCharacterId: 100,
                    IssuerCorporationId: 200,
                    IsCorporationIssued: false,
                    StartStationId: 600,
                    StartStationDivision: ItemFlags.Hangar,
                    Availability: 0,
                    AssigneeId: 0,
                    ExpiryMinutes: 1440,
                    Price: 10,
                    Reward: 10_000,
                    BrokerFee: 1,
                    Deposit: 0,
                    SalesTax: 0,
                    WalletAccountKey: 1000,
                    Title: "Insufficient balance",
                    Description: "",
                    OutstandingLimit: 500,
                    Items: [new Eve.Services.Core.ContractOfferedItem(itemId, 1)]), CancellationToken.None).AsTask());
            Assert.Equal(947m, await wallets.AccountBalanceAsync(new WalletAccount(100), CancellationToken.None));
            Assert.Equal(3, (await itemStore.GetAsync(itemId, CancellationToken.None))!.Quantity);
            await using (var notices = source.CreateCommand($"SELECT count(*) FROM {eventsSchema}.outbox WHERE topic = $1 AND payload->>'name' <> 'OnItemChange'"))
            {
                notices.Parameters.AddWithValue(Eve.Host.Persistence.ContractNotifications.Topic);
                Assert.Equal(1L, (long)(await notices.ExecuteScalarAsync())!);
            }
            await using (var read = source.CreateCommand($"SELECT count(*) FROM {contractsSchema}.contract_records"))
                Assert.Equal(1L, (long)(await read.ExecuteScalarAsync())!);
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

    [PgFact]
    public async Task Item_exchange_acceptance_transfers_requested_and_offered_items_and_settles_wallet_legs_atomically()
    {
        var connectionString = Environment.GetEnvironmentVariable("EVE_PG_URL")
            ?? throw new InvalidOperationException("EVE_PG_URL must name the assigned PostgreSQL lane");
        var suffix = Guid.NewGuid().ToString("N");
        var contractsSchema = $"contract_accept_{suffix}";
        var inventorySchema = $"contract_accept_items_{suffix}";
        var walletSchema = $"contract_accept_wallet_{suffix}";
        await using var source = NpgsqlDataSource.Create(PgConnection.ToConnectionString(connectionString));
        await PersistenceContractReadModel.MigrateAsync(source, contractsSchema);
        await PgItemStore.MigrateAsync(source, inventorySchema);
        await PgWalletStore.MigrateAsync(source, walletSchema);
        try
        {
            var itemStore = new PgItemStore(source, inventorySchema);
            var wallets = new WalletTransactions(source, walletSchema);
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await wallets.EnsureAsync(connection, transaction, 100);
                await wallets.EnsureAsync(connection, transaction, 300);
                await using var seed = new NpgsqlCommand($"UPDATE {walletSchema}.balances SET isk=1000 WHERE account_key=1000", connection, transaction);
                await seed.ExecuteNonQueryAsync();
                await transaction.CommitAsync();
            }
            long offeredId;
            long requestedId;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                offeredId = await itemStore.CreateAsync(connection, transaction,
                    new NewItem(34, 100, 600, ItemFlags.Hangar, Quantity: 2), CancellationToken.None);
                requestedId = await itemStore.CreateAsync(connection, transaction,
                    new NewItem(35, 300, 600, ItemFlags.Hangar, Quantity: 5), CancellationToken.None);
                await transaction.CommitAsync();
            }

            var writer = new PersistenceContractWriteModel(source, itemStore, wallets, () => 1_800_000_000_000, contractsSchema);
            var created = await writer.CreateContractAsync(new Eve.Services.Core.CreateItemExchangeRequest(
                IssuerCharacterId: 100,
                IssuerCorporationId: 200,
                IsCorporationIssued: false,
                StartStationId: 600,
                StartStationDivision: ItemFlags.Hangar,
                Availability: 0,
                AssigneeId: 0,
                ExpiryMinutes: 1440,
                Price: 100,
                Reward: 50,
                BrokerFee: 0,
                Deposit: 100,
                SalesTax: 0,
                WalletAccountKey: 1000,
                Title: "Exchange",
                Description: "",
                OutstandingLimit: 500,
                Items: [new Eve.Services.Core.ContractOfferedItem(offeredId, 2)],
                RequestedItems: [new Eve.Services.Core.ContractRequestedItem(35, 3)]), CancellationToken.None);

            var results = await Task.WhenAll(
                writer.AcceptItemExchangeAsync(created.ContractId, 300, 400, 0, false, 1000, CancellationToken.None).AsTask(),
                writer.AcceptItemExchangeAsync(created.ContractId, 300, 400, 0, false, 1000, CancellationToken.None).AsTask());
            foreach (var accepted in results)
                Assert.Equal((created.ContractId, (short)1, (short)4, 300L), (accepted.ContractId, accepted.Type, accepted.Status, accepted.AcceptorId));
            Assert.Equal(1050m, await wallets.AccountBalanceAsync(new WalletAccount(100), CancellationToken.None));
            Assert.Equal(950m, await wallets.AccountBalanceAsync(new WalletAccount(300), CancellationToken.None));
            var issuerJournal = await wallets.JournalForAccountAsync(100, 1000, cancellationToken: CancellationToken.None);
            var acceptorJournal = await wallets.JournalForAccountAsync(300, 1000, cancellationToken: CancellationToken.None);
            var payment = Assert.Single(issuerJournal,
                entry => entry.OperationKey == $"contract:{created.ContractId}:accept:price-credit:0");
            var debit = Assert.Single(acceptorJournal,
                entry => entry.OperationKey == $"contract:{created.ContractId}:accept:price-debit:0");
            var reward = Assert.Single(acceptorJournal,
                entry => entry.OperationKey == $"contract:{created.ContractId}:accept:reward:0");
            var depositRefund = Assert.Single(issuerJournal,
                entry => entry.OperationKey == $"contract:{created.ContractId}:accept:deposit-return:0");
            Assert.Equal((71, 100m, (long?)created.ContractId), (payment.RefTypeId, payment.Amount, payment.ReferenceId));
            Assert.Equal((71, -100m, (long?)created.ContractId), (debit.RefTypeId, debit.Amount, debit.ReferenceId));
            Assert.Equal((68, 50m, (long?)created.ContractId), (reward.RefTypeId, reward.Amount, reward.ReferenceId));
            Assert.Equal((82, 100m, (long?)created.ContractId, "Contract deposit returned"),
                (depositRefund.RefTypeId, depositRefund.Amount, depositRefund.ReferenceId, depositRefund.Reason));
            await using (var movements = source.CreateCommand($"SELECT COALESCE(sum(amount), 0) FROM {walletSchema}.journal WHERE operation_key LIKE $1"))
            {
                movements.Parameters.AddWithValue($"contract:{created.ContractId}:%");
                Assert.Equal(0m, (decimal)(await movements.ExecuteScalarAsync())!);
            }
            var offered = await itemStore.GetAsync(created.EscrowItemIds.Single(), CancellationToken.None);
            Assert.NotNull(offered);
            Assert.Equal((300L, 600L, ItemFlags.Hangar), (offered.OwnerId, offered.LocationId, offered.Flag));
            var requested = await itemStore.GetAsync(requestedId, CancellationToken.None);
            Assert.NotNull(requested);
            Assert.Equal((300L, 600L, ItemFlags.Hangar), (requested.OwnerId, requested.LocationId, requested.Flag));
            Assert.Equal(2, requested.Quantity);
            await using var delivered = source.CreateCommand($"SELECT COALESCE(sum(quantity), 0)::bigint FROM {inventorySchema}.items WHERE owner_id=100 AND location_id=600 AND type_id=35 AND flag=4");
            Assert.Equal(3L, (long)(await delivered.ExecuteScalarAsync())!);
            await using var read = source.CreateCommand($"SELECT status, acceptor_id, date_accepted_filetime, reward_isk, reward_escrow FROM {contractsSchema}.contract_records WHERE contract_id=$1");
            read.Parameters.AddWithValue(created.ContractId);
            await using var reader = await read.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal((short)4, reader.GetInt16(0));
            Assert.Equal(300L, reader.GetInt64(1));
            Assert.True(reader.GetInt64(2) > 0);
            Assert.Equal(50m, reader.GetDecimal(3));
            Assert.Equal(0m, reader.GetDecimal(4));
            await reader.DisposeAsync();
            await using var catalog = source.CreateCommand($"""
                CREATE TABLE {contractsSchema}.types (key text PRIMARY KEY, doc jsonb NOT NULL);
                CREATE TABLE {contractsSchema}.groups (key text PRIMARY KEY, doc jsonb NOT NULL);
                """);
            await catalog.ExecuteNonQueryAsync();
            var escrowSummary = await new PersistenceContractReadModel(source, contractsSchema, sdeSchema: contractsSchema)
                .GetMyContractEscrowAsync(100, 200, CancellationToken.None);
            Assert.Equal((0m, 0m), (escrowSummary.IskEscrow, escrowSummary.ItemsEscrow));
            await using var crate = source.CreateCommand($"SELECT count(*) FROM {contractsSchema}.contract_items WHERE contract_id=$1 AND in_crate");
            crate.Parameters.AddWithValue(created.ContractId);
            Assert.Equal(0L, (long)(await crate.ExecuteScalarAsync())!);

            long privateItemId;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                privateItemId = await itemStore.CreateAsync(connection, transaction,
                    new NewItem(34, 100, 600, ItemFlags.Hangar, Quantity: 1), CancellationToken.None);
                await transaction.CommitAsync();
            }
            var privateContract = await writer.CreateContractAsync(new Eve.Services.Core.CreateItemExchangeRequest(
                IssuerCharacterId: 100,
                IssuerCorporationId: 200,
                IsCorporationIssued: false,
                StartStationId: 600,
                StartStationDivision: ItemFlags.Hangar,
                Availability: 1,
                AssigneeId: 300,
                ExpiryMinutes: 1440,
                Price: 0,
                Reward: 0,
                BrokerFee: 0,
                Deposit: 0,
                SalesTax: 0,
                WalletAccountKey: 1000,
                Title: "Private zero-deposit exchange",
                Description: "",
                OutstandingLimit: 500,
                Items: [new Eve.Services.Core.ContractOfferedItem(privateItemId, 1)]), CancellationToken.None);
            await writer.AcceptItemExchangeAsync(privateContract.ContractId, 300, 400, 0, false, 1000, CancellationToken.None);
            await using var noDepositRefund = source.CreateCommand($"SELECT count(*) FROM {walletSchema}.journal WHERE reference_id = $1 AND ref_type_id = 82");
            noDepositRefund.Parameters.AddWithValue(privateContract.ContractId);
            Assert.Equal(0L, (long)(await noDepositRefund.ExecuteScalarAsync())!);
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

    [PgFact]
    public async Task Corporation_item_exchange_acceptance_returns_the_deposit_to_its_issuer_wallet_once()
    {
        var connectionString = Environment.GetEnvironmentVariable("EVE_PG_URL")
            ?? throw new InvalidOperationException("EVE_PG_URL must name the assigned PostgreSQL lane");
        var suffix = Guid.NewGuid().ToString("N");
        var contractsSchema = $"contract_corp_accept_{suffix}";
        var inventorySchema = $"contract_corp_accept_items_{suffix}";
        var walletSchema = $"contract_corp_accept_wallet_{suffix}";
        await using var source = NpgsqlDataSource.Create(PgConnection.ToConnectionString(connectionString));
        await PersistenceContractReadModel.MigrateAsync(source, contractsSchema);
        await PgItemStore.MigrateAsync(source, inventorySchema);
        await PgWalletStore.MigrateAsync(source, walletSchema);
        try
        {
            var itemStore = new PgItemStore(source, inventorySchema);
            var wallets = new WalletTransactions(source, walletSchema);
            long itemId;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await wallets.EnsureAsync(connection, transaction, 200);
                await wallets.EnsureAsync(connection, transaction, 300);
                await using (var seed = new NpgsqlCommand($"UPDATE {walletSchema}.balances SET isk = 10000 WHERE owner_id = 200 AND account_key = 1002", connection, transaction))
                    await seed.ExecuteNonQueryAsync();
                await using (var seed = new NpgsqlCommand($"UPDATE {walletSchema}.balances SET isk = 10000 WHERE owner_id = 300 AND account_key = 1000", connection, transaction))
                    await seed.ExecuteNonQueryAsync();
                itemId = await itemStore.CreateAsync(connection, transaction,
                    new NewItem(34, 200, 600, 117, Quantity: 1), CancellationToken.None);
                await transaction.CommitAsync();
            }

            var writer = new PersistenceContractWriteModel(source, itemStore, wallets,
                () => 1_800_000_000_000, contractsSchema,
                hangarAccess: (_, _, _, _, _, _) => ValueTask.FromResult(true));
            var created = await writer.CreateContractAsync(new Eve.Services.Core.CreateItemExchangeRequest(
                IssuerCharacterId: 100,
                IssuerCorporationId: 200,
                IsCorporationIssued: true,
                StartStationId: 600,
                StartStationDivision: 117,
                Availability: 0,
                AssigneeId: 0,
                ExpiryMinutes: 1440,
                Price: 1000,
                Reward: 0,
                BrokerFee: 2,
                Deposit: 200,
                SalesTax: 3,
                WalletAccountKey: 1002,
                Title: "Corporation exchange deposit",
                Description: "",
                OutstandingLimit: 500,
                Items: [new Eve.Services.Core.ContractOfferedItem(itemId, 1)]), CancellationToken.None);

            await writer.AcceptItemExchangeAsync(created.ContractId, 300, 400, 0, false, 1000, CancellationToken.None);
            await writer.AcceptItemExchangeAsync(created.ContractId, 300, 400, 0, false, 1000, CancellationToken.None);

            var issuerJournal = await wallets.JournalForAccountAsync(200, 1002, cancellationToken: CancellationToken.None);
            var brokerFee = Assert.Single(issuerJournal, entry => entry.RefTypeId == 80 && entry.ReferenceId == created.ContractId);
            var salesTax = Assert.Single(issuerJournal, entry => entry.RefTypeId == 73 && entry.ReferenceId == created.ContractId);
            var deposit = Assert.Single(issuerJournal, entry => entry.RefTypeId == 81 && entry.ReferenceId == created.ContractId);
            var depositRefund = Assert.Single(issuerJournal,
                entry => entry.OperationKey == $"contract:{created.ContractId}:accept:deposit-return:0");
            Assert.Equal((-2m, "Contract broker's fee"), (brokerFee.Amount, brokerFee.Reason));
            Assert.Equal((-3m, "Contract sales tax"), (salesTax.Amount, salesTax.Reason));
            Assert.Equal((-200m, "Contract deposit"), (deposit.Amount, deposit.Reason));
            Assert.Equal((200L, 1002, 82, 200m, (long?)created.ContractId, "Contract deposit returned"),
                (depositRefund.OwnerId, depositRefund.AccountKey, depositRefund.RefTypeId, depositRefund.Amount,
                    depositRefund.ReferenceId, depositRefund.Reason));
            Assert.Equal(10_995m, await wallets.AccountBalanceAsync(new WalletAccount(200, 1002), CancellationToken.None));
            Assert.Equal(9_000m, await wallets.AccountBalanceAsync(new WalletAccount(300, 1000), CancellationToken.None));
            await using var movements = source.CreateCommand($"SELECT COALESCE(sum(amount), 0) FROM {walletSchema}.journal WHERE operation_key LIKE $1");
            movements.Parameters.AddWithValue($"contract:{created.ContractId}:%");
            Assert.Equal(-5m, (decimal)(await movements.ExecuteScalarAsync())!);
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
    public async Task Auction_buyout_escrows_the_bid_until_issuer_and_winner_claims()
    {
        var connectionString = Environment.GetEnvironmentVariable("EVE_PG_URL")
            ?? throw new InvalidOperationException("EVE_PG_URL must name the assigned PostgreSQL lane");
        var suffix = Guid.NewGuid().ToString("N");
        var contractsSchema = $"contract_bid_{suffix}";
        var inventorySchema = $"contract_bid_items_{suffix}";
        var walletSchema = $"contract_bid_wallet_{suffix}";
        var schedulerSchema = $"contract_bid_scheduler_{suffix}";
        await using var source = NpgsqlDataSource.Create(PgConnection.ToConnectionString(connectionString));
        await PersistenceContractReadModel.MigrateAsync(source, contractsSchema);
        await PgItemStore.MigrateAsync(source, inventorySchema);
        await PgWalletStore.MigrateAsync(source, walletSchema);
        await Eve.Scheduler.DurableScheduler.MigrateAsync(source, schedulerSchema);
        try
        {
            var itemStore = new PgItemStore(source, inventorySchema);
            var wallets = new WalletTransactions(source, walletSchema);
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                foreach (var owner in new long[] { 100, 300, 400 })
                    await wallets.EnsureAsync(connection, transaction, owner);
                await using var seed = new NpgsqlCommand($"UPDATE {walletSchema}.balances SET isk=50000 WHERE account_key=1000", connection, transaction);
                await seed.ExecuteNonQueryAsync();
                await transaction.CommitAsync();
            }
            long itemId;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                itemId = await itemStore.CreateAsync(connection, transaction,
                    new NewItem(34, 100, 600, ItemFlags.Hangar, Quantity: 2), CancellationToken.None);
                await transaction.CommitAsync();
            }
            var nowMs = 1_800_000_000_000L;
            var scheduler = new Eve.Scheduler.DurableScheduler(source, () => nowMs, schema: schedulerSchema);
            var expiryJobs = new ContractExpiryJobs(source, itemStore, wallets, scheduler, contractsSchema);
            var writer = new PersistenceContractWriteModel(source, itemStore, wallets, () => nowMs, contractsSchema,
                expiryJobs);
            var created = await writer.CreateContractAsync(new Eve.Services.Core.CreateItemExchangeRequest(
                IssuerCharacterId: 100,
                IssuerCorporationId: 200,
                IsCorporationIssued: false,
                StartStationId: 600,
                StartStationDivision: ItemFlags.Hangar,
                Availability: 0,
                AssigneeId: 0,
                ExpiryMinutes: 1440,
                Price: 10000,
                Reward: 0,
                BrokerFee: 0,
                Deposit: 0,
                SalesTax: 0,
                WalletAccountKey: 1000,
                Title: "Auction",
                Description: "",
                OutstandingLimit: 500,
                Items: [new Eve.Services.Core.ContractOfferedItem(itemId, 2)],
                ContractType: 2,
                Collateral: 20000), CancellationToken.None);

            Assert.True(await writer.PlaceBidAsync(created.ContractId, 300, 301, 0, false, 1000, 10000, CancellationToken.None));
            Assert.True(await writer.PlaceBidAsync(created.ContractId, 400, 401, 0, false, 1000, 20000, CancellationToken.None));

            Assert.Equal(50000m, await wallets.AccountBalanceAsync(new WalletAccount(100), CancellationToken.None));
            Assert.Equal(50000m, await wallets.AccountBalanceAsync(new WalletAccount(300), CancellationToken.None));
            Assert.Equal(30000m, await wallets.AccountBalanceAsync(new WalletAccount(400), CancellationToken.None));
            var escrowedItem = await itemStore.GetAsync(created.EscrowItemIds.Single(), CancellationToken.None);
            Assert.NotNull(escrowedItem);
            Assert.Equal(1L, escrowedItem.OwnerId);
            await using var read = source.CreateCommand($"SELECT status, acceptor_id, reward_isk, reward_escrow FROM {contractsSchema}.contract_records WHERE contract_id=$1");
            read.Parameters.AddWithValue(created.ContractId);
            await using var reader = await read.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal((short)0, reader.GetInt16(0));
            Assert.Equal(0L, reader.GetInt64(1));
            Assert.Equal(0m, reader.GetDecimal(2));
            Assert.Equal(0m, reader.GetDecimal(3));
            await reader.DisposeAsync();
            await using var bids = source.CreateCommand($"SELECT bidder_id, amount, is_refunded FROM {contractsSchema}.contract_bids WHERE contract_id=$1 ORDER BY bid_id");
            bids.Parameters.AddWithValue(created.ContractId);
            await using var bidReader = await bids.ExecuteReaderAsync();
            Assert.True(await bidReader.ReadAsync());
            Assert.Equal((300L, 10000m, true), (bidReader.GetInt64(0), bidReader.GetDecimal(1), bidReader.GetBoolean(2)));
            Assert.True(await bidReader.ReadAsync());
            Assert.Equal((400L, 20000m, false), (bidReader.GetInt64(0), bidReader.GetDecimal(1), bidReader.GetBoolean(2)));
            Assert.False(await bidReader.ReadAsync());

            Assert.True(await writer.FinishAuctionAsync(created.ContractId, 100, 200, true, false, CancellationToken.None));
            Assert.Equal(60000m, await wallets.AccountBalanceAsync(new WalletAccount(100), CancellationToken.None));
            Assert.Equal(1L, (await itemStore.GetAsync(created.EscrowItemIds.Single(), CancellationToken.None))!.OwnerId);
            await using (var issuerClaim = source.CreateCommand(
                $"SELECT status FROM {contractsSchema}.contract_records WHERE contract_id=$1"))
            {
                issuerClaim.Parameters.AddWithValue(created.ContractId);
                Assert.Equal((short)2, (short)(await issuerClaim.ExecuteScalarAsync())!);
            }

            Assert.True(await writer.FinishAuctionAsync(created.ContractId, 400, 401, false, false, CancellationToken.None));
            var deliveredItem = await itemStore.GetAsync(created.EscrowItemIds.Single(), CancellationToken.None);
            Assert.NotNull(deliveredItem);
            Assert.Equal((400L, 600L, ItemFlags.Hangar),
                (deliveredItem.OwnerId, deliveredItem.LocationId, deliveredItem.Flag));
            Assert.Equal(30000m, await wallets.AccountBalanceAsync(new WalletAccount(400), CancellationToken.None));
            Assert.Equal(60000m, await wallets.AccountBalanceAsync(new WalletAccount(100), CancellationToken.None));
            await using var finished = source.CreateCommand(
                $"SELECT status, acceptor_id FROM {contractsSchema}.contract_records WHERE contract_id=$1");
            finished.Parameters.AddWithValue(created.ContractId);
            await using var finishedReader = await finished.ExecuteReaderAsync();
            Assert.True(await finishedReader.ReadAsync());
            Assert.Equal((short)4, finishedReader.GetInt16(0));
            Assert.Equal(400L, finishedReader.GetInt64(1));
        }
        finally
        {
            foreach (var schema in new[] { contractsSchema, inventorySchema, walletSchema, schedulerSchema })
            {
                await using var cleanup = source.CreateCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE");
                await cleanup.ExecuteNonQueryAsync();
            }
        }
    }

    [Fact]
    public async Task Corporation_auction_uses_its_selected_wallet_division_and_contract_journal_refs()
    {
        var connectionString = Environment.GetEnvironmentVariable("EVE_PG_URL")
            ?? throw new InvalidOperationException("EVE_PG_URL must name the assigned PostgreSQL lane");
        var suffix = Guid.NewGuid().ToString("N");
        var contractsSchema = $"contract_corp_auction_{suffix}";
        var inventorySchema = $"contract_corp_auction_items_{suffix}";
        var walletSchema = $"contract_corp_auction_wallet_{suffix}";
        await using var source = NpgsqlDataSource.Create(PgConnection.ToConnectionString(connectionString));
        await PersistenceContractReadModel.MigrateAsync(source, contractsSchema);
        await PgItemStore.MigrateAsync(source, inventorySchema);
        await PgWalletStore.MigrateAsync(source, walletSchema);
        try
        {
            var itemStore = new PgItemStore(source, inventorySchema);
            var wallets = new WalletTransactions(source, walletSchema);
            long itemId;
            long splitStackId;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await wallets.EnsureAsync(connection, transaction, 200);
                await wallets.EnsureAsync(connection, transaction, 300);
                await using (var seed = new NpgsqlCommand($"UPDATE {walletSchema}.balances SET isk = 1000000 WHERE owner_id = 200 AND account_key = 1002", connection, transaction))
                    await seed.ExecuteNonQueryAsync();
                await using (var seed = new NpgsqlCommand($"UPDATE {walletSchema}.balances SET isk = 20000 WHERE owner_id = 300 AND account_key = 1003", connection, transaction))
                    await seed.ExecuteNonQueryAsync();
                itemId = await itemStore.CreateAsync(connection, transaction,
                    new NewItem(34, 200, 600, 117, Quantity: 1), CancellationToken.None);
                splitStackId = await itemStore.CreateAsync(connection, transaction,
                    new NewItem(35, 200, 600, 118, Quantity: 5), CancellationToken.None);
                await transaction.CommitAsync();
            }

            var writer = new PersistenceContractWriteModel(source, itemStore, wallets,
                () => 1_800_000_000_000, contractsSchema,
                hangarAccess: (_, _, _, _, _, _) => ValueTask.FromResult(true));
            var created = await writer.CreateContractAsync(new CreateItemExchangeRequest(
                IssuerCharacterId: 100,
                IssuerCorporationId: 200,
                IsCorporationIssued: true,
                StartStationId: 600,
                StartStationDivision: 117,
                Availability: 0,
                AssigneeId: 0,
                ExpiryMinutes: 1440,
                Price: 10_000,
                Reward: 0,
                BrokerFee: 10_000,
                Deposit: 100_000,
                SalesTax: 0,
                WalletAccountKey: 1002,
                Title: "Corporation auction division",
                Description: "",
                OutstandingLimit: 500,
                Items: [new ContractOfferedItem(itemId, 1)],
                ContractType: 2,
                AuctionAccountingLevel: 4), CancellationToken.None);

            Assert.True(await writer.SplitStackAsync(splitStackId, 2, 100, 200, 600,
                forCorporation: true, flag: 118, cancellationToken: CancellationToken.None));
            var stationStacks = await itemStore.InLocationAsync(600, 200, CancellationToken.None);
            var remainder = (await itemStore.GetAsync(splitStackId))!;
            Assert.Equal((600L, 118, 3L), (remainder.LocationId, remainder.Flag, remainder.Quantity));
            Assert.Contains(stationStacks, item => item.Id != splitStackId && item.Flag == 118 && item.Quantity == 2);

            Assert.Equal(890_000m, await wallets.AccountBalanceAsync(new WalletAccount(200, 1002), CancellationToken.None));
            var issuerEntries = await wallets.JournalForAccountAsync(200, 1002, cancellationToken: CancellationToken.None);
            Assert.Contains(issuerEntries, entry => entry.RefTypeId == 80 && entry.Amount == -10_000m && entry.ReferenceId == created.ContractId);
            Assert.Contains(issuerEntries, entry => entry.RefTypeId == 81 && entry.Amount == -100_000m && entry.ReferenceId == created.ContractId);

            Assert.True(await writer.PlaceBidAsync(created.ContractId, 301, 300, 0, true, 1003, 10_000, CancellationToken.None));
            Assert.Equal(10_000m, await wallets.AccountBalanceAsync(new WalletAccount(300, 1003), CancellationToken.None));
            var bidderEntries = await wallets.JournalForAccountAsync(300, 1003, cancellationToken: CancellationToken.None);
            Assert.Contains(bidderEntries, entry => entry.RefTypeId == 77 && entry.Amount == -10_000m && entry.ReferenceId == created.ContractId);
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
    public async Task Courier_acceptance_and_failure_settle_collateral_and_return_the_package()
    {
        var connectionString = Environment.GetEnvironmentVariable("EVE_PG_URL")
            ?? throw new InvalidOperationException("EVE_PG_URL must name the assigned PostgreSQL lane");
        var suffix = Guid.NewGuid().ToString("N");
        var contractsSchema = $"contract_courier_{suffix}";
        var inventorySchema = $"contract_courier_items_{suffix}";
        var walletSchema = $"contract_courier_wallet_{suffix}";
        var schedulerSchema = $"contract_courier_scheduler_{suffix}";
        var eventsSchema = $"contract_courier_events_{suffix}";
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
            var scheduler = new Eve.Scheduler.DurableScheduler(source, () => 1_800_000_000_000, schema: schedulerSchema);
            var events = new Eve.Events.EventBus(source, scheduler, schema: eventsSchema);
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                foreach (var owner in new long[] { 100, 300 })
                    await wallets.EnsureAsync(connection, transaction, owner);
                await using var seed = new NpgsqlCommand($"UPDATE {walletSchema}.balances SET isk=50000 WHERE account_key=1000", connection, transaction);
                await seed.ExecuteNonQueryAsync();
                await transaction.CommitAsync();
            }
            long itemId;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                itemId = await itemStore.CreateAsync(connection, transaction,
                    new NewItem(34, 100, 600, ItemFlags.Hangar, Quantity: 2), CancellationToken.None);
                await transaction.CommitAsync();
            }
            await using (var catalog = source.CreateCommand($"""
                CREATE TABLE {contractsSchema}.types (ord bigint, key text PRIMARY KEY, doc jsonb NOT NULL);
                INSERT INTO {contractsSchema}.types VALUES (1, '34', jsonb_build_object('groupID', 25)),
                    (2, '35', jsonb_build_object('groupID', 18, 'volume', 0.01));
                CREATE TABLE {contractsSchema}."npcStations" (key text PRIMARY KEY, doc jsonb NOT NULL);
                CREATE TABLE {contractsSchema}."mapSolarSystems" (key text PRIMARY KEY, doc jsonb NOT NULL);
                CREATE TABLE {contractsSchema}.groups (key text PRIMARY KEY, doc jsonb NOT NULL);
                """))
                await catalog.ExecuteNonQueryAsync();
            var writer = new PersistenceContractWriteModel(source, itemStore, wallets, () => 1_800_000_000_000,
                contractsSchema, events: events, sdeSchema: contractsSchema, hangarAccess: (_, _, _, _, _, _) => ValueTask.FromResult(true));
            var created = await writer.CreateContractAsync(new Eve.Services.Core.CreateItemExchangeRequest(
                IssuerCharacterId: 100, IssuerCorporationId: 200, IsCorporationIssued: false, StartStationId: 600,
                StartStationDivision: ItemFlags.Hangar, Availability: 0, AssigneeId: 0, ExpiryMinutes: 1440,
                Price: 0, Reward: 5000, BrokerFee: 0, Deposit: 0, SalesTax: 0, WalletAccountKey: 1000,
                Title: "Courier", Description: "", OutstandingLimit: 500,
                Items: [new Eve.Services.Core.ContractOfferedItem(itemId, 2)], ContractType: 3,
                EndStationId: 700, Collateral: 10000, NumDays: 7), CancellationToken.None);

            var search = new ContractSearchQuery(300, 301, 0, 0, 3, 0, 0, 0, null, null, null, null, null, null,
                5000m, 5000m, false, false, false, null, [], 0, 0, null, [], 0, 0, null, false, 0);
            var searchStore = new PersistenceContractReadModel(source, contractsSchema, contractsSchema, inventorySchema);
            var found = await searchStore.SearchContractsAsync(search, Eve.Services.Py.FileTimeFromUnixMs(1_800_000_000_000), default);
            Assert.Equal(created.ContractId, Assert.Single(found.Contracts).Contract.ContractId);
            var accepted = await writer.AcceptContractAsync(created.ContractId, 300, 301, 0, false, 1000, 600, CancellationToken.None);
            Assert.Equal((short)1, accepted.Status);
            Assert.Equal(40000m, await wallets.AccountBalanceAsync(new WalletAccount(300), CancellationToken.None));
            var wrap = Assert.Single(await itemStore.InLocationAsync(600, 300));
            Assert.Equal(-500_000L, wrap.QuantityForClient());
            Assert.Equal(5000d, ItemVolumes.Of(wrap, 0, 0));
            var readModel = new PersistenceContractReadModel(source, contractsSchema, contractsSchema, inventorySchema);
            Assert.Equal(5000d, (await readModel.GetContractAsync(created.ContractId, default))!.Contract.Volume);
            await using (var notice = source.CreateCommand($"""
                SELECT (payload->'inventory'->>'quantity')::bigint FROM {eventsSchema}.outbox
                WHERE topic=$1 AND (payload->'inventory'->>'itemId')::bigint=$2 AND (payload->>'characterId')::bigint=300
                """))
            {
                notice.Parameters.AddWithValue(ContractNotifications.Topic);
                notice.Parameters.AddWithValue(wrap.Id);
                Assert.Equal(wrap.Quantity, await notice.ExecuteScalarAsync());
            }
            var unauthorizedFailure = await Assert.ThrowsAsync<ContractUserErrorException>(() =>
                writer.CompleteContractAsync(created.ContractId, 7, 999, 998, 0, 600, false, CancellationToken.None).AsTask());
            Assert.Equal("ConContractNotAvailable", unauthorizedFailure.Message);
            var prematureIssuerFailure = await Assert.ThrowsAsync<ContractUserErrorException>(() =>
                writer.CompleteContractAsync(created.ContractId, 7, 100, 200, 0, 600, false, CancellationToken.None).AsTask());
            Assert.Equal("ConContractNotAvailable", prematureIssuerFailure.Message);
            await using (var age = source.CreateCommand($"UPDATE {contractsSchema}.contract_records SET date_accepted_filetime=$2 WHERE contract_id=$1"))
            {
                age.Parameters.AddWithValue(created.ContractId);
                age.Parameters.AddWithValue(Eve.Services.Py.FileTimeFromUnixMs(1_800_000_000_000) - 8L * TimeSpan.TicksPerDay);
                await age.ExecuteNonQueryAsync();
            }
            Assert.True(await writer.CompleteContractAsync(created.ContractId, 7, 100, 200, 0, 600, false, CancellationToken.None));
            await using (var notice = source.CreateCommand($"""
                SELECT (payload->>'characterId') || ':' || (payload->>'corporationId')
                FROM {eventsSchema}.outbox
                WHERE topic = $1 AND payload->>'name' = 'OnContractFailed' AND (payload->>'contractId')::bigint = $2
                """))
            {
                notice.Parameters.AddWithValue(Eve.Host.Persistence.ContractNotifications.Topic);
                notice.Parameters.AddWithValue(created.ContractId);
                Assert.Equal("300:0", await notice.ExecuteScalarAsync());
            }

            Assert.Equal(60000m, await wallets.AccountBalanceAsync(new WalletAccount(100), CancellationToken.None));
            Assert.Equal(40000m, await wallets.AccountBalanceAsync(new WalletAccount(300), CancellationToken.None));
            var item = await itemStore.GetAsync(created.EscrowItemIds.Single(), CancellationToken.None);
            Assert.NotNull(item);
            Assert.Equal((300L, 600L, ItemFlags.Hangar), (item.OwnerId, item.LocationId, item.Flag));
            var wrapId = await source.CreateCommand($"SELECT plastic_wrap_item_id FROM {contractsSchema}.contract_records WHERE contract_id={created.ContractId}").ExecuteScalarAsync();
            Assert.Equal(0L, (long)(wrapId ?? -1L));

            long successItemId;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                successItemId = await itemStore.CreateAsync(connection, transaction,
                    new NewItem(35, 100, 600, ItemFlags.Hangar, Quantity: 1), CancellationToken.None);
                await transaction.CommitAsync();
            }
            var successContract = await writer.CreateContractAsync(new Eve.Services.Core.CreateItemExchangeRequest(
                IssuerCharacterId: 100, IssuerCorporationId: 200, IsCorporationIssued: false, StartStationId: 600,
                StartStationDivision: ItemFlags.Hangar, Availability: 0, AssigneeId: 0, ExpiryMinutes: 1440,
                Price: 0, Reward: 5000, BrokerFee: 0, Deposit: 0, SalesTax: 0, WalletAccountKey: 1000,
                Title: "Courier success", Description: "", OutstandingLimit: 500,
                Items: [new Eve.Services.Core.ContractOfferedItem(successItemId, 1)], ContractType: 3,
                EndStationId: 700, Collateral: 10000, NumDays: 7), CancellationToken.None);
            await writer.AcceptContractAsync(successContract.ContractId, 300, 301, 0, false, 1000, 600, CancellationToken.None);
            await using (var overdue = source.CreateCommand($"UPDATE {contractsSchema}.contract_records SET date_accepted_filetime=date_accepted_filetime-$2 WHERE contract_id=$1"))
            {
                overdue.Parameters.AddWithValue(successContract.ContractId);
                overdue.Parameters.AddWithValue(TimeSpan.TicksPerDay * 8);
                await overdue.ExecuteNonQueryAsync();
            }
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await using var getWrap = new NpgsqlCommand($"SELECT plastic_wrap_item_id FROM {contractsSchema}.contract_records WHERE contract_id=$1", connection, transaction);
                getWrap.Parameters.AddWithValue(successContract.ContractId);
                var successWrapId = (long)(await getWrap.ExecuteScalarAsync() ?? 0L);
                await itemStore.MoveToOwnerAsync(connection, transaction, successWrapId, 300, 700, ItemFlags.Hangar, CancellationToken.None);
                await transaction.CommitAsync();
            }
            Assert.True(await writer.CompleteContractAsync(successContract.ContractId, 4, 300, 301, 0, 700, false, CancellationToken.None));
            Assert.Equal(55000m, await wallets.AccountBalanceAsync(new WalletAccount(100), CancellationToken.None));
            Assert.Equal(45000m, await wallets.AccountBalanceAsync(new WalletAccount(300), CancellationToken.None));
            var deliveredItem = await itemStore.GetAsync(successContract.EscrowItemIds.Single(), CancellationToken.None);
            Assert.NotNull(deliveredItem);
            Assert.Equal((100L, 700L, ItemFlags.Hangar), (deliveredItem.OwnerId, deliveredItem.LocationId, deliveredItem.Flag));

            await using (var notice = source.CreateCommand($"""
                SELECT (payload->>'characterId') || ':' || (payload->>'corporationId')
                FROM {eventsSchema}.outbox
                WHERE topic = $1 AND payload->>'name' = 'OnContractCompleted' AND (payload->>'contractId')::bigint = $2
                """))
            {
                notice.Parameters.AddWithValue(Eve.Host.Persistence.ContractNotifications.Topic);
                notice.Parameters.AddWithValue(successContract.ContractId);
                Assert.Equal("100:0", await notice.ExecuteScalarAsync());
            }

            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await wallets.EnsureAsync(connection, transaction, 200);
                await wallets.EnsureAsync(connection, transaction, 301);
                await using var seedCorp = new NpgsqlCommand($"UPDATE {walletSchema}.balances SET isk=50000 WHERE owner_id IN (200,301) AND account_key=1000", connection, transaction);
                await seedCorp.ExecuteNonQueryAsync();
                await transaction.CommitAsync();
            }
            async Task<CreatedContract> CorporateCourierAsync()
            {
                long id;
                await using (var connection = await source.OpenConnectionAsync())
                await using (var transaction = await connection.BeginTransactionAsync())
                {
                    id = await itemStore.CreateAsync(connection, transaction, new NewItem(35, 200, 600, ItemFlags.CorpSAG1));
                    await transaction.CommitAsync();
                }
                var contract = await writer.CreateContractAsync(new CreateItemExchangeRequest(
                    100, 200, true, 600, ItemFlags.CorpSAG1, 0, 0, 1440, 0, 5000, 0, 0, 0, 1000,
                    "Corporate courier", "", [new ContractOfferedItem(id, 1)], 500,
                    ContractType: 3, EndStationId: 700, Collateral: 10000, NumDays: 7), CancellationToken.None);
                await writer.AcceptContractAsync(contract.ContractId, 300, 301, 0, true, 1000, 600, CancellationToken.None);
                return contract;
            }
            var corporateFailure = await CorporateCourierAsync();
            var corpBefore = await wallets.AccountBalanceAsync(new WalletAccount(301), CancellationToken.None);
            var deniedCorporateFailure = await Assert.ThrowsAsync<ContractUserErrorException>(() =>
                writer.CompleteContractAsync(corporateFailure.ContractId, 7, 300, 301, 0, 600, false, CancellationToken.None).AsTask());
            Assert.Equal("ConContractNotAvailable", deniedCorporateFailure.Message);
            Assert.Equal(corpBefore, await wallets.AccountBalanceAsync(new WalletAccount(301), CancellationToken.None));
            Assert.Equal(1L, (await itemStore.GetAsync(corporateFailure.EscrowItemIds.Single()))!.OwnerId);
            Assert.True(await writer.CompleteContractAsync(corporateFailure.ContractId, 7, 300, 301, 0, 600, true, CancellationToken.None));
            Assert.Equal(301L, (await itemStore.GetAsync(corporateFailure.EscrowItemIds.Single()))!.OwnerId);

            var corporateDelivery = await CorporateCourierAsync();
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await using var getWrap = new NpgsqlCommand($"SELECT plastic_wrap_item_id FROM {contractsSchema}.contract_records WHERE contract_id=$1", connection, transaction);
                getWrap.Parameters.AddWithValue(corporateDelivery.ContractId);
                var id = (long)(await getWrap.ExecuteScalarAsync() ?? 0L);
                await itemStore.MoveToOwnerAsync(connection, transaction, id, 301, 700, ItemFlags.CorpDeliveries, CancellationToken.None);
                await transaction.CommitAsync();
            }
            Assert.True(await writer.CompleteContractAsync(corporateDelivery.ContractId, 4, 300, 301, 0, 700, false, CancellationToken.None));
            Assert.Equal(200L, (await itemStore.GetAsync(corporateDelivery.EscrowItemIds.Single()))!.OwnerId);

            foreach (var (contractId, terminalNotice) in new[]
            {
                (corporateFailure.ContractId, "OnContractFailed"),
                (corporateDelivery.ContractId, "OnContractCompleted"),
            })
            {
                await using var notices = source.CreateCommand($"""
                    SELECT payload->>'name', (payload->>'characterId')::bigint, (payload->>'corporationId')::bigint
                    FROM {eventsSchema}.outbox
                    WHERE topic = $1 AND (payload->>'contractId')::bigint = $2 AND payload->>'name' <> 'OnItemChange'
                    ORDER BY id
                    """);
                notices.Parameters.AddWithValue(ContractNotifications.Topic);
                notices.Parameters.AddWithValue(contractId);
                await using var reader = await notices.ExecuteReaderAsync();
                foreach (var name in new[] { "OnContractCreated", "OnContractAccepted", terminalNotice })
                {
                    Assert.True(await reader.ReadAsync());
                    Assert.Equal((name, 100L, 0L), (reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2)));
                }
                Assert.False(await reader.ReadAsync());
            }

            long rejectedCorpContractId;
            var nowFileTime = Eve.Services.Py.FileTimeFromUnixMs(1_800_000_000_000);
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await using var insert = new NpgsqlCommand($"""
                    INSERT INTO {contractsSchema}.contract_records
                        (issuer_id, issuer_corporation_id, is_corporation_issued, assignee_id, contract_type,
                         status, start_station_id, date_expired_filetime, created_at_filetime)
                    VALUES (100, 200, true, 300, 1, 0, 600, $1, $2)
                    RETURNING contract_id
                    """, connection, transaction);
                insert.Parameters.AddWithValue(nowFileTime + TimeSpan.TicksPerDay);
                insert.Parameters.AddWithValue(nowFileTime);
                rejectedCorpContractId = (long)(await insert.ExecuteScalarAsync() ?? 0L);
                await transaction.CommitAsync();
            }
            Assert.True(await writer.CompleteContractAsync(rejectedCorpContractId, 6, 300, 301, 0, 600, false, CancellationToken.None));
            await using (var notices = source.CreateCommand($"""
                SELECT (payload->>'characterId') || ':' || (payload->>'corporationId')
                FROM {eventsSchema}.outbox
                WHERE topic = $1 AND payload->>'name' = 'OnContractRejected' AND (payload->>'contractId')::bigint = $2
                ORDER BY id
                """))
            {
                notices.Parameters.AddWithValue(Eve.Host.Persistence.ContractNotifications.Topic);
                notices.Parameters.AddWithValue(rejectedCorpContractId);
                await using var reader = await notices.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal("100:0", reader.GetString(0));
                Assert.False(await reader.ReadAsync());
            }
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
    public async Task Outstanding_limit_refuses_creation_without_charging_and_requested_terms_are_stored()
    {
        var connectionString = Environment.GetEnvironmentVariable("EVE_PG_URL")
            ?? throw new InvalidOperationException("EVE_PG_URL must name the assigned PostgreSQL lane");
        var suffix = Guid.NewGuid().ToString("N");
        var contractsSchema = $"contract_limit_{suffix}";
        var inventorySchema = $"contract_limit_items_{suffix}";
        var walletSchema = $"contract_limit_wallet_{suffix}";
        await using var source = NpgsqlDataSource.Create(PgConnection.ToConnectionString(connectionString));
        await PersistenceContractReadModel.MigrateAsync(source, contractsSchema);
        await PgItemStore.MigrateAsync(source, inventorySchema);
        await PgWalletStore.MigrateAsync(source, walletSchema);
        try
        {
            var itemStore = new PgItemStore(source, inventorySchema);
            var wallets = new WalletTransactions(source, walletSchema);
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await wallets.EnsureAsync(connection, transaction, 100);
                await using var seed = new NpgsqlCommand($"UPDATE {walletSchema}.balances SET isk=1000 WHERE owner_id=100 AND account_key=1000", connection, transaction);
                await seed.ExecuteNonQueryAsync();
                await transaction.CommitAsync();
            }
            long itemId;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                itemId = await itemStore.CreateAsync(connection, transaction,
                    new NewItem(34, 100, 600, ItemFlags.Hangar, Quantity: 5), CancellationToken.None);
                await transaction.CommitAsync();
            }

            var writer = new PersistenceContractWriteModel(source, itemStore, wallets, () => 1_800_000_000_000, contractsSchema);
            Eve.Services.Core.CreateItemExchangeRequest Request(long quantity, int limit, IReadOnlyList<Eve.Services.Core.ContractRequestedItem>? requested = null) =>
                new(IssuerCharacterId: 100, IssuerCorporationId: 200, IsCorporationIssued: false, StartStationId: 600,
                    StartStationDivision: ItemFlags.Hangar, Availability: 0, AssigneeId: 0, ExpiryMinutes: 1440,
                    Price: 100, Reward: 0, BrokerFee: 1, Deposit: 0, SalesTax: 0, WalletAccountKey: 1000,
                    Title: "Limited", Description: "", OutstandingLimit: limit,
                    Items: [new Eve.Services.Core.ContractOfferedItem(itemId, quantity)], RequestedItems: requested);

            var first = await writer.CreateContractAsync(
                Request(2, 1, [new Eve.Services.Core.ContractRequestedItem(35, 4)]), CancellationToken.None);
            Assert.Equal(999m, await wallets.AccountBalanceAsync(new WalletAccount(100), CancellationToken.None));
            await using (var read = source.CreateCommand($"SELECT type_id, quantity FROM {contractsSchema}.contract_requested_items WHERE contract_id=$1"))
            {
                read.Parameters.AddWithValue(first.ContractId);
                await using var reader = await read.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal(35, reader.GetInt32(0));
                Assert.Equal(4L, reader.GetInt64(1));
            }

            var refused = await Assert.ThrowsAsync<Eve.Services.Core.ContractUserErrorException>(() =>
                writer.CreateContractAsync(Request(1, 1), CancellationToken.None).AsTask());
            Assert.Equal("ConTooManyContractsMax", refused.Message);
            Assert.Equal(("max", (Eve.Marshal.PyValue)new Eve.Marshal.PyInt(1)), Assert.Single(refused.Values));
            Assert.Equal(3, (await itemStore.GetAsync(itemId, CancellationToken.None))!.Quantity);
            await using (var read = source.CreateCommand($"SELECT count(*) FROM {contractsSchema}.contract_records"))
                Assert.Equal(1L, (long)(await read.ExecuteScalarAsync())!);

            await writer.CreateContractAsync(Request(1, 500) with
            {
                Availability = 1, AssigneeId = 300, InternalAssignment = true, Items = [], BrokerFee = 0,
            }, default);
            var second = await writer.CreateContractAsync(Request(1, 2), CancellationToken.None);
            var limits = await new PersistenceContractReadModel(source, contractsSchema).GetOutstandingCountsAsync(
                100, 200, false, Eve.Services.Py.FileTimeFromUnixMs(1_800_000_000_000), default);
            Assert.Equal((3, 2), limits);
            Assert.Equal(998m, await wallets.AccountBalanceAsync(new WalletAccount(100), CancellationToken.None));
            Assert.NotEqual(first.ContractId, second.ContractId);
            Assert.Equal(2, (await itemStore.GetAsync(itemId, CancellationToken.None))!.Quantity);
            await using (var read = source.CreateCommand($"SELECT count(*) FROM {contractsSchema}.contract_records"))
                Assert.Equal(3L, (long)(await read.ExecuteScalarAsync())!);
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
    public async Task Contract_search_filters_persisted_public_rows_and_attaches_sde_item_and_location_data()
    {
        var connectionString = Environment.GetEnvironmentVariable("EVE_PG_URL")
            ?? throw new InvalidOperationException("EVE_PG_URL must name the assigned PostgreSQL lane");
        var schema = $"contract_search_{Guid.NewGuid():N}";
        var sdeSchema = $"sde_contract_search_{Guid.NewGuid():N}";
        var inventorySchema = $"inventory_contract_search_{Guid.NewGuid():N}";
        await using var source = NpgsqlDataSource.Create(PgConnection.ToConnectionString(connectionString));
        await PersistenceContractReadModel.MigrateAsync(source, schema);
        await PgItemStore.MigrateAsync(source, inventorySchema);
        await using (var createSde = source.CreateCommand($"""
            CREATE SCHEMA "{sdeSchema}";
            CREATE TABLE "{sdeSchema}"."npcStations" (ord bigint NOT NULL, key text PRIMARY KEY, doc jsonb NOT NULL);
            CREATE TABLE "{sdeSchema}"."mapSolarSystems" (ord bigint NOT NULL, key text PRIMARY KEY, doc jsonb NOT NULL);
            CREATE TABLE "{sdeSchema}".types (ord bigint NOT NULL, key text PRIMARY KEY, doc jsonb NOT NULL);
            CREATE TABLE "{sdeSchema}".groups (ord bigint NOT NULL, key text PRIMARY KEY, doc jsonb NOT NULL);
            """))
        {
            await createSde.ExecuteNonQueryAsync();
        }

        try
        {
            const long now = 134_000_000_000_000_000L;
            await using (var seed = source.CreateCommand($"""
                INSERT INTO "{schema}".contract_records
                    (contract_id, issuer_id, issuer_corporation_id, is_corporation_issued, acceptor_id, assignee_id,
                     contract_type, status, availability, start_station_id, end_station_id, date_accepted_filetime,
                     date_expired_filetime, num_days, reward_escrow, created_at_filetime, price_isk, reward_isk,
                     collateral_isk, title, description)
                VALUES
                    (10, 100, 200, false, 0, 0, 2, 0, 0, 6001, 0, 0, $1, 0, 0, $2, 100, 0, 0, 'Rifter', 'blueprint package'),
                    (11, 101, 200, false, 0, 0, 1, 0, 0, 6002, 0, 0, $1, 0, 0, $2, 100, 0, 0, 'Other', 'different system'),
                    (12, 102, 200, false, 0, 999, 1, 0, 1, 6001, 0, 0, $1, 0, 0, $2, 100, 0, 0, 'Private', 'not assigned to caller')
                """))
            {
                seed.Parameters.AddWithValue(now + 864_000_000_000L);
                seed.Parameters.AddWithValue(now);
                await seed.ExecuteNonQueryAsync();
            }
            await using (var items = source.CreateCommand($"""
                INSERT INTO "{schema}".contract_items (contract_id, item_id, type_id, quantity, in_crate, is_package)
                VALUES (10, 7001, 34, 2, true, false), (11, 7002, 35, 1, true, false);
                INSERT INTO "{schema}".contract_bids (contract_id, bidder_id, amount, created_at_filetime, is_refunded)
                VALUES (10, 99, 150, 1, true), (10, 98, 250, 2, false)
                """))
            {
                await items.ExecuteNonQueryAsync();
            }
            await using (var seedSde = source.CreateCommand($$$"""
                INSERT INTO "{{{sdeSchema}}}"."npcStations" (ord, key, doc)
                VALUES (0, '6001', '{"solarSystemID":30000001}'::jsonb),
                       (1, '6002', '{"solarSystemID":30000002}'::jsonb);
                INSERT INTO "{{{sdeSchema}}}"."mapSolarSystems" (ord, key, doc)
                VALUES (0, '30000001', '{"constellationID":20000001,"regionID":10000001,"securityStatus":0.8,"name":{"en":"Solar System"}}'::jsonb),
                       (1, '30000002', '{"constellationID":20000002,"regionID":10000002,"securityStatus":0.2,"name":{"en":"Other System"}}'::jsonb);
                INSERT INTO "{{{sdeSchema}}}".types (ord, key, doc)
                VALUES (0, 34, '{"groupID":300,"volume":5,"name":{"en":"Rifter","ja":"リフター"}}'::jsonb),
                       (1, 35, '{"groupID":301,"volume":10,"name":{"en":"Other"}}'::jsonb),
                       (2, 36, '{"groupID":300,"volume":5,"name":{"en":"Unlisted","ja":"未出品"}}'::jsonb);
                INSERT INTO "{{{sdeSchema}}}".groups (ord, key, doc)
                VALUES (0, 300, '{"categoryID":6}'::jsonb),
                       (1, 301, '{"categoryID":6}'::jsonb);
                """))
            {
                await seedSde.ExecuteNonQueryAsync();
            }

            await using (var endpoints = source.CreateCommand($"""
                CREATE TABLE "{schema}".structures (structure_id bigint PRIMARY KEY, solar_system_id integer NOT NULL);
                INSERT INTO "{schema}".structures VALUES (100000000001, 30000001), (100000000002, 30000002);
                UPDATE "{schema}".contract_records SET start_station_id=100000000001, end_station_id=100000000002 WHERE contract_id=10;
                """))
                await endpoints.ExecuteNonQueryAsync();
            var store = new PersistenceContractReadModel(source, schema, sdeSchema, inventorySchema, schema);
            var query = new ContractSearchQuery(
                CharacterId: 42,
                CorporationId: 200,
                AllianceId: 300,
                Availability: 0,
                ContractType: 10,
                LocationId: 30000001,
                EndLocationId: 30000002,
                IssuerId: 0,
                MinPrice: 100,
                MaxPrice: null,
                MinReward: null,
                MaxReward: null,
                MinCollateral: null,
                MaxCollateral: null,
                MinVolume: 10,
                MaxVolume: 10,
                ExcludeTrade: true,
                ExcludeMultiple: true,
                ExcludeNoBuyout: false,
                Description: "blueprint",
                ItemTypeIds: [34],
                ItemCategoryId: 6,
                ItemGroupId: 300,
                ItemTypeName: "Rifter",
                SecurityClasses: [2],
                SearchHint: 0,
                SortBy: 1,
                SortDirection: 1,
                HasExplicitSortBy: true,
                StartNum: 0);
            var result = await store.SearchContractsAsync(query, now, CancellationToken.None);
            var names = await new Eve.Sde.SdeReader(source, sdeSchema).ReadTypeNamesAsync(CancellationToken.None);
            ContractSearchQuery Localized(string text) => query with
            {
                ItemTypeName = text,
                ItemTypeIds = [Assert.Single(names, row => row.Name == text).TypeId],
            };
            var listed = await store.SearchContractsAsync(Localized("リフター"), now, CancellationToken.None);
            Assert.Equal(10, Assert.Single(listed.Contracts).Contract.ContractId);
            var unlisted = await store.SearchContractsAsync(Localized("未出品"), now, CancellationToken.None);
            Assert.Empty(unlisted.Contracts);
            Assert.Equal(0, unlisted.NumFound);

            var entry = Assert.Single(result.Contracts);
            Assert.Equal(1, result.NumFound);
            Assert.Equal(10, entry.Contract.ContractId);
            Assert.Equal(2, entry.BidCount);
            Assert.Equal(250m, entry.CurrentBid);
            Assert.Equal((30000001L, 20000001L, 10000001L), (entry.StartSolarSystemId, entry.StartConstellationId, entry.StartRegionId));
            Assert.Equal("Solar System", entry.StartSolarSystemName);
            Assert.Equal(10, entry.Volume);
            Assert.Equal(new[] { 34 }, entry.ItemTypeIds);
            Assert.Equal(new[] { 300 }, entry.ItemGroupIds);
            Assert.Equal(new[] { 6 }, entry.ItemCategoryIds);
            var detail = (await store.GetContractAsync(10, default))!;
            Assert.Equal((30000001L, 30000002L), (detail.StartSolarSystemId, detail.EndSolarSystemId));
            Assert.Equal(new long[] { 98, 99 }, detail.Contract.Bids.Select(bid => bid.BidderId));

            var page = await store.SearchContractsAsync(query with { LocationId = 0, EndLocationId = 0, ItemTypeIds = [],
                ItemGroupId = 0, Description = null, ItemTypeName = null, SecurityClasses = [] }, now, default);
            Assert.Equal(new[] { (11L, 7002L), (10L, 7001L) }, page.Contracts.Select(row =>
                (row.Contract.ContractId, Assert.Single(row.Contract.Items).ItemId)));

            await using (var buys = source.CreateCommand($"""
                WITH offers AS (
                    INSERT INTO "{schema}".contract_records
                        (contract_id, issuer_id, issuer_corporation_id, contract_type, status, availability,
                         assignee_id, start_station_id, date_expired_filetime, created_at_filetime, reward_isk)
                    SELECT id, 100, 400, 1, 0, 3, 300, 600, $1, $2, 1101 - id
                    FROM generate_series(1000, 1100) id RETURNING contract_id
                )
                INSERT INTO "{schema}".contract_requested_items (contract_id, type_id, quantity)
                SELECT contract_id, 34, 1 FROM offers;
                """))
            {
                buys.Parameters.AddWithValue(now + 1);
                buys.Parameters.AddWithValue(now - 1);
                await buys.ExecuteNonQueryAsync();
            }
            var buyQuery = query with
            {
                Availability = 2, ContractType = 1, LocationId = 0, EndLocationId = 0, MinPrice = null, MaxPrice = 0,
                MinVolume = null, MaxVolume = null, ExcludeTrade = false, ExcludeMultiple = false, Description = null,
                SecurityClasses = [], SortDirection = 0,
            };
            var firstBuys = await store.SearchContractsAsync(buyQuery, now, default);
            var lastBuy = await store.SearchContractsAsync(buyQuery with { StartNum = 100 }, now, default);
            Assert.Equal(101, firstBuys.NumFound);
            Assert.Equal(Enumerable.Range(1000, 100).Select(id => (long)id), firstBuys.Contracts.Select(row => row.Contract.ContractId));
            Assert.Equal(1100L, Assert.Single(lastBuy.Contracts).Contract.ContractId);
            Assert.Equal(101, (await store.GetLoginInfoAsync(42, 200, 300, now, default)).AssignedToMe.Count(row => row.AssigneeId == 300));
            Assert.Empty((await store.SearchContractsAsync(buyQuery with { AllianceId = 301 }, now, default)).Contracts);

            foreach (var (status, issuerDue, winnerDue) in new[] { (0, true, true), (2, false, true),
                         (3, true, false), (4, false, false) })
            {
                await using var expire = source.CreateCommand($"""
                    UPDATE "{schema}".contract_records SET date_expired_filetime=$1, status=$2 WHERE contract_id=10
                    """);
                expire.Parameters.AddWithValue(now - 1);
                expire.Parameters.AddWithValue((short)status);
                await expire.ExecuteNonQueryAsync();
                async Task<bool> NeedsClaim(long actor) =>
                    (await store.GetMyExpiredContractListAsync(actor, 200, false, now, default)).Contracts.Any(row => row.ContractId == 10);
                Assert.Equal(issuerDue, await NeedsClaim(100));
                Assert.Equal(winnerDue, await NeedsClaim(98));
                Assert.False(await NeedsClaim(99));
                async Task<bool> HasNotice(long actor) =>
                    (await store.GetLoginInfoAsync(actor, 200, 0, now, default)).NeedsAttention
                        .Any(row => row.ContractId == 10 && row.State == 0);
                Assert.Equal(issuerDue, await HasNotice(100));
                Assert.Equal(winnerDue, await HasNotice(98));
                Assert.False(await HasNotice(99));
            }
        }
        finally
        {
            await using var cleanup = source.CreateCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE; DROP SCHEMA IF EXISTS \"{sdeSchema}\" CASCADE; DROP SCHEMA IF EXISTS \"{inventorySchema}\" CASCADE");
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task Login_and_escrow_reads_use_persisted_contract_rows_and_owner_scopes()
    {
        var connectionString = Environment.GetEnvironmentVariable("EVE_PG_URL")
            ?? throw new InvalidOperationException("EVE_PG_URL must name the assigned PostgreSQL lane");
        var schema = $"contract_test_{Guid.NewGuid():N}";
        await using var source = NpgsqlDataSource.Create(PgConnection.ToConnectionString(connectionString));
        await PersistenceContractReadModel.MigrateAsync(source, schema);
        try
        {
            var now = 134_000_000_000_000_000L;
            await SeedAsync(source, schema, now);
            await using (var sde = source.CreateCommand($"""
                CREATE TABLE "{schema}"."npcStations" (key text PRIMARY KEY, doc jsonb NOT NULL);
                CREATE TABLE "{schema}"."mapSolarSystems" (key text PRIMARY KEY, doc jsonb NOT NULL);
                CREATE TABLE "{schema}".types (key text PRIMARY KEY, doc jsonb NOT NULL);
                CREATE TABLE "{schema}".groups (key text PRIMARY KEY, doc jsonb NOT NULL);
                INSERT INTO "{schema}".types VALUES ('34', jsonb_build_object('basePrice', 42.25)), ('35', jsonb_build_object('basePrice', 500)), ('36', jsonb_build_object('basePrice', 700));
                """))
                await sde.ExecuteNonQueryAsync();
            await using (var seedAuction = source.CreateCommand($"""
                UPDATE "{schema}".contract_records SET title = 'Auction', price_isk = 5000, reward_isk = 200
                WHERE contract_id = 6
                """))
            {
                await seedAuction.ExecuteNonQueryAsync();
            }
            await using (var seedItem = source.CreateCommand($"""
                INSERT INTO "{schema}".contract_items (contract_id, item_id, type_id, quantity, in_crate)
                VALUES (6, 9006, 34, 2, true)
                """))
            {
                await seedItem.ExecuteNonQueryAsync();
            }
            await using (var seedBids = source.CreateCommand($"""
                INSERT INTO "{schema}".contract_bids
                    (contract_id, bidder_id, amount, created_at_filetime, bidder_is_corporation, wallet_account_key, is_refunded)
                VALUES (6, 100, 5000, $1, false, 1000, false),
                       (7, 200, 6000, $1, true, 1000, false),
                       (6, 101, 5500, $1, false, 1000, true)
                """))
            {
                seedBids.Parameters.AddWithValue(now);
                await seedBids.ExecuteNonQueryAsync();
            }
            var store = new PersistenceContractReadModel(source, schema, sdeSchema: schema);

            var login = await store.GetLoginInfoAsync(100, 200, 300, now, CancellationToken.None);
            Assert.Equal(new[] { new Eve.Services.Core.ContractNeedsAttentionRow(3, 1), new Eve.Services.Core.ContractNeedsAttentionRow(4, 0), new Eve.Services.Core.ContractNeedsAttentionRow(5, 0) }, login.NeedsAttention);
            Assert.Equal(new[] { new Eve.Services.Core.ContractInProgressRow(2, 3001, 3002, now + 4 * 864_000_000_000L) }, login.InProgress);
            Assert.Equal(new[]
            {
                new Eve.Services.Core.ContractAssignedToMeRow(1, 100, 200, 100, 1),
                new Eve.Services.Core.ContractAssignedToMeRow(7, 107, 200, 300, 2),
            }, login.AssignedToMe);

            Assert.Equal(new Eve.Services.Core.ContractEscrowSummary(5022m, 126.75m),
                await store.GetMyContractEscrowAsync(100, 200, CancellationToken.None));
            Assert.Equal(new Eve.Services.Core.ContractEscrowSummary(27m, 0m),
                await store.GetMyContractEscrowAsync(101, 200, CancellationToken.None));

            var personalBids = await store.GetMyBidsAsync(100, 200, false, now, CancellationToken.None);
            var personalBid = Assert.Single(personalBids.Contracts);
            Assert.Equal(6, personalBid.ContractId);
            Assert.Equal("Auction", personalBid.Title);
            Assert.Equal(5000m, personalBid.Price);
            Assert.Equal(new Eve.Services.Core.ContractReadItemSnapshot(9006, 34, 2, true, false), Assert.Single(personalBid.Items));
            Assert.Equal(new Eve.Services.Core.ContractReadBidSnapshot(1, 100, 5000m, now, false), Assert.Single(personalBid.Bids));

            var corporationBids = await store.GetMyBidsAsync(100, 200, true, now, CancellationToken.None);
            Assert.Equal(7, Assert.Single(corporationBids.Contracts).ContractId);

            var ownerPage = await store.GetContractListForOwnerAsync(100, 200, 100, 0, 1, null, 1, null, now, CancellationToken.None);
            Assert.Equal(1, Assert.Single(ownerPage.Contracts).ContractId);
            var nextOwnerPage = await store.GetContractListForOwnerAsync(100, 200, 100, 0, 1, null, 1, 1, now, CancellationToken.None);
            Assert.Empty(nextOwnerPage.Contracts);
            var attentionPage = await store.GetContractListForOwnerAsync(100, 200, 100, -1, 0, null, 10, null, now, CancellationToken.None);
            Assert.Equal(new long[] { 5, 4 }, attentionPage.Contracts.Select(contract => contract.ContractId));

            foreach (var (issuedTo, expectedId) in new[] { (false, 5L), (true, 4L) })
            {
                var filtered = await store.GetContractListForOwnerAsync(100, 200, 100, -1, 0, issuedTo, 10, null, now, CancellationToken.None);
                Assert.Equal(expectedId, Assert.Single(filtered.Contracts).ContractId);
            }

            var myIssued = await store.GetMyCurrentContractListAsync(100, 200, false, false, now, CancellationToken.None);
            Assert.Equal(1, Assert.Single(myIssued.Contracts).ContractId);
            var accepted = await store.GetMyCurrentContractListAsync(100, 200, true, false, now, CancellationToken.None);
            Assert.Equal(2, Assert.Single(accepted.Contracts).ContractId);
            var myExpired = await store.GetMyExpiredContractListAsync(100, 200, false, now, CancellationToken.None);
            Assert.Equal(new long[] { 5, 4 }, myExpired.Contracts.Select(contract => contract.ContractId));
            var corpExpired = await store.GetMyExpiredContractListAsync(100, 200, true, now, CancellationToken.None);
            Assert.Equal(3, Assert.Single(corpExpired.Contracts).ContractId);

            await using (var makePrivate = source.CreateCommand($"""
                UPDATE "{schema}".contract_records SET availability = 1, issuer_id = 106 WHERE contract_id = 7
                """))
                await makePrivate.ExecuteNonQueryAsync();
            var externalOwner = await store.GetContractListForOwnerAsync(100, 200, 106, 0, 2, false, 10, null, now, CancellationToken.None);
            var publicContract = Assert.Single(externalOwner.Contracts);
            Assert.Equal(6, publicContract.ContractId);
            Assert.Equal(9006, Assert.Single(publicContract.Items).ItemId);
            var noVisibleContracts = await store.GetContractListForOwnerAsync(100, 200, 300, 0, 2, true, 10, null, now, CancellationToken.None);
            Assert.Empty(noVisibleContracts.Contracts);

            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.GetMyBidsAsync(100, 0, true, now, CancellationToken.None).AsTask());
        }
        finally
        {
            await using var cleanup = source.CreateCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE");
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Auction_reward_is_returned_once_in_either_claim_order_and_recovers_legacy_rows(bool issuerFirst)
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")
            ?? throw new InvalidOperationException("EVE_PG_URL must name the assigned PostgreSQL lane");
        var schema = $"auction_reward_{Guid.NewGuid():N}";
        await using var source = NpgsqlDataSource.Create(PgConnection.ToConnectionString(url));
        await PersistenceContractReadModel.MigrateAsync(source, schema);
        await PgItemStore.MigrateAsync(source, schema);
        await PgWalletStore.MigrateAsync(source, schema);
        try
        {
            var items = new PgItemStore(source, schema);
            var wallets = new WalletTransactions(source, schema);
            long item;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await wallets.EnsureAsync(connection, transaction, 100);
                await wallets.EnsureAsync(connection, transaction, 300);
                await using var seed = new NpgsqlCommand($"UPDATE {schema}.balances SET isk=1000 WHERE account_key=1000", connection, transaction);
                await seed.ExecuteNonQueryAsync();
                item = await items.CreateAsync(connection, transaction, new NewItem(34, 100, 600, ItemFlags.Hangar));
                await transaction.CommitAsync();
            }
            const long now = 1_800_000_000_000;
            var scheduler = new Eve.Scheduler.DurableScheduler(source, () => now, schema: schema);
            var expiry = new ContractExpiryJobs(source, items, wallets, scheduler, schema);
            var writer = new PersistenceContractWriteModel(source, items, wallets, () => now, schema);
            var created = await writer.CreateContractAsync(new CreateItemExchangeRequest(
                100, 200, false, 600, ItemFlags.Hangar, 0, 0, 1440, 100, 25, 0, 0, 0, 1000,
                "Auction", "", [new ContractOfferedItem(item, 1)], 500, ContractType: 2), CancellationToken.None);
            Assert.True(await writer.PlaceBidAsync(created.ContractId, 300, 301, 0, false, 1000, 1000, CancellationToken.None));
            var late = now + (long)TimeSpan.FromDays(2).TotalMilliseconds;
            async Task ClaimAsync(bool issuer) => Assert.True(await expiry.ClaimAuctionAsync(
                created.ContractId, late, issuer ? 100 : 300, issuer ? 200 : 301, issuer, false, CancellationToken.None));
            await ClaimAsync(issuerFirst);
            await ClaimAsync(!issuerFirst);
            await ClaimAsync(issuerFirst);
            Assert.Equal(1000m, await wallets.AccountBalanceAsync(new WalletAccount(100), CancellationToken.None));
            Assert.Equal(0m, await wallets.AccountBalanceAsync(new WalletAccount(300), CancellationToken.None));
            await using (var read = source.CreateCommand($"SELECT reward_escrow FROM {schema}.contract_records WHERE contract_id=$1"))
            {
                read.Parameters.AddWithValue(created.ContractId);
                Assert.Equal(0m, (decimal)(await read.ExecuteScalarAsync())!);
            }

            // A completed legacy auction has its own outstanding reward and no settlement journal.
            long legacyId;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await using var debit = new NpgsqlCommand($"UPDATE {schema}.balances SET isk=isk-25 WHERE owner_id=100 AND account_key=1000", connection, transaction);
                await debit.ExecuteNonQueryAsync();
                await using var legacy = new NpgsqlCommand($"""
                    INSERT INTO {schema}.contract_records (issuer_id, issuer_corporation_id, contract_type, status,
                        start_station_id, date_expired_filetime, created_at_filetime, reward_escrow, issuer_wallet_account_key)
                    VALUES (100, 200, 2, 4, 600, 1, 1, 25, 1000) RETURNING contract_id
                    """, connection, transaction);
                legacyId = (long)(await legacy.ExecuteScalarAsync())!;
                await transaction.CommitAsync();
            }
            await expiry.RecoverCompletedAuctionRewardsAsync(late);
            await expiry.RecoverCompletedAuctionRewardsAsync(late);
            Assert.Equal(1000m, await wallets.AccountBalanceAsync(new WalletAccount(100), CancellationToken.None));
            await using var legacyRead = source.CreateCommand($"SELECT reward_escrow FROM {schema}.contract_records WHERE contract_id=$1");
            legacyRead.Parameters.AddWithValue(legacyId);
            Assert.Equal(0m, (decimal)(await legacyRead.ExecuteScalarAsync())!);
        }
        finally
        {
            await using var cleanup = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task Expired_auction_keeps_winning_item_and_proceeds_as_independent_claims()
    {
        var connectionString = Environment.GetEnvironmentVariable("EVE_PG_URL")
            ?? throw new InvalidOperationException("EVE_PG_URL must name the assigned PostgreSQL lane");
        var suffix = Guid.NewGuid().ToString("N");
        var contractsSchema = $"contract_auction_expiry_{suffix}";
        var inventorySchema = $"contract_auction_expiry_items_{suffix}";
        var walletSchema = $"contract_auction_expiry_wallet_{suffix}";
        var schedulerSchema = $"contract_auction_expiry_jobs_{suffix}";
        await using var source = NpgsqlDataSource.Create(PgConnection.ToConnectionString(connectionString));
        await PersistenceContractReadModel.MigrateAsync(source, contractsSchema);
        await Eve.Scheduler.DurableScheduler.MigrateAsync(source, schedulerSchema);
        await PgItemStore.MigrateAsync(source, inventorySchema);
        await PgWalletStore.MigrateAsync(source, walletSchema);
        try
        {
            var itemStore = new PgItemStore(source, inventorySchema);
            var wallets = new WalletTransactions(source, walletSchema);
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                foreach (var owner in new long[] { 100, 300 }) await wallets.EnsureAsync(connection, transaction, owner);
                await using var seed = new NpgsqlCommand($"UPDATE {walletSchema}.balances SET isk=50 WHERE owner_id=100 AND account_key=1000", connection, transaction);
                await seed.ExecuteNonQueryAsync();
                await using var bidderSeed = new NpgsqlCommand($"UPDATE {walletSchema}.balances SET isk=5000 WHERE owner_id=300 AND account_key=1000", connection, transaction);
                await bidderSeed.ExecuteNonQueryAsync();
                await transaction.CommitAsync();
            }
            long itemId;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                itemId = await itemStore.CreateAsync(connection, transaction,
                    new NewItem(34, 100, 600, ItemFlags.Hangar, Quantity: 1), CancellationToken.None);
                await transaction.CommitAsync();
            }
            const long now = 1_800_000_000_000;
            var scheduler = new Eve.Scheduler.DurableScheduler(source, () => now, schema: schedulerSchema);
            var expiryJobs = new ContractExpiryJobs(source, itemStore, wallets, scheduler, contractsSchema);
            var writer = new PersistenceContractWriteModel(source, itemStore, wallets, () => now, contractsSchema, expiryJobs);
            var created = await writer.CreateContractAsync(new Eve.Services.Core.CreateItemExchangeRequest(
                IssuerCharacterId: 100, IssuerCorporationId: 200, IsCorporationIssued: false,
                StartStationId: 600, StartStationDivision: ItemFlags.Hangar, Availability: 0, AssigneeId: 0,
                ExpiryMinutes: 1440, Price: 100, Reward: 0, BrokerFee: 0, Deposit: 50, SalesTax: 0,
                WalletAccountKey: 1000, Title: "Auction expiry", Description: "", OutstandingLimit: 500,
                Items: [new Eve.Services.Core.ContractOfferedItem(itemId, 1)], ContractType: 2, Collateral: 2000),
                CancellationToken.None);
            Assert.True(await writer.PlaceBidAsync(created.ContractId, 300, 301, 0, false, 1000, 1000, CancellationToken.None));
            Assert.False(await expiryJobs.SettleExpiredAsync(created.ContractId, now + 100_000_000, CancellationToken.None));
            var stillEscrowed = await itemStore.GetAsync(created.EscrowItemIds.Single(), CancellationToken.None);
            Assert.NotNull(stillEscrowed);
            Assert.Equal(1L, stillEscrowed.OwnerId);
            var claimWriter = new PersistenceContractWriteModel(source, itemStore, wallets,
                () => now + 100_000_000, contractsSchema, expiryJobs);
            Assert.True(await claimWriter.FinishAuctionAsync(created.ContractId, 300, 301, false, false, CancellationToken.None));
            var delivered = await itemStore.GetAsync(created.EscrowItemIds.Single(), CancellationToken.None);
            Assert.NotNull(delivered);
            Assert.Equal((300L, 600L, ItemFlags.Hangar), (delivered.OwnerId, delivered.LocationId, delivered.Flag));
            Assert.Equal(0m, await wallets.AccountBalanceAsync(new WalletAccount(100), CancellationToken.None));
            Assert.Equal(4000m, await wallets.AccountBalanceAsync(new WalletAccount(300), CancellationToken.None));
            var issuerClaims = await Task.WhenAll(
                claimWriter.FinishAuctionAsync(created.ContractId, 100, 200, true, false, CancellationToken.None).AsTask(),
                claimWriter.FinishAuctionAsync(created.ContractId, 100, 200, true, false, CancellationToken.None).AsTask());
            Assert.All(issuerClaims, claim => Assert.True(claim));
            Assert.True(await claimWriter.FinishAuctionAsync(created.ContractId, 300, 301, false, false, CancellationToken.None));
            Assert.Equal(0m, await wallets.AccountBalanceAsync(new WalletAccount(100), CancellationToken.None));
            Assert.Equal(4000m, await wallets.AccountBalanceAsync(new WalletAccount(300), CancellationToken.None));
            await using (var taxEntries = source.CreateCommand($"""
                SELECT ref_type_id, amount FROM {walletSchema}.journal
                WHERE owner_id = 100 AND reference_id = $1
                """))
            {
                taxEntries.Parameters.AddWithValue(created.ContractId);
                var entries = new List<(int RefType, decimal Amount)>();
                await using var taxReader = await taxEntries.ExecuteReaderAsync();
                while (await taxReader.ReadAsync()) entries.Add((taxReader.GetInt32(0), taxReader.GetDecimal(1)));
                Assert.Contains((67, 1000m), entries);
                Assert.Contains((73, -1000m), entries);
                Assert.Contains((75, -50m), entries);
                Assert.Contains((82, 50m), entries);
            }
            await using var read = source.CreateCommand($"SELECT status, acceptor_id FROM {contractsSchema}.contract_records WHERE contract_id=$1");
            read.Parameters.AddWithValue(created.ContractId);
            await using var reader = await read.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal((short)4, reader.GetInt16(0));
            Assert.Equal(300L, reader.GetInt64(1));
        }
        finally
        {
            foreach (var schema in new[] { contractsSchema, inventorySchema, walletSchema, schedulerSchema })
            {
                await using var cleanup = source.CreateCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE");
                await cleanup.ExecuteNonQueryAsync();
            }
        }
    }

    [PgFact]
    public async Task Auction_rejection_and_bidding_preserve_escrow_in_both_orders_and_after_upgrade()
    {
        var pgUrl = Environment.GetEnvironmentVariable("EVE_PG_URL")
            ?? throw new InvalidOperationException("EVE_PG_URL must name the assigned PostgreSQL lane");
        var suffix = Guid.NewGuid().ToString("N");
        var contractsSchema = $"reject_auction_{suffix}";
        var inventorySchema = $"reject_auction_items_{suffix}";
        var walletSchema = $"reject_auction_wallet_{suffix}";
        var schedulerSchema = $"reject_auction_jobs_{suffix}";
        await using var source = NpgsqlDataSource.Create(PgConnection.ToConnectionString(pgUrl));
        await Migrations.ApplyAsync(source, contractsSchema, PersistenceContractReadModel.MigrationSet()
            .TakeWhile(migration => migration.Name != "0014_restore_auctions_rejected_with_active_bids"));
        await PgItemStore.MigrateAsync(source, inventorySchema);
        await PgWalletStore.MigrateAsync(source, walletSchema);
        await Eve.Scheduler.DurableScheduler.MigrateAsync(source, schedulerSchema);
        try
        {
            const long issuer = 100, corporation = 200, bidder = 300, manager = 400, station = 600;
            long now = 1_800_000_000_000;
            var itemStore = new PgItemStore(source, inventorySchema);
            var wallets = new WalletTransactions(source, walletSchema);
            var scheduler = new Eve.Scheduler.DurableScheduler(source, () => now, schema: schedulerSchema);
            var expiry = new ContractExpiryJobs(source, itemStore, wallets, scheduler, contractsSchema);
            var writer = new PersistenceContractWriteModel(source, itemStore, wallets, () => now, contractsSchema, expiry);
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                foreach (var owner in new[] { issuer, bidder })
                    await wallets.EnsureAsync(connection, transaction, owner);
                await using var fund = new NpgsqlCommand(
                    $"UPDATE {walletSchema}.balances SET isk = CASE WHEN owner_id = 100 THEN 30000 ELSE 5000 END",
                    connection, transaction);
                await fund.ExecuteNonQueryAsync();
                await transaction.CommitAsync();
            }

            async Task<CreatedContract> AuctionAsync()
            {
                await using var connection = await source.OpenConnectionAsync();
                await using var transaction = await connection.BeginTransactionAsync();
                var item = await itemStore.CreateAsync(connection, transaction,
                    new NewItem(34, issuer, station, ItemFlags.Hangar, Quantity: 1));
                await transaction.CommitAsync();
                return await writer.CreateContractAsync(new CreateItemExchangeRequest(
                    IssuerCharacterId: issuer, IssuerCorporationId: corporation, IsCorporationIssued: false,
                    StartStationId: station, StartStationDivision: ItemFlags.Hangar, Availability: 2, AssigneeId: corporation,
                    ExpiryMinutes: 1440, Price: 1000, Reward: 0, BrokerFee: 10000, Deposit: 0, SalesTax: 0,
                    WalletAccountKey: 1000, Title: "Assigned auction", Description: "", OutstandingLimit: 10,
                    Items: [new ContractOfferedItem(item, 1)], ContractType: 2), CancellationToken.None);
            }

            Task<bool> RejectAsync(long id) =>
                writer.CompleteContractAsync(id, 6, manager, corporation, 0, station, true, CancellationToken.None).AsTask();
            Task<bool> BidAsync(long id) =>
                writer.PlaceBidAsync(id, bidder, corporation, 0, false, 1000, 1000, CancellationToken.None).AsTask();

            var rejected = await AuctionAsync();
            Assert.True(await RejectAsync(rejected.ContractId));
            Assert.Equal("ConContractNotOutstanding",
                (await Assert.ThrowsAsync<ContractUserErrorException>(() => BidAsync(rejected.ContractId))).Message);
            Assert.Equal(5000m, await wallets.AccountBalanceAsync(new WalletAccount(bidder), CancellationToken.None));

            var bidFirst = await AuctionAsync();
            Assert.True(await BidAsync(bidFirst.ContractId));
            Assert.Equal("ConContractNotAvailable",
                (await Assert.ThrowsAsync<ContractUserErrorException>(() => RejectAsync(bidFirst.ContractId))).Message);
            Assert.Equal(4000m, await wallets.AccountBalanceAsync(new WalletAccount(bidder), CancellationToken.None));

            // Recreate the legacy row after a bid settled but the old rejection still succeeded.
            await using (var legacy = source.CreateCommand($"""
                UPDATE {contractsSchema}.contract_records SET status = 6, date_completed_filetime = $2
                WHERE contract_id = $1
                """))
            {
                legacy.Parameters.AddWithValue(bidFirst.ContractId);
                legacy.Parameters.AddWithValue(Eve.Services.Py.FileTimeFromUnixMs(now));
                Assert.Equal(1, await legacy.ExecuteNonQueryAsync());
            }
            now += (long)TimeSpan.FromDays(2).TotalMilliseconds;
            await PersistenceContractReadModel.MigrateAsync(source, contractsSchema);
            await using (var read = source.CreateCommand(
                $"SELECT status FROM {contractsSchema}.contract_records WHERE contract_id = $1"))
            {
                read.Parameters.AddWithValue(rejected.ContractId);
                Assert.Equal((short)6, Assert.IsType<short>(await read.ExecuteScalarAsync()));
            }
            Assert.True(await writer.DeleteContractAsync(rejected.ContractId, issuer, corporation, false, CancellationToken.None));
            Assert.True(await writer.FinishAuctionAsync(bidFirst.ContractId, bidder, corporation, false, false, CancellationToken.None));
            Assert.True(await writer.FinishAuctionAsync(bidFirst.ContractId, issuer, corporation, true, false, CancellationToken.None));

            var returned = await itemStore.GetAsync(rejected.EscrowItemIds.Single());
            var delivered = await itemStore.GetAsync(bidFirst.EscrowItemIds.Single());
            Assert.NotNull(returned);
            Assert.NotNull(delivered);
            Assert.Equal((issuer, station, ItemFlags.Hangar), (returned.OwnerId, returned.LocationId, returned.Flag));
            Assert.Equal((bidder, station, ItemFlags.Hangar), (delivered.OwnerId, delivered.LocationId, delivered.Flag));
            Assert.Equal(11000m, await wallets.AccountBalanceAsync(new WalletAccount(issuer), CancellationToken.None));
            Assert.Equal(4000m, await wallets.AccountBalanceAsync(new WalletAccount(bidder), CancellationToken.None));
        }
        finally
        {
            foreach (var schema in new[] { contractsSchema, inventorySchema, walletSchema, schedulerSchema })
            {
                await using var cleanup = source.CreateCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE");
                await cleanup.ExecuteNonQueryAsync();
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delete_auction_returns_escrow_only_when_no_bid_was_placed(bool hasBid)
    {
        var connectionString = Environment.GetEnvironmentVariable("EVE_PG_URL")
            ?? throw new InvalidOperationException("EVE_PG_URL must name the assigned PostgreSQL lane");
        var suffix = Guid.NewGuid().ToString("N");
        var contractsSchema = $"contract_delete_{suffix}";
        var inventorySchema = $"contract_delete_items_{suffix}";
        var walletSchema = $"contract_delete_wallet_{suffix}";
        var schedulerSchema = $"contract_delete_jobs_{suffix}";
        await using var source = NpgsqlDataSource.Create(PgConnection.ToConnectionString(connectionString));
        await PersistenceContractReadModel.MigrateAsync(source, contractsSchema);
        await PgItemStore.MigrateAsync(source, inventorySchema);
        await PgWalletStore.MigrateAsync(source, walletSchema);
        await Eve.Scheduler.DurableScheduler.MigrateAsync(source, schedulerSchema);
        try
        {
            var itemStore = new PgItemStore(source, inventorySchema);
            var wallets = new WalletTransactions(source, walletSchema);
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                foreach (var owner in new long[] { 100, 300 }) await wallets.EnsureAsync(connection, transaction, owner);
                await using var seed = new NpgsqlCommand($"UPDATE {walletSchema}.balances SET isk=1000 WHERE account_key=1000", connection, transaction);
                await seed.ExecuteNonQueryAsync();
                await transaction.CommitAsync();
            }
            long itemId;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                itemId = await itemStore.CreateAsync(connection, transaction,
                    new NewItem(34, 100, 600, ItemFlags.Hangar, Quantity: 1), CancellationToken.None);
                await transaction.CommitAsync();
            }
            const long now = 1_800_000_000_000;
            var scheduler = new Eve.Scheduler.DurableScheduler(source, () => now, schema: schedulerSchema);
            var expiryJobs = new ContractExpiryJobs(source, itemStore, wallets, scheduler, contractsSchema);
            var writer = new PersistenceContractWriteModel(source, itemStore, wallets, () => now, contractsSchema, expiryJobs);
            var created = await writer.CreateContractAsync(new Eve.Services.Core.CreateItemExchangeRequest(
                IssuerCharacterId: 100, IssuerCorporationId: 200, IsCorporationIssued: false,
                StartStationId: 600, StartStationDivision: ItemFlags.Hangar, Availability: 0, AssigneeId: 0,
                ExpiryMinutes: 1440, Price: 100, Reward: 25, BrokerFee: 0, Deposit: 0, SalesTax: 0,
                WalletAccountKey: 1000, Title: "Auction", Description: "", OutstandingLimit: 500,
                Items: [new Eve.Services.Core.ContractOfferedItem(itemId, 1)], ContractType: 2, Collateral: 2000),
                CancellationToken.None);
            if (hasBid)
            {
                Assert.True(await writer.PlaceBidAsync(created.ContractId, 300, 301, 0, false, 1000, 1000, CancellationToken.None));
                var escrowed = await itemStore.GetAsync(created.EscrowItemIds.Single(), CancellationToken.None);
                Assert.NotNull(escrowed);
                var error = await Assert.ThrowsAsync<ContractUserErrorException>(() =>
                    writer.DeleteContractAsync(created.ContractId, 100, 200, false, CancellationToken.None).AsTask());
                Assert.Equal("ConContractNotOutstanding", error.Message);
                var stillEscrowed = await itemStore.GetAsync(escrowed.Id, CancellationToken.None);
                Assert.NotNull(stillEscrowed);
                Assert.Equal((escrowed.OwnerId, escrowed.LocationId, escrowed.Flag),
                    (stillEscrowed.OwnerId, stillEscrowed.LocationId, stillEscrowed.Flag));
                Assert.Equal(975m, await wallets.AccountBalanceAsync(new WalletAccount(100), CancellationToken.None));
                Assert.Equal(0m, await wallets.AccountBalanceAsync(new WalletAccount(300), CancellationToken.None));
                var pendingJobs = await scheduler.ListAsync(ContractExpiryJobs.JobKind, "pending", cancellationToken: CancellationToken.None);
                Assert.Contains(pendingJobs, job => job.Key == created.ContractId.ToString(System.Globalization.CultureInfo.InvariantCulture));
                await using var unchanged = source.CreateCommand($"""
                    SELECT status = 0 AND reward_escrow = 25
                        AND EXISTS (SELECT 1 FROM {contractsSchema}.contract_bids WHERE contract_id = $1 AND NOT is_refunded)
                        AND NOT EXISTS (SELECT 1 FROM {walletSchema}.journal WHERE reference_id = $1 AND ref_type_id IN (64, 66))
                    FROM {contractsSchema}.contract_records WHERE contract_id = $1
                    """);
                unchanged.Parameters.AddWithValue(created.ContractId);
                Assert.True(await unchanged.ExecuteScalarAsync() is true);
                return;
            }

            Assert.True(await writer.DeleteContractAsync(created.ContractId, 100, 200, false, CancellationToken.None));
            Assert.True(await writer.DeleteContractAsync(created.ContractId, 100, 200, false, CancellationToken.None));
            var returned = await itemStore.GetAsync(created.EscrowItemIds.Single(), CancellationToken.None);
            Assert.NotNull(returned);
            Assert.Equal((100L, 600L, ItemFlags.Hangar), (returned.OwnerId, returned.LocationId, returned.Flag));
            Assert.Equal(1000m, await wallets.AccountBalanceAsync(new WalletAccount(100), CancellationToken.None));
            Assert.Equal(1000m, await wallets.AccountBalanceAsync(new WalletAccount(300), CancellationToken.None));
            var jobs = await scheduler.ListAsync(ContractExpiryJobs.JobKind, "pending", cancellationToken: CancellationToken.None);
            Assert.DoesNotContain(jobs, job => job.Key == created.ContractId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            await using var read = source.CreateCommand($"SELECT status, reward_escrow FROM {contractsSchema}.contract_records WHERE contract_id=$1");
            read.Parameters.AddWithValue(created.ContractId);
            await using var reader = await read.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal((short)5, reader.GetInt16(0));
            Assert.Equal(0m, reader.GetDecimal(1));
        }
        finally
        {
            foreach (var schema in new[] { contractsSchema, inventorySchema, walletSchema, schedulerSchema })
            {
                await using var cleanup = source.CreateCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE");
                await cleanup.ExecuteNonQueryAsync();
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Expired_item_exchange_returns_escrow_and_reward_and_marks_the_contract_expired(bool protectedContainer)
    {
        var connectionString = Environment.GetEnvironmentVariable("EVE_PG_URL")
            ?? throw new InvalidOperationException("EVE_PG_URL must name the assigned PostgreSQL lane");
        var suffix = Guid.NewGuid().ToString("N");
        var contractsSchema = $"contract_expiry_{suffix}";
        var inventorySchema = $"contract_expiry_items_{suffix}";
        var walletSchema = $"contract_expiry_wallet_{suffix}";
        var schedulerSchema = $"contract_expiry_jobs_{suffix}";
        var eventsSchema = $"contract_expiry_events_{suffix}";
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
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await wallets.EnsureAsync(connection, transaction, 100);
                await using var seed = new NpgsqlCommand($"UPDATE {walletSchema}.balances SET isk=1000 WHERE owner_id=100 AND account_key=1000", connection, transaction);
                await seed.ExecuteNonQueryAsync();
                await transaction.CommitAsync();
            }
            var revision = Guid.NewGuid();
            long itemId;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                itemId = await itemStore.CreateAsync(connection, transaction,
                    new NewItem(protectedContainer ? 17363 : 34, 100, 600, ItemFlags.Hangar, 1, protectedContainer));
                if (protectedContainer)
                {
                    await itemStore.SetSecureConfigurationAsync(connection, transaction, itemId, 1, default);
                    await itemStore.SetSecurePasswordAsync(connection, transaction, itemId, 1, new byte[48], revision, true, default);
                }
                await transaction.CommitAsync();
            }
            const long createdAt = 1_800_000_000_000;
            var scheduler = new Eve.Scheduler.DurableScheduler(source, () => createdAt, schema: schedulerSchema);
            var events = new Eve.Events.EventBus(source, scheduler, schema: eventsSchema);
            var jobs = new ContractExpiryJobs(source, itemStore, wallets, scheduler, contractsSchema, events);
            var writer = new PersistenceContractWriteModel(source, itemStore, wallets, () => createdAt, contractsSchema, jobs, events);
            var request = new Eve.Services.Core.CreateItemExchangeRequest(
                IssuerCharacterId: 100, IssuerCorporationId: 200, IsCorporationIssued: false,
                StartStationId: 600, StartStationDivision: ItemFlags.Hangar, Availability: 0, AssigneeId: 0,
                ExpiryMinutes: 1440, Price: 0, Reward: 50, BrokerFee: 0, Deposit: 0, SalesTax: 0,
                WalletAccountKey: 1000, Title: "Expiry", Description: "", OutstandingLimit: 500,
                Items: [new Eve.Services.Core.ContractOfferedItem(itemId, 1)]);
            if (protectedContainer)
            {
                var refused = await Assert.ThrowsAsync<PostgresException>(async () =>
                {
                    await writer.CreateContractAsync(request, CancellationToken.None);
                });
                Assert.Equal(PgItemStore.SecurePasswordRequired, refused.SqlState);
                Assert.Equal(600L, (await itemStore.GetAsync(itemId))!.LocationId);
            }

            Eve.Services.Core.CreatedContract created;
            using (PgItemStore.AuthorizeSecureContainerItems(protectedContainer ? [revision] : []))
                created = await writer.CreateContractAsync(request, CancellationToken.None);
            var scheduled = await scheduler.ListAsync(ContractExpiryJobs.JobKind, "pending", cancellationToken: CancellationToken.None);
            Assert.Contains(scheduled, job => job.Key == created.ContractId.ToString(System.Globalization.CultureInfo.InvariantCulture)
                && job.RunAtMs == createdAt + 86_400_000);

            const long restartedAt = createdAt + 86_400_001;
            var restartedScheduler = new Eve.Scheduler.DurableScheduler(source, () => restartedAt, schema: schedulerSchema);
            var restartedJobs = new ContractExpiryJobs(source, itemStore, wallets, restartedScheduler, contractsSchema, events);
            restartedJobs.Register();
            Assert.Equal(1, await restartedScheduler.RunDueAsync());
            Assert.False(await jobs.SettleExpiredAsync(created.ContractId, 1_900_000_000_000, CancellationToken.None));
            var returned = await itemStore.GetAsync(created.EscrowItemIds.Single(), CancellationToken.None);
            Assert.NotNull(returned);
            Assert.Equal((100L, 600L, ItemFlags.Hangar), (returned.OwnerId, returned.LocationId, returned.Flag));
            Assert.Equal(!protectedContainer, await itemStore.CanReadSecureContainerAsync(itemId, new HashSet<Guid>(), default));
            Assert.Equal(1000m, await wallets.AccountBalanceAsync(new WalletAccount(100), CancellationToken.None));
            await using var read = source.CreateCommand($"SELECT status, reward_escrow FROM {contractsSchema}.contract_records WHERE contract_id=$1");
            read.Parameters.AddWithValue(created.ContractId);
            await using var reader = await read.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal((short)0, reader.GetInt16(0));
            Assert.Equal(0m, reader.GetDecimal(1));
            await reader.DisposeAsync();
            await using var notices = source.CreateCommand($"SELECT array_agg(payload->>'name' ORDER BY id) FROM {eventsSchema}.outbox WHERE topic = $1 AND payload->>'name' <> 'OnItemChange'");
            notices.Parameters.AddWithValue(Eve.Host.Persistence.ContractNotifications.Topic);
            Assert.Equal(new[] { "OnContractCreated", "OnContractFailed" },
                (string[])(await notices.ExecuteScalarAsync())!);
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
    public async Task Concurrent_accepts_and_bids_settle_once_under_contract_row_lock()
    {
        var connectionString = Environment.GetEnvironmentVariable("EVE_PG_URL")
            ?? throw new InvalidOperationException("EVE_PG_URL must name the assigned PostgreSQL lane");
        var suffix = Guid.NewGuid().ToString("N");
        var contractsSchema = $"contract_race_{suffix}";
        var inventorySchema = $"contract_race_items_{suffix}";
        var walletSchema = $"contract_race_wallet_{suffix}";
        await using var source = NpgsqlDataSource.Create(PgConnection.ToConnectionString(connectionString));
        await PersistenceContractReadModel.MigrateAsync(source, contractsSchema);
        await PgItemStore.MigrateAsync(source, inventorySchema);
        await PgWalletStore.MigrateAsync(source, walletSchema);
        try
        {
            var itemStore = new PgItemStore(source, inventorySchema);
            var wallets = new WalletTransactions(source, walletSchema);
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                foreach (var owner in new long[] { 100, 300, 400, 500, 600 })
                    await wallets.EnsureAsync(connection, transaction, owner);
                await using var seed = new NpgsqlCommand($"UPDATE {walletSchema}.balances SET isk=100000 WHERE account_key=1000", connection, transaction);
                await seed.ExecuteNonQueryAsync();
                await transaction.CommitAsync();
            }
            long offeredItemId;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                offeredItemId = await itemStore.CreateAsync(connection, transaction,
                    new NewItem(34, 100, 600, ItemFlags.Hangar, Quantity: 2), CancellationToken.None);
                await transaction.CommitAsync();
            }
            var writer = new PersistenceContractWriteModel(source, itemStore, wallets, () => 1_800_000_000_000, contractsSchema);
            var exchange = await writer.CreateItemExchangeAsync(new Eve.Services.Core.CreateItemExchangeRequest(
                IssuerCharacterId: 100, IssuerCorporationId: 200, IsCorporationIssued: false,
                StartStationId: 600, StartStationDivision: ItemFlags.Hangar, Availability: 0, AssigneeId: 0,
                ExpiryMinutes: 1440, Price: 100, Reward: 0, BrokerFee: 0, Deposit: 0, SalesTax: 0,
                WalletAccountKey: 1000, Title: "Concurrent exchange", Description: "", OutstandingLimit: 500,
                Items: [new Eve.Services.Core.ContractOfferedItem(offeredItemId, 1)]), CancellationToken.None);

            async Task<bool> TryAccept(long characterId)
            {
                try
                {
                    await writer.AcceptContractAsync(exchange.ContractId, characterId, characterId + 1000, 0,
                        false, 1000, 600, CancellationToken.None);
                    return true;
                }
                catch (Eve.Services.Core.ContractUserErrorException)
                {
                    return false;
                }
            }
            var acceptResults = await Task.WhenAll(TryAccept(300), TryAccept(400));
            Assert.Single(acceptResults, accepted => accepted);
            var acceptWinner = acceptResults[0] ? 300L : 400L;
            var acceptLoser = acceptWinner == 300 ? 400 : 300;
            var receivedItem = await itemStore.GetAsync(exchange.EscrowItemIds.Single(), CancellationToken.None);
            Assert.NotNull(receivedItem);
            Assert.Equal(acceptWinner, receivedItem.OwnerId);
            Assert.Equal(100000m, await wallets.AccountBalanceAsync(new WalletAccount(acceptLoser), CancellationToken.None));
            Assert.Equal(99900m, await wallets.AccountBalanceAsync(new WalletAccount(acceptWinner), CancellationToken.None));
            Assert.Equal(100100m, await wallets.AccountBalanceAsync(new WalletAccount(100), CancellationToken.None));

            long auctionItemId;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                auctionItemId = await itemStore.CreateAsync(connection, transaction,
                    new NewItem(34, 100, 600, ItemFlags.Hangar, Quantity: 1), CancellationToken.None);
                await transaction.CommitAsync();
            }
            var auction = await writer.CreateContractAsync(new Eve.Services.Core.CreateItemExchangeRequest(
                IssuerCharacterId: 100, IssuerCorporationId: 200, IsCorporationIssued: false,
                StartStationId: 600, StartStationDivision: ItemFlags.Hangar, Availability: 0, AssigneeId: 0,
                ExpiryMinutes: 1440, Price: 10000, Reward: 0, BrokerFee: 0, Deposit: 0, SalesTax: 0,
                WalletAccountKey: 1000, Title: "Concurrent auction", Description: "", OutstandingLimit: 500,
                Items: [new Eve.Services.Core.ContractOfferedItem(auctionItemId, 1)], ContractType: 2,
                Collateral: 20000), CancellationToken.None);
            async Task<bool> TryBid(long characterId)
            {
                try
                {
                    return await writer.PlaceBidAsync(auction.ContractId, characterId, characterId + 1000, 0,
                        false, 1000, 10000, CancellationToken.None);
                }
                catch (Eve.Services.Core.ContractUserErrorException)
                {
                    return false;
                }
            }
            var bidResults = await Task.WhenAll(TryBid(500), TryBid(600));
            Assert.Single(bidResults, accepted => accepted);
            var bidWinner = bidResults[0] ? 500L : 600L;
            var bidLoser = bidWinner == 500 ? 600 : 500;
            Assert.Equal(90000m, await wallets.AccountBalanceAsync(new WalletAccount(bidWinner), CancellationToken.None));
            Assert.Equal(100000m, await wallets.AccountBalanceAsync(new WalletAccount(bidLoser), CancellationToken.None));
            await using (var bids = source.CreateCommand($"SELECT bidder_id, is_refunded FROM {contractsSchema}.contract_bids WHERE contract_id=$1"))
            {
                bids.Parameters.AddWithValue(auction.ContractId);
                await using var reader = await bids.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal((bidWinner, false), (reader.GetInt64(0), reader.GetBoolean(1)));
                Assert.False(await reader.ReadAsync());
            }
            var auctionEscrow = await itemStore.GetAsync(auction.EscrowItemIds.Single(), CancellationToken.None);
            Assert.NotNull(auctionEscrow);
            Assert.Equal(1L, auctionEscrow.OwnerId);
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

    [Theory]
    [InlineData(1, false, false)]
    [InlineData(1, true, false)]
    [InlineData(2, false, false)]
    [InlineData(2, false, true)]
    [InlineData(3, false, false)]
    public async Task Contract_actions_waiting_for_the_row_lock_cannot_cross_expiry(int contractType, bool reject, bool deleteWithBid)
    {
        var connectionString = Environment.GetEnvironmentVariable("EVE_PG_URL")
            ?? throw new InvalidOperationException("EVE_PG_URL must name the assigned PostgreSQL lane");
        var suffix = Guid.NewGuid().ToString("N");
        var contractsSchema = $"contract_clock_{suffix}";
        var inventorySchema = $"contract_clock_items_{suffix}";
        var walletSchema = $"contract_clock_wallet_{suffix}";
        const long initialMs = 1_800_000_000_000;
        const long contractId = 1;
        const long issuer = 100;
        const long actor = 300;
        var expiryMs = initialMs + 1000;
        var clockMs = initialMs;

        await using var source = NpgsqlDataSource.Create(PgConnection.ToConnectionString(connectionString));
        await PersistenceContractReadModel.MigrateAsync(source, contractsSchema);
        await PgItemStore.MigrateAsync(source, inventorySchema);
        await PgWalletStore.MigrateAsync(source, walletSchema);
        try
        {
            var items = new PgItemStore(source, inventorySchema);
            var wallets = new WalletTransactions(source, walletSchema);
            long wrapId = 0;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await wallets.EnsureAsync(connection, transaction, issuer);
                await wallets.EnsureAsync(connection, transaction, actor);
                await using var balance = new NpgsqlCommand(
                    $"UPDATE {walletSchema}.balances SET isk=100000 WHERE account_key=1000", connection, transaction);
                await balance.ExecuteNonQueryAsync();
                if (contractType == 3)
                    wrapId = await items.CreateAsync(connection, transaction,
                        new NewItem(3468, 1, 9_300_000_000L + contractId, ItemFlags.Hangar, Singleton: true), default);
                await using var seed = new NpgsqlCommand($"""
                    INSERT INTO {contractsSchema}.contract_records
                        (contract_id, issuer_id, issuer_corporation_id, assignee_id, contract_type, status,
                         availability, start_station_id, end_station_id, date_expired_filetime, created_at_filetime,
                         price_isk, collateral_isk, plastic_wrap_item_id, num_days)
                    VALUES ($1,$2,200,$3,$4,0,$5,600,601,$6,$7,$8,$9,$10,1)
                    """, connection, transaction);
                seed.Parameters.AddWithValue(contractId);
                seed.Parameters.AddWithValue(issuer);
                seed.Parameters.AddWithValue(reject ? actor : 0L);
                seed.Parameters.AddWithValue((short)contractType);
                seed.Parameters.AddWithValue((short)(reject ? 1 : 0));
                seed.Parameters.AddWithValue(Eve.Services.Py.FileTimeFromUnixMs(expiryMs));
                seed.Parameters.AddWithValue(Eve.Services.Py.FileTimeFromUnixMs(initialMs));
                seed.Parameters.AddWithValue(contractType == 3 ? 0m : 10000m);
                seed.Parameters.AddWithValue(contractType == 3 ? 5000m : 0m);
                seed.Parameters.AddWithValue(wrapId);
                await seed.ExecuteNonQueryAsync();
                if (deleteWithBid)
                {
                    await using var bid = new NpgsqlCommand($"""
                        INSERT INTO {contractsSchema}.contract_bids (contract_id, bidder_id, amount, created_at_filetime)
                        VALUES ($1,$2,10000,$3)
                        """, connection, transaction);
                    bid.Parameters.AddWithValue(contractId);
                    bid.Parameters.AddWithValue(actor);
                    bid.Parameters.AddWithValue(Eve.Services.Py.FileTimeFromUnixMs(initialMs));
                    await bid.ExecuteNonQueryAsync();
                }
                await transaction.CommitAsync();
            }

            var writer = new PersistenceContractWriteModel(source, items, wallets,
                () => Interlocked.Read(ref clockMs), contractsSchema);
            await using var locker = await source.OpenConnectionAsync();
            await using var rowLock = await locker.BeginTransactionAsync();
            await using var hold = new NpgsqlCommand(
                $"SELECT 1 FROM {contractsSchema}.contract_records WHERE contract_id=$1 FOR UPDATE", locker, rowLock);
            hold.Parameters.AddWithValue(contractId);
            await hold.ExecuteScalarAsync();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            Task attempt = (contractType, reject, deleteWithBid) switch
            {
                (2, _, true) => writer.DeleteContractAsync(contractId, issuer, 200, false, deadline.Token).AsTask(),
                (2, _, false) => writer.PlaceBidAsync(contractId, actor, 301, 0, false, 1000, 10000, deadline.Token).AsTask(),
                (_, true, _) => writer.CompleteContractAsync(contractId, 6, actor, 301, 0, 600, false, deadline.Token).AsTask(),
                _ => writer.AcceptContractAsync(contractId, actor, 301, 0, false, 1000, 600, deadline.Token).AsTask(),
            };
            await using var waiting = source.CreateCommand(
                "SELECT EXISTS (SELECT FROM pg_stat_activity WHERE $1 = ANY(pg_blocking_pids(pid)))");
            waiting.Parameters.AddWithValue(locker.ProcessID);
            while (await waiting.ExecuteScalarAsync(deadline.Token) is not true)
                await Task.Delay(20, deadline.Token);
            Interlocked.Exchange(ref clockMs, contractType == 2 ? expiryMs : expiryMs + 1);
            await rowLock.RollbackAsync();

            var error = await Assert.ThrowsAsync<ContractUserErrorException>(() => attempt);
            Assert.Equal(contractType != 2 && reject ? "ConContractNotAvailable" : "ConContractNotOutstanding", error.Message);
            await using var unchanged = source.CreateCommand($"""
                SELECT status=0 AND acceptor_id=0 AND collateral_escrow=0 AND
                    (SELECT count(*) FROM {contractsSchema}.contract_bids WHERE contract_id=$1 AND NOT is_refunded)=$2
                FROM {contractsSchema}.contract_records WHERE contract_id=$1
                """);
            unchanged.Parameters.AddWithValue(contractId);
            unchanged.Parameters.AddWithValue(deleteWithBid ? 1 : 0);
            Assert.True(await unchanged.ExecuteScalarAsync() is true);
            Assert.Equal(100000m, await wallets.AccountBalanceAsync(new WalletAccount(actor), default));
            if (wrapId != 0)
                Assert.Equal(1L, (await items.GetAsync(wrapId, default))!.OwnerId);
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

    private static async Task SeedAsync(NpgsqlDataSource source, string schema, long now)
    {
        await using var connection = await source.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"""
            INSERT INTO "{schema}".contract_records
                (contract_id, issuer_id, issuer_corporation_id, is_corporation_issued, acceptor_id, assignee_id,
                 contract_type, status, start_station_id, end_station_id, date_accepted_filetime,
                 date_expired_filetime, num_days, reward_escrow, created_at_filetime)
            VALUES
                (1, 100, 200, false, 0, 100, 1, 0, 0, 0, 0, $1, 0, 10, $2),
                (2, 101, 200, false, 100, 0, 3, 1, 3001, 3002, $2 - 864000000000, $1, 5, 20, $2),
                (3, 101, 200, true, 0, 0, 1, 7, 0, 0, 0, $1, 0, 7, $2),
                (4, 102, 200, false, 100, 0, 1, 6, 0, 0, 0, $1, 0, 2, $2),
                (5, 100, 200, false, 0, 0, 1, 0, 0, 0, 0, $3, 0, 5, $2),
                (6, 106, 200, false, 0, 400, 2, 0, 0, 0, 0, $1, 0, 0, $2),
                (7, 107, 200, false, 0, 300, 2, 0, 0, 0, 0, $1, 0, 0, $2)
            """, connection);
        command.Parameters.AddWithValue(now + 10_000_000L);
        command.Parameters.AddWithValue(now);
        command.Parameters.AddWithValue(now - 1L);
        await command.ExecuteNonQueryAsync();

        await using var items = new NpgsqlCommand($"""
            INSERT INTO "{schema}".contract_items (contract_id, item_id, type_id, quantity, in_crate, is_package)
            VALUES (1, 9001, 34, 3, true, false), (1, 9002, 35, 5, false, true), (3, 9003, 36, 1, true, false)
            """, connection);
        await items.ExecuteNonQueryAsync();
    }
}
