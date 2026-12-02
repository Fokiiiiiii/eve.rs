using System.Text.Json;
using System.Text.Json.Nodes;
using Eve.Content;
using Eve.Data;
using Eve.Dungeons.Incursions;
using Eve.Events;
using Eve.Scheduler;
using Eve.Services.Space.Waves;
using Eve.Universe;
using Npgsql;

namespace Eve.Services.Space.Incursions;

/// <summary>
/// The lifecycle of the Sansha incursions (B-L1) and their staging sites (B-S1). Each band keeps its capacity of incursions: when one ends, the band's next one is
/// restart resumes the phases where they were. Its staging sites are dungeons of the wave runtime (<see cref="DungeonWaveDirector"/>), owned by no pilot: they live as long as
/// their incursion and are ended with it, and their NPCs are taken out by the director's sweep.
/// </summary>
public sealed class IncursionDirector
{
    public const string SpawnJob = "incursion.spawn";
    public const string SitesJob = "incursion.sites";
    public const string PhaseJob = "incursion.phase";
    public const string CompletedSubscriber = "incursion.sites.completed";

    /// <summary>The site index of each role: staging 0 to 4, vanguard 100 and up, assault 200 and up, headquarters 300, mothership 400.</summary>
    private const int VanguardIndex = 100, AssaultIndex = 200, HeadquartersIndex = 300, MothershipIndex = 400;

    /// <summary>When a band has no free constellation to spawn in, it tries again after this long.</summary>
    public static readonly TimeSpan NoConstellationRetry = TimeSpan.FromHours(1);

    /// <summary>The site origins are drawn within this distance of the system's origin, in metres.</summary>
    private const double SiteSpread = 50_000;

    private const string MigrationText = """
        CREATE TABLE incursions (
            id bigserial PRIMARY KEY,
            band text NOT NULL,
            constellation_id integer NOT NULL,
            staging_system_id integer NOT NULL,
            systems integer[] NOT NULL,
            phase text NOT NULL,
            phase_since_ms bigint NOT NULL,
            phase_due_ms bigint NOT NULL,
            influence double precision NOT NULL,
            reward_group_id bigint NOT NULL,
            pending_lp bigint NOT NULL DEFAULT 0,
            started_ms bigint NOT NULL,
            ended_ms bigint,
            end_reason text
        );
        CREATE INDEX incursions_open ON incursions (band) WHERE ended_ms IS NULL;
        CREATE TABLE incursion_sites (
            incursion_id bigint NOT NULL REFERENCES incursions (id),
            site_index integer NOT NULL,
            dungeon_id bigint NOT NULL,
            origin_x double precision NOT NULL,
            origin_y double precision NOT NULL,
            origin_z double precision NOT NULL,
            instance_id bigint NOT NULL,
            PRIMARY KEY (incursion_id, site_index)
        );
        """;

    /// <summary>The roles' columns (migration 002): the headquarters and the role systems of each incursion, the role and system of each site, its completion.</summary>
    private const string RolesText = """
        ALTER TABLE incursions ADD COLUMN hq_system_id integer,
            ADD COLUMN vanguard_systems integer[] NOT NULL DEFAULT '{}',
            ADD COLUMN assault_systems integer[] NOT NULL DEFAULT '{}';
        ALTER TABLE incursion_sites ADD COLUMN role text NOT NULL DEFAULT 'staging',
            ADD COLUMN solar_system_id integer,
            ADD COLUMN completed_ms bigint;
        """;

    private sealed record SpawnDue(string Band);

    private sealed record PhaseDue(long IncursionId, string From);

    private sealed record IncursionRef(long IncursionId);

    private readonly NpgsqlDataSource _source;
    private readonly ContentRuntime _content;
    private readonly DurableScheduler _scheduler;
    private readonly DungeonWaveDirector _sites;
    private readonly string _schema;
    private readonly Func<double> _random;

    /// <summary>The constellations of each band (the ones with a system of that band), each with its systems, in id order.</summary>
    private readonly Dictionary<IncursionBand, List<int>> _constellationsOfBand = [];
    private readonly Dictionary<int, List<SolarSystemInfo>> _systemsOfConstellation = [];
    private readonly EventBus _bus;
    private readonly StargateGraph _stargates;
    private readonly SolarSystemCatalog _systems;
    private readonly HashSet<int> _eligibleConstellations = [];

    public IncursionDirector(
        NpgsqlDataSource source, ContentRuntime content, DurableScheduler scheduler, DungeonWaveDirector sites, EventBus bus, SolarSystemCatalog systems,
        StargateGraph stargates, string schema, Func<double>? random = null)
    {
        ArgumentNullException.ThrowIfNull(systems);
        ArgumentNullException.ThrowIfNull(stargates);
        (_source, _content, _scheduler, _sites, _bus, _stargates) = (source, content, scheduler, sites, bus, stargates);
        _schema = Sql.CheckSchema(schema);
        _systems = systems;
        _random = random ?? Random.Shared.NextDouble;
        foreach (SolarSystemInfo system in systems.Systems.OrderBy(s => s.Id))
        {
            if (system.ConstellationId <= 0)
            {
                continue;
            }
            if (!_systemsOfConstellation.TryGetValue(system.ConstellationId, out var list))
            {
                _systemsOfConstellation[system.ConstellationId] = list = [];
            }
            list.Add(system);
        }
        foreach (var (constellation, members) in _systemsOfConstellation)
        {
            // a constellation too small for the layout (a staging, a headquarters and another system) takes no incursion
            foreach (IncursionBand band in Enum.GetValues<IncursionBand>())
            {
                if (members.Count(s => IncursionRules.BandOf(s.Security) == band) >= IncursionRules.MinimumLayoutSystems)
                {
                    _eligibleConstellations.Add(constellation);
                    if (!_constellationsOfBand.TryGetValue(band, out var ids))
                    {
                        _constellationsOfBand[band] = ids = [];
                    }
                    ids.Add(constellation);
                }
            }
        }
    }

    private string Q(string text) => Sql.In(_schema, text);

    public async Task<decimal> BountyMultiplierAsync(int systemId, long occurredAtMs, EventContext? context, CancellationToken cancellationToken)
    {
        if (_systems.Get(systemId) is not { } system || !_eligibleConstellations.Contains(system.ConstellationId))
            return 1m;

        await using var own = context is null ? await _source.OpenConnectionAsync(cancellationToken) : null;
        var active = await Sql.ScalarAsync(own ?? context!.Connection, context?.Transaction, Q("""
            SELECT EXISTS (SELECT 1 FROM {schema}.incursions
                WHERE constellation_id = $1 AND $2 = ANY(systems) AND started_ms <= $3
                    AND (ended_ms IS NULL OR ended_ms > $3))
            """), cancellationToken, system.ConstellationId, systemId, occurredAtMs);
        // The bounty penalty is fixed in all active phases (EveJS incursionSystemEffectContract.js).
        return active is true ? 0.5m : 1m;
    }

    /// <summary>Creates the director's tables in the schema (the space schema of the host). Applied once; a second start changes nothing.</summary>
    public static Task<IReadOnlyList<string>> MigrateAsync(NpgsqlDataSource source, string schema, CancellationToken cancellationToken = default) =>
        Eve.Data.Migrations.ApplyAsync(source, schema, [new Eve.Data.Migration("001_incursions", MigrationText), new Eve.Data.Migration("002_incursion_roles", RolesText)], cancellationToken);

    /// <summary>
    /// Registers the jobs, and fills each band that has never had an incursion to its capacity. Call it before the scheduler starts.
    /// </summary>
    public async Task AttachAsync()
    {
        _scheduler.Register(SpawnJob, (context, token) => SpawnAsync(context, token));
        _scheduler.Register(PhaseJob, (context, token) => PhaseAsync(context, token));
        _scheduler.Register(SitesJob, (context, token) => SitesAsync(context, token));
        _bus.Subscribe(CompletedSubscriber, ["content." + DungeonWaveDirector.Kind + ".completed"], (context, token) => OnSiteCompletedAsync(context, token));
        await using var connection = await _source.OpenConnectionAsync();
        foreach (IncursionBand band in Enum.GetValues<IncursionBand>())
        {
            // a band that has had an incursion keeps its respawn timers across a restart: only a band never used is filled
            if ((long)(await Sql.ScalarAsync(connection, null, Q("SELECT count(*) FROM {schema}.incursions WHERE band = $1"), CancellationToken.None, IncursionRules.NameOf(band)))! > 0)
            {
                continue;
            }
            for (var slot = 0; slot < IncursionRules.Capacity(band); slot++)
            {
                await _scheduler.ScheduleAsync(new JobSpec(SpawnJob, _scheduler.Now)
                {
                    Key = $"fill:{IncursionRules.NameOf(band)}:{slot}",
                    Payload = new SpawnDue(IncursionRules.NameOf(band)),
                    OnDuplicate = OnDuplicate.Keep,
                });
            }
        }
    }

    /// <summary>The incursions that are not gone, as the map reads them (the report row of the client, see <c>BuildIncursionReport</c>).</summary>
    public async Task<IReadOnlyList<JsonObject>> ReadActiveAsync(CancellationToken cancellationToken = default)
    {
        var rows = new List<JsonObject>();
        var finalEncounters = new List<(long Instance, JsonObject Report)>();
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using (var command = Sql.Command(connection, null, Q("""
            SELECT i.id, i.staging_system_id, i.systems, i.phase, i.influence, i.reward_group_id, i.started_ms,
                   i.hq_system_id, i.vanguard_systems, i.assault_systems, mothership.instance_id
            FROM {schema}.incursions i
            LEFT JOIN {schema}.incursion_sites mothership ON mothership.incursion_id = i.id AND mothership.site_index = $1
            WHERE i.ended_ms IS NULL ORDER BY i.id
            """), MothershipIndex))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var staging = reader.GetInt32(1);
                var systems = reader.GetFieldValue<int[]>(2);
                var phase = IncursionRules.PhaseNamed(reader.GetString(3)) ?? IncursionPhase.Mobilized;
                var startedMs = reader.GetInt64(6);
                var systemRows = new JsonArray(SystemRow(staging, IncursionRules.StagingSceneType));
                if (!reader.IsDBNull(7))
                {
                    systemRows.Add(SystemRow(reader.GetInt32(7), IncursionRules.HeadquartersSceneType));
                }
                foreach (var system in reader.GetFieldValue<int[]>(8))
                {
                    systemRows.Add(SystemRow(system, IncursionRules.VanguardSceneType));
                }
                foreach (var system in reader.GetFieldValue<int[]>(9))
                {
                    systemRows.Add(SystemRow(system, IncursionRules.AssaultSceneType));
                }

                var report = new JsonObject
                {
                    ["taleID"] = reader.GetInt64(0),
                    ["templateClassID"] = IncursionRules.TemplateClassId,
                    ["templateNameID"] = 0L,
                    ["stagingSolarSystemID"] = (long)staging,
                    ["aggressorFactionID"] = IncursionRules.AggressorFactionId,
                    ["state"] = (long)IncursionRules.StateOf(phase),
                    ["influence"] = reader.GetDouble(4),
                    ["lastUpdated"] = (startedMs + 11_644_473_600_000L) * 10_000L,
                    ["decayRate"] = 0d,
                    ["graceTime"] = 0d,
                    ["hasFinalEncounter"] = false,
                    ["effects"] = new JsonArray(),
                    ["rewardGroupID"] = reader.GetInt64(5),
                    ["incursedSystems"] = new JsonArray(systems.Select(system => (JsonNode)JsonValue.Create((long)system)!).ToArray()),
                    ["systems"] = systemRows,
                    ["hasChat"] = false,
                    ["chatAnnouncementMessageId"] = 0L,
                };
                rows.Add(report);
                if (!reader.IsDBNull(10))
                {
                    finalEncounters.Add((reader.GetInt64(10), report));
                }
            }
        }

        if (finalEncounters.Count > 0)
        {
            var active = await _content.ReadActiveIdsAsync(connection, finalEncounters.Select(site => site.Instance).ToArray(), cancellationToken);
            foreach (var (instance, report) in finalEncounters)
            {
                report["hasFinalEncounter"] = active.Contains(instance);
            }
        }
        return rows;
    }

    private static JsonObject SystemRow(int system, int sceneType) => new()
    {
        ["locationID"] = (long)system,
        ["sceneType"] = (long)sceneType,
        ["templateNameID"] = 0L,
    };

    /// <summary>The loyalty points pending on each of the reward groups that a live incursion uses (<c>rewardMgr.GetDelayedRewardsByGroupIDs</c>).</summary>
    public async Task<IReadOnlyDictionary<long, long>> PendingLoyaltyPointsAsync(IReadOnlyList<long> rewardGroupIds, CancellationToken cancellationToken = default)
    {
        var pending = new Dictionary<long, long>();
        if (rewardGroupIds.Count == 0)
        {
            return pending;
        }
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(Q("""
            SELECT reward_group_id, sum(pending_lp)::bigint FROM {schema}.incursions
            WHERE ended_ms IS NULL AND reward_group_id = ANY($1) GROUP BY reward_group_id
            """), connection);
        command.Parameters.AddWithValue(rewardGroupIds.ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            pending[reader.GetInt64(0)] = reader.GetInt64(1);
        }
        return pending;
    }

    private async Task SpawnAsync(JobContext context, CancellationToken cancellationToken)
    {
        SpawnDue due = context.Payload<SpawnDue>()!;
        if (IncursionRules.BandNamed(due.Band) is not { } band)
        {
            return;
        }

        await Sql.ExecuteAsync(context.Connection, context.Transaction, "SELECT pg_advisory_xact_lock(hashtext('eve.incursion.spawn'))", cancellationToken);
        long open = (long)(await Sql.ScalarAsync(context.Connection, context.Transaction,
            Q("SELECT count(*) FROM {schema}.incursions WHERE band = $1 AND ended_ms IS NULL"), cancellationToken, due.Band))!;
        if (open >= IncursionRules.Capacity(band))
        {
            return;
        }
        var busy = new HashSet<int>();
        await using (var command = Sql.Command(context.Connection, context.Transaction, Q("SELECT constellation_id FROM {schema}.incursions WHERE ended_ms IS NULL")))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                busy.Add(reader.GetInt32(0));
            }
        }
        var free = (_constellationsOfBand.TryGetValue(band, out var candidates) ? candidates : new List<int>()).Where(c => !busy.Contains(c)).ToList();
        if (free.Count == 0)
        {
            await context.ScheduleAsync(new JobSpec(SpawnJob, context.NowMs + (long)NoConstellationRetry.TotalMilliseconds)
            {
                Key = $"retry:{due.Band}:{context.NowMs}",
                Payload = due,
            }, cancellationToken);
            return;
        }
        int constellation = free[Pick(free.Count)];
        var members = _systemsOfConstellation[constellation].Where(s => IncursionRules.BandOf(s.Security) == band).ToList();
        SolarSystemInfo stagingSystem = members[Pick(members.Count)];
        int staging = stagingSystem.Id;
        int[] systems = members.Select(s => s.Id).ToArray();

        var jumps = _stargates.JumpsFrom(staging);
        if (members.Any(s => !jumps.ContainsKey(s.Id)))
        {
            // a system the gates do not reach from the staging one: the layout cannot be made now, the band tries again later
            await context.ScheduleAsync(new JobSpec(SpawnJob, context.NowMs + (long)NoConstellationRetry.TotalMilliseconds)
            {
                Key = $"retry:{due.Band}:{context.NowMs}",
                Payload = due,
            }, cancellationToken);
            return;
        }
        var (headquarters, vanguards, assaults) = IncursionRules.LayoutOf(members.Where(s => s.Id != staging)
            .Select(s => (s.Id, (double)jumps[s.Id])).ToList());
        long nowMs = context.NowMs;
        long id = (long)(await Sql.ScalarAsync(context.Connection, context.Transaction, Q("""
            INSERT INTO {schema}.incursions (band, constellation_id, staging_system_id, systems, phase, phase_since_ms, phase_due_ms, influence, reward_group_id, started_ms,
                hq_system_id, vanguard_systems, assault_systems)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $6, $10, $11, $12) RETURNING id
            """), cancellationToken, due.Band, constellation, staging, systems, IncursionRules.NameOf(IncursionPhase.Established), nowMs,
            nowMs + (long)IncursionRules.EstablishedLength.TotalMilliseconds, IncursionRules.FullInfluence, IncursionRules.StagingRewardGroupId,
            headquarters, vanguards.ToArray(), assaults.ToArray()))!;
        await context.ScheduleAsync(PhaseSpec(id, IncursionPhase.Established, nowMs + (long)IncursionRules.EstablishedLength.TotalMilliseconds), cancellationToken);
        await context.ScheduleAsync(new JobSpec(SitesJob, nowMs) { Key = $"sites:{id}", Payload = new IncursionRef(id) }, cancellationToken);
    }

    private async Task PhaseAsync(JobContext context, CancellationToken cancellationToken)
    {
        PhaseDue due = context.Payload<PhaseDue>()!;
        if (IncursionRules.PhaseNamed(due.From) is not { } from || IncursionRules.LengthOf(from) is null)
        {
            return;
        }
        await using var command = Sql.Command(context.Connection, context.Transaction,
            Q("SELECT phase, band FROM {schema}.incursions WHERE id = $1 FOR UPDATE"), due.IncursionId);
        string? phase = null;
        string band = "";
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (await reader.ReadAsync(cancellationToken))
            {
                (phase, band) = (reader.GetString(0), reader.GetString(1));
            }
        }

        if (phase != IncursionRules.NameOf(from))
        {
            return;
        }

        long nowMs = context.ScheduledForMs;
        if (from == IncursionPhase.Withdrawing)
        {
            await EndAsync(context.Connection, context.Transaction, due.IncursionId, band, "withdrawn", nowMs, cancellationToken);
            return;
        }
        var next = from == IncursionPhase.Established ? IncursionPhase.Mobilized : IncursionPhase.Withdrawing;
        long dueMs = nowMs + (long)IncursionRules.LengthOf(next)!.Value.TotalMilliseconds;
        await Sql.ExecuteAsync(context.Connection, context.Transaction,
            Q("UPDATE {schema}.incursions SET phase = $2, phase_since_ms = $3, phase_due_ms = $4 WHERE id = $1"),
            cancellationToken, due.IncursionId, IncursionRules.NameOf(next), nowMs, dueMs);
        await context.ScheduleAsync(PhaseSpec(due.IncursionId, next, dueMs), cancellationToken);
    }

    /// <summary>
    /// The sites of an incursion, each started once (its unique key is its incursion and its index), so a repeated job finds the sites it started: the staging sites,
    /// then one vanguard, one assault per role system and the headquarters, each a dungeon of its role's templates. Once the influence is gone and the headquarters site
    /// is done, the mothership is started in the headquarters system, after the protection of its band (or the job is due again when the protection ends). A site that
    /// is refused stops the job, which the scheduler retries.
    /// </summary>
    private async Task SitesAsync(JobContext context, CancellationToken cancellationToken)
    {
        IncursionRef due = context.Payload<IncursionRef>()!;
        int staging, headquarters;
        int[] vanguards, assaults;
        string phase, band;
        long startedMs;
        double influence;
        // Site jobs for the same incursion must not make placement decisions concurrently.
        await using (var command = Sql.Command(context.Connection, context.Transaction,
            Q("SELECT staging_system_id, hq_system_id, vanguard_systems, assault_systems, phase, band, started_ms, influence FROM {schema}.incursions WHERE id = $1 FOR NO KEY UPDATE"), due.IncursionId))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
            {
                return;
            }
            (staging, headquarters) = (reader.GetInt32(0), reader.GetInt32(1));
            (vanguards, assaults) = (reader.GetFieldValue<int[]>(2), reader.GetFieldValue<int[]>(3));
            (phase, band, startedMs, influence) = (reader.GetString(4), reader.GetString(5), reader.GetInt64(6), reader.GetDouble(7));
        }
        if (phase == IncursionRules.NameOf(IncursionPhase.Ended))
        {
            return;
        }
        var made = new HashSet<int>();
        await using (var existing = Sql.Command(context.Connection, context.Transaction,
            Q("SELECT site_index FROM {schema}.incursion_sites WHERE incursion_id = $1"), due.IncursionId))
        await using (var reader = await existing.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                made.Add(reader.GetInt32(0));
            }
        }
        var planned = new List<(int Index, IncursionSiteRole Role, int System, IReadOnlyList<long> Dungeons)>();
        for (var index = 0; index < IncursionRules.StagingSiteCount; index++)
        {
            planned.Add((index, IncursionSiteRole.Staging, staging, IncursionRules.StagingDungeonIds));
        }
        planned.Add((HeadquartersIndex, IncursionSiteRole.Headquarters, headquarters, IncursionRules.HeadquartersDungeonIds));
        for (var index = 0; index < vanguards.Length; index++)
        {
            planned.Add((VanguardIndex + index, IncursionSiteRole.Vanguard, vanguards[index], IncursionRules.VanguardDungeonIds));
        }
        for (var index = 0; index < assaults.Length; index++)
        {
            planned.Add((AssaultIndex + index, IncursionSiteRole.Assault, assaults[index], IncursionRules.AssaultDungeonIds));
        }
        foreach (var (index, role, system, dungeons) in planned)
        {
            // A recorded slot is one encounter for this incursion. Content deduplicates only active instances.
            if (made.Contains(index))
            {
                continue;
            }
            var (dungeon, origin) = (dungeons[Pick(dungeons.Count)], RandomOrigin());
            var start = await _sites.StartForSystemAsync(system, origin, dungeon, $"incursion:{due.IncursionId}:site:{index}", IncursionRules.MaximumLifetime,
                context.Connection, context.Transaction, cancellationToken);
            if (start.InstanceId is not { } instance)
            {
                throw new InvalidOperationException($"incursion {due.IncursionId} {IncursionRules.NameOf(role)} site {index} (dungeon {dungeon}): {start.Refusal}");
            }
            await Sql.ExecuteAsync(context.Connection, context.Transaction,
                Q("""
                INSERT INTO {schema}.incursion_sites (incursion_id, site_index, dungeon_id, origin_x, origin_y, origin_z, instance_id, role, solar_system_id)
                VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9) ON CONFLICT (incursion_id, site_index) DO NOTHING
                """),
                cancellationToken, due.IncursionId, index, dungeon, origin[0], origin[1], origin[2], instance, IncursionRules.NameOf(role), system);
        }
        if (influence > 0 || made.Contains(MothershipIndex) || !await HeadquartersDoneAsync(context, due.IncursionId, cancellationToken))
        {
            return;
        }
        // the mothership waits for its protection: the job is due again when the protection ends
        var protection = IncursionRules.MothershipProtection(IncursionRules.BandNamed(band)!.Value);
        long eligibleMs = startedMs + (long)protection.TotalMilliseconds;
        if (context.NowMs < eligibleMs)
        {
            await context.ScheduleAsync(new JobSpec(SitesJob, eligibleMs) { Key = $"mothership:{due.IncursionId}", Payload = due, OnDuplicate = OnDuplicate.Keep }, cancellationToken);
            return;
        }
        var mothershipDungeon = IncursionRules.MothershipDungeonId(IncursionRules.BandNamed(band)!.Value);
        var mothership = await _sites.StartForSystemAsync(headquarters, RandomOrigin(), mothershipDungeon, $"incursion:{due.IncursionId}:mothership",
            IncursionRules.MaximumLifetime, context.Connection, context.Transaction, cancellationToken);
        if (mothership.InstanceId is not { } mothershipInstance)
        {
            throw new InvalidOperationException($"incursion {due.IncursionId} mothership: {mothership.Refusal}");
        }
        var mothershipOrigin = RandomOrigin();
        await Sql.ExecuteAsync(context.Connection, context.Transaction,
            Q("""
            INSERT INTO {schema}.incursion_sites (incursion_id, site_index, dungeon_id, origin_x, origin_y, origin_z, instance_id, role, solar_system_id)
            VALUES ($1, $2, $3, $4, $5, $6, $7, 'mothership', $8) ON CONFLICT (incursion_id, site_index) DO NOTHING
            """),
            cancellationToken, due.IncursionId, MothershipIndex, mothershipDungeon, mothershipOrigin[0], mothershipOrigin[1], mothershipOrigin[2], mothershipInstance, headquarters);
    }

    private async Task<bool> HeadquartersDoneAsync(JobContext context, long incursionId, CancellationToken cancellationToken) =>
        await Sql.ScalarAsync(context.Connection, context.Transaction,
            Q("SELECT 1 FROM {schema}.incursion_sites WHERE incursion_id = $1 AND role = 'headquarters' AND completed_ms IS NOT NULL"), cancellationToken, incursionId) is not null;

    /// <summary>
    /// A site completed (the content runtime's <c>content.dungeon.completed</c>): when it is one of the incursion's sites, its completion is recorded and the influence
    /// </summary>
    private async Task OnSiteCompletedAsync(EventContext context, CancellationToken cancellationToken)
    {
        using JsonDocument document = JsonDocument.Parse(context.Event.PayloadJson);
        if (!document.RootElement.TryGetProperty("instanceId", out var instanceElement) || !instanceElement.TryGetInt64(out long instanceId))
        {
            return;
        }
        long incursionId;
        string role;
        await using (var command = Sql.Command(context.Connection, context.Transaction,
            Q("UPDATE {schema}.incursion_sites SET completed_ms = $2 WHERE instance_id = $1 AND completed_ms IS NULL RETURNING incursion_id, role"), instanceId, _scheduler.Now))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
            {
                return;
            }
            (incursionId, role) = (reader.GetInt64(0), reader.GetString(1));
        }
        string band;
        string phase;
        await using (var command = Sql.Command(context.Connection, context.Transaction, Q("SELECT band, phase FROM {schema}.incursions WHERE id = $1 FOR UPDATE"), incursionId))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
            {
                return;
            }
            (band, phase) = (reader.GetString(0), reader.GetString(1));
        }
        if (phase == IncursionRules.NameOf(IncursionPhase.Ended))
        {
            return;
        }
        if (role == IncursionRules.NameOf(IncursionSiteRole.Mothership))
        {
            await EndAsync(context.Connection, context.Transaction, incursionId, band, "mothership_defeated", _scheduler.Now, cancellationToken);
            return;
        }
        long total = (long)(await Sql.ScalarAsync(context.Connection, context.Transaction,
            Q("SELECT count(*) FROM {schema}.incursion_sites WHERE incursion_id = $1 AND role <> 'mothership'"), cancellationToken, incursionId))!;
        long done = (long)(await Sql.ScalarAsync(context.Connection, context.Transaction,
            Q("SELECT count(*) FROM {schema}.incursion_sites WHERE incursion_id = $1 AND role <> 'mothership' AND completed_ms IS NOT NULL"), cancellationToken, incursionId))!;
        double influence = total == 0 ? IncursionRules.FullInfluence : Math.Max(0d, IncursionRules.FullInfluence - (double)done / total);
        await Sql.ExecuteAsync(context.Connection, context.Transaction, Q("UPDATE {schema}.incursions SET influence = $2 WHERE id = $1"), cancellationToken, incursionId, influence);
        // the sites job looks at the influence again: the mothership starts when it is gone and the headquarters site is done
        await _scheduler.ScheduleAsync(context.Connection, context.Transaction,
            new JobSpec(SitesJob, _scheduler.Now) { Key = $"sites:{incursionId}:done:{instanceId}", Payload = new IncursionRef(incursionId) }, cancellationToken);
    }

    private async Task EndAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long incursionId, string band, string reason, long nowMs, CancellationToken cancellationToken)
    {
        await Sql.ExecuteAsync(connection, transaction,
            Q("UPDATE {schema}.incursions SET phase = $2, phase_since_ms = $3, phase_due_ms = $3, ended_ms = $3, end_reason = $4 WHERE id = $1"),
            cancellationToken, incursionId, IncursionRules.NameOf(IncursionPhase.Ended), nowMs, reason);
        var sites = new List<long>();
        await using (var sitesCommand = Sql.Command(connection, transaction, Q("SELECT instance_id FROM {schema}.incursion_sites WHERE incursion_id = $1"), incursionId))
        await using (var sitesReader = await sitesCommand.ExecuteReaderAsync(cancellationToken))
        {
            while (await sitesReader.ReadAsync(cancellationToken))
            {
                sites.Add(sitesReader.GetInt64(0));
            }
        }
        foreach (long instance in sites)
        {
            await _content.AbandonAsync(connection, transaction, instance, $"incursion {incursionId} ended", cancellationToken);
        }
        await _scheduler.ScheduleAsync(connection, transaction, new JobSpec(SpawnJob, nowMs + (long)IncursionRules.RespawnDelay(_random()).TotalMilliseconds)
        {
            Key = $"respawn:{incursionId}",
            Payload = new SpawnDue(band),
        }, cancellationToken);
    }

    private JobSpec PhaseSpec(long incursionId, IncursionPhase from, long runAtMs) =>
        new(PhaseJob, runAtMs) { Key = $"phase:{incursionId}:{IncursionRules.NameOf(from)}", Payload = new PhaseDue(incursionId, IncursionRules.NameOf(from)) };

    private int Pick(int count) => Math.Min(count - 1, (int)Math.Floor(_random() * count));

    private double[] RandomOrigin() => [Offset(), Offset(), Offset()];

    private double Offset() => (_random() * 2 - 1) * SiteSpread;

}
