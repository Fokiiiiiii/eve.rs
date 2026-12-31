using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Wallet;
using Npgsql;

namespace Eve.Services.Wallet.Tests;

/// <summary>
/// LPStoreMgr: the offers of a corporation's store as the client reads them, and the take of an offer (the character's, and a
/// corporation's with the Director rule) settled in one PostgreSQL transaction (LpStorePurchases). A refusal names its reason and
/// changes nothing.
/// </summary>
public class LpStoreMgrServiceTests
{
    private const long Corporation = 1000125;
    private const long PayerCorporation = 98000001;
    private const long Character = 140000031;
    private const long Station = 60000001;
    private const int Reward = 1234;
    private const int Required = 34;
    private const long Offer = 20001;
    private const double PochvenMinimumStanding = -0.01;

    private static readonly ItemType RewardType = new(Reward, 1, 4);
    private static readonly ItemType RequiredType = new(Required, 2, 16);

    [Fact]
    public async Task The_listing_reports_temporary_unavailability_and_can_be_retried()
    {
        var attempts = 0;
        var service = new LpStoreMgrService(null!, null!, (_, _, _) => ValueTask.FromResult(false),
            (_, _, _) => ValueTask.FromResult(true), readOffers: ReadOffers);
        Task<IReadOnlyList<LpStoreOffer>> ReadOffers(long _, CancellationToken cancellationToken) =>
            ++attempts == 1
                ? Task.FromException<IReadOnlyList<LpStoreOffer>>(new LpStoreCatalogUnavailableException())
                : Task.FromResult<IReadOnlyList<LpStoreOffer>>([]);
        var call = Call("GetAvailableOffersFromCorp", new ClientSession(new Sink()) { CharacterId = Character }, new PyInt(Corporation));

        await Assert.ThrowsAsync<LpStoreCatalogUnavailableException>(() => service.CallAsync(call).AsTask());
        Assert.Empty(Assert.IsType<PyList>(await service.CallAsync(call)).Items);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task The_heraldry_store_only_accepts_purchases_from_the_character_wallet()
    {
        const long heraldry = 1_000_419;
        var sink = new Sink();
        var session = new ClientSession(sink) { CharacterId = Character };
        session.Set("corpid", new PyInt(PayerCorporation));
        session.Set("stationid", new PyInt(Station));
        var payers = new List<long>();
        var service = new LpStoreMgrService(null!, null!, (_, _, _) => ValueTask.FromResult(true),
            (_, _, _) => ValueTask.FromResult(true), takePurchase: (request, _) =>
            {
                payers.Add(request.PayerCorporationId);
                return Task.FromResult(new LpStorePurchaseReceipt("purchase", 1, 0, []));
            });

        var refusal = await Assert.ThrowsAsync<MachoWrappedException>(() => service.CallAsync(Call(
            "TakeOfferForCorporation", session, new PyInt(heraldry), new PyInt(Offer), new PyInt(1))).AsTask());
        Assert.Equal("CustomNotify", refusal.Error.UserErrorMessage);
        var payload = Assert.IsType<PyObjectEx>(refusal.Error.Payload);
        var args = Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(payload.Header).Items[1]);
        var argument = Assert.Single(Assert.IsType<PyDict>(args.Items[1]).Entries);
        Assert.Equal("notify", Assert.IsType<PyStr>(argument.Key).Value);
        Assert.Equal("That LP store is not available.", Assert.IsType<PyStr>(argument.Value).Value);
        Assert.Empty(payers);
        Assert.Empty(sink.Packets);

        Assert.Equal(PyBool.True, await service.CallAsync(Call(
            "TakeOfferForCharacter", session, new PyInt(heraldry), new PyInt(Offer), new PyInt(1))));
        Assert.Equal(0L, Assert.Single(payers));
    }

    [LpPgFact]
    public async Task The_offers_are_answered_as_the_reference_rows()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.Store.ReplaceAsync(Corporation, [new LpStoreOffer(Corporation, Offer, Reward, 1, 5000, 100000, 0,
            [new LpStoreRequirement(Required, 10)])], DateTimeOffset.UtcNow);
        var service = rig.Service((_, _, _) => ValueTask.FromResult(false));

        var rows = await service.CallAsync(Call("GetAvailableOffersFromCorp", rig.Pilot(new Sink()), new PyInt(Corporation)));

        var offer = Assert.IsType<PyObject>(Assert.Single(Assert.IsType<PyList>(rows).Items));
        var fields = Assert.IsType<PyDict>(offer.Args).Entries.ToDictionary(entry => ((PyStr)entry.Key).Value, entry => entry.Value);
        Assert.Equal((long)Reward, ((PyInt)fields["typeID"]).Value);
        Assert.Equal(Offer, ((PyInt)fields["offerID"]).Value);
        Assert.Equal(5000L, ((PyInt)fields["lpCost"]).Value);
        Assert.Equal(100000L, ((PyInt)fields["iskCost"]).Value);
        Assert.Equal(Corporation, ((PyInt)fields["corpID"]).Value);
        Assert.IsType<PyNone>(fields["requiredStandings"]);
        var required = Assert.IsType<PyTuple>(Assert.Single(Assert.IsType<PyList>(fields["reqItems"]).Items));
        Assert.Equal((Required, 10L), (((PyInt)required.Items[0]).Value, ((PyInt)required.Items[1]).Value));
    }

    [LpPgFact]
    public async Task A_character_take_debits_lp_isk_and_items_grants_the_item_and_announces_it()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.SeedOffer(lpCost: 5000, iskCost: 100000, required: 10);
        await rig.Loyalty.ApplyAndCommitAsync(new LoyaltyHolder(LoyaltyHolderKind.Character, Character), Corporation, 12000, "seed", "seed:lp");
        await rig.SeedIsk(Character, 1000000m);
        await rig.SeedItem(Character, Required, 25);
        var sink = new Sink();
        var service = rig.Service((_, _, _) => ValueTask.FromResult(false));

        var result = await service.CallAsync(Call("TakeOfferForCharacter", rig.Pilot(sink), new PyInt(Corporation), new PyInt(Offer), new PyInt(2)));

        Assert.True(Assert.IsType<PyBool>(result).Value);
        Assert.Equal(12000L - 2 * 5000L, await rig.LpBalance(new LoyaltyHolder(LoyaltyHolderKind.Character, Character), Corporation));
        Assert.Equal(1000000m - 2 * 100000m, await rig.Isk(Character, 1000));
        Assert.Equal((26, -200000m), await rig.LastIskJournal(Character));
        var required = Assert.Single(await rig.ItemsAt(Character, Required));
        Assert.Equal(5L, required.Quantity);
        var granted = Assert.Single(await rig.ItemsAt(Character, Reward));
        Assert.Equal((Station, ItemFlags.Hangar, 2L), (granted.LocationId, granted.Flag, granted.Quantity));
        Assert.Equal(2, sink.Packets.Count);
        Assert.Equal(1, await rig.PurchaseRows(Character));
    }

    [LpPgFact]
    public async Task Stack_offers_support_more_than_a_million_purchases_within_the_inventory_quantity_range()
    {
        const int count = 1_000_001;
        await using var rig = await Rig.CreateAsync();
        await rig.SeedOffer(lpCost: 0, iskCost: 0, required: 1);
        await rig.SeedItem(Character, Required, count);
        var service = rig.Service((_, _, _) => ValueTask.FromResult(false));
        var sink = new Sink();
        var session = rig.Pilot(sink);

        Assert.Equal(PyBool.True, await service.CallAsync(Call("TakeOfferForCharacter", session,
            new PyInt(Corporation), new PyInt(Offer), new PyInt(count))));
        Assert.Empty(await rig.ItemsAt(Character, Required));
        Assert.Equal(count, Assert.Single(await rig.ItemsAt(Character, Reward)).Quantity);
        Assert.Equal(2, sink.Packets.Count);

        await rig.Store.ReplaceAsync(Corporation,
            [new LpStoreOffer(Corporation, Offer, Reward, int.MaxValue, 0, 0, 0, [])], DateTimeOffset.UtcNow);
        var refusal = await Assert.ThrowsAsync<MachoWrappedException>(() => service.CallAsync(Call("TakeOfferForCharacter", session,
            new PyInt(Corporation), new PyInt(Offer), new PyInt(2))).AsTask());
        Assert.Equal("CustomNotify", refusal.Error.UserErrorMessage);
        Assert.Equal(count, Assert.Single(await rig.ItemsAt(Character, Reward)).Quantity);
        Assert.Equal(1, await rig.PurchaseRows(Character));
        Assert.Equal(2, sink.Packets.Count);
    }

    [LpPgFact]
    public async Task A_take_without_enough_loyalty_points_is_refused_and_changes_nothing()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.SeedOffer(lpCost: 5000, iskCost: 100000, required: 10);
        await rig.Loyalty.ApplyAndCommitAsync(new LoyaltyHolder(LoyaltyHolderKind.Character, Character), Corporation, 4000, "seed", "seed:lp");
        await rig.SeedIsk(Character, 1000000m);
        await rig.SeedItem(Character, Required, 25);
        var service = rig.Service((_, _, _) => ValueTask.FromResult(false));

        var refused = await Assert.ThrowsAnyAsync<Exception>(() => service.CallAsync(Call("TakeOfferForCharacter", rig.Pilot(new Sink()),
            new PyInt(Corporation), new PyInt(Offer), new PyInt(1))).AsTask());

        Assert.IsType<MachoWrappedException>(refused);
        Assert.Equal(4000L, await rig.LpBalance(new LoyaltyHolder(LoyaltyHolderKind.Character, Character), Corporation));
        Assert.Equal(1000000m, await rig.Isk(Character, 1000));
        Assert.Equal(25L, Assert.Single(await rig.ItemsAt(Character, Required)).Quantity);
        Assert.Empty(await rig.ItemsAt(Character, Reward));
        Assert.Equal(0, await rig.PurchaseRows(Character));
    }

    [LpPgFact]
    public async Task A_corporation_take_needs_a_director_and_then_pays_from_the_corporation_wallets()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.SeedOffer(lpCost: 5000, iskCost: 100000, required: 10);
        await rig.Loyalty.ApplyAndCommitAsync(new LoyaltyHolder(LoyaltyHolderKind.Corporation, PayerCorporation), Corporation, 6000, "seed", "seed:corp-lp");
        await rig.SeedIsk(PayerCorporation, 500000m, accountKey: 1001);
        await rig.SeedItem(Character, Required, 10);
        var session = rig.Pilot(new Sink(), PayerCorporation);
        session.Set("corpAccountKey", new PyInt(1001));
        var memberSink = new Sink();
        var member = rig.Pilot(memberSink, PayerCorporation);
        member.CharacterId = Character + 1;
        var outsiderSink = new Sink();
        var outsider = rig.Pilot(outsiderSink);
        outsider.CharacterId = Character + 2;
        var sessions = new CharacterSessions();
        sessions.Enter(Character, session);
        sessions.Enter(Character + 1, member);
        sessions.Enter(Character + 2, outsider);
        using var announcer = new LoyaltyPointAnnouncer(rig.Loyalty, sessions);
        var corpHolder = new LoyaltyHolder(LoyaltyHolderKind.Corporation, PayerCorporation);

        await Assert.ThrowsAnyAsync<Exception>(() => rig.Service((_, _, _) => ValueTask.FromResult(false))
            .CallAsync(Call("TakeOfferForCorporation", session, new PyInt(Corporation), new PyInt(Offer), new PyInt(1))).AsTask());
        Assert.Equal(6000L, await rig.LpBalance(corpHolder, Corporation));
        Assert.Empty(memberSink.Packets);
        Assert.Empty(outsiderSink.Packets);

        var result = await rig.Service((_, _, _) => ValueTask.FromResult(true))
            .CallAsync(Call("TakeOfferForCorporation", session, new PyInt(Corporation), new PyInt(Offer), new PyInt(1)));

        Assert.True(Assert.IsType<PyBool>(result).Value);
        Assert.Equal(1000L, await rig.LpBalance(corpHolder, Corporation));
        Assert.Equal(400000m, await rig.Isk(PayerCorporation, 1001));
        Assert.Equal((26, -100000m), await rig.LastIskJournal(PayerCorporation, 1001));
        Assert.Single(await rig.ItemsAt(Character, Reward));
        var notice = Assert.IsType<MachoPacket>(MachoPacket.Decode(Assert.Single(memberSink.Packets)));
        Assert.Equal("OnCorpLPChange", notice.Dest.BroadcastId);
        Assert.Empty(outsiderSink.Packets);
    }

    [LpPgFact]
    public async Task A_corporation_purchase_rechecks_a_replaced_offer_before_debiting_any_requirement()
    {
        await using var rig = await Rig.CreateAsync();
        var holder = new LoyaltyHolder(LoyaltyHolderKind.Corporation, PayerCorporation);
        await rig.Loyalty.ApplyAndCommitAsync(holder, Corporation, 500, "seed", "seed:corp-lp");
        await rig.SeedIsk(PayerCorporation, 1000m, accountKey: 1001);
        await rig.SeedItem(Character, Required, 10);
        await rig.SeedOffer(lpCost: 1, iskCost: 1, required: 1);
        var refresh = true;
        var purchases = rig.Purchases(async (typeId, _) =>
        {
            if (typeId != Reward)
                return typeId == Required ? RequiredType : null;
            if (refresh)
            {
                refresh = false;
                await rig.SeedOffer(lpCost: 501, iskCost: 1, required: 1);
            }
            return RewardType;
        });
        var request = new LpStorePurchaseRequest(Character, PayerCorporation, 1001, Corporation, Offer, 1, Station);

        async Task RefusedWithoutDebitAsync(string reason)
        {
            var error = await Assert.ThrowsAsync<LpStorePurchaseRefusedException>(() => purchases.TakeAsync(request));
            Assert.Equal(reason, error.Code);
            Assert.Equal(500L, await rig.LpBalance(holder, Corporation));
            Assert.Equal(1000m, await rig.Isk(PayerCorporation, 1001));
            Assert.Equal(10L, Assert.Single(await rig.ItemsAt(Character, Required)).Quantity);
            Assert.Empty(await rig.ItemsAt(Character, Reward));
            Assert.Equal(0, await rig.PurchaseRows(Character));
        }

        await RefusedWithoutDebitAsync("INSUFFICIENT_LP");
        await rig.SeedOffer(lpCost: 100, iskCost: 1001, required: 1);
        await RefusedWithoutDebitAsync("INSUFFICIENT_ISK");
        await rig.SeedOffer(lpCost: 100, iskCost: 50, required: 11);
        await RefusedWithoutDebitAsync("INSUFFICIENT_REQUIRED_ITEMS");
        await rig.SeedOffer(lpCost: 100, iskCost: 50, required: 4);
        var receipt = await purchases.TakeAsync(request);
        Assert.Equal((100L, 50m), (receipt.LpCost, receipt.IskCost));
        Assert.Equal(400L, await rig.LpBalance(holder, Corporation));
        Assert.Equal(950m, await rig.Isk(PayerCorporation, 1001));
        Assert.Equal((26, -50m), await rig.LastIskJournal(PayerCorporation, 1001));
        Assert.Equal(6L, Assert.Single(await rig.ItemsAt(Character, Required)).Quantity);
        Assert.Single(await rig.ItemsAt(Character, Reward));
        Assert.Equal(1, await rig.PurchaseRows(Character));
    }

    [LpPgFact]
    public async Task Pochven_station_standing_gates_listing_and_both_purchase_paths_at_the_boundary()
    {
        foreach (var standing in new[] { -0.0101, PochvenMinimumStanding, 0.0 })
        {
            await using var rig = await Rig.CreateAsync();
            await rig.SeedOffer(lpCost: 100, iskCost: 50, required: 1);
            var characterHolder = new LoyaltyHolder(LoyaltyHolderKind.Character, Character);
            var corporationHolder = new LoyaltyHolder(LoyaltyHolderKind.Corporation, PayerCorporation);
            await rig.Loyalty.ApplyAndCommitAsync(characterHolder, Corporation, 1000, "seed", "pochven:char-lp");
            await rig.Loyalty.ApplyAndCommitAsync(corporationHolder, Corporation, 1000, "seed", "pochven:corp-lp");
            await rig.SeedIsk(Character, 1000m);
            await rig.SeedIsk(PayerCorporation, 1000m, accountKey: 1001);
            await rig.SeedItem(Character, Required, 10);
            var lpJournalRowsBefore = await rig.LpJournalRows();
            var walletJournalRowsBefore = await rig.WalletJournalRows();

            var standingChecks = new List<(long CharacterId, long StationId)>();
            var offersRead = 0;
            var service = rig.Service((_, _, _) => ValueTask.FromResult(true),
                (characterId, stationId, _) =>
                {
                    standingChecks.Add((characterId, stationId));
                    return ValueTask.FromResult(standing >= PochvenMinimumStanding);
                },
                async (corporationId, token) =>
                {
                    offersRead++;
                    return await rig.Offers.GetAsync(corporationId, token);
                });
            var listingSink = new Sink();
            var characterSink = new Sink();
            var corporationSink = new Sink();
            var corporationSession = rig.Pilot(corporationSink, PayerCorporation);
            corporationSession.Set("corpAccountKey", new PyInt(1001));

            async Task AssertDenied(Task<PyValue> call)
            {
                var refusal = await Assert.ThrowsAsync<MachoWrappedException>(() => call);
                Assert.Equal("CustomNotify", refusal.Error.UserErrorMessage);
            }

            if (standing < PochvenMinimumStanding)
            {
                await AssertDenied(service.CallAsync(Call("GetAvailableOffersFromCorp", rig.Pilot(listingSink), new PyInt(Corporation))).AsTask());
                await AssertDenied(service.CallAsync(Call("TakeOfferForCharacter", rig.Pilot(characterSink), new PyInt(Corporation), new PyInt(Offer))).AsTask());
                await AssertDenied(service.CallAsync(Call("TakeOfferForCorporation", corporationSession, new PyInt(Corporation), new PyInt(Offer))).AsTask());

                Assert.Equal(0, offersRead);
                Assert.Equal(1000L, await rig.LpBalance(characterHolder, Corporation));
                Assert.Equal(1000L, await rig.LpBalance(corporationHolder, Corporation));
                Assert.Equal(1000m, await rig.Isk(Character, 1000));
                Assert.Equal(1000m, await rig.Isk(PayerCorporation, 1001));
                Assert.Equal(10L, Assert.Single(await rig.ItemsAt(Character, Required)).Quantity);
                Assert.Empty(await rig.ItemsAt(Character, Reward));
                Assert.Equal(0, await rig.PurchaseRows(Character));
                Assert.Equal(lpJournalRowsBefore, await rig.LpJournalRows());
                Assert.Equal(walletJournalRowsBefore, await rig.WalletJournalRows());
                Assert.Empty(listingSink.Packets);
                Assert.Empty(characterSink.Packets);
                Assert.Empty(corporationSink.Packets);
            }
            else
            {
                var rows = await service.CallAsync(Call("GetAvailableOffersFromCorp", rig.Pilot(listingSink), new PyInt(Corporation)));
                Assert.Single(Assert.IsType<PyList>(rows).Items);
                Assert.True(Assert.IsType<PyBool>(await service.CallAsync(Call("TakeOfferForCharacter", rig.Pilot(characterSink),
                    new PyInt(Corporation), new PyInt(Offer)))).Value);
                Assert.True(Assert.IsType<PyBool>(await service.CallAsync(Call("TakeOfferForCorporation", corporationSession,
                    new PyInt(Corporation), new PyInt(Offer)))).Value);

                Assert.Equal(1, offersRead);
                Assert.Equal(900L, await rig.LpBalance(characterHolder, Corporation));
                Assert.Equal(900L, await rig.LpBalance(corporationHolder, Corporation));
                Assert.Equal(950m, await rig.Isk(Character, 1000));
                Assert.Equal(950m, await rig.Isk(PayerCorporation, 1001));
                Assert.Equal(8L, Assert.Single(await rig.ItemsAt(Character, Required)).Quantity);
                var rewards = await rig.ItemsAt(Character, Reward);
                Assert.Equal(2, rewards.Count);
                Assert.All(rewards, reward => Assert.Equal(1L, reward.Quantity));
                Assert.Equal(2, await rig.PurchaseRows(Character));
                Assert.NotEmpty(characterSink.Packets);
                Assert.NotEmpty(corporationSink.Packets);
            }

            Assert.Equal(3, standingChecks.Count);
            Assert.All(standingChecks, check => Assert.Equal((Character, Station), check));
        }
    }

    [LpPgFact]
    public async Task Singleton_offers_support_256_and_257_purchases_and_roll_back_on_insufficient_resources()
    {
        foreach (var category in new[] { 6, 9 })
        foreach (var count in new[] { 256, 257 })
        {
            await using var rig = await Rig.CreateAsync(new ItemType(Reward, 4, category));
            var holder = new LoyaltyHolder(LoyaltyHolderKind.Character, Character);
            await rig.Store.ReplaceAsync(Corporation,
                [new LpStoreOffer(Corporation, Offer, Reward, category == 9 ? 5 : 1, 2, 3, 0,
                    [new LpStoreRequirement(Required, 1)])], DateTimeOffset.UtcNow);
            await rig.Loyalty.ApplyAndCommitAsync(holder, Corporation, 2L * count, "seed", "seed:bulk");
            await rig.SeedIsk(Character, 3m * count);
            await rig.SeedItem(Character, Required, count);
            var sink = new Sink();
            var service = rig.Service((_, _, _) => ValueTask.FromResult(false));
            var session = rig.Pilot(sink);
            Assert.Equal(PyBool.True, await service.CallAsync(Call("TakeOfferForCharacter", session,
                new PyInt(Corporation), new PyInt(Offer), new PyInt(count))));
            var items = await rig.ItemsAt(Character, Reward);
            Assert.Equal(count, items.Count);
            Assert.All(items, item =>
            {
                Assert.True(item.Singleton);
                Assert.Equal(1, item.Quantity);
                Assert.Equal(category == 9, item.BlueprintCopy);
                Assert.Equal(category == 9 ? 5 : null, item.BlueprintRuns);
            });
            Assert.Empty(await rig.ItemsAt(Character, Required));
            Assert.Equal(0, await rig.LpBalance(holder, Corporation));
            Assert.Equal(0m, await rig.Isk(Character, 1000));
            Assert.Equal(1, await rig.PurchaseRows(Character));
            var notices = sink.Packets.Count;
            await Assert.ThrowsAsync<MachoWrappedException>(() => service.CallAsync(Call("TakeOfferForCharacter", session,
                new PyInt(Corporation), new PyInt(Offer), new PyInt(1))).AsTask());
            Assert.Equal(count, (await rig.ItemsAt(Character, Reward)).Count);
            Assert.Empty(await rig.ItemsAt(Character, Required));
            Assert.Equal(0, await rig.LpBalance(holder, Corporation));
            Assert.Equal(0m, await rig.Isk(Character, 1000));
            Assert.Equal(notices, sink.Packets.Count);
            Assert.Equal(1, await rig.PurchaseRows(Character));
        }
    }

    private static ServiceCall Call(string method, ClientSession session, params PyValue[] args) =>
        new() { Method = method, Args = args, Session = session, CallId = new PyInt(1), Kwargs = PyNone.Instance };

    private sealed class Sink : IPacketSink
    {
        public List<PyValue> Packets { get; } = [];
        public void Send(PyValue packet) => Packets.Add(packet);
    }

    private sealed class Rig : IAsyncDisposable
    {
        private readonly string _wallet;
        private readonly string _inventory;
        private readonly NpgsqlDataSource _source;
        private readonly LpStorePurchases _purchases;

        public LpStoreOfferStore Store { get; }
        public LpStoreOfferCache Offers { get; }
        public LoyaltyPointStore Loyalty { get; }
        public PgItemStore Items { get; }
        public WalletTransactions Wallets { get; }

        private Rig(NpgsqlDataSource source, string wallet, string inventory, ItemType rewardType)
        {
            _source = source;
            _wallet = wallet;
            _inventory = inventory;
            Store = new LpStoreOfferStore(source, wallet);
            Offers = new LpStoreOfferCache(Store, null, () => DateTimeOffset.UtcNow);
            Loyalty = new LoyaltyPointStore(source, wallet);
            Items = new PgItemStore(source, inventory);
            Wallets = new WalletTransactions(source, wallet);
            _purchases = Purchases((typeId, _) =>
                Task.FromResult<ItemType?>(typeId == Reward ? rewardType : typeId == Required ? RequiredType : null));
        }

        public LpStorePurchases Purchases(Func<int, CancellationToken, Task<ItemType?>> itemTypes) =>
            new(_source, _wallet, Wallets, Loyalty, Items, itemTypes, Offers);

        public static async Task<Rig> CreateAsync(ItemType? rewardType = null)
        {
            var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
            var source = NpgsqlDataSource.Create(Eve.Data.PgConnection.ForTest(url));
            var wallet = "lpp_" + Guid.NewGuid().ToString("N")[..12];
            var inventory = "lpi_" + Guid.NewGuid().ToString("N")[..12];
            await PgWalletStore.MigrateAsync(source, wallet);
            await PgItemStore.MigrateAsync(source, inventory);
            return new Rig(source, wallet, inventory, rewardType ?? RewardType);
        }

        public LpStoreMgrService Service(
            Func<long, long, CancellationToken, ValueTask<bool>> isDirector,
            Func<long, long, CancellationToken, ValueTask<bool>>? hasPochvenLpStoreStanding = null,
            Func<long, CancellationToken, Task<IReadOnlyList<LpStoreOffer>>>? readOffers = null) =>
            new(Offers, _purchases, isDirector,
                hasPochvenLpStoreStanding ?? ((_, _, _) => ValueTask.FromResult(true)),
                readOffers: readOffers);

        public ClientSession Pilot(Sink sink, long corporation = Corporation)
        {
            var session = new ClientSession(sink) { UserId = 7, CharacterId = Character };
            session.Set("stationid", new PyInt(Station));
            session.Set("corpid", new PyInt(corporation));
            return session;
        }

        public Task SeedOffer(long lpCost, long iskCost, long required) =>
            Store.ReplaceAsync(Corporation, [new LpStoreOffer(Corporation, Offer, Reward, 1, lpCost, iskCost, 0,
                [new LpStoreRequirement(Required, required)])], DateTimeOffset.UtcNow);

        public async Task SeedIsk(long owner, decimal amount, int accountKey = 1000)
        {
            await using var connection = await _source.OpenConnectionAsync();
            await using var command = new NpgsqlCommand(
                $"INSERT INTO {_wallet}.balances (owner_id, account_key, isk, plex) VALUES ($1, $2, $3, 0)", connection)
            {
                Parameters = { new() { Value = owner }, new() { Value = accountKey }, new() { Value = amount } },
            };
            await command.ExecuteNonQueryAsync();
        }

        public async Task SeedItem(long owner, int typeId, long quantity)
        {
            await using var connection = await _source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await Items.CreateAsync(connection, transaction, new NewItem(typeId, owner, Station, ItemFlags.Hangar, quantity), default);
            await transaction.CommitAsync();
        }

        public async Task<IReadOnlyList<Item>> ItemsAt(long owner, int typeId) =>
            (await Items.InLocationAsync(Station, owner)).Where(item => item.TypeId == typeId).ToArray();

        public async Task<long> LpBalance(LoyaltyHolder holder, long issuer)
        {
            var rows = await Loyalty.ReadAsync(holder);
            return rows.SingleOrDefault(row => row.IssuerCorpId == issuer)?.Amount ?? 0;
        }

        public async Task<decimal> Isk(long owner, int accountKey) =>
            (await Wallets.AccountBalanceAsync(new WalletAccount(owner, accountKey))) ?? throw new InvalidOperationException("no balance");

        public async Task<(int RefType, decimal Amount)> LastIskJournal(long owner, int accountKey = 1000)
        {
            await using var connection = await _source.OpenConnectionAsync();
            await using var command = new NpgsqlCommand(
                $"SELECT ref_type_id, amount FROM {_wallet}.journal WHERE owner_id = $1 AND account_key = $2 ORDER BY id DESC LIMIT 1", connection)
            {
                Parameters = { new() { Value = owner }, new() { Value = accountKey } },
            };
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            return (reader.GetInt32(0), reader.GetDecimal(1));
        }

        public async Task<int> PurchaseRows(long character)
        {
            await using var connection = await _source.OpenConnectionAsync();
            await using var command = new NpgsqlCommand($"SELECT count(*) FROM {_wallet}.lp_store_purchases WHERE character_id = $1", connection)
            {
                Parameters = { new() { Value = character } },
            };
            return (int)(long)(await command.ExecuteScalarAsync())!;
        }

        public async Task<int> LpJournalRows()
        {
            await using var connection = await _source.OpenConnectionAsync();
            await using var command = new NpgsqlCommand($"SELECT count(*) FROM {_wallet}.lp_journal", connection);
            return (int)(long)(await command.ExecuteScalarAsync())!;
        }

        public async Task<int> WalletJournalRows()
        {
            await using var connection = await _source.OpenConnectionAsync();
            await using var command = new NpgsqlCommand($"SELECT count(*) FROM {_wallet}.journal", connection);
            return (int)(long)(await command.ExecuteScalarAsync())!;
        }

        public async ValueTask DisposeAsync()
        {
            await using (var drop = _source.CreateCommand($"DROP SCHEMA IF EXISTS {_wallet} CASCADE; DROP SCHEMA IF EXISTS {_inventory} CASCADE"))
                await drop.ExecuteNonQueryAsync();
            await _source.DisposeAsync();
        }
    }
}
