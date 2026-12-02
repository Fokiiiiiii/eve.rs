using Eve.Characters;
using Eve.Data;
using Eve.Dogma;
using Eve.Events;
using Eve.Inventory;
using Eve.Marshal;
using Eve.Relations;
using Eve.Scheduler;
using Eve.Sde;
using Eve.Services;
using Eve.Services.Core;
using Eve.Skills;
using Eve.Universe;
using Eve.Wallet;
using Npgsql;

namespace Eve.Services.Station.Tests;

public sealed class ReprocessingPgFactAttribute : FactAttribute
{
    public ReprocessingPgFactAttribute() { if (Environment.GetEnvironmentVariable("EVE_PG_URL") is null) Skip = "EVE_PG_URL is not set"; }
}

/// <summary>The reprocessing data of the tests: one ore (Veldspar, portion 100) that yields 415 Tritanium per portion, and prices of 5 ISK.</summary>
internal sealed class FixedReprocessingData : IReprocessingData
{
    public const int Veldspar = 1230;
    public const int Tritanium = 34;

    public ReprocessingTypeInfo? ExtraType { get; set; }

    public Task<IReadOnlyDictionary<int, ReprocessingTypeInfo>> TypesAsync(IReadOnlyCollection<int> typeIds, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyDictionary<int, ReprocessingTypeInfo>>(typeIds.Where(id => id == Veldspar || id == ExtraType?.TypeId)
            .ToDictionary(id => id, id => id == Veldspar ? new ReprocessingTypeInfo(id, 100, 0, [new ReprocessingRules.Material(Tritanium, 415)]) : ExtraType!));

    public Task<IReadOnlyDictionary<int, double>> PercentagePerLevelAsync(IReadOnlyCollection<int> skillTypeIds, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyDictionary<int, double>>(new Dictionary<int, double>());

    public Task<IReadOnlyDictionary<int, double>> AdjustedPricesAsync(IReadOnlyCollection<int> typeIds, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyDictionary<int, double>>(typeIds.Where(id => id == Tritanium).ToDictionary(id => id, _ => 5.0));

    public Task<double> StationEfficiencyAsync(long stationId, CancellationToken cancellationToken) => Task.FromResult(0.5);
}

internal sealed class ReprocessingRig : IAsyncDisposable
{
    public const long Station = 60000001;
    public const long OtherStation = 60000002;
    public const long StationOwner = 1000002;

    private readonly string _walletSchema;

    public string ItemSchema { get; private init; } = "";
    public PgCharacterStore Characters { get; private init; } = null!;
    public DogmaStatic Statics { get; private init; } = null!;

    private ReprocessingRig(NpgsqlDataSource source, string walletSchema, PgItemStore items, PgWalletStore wallets, WalletTransactions transactions,
        PgSkillStore skills, RelationStore relations, ItemTypeCatalog types, StationCatalog stations, FixedReprocessingData data, DateTimeOffset start)
    {
        Source = source; _walletSchema = walletSchema; Items = items; Wallets = wallets; Transactions = transactions; Skills = skills;
        Relations = relations; Types = types; Stations = stations; Data = data; Start = start;
    }

    public NpgsqlDataSource Source { get; }
    public PgItemStore Items { get; }
    public PgWalletStore Wallets { get; }
    public WalletTransactions Transactions { get; }
    public PgSkillStore Skills { get; }
    public RelationStore Relations { get; }
    public ItemTypeCatalog Types { get; }
    public StationCatalog Stations { get; }
    public FixedReprocessingData Data { get; }
    public DateTimeOffset Start { get; }

    public static async Task<ReprocessingRig> CreateAsync()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        var source = NpgsqlDataSource.Create(PgConnection.ToConnectionString(url));
        var id = Guid.NewGuid().ToString("N")[..10];
        var itemSchema = "ri_" + id;
        var walletSchema = "rw_" + id;
        var skillSchema = "rs_" + id;
        var scheduler = "rsch_" + id;
        var events = "rev_" + id;
        var relations = "rrel_" + id;
        await PgItemStore.MigrateAsync(source, itemSchema);
        await PgWalletStore.MigrateAsync(source, walletSchema);
        await PgSkillStore.MigrateAsync(source, skillSchema);
        await DurableScheduler.MigrateAsync(source, scheduler);
        await EventBus.MigrateAsync(source, events);
        await RelationStore.MigrateAsync(source, relations);
        var start = new DateTimeOffset(2026, 10, 12, 12, 0, 0, TimeSpan.Zero);
        var durable = new DurableScheduler(source, () => start.ToUnixTimeMilliseconds(), new SchedulerOptions { Concurrency = 1 }, scheduler);
        var bus = new EventBus(source, durable, null, events);
        var stations = new StationCatalog([
            new Eve.Universe.Station(Station, 1531, "Test Station", StationOwner, "Owner", 500001, "", 0, 0, 30000142, "Jita", 20000020, "Kimotoro", 10000002, "The Forge", 0.9, 0.05, 4),
            new Eve.Universe.Station(OtherStation, 1531, "Other Station", StationOwner, "Owner", 500001, "", 0, 0, 30000142, "Jita", 20000020, "Kimotoro", 10000002, "The Forge", 0.9, 0.05, 4),
        ]);
        var wallets = new PgWalletStore(source, walletSchema);
        var characterSchema = "rc_" + id;
        await PgCharacterStore.MigrateAsync(source, characterSchema);
        var sde = new SdeReader(source);
        return new ReprocessingRig(source, walletSchema, new PgItemStore(source, itemSchema), wallets,
            new WalletTransactions(source, walletSchema), new PgSkillStore(source, skillSchema),
            new RelationStore(source, durable, bus, relations), new ItemTypeCatalog(sde), stations, new FixedReprocessingData(), start)
        {
            ItemSchema = itemSchema,
            Characters = new PgCharacterStore(source, characterSchema),
            Statics = await DogmaStatic.LoadAsync(sde),
        };
    }

    public ReprocessingService Service() => new(Source, Items, Types, Stations, Data, Relations, Skills, Transactions, Wallets, Characters, Statics, () => Start.ToUnixTimeMilliseconds());

    public async Task OpenWalletAsync(long owner, decimal isk)
    {
        await using var connection = await Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await Wallets.OpenAsync(connection, transaction, owner, isk, 0);
        await transaction.CommitAsync();
    }

    public async Task<decimal> IskAsync(long owner) => (await Wallets.GetAsync(owner))!.Isk;

    public async Task<long> CreateAsync(long owner, long location, int flag, int typeId, long quantity, bool singleton = false)
    {
        await using var connection = await Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var id = await Items.CreateAsync(connection, transaction, new NewItem(typeId, owner, location, flag, quantity, singleton));
        await transaction.CommitAsync();
        return id;
    }

    public async Task<long> TritaniumAsync(long owner, long location, int flag)
    {
        await using var connection = await Source.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("SELECT COALESCE(SUM(quantity), 0) FROM " + ItemSchema + ".items WHERE owner_id = $1 AND location_id = $2 AND flag = $3 AND type_id = 34", connection)
        {
            Parameters = { new() { Value = owner }, new() { Value = location }, new() { Value = flag } },
        };
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    public async Task<long> JournalCountAsync(int refType, long owner)
    {
        await using var connection = await Source.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"SELECT count(*) FROM {_walletSchema}.journal WHERE owner_id = $1 AND ref_type_id = $2", connection)
        {
            Parameters = { new() { Value = owner }, new() { Value = refType } },
        };
        return (long)(await command.ExecuteScalarAsync())!;
    }

    public async ValueTask DisposeAsync() => await Source.DisposeAsync();
}

public sealed class ReprocessingServiceTests
{
    private const long Character = 9301;
    private static ClientSession Session(long character, long station)
    {
        var session = new ClientSession { CharacterId = character };
        session.Set("stationid", new PyInt(station));
        return session;
    }

    /// <summary>A call of the bound plant: <c>MachoBindObject(stationID, (method, args, kwargs))</c>, as the client's moniker sends it. The nested answer is returned.</summary>
    private static async Task<PyValue> CallPlant(IService service, ClientSession session, long station, string method, params PyValue[] args)
    {
        var answer = await service.CallAsync(new ServiceCall
        {
            Method = "MachoBindObject",
            Args = [new PyInt(station), new PyTuple([new PyStr(method), new PyTuple(args), PyNone.Instance])],
            Session = session,
        });
        return ((PyTuple)answer).Items[1];
    }

    private static PyList Ids1(params long[] ids) => new(ids.Select(id => (PyValue)new PyLong(id)).ToList());

    [Fact]
    public void Consumed_singleton_has_zero_quantity_in_the_inventory_change_row()
    {
        var ship = new Item(1, 587, Character, ReprocessingRig.Station, ItemFlags.Hangar, 1, true, null);
        var type = new ItemType(ship.TypeId, 25, 6);
        var before = Assert.IsType<PyPackedRow>(ReprocessingService.ChangeRow(ship, type));
        var after = Assert.IsType<PyPackedRow>(ReprocessingService.ChangeRow(ship with { Quantity = 0 }, type));
        Assert.Equal(new PyInt(-1), before.Values[5]);
        Assert.Equal(new PyInt(0), after.Values[5]);
    }

    [ReprocessingPgFact]
    public async Task Consuming_a_ship_removes_its_nested_cargo_without_reprocessing_the_cargo()
    {
        await using var rig = await ReprocessingRig.CreateAsync();
        await rig.OpenWalletAsync(Character, 1000m);
        const long station = ReprocessingRig.Station;
        rig.Data.ExtraType = new(587, 1, 0, [new(FixedReprocessingData.Tritanium, 12)]);
        var ship = await rig.CreateAsync(Character, station, ItemFlags.Hangar, 587, 1, singleton: true);
        var container = await rig.CreateAsync(Character, ship, ItemFlags.Cargo, 3465, 1, singleton: true);
        var cargo = await rig.CreateAsync(Character, container, ItemFlags.Cargo, FixedReprocessingData.Veldspar, 100);
        var other = await rig.CreateAsync(Character, station, ItemFlags.Hangar, FixedReprocessingData.Veldspar, 100);

        await CallPlant(rig.Service(), Session(Character, station), station, "Reprocess", Ids1(ship),
            new PyInt(station), new PyInt(0), PyNone.Instance, PyNone.Instance);

        Assert.Empty(await rig.Items.GetManyAsync([ship, container, cargo]));
        Assert.NotNull(await rig.Items.GetAsync(other));
        Assert.Equal(6, await rig.TritaniumAsync(Character, station, ItemFlags.Hangar));
    }

    [ReprocessingPgFact]
    public async Task Quote_reads_a_batch_during_a_move_and_execution_rechecks_the_committed_location()
    {
        await using var rig = await ReprocessingRig.CreateAsync();
        await rig.OpenWalletAsync(Character, 1000m);
        const long station = ReprocessingRig.Station;
        var session = Session(Character, station);
        var first = await rig.CreateAsync(Character, station, ItemFlags.Hangar, FixedReprocessingData.Veldspar, 100);
        var second = await rig.CreateAsync(Character, station, ItemFlags.Hangar, FixedReprocessingData.Veldspar, 100);
        await using var connection = await rig.Source.OpenConnectionAsync();
        await using var moving = await connection.BeginTransactionAsync();
        await rig.Items.MoveAsync(connection, moving, first, ReprocessingRig.OtherStation, ItemFlags.Hangar);
        var service = rig.Service();
        var quote = (PyList)await CallPlant(service, session, station, "GetQuotes", Ids1(second, first), new PyInt(0))
            .WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, ((PyDict)quote.Items[2]).Entries.Count);
        await moving.CommitAsync();

        var result = (PyList)await CallPlant(service, session, station, "Reprocess", Ids1(second, first),
            new PyInt(station), new PyInt(0), PyNone.Instance, PyNone.Instance);
        Assert.Equal(new PyLong(second), Assert.Single(((PyList)result.Items[0]).Items));
        Assert.Equal(100, (await rig.Items.GetAsync(first))!.Quantity);
    }

    [ReprocessingPgFact]
    public async Task Random_quantity_input_charges_the_quote_keeps_leftovers_and_grants_the_roll()
    {
        await using var rig = await ReprocessingRig.CreateAsync();
        await rig.OpenWalletAsync(Character, 1000m);
        const long station = ReprocessingRig.Station;
        rig.Data.ExtraType = new(90283, 100, 0, []) { RangedOutput = new(FixedReprocessingData.Tritanium, 10, 14) };
        var stack = await rig.CreateAsync(Character, station, ItemFlags.Hangar, 90283, 250);
        var service = rig.Service();
        var session = Session(Character, station);
        var reply = (PyList)await CallPlant(service, session, station, "GetQuotes", Ids1(stack), new PyInt(0));
        var quote = Assert.Single(((PyDict)reply.Items[2]).Entries).Value;
        var fields = ((PyDict)((PyObject)quote).Args).Entries;
        Assert.Empty(((PyList)fields.Single(e => e.Key == new PyStr("recoverables")).Value).Items);
        Assert.Equal(new PyReal(3), fields.Single(e => e.Key == new PyStr("totalISKCost")).Value);

        await CallPlant(service, session, station, "Reprocess", Ids1(stack), new PyInt(station), new PyInt(0), PyNone.Instance, PyNone.Instance);
        Assert.Equal(50, (await rig.Items.GetAsync(stack))!.Quantity);
        Assert.Equal(997m, await rig.IskAsync(Character));
        Assert.InRange(await rig.TritaniumAsync(Character, station, ItemFlags.Hangar), 10L, 14L);
    }

    private static async Task<double> TaxAsync(ReprocessingRig rig, long character, long item)
    {
        var quotes = (PyList)await CallPlant(rig.Service(), Session(character, ReprocessingRig.Station), ReprocessingRig.Station,
            "GetQuotes", Ids1(item), new PyInt(0));
        return ((PyReal)quotes.Items[0]).Value;
    }

    [ReprocessingPgFact]
    public async Task Captured_bound_quote_accepts_the_packed_hangar_row_and_returns_recoverables()
    {
        await using var rig = await ReprocessingRig.CreateAsync();
        await rig.OpenWalletAsync(Character, 1000m);
        const long station = ReprocessingRig.Station;
        var stack = await rig.CreateAsync(Character, station, ItemFlags.Hangar, FixedReprocessingData.Veldspar, 1000);

        // Call 293 binds the station and quotes a dict of inventory DBRows, followed by the active ship ID.
        var row = InventoryWire.PackedRow(new ItemRow(stack, 1230, Character, station, 4, 1000, 462, 25));
        var selection = new PyDict([new(InventoryWire.Id(stack), row)]);
        var request = Py.Tuple(new PyInt(station),
            Py.Tuple(new PyStr("GetQuotes"), Py.Tuple(selection, new PyInt(42001)), new PyDict([])));
        var args = Assert.IsType<PyTuple>(MarshalCodec.Decode(MarshalCodec.Encode(request)));
        var bound = Assert.IsType<PyTuple>(await ((IService)rig.Service()).CallAsync(new ServiceCall
        {
            Method = "MachoBindObject",
            Args = args.Items,
            Kwargs = Py.Dict(("machoVersion", new PyInt(1))),
            Session = Session(Character, station),
        }));
        var quoteReply = Assert.IsType<PyList>(bound.Items[1]);
        Assert.Equal(3, quoteReply.Items.Count);
        Assert.Equal(0.05, Assert.IsType<PyReal>(quoteReply.Items[0]).Value, 6);
        var efficiencies = Assert.IsType<PyDict>(quoteReply.Items[1]);
        Assert.Contains(efficiencies.Entries, entry => entry.Key == new PyInt(1230) && entry.Value == new PyReal(0.5));
        var quote = Assert.Single(Assert.IsType<PyDict>(quoteReply.Items[2]).Entries);
        Assert.Equal(InventoryWire.Id(stack), quote.Key);
        Assert.Equal(1000L, FieldLong(quote.Value, "quantityToProcess"));
        var quoteFields = Assert.IsType<PyDict>(Assert.IsType<PyObject>(quote.Value).Args);
        var recoverables = Assert.IsType<PyList>(quoteFields.Entries.Single(entry => entry.Key == new PyStr("recoverables")).Value);
        var tritanium = Assert.Single(recoverables.Items);
        Assert.Equal(34L, FieldLong(tritanium, "typeID"));
        Assert.True(FieldLong(tritanium, "client") > 0);
    }

    [ReprocessingPgFact]
    public async Task GetQuotes_quotes_the_hangar_stack_at_the_station_efficiency_and_the_tax()
    {
        await using var rig = await ReprocessingRig.CreateAsync();
        await rig.OpenWalletAsync(Character, 1000m);
        var stack = await rig.CreateAsync(Character, ReprocessingRig.Station, ItemFlags.Hangar, FixedReprocessingData.Veldspar, 250);

        var quotes = (PyList)await CallPlant(rig.Service(), Session(Character, ReprocessingRig.Station), ReprocessingRig.Station, "GetQuotes", Ids1(stack), new PyInt(0));

        Assert.Equal(0.05, ((PyReal)quotes.Items[0]).Value, 6);
        var quoteRows = (PyDict)quotes.Items[2];
        Assert.Single(quoteRows.Entries);
        var quote = quoteRows.Entries[0].Value;
        Assert.Equal(200L, FieldLong(quote, "quantityToProcess"));
        Assert.Equal(50L, FieldLong(quote, "leftOvers"));
        Assert.Equal(2L, FieldLong(quote, "portions"));
    }

    [ReprocessingPgFact]
    public async Task GetQuotes_uses_the_corrected_owner_to_character_standing_for_station_tax()
    {
        await using var rig = await ReprocessingRig.CreateAsync();
        await rig.OpenWalletAsync(Character, 1000m);
        await rig.Relations.SetAsync("standing", ReprocessingRig.StationOwner, Character, 6.67);
        var stack = await rig.CreateAsync(Character, ReprocessingRig.Station, ItemFlags.Hangar, FixedReprocessingData.Veldspar, 100);

        var quotes = (PyList)await CallPlant(rig.Service(), Session(Character, ReprocessingRig.Station), ReprocessingRig.Station, "GetQuotes", Ids1(stack), new PyInt(0));

        Assert.Equal(0, ((PyReal)quotes.Items[0]).Value, 6);
    }

    [ReprocessingPgFact]
    public async Task GetQuotes_applies_connections_to_recorded_personal_standing_and_compares_it_with_corporation_standing()
    {
        await using var rig = await ReprocessingRig.CreateAsync();
        const long noStanding = 9310;
        const long zeroStanding = 9311;
        const long connectionsI = 9312;
        const long connectionsV = 9313;
        const long personalWins = 9314;
        const long corporationWins = 9315;
        var characters = new[] { noStanding, zeroStanding, connectionsI, connectionsV, personalWins, corporationWins };
        var stacks = new Dictionary<long, long>();
        foreach (var character in characters)
            stacks[character] = await rig.CreateAsync(character, ReprocessingRig.Station, ItemFlags.Hangar, FixedReprocessingData.Veldspar, 100);

        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            foreach (var (character, level) in new[] { (noStanding, 5), (zeroStanding, 5), (connectionsI, 1), (connectionsV, 5), (personalWins, 5), (corporationWins, 5) })
                await rig.Skills.GrantAsync(connection, transaction, character,
                    [new CharacterSkill(AgentAccessRule.ConnectionsSkill, level, 0)]);
            await transaction.CommitAsync();
        }

        await rig.Relations.SetAsync(RelationKinds.Standing.Name, ReprocessingRig.StationOwner, zeroStanding, 0);
        await rig.Relations.SetAsync(RelationKinds.Standing.Name, ReprocessingRig.StationOwner, connectionsI, 2);
        await rig.Relations.SetAsync(RelationKinds.Standing.Name, ReprocessingRig.StationOwner, connectionsV, 2);
        await rig.Relations.SetAsync(RelationKinds.Standing.Name, ReprocessingRig.StationOwner, personalWins, 2);
        await rig.Relations.SetAsync(RelationKinds.Standing.Name, ReprocessingRig.StationOwner, corporationWins, 2);
        await rig.Relations.SetAsync(RelationKinds.CorporationMember.Name, personalWins, 98000001, 1);
        await rig.Relations.SetAsync(RelationKinds.Standing.Name, ReprocessingRig.StationOwner, 98000001, 1);
        await rig.Relations.SetAsync(RelationKinds.CorporationMember.Name, corporationWins, 98000002, 1);
        await rig.Relations.SetAsync(RelationKinds.Standing.Name, ReprocessingRig.StationOwner, 98000002, 5.5);

        Assert.Equal(0.05, await TaxAsync(rig, noStanding, stacks[noStanding]), 6);
        Assert.Equal(0.04, await TaxAsync(rig, zeroStanding, stacks[zeroStanding]), 6);
        Assert.Equal(0.03, await TaxAsync(rig, connectionsI, stacks[connectionsI]), 6);
        Assert.Equal(0.02, await TaxAsync(rig, connectionsV, stacks[connectionsV]), 6);
        Assert.Equal(0.02, await TaxAsync(rig, personalWins, stacks[personalWins]), 6);
        Assert.Equal(0.01, await TaxAsync(rig, corporationWins, stacks[corporationWins]), 6);
    }

    [ReprocessingPgFact]
    public async Task Reprocess_consumes_whole_portions_keeps_the_leftovers_creates_the_yield_and_charges_the_tax_once()
    {
        await using var rig = await ReprocessingRig.CreateAsync();
        await rig.OpenWalletAsync(Character, 1000m);
        var stack = await rig.CreateAsync(Character, ReprocessingRig.Station, ItemFlags.Hangar, FixedReprocessingData.Veldspar, 250);
        var session = Session(Character, ReprocessingRig.Station);

        var answer = (PyList)await CallPlant(rig.Service(), session, ReprocessingRig.Station, "Reprocess", Ids1(stack), new PyInt(ReprocessingRig.Station), new PyInt(0), PyNone.Instance, PyNone.Instance);

        Assert.Equal(new long[] { stack }, ((PyList)answer.Items[0]).Items.Select(v => ((PyLong)v).Value).ToArray());
        Assert.Equal(50, (await rig.Items.GetAsync(stack))!.Quantity);
        // 2 portions x 415 Tritanium x 50% efficiency = 415 yielded, in the hangar of the station
        var yielded = await rig.TritaniumAsync(Character, ReprocessingRig.Station, ItemFlags.Hangar);
        Assert.Equal(415, yielded);
        // the tax: 5 ISK x 415 x 5% (the station's take, the standing is zero)
        var tax = 5.0m * 415 * 0.05m;
        Assert.Equal(1000m - tax, await rig.IskAsync(Character));
        Assert.Equal(1, await rig.JournalCountAsync(ReprocessingService.ReprocessingTaxRefType, Character));
    }

    [ReprocessingPgFact]
    public async Task Reprocess_without_the_isk_for_the_tax_changes_nothing()
    {
        await using var rig = await ReprocessingRig.CreateAsync();
        await rig.OpenWalletAsync(Character, 10m);
        var stack = await rig.CreateAsync(Character, ReprocessingRig.Station, ItemFlags.Hangar, FixedReprocessingData.Veldspar, 250);
        var session = Session(Character, ReprocessingRig.Station);

        var refused = await Assert.ThrowsAsync<MachoWrappedException>(async () =>
            await CallPlant(rig.Service(), session, ReprocessingRig.Station, "Reprocess", Ids1(stack), new PyInt(ReprocessingRig.Station), new PyInt(0), PyNone.Instance, PyNone.Instance));

        Assert.Equal("CustomNotify", refused.Error.UserErrorMessage);
        Assert.Equal(250, (await rig.Items.GetAsync(stack))!.Quantity);
        Assert.Equal(10m, await rig.IskAsync(Character));
        Assert.Equal(0, await rig.JournalCountAsync(ReprocessingService.ReprocessingTaxRefType, Character));
    }

    [ReprocessingPgFact]
    public async Task A_stack_outside_the_hangar_of_this_station_is_not_quoted()
    {
        await using var rig = await ReprocessingRig.CreateAsync();
        await rig.OpenWalletAsync(Character, 1000m);
        var elsewhere = await rig.CreateAsync(Character, ReprocessingRig.OtherStation, ItemFlags.Hangar, FixedReprocessingData.Veldspar, 250);

        var quotes = (PyList)await CallPlant(rig.Service(), Session(Character, ReprocessingRig.Station), ReprocessingRig.Station, "GetQuotes", Ids1(elsewhere), new PyInt(0));

        Assert.Empty(((PyDict)quotes.Items[2]).Entries);
    }

    [ReprocessingPgFact]
    public async Task The_plant_is_bound_only_for_the_station_the_caller_is_docked_in()
    {
        await using var rig = await ReprocessingRig.CreateAsync();
        var session = Session(Character, ReprocessingRig.Station);

        var refused = await Assert.ThrowsAsync<MachoWrappedException>(async () =>
            await CallPlant(rig.Service(), session, ReprocessingRig.OtherStation, "GetQuotes", Ids1(), new PyInt(0)));

        Assert.Equal("CustomNotify", refused.Error.UserErrorMessage);
    }

    [ReprocessingPgFact]
    public async Task A_stack_in_a_container_at_the_station_is_quoted_and_reprocessed_from_there()
    {
        await using var rig = await ReprocessingRig.CreateAsync();
        await rig.OpenWalletAsync(Character, 1000m);
        var container = await rig.CreateAsync(Character, ReprocessingRig.Station, ItemFlags.Hangar, FixedReprocessingData.Tritanium, 1);
        var inside = await rig.CreateAsync(Character, container, ItemFlags.Cargo, FixedReprocessingData.Veldspar, 100);
        var session = Session(Character, ReprocessingRig.Station);

        var quotes = (PyList)await CallPlant(rig.Service(), session, ReprocessingRig.Station, "GetQuotes", Ids1(inside), new PyInt(0));
        Assert.Single(((PyDict)quotes.Items[2]).Entries);

        await Assert.ThrowsAsync<MachoWrappedException>(async () => await CallPlant(rig.Service(), session, ReprocessingRig.Station,
            "Reprocess", Ids1(inside), new PyInt(container), new PyInt(Character), new PyInt(container), new PyInt(ItemFlags.Hangar)));
        Assert.Equal(100, (await rig.Items.GetAsync(inside))!.Quantity);

        var answer = (PyList)await CallPlant(rig.Service(), session, ReprocessingRig.Station, "Reprocess", Ids1(inside), new PyInt(container), new PyInt(Character), new PyInt(container), new PyInt(ItemFlags.Cargo));
        Assert.Equal(new long[] { inside }, ((PyList)answer.Items[0]).Items.Select(v => ((PyLong)v).Value).ToArray());
        Assert.Null(await rig.Items.GetAsync(inside));
        // the yield goes where the sample stood: inside the container
        Assert.Equal(207, await rig.TritaniumAsync(Character, container, ItemFlags.Cargo));
    }

    [ReprocessingPgFact]
    public async Task Reprocess_accepts_items_from_multiple_locations_as_the_client_batches_each_source()
    {
        await using var rig = await ReprocessingRig.CreateAsync();
        await rig.OpenWalletAsync(Character, 1000m);
        var hangarStack = await rig.CreateAsync(Character, ReprocessingRig.Station, ItemFlags.Hangar, FixedReprocessingData.Veldspar, 100);
        var container = await rig.CreateAsync(Character, ReprocessingRig.Station, ItemFlags.Hangar, FixedReprocessingData.Tritanium, 1);
        var containerStack = await rig.CreateAsync(Character, container, ItemFlags.Cargo, FixedReprocessingData.Veldspar, 100);
        var session = Session(Character, ReprocessingRig.Station);

        var hangarResult = (PyList)await CallPlant(rig.Service(), session, ReprocessingRig.Station, "Reprocess",
            Ids1(hangarStack), new PyInt(ReprocessingRig.Station), new PyInt(Character), PyNone.Instance, PyNone.Instance);
        var containerResult = (PyList)await CallPlant(rig.Service(), session, ReprocessingRig.Station, "Reprocess",
            Ids1(containerStack), new PyInt(container), new PyInt(Character), new PyInt(ReprocessingRig.Station), new PyInt(ItemFlags.Hangar));

        Assert.Single(((PyList)hangarResult.Items[0]).Items);
        Assert.Single(((PyList)containerResult.Items[0]).Items);
        Assert.Equal(415, await rig.TritaniumAsync(Character, ReprocessingRig.Station, ItemFlags.Hangar));
        Assert.Equal(0, await rig.TritaniumAsync(Character, container, ItemFlags.Cargo));
    }

    [ReprocessingPgFact]
    public async Task Reprocess_ignores_items_outside_the_requested_source_and_leaves_them_unchanged()
    {
        await using var rig = await ReprocessingRig.CreateAsync();
        await rig.OpenWalletAsync(Character, 1000m);
        var source = await rig.CreateAsync(Character, ReprocessingRig.Station, ItemFlags.Hangar, FixedReprocessingData.Veldspar, 200);
        var otherLocation = await rig.CreateAsync(Character, ReprocessingRig.Station, ItemFlags.Hangar, FixedReprocessingData.Tritanium, 1);
        var elsewhere = await rig.CreateAsync(Character, otherLocation, ItemFlags.Cargo, FixedReprocessingData.Veldspar, 200);
        var session = Session(Character, ReprocessingRig.Station);

        var answer = (PyList)await CallPlant(rig.Service(), session, ReprocessingRig.Station, "Reprocess",
            Ids1(source, elsewhere), new PyInt(ReprocessingRig.Station), new PyInt(0), PyNone.Instance, PyNone.Instance);

        Assert.Equal(new long[] { source }, ((PyList)answer.Items[0]).Items.Select(v => ((PyLong)v).Value).ToArray());
        Assert.Null(await rig.Items.GetAsync(source));
        Assert.Equal(200, (await rig.Items.GetAsync(elsewhere))!.Quantity);
        Assert.Equal(416, await rig.TritaniumAsync(Character, ReprocessingRig.Station, ItemFlags.Hangar));
    }

    [ReprocessingPgFact]
    public async Task Reprocessing_the_same_input_again_does_not_duplicate_yield_or_tax()
    {
        await using var rig = await ReprocessingRig.CreateAsync();
        await rig.OpenWalletAsync(Character, 1000m);
        var stack = await rig.CreateAsync(Character, ReprocessingRig.Station, ItemFlags.Hangar, FixedReprocessingData.Veldspar, 200);
        var session = Session(Character, ReprocessingRig.Station);

        var first = (PyList)await CallPlant(rig.Service(), session, ReprocessingRig.Station, "Reprocess",
            Ids1(stack), new PyInt(ReprocessingRig.Station), new PyInt(0), PyNone.Instance, PyNone.Instance);
        var retry = (PyList)await CallPlant(rig.Service(), session, ReprocessingRig.Station, "Reprocess",
            Ids1(stack), new PyInt(ReprocessingRig.Station), new PyInt(0), PyNone.Instance, PyNone.Instance);

        Assert.Single(((PyList)first.Items[0]).Items);
        Assert.Empty(((PyList)retry.Items[0]).Items);
        Assert.Empty(((PyDict)retry.Items[1]).Entries);
        Assert.Equal(415, await rig.TritaniumAsync(Character, ReprocessingRig.Station, ItemFlags.Hangar));
        Assert.Equal(1, await rig.JournalCountAsync(ReprocessingService.ReprocessingTaxRefType, Character));
    }

    [ReprocessingPgFact]
    public async Task A_quantity_below_one_full_portion_is_preserved()
    {
        await using var rig = await ReprocessingRig.CreateAsync();
        await rig.OpenWalletAsync(Character, 1000m);
        var stack = await rig.CreateAsync(Character, ReprocessingRig.Station, ItemFlags.Hangar, FixedReprocessingData.Veldspar, 99);
        var session = Session(Character, ReprocessingRig.Station);

        var answer = (PyList)await CallPlant(rig.Service(), session, ReprocessingRig.Station, "Reprocess",
            Ids1(stack), new PyInt(ReprocessingRig.Station), new PyInt(0), PyNone.Instance, PyNone.Instance);

        Assert.Empty(((PyList)answer.Items[0]).Items);
        Assert.Equal(99, (await rig.Items.GetAsync(stack))!.Quantity);
        Assert.Equal(0, await rig.TritaniumAsync(Character, ReprocessingRig.Station, ItemFlags.Hangar));
        Assert.Equal(0, await rig.JournalCountAsync(ReprocessingService.ReprocessingTaxRefType, Character));
    }

    [ReprocessingPgFact]
    public async Task A_stack_too_large_for_the_client_is_split_into_chunks_and_all_of_it_is_reprocessed()
    {
        await using var rig = await ReprocessingRig.CreateAsync();
        // 3 billion Veldspar: 30 million portions, 415 Tritanium each at 50% = about 6.2 billion, which is above 2^31 - 1
        await rig.OpenWalletAsync(Character, 5_000_000_000m);
        var stack = await rig.CreateAsync(Character, ReprocessingRig.Station, ItemFlags.Hangar, FixedReprocessingData.Veldspar, 3_000_000_000);
        var session = Session(Character, ReprocessingRig.Station);

        var answer = (PyList)await CallPlant(rig.Service(), session, ReprocessingRig.Station, "Reprocess", Ids1(stack), new PyInt(ReprocessingRig.Station), new PyInt(0), PyNone.Instance, PyNone.Instance);

        var processed = ((PyList)answer.Items[0]).Items.Select(v => ((PyLong)v).Value).ToList();
        Assert.True(processed.Count >= 2, "the stack was split and every chunk was reprocessed");
        Assert.Null(await rig.Items.GetAsync(stack));
        var yielded = (await rig.TritaniumAsync(Character, ReprocessingRig.Station, ItemFlags.Hangar));
        // half of 415 per 100 units, over 30 million portions: 6,225,000,000 Tritanium, each chunk rounded down (at most one unit per chunk)
        Assert.InRange(yielded, 6_225_000_000L - processed.Count, 6_225_000_000L);
    }

    private static long FieldLong(PyValue row, string name)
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
                return value switch { PyLong number => number.Value, PyInt number => number.Value, _ => throw new InvalidOperationException($"{name} is not a number") };
        }
        throw new InvalidOperationException($"no field {name}");
    }
}
