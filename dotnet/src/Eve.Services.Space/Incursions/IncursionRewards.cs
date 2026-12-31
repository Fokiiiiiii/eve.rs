using System.Globalization;
using System.Text.Json;
using Eve.Data;
using Eve.Dungeons.Incursions;
using Eve.Events;
using Eve.Npc;
using Eve.Services.Core;
using Eve.Wallet;
using Npgsql;

namespace Eve.Services.Space.Incursions;

/// <summary>The corporation of a paid pilot and what it takes: its rates as fractions.</summary>
public sealed record IncursionTaxTerms(long CorporationId, bool IsNpc, decimal IskTaxRate, decimal LoyaltyTaxRate);

/// <summary>A pilot who got loyalty points out of a freed constellation, with all that the incursion had promised.</summary>
public sealed record IncursionHonour(long CharacterId, long LoyaltyPoints);

/// <summary>
/// The payout of the incursion sites. The part of each pilot is written with each death of a site's ship, so who is paid is known from the database alone when the site is done:
/// the ISK is paid in the transaction of the completion, and the loyalty points are kept until the mothership falls, or are lost with a withdrawal. A row of
/// <c>incursion_rewards</c> (one per site and pilot) is the receipt, and is what the client's loyalty point log is read from.
/// </summary>
public sealed class IncursionRewards(NpgsqlDataSource source, string schema, WalletTransactions wallet, LoyaltyPointStore loyalty)
{
    /// <summary>"{name1} rewarded {name2} for services performed." (<c>refRewardManager</c>) and "Corporation tax on {name} rewards" (<c>refCorporationTaxRewards</c>).</summary>
    public const int RewardRefType = 99, CorporationTaxRefType = 103;

    public ClientGroupRewards? GroupRewards { get; init; }

    /// <summary>The rows of the client's loyalty point log (<c>appLogConst.eventRewardLPStoredInPool</c>, <c>LPPoolPayedOut</c>, <c>LPPoolLost</c>, <c>Disqualified</c>).</summary>
    private const int StoredEvent = 312, PaidEvent = 313, LostEvent = 314, DisqualifiedEvent = 315;

    private const int HonouredPilots = 10;

    internal const string RepairTargetsMigration = """
        ALTER TABLE incursion_contributions ADD COLUMN repairs jsonb NOT NULL DEFAULT '{}';
        """;

    internal const string MigrationText = """
        CREATE TABLE incursion_contributions (
            instance_id bigint NOT NULL,
            character_id bigint NOT NULL,
            fleet_id bigint NOT NULL,
            damage double precision NOT NULL,
            assisted boolean NOT NULL,
            PRIMARY KEY (instance_id, character_id, fleet_id)
        );
        ALTER TABLE incursion_sites ADD COLUMN crew jsonb, ADD COLUMN crew_ms bigint;
        CREATE INDEX incursion_sites_instance ON incursion_sites (instance_id);
        CREATE TABLE incursion_rewards (
            instance_id bigint NOT NULL,
            character_id bigint NOT NULL,
            incursion_id bigint NOT NULL REFERENCES incursions (id),
            dungeon_id bigint NOT NULL,
            solar_system_id integer NOT NULL,
            reward_group_id integer NOT NULL,
            completed_ms bigint NOT NULL,
            pilots integer NOT NULL,
            refusal integer,
            isk bigint NOT NULL,
            lp bigint NOT NULL,
            corporation_id bigint NOT NULL,
            lp_tax_rate numeric NOT NULL,
            PRIMARY KEY (instance_id, character_id)
        );
        CREATE INDEX incursion_rewards_character ON incursion_rewards (character_id);
        CREATE INDEX incursion_rewards_incursion ON incursion_rewards (incursion_id);
        ALTER TABLE incursions ALTER COLUMN reward_group_id DROP NOT NULL;
        """;

    /// <summary>The fleet of each of the pilots that has one, read in the caller's transaction.</summary>
    public required Func<NpgsqlConnection, NpgsqlTransaction, IReadOnlyCollection<long>, CancellationToken, Task<IReadOnlyDictionary<long, long>>> FleetsOf { get; init; }

    /// <summary>The corporation of a pilot and its tax rates.</summary>
    public required Func<long, CancellationToken, ValueTask<IncursionTaxTerms>> TaxTermsOf { get; init; }

    /// <summary>Tells the pilots paid by a freed constellation, in the transaction that pays them: the system of the mothership and the first ten.</summary>
    public Func<EventContext, long, int, IReadOnlyList<long>, IReadOnlyList<IncursionHonour>, CancellationToken, Task>? NotifyFreedAsync { get; init; }

    private string Q(string text) => Sql.In(schema, text);

    internal async Task RecordRepairAsync(EventContext context, IncursionRepair repair, CancellationToken cancellationToken)
    {
        if (repair.CharacterId <= 0 || repair.FleetId <= 0 || repair.TargetId <= 0 || repair.TargetId == repair.CharacterId
            || !double.IsFinite(repair.Amount) || repair.Amount <= 0) return;

        await Sql.ExecuteAsync(context.Connection, context.Transaction, Q("""
            INSERT INTO {schema}.incursion_contributions AS part (instance_id, character_id, fleet_id, damage, assisted, repairs)
            SELECT instance_id, $2, $3, 0, false, jsonb_build_object($4::text, $5::double precision)
            FROM {schema}.incursion_sites WHERE instance_id = $1 AND completed_ms IS NULL FOR UPDATE
            ON CONFLICT (instance_id, character_id, fleet_id) DO UPDATE SET
                repairs = jsonb_set(part.repairs, ARRAY[$4::text],
                    to_jsonb(COALESCE((part.repairs ->> $4::text)::double precision, 0) + $5))
            """), cancellationToken, repair.InstanceId, repair.CharacterId, repair.FleetId,
            repair.TargetId.ToString(CultureInfo.InvariantCulture), repair.Amount);
    }

    /// <summary>Writes the part of the pilots in the death of a ship of an open site, and who was there: the last such crew is the one that finished the site.</summary>
    internal async Task RecordAsync(EventContext context, long instanceId, SettledNpcDeath death, CancellationToken cancellationToken)
    {
        var (connection, transaction) = (context.Connection, context.Transaction);
        if (await Sql.ScalarAsync(connection, transaction,
            Q("SELECT 1 FROM {schema}.incursion_sites WHERE instance_id = $1 AND completed_ms IS NULL FOR UPDATE"), cancellationToken, instanceId) is null)
        {
            return;
        }
        var damage = death.Attackers.Where(attacker => attacker.CharacterId is > 0).GroupBy(attacker => attacker.CharacterId!.Value)
            .ToDictionary(shots => shots.Key, shots => shots.Sum(shot => shot.DamageDone));
        var fleets = await FleetsOf(connection, transaction, damage.Keys.Concat(death.OnGrid.Select(pilot => pilot.CharacterId)).Distinct().ToList(), cancellationToken);
        long FleetOf(long characterId) => fleets.GetValueOrDefault(characterId);
        foreach (var (characterId, amount) in damage.OrderBy(pair => pair.Key))
        {
            await Sql.ExecuteAsync(connection, transaction, Q("""
                INSERT INTO {schema}.incursion_contributions AS part (instance_id, character_id, fleet_id, damage, assisted)
                VALUES ($1, $2, $3, $4, false)
                ON CONFLICT (instance_id, character_id, fleet_id) DO UPDATE SET damage = part.damage + EXCLUDED.damage
                """), cancellationToken, instanceId, characterId, FleetOf(characterId), amount);
        }
        if (death.HasKiller)
        {
            var crew = death.OnGrid.Select(pilot => new IncursionCrewMember(pilot.CharacterId, FleetOf(pilot.CharacterId), pilot.Capsule, pilot.Cloaked)).ToList();
            await Sql.ExecuteAsync(connection, transaction,
                Q("UPDATE {schema}.incursion_sites SET crew = $2::jsonb, crew_ms = $3 WHERE instance_id = $1 AND (crew_ms IS NULL OR crew_ms <= $3)"),
                cancellationToken, instanceId, JsonSerializer.Serialize(crew), death.OccurredAtMs);
        }
    }

    /// <summary>Pays the ISK of a site that is done and keeps its loyalty points. The tax terms are those of this moment, for the loyalty points too.</summary>
    internal async Task PayAsync(EventContext context, long incursionId, long instanceId, long dungeonId, int solarSystemId, IncursionSiteRole role, IncursionBand band,
        long nowMs, CancellationToken cancellationToken)
    {
        var (connection, transaction) = (context.Connection, context.Transaction);
        var crew = await Sql.ScalarAsync(connection, transaction, Q("SELECT crew::text FROM {schema}.incursion_sites WHERE instance_id = $1"), cancellationToken, instanceId) is string text
            ? JsonSerializer.Deserialize<List<IncursionCrewMember>>(text)!
            : [];
        var parts = new List<IncursionContribution>();
        await using (var command = Sql.Command(connection, transaction, Q("""
            SELECT character_id, fleet_id, damage, assisted, repairs::text
            FROM {schema}.incursion_contributions WHERE instance_id = $1
            """), instanceId))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                parts.Add(new(reader.GetInt64(0), reader.GetInt64(1), reader.GetDouble(2), reader.GetBoolean(3),
                    JsonSerializer.Deserialize<Dictionary<long, double>>(reader.GetString(4))));
            }
        }
        var decisions = IncursionRewardRules.Decide(parts, crew);
        var group = IncursionRewardRules.GroupOf(role);
        var pilots = decisions.Count(decision => decision.Refusal is null);
        var fallback = group.AmountOf(band, pilots);
        var isk = GroupRewards?.ImmediateIsk(group.Id, band, pilots) ?? fallback.Isk;
        var lp = GroupRewards?.DelayedLp(group.Id, band, pilots) ?? fallback.Lp;
        var announce = new List<Action>();
        foreach (var (characterId, refused) in decisions)
        {
            var refusal = refused ?? (isk == 0 && lp == 0 ? IncursionRefusal.WrongNumberOfPilots : null);
            var terms = refusal is null ? await TaxTermsOf(characterId, cancellationToken) : new IncursionTaxTerms(0, false, 0, 0);
            var (ownIsk, ownLp) = refusal is null ? (isk, lp) : (0, 0);
            var written = await Sql.ExecuteAsync(connection, transaction, Q("""
                INSERT INTO {schema}.incursion_rewards (instance_id, character_id, incursion_id, dungeon_id, solar_system_id, reward_group_id, completed_ms, pilots, refusal,
                    isk, lp, corporation_id, lp_tax_rate)
                VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13) ON CONFLICT DO NOTHING
                """), cancellationToken, instanceId, characterId, incursionId, dungeonId, solarSystemId, group.Id, nowMs, pilots, (object?)(int?)refusal ?? DBNull.Value,
                ownIsk, ownLp, terms.CorporationId, terms.LoyaltyTaxRate);
            if (written > 0 && ownIsk > 0)
            {
                await PayIskAsync(connection, transaction, $"incursion:{instanceId}:{characterId}", characterId, ownIsk, group.CorporationId, solarSystemId,
                    IncursionRewardRules.NameOf(dungeonId), terms, nowMs, announce, cancellationToken);
            }
        }
        await Sql.ExecuteAsync(connection, transaction, Q("DELETE FROM {schema}.incursion_contributions WHERE instance_id = $1"), cancellationToken, instanceId);
        AnnounceAfterCommit(context, announce);
    }

    private async Task PayIskAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string key, long characterId, decimal amount, long payerId, int solarSystemId,
        string site, IncursionTaxTerms terms, long nowMs, List<Action> announce, CancellationToken cancellationToken)
    {
        var tax = NpcBounty.CorporationTaxOf(amount, terms.IskTaxRate);
        // the client reads the description as YAML: a "103: [corporation, tax]" key is what makes it draw the tax row and the whole amount
        var description = "DESC: " + JsonSerializer.Serialize("Incursion " + site);
        await wallet.EnsureAsync(connection, transaction, characterId, cancellationToken);
        if (amount > tax)
        {
            var reason = tax > 0
                ? description + string.Create(CultureInfo.InvariantCulture, $"\n{CorporationTaxRefType}: [{terms.CorporationId}, {tax:0.##}]")
                : description;
            var (balance, replayed) = await wallet.AdjustWithReceiptAsync(connection, transaction, characterId, amount - tax, payerId, RewardRefType, reason, nowMs,
                key, cancellationToken, solarSystemId);
            if (!replayed)
            {
                announce.Add(() => wallet.AnnounceCommitted(new(characterId, 1000, balance)));
            }
        }
        // what an NPC corporation takes is gone, as with the bounties
        if (tax > 0 && terms is { IsNpc: false, CorporationId: > 0 })
        {
            await wallet.EnsureAsync(connection, transaction, terms.CorporationId, cancellationToken);
            var settlement = await wallet.AdjustAsync(connection, transaction, new WalletAccount(terms.CorporationId), tax, characterId, CorporationTaxRefType, description, nowMs,
                key + ":corp-tax", key + ":corp-tax", cancellationToken, solarSystemId);
            announce.Add(() => wallet.AnnounceSettlements(settlement));
        }
    }

    /// <summary>The mothership is gone: every loyalty point the incursion has kept is paid, less the tax fixed when it was earned.</summary>
    internal async Task ReleaseAsync(EventContext context, long incursionId, int solarSystemId, CancellationToken cancellationToken)
    {
        var kept = new List<(long Instance, long Character, long Lp, int Group, long Corporation, decimal TaxRate)>();
        await using (var command = Sql.Command(context.Connection, context.Transaction, Q("""
            SELECT instance_id, character_id, lp, reward_group_id, corporation_id, lp_tax_rate FROM {schema}.incursion_rewards
            WHERE incursion_id = $1 AND lp > 0 ORDER BY character_id, instance_id
            """), incursionId))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                kept.Add((reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt32(3), reader.GetInt64(4), reader.GetDecimal(5)));
            }
        }
        if (kept.Count == 0)
        {
            return;
        }
        var announce = new List<Action>();
        foreach (var row in kept)
        {
            var credit = await loyalty.CreditMemberAsync(context.Connection, context.Transaction, row.Character, row.Corporation, row.TaxRate,
                IncursionRewardRules.Groups[row.Group].CorporationId, row.Lp, "incursion", $"incursion:{row.Instance}:{row.Character}", cancellationToken);
            announce.AddRange(credit.Changes.Select(change => (Action)(() => loyalty.AnnounceCommitted(change))));
        }
        AnnounceAfterCommit(context, announce);
        if (NotifyFreedAsync is { } notify)
        {
            var honours = kept.GroupBy(row => row.Character).Select(rows => new IncursionHonour(rows.Key, rows.Sum(row => row.Lp)))
                .OrderByDescending(honour => honour.LoyaltyPoints).ThenBy(honour => honour.CharacterId).ToList();
            await notify(context, incursionId, solarSystemId, honours.Select(honour => honour.CharacterId).ToList(), honours.Take(HonouredPilots).ToList(), cancellationToken);
        }
    }

    private static void AnnounceAfterCommit(EventContext context, IReadOnlyList<Action> announce)
    {
        if (announce.Count > 0)
        {
            context.AfterCommit(_ =>
            {
                foreach (var tell in announce)
                {
                    tell();
                }
                return Task.CompletedTask;
            });
        }
    }

    /// <summary>The loyalty points that each of the live incursions keeps for a pilot (<c>rewardMgr.GetDelayedRewardsByGroupIDs</c>); an incursion's pool has the id of its tale.</summary>
    public async Task<IReadOnlyDictionary<long, long>> PendingAsync(long characterId, IReadOnlyList<long> incursionIds, CancellationToken cancellationToken = default)
    {
        var pending = new Dictionary<long, long>();
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var command = Sql.Command(connection, null, Q("""
            SELECT reward.incursion_id, sum(reward.lp)::bigint FROM {schema}.incursion_rewards reward JOIN {schema}.incursions tale ON tale.id = reward.incursion_id
            WHERE reward.character_id = $1 AND reward.incursion_id = ANY($2) AND reward.lp > 0 AND tale.ended_ms IS NULL GROUP BY reward.incursion_id
            """), characterId, incursionIds.ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            pending[reader.GetInt64(0)] = reader.GetInt64(1);
        }
        return pending;
    }

    /// <summary>
    /// The loyalty point log of a pilot, the newest first (<c>rewardMgr.GetRewardLPLogs</c>): a row for each site that kept points for the pilot or refused them, and one for
    /// each incursion that has paid them or taken them along.
    /// </summary>
    public async Task<IReadOnlyList<RewardLpLogEntry>> LogOfAsync(long characterId, CancellationToken cancellationToken = default)
    {
        var log = new List<RewardLpLogEntry>();
        var ended = new Dictionary<long, RewardLpLogEntry>();
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var command = Sql.Command(connection, null, Q("""
            SELECT reward.incursion_id, reward.dungeon_id, reward.solar_system_id, reward.reward_group_id, reward.completed_ms, reward.pilots, reward.refusal, reward.lp,
                   reward.corporation_id, reward.lp_tax_rate, tale.ended_ms, tale.end_reason
            FROM {schema}.incursion_rewards reward JOIN {schema}.incursions tale ON tale.id = reward.incursion_id
            WHERE reward.character_id = $1 AND (reward.lp > 0 OR reward.refusal IS NOT NULL) ORDER BY reward.completed_ms, reward.instance_id
            """), characterId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var (incursionId, group, lp) = (reader.GetInt64(0), IncursionRewardRules.Groups[reader.GetInt32(3)], reader.GetInt64(7));
            int? refusal = reader.IsDBNull(6) ? null : reader.GetInt32(6);
            var row = new RewardLpLogEntry(reader.GetInt64(4), incursionId, reader.GetInt32(2), group.Id, group.NameMessageId, refusal is null ? StoredEvent : DisqualifiedEvent)
            {
                DungeonName = IncursionRewardRules.NameOf(reader.GetInt64(1)),
                Pilots = reader.GetInt32(5),
                Refusal = refusal,
                RefusalData = refusal == (int)IncursionRefusal.ShipNotAllowed ? IncursionRewardRules.CapsuleGroupId : null,
                Stored = lp,
            };
            log.Add(row);
            if (lp == 0 || reader.IsDBNull(10))
            {
                continue;
            }
            var defeated = reader.GetString(11) == IncursionDirector.DefeatedReason;
            var end = ended.GetValueOrDefault(incursionId)
                ?? row with { DateMs = reader.GetInt64(10), EventTypeId = defeated ? PaidEvent : LostEvent, DungeonName = "", Pilots = 0, Stored = 0 };
            ended[incursionId] = defeated ? end with { Paid = end.Paid + lp - LoyaltyTax.TaxOf(lp, reader.GetDecimal(9), reader.GetInt64(8)) } : end;
        }
        return [.. log.Concat(ended.Values).OrderByDescending(row => row.DateMs).ThenBy(row => row.EventTypeId)];
    }
}
