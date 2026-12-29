using Npgsql;

namespace Eve.Ships;

/// <summary>
/// A deployable the host keeps a record of (ADR 0012): its id, what it is (<see cref="Kind"/> names the expiry entry the sweep runs for it), where it lies, whose it
/// is and when it goes. <see cref="Position"/> is x, y, z. A mobile warp disruptor also has when it is anchored (<see cref="ActivateAtMs"/>) and its range.
/// </summary>
public sealed record DeployedRecord(
    long DeployableId, string Kind, int SolarSystemId, string Name, int TypeId, int GroupId, double[] Position, double Radius, long OwnerId, int CorporationId,
    int AllianceId, long ShipId, long ExpiresAtMs, long ActivateAtMs = 0, double RangeMeters = 0, long ControlTowerId = 0, long ReinforcedUntilMs = 0,
    double ShieldFraction = 1, double ArmorFraction = 1, double HullFraction = 1);

/// <summary>The deployed records in PostgreSQL (the <c>deployed</c> table of the <c>space</c> schema, migration 0004).</summary>
public sealed class PgDeployedStore
{
    public const string DefaultSchema = "space";

    private const string Columns =
        "deployable_id, kind, solar_system_id, name, type_id, group_id, x, y, z, radius, owner_id, corporation_id, alliance_id, ship_id, expires_at_ms, activate_at_ms, range_m, control_tower_id, reinforced_until_ms, shield_fraction, armor_fraction, hull_fraction";

    private readonly NpgsqlDataSource _source;
    private readonly string _schema;

    public PgDeployedStore(NpgsqlDataSource source, string schema = DefaultSchema)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(schema, "^[a-z_][a-z0-9_]{0,62}$"))
        {
            throw new ArgumentException($"not a usable schema name: {schema}", nameof(schema));
        }
        _source = source;
        _schema = schema;
    }

    private static DeployedRecord Read(NpgsqlDataReader r) => new(
        r.GetInt64(0), r.GetString(1), r.GetInt32(2), r.GetString(3), r.GetInt32(4), r.GetInt32(5), [r.GetDouble(6), r.GetDouble(7), r.GetDouble(8)], r.GetDouble(9),
        r.GetInt64(10), r.GetInt32(11), r.GetInt32(12), r.GetInt64(13), r.GetInt64(14), r.GetInt64(15), r.GetDouble(16), r.GetInt64(17), r.GetInt64(18),
        r.GetDouble(19), r.GetDouble(20), r.GetDouble(21));

    /// <summary>The record of a deployable, or null when it is not recorded.</summary>
    public async Task<DeployedRecord?> GetAsync(long deployableId, CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand($"SELECT {Columns} FROM {_schema}.deployed WHERE deployable_id = $1");
        command.Parameters.Add(new NpgsqlParameter { Value = deployableId });
        return (await ReadAllAsync(command, cancellationToken)).SingleOrDefault();
    }

    public async Task<IReadOnlyDictionary<long, (DeployedRecord Record, bool Online)>> StarbaseComponentsAsync(
        long[] ids, CancellationToken token)
    {
        var components = new Dictionary<long, (DeployedRecord, bool)>();
        if (ids.Length == 0) return components;
        await using var command = _source.CreateCommand($"""
            SELECT {Columns}, tower_state FROM {_schema}.deployed
            WHERE deployable_id = ANY($1) AND kind IN ('control_tower', 'starbase_module')
            """);
        command.Parameters.AddWithValue(ids);
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            var row = Read(reader);
            components.Add(row.DeployableId, (row, reader["tower_state"] is "online"));
        }
        return components;
    }

    /// <summary>Locks a deployed record for an atomic cross-domain validation.</summary>
    public async Task<DeployedRecord?> LockAndGetAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long deployableId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand($"SELECT {Columns} FROM {_schema}.deployed WHERE deployable_id = $1 FOR UPDATE", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = deployableId });
        return (await ReadAllAsync(command, cancellationToken)).SingleOrDefault();
    }

    /// <summary>Records a deployable (a second record of the same id replaces the first).</summary>
    /// <summary>Writes one deployed record in the caller's transaction, alongside its inventory item and owner state.</summary>
    public async Task SaveAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, DeployedRecord record, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            $"""
            INSERT INTO {_schema}.deployed ({Columns}) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15, $16, $17, $18, $19, $20, $21, $22)
            ON CONFLICT (deployable_id) DO UPDATE SET
                kind = EXCLUDED.kind, solar_system_id = EXCLUDED.solar_system_id, name = EXCLUDED.name, type_id = EXCLUDED.type_id, group_id = EXCLUDED.group_id,
                x = EXCLUDED.x, y = EXCLUDED.y, z = EXCLUDED.z, radius = EXCLUDED.radius, owner_id = EXCLUDED.owner_id, corporation_id = EXCLUDED.corporation_id,
                alliance_id = EXCLUDED.alliance_id, ship_id = EXCLUDED.ship_id, expires_at_ms = EXCLUDED.expires_at_ms,
                activate_at_ms = EXCLUDED.activate_at_ms, range_m = EXCLUDED.range_m, control_tower_id = EXCLUDED.control_tower_id, reinforced_until_ms = EXCLUDED.reinforced_until_ms,
                shield_fraction = EXCLUDED.shield_fraction, armor_fraction = EXCLUDED.armor_fraction, hull_fraction = EXCLUDED.hull_fraction
            """, connection, transaction);
        foreach (var value in new object[]
        {
            record.DeployableId, record.Kind, record.SolarSystemId, record.Name, record.TypeId, record.GroupId, record.Position[0], record.Position[1], record.Position[2],
            record.Radius, record.OwnerId, record.CorporationId, record.AllianceId, record.ShipId, record.ExpiresAtMs, record.ActivateAtMs, record.RangeMeters,
            record.ControlTowerId, record.ReinforcedUntilMs, record.ShieldFraction, record.ArmorFraction, record.HullFraction,
        }) command.Parameters.Add(new NpgsqlParameter { Value = value });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task SaveAsync(DeployedRecord record, CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await SaveAsync(connection, null, record, cancellationToken);
    }

    /// <summary>The fuel state of a control tower (<c>offline</c>, <c>online</c> or <c>unanchoring</c>), or null when it is not recorded.</summary>
    public async Task<string?> TowerStateAsync(long deployableId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        return await TowerStateAsync(connection, null, deployableId, cancellationToken);
    }

    /// <summary>Reads a tower state under the same lock/transaction as a deployed-record transition.</summary>
    public async Task<string?> TowerStateAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, long deployableId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand($"SELECT tower_state FROM {_schema}.deployed WHERE deployable_id = $1", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = deployableId });
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    /// <summary>The persisted POS management settings for one control tower, as JSON.</summary>
    public async Task<string?> TowerConfigurationAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        long deployableId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT tower_config::text FROM {_schema}.deployed WHERE deployable_id = $1 AND kind = 'control_tower'",
            connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = deployableId });
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    /// <summary>The persisted control-tower settings outside an existing transaction.</summary>
    public async Task<string?> TowerConfigurationAsync(long deployableId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        return await TowerConfigurationAsync(connection, null, deployableId, cancellationToken);
    }

    /// <summary>Writes POS management settings with the tower's other state in the caller's transaction.</summary>
    public async Task<bool> SetTowerConfigurationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long deployableId, string json, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            $"UPDATE {_schema}.deployed SET tower_config = $2::jsonb WHERE deployable_id = $1 AND kind = 'control_tower'",
            connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = deployableId });
        command.Parameters.Add(new NpgsqlParameter { Value = json });
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    /// <summary>The pilot holding a POS battery's control grant, or null when no pilot holds it.</summary>
    public async Task<long?> BatteryControllerAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, long deployableId,
        CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT character_id FROM {_schema}.starbase_battery_control WHERE deployable_id = $1", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = deployableId });
        return await command.ExecuteScalarAsync(cancellationToken) is long characterId ? characterId : null;
    }

    /// <summary>Grants a POS battery's control to a pilot in the caller's transaction. Returns false when a grant already exists.</summary>
    public async Task<bool> GrantBatteryControlAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long deployableId,
        long characterId, long grantedAtMs, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            $"INSERT INTO {_schema}.starbase_battery_control (deployable_id, character_id, granted_at_ms) VALUES ($1, $2, $3) ON CONFLICT (deployable_id) DO NOTHING",
            connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = deployableId });
        command.Parameters.Add(new NpgsqlParameter { Value = characterId });
        command.Parameters.Add(new NpgsqlParameter { Value = grantedAtMs });
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    /// <summary>Releases a POS battery's control grant when that pilot holds it. Returns whether a grant was released.</summary>
    public async Task<bool> ReleaseBatteryControlAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long deployableId,
        long characterId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            $"DELETE FROM {_schema}.starbase_battery_control WHERE deployable_id = $1 AND character_id = $2", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = deployableId });
        command.Parameters.Add(new NpgsqlParameter { Value = characterId });
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    /// <summary>Clears a POS battery's control grant whoever holds it, in the caller's transaction: the battery went offline, so its grant ends with it.</summary>
    public async Task ClearBatteryControlAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long deployableId,
        CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            $"DELETE FROM {_schema}.starbase_battery_control WHERE deployable_id = $1", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = deployableId });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Releases the POS battery control grants written before a time. A host restart leaves no pilot logged in, so the grants of the host that has gone are
    /// stale. Returns the batteries whose grants were released.
    /// </summary>
    public async Task<IReadOnlyList<long>> ReleaseBatteryControlsGrantedBeforeAsync(long grantedBeforeMs, CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"DELETE FROM {_schema}.starbase_battery_control WHERE granted_at_ms <= $1 RETURNING deployable_id", connection);
        command.Parameters.Add(new NpgsqlParameter { Value = grantedBeforeMs });
        var released = new List<long>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            released.Add(reader.GetInt64(0));
        return released;
    }

    /// <summary>Releases every POS battery control grant a pilot holds, when the pilot leaves the cluster. Returns each released battery with its control
    /// tower (0 when it has none), so the caller can tell the simulation the battery has no holder and reconcile its tower's sentry.</summary>
    public async Task<IReadOnlyList<(long BatteryId, long ControlTowerId)>> ReleaseBatteryControlsOfCharacterAsync(long characterId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"WITH released AS (DELETE FROM {_schema}.starbase_battery_control WHERE character_id = $1 RETURNING deployable_id) " +
            $"SELECT r.deployable_id, d.control_tower_id FROM released r LEFT JOIN {_schema}.deployed d ON d.deployable_id = r.deployable_id", connection);
        command.Parameters.Add(new NpgsqlParameter { Value = characterId });
        var released = new List<(long BatteryId, long ControlTowerId)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            released.Add((reader.GetInt64(0), reader.IsDBNull(1) ? 0 : Convert.ToInt64(reader.GetValue(1), System.Globalization.CultureInfo.InvariantCulture)));
        return released;
    }

    /// <summary>Releases the POS battery control grants of a control tower's modules in the caller's transaction. Returns each released battery with the pilot
    /// that held it, so the caller can tell the simulation after the commit.</summary>
    public async Task<IReadOnlyList<(long BatteryId, long CharacterId)>> ReleaseBatteryControlsOfTowerAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long controlTowerId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            $"WITH released AS (DELETE FROM {_schema}.starbase_battery_control c USING {_schema}.deployed d " +
            "WHERE d.deployable_id = c.deployable_id AND d.control_tower_id = $1 RETURNING c.deployable_id, c.character_id) " +
            "SELECT deployable_id, character_id FROM released", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = controlTowerId });
        var released = new List<(long BatteryId, long CharacterId)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            released.Add((reader.GetInt64(0), reader.GetInt64(1)));
        return released;
    }

    /// <summary>The start time of an in-progress control-tower state transition, or null when the state has no timer.</summary>
    public async Task<long?> TowerStateStartedAtMsAsync(long deployableId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        return await TowerStateStartedAtMsAsync(connection, null, deployableId, cancellationToken);
    }

    /// <summary>The transition start time read with its deployed record's transaction.</summary>
    public async Task<long?> TowerStateStartedAtMsAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, long deployableId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand($"SELECT tower_state_started_at_ms FROM {_schema}.deployed WHERE deployable_id = $1", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = deployableId });
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is long startedAtMs ? startedAtMs : null;
    }

    /// <summary>Sets the fuel state of a control tower (a tower that is not recorded is left alone).</summary>
    public async Task SetTowerStateAsync(long deployableId, string state, CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"UPDATE {_schema}.deployed SET tower_state = $2, tower_state_started_at_ms = NULL WHERE deployable_id = $1", connection);
        command.Parameters.Add(new NpgsqlParameter { Value = deployableId });
        command.Parameters.Add(new NpgsqlParameter { Value = state });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>The same as <see cref="SetTowerStateAsync(long, string, CancellationToken)"/>, inside the caller's transaction (a durable job's).</summary>
    public async Task SetTowerStateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long deployableId, string state, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand($"UPDATE {_schema}.deployed SET tower_state = $2, tower_state_started_at_ms = NULL WHERE deployable_id = $1", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = deployableId });
        command.Parameters.Add(new NpgsqlParameter { Value = state });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Sets a control-tower transition and its start time atomically.</summary>
    public async Task SetTowerStateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long deployableId, string state, long startedAtMs, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand($"UPDATE {_schema}.deployed SET tower_state = $2, tower_state_started_at_ms = $3 WHERE deployable_id = $1", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = deployableId });
        command.Parameters.Add(new NpgsqlParameter { Value = state });
        command.Parameters.Add(new NpgsqlParameter { Value = startedAtMs });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Forgets a deployable (it is gone). Returns whether it was recorded.</summary>
    public async Task<bool> RemoveAsync(long deployableId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"DELETE FROM {_schema}.deployed WHERE deployable_id = $1", connection);
        command.Parameters.Add(new NpgsqlParameter { Value = deployableId });
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async Task<bool> RemoveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long deployableId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand($"DELETE FROM {_schema}.deployed WHERE deployable_id = $1", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = deployableId });
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    /// <summary>The deployed records of one kind, by id.</summary>
    public async Task<IReadOnlyList<DeployedRecord>> ByKindAsync(string kind, CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"SELECT {Columns} FROM {_schema}.deployed WHERE kind = $1 ORDER BY deployable_id", connection);
        command.Parameters.Add(new NpgsqlParameter { Value = kind });
        return await ReadAllAsync(command, cancellationToken);
    }

    public async Task<IReadOnlyList<(int TypeId, long DeployableId, int SolarSystemId)>> CorporationControlTowersAsync(
        long corporationId, CancellationToken cancellationToken = default)
    {
        if (corporationId is <= 0 or > int.MaxValue) return [];
        var result = new List<(int, long, int)>();
        await using var command = _source.CreateCommand($"""
            SELECT type_id, deployable_id, solar_system_id
            FROM {_schema}.deployed
            WHERE corporation_id = $1 AND kind = 'control_tower' AND group_id = 365
                AND type_id > 0 AND deployable_id > 0 AND solar_system_id > 0 AND activate_at_ms <> $2
            ORDER BY deployable_id
            """);
        command.Parameters.AddWithValue((int)corporationId);
        command.Parameters.AddWithValue(long.MaxValue);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            result.Add((reader.GetInt32(0), reader.GetInt64(1), reader.GetInt32(2)));
        return result;
    }

    public async Task<IReadOnlyList<DeployedRecord>> ActiveFleetCynosAsync(
        long[] owners, long nowUnixMs, CancellationToken cancellationToken = default)
    {
        if (owners.Length == 0)
            return [];
        await using var command = _source.CreateCommand($"""
            SELECT {Columns} FROM {_schema}.deployed
            WHERE owner_id = ANY($1) AND expires_at_ms > $2
                AND kind IN ('cyno_field', 'mobile_cyno_beacon')
                AND activate_at_ms <= $2
            ORDER BY activate_at_ms DESC, deployable_id DESC
            """);
        command.Parameters.Add(new NpgsqlParameter { Value = owners });
        command.Parameters.Add(new NpgsqlParameter { Value = nowUnixMs });
        return await ReadAllAsync(command, cancellationToken);
    }

    /// <summary>The POS modules associated with a control tower, oldest first.</summary>
    public async Task<IReadOnlyList<DeployedRecord>> ByControlTowerAsync(long controlTowerId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        return await ByControlTowerAsync(connection, null, controlTowerId, cancellationToken);
    }

    /// <summary>The POS modules associated with a control tower, in a caller's transaction.</summary>
    public async Task<IReadOnlyList<DeployedRecord>> ByControlTowerAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        long controlTowerId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand($"SELECT {Columns} FROM {_schema}.deployed WHERE kind = 'starbase_module' AND control_tower_id = $1 ORDER BY deployable_id", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = controlTowerId });
        return await ReadAllAsync(command, cancellationToken);
    }

    /// <summary>What lies in a solar system, oldest first.</summary>
    public async Task<IReadOnlyList<DeployedRecord>> InSystemAsync(int solarSystemId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        return await InSystemAsync(connection, null, solarSystemId, cancellationToken);
    }

    public async Task<IReadOnlyList<DeployedRecord>> InSystemAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        int solarSystemId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"SELECT {Columns} FROM {_schema}.deployed WHERE solar_system_id = $1 ORDER BY deployable_id", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = solarSystemId });
        return await ReadAllAsync(command, cancellationToken);
    }

    /// <summary>What is due to go by <paramref name="nowMs"/>.</summary>
    public async Task<IReadOnlyList<DeployedRecord>> DueAsync(long nowMs, CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand($"SELECT {Columns} FROM {_schema}.deployed WHERE expires_at_ms <= $1 ORDER BY expires_at_ms, deployable_id");
        command.Parameters.Add(new NpgsqlParameter { Value = nowMs });
        return await ReadAllAsync(command, cancellationToken);
    }

    /// <summary>A control tower remains anchored through unanchoring until its deployed row is removed.</summary>
    public async Task<bool> HasAnchoredControlTowerAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        long[] ownerCorporationIds, long nowMs, CancellationToken cancellationToken = default)
    {
        if (ownerCorporationIds.Length == 0) return false;
        await using var command = new NpgsqlCommand(
            $"SELECT EXISTS(SELECT 1 FROM {_schema}.deployed WHERE kind = 'control_tower' AND corporation_id = ANY($1) AND activate_at_ms <= $2)",
            connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = ownerCorporationIds });
        command.Parameters.Add(new NpgsqlParameter { Value = nowMs });
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<IReadOnlySet<long>> AnchoredControlTowerOwnersAsync(NpgsqlConnection connection,
        NpgsqlTransaction? transaction, long[] ownerIds, long nowMs, CancellationToken cancellationToken = default)
    {
        var result = new HashSet<long>();
        if (ownerIds.Length == 0) return result;
        await using var command = new NpgsqlCommand(
            $"SELECT DISTINCT corporation_id FROM {_schema}.deployed WHERE kind = 'control_tower' AND corporation_id = ANY($1) AND activate_at_ms <= $2",
            connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = ownerIds });
        command.Parameters.Add(new NpgsqlParameter { Value = nowMs });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) result.Add(reader.GetInt32(0));
        return result;
    }

    private static async Task<IReadOnlyList<DeployedRecord>> ReadAllAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var list = new List<DeployedRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(Read(reader));
        }
        return list;
    }
}
