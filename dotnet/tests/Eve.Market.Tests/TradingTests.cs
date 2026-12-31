using Eve.Inventory;
using Eve.Wallet;
using Npgsql;

namespace Eve.Market.Tests;

public class TradingTests
{
    [PgFact]
    public async Task Timed_buy_order_charges_broker_fee_only_for_volume_left_open_after_matching()
    {
        await using var r = await TradeRig.Create();
        var location = MarketLocation.From(r.Station);
        foreach (var available in new[] { 0, 40, 98, 100 })
        {
            var buyer = await r.Actor(100_000m);
            if (available > 0)
                await r.Book.SeedNpcAsync([new($"fee-ask:{available}", 34, false, 500, available, -1, location, r.Now)]);
            var request = r.Buy(buyer, 500, 100, 1);
            var key = $"fee-buy:{available}";
            var receipt = await r.Trading.PlaceAsync(request, key);
            await r.Reopen().PlaceAsync(request, key);

            Assert.Equal(available, receipt.FilledQuantity);
            Assert.Equal(available == 100, receipt.OrderId is null);
            var expectedFee = available switch { 0 => 1_500m, 40 => 900m, 98 => 100m, _ => 0m };
            var fees = (await r.Wallets.JournalAsync(buyer)).Where(entry => entry.RefTypeId == 46).ToArray();
            if (expectedFee == 0)
                Assert.Empty(fees);
            else
                Assert.Equal(-expectedFee, Assert.Single(fees).Amount);
            Assert.Equal(50_000m - expectedFee, (await r.WalletStore.GetAsync(buyer))!.Isk);
        }
    }

    [PgFact]
    public async Task Timed_buy_order_accepts_exact_balance_for_full_partial_and_unfilled_quantity()
    {
        await using var r = await TradeRig.Create();
        var location = MarketLocation.From(r.Station);
        foreach (var (available, expectedFee) in new[] { (100, 0m), (40, 900m), (0, 1_500m) })
        {
            var buyer = await r.Actor(50_000m + expectedFee);
            if (available > 0)
                await r.Book.SeedNpcAsync([new($"exact-ask:{available}", 34, false, 500, available, -1, location, r.Now)]);

            var receipt = await r.Trading.PlaceAsync(r.Buy(buyer, 500, 100, 1), $"exact-buy:{available}");

            Assert.Equal(available, receipt.FilledQuantity);
            Assert.Equal(available == 100, receipt.OrderId is null);
            Assert.Equal(0m, (await r.WalletStore.GetAsync(buyer))!.Isk);
        }
    }

    [PgFact]
    public async Task A_fully_matched_buy_order_at_five_isk_does_not_pay_a_broker_fee()
    {
        await using var r = await TradeRig.Create();
        var buyer = await r.Actor(1_000m);
        var location = MarketLocation.From(r.Station);
        await r.Book.SeedNpcAsync([new("filled-buy", 34, false, 5, 1, -1, location, r.Now)]);

        var receipt = await r.Trading.PlaceAsync(r.Buy(buyer, 100, 1, 30), "filled-buy");

        Assert.Equal(1, receipt.FilledQuantity);
        Assert.Null(receipt.OrderId);
        Assert.Empty((await r.Book.BookAsync(r.Station.RegionId, 34, r.Now)).Bids);
        Assert.DoesNotContain(await r.Wallets.JournalAsync(buyer), entry => entry.RefTypeId == 46);
        Assert.Equal(995m, (await r.WalletStore.GetAsync(buyer))!.Isk);
    }

    [PgFact]
    public async Task Timed_sell_order_charges_broker_fee_only_for_volume_left_open_after_matching()
    {
        await using var r = await TradeRig.Create();
        var location = MarketLocation.From(r.Station);
        foreach (var available in new[] { 0, 40, 98, 100 })
        {
            var seller = await r.Actor(100_000m);
            var item = await r.Stock(seller, 100);
            if (available > 0)
                await r.Book.SeedNpcAsync([new($"fee-bid:{available}", 34, true, 500, available, -1, location, r.Now)]);
            var request = r.Sell(seller, item, 500, 100, 1);
            var key = $"fee-sell:{available}";
            var receipt = await r.Trading.PlaceAsync(request, key);
            await r.Reopen().PlaceAsync(request, key);

            Assert.Equal(available, receipt.FilledQuantity);
            Assert.Equal(available == 100, receipt.OrderId is null);
            var expectedFee = available switch { 0 => 1_500m, 40 => 900m, 98 => 100m, _ => 0m };
            var fees = (await r.Wallets.JournalAsync(seller)).Where(entry => entry.RefTypeId == 46).ToArray();
            if (expectedFee == 0)
                Assert.Empty(fees);
            else
                Assert.Equal(-expectedFee, Assert.Single(fees).Amount);
        }
    }

    private static async Task<(long Buyer, long OwnerId, MarketLocation Location)> CreateStructureMarket(
        TradeRig r, decimal balance, double brokerPercent)
    {
        var founder = await r.Actor(10_000_000m);
        var owner = await r.Corporations.CreateAsync(founder, new("Structure Test", "MKT", "", "", 0), "market-owner");
        var buyer = await r.Actor(balance);
        var location = MarketLocation.From(r.Station) with { StationId = 9_000_000_001_001 };
        r.Trading.StructureDirectory = new TestStructureMarket(location, owner.Id, brokerPercent);
        await using (var dock = r.Source.CreateCommand($"UPDATE {r.CharacterSchema}.characters SET station_id=$1 WHERE id=$2"))
        {
            dock.Parameters.AddWithValue(location.StationId);
            dock.Parameters.AddWithValue(buyer);
            await dock.ExecuteNonQueryAsync();
        }
        return (buyer, owner.Id, location);
    }

    [PgFact]
    public async Task Structure_placement_and_repricing_pay_only_the_broker_fee_to_the_owners_first_division()
    {
        await using var r = await TradeRig.Create();
        var (buyer, ownerId, location) = await CreateStructureMarket(r, 100_000m, 2);

        var destination = new WalletAccount(ownerId);
        var startingBalance = await r.Wallets.AccountBalanceAsync(destination);
        var placed = await r.Trading.PlaceAsync(r.Buy(buyer, 500, 100, 1) with { StationId = location.StationId }, "structure-buy");
        r.Now += MarketRules.ModificationDelayMs;
        var modified = await r.Trading.ModifyAsync(buyer, placed.OrderId!.Value, 600, "structure-modify");

        Assert.Contains(destination, placed.ChangedWallets);
        Assert.Contains(destination, modified.ChangedWallets);
        var credits = (await r.Wallets.JournalAsync(ownerId)).Where(entry => entry.RefTypeId is 46 or 149)
            .OrderBy(entry => entry.Id).ToArray();
        Assert.Collection(credits,
            entry => Assert.Equal((46, 1_000m, buyer), (entry.RefTypeId, entry.Amount, entry.CounterpartyId)),
            entry => Assert.Equal((46, 800m, buyer), (entry.RefTypeId, entry.Amount, entry.CounterpartyId)));
        Assert.Equal(startingBalance + 1_800m, await r.Wallets.AccountBalanceAsync(destination));
        var buyerEntries = await r.Wallets.JournalAsync(buyer);
        Assert.Equal(-1_800m, buyerEntries.Where(entry => entry.RefTypeId == 46).Sum(entry => entry.Amount));
        Assert.Equal(2, buyerEntries.Count(entry => entry.RefTypeId == 149));
    }

    [PgFact]
    public async Task Large_structure_fees_keep_the_same_cents_in_both_wallets_and_journals()
    {
        await using var r = await TradeRig.Create();
        const decimal initial = 300_000_000_000_000m;
        const long quantity = 2_100_000_001;
        const decimal placement = 24_147_585_011_498.85m;
        const decimal relist = 12_072_585_005_748.85m;
        const decimal surcharges = 1_049_895_000_499.95m + 524_895_000_249.95m;
        var (buyer, ownerId, location) = await CreateStructureMarket(r, initial, 11.5);
        var destination = new WalletAccount(ownerId);
        var startingBalance = await r.Wallets.AccountBalanceAsync(destination);

        var order = r.Buy(buyer, 99_990m, quantity, 1) with { StationId = location.StationId };
        var placed = await r.Trading.PlaceAsync(order, "large-buy");
        r.Now += MarketRules.ModificationDelayMs;
        await r.Trading.ModifyAsync(buyer, placed.OrderId!.Value, 99_980m, "large-relist");

        var credits = (await r.Wallets.JournalAsync(ownerId)).Where(entry => entry.RefTypeId == 46).OrderBy(entry => entry.Id);
        var debits = (await r.Wallets.JournalAsync(buyer)).Where(entry => entry.RefTypeId == 46).OrderBy(entry => entry.Id);
        Assert.Equal(new[] { placement, relist }, credits.Select(entry => entry.Amount));
        Assert.Equal(new[] { -placement, -relist }, debits.Select(entry => entry.Amount));
        Assert.Equal(startingBalance + placement + relist, await r.Wallets.AccountBalanceAsync(destination));
        Assert.Equal(initial - 99_980m * quantity - placement - relist - surcharges, (await r.WalletStore.GetAsync(buyer))!.Isk);
    }

    [PgFact]
    public async Task Only_open_player_orders_consume_the_pilots_order_slots()
    {
        await using var r=await TradeRig.Create();
        var actor=await r.Actor(Guid.NewGuid().ToString("N")[..12],100000m);
        var npc=Assert.Single(await r.Book.SeedNpcAsync([new("slots",35,false,10,10,0,MarketLocation.From(r.Station),r.Now)]));
        await using var tag=r.Source.CreateCommand($"UPDATE {r.MarketSchema}.orders SET actor_id=$1 WHERE id=$2");
        tag.Parameters.AddWithValue(actor);
        tag.Parameters.AddWithValue(npc.Id);
        await tag.ExecuteNonQueryAsync();
        for (var i=0; i<5; i++)
            await r.Trading.PlaceAsync(r.Buy(actor,10,1,1),$"slot:{i}");
        var error=await Assert.ThrowsAsync<MarketError>(() => r.Trading.PlaceAsync(r.Buy(actor,10,1,1),"full"));
        Assert.Equal("MARKET_ORDER_LIMIT",error.Code);
    }

    [PgFact]
    public async Task Assembled_item_in_hangar_cannot_be_sold()
    {
        await using var r=await TradeRig.Create();
        var seller=await r.Actor("Assembled Seller");
        long item;
        await using (var c=await r.Source.OpenConnectionAsync())
        await using (var tx=await c.BeginTransactionAsync())
        {
            item=await r.Items.CreateAsync(c,tx,new NewItem(34,seller,r.Station.Id,ItemFlags.Hangar,Singleton:true));
            await tx.CommitAsync();
        }
        var error=await Assert.ThrowsAsync<MarketError>(() => r.Trading.PlaceAsync(r.Sell(seller,item,10,1,90),"assembled-ask"));
        Assert.Equal("MARKET_ITEM_ASSEMBLED",error.Code);
        Assert.Equal(("item", (object)34), Assert.Single(error.Arguments));
    }

    [PgFact]
    public async Task Player_ask_purchase_custody_tax_and_reconstructed_retry_commit_once()
    {
        await using var r=await TradeRig.Create();
        var seller=await r.Actor("Seller One");
        var buyer=await r.Actor("Buyer One");
        var item=await r.Stock(seller,10);
        var ask=await r.Trading.PlaceAsync(r.Sell(seller,item,10,10,90),"ask");
        Assert.NotNull(ask.OrderId);
        Assert.Equal(9900m,(await r.WalletStore.GetAsync(seller))!.Isk); // minimum broker fee
        Assert.Empty(await r.Items.InLocationAsync(r.Station.Id,seller));
        var trade=await r.Trading.PlaceAsync(r.Buy(buyer,10,4),"buy");
        Assert.Equal(4,trade.FilledQuantity);
        Assert.Equal(40m,trade.GrossAmount);
        Assert.Equal(9960m,(await r.WalletStore.GetAsync(buyer))!.Isk);
        Assert.Equal(9937.00m,(await r.WalletStore.GetAsync(seller))!.Isk); // 40 less the 7.5% sales tax (3.00)
        Assert.Equal(4,Assert.Single(await r.Items.InLocationAsync(r.Station.Id,buyer)).Quantity);
        Assert.Equal(6,(await r.Book.BookAsync(r.Station.RegionId,34,r.Now)).Asks.Single().VolumeRemaining);
        await r.Reopen().PlaceAsync(r.Buy(buyer,10.00m,4),"buy"); // equivalent decimal formatting is a valid retry
        Assert.Equal(9960m,(await r.WalletStore.GetAsync(buyer))!.Isk);
        Assert.Single(await r.Items.InLocationAsync(r.Station.Id,buyer));
        await Assert.ThrowsAsync<MarketError>(() => r.Trading.PlaceAsync(r.Buy(buyer,10,5),"buy"));
    }

    [PgFact]
    public async Task Zarzakh_sales_tax_uses_the_order_station_after_the_seller_changes_station()
    {
        await using var r=await TradeRig.Create(60015187);
        var seller=await r.Actor("Pirate Seller");
        var buyer=await r.Actor("Pirate Buyer");
        var item=await r.Stock(seller,10);
        var trading=new MarketTrading(r.Source,r.Book,r.Characters,r.Corporations,r.Skills,r.Items,r.Wallets,r.Stations,r.Topology,
            () => r.Now,new Eve.Services.Market.DurableExpiryJobs(r.Scheduler))
        {
            WarFactionId=(_,_) => ValueTask.FromResult(500010L),
        };
        await trading.PlaceAsync(r.Sell(seller,item,10,10,90),"zarzakh-ask");

        var elsewhere=r.Stations.All.First(station => station.SolarSystemId!=r.Station.SolarSystemId);
        await using (var move=r.Source.CreateCommand($"""
            UPDATE {r.CharacterSchema}.characters
            SET station_id=$2,solar_system_id=$3,constellation_id=$4,region_id=$5
            WHERE id=$1
            """))
        {
            move.Parameters.AddWithValue(seller);
            move.Parameters.AddWithValue(elsewhere.Id);
            move.Parameters.AddWithValue(elsewhere.SolarSystemId);
            move.Parameters.AddWithValue(elsewhere.ConstellationId);
            move.Parameters.AddWithValue(elsewhere.RegionId);
            await move.ExecuteNonQueryAsync();
        }

        await trading.PlaceAsync(r.Buy(buyer,10,10),"zarzakh-buy");

        Assert.Equal(9_996.25m,(await r.WalletStore.GetAsync(seller))!.Isk); // Zarzakh's 50% tax reduction: 3.75 ISK tax on 100 ISK.
    }

    [PgFact]
    public async Task A_partially_filled_immediate_order_keeps_its_requested_volume()
    {
        await using var r=await TradeRig.Create();
        var seller=await r.Actor("Seller One");
        var buyer=await r.Actor("Buyer One");
        var item=await r.Stock(seller,40);
        await r.Trading.PlaceAsync(r.Sell(seller,item,10,40,90),"partial-ask");

        var receipt=await r.Trading.PlaceAsync(r.Buy(buyer,10,100,90),"partial-buy");

        Assert.Equal(40,receipt.FilledQuantity);
        var opened=Assert.Single(receipt.ChangedOrders,change => change.Reason=="Created").Order.Order;
        Assert.Equal(60,opened.VolumeRemaining);
        Assert.Equal(100,opened.VolumeEntered);
        await using var command=r.Source.CreateCommand($"SELECT vol_entered,vol_remaining FROM {r.MarketSchema}.orders WHERE id=$1");
        command.Parameters.Add(new NpgsqlParameter { Value=receipt.OrderId!.Value });
        await using var row=await command.ExecuteReaderAsync();
        Assert.True(await row.ReadAsync());
        Assert.Equal(100,row.GetInt64(0));
        Assert.Equal(60,row.GetInt64(1));
    }

    [PgFact]
    public async Task Bid_escrow_pays_the_seller_and_delivers_to_the_acting_buyer()
    {
        await using var r=await TradeRig.Create();
        var buyer=await r.Actor("Buyer One");
        var seller=await r.Actor("Seller One");
        var item=await r.Stock(seller,10);
        var bid=await r.Trading.PlaceAsync(r.Buy(buyer,12,10,90,8),"bid");
        Assert.Equal(9780m,(await r.WalletStore.GetAsync(buyer))!.Isk);
        Assert.NotNull(bid.OrderId);
        var tooSmall=await r.Trading.PlaceAsync(r.Sell(seller,item,10,7),"small");
        Assert.Equal(0,tooSmall.FilledQuantity);
        var trade=await r.Trading.PlaceAsync(r.Sell(seller,item,10,8),"sell");
        Assert.Equal(8,trade.FilledQuantity);
        Assert.Equal(80m, trade.GrossAmount);
        Assert.Equal(10_074m, (await r.WalletStore.GetAsync(seller))!.Isk);
        Assert.Equal(9_796m, (await r.WalletStore.GetAsync(buyer))!.Isk);
        Assert.Equal(24m, Assert.Single(await r.Book.OwnOrdersAsync(buyer, buyer, false)).Escrow);
        Assert.Equal(16m, Assert.Single(await r.Wallets.JournalAsync(buyer), entry =>
            entry.RefTypeId == 42 && entry.Amount > 0).Amount);
        var last=await r.Trading.PlaceAsync(r.Sell(seller,item,10,2),"last");
        Assert.Equal(2,last.FilledQuantity); // remainder smaller than the original minimum may fill in full
        await r.Reopen().PlaceAsync(r.Sell(seller, item, 10, 2), "last");
        Assert.Equal(9_800m, (await r.WalletStore.GetAsync(buyer))!.Isk);
        Assert.Empty((await r.Book.BookAsync(r.Station.RegionId,34,r.Now)).Bids);
        Assert.Equal(10,(await r.Items.InLocationAsync(r.Station.Id,buyer)).Sum(i => i.Quantity));
        Assert.Empty(await r.Reconciliation.RunAsync());
    }

    [PgFact]
    public async Task Repricing_an_ask_refunds_the_difference_to_the_resting_bid_wallet()
    {
        await using var r = await TradeRig.Create();
        var buyer = await r.Actor();
        var seller = await r.Actor();
        var stock = await r.Stock(seller, 4);
        await r.Trading.PlaceAsync(r.Buy(buyer, 12m, 10, 90), "resting-bid");
        var ask = await r.Trading.PlaceAsync(r.Sell(seller, stock, 15m, 4, 90), "resting-ask");
        var heldBalance = (await r.WalletStore.GetAsync(buyer))!.Isk;
        r.Now += MarketRules.ModificationDelayMs;

        var sale = await r.Trading.ModifyAsync(seller, ask.OrderId!.Value, 10m, "reprice-ask");

        Assert.Equal(4, sale.FilledQuantity);
        Assert.Equal(40m, sale.GrossAmount);
        Assert.Equal(heldBalance + 8m, (await r.WalletStore.GetAsync(buyer))!.Isk);
        Assert.Contains(new WalletAccount(buyer), sale.ChangedWallets);
        Assert.Equal(72m, Assert.Single(await r.Book.OwnOrdersAsync(buyer, buyer, false)).Escrow);
        Assert.Empty(await r.Reconciliation.RunAsync());
    }

    [PgFact]
    public async Task Recipient_cap_failure_rolls_back_the_buyer_book_item_and_receipt()
    {
        await using var r=await TradeRig.Create();
        var seller=await r.Actor("Seller One",WalletLimits.MaximumIsk);
        var buyer=await r.Actor("Buyer One");
        var item=await r.Stock(seller,1);
        await r.Trading.PlaceAsync(r.Sell(seller,item,1000,1,90),"ask");
        await using (var c=await r.Source.OpenConnectionAsync())
        await using (var tx=await c.BeginTransactionAsync())
        {
            await r.Wallets.AdjustAsync(c,tx,seller,100m,1,1,"Refill",r.Now,"refill");
            await tx.CommitAsync();
        }
        await Assert.ThrowsAsync<MoneyLimitException>(() => r.Trading.PlaceAsync(r.Buy(buyer,1000,1),"blocked"));
        Assert.Equal(10000m,(await r.WalletStore.GetAsync(buyer))!.Isk);
        Assert.Equal(WalletLimits.MaximumIsk,(await r.WalletStore.GetAsync(seller))!.Isk);
        Assert.Empty(await r.Items.InLocationAsync(r.Station.Id,buyer));
        Assert.Single((await r.Book.BookAsync(r.Station.RegionId,34,r.Now)).Asks);
        await using var count=r.Source.CreateCommand($"SELECT count(*) FROM {r.MarketSchema}.commands WHERE operation_key='blocked'");
        Assert.Equal(0L,(long)(await count.ExecuteScalarAsync())!);
    }

    [PgFact]
    public async Task Npc_supply_and_demand_use_real_custody_and_only_the_intended_isk_source_or_sink()
    {
        await using var r=await TradeRig.Create();
        var actor=await r.Actor("Trader One");
        var location=MarketLocation.From(r.Station);
        await r.Book.SeedNpcAsync([new("ask",34,false,10,100,32767,location,r.Now)]);
        await r.Trading.PlaceAsync(r.Buy(actor,10,5),"npc-buy");
        Assert.Equal(9950m,(await r.WalletStore.GetAsync(actor))!.Isk);
        var bought=Assert.Single(await r.Items.InLocationAsync(r.Station.Id,actor));
        await r.Book.SeedNpcAsync([new("bid",34,true,8,100,32767,location,r.Now)]);
        await r.Trading.PlaceAsync(r.Sell(actor,bought.Id,8,5),"npc-sell");
        Assert.Equal(9987.00m,(await r.WalletStore.GetAsync(actor))!.Isk); // 40 less the 7.5% sales tax (3.00)
        Assert.Empty(await r.Items.InLocationAsync(r.Station.Id,actor));
    }

    [PgFact]
    public async Task A_late_fill_persistence_failure_rolls_back_all_money_and_goods()
    {
        await using var r=await TradeRig.Create();
        var seller=await r.Actor("Seller One");
        var buyer=await r.Actor("Buyer One");
        var item=await r.Stock(seller,10);
        await r.Trading.PlaceAsync(r.Sell(seller,item,10,10,90),"ask");
        await using (var fail=r.Source.CreateCommand($"ALTER TABLE {r.MarketSchema}.fills ADD CONSTRAINT no_fills CHECK(quantity=0)"))
            await fail.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<PostgresException>(() => r.Trading.PlaceAsync(r.Buy(buyer,10,4),"fail"));
        Assert.Equal(10000m,(await r.WalletStore.GetAsync(buyer))!.Isk);
        Assert.Equal(9900m,(await r.WalletStore.GetAsync(seller))!.Isk);
        Assert.Empty(await r.Items.InLocationAsync(r.Station.Id,buyer));
        Assert.Equal(10,(await r.Book.BookAsync(r.Station.RegionId,34,r.Now)).Asks.Single().VolumeRemaining);
    }

    [PgFact]
    public async Task A_failed_sell_refunds_its_broker_fee_and_the_same_key_retries_once()
    {
        await using var r=await TradeRig.Create();
        var seller=await r.Actor("Seller One");
        var item=await r.Stock(seller,10);
        await using (var reject=r.Source.CreateCommand($"ALTER TABLE {r.MarketSchema}.orders ADD CONSTRAINT reject_sell_order CHECK(price<>10)"))
            await reject.ExecuteNonQueryAsync();

        await Assert.ThrowsAsync<PostgresException>(() => r.Trading.PlaceAsync(r.Sell(seller,item,10,10,90),"sell-retry"));
        Assert.Equal(10000m,(await r.WalletStore.GetAsync(seller))!.Isk);
        Assert.Equal(10,Assert.Single(await r.Items.InLocationAsync(r.Station.Id,seller)).Quantity);
        await using (var check=r.Source.CreateCommand($"SELECT count(*) FROM {r.MarketSchema}.commands WHERE operation_key='sell-retry'"))
            Assert.Equal(0L,(long)(await check.ExecuteScalarAsync())!);

        await using (var allow=r.Source.CreateCommand($"ALTER TABLE {r.MarketSchema}.orders DROP CONSTRAINT reject_sell_order"))
            await allow.ExecuteNonQueryAsync();
        var placed=await r.Trading.PlaceAsync(r.Sell(seller,item,10,10,90),"sell-retry");
        var replay=await r.Reopen().PlaceAsync(r.Sell(seller,item,10,10,90),"sell-retry");
        Assert.Equal(placed.OrderId,replay.OrderId);
        Assert.Equal(9900m,(await r.WalletStore.GetAsync(seller))!.Isk);
        Assert.Single((await r.Book.BookAsync(r.Station.RegionId,34,r.Now)).Asks);
    }

    [PgFact]
    public async Task Multi_buy_rolls_back_all_lines_on_partial_failure_and_retries_without_double_charge()
    {
        await using var r=await TradeRig.Create();
        var buyer=await r.Actor("Multi Buyer");
        (MarketRequest Request,string OperationKey)[] failed=[(r.Buy(buyer,10,10,days:90),"multi-0"),(r.Buy(buyer,1000,100,days:90),"multi-1")];

        await Assert.ThrowsAsync<InsufficientFundsException>(() => r.Trading.PlaceBuyOrdersAsync(failed));
        Assert.Equal(10000m,(await r.WalletStore.GetAsync(buyer))!.Isk);
        Assert.Empty((await r.Book.BookAsync(r.Station.RegionId,34,r.Now)).Bids);
        await using (var check=r.Source.CreateCommand($"SELECT count(*) FROM {r.MarketSchema}.commands WHERE operation_key IN ('multi-0','multi-1')"))
            Assert.Equal(0L,(long)(await check.ExecuteScalarAsync())!);

        (MarketRequest Request,string OperationKey)[] retry=[(r.Buy(buyer,10,10,days:90),"multi-0"),(r.Buy(buyer,20,1,days:90),"multi-1")];
        var receipts=await r.Trading.PlaceBuyOrdersAsync(retry);
        Assert.Equal(2,receipts.Count);
        Assert.All(receipts,receipt => Assert.NotNull(receipt.OrderId));
        Assert.Equal(9680m,(await r.WalletStore.GetAsync(buyer))!.Isk);
        var replay=await r.Reopen().PlaceBuyOrdersAsync(retry);
        Assert.Equal(receipts.Select(receipt => receipt.OrderId),replay.Select(receipt => receipt.OrderId));
        Assert.Equal(9680m,(await r.WalletStore.GetAsync(buyer))!.Isk);
        Assert.Equal(2,(await r.Book.BookAsync(r.Station.RegionId,34,r.Now)).Bids.Count);
    }

    [PgFact]
    public async Task A_missing_market_receipt_cannot_reapply_goods_when_the_wallet_receipt_survived()
    {
        await using var r=await TradeRig.Create();
        var seller=await r.Actor("Seller One");
        var buyer=await r.Actor("Buyer One");
        var item=await r.Stock(seller,10);
        await r.Trading.PlaceAsync(r.Sell(seller,item,10,10,90),"ask");
        await r.Trading.PlaceAsync(r.Buy(buyer,10,4),"buy");
        await using (var restore=r.Source.CreateCommand($"DELETE FROM {r.MarketSchema}.commands WHERE operation_key='buy'"))
            await restore.ExecuteNonQueryAsync();
        var error=await Assert.ThrowsAsync<MarketError>(() => r.Reopen().PlaceAsync(r.Buy(buyer,10,4),"buy"));
        Assert.Equal("MARKET_SETTLEMENT_RECONCILIATION_REQUIRED",error.Code);
        Assert.Equal(9960m,(await r.WalletStore.GetAsync(buyer))!.Isk);
        Assert.Equal(4,Assert.Single(await r.Items.InLocationAsync(r.Station.Id,buyer)).Quantity);
        Assert.Equal(6,(await r.Book.BookAsync(r.Station.RegionId,34,r.Now)).Asks.Single().VolumeRemaining);
    }

    [PgFact]
    public async Task Partial_posted_buy_order_can_leave_a_bid_smaller_than_its_original_minimum()
    {
        await using var r=await TradeRig.Create();
        var actor=await r.Actor("Trader One");
        await r.Book.SeedNpcAsync([new("ask",34,false,10,7,32767,MarketLocation.From(r.Station),r.Now)]);
        var result=await r.Trading.PlaceAsync(r.Buy(actor,10,10,90,8),"mixed");
        Assert.Equal(7,result.FilledQuantity);
        var bid=(await r.Book.BookAsync(r.Station.RegionId,34,r.Now)).Bids.Single();
        Assert.Equal(3,bid.VolumeRemaining);
        Assert.Equal(8,bid.MinimumVolume);
        Assert.Equal(9800m,(await r.WalletStore.GetAsync(actor))!.Isk);
    }

    [PgFact]
    public async Task A_corporate_wallet_pays_while_the_acting_character_keeps_item_custody()
    {
        await using var r=await TradeRig.Create();
        var actor=await r.Actor("Trader One",10000000m);
        var corp=await r.Corporations.CreateAsync(actor,new("Orbital Works","ORBIT","","",0),"corporation");
        await using (var c=await r.Source.OpenConnectionAsync())
        await using (var tx=await c.BeginTransactionAsync())
        {
            await r.Wallets.TransferAsync(c,tx,new WalletAccount(actor),new WalletAccount(corp.Id,1006),1000m,10,"Deposit",r.Now,"deposit","test");
            await tx.CommitAsync();
        }
        await r.Corporations.SetAccountKeyAsync(actor,1006);
        var personal=(await r.WalletStore.GetAsync(actor))!.Isk;
        await r.Book.SeedNpcAsync([new("ask",34,false,10,100,32767,MarketLocation.From(r.Station),r.Now)]);
        await r.Trading.PlaceAsync(r.Buy(actor,10,5,corp:true),"corp-buy");
        Assert.Equal(personal,(await r.WalletStore.GetAsync(actor))!.Isk);
        Assert.Equal(950m,await r.Wallets.AccountBalanceAsync(new(corp.Id,1006)));
        Assert.Equal(5,Assert.Single(await r.Items.InLocationAsync(r.Station.Id,actor)).Quantity);
        Assert.Empty(await r.Items.OwnedByAsync(corp.Id));
    }

    [PgFact]
    public async Task Concurrent_buyers_cannot_consume_one_ask_twice()
    {
        await using var r=await TradeRig.Create();
        var seller=await r.Actor("Seller One");
        var a=await r.Actor("Buyer A");
        var b=await r.Actor("Buyer B");
        var item=await r.Stock(seller,1);
        await r.Trading.PlaceAsync(r.Sell(seller,item,50,1,90),"ask");
        var results=await Task.WhenAll(r.Trading.PlaceAsync(r.Buy(a,50,1),"buy-a"),r.Trading.PlaceAsync(r.Buy(b,50,1),"buy-b"));
        Assert.Equal(1,results.Sum(x => x.FilledQuantity));
        Assert.Equal(1,(await r.Items.InLocationAsync(r.Station.Id,a)).Sum(i => i.Quantity)+(await r.Items.InLocationAsync(r.Station.Id,b)).Sum(i => i.Quantity));
        Assert.Empty((await r.Book.BookAsync(r.Station.RegionId,34,r.Now)).Asks);
        Assert.Empty((await r.Book.BookAsync(r.Station.RegionId,34,r.Now)).Bids);
        var balances=new[] {(await r.WalletStore.GetAsync(a))!.Isk,(await r.WalletStore.GetAsync(b))!.Isk};
        Assert.Equal(19950m,balances.Sum());
        Assert.Contains(balances,balance=>balance==9950m);
        Assert.Contains(balances,balance=>balance==10000m);
    }

    [PgFact]
    public async Task An_immediate_buy_fills_only_the_available_quantity()
    {
        await using var r=await TradeRig.Create();
        var actor=await r.Actor("Quick Buyer");
        await r.Book.SeedNpcAsync([new("ask",34,false,10,2,32767,MarketLocation.From(r.Station),r.Now)]);
        var result=await r.Trading.PlaceAsync(r.Buy(actor,10,5),"quick-mixed");
        Assert.Equal(2,result.FilledQuantity);
        Assert.Null(result.OrderId);
        Assert.Empty((await r.Book.BookAsync(r.Station.RegionId,34,r.Now)).Asks);
        Assert.Empty((await r.Book.BookAsync(r.Station.RegionId,34,r.Now)).Bids);
        Assert.Equal(9980m,(await r.WalletStore.GetAsync(actor))!.Isk);
    }

    [PgFact]
    public async Task An_immediate_buy_that_matches_nothing_does_not_create_an_order()
    {
        await using var r=await TradeRig.Create();
        var actor=await r.Actor("Quick Buyer");
        var result=await r.Trading.PlaceAsync(r.Buy(actor,10,5),"quick-empty");
        Assert.Equal(0,result.FilledQuantity);
        Assert.Null(result.OrderId);
        Assert.Empty((await r.Book.BookAsync(r.Station.RegionId,34,r.Now)).Bids);
        Assert.Equal(10000m,(await r.WalletStore.GetAsync(actor))!.Isk);
    }

    [PgFact]
    public async Task Cancel_refunds_escrow_once_and_returns_the_original_sell_stack()
    {
        await using var r=await TradeRig.Create();
        var actor=await r.Actor("Trader One");
        var foreign=await r.Actor("Other One");
        var bid=await r.Trading.PlaceAsync(r.Buy(actor,10,10,90),"bid");
        await Assert.ThrowsAsync<MarketError>(() => r.Trading.CancelAsync(foreign,bid.OrderId!.Value,"foreign"));
        Assert.Equal(9800m,(await r.WalletStore.GetAsync(actor))!.Isk);
        await r.Trading.CancelAsync(actor,bid.OrderId!.Value,"cancel-bid");
        Assert.Equal(9900m,(await r.WalletStore.GetAsync(actor))!.Isk);
        await r.Reopen().CancelAsync(actor,bid.OrderId.Value,"cancel-bid");
        Assert.Equal(9900m,(await r.WalletStore.GetAsync(actor))!.Isk);
        var item=await r.Stock(actor,10);
        var ask=await r.Trading.PlaceAsync(r.Sell(actor,item,10,10,90),"ask");
        await r.Trading.CancelAsync(actor,ask.OrderId!.Value,"cancel-ask");
        var returned=Assert.Single(await r.Items.InLocationAsync(r.Station.Id,actor));
        Assert.Equal(item,returned.Id);
        Assert.Equal(10,returned.Quantity);
        Assert.Empty((await r.Book.BookAsync(r.Station.RegionId,34,r.Now)).Asks);
        Assert.Empty((await r.Book.BookAsync(r.Station.RegionId,34,r.Now)).Bids);
    }

    [PgFact]
    public async Task An_expired_bid_that_cannot_fit_keeps_its_full_escrow_for_a_later_retry()
    {
        await using var r=await TradeRig.Create();
        var actor=await r.Actor("Trader One",WalletLimits.MaximumIsk);
        var bid=await r.Trading.PlaceAsync(r.Buy(actor,10,10,1),"bid");
        await using (var c=await r.Source.OpenConnectionAsync())
        await using (var tx=await c.BeginTransactionAsync())
        {
            await r.Wallets.AdjustAsync(c,tx,actor,200m,1,1,"Refill",r.Now,"refill");
            await tx.CommitAsync();
        }
        r.Now+=86400000+MarketExpiry.GraceMs;
        Assert.Empty(await r.Trading.ExpireDueAsync());
        Assert.Empty((await r.Book.BookAsync(r.Station.RegionId,34,r.Now)).Bids); // expiry hides the intact pending refund
        await using (var check=r.Source.CreateCommand($"SELECT escrow_isk FROM {r.MarketSchema}.orders WHERE id=$1"))
        {
            check.Parameters.Add(new NpgsqlParameter { Value=bid.OrderId!.Value });
            Assert.Equal(100m,(decimal)(await check.ExecuteScalarAsync())!);
        }
        await using (var c=await r.Source.OpenConnectionAsync())
        await using (var tx=await c.BeginTransactionAsync())
        {
            await r.Wallets.AdjustAsync(c,tx,actor,-100m,1,1,"Spend",r.Now,"spend");
            await tx.CommitAsync();
        }
        Assert.Single(await r.Reopen().ExpireDueAsync());
        Assert.Equal(WalletLimits.MaximumIsk,(await r.WalletStore.GetAsync(actor))!.Isk);
        Assert.Empty(await r.Trading.ExpireDueAsync());
    }

    [PgFact]
    public async Task Modifying_a_buy_order_crosses_the_book_and_records_price_history()
    {
        await using var r=await TradeRig.Create();
        var actor=await r.Actor("Trader One");
        await r.Book.SeedNpcAsync([new("cross-ask",34,false,10m,5,MarketRules.RangeRegion,MarketLocation.From(r.Station),r.Now)]);
        var placed=await r.Trading.PlaceAsync(new MarketRequest(actor,34,true,9m,5,r.Station.Id,
            Duration:90,Range:MarketRules.RangeStation),"cross-place");
        r.Now += MarketRules.ModificationDelayMs; // the five-minute modification delay (Q3)
        var changed=await r.Trading.ModifyAsync(actor,Assert.IsType<long>(placed.OrderId),12m,"cross-modify");
        Assert.Equal(5,changed.FilledQuantity);
        Assert.Equal(50m,changed.GrossAmount);
        Assert.Equal(5,Assert.Single(await r.Items.InLocationAsync(r.Station.Id,actor)).Quantity);
        var history=await r.Book.HistoryAsync(r.Station.RegionId,34,r.Now/86_400_000);
        var row=Assert.Single(history);
        Assert.Equal(5,row.Volume);
        Assert.Equal(10m,row.Average);
    }

    [PgFact]
    public async Task Corporation_office_stock_is_escrowed_and_cancelled_back_to_its_hangar_division()
    {
        await using var r=await TradeRig.Create();
        var actor=await r.Actor("Corp Trader",10_000_000m);
        var corp=await r.Corporations.CreateAsync(actor,new("Orbital Works","ORBIT","","",0),"corp-stock");
        await r.Corporations.SetAccountKeyAsync(actor,1006);
        await using (var c=await r.Source.OpenConnectionAsync())
        await using (var tx=await c.BeginTransactionAsync())
        {
            await r.Wallets.TransferAsync(c,tx,new WalletAccount(actor),new WalletAccount(corp.Id,1006),
                1000m,10,"Deposit",r.Now,"corp-stock-deposit","test");
            await tx.CommitAsync();
        }
        const int corporationHangar1=115;
        var item=await r.Stock(corp.Id,5,corporationHangar1);
        var placed=await r.Trading.PlaceAsync(r.Sell(actor,item,20m,5,90,corp:true),"corp-stock-sell");
        var escrow=Assert.Single(await r.Items.OwnedByAsync(corp.Id));
        Assert.Equal(corp.Id,escrow.OwnerId);
        Assert.Equal(Eve.Inventory.ItemFlags.Hangar,escrow.Flag);
        Assert.NotEqual(r.Station.Id,escrow.LocationId);
        await r.Trading.CancelAsync(actor,Assert.IsType<long>(placed.OrderId),"corp-stock-cancel");
        var returned=Assert.Single(await r.Items.OwnedByAsync(corp.Id));
        Assert.Equal(r.Station.Id,returned.LocationId);
        Assert.Equal(corporationHangar1,returned.Flag);
        Assert.Equal(5,returned.Quantity);
    }

    [PgFact]
    public async Task The_latest_average_sale_price_is_the_fills_average_and_an_unsold_type_has_none()
    {
        await using var r=await TradeRig.Create();
        var seller=await r.Actor("Seller One");
        var buyer=await r.Actor("Buyer One");
        var item=await r.Stock(seller,10);
        await r.Trading.PlaceAsync(r.Sell(seller,item,10,10,90),"ask");
        await r.Trading.PlaceAsync(r.Buy(buyer,10,4),"buy"); // 4 units at 10: gross 40
        var sales=await r.Book.LatestAverageSalesAsync();
        Assert.Equal(10m,sales[34]);
        Assert.False(sales.ContainsKey(35));
    }
}
