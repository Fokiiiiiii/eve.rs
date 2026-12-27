using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eve.Content;
using Eve.Events;
using Eve.Scheduler;
using Eve.Universe;
using Eve.Wormholes;
using Npgsql;

namespace Eve.Services.Space.Sites;

/// <summary>Where a site is in the content runtime's data and what it is: the facts of an instance of <c>anomaly</c> or <c>signature</c> content that the scan and the cleanup read.</summary>
public sealed record SiteRecord(long InstanceId, int SolarSystemId, string Kind, int Slot, string TemplateId, string Code, double[] Position, long? ExpiresMs)
{
    public bool IsAnomaly => Kind == SiteTemplate.Anomaly;
    public string? Name { get; init; }

    /// <summary>The record of an instance the director made, or null for content of the same kind that it did not make.</summary>
    public static SiteRecord? Of(ContentInstance instance)
    {
        if (!instance.Definition.StartsWith(CosmicSiteDirector.DefinitionPrefix, StringComparison.Ordinal) || JsonNode.Parse(instance.DataJson) is not JsonObject data
            || data["position"] is not JsonArray position || position.Count != 3)
        {
            return null;
        }
        return new SiteRecord(instance.Id, (int)instance.Owner, instance.Kind, (int?)data["slot"] ?? 0, (string?)data["template"] ?? "", (string?)data["targetID"] ?? "",
            [(double)position[0]!, (double)position[1]!, (double)position[2]!], instance.ExpiresMs) { Name = (string?)data["name"] };
    }
}

/// <summary>
/// the system scanner) or a <c>signature</c> (found with probes), owned by its solar system, started once for a slot of the system (<c>system:{id}:slot:{n}</c>), with the NPCs it holds
/// counted by an objective of <c>npc.killed</c>. The director keeps every slot of a system filled: a recurring job <see cref="SpawnJob"/> per system fills what is missing, and a
/// of its own exists; the instance is the site and its data say where it is.
/// </summary>
public sealed partial class CosmicSiteDirector
{
    private const long IceRespawnMs = 6 * 60 * 60 * 1000;
    public const string SpawnJob = "site.spawn";
    public const string RespawnSubscriber = "site.respawn";
    private const int SiteSlotsPerSystem = 1_000;

    /// <summary>The prefix of the definition id of every site (a name stored in the database).</summary>
    public const string DefinitionPrefix = "site.";

    /// <summary>The event that a site's container is emptied or hacked, per site (<c>{ solarSystemId, site }</c>): the objective of a data or a relic site.</summary>
    public const string ContainerClearedTopic = "site.container.cleared";

    /// <summary>How long a site lasts when nobody clears it (the reference's spawn profiles: <c>siteLifetimeMinutes</c> 1440).</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);

    /// <summary>How often a system is looked at for a slot that is empty (a site that ends is replaced at once; this covers what a restart or a failure missed).</summary>
    public static readonly TimeSpan Sweep = TimeSpan.FromMinutes(5);

    /// <summary>The event that the rooms of a site with acceleration gates are cleared (<c>{ solarSystemId, site }</c>).</summary>
    public const string RoomsClearedTopic = "site.rooms.cleared";

    private const string RoomsSubscriber = "site.rooms";

    private sealed record SpawnDue(int SolarSystemId);

    private readonly NpgsqlDataSource _source;
    private readonly ContentRuntime _content;
    private readonly DurableScheduler _scheduler;
    private readonly SiteTemplates _templates;
    private readonly ISiteAnchors _anchors;
    private readonly SolarSystemCatalog _systems;
    private readonly Action<string>? _log;
    private readonly Func<int, bool>? _occupied;
    private readonly Func<int, int?>? _wormholeClassOf;
    private readonly SovUpgradeSites _upgradeSites;

    public const string GhostJob = "site.ghost";
    private sealed record GhostDue(long Site, bool Armed = false, bool Response = false);
    public SiteContainerHacks? GhostHacks { get; set; }
    public SpaceSessions? GhostSpace { get; set; }

    public static int HiddenSeconds(long site) => 30 + (int)(SiteSeed.Hash($"ghost:{site}") % 151);

    private Task ScheduleGhostAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long siteId, CancellationToken token) =>
        _scheduler.ScheduleAsync(connection, transaction, new JobSpec(GhostJob, _scheduler.Now)
        {
            Key = $"ghost:{siteId}", Payload = new GhostDue(siteId), OnDuplicate = OnDuplicate.Keep,
        }, token);

    private async Task GhostAsync(JobContext job, CancellationToken token)
    {
        var due = job.Payload<GhostDue>()!;
        if (GhostSpace is not { } space || GhostHacks is not { } hacks
            || (await _content.ReadInstancesAsync(job.Connection, job.Transaction, [due.Site], token)).SingleOrDefault() is not { State: "active" } instance
            || SiteRecord.Of(instance) is not { } site || _templates.ById(site.TemplateId) is not { Pool: "ghost" } template)
            return;
        if (!due.Armed)
        {
            if (!await space.NearGhostSiteAsync(site, token))
            {
                job.RunAgainAt(job.NowMs + (space.HasPilotsIn(site.SolarSystemId) ? 1000 : 15_000));
                return;
            }
            job.RunAgainAt(job.NowMs + HiddenSeconds(site.InstanceId) * 1000L, due with { Armed = true });
            return;
        }
        if (!due.Response)
        {
            if (space.HasPilotsIn(site.SolarSystemId) && !space.HasSiteNpcs(site.InstanceId))
            {
                foreach (var wave in template.Response)
                {
                    if (wave.ProfileCounts is { Count: > 0 } profiles)
                        await space.SpawnSiteProfilesWaveAsync(site.SolarSystemId, site.InstanceId, site.Position, site.Name is not null,
                            [.. profiles.SelectMany(p => Enumerable.Repeat(p.ProfileId, p.Count))], token);
                    else
                        await space.SpawnSiteWaveAsync(site.SolarSystemId, site.InstanceId, site.Position, site.Name is not null, wave.Query, wave.Amount, token);
                }
            }
            job.RunAgainAt(job.NowMs + 30_000, due with { Response = true });
            return;
        }
        var caches = await hacks.DetonateAsync(job.Connection, job.Transaction, site.InstanceId, token);
        job.AfterCommit(_ =>
        {
            hacks.RemoveDetonatedCaches(caches);
            return Task.CompletedTask;
        });
    }

    /// <summary>The store the containers of a site are placed in (their fill is in the site's transaction). Null: a site has no containers placed.</summary>
    public SiteContainerStore? Containers { get; set; }

    /// <summary>Makes the container's inventory item (a ship-less item in the system, its id is the container's id) in the caller's transaction.</summary>
    public Func<NpgsqlConnection, NpgsqlTransaction, int, int, Task<long>>? NewContainerAsync { get; set; }

    /// <summary>The type and group of a container by the name the template gives (the static data) and whether it is a relic container; never null when the kind has a type.</summary>
    public Func<string, bool, (int TypeId, int GroupId)?>? ContainerType { get; set; }
    private readonly ConcurrentDictionary<int, Lazy<Task>> _ensured = new();

    /// system nobody is in is not seen); null means every system is kept filled.</param>
    /// <param name="wormholeClassOf">The wormhole class of a J-space system (null for any other system). Such a system's sites are the plan of <see cref="WormholeSites"/>;
    /// null means J-space has no sites.</param>
    public CosmicSiteDirector(
        NpgsqlDataSource source, ContentRuntime content, DurableScheduler scheduler, SiteTemplates templates, ISiteAnchors anchors, SolarSystemCatalog systems,
        Action<string>? log = null, Func<int, bool>? occupied = null, Func<int, int?>? wormholeClassOf = null)
    {
        (_source, _content, _scheduler, _templates, _anchors, _systems, _log, _occupied, _wormholeClassOf) =
            (source, content, scheduler, templates, anchors, systems, log, occupied, wormholeClassOf);
        _upgradeSites = new SovUpgradeSites(templates);
    }

    public SiteTemplates Templates => _templates;

    public async Task<SiteAnchor?> AnchorAsync(int system, long id, CancellationToken token) =>
        _systems.Get(system) is null ? null : (await _anchors.OfAsync(system, token)).FirstOrDefault(anchor => anchor.Id == id);

    /// <summary>Additional sites use the upper half of the scanner's slot range, outside the normal and sovereignty draws.</summary>
    public async Task<SiteRecord?> PublishAsync(int system, int dungeonId, string name, long expiresMs, CancellationToken token = default, string? modId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (expiresMs <= Now || dungeonId <= 0 || (BandOf(system) is null && WormholeClassOf(system) is null)
            || _templates.All.FirstOrDefault(t => t.DungeonId == dungeonId && (!t.Gated || Rooms is not null)) is not { } template)
            return null;

        return await PublishAsync(system, template, name, expiresMs, token, modId, null);
    }

    private async Task<SiteRecord?> PublishAsync(int system, SiteTemplate template, string name, long expiresMs,
        CancellationToken token, string? modId, Eve.Dungeons.DungeonDesign? design)
    {
        var anchors = await _anchors.OfAsync(system, token);
        await using var connection = await _source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await Eve.Data.Sql.ExecuteAsync(connection, transaction, "SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", token, $"site.publish:{system}");
        var active = await ActiveAsync(system, token);
        var slots = active.Select(site => site.Slot).ToHashSet();
        var slot = Enumerable.Range(SiteSlotsPerSystem / 2, SiteSlotsPerSystem / 2).First(index => !slots.Contains(index));
        if (expiresMs <= Now)
            return null;
        var key = $"system:{system}:published:{Guid.NewGuid():N}";
        var id = await StartSiteAsync(connection, transaction, template, system, slot, key, key, anchors,
            active.Select(site => site.Code).ToHashSet(StringComparer.Ordinal), token, name, expiresMs, modId, design);
        var site = SiteRecord.Of((await _content.GetForUpdateAsync(connection, transaction, id, token))!)!;
        await transaction.CommitAsync(token);
        _scheduler.Wake();
        return site;
    }

    /// <summary>The pirates that hold a system's region (the keys of <c>NpcAuthority.PirateOfRegion</c>), or null.</summary>
    public Func<int, string?>? PiratesOf { get; set; }

    /// <summary>The dungeons that are the rooms of the sites with acceleration gates. Null: no such site is made.</summary>
    public ISiteRooms? Rooms { get; set; }

    /// <summary>The upgrades of the sovereignty hubs, whose sites the director keeps besides a system's own. Null: no system has any.</summary>
    public SovUpgradeSource? Sovereignty { get; set; }

    public long Now => _scheduler.Now;

    /// <summary>The content of every site, one definition per site: its waves of NPCs and, after them, its containers, each counted by an objective. Define them before the content runtime attaches.</summary>
    public static IEnumerable<ContentDefinition> Definitions(SiteTemplates templates) => templates.All.Select(Definition);

    public static ContentDefinition Definition(SiteTemplate template)
    {
        var objectives = new List<ObjectiveDef>();
        for (var index = 0; index < template.Waves.Count; index++)
        {
            objectives.Add(new ObjectiveDef(
                $"wave{index + 1}", "counter", new { topic = "npc.killed", where = new { site = "$instance" }, scopeField = "solarSystemId" }, Target: template.Waves[index].Amount));
        }
        if (template.Id == SiteTemplates.ShatteredIceId)
        {
            objectives.Add(new ObjectiveDef("ice", "counter", new
            {
                topic = Eve.Ships.OreMinedEvent.Topic,
                scopeField = "solarSystemId",
                where = new { launcherId = "$instance", asteroidRemaining = 0, yieldKind = "ice" },
            }, Target: template.Rocks!.Count));
        }
        if (template.Gated)
        {
            objectives.Add(new ObjectiveDef("rooms", "counter", new { topic = RoomsClearedTopic, where = new { site = "$instance" }, scopeField = "solarSystemId" }));
        }
        if (template.ContainerCount > 0)
        {
            objectives.Add(new ObjectiveDef(
                "containers", "counter", new { topic = ContainerClearedTopic, where = new { site = "$instance" }, scopeField = "solarSystemId" }, Target: template.ContainerCount));
        }
        return new ContentDefinition(template.Kind, template.DefinitionId, objectives)
        {
            DurationMs = (long)Lifetime.TotalMilliseconds,
            Order = template.Gated ? ObjectiveOrder.Parallel : ObjectiveOrder.Sequential,
        };
    }

    /// <summary>Defines the sites in the content runtime, registers the job and subscribes to the end of a site. Call it before the foundations start.</summary>
    public void Attach(ContentRuntime content, EventBus events)
    {
        foreach (var definition in Definitions(_templates))
        {
            content.Define(definition);
        }
        AttachModSites(events);
        _scheduler.Register(GhostJob, GhostAsync);
        _scheduler.Register(SpawnJob, async (job, _) =>
            await FillAsync(job.Connection, job.Transaction, job.Payload<SpawnDue>()!.SolarSystemId));
        events.Subscribe(RoomsSubscriber, ["content.dungeon.completed", "content.dungeon.failed"], async (context, token) =>
        {
            if (context.Event.Json().TryGetProperty("data", out var dungeon) && dungeon.TryGetProperty("siteId", out var id) && id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var site)
                && dungeon.TryGetProperty("solarSystemId", out var system))
            {
                if (context.Event.Topic == "content.dungeon.completed")
                {
                    await events.PublishAsync(context.Connection, context.Transaction, RoomsClearedTopic, new { solarSystemId = system.GetInt32(), site },
                        key: $"system:{system.GetInt32()}", cancellationToken: token);
                }
                else
                {
                    await content.AbandonAsync(context.Connection, context.Transaction, site, "the rooms of the site failed", token);
                }
            }
        });
        events.Subscribe(RespawnSubscriber,
            ["content.anomaly.completed", "content.anomaly.expired", "content.signature.completed", "content.signature.expired"],
            async (context, _) =>
            {
                var ended = context.Event.Json();
                if (ended.TryGetProperty("definition", out var definition) && definition.GetString() is { } id && id.StartsWith(DefinitionPrefix, StringComparison.Ordinal)
                    && ended.TryGetProperty("owner", out var owner) && owner.TryGetInt32(out var system))
                {
                    if (id == DefinitionPrefix + SiteTemplates.ShatteredIceId && context.Event.Topic == "content.anomaly.completed")
                    {
                        await _scheduler.ScheduleAsync(context.Connection, context.Transaction,
                            new JobSpec(SpawnJob, context.Event.OccurredMs + IceRespawnMs)
                            {
                                Key = $"ice:{system}", Payload = new SpawnDue(system), OnDuplicate = OnDuplicate.Replace,
                            });
                    }
                    else
                        await FillAsync(context.Connection, context.Transaction, system);
                    // A resource site takes its clouds and rocks out of the world when it ends.
                    if (RemoveResources is { } remove && ended.TryGetProperty("instanceId", out var instance) && instance.TryGetInt64(out var siteId)
                        && _templates.ById(id[DefinitionPrefix.Length..]) is { HasResources: true })
                    {
                        await remove(context.Connection, context.Transaction, system, siteId);
                    }
                }
            });
    }

    /// <summary>
    /// </summary>
    public static readonly IReadOnlySet<int> NoSiteSystems = new HashSet<int> { 30_100_000 };

    /// <summary>The band of security a system's sites are chosen for, or null when it has none (a wormhole system, a system the static data does not have, a system in <see cref="NoSiteSystems"/>).</summary>
    public string? BandOf(int solarSystemId) =>
        _systems.Get(solarSystemId) is not { } system || solarSystemId is >= 31_000_000 and <= 31_999_999 || NoSiteSystems.Contains(solarSystemId)
            ? null
            : Security.ClassFromLevel(system.Security) switch
            {
                SecurityClass.ZeroSec => "nullsec",
                SecurityClass.LowSec => "lowsec",
                _ => "highsec",
            };

    /// <summary>
    /// Makes sure the system has its sites and its recurring job (once in this process; the content runtime's unique key keeps a second start from making a second site). Whoever looks at
    /// a system's sites (a probe scan, the system scanner) or comes to it asks first.
    /// </summary>
    public Task EnsureAsync(int solarSystemId, CancellationToken cancellationToken = default)
    {
        // A scanner read before the first pilot enters must not cache an empty fill.
        if (_occupied is { } occupied && !occupied(solarSystemId))
            return Task.CompletedTask;

        var ensured = _ensured.GetOrAdd(solarSystemId, system => new Lazy<Task>(() => StartAsync(system)));
        if (ensured.Value.IsFaulted)
        {
            _ensured.TryRemove(new KeyValuePair<int, Lazy<Task>>(solarSystemId, ensured));
        }
        return ensured.Value.WaitAsync(cancellationToken);
    }

    private async Task StartAsync(int solarSystemId)
    {
        if (BandOf(solarSystemId) is null && WormholeClassOf(solarSystemId) is null)
        {
            return;
        }
        await using (var connection = await _source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            if (Containers is { } store && ContainerType is { } typeOf && NewContainerAsync is not null)
            {
                // Sites already active when the first pilot arrives can predate their corrected container template.
                foreach (var site in await ActiveAsync(solarSystemId))
                {
                    if (_templates.ById(site.TemplateId) is not { } template) continue;
                    if (template.Pool == "ghost" && await store.HasSecureResearchCacheAsync(connection, transaction, site.InstanceId))
                        await ScheduleGhostAsync(connection, transaction, site.InstanceId, CancellationToken.None);
                    if (template.Containers.Any(container => container.Types.Count > 0) &&
                        await _content.GetForUpdateAsync(connection, transaction, site.InstanceId) is { State: "active", ExpiresMs: { } expires } &&
                        expires > _scheduler.Now && !await store.HasSiteRowsAsync(connection, transaction, site.InstanceId))
                    {
                        await PlaceContainersAsync(connection, transaction, store, typeOf, template, site.InstanceId,
                            solarSystemId, site.Position, site.Code, expires);
                    }
                }
            }
            await FillSitesAsync(connection, transaction, solarSystemId);
            await _scheduler.ScheduleAsync(connection, transaction, new JobSpec(SpawnJob, _scheduler.Now + (long)Sweep.TotalMilliseconds)
            {
                Key = $"system:{solarSystemId}", Payload = new SpawnDue(solarSystemId), EveryMs = (long)Sweep.TotalMilliseconds, OnDuplicate = OnDuplicate.Keep,
            });
            await transaction.CommitAsync();
        }
        _scheduler.Wake();
    }

    /// <summary>The active sites of a system, of both kinds.</summary>
    public async Task<IReadOnlyList<SiteRecord>> ActiveAsync(int solarSystemId, CancellationToken cancellationToken = default)
    {
        var now = _scheduler.Now;
        var sites = new List<SiteRecord>();
        foreach (var kind in new[] { SiteTemplate.Anomaly, SiteTemplate.Signature })
        {
            foreach (var instance in await _content.ActiveOfAsync(kind, solarSystemId, cancellationToken))
            {
                if (SiteRecord.Of(instance) is { } site && (site.ExpiresMs is not { } expires || expires > now))
                {
                    sites.Add(site);
                }
            }
        }
        return sites;
    }

    /// <summary>Finds an active, directly warpable anomaly using the same identifiers the scanner publishes.</summary>
    public async Task<WarpCoordinates?> ResolveAnomalyWarpAsync(
        int solarSystemId, long siteId, string? targetCode, CancellationToken cancellationToken = default)
    {
        var firstId = SiteIdOf(solarSystemId, 0);
        if (targetCode is null && (siteId < firstId || siteId >= firstId + SiteSlotsPerSystem))
            return null;

        await EnsureAsync(solarSystemId, cancellationToken);
        var code = targetCode?.Trim();
        var site = (await ActiveAsync(solarSystemId, cancellationToken)).FirstOrDefault(candidate => candidate.IsAnomaly
            && (code is null ? SiteIdOf(solarSystemId, candidate.Slot) == siteId : string.Equals(candidate.Code, code, StringComparison.OrdinalIgnoreCase)));
        return site is { Position: [var x, var y, var z] } && double.IsFinite(x) && double.IsFinite(y) && double.IsFinite(z)
            ? new WarpCoordinates(solarSystemId, x, y, z)
            : null;
    }

    /// <summary>
    /// Starts a site for every slot of the system that has none, in the caller's transaction. A slot's site is chosen among the sites of its kind and family that appear in the system's
    /// band, and placed beside one of the system's celestials, both by a seed made of the slot and of the site that was in it before (a respawn is therefore somewhere else, and the same
    /// run of the same history gives the same place).
    /// </summary>
    public Task FillAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, int solarSystemId, CancellationToken cancellationToken = default) =>
        _occupied is { } occupied && !occupied(solarSystemId)
            ? Task.CompletedTask
            : FillSitesAsync(connection, transaction, solarSystemId, cancellationToken);

    private async Task FillSitesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, int solarSystemId, CancellationToken cancellationToken = default)
    {
        if (WormholeClassOf(solarSystemId) is { } wormholeClass)
        {
            await FillWormholeAsync(connection, transaction, solarSystemId, wormholeClass, cancellationToken);
            return;
        }
        if (BandOf(solarSystemId) is not { } band)
        {
            return;
        }
        var active = await ActiveAsync(solarSystemId, cancellationToken);
        var codes = active.Select(site => site.Code).ToHashSet(StringComparer.Ordinal);
        var running = active.Select(site => site.TemplateId).ToHashSet(StringComparer.Ordinal);
        IReadOnlyList<SiteAnchor>? anchors = null;
        var place = _systems.Get(solarSystemId)!;
        var draw = new SiteDraw(_templates, place, band, PiratesOf?.Invoke(solarSystemId), Rooms is not null);
        foreach (var slot in draw.Slots(_scheduler.Now))
        {
            if (slot.Window is { } once && await _content.FindAsync(connection, transaction, slot.Kind, once, cancellationToken) is not null)
            {
                continue;
            }
            await FillSlotAsync(slot.Index, slot.Kind, slot.Pool, slot.Candidates, slot.Window);
        }
        if (band != "nullsec" || Sovereignty is not { } sovereignty)
        {
            return;
        }
        // a site stays until it is cleared or expires when its upgrade stops; only no new one comes
        if (sovereignty.UpgradesOf(solarSystemId) is { Count: > 0 } upgrades)
        {
            foreach (var site in _upgradeSites.ThreatDetection(upgrades, solarSystemId, _systems.Get(solarSystemId)!.Security, sovereignty.PiratesOf(solarSystemId)))
            {
                await FillSlotAsync(site.Slot, SiteTemplate.Anomaly, "combat", site.Candidates);
            }
            var (deposits, byChance) = _upgradeSites.Deposits(upgrades);
            foreach (var site in deposits)
            {
                await FillSlotAsync(site.Slot, SiteTemplate.Anomaly, "ore", site.Candidates);
            }
            foreach (var site in byChance)
            {
                if (site.Roll(solarSystemId, _scheduler.Now) is not (true, var window) || active.Any(other => other.Slot == site.Slot)
                    || await _content.FindAsync(connection, transaction, SiteTemplate.Anomaly, window, cancellationToken) is not null)
                {
                    continue;
                }
                anchors ??= await _anchors.OfAsync(solarSystemId, cancellationToken);
                await StartSiteAsync(connection, transaction, site.Site, solarSystemId, site.Slot, window, window, anchors, codes, cancellationToken);
            }
        }
        var day = _scheduler.Now / (long)TimeSpan.FromDays(1).TotalMilliseconds;
        var taken = active.Select(site => site.Slot).ToHashSet();
        foreach (var (key, family) in SovUpgradeSites.OfDetectors(sovereignty.Detectors(), solarSystemId, day, sovereignty.ReachableFrom))
        {
            // the key holds the day: a signature that is cleared comes back with the next day, in another system
            var uniqueKey = $"detector:{key}:{day}";
            var candidates = _templates.Detected(family);
            if (candidates.Count == 0 || await _content.FindAsync(connection, transaction, SiteTemplate.Signature, uniqueKey, cancellationToken) is not null)
            {
                continue;
            }
            var slot = Enumerable.Range(SovUpgradeSites.DetectorSlots, SovUpgradeSites.ProspectingSlots - SovUpgradeSites.DetectorSlots).First(taken.Add);
            anchors ??= await _anchors.OfAsync(solarSystemId, cancellationToken);
            await StartSiteAsync(connection, transaction, candidates[(int)(SiteSeed.Hash(uniqueKey + ":template") % (uint)candidates.Count)], solarSystemId, slot, uniqueKey, uniqueKey,
                anchors, codes, cancellationToken);
        }

        async Task FillSlotAsync(int index, string kind, string family, IReadOnlyList<SiteTemplate> candidates, string? window = null)
        {
            if (candidates.Count == 0 || active.Any(site => site.Kind == kind && site.Slot == index))
            {
                return;
            }
            // two slots of one kind do not hold the same site while there is another
            var others = candidates.Where(candidate => !running.Contains(candidate.Id)).ToArray();
            candidates = others.Length > 0 ? others : candidates;
            var uniqueKey = window ?? $"system:{solarSystemId}:slot:{index}";
            var before = await _content.FindAsync(connection, transaction, kind, uniqueKey, cancellationToken) ?? 0;
            var seed = $"{kind}:{family}:{solarSystemId}:{index}:{before}";
            var template = candidates[(int)(SiteSeed.Hash(seed + ":template") % (uint)candidates.Count)];
            running.Add(template.Id);
            anchors ??= await _anchors.OfAsync(solarSystemId, cancellationToken);
            await StartSiteAsync(connection, transaction, template, solarSystemId, index, uniqueKey, seed, anchors, codes, cancellationToken);
        }
    }

    /// <summary>
    /// The sites of a J-space system: the plan of <see cref="WormholeSites"/> for its class and id, one site per planned signature, its index as the slot. A site
    /// names the site of each signature, and no rule for its respawn is published (DEVIATIONS).
    /// </summary>
    private async Task FillWormholeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, int solarSystemId, int wormholeClass, CancellationToken cancellationToken)
    {
        var plan = WormholeSites.Plan(wormholeClass, wormholeClass >= WormholeSites.DrifterFirstClass, (ulong)solarSystemId);
        var active = await ActiveAsync(solarSystemId, cancellationToken);
        var codes = active.Select(site => site.Code).ToHashSet(StringComparer.Ordinal);
        IReadOnlyList<SiteAnchor>? anchors = null;
        for (var index = 0; index < plan.Count; index++)
        {
            var planned = plan[index];

            var kind = planned.Category is "combat" or "ore" ? SiteTemplate.Anomaly : SiteTemplate.Signature;
            if (_templates.ById($"wormhole-{planned.DungeonKey}") is not { } template)
            {
                _log?.Invoke($"wormhole system {solarSystemId}: {planned.SiteName} ({planned.DungeonKey}) has no site template and is not placed");
                continue;
            }
            if (active.Any(site => site.Kind == kind && site.Slot == index))
            {
                continue;
            }
            var uniqueKey = $"system:{solarSystemId}:wormhole:{index}";
            var before = await _content.FindAsync(connection, transaction, kind, uniqueKey, cancellationToken) ?? 0;
            var seed = $"wormhole:{solarSystemId}:{index}:{before}";
            anchors ??= await _anchors.OfAsync(solarSystemId, cancellationToken);
            await StartSiteAsync(connection, transaction, template, solarSystemId, index, uniqueKey, seed, anchors, codes, cancellationToken);
        }
        if (PlaceResources is null || !SiteTemplates.HasShatteredIce(solarSystemId) || _templates.ById(SiteTemplates.ShatteredIceId) is not { } ice ||
            active.Any(site => site.TemplateId == ice.Id))
            return;

        // A field is an extra anomaly, independent of the seeded signature plan. Depletion survives restarts.
        var key = $"system:{solarSystemId}:shattered-ice";
        var previous = await _content.FindAsync(connection, transaction, ice.Kind, key, cancellationToken);
        if (previous is { } id && await _content.GetInTransactionAsync(connection, transaction, id, cancellationToken)
            is { State: "completed", FinishedMs: { } depleted } && depleted + IceRespawnMs > _scheduler.Now)
            return;
        anchors ??= await _anchors.OfAsync(solarSystemId, cancellationToken);
        await StartSiteAsync(connection, transaction, ice, solarSystemId, WormholeSites.MaxSignatures,
            key, $"{key}:{previous ?? 0}", anchors, codes, cancellationToken);
    }

    /// <summary>Places the resources of a gas or ore site when it starts: its system, the site's instance id, its template and its origin (SpaceContainers).</summary>
    public Func<NpgsqlConnection, NpgsqlTransaction, int, long, SiteTemplate, double[], Task>? PlaceResources { get; set; }

    /// <summary>Takes the resources of a site out of the world when the site ends: its system, the site's instance id (SpaceContainers, in the end's transaction).</summary>
    public Func<NpgsqlConnection, NpgsqlTransaction, int, long, Task>? RemoveResources { get; set; }

    /// <summary>The wormhole class of a J-space system, or null when it is not one (or the director has no J-space).</summary>
    public int? WormholeClassOf(int solarSystemId) => _wormholeClassOf?.Invoke(solarSystemId);

    /// <summary>Starts one site of a template in its slot: placed beside a celestial by the seed, its code unique in the system, its containers in the same transaction.</summary>
    private async Task<long> StartSiteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, SiteTemplate template,
        int solarSystemId, int index, string uniqueKey, string seed, IReadOnlyList<SiteAnchor> anchors, HashSet<string> codes, CancellationToken cancellationToken,
        string? name = null, long? expiresMs = null, string? modId = null, Eve.Dungeons.DungeonDesign? design = null)
    {
        var (anchor, position) = SitePlacement.Place(anchors, seed);
        var code = SiteSeed.Code(seed);
        for (var attempt = 1; !codes.Add(code); attempt++)
        {
            code = SiteSeed.Code($"{seed}:{attempt}");
        }
        var data = Data(template, solarSystemId, index, code, position, anchor);
        if (name is not null)
            data["name"] = name;
        var duration = expiresMs - Now;
        if (modId is not null) data["modId"] = modId;
        var started = design is null
            ? await _content.StartAsync(connection, transaction, template.DefinitionId, solarSystemId, data, uniqueKey, duration, cancellationToken)
            : await _content.StartSnapshotAsync(connection, transaction, Definition(template), solarSystemId, data, uniqueKey, duration, cancellationToken);
        if (started.Created && modId is not null)
            await _scheduler.ScheduleAsync(connection, transaction, new JobSpec(EntryJob, Now)
            {
                Key = started.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), Payload = started.Id,
            }, cancellationToken);
        if (started.Created && expiresMs is not null)
            await _content.UpdateDataAndDeadlineAsync(connection, transaction, started.Id, data, expiresMs, cancellationToken);
        if (started.Created && template.Pool == "ghost")
            await ScheduleGhostAsync(connection, transaction, started.Id, cancellationToken);
        if (started.Created && design is not null && Rooms is SiteRooms authored)
        {
            var start = await authored.Director.StartForSystemAsync(solarSystemId, position, template.DungeonId,
                $"site:{started.Id}", TimeSpan.FromMilliseconds(duration!.Value), connection, transaction, cancellationToken,
                siteId: started.Id, design: design, modId: modId);
            if (!start.Started) throw new InvalidDataException(start.Refusal);
        }
        else if (started.Created && template.Gated && Rooms is { } rooms)
        {
            await rooms.StartAsync(connection, transaction, template.DungeonId, solarSystemId, position, started.Id,
                duration is { } ms ? TimeSpan.FromMilliseconds(ms) : Lifetime, cancellationToken);
        }
        if (started.Created && Containers is { } containerStore && ContainerType is { } typeOf)
        {
            await PlaceContainersAsync(connection, transaction, containerStore, typeOf, template, started.Id, solarSystemId,
                position, seed, expiresMs ?? _scheduler.Now + (long)Lifetime.TotalMilliseconds);
        }
        if (started.Created)
        {
            _log?.Invoke($"site {code}: {template.Name} ({template.Kind}, {template.Family}) in system {solarSystemId}, beside {anchor.Id}");
            if (template.HasResources && PlaceResources is { } place)
            {
                await place(connection, transaction, solarSystemId, started.Id, template, position);
            }
        }
        return started.Id;
    }

    /// <summary>
    /// The containers of a new site, in its fill transaction: each one beside the site, its type drawn by seed from the names its template gives (a respawn
    /// in the same place draws the same). Each container is an inventory item of its own, and its id is the container's. A name the static data does not
    /// have is not placed.
    /// </summary>
    private async Task PlaceContainersAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, SiteContainerStore store, Func<string, bool, (int TypeId, int GroupId)?> typeOf,
        SiteTemplate template, long siteId, int solarSystemId, double[] position, string seed, long expires)
    {
        if (NewContainerAsync is not { } newContainer)
        {
            _log?.Invoke($"site {siteId}: no container item maker is set, so its containers are not placed");
            return;
        }
        var records = new List<SiteContainerRecord>();
        var index = 0;
        var roomAnchors = template.Gated ? Rooms?.AnchorsOf(template.DungeonId, position) : null;
        foreach (var container in template.Containers)
        {
            // Some templates do not identify the container types. Do not invent objects for those rows.
            if (container.Types.Count == 0)
            {
                _log?.Invoke($"site {siteId}: the {container.Role} container of {template.Name} names no type and is not placed");
                index += container.Count;
                continue;
            }
            for (var copy = 0; copy < container.Count; copy++, index++)
            {
                var name = container.Types[(int)(SiteSeed.Hash($"{seed}:container:{index}") % (uint)container.Types.Count)];
                if (typeOf(name, container.Analyzer == "relic") is not { } type)
                {
                    _log?.Invoke($"site {siteId}: the container {name} has no type in the static data and is not placed");
                    continue;
                }
                var containerId = await newContainer(connection, transaction, type.TypeId, solarSystemId);
                var from = container.Room is { } room && roomAnchors is not null && roomAnchors.TryGetValue(room, out var anchor) ? anchor : position;
                double[] offset = container.Offset ?? [ContainerSpacingMeters * (index + 1), 0, 0];
                records.Add(new SiteContainerRecord(
                    containerId, siteId, solarSystemId, container.Role, container.Analyzer == "relic", type.TypeId, type.GroupId,
                    [from[0] + offset[0], from[1] + offset[1], from[2] + offset[2]], ContainerRadiusMeters, template.Difficulty, 0, "secure", expires) { Template = template.Id });
            }
        }
        await store.InsertAsync(connection, transaction, records);
    }

    /// <summary>The distance a container lies from the site's centre per container, and the radius a container is given (metres).</summary>
    public const double ContainerSpacingMeters = 150, ContainerRadiusMeters = 50;

    /// <summary>The facts of a site that go with its instance. The names are the client's own (<c>CosmicAnomalyInfo</c>), which the anomaly reader of the host sends as they are.</summary>
    private static JsonObject Data(SiteTemplate template, int solarSystemId, int slot, string code, double[] position, SiteAnchor anchor) => new()
    {
        ["siteID"] = SiteIdOf(solarSystemId, slot),
        ["solarSystemID"] = solarSystemId,
        ["template"] = template.Id,
        ["family"] = template.Family,
        ["slot"] = slot,
        ["targetID"] = code,
        ["position"] = new JsonArray(position[0], position[1], position[2]),
        ["anchorID"] = anchor.Id,
        ["difficulty"] = template.Difficulty,
        ["dungeonID"] = template.DungeonId,
        ["archetypeID"] = template.ArchetypeId,
        ["dungeonNameID"] = template.DungeonNameId,
        ["factionID"] = template.FactionId,
        ["scanStrengthAttribute"] = template.StrengthAttribute,
        ["allowedTypes"] = new JsonArray(),
        ["entryObjectTypeID"] = template.IsAnomaly ? AnomalyTypeId : SignatureTypeId,
    };

    /// <summary>The type of a cosmic anomaly's beacon (SDE 28356, group 885) and of a cosmic signature's (SDE 19728, group 502).</summary>
    public const int AnomalyTypeId = 28356, SignatureTypeId = 19728, AnomalyGroupId = 885, SignatureGroupId = 502;

    /// <summary>The id the client keys a site of a system by (the overlay): the system and the slot, so a respawn in a slot is the same key with another instance.</summary>
    public static long SiteIdOf(int solarSystemId, int slot) => 5_300_000_000_000L + (long)solarSystemId * SiteSlotsPerSystem + slot;
}
