using Eve.Inventory;
using Eve.Trade;
using Eve.Wallet;

namespace Eve.Trade.Tests;

public sealed class TradeAuthorityTests
{
    private const long Alice = 9101;
    private const long Bob = 9102;

    private static async Task<TradeRig> RigWithTwoPilotsAsync(decimal aliceIsk = 1000m, decimal bobIsk = 1000m, int? maxPoolSize = null)
    {
        var rig = await TradeRig.CreateAsync(maxPoolSize);
        await rig.OpenWalletAsync(Alice, aliceIsk);
        await rig.OpenWalletAsync(Bob, bobIsk);
        return rig;
    }

    [PgFact]
    public async Task Initiate_opens_one_trade_per_pilot_and_refuses_a_second()
    {
        await using var rig = await RigWithTwoPilotsAsync();
        var view = await rig.Trades.InitiateAsync(Alice, Bob, TradeRig.Station, 30000142);

        Assert.True(view.IsOpen);
        Assert.Equal(new long[] { Alice, Bob }, new[] { view.InitiatorId, view.TargetId });
        Assert.Equal(TradeRig.Station, view.LocationId);
        Assert.Empty(view.Items);
        Assert.Equal(view.TradeId, (await rig.Trades.OpenViewForAsync(Bob))!.TradeId);

        await rig.OpenWalletAsync(9103, 0m);
        var refused = await Assert.ThrowsAsync<TradeRefusedException>(() => rig.Trades.InitiateAsync(9103, Alice, TradeRig.Station, 30000142));
        Assert.Equal("One of those pilots is already in another direct trade.", refused.Message);
    }

    [PgFact]
    public async Task Reopening_trade_with_the_same_pilot_reuses_the_existing_session()
    {
        await using var rig = await RigWithTwoPilotsAsync();
        var opened = await Task.WhenAll(
            rig.Trades.InitiateAsync(Alice, Bob, TradeRig.Station, 30000142),
            rig.Trades.InitiateAsync(Bob, Alice, TradeRig.Station, 30000142));
        var original = opened[0];

        Assert.Equal(original.TradeId, opened[1].TradeId);
        var item = await rig.CreateItemAsync(Alice, TradeRig.Station, TradeRig.Hangar);
        await rig.Trades.StageAsync(original.TradeId, Alice, item, 0);

        var reopened = await rig.Trades.InitiateAsync(Alice, Bob, TradeRig.Station, 30000142);
        Assert.Equal(original.TradeId, reopened.TradeId);
        Assert.Equal((original.InitiatorId, original.TargetId), (reopened.InitiatorId, reopened.TargetId));
        Assert.Equal(item, Assert.Single(reopened.Items).Id);
    }

    [PgFact]
    public async Task AcademyItemsInsideAnOrdinaryShipAreNotTradable()
    {
        await using var rig = await RigWithTwoPilotsAsync();
        var view = await rig.Trades.InitiateAsync(Alice, Bob, TradeRig.Station, 30000142);
        var ship = await rig.CreateItemAsync(Alice, TradeRig.Station, TradeRig.Hangar, singleton: true, typeId: 587);
        var sde = new Eve.Sde.SdeReader(rig.Source);
        var list = Assert.Single(await sde.ReadAsync("typeLists", [992L]));
        var types = new ItemTypeCatalog(sde);
        var academy = await types.GetAsync(list.Doc.GetProperty("includedTypeIDs").EnumerateArray().Select(id => id.GetInt32()));
        var charge = academy.Values.First(type => type.CategoryId == 8);
        var stack = await rig.CreateItemAsync(Alice, ship, TradeRig.Cargo, quantity: 12, typeId: charge.TypeId);
        var error = await Assert.ThrowsAsync<TradeRefusedException>(() => rig.Trades.StageAsync(view.TradeId, Alice, ship, 0));
        Assert.Equal("ItemCannotBeTraded", error.ErrorName);
        Assert.Equal(charge.TypeId, Assert.Single(error.TypeIds));
        Assert.Equal(TradeRig.Station, (await rig.Items.GetAsync(ship))!.LocationId);
        Assert.Equal(ship, (await rig.Items.GetAsync(stack))!.LocationId);

        var staged = await rig.CreateItemAsync(Alice, TradeRig.Station, TradeRig.Hangar, singleton: true, typeId: 587);
        await rig.Trades.StageAsync(view.TradeId, Alice, staged, 0);
        await rig.CreateItemAsync(Alice, staged, TradeRig.Cargo, quantity: 12, typeId: charge.TypeId);
        var changed = await Assert.ThrowsAsync<TradeRefusedException>(() =>
            rig.Trades.OfferAsync(view.TradeId, Alice, [0m, 0m], new HashSet<long> { staged }));
        Assert.Equal(charge.TypeId, Assert.Single(changed.TypeIds));
        Assert.Equal(Alice, (await rig.Items.GetAsync(staged))!.OwnerId);
    }

    [PgFact]
    public async Task Stage_moves_a_whole_item_into_the_container_and_abort_returns_it_to_its_origin()
    {
        await using var rig = await RigWithTwoPilotsAsync();
        var view = await rig.Trades.InitiateAsync(Alice, Bob, TradeRig.Station, 30000142);
        var item = await rig.CreateItemAsync(Alice, TradeRig.Station, TradeRig.Hangar, quantity: 40);

        var change = await rig.Trades.StageAsync(view.TradeId, Alice, item, 0);

        Assert.Equal(view.TradeId, (await rig.Items.GetAsync(item))!.LocationId);
        Assert.Single(change.View.Items);
        Assert.Equal(item, change.Moves.Single().After.Id);
        Assert.Equal(TradeRig.Station, change.Moves.Single().PreviousLocationId);

        var aborted = await rig.Trades.AbortAsync(view.TradeId);
        Assert.NotNull(aborted);
        Assert.Equal("aborted", aborted!.View.Status);
        var back = (await rig.Items.GetAsync(item))!;
        Assert.Equal((TradeRig.Station, TradeRig.Hangar, Alice), (back.LocationId, back.Flag, back.OwnerId));
        Assert.Null(await rig.Trades.OpenViewForAsync(Alice));
    }

    [PgFact]
    public async Task A_password_protected_container_keeps_its_password_until_a_trade_changes_ownership()
    {
        await using var rig = await RigWithTwoPilotsAsync();
        var trade = await rig.Trades.InitiateAsync(Alice, Bob, TradeRig.Station, 30000142);
        var container = await rig.CreateItemAsync(Alice, TradeRig.Station, TradeRig.Hangar, singleton: true, typeId: 17363);
        var revision = Guid.NewGuid();
        await rig.Items.WithSecureContainerAsync(container, default, async (connection, transaction, _) =>
        {
            await rig.Items.SetSecureConfigurationAsync(connection, transaction, container, 1, default);
            await rig.Items.SetSecurePasswordAsync(connection, transaction, container, 1, new byte[48], revision, true, default);
            return true;
        });

        var refused = await Assert.ThrowsAsync<TradeRefusedException>(() => rig.Trades.StageAsync(trade.TradeId, Alice, container, 0));
        Assert.Equal("Secure container password required.", refused.Message);
        Assert.Equal(TradeRig.Station, (await rig.Items.GetAsync(container))!.LocationId);

        using (PgItemStore.AuthorizeSecureContainerItems([revision]))
            await rig.Trades.StageAsync(trade.TradeId, Alice, container, 0);
        Assert.False(await rig.Items.CanReadSecureContainerAsync(container, new HashSet<Guid>(), default));
        Assert.NotNull(await rig.Trades.AbortAsync(trade.TradeId));
        Assert.Equal(TradeRig.Station, (await rig.Items.GetAsync(container))!.LocationId);
        Assert.False(await rig.Items.CanReadSecureContainerAsync(container, new HashSet<Guid>(), default));

        var next = await rig.Trades.InitiateAsync(Alice, Bob, TradeRig.Station, 30000142);
        using (PgItemStore.AuthorizeSecureContainerItems([revision]))
            await rig.Trades.StageAsync(next.TradeId, Alice, container, 0);
        Assert.False(await rig.Items.CanReadSecureContainerAsync(container, new HashSet<Guid>(), default));
        Assert.Equal(TradeOfferOutcome.Pending, (await rig.Trades.OfferAsync(next.TradeId, Alice, [0m, 0m], new HashSet<long> { container })).Outcome);
        Assert.Equal(TradeOfferOutcome.Completed, (await rig.Trades.OfferAsync(next.TradeId, Bob, [0m, 0m], new HashSet<long> { container })).Outcome);
        Assert.Equal(Bob, (await rig.Items.GetAsync(container))!.OwnerId);
        Assert.True(await rig.Items.CanReadSecureContainerAsync(container, new HashSet<Guid>(), default));
    }

    [PgFact]
    public async Task Stage_splits_a_partial_stack_and_abort_merges_it_back_into_the_source()
    {
        await using var rig = await RigWithTwoPilotsAsync();
        var view = await rig.Trades.InitiateAsync(Alice, Bob, TradeRig.Station, 30000142);
        var source = await rig.CreateItemAsync(Alice, TradeRig.Station, TradeRig.Hangar, quantity: 10);

        var change = await rig.Trades.StageAsync(view.TradeId, Alice, source, 3);
        var staged = change.View.Items.Single();
        Assert.NotEqual(source, staged.Id);
        Assert.Equal(3, staged.Quantity);
        Assert.Equal(7, (await rig.Items.GetAsync(source))!.Quantity);

        await rig.Trades.AbortAsync(view.TradeId);
        var restored = (await rig.Items.GetAsync(source))!;
        Assert.Equal((10, TradeRig.Station, TradeRig.Hangar), (restored.Quantity, restored.LocationId, restored.Flag));
        Assert.Null(await rig.Items.GetAsync(staged.Id));
    }

    [PgFact]
    public async Task Stage_refuses_items_outside_the_accessible_source_chain_or_not_owned_by_the_offering_pilot()
    {
        await using var rig = await RigWithTwoPilotsAsync();
        var view = await rig.Trades.InitiateAsync(Alice, Bob, TradeRig.Station, 30000142);
        var foreignContainer = await rig.CreateItemAsync(Bob, TradeRig.Station, TradeRig.Hangar, singleton: true, typeId: 3293);
        var inaccessible = await rig.CreateItemAsync(Alice, foreignContainer, TradeRig.Cargo);
        var bobs = await rig.CreateItemAsync(Bob, TradeRig.Station, TradeRig.Hangar);

        var outsideSource = await Assert.ThrowsAsync<TradeRefusedException>(() => rig.Trades.StageAsync(view.TradeId, Alice, inaccessible, 0));
        var notOwned = await Assert.ThrowsAsync<TradeRefusedException>(() => rig.Trades.StageAsync(view.TradeId, Alice, bobs, 0));

        Assert.Equal("That item is not available to trade from your current docked inventory.", outsideSource.Message);
        Assert.Equal("That item is not available to trade.", notOwned.Message);
        Assert.Equal((Alice, foreignContainer), ((await rig.Items.GetAsync(inaccessible))!.OwnerId, (await rig.Items.GetAsync(inaccessible))!.LocationId));
        Assert.Equal(Bob, (await rig.Items.GetAsync(bobs))!.OwnerId);
        Assert.Empty((await rig.Trades.ViewAsync(view.TradeId))!.Items);
    }
    [PgFact]
    public async Task Money_cannot_exceed_the_wallet_and_any_change_clears_both_acceptances()
    {
        await using var rig = await RigWithTwoPilotsAsync(aliceIsk: 500m);
        var view = await rig.Trades.InitiateAsync(Alice, Bob, TradeRig.Station, 30000142);

        var over = await Assert.ThrowsAsync<TradeRefusedException>(() => rig.Trades.SetMoneyAsync(view.TradeId, Alice, 501m));
        Assert.Equal("You do not have enough ISK to offer that amount.", over.Message);

        await rig.Trades.SetMoneyAsync(view.TradeId, Alice, 200m);
        var accepted = await rig.Trades.OfferAsync(view.TradeId, Alice, [200m, 0m], new HashSet<long>());
        Assert.Equal(TradeOfferOutcome.Pending, accepted.Outcome);
        Assert.True(accepted.Change.View.InitiatorAccepted);

        var changed = await rig.Trades.SetMoneyAsync(view.TradeId, Alice, 300m);
        Assert.False(changed.View.InitiatorAccepted);
        Assert.Equal(300m, changed.View.InitiatorIsk);
    }

    [PgFact]
    public async Task Completion_moves_items_and_isk_in_one_transaction_when_both_accept_the_same_manifest()
    {
        await using var rig = await RigWithTwoPilotsAsync(aliceIsk: 1000m, bobIsk: 200m);
        var view = await rig.Trades.InitiateAsync(Alice, Bob, TradeRig.Station, 30000142);
        var aliceItem = await rig.CreateItemAsync(Alice, TradeRig.Station, TradeRig.Hangar, quantity: 5);
        var bobItem = await rig.CreateItemAsync(Bob, TradeRig.Station, TradeRig.Hangar, quantity: 2);
        await rig.Trades.StageAsync(view.TradeId, Alice, aliceItem, 0);
        await rig.Trades.StageAsync(view.TradeId, Bob, bobItem, 0);
        await rig.Trades.SetMoneyAsync(view.TradeId, Alice, 300m);
        await rig.Trades.SetMoneyAsync(view.TradeId, Bob, 50m);
        var manifest = (await rig.Trades.ViewAsync(view.TradeId))!;
        var items = manifest.Items.Select(i => i.Id).ToHashSet();

        var first = await rig.Trades.OfferAsync(view.TradeId, Alice, [300m, 50m], items);
        Assert.Equal(TradeOfferOutcome.Pending, first.Outcome);
        Assert.Equal(1000m, await rig.IskAsync(Alice));

        var done = await rig.Trades.OfferAsync(view.TradeId, Bob, [300m, 50m], items);
        Assert.Equal(TradeOfferOutcome.Completed, done.Outcome);
        Assert.Equal("completed", done.Change.View.Status);
        Assert.Equal(2, done.Change.Moves.Count);

        Assert.Equal(Bob, (await rig.Items.GetAsync(aliceItem))!.OwnerId);
        Assert.Equal(Alice, (await rig.Items.GetAsync(bobItem))!.OwnerId);
        Assert.Equal(TradeRig.Station, (await rig.Items.GetAsync(aliceItem))!.LocationId);
        Assert.Equal(750m, await rig.IskAsync(Alice));
        Assert.Equal(450m, await rig.IskAsync(Bob));  // 200 + 300 received - 50 paid
        Assert.Null(await rig.Trades.OpenViewForAsync(Alice));
        Assert.NotNull(await rig.Trades.InitiateAsync(Alice, Bob, TradeRig.Station, 30000142));
    }

    [PgFact]
    public async Task Goods_that_shrink_after_the_other_pilot_accepted_do_not_complete_the_trade()
    {
        await using var rig = await RigWithTwoPilotsAsync(aliceIsk: 1000m, bobIsk: 200m);
        var view = await rig.Trades.InitiateAsync(Alice, Bob, TradeRig.Station, 30000142);
        var box = await rig.CreateItemAsync(Alice, TradeRig.Station, TradeRig.Hangar, singleton: true);
        var goods = await rig.CreateItemAsync(Alice, box, TradeRig.Hangar, quantity: 100);
        var stack = await rig.CreateItemAsync(Alice, TradeRig.Station, TradeRig.Hangar, quantity: 100);
        await rig.Trades.StageAsync(view.TradeId, Alice, box, 0);
        await rig.Trades.StageAsync(view.TradeId, Alice, stack, 0);
        await rig.Trades.SetMoneyAsync(view.TradeId, Bob, 100m);
        var items = (await rig.Trades.ViewAsync(view.TradeId))!.Items.Select(i => i.Id).ToHashSet();
        Assert.Equal(TradeOfferOutcome.Pending, (await rig.Trades.OfferAsync(view.TradeId, Bob, [0m, 100m], items)).Outcome);

        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Items.SetQuantityAsync(connection, transaction, stack, 1));
            await rig.Items.SetQuantityAsync(connection, transaction, goods, 1);
            await transaction.CommitAsync();
        }
        var refused = await rig.Trades.OfferAsync(view.TradeId, Alice, [0m, 100m], items);

        Assert.Equal(TradeOfferOutcome.Mismatch, refused.Outcome);
        Assert.False(refused.Change.View.TargetAccepted);
        Assert.Equal(200m, await rig.IskAsync(Bob));
        // both accept what is there now
        Assert.Equal(TradeOfferOutcome.Pending, (await rig.Trades.OfferAsync(view.TradeId, Bob, [0m, 100m], items)).Outcome);
        Assert.Equal(TradeOfferOutcome.Completed, (await rig.Trades.OfferAsync(view.TradeId, Alice, [0m, 100m], items)).Outcome);
    }

    [PgFact]
    public async Task Completion_records_each_pilots_counterparty_in_both_wallet_journal_entries()
    {
        await using var rig = await RigWithTwoPilotsAsync();

        foreach (var (payer, payee) in new[] { (Alice, Bob), (Bob, Alice) })
        {
            var view = await rig.Trades.InitiateAsync(Alice, Bob, TradeRig.Station, 30000142);
            var initiatorIsk = payer == Alice ? 100m : 0m;
            var targetIsk = payer == Bob ? 100m : 0m;
            var offer = new[] { initiatorIsk, targetIsk };
            await rig.Trades.SetMoneyAsync(view.TradeId, payer, 100m);
            await rig.Trades.OfferAsync(view.TradeId, Alice, offer, new HashSet<long>());
            var result = await rig.Trades.OfferAsync(view.TradeId, Bob, offer, new HashSet<long>());

            Assert.Equal(TradeOfferOutcome.Completed, result.Outcome);

            var operationKey = $"trade:{view.TradeId}:isk:0";
            var payerEntry = Assert.Single(await rig.Transactions.JournalAsync(payer), entry => entry.OperationKey == operationKey);
            var payeeEntry = Assert.Single(await rig.Transactions.JournalAsync(payee), entry => entry.OperationKey == operationKey);

            Assert.Equal(-100m, payerEntry.Amount);
            Assert.Equal(100m, payeeEntry.Amount);
            Assert.Equal($"Trade with {payee}", payerEntry.Reason);
            Assert.Equal($"Trade with {payer}", payeeEntry.Reason);
        }
    }

    [PgFact]
    public async Task Completion_announces_final_balances_without_another_connection_and_survives_an_observer_failure()
    {
        await using var rig = await RigWithTwoPilotsAsync(aliceIsk: 1000m, bobIsk: 200m, maxPoolSize: 1);
        var view = await rig.Trades.InitiateAsync(Alice, Bob, TradeRig.Station, 30000142);
        await rig.Trades.SetMoneyAsync(view.TradeId, Alice, 300m);
        await rig.Trades.SetMoneyAsync(view.TradeId, Bob, 50m);
        var balanceNotices = new List<WalletBalanceChange>();
        rig.Transactions.BalanceCommitted += change =>
        {
            balanceNotices.Add(change);
            if (change.OwnerId == Alice)
                throw new InvalidOperationException("Wallet notification failed.");
        };
        var emptyManifest = new HashSet<long>();
        var first = await rig.Trades.OfferAsync(view.TradeId, Alice, [300m, 50m], emptyManifest);
        Assert.Equal(TradeOfferOutcome.Pending, first.Outcome);
        Assert.Empty(balanceNotices);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var done = await rig.Trades.OfferAsync(view.TradeId, Bob, [300m, 50m], emptyManifest, deadline.Token);
        Assert.Equal(TradeOfferOutcome.Completed, done.Outcome);
        Assert.Equal([new WalletBalanceChange(Alice, 1000, 750m), new WalletBalanceChange(Bob, 1000, 450m)], balanceNotices);
        Assert.Null(await rig.Trades.AbortAsync(view.TradeId));
        Assert.Equal(750m, await rig.IskAsync(Alice));
        Assert.Equal(450m, await rig.IskAsync(Bob));
    }

    [PgFact]
    public async Task A_manifest_that_is_not_the_trade_clears_the_acceptances_and_moves_nothing()
    {
        await using var rig = await RigWithTwoPilotsAsync();
        var view = await rig.Trades.InitiateAsync(Alice, Bob, TradeRig.Station, 30000142);
        var item = await rig.CreateItemAsync(Alice, TradeRig.Station, TradeRig.Hangar);
        await rig.Trades.StageAsync(view.TradeId, Alice, item, 0);
        var items = (await rig.Trades.ViewAsync(view.TradeId))!.Items.Select(i => i.Id).ToHashSet();

        await rig.Trades.OfferAsync(view.TradeId, Alice, [0m, 0m], items);
        var mismatch = await rig.Trades.OfferAsync(view.TradeId, Bob, [0m, 0m], new HashSet<long> { 1 });

        Assert.Equal(TradeOfferOutcome.Mismatch, mismatch.Outcome);
        Assert.False(mismatch.Change.View.InitiatorAccepted);
        Assert.False(mismatch.Change.View.TargetAccepted);
        Assert.Equal(item, (await rig.Items.GetAsync(item))!.Id);
        Assert.Equal(view.TradeId, (await rig.Items.GetAsync(item))!.LocationId);
        Assert.True((await rig.Trades.ViewAsync(view.TradeId))!.IsOpen);
    }

    [PgFact]
    public async Task A_pilot_who_spent_the_money_refuses_the_completion_and_the_trade_stays_open()
    {
        await using var rig = await RigWithTwoPilotsAsync(aliceIsk: 400m);
        var view = await rig.Trades.InitiateAsync(Alice, Bob, TradeRig.Station, 30000142);
        var item = await rig.CreateItemAsync(Bob, TradeRig.Station, TradeRig.Hangar);
        await rig.Trades.StageAsync(view.TradeId, Bob, item, 0);
        await rig.Trades.SetMoneyAsync(view.TradeId, Alice, 400m);
        var items = (await rig.Trades.ViewAsync(view.TradeId))!.Items.Select(i => i.Id).ToHashSet();
        await rig.Trades.OfferAsync(view.TradeId, Alice, [400m, 0m], items);

        // Alice spends the money elsewhere after offering it
        await rig.OpenWalletAsync(9199, 0m);
        await rig.Transactions.TransferAndCommitAsync(new WalletAccount(Alice, 1000), new WalletAccount(9199, 1000), 400m, 1, "spent", rig.Tick(), "spend:1", "test");

        var refused = await rig.Trades.OfferAsync(view.TradeId, Bob, [400m, 0m], items);
        Assert.Equal(TradeOfferOutcome.InsufficientFunds, refused.Outcome);
        Assert.Equal("One pilot no longer has enough ISK to complete the trade.", refused.Reason);
        Assert.True(refused.Change.View.IsOpen);
        Assert.Equal(Bob, (await rig.Items.GetAsync(item))!.OwnerId);
        Assert.Equal(view.TradeId, (await rig.Items.GetAsync(item))!.LocationId);
        Assert.Equal(1000m, await rig.IskAsync(Bob));  // nothing moved
    }

    [PgFact]
    public async Task A_trade_is_refused_when_the_receiving_wallet_cannot_hold_the_isk()
    {
        await using var rig = await RigWithTwoPilotsAsync(aliceIsk: 400m, bobIsk: WalletLimits.MaximumIsk - 100m);
        var view = await rig.Trades.InitiateAsync(Alice, Bob, TradeRig.Station, 30000142);
        await rig.Trades.SetMoneyAsync(view.TradeId, Alice, 400m);
        var items = (await rig.Trades.ViewAsync(view.TradeId))!.Items.Select(item => item.Id).ToHashSet();
        var aliceBalance = await rig.IskAsync(Alice);
        var bobBalance = await rig.IskAsync(Bob);
        await rig.Trades.OfferAsync(view.TradeId, Alice, [400m, 0m], items);

        var refused = await rig.Trades.OfferAsync(view.TradeId, Bob, [400m, 0m], items);

        Assert.Equal(TradeOfferOutcome.Refused, refused.Outcome);
        Assert.Equal("The receiving pilot's wallet cannot hold that much ISK to complete the trade.", refused.Reason);
        Assert.True(refused.Change.View.IsOpen);
        Assert.False(refused.Change.View.InitiatorAccepted);
        Assert.False(refused.Change.View.TargetAccepted);
        Assert.Equal(aliceBalance, await rig.IskAsync(Alice));
        Assert.Equal(bobBalance, await rig.IskAsync(Bob));
    }

    [PgFact]
    public async Task Equal_isk_offers_complete_when_the_final_balances_are_at_the_wallet_cap()
    {
        const decimal amount = 100m;
        await using var rig = await RigWithTwoPilotsAsync(
            aliceIsk: WalletLimits.MaximumIsk - amount, bobIsk: WalletLimits.MaximumIsk);
        var view = await rig.Trades.InitiateAsync(Alice, Bob, TradeRig.Station, 30000142);
        var item = await rig.CreateItemAsync(Alice, TradeRig.Station, TradeRig.Hangar);
        await rig.Trades.StageAsync(view.TradeId, Alice, item, 0);
        await rig.Trades.SetMoneyAsync(view.TradeId, Alice, amount);
        await rig.Trades.SetMoneyAsync(view.TradeId, Bob, amount);
        var items = (await rig.Trades.ViewAsync(view.TradeId))!.Items.Select(staged => staged.Id).ToHashSet();
        var manifest = new[] { amount, amount };

        await rig.Trades.OfferAsync(view.TradeId, Alice, manifest, items);
        var result = await rig.Trades.OfferAsync(view.TradeId, Bob, manifest, items);

        Assert.Equal(TradeOfferOutcome.Completed, result.Outcome);
        Assert.Equal(WalletLimits.MaximumIsk - amount, await rig.IskAsync(Alice));
        Assert.Equal(WalletLimits.MaximumIsk, await rig.IskAsync(Bob));
        Assert.Equal((Bob, TradeRig.Station, TradeRig.Hangar),
            ((await rig.Items.GetAsync(item))!.OwnerId, (await rig.Items.GetAsync(item))!.LocationId, (await rig.Items.GetAsync(item))!.Flag));

        var initiatorOffer = $"trade:{view.TradeId}:isk:0";
        var targetOffer = $"trade:{view.TradeId}:isk:1";
        var aliceEntries = await rig.Transactions.JournalAsync(Alice);
        var bobEntries = await rig.Transactions.JournalAsync(Bob);
        Assert.Equal(-amount, Assert.Single(aliceEntries, entry => entry.OperationKey == initiatorOffer).Amount);
        Assert.Equal(amount, Assert.Single(bobEntries, entry => entry.OperationKey == initiatorOffer).Amount);
        Assert.Equal(-amount, Assert.Single(bobEntries, entry => entry.OperationKey == targetOffer).Amount);
        Assert.Equal(amount, Assert.Single(aliceEntries, entry => entry.OperationKey == targetOffer).Amount);
        Assert.Equal($"Trade with {Bob}", Assert.Single(aliceEntries, entry => entry.OperationKey == initiatorOffer).Reason);
        Assert.Equal($"Trade with {Alice}", Assert.Single(bobEntries, entry => entry.OperationKey == initiatorOffer).Reason);
        Assert.Equal($"Trade with {Alice}", Assert.Single(bobEntries, entry => entry.OperationKey == targetOffer).Reason);
        Assert.Equal($"Trade with {Bob}", Assert.Single(aliceEntries, entry => entry.OperationKey == targetOffer).Reason);
    }

    [PgFact]
    public async Task Recovery_after_a_restart_ends_open_trades_and_returns_their_items()
    {
        await using var rig = await RigWithTwoPilotsAsync();
        var view = await rig.Trades.InitiateAsync(Alice, Bob, TradeRig.Station, 30000142);
        var item = await rig.CreateItemAsync(Alice, TradeRig.Station, TradeRig.Hangar, quantity: 9);
        await rig.Trades.StageAsync(view.TradeId, Alice, item, 4);

        // a restarted host has no memory of the trade: the store alone decides what is ended
        var recovered = await rig.Trades.RecoverOpenAsync();

        Assert.Single(recovered);
        Assert.Equal("aborted", (await rig.Trades.ViewAsync(view.TradeId))!.Status);
        Assert.Equal((9, TradeRig.Station, TradeRig.Hangar), ((await rig.Items.GetAsync(item))!.Quantity, (await rig.Items.GetAsync(item))!.LocationId, (await rig.Items.GetAsync(item))!.Flag));
        Assert.Null(await rig.Trades.OpenViewForAsync(Bob));
    }
    [PgFact]
    public async Task MultiAdd_stages_every_stack_in_a_selection_of_257_items()
    {
        await using var rig = await RigWithTwoPilotsAsync();
        var view = await rig.Trades.InitiateAsync(Alice, Bob, TradeRig.Station, 30000142);
        var selected = new List<long>();
        for (var i = 0; i < 257; i++)
            selected.Add(await rig.CreateItemAsync(Alice, TradeRig.Station, TradeRig.Hangar));

        await rig.Trades.StageManyAsync(view.TradeId, Alice, selected, TradeRig.Station, 0);

        var persisted = (await rig.Trades.ViewAsync(view.TradeId))!.Items;
        Assert.Equal(selected.Order(), persisted.Select(item => item.Id).Order());
        Assert.All(persisted, item => Assert.Equal(view.TradeId, item.LocationId));
    }

    [PgFact]
    public async Task MultiAdd_validates_the_whole_batch_before_moving_any_item()
    {
        await using var rig = await RigWithTwoPilotsAsync();
        var view = await rig.Trades.InitiateAsync(Alice, Bob, TradeRig.Station, 30000142);
        var valid = await rig.CreateItemAsync(Alice, TradeRig.Station, TradeRig.Hangar);
        var foreign = await rig.CreateItemAsync(Bob, TradeRig.Station, TradeRig.Hangar);

        var refused = await Assert.ThrowsAsync<TradeRefusedException>(() =>
            rig.Trades.StageManyAsync(view.TradeId, Alice, [valid, foreign], TradeRig.Station, 0));

        Assert.Equal("That item is not available to trade.", refused.Message);
        Assert.Equal(TradeRig.Station, (await rig.Items.GetAsync(valid))!.LocationId);
        Assert.Equal(Bob, (await rig.Items.GetAsync(foreign))!.OwnerId);
        Assert.Empty((await rig.Trades.ViewAsync(view.TradeId))!.Items);
    }

    [PgFact]
    public async Task An_accessible_nested_source_can_be_staged_and_returned_to_its_container()
    {
        await using var rig = await RigWithTwoPilotsAsync();
        var view = await rig.Trades.InitiateAsync(Alice, Bob, TradeRig.Station, 30000142);
        var container = await rig.CreateItemAsync(Alice, TradeRig.Station, TradeRig.Hangar, singleton: true, typeId: 3293);
        var child = await rig.CreateItemAsync(Alice, container, TradeRig.Hangar);

        var staged = await rig.Trades.StageAsync(view.TradeId, Alice, child, 0, container, 0);
        Assert.Equal(view.TradeId, (await rig.Items.GetAsync(child))!.LocationId);
        Assert.Equal(Alice, (await rig.Items.GetAsync(container))!.OwnerId);

        await rig.Trades.AbortAsync(view.TradeId);

        Assert.Equal((Alice, container), ((await rig.Items.GetAsync(child))!.OwnerId, (await rig.Items.GetAsync(child))!.LocationId));
        Assert.Contains(staged.Moves, move => move.After.Id == child);
    }

    [PgFact]
    public async Task Abort_and_recovery_return_goods_to_the_hangar_if_the_original_container_was_trashed()
    {
        await using var rig = await RigWithTwoPilotsAsync();
        foreach (var recover in new[] { false, true })
        {
            var view = await rig.Trades.InitiateAsync(Alice, Bob, TradeRig.Station, 30000142);
            var container = await rig.CreateItemAsync(Alice, TradeRig.Station, TradeRig.Hangar, singleton: true, typeId: 3293);
            var child = await rig.CreateItemAsync(Alice, container, flag: 0, quantity: 9);
            await rig.Trades.StageAsync(view.TradeId, Alice, child, 0, container, 0);

            Assert.Empty(await rig.Items.InContainerAsync(container));
            await using (var connection = await rig.Source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await rig.Items.DeleteAsync(connection, transaction, container);
                await transaction.CommitAsync();
            }

            var change = recover
                ? Assert.Single(await rig.Trades.RecoverOpenAsync())
                : Assert.IsType<TradeChange>(await rig.Trades.AbortAsync(view.TradeId));
            var returned = Assert.Single(await rig.Items.InContainerAsync(TradeRig.Station), item => item.Id == child);
            Assert.Equal((Alice, TradeRig.Hangar, 9L), (returned.OwnerId, returned.Flag, returned.Quantity));
            Assert.Contains(change.Moves, move => move.After.Id == child && move.PreviousLocationId == view.TradeId);
            Assert.Equal("aborted", (await rig.Trades.ViewAsync(view.TradeId))!.Status);
        }
    }

    [PgFact]
    public async Task Concurrent_acceptance_completes_once_and_moves_the_item_once()
    {
        await using var rig = await RigWithTwoPilotsAsync();
        var view = await rig.Trades.InitiateAsync(Alice, Bob, TradeRig.Station, 30000142);
        var item = await rig.CreateItemAsync(Alice, TradeRig.Station, TradeRig.Hangar);
        await rig.Trades.StageAsync(view.TradeId, Alice, item, 0, TradeRig.Station, 0);
        var manifest = (await rig.Trades.ViewAsync(view.TradeId))!.Items.Select(staged => staged.Id).ToHashSet();

        var results = await Task.WhenAll(
            rig.Trades.OfferAsync(view.TradeId, Alice, [0m, 0m], manifest),
            rig.Trades.OfferAsync(view.TradeId, Bob, [0m, 0m], manifest));

        Assert.Single(results, result => result.Outcome == TradeOfferOutcome.Completed);
        Assert.Single(results, result => result.Outcome == TradeOfferOutcome.Pending);
        Assert.Equal(Bob, (await rig.Items.GetAsync(item))!.OwnerId);
        Assert.Equal("completed", (await rig.Trades.ViewAsync(view.TradeId))!.Status);
    }

}
