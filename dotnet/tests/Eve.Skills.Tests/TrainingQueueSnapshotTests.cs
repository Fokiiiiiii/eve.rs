using System.Globalization;
using Npgsql;
using NpgsqlTypes;

namespace Eve.Skills.Tests;

public sealed class TrainingQueueSnapshotTests
{
    private const long Character = 900001;
    private const long OtherCharacter = 900002;
    private static readonly (int Position, int Type, int Level)[] OldRows = [(20, 4301, 2), (0, 4302, 1), (7, 4301, 2)];
    private static readonly (int Position, int Type, int Level)[] NewRows = [(4, 4400, 3)];
    private static readonly (bool Active, long? Start) OldState = (false, 123L);
    private static readonly (bool Active, long? Start) NewState = (true, 456L);

    private static QueueState Expected((int Position, int Type, int Level)[] rows, (bool Active, long? Start)? state)
        => new(rows.OrderBy(r => r.Position).Select(r => new QueueEntry(r.Type, r.Level)).ToArray(),
            state?.Active ?? false, state?.Start);

    private static async Task ExecuteAsync(NpgsqlConnection c, NpgsqlTransaction? tx, string sql,
        CancellationToken token, params object[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, c, tx) { CommandTimeout = 10 };
        foreach (var value in parameters) command.Parameters.Add(new NpgsqlParameter { Value = value });
        await command.ExecuteNonQueryAsync(token);
    }

    private static async Task WriteRowsAsync(PgSchema schema, NpgsqlConnection c, NpgsqlTransaction tx,
        long character, string table, (int Position, int Type, int Level)[] rows,
        (bool Active, long? Start)? state, CancellationToken token)
    {
        // table is a fixture-only constant: ordinary table or renamed physical table behind the test view.
        if (table is not ("skill_queue" or "gate_queue_data")) throw new ArgumentException(nameof(table));
        await ExecuteAsync(c, tx, $"DELETE FROM {schema.Name}.{table} WHERE character_id=$1", token, character);
        await ExecuteAsync(c, tx, $"DELETE FROM {schema.Name}.training_state WHERE character_id=$1", token, character);
        foreach (var row in rows)
        {
            await ExecuteAsync(c, tx,
                $"INSERT INTO {schema.Name}.{table}(character_id,position,type_id,to_level) VALUES ($1,$2,$3,$4)",
                token, character, row.Position, row.Type, (short)row.Level);
        }
        if (state is { } s)
        {
            await using var command = new NpgsqlCommand(
                $"INSERT INTO {schema.Name}.training_state(character_id,active,active_start) VALUES($1,$2,$3)", c, tx)
                { CommandTimeout = 10 };
            command.Parameters.Add(new NpgsqlParameter { Value = character });
            command.Parameters.Add(new NpgsqlParameter { Value = s.Active });
            command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Bigint,
                Value = s.Start is { } start ? start : DBNull.Value });
            await command.ExecuteNonQueryAsync(token);
        }
    }

    private static async Task ResetAsync(PgSchema schema, long character, string table,
        (int Position, int Type, int Level)[] rows, (bool Active, long? Start)? state, CancellationToken token)
    {
        await using var c = await schema.Source.OpenConnectionAsync(token);
        await using var tx = await c.BeginTransactionAsync(token);
        await WriteRowsAsync(schema, c, tx, character, table, rows, state, token);
        await tx.CommitAsync(token);
    }

    [PgFact]
    public async Task Load_keeps_all_stored_queue_state_shapes_and_caller_transaction()
    {
        await using var schema = await PgSchema.CreateAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        var store = new PgTrainingStore(schema.Source, schema.Name);
        var shapes = new ((int Position, int Type, int Level)[] Rows, (bool Active, long? Start)? State)[]
        {
            ([], null), ([], (false, null)), ([], (true, 1L)), ([], (false, 2L)),
            (OldRows, null), (OldRows, (false, null)), (OldRows, OldState),
            (NewRows, NewState), (NewRows, (true, null)),
            (Enumerable.Range(0, 150).Reverse().Select(i => (i * 2, 4500 + i % 3, 1 + i % 5)).ToArray(),
                (true, 900L)),
        };
        await ResetAsync(schema, OtherCharacter, "skill_queue", NewRows, NewState, token);
        foreach (var shape in shapes)
        {
            await ResetAsync(schema, Character, "skill_queue", shape.Rows, shape.State, token);
            Assert.Equal(Expected(shape.Rows, shape.State), await store.LoadAsync(Character, token));
            Assert.Equal(Expected(NewRows, NewState), await store.LoadAsync(OtherCharacter, token));
        }
        // The overload must retain the exact caller-owned uncommitted snapshot.
        await ResetAsync(schema, Character, "skill_queue", OldRows, OldState, token);
        await using (var c = await schema.Source.OpenConnectionAsync(token))
        await using (var tx = await c.BeginTransactionAsync(token))
        {
            await WriteRowsAsync(schema, c, tx, Character, "skill_queue", NewRows, NewState, token);
            Assert.Equal(Expected(NewRows, NewState), await store.LoadAsync(c, tx, Character, token));
            await tx.RollbackAsync(token);
        }
        Assert.Equal(Expected(OldRows, OldState), await store.LoadAsync(Character, token));
    }

    private static async Task<long> InstallGateAsync(PgSchema schema, CancellationToken token)
    {
        long key = BitConverter.ToInt64(Guid.NewGuid().ToByteArray(), 0) & long.MaxValue;
        string keySql = key.ToString(CultureInfo.InvariantCulture);
        await using var c = await schema.Source.OpenConnectionAsync(token);
        await ExecuteAsync(c, null, $"""
            ALTER TABLE {schema.Name}.skill_queue RENAME TO gate_queue_data;
            CREATE FUNCTION {schema.Name}.gate_type(input_value integer) RETURNS integer
            LANGUAGE plpgsql VOLATILE AS $gate$
            BEGIN
                PERFORM pg_advisory_xact_lock({keySql}::bigint);
                RETURN input_value;
            END;
            $gate$;
            CREATE VIEW {schema.Name}.skill_queue AS
            SELECT character_id, position, {schema.Name}.gate_type(type_id) AS type_id, to_level
            FROM {schema.Name}.gate_queue_data;
            """, token);
        return key;
    }

    private static async Task<int> BackendPidAsync(NpgsqlConnection c, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("SELECT pg_backend_pid()", c) { CommandTimeout = 10 };
        return (int)(await command.ExecuteScalarAsync(token))!;
    }

    private static async Task WaitForGateAsync(NpgsqlConnection observer, int pid,
        Task<QueueState> pending, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (pending.IsCompleted)
            {
                // Preserve any original reader error; a successful early result means fixture failed to gate.
                _ = await pending;
                throw new InvalidOperationException("Reader completed before the synthetic lock gate.");
            }
            await using var command = new NpgsqlCommand("""
                SELECT EXISTS(SELECT 1 FROM pg_locks
                    WHERE pid=$1 AND locktype='advisory' AND NOT granted)
                """, observer) { CommandTimeout = 10 };
            command.Parameters.Add(new NpgsqlParameter { Value = pid });
            if ((bool)(await command.ExecuteScalarAsync(token))!) return;
            await Task.Delay(10, token);
        }
    }

    // Exact legacy SELECT sequence, copied from the user's existing baseline for a negative comparator only.
    private static async Task<QueueState> LegacyReadAsync(PgSchema schema, NpgsqlConnection c, CancellationToken token)
    {
        var entries = new List<QueueEntry>();
        await using (var command = new NpgsqlCommand(
            $"SELECT type_id,to_level FROM {schema.Name}.skill_queue WHERE character_id=$1 ORDER BY position", c)
            { CommandTimeout = 10 })
        {
            command.Parameters.Add(new NpgsqlParameter { Value = Character });
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) entries.Add(new QueueEntry(reader.GetInt32(0), reader.GetInt16(1)));
        }
        await using var state = new NpgsqlCommand(
            $"SELECT active,active_start FROM {schema.Name}.training_state WHERE character_id=$1", c)
            { CommandTimeout = 10 };
        state.Parameters.Add(new NpgsqlParameter { Value = Character });
        await using var row = await state.ExecuteReaderAsync(token);
        if (!await row.ReadAsync(token)) return new QueueState(entries, false, null);
        return new QueueState(entries, row.GetBoolean(0), row.IsDBNull(1) ? null : row.GetInt64(1));
    }

    private static async Task<QueueState> ReadDuringCommitAsync(PgSchema schema, long key,
        Func<NpgsqlConnection, CancellationToken, Task<QueueState>> read, CancellationToken token)
    {
        await ResetAsync(schema, Character, "gate_queue_data", OldRows, OldState, token);
        await using var writer = await schema.Source.OpenConnectionAsync(token);
        await using var writerTx = await writer.BeginTransactionAsync(token);
        await using var reader = await schema.Source.OpenConnectionAsync(token);
        await using var observer = await schema.Source.OpenConnectionAsync(token);
        var pid = await BackendPidAsync(reader, token);
        bool committed = false;
        Task<QueueState>? pending = null;
        try
        {
            await ExecuteAsync(writer, writerTx, "SELECT pg_advisory_xact_lock($1)", token, key);
            await WriteRowsAsync(schema, writer, writerTx, Character, "gate_queue_data", NewRows, NewState, token);
            pending = read(reader, token);
            await WaitForGateAsync(observer, pid, pending, token);
            await writerTx.CommitAsync(token);
            committed = true;
            return await pending.WaitAsync(TimeSpan.FromSeconds(10), token);
        }
        finally
        {
            if (!committed) await writerTx.RollbackAsync(CancellationToken.None);
            if (pending is { IsCompleted: false })
            {
                // Release the writer lock first, then drain the reader before disposing the connection.
                try { _ = await pending.WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
            }
        }
    }

    [PgFact]
    public async Task Load_does_not_mix_queue_and_state_when_the_writer_commits_mid_read()
    {
        await using var schema = await PgSchema.CreateAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var key = await InstallGateAsync(schema, token);
        var store = new PgTrainingStore(schema.Source, schema.Name);

        var legacy = await ReadDuringCommitAsync(schema, key, (c, ct) => LegacyReadAsync(schema, c, ct), token);
        // This proves the fixture actually placed the commit between legacy statements.
        Assert.Equal(Expected(OldRows, NewState), legacy);

        var candidate = await ReadDuringCommitAsync(schema, key,
            (c, ct) => store.LoadAsync(c, null, Character, ct), token);
        Assert.Equal(Expected(OldRows, OldState), candidate);
        Assert.Equal(Expected(NewRows, NewState), await store.LoadAsync(Character, token));
    }

    [PgFact]
    public async Task Load_cancels_while_waiting_on_the_synthetic_gate()
    {
        await using var schema = await PgSchema.CreateAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var key = await InstallGateAsync(schema, token);
        await ResetAsync(schema, Character, "gate_queue_data", OldRows, OldState, token);
        var store = new PgTrainingStore(schema.Source, schema.Name);

        await using var writer = await schema.Source.OpenConnectionAsync(token);
        await using var writerTx = await writer.BeginTransactionAsync(token);
        await using var reader = await schema.Source.OpenConnectionAsync(token);
        await using var observer = await schema.Source.OpenConnectionAsync(token);
        using var cancelRead = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<QueueState>? pending = null;
        try
        {
            await ExecuteAsync(writer, writerTx, "SELECT pg_advisory_xact_lock($1)", token, key);
            var pid = await BackendPidAsync(reader, token);
            pending = store.LoadAsync(reader, null, Character, cancelRead.Token);
            await WaitForGateAsync(observer, pid, pending, token);
            cancelRead.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            {
                _ = await pending!.WaitAsync(TimeSpan.FromSeconds(10), token);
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
        // The synthetic rows have not changed and there is no remaining transaction-level gate.
        Assert.Equal(Expected(OldRows, OldState), await store.LoadAsync(Character, token));
    }
}
