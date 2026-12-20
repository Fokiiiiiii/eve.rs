using System.Diagnostics;
using Eve.Data;
using Eve.Dogma;
using Eve.Fitting;
using Eve.Inventory;
using Eve.Macho;
using Eve.Market;
using Eve.Marshal;
using Eve.Sde;
using Eve.Services;
using Eve.Universe;
using Eve.Wallet;
using Npgsql;

namespace Eve.Services.Station.Tests;

public sealed class RepairPgFactAttribute : FactAttribute
{
    public RepairPgFactAttribute() { if (Environment.GetEnvironmentVariable("EVE_PG_URL") is null) Skip = "EVE_PG_URL is not set"; }
}

internal sealed class RepairRig : IAsyncDisposable
{
    public const long Station = 60000011;
    public const long StationOwner = 1000002;
    public const int Rifter = 587;
    public const int Afterburner = 1447;
    public const long Character = 9411;

    private readonly string _wallets;
    private RepairRig(NpgsqlDataSource source, string items, string wallets, string modules, string market, PgItemStore itemStore, PgWalletStore wallet,
        WalletTransactions transactions, PgModuleStateStore moduleStore, AdjustedPriceStore priceStore, DogmaStatic statics, ItemTypeCatalog types, StationCatalog stations)
    {
        Source = source; _items = items; _wallets = wallets; _modules = modules; _market = market;
        Items = itemStore; Wallets = wallet; Transactions = transactions; Modules = moduleStore; Prices = priceStore; Statics = statics; Types = types; Stations = stations;
    }

    private readonly string _items;
    private readonly string _modules;
    private readonly string _market;

    public NpgsqlDataSource Source { get; }
    public PgItemStore Items { get; }
    public PgWalletStore Wallets { get; }
    public WalletTransactions Transactions { get; }
    public PgModuleStateStore Modules { get; }
    public AdjustedPriceStore Prices { get; }
    public DogmaStatic Statics { get; }
    public ItemTypeCatalog Types { get; }
    public StationCatalog Stations { get; }

    public static async Task<RepairRig> CreateAsync()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        var source = NpgsqlDataSource.Create(PgConnection.ToConnectionString(url));
        var id = Guid.NewGuid().ToString("N")[..10];
        var items = "rpi_" + id; var wallets = "rpw_" + id; var modules = "rpm_" + id; var market = "rpk_" + id;
        await PgItemStore.MigrateAsync(source, items);
        await PgWalletStore.MigrateAsync(source, wallets);
        await PgModuleStateStore.MigrateAsync(source, modules);
        await MarketStore.MigrateAsync(source, market);
        var sde = new SdeReader(source);
        var statics = await DogmaStatic.LoadAsync(sde);
        var stations = new StationCatalog([new Eve.Universe.Station(Station, 1531, "Repair Station", StationOwner, "Owner", null, "", 0, 0, 30000142, "Jita", 20000020, "Kimotoro", 10000002, "The Forge", 0.9, 0.05, 4)]);
        return new RepairRig(source, items, wallets, modules, market, new PgItemStore(source, items), new PgWalletStore(source, wallets),
            new WalletTransactions(source, wallets), new PgModuleStateStore(source, modules), new AdjustedPriceStore(source, market), statics, new ItemTypeCatalog(sde), stations);
    }

    public RepairService Service(long now = 1_790_000_000_000L,
        Func<long, long, CancellationToken, Task<IReadOnlyDictionary<int, double>?>>? activeShipAttributes = null) =>
        new(Source, Items, Types, Stations, Statics, Modules,
            new AdjustedPriceCache(Prices, esi: null, () => now), Transactions, Wallets, () => now, activeShipAttributes: activeShipAttributes);

    public async Task SetPriceAsync(int typeId, double price) => await Prices.ReplaceAsync([new AdjustedPriceRow(typeId, price, null)], 1_790_000_000_000L);

    public async Task OpenWalletAsync(long owner, decimal isk)
    {
        await using var connection = await Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await Wallets.OpenAsync(connection, transaction, owner, isk, 0);
        await transaction.CommitAsync();
    }

    public async Task<decimal> IskAsync(long owner) => (await Wallets.GetAsync(owner))!.Isk;

    public async Task<long> CreateAsync(long owner, int typeId)
    {
        await using var connection = await Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var id = await Items.CreateAsync(connection, transaction, new NewItem(typeId, owner, Station, ItemFlags.Hangar, 1, Singleton: true));
        await transaction.CommitAsync();
        return id;
    }

    public async Task SetShipAsync(long ship, ShipCondition condition)
    {
        await using var connection = await Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await Modules.SetShipConditionAsync(connection, transaction, ship, condition);
        await transaction.CommitAsync();
    }

    public async Task<long> JournalCountAsync(int refType, long owner)
    {
        await using var connection = await Source.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"SELECT count(*) FROM {_wallets}.journal WHERE owner_id = $1 AND ref_type_id = $2", connection)
        {
            Parameters = { new() { Value = owner }, new() { Value = refType } },
        };
        return (long)(await command.ExecuteScalarAsync())!;
    }

    public async ValueTask DisposeAsync() => await Source.DisposeAsync();
}

public sealed class RepairServiceTests
{
    private sealed class Sink : IPacketSink
    {
        public List<PyValue> Packets { get; } = [];
        public void Send(PyValue packet) => Packets.Add(packet);
    }

    private static ClientSession Session(long character, long station, IPacketSink? sink = null)
    {
        var session = new ClientSession(sink) { CharacterId = character };
        session.Set("stationid", new PyInt(station));
        return session;
    }

    private static async Task<PyValue> CallShop(IService service, ClientSession session, long station, string method, params PyValue[] args)
    {
        var answer = await service.CallAsync(new ServiceCall
        {
            Method = "MachoBindObject",
            Args = [new PyInt(station), new PyTuple([new PyStr(method), new PyTuple(args), PyNone.Instance])],
            Session = session,
        });
        return ((PyTuple)answer).Items[1];
    }

    private static PyList Ids(params long[] ids) => new(ids.Select(id => (PyValue)new PyLong(id)).ToList());

    private static Dictionary<long, (double Before, double After)> DamageNotice(Sink sink, long itemId)
    {
        var packet = Assert.Single(sink.Packets.Select(MachoPacket.Decode).OfType<MachoPacket>(),
            packet => packet.Dest.BroadcastId == "OnModuleAttributeChanges");
        var wrapped = Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(packet.Payload).Items[0]);
        var buffer = Assert.IsType<PyBuffer>(wrapped.Items[1]);
        var decoded = Assert.IsType<PyTuple>(MarshalCodec.Decode(buffer.Value));
        var invocation = Assert.IsType<PyTuple>(decoded.Items[1]);
        var arguments = Assert.IsType<PyTuple>(invocation.Items[1]);
        return Assert.IsType<PyList>(Assert.Single(arguments.Items)).Items.ToDictionary(change =>
        {
            var entry = Assert.IsType<PyTuple>(change).Items;
            Assert.Equal(InventoryWire.Id(itemId), entry[2]);
            return Assert.IsType<PyInt>(entry[3]).Value;
        }, change =>
        {
            var entry = Assert.IsType<PyTuple>(change).Items;
            return (Assert.IsType<PyReal>(entry[6]).Value, Assert.IsType<PyReal>(entry[5]).Value);
        });
    }

    private static double Field(PyValue row, string name)
    {
        var entries = row switch
        {
            PyObjectEx ex => ex.Dict,
            PyObject { Args: PyDict dict } => dict.Entries,
            _ => throw new InvalidOperationException("the quote is not a named row"),
        };
        foreach (var (key, value) in entries)
        {
            if (key is PyStr text && text.Value == name)
                return value switch { PyReal real => real.Value, PyLong number => number.Value, PyInt number => number.Value, _ => throw new InvalidOperationException(name) };
        }
        throw new InvalidOperationException($"no field {name}");
    }

    // Rifter: shield 450, armor 450, structure 350 (1250 HP). Damage 0.5 structure, 0.2 armor, shield at half: 175 + 90 + 225 = 490 HP lost.
    // Price 1000 ISK: unit cost 1000 x 0.1 / 1250 = 0.08; full cost ceil(490) x 0.08 = 39.2 ISK.
    private static readonly ShipCondition Damaged = new(0.5, 1.0, 0.5, 0.2, false);

    [RepairPgFact]
    public async Task A_quote_gives_the_damage_in_hp_and_the_unit_cost_at_the_station_multiplier()
    {
        await using var rig = await RepairRig.CreateAsync();
        await rig.SetPriceAsync(RepairRig.Rifter, 1000);
        var ship = await rig.CreateAsync(RepairRig.Character, RepairRig.Rifter);
        await rig.SetShipAsync(ship, Damaged);

        var quotes = (PyDict)await CallShop(rig.Service(), Session(RepairRig.Character, RepairRig.Station), RepairRig.Station, "GetRepairQuotes", Ids(ship));

        var row = Assert.Single((PyList)quotes.Entries[0].Value is { } list ? list.Items : []);
        Assert.Equal(490.0, Field(row, "damage"), 6);
        Assert.Equal(1250.0, Field(row, "maxHealth"), 6);
        Assert.Equal(0.08, Field(row, "costToRepairOneUnitOfDamage"), 6);
    }

    [RepairPgFact]
    public async Task A_quote_returns_every_key_in_a_selection_of_more_than_500_items()
    {
        await using var rig = await RepairRig.CreateAsync();
        await rig.SetPriceAsync(RepairRig.Rifter, 1000);
        var first = await rig.CreateAsync(RepairRig.Character, RepairRig.Rifter);
        var last = await rig.CreateAsync(RepairRig.Character, RepairRig.Rifter);
        await rig.SetShipAsync(first, Damaged);
        await rig.SetShipAsync(last, Damaged);
        var ids = Enumerable.Range(1, 499).Select(i => long.MaxValue - i).Prepend(first).Append(last).ToArray();

        var quotes = Assert.IsType<PyDict>(await CallShop(rig.Service(), Session(RepairRig.Character, RepairRig.Station),
            RepairRig.Station, "GetRepairQuotes", Ids(ids)));

        Assert.Equal(ids.Select(InventoryWire.Id), quotes.Entries.Select(entry => entry.Key));
        Assert.Equal((double)first, Field(Assert.Single(Assert.IsType<PyList>(quotes.Entries[0].Value).Items), "itemID"));
        Assert.Equal((double)last, Field(Assert.Single(Assert.IsType<PyList>(quotes.Entries[^1].Value).Items), "itemID"));
        Assert.Empty(Assert.IsType<PyList>(quotes.Entries[1].Value).Items);
    }

    [RepairPgFact]
    public async Task A_ship_quote_reads_fitted_module_conditions_once_and_keeps_damage_and_price()
    {
        await using var rig = await RepairRig.CreateAsync();
        await rig.SetPriceAsync(RepairRig.Afterburner, 2000);
        var ship = await rig.CreateAsync(RepairRig.Character, RepairRig.Rifter);
        long damaged;
        long cargo;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            Task<long> AddAsync(int flag) => rig.Items.CreateAsync(connection, transaction,
                new NewItem(RepairRig.Afterburner, RepairRig.Character, ship, flag, 1, Singleton: true));
            damaged = await AddAsync(27);
            _ = await AddAsync(28);
            _ = await AddAsync(29);
            cargo = await AddAsync(5);
            await transaction.CommitAsync();
        }
        var condition = new ModuleCondition(0.5, 0, 0, false);
        await rig.Modules.SetModuleConditionsAsync(new Dictionary<long, ModuleCondition> { [damaged] = condition, [cargo] = condition });
        var service = rig.Service();
        var session = Session(RepairRig.Character, RepairRig.Station);
        var direct = Assert.IsType<PyDict>(await CallShop(service, session, RepairRig.Station, "GetRepairQuotes", Ids(damaged)));
        var directRow = Assert.Single(Assert.IsType<PyList>(Assert.Single(direct.Entries).Value).Items);

        using var quote = new Activity("ship repair quote").Start();
        var conditionReads = 0;
        var mutationReads = 0;
        var priceReads = 0;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.ParentId != quote.Id || activity.GetTagItem("db.query.text") is not string sql ||
                    !sql.StartsWith("SELECT", StringComparison.Ordinal))
                    return;
                if (sql.Contains(".module_condition ", StringComparison.Ordinal))
                    Interlocked.Increment(ref conditionReads);
                if (sql.Contains(".item_mutations ", StringComparison.Ordinal))
                    Interlocked.Increment(ref mutationReads);
                if (sql.Contains(".adjusted_prices ", StringComparison.Ordinal))
                    Interlocked.Increment(ref priceReads);
            },
        };
        ActivitySource.AddActivityListener(listener);
        var result = Assert.IsType<PyDict>(await CallShop(service, session, RepairRig.Station, "GetRepairQuotes", Ids(ship)));
        var fittedRow = Assert.Single(Assert.IsType<PyList>(Assert.Single(result.Entries).Value).Items);

        Assert.Equal(1, conditionReads);
        Assert.Equal(1, mutationReads);
        Assert.Equal(1, priceReads);
        Assert.Equal((double)damaged, Field(fittedRow, "itemID"));
        Assert.Equal(Field(directRow, "damage"), Field(fittedRow, "damage"));
        Assert.Equal(Field(directRow, "maxHealth"), Field(fittedRow, "maxHealth"));
        Assert.Equal(Field(directRow, "costToRepairOneUnitOfDamage"), Field(fittedRow, "costToRepairOneUnitOfDamage"));
    }

    [RepairPgFact]
    public async Task A_recovered_drone_without_a_condition_has_full_shields_in_both_repair_paths()
    {
        const int droneTypeId = 2454;
        await using var rig = await RepairRig.CreateAsync();
        await rig.SetPriceAsync(droneTypeId, 1000);
        await rig.OpenWalletAsync(RepairRig.Character, 10_000m);
        var ship = await rig.CreateAsync(RepairRig.Character, RepairRig.Rifter);
        long drone;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            drone = await rig.Items.CreateAsync(connection, transaction,
                new NewItem(droneTypeId, RepairRig.Character, ship, 87, 1, Singleton: true));
            await transaction.CommitAsync();
        }
        var service = rig.Service();
        var session = Session(RepairRig.Character, RepairRig.Station);
        var clean = Assert.IsType<PyDict>(await CallShop(service, session, RepairRig.Station, "GetRepairQuotes", Ids(ship, drone)));
        Assert.All(clean.Entries, row => Assert.Empty(Assert.IsType<PyList>(row.Value).Items));
        await CallShop(service, session, RepairRig.Station, "RepairItemsInStation", Ids(drone), PyNone.Instance);
        Assert.Equal(10_000m, await rig.IskAsync(RepairRig.Character));
        Assert.Empty(await rig.Modules.ModuleConditionsAsync([drone]));

        await rig.Modules.SetModuleConditionsAsync(new Dictionary<long, ModuleCondition> { [drone] = new(0, 0, 0.5, false) });
        var damaged = Assert.IsType<PyDict>(await CallShop(service, session, RepairRig.Station, "GetRepairQuotes", Ids(ship, drone)));
        Assert.All(damaged.Entries, row =>
            Assert.True(Field(Assert.Single(Assert.IsType<PyList>(row.Value).Items), "damage") > 0));
        await CallShop(service, session, RepairRig.Station, "RepairItemsInStation", Ids(drone), PyNone.Instance);
        Assert.True(await rig.IskAsync(RepairRig.Character) < 10_000m);
        Assert.Equal(1, (await rig.Modules.ModuleConditionsAsync([drone]))[drone].ShieldCharge);
    }

    [RepairPgFact]
    public async Task Repair_all_settles_501_quoted_items_for_the_displayed_total()
    {
        await using var rig = await RepairRig.CreateAsync();
        await rig.SetPriceAsync(RepairRig.Rifter, 1000);
        await rig.OpenWalletAsync(RepairRig.Character, 20000m);
        var ids = new long[501];
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            for (var i = 0; i < ids.Length; i++)
            {
                ids[i] = await rig.Items.CreateAsync(connection, transaction,
                    new NewItem(RepairRig.Rifter, RepairRig.Character, RepairRig.Station, ItemFlags.Hangar, 1, Singleton: true));
                await rig.Modules.SetShipConditionAsync(connection, transaction, ids[i], Damaged);
            }
            await transaction.CommitAsync();
        }
        var service = rig.Service();
        var session = Session(RepairRig.Character, RepairRig.Station);
        var quotes = Assert.IsType<PyDict>(await CallShop(service, session, RepairRig.Station, "GetRepairQuotes", Ids(ids)));
        var rows = quotes.Entries.Select(entry => Assert.Single(Assert.IsType<PyList>(entry.Value).Items)).ToArray();
        Assert.Equal(ids.Length, rows.Length);
        var payment = rows.Sum(row => Math.Ceiling(Field(row, "damage")) * Field(row, "costToRepairOneUnitOfDamage"));
        await CallShop(service, session, RepairRig.Station, "RepairItemsInStation", Ids(ids), new PyReal(payment));
        Assert.Equal(20000m - (decimal)Math.Round(payment, 2), await rig.IskAsync(RepairRig.Character));
        Assert.Equal(1, await rig.JournalCountAsync(RepairService.RepairBillRefType, RepairRig.Character));
        var repair = Assert.Single(await rig.Transactions.JournalAsync(RepairRig.Character), entry => entry.RefTypeId == RepairService.RepairBillRefType);
        Assert.Equal(RepairRig.StationOwner, repair.CounterpartyId);
        Assert.Equal((long?)RepairRig.Station, repair.ReferenceId);
        var after = Assert.IsType<PyDict>(await CallShop(service, session, RepairRig.Station, "GetRepairQuotes", Ids(ids)));
        Assert.Equal(ids.Length, after.Entries.Count);
        Assert.All(after.Entries, entry => Assert.Empty(Assert.IsType<PyList>(entry.Value).Items));
    }

    [RepairPgFact]
    public async Task Repair_item_ids_must_be_positive_integer_wire_values()
    {
        await using var rig = await RepairRig.CreateAsync();
        var service = rig.Service();
        var session = Session(RepairRig.Character, RepairRig.Station);

        foreach (var invalid in new PyValue[] { new PyReal(1.5), new PyInt(0), new PyInt(-1), new PyStr("123") })
        {
            var refused = await Assert.ThrowsAsync<MachoWrappedException>(() =>
                CallShop(service, session, RepairRig.Station, "GetRepairQuotes", new PyList([invalid])));
            Assert.Equal("REPAIR_ITEM_ID_INVALID", refused.Error.UserErrorMessage);
        }

        var badShape = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            CallShop(service, session, RepairRig.Station, "GetRepairQuotes", new PyStr("not a sequence")));
        Assert.Equal("REPAIR_ITEM_LIST_INVALID", badShape.Error.UserErrorMessage);
    }

    [RepairPgFact]
    public async Task A_full_payment_charges_the_quote_and_repairs_the_ship_in_one_transaction()
    {
        await using var rig = await RepairRig.CreateAsync();
        await rig.SetPriceAsync(RepairRig.Rifter, 1000);
        await rig.OpenWalletAsync(RepairRig.Character, 100m);
        var ship = await rig.CreateAsync(RepairRig.Character, RepairRig.Rifter);
        await rig.SetShipAsync(ship, Damaged);

        var sink = new Sink();
        var session = Session(RepairRig.Character, RepairRig.Station, sink);
        session.Set("shipid", InventoryWire.Id(ship));
        var service = rig.Service(activeShipAttributes: (owner, requestedShip, _) =>
        {
            Assert.Equal((RepairRig.Character, ship), (owner, requestedShip));
            return Task.FromResult<IReadOnlyDictionary<int, double>?>(new Dictionary<int, double>
            {
                [rig.Statics.AttributeId("shieldCapacity")!.Value] = 540,
            });
        });
        await CallShop(service, session, RepairRig.Station, "RepairItemsInStation", Ids(ship), PyNone.Instance);

        Assert.Equal(ShipCondition.Full, await rig.Modules.ShipConditionAsync(ship));
        Assert.Equal(100m - 39.2m, await rig.IskAsync(RepairRig.Character));
        Assert.Equal(1, await rig.JournalCountAsync(RepairService.RepairBillRefType, RepairRig.Character));
        var notice = DamageNotice(sink, ship);
        Assert.Equal(3, notice.Count);
        Assert.Equal((175d, 0d), notice[rig.Statics.AttributeId("damage")!.Value]);
        Assert.Equal((90d, 0d), notice[rig.Statics.AttributeId("armorDamage")!.Value]);
        Assert.Equal((270d, 540d), notice[rig.Statics.AttributeId("shieldCharge")!.Value]);
    }

    [RepairPgFact]
    public async Task A_partial_payment_repairs_structure_then_armor_and_charges_only_what_it_bought()
    {
        await using var rig = await RepairRig.CreateAsync();
        await rig.SetPriceAsync(RepairRig.Rifter, 1000);
        await rig.OpenWalletAsync(RepairRig.Character, 100m);
        var ship = await rig.CreateAsync(RepairRig.Character, RepairRig.Rifter);
        await rig.SetShipAsync(ship, Damaged);

        // 19.6 ISK buys 245 HP: the 175 HP of structure, then 70 of the 90 HP of armor
        var sink = new Sink();
        await CallShop(rig.Service(), Session(RepairRig.Character, RepairRig.Station, sink), RepairRig.Station, "RepairItemsInStation", Ids(ship), new PyReal(19.6));

        var after = await rig.Modules.ShipConditionAsync(ship);
        Assert.Equal(0.0, after.Damage, 9);
        Assert.Equal(20.0 / 450.0, after.ArmorDamage, 9);
        Assert.Equal(0.5, after.ShieldCharge, 9);
        Assert.Equal(100m - 19.6m, await rig.IskAsync(RepairRig.Character));
        var notice = DamageNotice(sink, ship);
        Assert.Equal(2, notice.Count);
        var armor = notice[rig.Statics.AttributeId("armorDamage")!.Value];
        Assert.Equal(90d, armor.Before, 9);
        Assert.Equal(20d, armor.After, 9);
        Assert.False(notice.ContainsKey(rig.Statics.AttributeId("shieldCharge")!.Value));
    }

    [RepairPgFact]
    public async Task A_payment_short_of_the_isk_for_the_repair_changes_nothing()
    {
        await using var rig = await RepairRig.CreateAsync();
        await rig.SetPriceAsync(RepairRig.Rifter, 1000);
        await rig.OpenWalletAsync(RepairRig.Character, 1m);
        var ship = await rig.CreateAsync(RepairRig.Character, RepairRig.Rifter);
        await rig.SetShipAsync(ship, Damaged);
        var sink = new Sink();

        var refused = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            CallShop(rig.Service(), Session(RepairRig.Character, RepairRig.Station, sink), RepairRig.Station, "RepairItemsInStation", Ids(ship), PyNone.Instance));

        Assert.Equal("NotEnoughMoney", refused.Error.UserErrorMessage);
        Assert.Equal(Damaged, await rig.Modules.ShipConditionAsync(ship));
        Assert.Equal(1m, await rig.IskAsync(RepairRig.Character));
        Assert.Equal(0, await rig.JournalCountAsync(RepairService.RepairBillRefType, RepairRig.Character));
        Assert.Empty(sink.Packets);
    }

    [RepairPgFact]
    public async Task A_fitted_module_is_repaired_in_full_only()
    {
        await using var rig = await RepairRig.CreateAsync();
        await rig.SetPriceAsync(RepairRig.Afterburner, 2000);
        await rig.OpenWalletAsync(RepairRig.Character, 1000m);
        var module = await rig.CreateAsync(RepairRig.Character, RepairRig.Afterburner);
        await rig.Modules.SetModuleConditionsAsync(new Dictionary<long, ModuleCondition> { [module] = new ModuleCondition(0.5, 0.0, 1.0, false) }, CancellationToken.None);

        var refused = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            CallShop(rig.Service(), Session(RepairRig.Character, RepairRig.Station), RepairRig.Station, "RepairItemsInStation", Ids(module), new PyReal(0.01)));

        Assert.Equal("CustomNotify", refused.Error.UserErrorMessage);
        Assert.Equal(1000m, await rig.IskAsync(RepairRig.Character));
        Assert.Equal(0.5, (await rig.Modules.ModuleConditionsAsync([module]))[module].Damage, 9);
    }

    [RepairPgFact]
    public async Task An_item_with_no_market_price_is_charged_at_its_base_price_rather_than_repaired_for_nothing()
    {
        await using var rig = await RepairRig.CreateAsync();
        await rig.OpenWalletAsync(RepairRig.Character, 1000m);
        var ship = await rig.CreateAsync(RepairRig.Character, RepairRig.Rifter);
        await rig.SetShipAsync(ship, Damaged);

        var refused = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            CallShop(rig.Service(), Session(RepairRig.Character, RepairRig.Station), RepairRig.Station, "RepairItemsInStation", Ids(ship), PyNone.Instance));

        Assert.Equal("NotEnoughMoney", refused.Error.UserErrorMessage);
        Assert.Equal(Damaged, await rig.Modules.ShipConditionAsync(ship));
    }
}
