using System.Collections.Concurrent;
using Eve.Crimewatch;
using Eve.Events;
using Eve.Inventory;
using Eve.Scheduler;
using Eve.Dogma;
using Eve.Fitting;
using Eve.Macho;
using Eve.Marshal;
using Eve.Npc;
using Eve.Services.Ships;
using Eve.Ships;
using Eve.Space;
using Eve.Universe;
using ModuleAttributes = Eve.Services.Space.Effects.ModuleAttributes;
using Npgsql;

namespace Eve.Services.Space;

public sealed partial class SpaceSessions
{
    private const long ConcordPunishmentRetryMs = 1_000;

    /// <summary>The item id of the first hull of <c>/deathtest</c>: the reference numbers its transient ships from about here (the ids of the items in the database are far below).</summary>
    private const long HullIdBase = 4_200_000_000_000_000;

    /// <summary>How far from the pilot the hulls of <c>/deathtest</c> come, how soon they blow up, how many there are when the pilot does not say (the reference's).</summary>
    public const double DeathTestRadiusMeters = 20_000;
    public const double DeathTestDelaySeconds = 2.0;

    private long _hulls;

    /// <summary>
    /// <c>buildRandomDirection</c> of the reference's <c>shipDestruction.js</c> (a direction near the base direction, turned by a random angle and lifted a little),
    /// with the base direction along x: the simulation, not the host, knows which way the pilot's ship faces, and where the hulls come is random anyway.
    /// </summary>
    private static double[] RandomDirection()
    {
        var angle = Random.Shared.NextDouble() * Math.PI * 2;
        var vertical = (Random.Shared.NextDouble() - 0.5) * 0.3;
        double[] direction = [1 + Math.Cos(angle), vertical, Math.Sin(angle)];
        var length = Math.Sqrt(direction.Sum(x => x * x));
        return length > 0 && double.IsFinite(length) ? [.. direction.Select(x => x / length)] : [1, 0, 0];
    }

    /// <summary><c>buildShipDeathPositions</c>: places 3 km to <paramref name="radius"/> from the anchor, no two within 1.5 km (48 tries each).</summary>
    private static List<double[]> HullPlaces(int count, double radius)
    {
        var places = new List<double[]>();
        var reach = Math.Max(3_000, radius);
        for (var index = 0; index < count; index++)
        {
            double[]? accepted = null;
            for (var attempt = 0; attempt < 48 && accepted is null; attempt++)
            {
                var direction = RandomDirection();
                var offset = 3_000 + Random.Shared.NextDouble() * Math.Max(0, reach - 3_000);
                double[] candidate = [direction[0] * offset, direction[1] * offset, direction[2] * offset];
                var collides = places.Any(other => Math.Sqrt(Enumerable.Range(0, 3).Sum(i => Math.Pow(other[i] - candidate[i], 2))) < 1_500);
                if (!collides)
                {
                    accepted = candidate;
                }
            }
            if (accepted is null)
            {
                break;
            }
            places.Add(accepted);
        }
        return places;
    }

    public async Task<HullField?> DeathTestAsync(ClientSession session, int? shipTypeId, int count, CancellationToken cancellationToken)
    {
        if (!_pilots.TryGetValue((ulong)session.SessionId, out var pilot))
        {
            return null;
        }
        var snapshot = await _ships.LoadAsync(pilot.CharacterId, cancellationToken);
        var typeId = shipTypeId ?? snapshot?.Ship.TypeId ?? 0;
        // the wreck is the caller's to loot, as the reference has it
        var credit = snapshot is { } flown
            ? new SimCredit(flown.Character.Id, flown.Character.CorporationId, flown.Character.AllianceId ?? 0, flown.Character.FactionId ?? 0)
            : new SimCredit(pilot.CharacterId, 0, 0, 0);
        await _statics.EnsureTypesAsync([typeId], cancellationToken);
        if (_statics.Type(typeId) is not { } type)
        {
            return null;
        }
        var spawned = new List<long>();
        foreach (var place in HullPlaces(count, DeathTestRadiusMeters))
        {
            var shipId = HullIdBase + Interlocked.Increment(ref _hulls);
              var spawn = new SimSpawn(
                  NextSpawnRequest(), SimSceneKey.SolarSystem(pilot.SolarSystemId), SimShips.OfType(shipId, type), pilot.ShipId, place, [0, 0, 0], RandomDirection(), "",
                SimNpcIdentity.Default with { Hull = true });
            if (await SpawnAsync(spawn, "deathtest", cancellationToken) is not null)
            {
                spawned.Add(shipId);
            }
        }
        if (spawned.Count == 0)
        {
            return null;
        }
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(DeathTestDelaySeconds));
            foreach (var shipId in spawned)
            {
                _sim.Destroy(shipId, credit);
            }
        }, CancellationToken.None);
        return new HullField(type.Name, spawned.Count, DeathTestRadiusMeters, DeathTestDelaySeconds);
    }

    private static ulong NextSpawnRequest() => SimClient.NextRequestId();

    /// <summary>Asks the simulation to make a ship that nobody flies; false when it refused (the reason is logged), a message for the client when it cannot be reached.</summary>
    private async Task<ulong?> SpawnAsync(
        SimSpawn spawn, string what, CancellationToken cancellationToken,
        Action? sceneUnavailable = null, NpcShip? npc = null, bool trackHull = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var shipId = spawn.Ship.ShipId;
        var systemId = spawn.Scene.LocationId;
        var tracked = npc is not null || trackHull;
        // A removal can reach the reader before the SpawnReply continuation. Reserve the record first.
        if (npc is not null)
            _npcShips[shipId] = npc;
        if (tracked)
            _spawned[shipId] = new SpawnedNpc(systemId, spawn.Ship.TypeId);
        try
        {
            var reply = await _sim.SpawnAsync(spawn, cancellationToken);
            if (reply.Session is not null)
            {
                return reply.Session;
            }
            ForgetSpawnedShip(systemId, shipId);
            if (reply.Error?.StartsWith("NO_SCENE", StringComparison.Ordinal) == true)
            {
                sceneUnavailable?.Invoke();
            }
            else
            {
                _log?.Invoke($"{what}: the ship was refused: {reply.Error}");
            }
            return null;
        }
        catch (SimUnavailableException error)
        {
            if (tracked)
                RollBackUnconfirmedSpawn(systemId, shipId);
            _log?.Invoke($"{what}: {error.Message}");
            // a link that is down is a scene that is not there (yet): a caller that waits for the scene waits for the link too
            sceneUnavailable?.Invoke();
            throw;
        }
        catch (OperationCanceledException) when (tracked)
        {
            RollBackUnconfirmedSpawn(systemId, shipId);
            throw;
        }
    }

    private void RollBackUnconfirmedSpawn(int systemId, long shipId)
    {
        if (!_sim.IsConnected)
            ForgetSpawnedShip(systemId, shipId);
        else
            // The same link handles removal after any already queued spawn, even when its reply was lost.
            Background(() => RemoveAsync([shipId], CancellationToken.None));
    }

    // ── NPCs ─────────────────────────────────────────────────────────────────

    // Transient IDs for sessions without a persistent NPC store.
    private const long NpcIdBase = 4_100_000_000_000_000;

    /// <summary>The tree an NPC of <c>/npc</c> runs (the simulation's <c>BELT_RAT</c>, deviation 46): it waits until a ship comes within its range and then fights it.</summary>
    public const string NpcBehavior = "belt rat";

    /// <summary>The standings at which an NPC treats others as enemies or as friends (the reference gives every NPC these limits).</summary>
    private const long NpcHostileThreshold = -11;
    private const long NpcFriendlyThreshold = 11;

    /// <summary>How many ships an NPC can hold locked at least (the reference's <c>MIN_NATIVE_NPC_LOCK_SLOTS</c>).</summary>
    private const int NpcMinimumLockSlots = 1;

    private long _npcs;

    /// <summary>The NPCs that can be spawned (null when there are none).</summary>
    public NpcSelector? Npcs { get; init; }

    /// <summary>The rats of the asteroid belts a pilot arrives at (null: no belt has any).</summary>
    public BeltRats? BeltRats { get; init; }

    /// <summary>
    /// What <c>spreadMeters</c> of a batch of belt rats is in the reference (the chance either way of how far from the belt each comes): not the default one, which grows with the size of the batch.
    /// </summary>
    private const double BeltRatSpreadMeters = 8_000;

    private readonly SemaphoreSlim _beltGate = new(1, 1);
    private Task? _beltHulls;
    private long _beltGroups;

    /// <summary>What an NPC leaves when it is destroyed: the host makes its wreck with what its loot table gave (null: the scene makes an empty wreck).</summary>
    public NpcWrecks? NpcWrecks { get; init; }

    /// <summary>What the host knows of an NPC it made: what it was worth, what it was and where (the simulation tells it only that the ship is gone).</summary>
    private sealed record NpcShip(
        NpcProfile? Profile,
        int TypeId,
        int SolarSystemId,
        long BeltId = 0,
        long Group = 0,
        long SiteId = 0,
        AbyssalNpcRuntime? Abyssal = null,
        string? Objective = null,
        int Shots = 0,
        string? TrafficRole = null,
        bool Fleeing = false,
        double? ScannedCharge = null,
        long GuardTarget = 0,
        SimSpawn? WeatherBaseline = null,
        int WeatherId = 0)
    {
        public long GuestSiteId { get; init; }
    }

    private readonly ConcurrentDictionary<long, NpcShip> _npcShips = new();

    // ── bounties ─────────────────────────────────────────────────────────────

    private PgBountyStore? _bounties;
    private int _paying;
    public event Action<BountyPaid>? BountyPaidOut;
    public PgDynamicBountyStore? DynamicBounties { get; set; }
    public Func<NpgsqlConnection, NpgsqlTransaction, int, decimal, long, CancellationToken, Task>? RecordDynamicBountyPaidInTransactionAsync { get; set; }

    /// <summary>
    /// Keeps the bounties NPCs are worth: a kill whose last blow was a pilot's goes to <paramref name="store"/>. What has come due is paid by <see cref="PayBountiesAsync"/>, which the    /// host runs as a recurring job of the durable scheduler (<c>space.bounty.pay</c>); a test calls it.
    /// </summary>
    public void UseBounties(PgBountyStore store) => _bounties = store;

    /// <summary>The Encounter Surveillance Systems: a bounty earned where one is online pays its Main Bank share into it.</summary>
    public PgEssStore? Ess { get; set; }

    /// <summary>The sessions of the pilots in a solar system, for what the system is told (the ESS's changes, its thefts).</summary>
    public IReadOnlyList<ClientSession> PilotSessionsIn(int solarSystemId) =>
        [.. _pilots.Values.Where(pilot => pilot.SolarSystemId == solarSystemId).Select(pilot => pilot.Session)];

    /// <summary>Whether the character flies in the solar system now.</summary>
    public bool IsPilotIn(long characterId, int solarSystemId) =>
        _pilots.Values.Any(pilot => pilot.CharacterId == characterId && pilot.SolarSystemId == solarSystemId);

    /// <summary>
    /// The pilot of a character in a solar system as the simulation sees it, for an ESS link: its ship, whether the ship is one that may link (the SDE's type
    /// list 231), and where the ship is from the ESS ball. Null when the character is not in the system, or the simulation does not say where its ship is.
    /// </summary>
    public async Task<EssHolder?> EssHolderAsync(int solarSystemId, long characterId, long essId, CancellationToken cancellationToken)
    {
        if (_pilots.Values.FirstOrDefault(pilot => pilot.CharacterId == characterId && pilot.SolarSystemId == solarSystemId) is not { } pilot)
        {
            return null;
        }
        var session = pilot.Session;
        var shipId = ShipIdOf(session);
        var typeId = ShipTypeIdOf(session);
        if (shipId is not > 0 || typeId is not > 0)
        {
            return null;
        }

        CommandReply measured;
        try
        {
            measured = await _sim.CommandAsync(
                (ulong)session.SessionId,
                SimCommands.Measure,
                [essId, shipId.Value],
                cancellationToken);
        }
        catch (SimUnavailableException error)
        {
            _log?.Invoke($"ESS range query of session {session.SessionId}: {error.Message}");
            throw;
        }
        if (!measured.Accepted || measured.Distance is not { } distance)
        {
            _log?.Invoke($"ESS range query refused for session {session.SessionId}: {measured.Reason ?? "no distance was returned"}.");
            return null;
        }

        var linkable = await _statics.TypeListNamesAsync(EssRules.LinkableShipsTypeList, typeId.Value, cancellationToken);
        return new EssHolder(true, linkable, distance, shipId.Value);
    }

    /// <summary>Pays the bounties that are due (one payout at a time); each is raised as <see cref="BountyPaidOut"/>.</summary>
    public async Task<IReadOnlyList<BountyPaid>> PayBountiesAsync(CancellationToken cancellationToken = default)
    {
        if (_bounties is not { } store || Interlocked.Exchange(ref _paying, 1) == 1)
        {
            return [];
        }
        try
        {
            var paid = await store.PayDueAsync(_nowUnixMs(), cancellationToken);
            foreach (var payment in paid)
            {
                _log?.Invoke($"bounty paid: {payment.Amount} ISK for {payment.Kills} kill(s) to character {payment.CharacterId}");
                BountyPaidOut?.Invoke(payment);
                Announce("bounty.paid", new { characterId = payment.CharacterId, amount = payment.Amount, kills = payment.Kills }, $"char:{payment.CharacterId}");
            }
            return paid;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _log?.Invoke($"the bounties could not be paid: {error.Message}");
            return [];
        }
        finally
        {
            Volatile.Write(ref _paying, 0);
        }
    }

    /// <summary>
    /// Records a Host-owned NPC death and captures the eligible recipients before handing it to durable settlement.
    /// </summary>
    private async Task FinishNpcDeathAsync(NpcShip npc, SimDestroyed destroyed, Pilot? killer)
    {
        var attackers = TakeKillmailAttackers(destroyed.ShipId, destroyed.KillerShipId, out var damageTaken, out _);
        if (npc.Objective is not null && Events is { } events)
        {
            var report = new ShipKillmailEvent(null, destroyed.CorporationId, 0, 0, destroyed.ShipId, npc.TypeId, npc.SolarSystemId,
                DestructionTime(destroyed), damageTaken, destroyed.KillerShipId, attackers, []);
            await CaptureNpcDeathAsync(events, ShipKillmailEvent.Topic, $"ship:{destroyed.ShipId}", _ => Task.FromResult(report));
            return;
        }
        if (npc.Abyssal is { } abyssal)
        {
            if (AbyssalNpcDestroyedAsync is { } record)
            {
                var notice = new AbyssalNpcDestroyedNotice(
                    abyssal.InstanceId,
                    abyssal.ContentId,
                    npc.SolarSystemId,
                    abyssal.RoomIndex,
                    destroyed.ShipId,
                    npc.TypeId,
                    destroyed.KillerShipId);
                var delayMs = 100;
                var stop = _npcDeathRetries?.Token ?? new CancellationToken(canceled: true);
                while (true)
                {
                    try
                    {
                        await record(notice, stop).ConfigureAwait(false);
                        break;
                    }
                    catch (Exception error) when (!stop.IsCancellationRequested && error is NpgsqlException { IsTransient: true } or TimeoutException)
                    {
                        _log?.Invoke($"Retrying Abyssal NPC death {notice.EntityId} after a database failure: {error.Message}");
                        await Task.Delay(delayMs, stop).ConfigureAwait(false);
                        delayMs = Math.Min(5_000, delayMs * 2);
                    }
                }
            }
            else
            {
                throw new InvalidOperationException("Abyssal NPC death requires the Host domain callback.");
            }
            return;
        }
        var profile = npc.Profile ?? throw new InvalidOperationException("A non-Abyssal NPC has no catalog profile.");
        var kill = new NpcKill(killer?.CharacterId ?? 0, npc.TypeId, profile, npc.SolarSystemId, destroyed.ShipId);
        var now = DestructionTime(destroyed);
        var death = new NpcDeath(kill, npc.SiteId, destroyed, now, attackers, damageTaken)
        {
            OnGrid = NpcDeathSettlingAsync is null ? null : GridPilots(destroyed.OnGridCharacterIds, npc.SolarSystemId),
            GuestSiteId = npc.GuestSiteId,
        };
        async Task<NpcDeath> CaptureSharersAsync(CancellationToken token) =>
            profile.Bounty > 0 && profile.BountyPayoutMultiplier > 0
                ? death with { BountySharers = await NpcBountySharersAsync(kill.FinalBlowCharacterId, destroyed, token) }
                : death;
        if (Events is { } bus)
            await CaptureNpcDeathAsync(bus, NpcDeathTopic, $"ship:{kill.ShipId}", CaptureSharersAsync);
        else
            await SettleNpcDeathAsync(await CaptureSharersAsync(CancellationToken.None), killer?.Session, null, CancellationToken.None);
    }

    private Pilot? FinalBlowPilot(long shipId) =>
        shipId > 0 ? _pilots.FirstOrDefault(pair => pair.Value.ShipId == shipId).Value : null;

    public const string NpcDeathTopic = "space.npc.destroyed";
    public const string NpcDeathSubscriber = "space.npc.settle-death";
    private const string PochvenWreckDeathTopic = "space.npc.pochven-wreck-death";
    private const int LiminalDamavikTypeId = 52182;
    private const int TriglavianSurveyDatabaseTypeId = 48121;
    private sealed record NpcDeath(NpcKill Kill, long SiteId, SimDestroyed Destroyed, long OccurredAtMs,
        IReadOnlyList<ShipKillmailAttacker> Attackers, double DamageTaken, long[]? BountySharers = null)
    {
        public IReadOnlyList<NpcGridPilot>? OnGrid { get; init; }
        public long GuestSiteId { get; init; }
    }
    private sealed record PochvenWreckDeath(SimDestroyed Destroyed, long KillerCharacterId,
        IReadOnlyList<ShipKillmailAttacker> Attackers, double DamageTaken);

    /// <summary>
    /// A death of a profiled NPC while it is settled, before it is announced as <c>npc.killed</c>: a feature that pays for a part in it writes what it needs in the same transaction.
    /// </summary>
    public Func<EventContext, SettledNpcDeath, CancellationToken, Task>? NpcDeathSettlingAsync { get; set; }

    /// <summary>The last remote assistance a pilot started for another one: whom, where and when. It counts as long as the damage of the killmails does.</summary>
    private readonly ConcurrentDictionary<long, (long Aided, int SolarSystemId, long AtMs)> _lastAid = new();

    private IReadOnlyList<NpcGridPilot> GridPilots(IReadOnlyList<long>? characterIds, int solarSystemId)
    {
        var now = _nowUnixMs();
        var fileTime = FileTimeNow();
        var onGrid = (characterIds ?? []).ToHashSet();
        return onGrid.Count == 0 ? [] : _pilots.Values.Where(pilot => onGrid.Contains(pilot.CharacterId)).DistinctBy(pilot => pilot.CharacterId)
            .Select(pilot => new NpcGridPilot(pilot.CharacterId,
                pilot.TypeId == CharacterShips.CapsuleTypeId || _statics.Type(pilot.TypeId)?.GroupId == CapsuleGroup,
                IsCloaked(pilot, fileTime),
                _lastAid.TryGetValue(pilot.CharacterId, out var aid) && aid.SolarSystemId == solarSystemId && now - aid.AtMs <= KillmailDamageLedgerTtlMs ? aid.Aided : 0))
            .ToList();
    }

    private long DestructionTime(SimDestroyed destroyed) =>
        destroyed.OccurredAtFiletime > 0
            ? DateTimeOffset.FromFileTime(destroyed.OccurredAtFiletime).ToUnixTimeMilliseconds()
            : _nowUnixMs();

    private async Task<long[]?> NpcBountySharersAsync(long killerId, SimDestroyed destroyed, CancellationToken token)
    {
        if (killerId <= 0 || destroyed.OnGridCharacterIds is not { Count: > 0 } onGrid ||
            (onGrid.Count == 1 && onGrid[0] == killerId) || ReadBountySharersAsync is not { } read)
            return null;

        var fleet = await read(killerId, token);
        var present = onGrid.ToHashSet();
        var others = fleet.Where(id => id > 0 && id != killerId && present.Contains(id)).Distinct().Order().ToArray();
        return others.Length == 0 ? null : [killerId, .. others];
    }

    private CancellationTokenSource? _npcDeathRetries = new();

    private async Task CaptureNpcDeathAsync<T>(EventBus bus, string topic, string key, Func<CancellationToken, Task<T>> read) where T : class
    {
        var delayMs = 100;
        var stop = _npcDeathRetries?.Token ?? new CancellationToken(canceled: true);
        T? death = null;
        while (true)
        {
            try
            {
                death ??= await read(stop);
                await bus.PublishOnceAsync(topic, death, key, stop);
                return;
            }
            catch (Exception error) when (!stop.IsCancellationRequested && error is NpgsqlException { IsTransient: true } or TimeoutException)
            {
                _log?.Invoke($"Retrying NPC death {key} after a database failure: {error.Message}");
                await Task.Delay(delayMs, stop);
                delayMs = Math.Min(5_000, delayMs * 2);
            }
        }
    }

    private Task CompleteNpcDeathAsync(EventContext context, CancellationToken token)
    {
        var death = context.Event.Payload<NpcDeath>() ?? throw new InvalidOperationException("Missing NPC death.");
        var session = _pilots.Values.FirstOrDefault(pilot => pilot.CharacterId == death.Kill.FinalBlowCharacterId)?.Session;
        return SettleNpcDeathAsync(death, session, context, token);
    }

    private async Task SettleNpcDeathAsync(NpcDeath death, ClientSession? session, EventContext? context, CancellationToken token)
    {
        var kill = death.Kill;
        var profile = kill.Profile;
        var items = await LeaveNpcWreckAsync(kill.FinalBlowCharacterId, profile.CorporationId, profile.FactionId,
            kill.SolarSystemId, profile.LootTableId, death.Destroyed, context, token, profile);
        void NotifyKill()
        {
            lock (_npcDestroyedGate)
                Raise(NpcDestroyed, kill, nameof(NpcDestroyed));
        }
        decimal? bounty;
        try
        {
            bounty = await PayBountyAsync(kill.SolarSystemId, kill.NpcTypeId, kill.ShipId, kill.FinalBlowCharacterId, session,
                profile.Bounty, profile.BountyPayoutMultiplier, death.OccurredAtMs, context, token, death.BountySharers);
        }
        finally
        {
            if (context is null)
                NotifyKill();
        }
        if (context is null)
            return;
        await context.PublishOnceAsync(ShipKillmailEvent.Topic,
            new ShipKillmailEvent(null, profile.CorporationId, profile.AllianceId, profile.FactionId, kill.ShipId, kill.NpcTypeId,
                kill.SolarSystemId, death.OccurredAtMs, death.DamageTaken, death.Destroyed.KillerShipId, death.Attackers, items, bounty),
            $"ship:{kill.ShipId}", token);
        if (NpcDeathSettlingAsync is { } settling)
            await settling(context, new SettledNpcDeath(kill.ShipId, kill.SolarSystemId, death.OccurredAtMs, death.Destroyed.KillerShipId > 0, death.Attackers,
                death.OnGrid ?? []), token);
        await context.PublishAsync("npc.killed", new { characterId = kill.FinalBlowCharacterId, typeId = kill.NpcTypeId,
            profile = profile.Id, solarSystemId = kill.SolarSystemId, shipId = kill.ShipId, site = death.SiteId == 0 ? (long?)null : death.SiteId,
            guestSite = death.GuestSiteId == 0 ? (long?)null : death.GuestSiteId, bounty = profile.Bounty },
            $"system:{kill.SolarSystemId}", token);
        context.AfterCommit(_ => { NotifyKill(); return Task.CompletedTask; });
    }

    private const string ResidentDeathTopic = "space.npc.resident-destroyed";
    private sealed record ResidentDeath(ShipKillmailEvent Report, long KillerId, decimal Bounty, long[]? Sharers, bool ReusableShipId);

    private async Task CompleteResidentDeathAsync(EventContext context, CancellationToken token)
    {
        var death = context.Event.Payload<ResidentDeath>() ?? throw new InvalidOperationException("Missing resident NPC death.");
        var report = death.Report;
        var bounty = await PayBountyAsync(report.SolarSystemId, report.ShipTypeId, report.ShipId, death.KillerId, null,
            death.Bounty, 1m, report.OccurredAtMs, context, token, death.Sharers, death.ReusableShipId);
        await context.PublishOnceAsync(ShipKillmailEvent.Topic, report with { BountyClaimed = bounty }, context.Event.Key!, token);
    }

    /// <summary>Completes a simulation-owned NPC death with the same public kill report as a profiled NPC.</summary>
    private async Task FinishSimNpcDeathAsync(SimDestroyed destroyed, Pilot? killer)
    {
        var attackers = TakeKillmailAttackers(
            destroyed.ShipId, destroyed.KillerShipId, out var damageTaken, out var solarSystemId);
        solarSystemId = destroyed.SolarSystemId > 0 ? destroyed.SolarSystemId : solarSystemId > 0 ? solarSystemId : killer?.SolarSystemId ?? 0;
        if (destroyed is { ShipTypeId: LiminalDamavikTypeId, SolarSystemId: > 0, WreckId: 0, WreckKind: not null, OccurredAtFiletime: > 0 } &&
            RegionOfSystem(solarSystemId) == Pochven.PochvenRules.RegionId && Events is { } bus)
        {
            var death = new PochvenWreckDeath(destroyed, killer?.CharacterId ?? 0, attackers, damageTaken);
            await CaptureNpcDeathAsync(bus, PochvenWreckDeathTopic, PochvenWreckKey(destroyed), _ => Task.FromResult(death));
            return;
        }
        if (destroyed.ShipTypeId <= 0 || solarSystemId <= 0)
            return;
        await _statics.EnsureTypesAsync([destroyed.ShipTypeId], CancellationToken.None);
        var type = _statics.Type(destroyed.ShipTypeId);
        if (_statics.CategoryId("Drone") is { } drone && type?.CategoryId == drone)
            return;

        var report = new ShipKillmailEvent(null, destroyed.CorporationId, 0, 0, destroyed.ShipId, destroyed.ShipTypeId,
            solarSystemId, DestructionTime(destroyed), damageTaken, destroyed.KillerShipId, attackers, []);
        var reusable = destroyed is { SimulationOwned: true, OccurredAtFiletime: > 0 };
        var key = reusable
            ? FormattableString.Invariant($"resident:{solarSystemId}:{destroyed.ShipId}:{destroyed.OccurredAtFiletime}")
            : $"ship:{destroyed.ShipId}";
        var bounty = killer is not null && type is not null && _statics.AttributeId(EntityKillBountyAttributeName) is { } attribute &&
            type.Attributes.TryGetValue(attribute, out var value) && value > 0 &&
            !(RegionOfSystem(solarSystemId) is { } region && !Pochven.PochvenRules.PaysNpcBounty(region))
                ? (decimal)value : 0m;
        async Task<ResidentDeath> CaptureAsync(CancellationToken token) =>
            new(report, killer?.CharacterId ?? 0, bounty,
                bounty > 0 ? await NpcBountySharersAsync(killer!.CharacterId, destroyed, token) : null, reusable);
        if (Events is { } events)
        {
            await CaptureNpcDeathAsync(events, ResidentDeathTopic, key, CaptureAsync);
            return;
        }
        if (bounty > 0 && killer is not null)
            await PayBountyAsync(solarSystemId, destroyed.ShipTypeId, destroyed.ShipId, killer.CharacterId, killer.Session,
                bounty, 1m, report.OccurredAtMs, null, CancellationToken.None,
                await NpcBountySharersAsync(killer.CharacterId, destroyed, CancellationToken.None));
    }

    // The simulation's resident ship IDs are local to a scene and may be reused after it reloads.
    private static string PochvenWreckKey(SimDestroyed destroyed) =>
        FormattableString.Invariant($"pochven:{destroyed.SolarSystemId}:{destroyed.ShipId}:{destroyed.OccurredAtFiletime}");

    private async Task CompletePochvenWreckDeathAsync(EventContext context, CancellationToken token)
    {
        var death = context.Event.Payload<PochvenWreckDeath>() ?? throw new InvalidOperationException("Missing Pochven NPC death.");
        var destroyed = death.Destroyed;
        var items = await LeaveNpcWreckAsync(death.KillerCharacterId, destroyed.CorporationId, Pochven.PochvenRules.TriglavianFactionId,
            destroyed.SolarSystemId, null, destroyed, context, token);
        await context.PublishOnceAsync(ShipKillmailEvent.Topic,
            new ShipKillmailEvent(null, destroyed.CorporationId, 0, Pochven.PochvenRules.TriglavianFactionId, destroyed.ShipId,
                destroyed.ShipTypeId, destroyed.SolarSystemId, DestructionTime(destroyed), death.DamageTaken,
                destroyed.KillerShipId, death.Attackers, items, null), PochvenWreckKey(destroyed), token);
    }

    /// <summary>The name of the static data's attribute an NPC's kill is worth (<c>entityKillBounty</c>, ISK).</summary>
    private const string EntityKillBountyAttributeName = "entityKillBounty";

    public Func<long, int, decimal>? BountyMultiplier { get; set; }
    public Func<int, long, EventContext?, CancellationToken, Task<decimal>>? ReadIncursionBountyMultiplierAsync { get; set; }

    /// <summary>The first session number of the NPCs the simulation keeps (<c>NPC_SESSION_BASE</c> of the simulation).</summary>
    public const ulong SimNpcSessionBase = 1UL << 62;

    /// <summary>Records a kill's bounty and tells each recipient what will be paid (an ESS in the system takes its share first).</summary>
    private async Task<decimal?> PayBountyAsync(int solarSystemId, int typeId, long shipId, long killerId, ClientSession? session,
        decimal bounty, decimal authoredMultiplier, long now, EventContext? context, CancellationToken cancellationToken, long[]? sharers, bool reusableShipId = false)
    {
        if (_bounties is not { } store || killerId <= 0 || bounty <= 0 || authoredMultiplier == 0)
        {
            return null;
        }
        if (RegionOfSystem(solarSystemId) is { } regionId && !Pochven.PochvenRules.PaysNpcBounty(regionId))
        {
            return null;
        }
        var systemOutput = DynamicBounties is { } dbs
            ? await dbs.ReadAsync(solarSystemId, now).ConfigureAwait(false)
            : new DynamicBountyValue(1, false);
        var incursionMultiplier = ReadIncursionBountyMultiplierAsync is { } read
            ? await read(solarSystemId, now, context, cancellationToken)
            : 1m;
        var modMultiplier = BountyMultiplier?.Invoke(killerId, solarSystemId) ?? 1m;
        var systemMultiplier = (decimal)systemOutput.Output * incursionMultiplier * modMultiplier;
        if (NpcBounty.AmountOf(bounty, authoredMultiplier, systemMultiplier) is not { } amount)
            return null;
        // in a system with an ESS the Main Bank takes its share of the bounty; the share commits with the pilot's bucket or not at all
        var essOnline = Ess is not null && await Ess.IsOnlineAsync(solarSystemId);
        var (pilotShare, mainShare, reserveShare) = EssRules.SplitBounty(amount, essOnline);
        var essShare = mainShare + reserveShare;
        var baseAmount = NpcBounty.Money(Math.Max(0, NpcBounty.Money(bounty)));
        var multiplierChanged = authoredMultiplier != 1m || systemOutput.Output != 1 || incursionMultiplier != 1m || modMultiplier != 1m;
        async Task SettleAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token, bool includeEss)
        {
            if (includeEss && essShare > 0 && Ess is { } ess)
            {
                try
                {
                    await ess.CreditBountyShareAsync(connection, transaction, solarSystemId, mainShare, reserveShare, token);
                }
                catch (InvalidOperationException error)
                {
                    throw new EssCreditRaceException(error);
                }
            }
            if (RecordDynamicBountyPaidInTransactionAsync is { } record)
                await record(connection, transaction, solarSystemId, amount, now, token);
        }
        if (pilotShare <= 0)
        {
            Task SettleEssAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token) =>
                SettleAsync(connection, transaction, token, includeEss: true);
            if (context is null)
                await store.RecordWithoutPilotShareAsync(shipId, SettleEssAsync, cancellationToken);
            else
                await store.RecordWithoutPilotShareInTransactionAsync(context.Connection, context.Transaction, reusableShipId ? 0 : shipId, SettleEssAsync, cancellationToken);
            return null;
        }
        async Task RecordAsync(decimal share, bool includeEss)
        {
            Task Settle(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token) =>
                SettleAsync(connection, transaction, token, includeEss);
            BountyKill Credit(long characterId, decimal value) => new(characterId, solarSystemId, typeId, shipId, value,
                IsModified: value != baseAmount || multiplierChanged || (includeEss && essShare > 0))
                { ReusableShipId = reusableShipId };
            var (finalBlow, each) = NpcBounty.SplitPlayerShare(share, sharers?.Length ?? 1);
            if (each == 0 || sharers is null)
            {
                var kill = Credit(killerId, share);
                var added = context is null
                    ? await store.RecordAsync(kill, now, cancellationToken, Settle)
                    : await store.RecordInTransactionAsync(context.Connection, context.Transaction, kill, now, cancellationToken, Settle);
                if (!added.AlreadyRecorded)
                    Notify(killerId, added);
                return;
            }

            var credits = new BountyKill[sharers.Length];
            credits[0] = Credit(killerId, finalBlow);
            for (var i = 1; i < sharers.Length; i++)
                credits[i] = Credit(sharers[i], each);
            var recorded = context is null
                ? await store.RecordSharesAsync(credits, now, cancellationToken, Settle)
                : await store.RecordSharesInTransactionAsync(context.Connection, context.Transaction, credits, now, cancellationToken, Settle);
            if (recorded.Count != 0)
            {
                void NotifyFleet()
                {
                    var payouts = new Dictionary<long, BountyAdded>(recorded.Count);
                    for (var i = 0; i < recorded.Count; i++)
                        payouts.Add(credits[i].CharacterId, recorded[i]);
                    if (session?.CharacterId is { } characterId && payouts.Remove(characterId, out var finalBlow))
                        SendBountyNotice(session, finalBlow);
                    foreach (var (_, pilot) in _pilots)
                    {
                        if (pilot.Session.CharacterId == pilot.CharacterId && payouts.Remove(pilot.CharacterId, out var added))
                            SendBountyNotice(pilot.Session, added);
                        if (payouts.Count == 0) break;
                    }
                }
                AfterBountyCommit(NotifyFleet);
            }
        }
        if (essShare > 0 && context is not null)
            await context.Transaction.SaveAsync("before_bounty", cancellationToken);
        try
        {
            await RecordAsync(pilotShare, true);
            return pilotShare;
        }
        catch (EssCreditRaceException) when (essShare > 0)
        {
            // The ESS went away before the credit. Split the full bounty as in a system without an ESS.
            if (context is not null)
                await context.Transaction.RollbackAsync("before_bounty", cancellationToken);
            await RecordAsync(amount, false);
            return amount;
        }

        void Notify(long characterId, BountyAdded added)
        {
            AfterBountyCommit(() =>
            {
                var recipient = session?.CharacterId == characterId
                    ? session : _pilots.Values.FirstOrDefault(pilot => pilot.CharacterId == characterId)?.Session;
                if (recipient is not null)
                    SendBountyNotice(recipient, added);
            });
        }

        void AfterBountyCommit(Action notify)
        {
            if (context is null)
                notify();
            else
                context.AfterCommit(_ => { notify(); return Task.CompletedTask; });
        }
    }

    private static void SendBountyNotice(ClientSession recipient, BountyAdded added) =>
        recipient.SendNotification("OnBountyAddedToPayout", "charid", Py.KeyVal(
            ("enemyTypeID", new PyInt(added.EnemyTypeId)), ("amount", Py.Number((double)added.Amount)),
            ("payoutTime", new PyLong(added.PayoutTime)), ("isModified", added.IsModified ? PyBool.True : PyBool.False)));

    private sealed class EssCreditRaceException(Exception inner) : Exception("the ESS left the system before its bounty share committed", inner);

    /// <summary>
    /// The wreck of an NPC that asked the host to make it (<see cref="SimNpcIdentity.HostWreck"/>): an item of the pilot who dealt the last blow (of the NPC's corporation when no pilot did) with what
    /// its loot table gave, put in space where the ship was for that pilot to loot. A wreck the scene made (its id is told) already has nothing in it, and is left as it is.
    /// </summary>
    private async Task<IReadOnlyList<ShipDeathItem>> LeaveNpcWreckAsync(long killerId, long npcCorporationId, int factionId,
        int solarSystemId, string? lootTableId, SimDestroyed destroyed, EventContext? context, CancellationToken token, NpcProfile? profile = null)
    {
        if (NpcWrecks is not { } wrecks || destroyed.WreckId != 0 || destroyed.WreckKind is not { } kind)
        {
            return [];
        }
        try
        {
            var character = killerId == 0 ? null : await _ships.CharacterAsync(killerId, token);
            var credit = character is null ? new SimCredit(0, 0, 0, 0) : new SimCredit(character.Id, character.CorporationId, character.AllianceId ?? 0, character.FactionId ?? 0);
            var lootFleetId = character is not null && FleetIdOfAsync is { } fleetOf
                ? await fleetOf(character.Id, token) ?? 0 : 0;
            var pose = new SpaceItem(0, solarSystemId, destroyed.Position, destroyed.Direction, destroyed.Radius, WreckGroup,
                destroyed.ShipId, credit.CharacterId, credit.CorporationId, credit.AllianceId, credit.WarFactionId,
                _nowUnixMs() + (long)SpaceContainers.CanLifetime.TotalMilliseconds, LootFleetId: lootFleetId);
            var ownerId = character?.Id ?? npcCorporationId;
            if (profile is not null)
                await _statics.EnsureTypesAsync([profile.ShipTypeId], token);
            // The gate Damavik always leaves one survey database (EveJS trigDrifterNpcCatalog.js, gate line pool).
            var made = lootTableId is not null
                ? await wrecks.LeaveAsync(kind.TypeId, lootTableId, ownerId, solarSystemId, token, factionId, context, pose, profile, profile is null ? null : _statics.Type(profile.ShipTypeId), destroyed.ShipId)
                : await _ships.LeaveWreckInTransactionAsync(context!.Connection, context.Transaction, kind.TypeId,
                    ownerId, solarSystemId, [new WreckContent(TriglavianSurveyDatabaseTypeId, 1, false)], token, factionId, pose, profile?.ShipTypeId ?? 0);
            var placement = new SimPlaceWreck(SimSceneKey.SolarSystem(pose.SolarSystemId), made.Wreck.Id, pose.GroupId, kind,
                destroyed.Position, destroyed.Direction, pose.Radius, pose.LauncherId, credit, made.Contents.Count == 0, lootFleetId);
            Task Place(CancellationToken ct) => PlacePersistedWreckAsync?.Invoke(placement, ct) ?? _sim.QueueOneWayAsync(placement, ct);
            if (context is null)
                await Place(token);
            else
                context.AfterCommit(Place);
            return made.Contents.Select(item => new ShipDeathItem(
                item.TypeId, ItemFlags.Hangar, item.Singleton, item.Quantity, 0, [])).ToArray();
        }
        catch (Exception error) when (context is null && error is not OperationCanceledException)
        {
            _log?.Invoke($"the wreck of NPC ship {destroyed.ShipId} could not be made: {error.Message}");
            return [];
        }
    }

    public Func<SimPlaceWreck, CancellationToken, Task>? PlacePersistedWreckAsync { get; internal set; }

    /// <summary><c>buildRandomUnitVector</c> of the reference's <c>npcAnchors.js</c>: a direction chosen evenly over the sphere.</summary>
    private static double[] RandomUnitVector()
    {
        var theta = Random.Shared.NextDouble() * Math.PI * 2;
        var u = Random.Shared.NextDouble() * 2 - 1;
        var planar = Math.Sqrt(Math.Max(0, 1 - u * u));
        return [Math.Cos(theta) * planar, u, Math.Sin(theta) * planar];
    }

    /// <summary>
    /// <c>buildSpawnStateForDefinition</c>: how far from the anchor the NPC of a batch comes (what its profile says, a random amount either way that grows with the
    /// </summary>
    internal static double NpcSpawnDistance(NpcProfile profile, int index, int total, double random) =>
        NpcSpawnDistance(Math.Max(1_000, profile.SpawnDistanceMeters), Math.Min(6_000, 800 + total * 600), NpcFormationSpacing, index, random);

    internal static double NpcSpawnDistance(double baseDistance, double window, double step, int index, double random)
    {
        var jitter = (random * 2 - 1) * window;
        var spacing = Math.Min(12_000, index * step);
        return Math.Max(1_000, baseDistance + jitter + spacing);
    }

    private const double NpcFormationSpacing = 1_250;

    /// <summary>
    /// What a batch of NPCs comes into space around: a ship (the batch is placed from where it is), or a place of the system (a belt). A distance of 0 is the profile's own;
    /// a window of chance either way that is not given grows with the size of the batch.
    /// </summary>
    private sealed record SpawnAnchor(int SolarSystemId, long ShipId, double[] Origin, double BaseDistance = 0, double? Window = null, long BeltId = 0, long Group = 0, long SiteId = 0, bool Exact = false, bool Published = false);

    /// <summary>The hulls of NPCs are known before they are armed, and the missiles the hulls launch with them.</summary>
    private async Task EnsureNpcTypesAsync(IEnumerable<int> shipTypes, CancellationToken cancellationToken)
    {
        var hulls = shipTypes.Distinct().ToArray();
        await _statics.EnsureTypesAsync(hulls, cancellationToken).ConfigureAwait(false);
        var missiles = hulls.Select(hull => _statics.Type(hull)).OfType<TypeDef>().Select(NpcArmament.MissileTypeOf).Where(type => type > 0).Distinct().ToArray();
        if (missiles.Length > 0)
        {
            await _statics.EnsureTypesAsync(missiles, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Spawns the NPCs of <paramref name="profiles"/> around <paramref name="anchor"/>, each armed with what its hull carries, and remembers what the host must know of
    /// them. What came into space is told: a batch that was cut short by the simulation is as long as what it spawned.
    /// </summary>
    private async Task<(List<(string Name, int Count)> Composition, int Unarmed)> SpawnGroupAsync(
        IReadOnlyList<NpcProfile> profiles,
        SpawnAnchor anchor,
        CancellationToken cancellationToken,
        long hostileResponseThreshold = NpcHostileThreshold,
        double aggressionRangeOverride = 0,
        List<long>? shipIds = null,
        bool stationary = false,
        Action? sceneUnavailable = null,
        bool allowUnpilotedScene = false,
        IReadOnlyList<long>? reservedShipIds = null,
        string? behavior = null,
        Func<Task>? onFirstAttack = null,
        long guestSiteId = 0)
    {
        var composition = new List<(string Name, int Count)>();
        var unarmed = 0;
        for (var index = 0; index < profiles.Count; index++)
        {
            if (!allowUnpilotedScene && !HasPilotsIn(anchor.SolarSystemId))
            {
                sceneUnavailable?.Invoke();
                break;
            }
            var profile = profiles[index];
            var type = _statics.Type(profile.ShipTypeId)!;
            var shipId = reservedShipIds?[index] ?? (_bounties is not { } npcStore
                ? NpcIdBase + Interlocked.Increment(ref _npcs)
                : anchor.Published
                    ? await npcStore.ReservePlacementAsync($"site:{anchor.SiteId}", anchor.SolarSystemId, cancellationToken)
                    : await npcStore.NextNpcShipIdAsync(cancellationToken));
            var weapon = NpcArmament.HullWeapon(type, shipId, _statics);
            var aggression = Math.Max(NpcArmament.AggressionRange(type, _statics), aggressionRangeOverride);
            var identity = new SimNpcIdentity(hostileResponseThreshold, NpcFriendlyThreshold, aggression, weapon is null ? [] : [weapon], null, HostWreck: NpcWrecks is not null, SelfRepairs: NpcArmament.SelfRepairsOf(type, _statics));
            var hull = SimShips.OfType(shipId, type);
            // the static data makes the Federation screen of the epic arc "Visions of Greatness" immune, yet retail shows these ships taking damage and dying
            if (type.TypeId is 93944 or 93947)
                hull = hull with { Vitals = hull.Vitals! with { Resonances = SimResonances.None } };
            var ship = hull with
            {
                OwnerId = profile.CorporationId, CorporationId = (int)profile.CorporationId, AllianceId = (int)profile.AllianceId, WarFactionId = profile.FactionId,
                SecurityStatus = profile.SecurityStatus,
                // QA `/npc ... still`: no top speed, so it holds its place (a Pochven sentry has none either)
                MaxVelocity = stationary || profile.EntityType == "killableStructure" ? 0 : hull.MaxVelocity,
                // an entity type has no lock range (it has `entityAttackRange` instead) and sometimes no lock count: with 0 of either it could never lock what it
                // attacks, so it locks as far as it attacks and holds at least one (`applyNativeNpcHullCombatOverrides` of the reference)
                MaxTargetRange = Math.Max(hull.MaxTargetRange, aggression),
                MaxLockedTargets = Math.Max(NpcMinimumLockSlots, hull.MaxLockedTargets),
            };
            var distance = anchor.Exact ? 0 : NpcSpawnDistance(anchor.BaseDistance > 0 ? anchor.BaseDistance : Math.Max(1_000, profile.SpawnDistanceMeters), anchor.Window ?? Math.Min(6_000, 800 + profiles.Count * 600), NpcFormationSpacing, index, Random.Shared.NextDouble());
            var direction = RandomUnitVector();
            double[] place = [anchor.Origin[0] + direction[0] * distance, anchor.Origin[1] + direction[1] * distance, anchor.Origin[2] + direction[2] * distance];
            var script = (behavior is null || behavior == NpcBehavior) &&
                profile.Id.StartsWith("parity_homefront_operations_", StringComparison.Ordinal) ? "homefront rat" : behavior;
            var spawn = new SimSpawn(NextSpawnRequest(), SimSceneKey.SolarSystem(anchor.SolarSystemId), ship, anchor.ShipId, place, [0, 0, 0], RandomUnitVector(),
                script ?? (type.TypeId switch
                {
                    37472 => "wormhole avenger",
                    34495 or 37473 or 86498 => "wormhole drifter",
                    _ when type.GroupId == 829 && type.Name.EndsWith(" Resilient Destroyer", StringComparison.Ordinal) => "career mission evader",
                    _ => NpcBehavior,
                }), identity);
            var npc = new NpcShip(profile, type.TypeId, anchor.SolarSystemId, anchor.BeltId, anchor.Group, anchor.SiteId)
                { GuestSiteId = guestSiteId };
            if (_homefrontFields.TryGetValue(anchor.SolarSystemId, out var field) && anchor.ShipId == 0
                && profile.Id.StartsWith("parity_homefront_operations_", StringComparison.Ordinal)
                && Homefront.HomefrontRules.WithinField(field.Center, place))
            {
                npc = npc with { WeatherBaseline = spawn, WeatherId = field.WeatherId };
                spawn = ApplyNpcWeather(spawn, field.Effects);
            }
            if (onFirstAttack is not null)
                _firstAttacks[shipId] = onFirstAttack;
            var spawned = false;
            try
            {
                spawned = await SpawnAsync(spawn, "npc", cancellationToken, sceneUnavailable, npc: npc) is not null;
            }
            finally
            {
                if (!spawned && onFirstAttack is not null)
                    _firstAttacks.TryRemove(shipId, out _);
            }
            if (!spawned)
                break;
            shipIds?.Add(shipId);
            unarmed += weapon is null ? 1 : 0;
            var name = profile.Name.Length > 0 ? profile.Name : profile.Id;
            var at = composition.FindIndex(part => part.Name == name);
            if (at < 0)
            {
                composition.Add((name, 1));
            }
            else
            {
                composition[at] = (name, composition[at].Count + 1);
            }
        }
        return (composition, unarmed);
    }

    public async Task CheckOccupiedOreSitesAsync(Sites.CosmicSiteDirector director, CancellationToken token)
    {
        if (BeltRats is not { Config.Enabled: true } rats)
            return;
        foreach (var group in _pilots.ToArray().Where(entry =>
                     entry.Value.SimulationScene == SimSceneKey.SolarSystem(entry.Value.SolarSystemId))
                     .GroupBy(entry => entry.Value.SolarSystemId))
        {
            var system = group.Key;
            var oreSites = (await director.ActiveAsync(system, token))
                .Where(site => site is { IsAnomaly: true, Name: null }
                    && director.Templates.ById(site.TemplateId) is { Family: "ore", Gated: false, Waves.Count: 0 })
                .ToArray();
            if (oreSites.Length == 0)
                continue;

            var checkedSites = new HashSet<long>();
            foreach (var (session, pilot) in group)
            {
                if (_warping.ContainsKey(session))
                    continue;

                try
                {
                    if (await PositionOfAsync(pilot.Session, pilot.ShipId, token) is not { } at || at.SolarSystemId != system)
                        continue;
                    foreach (var site in oreSites)
                    {
                        var x = at.X - site.Position[0];
                        var y = at.Y - site.Position[1];
                        var z = at.Z - site.Position[2];
                        var radius = rats.Config.LandingRadiusMeters;
                        if (x * x + y * y + z * z <= radius * radius && checkedSites.Add(site.InstanceId))
                            await BeltArrivalAsync(session, site.InstanceId, site.Position, token, (system, pilot.ShipId));
                    }
                }
                catch (MachoWrappedException error)
                {
                    _log?.Invoke($"the place of ship {pilot.ShipId} is not known: {error.Message}");
                }
            }
        }
    }

    private void CheckOccupiedBelt(SimServiceNotify message)
    {
        if (BeltRats is not { Config.Enabled: true } ||
            MarshalCodec.Decode(message.Args) is not PyTuple { Items: [PyInt system, var ship, var belt, PyReal x, PyReal y, PyReal z] } ||
            system.Value is <= 0 or > int.MaxValue)
            return;

        var shipId = ReadEffectInteger(ship);
        var beltId = ReadEffectInteger(belt);
        if (shipId > 0 && beltId > 0 && double.IsFinite(x.Value) && double.IsFinite(y.Value) && double.IsFinite(z.Value))
            Background(() => BeltArrivalAsync(message.SessionId, beltId, [x.Value, y.Value, z.Value],
                occupiedBy: ((int)system.Value, shipId)));
    }

    /// <summary>
    /// A pilot's warp ended at a belt (<c>maybeSpawnAsteroidBeltRatsForArrival</c> of the reference): the belt may have a group of rats come to it, by the rolls the director makes. What came of the
    /// arrival is returned (null when the rats do not apply: there are none, the pilot is not in space or its system is not known). Arrivals are taken one at a time, so that two pilots at the
    /// same belt cannot both bring a group.
    /// </summary>
    internal async Task<BeltDecision?> BeltArrivalAsync(ulong session, long beltId, IReadOnlyList<double> beltPosition,
        CancellationToken cancellationToken = default, (int System, long Ship)? occupiedBy = null)
    {
        if (BeltRats is not { } rats || !_pilots.TryGetValue(session, out var pilot) || _systems.Get(pilot.SolarSystemId) is not { } place)
        {
            return null;
        }
        await _beltGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // the hulls the rats can have are known before one is chosen
            if (_beltHulls is { IsFaulted: true })
            {
                _beltHulls = null;
            }
            await (_beltHulls ??= EnsureNpcTypesAsync(rats.PoolShipTypes(), CancellationToken.None)).ConfigureAwait(false);
            if (occupiedBy is { } occupant && (!_pilots.TryGetValue(session, out var current) ||
                !ReferenceEquals(current, pilot) || current.Session.IsClosed ||
                current.SimulationScene != SimSceneKey.SolarSystem(occupant.System) ||
                current.ShipId != occupant.Ship || place.Id != occupant.System || _warping.ContainsKey(session)))
                return null;

            var system = new BeltSystem(place.Id, place.Security, place.RegionId, place.FactionId);
            var active = _npcShips.Values.Where(npc => npc.SolarSystemId == system.SolarSystemId && npc.BeltId == beltId && npc.Group != 0).Select(npc => npc.Group).Distinct().Count();
            var activeCapitals = _npcShips.Values
                .Where(npc => npc.SolarSystemId == system.SolarSystemId && npc.BeltId != 0 && npc.Group != 0 && npc.Profile?.CapitalClassId is not null)
                .Select(npc => npc.Group).Distinct().Count();
            var now = _nowUnixMs();
            var decision = rats.Decide(system, beltId, now, active, Random.Shared.NextDouble, activeCapitals);
            if (decision is not { Outcome: BeltOutcome.Spawn, Plan: { } plan })
            {
                if (decision.Outcome == BeltOutcome.PlanFailed)
                {
                    _log?.Invoke($"no belt rat could be made for {decision.Faction} in system {system.SolarSystemId}");
                }
                return decision;
            }
            await EnsureNpcTypesAsync(plan.Profiles.Select(profile => profile.ShipTypeId), cancellationToken).ConfigureAwait(false);
            var anchor = new SpawnAnchor(system.SolarSystemId, 0, [.. beltPosition], rats.Config.SpawnDistanceMeters, BeltRatSpreadMeters, beltId, Interlocked.Increment(ref _beltGroups));
            var (composition, _) = await SpawnGroupAsync(plan.Profiles, anchor, cancellationToken).ConfigureAwait(false);
            if (composition.Count == 0)
            {
                return decision with { Outcome = BeltOutcome.SpawnFailed };
            }
            rats.Spawned(system.SolarSystemId, beltId, now);
            var kind = plan.SpecialKind is { } special ? $" {special.ToString().ToLowerInvariant()}" : "";
            _log?.Invoke($"belt {beltId} of system {system.SolarSystemId}: {plan.Faction}{kind} rats ({plan.Band}): {string.Join(", ", composition.Select(part => $"{part.Count} {part.Name}"))}");
            return decision;
        }
        finally
        {
            _beltGate.Release();
        }
    }

    /// <summary>The distance and the spread of a cosmic site's wave around its place (the NPCs come into space around it, not around a ship).</summary>
    private const double SiteNpcDistanceMeters = 5_000, SiteNpcSpreadMeters = 2_000;

    /// <summary>
    /// The NPCs of one wave of a cosmic site, made at the site's place: the wave's query rolled for <paramref name="amount"/> and placed as a batch is, around
    /// the place. Returns how many came into space (the simulation may cut a batch short).
    /// </summary>
    internal async Task<int> SpawnSiteWaveAsync(int solarSystemId, long siteId, double[] position, bool published, string query, int amount, CancellationToken cancellationToken)
    {
        if (amount <= 0 || Npcs is not { } selector)
        {
            return 0;
        }
        var (selection, error, _) = selector.Select(query);
        if (selection is null)
        {
            _log?.Invoke($"site {siteId}: the wave {query} names no NPC ({error})");
            return 0;
        }
        await EnsureNpcTypesAsync(selection.ShipTypes, cancellationToken).ConfigureAwait(false);
        var plan = selector.Roll(selection, amount, type => NpcHull.HasHitPoints(_statics.Type(type)), Random.Shared.NextDouble);
        if (!plan.Succeeded)
        {
            _log?.Invoke($"site {siteId}: the wave {query} could not be rolled: {plan.Error}");
            return 0;
        }
        await EnsureNpcTypesAsync(plan.Profiles.Select(profile => profile.ShipTypeId), cancellationToken).ConfigureAwait(false);
        var anchor = new SpawnAnchor(solarSystemId, 0, position, SiteNpcDistanceMeters, SiteNpcSpreadMeters, SiteId: siteId, Published: published);
        var (composition, _) = await SpawnGroupAsync(plan.Profiles, anchor, cancellationToken).ConfigureAwait(false);
        return composition.Sum(part => part.Count);
    }

    /// <summary>The exact profiles of one authored site wave, made at the site's place without a pool roll.</summary>
    internal async Task<int> SpawnSiteProfilesWaveAsync(int solarSystemId, long siteId, double[] position, bool published, IReadOnlyList<string> profileIds, CancellationToken cancellationToken)
    {
        if (profileIds.Count == 0 || Npcs is not { } selector)
        {
            return 0;
        }
        var profiles = new List<NpcProfile>(profileIds.Count);
        foreach (var profileId in profileIds)
        {
            if (selector.Authority.Profile(profileId) is not { } profile)
            {
                _log?.Invoke($"site {siteId}: the exact wave profile '{profileId}' is not in the NPC authority");
                return 0;
            }
            profiles.Add(profile);
        }
        await EnsureNpcTypesAsync(profiles.Select(profile => profile.ShipTypeId), cancellationToken).ConfigureAwait(false);
        foreach (var profile in profiles)
        {
            if (!NpcHull.HasHitPoints(_statics.Type(profile.ShipTypeId)))
            {
                _log?.Invoke($"site {siteId}: the exact wave profile '{profile.Id}' has no damageable hull");
                return 0;
            }
        }
        var anchor = new SpawnAnchor(solarSystemId, 0, position, SiteNpcDistanceMeters, SiteNpcSpreadMeters, SiteId: siteId, Published: published);
        var (composition, _) = await SpawnGroupAsync(profiles, anchor, cancellationToken).ConfigureAwait(false);
        return composition.Sum(part => part.Count);
    }

    /// <summary>Whether the host tracks an NPC of a cosmic site in the simulation.</summary>
    internal bool HasSiteNpcs(long siteId) => siteId != 0 && _npcShips.Values.Any(npc => npc.SiteId == siteId);

    internal bool CapturingSiteKill(long siteId) => _pendingNpcKills.Values.Contains(siteId);

    internal void RetrySiteRestore(int systemId, Func<Task> retry) =>
        _timers.Set($"space.site.restore:{systemId}", TimeSpan.FromSeconds(1), retry);

    internal async Task RemoveSiteNpcsAsync(long siteId, bool published, CancellationToken cancellationToken)
    {
        if (siteId <= 0)
            return;
        if (published && _bounties is { } store)
        {
            foreach (var (ship, system) in await store.PlacementsAsync(cancellationToken, $"site:{siteId}"))
                await CleanPlacementAsync(system, ship, cancellationToken);
        }
        else
            await RemoveAsync(_npcShips.Where(pair => pair.Value.SiteId == siteId).Select(pair => pair.Key).ToArray(), cancellationToken);
    }

    /// <summary>Whether the host currently has a pilot in the system.</summary>
    public bool HasPilotsIn(int solarSystemId) => _pilots.Values.Any(pilot => pilot.SolarSystemId == solarSystemId);

    private void ForgetSpawnedShip(int solarSystemId, long shipId)
    {
        if (_npcShips.TryGetValue(shipId, out var npc) && npc.SolarSystemId == solarSystemId && npc.Abyssal is null)
            _npcShips.TryRemove(shipId, out _);
        _firstAttacks.TryRemove(shipId, out _);
        if (_spawned.TryGetValue(shipId, out var hull) && hull.SolarSystemId == solarSystemId)
            _spawned.TryRemove(shipId, out _);
    }

    public async Task<long?> PlaceNpcAsync(string mod, int system, string profileId, double[] origin, bool spread, CancellationToken token)
    {
        if (_bounties is not { } store || _systems.Get(system) is null || origin.Length != 3 || !origin.All(double.IsFinite)
            || Npcs?.Authority.Profile(profileId) is not { } profile)
            return null;
        await EnsureNpcTypesAsync([profile.ShipTypeId], token);
        if (!NpcHull.HasHitPoints(_statics.Type(profile.ShipTypeId)))
            return null;

        var ship = await store.ReservePlacementAsync(mod, system, token);
        try
        {
            var (made, _) = await SpawnGroupAsync([profile], new SpawnAnchor(system, 0, origin, Exact: !spread), token,
                allowUnpilotedScene: true, reservedShipIds: [ship]);
            if (made.Count != 0)
                return ship;
            await store.ForgetPlacementAsync(ship, CancellationToken.None);
            return null;
        }
        catch
        {
            // The simulation may have received the spawn even if its reply was lost.
            try { await CleanPlacementAsync(system, ship, CancellationToken.None); }
            catch (Exception error) { _log?.Invoke($"NPC {ship} cleanup deferred to restart: {error.Message}"); }
            throw;
        }
    }

    public async Task<bool> RemovePlacedNpcAsync(string mod, long ship, CancellationToken token) =>
        _bounties is { } store && await store.PlacementSystemAsync(mod, ship, token) is { } system
            && await CleanPlacementAsync(system, ship, token);

    private async Task<bool> CleanPlacementAsync(int system, long ship, CancellationToken token)
    {
        var reply = await _sim.RemoveSpawnedShipAsync(new SimRemoveSpawnedShip(NextSpawnRequest(), system, ship), token);
        ForgetSpawnedShip(system, ship);
        await _bounties!.ForgetPlacementAsync(ship, token);
        return reply.Removed;
    }

    private sealed record Placement(long Ship, int System);

    public async Task RestorePlacementCleanupAsync(DurableScheduler scheduler, CancellationToken token = default)
    {
        const string kind = "space.placed-npc.remove";
        scheduler.Register(kind, async (job, ct) =>
        {
            var old = job.Payload<Placement>()!;
            try { await CleanPlacementAsync(old.System, old.Ship, ct); }
            catch (SimUnavailableException) { job.RunAgainAt(job.NowMs + 5_000); }
        });
        var old = await _bounties!.PlacementsAsync(token);
        await scheduler.EnsureScheduledAsync<Placement>(kind,
            [.. old.Select(p => ($"{p.Ship}", scheduler.Now, new Placement(p.Ship, p.System)))], token);
    }

    public async Task<NpcSpawnReport> SpawnNpcsAsync(ClientSession session, string query, int amount, CancellationToken cancellationToken, bool stationary = false)
    {
        if (!_pilots.TryGetValue((ulong)session.SessionId, out var pilot))
        {
            return NpcSpawnReport.Failed(NpcSpawnReport.NotInSpace);
        }
        if (Npcs is not { } selector)
        {
            return NpcSpawnReport.Failed(NpcSpawnReport.SpawnFailed);
        }
        var (selection, selectionError, suggestions) = selector.Select(query);
        if (selection is null)
        {
            return NpcSpawnReport.Failed(selectionError!, suggestions);
        }
        await EnsureNpcTypesAsync(selection.ShipTypes, cancellationToken);
        var plan = selector.Roll(selection, amount, type => NpcHull.HasHitPoints(_statics.Type(type)), Random.Shared.NextDouble);
        if (!plan.Succeeded)
        {
            return NpcSpawnReport.Failed(plan.Error!, plan.Suggestions);
        }

        var (composition, unarmed) = await SpawnGroupAsync(plan.Profiles, new SpawnAnchor(pilot.SolarSystemId, pilot.ShipId, [0, 0, 0]), cancellationToken, stationary: stationary);
        return composition.Count == 0
            ? NpcSpawnReport.Failed(NpcSpawnReport.SpawnFailed)
            : new NpcSpawnReport(null, [], selection.Name, composition, plan.Profiles.Count, unarmed);
    }

    public async Task<bool> TryReuseNearbyConcordAsync(
        long characterId, long systemId, long shipId, CancellationToken token = default)
    {
        if (shipId <= 0 || Npcs?.Authority.Profile("concord_police_battleship") is not { } credit)
            return false;
        var result = await ReuseConcordAsync(systemId, shipId, relocate: false, token);
        if (result == 3)
            return true;
        if (result != 1)
            return false;
        ScheduleConcordPunishment(characterId, systemId,
            () => FinishConcordPunishmentAsync(characterId, systemId, ConcordCredit(credit)));
        return true;
    }

    private async Task<long> ReuseConcordAsync(long systemId, long shipId, bool relocate, CancellationToken token)
    {
        var reply = await _sim.CommandAsync(NextSpawnRequest(), SimCommands.ReuseConcord,
            [systemId, shipId, relocate ? 1 : 0], token);
        return reply.Accepted ? reply.At : 0;
    }

    private static SimCredit ConcordCredit(NpcProfile profile) =>
        new(0, profile.CorporationId, profile.AllianceId, profile.FactionId);

    private void ScheduleConcordPunishment(long characterId, long systemId, Func<Task> punish) =>
        _timers.Set($"space:concord:punishment:{characterId}:{systemId}", TimeSpan.FromSeconds(15), punish);

    /// <summary>Assigns a CONCORD squad to an active high-security criminal.</summary>
    public Task<bool> RespondToCriminalAsync(
        long attackerCharacterId, long solarSystemId, long attackerShipId, CancellationToken cancellationToken = default) =>
        RespondToCriminalAsync(attackerCharacterId, solarSystemId, attackerShipId, allowRelocation: true, cancellationToken);

    private async Task<bool> RespondToCriminalAsync(
        long attackerCharacterId, long solarSystemId, long attackerShipId, bool allowRelocation, CancellationToken cancellationToken)
    {
        var pilot = _pilots.Values.FirstOrDefault(candidate =>
            candidate.CharacterId == attackerCharacterId
            && candidate.SolarSystemId == solarSystemId
            && candidate.ShipId == attackerShipId)
            ?? _pilots.Values.FirstOrDefault(candidate =>
                candidate.CharacterId == attackerCharacterId
                && candidate.SolarSystemId == solarSystemId
                && candidate.TypeId != CharacterShips.CapsuleTypeId
                && candidate.Session.GetInt("shipid") == candidate.ShipId);
        EjectedShip? offlineCombatShip = null;
        if (pilot is null && _ejectedShips.TryGetValue(attackerShipId, out var abandoned)
            && abandoned.CombatLogoff
            && abandoned.OwnerCharacterId == attackerCharacterId
            && abandoned.SolarSystemId == solarSystemId)
        {
            offlineCombatShip = abandoned;
        }
        else if (pilot is null && await FindOfflineCombatLogoffShipAsync(
                     attackerCharacterId, solarSystemId, attackerShipId, cancellationToken).ConfigureAwait(false) is { } recovered)
        {
            attackerShipId = recovered.ItemId;
            offlineCombatShip = _ejectedShips.GetValueOrDefault(recovered.ItemId);
        }
        if (pilot is null && offlineCombatShip is null ||
            pilot?.TypeId == CharacterShips.CapsuleTypeId || Npcs is not { } selector)
        {
            return false;
        }

        var shipId = pilot?.ShipId ?? attackerShipId;
        if (selector.Authority.Profile("concord_police_battleship") is { } reuseCredit)
        {
            var reused = await ReuseConcordAsync(solarSystemId, shipId, allowRelocation, cancellationToken);
            if (reused == 3)
                return true;
            if (reused == 1)
            {
                ScheduleConcordPunishment(attackerCharacterId, solarSystemId,
                    () => FinishConcordPunishmentAsync(attackerCharacterId, solarSystemId, ConcordCredit(reuseCredit)));
                return true;
            }
            if (reused == 2)
            {
                await Task.Delay(TimeSpan.FromSeconds(6), cancellationToken);
                var state = CrimewatchStateOf is { } readState
                    ? await readState(attackerCharacterId, cancellationToken) : null;
                if (state is not null && (!state.IsCriminal(_nowUnixMs()) || state.SolarSystemId != solarSystemId))
                    return false;
                return await RespondToCriminalAsync(attackerCharacterId, solarSystemId, shipId,
                    allowRelocation: false, cancellationToken);
            }
        }

        var profileGroups = new List<IReadOnlyList<NpcProfile>>(2);
        foreach (var (profileId, count) in new[]
        {
            ("concord_police_cruiser", 2),
            ("concord_police_battleship", 1),
        })
        {
            var (selection, error, suggestions) = selector.Select(profileId);
            if (selection is null)
            {
                _log?.Invoke($"CONCORD response profile {profileId} is unavailable: {error}; {string.Join(", ", suggestions)}");
                return false;
            }
            await EnsureNpcTypesAsync(selection.ShipTypes, cancellationToken);
            var plan = selector.Roll(selection, count, type => NpcHull.HasHitPoints(_statics.Type(type)), Random.Shared.NextDouble, "concord");
            if (!plan.Succeeded)
            {
                _log?.Invoke($"CONCORD response profile {profileId} could not be spawned: {plan.Error}");
                return false;
            }
            profileGroups.Add(plan.Profiles);
        }

        IReadOnlyList<double>? targetPosition;
        if (pilot is not null)
        {
            targetPosition = await PositionOfAsync(pilot.Session, shipId, cancellationToken) is { } position
                ? [position.X, position.Y, position.Z]
                : null;
        }
        else
        {
            var persisted = _spaceItems is null ? null : await _spaceItems.GetAsync(shipId, cancellationToken);
            targetPosition = persisted is { Kind: SpaceItemKind.CombatLogoffShip } && persisted.SolarSystemId == solarSystemId
                ? persisted.Position
                : null;
        }
        if (targetPosition is not { Count: >= 3 })
            return false;

        var (composition, _) = await SpawnGroupAsync(
            profileGroups[0],
            new SpawnAnchor(
                checked((int)solarSystemId),
                shipId,
                targetPosition.Take(3).ToArray(),
                BaseDistance: 8_000,
                Window: 4_000),
            cancellationToken,
            hostileResponseThreshold: 0,
            aggressionRangeOverride: 50_000,
            allowUnpilotedScene: offlineCombatShip is not null,
            behavior: "concord response");
        if (composition.Count == 0)
        {
            return false;
        }

        var creditProfile = profileGroups[1][0];
        ScheduleConcordPunishment(attackerCharacterId, solarSystemId,
            () => FinishConcordResponseAsync(attackerCharacterId, solarSystemId, profileGroups[1], ConcordCredit(creditProfile)));
        return true;
    }

    private async Task FinishConcordResponseAsync(
        long characterId,
        long solarSystemId,
        IReadOnlyList<NpcProfile> battleships,
        SimCredit credit)
    {
        var current = _pilots.Values.FirstOrDefault(pilot =>
            pilot.CharacterId == characterId
            && pilot.SolarSystemId == solarSystemId
            && pilot.TypeId != CharacterShips.CapsuleTypeId
            && pilot.Session.GetInt("shipid") == pilot.ShipId);
        var offline = current is null
            ? _ejectedShips.FirstOrDefault(pair => pair.Value.CombatLogoff
                && pair.Value.OwnerCharacterId == characterId
                && pair.Value.SolarSystemId == solarSystemId)
            : default;
        if (current is null && offline.Value is null &&
            await FindOfflineCombatLogoffShipAsync(characterId, solarSystemId, 0, CancellationToken.None).ConfigureAwait(false) is { } restored)
        {
            offline = new KeyValuePair<long, EjectedShip>(restored.ItemId, _ejectedShips[restored.ItemId]);
        }
        if (current is null && offline.Value is null)
        {
            await RetryConcordPunishmentIfActiveAsync(characterId, solarSystemId, battleships, credit);
            return;
        }

        var shipId = current?.ShipId ?? offline.Key;
        IReadOnlyList<double>? position;
        if (current is not null)
        {
            position = await PositionOfAsync(current.Session, shipId, CancellationToken.None) is { } currentPosition
                ? [currentPosition.X, currentPosition.Y, currentPosition.Z]
                : null;
        }
        else
        {
            var persisted = _spaceItems is null ? null : await _spaceItems.GetAsync(shipId, CancellationToken.None);
            position = persisted is { Kind: SpaceItemKind.CombatLogoffShip } && persisted.SolarSystemId == solarSystemId
                ? persisted.Position
                : null;
        }
        if (position is not { Count: >= 3 })
        {
            await RetryConcordPunishmentIfActiveAsync(characterId, solarSystemId, battleships, credit);
            return;
        }

        var (composition, _) = await SpawnGroupAsync(
            battleships,
            new SpawnAnchor(
                checked((int)solarSystemId),
                shipId,
                position.Take(3).ToArray(),
                BaseDistance: 8_000,
                Window: 4_000),
            CancellationToken.None,
            hostileResponseThreshold: 0,
            aggressionRangeOverride: 50_000,
            allowUnpilotedScene: current is null && offline.Value is not null,
            behavior: "concord response");
        if (composition.Count != 0)
        {
            await FinishConcordPunishmentAsync(characterId, solarSystemId, credit);
            return;
        }

        await RetryConcordPunishmentIfActiveAsync(characterId, solarSystemId, battleships, credit);
    }

    private async Task RetryConcordPunishmentIfActiveAsync(
        long characterId,
        long solarSystemId,
        IReadOnlyList<NpcProfile> battleships,
        SimCredit credit)
    {
        if (CrimewatchStateOf is not { } readState)
            return;
        var state = await readState(characterId, CancellationToken.None);
        if (!state.IsCriminal(_nowUnixMs()) || state.SolarSystemId != solarSystemId)
            return;

        _timers.Set(
            $"space:concord:punishment:{characterId}:{solarSystemId}",
            TimeSpan.FromMilliseconds(ConcordPunishmentRetryMs),
            () => FinishConcordResponseAsync(characterId, solarSystemId, battleships, credit));
    }

    private async Task FinishConcordPunishmentAsync(long characterId, long solarSystemId, SimCredit credit)
    {
        var current = _pilots.Values.FirstOrDefault(pilot =>
            pilot.CharacterId == characterId
            && pilot.SolarSystemId == solarSystemId
            && pilot.TypeId != CharacterShips.CapsuleTypeId
            && pilot.Session.GetInt("shipid") == pilot.ShipId);
        if (current is null)
        {
            var offline = _ejectedShips.FirstOrDefault(pair => pair.Value.CombatLogoff
                && pair.Value.OwnerCharacterId == characterId
                && pair.Value.SolarSystemId == solarSystemId);
            if (offline.Value is not null)
            {
                DestroyWithConcordCredit(offline.Key, credit);
                return;
            }
            if (await FindOfflineCombatLogoffShipAsync(characterId, solarSystemId, 0, CancellationToken.None).ConfigureAwait(false) is { } persisted)
            {
                DestroyWithConcordCredit(persisted.ItemId, credit);
            }
            return;
        }
        DestroyWithConcordCredit(current.ShipId, credit);
    }

    private void DestroyWithConcordCredit(long shipId, SimCredit credit)
    {
        _concordDestroyed[shipId] = 0;
        _timers.Set($"space:concord:mark:{shipId}", TimeSpan.FromMinutes(2), () =>
        {
            _concordDestroyed.TryRemove(shipId, out _);
        });
        _sim.Destroy(shipId, credit);
    }

    /// <summary>Rehydrates an offline combat ship's Host ownership after restart from its durable in-space item.</summary>
    private async Task<SpaceItem?> FindOfflineCombatLogoffShipAsync(
        long characterId,
        long solarSystemId,
        long shipId,
        CancellationToken cancellationToken)
    {
        if (_spaceItems is null || characterId <= 0 || solarSystemId <= 0)
            return null;

        SpaceItem? state;
        if (shipId > 0)
        {
            state = await _spaceItems.GetAsync(shipId, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            state = (await _spaceItems.InSystemAsync(checked((int)solarSystemId), cancellationToken).ConfigureAwait(false))
                .FirstOrDefault(item => item.CharacterId == characterId && item.Kind == SpaceItemKind.CombatLogoffShip);
        }
        if (state is not { Kind: SpaceItemKind.CombatLogoffShip } ||
            state.ItemId <= 0 || state.CharacterId != characterId || state.SolarSystemId != solarSystemId ||
            state.ExpiresAtMs <= _nowUnixMs() || state.Position.Count < 3)
            return null;

        var snapshot = await _ships.LoadAsync(characterId, cancellationToken).ConfigureAwait(false);
        if (snapshot is null || snapshot.Character.ShipId != state.ItemId ||
            snapshot.Character.SolarSystemId != solarSystemId || snapshot.Ship.Id != state.ItemId ||
            snapshot.Ship.LocationId != solarSystemId || snapshot.Ship.Flag != CharacterShips.InSpaceFlag)
            return null;

        _ejectedShips.GetOrAdd(state.ItemId, _ => new EjectedShip(
            characterId,
            state.CorporationId,
            snapshot.Ship.TypeId,
            checked((int)solarSystemId),
            OwnerAllianceId: state.AllianceId,
            OwnerWarFactionId: state.WarFactionId,
            CombatLogoff: true));
        return state;
    }

    private async Task<EjectedShip?> OfflineCombatLogoffShipOfAsync(long shipId, long solarSystemId, CancellationToken cancellationToken)
    {
        if (shipId <= 0 || solarSystemId <= 0)
            return null;
        if (_ejectedShips.TryGetValue(shipId, out var known) && known.CombatLogoff && known.SolarSystemId == solarSystemId)
            return known;
        if (_spaceItems is null)
            return null;
        var persisted = await _spaceItems.GetAsync(shipId, cancellationToken).ConfigureAwait(false);
        if (persisted is not { Kind: SpaceItemKind.CombatLogoffShip } || persisted.SolarSystemId != solarSystemId)
            return null;
        if (await FindOfflineCombatLogoffShipAsync(persisted.CharacterId, solarSystemId, shipId, cancellationToken).ConfigureAwait(false) is null)
            return null;
        return _ejectedShips.GetValueOrDefault(shipId);
    }

    /// <summary>Spawns the configured CONCORD response fleet around an active criminal and schedules the ship loss after the response ships engage.</summary>
    /// <summary>Serializes a pilot's module and targeting orders so responses match their requests.</summary>
    private async Task<CommandReply> AskSimAsync(ulong id, Func<Task<CommandReply>> ask, ClientSession session)
    {
        var gate = _targeting.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try
        {
            return await ask();
        }
        catch (SimUnavailableException error)
        {
            _log?.Invoke($"modules of session {session.SessionId}: {error.Message}");
            throw;
        }
        finally
        {
            gate.Release();
        }
    }
}
