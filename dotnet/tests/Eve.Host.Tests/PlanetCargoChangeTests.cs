using Eve.Data;
using Eve.Events;
using Eve.Inventory;
using Eve.Marshal;
using Eve.Planets;
using Eve.Scheduler;
using Eve.Services;
using Eve.Services.Planets;
using Eve.Skills;
using Npgsql;

namespace Eve.Host.Tests;

public sealed class PlanetCargoChangeTests : IAsyncLifetime
{
    private const long Owner = 90_061, Planet = 40_486_618;
    private const int Center = 2524, Pad = 2544, Commodity = 3645;
    private readonly string _suffix = Guid.NewGuid().ToString("N")[..10];
    private string InventorySchema => "pci_" + _suffix;
    private string PlanetSchema => "pcp_" + _suffix;
    private string SkillsSchema => "pcs_" + _suffix;
    private string EventsSchema => "pce_" + _suffix;
    private NpgsqlDataSource _source = null!;
    private PgItemStore _items = null!;
    private PlanetStore _store = null!;
    private Colony _colony = null!;
    private PlanetMgrService _service = null!;
    private long _nowMs;
    private readonly List<(long Owner, long Planet, bool StillPresent)> _presenceNotices = [];
    private readonly List<(long Owner, PyValue? Planet)> _majorUpdates = [];

    public async Task InitializeAsync()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        _source = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(PgConnection.ForTest(url))
        {
            MaxPoolSize = 1, Timeout = 3,
        }.ConnectionString);
        await PgItemStore.MigrateAsync(_source, InventorySchema);
        await PlanetStore.MigrateAsync(_source, PlanetSchema);
        _items = new PgItemStore(_source, InventorySchema);
        _store = new PlanetStore(_source, PlanetSchema);
        var body = Assert.IsType<PlanetBody>(await PlanetCatalogLoader.PlanetAsync(_source, Planet));
        var catalog = await PlanetCatalogLoader.LoadAsync(_source);
        var field = new DeterministicResourceField();
        _nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _colony = new Colony(catalog, field, Planet, body.TypeId, body.Radius, Owner) { CurrentSimTime = Py.FileTimeFromUnixMs(_nowMs) };
        _service = new PlanetMgrService(_source, _store, catalog, field, _items, null!, new PgSkillStore(_source, SkillsSchema),
            () => _nowMs, (owner, planet) =>
            {
                _majorUpdates.Add((owner, planet));
                return Task.CompletedTask;
            }, _ => Task.CompletedTask, InventorySchema,
            notifyColonyPresence: async (owner, planet) =>
            {
                var id = Assert.IsType<PyInt>(planet).Value;
                _presenceNotices.Add((owner, id, await _store.ReadAsync(owner, id) is not null));
            });
    }

    public async Task DisposeAsync()
    {
        try
        {
            foreach (var schema in new[] { PlanetSchema, InventorySchema, SkillsSchema, EventsSchema })
            {
                await using var command = _source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
                await command.ExecuteNonQueryAsync();
            }
        }
        finally { await _source.DisposeAsync(); }
    }

    [PgFact]
    public async Task Abandon_removes_only_the_pilots_deployed_pin_items_with_one_connection()
    {
        await PgSkillStore.MigrateAsync(_source, SkillsSchema);
        await EventBus.MigrateAsync(_source, EventsSchema);
        await using var scheduler = new DurableScheduler(_source, () => 0);
        _items.Events = new EventBus(_source, scheduler, schema: EventsSchema);
        var deployed = new List<long>();
        long stack, foreign, unrelated;
        await using (var connection = await _source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await using var countDeletes = new NpgsqlCommand($"""
                CREATE TABLE {InventorySchema}.deletes (n integer);
                CREATE FUNCTION {InventorySchema}.count_delete() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN INSERT INTO {InventorySchema}.deletes VALUES (1); RETURN NULL; END;
                $$;
                CREATE TRIGGER count_delete AFTER DELETE ON {InventorySchema}.items
                FOR EACH STATEMENT EXECUTE FUNCTION {InventorySchema}.count_delete();
                """, connection, transaction);
            await countDeletes.ExecuteNonQueryAsync();
            Task<long> Create(int type, long owner, long location, long quantity = 1) =>
                _items.CreateAsync(connection, transaction, new NewItem(type, owner, location, 0, Quantity: quantity));
            stack = await Create(Center, Owner, 90_062, 3);
            foreign = await Create(Pad, Owner + 1, Planet);
            unrelated = await Create(Pad, Owner, Planet);
            AddPin(stack, Center, PinKind.CommandCenter);
            AddPin(foreign, Pad, PinKind.Launchpad);
            for (var i = 0; i < 30; i++)
            {
                var id = await Create(Pad, Owner, Planet);
                deployed.Add(id);
                AddPin(id, Pad, PinKind.Launchpad);
            }
            await _store.SaveAsync(connection, transaction, Owner, Planet, ColonyDocument.From(_colony), _colony.CurrentSimTime);
            await transaction.CommitAsync();
        }
        Assert.IsType<PyNone>(await _service.UserAbandonPlanet(Call("UserAbandonPlanet")));
        Assert.Equal((Owner, Planet, false), Assert.Single(_presenceNotices));
        Assert.Null(await _store.ReadAsync(Owner, Planet));
        var remaining = (await _items.InContainerAsync(Planet)).Select(item => item.Id).ToArray();
        Assert.Equal(new[] { foreign, unrelated }.Order(), remaining.Order());
        Assert.Equal(3L, Assert.IsType<Item>(await _items.GetAsync(stack)).Quantity);
        await using var statements = _source.CreateCommand($"SELECT count(*) FROM {InventorySchema}.deletes");
        Assert.Equal(1L, await statements.ExecuteScalarAsync());
        await using var events = _source.CreateCommand($"""
            SELECT (payload->>'itemId')::bigint FROM {EventsSchema}.outbox
            WHERE topic = $1 AND (payload->>'previousOwnerId')::bigint = $2 AND (payload->>'ownerId')::bigint = 0
            ORDER BY id
            """);
        events.Parameters.AddWithValue(PgItemStore.ItemOwnershipChangedTopic);
        events.Parameters.AddWithValue(Owner);
        var deleted = new List<long>();
        await using var reader = await events.ExecuteReaderAsync();
        while (await reader.ReadAsync()) deleted.Add(reader.GetInt64(0));
        Assert.Equal(deployed, deleted);
    }

    [PgFact]
    public async Task Expedited_transfer_uses_the_time_after_waiting_for_the_database()
    {
        AddPin(1, Center, PinKind.CommandCenter);
        AddPin(2, Pad, PinKind.Launchpad);
        _colony.Pins[1].Contents[Commodity] = 4;
        _colony.Links[(1, 2)] = new Link { End1 = 1, End2 = 2, TypeId = _colony.Catalog.LinkTypeId };
        await using (var connection = await _source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await _store.SaveAsync(connection, transaction, Owner, Planet, ColonyDocument.From(_colony), _colony.CurrentSimTime);
            await transaction.CommitAsync();
        }
        Task<PyValue> transferring;
        await using (var occupied = await _source.OpenConnectionAsync())
        {
            transferring = _service.UserTransferCommodities(Call("UserTransferCommodities",
                PyList.Of(new PyLong(1), new PyLong(2)), new PyDict([new(new PyInt(Commodity), new PyLong(3))]))).AsTask();
            _nowMs += 60_000;
        }

        var result = Assert.IsType<PyTuple>(await transferring);
        var saved = Assert.IsType<ColonyDocument>(await _store.ReadAsync(Owner, Planet));
        var source = saved.Pins.Single(pin => pin.Id == 1);
        var transferTime = Py.FileTimeFromUnixMs(_nowMs);
        Assert.Empty(_presenceNotices);
        Assert.Empty(_majorUpdates);
        Assert.Equal(transferTime, saved.CurrentSimTime);
        Assert.Collection(result.Items, time => Assert.Equal(new PyLong(transferTime), time),
            time => Assert.Equal(new PyLong(source.LastRunTime!.Value), time));
        Assert.True(source.LastRunTime > saved.CurrentSimTime);
        Assert.Equal(1L, source.Contents[Commodity]);
        Assert.Equal(3L, saved.Pins.Single(pin => pin.Id == 2).Contents[Commodity]);
    }

    private void AddPin(long id, int type, PinKind kind) =>
        _colony.Pins[id] = new Pin { Id = id, TypeId = type, Kind = kind, OwnerId = Owner };

    private static ServiceCall Call(string method, params PyValue[] args) => new()
    {
        Method = method, Args = args, BoundObjectParameters = new PyLong(Planet), Session = new ClientSession { CharacterId = Owner },
    };
}
