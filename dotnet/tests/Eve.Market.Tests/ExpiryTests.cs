using Eve.Corporations;
using Eve.Services.Market;
using Eve.Wallet;
using Npgsql;

namespace Eve.Market.Tests;

/// <summary>
/// once; a second run or sweep does nothing; a restart resumes the expiry; a modification moves it; a cancel removes it. The minute sweep
/// is a job too, so the assertions are on the effects (balances, items, announcements), not on how many jobs ran.
/// </summary>
public class ExpiryTests
{
    private const long Day = 86_400_000;
    private const long Grace = MarketExpiry.GraceMs;

    [PgFact]
    public async Task An_expired_buy_is_refunded_once_by_the_job_and_announced_once()
    {
        await using var r = await TradeRig.Create();
        var actor = await r.Actor("Expiring Buyer");
        var placedAt = r.Now;
        await r.Trading.PlaceAsync(r.Buy(actor, 10, 5, days: 1), "expiry-buy");
        var escrowed = (await r.WalletStore.GetAsync(actor))!.Isk;
        r.Now = placedAt + Day + Grace - 1;
        await r.Scheduler.RunDueAsync();   // not yet: the expiry takes effect one second after the expiry instant
        Assert.Equal(escrowed, (await r.WalletStore.GetAsync(actor))!.Isk);
        Assert.Empty(r.Announcements);
        r.Now = placedAt + Day + Grace;
        await r.Scheduler.RunDueAsync();
        Assert.Equal(escrowed + 50m, (await r.WalletStore.GetAsync(actor))!.Isk);
        Assert.Equal("Expiry", Assert.Single(r.Announcements).ChangedOrderReason);
        await r.Scheduler.RunDueAsync();
        Assert.Empty(await r.Expiry.SweepAsync());
        Assert.Equal(escrowed + 50m, (await r.WalletStore.GetAsync(actor))!.Isk);
        Assert.Single(r.Announcements);
    }

    [PgFact]
    public async Task Restart_retries_a_failed_expiry_notice_without_refunding_twice()
    {
        await using var r = await TradeRig.Create();
        var actor = await r.Actor(Guid.NewGuid().ToString("N")[..12]);
        var placed = await r.Trading.PlaceAsync(r.Buy(actor, 10, 5, days: 1), "notice-retry");
        var escrowed = (await r.WalletStore.GetAsync(actor))!.Isk;
        var worker = new MarketExpiryWorker(r.Scheduler,r.Trading,() => r.Now,
            (_, _) => throw new IOException("Notification unavailable."));
        r.Now += Day + Grace;
        await Assert.ThrowsAsync<IOException>(() => worker.SweepAsync());
        await r.Restart();
        Assert.Empty(await r.Expiry.SweepAsync());
        Assert.Equal(placed.OrderId,Assert.Single(r.Announcements).OrderId);
        Assert.Empty(await r.Expiry.SweepAsync());
        Assert.Single(r.Announcements);
        Assert.Equal(escrowed + 50m,(await r.WalletStore.GetAsync(actor))!.Isk);
    }

    [PgFact]
    public async Task Receipt_cleanup_keeps_pending_notices_and_placement_keys_and_cannot_refund_again()
    {
        await using var r = await TradeRig.Create();
        var actor = await r.Actor();
        var request = r.Buy(actor, 10, 5, days: 1);
        var placed = await r.Trading.PlaceAsync(request, "keep-placement");
        var id = placed.OrderId!.Value;
        r.Now += Day + Grace - 1;
        var escrowed = (await r.WalletStore.GetAsync(actor))!.Isk;
        Assert.Null(await r.Trading.ExpireOrderAsync(long.MaxValue));
        Assert.Null(await r.Trading.ExpireOrderAsync(id));
        Assert.Equal(escrowed, (await r.WalletStore.GetAsync(actor))!.Isk);

        r.Now++;
        var expired = Assert.IsType<MarketReceipt>(await r.Trading.ExpireOrderAsync(id));
        var refunded = (await r.WalletStore.GetAsync(actor))!.Isk;

        async Task<long> CountAsync()
        {
            await using var query = r.Source.CreateCommand($"SELECT count(*) FROM {r.MarketSchema}.commands WHERE operation_key=$1");
            query.Parameters.AddWithValue(expired.OperationKey);
            return (long)(await query.ExecuteScalarAsync())!;
        }

        r.Now += 29 * Day;
        await r.Scheduler.RunDueAsync();
        Assert.Equal(1, await CountAsync());
        Assert.Single(r.Announcements);
        r.Now += 2 * Day;
        await r.Scheduler.RunDueAsync();
        Assert.Equal(0, await CountAsync());
        await r.Restart();
        Assert.Null(await r.Trading.ExpireOrderAsync(id));
        Assert.Equal(id, (await r.Trading.PlaceAsync(request, "keep-placement")).OrderId);
        Assert.Equal(refunded, (await r.WalletStore.GetAsync(actor))!.Isk);
    }

    [PgFact]
    public async Task Receipt_cleanup_preserves_every_noneligible_receipt()
    {
        await using var r = await TradeRig.Create();
        await using var connection = await r.Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        const long cutoff = 1000;
        await using (var index = new NpgsqlCommand($"SELECT to_regclass('{r.MarketSchema}.commands_expiry_cleanup') IS NOT NULL", connection, transaction))
            Assert.Equal(true, await index.ExecuteScalarAsync());
        await using (var seed = new NpgsqlCommand($$"""
            INSERT INTO {{r.MarketSchema}}.orders
                (id,type_id,bid,price,vol_remaining,vol_entered,min_volume,range_value,station_id,solar_system_id,
                 constellation_id,region_id,issued_ms,duration_days,is_npc,actor_id,wallet_owner_id,account_key,state)
            SELECT i,34,false,1,0,1,1,0,10,20,30,40,1234,1,i=100005,100,100,1000,
                   CASE WHEN i=100006 THEN 0 ELSE 2 END
            FROM generate_series(100001,100007) i;
            INSERT INTO {{r.MarketSchema}}.commands(operation_key,fingerprint,time_ms,result,expiry_notice_pending) VALUES
                ('expiry:100001:1234','eligible',999,'{"OrderId":100001}',false),
                ('expiry:100002:1234','pending',999,'{"OrderId":100002}',true),
                ('expiry:100003:1234','cutoff',1000,'{"OrderId":100003}',false),
                ('expiry:100004:1235','issuance',999,'{"OrderId":100004}',false),
                ('expiry:100005:1234','npc',999,'{"OrderId":100005}',false),
                ('expiry:100006:1234','active',999,'{"OrderId":100006}',false),
                ('expiry:100007:1234','wrong-id',999,'{"OrderId":999999}',false),
                ('place:fixture','placement',999,'{"OrderId":100001}',false),
                ('expiry:100001:1234%','not-exact',999,'{"OrderId":100001}',false);
            """, connection, transaction))
            await seed.ExecuteNonQueryAsync();

        await r.Trading.PurgeExpiryReceiptsAsync(connection, transaction, cutoff, CancellationToken.None);
        var retained = new List<string>();
        await using (var query = new NpgsqlCommand($"SELECT fingerprint FROM {r.MarketSchema}.commands", connection, transaction))
        await using (var reader = await query.ExecuteReaderAsync())
            while (await reader.ReadAsync()) retained.Add(reader.GetString(0));

        Assert.Equal(new[] { "active", "cutoff", "issuance", "not-exact", "npc", "pending", "placement", "wrong-id" },
            retained.Order(StringComparer.Ordinal));
        await transaction.RollbackAsync();
    }

    [PgFact]
    public async Task An_expired_sell_returns_its_stack_once()
    {
        await using var r = await TradeRig.Create();
        var seller = await r.Actor("Expiring Seller");
        var item = await r.Stock(seller, 5);
        var placedAt = r.Now;
        await r.Trading.PlaceAsync(r.Sell(seller, item, 10, 5, days: 1), "expiry-sell");
        Assert.Empty(await r.Items.InLocationAsync(r.Station.Id, seller));
        r.Now = placedAt + Day + Grace;
        await r.Scheduler.RunDueAsync();
        Assert.Equal(5, Assert.Single(await r.Items.InLocationAsync(r.Station.Id, seller)).Quantity);
        await r.Scheduler.RunDueAsync();
        Assert.Empty(await r.Expiry.SweepAsync());
        Assert.Equal(5, Assert.Single(await r.Items.InLocationAsync(r.Station.Id, seller)).Quantity);
        Assert.Equal("Expiry", Assert.Single(r.Announcements).ChangedOrderReason);
    }

    [PgFact]
    public async Task A_sweep_closes_an_order_whose_job_was_lost_and_a_second_sweep_does_nothing()
    {
        await using var r = await TradeRig.Create();
        var actor = await r.Actor("Lost Job Buyer");
        var placedAt = r.Now;
        await r.Trading.PlaceAsync(r.Buy(actor, 10, 5, days: 1), "lost-job");
        var orderId = (await r.Trading.OpenRestingExpiriesAsync()).Single().OrderId;
        Assert.True(await r.Scheduler.CancelAsync(MarketExpiryWorker.OrderKind, MarketExpiryWorker.OrderKey(orderId)));
        var escrowed = (await r.WalletStore.GetAsync(actor))!.Isk;
        r.Now = placedAt + Day + Grace;
        Assert.Equal(orderId, Assert.Single(await r.Expiry.SweepAsync()).OrderId);
        Assert.Equal(escrowed + 50m, (await r.WalletStore.GetAsync(actor))!.Isk);
        Assert.Empty(await r.Expiry.SweepAsync());
        Assert.Equal(escrowed + 50m, (await r.WalletStore.GetAsync(actor))!.Isk);
        Assert.Single(r.Announcements);
    }

    [PgFact]
    public async Task Restart_restores_multiple_missing_expiry_jobs_without_duplicating_the_existing_one()
    {
        await using var r = await TradeRig.Create();
        var actor = await r.Actor();
        for (var i = 0; i < 3; i++)
            await r.Trading.PlaceAsync(r.Buy(actor, 10 + i, 1, days: 1), $"batch-expiry-{i}");
        var orders = await r.Trading.OpenRestingExpiriesAsync();
        Assert.Equal(3, orders.Count);
        foreach (var order in orders.Take(2))
            Assert.True(await r.Scheduler.CancelAsync(MarketExpiryWorker.OrderKind, MarketExpiryWorker.OrderKey(order.OrderId)));

        await r.Restart();
        var jobs = await r.Scheduler.ListAsync(MarketExpiryWorker.OrderKind);
        Assert.Equal(3, jobs.Count);
        foreach (var order in orders)
            Assert.Single(jobs, job => job.Key == MarketExpiryWorker.OrderKey(order.OrderId));
        r.Now += Day + Grace;
        await r.Scheduler.RunDueAsync();
        Assert.Equal(3, r.Announcements.Count);
        Assert.Empty(await r.Trading.OpenRestingExpiriesAsync());
    }

    [PgFact]
    public async Task A_restart_gives_the_open_order_its_job_back_and_the_expiry_resumes()
    {
        await using var r = await TradeRig.Create();
        var actor = await r.Actor("Restarted Buyer");
        var placedAt = r.Now;
        await r.Trading.PlaceAsync(r.Buy(actor, 10, 5, days: 1), "restart-place");
        var escrowed = (await r.WalletStore.GetAsync(actor))!.Isk;
        // the host goes down with the job still waiting; the restart schedules the order again
        var orderId = (await r.Trading.OpenRestingExpiriesAsync()).Single().OrderId;
        Assert.True(await r.Scheduler.CancelAsync(MarketExpiryWorker.OrderKind, MarketExpiryWorker.OrderKey(orderId)));
        r.Now = placedAt + Day / 2;
        await r.Restart();
        Assert.NotNull(await r.Scheduler.FindAsync(MarketExpiryWorker.OrderKind, MarketExpiryWorker.OrderKey(orderId)));
        await r.Scheduler.RunDueAsync();   // before the expiry nothing closes
        Assert.Equal(escrowed, (await r.WalletStore.GetAsync(actor))!.Isk);
        r.Now = placedAt + Day + Grace;
        await r.Scheduler.RunDueAsync();
        Assert.Equal(escrowed + 50m, (await r.WalletStore.GetAsync(actor))!.Isk);
        Assert.Equal("Expiry", Assert.Single(r.Announcements).ChangedOrderReason);
    }

    [PgFact]
    public async Task An_overdue_order_expires_at_once_after_a_restart()
    {
        await using var r = await TradeRig.Create();
        var actor = await r.Actor("Overdue Buyer");
        var placedAt = r.Now;
        await r.Trading.PlaceAsync(r.Buy(actor, 10, 5, days: 1), "overdue-place");
        var escrowed = (await r.WalletStore.GetAsync(actor))!.Isk;
        r.Now = placedAt + 3 * Day;   // the host was down for two days after the expiry
        await r.Restart();
        await r.Scheduler.RunDueAsync();
        Assert.Equal(escrowed + 50m, (await r.WalletStore.GetAsync(actor))!.Isk);
        Assert.Single(r.Announcements);
        await r.Restart();
        await r.Scheduler.RunDueAsync();
        Assert.Equal(escrowed + 50m, (await r.WalletStore.GetAsync(actor))!.Isk);
        Assert.Single(r.Announcements);
    }

    [PgFact]
    public async Task A_modification_moves_the_expiry_to_the_restarted_duration()
    {
        await using var r = await TradeRig.Create();
        var actor = await r.Actor("Renewing Buyer");
        var placedAt = r.Now;
        await r.Trading.PlaceAsync(r.Buy(actor, 10, 5, days: 1), "move-place");
        var orderId = (await r.Trading.OpenRestingExpiriesAsync()).Single().OrderId;
        r.Now = placedAt + 20 * 3_600_000L;
        await r.Trading.ModifyAsync(actor, orderId, 11m, "move-modify");
        var modifiedAt = r.Now;
        var escrowed = (await r.WalletStore.GetAsync(actor))!.Isk;
        r.Now = placedAt + Day + Grace;   // the original expiry passes: the renewed order is still open
        await r.Scheduler.RunDueAsync();
        Assert.Equal(escrowed, (await r.WalletStore.GetAsync(actor))!.Isk);
        Assert.DoesNotContain(r.Announcements, a => a.ChangedOrderReason == "Expiry");
        r.Now = modifiedAt + Day + Grace;
        await r.Scheduler.RunDueAsync();
        Assert.Equal(escrowed + 55m, (await r.WalletStore.GetAsync(actor))!.Isk);
        Assert.Single(r.Announcements, a => a.ChangedOrderReason == "Expiry");
    }

    [PgFact]
    public async Task A_cancel_removes_the_expiry_job()
    {
        await using var r = await TradeRig.Create();
        var actor = await r.Actor("Cancelling Buyer");
        var placedAt = r.Now;
        var placed = await r.Trading.PlaceAsync(r.Buy(actor, 10, 5, days: 1), "cancel-place");
        var orderId = Assert.IsType<long>(placed.OrderId);
        await r.Trading.CancelAsync(actor, orderId, "cancel-now");
        var refunded = (await r.WalletStore.GetAsync(actor))!.Isk;
        Assert.Null(await r.Scheduler.FindAsync(MarketExpiryWorker.OrderKind, MarketExpiryWorker.OrderKey(orderId)));
        r.Now = placedAt + Day + Grace;
        await r.Scheduler.RunDueAsync();
        Assert.Empty(await r.Expiry.SweepAsync());
        Assert.Equal(refunded, (await r.WalletStore.GetAsync(actor))!.Isk);
        Assert.Empty(r.Announcements); // a cancel is announced by its own call, never by the expiry
    }

    [PgFact]
    public async Task A_read_triggered_sweep_runs_at_most_once_a_second()
    {
        await using var r = await TradeRig.Create();
        var actor = await r.Actor("Reading Buyer");
        var placedAt = r.Now;
        await r.Trading.PlaceAsync(r.Buy(actor, 10, 5, days: 1), "throttle-place");
        r.Now = placedAt + Day + 500;   // a sweep that runs: nothing is due before the grace
        Assert.Empty(await r.Expiry.SweepAsync(readTriggered: true));
        r.Now = placedAt + Day + 1_200;   // due, but the last sweep ran 700 ms ago: refused
        Assert.Empty(await r.Expiry.SweepAsync(readTriggered: true));
        Assert.Empty(r.Announcements);
        r.Now = placedAt + Day + 1_600;   // 1.1 s after the last sweep that ran
        Assert.Single(await r.Expiry.SweepAsync(readTriggered: true));
        Assert.Single(r.Announcements);
    }

    [PgFact]
    public async Task A_corporate_order_that_expires_is_announced_to_the_corporation_rights_holders()
    {
        await using var r = await TradeRig.Create();
        var founder = await r.Actor("Corp Founder", 10_000_000m);
        var corp = await r.Corporations.CreateAsync(founder, new("Expiry Works", "EXPWK", "", "", 0), "expiry-corp");
        await using (var c = await r.Source.OpenConnectionAsync())
        await using (var tx = await c.BeginTransactionAsync())
        {
            await r.Wallets.TransferAsync(c, tx, new WalletAccount(founder), new WalletAccount(corp.Id, 1006), 1000m, 10, "Deposit", r.Now, "deposit", "test");
            await tx.CommitAsync();
        }
        await r.Corporations.SetAccountKeyAsync(founder, 1006);
        // a second member with the Trader role: the client's corporate order rights (buyThisTypeWindow.py:324)
        var trader = await r.Actor("Trading Member");
        var application = await r.Corporations.ApplyAsync(trader, corp.Id, "Please accept.");
        await r.Corporations.RespondAsync(founder, application, 6, "Please accept.", "Welcome");
        await r.Corporations.RespondAsync(trader, application, 2, "Please accept.", "Accepted");
        var joined = (await r.Corporations.MemberAsync(trader))!;
        await r.Corporations.UpdateMemberAsync(founder, joined with { Masks = new RoleMasks(CorporationRoles.Trader) });
        // a member with no market role, and a character outside the corporation
        var bystander = await r.Actor("Bystander");
        var application2 = await r.Corporations.ApplyAsync(bystander, corp.Id, "Please accept.");
        await r.Corporations.RespondAsync(founder, application2, 6, "Please accept.", "Welcome");
        await r.Corporations.RespondAsync(bystander, application2, 2, "Please accept.", "Accepted");
        var outsider = await r.Actor("Outsider");
        var placedAt = r.Now;
        await r.Trading.PlaceAsync(r.Buy(founder, 10, 5, days: 1, corp: true), "corp-expiry");
        IReadOnlyList<long> holders;
        await using (var c = await r.Source.OpenConnectionAsync())
            holders = await r.Corporations.MarketRightsHoldersAsync(c, null, corp.Id, r.Station.Id);
        Assert.Contains(founder, holders);
        Assert.Contains(trader, holders);
        Assert.DoesNotContain(bystander, holders);
        Assert.DoesNotContain(outsider, holders);
        r.Now = placedAt + Day + Grace;
        await r.Scheduler.RunDueAsync();
        var recipients = Assert.Single(r.Announcements).ChangedOrders.Single().RecipientCharacterIds;
        Assert.Contains(founder, recipients);
        Assert.Contains(trader, recipients);
        Assert.DoesNotContain(bystander, recipients);
        Assert.DoesNotContain(outsider, recipients);
    }
}
