using Eve.Data;
using Npgsql;

namespace Eve.Inventory;

public sealed record PendingCrateReward(long Id, long CrateId, string Kind, long RewardId, long DestinationId, int DestinationFlag, string? Bundle);

public sealed partial class PgItemStore
{
    public Task AddCrateRewardAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Item crate,
        string kind, long rewardId, string? bundle, CancellationToken token) =>
        Sql.ExecuteAsync(connection, transaction, $"""
            INSERT INTO {_schema}.pending_crate_rewards
                (character_id, crate_id, kind, reward_id, destination_id, destination_flag, bundle)
            VALUES ($1, $2, $3, $4, $5, $6, $7)
            """, token, crate.OwnerId, crate.Id, kind, rewardId, crate.LocationId, crate.Flag, bundle);

    public async Task<IReadOnlyList<PendingCrateReward>> PendingCrateRewardsAsync(long characterId, CancellationToken token)
    {
        await using var connection = await _source.OpenConnectionAsync(token);
        await using var command = Sql.Command(connection, null, $"""
            SELECT id, crate_id, kind, reward_id, destination_id, destination_flag, bundle
            FROM {_schema}.pending_crate_rewards WHERE character_id = $1 ORDER BY id
            """, characterId);
        await using var reader = await command.ExecuteReaderAsync(token);
        var rewards = new List<PendingCrateReward>();
        while (await reader.ReadAsync(token))
            rewards.Add(ReadCrateReward(reader));
        return rewards;
    }

    // A failed grant rolls back the deletion. Recovery targets the exact opening it read, even if a later one exists.
    public async Task<PendingCrateReward?> TakeCrateRewardAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long characterId, long crateId, string kind, long rewardId, long claimId, CancellationToken token)
    {
        await using var command = Sql.Command(connection, transaction, $"""
            DELETE FROM {_schema}.pending_crate_rewards WHERE id = (
                SELECT id FROM {_schema}.pending_crate_rewards
                WHERE character_id = $1 AND kind = $2 AND reward_id = $3
                    AND ($2 = 'item' OR crate_id = $4) AND ($5 = 0 OR id = $5)
                ORDER BY id LIMIT 1 FOR UPDATE
            )
            RETURNING id, crate_id, kind, reward_id, destination_id, destination_flag, bundle
            """, characterId, kind, rewardId, crateId, claimId);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? ReadCrateReward(reader) : null;
    }

    private static PendingCrateReward ReadCrateReward(NpgsqlDataReader reader) =>
        new(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetInt64(3),
            reader.GetInt64(4), reader.GetInt32(5), reader.IsDBNull(6) ? null : reader.GetString(6));
}
