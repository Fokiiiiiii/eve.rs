using Eve.Corporations;
using Eve.Data;
using Eve.Host.Persistence;
using Eve.Inventory;
using Eve.Services.Core;
using Eve.Wallet;
using Npgsql;
using Xunit;

namespace Eve.Host.Tests;

public sealed class ContractOfficeExchangeTests
{
    [Theory]
    [InlineData(600)]
    [InlineData(8101)]
    [InlineData(8102)]
    public async Task Assigned_member_receives_office_container_with_nested_contents(long officeRoot)
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")
            ?? throw new InvalidOperationException("EVE_PG_URL must name the assigned PostgreSQL lane");
        var schema = $"office_exchange_{Guid.NewGuid():N}";
        await using var source = NpgsqlDataSource.Create(PgConnection.ToConnectionString(url));
        await PersistenceContractReadModel.MigrateAsync(source, schema);
        try
        {
            await PgItemStore.MigrateAsync(source, schema);
            await CorporationOfficeStore.MigrateAsync(source, schema);
            await using (var seed = source.CreateCommand($"""
                INSERT INTO {schema}.office_rentals
                    (office_id, office_folder_id, corporation_id, station_id, solar_system_id, rent_isk, rented_at_ms, expires_at_ms)
                VALUES (8101, 8102, 200, 600, 3001, 10000, 1, 2);
                CREATE TABLE {schema}."npcStations" (key text PRIMARY KEY, doc jsonb);
                CREATE TABLE {schema}."mapSolarSystems" (key text PRIMARY KEY, doc jsonb);
                CREATE TABLE {schema}.types (key text PRIMARY KEY, doc jsonb);
                INSERT INTO {schema}.types VALUES ('1001', jsonb_build_object('groupID', 18, 'volume', 5));
                """))
                await seed.ExecuteNonQueryAsync();
            var items = new PgItemStore(source, schema);
            long outer, inner, cargo;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var tx = await connection.BeginTransactionAsync())
            {
                outer = await items.CreateAsync(connection, tx, new NewItem(1001, 200, officeRoot, ItemFlags.CorpSAG1, Singleton: true));
                inner = await items.CreateAsync(connection, tx, new NewItem(1002, 200, outer, ItemFlags.Cargo, Singleton: true));
                cargo = await items.CreateAsync(connection, tx, new NewItem(1003, 200, inner, ItemFlags.Cargo, Quantity: 3));
                await tx.CommitAsync();
            }
            var writer = new PersistenceContractWriteModel(source, items, new WalletTransactions(source, schema),
                () => 1_800_000_000_000, schema, offices: new CorporationOfficeStore(source, schema),
                sdeSchema: schema, hangarAccess: (actor, corp, station, division, operation, _) => ValueTask.FromResult(
                    actor == 100 && corp == 200 && station == 600 && division == ItemFlags.CorpSAG1 &&
                    operation == Eve.Services.Inventory.CorporationHangarOperation.Take));
            var request = new CreateItemExchangeRequest(100, 200, true, 600, ItemFlags.CorpSAG1, 1, 300,
                1440, 0, 0, 0, 0, 0, 1000, "", "", [new ContractOfferedItem(outer, 1)], 1);
            var created = await writer.CreateContractAsync(request, default);
            var denied = await Assert.ThrowsAsync<ContractUserErrorException>(() =>
                writer.AcceptItemExchangeAsync(created.ContractId, 300, 200, 0, true, 1000, default).AsTask());
            Assert.Equal("ConCannotAcceptOwnContract", denied.Message);
            Assert.Equal(1L, (await items.GetAsync(cargo, default))!.OwnerId);
            await writer.AcceptItemExchangeAsync(created.ContractId, 300, 200, 0, false, 1000, default);
            var detail = (await new PersistenceContractReadModel(source, schema, schema, schema)
                .GetContractAsync(created.ContractId, default))!;
            foreach (var (id, location, parent) in new[] { (outer, 600L, 0L), (inner, outer, outer), (cargo, inner, inner) })
            {
                var item = (await items.GetAsync(id, default))!;
                Assert.Equal((300L, location), (item.OwnerId, item.LocationId));
                Assert.Equal(parent, Assert.Single(detail.Contract.Items, row => row.ItemId == id).ParentId);
            }

            long parcel;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var tx = await connection.BeginTransactionAsync())
            {
                parcel = await items.CreateAsync(connection, tx, new NewItem(1001, 200, officeRoot, ItemFlags.CorpSAG1));
                await tx.CommitAsync();
            }
            var courier = await writer.CreateContractAsync(request with { ContractType = 3, EndStationId = 601,
                NumDays = 1, Items = [new ContractOfferedItem(parcel, 1)] }, default);
            Assert.Equal(300L, (await writer.AcceptContractAsync(courier.ContractId, 300, 200, 0, false, 1000, 601, default)).AcceptorId);
        }
        finally
        {
            await using var cleanup = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await cleanup.ExecuteNonQueryAsync();
        }
    }
}
