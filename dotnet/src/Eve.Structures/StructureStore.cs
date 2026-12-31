using System.Globalization;
using System.Text.Json.Nodes;
using Eve.Data;
using Npgsql;

namespace Eve.Structures;

public sealed record StructureRecord(
    StructureSnapshot Snapshot, int TypeId, int SolarSystemId, double X, double Y, double Z, double Yaw, long OwnerCorporationId, long AllianceId,
    string Name, string Bio, long ProfileId, JsonObject Doc, long Version);

public sealed record StructureRenamed(long StructureId);

public sealed record StructureServiceFuelCycle(int ServiceId, int State, long OnlineSinceMs, long NextFuelCycleMs);

/// <summary>A structure that is about to be anchored (a fresh row in the Unanchored state).</summary>
public sealed record NewStructure(
    long StructureId, int TypeId, int SolarSystemId, double X, double Y, double Z, double Yaw, long OwnerCorporationId, long AllianceId, string Name, string Bio,
    long ProfileId = 0, int ReinforceWeekday = StructureTimes.DefaultReinforceWeekday, int ReinforceHour = StructureTimes.DefaultReinforceHour,
    long AnchoringMs = StructureTimes.AnchoringMs, int? JumpBridgeDestinationId = null, long JumpBridgeCapacitorStartsMs = 0);

/// <summary>
/// caller's connection and transaction, so a change, its event and its deadline job commit together (FOUNDATIONS rule 1). <see cref="ReadLegacyTableAsync"/> gives the directory
/// read models the row shape EVE.js kept in the game store's <c>structures</c> table; <see cref="ImportAsync"/> copies those rows in once.
/// </summary>
public sealed partial class StructureStore
{
    public const string DefaultSchema = "structures";
    public const string RenamedTopic = "structure.renamed";

    private const string StructureColumns =
        "s.structure_id, s.type_id, s.solar_system_id, s.x, s.y, s.z, s.yaw, s.owner_corporation_id, s.alliance_id, s.name, s.bio, s.profile_id, s.state, s.state_started_ms, " +
        "s.state_ends_ms, s.timer_paused_ms, s.upkeep, s.core_installed, s.reinforce_weekday, s.reinforce_hour, s.fight_weekday, s.fight_hour, s.pending_weekday, " +
        "s.pending_hour, s.pending_effective_ms, s.unanchor_ends_ms, s.low_power_since_ms, s.destroyed_ms, s.doc::text, s.version, ";
    private const string Columns = StructureColumns +
        "(SELECT count(*) FROM {schema}.structure_services v WHERE v.structure_id = s.structure_id AND v.state = 1), s.anchoring_ms, s.abandon_at_ms";

    /// <summary>Fields of the legacy record that a column of the table carries (EVE.js names); the rest of the record is kept in <c>doc</c>.</summary>
    private static readonly string[] ColumnFields =
    [
        "structureID", "itemID", "typeID", "solarSystemID", "ownerCorpID", "corporationID", "allianceID", "itemName", "name", "structureName", "position", "yaw", "profileID",
        "state", "upkeepState", "stateStartedAt", "stateEndsAt", "timerPausedAt", "hasQuantumCore", "reinforceWeekday", "reinforceHour", "nextReinforceWeekday",
        "nextReinforceHour", "nextReinforceApply", "unanchoring", "destroyedAt", "abandonAt", "services", "serviceStates", "description",
    ];

    private readonly NpgsqlDataSource _source;
    private readonly string _schema;

    public StructureStore(NpgsqlDataSource source, string schema = DefaultSchema)
    {
        _source = source;
        _schema = Sql.CheckSchema(schema);
    }

    public string Schema => _schema;

    public const int AnsiblexJumpBridgeTypeId = 35_841;

    public static int JumpBridgeDestination(JsonObject document)
    {
        var flags = document["devFlags"] as JsonObject;
        var destination = Integer(flags?["destinationSolarsystemID"]);
        if (destination <= 0)
            destination = Integer(flags?["sovereigntyJumpBridgeDestinationSolarsystemID"]);
        return destination is > 0 and <= int.MaxValue ? (int)destination : 0;
    }

    /// <summary>A new id for a structure that has no inventory item (a pirate FOB). shortcut: the sequence starts far above the item ids (item_ids from 1990000000), so the two never meet.</summary>
    public async Task<long> NextFobIdAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken = default)
    {
        await using var command = Sql.Command(connection, transaction, Q("SELECT nextval('{schema}.fob_ids')"));
        return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public static IReadOnlyList<Migration> MigrationSet() =>
    [
        .. Migrations.Embedded(typeof(StructureStore).Assembly, "Migrations"),
        new Migration("0004_service_fuel_cycle", """
            ALTER TABLE structure_services ADD COLUMN next_fuel_cycle_ms bigint NOT NULL DEFAULT 0;
            UPDATE structure_services SET next_fuel_cycle_ms = online_since_ms + 3600000 WHERE state = 1 AND online_since_ms > 0;
            """),
        new Migration("0008_structure_service_module_fuel", """
            CREATE TABLE structure_service_module_fuel (
                structure_id bigint NOT NULL REFERENCES structures(structure_id) ON DELETE CASCADE,
                module_id bigint NOT NULL,
                module_type_id integer NOT NULL,
                service_ids integer[] NOT NULL CHECK (cardinality(service_ids) > 0),
                online_since_ms bigint NOT NULL CHECK (online_since_ms > 0),
                next_fuel_cycle_ms bigint NOT NULL CHECK (next_fuel_cycle_ms > 0),
                fuel_remainder double precision NOT NULL DEFAULT 0 CHECK (fuel_remainder >= 0 AND fuel_remainder < 1),
                PRIMARY KEY (structure_id, module_id)
            );
            CREATE INDEX structure_service_module_fuel_due
                ON structure_service_module_fuel (next_fuel_cycle_ms);
            """),
    ];

    public static Task<IReadOnlyList<string>> MigrateAsync(NpgsqlDataSource source, string schema = DefaultSchema, CancellationToken cancellationToken = default) =>
        Migrations.ApplyAsync(source, schema, MigrationSet(), cancellationToken);

    private string Q(string text) => Sql.In(_schema, text);

    // ---- reading --------------------------------------------------------------------------------------------------------------------------------

    /// <summary>The structure, or null. With <paramref name="forUpdate"/> the row is locked until the transaction ends (the timeline of one structure is changed one event at a time).</summary>
    public async Task<StructureRecord?> GetAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, long structureId, bool forUpdate, CancellationToken cancellationToken = default)
    {
        // the lock is on the structure row only: the service count is a plain subquery
        await using var command = Sql.Command(connection, transaction,
            Q($"SELECT {Columns} FROM {{schema}}.structures s WHERE s.structure_id = $1{(forUpdate ? " FOR UPDATE OF s" : "")}"), structureId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    public async Task<StructureRecord?> GetAsync(long structureId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        return await GetAsync(connection, null, structureId, false, cancellationToken);
    }

    public async Task<IReadOnlyList<StructureRecord>> GetManyAsync(long[] ids, CancellationToken token)
    {
        if (ids.Length == 0) return [];
        await using var connection = await _source.OpenConnectionAsync(token);
        await using var command = Sql.Command(connection, null,
            Q($"SELECT {Columns} FROM {{schema}}.structures s WHERE s.structure_id = ANY($1)"), ids);
        var records = new List<StructureRecord>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) records.Add(Read(reader));
        return records;
    }

    /// <summary>Every structure that is not gone, by id.</summary>
    /// <summary>Whether an owner has a live deployed structure of one of the supplied eligible SDE types.</summary>
    public async Task<bool> HasEligibleStructureAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        long[] ownerIds, int[] eligibleTypeIds, CancellationToken cancellationToken = default)
    {
        if (ownerIds.Length == 0 || eligibleTypeIds.Length == 0) return false;
        await using var command = Sql.Command(connection, transaction,
            Q("SELECT EXISTS(SELECT 1 FROM {schema}.structures WHERE owner_corporation_id = ANY($1) AND type_id = ANY($2) AND destroyed_ms = 0 AND state <> 1)"),
            ownerIds, eligibleTypeIds);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<IReadOnlySet<long>> EligibleStructureOwnersAsync(NpgsqlConnection connection,
        NpgsqlTransaction? transaction, long[] ownerIds, int[] eligibleTypeIds, CancellationToken cancellationToken = default)
    {
        var result = new HashSet<long>();
        if (ownerIds.Length == 0 || eligibleTypeIds.Length == 0) return result;
        await using var command = Sql.Command(connection, transaction,
            Q("SELECT DISTINCT owner_corporation_id FROM {schema}.structures WHERE owner_corporation_id = ANY($1) AND type_id = ANY($2) AND destroyed_ms = 0 AND state <> 1"),
            ownerIds, eligibleTypeIds);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) result.Add(reader.GetInt64(0));
        return result;
    }

    public async Task<IReadOnlyList<StructureRecord>> ListAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, bool includeGone, CancellationToken cancellationToken = default)
    {
        await using var command = Sql.Command(connection, transaction,
            Q($"SELECT {Columns} FROM {{schema}}.structures s {(includeGone ? "" : "WHERE s.destroyed_ms = 0 ")}ORDER BY s.structure_id"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var list = new List<StructureRecord>();
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(Read(reader));
        }
        return list;
    }

    public async Task<JsonObject> ReadWarHeadquartersCandidatesAsync(
        long[] ownerCorporations, long? structureId, CancellationToken token)
    {
        var rows = new JsonObject();
        if (ownerCorporations.Length == 0) return rows;
        var byId = structureId.HasValue ? " AND structure_id=$2" : "";
        await using var command = _source.CreateCommand(Q($$"""
            SELECT structure_id, type_id, solar_system_id, owner_corporation_id,
                   COALESCE(NULLIF(name, ''), doc->>'itemName', doc->>'name', ''), upkeep,
                   doc->'ownerID', doc->'inSpace'
            FROM {schema}.structures
            WHERE owner_corporation_id=ANY($1) AND destroyed_ms=0 AND state <> 1{{byId}}
            ORDER BY structure_id
            """));
        command.Parameters.AddWithValue(ownerCorporations);
        if (structureId is { } id) command.Parameters.AddWithValue(id);
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            var candidateId = reader.GetInt64(0);
            rows[candidateId.ToString(CultureInfo.InvariantCulture)] = new JsonObject
            {
                ["structureID"] = candidateId,
                ["typeID"] = reader.GetInt32(1),
                ["solarSystemID"] = reader.GetInt32(2),
                ["ownerCorpID"] = reader.GetInt64(3),
                ["itemName"] = reader.GetString(4),
                ["upkeepState"] = reader.GetInt16(5),
                ["ownerID"] = reader.IsDBNull(6) ? null : JsonNode.Parse(reader.GetString(6)),
                ["inSpace"] = reader.IsDBNull(7) ? null : JsonNode.Parse(reader.GetString(7)),
            };
        }
        return rows;
    }

    /// <summary>Reads the public name and type of deployed structures without loading service state.</summary>
    public async Task<IReadOnlyList<(long Id, int TypeId, string Name)>> SearchNamesAsync(
        CancellationToken cancellationToken = default, IReadOnlyList<long>? structureIds = null)
    {
        if (structureIds is { Count: 0 })
            return [];

        var sql = Q("""
            SELECT structure_id, type_id, COALESCE(NULLIF(name, ''), doc->>'itemName', doc->>'name', '')
            FROM {schema}.structures
            WHERE destroyed_ms = 0 AND structure_id > 0 AND type_id > 0 AND solar_system_id > 0 AND owner_corporation_id > 0
            """);
        await using var command = _source.CreateCommand(structureIds is null ? sql : sql + " AND structure_id = ANY($1)");
        if (structureIds is not null)
            command.Parameters.AddWithValue(structureIds.ToArray());
        var result = new List<(long Id, int TypeId, string Name)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            result.Add((reader.GetInt64(0), reader.GetInt32(1), reader.GetString(2)));
        return result;
    }

    public async Task<IReadOnlyList<int>> ActiveSystemsForProfileAsync(
        long corporationId, long profileId, bool isDefault, CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var command = Sql.Command(connection, null, Q("""
            SELECT DISTINCT solar_system_id FROM {schema}.structures
            WHERE owner_corporation_id = $1 AND destroyed_ms = 0
              AND (profile_id = $2 OR ($3 AND profile_id = 0))
            """), corporationId, profileId, isDefault);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var systems = new List<int>();
        while (await reader.ReadAsync(cancellationToken))
            systems.Add(reader.GetInt32(0));
        return systems;
    }

    public async Task<IReadOnlyList<StructureRecord>> ListInSystemAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, int solarSystemId,
        CancellationToken cancellationToken = default)
    {
        await using var command = Sql.Command(connection, transaction,
            Q($"SELECT {Columns} FROM {{schema}}.structures s WHERE s.solar_system_id = $1 AND s.destroyed_ms = 0 ORDER BY s.structure_id"), solarSystemId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var list = new List<StructureRecord>();
        while (await reader.ReadAsync(cancellationToken))
            list.Add(Read(reader));
        return list;
    }

    public async Task<IReadOnlyDictionary<long, long>> ReadVersionsAsync(long[] structureIds, CancellationToken cancellationToken = default)
    {
        if (structureIds.Length == 0) return new Dictionary<long, long>();
        await using var command = _source.CreateCommand(Q("SELECT structure_id, version FROM {schema}.structures WHERE structure_id = ANY($1) AND destroyed_ms = 0"));
        command.Parameters.AddWithValue(structureIds);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var versions = new Dictionary<long, long>();
        while (await reader.ReadAsync(cancellationToken)) versions.Add(reader.GetInt64(0), reader.GetInt64(1));
        return versions;
    }

    public async Task<JsonObject> ReadMapInSystemAsync(int solarSystemId, CancellationToken cancellationToken)
    {
        await using var command = _source.CreateCommand(Q("""
            SELECT structure_id, type_id, owner_corporation_id, doc->>'ownerID',
                   COALESCE(NULLIF(name, ''), doc->>'itemName', doc->>'name', ''), x, y, z
            FROM {schema}.structures
            WHERE solar_system_id = $1 AND destroyed_ms = 0
            ORDER BY structure_id
            """));
        command.Parameters.Add(new NpgsqlParameter { Value = solarSystemId });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new JsonObject();
        while (await reader.ReadAsync(cancellationToken))
        {
            var id = reader.GetInt64(0);
            rows[id.ToString(CultureInfo.InvariantCulture)] = new JsonObject
            {
                ["structureID"] = id,
                ["typeID"] = reader.GetInt32(1),
                ["solarSystemID"] = solarSystemId,
                ["ownerCorpID"] = reader.GetInt64(2),
                ["ownerID"] = reader.IsDBNull(3) ? null : reader.GetString(3),
                ["itemName"] = reader.GetString(4),
                ["position"] = new JsonObject
                {
                    ["x"] = reader.GetDouble(5), ["y"] = reader.GetDouble(6), ["z"] = reader.GetDouble(7),
                },
            };
        }
        return rows;
    }

    private static StructureRecord Read(NpgsqlDataReader r)
    {
        var doc = JsonNode.Parse(r.GetString(28)) as JsonObject ?? new JsonObject();
        return new StructureRecord(
            new StructureSnapshot
            {
                StructureId = r.GetInt64(0),
                State = r.GetInt16(12),
                StateStartedMs = r.GetInt64(13),
                StateEndsMs = r.GetInt64(14),
                DeployStartedMs = Integer(doc["deployStartedAt"]),
                DeployEndsMs = Integer(doc["deployEndsAt"]),
                AnchoringMs = r.GetInt64(31),
                TimerPausedMs = r.GetInt64(15),
                Upkeep = r.GetInt16(16),
                CoreInstalled = r.GetBoolean(17),
                ReinforceWeekday = r.GetInt16(18),
                ReinforceHour = r.GetInt16(19),
                FightWeekday = r.GetInt16(20),
                FightHour = r.GetInt16(21),
                PendingWeekday = r.GetInt16(22),
                PendingHour = r.GetInt16(23),
                PendingEffectiveMs = r.GetInt64(24),
                UnanchorEndsMs = r.GetInt64(25),
                LowPowerSinceMs = r.GetInt64(26),
                DestroyedMs = r.GetInt64(27),
                OnlineServices = (int)r.GetInt64(30),
                AbandonAtMs = r.GetInt64(32),
            },
            r.GetInt32(1), r.GetInt32(2), r.GetDouble(3), r.GetDouble(4), r.GetDouble(5), r.GetDouble(6), r.GetInt64(7), r.GetInt64(8), r.GetString(9), r.GetString(10),
            r.GetInt64(11), doc, r.GetInt64(29));
    }

    public async Task<IReadOnlyDictionary<int, int>> ServicesAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, long structureId, CancellationToken cancellationToken = default)
    {
        await using var command = Sql.Command(connection, transaction, Q("SELECT service_id, state FROM {schema}.structure_services WHERE structure_id = $1 ORDER BY service_id"), structureId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var services = new Dictionary<int, int>();
        while (await reader.ReadAsync(cancellationToken))
        {
            services[reader.GetInt32(0)] = reader.GetInt16(1);
        }
        return services;
    }

    public async Task<IReadOnlyList<StructureServiceFuelCycle>> ServiceFuelCyclesAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, long structureId, CancellationToken cancellationToken = default)
    {
        await using var command = Sql.Command(connection, transaction,
            Q("SELECT service_id, state, online_since_ms, next_fuel_cycle_ms FROM {schema}.structure_services WHERE structure_id = $1 ORDER BY service_id"), structureId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var services = new List<StructureServiceFuelCycle>();
        while (await reader.ReadAsync(cancellationToken))
            services.Add(new(reader.GetInt32(0), reader.GetInt16(1), reader.GetInt64(2), reader.GetInt64(3)));
        return services;
    }

    /// <summary>Holds an online service open for an install transaction, allowing other installs to share the lock.</summary>
    public async Task<bool> LockOnlineServiceAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long structureId, int serviceId, CancellationToken cancellationToken = default) =>
        await Sql.ScalarAsync(connection, transaction,
            Q("SELECT 1 FROM {schema}.structure_services WHERE structure_id = $1 AND service_id = $2 AND state = 1 FOR SHARE"),
            cancellationToken, structureId, serviceId) is int;

    // ---- writing --------------------------------------------------------------------------------------------------------------------------------

    /// <summary>Inserts a fresh structure in the Unanchored state. Returns false when the id is taken.</summary>
    public async Task<bool> CreateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, NewStructure n, CancellationToken cancellationToken = default) =>
        await Sql.ExecuteAsync(connection, transaction, Q("""
            INSERT INTO {schema}.structures (structure_id, type_id, solar_system_id, x, y, z, yaw, owner_corporation_id, alliance_id, name, bio, profile_id, reinforce_weekday, reinforce_hour, anchoring_ms, doc)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15,
                (CASE WHEN $16 > 0 THEN jsonb_build_object('devFlags', jsonb_build_object('destinationSolarsystemID', $16)) ELSE '{}'::jsonb END)
                || CASE WHEN $17::bigint > 0 THEN jsonb_build_object('jumpBridgeCapacitor', jsonb_build_object('chargeGJ', 0, 'atMs', $17))
                        ELSE '{}'::jsonb END)
            ON CONFLICT (structure_id) DO NOTHING
            """), cancellationToken, n.StructureId, n.TypeId, n.SolarSystemId, n.X, n.Y, n.Z, n.Yaw, n.OwnerCorporationId, n.AllianceId, n.Name, n.Bio, n.ProfileId,
            (short)n.ReinforceWeekday, (short)n.ReinforceHour, n.AnchoringMs, n.JumpBridgeDestinationId ?? 0, n.JumpBridgeCapacitorStartsMs) > 0;

    public async Task<long> SaveJumpBridgeCapacitorAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long structureId,
        double chargeGJ, long atMs, CancellationToken token) =>
        (long)(await Sql.ScalarAsync(connection, transaction, Q("""
            UPDATE {schema}.structures
            SET doc = jsonb_set(doc, '{jumpBridgeCapacitor}', jsonb_build_object('chargeGJ', $2::double precision, 'atMs', $3::bigint)),
                version = version + 1
            WHERE structure_id = $1
            RETURNING version
            """), token, structureId, chargeGJ, atMs) ?? throw new InvalidOperationException("The locked Ansiblex is missing."));

    public Task SaveDamageAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long structureId,
        string checkpoint, CancellationToken token) =>
        Sql.ExecuteAsync(connection, transaction, Q("""
            UPDATE {schema}.structures SET doc = jsonb_set(doc, '{damageCheckpoint}', $2::text::jsonb)
            WHERE structure_id = $1
            """), token, structureId, checkpoint);

    /// <summary>Writes the timeline columns of a snapshot (the caller holds the row lock) and counts the version up.</summary>
    public async Task SaveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, StructureSnapshot s, CancellationToken cancellationToken = default) =>
        await Sql.ExecuteAsync(connection, transaction, Q("""
            UPDATE {schema}.structures SET state = $2, state_started_ms = $3, state_ends_ms = $4, timer_paused_ms = $5, upkeep = $6, core_installed = $7,
                doc = (CASE WHEN state <> $2 OR (state_ends_ms > 0 AND $4 = 0 AND state IN (110, 116)) OR $17 > 0
                            THEN doc - 'damageCheckpoint' ELSE doc END) - 'deployStartedAt' - 'deployEndsAt'
                    || CASE WHEN $21::bigint > 0 AND $17 = 0 THEN
                           jsonb_build_object('deployStartedAt', $20::bigint, 'deployEndsAt', $21::bigint)
                       ELSE '{}'::jsonb END,
                reinforce_weekday = $8, reinforce_hour = $9, fight_weekday = $10, fight_hour = $11, pending_weekday = $12, pending_hour = $13, pending_effective_ms = $14,
                unanchor_ends_ms = $15, low_power_since_ms = $16, destroyed_ms = $17, anchoring_ms = $18, abandon_at_ms = $19, version = version + 1
            WHERE structure_id = $1
            """), cancellationToken, s.StructureId, (short)s.State, s.StateStartedMs, s.StateEndsMs, s.TimerPausedMs, (short)s.Upkeep, s.CoreInstalled,
            (short)s.ReinforceWeekday, (short)s.ReinforceHour, (short)s.FightWeekday, (short)s.FightHour, (short)s.PendingWeekday, (short)s.PendingHour,
            s.PendingEffectiveMs, s.UnanchorEndsMs, s.LowPowerSinceMs, s.DestroyedMs, s.AnchoringMs, s.AbandonAtMs, s.DeployStartedMs, s.DeployEndsMs);

    /// <summary>Sets a service's state. An online service records <paramref name="nowMs"/> as the time it came online; an offline one holds 0.</summary>
    public async Task SetServiceAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long structureId, int serviceId, int state, long nowMs, CancellationToken cancellationToken = default, bool manageFuelCycle = true) =>
        await Sql.ExecuteAsync(connection, transaction, Q("""
            INSERT INTO {schema}.structure_services (structure_id, service_id, state, online_since_ms, next_fuel_cycle_ms)
            VALUES ($1, $2, $3, CASE WHEN $3 = 1 THEN $4::bigint ELSE 0 END, CASE WHEN $3 = 1 AND $6 THEN $4::bigint + $5 ELSE 0 END)
            ON CONFLICT (structure_id, service_id) DO UPDATE SET state = EXCLUDED.state, online_since_ms = EXCLUDED.online_since_ms, next_fuel_cycle_ms = EXCLUDED.next_fuel_cycle_ms
            """), cancellationToken, structureId, serviceId, (short)state, nowMs, StructureFuel.HourMs, manageFuelCycle);

    public async Task AdvanceFuelCycleAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long structureId, int serviceId, long elapsedCycles, CancellationToken cancellationToken = default) =>
        await Sql.ExecuteAsync(connection, transaction,
            Q("UPDATE {schema}.structure_services SET next_fuel_cycle_ms = next_fuel_cycle_ms + $3 WHERE structure_id = $1 AND service_id = $2 AND state = 1"),
            cancellationToken, structureId, serviceId, checked(elapsedCycles * StructureFuel.HourMs));

    public async Task InitializeFuelCyclesAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long structureId, long nowMs, CancellationToken cancellationToken = default) =>
        await Sql.ExecuteAsync(connection, transaction,
            Q("UPDATE {schema}.structure_services v SET next_fuel_cycle_ms = CASE WHEN online_since_ms > 0 THEN online_since_ms + $2 ELSE $3 END WHERE structure_id = $1 AND state = 1 AND next_fuel_cycle_ms <= 0 AND NOT EXISTS (SELECT 1 FROM {schema}.structure_service_module_fuel m WHERE m.structure_id = v.structure_id AND v.service_id = ANY(m.service_ids))"),
            cancellationToken, structureId, StructureFuel.HourMs, checked(nowMs + StructureFuel.HourMs));

    /// <summary>
    /// When the first online service of this kind in the system came online: 0 when it was online before the record existed, null when none is online in a
    /// structure that is not gone.
    /// </summary>
    public async Task<long?> OnlineSinceAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, int solarSystemId, int serviceId, CancellationToken cancellationToken = default) =>
        await Sql.ScalarAsync(connection, transaction, Q("""
            SELECT min(v.online_since_ms) FROM {schema}.structure_services v JOIN {schema}.structures s ON s.structure_id = v.structure_id
            WHERE s.solar_system_id = $1 AND s.destroyed_ms = 0 AND v.service_id = $2 AND v.state = 1
            """), cancellationToken, solarSystemId, serviceId) is long since ? since : null;

    /// <summary>Takes every online service of a structure offline (the fuel ran out). Returns how many were online.</summary>
    public async Task<int> TakeServicesOfflineAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long structureId, CancellationToken cancellationToken = default) =>
        await Sql.ExecuteAsync(connection, transaction, Q("UPDATE {schema}.structure_services SET state = 2, next_fuel_cycle_ms = 0 WHERE structure_id = $1 AND state = 1"), cancellationToken, structureId);

    public async Task SetDescriptionAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, long structureId, string description, CancellationToken cancellationToken = default) =>
        await Sql.ExecuteAsync(connection, transaction, Q("UPDATE {schema}.structures SET bio = $2, version = version + 1 WHERE structure_id = $1"), cancellationToken, structureId, description);

    /// <summary>Persists the legacy industry-facility tax settings on the authoritative structure record.</summary>
    public async Task<bool> SetIndustryTaxSettingsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long structureId,
        long ownerCorporationId,
        JsonObject settings,
        CancellationToken cancellationToken = default)
    {
        var record = await GetAsync(connection, transaction, structureId, true, cancellationToken);
        if (record is null || record.Snapshot.DestroyedMs > 0 ||
            record.OwnerCorporationId != ownerCorporationId || ownerCorporationId <= 0)
            return false;

        var doc = (JsonObject)record.Doc.DeepClone();
        doc["industryTaxSettings"] = settings.DeepClone();
        var corporationRate = settings["taxCorporation"];
        doc["industryTaxRate"] = corporationRate is JsonValue taxValue && taxValue.TryGetValue<decimal>(out var rate)
            ? Math.Max(0m, rate)
            : 0m;
        return await Sql.ExecuteAsync(connection, transaction, Q("""
            UPDATE {schema}.structures
               SET doc = $2::text::jsonb, version = version + 1
             WHERE structure_id = $1 AND owner_corporation_id = $3 AND destroyed_ms = 0
            """), cancellationToken, structureId, doc.ToJsonString(), ownerCorporationId) == 1;
    }

    public Task TransferOrbitalOwnerAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        StructureRecord record, long planetId, long newOwnerId, long allianceId, CancellationToken cancellationToken) =>
        TransferOwnerAsync(connection, transaction, record, newOwnerId, allianceId, cancellationToken, planetId);

    public async Task TransferOwnerAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        StructureRecord record, long newOwnerId, long allianceId, CancellationToken cancellationToken, long? planetId = null)
    {
        var doc = (JsonObject)record.Doc.DeepClone();
        if (planetId.HasValue)
            doc["planetID"] = planetId.Value;
        foreach (var field in new[] { "ownerID", "ownerCorpID", "ownerCorporationID", "corporationID" })
            if (doc.ContainsKey(field))
                doc[field] = newOwnerId;
        if (doc.ContainsKey("allianceID"))
            doc["allianceID"] = allianceId > 0 ? JsonValue.Create(allianceId) : null;

        if (await Sql.ExecuteAsync(connection, transaction, Q("""
            UPDATE {schema}.structures
            SET owner_corporation_id = $2, alliance_id = $3, doc = $4::jsonb, version = version + 1
            WHERE structure_id = $1 AND owner_corporation_id = $5 AND destroyed_ms = 0
            """), cancellationToken, record.Snapshot.StructureId, newOwnerId, allianceId, doc.ToJsonString(), record.OwnerCorporationId) != 1)
            throw new InvalidOperationException("The locked structure changed during its ownership transfer.");
    }

    /// <summary>Renames a structure that is not gone (EVE.js <c>renameStructureByID</c>: the name is the one the directory and the ball show).</summary>
    public async Task SetNameAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, long structureId, string name, CancellationToken cancellationToken = default) =>
        await Sql.ExecuteAsync(connection, transaction, Q("UPDATE {schema}.structures SET name = $2, version = version + 1 WHERE structure_id = $1 AND destroyed_ms = 0"), cancellationToken, structureId, name);

    public async Task SetProfileAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, IEnumerable<long> structureIds, long profileId, CancellationToken cancellationToken = default) =>
        await Sql.ExecuteAsync(connection, transaction,
            Q("UPDATE {schema}.structures SET profile_id = $2, version = version + 1 WHERE structure_id = ANY($1) AND destroyed_ms = 0"), cancellationToken, structureIds.ToArray(), profileId);

    // ---- the legacy record ------------------------------------------------------------------------------------------------------------------------

    public async Task<JsonObject?> ReadLegacyAsync(long structureId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        if (await GetAsync(connection, null, structureId, false, cancellationToken) is not { Snapshot.DestroyedMs: 0 } record)
            return null;
        return ToLegacy(record, await ServicesAsync(connection, null, structureId, cancellationToken));
    }

    /// <summary>
    /// <c>serviceStates</c>, <c>stateEndsAt</c> ...). The directory, profile and asset-safety read models read this shape.
    /// </summary>
    public Task<JsonObject> ReadLegacyTableAsync(CancellationToken cancellationToken = default) =>
        ReadLegacyTableAsync(includeGone: true, cancellationToken);

    public Task<JsonObject> ReadActiveLegacyTableAsync(CancellationToken cancellationToken = default) =>
        ReadLegacyTableAsync(includeGone: false, cancellationToken);

    public Task<JsonObject> ReadLegacyInSystemAsync(int solarSystemId, CancellationToken cancellationToken = default) =>
        ReadLegacyTableAsync(includeGone: false, cancellationToken, solarSystemId: solarSystemId);

    public Task<JsonObject> ReadLegacyByIdsAsync(long[] structureIds, CancellationToken cancellationToken = default) =>
        structureIds.Length == 0 ? Task.FromResult(new JsonObject())
        : ReadLegacyTableAsync(includeGone: false, cancellationToken, structureIds: structureIds);

    public async Task<(JsonObject Rows, IReadOnlyDictionary<long, long> Versions)> ReadLegacyByIdsWithVersionsAsync(
        long[] structureIds, CancellationToken cancellationToken = default)
    {
        var versions = new Dictionary<long, long>();
        var rows = structureIds.Length == 0 ? new JsonObject()
            : await ReadLegacyTableAsync(includeGone: false, cancellationToken, structureIds: structureIds, versions: versions);
        return (rows, versions);
    }

    private async Task<JsonObject> ReadLegacyTableAsync(bool includeGone, CancellationToken cancellationToken,
        int? solarSystemId = null, long[]? structureIds = null, Dictionary<long, long>? versions = null)
    {
        var where = includeGone ? "" : "WHERE s.destroyed_ms = 0";
        if (solarSystemId is not null) where += " AND s.solar_system_id = $1";
        else if (structureIds is not null) where += " AND s.structure_id = ANY($1)";
        await using var command = _source.CreateCommand(Q($$"""
            SELECT {{Columns}},
                   (SELECT jsonb_object_agg(v.service_id, v.state)::text FROM {schema}.structure_services v
                      WHERE v.structure_id = s.structure_id) AS service_states_json
            FROM {schema}.structures s
            {{where}}
            ORDER BY s.structure_id
            """));
        if (solarSystemId is { } system) command.Parameters.AddWithValue(system);
        else if (structureIds is not null) command.Parameters.AddWithValue(structureIds);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var servicesColumn = reader.GetOrdinal("service_states_json");
        var table = new JsonObject();
        while (await reader.ReadAsync(cancellationToken))
        {
            var record = Read(reader);
            versions?.Add(record.Snapshot.StructureId, record.Version);
            Dictionary<int, int> services = reader.IsDBNull(servicesColumn) ? []
                : System.Text.Json.JsonSerializer.Deserialize<Dictionary<int, int>>(reader.GetString(servicesColumn))!;
            table[record.Snapshot.StructureId.ToString(CultureInfo.InvariantCulture)] = ToLegacy(record, services);
        }
        return table;
    }

    /// <summary>Reads the requested deployed structures for home station resolution, which uses no service state.</summary>
    public async Task<IReadOnlyDictionary<long, JsonObject>> ReadHomeStationRowsAsync(long[] structureIds, CancellationToken cancellationToken = default)
    {
        var rows = new Dictionary<long, JsonObject>();
        if (structureIds.Length == 0)
            return rows;
        await using var command = _source.CreateCommand(Q(
            $"SELECT {StructureColumns} 0::bigint, s.anchoring_ms, s.abandon_at_ms " +
            "FROM {schema}.structures s WHERE s.structure_id = ANY($1) AND s.destroyed_ms = 0"));
        command.Parameters.AddWithValue(structureIds);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var noServices = new Dictionary<int, int>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var record = Read(reader);
            rows.Add(record.Snapshot.StructureId, ToLegacy(record, noServices));
        }
        return rows;
    }

    internal static JsonObject ToLegacy(StructureRecord record, IReadOnlyDictionary<int, int> services)
    {
        var s = record.Snapshot;
        var row = (JsonObject)record.Doc.DeepClone();
        row["structureID"] = s.StructureId;
        row["typeID"] = record.TypeId;
        row["solarSystemID"] = record.SolarSystemId;
        if (record.OwnerCorporationId > 0)
        {
            row["ownerCorpID"] = record.OwnerCorporationId;
        }
        row["allianceID"] = record.AllianceId;
        if (record.Name.Length > 0)
        {
            row["itemName"] = record.Name;
            row["name"] = record.Name;
        }
        if (record.Bio.Length > 0)
        {
            row["description"] = record.Bio;
        }
        row["position"] = new JsonObject { ["x"] = record.X, ["y"] = record.Y, ["z"] = record.Z };
        if (record.Yaw != 0)
        {
            row["yaw"] = record.Yaw;
        }
        if (record.ProfileId != 0)
        {
            row["profileID"] = record.ProfileId;
        }
        row["state"] = s.State;
        row["upkeepState"] = s.Upkeep;
        SetIfPositive(row, "stateStartedAt", s.StateStartedMs);
        SetIfPositive(row, "stateEndsAt", s.StateEndsMs);
        SetIfPositive(row, "timerPausedAt", s.TimerPausedMs);
        row["hasQuantumCore"] = s.CoreInstalled;
        if (s.Upkeep == UpkeepState.LowPower)
        {
            SetIfPositive(row, "abandonAt", s.AbandonAtMs);
        }
        row["reinforceWeekday"] = s.ReinforceWeekday;
        row["reinforceHour"] = s.ReinforceHour;
        if (s.PendingEffectiveMs > 0)
        {
            row["nextReinforceWeekday"] = s.PendingWeekday;
            row["nextReinforceHour"] = s.PendingHour;
            row["nextReinforceApply"] = s.PendingEffectiveMs;
        }
        row["unanchoring"] = s.UnanchorEndsMs > 0 ? JsonValue.Create(s.UnanchorEndsMs) : null;
        SetIfPositive(row, "destroyedAt", s.DestroyedMs);

        // unless a stored row says otherwise
        var states = new JsonObject { [StructureServiceIds.Offices.ToString(CultureInfo.InvariantCulture)] = ServiceState.Online };
        foreach (var (serviceId, state) in services)
        {
            states[serviceId.ToString(CultureInfo.InvariantCulture)] = state;
        }
        row["serviceStates"] = states;
        return row;
    }

    private static void SetIfPositive(JsonObject row, string field, long value)
    {
        if (value > 0)
        {
            row[field] = value;
        }
    }

    /// <summary>
    /// Copies the game store's <c>structures</c> table (EVE.js records, by structure id) into the tables: the structures that are not there yet, with their services. Run at
    /// start-up; a second run adds nothing. Returns the ids it added.
    /// </summary>
    public async Task<IReadOnlyList<long>> ImportAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, JsonObject table, long nowMs, CancellationToken cancellationToken = default)
    {
        var added = new List<long>();
        foreach (var (key, node) in table)
        {
            if (node is not JsonObject row || !long.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
            {
                continue;
            }
            var doc = new JsonObject();
            foreach (var (field, value) in row)
            {
                if (!ColumnFields.Contains(field))
                {
                    doc[field] = value?.DeepClone();
                }
            }
            var position = row["position"] as JsonObject;
            var destroyed = Integer(row["destroyedAt"]);
            if (destroyed == 0 && Truthy(row["destroyedAt"]))
            {
                destroyed = 1;
            }
            var hasState = row["state"] is not null;
            var upkeepState = row["upkeepState"] is not null ? Integer(row["upkeepState"]) : UpkeepState.FullPower;
            var abandonAt = Integer(row["abandonAt"]);
            var lowPowerSince = upkeepState == UpkeepState.LowPower
                ? abandonAt > 0 ? abandonAt - StructureTimes.AbandonAfterMinMs : nowMs
                : 0L;
            var inserted = await Sql.ExecuteAsync(connection, transaction, Q("""
                INSERT INTO {schema}.structures (structure_id, type_id, solar_system_id, x, y, z, yaw, owner_corporation_id, alliance_id, name, bio, profile_id, state, state_started_ms,
                    state_ends_ms, timer_paused_ms, upkeep, core_installed, reinforce_weekday, reinforce_hour, pending_weekday, pending_hour, pending_effective_ms,
                    unanchor_ends_ms, low_power_since_ms, abandon_at_ms, destroyed_ms, doc)
                VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15, $16, $17, $18, $19, $20, $21, $22, $23, $24, $25, $26, $27, $28::text::jsonb)
                ON CONFLICT (structure_id) DO NOTHING
                """), cancellationToken,
                id, (int)Integer(row["typeID"]), (int)Integer(row["solarSystemID"]),
                StoredJson.Number(position?["x"]), StoredJson.Number(position?["y"]), StoredJson.Number(position?["z"]), StoredJson.Number(row["yaw"]),
                Integer(row["ownerCorpID"] ?? row["corporationID"]), Math.Max(0, Integer(row["allianceID"])),
                StoredJson.Text(row["itemName"] ?? row["name"] ?? row["structureName"]), StoredJson.Text(row["description"]), Integer(row["profileID"]),
                // a record without a state is one of a structure that already works
                (short)(hasState ? Integer(row["state"]) : StructureState.ShieldVulnerable), Integer(row["stateStartedAt"]), Integer(row["stateEndsAt"]), Integer(row["timerPausedAt"]),
                (short)upkeepState, Truthy(row["hasQuantumCore"]),
                (short)(row["reinforceWeekday"] is not null ? Integer(row["reinforceWeekday"]) : StructureTimes.DefaultReinforceWeekday),
                (short)(row["reinforceHour"] is not null ? Integer(row["reinforceHour"]) : StructureTimes.DefaultReinforceHour),
                (short)(Integer(row["nextReinforceApply"]) > 0 ? Integer(row["nextReinforceWeekday"]) : -1),
                (short)(Integer(row["nextReinforceApply"]) > 0 ? Integer(row["nextReinforceHour"]) : -1), Integer(row["nextReinforceApply"]),
                Integer(row["unanchoring"]),
                lowPowerSince, abandonAt > 0 && upkeepState == UpkeepState.LowPower ? abandonAt : 0L, destroyed, doc.ToJsonString());
            if (inserted == 0)
            {
                continue;
            }
            added.Add(id);
            if ((row["services"] ?? row["serviceStates"]) is JsonObject services)
            {
                foreach (var (serviceKey, state) in services)
                {
                    if (int.TryParse(serviceKey, NumberStyles.None, CultureInfo.InvariantCulture, out var serviceId) && serviceId > 0 && IsNumber(state))
                    {
                        var serviceState = (int)Integer(state);
                        await SetServiceAsync(connection, transaction, id, serviceId, serviceState,
                            serviceState == ServiceState.Online ? nowMs : 0, cancellationToken);
                    }
                }
            }
        }
        return added;
    }

    private static bool IsNumber(JsonNode? node) => node is JsonValue && long.TryParse(node.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out _);

    /// <summary>A stored number as EVE.js writes it: a number, or the text of one.</summary>
    internal static long Integer(JsonNode? value)
    {
        var text = value?.ToString();
        if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer))
        {
            return integer;
        }
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number) && number > long.MinValue && number < long.MaxValue
            ? (long)Math.Truncate(number)
            : 0;
    }

    private static bool Truthy(JsonNode? value) => value switch
    {
        null => false,
        JsonValue scalar when scalar.TryGetValue<bool>(out var flag) => flag,
        JsonValue scalar when scalar.TryGetValue<string>(out var text) => text.Length > 0,
        JsonValue scalar => Integer(scalar) != 0,
        _ => true,
    };
}
