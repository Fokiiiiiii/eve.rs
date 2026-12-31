using System.Diagnostics;
using Eve.Characters;
using Eve.Corporations;
using Eve.Data;
using Eve.Host.Persistence;
using Eve.Inventory;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;
using Eve.Wallet;
using Npgsql;
using Xunit;

namespace Eve.Host.Tests;

public sealed class ContractEscrowContentsTests
{
    private sealed class Rig(NpgsqlDataSource source, string s) : IAsyncDisposable
    {
        public const long Station = 60003760;
        public NpgsqlDataSource Source => source;
        public string Schema => "k" + s;
        public PgItemStore Items { get; } = new(source, "i" + s);
        public PgCharacterStore Characters { get; } = new(source, "c" + s);
        public PgWalletStore Wallets { get; } = new(source, "w" + s);
        public PersistenceContractWriteModel Writer => new(source, Items, new WalletTransactions(source, "w" + s), () => 1_800_000_000_000L, Schema, sdeSchema: Schema, characters: Characters);
        public static async Task<Rig> CreateAsync()
        {
            var source = NpgsqlDataSource.Create(Eve.Data.PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
            var s = "_" + Guid.NewGuid().ToString("N")[..10];
            await PgItemStore.MigrateAsync(source, "i" + s); await PgCharacterStore.MigrateAsync(source, "c" + s);
            await PgWalletStore.MigrateAsync(source, "w" + s); await PersistenceContractReadModel.MigrateAsync(source, "k" + s);
            return new Rig(source, s);
        }
        public async Task<long> Pilot()
        {
            await using var c = await source.OpenConnectionAsync(); await using var tx = await c.BeginTransactionAsync();
            var id = await Characters.InsertAsync(c, tx, new NewCharacter(1, Guid.NewGuid().ToString("N")[..12], 0, 1, 1, 1, 11, 1376, 1000044, null, Station, 30000142, 20000020, 10000002, null, null));
            await Wallets.OpenAsync(c, tx, id, 100000m, 0); await tx.CommitAsync(); return id;
        }
        public async Task<long> Make(NewItem item, long? shipOf = null)
        {
            await using var c = await source.OpenConnectionAsync(); await using var tx = await c.BeginTransactionAsync();
            var id = await Items.CreateAsync(c, tx, item);
            if (shipOf is { } pilot) await Characters.SetShipAsync(c, tx, pilot, id);
            await tx.CommitAsync(); return id;
        }
        public ValueTask DisposeAsync() => source.DisposeAsync();
    }
    private static CreateItemExchangeRequest Req(long issuer, short type, ContractOfferedItem[] offered, ContractRequestedItem[] wanted) =>
        new(issuer, 200, false, Rig.Station, ItemFlags.Hangar, 0, 0, 1440, 0, 0, 0, 0, 0, 1000, "", "", offered, 5,
            ContractType: type, EndStationId: type == 3 ? Rig.Station : 0, NumDays: type == 3 ? 1 : 0, RequestedItems: wanted);

    [PgFact]
    public async Task AcademyCargoCannotChangeOwnerInsideAnOrdinaryShip()
    {
        await using var rig = await Rig.CreateAsync();
        var issuer = await rig.Pilot();
        var ship = await rig.Make(new NewItem(587, issuer, Rig.Station, ItemFlags.Hangar, Singleton: true));
        var cargo = await rig.Make(new NewItem(555, issuer, ship, ItemFlags.Cargo, Quantity: 12));
        var writer = rig.Writer;
        writer.IsAcademyType = type => type == 555;
        var error = await Assert.ThrowsAsync<ContractUserErrorException>(() =>
            writer.CreateContractAsync(Req(issuer, 1, [new(ship, 1)], []), default).AsTask());
        Assert.Equal("CannotTradeNonTradable", error.Message);
        Assert.Equal(issuer, (await rig.Items.GetAsync(ship))!.OwnerId);
        Assert.Equal(issuer, (await rig.Items.GetAsync(cargo))!.OwnerId);
        Assert.Equal(ship, (await rig.Items.GetAsync(cargo))!.LocationId);
    }

    [PgFact]
    public async Task Exchange_requests_store_all_types_and_quantities_with_one_insert()
    {
        await using var r = await Rig.CreateAsync();
        var issuer = await r.Pilot();
        foreach (var count in new[] { 2, 32 })
        {
            var wanted = Enumerable.Range(1, count).Select(i => new ContractRequestedItem(33 + i, i)).ToArray();
            var inserts = 0;
            using var trace = new Activity("contract request").Start();
            using var listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == "Npgsql",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStopped = activity =>
                {
                    if (activity.TraceId == trace.TraceId && activity.GetTagItem("db.query.text") is string sql &&
                        sql.Contains($"INSERT INTO {r.Schema}.contract_requested_items", StringComparison.Ordinal))
                        Interlocked.Increment(ref inserts);
                },
            };
            ActivitySource.AddActivityListener(listener);
            var created = await r.Writer.CreateContractAsync(Req(issuer, 1, [], wanted), default);
            Assert.Equal(1, inserts);
            await using var query = r.Source.CreateCommand(
                $"SELECT type_id, quantity FROM {r.Schema}.contract_requested_items WHERE contract_id=$1 ORDER BY type_id");
            query.Parameters.AddWithValue(created.ContractId);
            await using var reader = await query.ExecuteReaderAsync();
            foreach (var item in wanted)
            {
                Assert.True(await reader.ReadAsync());
                Assert.Equal((long)item.TypeId, Convert.ToInt64(reader[0]));
                Assert.Equal((long)item.Quantity, Convert.ToInt64(reader[1]));
            }
            Assert.False(await reader.ReadAsync());
        }
    }

    [PgFact]
    public async Task A_fitted_ship_batch_creates_separate_contracts_and_rolls_back_an_invalid_batch()
    {
        await using var rig = await Rig.CreateAsync();
        var issuer = await rig.Pilot();
        var assignee = await rig.Pilot();
        await using (var sde = rig.Source.CreateCommand($$"""
            CREATE TABLE {{rig.Schema}}.types (key text PRIMARY KEY, doc jsonb NOT NULL);
            CREATE TABLE {{rig.Schema}}.groups (key text PRIMARY KEY, doc jsonb NOT NULL);
            INSERT INTO {{rig.Schema}}.types VALUES ('587', '{"groupID":25}');
            INSERT INTO {{rig.Schema}}.groups VALUES ('25', '{"categoryID":6}');
            """))
            await sde.ExecuteNonQueryAsync();

        var first = await rig.Make(new NewItem(587, issuer, Rig.Station, ItemFlags.Hangar, Singleton: true));
        var second = await rig.Make(new NewItem(587, issuer, Rig.Station, ItemFlags.Hangar, Singleton: true));
        var firstModule = await rig.Make(new NewItem(2048, issuer, first, 27, Singleton: true));
        var secondModule = await rig.Make(new NewItem(2048, issuer, second, 27, Singleton: true));
        var assembledForSomeoneElse = await rig.Make(new NewItem(587, assignee, Rig.Station, ItemFlags.Hangar, Singleton: true));
        var packaged = await rig.Make(new NewItem(587, issuer, Rig.Station, ItemFlags.Hangar, Quantity: 1));
        var proxy = new ContractProxyService(writeModel: rig.Writer, readSkillLevel: (_, _, _) => ValueTask.FromResult(1),
            readCurrentOrganizationIds: (_, _) => ValueTask.FromResult((200L, 0L)));
        var pilot = new ClientSession { CharacterId = issuer };
        pilot.Set("stationid", new PyInt(Rig.Station));

        Task<PyValue> Create(params long[] ships)
        {
            var state = Py.Dict(
                ("contractType", new PyInt(1)), ("isPrivate", PyBool.True), ("assignedToID", new PyInt(assignee)),
                ("minutesExpire", new PyInt(1440)), ("startStationID", new PyInt(Rig.Station)),
                ("price", new PyInt(1000)), ("multiContract", PyBool.True),
                ("itemList", new PyList(ships.Select(id => (PyValue)new PyList([new PyInt(id), new PyInt(1)])).ToArray())));
            var terms = new PyObjectEx(ObjectExKind.Ex2,
                PyTuple.Of(PyTuple.Of(new PyToken("contracts.contractStruct.ContractStruct")), state), [], []);
            return proxy.CreateContract(new ServiceCall { Method = "CreateContract", Args = [terms], Session = pilot });
        }

        var refusal = await Assert.ThrowsAsync<MachoWrappedException>(() => Create(first, assembledForSomeoneElse));
        Assert.Equal("ConNotInStation", refusal.Error.UserErrorMessage);
        var notAssembled = await Assert.ThrowsAsync<MachoWrappedException>(() => Create(first, packaged));
        Assert.Equal("ConMultiContractNotShip", notAssembled.Error.UserErrorMessage);
        Assert.Equal(issuer, (await rig.Items.GetAsync(first))!.OwnerId);
        Assert.Equal(issuer, (await rig.Items.GetAsync(firstModule))!.OwnerId);

        var ids = Assert.IsType<PyList>(await Create(second, first)).Items;
        Assert.Equal(2, ids.Count);
        Assert.NotEqual(ids[0], ids[1]);
        foreach (var (id, ship, module) in new[] { (ids[0], second, secondModule), (ids[1], first, firstModule) })
        {
            var contractId = Assert.IsType<PyInt>(id).Value;
            await using var query = rig.Source.CreateCommand($"""
                SELECT c.price_isk, i.item_id
                FROM {rig.Schema}.contract_records c
                JOIN {rig.Schema}.contract_items i USING (contract_id)
                WHERE c.contract_id = $1
                """);
            query.Parameters.AddWithValue(contractId);
            await using var row = await query.ExecuteReaderAsync();
            Assert.True(await row.ReadAsync());
            Assert.Equal(1000m, row.GetDecimal(0));
            Assert.Equal(ship, row.GetInt64(1));
            Assert.False(await row.ReadAsync());
            Assert.Equal(ship, (await rig.Items.GetAsync(module))!.LocationId);
            Assert.Equal((await rig.Items.GetAsync(ship))!.OwnerId, (await rig.Items.GetAsync(module))!.OwnerId);
        }
    }

    [PgFact]
    public async Task The_ship_a_pilot_flies_cannot_be_offered()
    {
        await using var r = await Rig.CreateAsync(); var pilot = await r.Pilot();
        var ship = await r.Make(new NewItem(587, pilot, Rig.Station, ItemFlags.Hangar, Singleton: true), pilot);
        var refused = await Assert.ThrowsAsync<ContractUserErrorException>(() => r.Writer.CreateContractAsync(Req(pilot, 1, [new(ship, 1)], []), default).AsTask());
        Assert.Equal("ConCannotTradeCurrentShip", refused.Message);
        Assert.Equal(pilot, (await r.Items.GetAsync(ship))!.OwnerId);
    }

    [PgFact]
    public async Task AnExchangeCannotTakeAnOrdinaryShipContainingAcademyCargo()
    {
        await using var rig = await Rig.CreateAsync();
        var issuer = await rig.Pilot();
        var pilot = await rig.Pilot();
        var ship = await rig.Make(new NewItem(587, pilot, Rig.Station, ItemFlags.Hangar, Singleton: true));
        var cargo = await rig.Make(new NewItem(555, pilot, ship, ItemFlags.Cargo, Quantity: 12));
        var writer = rig.Writer;
        writer.IsAcademyType = type => type == 555;
        var contract = await writer.CreateContractAsync(Req(issuer, 1, [], [new(587, 1)]), default);
        var error = await Assert.ThrowsAsync<ContractUserErrorException>(async () =>
            await writer.AcceptItemExchangeAsync(contract.ContractId, pilot, 200, 0, false, 1000, default));
        Assert.Equal("CannotTradeNonTradable", error.Message);
        Assert.Equal(pilot, (await rig.Items.GetAsync(ship))!.OwnerId);
        Assert.Equal(pilot, (await rig.Items.GetAsync(cargo))!.OwnerId);
    }

    [PgFact]
    public async Task AnExchangeSelectsEligibleCargoWhenTwoLoadedShipsMatch()
    {
        await using var rig = await Rig.CreateAsync();
        var issuer = await rig.Pilot();
        var pilot = await rig.Pilot();
        var blocked = await rig.Make(new NewItem(587, pilot, Rig.Station, ItemFlags.Hangar, Singleton: true));
        var available = await rig.Make(new NewItem(587, pilot, Rig.Station, ItemFlags.Hangar, Singleton: true));
        var restricted = await rig.Make(new NewItem(555, pilot, blocked, ItemFlags.Cargo, Quantity: 12));
        var goods = await rig.Make(new NewItem(34, pilot, available, ItemFlags.Cargo, Quantity: 2));
        var writer = rig.Writer;
        writer.IsAcademyType = type => type == 555;
        var contract = await writer.CreateContractAsync(Req(issuer, 1, [], [new(587, 1)]), default);
        await writer.AcceptItemExchangeAsync(contract.ContractId, pilot, 200, 0, false, 1000, default);
        Assert.Equal(pilot, (await rig.Items.GetAsync(blocked))!.OwnerId);
        Assert.Equal(pilot, (await rig.Items.GetAsync(restricted))!.OwnerId);
        Assert.Equal(issuer, (await rig.Items.GetAsync(available))!.OwnerId);
        Assert.Equal(issuer, (await rig.Items.GetAsync(goods))!.OwnerId);
    }

    [PgFact]
    public async Task Packaged_stock_is_used_before_a_loaded_ship()
    {
        await using var r = await Rig.CreateAsync(); var pilot = await r.Pilot(); var issuer = await r.Pilot();
        var loaded = await r.Make(new NewItem(587, pilot, Rig.Station, ItemFlags.Hangar, Singleton: true));
        var cargo = await r.Make(new NewItem(34, pilot, loaded, ItemFlags.Cargo, Quantity: 2));
        await r.Make(new NewItem(587, pilot, Rig.Station, ItemFlags.Hangar, Quantity: 5));
        var contract = await r.Writer.CreateContractAsync(Req(issuer, 1, [], [new(587, 1)]), default);
        await r.Writer.AcceptItemExchangeAsync(contract.ContractId, pilot, 200, 0, false, 1000, default);
        Assert.Equal(pilot, (await r.Items.GetAsync(cargo))!.OwnerId);
    }

    [PgFact]
    public async Task A_failed_courier_hands_over_the_contents_of_containers()
    {
        await using var r = await Rig.CreateAsync(); var issuer = await r.Pilot(); var hauler = await r.Pilot();
        var box = await r.Make(new NewItem(3467, issuer, Rig.Station, ItemFlags.Hangar, Singleton: true));
        var goods = await r.Make(new NewItem(34, issuer, box, 0, Quantity: 7));
        var contract = await r.Writer.CreateContractAsync(Req(issuer, 3, [new(box, 1)], []), default);
        Assert.NotEqual(issuer, (await r.Items.GetAsync(goods))!.OwnerId);
        await r.Writer.AcceptContractAsync(contract.ContractId, hauler, 200, 0, false, 1000, Rig.Station, default);
        await r.Writer.CompleteContractAsync(contract.ContractId, 7, hauler, 200, 0, Rig.Station, false, default);
        Assert.Equal(hauler, (await r.Items.GetAsync(box))!.OwnerId);
        Assert.Equal(hauler, (await r.Items.GetAsync(goods))!.OwnerId);
    }
}
