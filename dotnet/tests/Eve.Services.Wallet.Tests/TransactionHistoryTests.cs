using Eve.Data;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Wallet;
using Npgsql;

namespace Eve.Services.Wallet.Tests;

public sealed class PgFactAttribute : FactAttribute
{
    public PgFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("EVE_PG_URL") is null)
            Skip = "EVE_PG_URL is not set";
    }
}

public class TransactionHistoryTests
{
    private sealed class Sink : IPacketSink
    {
        public void Send(PyValue packet) { }
    }

    [PgFact]
    public async Task A_month_query_returns_every_journal_row_in_that_month()
    {
        var schema = $"wl_{Guid.NewGuid():N}"[..20];
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        try
        {
            await PgWalletStore.MigrateAsync(source, schema);
            var wallets = new PgWalletStore(source, schema);
            var transactions = new WalletTransactions(source, schema);
            const long ownerId = 140_000_001;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await wallets.OpenAsync(connection, transaction, ownerId, 0m, 0);
                var monthStart = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
                for (var i = 0; i < 125; i++)
                    await transactions.AdjustAsync(connection, transaction, ownerId, 1m, 1, 1, "Journal test",
                        monthStart.ToUnixTimeMilliseconds() + i, $"journal-{i}");
                await transactions.AdjustAsync(connection, transaction, ownerId, 1m, 1, 1, "Other month",
                    monthStart.AddMonths(1).ToUnixTimeMilliseconds(), "other-month");
                await transaction.CommitAsync();
            }

            var session = new ClientSession(new Sink()) { CharacterId = ownerId };
            var service = new AccountService(wallets, transactions: transactions);
            var result = await service.GetTransactions(new ServiceCall
            {
                Session = session,
                Method = "GetTransactions",
                Args = [new PyInt(1000), new PyInt(2024), new PyInt(1), PyBool.False],
                CallId = new PyInt(1),
            });

            Assert.Equal(125, Assert.IsType<PyList>(result).Items.Count);
        }
        finally
        {
            await using var command = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await command.ExecuteNonQueryAsync();
        }
    }

    [PgFact]
    public async Task GetTransactions_sends_the_hunter_and_victim_for_player_bounty_prize()
    {
        const long hunterId = 140_000_010;
        const long victimId = 140_000_011;
        var entries = await ReadJournalRowsAsync(
            new JournalRowFixture(hunterId, 1m, victimId, 17, victimId, "Player bounty prize"));

        AssertJournalFields(entries[hunterId], "Player bounty prize", victimId, hunterId, victimId);
    }

    [PgFact]
    public async Task GetTransactions_keeps_the_ordering_wallet_as_owner1_for_broker_fee_rows()
    {
        const long orderOwnerId = 140_000_020;
        const long brokerOwnerId = 140_000_021;
        const long stationId = 60_000_020;
        var entries = await ReadJournalRowsAsync(
            new JournalRowFixture(orderOwnerId, -1m, brokerOwnerId, 46, stationId, "Broker fee debit"),
            new JournalRowFixture(brokerOwnerId, 1m, orderOwnerId, 46, stationId, "Broker fee credit"));

        AssertJournalFields(entries[orderOwnerId], "Broker fee debit", orderOwnerId, brokerOwnerId, stationId);
        AssertJournalFields(entries[brokerOwnerId], "Broker fee credit", brokerOwnerId, orderOwnerId, stationId);
    }

    [PgFact]
    public async Task GetTransactions_names_the_wallet_owner_for_negative_market_escrow()
    {
        const long buyerId = 140_000_030;
        const long stationOwnerId = 140_000_031;
        const long stationId = 60_000_030;
        var entries = await ReadJournalRowsAsync(
            new JournalRowFixture(buyerId, -10m, stationOwnerId, 42, stationId, "Escrow with station owner"),
            new JournalRowFixture(buyerId, -5m, 0, 42, stationId, "Escrow without station owner"));

        AssertJournalFields(entries[buyerId], "Escrow with station owner", buyerId, buyerId, stationId);
        AssertJournalFields(entries[buyerId], "Escrow without station owner", buyerId, buyerId, stationId);
    }

    [PgFact]
    public async Task GetTransactions_keeps_market_purchase_owner_order_for_payer_and_receiver()
    {
        const long buyerId = 140_000_040;
        const long sellerId = 140_000_041;
        const long stationId = 60_000_040;
        var entries = await ReadJournalRowsAsync(
            new JournalRowFixture(buyerId, -1m, sellerId, 2, stationId, "Market purchase debit"),
            new JournalRowFixture(sellerId, 1m, buyerId, 2, stationId, "Market purchase credit"));

        AssertJournalFields(entries[buyerId], "Market purchase debit", buyerId, sellerId, stationId);
        AssertJournalFields(entries[sellerId], "Market purchase credit", buyerId, sellerId, stationId);
    }

    [PgFact]
    public async Task GetTransactions_keeps_insurance_owner_order_for_payer_and_receiver()
    {
        const long payerId = 140_000_050;
        const long receiverId = 140_000_051;
        const long shipId = 587;
        var entries = await ReadJournalRowsAsync(
            new JournalRowFixture(payerId, -1m, receiverId, 19, shipId, "Insurance debit"),
            new JournalRowFixture(receiverId, 1m, payerId, 19, shipId, "Insurance credit"));

        AssertJournalFields(entries[payerId], "Insurance debit", payerId, receiverId, shipId);
        AssertJournalFields(entries[receiverId], "Insurance credit", payerId, receiverId, shipId);
    }

    [PgFact]
    public async Task GetTransactions_keeps_office_rent_owner_order_for_payer_and_receiver()
    {
        const long tenantId = 140_000_060;
        const long landlordId = 140_000_061;
        const long stationId = 60_000_060;
        var entries = await ReadJournalRowsAsync(
            new JournalRowFixture(tenantId, -1m, landlordId, 13, stationId, "Office rent debit"),
            new JournalRowFixture(landlordId, 1m, tenantId, 13, stationId, "Office rent credit"));

        AssertJournalFields(entries[tenantId], "Office rent debit", tenantId, landlordId, stationId);
        AssertJournalFields(entries[landlordId], "Office rent credit", tenantId, landlordId, stationId);
    }

    [PgFact]
    public async Task GetTransactions_keeps_reprocessing_tax_owner_order_for_payer_and_receiver()
    {
        const long payerId = 140_000_070;
        const long facilityOwnerId = 140_000_071;
        const long facilityId = 60_000_070;
        var entries = await ReadJournalRowsAsync(
            new JournalRowFixture(payerId, -1m, facilityOwnerId, 127, facilityId, "Reprocessing tax debit"),
            new JournalRowFixture(facilityOwnerId, 1m, payerId, 127, null, "Reprocessing tax credit"));

        AssertJournalFields(entries[payerId], "Reprocessing tax debit", payerId, facilityOwnerId, facilityId);
        AssertJournalFields(entries[facilityOwnerId], "Reprocessing tax credit", payerId, facilityOwnerId, 0);
    }

    [PgFact]
    public async Task GetTransactions_keeps_npc_bounty_prize_owner_and_system_reference()
    {
        const long hunterId = 140_000_080;
        const long solarSystemId = 30_000_080;
        var entries = await ReadJournalRowsAsync(
            new JournalRowFixture(hunterId, 1m, hunterId, 85, solarSystemId, "NPC bounty prizes"));

        AssertJournalFields(entries[hunterId], "NPC bounty prizes", hunterId, hunterId, solarSystemId);
    }

    [PgFact]
    public async Task GetTransactions_keeps_other_journal_sentences_consistent_across_transfer_signs()
    {
        const long payerId = 140_000_090;
        const long receiverId = 140_000_091;
        const long warTargetId = 50_000_090;
        const long cloneId = 60_000_090;
        const long repairFacilityId = 60_000_091;
        const long skillTypeId = 3300;
        var entries = await ReadJournalRowsAsync(
            new JournalRowFixture(payerId, -1m, receiverId, 10, null, "Cash transfer debit"),
            new JournalRowFixture(receiverId, 1m, payerId, 10, null, "Cash transfer credit"),
            new JournalRowFixture(payerId, -1m, receiverId, 15, repairFacilityId, "Repair debit"),
            new JournalRowFixture(receiverId, 1m, payerId, 15, repairFacilityId, "Repair credit"),
            new JournalRowFixture(payerId, -1m, receiverId, 39, null, "Registration fee debit"),
            new JournalRowFixture(receiverId, 1m, payerId, 39, null, "Registration fee credit"),
            new JournalRowFixture(payerId, -1m, receiverId, 49, warTargetId, "War fee debit"),
            new JournalRowFixture(receiverId, 1m, payerId, 49, warTargetId, "War fee credit"),
            new JournalRowFixture(payerId, -1m, receiverId, 54, warTargetId, "Referenced corporation tax debit"),
            new JournalRowFixture(receiverId, 1m, payerId, 54, warTargetId, "Referenced corporation tax credit"),
            new JournalRowFixture(payerId, -1m, receiverId, 55, cloneId, "Clone fee debit"),
            new JournalRowFixture(receiverId, 1m, payerId, 55, cloneId, "Clone fee credit"),
            new JournalRowFixture(payerId, -1m, receiverId, 117, cloneId, "Security tag fee debit"),
            new JournalRowFixture(receiverId, 1m, payerId, 117, cloneId, "Security tag fee credit"),
            new JournalRowFixture(payerId, -1m, receiverId, 128, cloneId, "Clone activation debit"),
            new JournalRowFixture(receiverId, 1m, payerId, 128, cloneId, "Clone activation credit"),
            new JournalRowFixture(payerId, -1m, receiverId, 141, skillTypeId, "Skill purchase debit"),
            new JournalRowFixture(receiverId, 1m, payerId, 141, skillTypeId, "Skill purchase credit"));

        AssertJournalFields(entries[payerId], "Cash transfer debit", payerId, receiverId, 0);
        AssertJournalFields(entries[receiverId], "Cash transfer credit", payerId, receiverId, 0);
        AssertJournalFields(entries[payerId], "Repair debit", payerId, receiverId, repairFacilityId);
        AssertJournalFields(entries[receiverId], "Repair credit", payerId, receiverId, repairFacilityId);
        AssertJournalFields(entries[payerId], "Registration fee debit", payerId, receiverId, 0);
        AssertJournalFields(entries[receiverId], "Registration fee credit", payerId, receiverId, 0);
        AssertJournalFields(entries[payerId], "War fee debit", payerId, receiverId, warTargetId);
        AssertJournalFields(entries[receiverId], "War fee credit", receiverId, payerId, warTargetId);
        AssertJournalFields(entries[payerId], "Referenced corporation tax debit", receiverId, payerId, warTargetId);
        AssertJournalFields(entries[receiverId], "Referenced corporation tax credit", payerId, receiverId, warTargetId);
        AssertJournalFields(entries[payerId], "Clone fee debit", payerId, receiverId, cloneId);
        AssertJournalFields(entries[receiverId], "Clone fee credit", payerId, receiverId, cloneId);
        AssertJournalFields(entries[payerId], "Security tag fee debit", payerId, receiverId, cloneId);
        AssertJournalFields(entries[receiverId], "Security tag fee credit", payerId, receiverId, cloneId);
        AssertJournalFields(entries[payerId], "Clone activation debit", payerId, receiverId, cloneId);
        AssertJournalFields(entries[receiverId], "Clone activation credit", payerId, receiverId, cloneId);
        AssertJournalFields(entries[payerId], "Skill purchase debit", payerId, receiverId, skillTypeId);
        AssertJournalFields(entries[receiverId], "Skill purchase credit", receiverId, payerId, skillTypeId);
    }

    private sealed record JournalRowFixture(
        long WalletOwnerId, decimal Amount, long CounterpartyId, int RefTypeId, long? ReferenceId, string Description);

    private static async Task<Dictionary<long, PyList>> ReadJournalRowsAsync(params JournalRowFixture[] rows)
    {
        var schema = $"wl_{Guid.NewGuid():N}"[..20];
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        try
        {
            await PgWalletStore.MigrateAsync(source, schema);
            var wallets = new PgWalletStore(source, schema);
            var transactions = new WalletTransactions(source, schema);
            var ownerIds = rows.Select(row => row.WalletOwnerId).Distinct().ToArray();
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                foreach (var ownerId in ownerIds)
                    await wallets.OpenAsync(connection, transaction, ownerId, 100_000m, 0);
                foreach (var row in rows)
                    await transactions.AdjustAsync(connection, transaction, row.WalletOwnerId, row.Amount, row.CounterpartyId,
                        row.RefTypeId, row.Description, now, $"journal-test:{Guid.NewGuid():N}", referenceId: row.ReferenceId);
                await transaction.CommitAsync();
            }

            var service = new AccountService(wallets, transactions: transactions);
            var entries = new Dictionary<long, PyList>();
            foreach (var ownerId in ownerIds)
            {
                var result = await service.GetTransactions(new ServiceCall
                {
                    Session = new ClientSession(new Sink()) { CharacterId = ownerId },
                    Method = "GetTransactions",
                    Args = [new PyInt(1000), new PyInt(0), new PyInt(0), PyBool.False],
                    CallId = new PyInt(1),
                });
                entries.Add(ownerId, Assert.IsType<PyList>(result));
            }
            return entries;
        }
        finally
        {
            await using var connection = await source.OpenConnectionAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE";
            await command.ExecuteNonQueryAsync();
        }
    }

    private static void AssertJournalFields(PyList entries, string description, long expectedOwnerId1, long expectedOwnerId2, long expectedReferenceId)
    {
        var entry = Assert.Single(entries.Items,
            row => Assert.IsType<PyStr>(Field(row, "description")).Value == description);
        Assert.Equal(new PyLong(expectedOwnerId1), Field(entry, "ownerID1"));
        Assert.Equal(new PyLong(expectedOwnerId2), Field(entry, "ownerID2"));
        Assert.Equal(new PyLong(expectedReferenceId), Field(entry, "referenceID"));
    }

    private static PyValue Field(PyValue row, string name)
    {
        var fields = Assert.IsType<PyDict>(((PyObject)row).Args);
        return fields.Entries.Single(entry => ((PyStr)entry.Key).Value == name).Value;
    }
}
