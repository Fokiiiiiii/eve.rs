using Eve.Characters;
using Eve.Corporations;
using Eve.Data;
using Eve.Host.Persistence;
using Eve.Inventory;
using Eve.Services.Core;
using Eve.Wallet;
using Npgsql;
using Xunit;

namespace Eve.Host.Tests;

public sealed class ContractEscrowContentsTests
{
    private sealed class Rig(NpgsqlDataSource source, string s) : IAsyncDisposable
    {
        public const long Station = 60003760;
        public NpgsqlDataSource Source => source;
        public PgItemStore Items { get; } = new(source, "i" + s);
        public PgCharacterStore Characters { get; } = new(source, "c" + s);
        public PgWalletStore Wallets { get; } = new(source, "w" + s);
        public PersistenceContractWriteModel Writer => new(source, Items, new WalletTransactions(source, "w" + s), () => 1_800_000_000_000L, "k" + s, characters: Characters);
        public static async Task<Rig> CreateAsync()
        {
            var source = NpgsqlDataSource.Create(Eve.Data.PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
            var s = "_" + Guid.NewGuid().ToString("N")[..10];
            await PgItemStore.MigrateAsync(source, "i" + s); await PgCharacterStore.MigrateAsync(source, "c" + s);
            await PgWalletStore.MigrateAsync(source, "w" + s); await PersistenceContractReadModel.MigrateAsync(source, "k" + s);
            return new Rig(source, s);
        }
        public async Task<long> Pilot()
        {
            await using var c = await source.OpenConnectionAsync(); await using var tx = await c.BeginTransactionAsync();
            var id = await Characters.InsertAsync(c, tx, new NewCharacter(1, Guid.NewGuid().ToString("N")[..12], 0, 1, 1, 1, 11, 1376, 1000044, null, Station, 30000142, 20000020, 10000002, null, null));
            await Wallets.OpenAsync(c, tx, id, 100000m, 0); await tx.CommitAsync(); return id;
        }
        public async Task<long> Make(NewItem item, long? shipOf = null)
        {
            await using var c = await source.OpenConnectionAsync(); await using var tx = await c.BeginTransactionAsync();
            var id = await Items.CreateAsync(c, tx, item);
            if (shipOf is { } pilot) await Characters.SetShipAsync(c, tx, pilot, id);
            await tx.CommitAsync(); return id;
        }
        public ValueTask DisposeAsync() => source.DisposeAsync();
    }
    private static CreateItemExchangeRequest Req(long issuer, short type, ContractOfferedItem[] offered, ContractRequestedItem[] wanted) =>
        new(issuer, 200, false, Rig.Station, ItemFlags.Hangar, 0, 0, 1440, 0, 0, 0, 0, 0, 1000, "", "", offered, 5,
            ContractType: type, EndStationId: type == 3 ? Rig.Station : 0, NumDays: type == 3 ? 1 : 0, RequestedItems: wanted);

    [PgFact]
    public async Task The_ship_a_pilot_flies_cannot_be_offered()
    {
        await using var r = await Rig.CreateAsync(); var pilot = await r.Pilot();
        var ship = await r.Make(new NewItem(1001, pilot, Rig.Station, ItemFlags.Hangar, Singleton: true), pilot);
        var refused = await Assert.ThrowsAsync<ContractUserErrorException>(() => r.Writer.CreateContractAsync(Req(pilot, 1, [new(ship, 1)], []), default).AsTask());
        Assert.Equal("ConCannotTradeCurrentShip", refused.Message);
        Assert.Equal(pilot, (await r.Items.GetAsync(ship))!.OwnerId);
    }

    [PgFact]
    public async Task Packaged_stock_is_used_before_a_loaded_ship()
    {
        await using var r = await Rig.CreateAsync(); var pilot = await r.Pilot(); var issuer = await r.Pilot();
        var loaded = await r.Make(new NewItem(1001, pilot, Rig.Station, ItemFlags.Hangar, Singleton: true));
        var cargo = await r.Make(new NewItem(1002, pilot, loaded, ItemFlags.Cargo, Quantity: 2));
        await r.Make(new NewItem(1001, pilot, Rig.Station, ItemFlags.Hangar, Quantity: 5));
        var contract = await r.Writer.CreateContractAsync(Req(issuer, 1, [], [new(1001, 1)]), default);
        await r.Writer.AcceptItemExchangeAsync(contract.ContractId, pilot, 200, 0, false, 1000, default);
        Assert.Equal(pilot, (await r.Items.GetAsync(cargo))!.OwnerId);
    }

    [PgFact]
    public async Task A_failed_courier_hands_over_the_contents_of_containers()
    {
        await using var r = await Rig.CreateAsync(); var issuer = await r.Pilot(); var hauler = await r.Pilot();
        var box = await r.Make(new NewItem(1001, issuer, Rig.Station, ItemFlags.Hangar, Singleton: true));
        var goods = await r.Make(new NewItem(1002, issuer, box, 0, Quantity: 7));
        var contract = await r.Writer.CreateContractAsync(Req(issuer, 3, [new(box, 1)], []), default);
        Assert.NotEqual(issuer, (await r.Items.GetAsync(goods))!.OwnerId);
        await r.Writer.AcceptContractAsync(contract.ContractId, hauler, 200, 0, false, 1000, Rig.Station, default);
        await r.Writer.CompleteContractAsync(contract.ContractId, 7, hauler, 200, 0, Rig.Station, false, default);
        Assert.Equal(hauler, (await r.Items.GetAsync(box))!.OwnerId);
        Assert.Equal(hauler, (await r.Items.GetAsync(goods))!.OwnerId);
    }
}
