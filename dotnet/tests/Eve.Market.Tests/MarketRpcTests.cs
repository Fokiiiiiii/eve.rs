using System.Collections.Concurrent;
using System.Diagnostics;
using Eve.Characters;
using Eve.Corporations;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Market;
using Eve.Wallet;

namespace Eve.Market.Tests;

/// <summary>
/// The RPCs M1 completes, read the way the V24.01 client reads them (proxy call sites cited on each test). The rows, the labelled refusals and the
/// notifications are checked on the marshalled wire values, not on the store's objects.
/// </summary>
public class MarketRpcTests
{
    private const int Tritanium = 34, Plex = 44992;

    private static ServiceCall Call(ClientSession session, string method, long id, params PyValue[] args) =>
        new() { Session = session, Method = method, Args = args, CallId = new PyInt(id) };

    private static PyDict Fields(PyValue value) => Assert.IsType<PyDict>(Assert.IsType<PyObject>(value).Args);
    private static PyValue Field(PyDict dict, string name) => dict.Entries.Single(e => JsSemantics.PlainText(e.Key) == name).Value;
    private static PyDict CacheDetails(PyValue value) =>
        Assert.IsType<PyDict>(Assert.IsType<PyTuple>(Assert.IsType<PyObject>(value).Args).Items[0]);

    private static string? NotificationName(PyValue packet)
    {
        if (packet is not PyObject { Name: var name } notification || JsSemantics.PlainText(name) != ClientNotification.ClassName) return null;
        var fields = Assert.IsType<PyTuple>(notification.Args).Items;
        var address = Assert.IsType<PyTuple>(Assert.IsType<PyObject>(fields[2]).Args);
        return JsSemantics.PlainText(address.Items[1]);
    }

    private static PyTuple NotificationPayload(PyValue packet)
    {
        var fields=Assert.IsType<PyTuple>(Assert.IsType<PyObject>(packet).Args).Items;
        var entry=Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(fields[4]).Items.Single());
        var notification=Assert.IsType<PyTuple>(MarshalCodec.Decode(Assert.IsType<PyBuffer>(entry.Items[1]).Value.ToArray()));
        return Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(notification.Items[1]).Items[1]);
    }

    /// <summary>The value after a marshal round trip, as the client receives it; a cached result is unwrapped to its payload.</summary>
    private static PyValue Received(PyValue value)
    {
        var decoded = MarshalCodec.Decode(MarshalCodec.Encode(value));
        if (decoded is not PyObject { Name: var name } cached || JsSemantics.PlainText(name) != ObjectCaching.ResultClass) return decoded;
        var stream = Assert.IsType<PySubStream>(Assert.IsType<PyTuple>(cached.Args).Items[1]);
        return stream.Decoded ?? MarshalCodec.Decode(stream.Raw);
    }

    /// <summary>A labelled refusal's name and its arguments, as the client's UserError reads them.</summary>
    private static (string Label, PyDict Arguments) UserError(MachoWrappedException error)
    {
        var header = Assert.IsType<PyTuple>(Assert.IsType<PyObjectEx>(error.Error.Payload).Header);
        var args = Assert.IsType<PyTuple>(header.Items[1]);
        return (error.Error.UserErrorMessage, Assert.IsType<PyDict>(args.Items[1]));
    }

    private sealed class RecordingPacketSink : IPacketSink
    {
        public List<PyValue> Packets { get; } = [];
        public void Send(PyValue packet) => Packets.Add(packet);
    }

    private sealed class Seat(TradeRig rig, long actor, RecordingPacketSink sink, ClientSession session, MarketProxyService proxy)
    {
        public TradeRig Rig { get; } = rig;
        public long Actor { get; } = actor;
        public RecordingPacketSink Sink { get; } = sink;
        public ClientSession Session { get; } = session;
        public MarketProxyService Proxy { get; } = proxy;
    }

    /// <summary>The market service built as the Host builds it (CorporationComposition, EconomyRpc), for one character.</summary>
    private static async Task<Seat> SeatAsync(TradeRig rig, long actor, int sessionId = 101)
    {
        var sink = new RecordingPacketSink();
        var session = new ClientSession(sink) { SessionId = sessionId };
        session.Set("charid", new PyInt(actor));
        session.Set("regionid", new PyInt(rig.Station.RegionId));
        session.Set("constellationid", new PyInt(rig.Station.ConstellationId));
        session.Set("solarsystemid", new PyInt(rig.Station.SolarSystemId));
        session.Set("solarsystemid2", new PyInt(rig.Station.SolarSystemId));
        session.Set("stationid", new PyLong(rig.Station.Id));
        var sessions = new CharacterSessions();
        sessions.Enter(actor, session);
        var catalog = await MarketCatalog.LoadAsync(new Eve.Sde.SdeReader(rig.Source));
        var proxy = new MarketProxyService(rig.Book, rig.Trading, rig.Topology, rig.Characters, rig.Corporations, rig.Wallets, catalog, () => rig.Now, rig.Expiry, rig.Items, rig.ItemTypes, sessions);
        return new Seat(rig, actor, sink, session, proxy);
    }

    private static PyValue Line(int typeId, long quantity, double price, long minVolume = 1) => Py.KeyVal(
        ("typeID", new PyInt(typeId)), ("quantity", new PyInt(quantity)), ("price", new PyReal(price)), ("minVolume", new PyInt(minVolume)));

    [PgFact]
    public async Task Cancelling_or_modifying_an_expired_order_does_not_settle_it_again()
    {
        await using var rig = await TradeRig.Create();
        var buyer = await rig.Actor(1_000m);
        var seat = await SeatAsync(rig, buyer);
        var placed = await rig.Trading.PlaceAsync(rig.Buy(buyer, 10, 5, days: 1), "expired-rpc");
        var orderId = new PyLong(placed.OrderId!.Value);
        var escrowed = (await rig.WalletStore.GetAsync(buyer))!.Isk;
        rig.Now += 86_400_000 + MarketExpiry.GraceMs;

        Assert.Same(PyNone.Instance, await seat.Proxy.CancelCharOrder(Call(seat.Session, "CancelCharOrder", 1, orderId)));
        Assert.Same(PyNone.Instance, await seat.Proxy.ModifyCharOrder(Call(seat.Session, "ModifyCharOrder", 2, orderId, new PyInt(11))));
        Assert.Equal(escrowed + 50m, (await rig.WalletStore.GetAsync(buyer))!.Isk);
        Assert.Equal("Expiry", Assert.Single(rig.Announcements).ChangedOrderReason);
    }

    [PgFact]
    public async Task Timed_buy_order_in_safe_security_debits_the_quoted_tax_once()
    {
        await using var rig = await TradeRig.Create(stationId: 60015249);
        var buyer = await rig.Actor(1_000m);
        var seat = await SeatAsync(rig, buyer);
        var request = Call(seat.Session, "PlaceBuyOrder", 1, new PyLong(rig.Station.Id), new PyInt(Tritanium),
            new PyReal(1), new PyInt(15), new PyInt(-1), new PyInt(1), new PyInt(30), PyBool.False, new PyReal(0.03));

        Assert.Same(PyNone.Instance, await seat.Proxy.PlaceBuyOrder(request));
        Assert.Same(PyNone.Instance, await seat.Proxy.PlaceBuyOrder(request));

        Assert.Equal(884.25m, (await rig.WalletStore.GetAsync(buyer))!.Isk);
        var tax = Assert.Single(await rig.Wallets.JournalAsync(buyer), entry => entry.RefTypeId == 194);
        Assert.Equal(-0.75m, tax.Amount);
        var order = Assert.Single(await rig.Trading.OwnerOrdersAsync(buyer, false, false));
        Assert.Equal(15m, order.Escrow);
    }

    private static PyValue SellLine(TradeRig rig, long itemId, double price, long quantity, int typeId = Tritanium) =>
        Py.KeyVal(("typeID", new PyInt(typeId)), ("itemID", new PyLong(itemId)), ("price", new PyReal(price)),
            ("quantity", new PyInt(quantity)), ("stationID", new PyLong(rig.Station.Id)));

    [PgFact]
    public async Task Timed_multi_sell_in_safe_security_debits_the_rounded_quote_once_across_lines()
    {
        await using var rig = await TradeRig.Create(stationId: 60015249);
        var seller = await rig.Actor(1_000m);
        var seat = await SeatAsync(rig, seller);
        var first = await rig.Stock(seller, 1);
        var second = await rig.Stock(seller, 1);
        var request = Call(seat.Session, "PlaceMultiSellOrder", 1,
            new PyList([SellLine(rig, first, 0.30, 1), SellLine(rig, second, 0.30, 1)]),
            PyBool.False, new PyInt(30), PyNone.Instance);

        Assert.Equal(PyBool.True, await seat.Proxy.PlaceMultiSellOrder(request));
        Assert.Equal(PyBool.True, await seat.Proxy.PlaceMultiSellOrder(request));

        Assert.Equal(799.97m, (await rig.WalletStore.GetAsync(seller))!.Isk);
        var tax = (await rig.Wallets.JournalAsync(seller)).Where(entry => entry.RefTypeId == 194)
            .Select(entry => entry.Amount).OrderBy(amount => amount);
        // The first line's unrounded tax is just below 0.015 ISK in the client's float arithmetic.
        Assert.Equal([-0.02m, -0.01m], tax);
        Assert.Equal(2, (await rig.Trading.OwnerOrdersAsync(seller, false, false)).Count);
    }

    [PgFact]
    public async Task Timed_sell_refuses_a_wallet_that_can_cover_the_broker_fee_but_not_the_tax()
    {
        await using var rig = await TradeRig.Create(stationId: 60015249);
        var seller = await rig.Actor(100.50m);
        var seat = await SeatAsync(rig, seller);
        var stock = await rig.Stock(seller, 15);
        var request = Call(seat.Session, "PlaceMultiSellOrder", 1, new PyList([SellLine(rig, stock, 1, 15)]),
            PyBool.False, new PyInt(30), PyNone.Instance);

        var refusal = await Assert.ThrowsAsync<MachoWrappedException>(() => seat.Proxy.PlaceMultiSellOrder(request).AsTask());

        var (label, arguments) = UserError(refusal);
        Assert.Equal("CustomInfo", label);
        Assert.Equal("Not enough ISK.", JsSemantics.PlainText(Field(arguments, "info")));
        Assert.Equal(100.50m, (await rig.WalletStore.GetAsync(seller))!.Isk);
        Assert.Empty(await rig.Wallets.JournalAsync(seller));
        Assert.Empty(await rig.Trading.OwnerOrdersAsync(seller, false, false));
        var item = (await rig.Items.GetAsync(stock))!;
        Assert.Equal(rig.Station.Id, item.LocationId);
        Assert.Equal(15, item.Quantity);
    }

    [PgFact]
    public async Task Corporate_buy_placement_and_repricing_require_wallet_division_take()
    {
        await using var rig = await TradeRig.Create(stationId: 60015249);
        var (founder, corporationId, _) = await CorporationHistoryAsync(rig);
        const int key = 1006;
        var take = CorporationRoles.WalletTakeRole(key);
        var actor = await JoinHistoryCorporationAsync(rig, founder, corporationId, "Wallet authority trader", CorporationRoles.Trader | take);
        await rig.Corporations.SetAccountKeyAsync(actor, key);
        async Task SetRolesAsync(long roles)
        {
            var member = (await rig.Corporations.MemberAsync(actor))!;
            await rig.Corporations.UpdateMemberAsync(founder, member with { Masks = new RoleMasks(roles) });
        }
        await SetRolesAsync(CorporationRoles.Trader);
        var source = new WalletAccount(corporationId, key);
        var before = await rig.Wallets.AccountBalanceAsync(source);
        await Assert.ThrowsAsync<CorporationError>(() => rig.Trading.PlaceAsync(rig.Buy(actor, 5m, 2, days: 30, corp: true), "corp-denied"));
        Assert.Equal(before, await rig.Wallets.AccountBalanceAsync(source));
        Assert.Empty(await rig.Trading.OwnerOrdersAsync(actor, true, false));

        await SetRolesAsync(CorporationRoles.Trader | take);
        var receipt = await rig.Trading.PlaceAsync(rig.Buy(actor, 5m, 2, days: 30, corp: true), "corp-allowed");
        var orderId = Assert.IsType<long>(receipt.OrderId);
        var afterPlace = await rig.Wallets.AccountBalanceAsync(source);
        await SetRolesAsync(CorporationRoles.Trader);
        rig.Now += MarketRules.ModificationDelayMs;
        await Assert.ThrowsAsync<CorporationError>(() => rig.Trading.ModifyAsync(actor, orderId, 6m, "corp-reprice-denied"));
        Assert.Equal(afterPlace, await rig.Wallets.AccountBalanceAsync(source));
        Assert.Equal(5m, Assert.Single(await rig.Trading.OwnerOrdersAsync(actor, true, false)).Order.Price);
        await SetRolesAsync(CorporationRoles.Trader | take);
        await rig.Trading.ModifyAsync(actor, orderId, 6m, "corp-reprice-allowed");
        Assert.Equal(6m, Assert.Single(await rig.Trading.OwnerOrdersAsync(actor, true, false)).Order.Price);
    }

    [PgFact]
    public async Task Timed_corporation_sell_debits_the_selected_wallet_division()
    {
        await using var rig = await TradeRig.Create(stationId: 60015249);
        var (seller, corporationId, _) = await CorporationHistoryAsync(rig);
        var seat = await SeatAsync(rig, seller);
        var stock = await rig.Stock(seller, 15);
        var personalBalance = (await rig.WalletStore.GetAsync(seller))!.Isk;

        Assert.Equal(PyBool.True, await seat.Proxy.PlaceMultiSellOrder(Call(seat.Session, "PlaceMultiSellOrder", 1,
            new PyList([SellLine(rig, stock, 1, 15)]), PyBool.True, new PyInt(30), PyNone.Instance)));

        var order = Assert.Single(await rig.Trading.OwnerOrdersAsync(seller, true, false));
        Assert.Equal(corporationId, order.WalletOwnerId);
        Assert.Equal(1006, order.AccountKey);
        var divisionJournal = await rig.Wallets.JournalForAccountAsync(corporationId, 1006);
        Assert.Single(divisionJournal, entry => entry.RefTypeId == 194 && entry.Amount == -0.75m);
        Assert.DoesNotContain(await rig.Wallets.JournalAsync(corporationId), entry => entry.RefTypeId == 194);
        Assert.Equal(personalBalance, (await rig.WalletStore.GetAsync(seller))!.Isk);
    }

    [PgFact]
    public async Task Timed_plex_sell_debits_security_tax_at_placement_only()
    {
        await using var rig = await TradeRig.Create(stationId: 60015249);
        var seller = await rig.Actor();
        var seat = await SeatAsync(rig, seller);
        var stock = await PlexStockAsync(rig, seller, 5);
        var sale = SellLine(rig, stock, 12, 5, Plex);

        Assert.Equal(PyBool.True, await seat.Proxy.PlacePlexSellOrder(Call(seat.Session, "PlacePlexSellOrder", 1,
            sale, PyBool.False, new PyInt(30), PyNone.Instance)));
        var order = Assert.Single((await rig.Book.BookAsync(rig.Station.RegionId, Plex, rig.Now)).Asks);
        rig.Now += MarketRules.ModificationDelayMs;

        Assert.Same(PyNone.Instance, await seat.Proxy.ModifyPlexCharOrder(Call(seat.Session, "ModifyPlexCharOrder", 2,
            new PyLong(order.Id), new PyReal(13), PyBool.False, new PyLong(rig.Station.Id), new PyInt(rig.Station.SolarSystemId),
            new PyReal(12), new PyInt(-1), new PyInt(5), new PyLong(Py.FileTimeFromUnixMs(order.IssuedMs)))));
        Assert.Equal(13m, Assert.Single((await rig.Book.BookAsync(rig.Station.RegionId, Plex, rig.Now)).Asks).Price);
        var tax = Assert.Single(await rig.Wallets.JournalAsync(seller), entry => entry.RefTypeId == 194);
        Assert.Equal(-3m, tax.Amount);
    }

    [PgFact]
    public async Task Immediate_sell_in_safe_security_does_not_debit_security_tax()
    {
        await using var rig = await TradeRig.Create(stationId: 60015249);
        var seller = await rig.Actor(0m);
        var seat = await SeatAsync(rig, seller);
        var stock = await rig.Stock(seller, 15);
        await rig.Book.SeedNpcAsync([new("bid", Tritanium, true, 1, 15, MarketRules.RangeStation,
            MarketLocation.From(rig.Station), rig.Now)]);

        Assert.Equal(PyBool.True, await seat.Proxy.PlaceMultiSellOrder(Call(seat.Session, "PlaceMultiSellOrder", 1,
            new PyList([SellLine(rig, stock, 1, 15)]), PyBool.False, new PyInt(0), PyNone.Instance)));

        var journal = await rig.Wallets.JournalAsync(seller);
        Assert.Contains(journal, entry => entry.RefTypeId == 2 && entry.Amount == 15m);
        Assert.DoesNotContain(journal, entry => entry.RefTypeId == 194);
    }

    [PgFact]
    public async Task Order_history_distinguishes_filled_expired_and_cancelled_orders()
    {
        await using var r = await TradeRig.Create();
        var seller = await r.Actor();
        var buyer = await r.Actor();
        var seat = await SeatAsync(r, seller);
        var filled = await r.Trading.PlaceAsync(r.Sell(seller, await r.Stock(seller, 1), 10, 1, 1), "history-fill");
        await r.Trading.PlaceAsync(r.Buy(buyer, 10, 1), "history-buy");
        var expired = await r.Trading.PlaceAsync(r.Sell(seller, await r.Stock(seller, 2), 10, 2, 1), "history-expire");
        var cancelled = await r.Trading.PlaceAsync(r.Sell(seller, await r.Stock(seller, 3), 10, 3, 1), "history-cancel");
        await r.Trading.CancelAsync(seller, cancelled.OrderId!.Value, "history-cancel-command");
        r.Now += 86_400_000 + MarketExpiry.GraceMs;
        Assert.Single(await r.Trading.ExpireDueAsync());

        var rows = MarketHistoryRows(await seat.Proxy.GetMarketOrderHistory(Call(seat.Session, "GetMarketOrderHistory", 1)));
        Assert.Equal(3, rows.Count);
        (int State, int Remaining) Entry(MarketReceipt order)
        {
            var row = Assert.Single(rows, row => Num(row.Items[0]) == order.OrderId);
            return ((int)Num(row.Items[19]), (int)Num(row.Items[9]));
        }
        Assert.Equal((2, 0), Entry(filled));
        Assert.Equal((2, 2), Entry(expired));
        Assert.Equal((3, 3), Entry(cancelled));
    }

    [PgFact]
    public async Task Reloading_a_structure_book_version_checks_and_removes_orders_after_access_is_revoked()
    {
        await using var r = await TradeRig.Create();
        var viewer = await r.Actor();
        var seat = await SeatAsync(r, viewer);
        var location = MarketLocation.From(r.Station);
        var structure = location with { StationId = 9_000_000_001_001 };
        var directory = new TestStructureMarket(structure, 98_000_001, 1);
        r.Trading.StructureDirectory = directory;
        await r.Book.SeedNpcAsync([
            new("station-only", 35, false, 10, 1, -1, location, r.Now),
            new("station-ask", Tritanium, false, 10, 1, -1, location, r.Now),
            new("structure-ask", Tritanium, false, 11, 1, -1, structure, r.Now),
            new("structure-only", 36, false, 12, 1, -1, structure, r.Now)]);

        Task<PyValue> Read(long id) => seat.Proxy.GetOrders(Call(seat.Session, "GetOrders", id, new PyInt(Tritanium))).AsTask();
        static PyTuple Cache(PyValue value) => Assert.IsType<PyTuple>(Assert.IsType<PyObject>(value).Args);
        static string? Policy(PyValue value) => JsSemantics.PlainText(Field(CacheDetails(value), "versionCheck"));
        static IReadOnlyList<PyValue> Asks(PyValue value) =>
            Assert.IsType<PyObjectEx>(Assert.IsType<PyTuple>(Received(value)).Items[0]).List;

        Assert.Equal("always", Policy(await seat.Proxy.GetOrders(Call(seat.Session, "GetOrders", 1, new PyInt(35)))));
        var before = await Read(2);
        Assert.Equal("always", Policy(before));
        Assert.Equal(2, Asks(before).Count);
        var systemBefore = await seat.Proxy.GetSystemAsks(Call(seat.Session, "GetSystemAsks", 4));
        Assert.Equal("always", Policy(systemBefore));
        Assert.Contains(Assert.IsType<PyDict>(Received(systemBefore)).Entries, entry => entry.Key == new PyInt(36));

        directory.Allowed = false;
        var after = await Read(3);
        Assert.Equal("always", Policy(after));
        Assert.Single(Asks(after));
        Assert.NotEqual(Assert.IsType<PyList>(Cache(before).Items[2]).Items[1],
            Assert.IsType<PyList>(Cache(after).Items[2]).Items[1]);
        var systemAfter = await seat.Proxy.GetSystemAsks(Call(seat.Session, "GetSystemAsks", 5));
        Assert.DoesNotContain(Assert.IsType<PyDict>(Received(systemAfter)).Entries, entry => entry.Key == new PyInt(36));
    }

    [PgFact]
    public async Task A_local_buy_order_uses_any_offered_range_while_a_remote_buy_still_needs_visibility()
    {
        await using var r = await TradeRig.Create();
        var actor = await r.Actor();
        var seat = await SeatAsync(r, actor);
        var local = MarketLocation.From(r.Station);
        var structure = local with { StationId = 9_000_000_001_001 };
        r.Trading.StructureDirectory = new TestStructureMarket(structure, 98_000_001, 1);
        await using (var c = await r.Source.OpenConnectionAsync())
        await using (var tx = await c.BeginTransactionAsync())
        {
            await r.Skills.GrantAsync(c, tx, actor, [new Eve.Skills.CharacterSkill(16594, 1, 0)]);
            await tx.CommitAsync();
        }

        ServiceCall Buy(long callId, long stationId) => Call(seat.Session, "PlaceBuyOrder", callId,
            new PyLong(stationId), new PyInt(Tritanium), new PyReal(10), new PyInt(1), new PyInt(MarketRules.RangeRegion),
            new PyInt(1), new PyInt(1), PyBool.False);
        Assert.Equal(PyNone.Instance, await seat.Proxy.PlaceBuyOrder(Buy(1, local.StationId)));
        var refusal = await Assert.ThrowsAsync<MachoWrappedException>(() => seat.Proxy.PlaceBuyOrder(Buy(2, structure.StationId)).AsTask());
        Assert.Equal("Your Visibility skill does not allow a buy order with that range.",
            JsSemantics.PlainText(Field(UserError(refusal).Arguments, "info")));
        seat.Session.Set("stationid", PyNone.Instance);
        refusal = await Assert.ThrowsAsync<MachoWrappedException>(() => seat.Proxy.PlaceBuyOrder(Buy(3, local.StationId)).AsTask());
        Assert.Equal("Your Visibility skill does not allow a buy order with that range.",
            JsSemantics.PlainText(Field(UserError(refusal).Arguments, "info")));
        var order = Assert.Single(await r.Trading.OwnerOrdersAsync(actor, false, false));
        Assert.Equal(MarketRules.RangeRegion, order.Order.Range);
    }

    [PgFact]
    public async Task A_structure_sale_skips_a_better_regional_bid_at_another_location()
    {
        await using var r = await TradeRig.Create();
        var seller = await r.Actor();
        var seat = await SeatAsync(r, seller);
        var station = MarketLocation.From(r.Station);
        var structure = station with { StationId = 9_000_000_001_001 };
        r.Trading.StructureDirectory = new TestStructureMarket(structure, 98_000_001, 1);
        long itemId;
        await using (var c = await r.Source.OpenConnectionAsync())
        await using (var tx = await c.BeginTransactionAsync())
        {
            await r.Characters.SetStationAsync(c, tx, seller, structure.StationId);
            itemId = await r.Items.CreateAsync(c, tx, new NewItem(Tritanium, seller, structure.StationId, ItemFlags.Hangar, 1));
            await tx.CommitAsync();
        }
        var bids = await r.Book.SeedNpcAsync([
            new("remote-bid", Tritanium, true, 200, 1, MarketRules.RangeRegion, station, r.Now),
            new("local-bid", Tritanium, true, 100, 1, MarketRules.RangeStation, structure, r.Now)]);
        var sale = Py.KeyVal(("typeID", new PyInt(Tritanium)), ("itemID", new PyLong(itemId)), ("quantity", new PyInt(1)),
            ("stationID", new PyLong(structure.StationId)), ("price", new PyReal(100)));

        Assert.Equal(PyBool.True, await seat.Proxy.PlaceMultiSellOrder(Call(seat.Session, "PlaceMultiSellOrder", 1,
            new PyList([sale]), PyBool.False, new PyInt(0))));
        var remaining = Assert.Single((await r.Book.BookAsync(station.RegionId, Tritanium, r.Now)).Bids);
        Assert.Equal(bids[0].Id, remaining.Id);
        Assert.Equal(1, remaining.VolumeRemaining);
    }

    [PgFact]
    public async Task Immediate_buy_accepts_the_displayed_npc_price_even_when_it_is_not_an_order_tick()
    {
        await using var r = await TradeRig.Create();
        var buyer = await r.Actor(100_000m);
        var seat = await SeatAsync(r, buyer);
        await r.Book.SeedNpcAsync([new("precise-ask", Tritanium, false, 12_345.67m, 1, -1, MarketLocation.From(r.Station), r.Now)]);
        var book = Assert.IsType<PyTuple>(Received(await seat.Proxy.GetOrders(Call(seat.Session, "GetOrders", 1, new PyInt(Tritanium)))));
        var ask = Assert.IsType<PyPackedRow>(Assert.Single(Assert.IsType<PyObjectEx>(book.Items[0]).List));
        Assert.Equal(12_345.67, Num(ask.Values[0]));

        await seat.Proxy.PlaceBuyOrder(Call(seat.Session, "PlaceBuyOrder", 2, new PyLong(r.Station.Id), new PyInt(Tritanium),
            ask.Values[0], new PyInt(1), new PyInt(-1), new PyInt(1), new PyInt(0), PyBool.False));

        Assert.Equal(87_654.33m, (await r.WalletStore.GetAsync(buyer))!.Isk);
        Assert.Equal(1, Assert.Single(await r.Items.InLocationAsync(r.Station.Id, buyer)).Quantity);
    }

    [PgFact]
    public async Task Character_escrow_values_sell_items_at_stored_average_price()
    {
        await using var rig = await TradeRig.Create();
        var actor = await rig.Actor("Escrow Value", 100000m);
        var seat = await SeatAsync(rig, actor);
        var item = await rig.Stock(actor, 4);
        var prices = new AdjustedPriceStore(rig.Source, rig.MarketSchema);
        await prices.ReplaceAsync([new AdjustedPriceRow(Tritanium, 9, 12.5)], rig.Now);
        var sell = await rig.Trading.PlaceAsync(rig.Sell(actor, item, 20, 4, 90), "escrow-sell");
        await rig.Trading.PlaceAsync(rig.Buy(actor, 5, 2, 90), "escrow-buy");

        var escrow = Fields(Received(await seat.Proxy.GetCharEscrow(Call(seat.Session, "GetCharEscrow", 1))));
        Assert.Equal(50, Num(Field(escrow, "itemsEscrow")));
        Assert.Equal(10, Num(Field(escrow, "iskEscrow")));

        await prices.ReplaceAsync([new AdjustedPriceRow(Tritanium, 9, null)], rig.Now);
        escrow = Fields(Received(await seat.Proxy.GetCharEscrow(Call(seat.Session, "GetCharEscrow", 2))));
        Assert.Equal(0, Num(Field(escrow, "itemsEscrow")));

        await rig.Trading.CancelAsync(actor, sell.OrderId!.Value, "cancel-escrow-sell");
        escrow = Fields(Received(await seat.Proxy.GetCharEscrow(Call(seat.Session, "GetCharEscrow", 3))));
        Assert.Equal(0, Num(Field(escrow, "itemsEscrow")));
        Assert.Equal(10, Num(Field(escrow, "iskEscrow")));
    }

    /// <summary>A number as the client reads it: an int or a real, whichever the marshal round trip gives.</summary>
    private static double Num(PyValue value) => value switch
    {
        PyInt n => n.Value,
        PyLong n => n.Value,
        PyReal n => n.Value,
        _ => throw new InvalidOperationException($"not a number: {value}"),
    };

    private static async Task<long> PlexStockAsync(TradeRig rig, long owner, long quantity)
    {
        await using var c = await rig.Source.OpenConnectionAsync();
        await using var tx = await c.BeginTransactionAsync();
        var id = await rig.Items.CreateAsync(c, tx, new NewItem(Plex, owner, rig.Station.Id, ItemFlags.Hangar, quantity));
        await tx.CommitAsync();
        return id;
    }

    private static IReadOnlyList<PyTuple> MarketHistoryRows(PyValue value) =>
        Assert.IsType<PyList>(Field(Fields(Received(value)), "lines")).Items.Select(row => Assert.IsType<PyTuple>(row)).ToArray();

    private static async Task<MarketOwnedOrder> CompleteBuyOrderAsync(Seat seat, bool corporation, long callId)
    {
        await seat.Proxy.PlaceBuyOrder(Call(seat.Session, "PlaceBuyOrder", callId, new PyInt(seat.Rig.Station.Id), new PyInt(Tritanium),
            new PyReal(5), new PyInt(2), new PyInt(-1), new PyInt(1), new PyInt(90), corporation ? PyBool.True : PyBool.False, PyNone.Instance));
        var active = Assert.Single(await seat.Rig.Trading.OwnerOrdersAsync(seat.Actor, corporation, false));
        await seat.Proxy.CancelCharOrder(Call(seat.Session, "CancelCharOrder", callId + 1, new PyLong(active.Order.Id)));
        var completed = Assert.Single(await seat.Rig.Trading.OwnerOrdersAsync(seat.Actor, corporation, true));
        Assert.NotEqual(0, completed.State);
        return completed;
    }

    private static async Task<(long Founder, long CorporationId, long NpcCorporationId)> CorporationHistoryAsync(TradeRig rig)
    {
        await rig.Corporations.SeedNpcAsync(new Eve.Sde.SdeReader(rig.Source));
        var founder = await rig.Actor("Market history founder", 10_000_000m);
        var npcCorporationId = (await rig.Characters.GetAsync(founder))!.CorporationId;
        var corporation = await rig.Corporations.CreateAsync(founder, new("Market History", "MHST", "", "", 0), "corporation");
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var tx = await connection.BeginTransactionAsync())
        {
            await rig.Wallets.TransferAsync(connection, tx, new WalletAccount(founder), new WalletAccount(corporation.Id, 1006),
                1000m, 10, "Market history order", rig.Now, "history corp deposit", "test");
            await tx.CommitAsync();
        }
        await rig.Corporations.SetAccountKeyAsync(founder, 1006);
        await CompleteBuyOrderAsync(await SeatAsync(rig, founder), true, 50);
        return (founder, corporation.Id, npcCorporationId);
    }

    private static async Task<long> JoinHistoryCorporationAsync(TradeRig rig, long founder, long corporationId, string name, long? roles = null)
    {
        var character = await rig.Actor(name, 10_000_000m);
        var application = await rig.Corporations.ApplyAsync(character, corporationId, "Please accept.");
        await rig.Corporations.RespondAsync(founder, application, 6, "Please accept.", "Welcome");
        await rig.Corporations.RespondAsync(character, application, 2, "Please accept.", "Accepted");
        if (roles is { } roleMask)
        {
            var member = (await rig.Corporations.MemberAsync(character))!;
            await rig.Corporations.UpdateMemberAsync(founder, member with { Masks = new RoleMasks(roleMask) });
        }
        return character;
    }

    [PgFact]
    public async Task Order_book_reads_both_sides_in_one_execution_in_price_time_and_id_order()
    {
        await using var r = await TradeRig.Create();
        var venue = MarketLocation.From(r.Station);
        MarketNpcSeed Seed(string key, bool bid, decimal price, long issued) =>
            new(key, Tritanium, bid, price, 5, 32767, venue, issued);
        var rows = await r.Book.SeedNpcAsync([
            Seed("ask-later", false, 10, r.Now + 1),
            Seed("ask-first", false, 10, r.Now),
            Seed("ask-next-id", false, 10, r.Now),
            Seed("ask-cheaper", false, 9, r.Now + 2),
            Seed("bid-lower", true, 6, r.Now),
            Seed("bid-first", true, 8, r.Now),
            Seed("bid-next-id", true, 8, r.Now),
        ]);

        var (book, commands) = await ObserveMarketCommands(() => r.Book.BookAsync(r.Station.RegionId, Tritanium, r.Now));
        Assert.Single(commands, command => command is null ||
            command.Contains(".orders", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(new[] { rows[3].Id, rows[1].Id, rows[2].Id, rows[0].Id }, book.Asks.Select(order => order.Id));
        Assert.Equal(new[] { rows[5].Id, rows[6].Id, rows[4].Id }, book.Bids.Select(order => order.Id));

        var empty = await r.Book.BookAsync(r.Station.RegionId, Plex, r.Now);
        Assert.Empty(empty.Asks);
        Assert.Empty(empty.Bids);
    }

    [PgFact]
    public async Task Plex_best_reads_only_location_minima_and_keeps_all_visible_ties()
    {
        await using var r = await TradeRig.Create(stationId: 60003760);
        var actor = await r.Actor();
        var seat = await SeatAsync(r, actor);
        var first = MarketLocation.From(r.Station);
        var second = MarketLocation.From(r.Stations.All.First(station =>
            station.RegionId == r.Station.RegionId && station.Id != r.Station.Id));
        var hidden = first with { StationId = 1_000_000_000_001 };
        r.Trading.StructureDirectory = new TestStructureMarket(hidden, 98000001, 2.5) { Allowed = false };
        MarketNpcSeed Seed(string key, MarketLocation venue, decimal price, long volume, long issued, bool bid = false) =>
            new(key, Plex, bid, price, volume, 32767, venue, issued);

        var orders = await r.Book.SeedNpcAsync([
            Seed("ask-first", first, 10, 2, r.Now),
            Seed("ask-tied", first, 10, 7, r.Now + 1),
            Seed("ask-older-away", second, 10, 3, r.Now - 1),
            Seed("ask-extra-price", first, 12, 100, r.Now),
            Seed("market-denied", hidden, 1, 99, r.Now),
            Seed("bid", first, 8, 75, r.Now, bid: true),
        ]);

        var minima = await r.Book.BestAsksByLocationAsync(first.RegionId, Plex, r.Now);
        Assert.Equal(new[] { orders[4].Id, orders[2].Id, orders[0].Id, orders[1].Id }, minima.Select(order => order.Id));

        var best = Assert.IsType<PyDict>(Received(await seat.Proxy.GetPlexBest(Call(seat.Session, "GetPlexBest", 1))));
        var row = Fields(Assert.Single(best.Entries).Value);
        Assert.Equal(10, Num(Field(row, "price")));
        Assert.Equal(12, Num(Field(row, "volRemaining")));
        Assert.Equal(second.StationId, Num(Field(row, "stationID")));
    }

    [PgFact]
    public async Task Station_asks_reads_character_location_only_when_the_session_has_no_location()
    {
        await using var r = await TradeRig.Create();
        var seat = await SeatAsync(r, await r.Actor());
        await r.Book.SeedNpcAsync([new("ask", Tritanium, false, 10, 100, 32767, MarketLocation.From(r.Station), r.Now)]);

        var (stationAsks, commands) = await ObserveMarketCommands(
            () => seat.Proxy.GetStationAsks(Call(seat.Session, "GetStationAsks", 1)).AsTask());
        Assert.DoesNotContain(commands, command => command?.Contains(r.CharacterSchema + ".characters", StringComparison.OrdinalIgnoreCase) == true);

        seat.Session.Set("stationid", PyNone.Instance);
        var (fallback, fallbackCommands) = await ObserveMarketCommands(
            () => seat.Proxy.GetStationAsks(Call(seat.Session, "GetStationAsks", 2)).AsTask());
        Assert.Single(fallbackCommands, command => command?.Contains(r.CharacterSchema + ".characters", StringComparison.OrdinalIgnoreCase) == true);
        Assert.Single(Assert.IsType<PyDict>(Received(stationAsks)).Entries);
        Assert.Equal(MarshalCodec.Encode(Received(stationAsks)), MarshalCodec.Encode(Received(fallback)));
    }

    [PgFact]
    public async Task Structure_station_asks_checks_access_without_reading_broker_tax()
    {
        await using var r = await TradeRig.Create();
        var seat = await SeatAsync(r, await r.Actor());
        var location = MarketLocation.From(r.Station) with { StationId = 1_000_000_000_001 };
        var directory = new TestStructureMarket(location, 98000001, 2.5);
        r.Trading.StructureDirectory = directory;
        seat.Session.Set("stationid", PyNone.Instance);
        seat.Session.Set("structureid", new PyLong(location.StationId));
        await r.Book.SeedNpcAsync([new("structure-ask", Tritanium, false, 10, 100, 32767, location, r.Now)]);

        var asks = await seat.Proxy.GetStationAsks(Call(seat.Session, "GetStationAsks", 1));
        Assert.Single(Assert.IsType<PyDict>(Received(asks)).Entries);
        Assert.Equal(location.StationId, Num(Field(CacheDetails(asks), "sessionInfoValue")));
        Assert.Equal(0, directory.BrokerTaxReads);

        directory.Allowed = false;
        var refused = await Assert.ThrowsAsync<MachoWrappedException>(
            () => seat.Proxy.GetStationAsks(Call(seat.Session, "GetStationAsks", 2)).AsTask());
        Assert.Equal("StructureMarketDenied", UserError(refused).Label);
        Assert.Equal(0, directory.BrokerTaxReads);
    }

    private static async Task<(T Result, string?[] Commands)> ObserveMarketCommands<T>(Func<Task<T>> read)
    {
        using var scope = new Activity("market read").Start();
        var commands = new ConcurrentQueue<string?>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.ParentId == scope.Id && activity.Kind == ActivityKind.Client)
                    commands.Enqueue(activity.GetTagItem("db.query.text") as string);
            },
        };
        ActivitySource.AddActivityListener(listener);
        var result = await read();
        return (result, commands.ToArray());
    }

    [PgFact]
    public async Task Station_and_system_ask_rows_match_the_client_attribute_and_sequence_contract()
    {
        await using var r = await TradeRig.Create();
        var actor = await r.Actor("Ask Reader");
        var seat = await SeatAsync(r, actor);
        await r.Book.SeedNpcAsync([new("ask", Tritanium, false, 10, 100, 32767, MarketLocation.From(r.Station), r.Now)]);
        var stationAsks = await seat.Proxy.GetStationAsks(Call(seat.Session, "GetStationAsks", 1));
        var stationDetails = Assert.IsType<PyDict>(Assert.IsType<PyTuple>(Assert.IsType<PyObject>(stationAsks).Args).Items[0]);
        Assert.Equal(new PyBytes("stationid"u8.ToArray()), Field(stationDetails, "sessionInfo"));
        Assert.Equal(new PyLong(r.Station.Id), Field(stationDetails, "sessionInfoValue"));
        foreach (var asks in new[] { stationAsks, await seat.Proxy.GetSystemAsks(Call(seat.Session, "GetSystemAsks", 2)) })
        {
            var row = Assert.IsType<PyObjectEx>(Assert.Single(Assert.IsType<PyDict>(Received(asks)).Entries).Value);
            Assert.Equal(ObjectExKind.Ex2,row.Kind);
            var header = Assert.IsType<PyTuple>(row.Header).Items;
            Assert.Equal(new PyToken("carbon.common.script.sys.row.Row"),Assert.Single(Assert.IsType<PyTuple>(header[0]).Items));
            var line = Assert.IsType<PyList>(Assert.IsType<PyTuple>(header[1]).Items[1]);
            Assert.Equal(10, Num(line.Items[0]));
            Assert.Equal(100, Num(line.Items[1]));
            Assert.Equal(Tritanium, Num(line.Items[2]));
            Assert.Equal(r.Station.Id, Num(line.Items[3]));
        }
    }

    [PgFact]
    public async Task Ask_summaries_report_only_the_quantity_available_at_the_displayed_price_and_location()
    {
        await using var r = await TradeRig.Create();
        var seat = await SeatAsync(r, await r.Actor());
        var local = MarketLocation.From(r.Station);
        var structure = local with { StationId = 9_000_000_001_001 };
        r.Trading.StructureDirectory = new TestStructureMarket(structure, 98_000_001, 1);
        await r.Book.SeedNpcAsync([
            new("best", Tritanium, false, 10, 1, -1, local, r.Now),
            new("same-price", Tritanium, false, 10, 2, -1, local, r.Now),
            new("higher-price", Tritanium, false, 11, 5, -1, local, r.Now),
            new("other-location", Tritanium, false, 20, 99, -1, structure, r.Now)]);

        var regional = Assert.IsType<PyDict>(Received(await seat.Proxy.GetRegionBest(Call(seat.Session, "GetRegionBest", 1))));
        var best = Fields(Assert.Single(regional.Entries).Value);
        Assert.Equal(10, Num(Field(best, "price")));
        Assert.Equal(3, Num(Field(best, "volRemaining")));
        Assert.Equal(local.StationId, Num(Field(best, "stationID")));

        var system = await seat.Proxy.GetSystemAsks(Call(seat.Session, "GetSystemAsks", 2));
        Assert.Equal("always", JsSemantics.PlainText(Field(CacheDetails(system), "versionCheck")));
        var rows = Assert.IsType<PyDict>(Received(system));
        var row = Assert.IsType<PyObjectEx>(Assert.Single(rows.Entries).Value);
        var args = Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(row.Header).Items[1]);
        var line = Assert.IsType<PyList>(args.Items[1]);
        Assert.Equal(3, Num(line.Items[1]));
        Assert.Equal(local.StationId, Num(line.Items[3]));
    }

    [PgFact]
    public async Task Market_history_multi_returns_all_requested_type_ids()
    {
        await using var r = await TradeRig.Create();
        var actor = await r.Actor("Bounded History Reader");
        var seat = await SeatAsync(r, actor);
        var typeIds = new PyList(Enumerable.Range(1, 501).Select(id => (PyValue)new PyInt(id)).ToArray());

        var result = Assert.IsType<PyDict>(
            await seat.Proxy.GetHistoryForManyTypeIDs(Call(seat.Session, "GetHistoryForManyTypeIDs", 3, typeIds)));

        Assert.Equal(typeIds.Items, result.Entries.Select(entry => entry.Key));
    }

    [PgFact]
    public async Task Market_history_multi_ignores_invalid_type_identifiers()
    {
        await using var r = await TradeRig.Create();
        var actor = await r.Actor("Malformed History Reader");
        var seat = await SeatAsync(r, actor);
        var clientSet = PyValue.PythonSet([new PyInt(Tritanium)]);
        Assert.IsType<PyDict>(await seat.Proxy.GetHistoryForManyTypeIDs(
            Call(seat.Session, "GetHistoryForManyTypeIDs", 2, clientSet)));
        foreach (var input in new PyValue[]
        {
            new PyStr("invalid"),
            new PyList([new PyInt(34), new PyInt(-1)]),
            new PyTuple([new PyInt(34), new PyReal(double.NaN)]),
            new PyList([new PyLong((long)int.MaxValue + 1)]),
        })
        {
            var filtered = Assert.IsType<PyDict>(
                await seat.Proxy.GetHistoryForManyTypeIDs(Call(seat.Session, "GetHistoryForManyTypeIDs", 3, input)));
            if (input is PyList { Items.Count: 2 } or PyTuple { Items.Count: 2 })
                Assert.Equal(new PyInt(Tritanium), Assert.Single(filtered.Entries).Key);
            else
                Assert.Empty(filtered.Entries);
        }
    }

    [PgFact]
    public async Task Market_money_parser_refuses_decimal_boundary_values_without_overflowing()
    {
        await using var r = await TradeRig.Create();
        var actor = await r.Actor("Decimal boundary buyer", 10000m);
        var seat = await SeatAsync(r, actor);
        var refusal = await Assert.ThrowsAsync<MachoWrappedException>(() => seat.Proxy.PlaceBuyOrder(Call(
            seat.Session, "PlaceBuyOrder", 1, new PyInt(r.Station.Id), new PyInt(Tritanium),
            new PyReal((double)decimal.MaxValue), new PyInt(1), new PyInt(-1), new PyInt(1),
            new PyInt(90), PyBool.False, PyNone.Instance)).AsTask());
        var (label, arguments) = UserError(refusal);
        Assert.Equal("CustomInfo", label);
        Assert.Equal("That price is not a valid order price.", Assert.IsType<PyStr>(Field(arguments, "info")).Value);
        Assert.Empty((await r.Book.BookAsync(r.Station.RegionId, Tritanium, r.Now)).Bids);
    }

    [PgFact]
    public async Task Market_type_ids_outside_int32_are_refused_before_order_creation()
    {
        await using var r = await TradeRig.Create();
        var actor = await r.Actor("Out of range type buyer", 10000m);
        var seat = await SeatAsync(r, actor);
        var invalidType = new PyLong((long)int.MaxValue + 1);
        var invalidTypeAsReal = new PyReal(double.MaxValue);
        var overflowingFloatType = new PyReal((double)(1L << 32) + Tritanium);

        async Task AssertRefused(Task<PyValue> call)
        {
            var refusal = await Assert.ThrowsAsync<MachoWrappedException>(async () => await call);
            var (label, arguments) = UserError(refusal);
            Assert.Equal("CustomInfo", label);
            Assert.Equal("One of the market values is outside the supported range.", Assert.IsType<PyStr>(Field(arguments, "info")).Value);
        }

        await AssertRefused(seat.Proxy.PlaceBuyOrder(Call(
            seat.Session, "PlaceBuyOrder", 2, new PyInt(r.Station.Id), invalidType, new PyReal(5),
            new PyInt(1), new PyInt(-1), new PyInt(1), new PyInt(90), PyBool.False, PyNone.Instance)).AsTask());
        await AssertRefused(seat.Proxy.PlaceBuyOrder(Call(
            seat.Session, "PlaceBuyOrder", 6, new PyInt(r.Station.Id), overflowingFloatType, new PyReal(5),
            new PyInt(1), new PyInt(-1), new PyInt(1), new PyInt(90), PyBool.False, PyNone.Instance)).AsTask());
        await AssertRefused(seat.Proxy.PlaceBuyOrder(Call(
            seat.Session, "PlaceBuyOrder", 4, new PyInt(r.Station.Id), new PyReal(Tritanium + 0.5), new PyReal(5),
            new PyInt(1), new PyInt(-1), new PyInt(1), new PyInt(90), PyBool.False, PyNone.Instance)).AsTask());
        await AssertRefused(seat.Proxy.PlaceBuyOrder(Call(
            seat.Session, "PlaceBuyOrder", 5, new PyInt(r.Station.Id), invalidTypeAsReal, new PyReal(5),
            new PyInt(1), new PyInt(-1), new PyInt(1), new PyInt(90), PyBool.False, PyNone.Instance)).AsTask());
        Assert.Empty(Assert.IsType<PyList>(await seat.Proxy.BuyMultipleItems(Call(
            seat.Session, "BuyMultipleItems", 3, new PyInt(r.Station.Id),
            new PyList([new PyDict([
                new KeyValuePair<PyValue, PyValue>(new PyStr("typeID"), invalidType),
                new KeyValuePair<PyValue, PyValue>(new PyStr("quantity"), new PyInt(1)),
                new KeyValuePair<PyValue, PyValue>(new PyStr("price"), new PyReal(5)),
            ])]), PyBool.False))).Items);
        Assert.Empty(Assert.IsType<PyList>(await seat.Proxy.BuyMultipleItems(Call(
            seat.Session, "BuyMultipleItems", 6, new PyInt(r.Station.Id),
            new PyList([new PyDict([
                new KeyValuePair<PyValue, PyValue>(new PyStr("typeID"), invalidTypeAsReal),
                new KeyValuePair<PyValue, PyValue>(new PyStr("quantity"), new PyInt(1)),
                new KeyValuePair<PyValue, PyValue>(new PyStr("price"), new PyReal(5)),
            ])]), PyBool.False))).Items);
        Assert.Empty((await r.Book.BookAsync(r.Station.RegionId, Tritanium, r.Now)).Bids);
    }

    [PgFact]
    public async Task Buy_multi_returns_an_order_for_each_requested_line()
    {
        await using var r = await TradeRig.Create();
        var actor = await r.Actor("Bounded Multi Buyer");
        var seat = await SeatAsync(r, actor);
        var entries = new PyList(Enumerable.Repeat(Line(Tritanium, 1, 10), 501).ToArray());

        var result = Assert.IsType<PyList>(await seat.Proxy.BuyMultipleItems(
            Call(seat.Session, "BuyMultipleItems", 3, new PyInt(r.Station.Id), entries, PyBool.False)));

        Assert.Equal(501, result.Items.Count);
        var orders = result.Items.Select(Fields).ToArray();
        Assert.Equal(501, orders.Select(row => Num(Field(row, "orderID"))).Distinct().Count());
        Assert.All(orders, row => Assert.Equal(1, Num(Field(row, "volRemaining"))));
        Assert.Empty((await r.Book.BookAsync(r.Station.RegionId, Tritanium, r.Now)).Bids);
    }

    [PgFact]
    public async Task Buy_multi_skips_invalid_lines_and_preserves_valid_orders()
    {
        await using var rig = await TradeRig.Create();
        var actor = await rig.Actor(10_000m);
        var seat = await SeatAsync(rig, actor);
        var entries = new PyList([
            new PyStr("not-an-order"),
            Line(Tritanium, -1, 10),
            Line(Tritanium, 1, 10, minVolume: -1),
        ]);

        var result = Assert.IsType<PyList>(await seat.Proxy.BuyMultipleItems(
            Call(seat.Session, "BuyMultipleItems", 3, new PyInt(rig.Station.Id), entries, PyBool.False)));

        var order = Fields(Assert.Single(result.Items));
        Assert.Equal(1, Num(Field(order, "volRemaining")));
        Assert.Empty((await rig.Book.BookAsync(rig.Station.RegionId, Tritanium, rig.Now)).Bids);
        Assert.Empty(Assert.IsType<PyList>(await seat.Proxy.BuyMultipleItems(
            Call(seat.Session, "BuyMultipleItems", 4, new PyInt(rig.Station.Id), PyNone.Instance, PyBool.False))).Items);
    }

    [PgFact]
    public async Task Multi_sell_matches_the_empty_response_and_refuses_missing_item_details()
    {
        await using var r = await TradeRig.Create();
        var actor = await r.Actor("Malformed Multi Seller");
        var seat = await SeatAsync(r, actor);

        Assert.Equal(PyBool.False, await seat.Proxy.PlaceMultiSellOrder(
            Call(seat.Session, "PlaceMultiSellOrder", 3, new PyStr("not-a-list"), PyBool.False,
                new PyInt(1), PyNone.Instance)));

        var itemId = await r.Stock(actor, 2);
        var validLine = Py.KeyVal(
            ("stationID", new PyInt(r.Station.Id)), ("typeID", new PyInt(Tritanium)),
            ("itemID", new PyLong(itemId)), ("quantity", new PyInt(1)), ("price", new PyReal(10)));
        var mixedRefusal = await Assert.ThrowsAsync<MachoWrappedException>(() => seat.Proxy.PlaceMultiSellOrder(
            Call(seat.Session, "PlaceMultiSellOrder", 4, new PyList([validLine, new PyStr("not-an-order")]),
                PyBool.False, new PyInt(1), PyNone.Instance)).AsTask());
        var (label, arguments) = UserError(mixedRefusal);
        Assert.Equal("CustomInfo", label);
        Assert.Equal(new PyStr("Sell order request is missing required item details."), Field(arguments, "info"));
        Assert.Equal(r.Station.Id, (await r.Items.GetAsync(itemId))!.LocationId);
    }

    [PgFact]
    public async Task Multi_sell_can_split_one_stack_across_two_lines()
    {
        await using var rig = await TradeRig.Create();
        var seller = await rig.Actor(100_000m);
        var seat = await SeatAsync(rig, seller);
        var itemId = await rig.Stock(seller, 2);
        var line = SellLine(rig, itemId, 10, 1);

        Assert.Equal(PyBool.True, await seat.Proxy.PlaceMultiSellOrder(
            Call(seat.Session, "PlaceMultiSellOrder", 5, new PyList([line, line]), PyBool.False,
                new PyInt(1), PyNone.Instance)));

        Assert.Equal(2, (await rig.Trading.OwnerOrdersAsync(seller, false, false)).Count);
    }

    [PgFact]
    public async Task Buy_multi_fills_available_quantity_without_posting_the_rest()
    {
        // V24 BuyMulti iterates the orders returned by BuyMultipleItems; duration-zero requests only take matching sellers.
        await using var r=await TradeRig.Create();
        var actor=await r.Actor("Multi Buyer");
        var seat=await SeatAsync(r,actor);
        await r.Book.SeedNpcAsync([new("ask",Tritanium,false,10,100,32767,MarketLocation.From(r.Station),r.Now)]);
        var created=await seat.Proxy.BuyMultipleItems(Call(seat.Session,"BuyMultipleItems",3,new PyInt(r.Station.Id),
            new PyList([Line(Tritanium,5,10),Line(Tritanium,4,9)]),PyBool.False));
        var rows=Assert.IsType<PyList>(Received(created));
        Assert.Equal(2,rows.Items.Count);
        var returnedOrders=rows.Items.Select(row => Fields(row)).ToArray();
        Assert.Equal(new long[] { 5, 4 },returnedOrders.Select(row => Convert.ToInt64(Num(Field(row,"volEntered")))));
        Assert.Equal(new long[] { 0, 4 },returnedOrders.Select(row => Convert.ToInt64(Num(Field(row,"volRemaining")))));
        Assert.Empty((await r.Book.BookAsync(r.Station.RegionId,Tritanium,r.Now)).Bids);
        Assert.Equal(9950m,(await r.WalletStore.GetAsync(actor))!.Isk);
        Assert.NotEmpty(seat.Sink.Packets);
        var packet = Assert.IsType<PyObject>(Assert.Single(
            seat.Sink.Packets, packet => NotificationName(packet) == "OnOwnOrdersChanged"));
        var notice=NotificationPayload(packet);
        var notifiedOrders=Assert.IsType<PyList>(notice.Items[0]).Items.Select(Fields).ToArray();
        Assert.Equal("Expiry",JsSemantics.PlainText(notice.Items[1]));
        Assert.Equal(new PyInt(0),notice.Items[2]);
        Assert.Equal(returnedOrders.Select(row => Convert.ToInt64(Num(Field(row,"orderID")))),
            notifiedOrders.Select(row => Convert.ToInt64(Num(Field(row,"orderID")))));
        Assert.Equal(new long[] { 0, 4 },notifiedOrders.Select(row => Convert.ToInt64(Num(Field(row,"volRemaining")))));
        Assert.Equal(95,(await r.Book.BookAsync(r.Station.RegionId,Tritanium,r.Now)).Asks.Single().VolumeRemaining);
    }

    [PgFact]
    public async Task Buy_multi_rolls_back_filled_lines_when_a_later_line_cannot_be_funded()
    {
        await using var r=await TradeRig.Create();
        var actor=await r.Actor("Multi Buyer");
        var seat=await SeatAsync(r,actor);
        await r.Book.SeedNpcAsync([
            new("ask-tritanium",Tritanium,false,10,10,32767,MarketLocation.From(r.Station),r.Now),
            new("ask-pyerite-high",35,false,100,100,32767,MarketLocation.From(r.Station),r.Now),
            new("ask-pyerite-low",35,false,1,20,32767,MarketLocation.From(r.Station),r.Now)]);

        await Assert.ThrowsAsync<MachoWrappedException>(() => seat.Proxy.BuyMultipleItems(Call(seat.Session,"BuyMultipleItems",77,
            new PyInt(r.Station.Id),new PyList([Line(Tritanium,10,10),Line(35,100,100)]),PyBool.False)).AsTask());
        Assert.Equal(10000m,(await r.WalletStore.GetAsync(actor))!.Isk);
        Assert.Empty((await r.Book.BookAsync(r.Station.RegionId,Tritanium,r.Now)).Bids);
        Assert.Empty((await r.Book.BookAsync(r.Station.RegionId,35,r.Now)).Bids);
        Assert.Equal(10,(await r.Book.BookAsync(r.Station.RegionId,Tritanium,r.Now)).Asks.Single().VolumeRemaining);
        Assert.Empty(seat.Sink.Packets);

        var result=await seat.Proxy.BuyMultipleItems(Call(seat.Session,"BuyMultipleItems",77,
            new PyInt(r.Station.Id),new PyList([Line(Tritanium,10,10),Line(35,20,1)]),PyBool.False));
        var immediateOrders=Assert.IsType<PyList>(Received(result)).Items.Select(Fields).ToArray();
        Assert.Equal(new long[] { 0, 0 },immediateOrders.Select(row => Convert.ToInt64(Num(Field(row,"volRemaining")))));
        Assert.Equal(9880m,(await r.WalletStore.GetAsync(actor))!.Isk);
        Assert.Empty((await r.Book.BookAsync(r.Station.RegionId,Tritanium,r.Now)).Bids);
        Assert.Empty((await r.Book.BookAsync(r.Station.RegionId,35,r.Now)).Bids);
        Assert.Empty((await r.Book.BookAsync(r.Station.RegionId,Tritanium,r.Now)).Asks);
        var remainingAsk=Assert.Single((await r.Book.BookAsync(r.Station.RegionId,35,r.Now)).Asks);
        Assert.Equal(100,remainingAsk.VolumeRemaining);
        Assert.Equal(100m,remainingAsk.Price);
    }

    [PgFact]
    public async Task Place_buy_order_with_no_matches_refuses_and_keeps_the_wallet_and_book_unchanged()
    {
        await using var r=await TradeRig.Create();
        var actor=await r.Actor("Quick Buyer",10000m);
        var seat=await SeatAsync(r,actor);
        var refusal=await Assert.ThrowsAsync<MachoWrappedException>(()=>seat.Proxy.PlaceBuyOrder(Call(seat.Session,"PlaceBuyOrder",1,
            new PyInt(r.Station.Id),new PyInt(Tritanium),new PyReal(9),new PyInt(4),new PyInt(-1),new PyInt(1),
            new PyInt(0),PyBool.False,PyNone.Instance)).AsTask());
        var (label,arguments)=UserError(refusal);
        Assert.Equal("CustomInfo",label);
        Assert.Equal("No matching sell orders were available at the requested price.",Assert.IsType<PyStr>(Field(arguments,"info")).Value);
        Assert.Equal(10000m,(await r.WalletStore.GetAsync(actor))!.Isk);
        Assert.Empty((await r.Book.BookAsync(r.Station.RegionId,Tritanium,r.Now)).Bids);
        Assert.Empty(seat.Sink.Packets);
    }

    [PgFact]
    public async Task Plex_sell_is_refused_for_another_type_and_a_plex_line_rests_and_its_price_can_be_modified()
    {
        // PlacePlexSellOrder (the client's SellPlex) and ModifyPlexCharOrder (the ModifyCharOrder path): the PLEX type only.
        await using var r = await TradeRig.Create();
        var actor = await r.Actor("Plex Seller", 10000m);
        var seat = await SeatAsync(r, actor);
        var stock = await PlexStockAsync(r, actor, 5);
        var refusal = await Assert.ThrowsAsync<MachoWrappedException>(() => seat.Proxy.PlacePlexSellOrder(Call(seat.Session, "PlacePlexSellOrder", 4,
            Py.KeyVal(("typeID", new PyInt(Tritanium)), ("itemID", new PyLong(stock)), ("price", new PyReal(12)), ("quantity", new PyInt(5)), ("stationID", new PyInt(r.Station.Id))),
            PyBool.False, new PyInt(90), PyNone.Instance)).AsTask());
        Assert.Equal("CustomInfo", refusal.Error.UserErrorMessage);
        // a corporate PLEX sell takes the corporate path like any item (no personal-market refusal); the stock is the seat's own, so the path refuses it
        var corporate = await Assert.ThrowsAsync<MachoWrappedException>(() => seat.Proxy.PlacePlexSellOrder(Call(seat.Session, "PlacePlexSellOrder", 5,
            Py.KeyVal(("typeID", new PyInt(Plex)), ("itemID", new PyLong(stock)), ("price", new PyReal(12)), ("quantity", new PyInt(5)), ("stationID", new PyInt(r.Station.Id))),
            PyBool.True, new PyInt(90), PyNone.Instance)).AsTask());
        Assert.Equal("CustomInfo", corporate.Error.UserErrorMessage);

        var placed = await seat.Proxy.PlacePlexSellOrder(Call(seat.Session, "PlacePlexSellOrder", 6,
            Py.KeyVal(("typeID", new PyInt(Plex)), ("itemID", new PyLong(stock)), ("price", new PyReal(12)), ("quantity", new PyInt(5)), ("stationID", new PyInt(r.Station.Id))),
            PyBool.False, new PyInt(90), PyNone.Instance));
        Assert.Equal(PyBool.True, placed);
        var order = Assert.Single((await r.Book.BookAsync(r.Station.RegionId, Plex, r.Now)).Asks);
        r.Now += MarketRules.ModificationDelayMs;
        Assert.Equal(PyNone.Instance, await seat.Proxy.ModifyPlexCharOrder(Call(seat.Session, "ModifyPlexCharOrder", 7, new PyLong(order.Id), new PyReal(13),
            PyBool.False, new PyInt(r.Station.Id), new PyInt(r.Station.SolarSystemId), new PyReal(12), new PyInt(-1), new PyInt(5),
            new PyLong(Py.FileTimeFromUnixMs(order.IssuedMs)))));
        Assert.Equal(13m, (await r.Book.BookAsync(r.Station.RegionId, Plex, r.Now)).Asks.Single().Price);
        // A resting sell first updates its own-order and hangar caches, then the price modification updates the own-order cache.
        Assert.Equal(2, seat.Sink.Packets.Count(packet => NotificationName(packet)=="OnOwnOrdersChanged"));
        var stockChange=Assert.Single(seat.Sink.Packets,packet => NotificationName(packet)=="OnItemChange");
        var stockChangeArgs=NotificationPayload(stockChange);
        Assert.Equal(stock,Convert.ToInt64(Num(Assert.IsType<PyPackedRow>(stockChangeArgs.Items[0]).Values[0])));
        Assert.Equal(r.Station.Id,Convert.ToInt64(Num(Assert.IsType<PyDict>(stockChangeArgs.Items[1]).Entries
            .Single(entry => Convert.ToInt32(Num(entry.Key))==3).Value)));
    }

    [PgFact]
    public async Task A_fee_quote_that_differs_is_the_client_label_with_both_percentages()
    {
        // sellMulti.py:456 raises MktBrokersFeeUnexpected2 with actualBrokerFeePerc (100 x the rate) and expectedBrokerFeePercentage (the quote).
        await using var r = await TradeRig.Create();
        var actor = await r.Actor("Quote Seller");
        var seat = await SeatAsync(r, actor);
        var item = await r.Stock(actor, 5);
        var refusal = await Assert.ThrowsAsync<MachoWrappedException>(() => seat.Proxy.PlaceMultiSellOrder(Call(seat.Session, "PlaceMultiSellOrder", 8,
            new PyList([Py.KeyVal(("typeID", new PyInt(Tritanium)), ("itemID", new PyLong(item)), ("price", new PyReal(20)), ("quantity", new PyInt(5)),
                ("stationID", new PyInt(r.Station.Id)))]),
            PyBool.False, new PyInt(90), new PyReal(0.01))).AsTask());
        var (label, arguments) = UserError(refusal);
        Assert.Equal("MktBrokersFeeUnexpected2", label);
        Assert.Equal(3.0, Num(Field(arguments, "actualBrokerFeePerc")), 6);
        Assert.Equal(0.01, Num(Field(arguments, "expectedBrokerFeePercentage")), 6);
        Assert.Empty(seat.Sink.Packets);
    }

    [PgFact]
    public async Task A_minimum_volume_above_the_quantity_is_the_label_without_arguments()
    {
        // marketsvc.py:264-265 raises MktInvalidMinVolumeCannotExceedQuantity; the server sends the same label.
        await using var r = await TradeRig.Create();
        var actor = await r.Actor("Minimum Buyer", 100000m);
        var seat = await SeatAsync(r, actor);
        var refusal = await Assert.ThrowsAsync<MachoWrappedException>(() => seat.Proxy.PlaceBuyOrder(Call(seat.Session, "PlaceBuyOrder", 9,
            new PyInt(r.Station.Id), new PyInt(Tritanium), new PyReal(10), new PyInt(5), new PyInt(-1), new PyInt(6), new PyInt(0), PyBool.False)).AsTask());
        var (label, arguments) = UserError(refusal);
        Assert.Equal("MktInvalidMinVolumeCannotExceedQuantity", label);
        Assert.Empty(arguments.Entries);
    }

    [PgFact]
    public async Task Npc_or_missing_corporation_market_orders_return_an_empty_rowset()
    {
        await using var r = await TradeRig.Create();
        var actor = await r.Actor("NPC corporation market viewer");
        var seat = await SeatAsync(r, actor);

        var rows = Assert.IsType<PyObject>(Received(await seat.Proxy.GetCorporationOrders(
            Call(seat.Session, "GetCorporationOrders", 11))));
        Assert.Empty(Assert.IsType<PyList>(Field(Fields(rows), "lines")).Items);
    }

    [PgFact]
    public async Task Corporation_market_orders_require_the_persisted_accountant_role()
    {
        await using var r = await TradeRig.Create();
        var ceo = await r.Actor("Market orders CEO", 10000000m);
        var corp = await r.Corporations.CreateAsync(ceo, new("Order Access", "ORDR", "", "", 0), "corporation");
        var member = await r.Actor("Market orders member", 10000000m);
        var invitation = await r.Corporations.CreateInvitationAsync(member, corp.Id, ceo);
        await r.Corporations.RespondAsync(member, invitation.ApplicationId, 2, "", "");
        var seat = await SeatAsync(r, member);

        var error = await Assert.ThrowsAsync<MachoWrappedException>(async () =>
            await seat.Proxy.GetCorporationOrders(Call(seat.Session, "GetCorporationOrders", 11)));

        var (label, arguments) = UserError(error);
        Assert.Equal("CrpAccessDenied", label);
        var reason = Assert.IsType<PyTuple>(Field(arguments, "reason"));
        Assert.Equal<PyValue>([new PyInt(101), new PyStr("UI/Corporations/AccessRestrictions/InsufficientRoles")], reason.Items);
    }

    [PgFact]
    public async Task Market_order_history_includes_corporation_rows_for_the_persisted_accountant_with_stale_session_roles()
    {
        await using var r = await TradeRig.Create();
        var (founder, corporationId, npcCorporationId) = await CorporationHistoryAsync(r);
        var accountant = await JoinHistoryCorporationAsync(r, founder, corporationId, "Market history accountant", CorporationRoles.Accountant);
        var seat = await SeatAsync(r, accountant);
        seat.Session.Set("corpid", new PyLong(npcCorporationId));
        seat.Session.Set("corprole", new PyLong(CorporationRoles.Trader));
        await CompleteBuyOrderAsync(seat, false, 60);

        var rows = MarketHistoryRows(await seat.Proxy.GetMarketOrderHistory(Call(seat.Session, "GetMarketOrderHistory", 62)));

        Assert.Equal(2, rows.Count);
        var personal = Assert.Single(rows, row => Num(row.Items[14]) == 0);
        var corporation = Assert.Single(rows, row => Num(row.Items[14]) == 1);
        Assert.Equal(accountant, (long)Num(personal.Items[2]));
        Assert.Equal(Tritanium, (int)Num(personal.Items[1]));
        Assert.Equal(Tritanium, (int)Num(corporation.Items[1]));
        Assert.Equal(1006, (int)Num(corporation.Items[18]));
        Assert.NotEqual(0, Num(personal.Items[19]));
        Assert.NotEqual(0, Num(corporation.Items[19]));
        Assert.Equal(21, personal.Items.Count);
        Assert.Equal(21, corporation.Items.Count);
    }

    [PgFact]
    public async Task Market_order_history_hides_corporation_rows_from_plain_and_trader_only_members_despite_stale_accountant_session_role()
    {
        await using var r = await TradeRig.Create();
        var (founder, corporationId, _) = await CorporationHistoryAsync(r);
        var plain = await JoinHistoryCorporationAsync(r, founder, corporationId, "Market history plain member");
        var trader = await JoinHistoryCorporationAsync(r, founder, corporationId, "Market history trader", CorporationRoles.Trader);
        var plainSeat = await SeatAsync(r, plain);
        var traderSeat = await SeatAsync(r, trader);
        foreach (var seat in new[] { plainSeat, traderSeat })
        {
            seat.Session.Set("corpid", new PyLong(corporationId));
            seat.Session.Set("corprole", new PyLong(CorporationRoles.Accountant));
        }
        await CompleteBuyOrderAsync(plainSeat, false, 70);
        await CompleteBuyOrderAsync(traderSeat, false, 80);

        foreach (var (seat, actor, callId) in new[] { (plainSeat, plain, 72L), (traderSeat, trader, 82L) })
        {
            var row = Assert.Single(MarketHistoryRows(await seat.Proxy.GetMarketOrderHistory(Call(seat.Session, "GetMarketOrderHistory", callId))));
            Assert.Equal(actor, (long)Num(row.Items[2]));
            Assert.Equal(Tritanium, (int)Num(row.Items[1]));
            Assert.Equal(0, Num(row.Items[14]));
            Assert.NotEqual(0, Num(row.Items[19]));
            Assert.Equal(21, row.Items.Count);
        }
    }

    [PgFact]
    public async Task Market_order_history_does_not_restore_a_former_corporation_from_stale_session_attributes()
    {
        await using var r = await TradeRig.Create();
        var (founder, corporationId, npcCorporationId) = await CorporationHistoryAsync(r);
        var former = await JoinHistoryCorporationAsync(r, founder, corporationId, "Market history former member");
        var seat = await SeatAsync(r, former);
        await CompleteBuyOrderAsync(seat, false, 90);
        await r.Corporations.LeaveAsync(former, npcCorporationId);
        seat.Session.Set("corpid", new PyLong(corporationId));
        seat.Session.Set("corprole", new PyLong(CorporationRoles.Accountant));

        var row = Assert.Single(MarketHistoryRows(await seat.Proxy.GetMarketOrderHistory(Call(seat.Session, "GetMarketOrderHistory", 92))));

        Assert.Equal(former, (long)Num(row.Items[2]));
        Assert.Equal(Tritanium, (int)Num(row.Items[1]));
        Assert.Equal(0, Num(row.Items[14]));
        Assert.NotEqual(0, Num(row.Items[19]));
        Assert.Equal(21, row.Items.Count);
    }

    [PgFact]
    public async Task Market_order_history_rechecks_access_for_role_changes_in_the_same_session()
    {
        await using var r = await TradeRig.Create();
        var (founder, corporationId, _) = await CorporationHistoryAsync(r);
        var character = await JoinHistoryCorporationAsync(r, founder, corporationId, Guid.NewGuid().ToString("N")[..12]);
        var seat = await SeatAsync(r, character);
        var member = (await r.Corporations.MemberAsync(character))!;
        Task<PyValue> History(long callId) =>
            seat.Proxy.GetMarketOrderHistory(Call(seat.Session, "GetMarketOrderHistory", callId)).AsTask();

        var before = await History(1);
        Assert.Equal("always", JsSemantics.PlainText(Field(CacheDetails(before), "versionCheck")));
        Assert.Empty(MarketHistoryRows(before));

        await r.Corporations.UpdateMemberAsync(founder, member with { Masks = new RoleMasks(CorporationRoles.Accountant) });
        Assert.Single(MarketHistoryRows(await History(2)));

        await r.Corporations.UpdateMemberAsync(founder, member);
        Assert.Empty(MarketHistoryRows(await History(3)));
    }

    [PgFact]
    public async Task Personal_and_corporation_orders_have_exportable_columns_and_the_issuing_character()
    {
        // GetCorporationOrders rows: keyID is the division (accountKey), not 1000 (G1). quote.py:442-443 names the division from it.
        await using var r = await TradeRig.Create();
        var actor = await r.Actor("Division Trader", 10000000m);
        var corp = await r.Corporations.CreateAsync(actor, new("Orbital Works", "ORBIT", "", "", 0), "corporation");
        await using (var c = await r.Source.OpenConnectionAsync())
        await using (var tx = await c.BeginTransactionAsync())
        {
            await r.Wallets.TransferAsync(c, tx, new WalletAccount(actor), new WalletAccount(corp.Id, 1006), 1000m, 10, "Deposit", r.Now, "deposit", "test");
            await tx.CommitAsync();
        }
        await r.Corporations.SetAccountKeyAsync(actor, 1006);
        await r.Book.SeedNpcAsync([new("ask", Tritanium, false, 10, 1, 32767, MarketLocation.From(r.Station), r.Now)]);
        var seat = await SeatAsync(r, actor);
        await seat.Proxy.PlaceBuyOrder(Call(seat.Session, "PlaceBuyOrder", 10, new PyInt(r.Station.Id), new PyInt(Tritanium), new PyReal(5),
            new PyInt(2), new PyInt(-1), new PyInt(1), new PyInt(90), PyBool.True, PyNone.Instance));
        await seat.Proxy.PlaceBuyOrder(Call(seat.Session, "PlaceBuyOrder", 11, new PyInt(r.Station.Id), new PyInt(Tritanium), new PyReal(6),
            new PyInt(2), new PyInt(-1), new PyInt(1), new PyInt(90), PyBool.False, PyNone.Instance));

        AssertOrderRow(await seat.Proxy.GetCorporationOrders(Call(seat.Session, "GetCorporationOrders", 12)), 1, 1006);
        AssertOrderRow(await seat.Proxy.GetCharOrders(Call(seat.Session, "GetCharOrders", 13)), 0, 1000);

        void AssertOrderRow(PyValue value, int isCorp, int walletKey)
        {
            var fields = Fields(Received(value));
            Assert.Equal(new PyToken("blue.DBRow"), Field(fields, "RowClass"));
            var columns = Assert.IsType<PyList>(Field(fields, "columns")).Items.Select(JsSemantics.PlainText).ToArray();
            var descriptor = Descriptor.FromHeader(Field(fields, "header"));
            Assert.Equal(columns, descriptor.Columns.Select(column => column.Name));
            var line = Assert.IsType<PyTuple>(Assert.Single(Assert.IsType<PyList>(Field(fields, "lines")).Items));
            Assert.Equal(columns.Length, line.Items.Count);
            Assert.Equal(actor, Num(line.Items[Array.IndexOf(columns, "charID")]));
            Assert.Equal(new PyInt(walletKey), line.Items[Array.IndexOf(columns, "keyID")]);
            Assert.Equal(new PyInt(isCorp), line.Items[Array.IndexOf(columns, "isCorp")]);
        }
    }

    [PgFact]
    public async Task Character_transactions_list_the_personal_fills_newest_first_and_honour_fromDate()
    {
        // CharGetTransactions (EVE.js 6582) feeds marketSvc.py:52-64: buyerID and sellerID name the characters, accountID the division of the viewer.
        await using var r = await TradeRig.Create();
        var actor = await r.Actor("Ledger Keeper", 100000m);
        var seat = await SeatAsync(r, actor);
        await r.Book.SeedNpcAsync([new("ask", Tritanium, false, 10, 100, 32767, MarketLocation.From(r.Station), r.Now)]);
        await seat.Proxy.BuyMultipleItems(Call(seat.Session, "BuyMultipleItems", 12, new PyInt(r.Station.Id), new PyList([Line(Tritanium, 2, 10)]), PyBool.False));
        r.Now += 60_000;
        await seat.Proxy.BuyMultipleItems(Call(seat.Session, "BuyMultipleItems", 13, new PyInt(r.Station.Id), new PyList([Line(Tritanium, 3, 10)]), PyBool.False));
        var all = Assert.IsType<PyList>(Received(await seat.Proxy.CharGetTransactions(Call(seat.Session, "CharGetTransactions", 14, PyNone.Instance)))).Items;
        Assert.Equal(2, all.Count);
        var newest = Fields(all[0]);
        var oldest = Fields(all[1]);
        Assert.Equal((double)(3), Num(Field(newest, "quantity")));
        Assert.Equal((double)(2), Num(Field(oldest, "quantity")));
        Assert.Equal((double)(actor), Num(Field(newest, "buyerID")));
        Assert.Equal(Field(newest, "buyerAccountID"), Field(newest, "accountID"));
        Assert.Equal((double)(Tritanium), Num(Field(newest, "typeID")));
        Assert.Equal(10, Num(Field(newest, "price")));
        var cutoff = Py.FileTimeFromUnixMs(r.Now - 30_000);
        var recent = Assert.IsType<PyList>(Received(await seat.Proxy.CharGetTransactions(Call(seat.Session, "CharGetTransactions", 15, new PyLong(cutoff))))).Items;
        Assert.Single(recent);
    }

    [PgFact]
    public async Task Character_transactions_default_to_thirty_days_and_keep_an_explicit_earlier_date()
    {
        await using var r = await TradeRig.Create();
        var actor = await r.Actor("Fixture 1", 100000m);
        var seat = await SeatAsync(r, actor);
        await r.Book.SeedNpcAsync([new("ask", Tritanium, false, 10, 100, 32767, MarketLocation.From(r.Station), r.Now)]);
        await seat.Proxy.BuyMultipleItems(Call(seat.Session, "BuyMultipleItems", 1, new PyInt(r.Station.Id), new PyList([Line(Tritanium, 2, 10)]), PyBool.False));
        var beforeOldFill = Py.FileTimeFromUnixMs(r.Now - 1);
        r.Now += 1;
        await seat.Proxy.BuyMultipleItems(Call(seat.Session, "BuyMultipleItems", 2, new PyInt(r.Station.Id), new PyList([Line(Tritanium, 3, 10)]), PyBool.False));
        r.Now += 30L * 24 * 60 * 60 * 1000;
        var recent = Assert.IsType<PyList>(Received(await seat.Proxy.CharGetTransactions(Call(seat.Session, "CharGetTransactions", 3, PyNone.Instance))));
        Assert.Equal(3d, Num(Field(Fields(Assert.Single(recent.Items)), "quantity")));
        var explicitDate = Assert.IsType<PyList>(Received(await seat.Proxy.CharGetTransactions(Call(seat.Session, "CharGetTransactions", 4, new PyLong(beforeOldFill)))));
        Assert.Equal(2, explicitDate.Items.Count);
    }

    [PgFact]
    public async Task A_seller_sees_the_sale_in_its_own_transactions()
    {
        // The seller side of a fill: sellerID is the character, buyerID the NPC corporation that owns the station's bid.
        await using var r = await TradeRig.Create();
        var actor = await r.Actor("Seller", 0m);
        var seat = await SeatAsync(r, actor);
        var item = await r.Stock(actor, 4);
        await r.Book.SeedNpcAsync([new("bid", Tritanium, true, 9, 100, 32767, MarketLocation.From(r.Station), r.Now)]);
        await seat.Proxy.PlaceMultiSellOrder(Call(seat.Session, "PlaceMultiSellOrder", 16,
            new PyList([Py.KeyVal(("typeID", new PyInt(Tritanium)), ("itemID", new PyLong(item)), ("price", new PyReal(9)), ("quantity", new PyInt(4)),
                ("stationID", new PyInt(r.Station.Id)))]), PyBool.False, new PyInt(0), PyNone.Instance));
        var row = Fields(Assert.Single(Assert.IsType<PyList>(Received(await seat.Proxy.CharGetTransactions(Call(seat.Session, "CharGetTransactions", 17, PyNone.Instance)))).Items));
        Assert.Equal((double)(actor), Num(Field(row, "sellerID")));
        Assert.Equal((double)(4), Num(Field(row, "quantity")));
        Assert.Equal(Field(row, "sellerAccountID"), Field(row, "accountID"));
        Assert.NotEqual(new PyInt(actor), Field(row, "buyerID"));
    }

    [PgFact]
    public async Task Corporation_transactions_show_the_division_fills_to_an_accountant_and_refuse_a_member_without_the_right()
    {
        // CorpGetTransactions (EVE.js 6601, 6616-6631): the accountant reads every division; a member without the right gets CrpAccessDenied (101).
        await using var r = await TradeRig.Create();
        var actor = await r.Actor("Books Keeper", 10000000m);
        var corp = await r.Corporations.CreateAsync(actor, new("Orbital Works", "ORBIT", "", "", 0), "corporation");
        await using (var c = await r.Source.OpenConnectionAsync())
        await using (var tx = await c.BeginTransactionAsync())
        {
            await r.Wallets.TransferAsync(c, tx, new WalletAccount(actor), new WalletAccount(corp.Id, 1006), 1000m, 10, "Deposit", r.Now, "deposit", "test");
            await tx.CommitAsync();
        }
        await r.Corporations.SetAccountKeyAsync(actor, 1006);
        await r.Book.SeedNpcAsync([new("ask", Tritanium, false, 10, 100, 32767, MarketLocation.From(r.Station), r.Now)]);
        var seat = await SeatAsync(r, actor);
        await seat.Proxy.BuyMultipleItems(Call(seat.Session, "BuyMultipleItems", 18, new PyInt(r.Station.Id), new PyList([Line(Tritanium, 5, 10)]), PyBool.True));
        var rows = Assert.IsType<PyList>(Received(await seat.Proxy.CorpGetTransactions(Call(seat.Session, "CorpGetTransactions", 19, PyNone.Instance, new PyInt(1006))))).Items;
        var row = Fields(Assert.Single(rows));
        Assert.Equal(Field(row, "buyerAccountID"), Field(row, "accountID"));
        Assert.Equal((double)(1006), Num(Field(row, "keyID")));
        Assert.Equal(actor, (long)Num(Field(row, "buyerID")));

        // a character outside the corporation (its NPC corporation) has no division read right
        var outsider = await SeatAsync(r, await r.Actor("Outsider"), 102);
        var denied = await Assert.ThrowsAsync<MachoWrappedException>(() => outsider.Proxy.CorpGetTransactions(Call(outsider.Session, "CorpGetTransactions", 20, PyNone.Instance, new PyInt(1006))).AsTask());
        Assert.Equal("CrpAccessDenied", UserError(denied).Label);
    }

    [PgFact]
    public async Task A_modification_on_a_stale_view_is_a_refusal_that_changes_nothing()
    {
        // ModifyCharOrder (the client's oldPrice and issueDate, marketsvc.py:285-288): a stale view is a refusal, and the price stays.
        await using var r = await TradeRig.Create();
        var actor = await r.Actor("Stale View", 10000m);
        var seat = await SeatAsync(r, actor);
        var placedAt = r.Now;
        await seat.Proxy.PlaceBuyOrder(Call(seat.Session, "PlaceBuyOrder", 20, new PyInt(r.Station.Id), new PyInt(Tritanium), new PyReal(5),
            new PyInt(2), new PyInt(-1), new PyInt(1), new PyInt(90), PyBool.False, PyNone.Instance));
        var order = Assert.Single((await r.Book.BookAsync(r.Station.RegionId, Tritanium, r.Now)).Bids);
        r.Now += MarketRules.ModificationDelayMs;
        var refusal = await Assert.ThrowsAsync<MachoWrappedException>(() => seat.Proxy.ModifyCharOrder(Call(seat.Session, "ModifyCharOrder", 21,
            new PyLong(order.Id), new PyReal(6), PyBool.True, new PyInt(r.Station.Id), new PyInt(r.Station.SolarSystemId), new PyReal(4), new PyInt(-1),
            new PyInt(2), new PyLong(Py.FileTimeFromUnixMs(placedAt)))).AsTask());
        Assert.Equal("CustomInfo", refusal.Error.UserErrorMessage);
        Assert.Equal(5m, (await r.Book.BookAsync(r.Station.RegionId, Tritanium, r.Now)).Bids.Single().Price);
        Assert.Empty(seat.Sink.Packets.Skip(1));
    }

    [PgFact]
    public async Task A_partial_fill_invalidates_a_price_change_quote_until_the_remaining_volume_is_confirmed()
    {
        await using var r = await TradeRig.Create();
        var buyer = await r.Actor(200_000m);
        var seller = await r.Actor();
        var seat = await SeatAsync(r, buyer);
        var posted = await r.Trading.PlaceAsync(r.Buy(buyer, 100, 1000, 90), "post-bid");
        var orderId = posted.OrderId!.Value;
        var quotedAt = r.Now;
        r.Now += MarketRules.ModificationDelayMs;
        var sale = await r.Trading.PlaceAsync(r.Sell(seller, await r.Stock(seller, 999), 100, 999), "partial-fill");
        Assert.Equal(999, sale.FilledQuantity);
        var balance = (await r.WalletStore.GetAsync(buyer))!.Isk;

        ServiceCall Modify(long callId, int volume) => Call(seat.Session, "ModifyCharOrder", callId,
            new PyLong(orderId), new PyReal(90), PyBool.True, new PyLong(r.Station.Id), new PyInt(r.Station.SolarSystemId),
            new PyReal(100), new PyInt(-1), new PyInt(volume), new PyLong(Py.FileTimeFromUnixMs(quotedAt)));
        var refusal = await Assert.ThrowsAsync<MachoWrappedException>(() => seat.Proxy.ModifyCharOrder(Modify(1, 1000)).AsTask());
        Assert.Equal("That order has changed since it was shown. Reload the orders and try again.",
            JsSemantics.PlainText(Field(UserError(refusal).Arguments, "info")));
        Assert.Equal(balance, (await r.WalletStore.GetAsync(buyer))!.Isk);
        Assert.Equal(100m, Assert.Single(await r.Trading.OwnerOrdersAsync(buyer, false, false)).Order.Price);

        Assert.Equal(PyNone.Instance, await seat.Proxy.ModifyCharOrder(Modify(2, 1)));
        Assert.Equal(balance-90m, (await r.WalletStore.GetAsync(buyer))!.Isk);
    }

    [PgFact]
    public async Task Identical_placements_with_distinct_call_ids_are_each_applied_immediately()
    {
        // Each client call is a separate intent; only a retry with the same CallID reuses its operation receipt.
        await using var r = await TradeRig.Create();
        var actor = await r.Actor("Repeater", 10000m);
        var seat = await SeatAsync(r, actor);
        Task<PyValue> Place(long callId) => seat.Proxy.PlaceBuyOrder(Call(seat.Session, "PlaceBuyOrder", callId, new PyInt(r.Station.Id), new PyInt(Tritanium),
            new PyReal(5), new PyInt(2), new PyInt(-1), new PyInt(1), new PyInt(90), PyBool.False, PyNone.Instance)).AsTask();
        await Place(30);
        var firstOrder = Assert.Single((await r.Book.BookAsync(r.Station.RegionId, Tritanium, r.Now)).Bids);
        await Place(31);
        var bids = (await r.Book.BookAsync(r.Station.RegionId, Tritanium, r.Now)).Bids;
        Assert.Equal(2, bids.Count);
        Assert.NotEqual(firstOrder.Id, bids[1].Id);
        var cancelled = bids[0];
        await seat.Proxy.CancelCharOrder(Call(seat.Session, "CancelCharOrder", 33, new PyLong(cancelled.Id)));
        await Place(34);
        var afterCancelAndPlace = (await r.Book.BookAsync(r.Station.RegionId, Tritanium, r.Now)).Bids;
        Assert.Equal(2, afterCancelAndPlace.Count);
        Assert.DoesNotContain(afterCancelAndPlace, order => order.Id == cancelled.Id);
    }
}
