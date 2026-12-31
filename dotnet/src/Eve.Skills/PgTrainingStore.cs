using Eve.Data;
using Npgsql;

namespace Eve.Skills;

/// <summary>The queue, its running state and the history of skill training in PostgreSQL, in the skills module's schema.</summary>
public sealed class PgTrainingStore
{
    /// <summary>How many lines of history a character keeps.</summary>
    public const int HistoryLimit = 100;

    private readonly NpgsqlDataSource _source;
    private readonly string _schema;

    public PgTrainingStore(NpgsqlDataSource source, string schema = PgSkillStore.DefaultSchema)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(schema, "^[a-z_][a-z0-9_]{0,62}$"))
        {
            throw new ArgumentException($"not a usable schema name: {schema}", nameof(schema));
        }
        _source = source;
        _schema = schema;
    }

    /// <summary>The character's queue (empty when it has none).</summary>
    public async Task<QueueState> LoadAsync(long characterId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        return await LoadAsync(connection, null, characterId, cancellationToken);
    }

    public async Task<QueueState> LoadAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, long characterId, CancellationToken cancellationToken = default)
    {
        var entries = new List<QueueEntry>();
        await using var command = new NpgsqlCommand($"""
            SELECT q.type_id, q.to_level, COALESCE(s.active, false), s.active_start
            FROM (VALUES ($1::bigint)) AS requested(character_id)
            LEFT JOIN {_schema}.training_state s ON s.character_id = requested.character_id
            LEFT JOIN {_schema}.skill_queue q ON q.character_id = requested.character_id
            ORDER BY q.position
            """, connection, transaction)
        {
            Parameters = { new() { Value = characterId } },
        };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return new QueueState(entries, false, null);
        }

        var active = reader.GetBoolean(2);
        long? activeStart = reader.IsDBNull(3) ? null : reader.GetInt64(3);
        do
        {
            if (!reader.IsDBNull(0))
                entries.Add(new QueueEntry(reader.GetInt32(0), reader.GetInt16(1)));
        } while (await reader.ReadAsync(cancellationToken));

        return new QueueState(entries, active, activeStart);
    }

    /// <summary>Keeps <paramref name="state"/> as the character's queue, inside the caller's transaction.</summary>
    public async Task SaveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long characterId, QueueState state, CancellationToken cancellationToken = default)
    {
        await using (var clear = new NpgsqlCommand($"DELETE FROM {_schema}.skill_queue WHERE character_id = $1", connection, transaction) { Parameters = { new() { Value = characterId } } })
        {
            await clear.ExecuteNonQueryAsync(cancellationToken);
        }
        if (state.Entries.Count > 0)
        {
            await using var insert = new NpgsqlCommand(
                $"INSERT INTO {_schema}.skill_queue (character_id, position, type_id, to_level) " +
                "SELECT $1, (ordinal - 1)::integer, type_id, to_level FROM unnest($2, $3) WITH ORDINALITY AS q(type_id, to_level, ordinal)",
                connection, transaction)
            {
                Parameters =
                {
                    new() { Value = characterId },
                    new() { Value = state.Entries.Select(entry => entry.TypeId).ToArray() },
                    new() { Value = state.Entries.Select(entry => (short)entry.ToLevel).ToArray() },
                },
            };
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        await SaveStateAsync(connection, transaction, characterId, state, cancellationToken);
    }

    public async Task RemoveHeadAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long characterId,
        int count, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"DELETE FROM {_schema}.skill_queue WHERE character_id = $1 AND position IN " +
            $"(SELECT position FROM {_schema}.skill_queue WHERE character_id = $1 ORDER BY position LIMIT $2)",
            connection, transaction)
        {
            Parameters = { new() { Value = characterId }, new() { Value = count } },
        };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task SaveStateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long characterId,
        QueueState state, CancellationToken cancellationToken)
    {
        await using var upsert = new NpgsqlCommand(
            $"INSERT INTO {_schema}.training_state (character_id, active, active_start) VALUES ($1, $2, $3) " +
            "ON CONFLICT (character_id) DO UPDATE SET active = EXCLUDED.active, active_start = EXCLUDED.active_start", connection, transaction)
        {
            Parameters = { new() { Value = characterId }, new() { Value = state.Active }, new() { Value = state.ActiveStart is { } start ? start : DBNull.Value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Bigint } },
        };
        await upsert.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Adds lines to the character's history, dropping the oldest beyond <see cref="HistoryLimit"/>.</summary>
    public async Task AppendHistoryAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long characterId, IEnumerable<HistoryEntry> entries, CancellationToken cancellationToken = default)
    {
        var rows = entries as IReadOnlyList<HistoryEntry> ?? entries.ToArray();
        if (rows.Count == 0) return;
        await using var insert = new NpgsqlCommand($"""
            INSERT INTO {_schema}.skill_history (character_id, log_date, event_type, type_id, relative_points, absolute_points, level)
            SELECT $1, log_date, event_type, type_id, relative_points, absolute_points, level
            FROM unnest($2::bigint[], $3::integer[], $4::integer[], $5::bigint[], $6::bigint[], $7::smallint[])
                WITH ORDINALITY AS rows(log_date, event_type, type_id, relative_points, absolute_points, level, position)
            ORDER BY position
            """, connection, transaction)
        {
            Parameters =
            {
                new() { Value = characterId },
                new() { Value = rows.Select(entry => entry.LogDate).ToArray() },
                new() { Value = rows.Select(entry => entry.EventType).ToArray() },
                new() { Value = rows.Select(entry => entry.TypeId).ToArray() },
                new() { Value = rows.Select(entry => Math.Max(0, entry.RelativePoints)).ToArray() },
                new() { Value = rows.Select(entry => Math.Max(0, entry.Points)).ToArray() },
                new() { Value = rows.Select(entry => (short)Math.Max(0, entry.Level)).ToArray() },
            },
        };
        await insert.ExecuteNonQueryAsync(cancellationToken);

        await using var trim = new NpgsqlCommand(
            $"DELETE FROM {_schema}.skill_history WHERE character_id = $1 AND id NOT IN (SELECT id FROM {_schema}.skill_history WHERE character_id = $1 ORDER BY id DESC LIMIT {HistoryLimit})", connection, transaction)
        {
            Parameters = { new() { Value = characterId } },
        };
        await trim.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>The character's history, newest first.</summary>
    public Task<IReadOnlyList<HistoryEntry>> HistoryAsync(long characterId, CancellationToken cancellationToken = default) =>
        HistoryAsync(characterId, HistoryLimit, cancellationToken);

    public async Task<IReadOnlyList<HistoryEntry>> HistoryAsync(long characterId, int maxResults, CancellationToken cancellationToken = default)
    {
        var limit = Math.Clamp(maxResults, 0, HistoryLimit);
        await using var command = _source.CreateCommand($"SELECT log_date, event_type, type_id, absolute_points, level, relative_points FROM {_schema}.skill_history WHERE character_id = $1 ORDER BY id DESC LIMIT $2");
        command.Parameters.Add(new NpgsqlParameter { Value = characterId });
        command.Parameters.Add(new NpgsqlParameter { Value = limit });
        var list = new List<HistoryEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(new HistoryEntry(reader.GetInt64(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt64(3), reader.GetInt16(4), reader.GetInt64(5)));
        }
        return list;
    }

    /// <summary>Counts completions at the latest completion time in the retained history.</summary>
    public async Task<int> LatestCompletionCountAsync(long characterId, CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand($"""
            SELECT count(*)::integer
            FROM (
                SELECT log_date, event_type FROM {_schema}.skill_history
                WHERE character_id = $1 ORDER BY id DESC LIMIT {HistoryLimit}
            ) AS history
            WHERE event_type IN ($2, $3)
            GROUP BY log_date
            ORDER BY log_date DESC LIMIT 1
            """);
        command.Parameters.Add(new NpgsqlParameter { Value = characterId });
        command.Parameters.Add(new NpgsqlParameter { Value = SkillEvents.TrainingComplete });
        command.Parameters.Add(new NpgsqlParameter { Value = SkillEvents.QueueTrainingCompleted });
        return await command.ExecuteScalarAsync(cancellationToken) is int count ? count : 0;
    }

    internal async Task<HashSet<QueueEntry>> CompletedSinceAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long characterId, long since, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT type_id, level FROM {_schema}.skill_history WHERE character_id = $1 AND log_date >= $2 AND event_type IN ($3, $4)",
            connection, transaction)
        {
            Parameters =
            {
                new() { Value = characterId }, new() { Value = since },
                new() { Value = SkillEvents.TrainingComplete }, new() { Value = SkillEvents.QueueTrainingCompleted },
            },
        };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var completed = new HashSet<QueueEntry>();
        while (await reader.ReadAsync(cancellationToken))
            completed.Add(new QueueEntry(reader.GetInt32(0), reader.GetInt16(1)));
        return completed;
    }

    /// <summary>How many of these characters have a queue that runs.</summary>
    public async Task<int> RunningCountAsync(IEnumerable<long> characterIds, CancellationToken cancellationToken = default)
        => (await RunningCharactersAsync(null, null, characterIds, cancellationToken)).Count;

    public async Task<IReadOnlyList<long>> RunningCharactersAsync(NpgsqlConnection? connection, NpgsqlTransaction? transaction,
        IEnumerable<long> characterIds, CancellationToken cancellationToken)
    {
        var ids = characterIds.ToArray();
        if (ids.Length == 0)
        {
            return [];
        }
        var sql = $"SELECT s.character_id FROM {_schema}.training_state s WHERE s.character_id = ANY($1) AND s.active " +
            $"AND EXISTS (SELECT 1 FROM {_schema}.skill_queue q WHERE q.character_id = s.character_id) ORDER BY s.character_id";
        await using var command = connection is null ? _source.CreateCommand(sql) : new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = ids });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var running = new List<long>();
        while (await reader.ReadAsync(cancellationToken))
            running.Add(reader.GetInt64(0));
        return running;
    }
}
