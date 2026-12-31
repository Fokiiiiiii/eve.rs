using System.Text.Json;
using Eve.Data;
using Eve.Events;
using Eve.Scheduler;
using Npgsql;
using NpgsqlTypes;

namespace Eve.Agents;

public enum AgentMissionState
{
    Allocated = 0,
    Offered = 1,
    Accepted = 2,
    Failed = 3,
    Completed = 4,
    Declined = 5,
    Quit = 6,
    CantReplay = 7,
}

/// <summary>What a mission is, as the offer names it. The title is the text the client shows when there is no name id.</summary>
public sealed record AgentMissionContent(
    long MissionId, long NameId, string Title, string MissionTypeLabel, bool Important, long? ExpirationMinutes = null,
    AgentMissionRewards? Rewards = null)
{
    public bool IsAnomic => Title.StartsWith("Anomic ", StringComparison.OrdinalIgnoreCase);
    public bool HasDeclineTimer => !Important && !IsAnomic;
}

public sealed record AgentMissionRewards(
    long RewardTypeId, decimal RewardQuantity, long? BonusRewardTypeId, decimal BonusRewardQuantity,
    long? BonusIntervalMinutes, long LoyaltyPoints);

/// <summary>The durable deadline for one offered or accepted mission.</summary>
public sealed record AgentMissionExpiry(long CharacterId, long AgentId, long ExpiresAtMs);

public sealed record AgentMissionRecord(
    long CharacterId,
    long AgentId,
    AgentMissionState State,
    AgentMissionContent Content,
    DateTimeOffset? OfferedAt,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset? AcceptedAt,
    DateTimeOffset? CompletedAt,
    DateTimeOffset? DeclineUntil,
    DateTimeOffset? QuitAt,
    bool ObjectiveCompleted = false,
    bool LegacyCargoTag = false,
    long? DungeonInstanceId = null,
    long? ChosenSuccessorId = null,
    bool ContainerDelivered = false,
    long? DeliveryContainerId = null)
{
    public string MissionKey => FormattableString.Invariant($"{Content.MissionId}:{AgentId}:{AcceptedAt?.ToUnixTimeMilliseconds()}");
}

/// <summary>A mission state transition and its identifying reference.</summary>
public sealed record AgentMissionChange(
    long CharacterId,
    long AgentId,
    AgentMissionState From,
    AgentMissionState To,
    string Action,
    string Reference,
    long MissionId,
    long MissionNameId = 0,
    string MissionTitle = "");

/// <summary>A decline transition and whether its stored prior timer makes this a second decline inside the free window.</summary>
public sealed record AgentMissionDecline(AgentMissionChange Change, AgentMissionContent Content, bool Penalized);

/// <summary>A transition the state does not allow (for example an accept with no offer). Nothing is changed.</summary>
public sealed class AgentMissionRefusedException(string reason, string message) : Exception(message)
{
    /// <summary>A refused mission transition with a stable reason string.</summary>
    public string Reason { get; } = reason;
}

/// <summary>
/// Each transition locks the mission row and writes its state and journal entry in one transaction. Reusing a journal reference
/// does not add a second transition. Methods that own the transaction announce after commit; caller-transaction methods return
/// a change for the caller to announce after committing.
/// </summary>
public sealed class AgentMissionStore
{
    public const string DefaultSchema = "agents";
    public const string ExpiryJobKind = "agents.mission.expire";
    public const string OfferedTopic = "agent.mission.offered";
    public const string AcceptedTopic = "agents.mission.accepted";
    public const string CompletedTopic = "agents.mission.completed";
    public const string QuitTopic = "agents.mission.quit";
    public const string ExpiredTopic = "agent.mission.expired";
    public const string ExpiredCargoTopic = "agents.mission.expired.cargo";
    public static readonly TimeSpan DefaultExpiry = TimeSpan.FromDays(7);

    public static readonly TimeSpan DeclineReplayDelay = TimeSpan.FromHours(4);

    private readonly NpgsqlDataSource _source;
    private readonly string _schema;
    private readonly DurableScheduler? _scheduler;
    private readonly EventBus? _events;

    /// <summary>The schema the tables live in.</summary>
    public string Schema => _schema;

    public AgentMissionStore(NpgsqlDataSource source, string schema = DefaultSchema, DurableScheduler? scheduler = null, EventBus? events = null)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(schema, "^[a-z_][a-z0-9_]{0,62}$"))
        {
            throw new ArgumentException($"not a usable schema name: {schema}", nameof(schema));
        }
        _source = source;
        _schema = schema;
        _scheduler = scheduler;
        _events = events;
    }

    /// <summary>A transition committed by one of this store's methods.</summary>
    public event Action<AgentMissionChange>? Committed;

    public static IReadOnlyList<Migration> MigrationSet() => Migrations.Embedded(typeof(AgentMissionStore).Assembly, "Migrations");

    public static Task<IReadOnlyList<string>> MigrateAsync(NpgsqlDataSource source, string schema = DefaultSchema, CancellationToken cancellationToken = default) =>
        Migrations.ApplyAsync(source, schema, MigrationSet(), cancellationToken);

    public async Task<IReadOnlyList<AgentMissionRecord>> ReadAsync(long characterId, CancellationToken cancellationToken = default)
    {
        if (characterId <= 0) return [];
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM {_schema}.missions WHERE character_id = $1 ORDER BY agent_id", connection)
        {
            Parameters = { new() { Value = characterId } },
        };
        var rows = new List<AgentMissionRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(ReadRecord(reader));
        }
        return rows;
    }

    /// <summary>The character's completed mission transitions, with their times, in journal order.</summary>
    public Task<IReadOnlyList<(long MissionId, DateTimeOffset CompletedAt)>> ReadCompletedAsync(long characterId, CancellationToken cancellationToken = default) =>
        ReadJournalAsync(characterId, [(int)AgentMissionState.Completed], cancellationToken);

    public async Task<IReadOnlyList<(long MissionId, AgentMissionState State, DateTimeOffset At)>> ReadTransitionsAsync(
        long characterId, long[] missionIds, CancellationToken token)
    {
        if (missionIds.Length == 0) return [];
        await using var connection = await _source.OpenConnectionAsync(token);
        await using var command = new NpgsqlCommand($"""
            SELECT mission_id, to_state, COALESCE(transition_at, created_at) FROM {_schema}.journal
            WHERE character_id = $1 AND mission_id = ANY($2) AND from_state <> to_state ORDER BY id
            """, connection) { Parameters = { new() { Value = characterId }, new() { Value = missionIds } } };
        var rows = new List<(long, AgentMissionState, DateTimeOffset)>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            rows.Add((reader.GetInt64(0), (AgentMissionState)reader.GetInt16(1), reader.GetFieldValue<DateTimeOffset>(2)));
        return rows;
    }

    /// <summary>The missions the character failed or quit (the transitions into Failed or Quit), with their times, from the journal.</summary>
    public Task<IReadOnlyList<(long MissionId, DateTimeOffset At)>> ReadFailedAsync(long characterId, CancellationToken cancellationToken = default) =>
        ReadJournalAsync(characterId, [(int)AgentMissionState.Failed, (int)AgentMissionState.Quit], cancellationToken);

    /// <summary>How the character's last mission with an agent ended (completed, failed, declined or quit), from the journal; null when none has. An offer that ran out is no end.</summary>
    public async Task<(long MissionId, AgentMissionState State)?> ReadLastOutcomeAsync(long characterId, long agentId, CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand($"""
            SELECT mission_id, to_state FROM {_schema}.journal
            WHERE character_id = $1 AND agent_id = $2 AND to_state = ANY($3) AND from_state <> to_state ORDER BY id DESC LIMIT 1
            """);
        command.Parameters.Add(new() { Value = characterId });
        command.Parameters.Add(new() { Value = agentId });
        command.Parameters.Add(new() { Value = new[] { (int)AgentMissionState.Completed, (int)AgentMissionState.Failed, (int)AgentMissionState.Declined, (int)AgentMissionState.Quit } });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? (reader.GetInt64(0), (AgentMissionState)reader.GetInt16(1)) : null;
    }

    private async Task<IReadOnlyList<(long MissionId, DateTimeOffset At)>> ReadJournalAsync(long characterId, int[] toStates, CancellationToken cancellationToken)
    {
        if (characterId <= 0) return [];
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"SELECT mission_id, COALESCE(transition_at, created_at) FROM {_schema}.journal WHERE character_id = $1 AND to_state = ANY($2) ORDER BY id", connection)
        {
            Parameters = { new() { Value = characterId }, new() { Value = toStates } },
        };
        var rows = new List<(long MissionId, DateTimeOffset At)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add((reader.GetInt64(0), reader.GetFieldValue<DateTimeOffset>(1)));
        }
        return rows;
    }

    public async Task<AgentMissionRecord?> ReadAsync(long characterId, long agentId, CancellationToken cancellationToken = default)
    {
        if (characterId <= 0 || agentId <= 0) return null;
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM {_schema}.missions WHERE character_id = $1 AND agent_id = $2", connection)
        {
            Parameters = { new() { Value = characterId }, new() { Value = agentId } },
        };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadRecord(reader) : null;
    }

    public async Task<IReadOnlyList<AgentMissionRecord>> ReadManyAsync(
        IReadOnlyCollection<(long CharacterId, long AgentId)> characterAgentPairs, CancellationToken cancellationToken = default)
    {
        var pairs = characterAgentPairs.Where(pair => pair.CharacterId > 0 && pair.AgentId > 0).Distinct().ToArray();
        if (pairs.Length == 0) return [];
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"""
            SELECT {Columns} FROM {_schema}.missions
            WHERE (character_id, agent_id) IN (
                SELECT character_id, agent_id FROM unnest($1::bigint[], $2::bigint[]) AS requested(character_id, agent_id))
            ORDER BY character_id, agent_id
            """, connection)
        {
            Parameters =
            {
                new() { Value = pairs.Select(pair => pair.CharacterId).ToArray() },
                new() { Value = pairs.Select(pair => pair.AgentId).ToArray() },
            },
        };
        var rows = new List<AgentMissionRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            rows.Add(ReadRecord(reader));
        return rows;
    }

    public async Task ChooseSuccessorAsync(AgentMissionRecord record, long successor, CancellationToken token)
    {
        await using var connection = await _source.OpenConnectionAsync(token);
        await using var command = new NpgsqlCommand($"""
            UPDATE {_schema}.missions SET chosen_successor_id = $1
            WHERE character_id = $2 AND agent_id = $3 AND mission_id = $4 AND accepted_at = $5
                AND state IN (2, 4) AND chosen_successor_id IS NULL
            """, connection)
        {
            Parameters = { new() { Value = successor }, new() { Value = record.CharacterId }, new() { Value = record.AgentId },
                new() { Value = record.Content.MissionId }, new() { Value = record.AcceptedAt!.Value } },
        };
        await command.ExecuteNonQueryAsync(token);
    }

    /// <summary>Stores the first quote for a held mission created before rewards were saved with the offer.</summary>
    public async Task<AgentMissionRewards?> FreezeRewardsAsync(
        AgentMissionRecord record, AgentMissionRewards rewards, CancellationToken cancellationToken)
    {
        await using var command = _source.CreateCommand($"""
            UPDATE {_schema}.missions
            SET reward_snapshot = COALESCE(reward_snapshot, $5)
            WHERE character_id = $1 AND agent_id = $2 AND mission_id = $3
                AND offered_at IS NOT DISTINCT FROM $4 AND state IN (1, 2, 4)
            RETURNING reward_snapshot
            """);
        command.Parameters.Add(new() { Value = record.CharacterId });
        command.Parameters.Add(new() { Value = record.AgentId });
        command.Parameters.Add(new() { Value = record.Content.MissionId });
        command.Parameters.Add(new() { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = (object?)record.OfferedAt ?? DBNull.Value });
        command.Parameters.Add(new() { NpgsqlDbType = NpgsqlDbType.Jsonb, Value = JsonSerializer.Serialize(rewards) });
        return await command.ExecuteScalarAsync(cancellationToken) is string json
            ? JsonSerializer.Deserialize<AgentMissionRewards>(json)
            : null;
    }

    /// <summary>Offers the given mission content to the character through this agent.</summary>
    public Task<AgentMissionChange?> OfferAsync(
        long characterId, long agentId, AgentMissionContent content, DateTimeOffset now, string reference, CancellationToken cancellationToken = default) =>
        ChangeAsync(characterId, agentId, reference, "offered", now, cancellationToken,
            current => OfferRecord(current, characterId, agentId, content, now));

    public Task<AgentMissionChange?> OfferInAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long characterId, long agentId, AgentMissionContent content, DateTimeOffset now, string reference,
        CancellationToken cancellationToken = default)
    {
        Validate(characterId, agentId, reference, "offered");
        return ChangeInAsync(connection, transaction, characterId, agentId, reference, "offered", now, cancellationToken,
            current => OfferRecord(current, characterId, agentId, content, now));
    }

    private static AgentMissionRecord OfferRecord(AgentMissionRecord? current, long characterId, long agentId,
        AgentMissionContent content, DateTimeOffset now)
    {
        if (current?.State == AgentMissionState.Offered) throw Refused("already_offered", "the agent has already offered a mission");
        if (current?.State == AgentMissionState.Accepted) throw Refused("already_accepted", "the mission is already accepted");
        return new AgentMissionRecord(characterId, agentId, AgentMissionState.Offered, content,
            OfferedAt: now, ExpiresAt: ExpiryAt(content, now), AcceptedAt: null, CompletedAt: null,
            DeclineUntil: current?.DeclineUntil is { } until && until > now ? until : null, QuitAt: null);
    }

    /// <summary>
    /// Runs inside the transaction of every accept, so what it writes commits with the accept or not at all; the action it returns runs after the commit.
    /// It refuses the accept by throwing <see cref="AgentMissionRefusedException"/>.
    /// </summary>
    public Func<NpgsqlConnection, NpgsqlTransaction, AgentMissionChange, CancellationToken, Task<Action?>>? Accepting { get; set; }

    /// <summary>Settles the standing losses of a quit or expired accepted mission in its transition transaction.</summary>
    public Func<NpgsqlConnection, NpgsqlTransaction, AgentMissionRecord, DateTimeOffset, CancellationToken, Task>? SettlingFailure { get; set; }

    /// <summary>The character accepts the offer. An offer past its expiry is refused; <see cref="ExpireOffersAsync"/> removes it.</summary>
    public Task<AgentMissionChange?> AcceptAsync(
        long characterId, long agentId, DateTimeOffset now, string reference, CancellationToken cancellationToken = default) =>
        ChangeAsync(characterId, agentId, reference, "accepted", now, cancellationToken, current =>
        {
            if (current?.State != AgentMissionState.Offered) throw Refused("not_offered", "there is no offer to accept");
            if (current.ExpiresAt is { } expires && expires <= now) throw Refused("offer_expired", "the offer has expired");
            return current with { State = AgentMissionState.Accepted, AcceptedAt = now, ExpiresAt = ExpiryAt(current.Content, now) };
        });

    public Task<AgentMissionChange?> DeclineAsync(
        long characterId, long agentId, DateTimeOffset now, string reference, CancellationToken cancellationToken = default) =>
        ChangeAsync(characterId, agentId, reference, "declined", now, cancellationToken, current =>
        {
            current = EnsureDeclinable(current, now);
            return current with { State = AgentMissionState.Declined, ExpiresAt = null, DeclineUntil = DeclineUntilAfter(current, now) };
        });

    /// <summary>Declines inside the caller's transaction and reports whether the existing decline deadline is still active.</summary>
    public async Task<AgentMissionDecline?> DeclineInAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long characterId, long agentId, DateTimeOffset now,
        string reference, CancellationToken cancellationToken = default)
    {
        Validate(characterId, agentId, reference, "declined");
        var penalized = false;
        AgentMissionContent? content = null;
        var change = await ChangeInAsync(connection, transaction, characterId, agentId, reference, "declined", now,
            cancellationToken, current =>
            {
                current = EnsureDeclinable(current, now);
                penalized = current.Content.HasDeclineTimer && current.DeclineUntil is { } until && until > now;
                content = current.Content;
                return current with
                {
                    State = AgentMissionState.Declined,
                    ExpiresAt = null,
                    DeclineUntil = DeclineUntilAfter(current, now),
                };
            });
        return change is null ? null : new AgentMissionDecline(change, content!, penalized);
    }

    private static AgentMissionRecord EnsureDeclinable(AgentMissionRecord? current, DateTimeOffset now)
    {
        if (current?.State != AgentMissionState.Offered) throw Refused("not_offered", "there is no offer to decline");
        if (current.ExpiresAt is { } expires && expires <= now) throw Refused("offer_expired", "the offer has expired");
        return current;
    }

    private static DateTimeOffset? DeclineUntilAfter(AgentMissionRecord current, DateTimeOffset now) =>
        current.Content.HasDeclineTimer ? now + DeclineReplayDelay : current.DeclineUntil;

    /// <summary>The character quits the accepted mission.</summary>
    public Task<AgentMissionChange?> QuitAsync(
        long characterId, long agentId, DateTimeOffset now, string reference, CancellationToken cancellationToken = default) =>
        ChangeAsync(characterId, agentId, reference, "quit", now, cancellationToken, current =>
        {
            if (current?.State != AgentMissionState.Accepted) throw Refused("not_accepted", "there is no accepted mission to quit");
            if (current.ExpiresAt is { } expires && expires <= now) throw Refused("mission_expired", "the mission has expired");
            return current with { State = AgentMissionState.Quit, QuitAt = now, ExpiresAt = null };
        });

    /// <summary>Resets a non-allocated mission to Allocated; refuses when the agent has no mission to reset.</summary>
    public Task<AgentMissionChange?> ResetAsync(long characterId, long agentId, DateTimeOffset now, string reference, CancellationToken cancellationToken = default) =>
        ChangeAsync(characterId, agentId, reference, "reset", now, cancellationToken, current =>
        {
            if (current is null) throw Refused("not_held", "there is no mission with this agent to reset");
            return current with { State = AgentMissionState.Allocated, OfferedAt = null, ExpiresAt = null, AcceptedAt = null, CompletedAt = null, DeclineUntil = null, QuitAt = null };
        });

    public Task<AgentMissionChange?> FailAsync(
        long characterId, long agentId, DateTimeOffset now, string reference, CancellationToken cancellationToken = default,
        DateTimeOffset? dungeonAcceptance = null) =>
        ChangeAsync(characterId, agentId, reference, "failed", now, cancellationToken, current =>
        {
            if (current?.State != AgentMissionState.Accepted) throw Refused("not_accepted", "there is no accepted mission to fail");
            if (dungeonAcceptance.HasValue && (current.ObjectiveCompleted || current.AcceptedAt != dungeonAcceptance))
                throw Refused("stale_dungeon", "this dungeon no longer owns an unfinished objective");
            return current with { State = AgentMissionState.Failed };
        });

    /// <summary>Resets the current offer to Allocated. Repeated requests produce no additional transition or notice.</summary>
    public async Task<AgentMissionChange?> RemoveOfferAsync(
        long characterId, long agentId, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var current = await ReadAsync(characterId, agentId, cancellationToken);
        if (current is null || current.State == AgentMissionState.Allocated) return null;
        if (current.State != AgentMissionState.Offered)
            throw Refused("not_offered", "there is no offer to remove");

        var offeredAt = current.OfferedAt?.ToUnixTimeMilliseconds() ?? 0;
        var reference = $"offer-removed:{characterId}:{agentId}:{current.Content.MissionId}:{offeredAt}";
        return await ChangeAsync(characterId, agentId, reference, "offer_removed", now, cancellationToken, record =>
        {
            if (record?.State != AgentMissionState.Offered)
                throw Refused("not_offered", "there is no offer to remove");
            return record with
            {
                State = AgentMissionState.Allocated,
                OfferedAt = null,
                ExpiresAt = null,
                AcceptedAt = null,
                CompletedAt = null,
                QuitAt = null,
            };
        });
    }

    public async Task<IReadOnlyList<AgentMissionRecord>> ReadAcceptedAsync(CancellationToken cancellationToken = default, long? characterId = null)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM {_schema}.missions WHERE state = {(int)AgentMissionState.Accepted}" +
            (characterId.HasValue ? " AND character_id = $1" : "") + " ORDER BY character_id, agent_id", connection);
        if (characterId is { } owner) command.Parameters.AddWithValue(owner);
        var rows = new List<AgentMissionRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(ReadRecord(reader));
        }
        return rows;
    }

    public async Task ReplayLegacyCargoGrantsAsync(Func<long, long, CancellationToken, Task> grant, CancellationToken token = default)
    {
        await using var connection = await _source.OpenConnectionAsync(token);
        var pending = new List<(long Character, long Agent)>();
        await using (var query = Sql.Command(connection, null,
            $"SELECT character_id, agent_id FROM {_schema}.missions WHERE legacy_cargo_tag IS NULL"))
        await using (var reader = await query.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token)) pending.Add((reader.GetInt64(0), reader.GetInt64(1)));

        foreach (var (character, agent) in pending)
        {
            await grant(character, agent, token);
            await Sql.ExecuteAsync(connection, null,
                $"UPDATE {_schema}.missions SET legacy_cargo_tag = false WHERE character_id = $1 AND agent_id = $2 AND legacy_cargo_tag IS NULL",
                token, character, agent);
        }
    }

    /// <summary>Active mission deadlines, used at startup to restore jobs for records written before deadline jobs were enabled.</summary>
    public async Task<IReadOnlyList<AgentMissionRecord>> ReadActiveAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM {_schema}.missions WHERE state IN (1, 2) ORDER BY character_id, agent_id", connection);
        var rows = new List<AgentMissionRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) rows.Add(ReadRecord(reader));
        return rows;
    }

    /// <summary>Restores a deadline job and backfills the expiry for active records written before deadlines were persisted.</summary>
    public async Task EnsureExpiryScheduledAsync(
        AgentMissionRecord snapshot,
        long? catalogExpirationMinutes,
        CancellationToken cancellationToken = default)
    {
        if (_scheduler is null) return;
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        AgentMissionRecord? current;
        await using (var read = new NpgsqlCommand(
            $"SELECT {Columns} FROM {_schema}.missions WHERE character_id = $1 AND agent_id = $2 FOR UPDATE", connection, transaction)
        {
            Parameters = { new() { Value = snapshot.CharacterId }, new() { Value = snapshot.AgentId } },
        })
        await using (var reader = await read.ExecuteReaderAsync(cancellationToken))
        {
            current = await reader.ReadAsync(cancellationToken) ? ReadRecord(reader) : null;
        }
        if (current?.State is not (AgentMissionState.Offered or AgentMissionState.Accepted))
        {
            await transaction.CommitAsync(cancellationToken);
            return;
        }

        var expirationMinutes = current.Content.ExpirationMinutes ?? catalogExpirationMinutes;
        var baseAt = current.State == AgentMissionState.Accepted
            ? current.AcceptedAt ?? current.OfferedAt
            : current.OfferedAt;
        var expiresAt = current.ExpiresAt ?? ExpiryAt(expirationMinutes, baseAt);
        if (current.Content.ExpirationMinutes != expirationMinutes || current.ExpiresAt != expiresAt)
        {
            await using var update = new NpgsqlCommand($"""
                UPDATE {_schema}.missions SET expiration_minutes = $3, expires_at = $4
                WHERE character_id = $1 AND agent_id = $2
                """, connection, transaction)
            {
                Parameters =
                {
                    new() { Value = current.CharacterId }, new() { Value = current.AgentId },
                    new() { Value = (object?)expirationMinutes ?? DBNull.Value }, new() { Value = (object?)expiresAt ?? DBNull.Value },
                },
            };
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        await PersistExpiryJobAsync(connection, transaction, current with
        {
            Content = current.Content with { ExpirationMinutes = expirationMinutes },
            ExpiresAt = expiresAt,
        }, cancellationToken, OnDuplicate.Keep);
        await transaction.CommitAsync(cancellationToken);
        _scheduler.Wake();
    }

    /// <summary>Completes an accepted mission in a store-owned transaction. Use <see cref="CompleteInAsync"/> to join another transaction.</summary>
    public async Task<AgentMissionChange?> CompleteAsync(
        long characterId, long agentId, DateTimeOffset now, string reference, CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var change = await CompleteInAsync(connection, transaction, characterId, agentId, now, reference, cancellationToken);
        var queuedExpiry = change is { Action: "offer_expired" } && _events is not null;
        if (queuedExpiry)
            await _events!.PublishAsync(connection, transaction, ExpiredTopic, change!, ExpiryJobKey(characterId, agentId), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        if (change is not null)
        {
            _scheduler?.Wake();
            _events?.Wake();
            if (!queuedExpiry) Committed?.Invoke(change);
        }
        return change is { To: AgentMissionState.Completed } ? change : null;
    }

    public async Task<bool> BindDungeonAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        AgentMissionRecord mission, long instanceId, CancellationToken cancellationToken, long? deliveryContainerId = null)
    {
        await using var command = Sql.Command(connection, transaction,
            $"""
            UPDATE {_schema}.missions
            SET dungeon_instance_id = $1, delivery_container_id = $6::bigint, objective_completed = false
            WHERE character_id = $2 AND agent_id = $3 AND state = {(int)AgentMissionState.Accepted}
                AND accepted_at = $4 AND mission_id = $5 AND dungeon_instance_id IS NULL
                AND (NOT objective_completed OR $6::bigint IS NOT NULL AND NOT container_delivered)
            """,
            instanceId, mission.CharacterId, mission.AgentId, mission.AcceptedAt!.Value, mission.Content.MissionId,
            deliveryContainerId);
        command.Parameters[5].NpgsqlDbType = NpgsqlDbType.Bigint;
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<AgentMissionChange?> RecordContainerDeliveryInAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        AgentMissionRecord mission, long containerId, DateTimeOffset now, bool completesObjective, CancellationToken cancellationToken)
    {
        if (mission.DungeonInstanceId is not { } instanceId || mission.AcceptedAt is not { } acceptedAt || mission.DeliveryContainerId != containerId)
            return null;
        var action = completesObjective ? "objective_completed" : "modified";
        var reference = FormattableString.Invariant($"container-delivery:{mission.MissionKey}");
        await using var command = Sql.Command(connection, transaction,
            $"""
            WITH delivered AS (
                UPDATE {_schema}.missions
                SET container_delivered = true, objective_completed = $8
                WHERE character_id = $1 AND agent_id = $2 AND mission_id = $3 AND accepted_at = $4
                    AND dungeon_instance_id = $5 AND delivery_container_id = $6
                    AND state = {(int)AgentMissionState.Accepted} AND NOT container_delivered
                    AND (expires_at IS NULL OR expires_at > $7)
                RETURNING character_id, agent_id, mission_id, state
            )
            INSERT INTO {_schema}.journal (character_id, agent_id, mission_id, from_state, to_state, action, reference, transition_at)
            SELECT character_id, agent_id, mission_id, state, state, $9, $10, $7 FROM delivered
            """,
            mission.CharacterId, mission.AgentId, mission.Content.MissionId, acceptedAt, instanceId, containerId,
            now, completesObjective, action, reference);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1) return null;
        return new AgentMissionChange(mission.CharacterId, mission.AgentId, AgentMissionState.Accepted, AgentMissionState.Accepted,
            action, reference, mission.Content.MissionId, mission.Content.NameId, mission.Content.Title);
    }

    /// <summary>
    /// Lets go of the pocket of an accepted mission that ended before its objective was done; the mission stays accepted and can bind another one.
    /// False when that pocket is not the mission's any more.
    /// </summary>
    public async Task<bool> ReleaseDungeonAsync(AgentMissionRecord mission, long instanceId, CancellationToken cancellationToken = default,
        bool reopenUndelivered = false)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var command = Sql.Command(connection, null,
            $"""
            UPDATE {_schema}.missions SET dungeon_instance_id = NULL, delivery_container_id = NULL, objective_completed = false
            WHERE character_id = $1 AND agent_id = $2 AND state = {(int)AgentMissionState.Accepted}
                AND accepted_at = $3 AND dungeon_instance_id = $4 AND mission_id = $5
                AND (NOT objective_completed OR $6 AND NOT container_delivered)
            """,
            mission.CharacterId, mission.AgentId, mission.AcceptedAt!.Value, instanceId, mission.Content.MissionId, reopenUndelivered);
        var released = await command.ExecuteNonQueryAsync(cancellationToken) == 1;
        if (released)
            Committed?.Invoke(new AgentMissionChange(mission.CharacterId, mission.AgentId, AgentMissionState.Accepted,
                AgentMissionState.Accepted, "dungeon_moved", $"dungeon-released:{instanceId}",
                mission.Content.MissionId, mission.Content.NameId, mission.Content.Title));
        return released;
    }

    /// <summary>Persists completed objectives without paying or completing the mission; the pilot must turn it in.</summary>
    public async Task<AgentMissionChange?> MarkObjectiveCompletedAsync(
        long characterId, long agentId, DateTimeOffset now, string reference, CancellationToken cancellationToken = default,
        DateTimeOffset? dungeonAcceptance = null)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var change = await MarkObjectiveCompletedInAsync(connection, transaction, characterId, agentId, now, reference,
            cancellationToken, dungeonAcceptance);
        if (change is null) return null;
        await transaction.CommitAsync(cancellationToken);
        Announce(change);
        return change;
    }

    public async Task<AgentMissionChange?> MarkObjectiveCompletedInAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long characterId, long agentId, DateTimeOffset now,
        string reference, CancellationToken cancellationToken, DateTimeOffset? dungeonAcceptance = null, long? dungeonInstanceId = null)
    {
        Validate(characterId, agentId, reference, "objective_completed");
        AgentMissionRecord? current;
        await using (var read = new NpgsqlCommand(
            $"SELECT {Columns} FROM {_schema}.missions WHERE character_id = $1 AND agent_id = $2 FOR UPDATE", connection, transaction)
        {
            Parameters = { new() { Value = characterId }, new() { Value = agentId } },
        })
        await using (var reader = await read.ExecuteReaderAsync(cancellationToken))
        {
            current = await reader.ReadAsync(cancellationToken) ? ReadRecord(reader) : null;
        }
        if (current?.State != AgentMissionState.Accepted || current.ObjectiveCompleted ||
            (dungeonAcceptance.HasValue && current.AcceptedAt != dungeonAcceptance) ||
            (dungeonInstanceId.HasValue && current.DungeonInstanceId != dungeonInstanceId))
            return null;

        await using (var write = new NpgsqlCommand(
            $"UPDATE {_schema}.missions SET objective_completed = true WHERE character_id = $1 AND agent_id = $2", connection, transaction)
        {
            Parameters = { new() { Value = characterId }, new() { Value = agentId } },
        })
        {
            await write.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var journal = new NpgsqlCommand(
            $"INSERT INTO {_schema}.journal (character_id, agent_id, mission_id, from_state, to_state, action, reference, transition_at) VALUES ($1, $2, $3, $4, $4, $5, $6, $7)",
            connection, transaction)
        {
            Parameters =
            {
                new() { Value = characterId }, new() { Value = agentId }, new() { Value = current.Content.MissionId },
                new() { Value = (short)AgentMissionState.Accepted }, new() { Value = "objective_completed" },
                new() { Value = reference }, new() { Value = now },
            },
        })
        {
            await journal.ExecuteNonQueryAsync(cancellationToken);
        }
        return new AgentMissionChange(characterId, agentId, AgentMissionState.Accepted,
            AgentMissionState.Accepted, "objective_completed", reference, current.Content.MissionId);
    }

    /// <summary>Expires every overdue offer or accepted mission (state back to allocated), idempotent per deadline.</summary>
    public async Task<IReadOnlyList<AgentMissionChange>> ExpireDueAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var find = new NpgsqlCommand(
            $"SELECT character_id, agent_id, expires_at FROM {_schema}.missions WHERE state IN (1, 2) AND expires_at <= $1 ORDER BY character_id, agent_id",
            connection)
        {
            Parameters = { new() { Value = now } },
        };
        var due = new List<(long CharacterId, long AgentId, DateTimeOffset ExpiresAt)>();
        await using (var reader = await find.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                due.Add((reader.GetInt64(0), reader.GetInt64(1), reader.GetFieldValue<DateTimeOffset>(2)));
            }
        }
        var changes = new List<AgentMissionChange>();
        foreach (var offer in due)
        {
            var reference = ExpiryReference(offer.CharacterId, offer.AgentId, offer.ExpiresAt);
            var change = await ChangeAsync(offer.CharacterId, offer.AgentId, reference, "offer_expired", now, cancellationToken, current =>
            {
                if (current?.State is not (AgentMissionState.Offered or AgentMissionState.Accepted) ||
                    current.ExpiresAt != offer.ExpiresAt || offer.ExpiresAt > now)
                {
                    throw Refused("not_due", "the mission deadline is no longer due");
                }
                return current with { State = current.State == AgentMissionState.Accepted ? AgentMissionState.Failed : AgentMissionState.Allocated, ExpiresAt = null };
            }).ConfigureAwait(false);
            if (change is not null) changes.Add(change);
        }
        return changes;
    }

    /// <summary>Expires a mission in the scheduler job's transaction after checking its state and exact deadline under a row lock.</summary>
    public async Task<AgentMissionChange?> ExpireInAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        AgentMissionExpiry expiry,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        if (expiry.CharacterId <= 0 || expiry.AgentId <= 0 || expiry.ExpiresAtMs <= 0) return null;
        AgentMissionRecord? current;
        await using (var read = new NpgsqlCommand(
            $"SELECT {Columns} FROM {_schema}.missions WHERE character_id = $1 AND agent_id = $2 FOR UPDATE", connection, transaction)
        {
            Parameters = { new() { Value = expiry.CharacterId }, new() { Value = expiry.AgentId } },
        })
        await using (var reader = await read.ExecuteReaderAsync(cancellationToken))
        {
            current = await reader.ReadAsync(cancellationToken) ? ReadRecord(reader) : null;
        }
        var expectedExpiry = DateTimeOffset.FromUnixTimeMilliseconds(expiry.ExpiresAtMs);
        if (current?.State is not (AgentMissionState.Offered or AgentMissionState.Accepted) ||
            current.ExpiresAt?.ToUnixTimeMilliseconds() != expiry.ExpiresAtMs || expectedExpiry > now)
            return null;

        return await ChangeInAsync(connection, transaction, expiry.CharacterId, expiry.AgentId,
            ExpiryReference(expiry.CharacterId, expiry.AgentId, expectedExpiry), "offer_expired", now, cancellationToken,
            record => record is { State: AgentMissionState.Offered or AgentMissionState.Accepted } &&
                      record.ExpiresAt?.ToUnixTimeMilliseconds() == expiry.ExpiresAtMs && expectedExpiry <= now
                ? record with { State = record.State == AgentMissionState.Accepted ? AgentMissionState.Failed : AgentMissionState.Allocated, ExpiresAt = null }
                : throw Refused("not_due", "the mission deadline is no longer due"));
    }

    private static AgentMissionRefusedException Refused(string reason, string message) => new(reason, message);

    /// <summary>Applies a transition and writes its journal entry in a store-owned transaction; returns null when the reference is already in the journal.</summary>
    private async Task<AgentMissionChange?> ChangeAsync(
        long characterId,
        long agentId,
        string reference,
        string action,
        DateTimeOffset at,
        CancellationToken cancellationToken,
        Func<AgentMissionRecord?, AgentMissionRecord> next)
    {
        Validate(characterId, agentId, reference, action);
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var change = await ChangeInAsync(connection, transaction, characterId, agentId, reference, action, at, cancellationToken, next);
        var accepted = change is { Action: "accepted" } && Accepting is { } accepting
            ? await accepting(connection, transaction, change, cancellationToken)
            : null;
        await transaction.CommitAsync(cancellationToken);
        if (change is not null)
        {
            _scheduler?.Wake();
            if (action is "offered" or "accepted" or "completed" or "quit" or "offer_expired") _events?.Wake();
            accepted?.Invoke();
            Committed?.Invoke(change);
        }
        return change;
    }

    private static void Validate(long characterId, long agentId, string reference, string action)
    {
        if (characterId <= 0) throw new ArgumentOutOfRangeException(nameof(characterId), "the character id must be positive");
        if (agentId <= 0) throw new ArgumentOutOfRangeException(nameof(agentId), "the agent id must be positive");
        if (string.IsNullOrWhiteSpace(reference) || reference.Length > 128) throw new ArgumentException("a reference has 1 to 128 characters", nameof(reference));
        if (string.IsNullOrWhiteSpace(action) || action.Length > 32) throw new ArgumentException("an action has 1 to 32 characters", nameof(action));
    }

    /// <summary>
    /// The change inside the caller's transaction (no commit and no notice): null when the reference is already in the journal. The caller commits,
    /// and then raises the notice with <see cref="Announce"/> for a change it made.
    /// </summary>
    private async Task<AgentMissionChange?> ChangeInAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long characterId,
        long agentId,
        string reference,
        string action,
        DateTimeOffset at,
        CancellationToken cancellationToken,
        Func<AgentMissionRecord?, AgentMissionRecord> next)
    {
        await using (var create = new NpgsqlCommand(
            $"INSERT INTO {_schema}.missions (character_id, agent_id) VALUES ($1, $2) ON CONFLICT DO NOTHING", connection, transaction)
        {
            Parameters = { new() { Value = characterId }, new() { Value = agentId } },
        })
        {
            await create.ExecuteNonQueryAsync(cancellationToken);
        }

        AgentMissionRecord? current;
        await using (var read = new NpgsqlCommand(
            $"SELECT {Columns} FROM {_schema}.missions WHERE character_id = $1 AND agent_id = $2 FOR UPDATE", connection, transaction)
        {
            Parameters = { new() { Value = characterId }, new() { Value = agentId } },
        })
        await using (var reader = await read.ExecuteReaderAsync(cancellationToken))
        {
            current = await reader.ReadAsync(cancellationToken) ? ReadRecord(reader) : null;
        }
        if (current is not null && current.State == AgentMissionState.Allocated && action != "offered") current = null;

        await using (var seen = new NpgsqlCommand(
            $"SELECT 1 FROM {_schema}.journal WHERE reference = $1 AND character_id = $2 AND agent_id = $3", connection, transaction)
        {
            Parameters = { new() { Value = reference }, new() { Value = characterId }, new() { Value = agentId } },
        })
        {
            if (await seen.ExecuteScalarAsync(cancellationToken) is not null)
            {
                return null;
            }
        }

        var from = current?.State ?? AgentMissionState.Allocated;
        var updated = next(current);
        var to = updated.State;

        await using (var write = new NpgsqlCommand(
            $"""
            INSERT INTO {_schema}.missions (character_id, agent_id, state, mission_id, name_id, title, mission_type_label, important,
                offered_at, expires_at, accepted_at, completed_at, decline_until, quit_at, objective_completed, expiration_minutes, legacy_cargo_tag, dungeon_instance_id, chosen_successor_id, reward_snapshot, container_delivered, delivery_container_id)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15, $16, $17, $18, $19, $20, $21, $22)
            ON CONFLICT (character_id, agent_id) DO UPDATE SET state = EXCLUDED.state, mission_id = EXCLUDED.mission_id,
                name_id = EXCLUDED.name_id, title = EXCLUDED.title, mission_type_label = EXCLUDED.mission_type_label,
                important = EXCLUDED.important, offered_at = EXCLUDED.offered_at, expires_at = EXCLUDED.expires_at,
                accepted_at = EXCLUDED.accepted_at, completed_at = EXCLUDED.completed_at, decline_until = EXCLUDED.decline_until,
                quit_at = EXCLUDED.quit_at, objective_completed = EXCLUDED.objective_completed,
                expiration_minutes = EXCLUDED.expiration_minutes, legacy_cargo_tag = EXCLUDED.legacy_cargo_tag,
                dungeon_instance_id = EXCLUDED.dungeon_instance_id, chosen_successor_id = EXCLUDED.chosen_successor_id,
                reward_snapshot = EXCLUDED.reward_snapshot, container_delivered = EXCLUDED.container_delivered,
                delivery_container_id = EXCLUDED.delivery_container_id
            """,
            connection, transaction)
        {
            Parameters =
            {
                new() { Value = characterId }, new() { Value = agentId }, new() { Value = (short)to },
                new() { Value = updated.Content.MissionId }, new() { Value = updated.Content.NameId },
                new() { Value = updated.Content.Title }, new() { Value = updated.Content.MissionTypeLabel },
                new() { Value = updated.Content.Important },
                new() { Value = (object?)updated.OfferedAt ?? DBNull.Value },
                new() { Value = (object?)updated.ExpiresAt ?? DBNull.Value },
                new() { Value = (object?)updated.AcceptedAt ?? DBNull.Value },
                new() { Value = (object?)updated.CompletedAt ?? DBNull.Value },
                new() { Value = (object?)updated.DeclineUntil ?? DBNull.Value },
                new() { Value = (object?)updated.QuitAt ?? DBNull.Value },
                new() { Value = updated.ObjectiveCompleted },
                new() { Value = (object?)updated.Content.ExpirationMinutes ?? DBNull.Value },
                new() { Value = updated.LegacyCargoTag }, new() { Value = (object?)updated.DungeonInstanceId ?? DBNull.Value },
                new() { Value = (object?)updated.ChosenSuccessorId ?? DBNull.Value },
                new() { NpgsqlDbType = NpgsqlDbType.Jsonb, Value = updated.Content.Rewards is { } rewards
                    ? JsonSerializer.Serialize(rewards) : DBNull.Value },
                new() { Value = updated.ContainerDelivered },
                new() { Value = (object?)updated.DeliveryContainerId ?? DBNull.Value },
            },
        })
        {
            await write.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var journal = new NpgsqlCommand(
            $"""
            INSERT INTO {_schema}.journal (character_id, agent_id, mission_id, from_state, to_state, action, reference, transition_at)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8)
            """,
            connection, transaction)
        {
            Parameters =
            {
                new() { Value = characterId }, new() { Value = agentId }, new() { Value = updated.Content.MissionId },
                new() { Value = (short)from }, new() { Value = (short)to }, new() { Value = action }, new() { Value = reference },
                new() { Value = at },
            },
        })
        {
            await journal.ExecuteNonQueryAsync(cancellationToken);
        }

        await PersistExpiryJobAsync(connection, transaction, updated, cancellationToken);
        if (from == AgentMissionState.Accepted && action is ("quit" or "offer_expired") && SettlingFailure is { } settle)
            await settle(connection, transaction, updated, at, cancellationToken);

        var change = new AgentMissionChange(characterId, agentId, from, to, action, reference, updated.Content.MissionId,
            updated.Content.NameId, updated.Content.Title);
        var topic = action switch
        {
            "offered" => OfferedTopic,
            "accepted" => AcceptedTopic,
            "completed" => CompletedTopic,
            "quit" => QuitTopic,
            "offer_expired" when from == AgentMissionState.Accepted => ExpiredCargoTopic,
            _ => null,
        };
        if (topic is not null && _events is not null)
            await _events.PublishAsync(connection, transaction, topic, topic is QuitTopic or ExpiredCargoTopic ? (object)updated : change,
                $"{characterId.ToString(System.Globalization.CultureInfo.InvariantCulture)}:{agentId.ToString(System.Globalization.CultureInfo.InvariantCulture)}",
                cancellationToken);
        return change;
    }

    private async Task PersistExpiryJobAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        AgentMissionRecord record,
        CancellationToken cancellationToken,
        OnDuplicate onDuplicate = OnDuplicate.Replace)
    {
        if (_scheduler is null) return;
        var key = ExpiryJobKey(record.CharacterId, record.AgentId);
        if ((record.State is AgentMissionState.Offered or AgentMissionState.Accepted) && record.ExpiresAt is { } expiresAt)
        {
            var expiresAtMs = expiresAt.ToUnixTimeMilliseconds();
            await _scheduler.ScheduleAsync(connection, transaction, new JobSpec(ExpiryJobKind, expiresAtMs)
            {
                Key = key,
                Payload = new AgentMissionExpiry(record.CharacterId, record.AgentId, expiresAtMs),
                OnDuplicate = onDuplicate,
            }, cancellationToken);
        }
        else
        {
            await _scheduler.CancelAsync(connection, transaction, ExpiryJobKind, key, cancellationToken);
        }
    }

    public static string ExpiryJobKey(long characterId, long agentId) => $"{characterId}:{agentId}";

    private static string ExpiryReference(long characterId, long agentId, DateTimeOffset expiresAt) =>
        $"mission-expired:{characterId}:{agentId}:{expiresAt.ToUnixTimeMilliseconds()}";

    private static DateTimeOffset? ExpiryAt(AgentMissionContent content, DateTimeOffset now) =>
        ExpiryAt(content.ExpirationMinutes, now);

    private static DateTimeOffset? ExpiryAt(long? expirationMinutes, DateTimeOffset? at) =>
        at is not null && (expirationMinutes ?? (long)DefaultExpiry.TotalMinutes) > 0
            ? at.Value.AddMinutes(expirationMinutes ?? DefaultExpiry.TotalMinutes)
            : null;

    /// <summary>
    /// Completes an accepted mission in the caller's transaction. An overdue mission returns its expiry transition instead of a completion;
    /// the caller must commit that transition without rewards. Announce the committed change after commit.
    /// </summary>
    public async Task<AgentMissionChange?> CompleteInAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long characterId, long agentId, DateTimeOffset now, string reference,
        CancellationToken cancellationToken = default, AgentMissionRecord? deliveredMission = null)
    {
        Validate(characterId, agentId, reference, "completed");
        DateTimeOffset? expiresAt = null;
        await using (var read = new NpgsqlCommand(
            $"SELECT expires_at, mission_id, accepted_at, container_delivered FROM {_schema}.missions WHERE character_id = $1 AND agent_id = $2 AND state = {(int)AgentMissionState.Accepted} FOR UPDATE",
            connection, transaction))
        {
            read.Parameters.AddWithValue(characterId);
            read.Parameters.AddWithValue(agentId);
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            var accepted = await reader.ReadAsync(cancellationToken);
            if (deliveredMission is not null && (!accepted || !reader.GetBoolean(3) ||
                reader.GetInt64(1) != deliveredMission.Content.MissionId || reader.IsDBNull(2) ||
                reader.GetFieldValue<DateTimeOffset>(2) != deliveredMission.AcceptedAt))
                return null;
            if (accepted && !reader.IsDBNull(0))
                expiresAt = reader.GetFieldValue<DateTimeOffset>(0);
        }
        var checkedAt = _scheduler is null ? now : DateTimeOffset.FromUnixTimeMilliseconds(_scheduler.Now);
        if (checkedAt < now) checkedAt = now;
        if (expiresAt is { } expiry && expiry <= checkedAt)
            return await ExpireInAsync(connection, transaction,
                new AgentMissionExpiry(characterId, agentId, expiry.ToUnixTimeMilliseconds()), checkedAt, cancellationToken);
        return await ChangeInAsync(connection, transaction, characterId, agentId, reference, "completed", now, cancellationToken, current =>
        {
            if (current?.State != AgentMissionState.Accepted) throw Refused("not_accepted", "there is no accepted mission to complete");
            return current with { State = AgentMissionState.Completed, CompletedAt = now };
        });
    }

    /// <summary>Tells the sessions of a change the caller committed (see <see cref="CompleteInAsync"/>).</summary>
    public void Announce(AgentMissionChange change) => Committed?.Invoke(change);

    private const string Columns =
        "character_id, agent_id, state, mission_id, name_id, title, mission_type_label, important, offered_at, expires_at, accepted_at, completed_at, decline_until, quit_at, objective_completed, expiration_minutes, legacy_cargo_tag, dungeon_instance_id, chosen_successor_id, reward_snapshot, container_delivered, delivery_container_id";

    private static AgentMissionRecord ReadRecord(NpgsqlDataReader reader) => new(
        reader.GetInt64(0),
        reader.GetInt64(1),
        (AgentMissionState)reader.GetInt16(2),
        new AgentMissionContent(reader.GetInt64(3), reader.GetInt64(4), reader.GetString(5), reader.GetString(6), reader.GetBoolean(7),
            reader.IsDBNull(15) ? null : reader.GetInt64(15),
            reader.IsDBNull(19) ? null : JsonSerializer.Deserialize<AgentMissionRewards>(reader.GetString(19))),
        reader.IsDBNull(8) ? null : reader.GetFieldValue<DateTimeOffset>(8),
        reader.IsDBNull(9) ? null : reader.GetFieldValue<DateTimeOffset>(9),
        reader.IsDBNull(10) ? null : reader.GetFieldValue<DateTimeOffset>(10),
        reader.IsDBNull(11) ? null : reader.GetFieldValue<DateTimeOffset>(11),
        reader.IsDBNull(12) ? null : reader.GetFieldValue<DateTimeOffset>(12),
        reader.IsDBNull(13) ? null : reader.GetFieldValue<DateTimeOffset>(13),
        reader.GetBoolean(14), !reader.IsDBNull(16) && reader.GetBoolean(16), reader.IsDBNull(17) ? null : reader.GetInt64(17),
        reader.IsDBNull(18) ? null : reader.GetInt64(18), reader.GetBoolean(20),
        reader.IsDBNull(21) ? null : reader.GetInt64(21));
}
