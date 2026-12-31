using Eve.Corporations;
using Eve.Data;
using Eve.Host.Persistence;
using Eve.Inventory;
using Eve.Marshal;
using Eve.Services.Core;
using Eve.Wallet;
using Npgsql;
using Xunit;

namespace Eve.Host.Tests;

public sealed class ContractOfficeExchangeTests
{
    [Theory]
    [InlineData(600, ItemFlags.CorpSAG1)]
    [InlineData(8101, ItemFlags.CorpSAG1)]
    [InlineData(8102, ItemFlags.CorpSAG1)]
    [InlineData(600, ItemFlags.CorpDeliveries)]
    public async Task Assigned_member_receives_corporate_container_with_nested_contents(long officeRoot, int division)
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
                outer = await items.CreateAsync(connection, tx, new NewItem(1001, 200, officeRoot, division, Singleton: true));
                inner = await items.CreateAsync(connection, tx, new NewItem(1002, 200, outer, ItemFlags.Cargo, Singleton: true));
                cargo = await items.CreateAsync(connection, tx, new NewItem(1003, 200, inner, ItemFlags.Cargo, Quantity: 3));
                await tx.CommitAsync();
            }
            var writer = new PersistenceContractWriteModel(source, items, new WalletTransactions(source, schema),
                () => 1_800_000_000_000, schema, offices: new CorporationOfficeStore(source, schema),
                sdeSchema: schema, hangarAccess: (actor, corp, station, requestedDivision, operation, _) => ValueTask.FromResult(
                    actor == 100 && corp == 200 && station == 600 && division == requestedDivision &&
                    operation == Eve.Services.Inventory.CorporationHangarOperation.Take));
            var request = new CreateItemExchangeRequest(100, 200, true, 600, division, 2, 200,
                1440, 0, 0, 0, 0, 0, 1000, "", "", [new ContractOfferedItem(outer, 1)], 1);
            var deniedWriter = new PersistenceContractWriteModel(source, items, new WalletTransactions(source, schema),
                () => 1_800_000_000_000, schema, offices: new CorporationOfficeStore(source, schema),
                sdeSchema: schema, hangarAccess: (_, _, _, _, _, _) => ValueTask.FromResult(false));
            var deniedCreation = await Assert.ThrowsAsync<ContractUserErrorException>(() =>
                deniedWriter.CreateContractAsync(request, default).AsTask());
            Assert.Equal("CustomInfo", deniedCreation.Message);
            Assert.Equal(("info", (Eve.Marshal.PyValue)new Eve.Marshal.PyStr(
                "Contract creation requires take access to the item's corporation hangar division.")),
                Assert.Single(deniedCreation.Values));
            Assert.Equal((200L, officeRoot, division),
                ((await items.GetAsync(outer))!.OwnerId, (await items.GetAsync(outer))!.LocationId, (await items.GetAsync(outer))!.Flag));
            Assert.Equal(200L, (await items.GetAsync(cargo))!.OwnerId);
            var created = await writer.CreateContractAsync(request, default);
            var denied = await Assert.ThrowsAsync<ContractUserErrorException>(() =>
                writer.AcceptItemExchangeAsync(created.ContractId, 300, 200, 0, true, 1000, default).AsTask());
            Assert.Equal("ConContractSameIssuerAndAcceptor", denied.Message);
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
                parcel = await items.CreateAsync(connection, tx, new NewItem(1001, 200, officeRoot, division));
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

    [PgFact]
    public async Task Corporate_acceptance_uses_the_personal_spare_and_transfers_its_contents()
    {
        var schema = $"contract_spare_{Guid.NewGuid():N}";
        await using var rig = await CharacterHostTests.CharacterHostRig.CreateAsync(contractsSchema: schema);
        var acceptor = await rig.CreateCharacterAsync();
        await rig.AddCorporationMemberAsync(acceptor);
        var corporation = (await rig.Characters.GetAsync(acceptor))!.CorporationId;
        var items = new PgItemStore(rig.Source, rig.InventorySchema);
        const int requestedType = 1001;
        const long issuer = 100;
        long active, corporateCopy;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            active = await items.CreateAsync(connection, transaction,
                new NewItem(requestedType, acceptor, rig.Station, ItemFlags.Hangar, Singleton: true));
            corporateCopy = await items.CreateAsync(connection, transaction,
                new NewItem(requestedType, corporation, rig.Station, ItemFlags.CorpDeliveries, Singleton: true));
            await rig.Characters.SetShipAsync(connection, transaction, acceptor, active);
            await transaction.CommitAsync();
        }
        var writer = new PersistenceContractWriteModel(rig.Source, items, new WalletTransactions(rig.Source, rig.WalletSchema),
            () => rig.NowUnixMs, schema, characters: rig.Characters);
        var request = new CreateItemExchangeRequest(issuer, 200, false, rig.Station, ItemFlags.Hangar, 0, 0,
            1440, 0, 0, 0, 0, 0, 1000, "", "", [], 1,
            RequestedItems: [new ContractRequestedItem(requestedType, 1)]);
        var contract = await writer.CreateContractAsync(request, default);
        var refused = await Assert.ThrowsAsync<ContractUserErrorException>(() =>
            writer.AcceptItemExchangeAsync(contract.ContractId, acceptor, corporation, 0, true, 1000, default).AsTask());
        Assert.Equal("ConReturnItemsMissingNonSingleton", refused.Message);
        Assert.Collection(refused.Values,
            argument =>
            {
                Assert.Equal("example", argument.Name);
                var formatted = Assert.IsType<PyTuple>(argument.Value);
                Assert.Equal(new PyInt(4), formatted.Items[0]);
                Assert.Equal(new PyInt(requestedType), formatted.Items[1]);
            },
            argument =>
            {
                Assert.Equal("station", argument.Name);
                Assert.Equal(rig.Station, Assert.IsType<PyLong>(argument.Value).Value);
            });

        long spare, cargo;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            spare = await items.CreateAsync(connection, transaction,
                new NewItem(requestedType, acceptor, rig.Station, ItemFlags.Hangar, Singleton: true));
            cargo = await items.CreateAsync(connection, transaction,
                new NewItem(1002, acceptor, spare, ItemFlags.Cargo, Quantity: 2));
            await transaction.CommitAsync();
        }
        var accepted = await writer.AcceptItemExchangeAsync(contract.ContractId, acceptor, corporation, 0, true, 1000, default);
        Assert.Equal(corporation, accepted.AcceptorId);
        Assert.Equal(active, (await rig.Characters.GetAsync(acceptor))!.ShipId);
        Assert.Equal(acceptor, (await items.GetAsync(active))!.OwnerId);
        Assert.Equal(corporation, (await items.GetAsync(corporateCopy))!.OwnerId);
        Assert.Equal(issuer, (await items.GetAsync(spare))!.OwnerId);
        var deliveredCargo = (await items.GetAsync(cargo))!;
        Assert.Equal((issuer, spare, ItemFlags.Cargo), (deliveredCargo.OwnerId, deliveredCargo.LocationId, deliveredCargo.Flag));
    }
}
