using Npgsql;

namespace Eve.Characters;

/// <summary>What a character's achievement tracker holds: the completed achievements (id and filetime) and the client event counts.</summary>
public sealed record AchievementTrackerRecord(IReadOnlyList<(int AchievementId, long CompletedFileTime)> Completed, IReadOnlyList<(string Name, long Count)> EventCounts);

/// <summary>
/// The achievement tracker of each character (tables <c>achievement_trackers</c>, <c>achievement_completions</c> and <c>achievement_event_counts</c>,
/// in the characters schema). The client sends both maps whole, so a write replaces them.
/// </summary>
public sealed class AchievementTrackerStore(NpgsqlDataSource source, string schema)
{
    /// <summary>The character's record, or null when it has none yet.</summary>
    public async Task<AchievementTrackerRecord?> ReadAsync(long characterId, CancellationToken cancellationToken = default)
    {
        await using var command = source.CreateCommand($"""
            SELECT 0 AS part, NULL::integer AS achievement_id, NULL::bigint AS completed_filetime,
                NULL::text AS event_name, NULL::bigint AS event_count
            FROM {schema}.achievement_trackers WHERE character_id = $1
            UNION ALL
            SELECT 1, achievement_id, completed_filetime, NULL::text, NULL::bigint
            FROM {schema}.achievement_completions WHERE character_id = $1
            UNION ALL
            SELECT 2, NULL::integer, NULL::bigint, event_name, event_count
            FROM {schema}.achievement_event_counts WHERE character_id = $1
            ORDER BY part, achievement_id, event_name
            """);
        command.Parameters.Add(new NpgsqlParameter { Value = characterId });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;

        var completed = new List<(int, long)>();
        var events = new List<(string, long)>();
        while (await reader.ReadAsync(cancellationToken))
        {
            if (reader.GetInt32(0) == 1)
                completed.Add((reader.GetInt32(1), reader.GetInt64(2)));
            else
                events.Add((reader.GetString(3), reader.GetInt64(4)));
        }
        return new AchievementTrackerRecord(completed, events);
    }

    /// <summary>Reads the server-recorded warp flag used by the legacy client.</summary>
    public async Task<bool> HasEverWarpedAsync(long characterId, CancellationToken cancellationToken = default)
    {
        await using var command = source.CreateCommand($"SELECT has_ever_warped FROM {schema}.achievement_trackers WHERE character_id = $1");
        command.Parameters.Add(new NpgsqlParameter { Value = characterId });
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    /// <summary>The first accepted warp with a recorded time, independent of the client-reported maps.</summary>
    public async Task<long?> FirstWarpAtAsync(long characterId, CancellationToken cancellationToken = default)
    {
        await using var command = source.CreateCommand($"SELECT first_warp_ms FROM {schema}.achievement_trackers WHERE character_id = $1");
        command.Parameters.Add(new NpgsqlParameter { Value = characterId });
        return await command.ExecuteScalarAsync(cancellationToken) is long time ? time : null;
    }

    /// <summary>Records the first accepted warp without replacing the client-owned achievement maps.</summary>
    public async Task<bool> RecordWarpAsync(long characterId, long nowMs, CancellationToken cancellationToken = default)
    {
        await using var command = source.CreateCommand($"""
            INSERT INTO {schema}.achievement_trackers (character_id, updated_ms, has_ever_warped, first_warp_ms)
                VALUES ($1, $2, true, $2)
            ON CONFLICT (character_id) DO UPDATE
                SET has_ever_warped = true, first_warp_ms = EXCLUDED.first_warp_ms
                WHERE achievement_trackers.first_warp_ms IS NULL
            """);
        command.Parameters.Add(new NpgsqlParameter { Value = characterId });
        command.Parameters.Add(new NpgsqlParameter { Value = nowMs });
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    // achievementState.js:940-980 keeps claimed rewards on scoped resets. ResetAll restores the
    // whole character state, including the legacy tracker and titles (defaultCharacterState:72-89).
    public async Task ResetAsync(long characterId, int[] completionIds, bool resetWarp, bool resetAll,
        long nowMs, CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var character = new NpgsqlCommand(
            $"SELECT id FROM {schema}.characters WHERE id = $1 AND deleted_at IS NULL FOR UPDATE", connection, transaction))
        {
            character.Parameters.AddWithValue(characterId);
            if (await character.ExecuteScalarAsync(cancellationToken) is null)
                throw new InvalidOperationException("Missing achievement owner.");
        }

        await using (var update = new NpgsqlCommand($"""
            INSERT INTO {schema}.achievement_trackers AS tracker (character_id, updated_ms) VALUES ($1, $2)
            ON CONFLICT (character_id) DO UPDATE SET updated_ms = EXCLUDED.updated_ms,
                first_warp_ms = CASE WHEN $3 THEN NULL ELSE tracker.first_warp_ms END,
                has_ever_warped = tracker.has_ever_warped AND NOT $4
            """, connection, transaction))
        {
            update.Parameters.AddWithValue(characterId);
            update.Parameters.AddWithValue(nowMs);
            update.Parameters.AddWithValue(resetAll || resetWarp);
            update.Parameters.AddWithValue(resetAll);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var delete = new NpgsqlCommand($"""
            DELETE FROM {schema}.achievement_completions
            WHERE character_id = $1 AND ($2 OR achievement_id = ANY($3))
            """, connection, transaction))
        {
            delete.Parameters.AddWithValue(characterId);
            delete.Parameters.AddWithValue(resetAll);
            delete.Parameters.AddWithValue(completionIds);
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }
        if (resetAll)
        {
            foreach (var table in new[] { "achievement_event_counts", "achievement_title_claims", "character_titles" })
            {
                await using var clear = new NpgsqlCommand($"DELETE FROM {schema}.{table} WHERE character_id = $1", connection, transaction);
                clear.Parameters.AddWithValue(characterId);
                await clear.ExecuteNonQueryAsync(cancellationToken);
            }
        }
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>Replaces the character's client-reported maps in one transaction.</summary>
    public async Task WriteAsync(long characterId, IReadOnlyList<(int AchievementId, long CompletedFileTime)> completed,
        IReadOnlyList<(string Name, long Count)> eventCounts, long nowMs, CancellationToken cancellationToken = default)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var upsert = new NpgsqlCommand($"""
            INSERT INTO {schema}.achievement_trackers (character_id, updated_ms) VALUES ($1, $2)
            ON CONFLICT (character_id) DO UPDATE SET updated_ms = EXCLUDED.updated_ms
            """, connection, transaction))
        {
            upsert.Parameters.Add(new NpgsqlParameter { Value = characterId });
            upsert.Parameters.Add(new NpgsqlParameter { Value = nowMs });
            await upsert.ExecuteNonQueryAsync(cancellationToken);
        }
        foreach (var table in new[] { "achievement_completions", "achievement_event_counts" })
        {
            await using var delete = new NpgsqlCommand($"DELETE FROM {schema}.{table} WHERE character_id = $1", connection, transaction);
            delete.Parameters.Add(new NpgsqlParameter { Value = characterId });
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var insert = new NpgsqlCommand($"INSERT INTO {schema}.achievement_completions (character_id, achievement_id, completed_filetime) VALUES ($1, $2, $3)", connection, transaction))
        {
            insert.Parameters.Add(new NpgsqlParameter { Value = characterId });
            insert.Parameters.Add(new NpgsqlParameter<int>());
            insert.Parameters.Add(new NpgsqlParameter<long>());
            foreach (var (achievementId, filetime) in completed)
            {
                insert.Parameters[1].Value = achievementId;
                insert.Parameters[2].Value = filetime;
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }
        }
        await using (var insert = new NpgsqlCommand($"INSERT INTO {schema}.achievement_event_counts (character_id, event_name, event_count) VALUES ($1, $2, $3)", connection, transaction))
        {
            insert.Parameters.Add(new NpgsqlParameter { Value = characterId });
            insert.Parameters.Add(new NpgsqlParameter<string>());
            insert.Parameters.Add(new NpgsqlParameter<long>());
            foreach (var (name, count) in eventCounts)
            {
                insert.Parameters[1].Value = name;
                insert.Parameters[2].Value = count;
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }
        }
        await transaction.CommitAsync(cancellationToken);
    }
}
