using Npgsql;

namespace Eve.Characters;

/// <summary>An installed jump clone: where it is, its name, and the implant types in it (slot order).</summary>
public sealed record InstalledJumpClone(long JumpCloneId, long LocationId, string LocationKind, string Name, IReadOnlyList<int> ImplantTypeIds);

/// <summary>One install as the store records it: where, the fee, and who the fee went to (0 for none).</summary>
public sealed record JumpCloneInstallRecord(long LocationId, string LocationKind, decimal Fee, long OwnerCorporationId, long OfferingCharacterId);

/// <summary>What a character has installed, and the FILETIME of its last clone jump (0 when none).</summary>
public sealed record JumpCloneState(IReadOnlyList<InstalledJumpClone> Clones, long TimeLastJumpFileTime);

public sealed record JumpCloneJumpOutcome(InstalledJumpClone? Target, bool CooldownActive);

/// <summary>The installed jump clones (migration 0006 of this project), kept in the characters schema beside the character.</summary>
public sealed class PgJumpCloneStore
{
    private readonly NpgsqlDataSource _source;
    private readonly string _schema;

    public PgJumpCloneStore(NpgsqlDataSource source, string schema = PgCharacterStore.DefaultSchema)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(schema, "^[a-z_][a-z0-9_]{0,62}$"))
        {
            throw new ArgumentException($"not a usable schema name: {schema}", nameof(schema));
        }
        _source = source;
        _schema = schema;
    }

    public async Task<JumpCloneState> ReadAsync(long characterId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var lastJump = await ReadLastJumpAsync(connection, transaction, characterId, cancellationToken);
        var clones = await ReadClonesAsync(connection, transaction, characterId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new JumpCloneState(clones, lastJump);
    }

    public async Task<IReadOnlyList<(long JumpCloneId, long OwnerId)>> ReadShipClonesAsync(long shipId, CancellationToken cancellationToken)
    {
        await using var command = _source.CreateCommand(
            $"SELECT jump_clone_id, character_id FROM {_schema}.character_jump_clones WHERE location_id = $1 AND location_kind = 'ship' ORDER BY jump_clone_id");
        command.Parameters.AddWithValue(shipId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        List<(long, long)> clones = [];
        while (await reader.ReadAsync(cancellationToken))
            clones.Add((reader.GetInt64(0), reader.GetInt64(1)));
        return clones;
    }

    /// <summary>Removes the stored bodies at a structure in the transaction that removes the structure.</summary>
    public async Task<IReadOnlyList<(long OwnerId, long CloneId, int[] ImplantTypeIds)>> DestroyAtStructureAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long structureId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand($"""
            DELETE FROM {_schema}.character_jump_clones c
            WHERE c.location_id = $1 AND c.location_kind = 'structure'
            RETURNING c.character_id, c.jump_clone_id,
                ARRAY(SELECT i.type_id FROM {_schema}.character_jump_clone_implants i
                      WHERE i.jump_clone_id = c.jump_clone_id ORDER BY i.slot)
            """, connection, transaction);
        command.Parameters.AddWithValue(structureId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var removed = new List<(long, long, int[])>();
        while (await reader.ReadAsync(cancellationToken))
            removed.Add((reader.GetInt64(0), reader.GetInt64(1), reader.GetFieldValue<int[]>(2)));
        return removed;
    }

    /// <summary>Renames an owned clone and returns its location, or null if no row matched.</summary>
    public async Task<long?> RenameAsync(long characterId, long jumpCloneId, string name, CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand(
            $"UPDATE {_schema}.character_jump_clones SET clone_name = $3 WHERE jump_clone_id = $2 AND character_id = $1 RETURNING location_id");
        command.Parameters.AddWithValue(characterId);
        command.Parameters.AddWithValue(jumpCloneId);
        command.Parameters.AddWithValue(name);
        return (long?)await command.ExecuteScalarAsync(cancellationToken);
    }

    /// <summary>Removes the caller's clone or a passenger's clone aboard the caller's active ship.</summary>
    public async Task<(long OwnerId, InstalledJumpClone Clone)?> DestroyAsync(long characterId, long activeShipId, long jumpCloneId,
        CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand($"""
            DELETE FROM {_schema}.character_jump_clones WHERE jump_clone_id = $1
              AND (character_id = $2 OR (location_kind = 'ship' AND location_id = $3 AND $3 > 0))
            RETURNING character_id, location_id, location_kind, clone_name,
                ARRAY(SELECT type_id FROM {_schema}.character_jump_clone_implants WHERE jump_clone_id = $1 ORDER BY slot)
            """);
        command.Parameters.AddWithValue(jumpCloneId);
        command.Parameters.AddWithValue(characterId);
        command.Parameters.AddWithValue(activeShipId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? (reader.GetInt64(0), new InstalledJumpClone(jumpCloneId, reader.GetInt64(1), reader.GetString(2), reader.GetString(3),
                reader.GetFieldValue<int[]>(4)))
            : null;
    }

    public async Task<long> InsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long characterId, long locationId, string locationKind, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            $"INSERT INTO {_schema}.character_jump_clones(character_id, location_id, location_kind) VALUES ($1, $2, $3) RETURNING jump_clone_id", connection, transaction)
        {
            Parameters = { new() { Value = characterId }, new() { Value = locationId }, new() { Value = locationKind } },
        };
        return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    /// <summary>Counts a character's installed clones inside the caller's transaction.</summary>
    public async Task<int> CountForCharacterAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long characterId,
        CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT count(*) FROM {_schema}.character_jump_clones WHERE character_id = $1", connection, transaction);
        command.Parameters.AddWithValue(characterId);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
    }

    /// <summary>Counts all characters' clones in one physical location inside the caller's transaction.</summary>
    public async Task<int> CountAtAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, long locationId, string locationKind,
        CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT count(*) FROM {_schema}.character_jump_clones WHERE location_id = $1 AND location_kind = $2", connection, transaction)
        {
            Parameters = { new() { Value = locationId }, new() { Value = locationKind } },
        };
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
    }

    /// <summary>Reads one character-owned clone inside the caller's transaction.</summary>
    public async Task<InstalledJumpClone?> FindAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long characterId,
        long jumpCloneId, CancellationToken cancellationToken = default) =>
        (await ReadClonesAsync(connection, transaction, characterId, cancellationToken, jumpCloneId)).SingleOrDefault();

    /// <summary>Records one install's settlement (inside the caller's transaction): the fee, the clone it made, and who was paid.</summary>
    public async Task InsertSettlementAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string operationId, long characterId, long jumpCloneId,
        JumpCloneInstallRecord install, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            $"INSERT INTO {_schema}.character_jump_clone_settlements(operation_id, character_id, jump_clone_id, location_id, location_kind, amount, owner_corporation_id, offering_character_id) " +
            "VALUES ($1, $2, $3, $4, $5, $6, $7, $8)", connection, transaction)
        {
            Parameters =
            {
                new() { Value = operationId }, new() { Value = characterId }, new() { Value = jumpCloneId }, new() { Value = install.LocationId },
                new() { Value = install.LocationKind }, new() { Value = install.Fee }, new() { Value = install.OwnerCorporationId }, new() { Value = install.OfferingCharacterId },
            },
        };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Sets the last clone jump time back to zero, so the next jump has no cooldown.</summary>
    public async Task ResetLastJumpAsync(long characterId, CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand(
            $"UPDATE {_schema}.characters SET time_last_clone_jump_filetime = 0 WHERE id = $1");
        command.Parameters.AddWithValue(characterId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Applies a clone jump inside the caller's transaction. The target becomes the body, while the previous body is recorded at the origin;
    /// a target already at the origin keeps its id. The cooldown is checked before rows move. A remote jump updates the last-jump time;
    /// a same-location switch preserves it. Returns the target as it was, or a cooldown refusal or missing-clone result.
    /// </summary>
    public async Task<JumpCloneJumpOutcome> JumpAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long characterId, long targetCloneId,
        long originLocationId, string originLocationKind, IReadOnlyList<(int Slot, int TypeId)> bodyImplants, int cooldownHours, long nowFileTime,
        CancellationToken cancellationToken = default)
    {
        long lastJump;
        string activeName;
        await using (var body = new NpgsqlCommand(
            $"SELECT time_last_clone_jump_filetime, active_jump_clone_name FROM {_schema}.characters WHERE id = $1 FOR UPDATE", connection, transaction)
        {
            Parameters = { new() { Value = characterId } },
        })
        await using (var reader = await body.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
                return new(null, false);
            lastJump = reader.GetInt64(0);
            activeName = reader.GetString(1);
        }
        if (await FindAsync(connection, transaction, characterId, targetCloneId, cancellationToken) is not { } target)
        {
            return new(null, false);
        }
        if (target.LocationId != originLocationId && cooldownHours > 0 && lastJump > 0
            && lastJump + cooldownHours * TimeSpan.TicksPerHour > nowFileTime)
        {
            return new(null, true);
        }
        await using (var delete = new NpgsqlCommand(
            $"DELETE FROM {_schema}.character_jump_clones WHERE jump_clone_id = $1 AND character_id = $2", connection, transaction)
        {
            Parameters = { new() { Value = targetCloneId }, new() { Value = characterId } },
        })
        {
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }

        var keepId = target.LocationId == originLocationId;
        await using (var insert = new NpgsqlCommand(
            $"INSERT INTO {_schema}.character_jump_clones(jump_clone_id, character_id, location_id, location_kind, clone_name) " +
            "VALUES (COALESCE($1, nextval('" + _schema + ".jump_clone_ids')), $2, $3, $4, $5) RETURNING jump_clone_id", connection, transaction)
        {
            Parameters =
            {
                new() { Value = keepId ? (object)target.JumpCloneId : DBNull.Value },
                new() { Value = characterId },
                new() { Value = originLocationId },
                new() { Value = originLocationKind },
                new() { Value = activeName },
            },
        })
        {
            var replacementId = (long)(await insert.ExecuteScalarAsync(cancellationToken))!;
            foreach (var (slot, typeId) in bodyImplants)
            {
                await using var implant = new NpgsqlCommand(
                    $"INSERT INTO {_schema}.character_jump_clone_implants(jump_clone_id, slot, type_id) VALUES ($1, $2, $3)", connection, transaction)
                {
                    Parameters = { new() { Value = replacementId }, new() { Value = (short)slot }, new() { Value = typeId } },
                };
                await implant.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        await using (var body = new NpgsqlCommand(
            $"UPDATE {_schema}.characters SET active_jump_clone_name = $1, time_last_clone_jump_filetime = $2 WHERE id = $3", connection, transaction)
        {
            Parameters = { new() { Value = target.Name }, new() { Value = keepId ? lastJump : nowFileTime }, new() { Value = characterId } },
        })
        {
            await body.ExecuteNonQueryAsync(cancellationToken);
        }
        return new(target, false);
    }

    private async Task<long> ReadLastJumpAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long characterId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT time_last_clone_jump_filetime FROM {_schema}.characters WHERE id = $1", connection, transaction)
        {
            Parameters = { new() { Value = characterId } },
        };
        return await command.ExecuteScalarAsync(cancellationToken) is long fileTime ? fileTime : 0L;
    }

    private async Task<IReadOnlyList<InstalledJumpClone>> ReadClonesAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long characterId, CancellationToken cancellationToken, long? onlyCloneId = null)
    {
        var clones = new List<(long Id, long LocationId, string Kind, string Name)>();
        await using (var command = new NpgsqlCommand(
            $"SELECT jump_clone_id, location_id, location_kind, clone_name FROM {_schema}.character_jump_clones " +
            "WHERE character_id = $1 AND ($2::bigint IS NULL OR jump_clone_id = $2) ORDER BY jump_clone_id",
            connection, transaction)
        {
            Parameters = { new() { Value = characterId }, new() { Value = (object?)onlyCloneId ?? DBNull.Value } },
        })
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                clones.Add((reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3)));
            }
        }
        var implants = new Dictionary<long, List<int>>();
        await using (var command = new NpgsqlCommand(
            $"SELECT i.jump_clone_id, i.type_id FROM {_schema}.character_jump_clone_implants i " +
            $"JOIN {_schema}.character_jump_clones c ON c.jump_clone_id = i.jump_clone_id " +
            "WHERE c.character_id = $1 AND ($2::bigint IS NULL OR c.jump_clone_id = $2) ORDER BY i.jump_clone_id, i.slot",
            connection, transaction)
        {
            Parameters = { new() { Value = characterId }, new() { Value = (object?)onlyCloneId ?? DBNull.Value } },
        })
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var cloneId = reader.GetInt64(0);
                if (!implants.TryGetValue(cloneId, out var list))
                {
                    implants[cloneId] = list = [];
                }
                list.Add(reader.GetInt32(1));
            }
        }
        return [.. clones.Select(c => new InstalledJumpClone(c.Id, c.LocationId, c.Kind, c.Name,
            implants.TryGetValue(c.Id, out var list) ? list : []))];
    }
}
