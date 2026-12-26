using Eve.Inventory;
using Eve.Market;
using Npgsql;
using Xunit;

namespace Eve.Market.Tests;

/// <summary>Orders whose structure, goods or pilot are gone: they still end, and they stop nobody else's order.</summary>
public sealed class OrphanedOrderTests
{
    private const long StructureId = 9_000_000_001_001;
    private const long DayMs = 86_400_000L;

    [PgFact]
    public async Task An_order_at_a_structure_that_is_gone_is_refunded_and_does_not_stop_the_sweep()
    {
        await using var rig = await TradeRig.Create();
        var remote = await StructureTrader(rig);
        var other = await rig.Actor();
        var balance = (await rig.WalletStore.GetAsync(remote))!.Isk;
        await rig.Trading.PlaceAsync(rig.Buy(remote, 5m, 100, 1) with { StationId = StructureId }, "in-structure");
        await rig.Trading.PlaceAsync(rig.Buy(other, 4m, 100, 1), "in-station");
        RemoveStructure(rig);
        rig.Now += 2 * DayMs;

        var closed = await rig.Trading.ExpireDueAsync();

        Assert.Equal(2, closed.Count);
        Assert.True((await rig.WalletStore.GetAsync(remote))!.Isk > balance - 500m, "the escrow of the order came back");
    }

    [PgFact]
    public async Task A_structure_that_goes_away_gives_the_sellers_goods_to_the_host_to_return()
    {
        await using var rig = await TradeRig.Create();
        var seller = await StructureTrader(rig);
        var stack = await rig.Stock(seller, 100);
        await Execute(rig, $"UPDATE {rig.ItemSchema}.items SET location_id={StructureId} WHERE id={stack}");
        await rig.Trading.PlaceAsync(rig.Sell(seller, stack, 9m, 100, 1) with { StationId = StructureId }, "sell");
        RemoveStructure(rig);
        var returned = new List<(long StationId, long OwnerId)>();
        rig.Trading.ReturnFromGoneStructure = (_, _, location, owner, _) =>
        {
            returned.Add((location.StationId, owner));
            return Task.CompletedTask;
        };

        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            Assert.Equal(1, await rig.Trading.CloseAtGoneStructureAsync(connection, transaction, StructureId));
            await transaction.CommitAsync();
        }

        Assert.Equal([(StructureId, seller)], returned);
        var item = await rig.Items.GetAsync(stack);
        Assert.Equal((seller, StructureId, 100L), (item!.OwnerId, item.LocationId, item.Quantity));
    }

    [PgFact]
    public async Task Goods_on_sale_cannot_be_spent_by_their_item_id()
    {
        await using var rig = await TradeRig.Create();
        var seller = await rig.Actor();
        var stack = await rig.Stock(seller, 100);
        await rig.Trading.PlaceAsync(rig.Sell(seller, stack, 1m, 100, 1), "sell");

        await using var connection = await rig.Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var held = await rig.Items.LockAndGetAsync(connection, transaction, stack);

        Assert.True(await rig.Items.IsInCustodyAsync(connection, transaction, held!));
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Items.SetQuantityAsync(connection, transaction, stack, 99));
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Items.DeleteAsync(connection, transaction, stack));
    }

    [PgFact]
    public async Task A_sell_order_that_lost_goods_is_skipped_by_buyers_and_ends_with_what_is_left()
    {
        await using var rig = await TradeRig.Create();
        var broken = await rig.Actor();
        var honest = await rig.Actor();
        var buyer = await rig.Actor();
        var stack = await rig.Stock(broken, 100);
        await rig.Trading.PlaceAsync(rig.Sell(broken, stack, 1m, 100, 1), "broken");
        await rig.Trading.PlaceAsync(rig.Sell(honest, await rig.Stock(honest, 100), 2m, 100, 1), "honest");
        // what an earlier server let happen
        await Execute(rig, $"UPDATE {rig.ItemSchema}.items SET quantity=99 WHERE id={stack}");

        await rig.Trading.PlaceAsync(rig.Buy(buyer, 5m, 10), "buy");
        rig.Now += 2 * DayMs;
        var closed = await rig.Trading.ExpireDueAsync();

        Assert.Equal(2, closed.Count);
        var left = await rig.Items.GetAsync(stack);
        Assert.Equal((rig.Station.Id, 99L), (left!.LocationId, left.Quantity));
        Assert.Equal(10, (await rig.Items.OwnedByAsync(buyer)).Sum(item => item.Quantity));
    }

    [PgFact]
    public async Task Closing_a_deleted_pilots_orders_returns_the_isk_and_the_goods()
    {
        await using var rig = await TradeRig.Create();
        var pilot = await rig.Actor();
        var stack = await rig.Stock(pilot, 100);
        await rig.Trading.PlaceAsync(rig.Sell(pilot, stack, 9m, 100, 1), "sell");
        await rig.Trading.PlaceAsync(rig.Buy(pilot, 1m, 1000, 1), "buy");
        var before = (await rig.WalletStore.GetAsync(pilot))!.Isk;

        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            Assert.Equal(2, await rig.Trading.CloseOfDeletedPilotAsync(connection, transaction, pilot));
            await transaction.CommitAsync();
        }

        Assert.Equal(before + 1000m, (await rig.WalletStore.GetAsync(pilot))!.Isk);
        Assert.Equal(rig.Station.Id, (await rig.Items.GetAsync(stack))!.LocationId);
    }

    private static async Task<long> StructureTrader(TradeRig rig)
    {
        var pilot = await rig.Actor();
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            // Marketing and Procurement: an order from outside the place it is for
            await rig.Skills.GrantAsync(connection, transaction, pilot,
                [new Eve.Skills.CharacterSkill(16594, 5, 0), new Eve.Skills.CharacterSkill(3447, 5, 0), new Eve.Skills.CharacterSkill(16598, 5, 0)]);
            await transaction.CommitAsync();
        }
        rig.Trading.StructureDirectory = new TestStructureMarket(Location(rig, StructureId), 98_000_001, 1);
        return pilot;
    }

    private static void RemoveStructure(TradeRig rig) =>
        rig.Trading.StructureDirectory = new TestStructureMarket(Location(rig, 1), 98_000_001, 1);

    private static MarketLocation Location(TradeRig rig, long structureId) =>
        MarketLocation.From(rig.Station) with { StationId = structureId };

    private static async Task Execute(TradeRig rig, string sql)
    {
        await using var command = rig.Source.CreateCommand(sql);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }
}
