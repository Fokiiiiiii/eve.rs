using Eve.Data;
using Npgsql;

namespace Eve.Ships;

public enum SpaceItemKind
{
    ContainerOrWreck = 0,
    LaunchedShip = 1,
    ActiveShip = 2,
    MoonChunk = 3,
    MaintenanceBayLaunchedShip = 4,
    CombatLogoffShip = 5,
    ForceField = 6,
    EjectedShip = 7,
}

public enum ContainerAnchorState
{
    Legacy = 0,
    Free = 1,
    Anchoring = 2,
    Anchored = 3,
    Unanchoring = 4,
}

/// <summary>A durable space item: its pose and ownership live here, while its inventory item and contents stay in the inventory store.</summary>
public sealed record SpaceItem(
    long ItemId, int SolarSystemId, IReadOnlyList<double> Position, IReadOnlyList<double> Direction, double Radius, int GroupId, long LauncherId,
    long CharacterId, long CorporationId, long AllianceId, long WarFactionId, long ExpiresAtMs,
    long MoonExtractionId = 0, long MoonId = 0, long MoonStructureId = 0, long MoonOwnerCorporationId = 0, int MoonRockOrdinal = 0, int MoonGraphicId = 0,
    SpaceItemKind Kind = SpaceItemKind.ContainerOrWreck, long SourceContainerId = 0, long LootFleetId = 0, long ReplenishAtMs = 0,
    ContainerAnchorState AnchorState = ContainerAnchorState.Legacy, long AnchorCompletesAtMs = 0);

/// <summary>What lies in space as items, in PostgreSQL, in the module's own schema (<c>space</c> unless told otherwise).</summary>
public sealed class PgSpaceItemStore
{
    public const string DefaultSchema = "space";

    private const string Columns = "item_id, solar_system_id, x, y, z, dx, dy, dz, radius, group_id, launcher_id, character_id, corporation_id, alliance_id, war_faction_id, expires_at_ms, moon_extraction_id, moon_id, moon_structure_id, moon_owner_corporation_id, moon_rock_ordinal, moon_graphic_id, kind, source_container_id, loot_fleet_id, replenish_at_ms, anchor_state, anchor_completes_at_ms";

    private readonly NpgsqlDataSource _source;
    private readonly string _schema;
    private readonly PgWreckSalvageStore _wreckSalvage;

    public PgSpaceItemStore(NpgsqlDataSource source, string schema = DefaultSchema)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(schema, "^[a-z_][a-z0-9_]{0,62}$"))
        {
            throw new ArgumentException($"not a usable schema name: {schema}", nameof(schema));
        }
        _source = source;
        _schema = schema;
        _wreckSalvage = new PgWreckSalvageStore(source, schema);
    }

    public string Schema => _schema;

    public static IReadOnlyList<Migration> MigrationSet() => Migrations.Embedded(typeof(PgSpaceItemStore).Assembly, "Migrations");

    public static Task<IReadOnlyList<string>> MigrateAsync(NpgsqlDataSource source, string schema = DefaultSchema, CancellationToken cancellationToken = default) =>
        Migrations.ApplyAsync(source, schema, MigrationSet(), cancellationToken);

    private static SpaceItem Read(NpgsqlDataReader r) => new(
        r.GetInt64(0), r.GetInt32(1), [r.GetDouble(2), r.GetDouble(3), r.GetDouble(4)], [r.GetDouble(5), r.GetDouble(6), r.GetDouble(7)], r.GetDouble(8), r.GetInt32(9), r.GetInt64(10),
        r.GetInt64(11), r.GetInt64(12), r.GetInt64(13), r.GetInt64(14), r.GetInt64(15), r.GetInt64(16), r.GetInt64(17), r.GetInt64(18), r.GetInt64(19),
        r.GetInt32(20), r.GetInt32(21), (SpaceItemKind)r.GetInt32(22), r.GetInt64(23), r.GetInt64(24), r.GetInt64(25),
        (ContainerAnchorState)r.GetInt32(26), r.GetInt64(27));

    /// <summary>Records where an item lies (a second record of the same item replaces the first).</summary>
    public async Task SaveAsync(SpaceItem item, CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await SaveAsync(connection, transaction, item, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task SaveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, SpaceItem item, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            $"""
            INSERT INTO {_schema}.space_items ({Columns}) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15, $16, $17, $18, $19, $20, $21, $22, $23, $24, $25, $26, $27, $28)
            ON CONFLICT (item_id) DO UPDATE SET
                solar_system_id = EXCLUDED.solar_system_id, x = EXCLUDED.x, y = EXCLUDED.y, z = EXCLUDED.z, dx = EXCLUDED.dx, dy = EXCLUDED.dy, dz = EXCLUDED.dz,
                radius = EXCLUDED.radius, group_id = EXCLUDED.group_id, launcher_id = EXCLUDED.launcher_id, character_id = EXCLUDED.character_id,
                corporation_id = EXCLUDED.corporation_id, alliance_id = EXCLUDED.alliance_id, war_faction_id = EXCLUDED.war_faction_id, expires_at_ms = EXCLUDED.expires_at_ms,
                moon_extraction_id = EXCLUDED.moon_extraction_id, moon_id = EXCLUDED.moon_id, moon_structure_id = EXCLUDED.moon_structure_id,
                moon_owner_corporation_id = EXCLUDED.moon_owner_corporation_id, moon_rock_ordinal = EXCLUDED.moon_rock_ordinal, moon_graphic_id = EXCLUDED.moon_graphic_id, kind = EXCLUDED.kind, source_container_id = EXCLUDED.source_container_id,
                loot_fleet_id = EXCLUDED.loot_fleet_id,
                replenish_at_ms = EXCLUDED.replenish_at_ms
            """,
            connection, transaction);
        foreach (var value in new object[]
        {
            item.ItemId, item.SolarSystemId, item.Position[0], item.Position[1], item.Position[2], item.Direction[0], item.Direction[1], item.Direction[2], item.Radius, item.GroupId,
            item.LauncherId, item.CharacterId, item.CorporationId, item.AllianceId, item.WarFactionId, item.ExpiresAtMs,
            item.MoonExtractionId, item.MoonId, item.MoonStructureId, item.MoonOwnerCorporationId, item.MoonRockOrdinal, item.MoonGraphicId, (int)item.Kind, item.SourceContainerId, item.LootFleetId, item.ReplenishAtMs,
            (int)item.AnchorState, item.AnchorCompletesAtMs,
        })
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Updates anchoring while the caller holds the inventory item row lock.</summary>
    public async Task SetContainerAnchorStateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long itemId,
        ContainerAnchorState state, long completesAtMs, long expiresAtMs, IReadOnlyList<double> position,
        CancellationToken cancellationToken)
    {
        await using var command = Sql.Command(connection, transaction, $"""
            UPDATE {_schema}.space_items
            SET anchor_state = $2, anchor_completes_at_ms = $3, expires_at_ms = $4, x = $5, y = $6, z = $7
            WHERE item_id = $1
            """, itemId, (int)state, completesAtMs, expiresAtMs, position[0], position[1], position[2]);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task RefreshAnchoredContainerExpiryAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long itemId, long expiresAtMs, CancellationToken cancellationToken)
    {
        await using var command = Sql.Command(connection, transaction, $"""
            UPDATE {_schema}.space_items SET expires_at_ms = GREATEST(expires_at_ms, $2)
            WHERE item_id = $1 AND anchor_state = $3
            """, itemId, expiresAtMs, (int)ContainerAnchorState.Anchored);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task ScheduleReplenishmentAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long itemId,
        long replenishAtMs, CancellationToken cancellationToken)
    {
        await using var command = Sql.Command(connection, transaction,
            $"UPDATE {_schema}.space_items SET replenish_at_ms = $2 WHERE item_id = $1 AND replenish_at_ms = 0", itemId, replenishAtMs);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<SpaceItem>> InBeltAsync(int solarSystemId, long beltId, CancellationToken cancellationToken)
    {
        await using var command = _source.CreateCommand(
            $"SELECT {Columns} FROM {_schema}.space_items WHERE solar_system_id = $1 AND launcher_id = $2 ORDER BY item_id");
        command.Parameters.AddWithValue(solarSystemId);
        command.Parameters.AddWithValue(beltId);
        return await ReadAllAsync(command, cancellationToken);
    }

    /// <summary>Forgets where an item lies (it is gone). Returns whether it was recorded.</summary>
    public async Task<bool> RemoveAsync(long itemId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var removed = await RemoveAsync(connection, transaction, itemId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return removed;
    }

    public async Task<bool> RemoveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long itemId, CancellationToken cancellationToken = default)
    {
        await _wreckSalvage.DeleteAsync(connection, transaction, itemId, cancellationToken);
        await using var command = new NpgsqlCommand($"DELETE FROM {_schema}.space_items WHERE item_id = $1", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = itemId });
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    internal async Task<bool> RemoveExpiredAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        SpaceItem current, CancellationToken cancellationToken)
    {
        await _wreckSalvage.DeleteAsync(connection, transaction, current.ItemId, cancellationToken);
        await using var command = new NpgsqlCommand($"""
            DELETE FROM {_schema}.space_items
            WHERE item_id = $1 AND solar_system_id = $2 AND expires_at_ms = $3
                AND kind = $4 AND group_id = $5 AND anchor_state = $6 AND moon_extraction_id = 0
            """, connection, transaction);
        command.Parameters.AddWithValue(current.ItemId);
        command.Parameters.AddWithValue(current.SolarSystemId);
        command.Parameters.AddWithValue(current.ExpiresAtMs);
        command.Parameters.AddWithValue((int)current.Kind);
        command.Parameters.AddWithValue(current.GroupId);
        command.Parameters.AddWithValue((int)current.AnchorState);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async Task RemoveBoardingPlaceAsync(long itemId, long characterId, CancellationToken cancellationToken)
    {
        await using var command = _source.CreateCommand(
            $"DELETE FROM {_schema}.space_items WHERE item_id = $1 AND character_id = $2 AND kind = $3");
        command.Parameters.AddWithValue(itemId);
        command.Parameters.AddWithValue(characterId);
        command.Parameters.AddWithValue((int)SpaceItemKind.ActiveShip);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<SpaceItem?> GetAsync(long itemId, CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand($"SELECT {Columns} FROM {_schema}.space_items WHERE item_id = $1");
        command.Parameters.Add(new NpgsqlParameter { Value = itemId });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    public async Task<SpaceItem?> GetAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long itemId,
        CancellationToken cancellationToken = default, bool forUpdate = false)
    {
        // Removal takes the salvage row before the placement row, while the caller holds the inventory row.
        if (forUpdate)
            await _wreckSalvage.GetAsync(connection, transaction, itemId, cancellationToken);
        var rowLock = forUpdate ? " FOR UPDATE" : "";
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM {_schema}.space_items WHERE item_id = $1{rowLock}", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = itemId });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    /// <summary>What lies in a solar system, oldest first.</summary>
    public async Task<IReadOnlyList<SpaceItem>> InSystemAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, int solarSystemId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand($"SELECT {Columns} FROM {_schema}.space_items WHERE solar_system_id = $1 ORDER BY item_id", connection, transaction);
        command.Parameters.AddWithValue(solarSystemId);
        return await ReadAllAsync(command, cancellationToken);
    }

    public async Task<IReadOnlyList<SpaceItem>> InSystemAsync(int solarSystemId, CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand($"SELECT {Columns} FROM {_schema}.space_items WHERE solar_system_id = $1 ORDER BY item_id");
        command.Parameters.Add(new NpgsqlParameter { Value = solarSystemId });
        return await ReadAllAsync(command, cancellationToken);
    }

    public async IAsyncEnumerable<SpaceItem> TractorWrecksAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, int system, long now, IReadOnlyList<double> position,
        double radius, double range, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        const int pageSize = 64;
        var afterGap = double.NegativeInfinity;
        var afterId = 0L;
        while (true)
        {
            var page = new List<SpaceItem>(pageSize);
            await using (var command = Sql.Command(connection, transaction, $"""
                SELECT * FROM (
                    SELECT {Columns}, sqrt((x - $3)^2 + (y - $4)^2 + (z - $5)^2) - radius - $6 AS gap
                    FROM {_schema}.space_items
                    WHERE solar_system_id = $1 AND expires_at_ms > $2 AND group_id = 186
                      AND box(point(x - radius, y - radius), point(x + radius, y + radius))
                          && box(point($3 - $6 - $7, $4 - $6 - $7), point($3 + $6 + $7, $4 + $6 + $7))
                      AND abs(z - $5) <= radius + $6 + $7
                ) wrecks
                WHERE gap <= $7 AND (gap, item_id) > ($8, $9)
                ORDER BY gap, item_id
                LIMIT $10
                """, system, now, position[0], position[1], position[2], radius, range, afterGap, afterId, pageSize))
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            {
                var gapColumn = reader.GetOrdinal("gap");
                while (await reader.ReadAsync(cancellationToken))
                {
                    var item = Read(reader);
                    page.Add(item);
                    afterGap = reader.GetDouble(gapColumn);
                    afterId = item.ItemId;
                }
            }
            foreach (var item in page)
                yield return item;
            if (page.Count < pageSize)
                yield break;
        }
    }

    public async Task<IReadOnlyList<SpaceItem>> MoonFieldAsync(long extractionId, CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand($"SELECT {Columns} FROM {_schema}.space_items WHERE moon_extraction_id = $1 AND moon_rock_ordinal > 0 ORDER BY moon_rock_ordinal, item_id");
        command.Parameters.Add(new NpgsqlParameter { Value = extractionId });
        return await ReadAllAsync(command, cancellationToken);
    }

    public async Task<IReadOnlyList<SpaceItem>> MoonFieldAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long extractionId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM {_schema}.space_items WHERE moon_extraction_id = $1 AND moon_rock_ordinal > 0 ORDER BY moon_rock_ordinal, item_id",
            connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = extractionId });
        return await ReadAllAsync(command, cancellationToken);
    }

    /// <summary>The single non-mineable chunk ball for an open extraction, if it is persisted.</summary>
    public async Task<SpaceItem?> MoonChunkAsync(long extractionId, CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand($"SELECT {Columns} FROM {_schema}.space_items WHERE moon_extraction_id = $1 AND kind = $2 ORDER BY item_id LIMIT 1");
        command.Parameters.Add(new NpgsqlParameter { Value = extractionId });
        command.Parameters.Add(new NpgsqlParameter { Value = (int)SpaceItemKind.MoonChunk });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    public async Task<SpaceItem?> MoonChunkAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long extractionId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM {_schema}.space_items WHERE moon_extraction_id = $1 AND kind = $2 ORDER BY item_id LIMIT 1",
            connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = extractionId });
        command.Parameters.Add(new NpgsqlParameter { Value = (int)SpaceItemKind.MoonChunk });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    /// <summary>The force field a POS control tower has in space, if it is persisted: the tower is the field's launcher.</summary>
    public async Task<SpaceItem?> ForceFieldAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long towerId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM {_schema}.space_items WHERE launcher_id = $1 AND kind = $2 ORDER BY item_id LIMIT 1",
            connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = towerId });
        command.Parameters.Add(new NpgsqlParameter { Value = (int)SpaceItemKind.ForceField });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    /// <summary>What is due to go by <paramref name="nowMs"/>.</summary>
    public async Task<IReadOnlyList<SpaceItem>> DueAsync(long nowMs, CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand($"SELECT {Columns} FROM {_schema}.space_items WHERE expires_at_ms <= $1 ORDER BY expires_at_ms, item_id");
        command.Parameters.Add(new NpgsqlParameter { Value = nowMs });
        return await ReadAllAsync(command, cancellationToken);
    }

    private static async Task<IReadOnlyList<SpaceItem>> ReadAllAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var list = new List<SpaceItem>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(Read(reader));
        }
        return list;
    }
}
