namespace Eve.Market.Tests;

/// <summary>
/// Concurrent control of one order (M8): a modification or a cancellation racing a fill of the same order. Whichever commits first, the
/// order, the escrow and the goods agree, and the reconciliation holds afterwards.
/// </summary>
public class MarketConcurrencyTests
{
    [PgFact]
    public async Task A_modification_racing_a_fill_of_the_same_bid_leaves_one_consistent_outcome()
    {
        await using var r = await TradeRig.Create();
        var seller = await r.Actor("Race Seller");
        var bidder = await r.Actor("Race Bidder");
        var stock = await r.Stock(seller, 5);
        var bid = await r.Trading.PlaceAsync(r.Buy(bidder, 50, 5, 30), "race-bid");
        r.Now += 301_000; // the modification delay has passed

        var results = await Task.WhenAll(
            Attempt(() => r.Trading.ModifyAsync(bidder, bid.OrderId!.Value, 45m, "race-modify")),
            Attempt(() => r.Trading.PlaceAsync(r.Sell(seller, stock, 40, 5), "race-sell")));

        var sell = Assert.IsType<MarketReceipt>(results[1]);
        Assert.Equal(5, sell.FilledQuantity);
        Assert.IsType<MarketReceipt>(results[0]); // a modification of a bid that the fill took is a no-op, not an error
        Assert.Equal(0, Assert.Single(await r.Book.OwnOrdersAsync(bidder, bidder, true)).Order.VolumeRemaining);
        // the money agrees with the escrow identity (checked below); the exact fee is the rule's, not the test's
        Assert.Empty(await r.Reconciliation.RunAsync());
    }

    [PgFact]
    public async Task A_cancellation_racing_a_fill_of_the_same_bid_leaves_one_consistent_outcome()
    {
        await using var r = await TradeRig.Create();
        var seller = await r.Actor("Cancel Seller");
        var bidder = await r.Actor("Cancel Bidder");
        var stock = await r.Stock(seller, 5);
        var bid = await r.Trading.PlaceAsync(r.Buy(bidder, 50, 5, 30), "cancel-race-bid");

        var results = await Task.WhenAll(
            Attempt(() => r.Trading.CancelAsync(bidder, bid.OrderId!.Value, "cancel-race")),
            Attempt(() => r.Trading.PlaceAsync(r.Sell(seller, stock, 40, 5), "cancel-race-sell")));

        var sell = Assert.IsType<MarketReceipt>(results[1]);
        var state = (await r.Trading.ExpiryStateAsync(bid.OrderId!.Value))!.Value.State;
        if (state == 3)
        {
            // cancelled first: the sell found no bid, and the escrow came back once
            Assert.Equal(0, sell.FilledQuantity);
            Assert.Equal(3, state);
        }
        else
        {
            // filled first: the cancellation is refused, the escrow was consumed by the fill
            Assert.Equal(1, state);
            Assert.Equal(5, sell.FilledQuantity);
            Assert.Equal("MARKET_ORDER_NOT_ACTIVE", Assert.IsType<string>(results[0]));
        }
        Assert.Empty(await r.Reconciliation.RunAsync());
    }

    [PgFact]
    public async Task A_buy_waiting_for_the_book_lock_skips_expired_asks_and_records_the_new_day()
    {
        await using var r = await TradeRig.Create();
        var seller = await r.Actor();
        var buyer = await r.Actor();
        var expiringStock = await r.Stock(seller, 1);
        var currentStock = await r.Stock(seller, 1);
        const long dayMs = 86_400_000;
        r.Now = r.Now / dayMs * dayMs;
        var nextDay = r.Now + dayMs;
        var expiredAsk = await r.Trading.PlaceAsync(r.Sell(seller, expiringStock, 40, 1, 1), "expiry-boundary-ask");
        await r.Trading.PlaceAsync(r.Sell(seller, currentStock, 50, 1, 3), "current-ask");
        r.Now = nextDay - 1;

        await using var locker = await r.Source.OpenConnectionAsync();
        await using var bookLock = await locker.BeginTransactionAsync();
        await using var hold = new Npgsql.NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(hashtextextended($1,0))", locker, bookLock);
        hold.Parameters.AddWithValue($"market:{r.MarketSchema}:book:{r.Station.RegionId}:34");
        await hold.ExecuteNonQueryAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var pending = r.Trading.PlaceAsync(r.Buy(buyer, 50, 1), "expiry-boundary-buy", deadline.Token);
        await using var waiting = r.Source.CreateCommand(
            "SELECT EXISTS (SELECT FROM pg_stat_activity WHERE $1 = ANY(pg_blocking_pids(pid)))");
        waiting.Parameters.AddWithValue(locker.ProcessID);
        while (await waiting.ExecuteScalarAsync(deadline.Token) is not true)
            await Task.Delay(20, deadline.Token);
        r.Now = nextDay;
        await bookLock.RollbackAsync();

        Assert.Equal(1, (await pending).FilledQuantity);
        Assert.Equal(0, (await r.Trading.ExpiryStateAsync(expiredAsk.OrderId!.Value))!.Value.State);
        var history = Assert.Single(await r.Book.HistoryAsync(r.Station.RegionId, 34, nextDay / dayMs - 1));
        Assert.Equal(new MarketHistory(nextDay / dayMs, 50m, 50m, 50m, 1, 1), history);
        Assert.Empty(await r.Reconciliation.RunAsync());
    }

    /// <summary>The receipt, or the market error's code: a refused call is a result here, not a failure of the test.</summary>
    private static async Task<object> Attempt(Func<Task<MarketReceipt>> call)
    {
        try { return await call(); }
        catch (MarketError error) { return error.Code; }
    }
}
