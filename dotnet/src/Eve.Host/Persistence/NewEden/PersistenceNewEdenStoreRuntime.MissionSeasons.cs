using Eve.Agents;
using Eve.Data;
using Eve.Services.Core;
using Npgsql;

namespace Eve.Host;

public sealed partial class PersistenceNewEdenStoreRuntime
{
    internal sealed class SeasonStore(NpgsqlDataSource source, AgentMissionStore missions, PersistenceNewEdenStoreRuntime rewards)
        : IMissionSeasonStore
    {
        private readonly string _table = $"{missions.Schema}.mission_seasons";
        private readonly string _missions = $"{missions.Schema}.missions";

        public async Task<MissionSeason?> ReadAsync(long character, long start, long end, CancellationToken token)
        {
            await using var connection = await source.OpenConnectionAsync(token);
            return await ReadInAsync(connection, null, character, start, end, token);
        }

        private async Task<MissionSeason?> ReadInAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
            long character, long start, long end, CancellationToken token)
        {
            await using var command = Sql.Command(connection, transaction, $"""
                SELECT season_id, received_at, claims, progress, points, ready_at, claimed_goals,
                    mining_claims, volume, mining_ready_at, mining_started
                FROM {_table} WHERE character_id = $1 AND starts_at = $2 AND ends_at = $3
                """ + (transaction is null ? "" : " FOR UPDATE"), character, start, end);
            await using var reader = await command.ExecuteReaderAsync(token);
            return await reader.ReadAsync(token)
                ? new MissionSeason(reader.GetInt32(0), start, end, reader.GetInt64(1), reader.GetInt32(2),
                    reader.GetInt32(3), reader.GetInt32(4), reader.IsDBNull(5) ? null : reader.GetInt64(5), reader.GetInt32(6),
                    reader.GetInt32(7), reader.GetDecimal(8), reader.IsDBNull(9) ? null : reader.GetInt64(9),
                    reader.IsDBNull(10) ? null : reader.GetInt64(10))
                : null;
        }

        private Task<int> InsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
            long character, MissionSeason state, CancellationToken token) =>
            Sql.ExecuteAsync(connection, transaction, $"""
                INSERT INTO {_table} (character_id, starts_at, ends_at, season_id, received_at)
                VALUES ($1, $2, $3, $4, $5) ON CONFLICT DO NOTHING
                """, token, character, state.Start, state.End, state.SeasonId, state.Received);

        private Task<int> SaveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
            long character, MissionSeason state, CancellationToken token) =>
            Sql.ExecuteAsync(connection, transaction, $"""
                UPDATE {_table} SET received_at = $4, claims = $5, progress = $6, points = $7,
                    ready_at = $8::bigint, claimed_goals = $9, mining_claims = $10, volume = $11,
                    mining_ready_at = $12::bigint, mining_started = $13::bigint
                WHERE character_id = $1 AND starts_at = $2 AND ends_at = $3
                """, token, character, state.Start, state.End, state.Received, state.Claims, state.Count,
                state.Points, state.ReadyAt, state.ClaimedGoals, state.MiningClaims, state.Volume,
                state.MiningReadyAt, state.MiningStarted);

        public async Task<MissionSeason?> SelectAsync(long character, MissionSeason choice, CancellationToken token)
        {
            await using var connection = await source.OpenConnectionAsync(token);
            await using var transaction = await connection.BeginTransactionAsync(token);
            await InsertAsync(connection, transaction, character, choice, token);
            var saved = await ReadInAsync(connection, transaction, character, choice.Start, choice.End, token);
            await transaction.CommitAsync(token);
            return saved?.SeasonId == choice.SeasonId ? saved : null;
        }

        // The mission owner holds the completed row until its transaction commits.
        internal async Task<MissionSeason?> CompleteInAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
            long character, long agent, MissionSeason run, long now, CancellationToken token)
        {
            await using (var command = Sql.Command(connection, transaction, $"""
                SELECT mission_type_label, dungeon_instance_id FROM {_missions}
                WHERE character_id = $1 AND agent_id = $2 AND state = $3 AND NOT important
                """, character, agent, (int)AgentMissionState.Completed))
            await using (var row = await command.ExecuteReaderAsync(token))
            {
                if (!await row.ReadAsync(token) || AgentMissionKindRules.MissionKindOf(row.GetString(0)) != "encounter" ||
                    run.IsWarpath && (row.IsDBNull(1) || row.GetInt64(1) <= 0)) return null;
            }
            if (run.IsWarpath) await InsertAsync(connection, transaction, character, run, token);
            var state = await ReadInAsync(connection, transaction, character, run.Start, run.End, token);
            if (state is null || state.IsWarpath != run.IsWarpath || state.Complete(now) is not { } next) return null;
            await SaveAsync(connection, transaction, character, next, token);
            return next;
        }

        internal async Task<MissionSeason?> MineInAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
            MissionSeason run, Eve.Ships.OreMinedEvent ore, long at, int faction, decimal volume, CancellationToken token)
        {
            var state = await ReadInAsync(connection, transaction, ore.CharacterId, run.Start, run.End, token);
            if (state?.Mine(at, faction, ore.OreTypeId, ore.Quantity, volume) is not { } next) return null;
            await SaveAsync(connection, transaction, ore.CharacterId, next, token);
            return next;
        }

        public async Task<SeasonClaim?> ClaimAsync(long character, long account, MissionSeason run, long id,
            bool goal, long now, CancellationToken token)
        {
            await rewards._gate.WaitAsync(token);
            try
            {
                await using var connection = await source.OpenConnectionAsync(token);
                await using var transaction = await connection.BeginTransactionAsync(token);
                var state = await ReadInAsync(connection, transaction, character, run.Start, run.End, token);
                if (state is null || state.SeasonId != run.SeasonId) return null;
                var next = goal ? state.ClaimGoal(id) : state.ClaimChallenge(id, now);
                if (next is null) return null;
                if (next == state) return new SeasonClaim(state, next, false);

                var mining = !goal && id == state.MiningId;
                var reward = goal ? state.Goals[(int)id].Reward : mining ? state.MiningStep.Reward : state.Step.Reward;
                var granted = false;
                if (reward is not null)
                {
                    var key = FormattableString.Invariant($"season:{state.Start}:{state.SeasonId}:{character}:{goal}:{id}");
                    var label = state.IsWarpath ? "Capsuleer Day XXIII: Warpath" :
                        goal ? $"Campaign Trail: {state.Goals[(int)id].Points} points" :
                        mining ? "Gallente Mining" : "Gallente Security Missions";
                    granted = await rewards.AddGiftInAsync(connection, transaction, account, reward.TypeId, reward.Quantity, label, key, token);
                }
                await SaveAsync(connection, transaction, character, next, token);
                await transaction.CommitAsync(token);
                return new SeasonClaim(state, next, granted);
            }
            finally
            {
                rewards._gate.Release();
            }
        }
    }
}
