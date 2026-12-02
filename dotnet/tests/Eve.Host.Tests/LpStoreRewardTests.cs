using Eve.Characters;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Wallet;
using Eve.Wallet;

namespace Eve.Host.Tests;

public sealed partial class CharacterHostTests
{
    [Fact]
    public async Task Lp_store_announces_the_committed_ak_debit_and_blueprint_copy()
    {
        const long buyer = 101;
        const long station = 60000001;
        var receipt = new LpStorePurchaseReceipt("purchase", 0, 0,
            [new LpStoreItemChange(123, 15916, 1, 9, buyer, station, ItemFlags.Hangar, 1, true,
                0, 0, Created: true, Removed: false, BlueprintCopy: true)], AkCost: 5);
        var service = new LpStoreMgrService(null!, null!, (_, _, _) => ValueTask.FromResult(false),
            (_, _, _) => ValueTask.FromResult(true), takePurchase: (_, _) => Task.FromResult(receipt));
        var sink = new RecordingPacketSink();
        var session = new ClientSession(sink) { CharacterId = buyer };
        session.Set("stationid", new PyInt(station));
        Assert.Equal(PyBool.True, await CallAsync(service, "TakeOfferForCharacter", session, new PyInt(1), new PyInt(2)));
        var events = Notifications(sink);
        Assert.Equal(["OnAnalysisKreditsChange", "OnItemChange"], events.Select(e => e.Name));
        Assert.Empty(events[0].Args);
        var row = Assert.IsType<PyPackedRow>(events[1].Args[0]).Values;
        Assert.Equal(123L, Integer(row[0]));
        Assert.Equal(-2L, Integer(row[5]));
    }

    [PgFact]
    public async Task Lp_store_blueprint_purchase_notifies_one_copy_and_industry_reads_its_runs()
    {
        await using var rig = await CharacterHostRig.CreateAsync();
        var buyer = await rig.CreateCharacterAsync();
        var issuer = await rig.FirstNpcCorporationIdAsync();
        var offer = new LpStoreOffer(issuer, 1, 15916, 5, 0, 0, 0, []);
        await new LpStoreOfferStore(rig.Source, rig.WalletSchema).ReplaceAsync(issuer, [offer], DateTimeOffset.UtcNow);
        var sink = new RecordingPacketSink();
        var session = new ClientSession(sink) { CharacterId = buyer };
        session.Set("stationid", new PyInt(rig.Station));
        var store = Assert.IsAssignableFrom<IService>(rig.Registry.Lookup("LPStoreMgr"));
        Assert.Equal(PyBool.True, await CallAsync(store, "TakeOfferForCharacter", session, new PyInt(issuer), new PyInt(offer.OfferId)));

        var notification = Assert.Single(Notifications(sink));
        Assert.Equal("OnItemChange", notification.Name);
        var row = Assert.IsType<PyPackedRow>(notification.Args[0]).Values;
        Assert.Equal(new PyInt(-2), row[5]);
        var copy = Assert.Single(await new PgItemStore(rig.Source, rig.InventorySchema).InLocationAsync(rig.Station, buyer),
            item => item.TypeId == offer.TypeId);
        Assert.Equal(copy.Id, Integer(row[0]));
        var industry = Assert.IsAssignableFrom<IService>(rig.Registry.Lookup("blueprintManager"));
        var blueprint = await CallAsync(industry, "GetBlueprintData", session, new PyLong(copy.Id));
        Assert.Equal(PyBool.False, Field(blueprint, "original"));
        Assert.Equal(new PyInt(5), Field(blueprint, "runs"));
        Assert.Equal(new PyInt(-2), Field(blueprint, "quantity"));
    }

    [PgFact]
    public async Task Lp_store_checks_the_total_analysis_kredits_and_settles_them_with_isk()
    {
        await using var rig = await CharacterHostRig.CreateAsync();
        var buyer = await rig.CreateCharacterAsync();
        var issuer = await rig.FirstNpcCorporationIdAsync();
        var offer = new LpStoreOffer(issuer, 1, 34, 1, 0, 11, 5, []);
        var catalog = new LpStoreOfferStore(rig.Source, rig.WalletSchema);
        await catalog.ReplaceAsync(issuer, [offer], DateTimeOffset.UtcNow);
        var progress = new ProjectDiscoveryTutorialStore(rig.Source, rig.CharactersSchema);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await new PgWalletStore(rig.Source, rig.WalletSchema).OpenAsync(connection, transaction, buyer, 100m, 0);
            await progress.CreditTrainingRewardAsync(connection, transaction, buyer, 0, 9);
            await transaction.CommitAsync();
        }
        var sink = new RecordingPacketSink();
        var session = new ClientSession(sink) { CharacterId = buyer };
        session.Set("stationid", new PyInt(rig.Station));
        var store = Assert.IsAssignableFrom<IService>(rig.Registry.Lookup("LPStoreMgr"));
        Task<PyValue> BuyTwo() => CallAsync(store, "TakeOfferForCharacter", session, new PyInt(issuer), new PyInt(offer.OfferId), new PyInt(2));
        var items = new PgItemStore(rig.Source, rig.InventorySchema);
        var refusal = await Assert.ThrowsAsync<MachoWrappedException>(BuyTwo);
        Assert.Equal("Not enough Analysis Kredits.", NotifyText(refusal));
        Assert.Equal(100m, await BalanceAsync(rig, buyer));
        Assert.Equal(9, await progress.ReadAnalysisKreditsAsync(buyer));
        Assert.DoesNotContain(await items.InLocationAsync(rig.Station, buyer), item => item.TypeId == offer.TypeId);
        Assert.Empty(Notifications(sink));

        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await progress.CreditTrainingRewardAsync(connection, transaction, buyer, 0, 1);
            await transaction.CommitAsync();
        }
        await catalog.ReplaceAsync(issuer, [offer with { RequiredItems = [new LpStoreRequirement(35, 1)] }], DateTimeOffset.UtcNow);
        var missingItem = await Assert.ThrowsAsync<MachoWrappedException>(BuyTwo);
        Assert.Equal("You do not have the required items for that offer.", NotifyText(missingItem));
        Assert.Equal(10, await progress.ReadAnalysisKreditsAsync(buyer));
        Assert.Equal(100m, await BalanceAsync(rig, buyer));
        Assert.Empty(Notifications(sink));

        await catalog.ReplaceAsync(issuer, [offer], DateTimeOffset.UtcNow);
        Assert.Equal(PyBool.True, await BuyTwo());
        Assert.Equal(78m, await BalanceAsync(rig, buyer));
        Assert.Equal(0, await progress.ReadAnalysisKreditsAsync(buyer));
        Assert.Equal(2L, Assert.Single(await items.InLocationAsync(rig.Station, buyer), item => item.TypeId == offer.TypeId).Quantity);
        Assert.Contains(Notifications(sink), notification => notification.Name == "OnAnalysisKreditsChange");
        await using var recorded = rig.Source.CreateCommand($"SELECT ak_cost FROM {rig.WalletSchema}.lp_store_purchases WHERE character_id = $1");
        recorded.Parameters.AddWithValue(buyer);
        Assert.Equal(10L, Assert.IsType<long>(await recorded.ExecuteScalarAsync()));
    }
}
