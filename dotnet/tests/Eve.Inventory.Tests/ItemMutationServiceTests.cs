using Eve.Data;
using Eve.Dogma;
using Eve.Events;
using Eve.Inventory;
using Eve.Inventory.Mutation;
using Eve.Scheduler;
using Eve.Sde;
using Npgsql;

namespace Eve.Inventory.Tests;

/// <summary>
/// The abyssal mutation authority over a scratch item schema, a scratch event bus and the real SDE (skipped without EVE_PG_URL;
/// skipped is not passed). The numbers are the spec's worked example: mutaplasmid 47297 on 50MN Microwarpdrive I (12052) gives 47408.
/// </summary>
public class ItemMutationServiceTests
{
    private const long Character = 140_000_001;
    private const long Stranger = 140_000_002;
    private const long Station = 60015249;
    private const long OtherStation = 60000610;
    private const long ClockMs = 1_700_000_000_123;
    private const int Mutaplasmid = 47297;
    private const int Microwarpdrive = 12052;
    private const int Abyssal = 47408;
    private const int SmallArmorRepairerII = 1183;

    /// <summary>Roll fractions that give the spec's multipliers 1.0, 0.95, 1.325, 0.8, 1.3 for attributes 6, 20, 30, 50, 554.</summary>
    private static readonly Dictionary<int, double> WorkedRolls = new() { [6] = 0.5, [20] = 0.25, [30] = 0.75, [50] = 0.0, [554] = 1.0 };

    private static readonly Lazy<Task<(DogmaStatic Statics, MutatorCatalog Catalog)>> StaticData = new(LoadStaticDataAsync);

    private static async Task<(DogmaStatic Statics, MutatorCatalog Catalog)> LoadStaticDataAsync()
    {
        var source = NpgsqlDataSource.Create(PgConnection.ForTest(PgFactAttribute.Url!));
        var sde = new SdeReader(source);
        Assert.True(await sde.BuildAsync() is not null, "no SDE is loaded: run `cargo run -p eve-sde -- ensure --pg $EVE_PG_URL`");
        return (await DogmaStatic.LoadAsync(sde), await MutatorCatalog.LoadAsync(sde));
    }

    private static MutationRoll Rolls(IReadOnlyDictionary<int, double> fractions) => attribute => fractions[attribute];

    private static void AssertSameBits(IReadOnlyDictionary<int, double> expected, IReadOnlyDictionary<int, double> actual)
    {
        Assert.Equal(expected.Keys.Order(), actual.Keys.Order());
        foreach (var (attribute, value) in expected)
        {
            Assert.Equal(BitConverter.DoubleToInt64Bits(value), BitConverter.DoubleToInt64Bits(actual[attribute]));
        }
    }

    private static void AssertValues(IReadOnlyDictionary<int, double> expected, IReadOnlyDictionary<int, double> actual, int precision = 9)
    {
        Assert.Equal(expected.Keys.Order(), actual.Keys.Order());
        foreach (var (attribute, value) in expected)
        {
            Assert.Equal(value, actual[attribute], precision);
        }
    }

    /// <summary>A scratch item schema, event bus and scheduler, with the real static data, and what the bus delivered to a subscriber.</summary>
    private sealed class Mutations : IAsyncDisposable
    {
        private readonly NpgsqlDataSource _source;
        private readonly string _schema;
        private readonly string _eventsSchema;
        private readonly string _schedulerSchema;

        private Mutations(NpgsqlDataSource source, string id, DogmaStatic statics, MutatorCatalog catalog)
        {
            _source = source;
            _schema = "mut_" + id;
            _eventsSchema = "mute_" + id;
            _schedulerSchema = "muts_" + id;
            Statics = statics;
            Catalog = catalog;
            Items = new PgItemStore(source, _schema);
            Store = new ItemMutationStore(source, _schema);
            Scheduler = new DurableScheduler(source, () => ClockMs, new SchedulerOptions { Concurrency = 1 }, _schedulerSchema);
            Bus = new EventBus(source, Scheduler, null, _eventsSchema);
        }

        public NpgsqlDataSource Source => _source;
        public string Schema => _schema;
        public string ProvenanceTable => $"{_schema}.item_mutations";
        public string OutboxTable => $"{_eventsSchema}.outbox";
        public DogmaStatic Statics { get; }
        public MutatorCatalog Catalog { get; }
        public PgItemStore Items { get; }
        public ItemMutationStore Store { get; }
        public DurableScheduler Scheduler { get; }
        public EventBus Bus { get; }
        public List<DomainEvent> Delivered { get; } = [];

        public static async Task<Mutations> CreateAsync()
        {
            var (statics, catalog) = await StaticData.Value;
            var source = NpgsqlDataSource.Create(PgConnection.ForTest(PgFactAttribute.Url!));
            var id = Guid.NewGuid().ToString("N")[..12];
            var mutations = new Mutations(source, id, statics, catalog);
            await PgItemStore.MigrateAsync(source, mutations._schema);
            await DurableScheduler.MigrateAsync(source, mutations._schedulerSchema);
            await EventBus.MigrateAsync(source, mutations._eventsSchema);
            mutations.Bus.Subscribe("test.item_mutated", [ItemMutationService.MutatedTopic], (context, _) =>
            {
                mutations.Delivered.Add(context.Event);
                return Task.CompletedTask;
            });
            await mutations.Bus.PumpAsync();
            return mutations;
        }

        /// <summary>The service as a restarted process would build it: fresh handles over the same schema.</summary>
        public ItemMutationService Service(MutationRoll? roll = null, DogmaStatic? statics = null) =>
            new(_source, new PgItemStore(_source, _schema), new ItemMutationStore(_source, _schema), Catalog, statics ?? Statics, new BusEvents(Bus), () => ClockMs,
                roll ?? Rolls(WorkedRolls));

        /// <summary>The Event Bus as the authority's port (the Host supplies the same in production).</summary>
        private sealed class BusEvents(EventBus bus) : IItemMutationEvents
        {
            public async Task PublishMutatedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ItemMutationService.ItemMutated payload, string key, CancellationToken cancellationToken)
            {
                await bus.PublishAsync(connection, transaction, ItemMutationService.MutatedTopic, payload, key, cancellationToken);
            }

            public void Wake() => bus.Wake();
        }

        public async Task<long> AddAsync(int type, long owner, long location, int flag, long quantity = 1, bool singleton = false)
        {
            await using var connection = await _source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            var id = await Items.CreateAsync(connection, transaction, new NewItem(type, owner, location, flag, quantity, singleton));
            await transaction.CommitAsync();
            return id;
        }

        public async Task SetBlueprintLockedAsync(long id)
        {
            await using var connection = await _source.OpenConnectionAsync();
            await Sql.ExecuteAsync(connection, null, $"UPDATE {_schema}.items SET blueprint_locked = true WHERE id = $1", CancellationToken.None, id);
        }

        /// <summary>Drops a table, so that the next write to it fails inside the mutation's transaction.</summary>
        public async Task DropAsync(string qualifiedTable)
        {
            await using var connection = await _source.OpenConnectionAsync();
            await Sql.ExecuteAsync(connection, null, $"DROP TABLE {qualifiedTable}", CancellationToken.None);
        }

        /// <summary>What the character and the stranger own: what a refusal or a failure must leave as it was.</summary>
        public async Task<List<(long Id, int Type, long Quantity, bool Singleton, long Location, int Flag, long Owner)>> ItemsAsync()
        {
            var owned = new List<(long Id, int Type, long Quantity, bool Singleton, long Location, int Flag, long Owner)>();
            foreach (var owner in new[] { Character, Stranger })
            {
                owned.AddRange((await Items.OwnedByAsync(owner)).Select(i => (i.Id, i.TypeId, i.Quantity, i.Singleton, i.LocationId, i.Flag, i.OwnerId)));
            }
            return owned.OrderBy(i => i.Id).ToList();
        }

        public async Task<long> ProvenanceCountAsync()
        {
            await using var connection = await _source.OpenConnectionAsync();
            return (long)(await Sql.ScalarAsync(connection, null, $"SELECT count(*) FROM {ProvenanceTable}", CancellationToken.None))!;
        }

        /// <summary>A published mutaplasmid and an input type that is listed for it but not published (the client filters those out).</summary>
        public async Task<(int Mutator, int Input)> UnpublishedPairAsync()
        {
            var sde = new SdeReader(_source);
            var published = (await sde.ReadTypeSummariesAsync()).Where(t => t.Published).Select(t => (long)t.TypeId).ToHashSet();
            var pair = (await sde.ReadAsync("dynamicItemAttributes"))
                .Where(row => published.Contains(row.Key))
                .SelectMany(row => row.Doc.GetProperty("inputOutputMapping").EnumerateArray()
                    .SelectMany(mapping => mapping.GetProperty("applicableTypes").EnumerateArray())
                    .Select(input => (Mutator: row.Key, Input: input.GetInt64())))
                .First(candidate => !published.Contains(candidate.Input));
            return ((int)pair.Mutator, (int)pair.Input);
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var schema in new[] { _schema, _eventsSchema, _schedulerSchema })
            {
                try
                {
                    await using var drop = _source.CreateCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE");
                    await drop.ExecuteNonQueryAsync();
                }
                catch (NpgsqlException)
                {
                    // Leaving a scratch schema behind is better than failing the test.
                }
            }
            await _source.DisposeAsync();
        }
    }

    private static async Task<(long Mutator, long Source)> StandardAsync(Mutations m, long mutatorQuantity = 1)
    {
        var mutator = await m.AddAsync(Mutaplasmid, Character, Station, ItemFlags.Hangar, mutatorQuantity);
        var source = await m.AddAsync(Microwarpdrive, Character, Station, ItemFlags.Hangar, 1, singleton: true);
        return (mutator, source);
    }

    /// <summary>A refusal: the typed reason, the world as it was, and no announcement.</summary>
    private static async Task AssertRefusedAsync(Mutations m, ItemMutationRefusal reason, ItemMutationRequest request, MutationRoll? roll = null)
    {
        var items = await m.ItemsAsync();
        var provenance = await m.ProvenanceCountAsync();
        await m.Bus.PumpAsync();
        var announced = m.Delivered.Count;

        var outcome = await m.Service(roll).MutateAsync(request);

        Assert.Equal(reason, Assert.IsType<ItemMutationRefused>(outcome).Reason);
        Assert.Equal(items, await m.ItemsAsync());
        Assert.Equal(provenance, await m.ProvenanceCountAsync());
        await m.Bus.PumpAsync();
        Assert.Equal(announced, m.Delivered.Count);
    }

    // ---- success --------------------------------------------------------------------------------------------------------------------------------

    [PgFact]
    public async Task A_mutaplasmid_and_a_module_make_the_abyssal_module_in_the_source_place_with_the_rolled_values()
    {
        await using var m = await Mutations.CreateAsync();
        var (mutator, source) = await StandardAsync(m);

        var receipt = Assert.IsType<ItemMutationAccepted>(await m.Service().MutateAsync(new(Character, Station, mutator, source))).Receipt;

        Assert.Equal(Abyssal, receipt.TypeId);
        Assert.Equal(Station, receipt.LocationId);
        Assert.Equal(ItemFlags.Hangar, receipt.Flag);
        var made = await m.Items.GetAsync(receipt.ItemId);
        Assert.NotNull(made);
        Assert.Equal((Abyssal, Character, Station, ItemFlags.Hangar, 1L, true), (made.TypeId, made.OwnerId, made.LocationId, made.Flag, made.Quantity, made.Singleton));
        Assert.Null(await m.Items.GetAsync(mutator));
        Assert.Null(await m.Items.GetAsync(source));

        Assert.Equal(180.0, receipt.MutatedValues[6], 9);
        Assert.Equal(475.0, receipt.MutatedValues[20], 9);
        Assert.Equal(198.75, receipt.MutatedValues[30], 9);
        Assert.Equal(40.0, receipt.MutatedValues[50], 9);
        Assert.Equal(650.0, receipt.MutatedValues[554], 9);
        Assert.Equal(5, receipt.MutatedValues.Count);
    }

    [PgFact]
public async Task Maximum_mutation_replaces_the_same_module_from_static_source_and_is_idempotent_after_reload()
{
    await using var m = await Mutations.CreateAsync();
    var moduleId = await m.AddAsync(Microwarpdrive, Character, Station, ItemFlags.Hangar, singleton: true);
    await m.Statics.EnsureTypesAsync([Microwarpdrive]);
    var source = m.Statics.Type(Microwarpdrive)!.Attributes;
    var plan = Assert.IsType<Accepted<MutationPlan>>(m.Catalog.BestPlan(Microwarpdrive, source)).Value;
    var expectedMultipliers = plan.Ranges.ToDictionary(range => range.AttributeId,
        range => MutationMath.BestMultiplier(range, source[range.AttributeId]));
    var expectedValues = plan.Ranges.ToDictionary(range => range.AttributeId,
        range => source[range.AttributeId] * expectedMultipliers[range.AttributeId]);

    var result = await m.Service().MaximizeAsync(Character, [new ItemMutationMaximumTarget(moduleId, Station, ItemFlags.Hangar)]);

    Assert.Equal(1, result.Changed);
    Assert.Equal(0, result.Skipped);
    var newItem = Assert.Single(result.Changes, change => change.After.TypeId == plan.OutputTypeId).After;
    Assert.NotEqual(moduleId, newItem.Id);
    Assert.Null(await m.Items.GetAsync(moduleId));
    Assert.Equal(plan.OutputTypeId, (await m.Items.GetAsync(newItem.Id))!.TypeId);
    var record = await new ItemMutationStore(m.Source, m.Schema).GetAsync(newItem.Id);
    Assert.NotNull(record);
    Assert.Equal(Microwarpdrive, record.SourceTypeId);
    Assert.Equal(newItem.Id, record.MutatorItemId);
    AssertValues(expectedMultipliers, record.Multipliers);
    AssertValues(expectedValues, record.MutatedValues);

    var restarted = await new ItemMutationStore(m.Source, m.Schema).GetAsync(newItem.Id);
    Assert.NotNull(restarted);
    AssertSameBits(expectedMultipliers, restarted.Multipliers);
    var again = await m.Service().MaximizeAsync(Character, [new ItemMutationMaximumTarget(newItem.Id, Station, ItemFlags.Hangar)]);
    Assert.Equal(0, again.Changed);
    Assert.Equal(1, again.Skipped);
    Assert.Contains("already maximum", again.SkippedReasons.Keys);
}

    [PgFact]
    public async Task A_previously_mutated_item_is_replaced_to_refresh_its_item_id_keyed_attributes()
    {
        await using var m = await Mutations.CreateAsync();
        var (mutatorId, sourceId) = await StandardAsync(m);
        var previous = Assert.IsType<ItemMutationAccepted>(
            await m.Service().MutateAsync(new ItemMutationRequest(Character, Station, mutatorId, sourceId))).Receipt;

        var maximum = await m.Service().MaximizeAsync(Character,
            [new ItemMutationMaximumTarget(previous.ItemId, Station, ItemFlags.Hangar)]);

        Assert.Equal(1, maximum.Changed);
        var refreshed = Assert.Single(maximum.Changes, change => change.After.Quantity == 1 && change.After.Id != previous.ItemId).After;
        Assert.NotEqual(previous.ItemId, refreshed.Id);
        Assert.Null(await m.Items.GetAsync(previous.ItemId));
        Assert.NotNull(await new ItemMutationStore(m.Source, m.Schema).GetAsync(refreshed.Id));

        var second = await m.Service().MaximizeAsync(Character,
            [new ItemMutationMaximumTarget(refreshed.Id, Station, ItemFlags.Hangar)]);
        Assert.Equal(0, second.Changed);
        Assert.Contains("already maximum", second.SkippedReasons.Keys);
    }

    [PgFact]
    public async Task Drone_stack_splits_into_singletons_and_a_mixed_bay_keeps_unmutable_drones()
    {
        await using var m = await Mutations.CreateAsync();
        const int hobgoblin = 2454;
        var sde = new SdeReader(m.Source);
        var droneCategory = m.Statics.CategoryId("Drone");
        Assert.NotNull(droneCategory);
        var groups = await sde.ReadAsync("groups");
        var droneGroups = groups.Where(group => group.Doc.GetProperty("categoryID").GetInt32() == droneCategory)
            .Select(group => (int)group.Key).ToHashSet();
        var inputRows = await sde.ReadAsync("dynamicItemAttributes");
        var mutatable = inputRows.SelectMany(row => row.Doc.GetProperty("inputOutputMapping").EnumerateArray()
            .SelectMany(mapping => mapping.GetProperty("applicableTypes").EnumerateArray()).Select(input => input.GetInt32())).ToHashSet();
        var unmutableDrone = (await sde.ReadTypeSummariesAsync())
            .First(type => type.Published && droneGroups.Contains(type.GroupId) && !mutatable.Contains(type.TypeId)).TypeId;

        var stackId = await m.AddAsync(hobgoblin, Character, Station, ItemFlags.DroneBay, quantity: 3);
        var unmutableId = await m.AddAsync(unmutableDrone, Character, Station, ItemFlags.DroneBay, quantity: 2);
        await m.Statics.EnsureTypesAsync([hobgoblin]);
        var source = m.Statics.Type(hobgoblin)!.Attributes;
        var plan = Assert.IsType<Accepted<MutationPlan>>(m.Catalog.BestPlan(hobgoblin, source)).Value;
        var volumes = (await sde.ReadAsync("types", [(long)hobgoblin, plan.OutputTypeId]))
            .ToDictionary(row => (int)row.Key, row => row.Doc.GetProperty("volume").GetDouble());
        Assert.Equal(volumes[hobgoblin], volumes[plan.OutputTypeId]);

        var result = await m.Service().MaximizeAsync(Character,
        [
            new ItemMutationMaximumTarget(stackId, Station, ItemFlags.DroneBay),
            new ItemMutationMaximumTarget(unmutableId, Station, ItemFlags.DroneBay),
        ]);

        Assert.Equal(3, result.Changed);
        Assert.Equal(2, result.Skipped);
        Assert.Contains("no applicable mutaplasmid", result.SkippedReasons.Keys);
        var bay = await m.Items.InLocationAsync(Station, Character);
        var made = bay.Where(item => item.Flag == ItemFlags.DroneBay && item.TypeId == plan.OutputTypeId).ToArray();
        Assert.Equal(3, made.Length);
        Assert.All(made, item => Assert.True(item.Singleton && item.Quantity == 1));
        Assert.Equal(2, bay.Single(item => item.Id == unmutableId).Quantity);

        var repeated = await m.Service().MaximizeAsync(Character, made
            .Select(item => new ItemMutationMaximumTarget(item.Id, Station, ItemFlags.DroneBay)).ToArray());
        Assert.Equal(0, repeated.Changed);
        Assert.Equal(3, repeated.Skipped);
    }

    [PgFact]
    public async Task A_thousand_drone_stack_splits_without_loss_or_duplication_in_one_maximum_mutation()
    {
        await using var m = await Mutations.CreateAsync();
        const int hobgoblin = 2454;
        const int count = 1_000;
        var stackId = await m.AddAsync(hobgoblin, Character, Station, ItemFlags.DroneBay, quantity: count);
        await m.Statics.EnsureTypesAsync([hobgoblin]);
        var source = m.Statics.Type(hobgoblin)!.Attributes;
        var plan = Assert.IsType<Accepted<MutationPlan>>(m.Catalog.BestPlan(hobgoblin, source)).Value;

        var result = await m.Service().MaximizeAsync(Character, [new ItemMutationMaximumTarget(stackId, Station, ItemFlags.DroneBay)]);

        Assert.Equal(count, result.Changed);
        Assert.Equal(0, result.Skipped);
        Assert.Null(await m.Items.GetAsync(stackId));
        var drones = (await m.Items.InLocationAsync(Station, Character))
            .Where(item => item.Flag == ItemFlags.DroneBay && item.TypeId == plan.OutputTypeId).ToArray();
        Assert.Equal(count, drones.Length);
        Assert.All(drones, item => Assert.True(item.Singleton && item.Quantity == 1));
    }


    [PgFact]
    public async Task Maximum_mutation_refuses_a_target_owned_by_someone_else_inside_the_transaction()
    {
        await using var m = await Mutations.CreateAsync();
        var itemId = await m.AddAsync(Microwarpdrive, Stranger, Station, ItemFlags.Hangar, singleton: true);

        var result = await m.Service().MaximizeAsync(Character, [new ItemMutationMaximumTarget(itemId, Station, ItemFlags.Hangar)]);

        Assert.Equal(0, result.Changed);
        Assert.Equal(1, result.Skipped);
        Assert.Contains("wrong owner", result.SkippedReasons.Keys);
        Assert.Equal(Microwarpdrive, (await m.Items.GetAsync(itemId))!.TypeId);
        Assert.Null(await m.Items.Mutations.GetAsync(itemId));
    }

    [PgFact]
    public async Task Drones_in_flight_are_skipped_without_changing_their_type_or_quantity()
    {
        await using var m = await Mutations.CreateAsync();
        const int hobgoblin = 2454;
        var droneId = await m.AddAsync(hobgoblin, Character, 30000142, ItemFlags.InSpace, quantity: 2);

        var result = await m.Service().MaximizeAsync(Character, [new ItemMutationMaximumTarget(droneId, 30000142, ItemFlags.InSpace)]);

        Assert.Equal(0, result.Changed);
        Assert.Equal(2, result.Skipped);
        Assert.Contains("drone in flight", result.SkippedReasons.Keys);
        Assert.Equal((hobgoblin, 2L), ((await m.Items.GetAsync(droneId))!.TypeId, (await m.Items.GetAsync(droneId))!.Quantity));
        Assert.Null(await m.Items.Mutations.GetAsync(droneId));
    }

    [PgFact]
    public async Task The_changes_are_the_mutaplasmid_then_the_source_then_the_item_made_each_with_the_place_and_stack_it_had()
    {
        await using var m = await Mutations.CreateAsync();
        var (mutator, source) = await StandardAsync(m);

        var receipt = Assert.IsType<ItemMutationAccepted>(await m.Service().MutateAsync(new(Character, Station, mutator, source))).Receipt;

        // the mutaplasmid is a single unit here: consumed (after quantity 0); the source is consumed; the item made is new, from no place
        Assert.Equal(3, receipt.Changes.Count);
        Assert.Equal((mutator, 0L, Station, ItemFlags.Hangar, 1L), (receipt.Changes[0].After.Id, receipt.Changes[0].After.Quantity, receipt.Changes[0].PreviousLocationId, receipt.Changes[0].PreviousFlag, receipt.Changes[0].PreviousQuantity));
        Assert.Equal((source, 0L, Station, ItemFlags.Hangar, 1L), (receipt.Changes[1].After.Id, receipt.Changes[1].After.Quantity, receipt.Changes[1].PreviousLocationId, receipt.Changes[1].PreviousFlag, receipt.Changes[1].PreviousQuantity));
        Assert.Equal((receipt.ItemId, Abyssal, 1L, Station, ItemFlags.Hangar), (receipt.Changes[2].After.Id, receipt.Changes[2].After.TypeId, receipt.Changes[2].After.Quantity, receipt.Changes[2].After.LocationId, receipt.Changes[2].After.Flag));
        Assert.Equal((0L, 0, 0L), (receipt.Changes[2].PreviousLocationId, receipt.Changes[2].PreviousFlag, receipt.Changes[2].PreviousQuantity));
    }

    [PgFact]
    public async Task The_provenance_records_the_mutaplasmid_the_input_the_rolls_and_the_base_values()
    {
        await using var m = await Mutations.CreateAsync();
        var (mutator, source) = await StandardAsync(m);
        var receipt = Assert.IsType<ItemMutationAccepted>(await m.Service().MutateAsync(new(Character, Station, mutator, source))).Receipt;

        var record = await m.Store.GetAsync(receipt.ItemId);

        Assert.NotNull(record);
        Assert.Equal((Mutaplasmid, mutator, Microwarpdrive, source, Character, ClockMs),
            (record.MutatorTypeId, record.MutatorItemId, record.SourceTypeId, record.SourceItemId, record.CharacterId, record.CreatedAtMs));
        AssertValues(new Dictionary<int, double> { [6] = 1.0, [20] = 0.95, [30] = 1.325, [50] = 0.8, [554] = 1.3 }, record.Multipliers, 9);
        AssertValues(new Dictionary<int, double> { [6] = 0.5, [20] = 0.25, [30] = 0.75, [50] = 0, [554] = 1 }, record.RollFractions!, 9);
        AssertValues(new Dictionary<int, double> { [6] = 180, [20] = 500, [30] = 150, [50] = 50, [554] = 500 }, record.BaseValues, 9);
        AssertSameBits(receipt.Rolls, record.RollFractions!);
        AssertSameBits(receipt.MutatedValues, record.MutatedValues);
    }

    [PgFact]
    public async Task The_announcement_is_delivered_once_the_transaction_has_committed()
    {
        await using var m = await Mutations.CreateAsync();
        var (mutator, source) = await StandardAsync(m);

        var receipt = Assert.IsType<ItemMutationAccepted>(await m.Service().MutateAsync(new(Character, Station, mutator, source))).Receipt;
        await m.Bus.PumpAsync();

        var delivered = Assert.Single(m.Delivered);
        Assert.Equal(ItemMutationService.MutatedTopic, delivered.Topic);
        Assert.Equal($"char:{Character}", delivered.Key);
        Assert.Equal(new ItemMutationService.ItemMutated(receipt.ItemId, Abyssal, Mutaplasmid, Microwarpdrive, Character),
            delivered.Payload<ItemMutationService.ItemMutated>());
    }

    [PgFact]
    public async Task One_unit_of_a_stack_of_mutaplasmids_is_consumed_and_the_rest_stays()
    {
        await using var m = await Mutations.CreateAsync();
        var (mutator, source) = await StandardAsync(m, mutatorQuantity: 3);

        Assert.IsType<ItemMutationAccepted>(await m.Service().MutateAsync(new(Character, Station, mutator, source)));

        var left = await m.Items.GetAsync(mutator);
        Assert.NotNull(left);
        Assert.Equal(2, left.Quantity);
        Assert.Equal(Mutaplasmid, left.TypeId);
    }

    [PgFact]
    public async Task The_same_rolls_give_the_same_values_each_attribute_is_drawn_once_and_the_interval_ends_are_the_printed_multipliers()
    {
        await using var m = await Mutations.CreateAsync();
        var low = new Dictionary<int, double> { [6] = 0, [20] = 0, [30] = 0, [50] = 0, [554] = 0 };
        var high = new Dictionary<int, double> { [6] = 1, [20] = 1, [30] = 1, [50] = 1, [554] = 1 };
        var draws = new Dictionary<int, int>();
        MutationRoll Counting(IReadOnlyDictionary<int, double> fractions) => attribute =>
        {
            draws[attribute] = draws.GetValueOrDefault(attribute) + 1;
            return fractions[attribute];
        };

        var (mutatorLow, sourceLow) = await StandardAsync(m);
        var atLow = Assert.IsType<ItemMutationAccepted>(await m.Service(Counting(low)).MutateAsync(new(Character, Station, mutatorLow, sourceLow))).Receipt;
        var (mutatorHigh, sourceHigh) = await StandardAsync(m);
        var atHigh = Assert.IsType<ItemMutationAccepted>(await m.Service(Counting(high)).MutateAsync(new(Character, Station, mutatorHigh, sourceHigh))).Receipt;
        var (mutatorAgain, sourceAgain) = await StandardAsync(m);
        var again = Assert.IsType<ItemMutationAccepted>(await m.Service(Counting(low)).MutateAsync(new(Character, Station, mutatorAgain, sourceAgain))).Receipt;

        // the printed minimum of each attribute times the source's base: 0.6 x 180, 0.9 x 500, 0.8 x 150, 0.8 x 50, 0.7 x 500
        AssertValues(new Dictionary<int, double> { [6] = 108, [20] = 450, [30] = 120, [50] = 40, [554] = 350 }, atLow.MutatedValues);
        // the printed maximum: 1.4 x 180, 1.1 x 500, 1.5 x 150, 1.5 x 50, 1.3 x 500
        AssertValues(new Dictionary<int, double> { [6] = 252, [20] = 550, [30] = 225, [50] = 75, [554] = 650 }, atHigh.MutatedValues);
        AssertSameBits(atLow.MutatedValues, again.MutatedValues);
        Assert.Equal(new[] { 6, 20, 30, 50, 554 }, draws.Keys.Order());
        Assert.All(draws.Values, count => Assert.Equal(3, count));
    }

    // ---- refusals (each leaves the world as it was and announces nothing) ----------------------------------------------------------------

    [PgFact]
    public async Task A_module_cannot_be_its_own_mutaplasmid()
    {
        await using var m = await Mutations.CreateAsync();
        var (mutator, _) = await StandardAsync(m);
        await AssertRefusedAsync(m, ItemMutationRefusal.SameItem, new(Character, Station, mutator, mutator));
    }

    [PgFact]
    public async Task A_missing_mutaplasmid_or_source_is_refused()
    {
        await using var m = await Mutations.CreateAsync();
        var (mutator, source) = await StandardAsync(m);
        await AssertRefusedAsync(m, ItemMutationRefusal.MutatorMissing, new(Character, Station, 9_999_999_991, source));
        await AssertRefusedAsync(m, ItemMutationRefusal.SourceMissing, new(Character, Station, mutator, 9_999_999_992));
    }

    [PgFact]
    public async Task Both_items_must_be_the_callers()
    {
        await using var m = await Mutations.CreateAsync();
        var (mutator, source) = await StandardAsync(m);
        var theirModule = await m.AddAsync(Microwarpdrive, Stranger, Station, ItemFlags.Hangar, 1, singleton: true);
        await AssertRefusedAsync(m, ItemMutationRefusal.NotOwner, new(Character, Station, mutator, theirModule));
        var theirMutaplasmid = await m.AddAsync(Mutaplasmid, Stranger, Station, ItemFlags.Hangar);
        await AssertRefusedAsync(m, ItemMutationRefusal.NotOwner, new(Character, Station, theirMutaplasmid, source));
    }

    [PgFact]
    public async Task Both_items_must_be_in_the_location_the_caller_is_in()
    {
        await using var m = await Mutations.CreateAsync();
        var (mutator, source) = await StandardAsync(m);
        var moduleElsewhere = await m.AddAsync(Microwarpdrive, Character, OtherStation, ItemFlags.Hangar, 1, singleton: true);
        await AssertRefusedAsync(m, ItemMutationRefusal.NotInReach, new(Character, Station, mutator, moduleElsewhere));
        var mutaplasmidElsewhere = await m.AddAsync(Mutaplasmid, Character, OtherStation, ItemFlags.Hangar);
        await AssertRefusedAsync(m, ItemMutationRefusal.NotInReach, new(Character, Station, mutaplasmidElsewhere, source));
    }

    [PgFact]
    public async Task A_fitted_module_is_not_an_input()
    {
        await using var m = await Mutations.CreateAsync();
        var (mutator, _) = await StandardAsync(m);
        var fitted = await m.AddAsync(Microwarpdrive, Character, Station, ItemFlags.LowSlot0, 1, singleton: true);
        await AssertRefusedAsync(m, ItemMutationRefusal.NotStowed, new(Character, Station, mutator, fitted));
    }

    [PgFact]
    public async Task A_stack_is_not_an_input()
    {
        await using var m = await Mutations.CreateAsync();
        var (mutator, _) = await StandardAsync(m);
        var stack = await m.AddAsync(Microwarpdrive, Character, Station, ItemFlags.Hangar, 2);
        await AssertRefusedAsync(m, ItemMutationRefusal.NotSingleton, new(Character, Station, mutator, stack));
    }

    [PgFact]
    public async Task A_blueprint_locked_item_is_refused()
    {
        await using var m = await Mutations.CreateAsync();
        var (mutator, source) = await StandardAsync(m);
        await m.SetBlueprintLockedAsync(source);
        await AssertRefusedAsync(m, ItemMutationRefusal.ItemLocked, new(Character, Station, mutator, source));
    }

    [PgFact]
    public async Task Only_a_mutaplasmid_can_mutate()
    {
        await using var m = await Mutations.CreateAsync();
        var notAMutaplasmid = await m.AddAsync(Microwarpdrive, Character, Station, ItemFlags.Hangar, 1, singleton: true);
        var (_, source) = await StandardAsync(m);
        await AssertRefusedAsync(m, ItemMutationRefusal.NotAMutaplasmid, new(Character, Station, notAMutaplasmid, source));
    }

    [PgFact]
    public async Task An_input_the_mutaplasmid_does_not_take_is_refused_and_so_is_an_output()
    {
        await using var m = await Mutations.CreateAsync();
        var (mutator, _) = await StandardAsync(m);
        var notApplicable = await m.AddAsync(SmallArmorRepairerII, Character, Station, ItemFlags.Hangar, 1, singleton: true);
        await AssertRefusedAsync(m, ItemMutationRefusal.InputNotMappable, new(Character, Station, mutator, notApplicable));

        // a mutated item is never mutated again: an output of the data is no input of any mutaplasmid
        var output = await m.AddAsync(Abyssal, Character, Station, ItemFlags.Hangar, 1, singleton: true);
        await AssertRefusedAsync(m, ItemMutationRefusal.InputNotMappable, new(Character, Station, mutator, output));
    }

    [PgFact]
    public async Task An_unpublished_input_is_refused()
    {
        await using var m = await Mutations.CreateAsync();
        var (mutatorType, inputType) = await m.UnpublishedPairAsync();
        var mutator = await m.AddAsync(mutatorType, Character, Station, ItemFlags.Hangar);
        var input = await m.AddAsync(inputType, Character, Station, ItemFlags.Hangar, 1, singleton: true);
        await AssertRefusedAsync(m, ItemMutationRefusal.InputNotMappable, new(Character, Station, mutator, input));
    }

    [PgFact]
    public async Task A_source_without_a_base_value_for_a_mutated_attribute_is_refused_not_completed()
    {
        await using var m = await Mutations.CreateAsync();
        var (mutator, source) = await StandardAsync(m);
        // the static data of the source type without attribute 554 (signatureRadiusBonus), which the mutaplasmid moves
        var withoutSignature = new DogmaStatic(Array.Empty<AttributeDef>(), Array.Empty<EffectDef>(),
            [new TypeDef(Microwarpdrive, 1, 1, new Dictionary<int, double> { [6] = 180, [20] = 500, [30] = 150, [50] = 50 }, Array.Empty<int>())]);
        var items = await m.ItemsAsync();

        var outcome = await m.Service(statics: withoutSignature).MutateAsync(new(Character, Station, mutator, source));

        Assert.Equal(ItemMutationRefusal.AttributeMissingInSource, Assert.IsType<ItemMutationRefused>(outcome).Reason);
        Assert.Equal(items, await m.ItemsAsync());
        Assert.Equal(0, await m.ProvenanceCountAsync());
    }

    // ---- atomicity -------------------------------------------------------------------------------------------------------------------------

    [PgFact]
    public async Task A_failed_provenance_write_rolls_back_the_consumption_and_the_creation()
    {
        await using var m = await Mutations.CreateAsync();
        var (mutator, source) = await StandardAsync(m);
        var items = await m.ItemsAsync();
        await m.DropAsync(m.ProvenanceTable);

        // the item is consumed and created inside the transaction before the record is written; the write fails
        await Assert.ThrowsAsync<PostgresException>(() => m.Service().MutateAsync(new(Character, Station, mutator, source)));

        Assert.Equal(items, await m.ItemsAsync());
        await m.Bus.PumpAsync();
        Assert.Empty(m.Delivered);
    }

    [PgFact]
    public async Task A_failed_announcement_rolls_back_the_provenance_and_both_inputs_remain()
    {
        await using var m = await Mutations.CreateAsync();
        var (mutator, source) = await StandardAsync(m);
        var items = await m.ItemsAsync();
        await m.DropAsync(m.OutboxTable);

        // the record is written, then the outbox row fails: the whole transaction is rolled back
        await Assert.ThrowsAsync<PostgresException>(() => m.Service().MutateAsync(new(Character, Station, mutator, source)));

        Assert.Equal(items, await m.ItemsAsync());
        Assert.Equal(0, await m.ProvenanceCountAsync());
    }

    [PgFact]
    public async Task A_roll_that_cannot_be_drawn_leaves_both_inputs_and_announces_nothing()
    {
        await using var m = await Mutations.CreateAsync();
        var (mutator, source) = await StandardAsync(m);
        var items = await m.ItemsAsync();
        MutationRoll failing = attribute => attribute == 30 ? throw new InvalidOperationException("no roll") : 0.5;

        await Assert.ThrowsAsync<InvalidOperationException>(() => m.Service(failing).MutateAsync(new(Character, Station, mutator, source)));

        Assert.Equal(items, await m.ItemsAsync());
        Assert.Equal(0, await m.ProvenanceCountAsync());
        await m.Bus.PumpAsync();
        Assert.Empty(m.Delivered);
    }

    // ---- concurrency, restart -----------------------------------------------------------------------------------------------------------

    [PgFact]
    public async Task Two_requests_for_one_singleton_source_make_exactly_one_item()
    {
        await using var m = await Mutations.CreateAsync();
        var (mutator, source) = await StandardAsync(m, mutatorQuantity: 2);
        var service = m.Service();
        var request = new ItemMutationRequest(Character, Station, mutator, source);

        var outcomes = await Task.WhenAll(service.MutateAsync(request), service.MutateAsync(request));

        Assert.Single(outcomes.OfType<ItemMutationAccepted>());
        Assert.Equal(ItemMutationRefusal.SourceMissing, Assert.Single(outcomes.OfType<ItemMutationRefused>()).Reason);
        Assert.Equal(1, (await m.Items.GetAsync(mutator))!.Quantity);
        Assert.Single(await m.Items.OwnedByAsync(Character), i => i.TypeId == Abyssal);
        Assert.Equal(1, await m.ProvenanceCountAsync());
    }

    [PgFact]
    public async Task After_a_restart_the_stored_values_are_read_back_and_a_made_item_is_still_no_input()
    {
        await using var m = await Mutations.CreateAsync();
        var (mutator, source) = await StandardAsync(m);
        var made = Assert.IsType<ItemMutationAccepted>(await m.Service().MutateAsync(new(Character, Station, mutator, source))).Receipt;

        // a new store on the same schema (a restarted process) reads the stored values back exactly
        var reloaded = await new ItemMutationStore(m.Source, m.Schema).GetAsync(made.ItemId);
        Assert.NotNull(reloaded);
        AssertSameBits(made.MutatedValues, reloaded.MutatedValues);
        AssertSameBits(made.Rolls, reloaded.RollFractions!);
        AssertValues(new Dictionary<int, double> { [6] = 1.0, [20] = 0.95, [30] = 1.325, [50] = 0.8, [554] = 1.3 }, reloaded.Multipliers, 9);
        Assert.Equal(Abyssal, (await new PgItemStore(m.Source, m.Schema).GetAsync(made.ItemId))!.TypeId);

        // the restarted authority never draws again for a stored item; the made item is an output, so it is refused as an input
        var second = await m.AddAsync(Mutaplasmid, Character, Station, ItemFlags.Hangar);
        await AssertRefusedAsync(m, ItemMutationRefusal.InputNotMappable, new(Character, Station, second, made.ItemId),
            roll: _ => throw new InvalidOperationException("a stored item is never re-rolled"));
    }

    [PgFact]
    public async Task Restore_replaces_only_the_owned_mutated_singleton_and_is_safe_to_retry()
    {
        await using var m = await Mutations.CreateAsync();
        var (mutator, source) = await StandardAsync(m);
        var made = Assert.IsType<ItemMutationAccepted>(await m.Service().MutateAsync(new(Character, Station, mutator, source))).Receipt;
        var before = (await m.Items.GetAsync(made.ItemId))!;
        var target = new ItemMutationMaximumTarget(before.Id, before.LocationId, before.Flag);
        var stranger = await m.Service().RestoreAsync(Stranger, [target]);
        Assert.Equal(0, stranger.Changed);
        Assert.Equal(before, await m.Items.GetAsync(before.Id));

        var results = await Task.WhenAll(m.Service().RestoreAsync(Character, [target]), m.Service().RestoreAsync(Character, [target]));
        var restored = Assert.Single(results, r => r.Changed == 1);
        Assert.Single(results, r => r.Changed == 0);
        var after = Assert.Single(restored.Changes, c => c.After.Quantity == 1).After;
        Assert.NotEqual(before.Id, after.Id);
        Assert.Equal(Microwarpdrive, after.TypeId);
        Assert.Equal(before.OwnerId, after.OwnerId);
        Assert.Equal(before.LocationId, after.LocationId);
        Assert.Equal(before.Flag, after.Flag);
        Assert.Equal(before.Quantity, after.Quantity);
        Assert.Equal(before.Singleton, after.Singleton);
        Assert.Null(await m.Items.GetAsync(before.Id));
        Assert.Null(await m.Store.GetAsync(before.Id));
        Assert.Null(await m.Store.GetAsync(after.Id));
        Assert.Equal(after, await new PgItemStore(m.Source, m.Schema).GetAsync(after.Id));
        Assert.Single(await m.Items.OwnedByAsync(Character), item => item.TypeId == Microwarpdrive);
        Assert.Equal(0, (await m.Service().RestoreAsync(Character, [new(after.Id, after.LocationId, after.Flag)])).Changed);
    }

    [PgFact]
    public async Task Restore_rolls_back_if_the_state_transfer_fails()
    {
        await using var m = await Mutations.CreateAsync();
        var (mutator, source) = await StandardAsync(m);
        var made = Assert.IsType<ItemMutationAccepted>(await m.Service().MutateAsync(new(Character, Station, mutator, source))).Receipt;
        var before = await m.ItemsAsync();
        var item = (await m.Items.GetAsync(made.ItemId))!;
        await Assert.ThrowsAsync<InvalidOperationException>(() => m.Service().RestoreAsync(Character,
            [new(item.Id, item.LocationId, item.Flag)], (_, _, _, _, _, _, _) => throw new InvalidOperationException("copy failed")));
        Assert.Equal(before, await m.ItemsAsync());
        Assert.NotNull(await m.Store.GetAsync(made.ItemId));
        Assert.Equal(1, await m.ProvenanceCountAsync());
    }

    [PgFact]
    public async Task Restore_uses_the_original_type_after_another_mutation_and_transfers_state_once()
    {
        await using var m = await Mutations.CreateAsync();
        var (mutator, source) = await StandardAsync(m);
        var made = Assert.IsType<ItemMutationAccepted>(await m.Service().MutateAsync(new(Character, Station, mutator, source))).Receipt;
        var item = (await m.Items.GetAsync(made.ItemId))!;
        var max = await m.Service().MaximizeAsync(Character, [new(item.Id, item.LocationId, item.Flag)]);
        Assert.Equal(1, max.Changed);
        var current = Assert.Single(max.Changes, change => change.After.Quantity == 1).After;
        Assert.Equal(Microwarpdrive, (await m.Store.GetAsync(current.Id))!.SourceTypeId);
        var stale = await m.Service().RestoreAsync(Character, [new(current.Id, OtherStation, current.Flag)]);
        Assert.Equal(0, stale.Changed);
        var copies = new List<(long Old, long New)>();
        var restored = await m.Service().RestoreAsync(Character, [new(current.Id, current.LocationId, current.Flag)],
            (_, _, _, _, oldId, newId, _) => { copies.Add((oldId, newId)); return Task.CompletedTask; });
        Assert.Equal(1, restored.Changed);
        var result = Assert.Single(restored.Changes, change => change.After.Quantity == 1).After;
        Assert.Equal(Microwarpdrive, result.TypeId);
        Assert.Equal((current.Id, result.Id), Assert.Single(copies));
        Assert.Null(await m.Store.GetAsync(result.Id));
    }

    [PgFact]
    public async Task Restore_batch_rolls_back_first_replacement_if_the_second_state_transfer_fails()
    {
        await using var m = await Mutations.CreateAsync();
        var (mutator1, source1) = await StandardAsync(m);
        var (mutator2, source2) = await StandardAsync(m);
        var first = Assert.IsType<ItemMutationAccepted>(await m.Service().MutateAsync(new(Character, Station, mutator1, source1))).Receipt;
        var second = Assert.IsType<ItemMutationAccepted>(await m.Service().MutateAsync(new(Character, Station, mutator2, source2))).Receipt;
        var before = await m.ItemsAsync();
        var attempted = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => m.Service().RestoreAsync(Character,
            [new(first.ItemId, first.LocationId, first.Flag), new(second.ItemId, second.LocationId, second.Flag)],
            (_, _, _, _, _, _, _) => ++attempted == 2 ? throw new InvalidOperationException("second copy failed") : Task.CompletedTask));
        Assert.Equal(2, attempted);
        Assert.Equal(before, await m.ItemsAsync());
        Assert.Equal(2, await m.ProvenanceCountAsync());
    }

    [PgFact]
    public async Task Restore_leaves_locked_mutated_items_and_their_history_intact()
    {
        await using var m = await Mutations.CreateAsync();
        var (mutator, source) = await StandardAsync(m);
        var made = Assert.IsType<ItemMutationAccepted>(await m.Service().MutateAsync(new(Character, Station, mutator, source))).Receipt;
        await m.SetBlueprintLockedAsync(made.ItemId);
        var before = await m.ItemsAsync();
        var result = await m.Service().RestoreAsync(Character, [new(made.ItemId, made.LocationId, made.Flag)]);
        Assert.Equal(0, result.Changed);
        Assert.Equal(1, result.Skipped);
        Assert.Equal(before, await m.ItemsAsync());
        Assert.NotNull(await m.Store.GetAsync(made.ItemId));
        Assert.True((await m.Items.GetAsync(made.ItemId))!.BlueprintLocked);
    }
}
