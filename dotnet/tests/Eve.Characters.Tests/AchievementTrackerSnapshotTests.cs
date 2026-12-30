using System.Globalization;
using Npgsql;

namespace Eve.Characters.Tests;

public sealed class AchievementTrackerSnapshotTests
{
    private static readonly (int AchievementId, long CompletedFileTime)[] OldCompleted = [(2, 120), (1, 110)];
    private static readonly (int AchievementId, long CompletedFileTime)[] NewCompleted = [(3, 130)];
    private static readonly (string Name, long Count)[] OldEvents = [("local_zeta", 1), ("local_alpha", 2)];
    private static readonly (string Name, long Count)[] NewEvents = [("local_alpha", 3)];

    private static NewCharacter Pilot(string name) =>
        new(1, name, Gender: 1, RaceId: 1, BloodlineId: 1, AncestryId: 10, SchoolId: 35, TypeId: 1373,
            CorporationId: 1000006, FactionId: 500001, StationId: 60000610, SolarSystemId: 30002775,
            ConstellationId: 20000406, RegionId: 10000033, DollInfo: null, PortraitInfo: null);

    private static async Task<long> InsertAsync(PgSchemas s, string name)
    {
        await using var c = await s.Source.OpenConnectionAsync();
        await using var tx = await c.BeginTransactionAsync();
        var id = await s.Characters.InsertAsync(c, tx, Pilot(name));
        await tx.CommitAsync();
        return id;
    }

    private static void Matches(AchievementTrackerRecord? actual,
        (int AchievementId, long CompletedFileTime)[] completed,
        (string Name, long Count)[] events)
    {
        Assert.NotNull(actual);
        Assert.Equal(completed.OrderBy(x => x.AchievementId).ToArray(), actual!.Completed.ToArray());
        // Fixture event names contain only ASCII lowercase/underscore.
        Assert.Equal(events.OrderBy(x => x.Name, StringComparer.Ordinal).ToArray(), actual!.EventCounts.ToArray());
    }

    [PgFact]
    public async Task Read_keeps_missing_empty_independent_and_sorted_progress_maps()
    {
        await using var s = await PgSchemas.CreateAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var id = await InsertAsync(s, "Tracker Snapshot");
        var other = await InsertAsync(s, "Tracker Other");
        var store = new AchievementTrackerStore(s.Source, s.CharactersSchema);
        Assert.Null(await store.ReadAsync(id, token));
        await store.WriteAsync(other, NewCompleted, NewEvents, 1, token);

        foreach (var shape in new ((int, long)[] Completed, (string, long)[] Events)[]
        {
            ([], []), (OldCompleted, []), ([], OldEvents), (OldCompleted, OldEvents), (NewCompleted, NewEvents),
        })
        {
            await store.WriteAsync(id, shape.Completed, shape.Events, 2, token);
            Matches(await store.ReadAsync(id, token), shape.Completed, shape.Events);
            Matches(await store.ReadAsync(other, token), NewCompleted, NewEvents);
        }
    }

    private static async Task ExecuteAsync(NpgsqlConnection c, NpgsqlTransaction? tx, string sql,
        CancellationToken token, params object[] values)
    {
        await using var command = new NpgsqlCommand(sql, c, tx) { CommandTimeout = 10 };
        foreach (var value in values) command.Parameters.Add(new NpgsqlParameter { Value = value });
        await command.ExecuteNonQueryAsync(token);
    }

    private static async Task<(int First, int Second)> InstallGateAsync(PgSchemas s, CancellationToken token)
    {
        var bytes = Guid.NewGuid().ToByteArray();
        int first = BitConverter.ToInt32(bytes, 0) & int.MaxValue;
        int second = BitConverter.ToInt32(bytes, 4) & int.MaxValue;
        var a = first.ToString(CultureInfo.InvariantCulture);
        var b = second.ToString(CultureInfo.InvariantCulture);
        var schema = s.CharactersSchema;
        await using var c = await s.Source.OpenConnectionAsync(token);
        await ExecuteAsync(c, null, $"""
            ALTER TABLE {schema}.achievement_completions RENAME TO gate_completion_data;
            CREATE FUNCTION {schema}.gate_achievement_id(input_value integer) RETURNS integer
            LANGUAGE plpgsql VOLATILE AS $gate$
            BEGIN
                PERFORM pg_advisory_xact_lock({a}::integer, {b}::integer);
                RETURN input_value;
            END;
            $gate$;
            CREATE VIEW {schema}.achievement_completions AS
            SELECT character_id, {schema}.gate_achievement_id(achievement_id) AS achievement_id, completed_filetime
            FROM {schema}.gate_completion_data;
            """, token);
        return (first, second);
    }

    private static async Task ReplaceRowsAsync(PgSchemas s, NpgsqlConnection c, NpgsqlTransaction tx,
        long id, (int AchievementId, long CompletedFileTime)[] completed,
        (string Name, long Count)[] events, long now, CancellationToken token)
    {
        var schema = s.CharactersSchema;
        // Same atomic state transition as WriteAsync, using the renamed physical table in this fixture only.
        await ExecuteAsync(c, tx, $"""
            INSERT INTO {schema}.achievement_trackers(character_id,updated_ms) VALUES($1,$2)
            ON CONFLICT(character_id) DO UPDATE SET updated_ms=EXCLUDED.updated_ms
            """, token, id, now);
        await ExecuteAsync(c, tx, $"DELETE FROM {schema}.gate_completion_data WHERE character_id=$1", token, id);
        await ExecuteAsync(c, tx, $"DELETE FROM {schema}.achievement_event_counts WHERE character_id=$1", token, id);
        foreach (var row in completed)
            await ExecuteAsync(c, tx,
                $"INSERT INTO {schema}.gate_completion_data(character_id,achievement_id,completed_filetime) VALUES($1,$2,$3)",
                token, id, row.AchievementId, row.CompletedFileTime);
        foreach (var row in events)
            await ExecuteAsync(c, tx,
                $"INSERT INTO {schema}.achievement_event_counts(character_id,event_name,event_count) VALUES($1,$2,$3)",
                token, id, row.Name, row.Count);
    }

    private static async Task ResetAsync(PgSchemas s, long id, CancellationToken token)
    {
        await using var connection = await s.Source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await ReplaceRowsAsync(s, connection, transaction, id, OldCompleted, OldEvents, 1, token);
        await transaction.CommitAsync(token);
    }

    private static async Task WaitForGateAsync(NpgsqlConnection observer, (int First, int Second) key,
        Task<AchievementTrackerRecord?> pending, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (pending.IsCompleted)
            {
                _ = await pending;
                throw new InvalidOperationException("Reader completed before synthetic progress gate.");
            }
            await using var command = new NpgsqlCommand("""
                SELECT EXISTS(
                    SELECT 1 FROM pg_locks
                    WHERE locktype='advisory' AND NOT granted AND objsubid=2
                        AND classid=$1::oid AND objid=$2::oid
                        AND database=(SELECT oid FROM pg_database WHERE datname=current_database()))
                """, observer) { CommandTimeout = 10 };
            command.Parameters.Add(new NpgsqlParameter { Value = key.First });
            command.Parameters.Add(new NpgsqlParameter { Value = key.Second });
            if ((bool)(await command.ExecuteScalarAsync(token))!) return;
            await Task.Delay(10, token);
        }
    }

    // User baseline ReadAsync sequence, negative comparator only.
    private static async Task<AchievementTrackerRecord?> LegacyReadAsync(PgSchemas s, long id, CancellationToken token)
    {
        var schema = s.CharactersSchema;
        await using var header = s.Source.CreateCommand($"SELECT 1 FROM {schema}.achievement_trackers WHERE character_id=$1");
        header.Parameters.Add(new NpgsqlParameter { Value = id });
        if (await header.ExecuteScalarAsync(token) is null) return null;
        var completed = new List<(int, long)>();
        await using (var command = s.Source.CreateCommand(
            $"SELECT achievement_id,completed_filetime FROM {schema}.achievement_completions WHERE character_id=$1 ORDER BY achievement_id"))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = id });
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) completed.Add((reader.GetInt32(0), reader.GetInt64(1)));
        }
        var events = new List<(string, long)>();
        await using (var command = s.Source.CreateCommand(
            $"SELECT event_name,event_count FROM {schema}.achievement_event_counts WHERE character_id=$1 ORDER BY event_name"))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = id });
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) events.Add((reader.GetString(0), reader.GetInt64(1)));
        }
        return new AchievementTrackerRecord(completed, events);
    }

    private static async Task<AchievementTrackerRecord?> ReadDuringCommitAsync(PgSchemas s, long id, (int First, int Second) key,
        Func<CancellationToken, Task<AchievementTrackerRecord?>> read, CancellationToken token)
    {
        await ResetAsync(s, id, token);
        await using var writer = await s.Source.OpenConnectionAsync(token);
        await using var writerTx = await writer.BeginTransactionAsync(token);
        await using var observer = await s.Source.OpenConnectionAsync(token);
        bool committed = false;
        Task<AchievementTrackerRecord?>? pending = null;
        try
        {
            await ExecuteAsync(writer, writerTx, "SELECT pg_advisory_xact_lock($1,$2)", token, key.First, key.Second);
            await ReplaceRowsAsync(s, writer, writerTx, id, NewCompleted, NewEvents, 2, token);
            pending = read(token);
            await WaitForGateAsync(observer, key, pending, token);
            await writerTx.CommitAsync(token);
            committed = true;
            return await pending.WaitAsync(TimeSpan.FromSeconds(10), token);
        }
        finally
        {
            if (!committed) await writerTx.RollbackAsync(CancellationToken.None);
            if (pending is { IsCompleted: false })
            {
                try { _ = await pending.WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
            }
        }
    }

    [PgFact]
    public async Task Read_keeps_completed_and_event_counts_from_one_snapshot_during_commit()
    {
        await using var s = await PgSchemas.CreateAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var id = await InsertAsync(s, "Tracker Snapshot Race");
        var key = await InstallGateAsync(s, token);
        var store = new AchievementTrackerStore(s.Source, s.CharactersSchema);

        var legacy = await ReadDuringCommitAsync(s, id, key, ct => LegacyReadAsync(s, id, ct), token);
        Matches(legacy, OldCompleted, NewEvents); // Gate must prove the original mixed result.
        var candidate = await ReadDuringCommitAsync(s, id, key, ct => store.ReadAsync(id, ct), token);
        Matches(candidate, OldCompleted, OldEvents);
        Matches(await store.ReadAsync(id, token), NewCompleted, NewEvents);
    }

    [PgFact]
    public async Task Read_cancels_during_the_synthetic_progress_gate()
    {
        await using var s = await PgSchemas.CreateAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var id = await InsertAsync(s, "Tracker Cancel");
        var key = await InstallGateAsync(s, token);
        await ResetAsync(s, id, token);
        var store = new AchievementTrackerStore(s.Source, s.CharactersSchema);
        await using var writer = await s.Source.OpenConnectionAsync(token);
        await using var writerTx = await writer.BeginTransactionAsync(token);
        await using var observer = await s.Source.OpenConnectionAsync(token);
        using var cancelRead = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<AchievementTrackerRecord?>? pending = null;
        try
        {
            await ExecuteAsync(writer, writerTx, "SELECT pg_advisory_xact_lock($1,$2)", token, key.First, key.Second);
            pending = store.ReadAsync(id, cancelRead.Token);
            await WaitForGateAsync(observer, key, pending, token);
            cancelRead.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            {
                _ = await pending!.WaitAsync(TimeSpan.FromSeconds(10));
            });
        }
        finally
        {
            cancelRead.Cancel();
            await writerTx.RollbackAsync(CancellationToken.None);
            if (pending is { IsCompleted: false })
            {
                try { _ = await pending.WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
            }
        }
        Matches(await store.ReadAsync(id, token), OldCompleted, OldEvents);
    }
}
