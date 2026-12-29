using Eve.Corporations;
using Eve.Inventory;
using Eve.Market;
using Eve.Wallet;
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
    public async Task A_structure_removed_after_the_broker_quote_cannot_hold_new_buy_escrow()
    {
        await using var rig = await TradeRig.Create();
        var pilot = await StructureTrader(rig);
        var balance = (await rig.WalletStore.GetAsync(pilot))!.Isk;
        var quoting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var removal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var directory = new TestStructureMarket(Location(rig, StructureId), 98_000_001, 1)
        {
            AfterQuote = async () =>
            {
                quoting.TrySetResult();
                await removal.Task.WaitAsync(timeout.Token);
            },
        };
        rig.Trading.StructureDirectory = directory;
        var place = rig.Trading.PlaceAsync(rig.Buy(pilot, 5m, 100, 1) with { StationId = StructureId }, "stale venue", timeout.Token);
        try
        {
            await quoting.Task.WaitAsync(timeout.Token);
            directory.Removed = true;
            await using var connection = await rig.Source.OpenConnectionAsync(timeout.Token);
            await using var transaction = await connection.BeginTransactionAsync(timeout.Token);
            Assert.Equal(0, await rig.Trading.CloseAtGoneStructureAsync(connection, transaction, StructureId, timeout.Token));
            await transaction.CommitAsync(timeout.Token);
        }
        finally
        {
            removal.TrySetResult();
        }

        var error = await Assert.ThrowsAsync<MarketError>(() => place);
        Assert.Equal("MARKET_STATION_NOT_FOUND", error.Code);
        Assert.Equal(balance, (await rig.WalletStore.GetAsync(pilot))!.Isk);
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

    [PgFact]
    public async Task Biomass_refunds_the_corporate_buy_order_and_prevents_delivery_to_the_deleted_trader()
    {
        await using var rig = await TradeRig.Create(stationId: 60015249);
        await rig.Corporations.SeedNpcAsync(new Eve.Sde.SdeReader(rig.Source));
        var founder = await rig.Actor(10_000_000m);
        var pilot = await rig.Actor();
        var survivor = await rig.Actor();
        var seller = await rig.Actor();
        var corporation = await rig.Corporations.CreateAsync(founder, new("Market Biomass", "MKBM", "", "", 0), "corp");
        var legacyPilot = await rig.Actor();
        foreach (var member in new[] { pilot, survivor, legacyPilot })
        {
            var application = await rig.Corporations.ApplyAsync(member, corporation.Id, "Market regression");
            await rig.Corporations.RespondAsync(founder, application, 6, "Market regression", "Welcome");
            await rig.Corporations.RespondAsync(member, application, 2, "Market regression", "Accepted");
            await rig.Corporations.UpdateMemberAsync(founder,
                (await rig.Corporations.MemberAsync(member))! with
                {
                    Masks = new RoleMasks(CorporationRoles.Trader | CorporationRoles.WalletTakeRole(1006)),
                });
            await rig.Corporations.SetAccountKeyAsync(member, 1006);
        }
        var account = new WalletAccount(corporation.Id, 1006);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Wallets.TransferAsync(connection, transaction, new WalletAccount(founder), account,
                2_000m, 10, "Fund market division", rig.Now, "fund", "test");
            await transaction.CommitAsync();
        }

        var legacyBuy = await rig.Trading.PlaceAsync(rig.Buy(legacyPilot, 6m, 100, 1, corp: true), "legacy orphan bid");
        var buy = await rig.Trading.PlaceAsync(rig.Buy(pilot, 5m, 100, 1, corp: true), "deleted trader bid");
        var survivingBuy = await rig.Trading.PlaceAsync(rig.Buy(survivor, 4m, 100, 1, corp: true), "surviving trader bid");
        var reserved = (await rig.Wallets.AccountBalanceAsync(account, CancellationToken.None))!.Value;
        var now = DateTimeOffset.FromUnixTimeMilliseconds(rig.Now);
        Assert.True(await rig.Characters.SetDeletePrepareAsync(pilot, 1, now));
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            Assert.True(await rig.Characters.MarkDeletedAsync(connection, transaction, pilot, 1, now, CancellationToken.None));
            Assert.Equal(1, await rig.Trading.CloseOfDeletedPilotAsync(connection, transaction, pilot));
            await transaction.CommitAsync();
        }

        // Before biomass closed corporate bids, a deleted trader's bid could survive a restart.
        Assert.True(await rig.Characters.SetDeletePrepareAsync(legacyPilot, 1, now));
        Assert.True(await rig.Characters.MarkDeletedAsync(legacyPilot, 1, now));
        await rig.Restart();
        Assert.Equal(reserved + 500m, await rig.Wallets.AccountBalanceAsync(account, CancellationToken.None));
        Assert.Equal(2, (await rig.Trading.ExpiryStateAsync(buy.OrderId!.Value))!.Value.State);
        Assert.Equal(0, (await rig.Trading.ExpiryStateAsync(survivingBuy.OrderId!.Value))!.Value.State);
        rig.Now += MarketRules.ModificationDelayMs;
        var staleEdit = await rig.Trading.ModifyAsync(survivor, legacyBuy.OrderId!.Value, 7m, "reprice after biomass");
        Assert.Empty(staleEdit.ChangedWallets);
        Assert.Equal(reserved + 500m, await rig.Wallets.AccountBalanceAsync(account, CancellationToken.None));
        var sale = await rig.Trading.PlaceAsync(rig.Sell(seller, await rig.Stock(seller, 10), 4m, 10), "fill after biomass");
        Assert.Equal(10, sale.FilledQuantity);
        Assert.Empty(await rig.Items.OwnedByAsync(pilot));
        Assert.Equal(10, Assert.Single(await rig.Items.OwnedByAsync(survivor)).Quantity);
        Assert.Empty(await rig.Items.OwnedByAsync(legacyPilot));
        var beforeExpiry = await rig.Wallets.AccountBalanceAsync(account, CancellationToken.None);
        rig.Now += 2 * DayMs;
        Assert.Contains(await rig.Trading.ExpireDueAsync(), receipt => receipt.OrderId == legacyBuy.OrderId);
        Assert.Equal(beforeExpiry!.Value + 600m + 360m, await rig.Wallets.AccountBalanceAsync(account, CancellationToken.None));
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
