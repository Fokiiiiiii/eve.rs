using System.Text.Json;
using Eve.Data;
using Eve.Modding;
using Npgsql;

namespace Eve.Host.Modding;

/// <summary>The values of one mod in the table of all mods, and the mod's own schema.</summary>
internal sealed class ModStorage(NpgsqlDataSource source, string sharedSchema, string modId) : IModStorage
{
    internal const string DefaultSchema = "mods";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static Task<IReadOnlyList<string>> MigrateSharedAsync(NpgsqlDataSource source, string schema) =>
        Migrations.ApplyAsync(source, schema, Migrations.Embedded(typeof(ModStorage).Assembly, "ModMigrations"));

    public string Schema { get; } = Sql.CheckSchema("mod_" + modId);
    public NpgsqlDataSource Source => source;

    public Task<IReadOnlyList<string>> MigrateAsync(IEnumerable<Migration> migrations, CancellationToken cancellationToken) =>
        Migrations.ApplyAsync(source, Schema, migrations, cancellationToken);

    private string Q(string text) => Sql.In(sharedSchema, text);

    public async Task<T?> GetAsync<T>(string key, CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        return await ReadAsync<T>(connection, null, key, cancellationToken);
    }

    private async Task<T?> ReadAsync<T>(NpgsqlConnection connection, NpgsqlTransaction? transaction, string key, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var value = await Sql.ScalarAsync(connection, transaction,
            Q("SELECT value::text FROM {schema}.mod_values WHERE mod_id = $1 AND key = $2"), cancellationToken, modId, key);
        return value is string json ? JsonSerializer.Deserialize<T>(json, Json) : default;
    }

    public Task SetAsync<T>(string key, T value, CancellationToken cancellationToken) => UpdateAsync<T>(key, _ => value, cancellationToken);

    public async Task<T> UpdateAsync<T>(string key, Func<T?, T> change, CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var value = await UpdateAsync(connection, transaction, key, change, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return value;
    }

    public Task<T> UpdateAsync<T>(ModWork work, string key, Func<T?, T> change, CancellationToken cancellationToken) =>
        UpdateAsync(work.Connection, work.Transaction, key, change, cancellationToken);

    private async Task<T> UpdateAsync<T>(NpgsqlConnection connection, NpgsqlTransaction transaction, string key, Func<T?, T> change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        // a lock on the name, not the row: two first writers must also wait for each other
        await Sql.ExecuteAsync(connection, transaction, "SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", cancellationToken, $"eve.mods.{sharedSchema}:{modId}:{key}");
        var value = change(await ReadAsync<T>(connection, transaction, key, cancellationToken));
        await Sql.ExecuteAsync(connection, transaction, Q("""
            INSERT INTO {schema}.mod_values (mod_id, key, value) VALUES ($1, $2, $3::text::jsonb)
            ON CONFLICT (mod_id, key) DO UPDATE SET value = EXCLUDED.value, updated_at = now()
            """), cancellationToken, modId, key, JsonSerializer.Serialize(value, Json));
        return value;
    }

    public async Task<bool> DeleteAsync(string key, CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        return await Sql.ExecuteAsync(connection, null, Q("DELETE FROM {schema}.mod_values WHERE mod_id = $1 AND key = $2"), cancellationToken, modId, key) > 0;
    }

    public async Task<IReadOnlyList<KeyValuePair<string, T>>> ListAsync<T>(string prefix, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var command = Sql.Command(connection, null, Q("""
            SELECT key, value::text FROM {schema}.mod_values
            WHERE mod_id = $1 AND starts_with(key, $2) ORDER BY key COLLATE "C" LIMIT $3
            """), modId, prefix, limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var values = new List<KeyValuePair<string, T>>();
        while (await reader.ReadAsync(cancellationToken))
            values.Add(new(reader.GetString(0), JsonSerializer.Deserialize<T>(reader.GetString(1), Json)!));
        return values;
    }
}
