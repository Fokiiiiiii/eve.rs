using Npgsql;

namespace Eve.Characters;

/// <summary>
/// The titles of each character (tables <c>character_titles</c> and <c>character_equipped_titles</c>, migration 0013). Owned titles are
/// SDE's; this store only knows the ids.
/// </summary>
public sealed class CharacterTitleStore(NpgsqlDataSource source, string schema)
{
    /// <summary>The owned titles of a character, in the order they were granted, from the offset (the page's start).</summary>
    public async Task<IReadOnlyList<Guid>> OwnedAsync(long characterId, int offset, int limit, CancellationToken cancellationToken = default)
    {
        await using var command = source.CreateCommand(
            $"SELECT title_id FROM {schema}.character_titles WHERE character_id = $1 ORDER BY granted_ms, title_id OFFSET $2 LIMIT $3");
        command.Parameters.Add(new NpgsqlParameter { Value = characterId });
        command.Parameters.Add(new NpgsqlParameter { Value = offset });
        command.Parameters.Add(new NpgsqlParameter { Value = limit });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var titles = new List<Guid>();
        while (await reader.ReadAsync(cancellationToken))
            titles.Add(reader.GetGuid(0));
        return titles;
    }

    /// <summary>The number of titles a character owns.</summary>
    public async Task<long> OwnedCountAsync(long characterId, CancellationToken cancellationToken = default)
    {
        await using var command = source.CreateCommand($"SELECT count(*) FROM {schema}.character_titles WHERE character_id = $1");
        command.Parameters.Add(new NpgsqlParameter { Value = characterId });
        return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    /// <summary>The title a character wears, or null when it wears none.</summary>
    public async Task<Guid?> EquippedAsync(long characterId, CancellationToken cancellationToken = default)
    {
        await using var command = source.CreateCommand($"SELECT title_id FROM {schema}.character_equipped_titles WHERE character_id = $1");
        command.Parameters.Add(new NpgsqlParameter { Value = characterId });
        return await command.ExecuteScalarAsync(cancellationToken) is Guid title ? title : null;
    }

    /// <summary>Grants an owned title (a reward's effect). Granting a title the character owns changes nothing.</summary>
    public async Task<bool> GrantAsync(long characterId, Guid titleId, long nowMs, CancellationToken cancellationToken = default)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        return await GrantAsync(connection, null, characterId, titleId, nowMs, cancellationToken);
    }

    public async Task<bool> GrantAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, long characterId,
        Guid titleId, long nowMs, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            $"INSERT INTO {schema}.character_titles (character_id, title_id, granted_ms) VALUES ($1, $2, $3) ON CONFLICT (character_id, title_id) DO NOTHING",
            connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = characterId });
        command.Parameters.Add(new NpgsqlParameter { Value = titleId });
        command.Parameters.Add(new NpgsqlParameter { Value = nowMs });
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async Task<IReadOnlySet<(short SourceKind, Guid SourceId, Guid MilestoneId, Guid RewardId)>> ClaimedAchievementRewardsAsync(long characterId, CancellationToken cancellationToken = default)
    {
        await using var command = source.CreateCommand(
            $"SELECT source_kind, source_id, milestone_id, reward_id FROM {schema}.achievement_title_claims WHERE character_id = $1");
        command.Parameters.Add(new NpgsqlParameter { Value = characterId });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new HashSet<(short, Guid, Guid, Guid)>();
        while (await reader.ReadAsync(cancellationToken))
            result.Add((reader.GetInt16(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetGuid(3)));
        return result;
    }

    /// <summary>Records claims and applies their grants in one transaction. False means a required reward was already claimed, or no reward remained.</summary>
    public async Task<bool> ClaimAchievementRewardsAsync(long characterId, short sourceKind, Guid sourceId, Guid milestoneId,
        IReadOnlyList<Guid> rewards, bool all,
        Func<NpgsqlConnection, NpgsqlTransaction, Guid, CancellationToken, Task> grant, CancellationToken cancellationToken = default)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var character = new NpgsqlCommand(
            $"SELECT 1 FROM {schema}.characters WHERE id = $1 AND deleted_at IS NULL FOR UPDATE", connection, transaction))
        {
            character.Parameters.Add(new NpgsqlParameter { Value = characterId });
            if (await character.ExecuteScalarAsync(cancellationToken) is null)
                return false;
        }

        var claimed = false;
        foreach (var reward in rewards)
        {
            await using var claim = new NpgsqlCommand($"""
                INSERT INTO {schema}.achievement_title_claims (character_id, source_kind, source_id, milestone_id, reward_id)
                VALUES ($1, $2, $3, $4, $5) ON CONFLICT DO NOTHING
                """, connection, transaction);
            foreach (var arg in new object[] { characterId, sourceKind, sourceId, milestoneId, reward })
                claim.Parameters.Add(new NpgsqlParameter { Value = arg });
            if (await claim.ExecuteNonQueryAsync(cancellationToken) == 0)
            {
                if (!all)
                    return false;
                continue;
            }

            await grant(connection, transaction, reward, cancellationToken);
            claimed = true;
        }

        if (claimed)
            await transaction.CommitAsync(cancellationToken);
        return claimed;
    }

    /// <summary>Revokes an owned title and removes it from the worn slot in the same transaction.</summary>
    public async Task<bool> RevokeAsync(long characterId, Guid titleId, CancellationToken cancellationToken = default) =>
        (await RevokeWithEquipmentAsync(characterId, titleId, cancellationToken)).Removed;

    public async Task<(bool Removed, bool WasEquipped)> RevokeWithEquipmentAsync(long characterId, Guid titleId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var lockOwned = new NpgsqlCommand(
            $"SELECT 1 FROM {schema}.character_titles WHERE character_id = $1 AND title_id = $2 FOR UPDATE",
            connection, transaction))
        {
            lockOwned.Parameters.Add(new NpgsqlParameter { Value = characterId });
            lockOwned.Parameters.Add(new NpgsqlParameter { Value = titleId });
            if (await lockOwned.ExecuteScalarAsync(cancellationToken) is null)
                return (false, false);
        }
        await using var removeOwned = new NpgsqlCommand(
            $"""
            DELETE FROM {schema}.character_titles t WHERE t.character_id = $1 AND t.title_id = $2
            RETURNING EXISTS (
                SELECT 1 FROM {schema}.character_equipped_titles e WHERE e.character_id = t.character_id AND e.title_id = t.title_id)
            """,
            connection,
            transaction);
        removeOwned.Parameters.Add(new NpgsqlParameter { Value = characterId });
        removeOwned.Parameters.Add(new NpgsqlParameter { Value = titleId });
        var removed = await removeOwned.ExecuteScalarAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return (removed is bool, removed is true);
    }

    /// <summary>Wears an owned title. False when the character does not own it (nothing changes then).</summary>
    public async Task<bool> EquipAsync(long characterId, Guid titleId, CancellationToken cancellationToken = default)
    {
        await using var command = source.CreateCommand($"""
            INSERT INTO {schema}.character_equipped_titles (character_id, title_id)
            SELECT $1, $2 FROM {schema}.character_titles WHERE character_id = $1 AND title_id = $2 FOR KEY SHARE
            ON CONFLICT (character_id) DO UPDATE SET title_id = EXCLUDED.title_id
            """);
        command.Parameters.Add(new NpgsqlParameter { Value = characterId });
        command.Parameters.Add(new NpgsqlParameter { Value = titleId });
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    /// <summary>Takes the worn title off (a character that wears none keeps none).</summary>
    public async Task UnequipAsync(long characterId, CancellationToken cancellationToken = default)
    {
        await using var command = source.CreateCommand($"DELETE FROM {schema}.character_equipped_titles WHERE character_id = $1");
        command.Parameters.Add(new NpgsqlParameter { Value = characterId });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
