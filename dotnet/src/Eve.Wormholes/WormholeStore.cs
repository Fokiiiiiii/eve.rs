using System.Text.Json;
using Eve.Data;
using Npgsql;

namespace Eve.Wormholes;

/// <summary>A stored connection (one row of <c>wormhole_connections</c>).</summary>
public sealed record StoredConnection(long Id, int SourceSystemId, int DestinationSystemId, int TypeId, string Code, bool IsStatic, double MassKg,
    double MaxStableMassKg, long CreatedMs, long ExpiresMs, bool Active, ulong Seed, int PendingTransits = 0)
{
    public long MassUpdatedMs { get; init; }
    public double MassRegenRemainderKg { get; init; }
}

/// <summary>
/// The wormhole connections in PostgreSQL (schema <c>wormhole</c>, migration 0001). Every method takes the caller's connection and
/// transaction, so a transit, a collapse and the replacement's expiry job commit together.
/// </summary>
public sealed class WormholeStore
{
    public const string DefaultSchema = "wormhole";

    private const string Columns =
        "connection_id, source_system_id, destination_system_id, type_id, code, is_static, mass_kg, max_stable_mass_kg, created_ms, expires_ms, active, seed, pending_transits, mass_updated_ms, mass_regen_remainder_kg";

    private readonly NpgsqlDataSource _source;
    private readonly string _schema;

    public WormholeStore(NpgsqlDataSource source, string schema = DefaultSchema)
    {
        _source = source;
        _schema = Sql.CheckSchema(schema);
    }

    public string Schema => _schema;

    public NpgsqlDataSource Source => _source;

    public static IReadOnlyList<Migration> MigrationSet() => Migrations.Embedded(typeof(WormholeStore).Assembly, "Migrations");

    public static Task<IReadOnlyList<string>> MigrateAsync(NpgsqlDataSource source, string schema = DefaultSchema, CancellationToken cancellationToken = default) =>
        Migrations.ApplyAsync(source, schema, MigrationSet(), cancellationToken);

    private string Q(string text) => Sql.In(_schema, text);

    public async Task<long> InsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, StoredConnection stored, CancellationToken cancellationToken = default)
    {
        await using var command = Sql.Command(connection, transaction, Q(
            "INSERT INTO {schema}.wormhole_connections (source_system_id, destination_system_id, type_id, code, is_static, mass_kg, max_stable_mass_kg, " +
            "created_ms, expires_ms, active, seed) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11) RETURNING connection_id"),
            stored.SourceSystemId, stored.DestinationSystemId, stored.TypeId, stored.Code, stored.IsStatic, stored.MassKg, stored.MaxStableMassKg,
            stored.CreatedMs, stored.ExpiresMs, stored.Active, unchecked((long)stored.Seed));
        return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    internal async Task<IReadOnlyList<StoredConnection>> InsertWorldAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        IReadOnlyList<StoredConnection> connections, CancellationToken cancellationToken)
    {
        if (connections.Count == 0) return [];
        var data = JsonSerializer.Serialize(connections.Select(c => new
        {
            source_system_id = c.SourceSystemId, destination_system_id = c.DestinationSystemId,
            type_id = c.TypeId, code = c.Code, is_static = c.IsStatic, mass_kg = c.MassKg,
            max_stable_mass_kg = c.MaxStableMassKg, created_ms = c.CreatedMs, expires_ms = c.ExpiresMs,
            active = c.Active, seed = unchecked((long)c.Seed),
        }));
        await using var command = Sql.Command(connection, transaction, Q($$"""
            INSERT INTO {schema}.wormhole_connections (source_system_id, destination_system_id, type_id, code, is_static, mass_kg, max_stable_mass_kg,
                created_ms, expires_ms, active, seed)
            SELECT c.* FROM jsonb_array_elements($1::text::jsonb) WITH ORDINALITY AS input(doc, ordinal)
            CROSS JOIN LATERAL jsonb_to_record(input.doc) AS c(source_system_id integer, destination_system_id integer,
                type_id integer, code text, is_static boolean, mass_kg double precision, max_stable_mass_kg double precision,
                created_ms bigint, expires_ms bigint, active boolean, seed bigint)
            ORDER BY input.ordinal
            RETURNING {{Columns}}
            """), data);
        var stored = new List<StoredConnection>(connections.Count);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            stored.Add(Read(reader));
        return stored;
    }

    /// <summary>The connection, or null. With <paramref name="forUpdate"/> its row is locked until the transaction ends.</summary>
    public async Task<StoredConnection?> GetAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, long id, bool forUpdate, CancellationToken cancellationToken = default)
    {
        await using var command = Sql.Command(connection, transaction,
            Q($"SELECT {Columns} FROM {{schema}}.wormhole_connections WHERE connection_id = $1{(forUpdate ? " FOR UPDATE" : "")}"), id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    /// <summary>The active connections leaving a system, by ID.</summary>
    public async Task<IReadOnlyList<StoredConnection>> ActiveFromAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, int sourceSystemId, CancellationToken cancellationToken = default)
    {
        await using var command = Sql.Command(connection, transaction,
            Q($"SELECT {Columns} FROM {{schema}}.wormhole_connections WHERE source_system_id = $1 AND active ORDER BY connection_id"), sourceSystemId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<StoredConnection>();
        while (await reader.ReadAsync(cancellationToken))
            rows.Add(Read(reader));
        return rows;
    }

    /// <summary>The active connections with an end in the system (leaving it or arriving in it), by ID.</summary>
    public async Task<IReadOnlyList<StoredConnection>> ActiveAtAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, int systemId, CancellationToken cancellationToken = default)
    {
        await using var command = Sql.Command(connection, transaction,
            Q($"SELECT {Columns} FROM {{schema}}.wormhole_connections WHERE (source_system_id = $1 OR destination_system_id = $1) AND active ORDER BY connection_id"), systemId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<StoredConnection>();
        while (await reader.ReadAsync(cancellationToken))
            rows.Add(Read(reader));
        return rows;
    }

    internal async Task<IReadOnlyList<StoredConnection>> DepletedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        int[] typeIds, long nowMs, CancellationToken cancellationToken)
    {
        await using var command = Sql.Command(connection, transaction,
            Q($"SELECT {Columns} FROM {{schema}}.wormhole_connections WHERE active AND expires_ms > $1 AND type_id = ANY($2) AND mass_kg < max_stable_mass_kg ORDER BY connection_id FOR UPDATE"),
            nowMs, typeIds);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<StoredConnection>();
        while (await reader.ReadAsync(cancellationToken))
            rows.Add(Read(reader));
        return rows;
    }

    /// <summary>Whether any connection is stored (a world is generated once).</summary>
    public async Task<bool> AnyAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken cancellationToken = default) =>
        (bool)(await Sql.ScalarAsync(connection, transaction, Q("SELECT EXISTS (SELECT 1 FROM {schema}.wormhole_connections)"), cancellationToken))!;

    /// <summary>Writes the mass and the active flag of a connection.</summary>
    public async Task UpdateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, StoredConnection stored, CancellationToken cancellationToken = default)
    {
        await using var command = Sql.Command(connection, transaction, Q(
            """
            UPDATE {schema}.wormhole_connections
            SET mass_kg = $2, active = $3, pending_transits = $4, mass_updated_ms = $5, mass_regen_remainder_kg = $6
            WHERE connection_id = $1
            """), stored.Id, stored.MassKg, stored.Active, stored.PendingTransits, stored.MassUpdatedMs, stored.MassRegenRemainderKg);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new InvalidOperationException($"wormhole connection {stored.Id} is not stored");
    }

    /// <summary>The end of a character's polarization to one connection, or null after it has elapsed.</summary>
    public async Task<long?> PolarizedUntilAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, long characterId, long connectionId,
        long nowMs, CancellationToken cancellationToken = default)
    {
        var until = await Sql.ScalarAsync(connection, transaction,
            Q("SELECT until_ms FROM {schema}.wormhole_polarizations WHERE character_id = $1 AND connection_id = $2"),
            cancellationToken, characterId, connectionId);
        if (until is null)
            return null;
        var untilMs = (long)until;
        if (untilMs > nowMs)
            return untilMs;
        await Sql.ExecuteAsync(connection, transaction,
            Q("DELETE FROM {schema}.wormhole_polarizations WHERE character_id = $1 AND connection_id = $2 AND until_ms <= $3"),
            cancellationToken, characterId, connectionId, nowMs);
        return null;
    }

    /// <summary>Persists the five-minute polarization against the connection, so it applies at both ends and after a Host restart.</summary>
    public async Task SetPolarizationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long characterId, long connectionId, long untilMs,
        CancellationToken cancellationToken = default)
    {
        await Sql.ExecuteAsync(connection, transaction, Q("""
            INSERT INTO {schema}.wormhole_polarizations (character_id, connection_id, until_ms)
            VALUES ($1, $2, $3)
            ON CONFLICT (character_id, connection_id) DO UPDATE SET until_ms = EXCLUDED.until_ms
            """), cancellationToken, characterId, connectionId, untilMs);
    }

    internal Task ClearPolarizationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long characterId,
        long connectionId, long untilMs, CancellationToken token) =>
        Sql.ExecuteAsync(connection, transaction,
            Q("DELETE FROM {schema}.wormhole_polarizations WHERE character_id = $1 AND connection_id = $2 AND until_ms = $3"),
            token, characterId, connectionId, untilMs);

    private static StoredConnection Read(NpgsqlDataReader reader) => new(
        reader.GetInt64(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetString(4), reader.GetBoolean(5), reader.GetDouble(6),
        reader.GetDouble(7), reader.GetInt64(8), reader.GetInt64(9), reader.GetBoolean(10), unchecked((ulong)reader.GetInt64(11)), reader.GetInt32(12))
    {
        MassUpdatedMs = reader.GetInt64(13),
        MassRegenRemainderKg = reader.GetDouble(14),
    };
}
