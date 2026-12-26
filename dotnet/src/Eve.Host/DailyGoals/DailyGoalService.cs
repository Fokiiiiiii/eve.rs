using Eve.Characters;
using Eve.Inventory;
using Eve.Marshal;
using Eve.Services;
using Eve.Skills;
using Eve.Wallet;
using Npgsql;

namespace Eve.Host.DailyGoals;

/// <summary>A goal of a character in the current period.</summary>
public sealed record GoalState(Guid Id, GoalTemplate Template, long Progress, bool Completed, bool Redeemed, bool Paid, long AfterMs, long UntilMs);

/// <summary>A milestone of a character in the current month.</summary>
public sealed record MilestoneState(Guid Id, GoalMilestone Milestone, long Progress, bool Earned, bool Claimed, long AfterMs, long UntilMs);

public enum GoalNotice
{
    Progressed,
    Completed,
    Redeemed,
}

public enum GoalAnswer
{
    Done,
    NotFound,
    Refused,
}

/// <summary>
/// The daily goals of the characters and the monthly reward track (tables <c>daily_goal_progress</c>, <c>monthly_goal_days</c> and <c>monthly_goal_rewards</c> of the characters
/// schema). A pilot does a goal, claims its reward, and two goals of one day give the daily bonus, which counts a day towards the milestones of the month. A reward and the mark
/// that it was claimed are one transaction, so nothing is paid twice.
/// </summary>
public sealed class DailyGoalService(
    NpgsqlDataSource source, string schema, DailyGoalCatalog catalog, Func<long> now, PgCharacterStore characters, WalletTransactions wallets, LoyaltyPointStore loyalty,
    PgSkillStore skills, PgItemStore items, ItemTypeCatalog itemTypes, CharacterSessions sessions, Func<int, bool> hasOmega, Action<string> log)
{
    /// <summary>The client's journal type of a daily goal's payout (refDailyGoalPayouts).</summary>
    public const int PayoutRefType = 174;

    /// <summary>An earned milestone nobody claimed is paid out by itself after this.</summary>
    private const long AutoClaimAfterMs = 30L * 24 * 60 * 60 * 1000;

    private const int ShipCategory = 6;
    private const int BlueprintCategory = 9;

    /// <summary>Tells the client of a change of a goal: the character, what happened, the goal's id and its progress. Called after the change is stored.</summary>
    public Action<long, GoalNotice, Guid, long>? Notify { get; set; }

    /// <summary>One character's change: its transaction, the time it counts for, and what to do once it is stored.</summary>
    private sealed record Change(NpgsqlConnection Connection, NpgsqlTransaction Transaction, long CharacterId, long NowMs, List<Action> AfterCommit)
    {
        public long PeriodMs { get; } = DailyGoalCatalog.PeriodAt(NowMs).AfterMs;
        public long MonthMs { get; } = DailyGoalCatalog.MonthAt(NowMs).AfterMs;
    }

    private sealed record Row(long Progress, string[] Seen, bool Completed, bool Redeemed, bool Paid);

    // --- reading

    public async Task<IReadOnlyList<GoalState>> GoalsAsync(long characterId, CancellationToken cancellationToken = default)
    {
        var (afterMs, untilMs) = DailyGoalCatalog.PeriodAt(now());
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        var rows = await RowsAsync(connection, null, characterId, afterMs, cancellationToken);
        return [.. DailyGoalCatalog.GoalsOf(afterMs).Append(DailyGoalCatalog.Bonus).Select(template =>
        {
            var row = rows.GetValueOrDefault(template.Key);
            return new GoalState(DailyGoalCatalog.IdOf(characterId, afterMs, template.Key), template, row?.Progress ?? 0, row?.Completed ?? false, row?.Redeemed ?? false,
                row?.Paid ?? false, afterMs, untilMs);
        })];
    }

    /// <summary>The milestones of the current month. The earned ones of earlier months that were not claimed are paid out first.</summary>
    public async Task<IReadOnlyList<MilestoneState>> MilestonesAsync(long characterId, CancellationToken cancellationToken = default)
    {
        await ClaimDueAsync(characterId, cancellationToken);
        var (afterMs, untilMs) = DailyGoalCatalog.MonthAt(now());
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        var days = await DaysAsync(connection, null, characterId, afterMs, cancellationToken);
        var claimed = new Dictionary<string, bool>(StringComparer.Ordinal);
        await using (var command = new NpgsqlCommand($"SELECT milestone, claimed_ms IS NOT NULL FROM {schema}.monthly_goal_rewards WHERE character_id = $1 AND month_ms = $2", connection)
        {
            Parameters = { new() { Value = characterId }, new() { Value = afterMs } },
        })
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                claimed[reader.GetString(0)] = reader.GetBoolean(1);
        }
        return [.. catalog.Milestones.Select(milestone => new MilestoneState(DailyGoalCatalog.IdOf(characterId, afterMs, milestone.Key), milestone,
            Math.Min(days, milestone.Target), claimed.ContainsKey(milestone.Key), claimed.GetValueOrDefault(milestone.Key), afterMs, untilMs))];
    }

    // --- progress

    /// <summary>Counts what a pilot did, in a transaction of its own. It never fails its caller.</summary>
    public Task RecordAsync(long characterId, GoalActivity activity, long amount = 1, string? uniqueKey = null) =>
        RecordAsync(characterId, activity, amount, uniqueKey, null, null);

    internal Task RecordScanAsync(Eve.Corporations.CorporationStore corporations, long character, int system, long signature, int type) =>
        RecordAsync(character, GoalActivity.ScanSignature, 1, $"{system}:{signature}", corporations, new(12, 1, system, type));

    private async Task RecordAsync(long characterId, GoalActivity activity, long amount, string? uniqueKey,
        Eve.Corporations.CorporationStore? corporations, PublicGateway.ProjectContribution? contribution)
    {
        try
        {
            await ChangeAsync(characterId, async change =>
            {
                await RecordAsync(change, activity, amount, uniqueKey, CancellationToken.None);
                if (corporations is not null && contribution is not null)
                    await corporations.ContributeAsync(change.Connection, change.Transaction, characterId, change.NowMs, contribution.Count, uniqueKey, CancellationToken.None);
                return GoalAnswer.Done;
            }, CancellationToken.None);
        }
        catch (Exception error)
        {
            log($"daily goals: {activity} of character {characterId} was not counted: {error.Message}");
        }
    }

    /// <summary>Counts what a pilot did, in the caller's transaction. The caller runs <paramref name="afterCommit"/> once it has committed.</summary>
    public async Task RecordAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long characterId, GoalActivity activity, long amount, long occurredMs,
        List<Action> afterCommit, CancellationToken cancellationToken)
    {
        if (characterId <= 0 || amount <= 0)
            return;
        await LockAsync(connection, transaction, characterId, cancellationToken);
        await RecordAsync(new Change(connection, transaction, characterId, occurredMs, afterCommit), activity, amount, null, cancellationToken);
    }

    /// <param name="uniqueKey">What counts once only in a period, such as a signature that is scanned again.</param>
    private async Task RecordAsync(Change change, GoalActivity activity, long amount, string? uniqueKey, CancellationToken cancellationToken)
    {
        if (amount <= 0 || DailyGoalCatalog.GoalsOf(change.PeriodMs).FirstOrDefault(goal => goal.Activity == activity) is not { } template)
            return;
        var row = (await RowsAsync(change.Connection, change.Transaction, change.CharacterId, change.PeriodMs, cancellationToken)).GetValueOrDefault(template.Key)
            ?? new Row(0, [], false, false, false);
        if (row.Completed || (uniqueKey is not null && row.Seen.Contains(uniqueKey)))
            return;
        var progress = Math.Min(template.Target, row.Progress + Math.Min(amount, template.Target));
        await StoreAsync(change, template, row with
        {
            Progress = progress,
            Seen = uniqueKey is null ? row.Seen : [.. row.Seen, uniqueKey],
            Completed = progress >= template.Target,
        }, progressed: true, cancellationToken);
    }

    /// <summary>Stores a goal, tells the client, and lets a finished daily goal count towards the bonus.</summary>
    private async Task StoreAsync(Change change, GoalTemplate template, Row row, bool progressed, CancellationToken cancellationToken)
    {
        await using (var command = new NpgsqlCommand($"""
            INSERT INTO {schema}.daily_goal_progress AS goal (character_id, period_ms, goal, progress, seen, completed_ms, redeemed, paid)
            VALUES ($1, $2, $3, $4, $5, CASE WHEN $6 THEN $7::bigint END, $8, $9)
            ON CONFLICT (character_id, period_ms, goal) DO UPDATE
                SET progress = EXCLUDED.progress, seen = EXCLUDED.seen, completed_ms = COALESCE(goal.completed_ms, EXCLUDED.completed_ms),
                    redeemed = EXCLUDED.redeemed, paid = EXCLUDED.paid
            """, change.Connection, change.Transaction)
        {
            Parameters =
            {
                new() { Value = change.CharacterId }, new() { Value = change.PeriodMs }, new() { Value = template.Key }, new() { Value = row.Progress },
                new() { Value = row.Seen }, new() { Value = row.Completed }, new() { Value = change.NowMs }, new() { Value = row.Redeemed }, new() { Value = row.Paid },
            },
        })
        {
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        var id = DailyGoalCatalog.IdOf(change.CharacterId, change.PeriodMs, template.Key);
        if (progressed)
            Tell(change, GoalNotice.Progressed, id, row.Progress);
        if (!row.Completed)
            return;
        Tell(change, GoalNotice.Completed, id, row.Progress);
        if (template == DailyGoalCatalog.Bonus)
            await CountDayAsync(change, cancellationToken);
        else
            await AdvanceBonusAsync(change, cancellationToken);
    }

    private async Task AdvanceBonusAsync(Change change, CancellationToken cancellationToken)
    {
        var rows = await RowsAsync(change.Connection, change.Transaction, change.CharacterId, change.PeriodMs, cancellationToken);
        var bonus = rows.GetValueOrDefault(DailyGoalCatalog.Bonus.Key) ?? new Row(0, [], false, false, false);
        var finished = Math.Min(DailyGoalCatalog.DailiesForBonus, rows.Count(row => row.Key != DailyGoalCatalog.Bonus.Key && row.Value.Completed));
        if (bonus.Completed || finished <= bonus.Progress)
            return;
        await StoreAsync(change, DailyGoalCatalog.Bonus, bonus with { Progress = finished, Completed = finished >= DailyGoalCatalog.DailiesForBonus }, progressed: true, cancellationToken);
    }

    private async Task CountDayAsync(Change change, CancellationToken cancellationToken)
    {
        await using (var command = new NpgsqlCommand($"INSERT INTO {schema}.monthly_goal_days (character_id, month_ms, period_ms) VALUES ($1, $2, $3) ON CONFLICT DO NOTHING",
            change.Connection, change.Transaction)
        {
            Parameters = { new() { Value = change.CharacterId }, new() { Value = change.MonthMs }, new() { Value = change.PeriodMs } },
        })
        {
            if (await command.ExecuteNonQueryAsync(cancellationToken) == 0)
                return;
        }
        var days = await DaysAsync(change.Connection, change.Transaction, change.CharacterId, change.MonthMs, cancellationToken);
        // a milestone that was reached before gets no further progress: the client would show it as newly reached
        foreach (var milestone in catalog.Milestones.Where(milestone => days <= milestone.Target))
        {
            var id = DailyGoalCatalog.IdOf(change.CharacterId, change.MonthMs, milestone.Key);
            Tell(change, GoalNotice.Progressed, id, days);
            if (days < milestone.Target)
                continue;
            await using var command = new NpgsqlCommand(
                $"INSERT INTO {schema}.monthly_goal_rewards (character_id, month_ms, milestone, earned_ms) VALUES ($1, $2, $3, $4) ON CONFLICT DO NOTHING",
                change.Connection, change.Transaction)
            {
                Parameters = { new() { Value = change.CharacterId }, new() { Value = change.MonthMs }, new() { Value = milestone.Key }, new() { Value = change.NowMs } },
            };
            await command.ExecuteNonQueryAsync(cancellationToken);
            Tell(change, GoalNotice.Completed, id, days);
        }
    }

    // --- claiming

    /// <summary>
    /// Pays a finished goal or an earned milestone of now. One that was claimed already is told again, so the client's button does not wait. Refused is an item that has no
    /// place to go: the pilot is not docked, or has no home station.
    /// </summary>
    public Task<GoalAnswer> RedeemAsync(long characterId, Guid id, bool atCurrentLocation, CancellationToken cancellationToken = default) =>
        ChangeAsync(characterId, async change =>
        {
            foreach (var template in DailyGoalCatalog.GoalsOf(change.PeriodMs).Append(DailyGoalCatalog.Bonus))
            {
                if (DailyGoalCatalog.IdOf(characterId, change.PeriodMs, template.Key) == id)
                    return await RedeemGoalAsync(change, template, cancellationToken);
            }
            foreach (var milestone in catalog.Milestones)
            {
                if (DailyGoalCatalog.IdOf(characterId, change.MonthMs, milestone.Key) == id)
                    return await ClaimAsync(change, milestone, change.MonthMs, atCurrentLocation, cancellationToken);
            }
            return GoalAnswer.NotFound;
        }, cancellationToken);

    /// <summary>Pays everything that waits to be claimed. Items go to the home station.</summary>
    public async Task RedeemAllAsync(long characterId, CancellationToken cancellationToken = default)
    {
        foreach (var goal in await GoalsAsync(characterId, cancellationToken))
        {
            if (goal is { Completed: true, Redeemed: false })
                await RedeemAsync(characterId, goal.Id, false, cancellationToken);
        }
        foreach (var milestone in await MilestonesAsync(characterId, cancellationToken))
        {
            if (milestone is { Earned: true, Claimed: false })
                await RedeemAsync(characterId, milestone.Id, false, cancellationToken);
        }
    }

    /// <summary>Finishes a goal for EverMarks. It counts towards the bonus and pays no reward of its own.</summary>
    public Task<GoalAnswer> PayForCompletionAsync(long characterId, Guid id, CancellationToken cancellationToken = default) =>
        ChangeAsync(characterId, async change =>
        {
            var template = DailyGoalCatalog.GoalsOf(change.PeriodMs).FirstOrDefault(goal => DailyGoalCatalog.IdOf(characterId, change.PeriodMs, goal.Key) == id);
            if (template is null)
                return GoalAnswer.NotFound;
            var rows = await RowsAsync(change.Connection, change.Transaction, characterId, change.PeriodMs, cancellationToken);
            var row = rows.GetValueOrDefault(template.Key) ?? new Row(0, [], false, false, false);
            var bought = rows.Values.Count(other => other.Paid);
            if (row.Completed || bought >= DailyGoalCatalog.PaidCompletionCosts.Count)
                return GoalAnswer.Refused;
            try
            {
                await ApplyEvermarksAsync(change, -DailyGoalCatalog.PaidCompletionCosts[bought], "daily goal completion", $"daily-goal-paid:{id:N}", cancellationToken);
            }
            catch (InsufficientLoyaltyPointsException)
            {
                return GoalAnswer.Refused;
            }
            await StoreAsync(change, template, row with { Completed = true, Redeemed = true, Paid = true }, progressed: false, cancellationToken);
            return GoalAnswer.Done;
        }, cancellationToken);

    private async Task<GoalAnswer> RedeemGoalAsync(Change change, GoalTemplate template, CancellationToken cancellationToken)
    {
        var row = (await RowsAsync(change.Connection, change.Transaction, change.CharacterId, change.PeriodMs, cancellationToken)).GetValueOrDefault(template.Key);
        if (row is not { Completed: true })
            return GoalAnswer.NotFound;
        var id = DailyGoalCatalog.IdOf(change.CharacterId, change.PeriodMs, template.Key);
        if (!row.Redeemed)
        {
            await using var command = new NpgsqlCommand($"UPDATE {schema}.daily_goal_progress SET redeemed = true WHERE character_id = $1 AND period_ms = $2 AND goal = $3",
                change.Connection, change.Transaction)
            {
                Parameters = { new() { Value = change.CharacterId }, new() { Value = change.PeriodMs }, new() { Value = template.Key } },
            };
            await command.ExecuteNonQueryAsync(cancellationToken);
            await PayAsync(change, template.Reward, id, 0, cancellationToken);
        }
        Tell(change, GoalNotice.Redeemed, id, row.Progress);
        return GoalAnswer.Done;
    }

    private async Task<GoalAnswer> ClaimAsync(Change change, GoalMilestone milestone, long monthMs, bool atCurrentLocation, CancellationToken cancellationToken)
    {
        bool claimed;
        await using (var command = new NpgsqlCommand(
            $"SELECT claimed_ms IS NOT NULL FROM {schema}.monthly_goal_rewards WHERE character_id = $1 AND month_ms = $2 AND milestone = $3", change.Connection, change.Transaction)
        {
            Parameters = { new() { Value = change.CharacterId }, new() { Value = monthMs }, new() { Value = milestone.Key } },
        })
        {
            if (await command.ExecuteScalarAsync(cancellationToken) is not bool found)
                return GoalAnswer.NotFound;
            claimed = found;
        }
        var id = DailyGoalCatalog.IdOf(change.CharacterId, monthMs, milestone.Key);
        if (!claimed)
        {
            if (await characters.GetAsync(change.CharacterId, cancellationToken) is not { } character || (milestone.Omega && !hasOmega(character.AccountId)))
                return GoalAnswer.NotFound;
            var place = atCurrentLocation ? sessions.Of(change.CharacterId)?.DockedLocationId ?? 0 : character.HomeStationId;
            if (milestone.Reward.ItemTypeId > 0 && place <= 0)
                return GoalAnswer.Refused;
            await using (var command = new NpgsqlCommand(
                $"UPDATE {schema}.monthly_goal_rewards SET claimed_ms = $4 WHERE character_id = $1 AND month_ms = $2 AND milestone = $3", change.Connection, change.Transaction)
            {
                Parameters = { new() { Value = change.CharacterId }, new() { Value = monthMs }, new() { Value = milestone.Key }, new() { Value = change.NowMs } },
            })
            {
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
            await PayAsync(change, milestone.Reward, id, place, cancellationToken);
        }
        Tell(change, GoalNotice.Redeemed, id, milestone.Target);
        return GoalAnswer.Done;
    }

    /// <summary>Pays the milestones of earlier months, and the ones earned 30 days ago, that nobody claimed. Those of Omega wait for Omega.</summary>
    private async Task ClaimDueAsync(long characterId, CancellationToken cancellationToken)
    {
        var nowMs = now();
        var due = new List<(long MonthMs, string Milestone)>();
        await using (var command = source.CreateCommand(
            $"SELECT month_ms, milestone FROM {schema}.monthly_goal_rewards WHERE character_id = $1 AND claimed_ms IS NULL AND (month_ms < $2 OR earned_ms <= $3) ORDER BY earned_ms"))
        {
            command.Parameters.Add(new() { Value = characterId });
            command.Parameters.Add(new() { Value = DailyGoalCatalog.MonthAt(nowMs).AfterMs });
            command.Parameters.Add(new() { Value = nowMs - AutoClaimAfterMs });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                due.Add((reader.GetInt64(0), reader.GetString(1)));
        }
        foreach (var (monthMs, key) in due)
        {
            if (catalog.Milestones.FirstOrDefault(milestone => milestone.Key == key) is { } milestone)
                await ChangeAsync(characterId, change => ClaimAsync(change, milestone, monthMs, false, cancellationToken), cancellationToken);
        }
    }

    private async Task PayAsync(Change change, GoalReward reward, Guid id, long place, CancellationToken cancellationToken)
    {
        var (character, key) = (change.CharacterId, $"daily-goal:{id:N}");
        if (reward.Isk > 0)
        {
            var balance = await wallets.AdjustAsync(change.Connection, change.Transaction, character, reward.Isk, 0, PayoutRefType, "", change.NowMs, key, cancellationToken);
            change.AfterCommit.Add(() => wallets.AnnounceCommitted(new WalletBalanceChange(character, 1000, balance)));
        }
        if (reward.Evermarks > 0)
            await ApplyEvermarksAsync(change, reward.Evermarks, "daily goal", key, cancellationToken);
        if (reward.SkillPoints > 0)
        {
            var points = await skills.GrantFreeSkillPointsAsync(change.Connection, change.Transaction, character, reward.SkillPoints, cancellationToken);
            change.AfterCommit.Add(() => sessions.Of(character)?.SendNotification("OnFreeSkillPointsChanged", "charid", Py.Number(points)));
        }
        if (reward.ItemTypeId > 0)
        {
            var type = await itemTypes.GetAsync(reward.ItemTypeId, cancellationToken) ?? throw new InvalidOperationException($"the item {reward.ItemTypeId} of a milestone does not exist");
            // ships and blueprints do not stack
            var single = type.CategoryId is ShipCategory or BlueprintCategory;
            for (var left = single ? reward.ItemQuantity : 1; left > 0; left--)
            {
                var quantity = single ? 1 : reward.ItemQuantity;
                var itemId = await items.CreateAsync(change.Connection, change.Transaction, new NewItem(type.TypeId, character, place, ItemFlags.Hangar, quantity, single), cancellationToken);
                var row = new ItemRow(itemId, type.TypeId, character, place, ItemFlags.Hangar, single ? -1 : quantity, type.GroupId, type.CategoryId);
                change.AfterCommit.Add(() => sessions.Of(character)?.SendNotification("OnItemChange", "clientID", InventoryWire.PackedRow(row), new PyDict([]), PyNone.Instance));
            }
        }
    }

    private async Task ApplyEvermarksAsync(Change change, long delta, string reason, string reference, CancellationToken cancellationToken)
    {
        if (await loyalty.ApplyAsync(change.Connection, change.Transaction, new LoyaltyHolder(LoyaltyHolderKind.Character, change.CharacterId), DailyGoalCatalog.EvermarkIssuer, delta,
            reason, reference, cancellationToken) is { } applied)
            change.AfterCommit.Add(() => loyalty.AnnounceCommitted(applied));
    }

    // --- storage

    private async Task<GoalAnswer> ChangeAsync(long characterId, Func<Change, Task<GoalAnswer>> body, CancellationToken cancellationToken)
    {
        if (characterId <= 0)
            return GoalAnswer.NotFound;
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, characterId, cancellationToken);
        var change = new Change(connection, transaction, characterId, now(), []);
        var answer = await body(change);
        if (answer != GoalAnswer.Done)
            return answer;
        await transaction.CommitAsync(cancellationToken);
        change.AfterCommit.ForEach(action => action());
        return answer;
    }

    /// <summary>The changes of one character's goals run one after the other.</summary>
    private async Task LockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long characterId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended($1, $2))", connection, transaction)
        {
            Parameters = { new() { Value = schema + ".daily_goals" }, new() { Value = characterId } },
        };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<Dictionary<string, Row>> RowsAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, long characterId, long periodMs, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT goal, progress, seen, completed_ms IS NOT NULL, redeemed, paid FROM {schema}.daily_goal_progress WHERE character_id = $1 AND period_ms = $2", connection, transaction)
        {
            Parameters = { new() { Value = characterId }, new() { Value = periodMs } },
        };
        var rows = new Dictionary<string, Row>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            rows.Add(reader.GetString(0), new Row(reader.GetInt64(1), reader.GetFieldValue<string[]>(2), reader.GetBoolean(3), reader.GetBoolean(4), reader.GetBoolean(5)));
        return rows;
    }

    private async Task<long> DaysAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, long characterId, long monthMs, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"SELECT count(*) FROM {schema}.monthly_goal_days WHERE character_id = $1 AND month_ms = $2", connection, transaction)
        {
            Parameters = { new() { Value = characterId }, new() { Value = monthMs } },
        };
        return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private void Tell(Change change, GoalNotice notice, Guid id, long progress) => change.AfterCommit.Add(() => Notify?.Invoke(change.CharacterId, notice, id, progress));
}
