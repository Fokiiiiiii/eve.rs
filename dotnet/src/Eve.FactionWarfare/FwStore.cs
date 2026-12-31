using Eve.Data;
using Npgsql;

namespace Eve.FactionWarfare;

/// <summary>An occupied system: its warzone, occupier, LP pool and the victory points of the occupier's enemy.</summary>
public sealed record FwSystem(long SolarSystemId, long WarzoneId, long OccupierId, long LpPool, long AttackerPoints, long UpdatedMs,
    long ControlBunkerId = 0, long PendingOccupierId = 0, long PendingCaptureMs = 0, long? OccupiedSinceMs = null);

public sealed record FwControlBunkerTransition(FwSystem Previous, FwSystem Current, bool Captured);

/// <summary>A corporation's or alliance's enlistment: the faction it is in (0: none) and the change that takes effect at <see cref="EffectiveMs"/> (0: none pending).</summary>
public sealed record FwEnlistment(int OwnerKind, long OwnerId, long FactionId, long NextFactionId, long EffectiveMs, long ChangedMs);

/// <summary>A committed donation receipt, keyed by the originating RPC operation.</summary>
public sealed record FwDonationReceipt(string OperationId, long SolarSystemId, long CharacterId, long CorporationId, long FactionId, long HubLp,
    long DonatedLp, long PoolAfter);

public sealed record FwStatsWindow(long KillsYesterday, long KillsLastWeek, long KillsTotal, long VictoryPointsYesterday, long VictoryPointsLastWeek, long VictoryPointsTotal);

/// <summary>
/// The factional warfare state in PostgreSQL (schema <c>factionwarfare</c>, migration 0001). Every method takes the caller's connection and
/// transaction; the rules and the transactions are in <see cref="FwService"/>.
/// </summary>
public sealed partial class FwStore
{
    public const string DefaultSchema = "factionwarfare";
    public const int CorporationKind = 1;
    public const int AllianceKind = 2;

    private const string SystemColumns = "solar_system_id, warzone_id, occupier_id, lp_pool, attacker_points, updated_ms, control_bunker_id, pending_occupier_id, pending_capture_ms, occupied_since_ms";

    private readonly NpgsqlDataSource _source;
    private readonly string _schema;

    public FwStore(NpgsqlDataSource source, string schema = DefaultSchema)
    {
        _source = source;
        _schema = Sql.CheckSchema(schema);
    }

    public string Schema => _schema;

    public NpgsqlDataSource Source => _source;

    public static IReadOnlyList<Migration> MigrationSet() => Migrations.Embedded(typeof(FwStore).Assembly, "Migrations");

    public static Task<IReadOnlyList<string>> MigrateAsync(NpgsqlDataSource source, string schema = DefaultSchema, CancellationToken cancellationToken = default) =>
        Migrations.ApplyAsync(source, schema, MigrationSet(), cancellationToken);

    private string Q(string text) => Sql.In(_schema, text);

    public async Task<bool> TryRecordPlayerKillAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long shipId, long victimId, long finalBlowId, long occurredMs, CancellationToken cancellationToken) =>
        await Sql.ExecuteAsync(connection, transaction, Q("""
            INSERT INTO {schema}.fw_player_kills (ship_id, victim_id, final_blow_id, occurred_ms)
            VALUES ($1, $2, $3, $4) ON CONFLICT DO NOTHING
            """), cancellationToken, shipId, victimId, finalBlowId, occurredMs) == 1;

    /// <summary>Inserts the occupied systems that have no row yet (the first start seeds them from the map and the SDE; later starts keep the state).</summary>
    public async Task SeedSystemsAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, IEnumerable<FwSystem> systems, CancellationToken cancellationToken = default)
    {
        foreach (var system in systems)
        {
            await Sql.ExecuteAsync(connection, transaction, Q(
                "INSERT INTO {schema}.fw_systems (solar_system_id, warzone_id, occupier_id, lp_pool, attacker_points, updated_ms) " +
                "VALUES ($1, $2, $3, $4, $5, $6) ON CONFLICT (solar_system_id) DO NOTHING"),
                cancellationToken, system.SolarSystemId, system.WarzoneId, system.OccupierId, system.LpPool, system.AttackerPoints, system.UpdatedMs);
        }
    }

    /// <summary>Every occupied system, ordered by id.</summary>
    public async Task<IReadOnlyList<FwSystem>> SystemsAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken cancellationToken = default)
    {
        await using var command = Sql.Command(connection, transaction, Q($"SELECT {SystemColumns} FROM {{schema}}.fw_systems ORDER BY solar_system_id"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<FwSystem>();
        while (await reader.ReadAsync(cancellationToken))
            rows.Add(ReadSystem(reader));
        return rows;
    }

    /// <summary>The system's row, or null when it is not occupied. With <paramref name="forUpdate"/> the row is locked until the transaction ends.</summary>
    public async Task<FwSystem?> SystemAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, long solarSystemId, bool forUpdate, CancellationToken cancellationToken = default)
    {
        await using var command = Sql.Command(connection, transaction,
            Q($"SELECT {SystemColumns} FROM {{schema}}.fw_systems WHERE solar_system_id = $1{(forUpdate ? " FOR UPDATE" : "")}"), solarSystemId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadSystem(reader) : null;
    }

    /// <summary>Returns the persistent Control Bunker ID, assigning one from CCP's documented range on first use.</summary>
    public async Task<long?> ControlBunkerIdAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long solarSystemId,
        CancellationToken cancellationToken = default)
    {
        var system = await SystemAsync(connection, transaction, solarSystemId, forUpdate: true, cancellationToken);
        if (system is null)
            return null;
        if (system.ControlBunkerId > 0)
            return system.ControlBunkerId;
        var next = await Sql.ScalarAsync(connection, transaction, Q("SELECT nextval('{schema}.fw_control_bunker_ids')"), cancellationToken);
        if (next is not long itemId || itemId is < 80_000_000 or > 80_099_999)
            throw new InvalidOperationException("the Control Bunker item ID sequence exhausted CCP's documented range");
        await Sql.ExecuteAsync(connection, transaction, Q("UPDATE {schema}.fw_systems SET control_bunker_id = $2 WHERE solar_system_id = $1"),
            cancellationToken, solarSystemId, itemId);
        return itemId;
    }

    /// <summary>The occupied FW system whose persisted Control Bunker has this item ID.</summary>
    public async Task<FwSystem?> SystemOfControlBunkerAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, long bunkerId,
        bool forUpdate, CancellationToken cancellationToken = default)
    {
        await using var command = Sql.Command(connection, transaction,
            Q($"SELECT {SystemColumns} FROM {{schema}}.fw_systems WHERE control_bunker_id = $1{(forUpdate ? " FOR UPDATE" : "")}"), bunkerId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadSystem(reader) : null;
    }

    /// <summary>Marks a vulnerable system's bunker as destroyed and records the next downtime capture. Null means it was not vulnerable.</summary>
    public async Task<FwSystem?> ScheduleBunkerCaptureAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long solarSystemId,
        long nowMs, CancellationToken cancellationToken = default)
    {
        var system = await SystemAsync(connection, transaction, solarSystemId, forUpdate: true, cancellationToken);
        if (system is null || FwRules.Contest(system.AttackerPoints) != ContestState.Vulnerable || system.PendingCaptureMs > 0)
            return null;
        var attacker = FwFactions.OccupationEnemyOf(system.OccupierId);
        if (attacker <= 0)
            return null;
        var due = FwRules.NextDowntimeMs(nowMs);
        await Sql.ExecuteAsync(connection, transaction, Q(
            "UPDATE {schema}.fw_systems SET pending_occupier_id = $2, pending_capture_ms = $3, updated_ms = $4 WHERE solar_system_id = $1"),
            cancellationToken, solarSystemId, attacker, due, nowMs);
        return system with { PendingOccupierId = attacker, PendingCaptureMs = due, UpdatedMs = nowMs };
    }

    /// <summary>Applies a due bunker capture if the system remains vulnerable; otherwise clears the capture and lets the old bunker be restored.</summary>
    public async Task<FwControlBunkerTransition?> ApplyBunkerCaptureAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long solarSystemId, long nowMs, CancellationToken cancellationToken = default)
    {
        await LockOccupationSitesAsync(connection, transaction, cancellationToken);
        var previous = await SystemAsync(connection, transaction, solarSystemId, forUpdate: true, cancellationToken);
        if (previous is null || previous.PendingCaptureMs <= 0 || previous.PendingCaptureMs > nowMs)
            return null;
        var captured = FwRules.Contest(previous.AttackerPoints) == ContestState.Vulnerable &&
            previous.PendingOccupierId == FwFactions.OccupationEnemyOf(previous.OccupierId);
        if (captured)
        {
            await SetOccupierAsync(connection, transaction, solarSystemId, previous.PendingOccupierId, nowMs, cancellationToken);
            return new FwControlBunkerTransition(previous,
                previous with { OccupierId = previous.PendingOccupierId, LpPool = 0, AttackerPoints = 0, PendingOccupierId = 0, PendingCaptureMs = 0, UpdatedMs = nowMs, OccupiedSinceMs = nowMs }, true);
        }
        await Sql.ExecuteAsync(connection, transaction, Q(
            "UPDATE {schema}.fw_systems SET pending_occupier_id = 0, pending_capture_ms = 0, updated_ms = $2 WHERE solar_system_id = $1"),
            cancellationToken, solarSystemId, nowMs);
        return new FwControlBunkerTransition(previous,
            previous with { PendingOccupierId = 0, PendingCaptureMs = 0, UpdatedMs = nowMs }, false);
    }

    /// <summary>Adds an LP donation to a system's pool, records it, and returns the new pool.</summary>
    public async Task<long> AddLpAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long solarSystemId, long characterId, long corporationId,
        long factionId, long amount, long donatedLp, string operationId, long donatedMs, CancellationToken cancellationToken = default)
    {
        var pool = await Sql.ScalarAsync(connection, transaction, Q(
            "UPDATE {schema}.fw_systems SET lp_pool = lp_pool + $2, updated_ms = $3 WHERE solar_system_id = $1 RETURNING lp_pool"),
            cancellationToken, solarSystemId, amount, donatedMs);
        if (pool is not long value)
            throw new InvalidOperationException($"solar system {solarSystemId} is not occupied");
        await Sql.ExecuteAsync(connection, transaction, Q(
            "INSERT INTO {schema}.fw_lp_donations (solar_system_id, character_id, corporation_id, faction_id, amount, donated_ms, operation_id, donated_lp, pool_after) " +
            "VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9)"),
            cancellationToken, solarSystemId, characterId, corporationId, factionId, amount, donatedMs, operationId, donatedLp, value);
        return value;
    }

    /// <summary>Serializes requests with the same RPC operation id before the receipt is read or created.</summary>
    public async Task LockDonationOperationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string operationId,
        CancellationToken cancellationToken = default)
    {
        await using var command = Sql.Command(connection, transaction,
            Q("SELECT pg_advisory_xact_lock(748212, hashtext($1))"), operationId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>The receipt for a previously committed RPC operation, when present.</summary>
    public async Task<FwDonationReceipt?> DonationByOperationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string operationId,
        CancellationToken cancellationToken = default)
    {
        await using var command = Sql.Command(connection, transaction,
            Q("SELECT solar_system_id, character_id, corporation_id, faction_id, amount, donated_lp, pool_after FROM {schema}.fw_lp_donations WHERE operation_id = $1"),
            operationId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new FwDonationReceipt(operationId, reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4),
                reader.GetInt64(5), reader.GetInt64(6))
            : null;
    }

    /// <summary>The enlistment of a corporation or an alliance, or null when it has never enlisted.</summary>
    public async Task<FwEnlistment?> EnlistmentAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, int ownerKind, long ownerId, bool forUpdate, CancellationToken cancellationToken = default)
    {
        await using var command = Sql.Command(connection, transaction,
            Q("SELECT owner_kind, owner_id, faction_id, next_faction_id, effective_ms, changed_ms FROM {schema}.fw_enlistments WHERE owner_kind = $1 AND owner_id = $2" +
              (forUpdate ? " FOR UPDATE" : "")), ownerKind, ownerId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;
        return ReadEnlistment(reader);
    }

    /// <summary>The faction an organization belonged to at an event timestamp, honoring the recorded downtime boundary.</summary>
    public async Task<long> FactionAtAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, int ownerKind, long ownerId, long atMs,
        CancellationToken cancellationToken = default)
    {
        var faction = await Sql.ScalarAsync(connection, transaction, Q(
            "SELECT CASE WHEN effective_ms > 0 AND effective_ms <= $3 THEN next_faction_id ELSE faction_id END::bigint " +
            "FROM {schema}.fw_enlistments WHERE owner_kind = $1 AND owner_id = $2"), cancellationToken, ownerKind, ownerId, atMs);
        return faction is long value ? value : 0;
    }

    /// <summary>Creates the owner's empty enlistment row if needed so a following <see cref="EnlistmentAsync"/> can lock its key.</summary>
    public Task EnsureEnlistmentRowAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, int ownerKind, long ownerId, CancellationToken cancellationToken = default) =>
        Sql.ExecuteAsync(connection, transaction, Q(
            "INSERT INTO {schema}.fw_enlistments (owner_kind, owner_id, faction_id, next_faction_id, effective_ms, changed_ms) VALUES ($1, $2, 0, 0, 0, 0) " +
            "ON CONFLICT (owner_kind, owner_id) DO NOTHING"), cancellationToken, ownerKind, ownerId);

    /// <summary>The corporations whose faction at <paramref name="nowMs"/> is <paramref name="factionId"/> (a join due by then counts, a leave due by then does not).</summary>
    public async Task<IReadOnlyList<long>> CorporationsInFactionAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, long factionId, long nowMs, CancellationToken cancellationToken = default)
    {
        await using var command = Sql.Command(connection, transaction,
            Q("SELECT owner_id FROM {schema}.fw_enlistments WHERE owner_kind = $1 AND (CASE WHEN effective_ms > 0 AND effective_ms <= $3 THEN next_faction_id ELSE faction_id END) = $2 ORDER BY owner_id"),
            CorporationKind, factionId, nowMs);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var ids = new List<long>();
        while (await reader.ReadAsync(cancellationToken))
            ids.Add(reader.GetInt64(0));
        return ids;
    }

    /// <summary>The alliances whose faction at <paramref name="nowMs"/> is <paramref name="factionId"/> (a join due by then counts, a leave due by then does not).</summary>
    public async Task<IReadOnlyList<long>> AlliancesInFactionAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, long factionId, long nowMs,
        CancellationToken cancellationToken = default)
    {
        await using var command = Sql.Command(connection, transaction,
            Q("SELECT owner_id FROM {schema}.fw_enlistments WHERE owner_kind = $1 AND (CASE WHEN effective_ms > 0 AND effective_ms <= $3 THEN next_faction_id ELSE faction_id END) = $2 ORDER BY owner_id"),
            AllianceKind, factionId, nowMs);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var ids = new List<long>();
        while (await reader.ReadAsync(cancellationToken))
            ids.Add(reader.GetInt64(0));
        return ids;
    }

    /// <summary>The corporations with a current faction at <paramref name="nowMs"/> (a due join counts and a due leave does not).</summary>
    public async Task<IReadOnlyList<long>> CorporationsWithActiveFactionAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, long nowMs,
        CancellationToken cancellationToken = default)
    {
        await using var command = Sql.Command(connection, transaction,
            Q("SELECT owner_id FROM {schema}.fw_enlistments WHERE owner_kind = $1 AND (CASE WHEN effective_ms > 0 AND effective_ms <= $2 THEN next_faction_id ELSE faction_id END) <> 0 ORDER BY owner_id"),
            CorporationKind, nowMs);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var ids = new List<long>();
        while (await reader.ReadAsync(cancellationToken))
            ids.Add(reader.GetInt64(0));
        return ids;
    }

    /// <summary>Writes an enlistment row (insert or replace).</summary>
    public Task SaveEnlistmentAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, FwEnlistment enlistment, CancellationToken cancellationToken = default) =>
        Sql.ExecuteAsync(connection, transaction, Q(
            "INSERT INTO {schema}.fw_enlistments (owner_kind, owner_id, faction_id, next_faction_id, effective_ms, changed_ms) VALUES ($1, $2, $3, $4, $5, $6) " +
            "ON CONFLICT (owner_kind, owner_id) DO UPDATE SET faction_id = EXCLUDED.faction_id, next_faction_id = EXCLUDED.next_faction_id, " +
            "effective_ms = EXCLUDED.effective_ms, changed_ms = EXCLUDED.changed_ms"),
            cancellationToken, enlistment.OwnerKind, enlistment.OwnerId, enlistment.FactionId, enlistment.NextFactionId, enlistment.EffectiveMs, enlistment.ChangedMs);

    private static FwEnlistment ReadEnlistment(NpgsqlDataReader reader) =>
        new(reader.GetInt16(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5));

    /// <summary>Adds kills and victory points to a pilot's row of a day (the row is created on the first addition).</summary>
    public Task AddPilotDailyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long characterId, int day, int kills, long victoryPoints,
        CancellationToken cancellationToken = default) =>
        AddDailyAsync(connection, transaction, "fw_pilot_daily", "character_id", characterId, day, kills, victoryPoints, cancellationToken);

    /// <summary>Adds kills and victory points to a corporation's row of a day (the row is created on the first addition).</summary>
    public Task AddCorporationDailyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long corporationId, int day, int kills, long victoryPoints,
        CancellationToken cancellationToken = default) =>
        AddDailyAsync(connection, transaction, "fw_corporation_daily", "corporation_id", corporationId, day, kills, victoryPoints, cancellationToken);

    public Task AddFactionDailyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long factionId, int day, int kills,
        long victoryPoints, CancellationToken cancellationToken = default) =>
        AddDailyAsync(connection, transaction, "fw_faction_daily", "faction_id", factionId, day, kills, victoryPoints, cancellationToken);

    public Task<FwStatsWindow> FactionStatsAsync(NpgsqlConnection connection, long factionId, int day, CancellationToken cancellationToken = default) =>
        StatsWindowAsync(connection, null, "fw_faction_daily", "faction_id", factionId, day, cancellationToken);

    private Task AddDailyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string table, string column, long ownerId, int day, int kills,
        long victoryPoints, CancellationToken cancellationToken) =>
        Sql.ExecuteAsync(connection, transaction, Q(
            $"INSERT INTO {{schema}}.{table} ({column}, day, kills, victory_points) VALUES ($1, $2, $3, $4) " +
            $"ON CONFLICT ({column}, day) DO UPDATE SET kills = {table}.kills + EXCLUDED.kills, victory_points = {table}.victory_points + EXCLUDED.victory_points"),
            cancellationToken, ownerId, day, kills, victoryPoints);

    /// <summary>
    /// The kills and victory points of a pilot or a corporation over the three windows the client shows: yesterday, the seven days before today
    /// (yesterday included), and all days. <paramref name="day"/> is today.
    /// </summary>
    public async Task<FwStatsWindow> PilotStatsAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, long characterId, int day, CancellationToken cancellationToken = default) =>
        await StatsWindowAsync(connection, transaction, "fw_pilot_daily", "character_id", characterId, day, cancellationToken);

    public async Task<FwStatsWindow> CorporationStatsAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, long corporationId, int day, CancellationToken cancellationToken = default) =>
        await StatsWindowAsync(connection, transaction, "fw_corporation_daily", "corporation_id", corporationId, day, cancellationToken);

    /// <summary>The window of every pilot (or corporation) with a row, over the same three windows as <see cref="PilotStatsAsync"/>.</summary>
    public async Task<IReadOnlyList<(long OwnerId, FwStatsWindow Window)>> OwnerWindowsAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, bool corporations,
        int day, CancellationToken cancellationToken = default)
    {
        string table = corporations ? "fw_corporation_daily" : "fw_pilot_daily";
        string column = corporations ? "corporation_id" : "character_id";
        await using var command = Sql.Command(connection, transaction, Q(
            $"SELECT {column}, COALESCE(SUM(CASE WHEN day = $1 - 1 THEN kills END), 0)::bigint, " +
            $"COALESCE(SUM(CASE WHEN day BETWEEN $1 - 7 AND $1 - 1 THEN kills END), 0)::bigint, COALESCE(SUM(kills), 0)::bigint, " +
            $"COALESCE(SUM(CASE WHEN day = $1 - 1 THEN victory_points END), 0)::bigint, " +
            $"COALESCE(SUM(CASE WHEN day BETWEEN $1 - 7 AND $1 - 1 THEN victory_points END), 0)::bigint, COALESCE(SUM(victory_points), 0)::bigint " +
            $"FROM {{schema}}.{table} GROUP BY {column}"), day);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<(long, FwStatsWindow)>();
        while (await reader.ReadAsync(cancellationToken))
            rows.Add((reader.GetInt64(0), new FwStatsWindow(reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5), reader.GetInt64(6))));
        return rows;
    }

    private async Task<FwStatsWindow> StatsWindowAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, string table, string column, long ownerId, int day,
        CancellationToken cancellationToken)
    {
        await using var command = Sql.Command(connection, transaction, Q(
            $"SELECT COALESCE(SUM(CASE WHEN day = $2 - 1 THEN kills END), 0)::bigint, " +
            $"COALESCE(SUM(CASE WHEN day BETWEEN $2 - 7 AND $2 - 1 THEN kills END), 0)::bigint, COALESCE(SUM(kills), 0)::bigint, " +
            $"COALESCE(SUM(CASE WHEN day = $2 - 1 THEN victory_points END), 0)::bigint, " +
            $"COALESCE(SUM(CASE WHEN day BETWEEN $2 - 7 AND $2 - 1 THEN victory_points END), 0)::bigint, COALESCE(SUM(victory_points), 0)::bigint " +
            $"FROM {{schema}}.{table} WHERE {column} = $1"), ownerId, day);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new FwStatsWindow(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5));
    }

    /// <summary>Hands an occupied system to a new occupier: its attacker points and LP pool reset to zero (a capture removes the upgrades).</summary>
    public async Task SetOccupierAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long solarSystemId, long occupierId, long nowMs,
        CancellationToken cancellationToken = default)
    {
        await Sql.ExecuteAsync(connection, transaction, Q("""
            UPDATE {schema}.fw_complexes c SET progress_ms = -c.progress_ms, progress_updated_ms = $3, capture_faction_id = 0
            FROM {schema}.fw_systems s
            WHERE c.solar_system_id = $1 AND c.closed_ms IS NULL
                AND s.solar_system_id = c.solar_system_id AND s.occupier_id <> $2
            """), cancellationToken, solarSystemId, occupierId, nowMs);
        await Sql.ExecuteAsync(connection, transaction, Q(
            "UPDATE {schema}.fw_systems SET occupied_since_ms = CASE WHEN occupier_id <> $2 THEN $3 ELSE occupied_since_ms END, occupier_id = $2, attacker_points = 0, lp_pool = 0, pending_occupier_id = 0, pending_capture_ms = 0, updated_ms = $3 WHERE solar_system_id = $1"),
            cancellationToken, solarSystemId, occupierId, nowMs);
    }

    // A tick and a control transfer must agree on which side owns its signed progress.
    internal Task LockOccupationSitesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken) =>
        Sql.ExecuteAsync(connection, transaction, Q(
            "SELECT pg_advisory_xact_lock(748213, hashtext('{schema}'))"), cancellationToken);

    /// <summary>Adds victory points to the attacking side of an occupied system (null when the system is not occupied).</summary>
    public async Task<long?> AddAttackerPointsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long solarSystemId, long points, long nowMs,
        CancellationToken cancellationToken = default)
    {
        var total = await Sql.ScalarAsync(connection, transaction, Q(
            "UPDATE {schema}.fw_systems SET attacker_points = attacker_points + $2, updated_ms = $3 WHERE solar_system_id = $1 RETURNING attacker_points"),
            cancellationToken, solarSystemId, points, nowMs);
        return total is long value ? value : null;
    }

    public async Task<IReadOnlyList<(long InstanceId, long SystemId, long FactionId)>> OpenSitesAsync(
        NpgsqlConnection connection, long systemId, long instanceId, CancellationToken cancellationToken)
    {
        await using var command = Sql.Command(connection, null, Q("""
            SELECT c.instance_id, c.solar_system_id, s.occupier_id
            FROM {schema}.fw_complexes c JOIN {schema}.fw_systems s USING (solar_system_id)
            WHERE c.closed_ms IS NULL AND c.instance_id > 0
                AND ($1 = 0 OR c.solar_system_id = $1) AND ($2 = 0 OR c.instance_id = $2)
            UNION ALL
            SELECT b.instance_id, b.solar_system_id, b.occupier_id
            FROM {schema}.fw_battlefields b JOIN {schema}.fw_systems s USING (solar_system_id)
            WHERE b.closed_ms IS NULL AND b.instance_id > 0 AND b.occupier_id = s.occupier_id
                AND ($1 = 0 OR b.solar_system_id = $1) AND ($2 = 0 OR b.instance_id = $2)
            ORDER BY 1
            """), systemId, instanceId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<(long InstanceId, long SystemId, long FactionId)>();
        while (await reader.ReadAsync(cancellationToken))
            rows.Add((reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2)));
        return rows;
    }

    /// <summary>The open complexes, optionally restricted to a system and a dungeon instance.</summary>
    public async Task<IReadOnlyList<FwComplex>> OpenComplexesAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        CancellationToken cancellationToken = default, long solarSystemId = 0, long instanceId = 0)
    {
        await using var command = Sql.Command(connection, transaction, Q(
            """
            SELECT complex_id, solar_system_id, size, progress_ms, progress_updated_ms, spawned_ms, instance_id, dungeon_id, capture_faction_id
            FROM {schema}.fw_complexes
            WHERE closed_ms IS NULL AND ($1 = 0 OR solar_system_id = $1) AND ($2 = 0 OR instance_id = $2)
            ORDER BY solar_system_id, size
            """), solarSystemId, instanceId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<FwComplex>();
        while (await reader.ReadAsync(cancellationToken))
            rows.Add(new FwComplex(reader.GetInt64(0), reader.GetInt64(1), (ComplexSize)reader.GetInt16(2), reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5), reader.IsDBNull(6) ? 0 : reader.GetInt64(6), reader.GetInt64(7), reader.GetInt64(8)));
        return rows;
    }

    /// <summary>The closing time and the dungeon of the last ended complex of each system and size (only the sizes that had one).</summary>
    public async Task<IReadOnlyDictionary<(long SolarSystemId, ComplexSize Size), (long ClosedMs, long DungeonId)>> LastClosedBySystemAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken cancellationToken = default)
    {
        await using var command = Sql.Command(connection, transaction, Q(
            """
            SELECT DISTINCT ON (solar_system_id, size) solar_system_id, size, closed_ms, dungeon_id
            FROM {schema}.fw_complexes WHERE closed_ms IS NOT NULL ORDER BY solar_system_id, size, closed_ms DESC
            """));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new Dictionary<(long, ComplexSize), (long, long)>();
        while (await reader.ReadAsync(cancellationToken))
            result[(reader.GetInt64(0), (ComplexSize)reader.GetInt16(1))] = (reader.GetInt64(2), reader.GetInt64(3));
        return result;
    }

    /// <summary>Opens a complex in a system (its timer starts at zero) and returns its id.</summary>
    public async Task<long> InsertComplexAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long solarSystemId, FwComplexVariant variant, long nowMs,
        CancellationToken cancellationToken = default) =>
        (long)(await Sql.ScalarAsync(connection, transaction, Q(
            "INSERT INTO {schema}.fw_complexes (solar_system_id, size, progress_ms, progress_updated_ms, spawned_ms, dungeon_id) VALUES ($1, $2, 0, $3, $3, $4) RETURNING complex_id"),
            cancellationToken, solarSystemId, (short)variant.Size, nowMs, variant.DungeonId))!;

    /// <summary>The guards of the open complexes, by complex.</summary>
    public async Task<ILookup<long, FwGuard>> GuardsAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken cancellationToken = default)
    {
        await using var command = Sql.Command(connection, transaction, Q("SELECT complex_id, faction_id, slot, ship_id, deaths, back_ms FROM {schema}.fw_complex_guards"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<FwGuard>();
        while (await reader.ReadAsync(cancellationToken))
            rows.Add(new FwGuard(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt32(2), reader.GetInt64(3), reader.GetInt32(4), reader.GetInt64(5)));
        return rows.ToLookup(guard => guard.ComplexId);
    }

    /// <summary>Records the ship that stands in a guard's place.</summary>
    public Task SetGuardShipAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, FwGuard guard, CancellationToken cancellationToken = default) =>
        Sql.ExecuteAsync(connection, transaction, Q(
            """
            INSERT INTO {schema}.fw_complex_guards (complex_id, faction_id, slot, ship_id) VALUES ($1, $2, $3, $4)
            ON CONFLICT (complex_id, faction_id, slot) DO UPDATE SET ship_id = EXCLUDED.ship_id
            """), cancellationToken, guard.ComplexId, guard.FactionId, guard.Slot, guard.ShipId);

    /// <summary>A ship was destroyed: when it was a guard, its death is counted and its place stays empty for the time its complex gives. Answers whether it was one.</summary>
    public async Task<bool> GuardKilledAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long shipId, long nowMs, CancellationToken cancellationToken = default)
    {
        long complexId, factionId, dungeonId, occupierId;
        await using (var command = Sql.Command(connection, transaction, Q(
            """
            SELECT g.complex_id, g.faction_id, c.dungeon_id, s.occupier_id FROM {schema}.fw_complex_guards g
            JOIN {schema}.fw_complexes c USING (complex_id) JOIN {schema}.fw_systems s USING (solar_system_id) WHERE g.ship_id = $1 AND g.ship_id <> 0
            """), shipId))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
                return false;
            (complexId, factionId, dungeonId, occupierId) = (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3));
        }
        long backMs = nowMs + (FwComplexVariants.ByDungeon.GetValueOrDefault(dungeonId)?.GuardMs(factionId, occupierId) ?? 0);
        return await Sql.ExecuteAsync(connection, transaction, Q(
            "UPDATE {schema}.fw_complex_guards SET ship_id = 0, deaths = deaths + 1, back_ms = $3 WHERE complex_id = $1 AND ship_id = $2"),
            cancellationToken, complexId, shipId, backMs) > 0;
    }

    /// <summary>Records the dungeon site of a complex.</summary>
    public Task SetComplexInstanceAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long complexId, long instanceId, CancellationToken cancellationToken = default) =>
        Sql.ExecuteAsync(connection, transaction, Q("UPDATE {schema}.fw_complexes SET instance_id = $2 WHERE complex_id = $1"), cancellationToken, complexId, instanceId);

    /// <summary>Stores the signed capture timer of an open complex, and the time it was counted to.</summary>
    public Task SetComplexProgressAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long complexId, long progressMs, long nowMs,
        CancellationToken cancellationToken = default, long captureFactionId = 0) =>
        Sql.ExecuteAsync(connection, transaction, Q("UPDATE {schema}.fw_complexes SET progress_ms = $2, progress_updated_ms = $3, capture_faction_id = $4 WHERE complex_id = $1 AND closed_ms IS NULL"),
            cancellationToken, complexId, progressMs, nowMs, captureFactionId);

    /// <summary>Closes a complex (captured by either side); it has no guards any more.</summary>
    public async Task CloseComplexAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long complexId, long nowMs, CancellationToken cancellationToken = default)
    {
        await Sql.ExecuteAsync(connection, transaction, Q("DELETE FROM {schema}.fw_complex_guards WHERE complex_id = $1"), cancellationToken, complexId);
        await Sql.ExecuteAsync(connection, transaction, Q("UPDATE {schema}.fw_complexes SET closed_ms = $2, progress_ms = 0 WHERE complex_id = $1 AND closed_ms IS NULL"),
            cancellationToken, complexId, nowMs);
    }

    /// <summary>Adds a signed amount of victory points within the system's score limits; returns the new total.</summary>
    public async Task<long> AddAttackerPointsSignedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long solarSystemId, long points, long nowMs,
        CancellationToken cancellationToken = default)
    {
        var total = await Sql.ScalarAsync(connection, transaction, Q(
            "UPDATE {schema}.fw_systems SET attacker_points = LEAST($4, GREATEST(0, attacker_points + $2)), updated_ms = $3 WHERE solar_system_id = $1 RETURNING attacker_points"),
            cancellationToken, solarSystemId, points, nowMs, FwRules.MaxAttackerPoints);
        return total is long value ? value : throw new InvalidOperationException($"solar system {solarSystemId} is not occupied");
    }

    /// <summary>Every window summed (the all value of a statistic).</summary>
    public static FwStatsWindow Sum(IEnumerable<FwStatsWindow> windows) =>
        windows.Aggregate(new FwStatsWindow(0, 0, 0, 0, 0, 0), (total, next) => new FwStatsWindow(total.KillsYesterday + next.KillsYesterday, total.KillsLastWeek + next.KillsLastWeek,
            total.KillsTotal + next.KillsTotal, total.VictoryPointsYesterday + next.VictoryPointsYesterday, total.VictoryPointsLastWeek + next.VictoryPointsLastWeek,
            total.VictoryPointsTotal + next.VictoryPointsTotal));

    /// <summary>The largest of each value of the windows (the top value of a statistic).</summary>
    public static FwStatsWindow Max(IEnumerable<FwStatsWindow> windows) =>
        windows.Aggregate(new FwStatsWindow(0, 0, 0, 0, 0, 0), (top, next) => new FwStatsWindow(Math.Max(top.KillsYesterday, next.KillsYesterday), Math.Max(top.KillsLastWeek, next.KillsLastWeek),
            Math.Max(top.KillsTotal, next.KillsTotal), Math.Max(top.VictoryPointsYesterday, next.VictoryPointsYesterday), Math.Max(top.VictoryPointsLastWeek, next.VictoryPointsLastWeek),
            Math.Max(top.VictoryPointsTotal, next.VictoryPointsTotal)));

    private static FwSystem ReadSystem(NpgsqlDataReader reader) =>
        new(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5),
            reader.GetInt64(6), reader.GetInt64(7), reader.GetInt64(8), reader.IsDBNull(9) ? null : reader.GetInt64(9));
}
