using System.Collections.Concurrent;
using System.Text.Json;
using Eve.Data;
using Npgsql;

namespace Eve.Host.MercenaryDens;

/// <summary>Something a pilot deployed that the store keeps by its item.</summary>
public interface IDeployedOrbital
{
    long ItemId { get; }
    int SolarSystemId { get; }
}

/// <summary>
/// The skyhooks or the mercenary dens: all of them in memory, each written through to its row of the sovereignty schema. A change runs alone (<see cref="ChangeAsync"/>), and what is
/// in memory changes only when the row is committed.
/// </summary>
public sealed class OrbitalStore<T>(NpgsqlDataSource source, string schema, string table) where T : class, IDeployedOrbital
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly ConcurrentDictionary<long, T> _all = new();
    private readonly SemaphoreSlim _gate = new(1, 1);

    public IReadOnlyCollection<T> All => [.. _all.Values];

    public T? Get(long itemId) => _all.GetValueOrDefault(itemId);

    internal async Task<T?> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, long itemId,
        CancellationToken token)
    {
        var rowLock = transaction is null ? "" : " FOR SHARE";
        await using var command = Sql.Command(connection, transaction,
            Sql.In(schema, $"SELECT data::text FROM {{schema}}.{table} WHERE item_id = $1{rowLock}"), itemId);
        return await command.ExecuteScalarAsync(token) is string json ? JsonSerializer.Deserialize<T>(json, Json) : null;
    }

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var command = Sql.Command(connection, null, Sql.In(schema, $"SELECT data FROM {{schema}}.{table}"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var row = JsonSerializer.Deserialize<T>(reader.GetString(0), Json) ?? throw new InvalidOperationException($"an empty row in {table}");
            _all[row.ItemId] = row;
        }
    }

    public async Task AddAsync(T row, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await source.OpenConnectionAsync(cancellationToken);
            await InsertAsync(connection, null, row, cancellationToken);
            _all[row.ItemId] = row;
        }
        finally
        {
            _gate.Release();
        }
    }

    internal Task InsertAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, T row, CancellationToken cancellationToken) =>
        Sql.ExecuteAsync(connection, transaction, Sql.In(schema, $"INSERT INTO {{schema}}.{table} (item_id, solar_system_id, data) VALUES ($1, $2, $3::jsonb)"),
            cancellationToken, row.ItemId, row.SolarSystemId, JsonSerializer.Serialize(row, Json));

    internal void RememberCommitted(T row) => _all[row.ItemId] = row;

    /// <summary>
    /// Changes a row, with what else belongs to the change in the same transaction (<paramref name="with"/>; false there undoes it). Answers the row before and after, or null when there
    /// is no such row or nothing was changed.
    /// </summary>
    public async Task<(T Before, T After)?> ChangeAsync(
        long itemId, Func<T, T> change, Func<NpgsqlConnection, NpgsqlTransaction, T, Task<bool>>? with = null, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (Get(itemId) is not { } before || change(before) is not { } after || (ReferenceEquals(after, before) && with is null))
                return null;
            await using var connection = await source.OpenConnectionAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await Sql.ExecuteAsync(connection, transaction, Sql.In(schema, $"UPDATE {{schema}}.{table} SET data = $2::jsonb WHERE item_id = $1"),
                cancellationToken, itemId, JsonSerializer.Serialize(after, Json));
            if (with is not null && !await with(connection, transaction, after))
                return null;
            await transaction.CommitAsync(cancellationToken);
            _all[itemId] = after;
            return (before, after);
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task<T?> ChangeLockedAsync(long itemId, Func<NpgsqlConnection, NpgsqlTransaction, T, Task<T?>> change,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await source.OpenConnectionAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await using var read = Sql.Command(connection, transaction,
                Sql.In(schema, $"SELECT data::text FROM {{schema}}.{table} WHERE item_id = $1 FOR UPDATE"), itemId);
            if (await read.ExecuteScalarAsync(cancellationToken) is not string json)
                return null;

            var current = JsonSerializer.Deserialize<T>(json, Json)
                ?? throw new InvalidOperationException($"An empty row in {table}.");
            var updated = await change(connection, transaction, current);
            if (updated is null)
                return null;

            await Sql.ExecuteAsync(connection, transaction, Sql.In(schema, $"UPDATE {{schema}}.{table} SET data = $2::jsonb WHERE item_id = $1"),
                cancellationToken, itemId, JsonSerializer.Serialize(updated, Json));
            await transaction.CommitAsync(CancellationToken.None);
            _all[itemId] = updated;
            return updated;
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task<bool> ChangeBatchAsync(IReadOnlyList<long> itemIds,
        Func<NpgsqlConnection, NpgsqlTransaction, IReadOnlyDictionary<long, T>, Task<IReadOnlyList<T>?>> change,
        CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            await using var connection = await source.OpenConnectionAsync(token);
            await using var transaction = await connection.BeginTransactionAsync(token);
            var locked = new Dictionary<long, T>();
            await using (var command = Sql.Command(connection, transaction,
                Sql.In(schema, $"SELECT item_id, data::text FROM {{schema}}.{table} WHERE item_id = ANY($1) ORDER BY item_id FOR UPDATE"),
                itemIds.ToArray()))
            await using (var reader = await command.ExecuteReaderAsync(token))
                while (await reader.ReadAsync(token))
                    locked.Add(reader.GetInt64(0), JsonSerializer.Deserialize<T>(reader.GetString(1), Json)
                        ?? throw new InvalidOperationException($"An empty row in {table}."));
            if (await change(connection, transaction, locked) is not { } updates)
                return false;
            foreach (var row in updates)
                await Sql.ExecuteAsync(connection, transaction, Sql.In(schema, $"UPDATE {{schema}}.{table} SET data = $2::jsonb WHERE item_id = $1"),
                    token, row.ItemId, JsonSerializer.Serialize(row, Json));
            await transaction.CommitAsync(CancellationToken.None);
            foreach (var row in updates)
                _all[row.ItemId] = row;
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> RemoveAsync(long itemId, CancellationToken cancellationToken = default,
        Func<NpgsqlConnection, NpgsqlTransaction, Task>? beforeCommit = null)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (Get(itemId) is null)
                return false;
            await using var connection = await source.OpenConnectionAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            var deleted = await Sql.ExecuteAsync(connection, transaction, Sql.In(schema, $"DELETE FROM {{schema}}.{table} WHERE item_id = $1"), cancellationToken, itemId);
            // A lost commit result can leave the in-memory record behind after the database deleted it.
            if (deleted > 0 && beforeCommit is not null)
                await beforeCommit(connection, transaction);
            await transaction.CommitAsync(cancellationToken);
            return _all.TryRemove(itemId, out _);
        }
        finally
        {
            _gate.Release();
        }
    }
}
