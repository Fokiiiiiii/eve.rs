using System.Text.Json;
using Eve.Data;
using Npgsql;

namespace Eve.Inventory.Mutation;

/// <summary>
/// What a mutated item was made of: the mutaplasmid and the input consumed to make it, the rolled multiplier of each mutated
/// attribute, the source base value it was applied to, the value it gave, and (when recorded) the original uniform draw fraction.
/// The item is the result of the mutation.
/// </summary>
public sealed record ItemMutationRecord(
    long ItemId,
    int MutatorTypeId,
    long MutatorItemId,
    int SourceTypeId,
    long SourceItemId,
    long CharacterId,
    long CreatedAtMs,
    IReadOnlyDictionary<int, double> Multipliers,
    IReadOnlyDictionary<int, double> BaseValues,
    IReadOnlyDictionary<int, double> MutatedValues,
    IReadOnlyDictionary<int, double>? RollFractions = null);

/// <summary>
/// The provenance of mutated items, in <c>inventory.item_mutations</c> (migrations <c>0005_item_mutation</c> and
/// <c>0006_mutation_roll_fractions</c>, applied with the
/// item store's migrations because the table references <c>items</c>). One row per mutated item. A row is written in the caller's
/// transaction, together with the item it describes, and it is read back as stored: it is never recomputed from the static data
/// and never re-rolled.
/// </summary>
public sealed class ItemMutationStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly NpgsqlDataSource _source;
    private readonly string _schema;

    public ItemMutationStore(NpgsqlDataSource source, string schema = PgItemStore.DefaultSchema)
    {
        _source = source;
        _schema = Sql.CheckSchema(schema);
    }

    private string Q(string text) => Sql.In(_schema, text);

    /// <summary>Records the provenance of a mutated item, inside the caller's transaction.</summary>
    public async Task InsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ItemMutationRecord record, CancellationToken cancellationToken = default)
    {
        if (record.ItemId <= 0 || record.CharacterId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(record), "a mutated item and its character are positive ids");
        }
        if (record.Multipliers.Count == 0 || record.Multipliers.Count != record.BaseValues.Count
            || record.Multipliers.Count != record.MutatedValues.Count
            || record.RollFractions is null || record.RollFractions.Count != record.Multipliers.Count)
        {
            throw new ArgumentException("a mutation records one multiplier, fraction, base value and result for each mutated attribute", nameof(record));
        }
        await Sql.ExecuteAsync(connection, transaction, Q("""
            INSERT INTO {schema}.item_mutations (item_id, mutator_type_id, mutator_item_id, source_type_id, source_item_id, character_id, created_at_ms,
                                                 rolls, base_values, mutated_values, roll_fractions)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8::text::jsonb, $9::text::jsonb, $10::text::jsonb, $11::text::jsonb)
            """), cancellationToken,
            record.ItemId, record.MutatorTypeId, record.MutatorItemId, record.SourceTypeId, record.SourceItemId, record.CharacterId, record.CreatedAtMs,
            Serialize(record.Multipliers), Serialize(record.BaseValues), Serialize(record.MutatedValues), Serialize(record.RollFractions!));
    }

    /// <summary>Inserts or refreshes a mutated item's provenance in the caller's transaction.</summary>
    public async Task UpsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ItemMutationRecord record, CancellationToken cancellationToken = default)
    {
        Validate(record);
        await Sql.ExecuteAsync(connection, transaction, Q("""
            INSERT INTO {schema}.item_mutations (item_id, mutator_type_id, mutator_item_id, source_type_id, source_item_id, character_id, created_at_ms,
                                                 rolls, base_values, mutated_values, roll_fractions)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8::text::jsonb, $9::text::jsonb, $10::text::jsonb, $11::text::jsonb)
            ON CONFLICT (item_id) DO UPDATE SET
                mutator_type_id = EXCLUDED.mutator_type_id, mutator_item_id = EXCLUDED.mutator_item_id,
                source_type_id = EXCLUDED.source_type_id, source_item_id = EXCLUDED.source_item_id,
                character_id = EXCLUDED.character_id, created_at_ms = EXCLUDED.created_at_ms,
                rolls = EXCLUDED.rolls, base_values = EXCLUDED.base_values,
                mutated_values = EXCLUDED.mutated_values, roll_fractions = EXCLUDED.roll_fractions
            """), cancellationToken,
            record.ItemId, record.MutatorTypeId, record.MutatorItemId, record.SourceTypeId, record.SourceItemId, record.CharacterId, record.CreatedAtMs,
            Serialize(record.Multipliers), Serialize(record.BaseValues), Serialize(record.MutatedValues), Serialize(record.RollFractions!));
    }

    public Task CopyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        IReadOnlyDictionary<long, long> copies, CancellationToken cancellationToken) =>
        Sql.ExecuteAsync(connection, transaction, Q("""
            INSERT INTO {schema}.item_mutations (item_id, mutator_type_id, mutator_item_id, source_type_id,
                source_item_id, character_id, created_at_ms, rolls, base_values, mutated_values, roll_fractions)
            SELECT c.new_id, m.mutator_type_id, m.mutator_item_id, m.source_type_id, m.source_item_id,
                m.character_id, m.created_at_ms, m.rolls, m.base_values, m.mutated_values, m.roll_fractions
            FROM {schema}.item_mutations m JOIN unnest($1::bigint[], $2::bigint[]) c(old_id, new_id) ON m.item_id=c.old_id
            """), cancellationToken, copies.Keys.ToArray(), copies.Values.ToArray());

    /// <summary>The provenance of an item, or <c>null</c> when the item is not a mutated one.</summary>
    public async Task<ItemMutationRecord?> GetAsync(long itemId, CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand(Q("""
            SELECT item_id, mutator_type_id, mutator_item_id, source_type_id, source_item_id, character_id, created_at_ms,
                   rolls::text, base_values::text, mutated_values::text, roll_fractions::text
            FROM {schema}.item_mutations WHERE item_id = $1
            """));
        command.Parameters.Add(new NpgsqlParameter { Value = itemId });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    public async Task<ItemMutationRecord?> GetAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long itemId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(Q("""
            SELECT item_id, mutator_type_id, mutator_item_id, source_type_id, source_item_id, character_id, created_at_ms,
                   rolls::text, base_values::text, mutated_values::text, roll_fractions::text
            FROM {schema}.item_mutations WHERE item_id = $1
            """), connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = itemId });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    /// <summary>The provenance of each of the items that is a mutated one, keyed by item id (an item that is not mutated is absent).</summary>
    public async Task<IReadOnlyDictionary<long, ItemMutationRecord>> GetManyAsync(IReadOnlyCollection<long> itemIds, CancellationToken cancellationToken = default)
    {
        if (itemIds.Count == 0)
        {
            return new Dictionary<long, ItemMutationRecord>();
        }
        await using var command = _source.CreateCommand(Q("""
            SELECT item_id, mutator_type_id, mutator_item_id, source_type_id, source_item_id, character_id, created_at_ms,
                   rolls::text, base_values::text, mutated_values::text, roll_fractions::text
            FROM {schema}.item_mutations WHERE item_id = ANY($1)
            """));
        command.Parameters.Add(new NpgsqlParameter { Value = itemIds.Distinct().ToArray() });
        var found = new Dictionary<long, ItemMutationRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var record = Read(reader);
            found[record.ItemId] = record;
        }
        return found;
    }

    private static ItemMutationRecord Read(NpgsqlDataReader reader) => new(
        reader.GetInt64(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt32(3), reader.GetInt64(4), reader.GetInt64(5), reader.GetInt64(6),
        Deserialize(reader.GetString(7)), Deserialize(reader.GetString(8)), Deserialize(reader.GetString(9)),
        reader.IsDBNull(10) ? null : Deserialize(reader.GetString(10)));


    private static void Validate(ItemMutationRecord record)
    {
        if (record.ItemId <= 0 || record.CharacterId <= 0)
            throw new ArgumentOutOfRangeException(nameof(record), "a mutated item and its character are positive ids");
        if (record.Multipliers.Count == 0 || record.Multipliers.Count != record.BaseValues.Count
            || record.Multipliers.Count != record.MutatedValues.Count
            || record.RollFractions is null || record.RollFractions.Count != record.Multipliers.Count)
            throw new ArgumentException("a mutation records one multiplier, fraction, base value and result for each mutated attribute", nameof(record));
    }

    private static string Serialize(IReadOnlyDictionary<int, double> values) => JsonSerializer.Serialize(values, Json);

    private static IReadOnlyDictionary<int, double> Deserialize(string json) =>
        JsonSerializer.Deserialize<Dictionary<int, double>>(json, Json)
        ?? throw new InvalidDataException("a stored mutation value is not an object");
}
