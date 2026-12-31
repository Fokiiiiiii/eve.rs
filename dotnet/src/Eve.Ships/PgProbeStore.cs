using Npgsql;

namespace Eve.Ships;

/// <summary>A scanner probe the host keeps a record of (EVE.js probeRuntimeState): its id, whose and what it is, where it lies and when it goes.</summary>
public sealed record ScanProbeRecord(
    long ProbeId, long CharacterId, int SolarSystemId, int TypeId, int GroupId, long LauncherId, long ShipId, double[] Position, double[] Destination,
    double ScanRange, int RangeStep, int State, long ExpiresAtMs, MoonSurvey? Survey = null);

public sealed record MoonSurvey(long DelayMs, double[] Velocity, long? HitId, Dictionary<long, double>? Resources);

/// <summary>The scanner probes in PostgreSQL (the <c>scan_probes</c> table of the <c>space</c> schema, migration 0005).</summary>
public sealed class PgProbeStore
{
    /// <summary>The first id of a probe (EVE.js <c>PROBE_ID_BASE</c>); the probes are numbered after it.</summary>
    public const long ProbeIdBase = 990_000_000_000;

    public const string DefaultSchema = "space";

    private const string Columns =
        "probe_id, character_id, solar_system_id, type_id, group_id, launcher_id, ship_id, x, y, z, dest_x, dest_y, dest_z, scan_range, range_step, state, expires_at_ms, survey";

    private readonly NpgsqlDataSource _source;
    private readonly string _schema;

    public PgProbeStore(NpgsqlDataSource source, string schema = DefaultSchema)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(schema, "^[a-z_][a-z0-9_]{0,62}$"))
        {
            throw new ArgumentException($"not a usable schema name: {schema}", nameof(schema));
        }
        _source = source;
        _schema = schema;
    }

    private static ScanProbeRecord Read(NpgsqlDataReader r) => new(
        r.GetInt64(0), r.GetInt64(1), r.GetInt32(2), r.GetInt32(3), r.GetInt32(4), r.GetInt64(5), r.GetInt64(6),
        [r.GetDouble(7), r.GetDouble(8), r.GetDouble(9)], [r.GetDouble(10), r.GetDouble(11), r.GetDouble(12)], r.GetDouble(13), r.GetInt32(14), r.GetInt32(15),
        r.GetInt64(16), r.IsDBNull(17) ? null : System.Text.Json.JsonSerializer.Deserialize<MoonSurvey>(r.GetString(17))
            ?? throw new InvalidDataException("Missing survey flight."));

    /// <summary>The id of the next probe: the base plus the next number of the sequence.</summary>
    public async Task<long> NextIdAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        return await NextIdAsync(connection, null, cancellationToken);
    }

    /// <summary>The id of the next probe inside the transaction that creates its record.</summary>
    public async Task<long> NextIdAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand($"SELECT nextval('{_schema}.scan_probe_seq')", connection, transaction);
        return ProbeIdBase + (long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task SaveAsync(ScanProbeRecord record, CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await SaveCoreAsync(connection, null, record, cancellationToken);
    }

    /// <summary>Saves a probe record in the launch or recovery transaction that owns the corresponding charge change.</summary>
    public Task SaveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ScanProbeRecord record, CancellationToken cancellationToken = default) =>
        SaveCoreAsync(connection, transaction, record, cancellationToken);

    private string SaveSql =>
            $"""
            INSERT INTO {_schema}.scan_probes ({Columns}) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15, $16, $17, $18)
            ON CONFLICT (probe_id) DO UPDATE SET
                state = EXCLUDED.state, x = EXCLUDED.x, y = EXCLUDED.y, z = EXCLUDED.z, dest_x = EXCLUDED.dest_x, dest_y = EXCLUDED.dest_y,
                dest_z = EXCLUDED.dest_z, scan_range = EXCLUDED.scan_range, range_step = EXCLUDED.range_step, expires_at_ms = EXCLUDED.expires_at_ms
            """;

    private static object[] SaveValues(ScanProbeRecord record) =>
        [
            record.ProbeId, record.CharacterId, record.SolarSystemId, record.TypeId, record.GroupId, record.LauncherId, record.ShipId,
            record.Position[0], record.Position[1], record.Position[2], record.Destination[0], record.Destination[1], record.Destination[2],
            record.ScanRange, record.RangeStep, record.State, record.ExpiresAtMs,
            record.Survey is null ? DBNull.Value : System.Text.Json.JsonSerializer.Serialize(record.Survey),
        ];

    private async Task SaveCoreAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, ScanProbeRecord record, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(SaveSql, connection, transaction);
        foreach (var value in SaveValues(record))
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Claims the still-idle participants and lets the caller schedule the scan in the same transaction.</summary>
    public async Task<HashSet<long>> StartScanAsync(IReadOnlyList<ScanProbeRecord> records, long nowMs, int idleState,
        int warpingState, int scanningState, CancellationToken cancellationToken = default,
        Func<NpgsqlConnection, NpgsqlTransaction, IReadOnlySet<long>, CancellationToken, Task>? schedule = null)
    {
        if (records.Count == 0)
            return [];

        var scan = records[0];
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var owned = new NpgsqlCommand($"""
            SELECT probe_id, state FROM {_schema}.scan_probes
            WHERE character_id = $1 AND solar_system_id = $2 AND expires_at_ms > $3 AND survey IS NULL
            ORDER BY probe_id FOR UPDATE
            """, connection, transaction);
        owned.Parameters.Add(new NpgsqlParameter { Value = scan.CharacterId });
        owned.Parameters.Add(new NpgsqlParameter { Value = scan.SolarSystemId });
        owned.Parameters.Add(new NpgsqlParameter { Value = nowMs });
        var idle = new HashSet<long>();
        await using (var reader = await owned.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var state = reader.GetInt32(1);
                if (state == warpingState || state == scanningState)
                    return [];
                if (state == idleState)
                    idle.Add(reader.GetInt64(0));
            }
        }

        var claimed = new HashSet<long>();
        await using var batch = new NpgsqlBatch(connection, transaction);
        foreach (var record in records)
        {
            if (!idle.Contains(record.ProbeId) || !claimed.Add(record.ProbeId))
                continue;

            var command = new NpgsqlBatchCommand($"""
                UPDATE {_schema}.scan_probes SET x = $2, y = $3, z = $4, dest_x = $5, dest_y = $6, dest_z = $7,
                    scan_range = $8, range_step = $9, state = $10
                WHERE probe_id = $1
                """);
            object[] values = [record.ProbeId, .. record.Position.Cast<object>(), .. record.Destination.Cast<object>(),
                record.ScanRange, record.RangeStep, record.State];
            foreach (var value in values)
                command.Parameters.Add(new NpgsqlParameter { Value = value });
            batch.BatchCommands.Add(command);
        }
        if (claimed.Count > 0)
        {
            await batch.ExecuteNonQueryAsync(cancellationToken);
            if (schedule is not null)
                await schedule(connection, transaction, claimed, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        return claimed;
    }

    /// <summary>Places the live participants at their destinations as the warp ends.</summary>
    public async Task<IReadOnlyList<ScanProbeRecord>> ArriveForScanAsync(long[] probeIds, long characterId, int solarSystemId,
        long nowMs, int warpingState, int scanningState, CancellationToken cancellationToken)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"""
            UPDATE {_schema}.scan_probes SET x = dest_x, y = dest_y, z = dest_z, state = $6
            WHERE probe_id = ANY($1) AND character_id = $2 AND solar_system_id = $3 AND expires_at_ms > $4 AND state IN ($5, $6)
            RETURNING {Columns}
            """, connection);
        foreach (var value in new object[] { probeIds, characterId, solarSystemId, nowMs, warpingState, scanningState })
            command.Parameters.Add(new NpgsqlParameter { Value = value });

        var probes = new List<ScanProbeRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            probes.Add(Read(reader));
        return probes;
    }

    public async Task<ScanProbeRecord?> GetAsync(long probeId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"SELECT {Columns} FROM {_schema}.scan_probes WHERE probe_id = $1", connection);
        command.Parameters.Add(new NpgsqlParameter { Value = probeId });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    /// <summary>Forgets a probe (it is gone). Returns whether it was recorded.</summary>
    public async Task<bool> RemoveAsync(long probeId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"DELETE FROM {_schema}.scan_probes WHERE probe_id = $1", connection);
        command.Parameters.Add(new NpgsqlParameter { Value = probeId });
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    /// <summary>The probes a character has in a system that are active (a probe that is inactive does not count against the launch cap).</summary>
    public async Task<int> ActiveCountAsync(long characterId, int solarSystemId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        return await ActiveCountAsync(connection, null, characterId, solarSystemId, cancellationToken);
    }

    /// <summary>The active probe count read inside the launch transaction.</summary>
    public async Task<int> ActiveCountAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, long characterId, int solarSystemId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT count(*) FROM {_schema}.scan_probes WHERE character_id = $1 AND solar_system_id = $2 AND state > 0 AND survey IS NULL", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = characterId });
        command.Parameters.Add(new NpgsqlParameter { Value = solarSystemId });
        return (int)(long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    /// <summary>Locks the probes a character asked to recover, so competing recalls and recoveries cannot return their charges twice.</summary>
    public async Task<IReadOnlyList<ScanProbeRecord>> LockOwnedAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, IReadOnlyCollection<long> probeIds, long characterId, int solarSystemId,
        CancellationToken cancellationToken = default)
    {
        var ids = probeIds.Distinct().ToArray();
        if (ids.Length == 0)
            return [];
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM {_schema}.scan_probes WHERE probe_id = ANY($1) AND character_id = $2 AND solar_system_id = $3 AND survey IS NULL ORDER BY probe_id FOR UPDATE",
            connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = ids });
        command.Parameters.Add(new NpgsqlParameter { Value = characterId });
        command.Parameters.Add(new NpgsqlParameter { Value = solarSystemId });
        var records = new List<ScanProbeRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            records.Add(Read(reader));
        return records;
    }

    /// <summary>Removes locked recovery rows in their charge-return transaction and returns the rows that were actually removed.</summary>
    public async Task<IReadOnlyList<ScanProbeRecord>> RemoveOwnedAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, IReadOnlyCollection<long> probeIds, long characterId, int solarSystemId,
        CancellationToken cancellationToken = default)
    {
        var ids = probeIds.Distinct().ToArray();
        if (ids.Length == 0)
            return [];
        await using var command = new NpgsqlCommand(
            $"DELETE FROM {_schema}.scan_probes WHERE probe_id = ANY($1) AND character_id = $2 AND solar_system_id = $3 AND survey IS NULL RETURNING {Columns}",
            connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = ids });
        command.Parameters.Add(new NpgsqlParameter { Value = characterId });
        command.Parameters.Add(new NpgsqlParameter { Value = solarSystemId });
        var records = new List<ScanProbeRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            records.Add(Read(reader));
        return records;
    }

    /// <summary>Changes only live probes in the expected state, without rewriting their geometry or recreating removed probes.</summary>
    public async Task<HashSet<long>> ChangeActivityAsync(IReadOnlyList<long> probeIds, long characterId, int solarSystemId,
        long nowMs, int fromState, int toState, CancellationToken cancellationToken)
    {
        if (probeIds.Count == 0)
            return [];

        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"""
            UPDATE {_schema}.scan_probes SET state = $6
            WHERE probe_id = ANY($1) AND character_id = $2 AND solar_system_id = $3 AND expires_at_ms > $4 AND state = $5 AND survey IS NULL
            RETURNING probe_id
            """, connection);
        foreach (var value in new object[] { probeIds.ToArray(), characterId, solarSystemId, nowMs, fromState, toState })
            command.Parameters.Add(new NpgsqlParameter { Value = value });

        var changed = new HashSet<long>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            changed.Add(reader.GetInt64(0));
        return changed;
    }

    /// <summary>The probes in a system that are still in their life at <paramref name="nowMs"/> (the balls to put back in space after a restart).</summary>
    public async Task<IReadOnlyList<ScanProbeRecord>> InSystemAsync(int solarSystemId, long nowMs, CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM {_schema}.scan_probes WHERE solar_system_id = $1 AND expires_at_ms > $2 ORDER BY probe_id", connection);
        command.Parameters.Add(new NpgsqlParameter { Value = solarSystemId });
        command.Parameters.Add(new NpgsqlParameter { Value = nowMs });
        var list = new List<ScanProbeRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(Read(reader));
        }
        return list;
    }

    /// <summary>The records for a character in a system, including probes whose expiry has passed but have not been swept.</summary>
    public Task<IReadOnlyList<ScanProbeRecord>> CharacterInSystemAsync(long characterId, int solarSystemId, CancellationToken cancellationToken = default) =>
        ReadOwnedAsync(characterId, solarSystemId, null, cancellationToken);

    public Task<IReadOnlyList<ScanProbeRecord>> LiveOwnedInSystemAsync(long characterId, int solarSystemId, long nowMs, CancellationToken cancellationToken = default) =>
        ReadOwnedAsync(characterId, solarSystemId, nowMs, cancellationToken);

    private async Task<IReadOnlyList<ScanProbeRecord>> ReadOwnedAsync(long characterId, int solarSystemId, long? nowMs, CancellationToken cancellationToken)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        var expiryFilter = nowMs.HasValue ? " AND expires_at_ms > $3" : "";
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM {_schema}.scan_probes WHERE character_id = $1 AND solar_system_id = $2{expiryFilter} AND survey IS NULL ORDER BY probe_id", connection);
        command.Parameters.Add(new NpgsqlParameter { Value = characterId });
        command.Parameters.Add(new NpgsqlParameter { Value = solarSystemId });
        if (nowMs is { } now)
            command.Parameters.Add(new NpgsqlParameter { Value = now });
        var list = new List<ScanProbeRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(Read(reader));
        }
        return list;
    }

    public async Task<IReadOnlyList<ScanProbeRecord>> SurveysAsync(long characterId, int system, CancellationToken token)
    {
        await using var connection = await _source.OpenConnectionAsync(token);
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM {_schema}.scan_probes WHERE character_id = $1 AND solar_system_id = $2 AND survey IS NOT NULL ORDER BY probe_id", connection);
        command.Parameters.AddWithValue(characterId);
        command.Parameters.AddWithValue(system);
        var records = new List<ScanProbeRecord>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            records.Add(Read(reader));
        return records;
    }

    /// <summary>What is due to go by <paramref name="nowMs"/>.</summary>
    public async Task<IReadOnlyList<ScanProbeRecord>> DueAsync(long nowMs, CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM {_schema}.scan_probes WHERE expires_at_ms <= $1 ORDER BY expires_at_ms, probe_id", connection);
        command.Parameters.Add(new NpgsqlParameter { Value = nowMs });
        var list = new List<ScanProbeRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(Read(reader));
        }
        return list;
    }
}
