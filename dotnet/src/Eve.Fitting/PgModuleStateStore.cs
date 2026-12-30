using Eve.Data;
using Eve.Dogma;
using Npgsql;

namespace Eve.Fitting;

/// <summary>Whether the modules fitted to ships are online and what ships and modules have taken, in PostgreSQL, in the module's own schema (<c>fitting</c> unless told otherwise).</summary>
public sealed class PgModuleStateStore
{
    public const string DefaultSchema = "fitting";

    private readonly NpgsqlDataSource _source;
    private readonly string _schema;

    public PgModuleStateStore(NpgsqlDataSource source, string schema = DefaultSchema)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(schema, "^[a-z_][a-z0-9_]{0,62}$"))
        {
            throw new ArgumentException($"not a usable schema name: {schema}", nameof(schema));
        }
        _source = source;
        _schema = schema;
    }

    public static IReadOnlyList<Migration> MigrationSet() =>
    [
        .. Migrations.Embedded(typeof(PgModuleStateStore).Assembly, "Migrations"),
        new Migration("0003_absolute_damage", """
            ALTER TABLE ship_condition DROP CONSTRAINT ship_condition_damage_check;
            ALTER TABLE ship_condition ADD CONSTRAINT ship_condition_damage_nonnegative
                CHECK (damage >= 0 AND damage < 'Infinity'::double precision);
            ALTER TABLE ship_condition DROP CONSTRAINT ship_condition_shield_charge_check;
            ALTER TABLE ship_condition ADD CONSTRAINT ship_condition_shield_charge_finite
                CHECK (shield_charge <= 1 AND shield_charge > '-Infinity'::double precision);
            ALTER TABLE ship_condition DROP CONSTRAINT ship_condition_armor_damage_check;
            ALTER TABLE ship_condition ADD CONSTRAINT ship_condition_armor_damage_nonnegative
                CHECK (armor_damage >= 0 AND armor_damage < 'Infinity'::double precision);
            """),
        new Migration("0004_finite_condition_fractions", """
            ALTER TABLE ship_condition DROP CONSTRAINT ship_condition_charge_check;
            ALTER TABLE ship_condition DROP CONSTRAINT ship_condition_damage_nonnegative;
            ALTER TABLE ship_condition DROP CONSTRAINT ship_condition_shield_charge_finite;
            ALTER TABLE ship_condition DROP CONSTRAINT ship_condition_armor_damage_nonnegative;
            ALTER TABLE ship_condition ADD CONSTRAINT ship_condition_damage_finite
                CHECK (damage > '-Infinity'::double precision AND damage < 'Infinity'::double precision);
            ALTER TABLE ship_condition ADD CONSTRAINT ship_condition_charge_finite
                CHECK (charge > '-Infinity'::double precision AND charge < 'Infinity'::double precision);
            ALTER TABLE ship_condition ADD CONSTRAINT ship_condition_shield_charge_finite
                CHECK (shield_charge > '-Infinity'::double precision AND shield_charge < 'Infinity'::double precision);
            ALTER TABLE ship_condition ADD CONSTRAINT ship_condition_armor_damage_finite
                CHECK (armor_damage > '-Infinity'::double precision AND armor_damage < 'Infinity'::double precision);
            """),
        new Migration("0005_ship_condition_revision", """
            CREATE TABLE ship_condition_revision (
                item_id bigint PRIMARY KEY,
                revision bigint NOT NULL CHECK (revision > 0)
            );
            """)
    ];

    public static Task<IReadOnlyList<string>> MigrateAsync(NpgsqlDataSource source, string schema = DefaultSchema, CancellationToken cancellationToken = default) =>
        Migrations.ApplyAsync(source, schema, MigrationSet(), cancellationToken);

    private string WeaponBanksSql => $"SELECT master_module_id, slave_module_id FROM {_schema}.weapon_bank WHERE ship_id = $1 ORDER BY master_module_id, slave_module_id";
    private string ShipConditionSql => $"SELECT damage, charge, shield_charge, armor_damage, incapacitated FROM {_schema}.ship_condition WHERE item_id = $1";

    /// <summary>Reads the fitted modules, stored weapon banks, and ship condition in one database execution.</summary>
    public async Task<(
        IReadOnlyDictionary<long, ItemState> States,
        IReadOnlyDictionary<long, ModuleCondition> ModuleConditions,
        IReadOnlyDictionary<long, IReadOnlyList<long>> WeaponBanks,
        ShipCondition Condition)> ReadShipFittingAsync(long shipId, IEnumerable<long> fittedModuleIds, CancellationToken cancellationToken = default)
    {
        var ids = fittedModuleIds.Distinct().ToArray();
        var states = new Dictionary<long, ItemState>(ids.Length);
        var conditions = new Dictionary<long, ModuleCondition>();
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var batch = new NpgsqlBatch(connection);
        if (ids.Length != 0)
        {
            batch.BatchCommands.Add(new NpgsqlBatchCommand($"""
                SELECT requested.item_id, ms.state, mc.damage, mc.armor_damage, mc.shield_charge, mc.incapacitated
                FROM unnest($1::bigint[]) AS requested(item_id)
                LEFT JOIN {_schema}.module_state AS ms ON ms.item_id = requested.item_id
                LEFT JOIN {_schema}.module_condition AS mc ON mc.item_id = requested.item_id
                """)
            {
                Parameters = { new() { Value = ids } },
            });
        }
        batch.BatchCommands.Add(new NpgsqlBatchCommand(WeaponBanksSql) { Parameters = { new() { Value = shipId } } });
        batch.BatchCommands.Add(new NpgsqlBatchCommand(ShipConditionSql) { Parameters = { new() { Value = shipId } } });

        await using var reader = await batch.ExecuteReaderAsync(cancellationToken);
        if (ids.Length != 0)
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var id = reader.GetInt64(0);
                states.Add(id, reader.IsDBNull(1) ? ItemState.Offline : (ItemState)reader.GetInt16(1));
                if (!reader.IsDBNull(2))
                    conditions.Add(id, ReadModuleCondition(reader, 2));
            }
            await reader.NextResultAsync(cancellationToken);
        }
        var banks = await ReadWeaponBanksAsync(reader, cancellationToken);
        await reader.NextResultAsync(cancellationToken);
        var condition = await ReadShipConditionAsync(reader, cancellationToken);
        return (states, conditions, banks, condition);
    }

    private static async Task<IReadOnlyDictionary<long, IReadOnlyList<long>>> ReadWeaponBanksAsync(
        NpgsqlDataReader reader, CancellationToken cancellationToken)
    {
        var banks = new SortedDictionary<long, List<long>>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var master = reader.GetInt64(0);
            if (!banks.TryGetValue(master, out var slaves))
                banks.Add(master, slaves = []);
            slaves.Add(reader.GetInt64(1));
        }
        return banks.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<long>)pair.Value);
    }

    private static async Task<ShipCondition> ReadShipConditionAsync(NpgsqlDataReader reader, CancellationToken cancellationToken)
    {
        return await reader.ReadAsync(cancellationToken)
            ? new ShipCondition(reader.GetDouble(0), reader.GetDouble(1), reader.GetDouble(2), reader.GetDouble(3), reader.GetBoolean(4))
            : ShipCondition.Full;
    }

    private static ModuleCondition ReadModuleCondition(NpgsqlDataReader reader, int offset) =>
        new(reader.GetDouble(offset), reader.GetDouble(offset + 1), reader.GetDouble(offset + 2), reader.GetBoolean(offset + 3));

    /// <summary>Reads one ship's weapon groups in stable master and slave id order.</summary>
    public async Task<IReadOnlyDictionary<long, IReadOnlyList<long>>> WeaponBanksAsync(long shipId, CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand(WeaponBanksSql);
        command.Parameters.Add(new NpgsqlParameter { Value = shipId });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await ReadWeaponBanksAsync(reader, cancellationToken);
    }

    public async Task CopyFittingAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long shipId,
        IReadOnlyDictionary<long, long> copies, CancellationToken cancellationToken)
    {
        await Sql.ExecuteAsync(connection, transaction, "SELECT pg_advisory_xact_lock($1)", cancellationToken, shipId);
        var originals = copies.Keys.ToArray();
        var duplicates = copies.Values.ToArray();
        await Sql.ExecuteAsync(connection, transaction, $"""
            INSERT INTO {_schema}.module_state (item_id, state)
            SELECT c.new_id, m.state FROM {_schema}.module_state m
            JOIN unnest($1::bigint[], $2::bigint[]) c(old_id, new_id) ON c.old_id=m.item_id
            """, cancellationToken, originals, duplicates);
        await Sql.ExecuteAsync(connection, transaction, $"""
            WITH copied AS (SELECT * FROM unnest($1::bigint[], $2::bigint[]) AS c(old_id, new_id))
            INSERT INTO {_schema}.weapon_bank (ship_id, master_module_id, slave_module_id)
            SELECT $3, master.new_id, slave.new_id FROM {_schema}.weapon_bank b
            JOIN copied master ON master.old_id=b.master_module_id
            JOIN copied slave ON slave.old_id=b.slave_module_id WHERE b.ship_id=$4
            """, cancellationToken, originals, duplicates, copies[shipId], shipId);
    }

    /// <summary>Moves one fitted module's online state, damage and weapon-bank membership to its replacement item ID.</summary>
    public async Task CopyMutationItemStateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long shipId,
        int flag,
        long oldItemId,
        long newItemId,
        CancellationToken cancellationToken)
    {
        var fitted = Slots.IsSlotFlag(flag);
        await Sql.ExecuteAsync(connection, transaction, "SELECT pg_advisory_xact_lock($1)", cancellationToken, shipId);
        if (fitted)
        {
            await Sql.ExecuteAsync(connection, transaction, $"""
                INSERT INTO {_schema}.module_state (item_id, state)
                SELECT $2, state FROM {_schema}.module_state WHERE item_id = $1
                ON CONFLICT (item_id) DO UPDATE SET state = EXCLUDED.state
                """, cancellationToken, oldItemId, newItemId);
            await Sql.ExecuteAsync(connection, transaction, $"""
                UPDATE {_schema}.weapon_bank
                SET master_module_id = CASE WHEN master_module_id = $2 THEN $3 ELSE master_module_id END,
                    slave_module_id = CASE WHEN slave_module_id = $2 THEN $3 ELSE slave_module_id END
                WHERE ship_id = $1 AND (master_module_id = $2 OR slave_module_id = $2)
                """, cancellationToken, shipId, oldItemId, newItemId);
        }
        await Sql.ExecuteAsync(connection, transaction, $"""
            INSERT INTO {_schema}.module_condition (item_id, damage, shield_charge, armor_damage, incapacitated)
            SELECT $2, damage, shield_charge, armor_damage, incapacitated
            FROM {_schema}.module_condition WHERE item_id = $1
            ON CONFLICT (item_id) DO UPDATE SET
                damage = EXCLUDED.damage, shield_charge = EXCLUDED.shield_charge,
                armor_damage = EXCLUDED.armor_damage, incapacitated = EXCLUDED.incapacitated
            """, cancellationToken, oldItemId, newItemId);
    }

    /// <summary>Serializes changes to one ship's banks and commits the replacement together.</summary>
    public async Task<IReadOnlyDictionary<long, IReadOnlyList<long>>> UpdateWeaponBanksAsync(
        long shipId,
        Func<IReadOnlyDictionary<long, IReadOnlyList<long>>, IReadOnlyDictionary<long, IReadOnlyList<long>>> update,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var gate = new NpgsqlCommand("SELECT pg_advisory_xact_lock($1)", connection, transaction))
        {
            gate.Parameters.Add(new NpgsqlParameter { Value = shipId });
            await gate.ExecuteNonQueryAsync(cancellationToken);
        }

        var current = await WeaponBanksAsync(connection, transaction, shipId, cancellationToken);
        var next = update(current);
        await using (var delete = new NpgsqlCommand($"DELETE FROM {_schema}.weapon_bank WHERE ship_id = $1", connection, transaction))
        {
            delete.Parameters.Add(new NpgsqlParameter { Value = shipId });
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }
        await InsertBanksAsync(connection, transaction, shipId, next, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return next;
    }

    /// <summary>Removes a module that leaves a ship's fitting and promotes its first remaining slave if it was a bank master.</summary>
    public async Task RemoveFromWeaponBanksAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long shipId, long moduleId, CancellationToken cancellationToken = default)
    {
        await using (var gate = new NpgsqlCommand("SELECT pg_advisory_xact_lock($1)", connection, transaction))
        {
            gate.Parameters.Add(new NpgsqlParameter { Value = shipId });
            await gate.ExecuteNonQueryAsync(cancellationToken);
        }
        var current = await WeaponBanksAsync(connection, transaction, shipId, cancellationToken);
        if (!current.Any(bank => bank.Key == moduleId || bank.Value.Contains(moduleId)))
            return;
        var next = new SortedDictionary<long, IReadOnlyList<long>>();
        foreach (var (master, slaves) in current)
        {
            if (master == moduleId)
            {
                var members = slaves.Where(id => id != moduleId).ToArray();
                if (members.Length > 1)
                    next[members[0]] = members[1..];
            }
            else
            {
                var remaining = slaves.Where(id => id != moduleId).ToArray();
                if (remaining.Length > 0)
                    next[master] = remaining;
            }
        }
        await using (var delete = new NpgsqlCommand($"DELETE FROM {_schema}.weapon_bank WHERE ship_id = $1", connection, transaction))
        {
            delete.Parameters.Add(new NpgsqlParameter { Value = shipId });
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }
        await InsertBanksAsync(connection, transaction, shipId, next, cancellationToken);
    }

    private async Task InsertBanksAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long shipId,
        IReadOnlyDictionary<long, IReadOnlyList<long>> banks, CancellationToken cancellationToken)
    {
        var pairs = banks.SelectMany(bank => bank.Value.Select(slave => (Master: bank.Key, Slave: slave))).ToArray();
        if (pairs.Length == 0) return;
        await Sql.ExecuteAsync(connection, transaction, $"""
            INSERT INTO {_schema}.weapon_bank (ship_id, master_module_id, slave_module_id)
            SELECT $1, master, slave FROM unnest($2::bigint[], $3::bigint[]) AS bank(master, slave)
            ORDER BY master, slave
            """, cancellationToken, shipId, pairs.Select(pair => pair.Master).ToArray(), pairs.Select(pair => pair.Slave).ToArray());
    }

    private async Task<IReadOnlyDictionary<long, IReadOnlyList<long>>> WeaponBanksAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long shipId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(WeaponBanksSql, connection, transaction)
        {
            Parameters = { new() { Value = shipId } },
        };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await ReadWeaponBanksAsync(reader, cancellationToken);
    }

    /// <summary>Sets how far a module is switched on, inside the caller's transaction. Offline is the absence of a row.</summary>
    public async Task SetAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long itemId, ItemState state, CancellationToken cancellationToken = default)
    {
        await using var command = state == ItemState.Offline
            ? new NpgsqlCommand($"DELETE FROM {_schema}.module_state WHERE item_id = $1", connection, transaction) { Parameters = { new() { Value = itemId } } }
            : new NpgsqlCommand(
                $"INSERT INTO {_schema}.module_state (item_id, state) VALUES ($1, $2) ON CONFLICT (item_id) DO UPDATE SET state = EXCLUDED.state", connection, transaction)
            {
                Parameters = { new() { Value = itemId }, new() { Value = (short)state } },
            };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Reads one module's online state inside the caller's transaction.</summary>
    public async Task<ItemState> StateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long itemId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand($"SELECT state FROM {_schema}.module_state WHERE item_id = $1", connection, transaction);
        command.Parameters.AddWithValue(itemId);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is short state ? (ItemState)state : ItemState.Offline;
    }

    /// <summary>How far each of these modules is switched on (a module with no row is offline).</summary>
    public async Task<IReadOnlyDictionary<long, ItemState>> StatesAsync(IEnumerable<long> itemIds, CancellationToken cancellationToken = default)
    {
        var ids = itemIds.Distinct().ToArray();
        var states = ids.ToDictionary(id => id, _ => ItemState.Offline);
        if (ids.Length == 0)
        {
            return states;
        }
        await using var command = _source.CreateCommand($"SELECT item_id, state FROM {_schema}.module_state WHERE item_id = ANY($1)");
        command.Parameters.Add(new NpgsqlParameter { Value = ids });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            states[reader.GetInt64(0)] = (ItemState)reader.GetInt16(1);
        }
        return states;
    }

    /// <summary>What a ship has taken (a ship with no row has taken nothing).</summary>
    public async Task<ShipCondition> ShipConditionAsync(long shipId, CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand(ShipConditionSql);
        command.Parameters.Add(new NpgsqlParameter { Value = shipId });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await ReadShipConditionAsync(reader, cancellationToken);
    }

    /// <summary>Keeps what a ship has taken. A ship that has taken nothing has no row.</summary>
    public async Task SetShipConditionAsync(long shipId, ShipCondition condition, CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await SetShipConditionAsync(connection, transaction, shipId, condition, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task SetShipConditionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long shipId,
        ShipCondition condition,
        CancellationToken cancellationToken = default)
    {
        await using (var revision = new NpgsqlCommand($"INSERT INTO {_schema}.ship_condition_revision (item_id, revision) VALUES ($1, 1) ON CONFLICT (item_id) DO UPDATE SET revision = {_schema}.ship_condition_revision.revision + 1", connection, transaction))
        {
            revision.Parameters.Add(new NpgsqlParameter { Value = shipId });
            await revision.ExecuteNonQueryAsync(cancellationToken);
        }
        await WriteShipConditionAsync(connection, transaction, shipId, condition, cancellationToken);
    }

    /// <summary>Revision zero denotes a ship with no previous writes, even when its condition row is absent.</summary>
    public async Task<long> ShipConditionRevisionAsync(long shipId, CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand($"SELECT COALESCE((SELECT revision FROM {_schema}.ship_condition_revision WHERE item_id = $1), 0)");
        command.Parameters.Add(new NpgsqlParameter { Value = shipId });
        return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    /// <summary>Writes only if no condition writer has committed since the supplied revision.</summary>
    public async Task<bool> TrySetShipConditionAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long shipId, long expectedRevision, ShipCondition condition, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand($"INSERT INTO {_schema}.ship_condition_revision (item_id, revision) SELECT $1, 1 WHERE $2 = 0 OR EXISTS (SELECT 1 FROM {_schema}.ship_condition_revision WHERE item_id = $1) ON CONFLICT (item_id) DO UPDATE SET revision = {_schema}.ship_condition_revision.revision + 1 WHERE {_schema}.ship_condition_revision.revision = $2 RETURNING revision", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = shipId });
        command.Parameters.Add(new NpgsqlParameter { Value = expectedRevision });
        if (await command.ExecuteScalarAsync(cancellationToken) is null) return false;
        await WriteShipConditionAsync(connection, transaction, shipId, condition, cancellationToken);
        return true;
    }

    private async Task WriteShipConditionAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long shipId, ShipCondition condition, CancellationToken cancellationToken)
    {
        var sql = condition == ShipCondition.Full
            ? $"DELETE FROM {_schema}.ship_condition WHERE item_id = $1"
            : $"INSERT INTO {_schema}.ship_condition (item_id, damage, charge, shield_charge, armor_damage, incapacitated) VALUES ($1, $2, $3, $4, $5, $6) " +
              "ON CONFLICT (item_id) DO UPDATE SET damage = EXCLUDED.damage, charge = EXCLUDED.charge, shield_charge = EXCLUDED.shield_charge, armor_damage = EXCLUDED.armor_damage, incapacitated = EXCLUDED.incapacitated";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = shipId });
        if (condition != ShipCondition.Full)
        {
            foreach (var value in new object[]
            {
                FiniteOrDefault(condition.Damage, 0),
                FiniteOrDefault(condition.Charge, 1),
                FiniteOrDefault(condition.ShieldCharge, 1),
                FiniteOrDefault(condition.ArmorDamage, 0),
                condition.Incapacitated,
            })
            {
                command.Parameters.Add(new NpgsqlParameter { Value = value });
            }
        }
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static double FiniteNonNegative(double value) => double.IsFinite(value) ? Math.Max(0, value) : 0;

    private static double FiniteAtMostOne(double value) => double.IsFinite(value) ? Math.Min(1, value) : 0;

    private static double FiniteOrDefault(double value, double fallback) => double.IsFinite(value) ? value : fallback;

    private static double Clamp(double fraction) => Math.Clamp(fraction, 0, 1);

    /// <summary>What a ship has taken, read inside the caller's transaction (a repair reads and writes in one transaction).</summary>
    public async Task<ShipCondition> ShipConditionAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long shipId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(ShipConditionSql, connection, transaction)
        {
            Parameters = { new() { Value = shipId } },
        };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await ReadShipConditionAsync(reader, cancellationToken);
    }

    /// <summary>What each of these modules has taken, read inside the caller's transaction.</summary>
    public async Task<IReadOnlyDictionary<long, ModuleCondition>> ModuleConditionsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, IEnumerable<long> itemIds, CancellationToken cancellationToken = default)
    {
        var ids = itemIds.Distinct().ToArray();
        var conditions = new Dictionary<long, ModuleCondition>();
        if (ids.Length == 0)
        {
            return conditions;
        }
        await using var command = new NpgsqlCommand($"SELECT item_id, damage, armor_damage, shield_charge, incapacitated FROM {_schema}.module_condition WHERE item_id = ANY($1)", connection, transaction)
        {
            Parameters = { new() { Value = ids } },
        };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            conditions[reader.GetInt64(0)] = ReadModuleCondition(reader, 1);
        }
        return conditions;
    }

    /// <summary>Keeps what modules have taken, inside the caller's transaction. A module that is as nobody touched it has no row.</summary>
    public async Task SetModuleConditionsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, IReadOnlyDictionary<long, ModuleCondition> conditions, CancellationToken cancellationToken = default)
    {
        foreach (var (itemId, condition) in conditions)
        {
            var sql = condition == ModuleCondition.Untouched
                ? $"DELETE FROM {_schema}.module_condition WHERE item_id = $1"
                : $"INSERT INTO {_schema}.module_condition (item_id, damage, shield_charge, armor_damage, incapacitated) VALUES ($1, $2, $3, $4, $5) " +
                  "ON CONFLICT (item_id) DO UPDATE SET damage = EXCLUDED.damage, shield_charge = EXCLUDED.shield_charge, armor_damage = EXCLUDED.armor_damage, incapacitated = EXCLUDED.incapacitated";
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.Add(new NpgsqlParameter { Value = itemId });
            if (condition != ModuleCondition.Untouched)
            {
                foreach (var value in new object[] { Clamp(condition.Damage), Clamp(condition.ShieldCharge), Clamp(condition.ArmorDamage), condition.Incapacitated })
                {
                    command.Parameters.Add(new NpgsqlParameter { Value = value });
                }
            }
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    /// <summary>What each of these modules has taken (a module with no row was never damaged or mended).</summary>
    public async Task<IReadOnlyDictionary<long, ModuleCondition>> ModuleConditionsAsync(IEnumerable<long> itemIds, CancellationToken cancellationToken = default)
    {
        var ids = itemIds.Distinct().ToArray();
        var conditions = new Dictionary<long, ModuleCondition>();
        if (ids.Length == 0)
        {
            return conditions;
        }
        await using var command = _source.CreateCommand($"SELECT item_id, damage, armor_damage, shield_charge, incapacitated FROM {_schema}.module_condition WHERE item_id = ANY($1)");
        command.Parameters.Add(new NpgsqlParameter { Value = ids });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            conditions[reader.GetInt64(0)] = ReadModuleCondition(reader, 1);
        }
        return conditions;
    }

    /// <summary>Keeps what modules have taken. A module that is as nobody touched it has no row.</summary>
    public async Task SetModuleConditionsAsync(IReadOnlyDictionary<long, ModuleCondition> conditions, CancellationToken cancellationToken = default)
    {
        foreach (var (itemId, condition) in conditions)
        {
            await using var command = condition == ModuleCondition.Untouched
                ? _source.CreateCommand($"DELETE FROM {_schema}.module_condition WHERE item_id = $1")
                : _source.CreateCommand(
                    $"INSERT INTO {_schema}.module_condition (item_id, damage, shield_charge, armor_damage, incapacitated) VALUES ($1, $2, $3, $4, $5) " +
                    "ON CONFLICT (item_id) DO UPDATE SET damage = EXCLUDED.damage, shield_charge = EXCLUDED.shield_charge, armor_damage = EXCLUDED.armor_damage, incapacitated = EXCLUDED.incapacitated");
            command.Parameters.Add(new NpgsqlParameter { Value = itemId });
            if (condition != ModuleCondition.Untouched)
            {
                foreach (var value in new object[] { Clamp(condition.Damage), Clamp(condition.ShieldCharge), Clamp(condition.ArmorDamage), condition.Incapacitated })
                {
                    command.Parameters.Add(new NpgsqlParameter { Value = value });
                }
            }
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }
}
