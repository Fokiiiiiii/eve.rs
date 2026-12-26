using System.Collections.Concurrent;
using Eve.Content;
using Eve.Dungeons;
using Eve.Events;
using Eve.Marshal;
using Eve.Npc;
using Eve.Scheduler;
using Eve.Services.Space.Sites;
using Eve.Services.Space.Waves;
using Eve.Universe;
using Npgsql;

namespace Eve.Services.Space.Homefront;

/// <summary>What a pilot is paid for a completed operation. The key makes a second payment of the same operation no payment.</summary>
public sealed record HomefrontPayment(long InstanceId, long CharacterId, long Amount, long CorporationId, int SolarSystemId, string Reason, long AtMs)
{
    public int Wave { get; init; }
    public string OperationKey => Wave == 0 ? $"homefront:{InstanceId}:{CharacterId}" : $"homefront:{InstanceId}:wave:{Wave}:{CharacterId}";
}

/// <summary>
/// The Homefront operations: keeps them in space, runs the one a pilot is in, and pays the pilots who completed it. An operation is an instance of the content runtime owned by its
/// system, and its whole state is the instance's data, so a restart goes on where the operation was. A pilot in the operation room starts it; the tick job moves its time on, brings
/// its hostiles and decides what came of it, and the kills and the mining are facts of the event bus.
/// </summary>
public sealed class HomefrontDirector
{
    public const string Kind = "homefront";
    public ClientGroupRewards? GroupRewards { get; init; }
    public const string TickJob = "homefront.tick";
    public const string PopulationJob = "homefront.population";
    public const string KillSubscriber = "homefront.kills";
    public const string MiningSubscriber = "homefront.mining";
    public const string EndSubscriber = "homefront.ended";

    public static readonly TimeSpan Tick = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan Refill = TimeSpan.FromMinutes(1);

    /// <summary>How long an operation nobody starts stays (the reference's).</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(60);

    /// <summary>How many operations of a family are in space, shared evenly by its empires (the reference's setting; retail has 77).</summary>
    public const int SitesPerFamily = 8;

    private readonly NpgsqlDataSource _source;
    private readonly ContentRuntime _content;
    private readonly DurableScheduler _scheduler;
    private readonly EventBus _bus;
    private readonly HomefrontCatalog _catalog;
    private readonly IReadOnlyDictionary<long, Dungeon> _dungeons;
    private readonly SolarSystemCatalog _systems;
    private readonly ISiteAnchors _anchors;
    private readonly NpcSelector _npcs;
    private readonly IDungeonNpcSpawner _spawner;
    private readonly IHomefrontSpace _space;
    private readonly Action<string>? _log;

    private readonly ConcurrentDictionary<long, byte> _busy = new();
    private readonly ConcurrentDictionary<long, Inside> _inside = new();
    private long _gateArrivalSequence;

    /// <summary>The room of an operation a pilot was told to be in.</summary>
    private sealed record Inside(long InstanceId, long DungeonId, long RoomId, int SolarSystemId, double[] Center, double Radius, int? SiegeShot, long GateArrival = 0);

    public HomefrontDirector(NpgsqlDataSource source, ContentRuntime content, DurableScheduler scheduler, EventBus bus, HomefrontCatalog catalog, DungeonCatalog dungeons,
        SolarSystemCatalog systems, ISiteAnchors anchors, NpcSelector npcs, IDungeonNpcSpawner spawner, IHomefrontSpace space, Action<string>? log = null,
        IReadOnlySet<string>? families = null)
    {
        (_source, _content, _scheduler, _bus, _catalog, _systems, _anchors, _npcs, _spawner, _space, _log) =
            (source, content, scheduler, bus, catalog, systems, anchors, npcs, spawner, space, log);
        _dungeons = catalog.Operations.Where(operation => (families ?? HomefrontRules.Playable).Contains(operation.Family))
            .ToDictionary(operation => operation.DungeonId, operation => dungeons.GetDungeon(operation.DungeonId) is DungeonFound found
                ? found.Dungeon : throw new InvalidOperationException($"the dungeon {operation.DungeonId} of a Homefront operation is not in the catalogue"));
    }

    /// <summary>The radius of each gate type (see <see cref="DungeonWaveDirector.GateRadii"/>).</summary>
    public IReadOnlyDictionary<long, double> GateRadii { get; set; } = new Dictionary<long, double>();

    /// <summary>Pays a pilot in the transaction of the completion. The answer tells the wallet's owner, after the commit.</summary>
    public required Func<NpgsqlConnection, NpgsqlTransaction, HomefrontPayment, CancellationToken, Task<Action?>> PayAsync { get; init; }

    /// <summary>The fleet a pilot is in, or null.</summary>
    public Func<long, CancellationToken, Task<long?>> FleetOfAsync { get; init; } = (_, _) => Task.FromResult<long?>(null);

    /// <summary>Whether the pilot's safety forbids an act that makes a suspect.</summary>
    public Func<long, CancellationToken, Task<bool>> ForbidsSuspectActAsync { get; init; } = (_, _) => Task.FromResult(false);

    /// <summary>Makes the pilot a suspect.</summary>
    public Func<long, int, CancellationToken, Task> FlagSuspectAsync { get; init; } = (_, _, _) => Task.CompletedTask;

    /// <summary>Call it once at start-up, before <see cref="ContentRuntime.AttachAsync"/>.</summary>
    public async Task AttachAsync(CancellationToken cancellationToken = default)
    {
        foreach (var dungeonId in _dungeons.Keys)
        {
            // the director says itself when the objective is done: what it is differs by family
            _content.Define(new ContentDefinition(Kind, DefinitionOf(dungeonId), [new ObjectiveDef("operation", "manual")]) { DurationMs = (long)Lifetime.TotalMilliseconds });
        }
        _scheduler.Register(TickJob, (_, token) => TickAsync(token));
        _scheduler.Register(PopulationJob, FillAsync);
        // One cursor preserves the publication order of health, assistance and destruction.
        _bus.Subscribe(KillSubscriber, [ShipKillmailEvent.Topic, HomefrontChange.Topic], (context, token) =>
            context.Event.Topic == HomefrontChange.Topic ? OnObjectiveChangedAsync(context, token) : OnShipDestroyedAsync(context, token));
        _bus.Subscribe(MiningSubscriber, [Eve.Ships.OreMinedEvent.Topic, Eve.Ships.SalvageWreckedEvent.Topic], (context, token) =>
            context.Event.Topic == Eve.Ships.SalvageWreckedEvent.Topic ? OnSalvagedAsync(context, token) : OnOreMinedAsync(context, token));
        _bus.Subscribe(EndSubscriber, [.. new[] { "completed", "failed", "expired", "abandoned" }.Select(outcome => $"content.{Kind}.{outcome}")], OnEndedAsync);
        await _scheduler.EnsureRecurringAsync(TickJob, "tick", Tick, cancellationToken: cancellationToken);
        await _scheduler.EnsureRecurringAsync(PopulationJob, "fill", Refill, cancellationToken: cancellationToken);
    }

    private static string DefinitionOf(long dungeonId) => $"{Kind}.{dungeonId}";

    // ── in space ─────────────────────────────────────────────────────────────

    /// <summary>The operations of a system (0: of every system).</summary>
    public async Task<IReadOnlyList<(long InstanceId, HomefrontState State)>> ActiveAsync(long solarSystemId, CancellationToken cancellationToken = default) =>
        [.. (solarSystemId > 0 ? await _content.ActiveOfAsync(Kind, solarSystemId, cancellationToken) : await _content.ActiveByKindAsync(Kind, cancellationToken))
            .Where(instance => instance.ExpiresMs is not { } expires || expires > _scheduler.Now).Select(instance => (instance.Id, instance.Data<HomefrontState>()!))];

    /// <summary>The rooms and gates of the operations, for the space that places them.</summary>
    public async Task<IReadOnlyList<DungeonPocket>> PocketsAsync(CancellationToken cancellationToken = default) =>
        [.. (await ActiveAsync(0, cancellationToken)).Where(site => _dungeons.ContainsKey(site.State.DungeonId)).Select(site => new DungeonPocket(site.InstanceId,
            site.State.SolarSystemId, site.State.Origin, LayoutOf(site.State), HomefrontCatalog.ArchetypeId, 0, site.State.DungeonId))];

    private DungeonLayout LayoutOf(HomefrontState state) => DungeonRoomLayout.Build(_dungeons[state.DungeonId], state.Origin, GateRadii);

    /// <summary>Every room of an operation is open from the start (null: the instance is not an operation).</summary>
    public async Task<IReadOnlySet<string>?> OpenRoomsAsync(long instanceId, CancellationToken cancellationToken) =>
        await _content.GetAsync(instanceId, cancellationToken) is { Kind: Kind, State: "active" } instance && instance.Data<HomefrontState>() is { } state
            && _dungeons.TryGetValue(state.DungeonId, out var dungeon) ? dungeon.Rooms.Select(room => room.Key).ToHashSet(StringComparer.Ordinal) : null;

    /// <summary>Starts an operation for each place of the population that has none.</summary>
    private async Task FillAsync(JobContext context, CancellationToken cancellationToken)
    {
        var active = (await _content.ActiveByKindReadOnlyAsync(context.Connection, context.Transaction, Kind, cancellationToken)).Select(instance => instance.Data<HomefrontState>()!).ToList();
        var taken = active.Select(state => (state.DungeonId, state.Slot)).ToHashSet();
        var used = active.Select(state => state.SolarSystemId).ToHashSet();
        foreach (var family in _dungeons.Keys.Select(id => _catalog.Of(id)!).GroupBy(operation => operation.Family))
        {
            var layouts = family.OrderBy(operation => operation.DungeonId).ToList();
            for (var site = 0; site < SitesPerFamily; site++)
            {
                var operation = layouts[site % layouts.Count];
                var slot = site / layouts.Count;
                if (taken.Contains((operation.DungeonId, slot)))
                    continue;
                var candidates = _systems.Systems.Where(system => !used.Contains(system.Id)
                    && HomefrontCatalog.EmpireOf(system.Security, system.FactionId) == (operation.Universal ? Empires[site % Empires.Length] : operation.EmpireFactionId)).ToList();
                if (candidates.Count == 0)
                    continue;
                var seed = $"{Kind}:{operation.DungeonId}:{slot}:{context.NowMs}";
                var system = candidates[(int)(SiteSeed.Hash(seed) % (uint)candidates.Count)];
                var (_, candidate) = SitePlacement.Place(await _anchors.OfAsync(system.Id, cancellationToken), seed);
                var origin = PlaceOnGrid(candidate, _dungeons[operation.DungeonId], operation);
                await _content.StartAsync(context.Connection, context.Transaction, DefinitionOf(operation.DungeonId), system.Id,
                    new HomefrontState { DungeonId = operation.DungeonId, SolarSystemId = system.Id, Origin = origin, Slot = slot }, $"{operation.DungeonId}:{slot}", cancellationToken: cancellationToken);
                used.Add(system.Id);
            }
        }
    }

    internal static double[] PlaceOnGrid(double[] origin, Dungeon dungeon, HomefrontOperation operation)
    {
        // Match the simulation's public grid (visibility::GRID_BOX). A nearby object
        // across a cell boundary is invisible once the pilot drops out of warp.
        const double gridSize = 7_864_320;
        var room = DungeonRoomLayout.Build(dungeon, origin, new Dictionary<long, double>()).Room(operation.RoomKey)!;
        var margin = operation.PocketRadius + 1;
        return origin.Zip(room.Anchor, (coordinate, center) =>
        {
            var lower = Math.Floor(center / gridSize) * gridSize;
            var shifted = Math.Clamp(center, lower + margin, lower + gridSize - margin);
            return coordinate + (shifted - center);
        }).ToArray();
    }

    // ── the gate ─────────────────────────────────────────────────────────────

    /// <summary>Why the pilot may not go through the gate of an operation, or null. An operation is its first pilot's fleet's; in Exordium nobody else may enter.</summary>
    public async Task<string?> RefusalAsync(long instanceId, long characterId, CancellationToken cancellationToken)
    {
        if (await _content.GetAsync(instanceId, cancellationToken) is not { Kind: Kind, State: "active" } instance || instance.Data<HomefrontState>() is not { } state
            || !await IsOutsiderAsync(state, characterId, cancellationToken))
            return null;
        if (RegionOf(state.SolarSystemId) == HomefrontCatalog.ExordiumRegionId)
            return "Another fleet is running this Homefront operation.";
        return await ForbidsSuspectActAsync(characterId, cancellationToken)
            ? "Another fleet is running this Homefront operation. Your safety setting does not allow you to become a suspect by entering it." : null;
    }

    /// <summary>The pilot went through the gate: the first one takes the operation, and one of another fleet becomes a suspect.</summary>
    public async Task EnteredAsync(long instanceId, long characterId, CancellationToken cancellationToken, RoomPlacement? sourceRoom = null)
    {
        HomefrontState state;
        bool claimed;
        await using (var connection = await _source.OpenConnectionAsync(cancellationToken))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken))
        {
            if (await _content.GetForUpdateAsync(connection, transaction, instanceId, cancellationToken) is not { Kind: Kind, State: "active" } instance)
                return;
            state = instance.Data<HomefrontState>()!;
            claimed = state.Claim is null;
            if (claimed)
            {
                state.Claim = new HomefrontClaim(characterId, _scheduler.Now);
                await _content.UpdateDataAsync(connection, transaction, instanceId, state, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
        }

        // A fast gate activation can happen before the first position sample at the entrance.
        // The client completes EnterNextDungeonRoom only after a change to an existing room.
        if (sourceRoom is not null && _catalog.Of(state.DungeonId) is { } operation)
        {
            lock (_inside)
            {
                if (_inside.GetValueOrDefault(characterId)?.InstanceId != instanceId)
                    TellRoom(characterId, instanceId, state, operation, sourceRoom, Py.Dict());
            }
        }
        if (!claimed && await IsOutsiderAsync(state, characterId, cancellationToken))
            await FlagSuspectAsync(characterId, state.SolarSystemId, cancellationToken);
    }

    public void GateArrived(long characterId, DungeonPocket pocket, RoomPlacement source, RoomPlacement destination)
    {
        if (_catalog.Of(pocket.DungeonId) is not { } operation)
            return;
        Inside InRoom(RoomPlacement room, long arrival = 0) =>
            new(pocket.InstanceId, pocket.DungeonId, room.RoomId ?? 0, pocket.SolarSystemId, room.Anchor, operation.PocketRadius, null, arrival);

        lock (_inside)
        {
            if (_inside.GetValueOrDefault(characterId)?.InstanceId != pocket.InstanceId)
                TellRoomChange(characterId, InRoom(source), Py.Dict());
            TellRoomChange(characterId, InRoom(destination, Interlocked.Increment(ref _gateArrivalSequence)), Py.Dict());
        }
    }

    private async Task<bool> IsOutsiderAsync(HomefrontState state, long characterId, CancellationToken cancellationToken) =>
        state.Claim is { } claim && claim.CharacterId != characterId
        && (await FleetOfAsync(claim.CharacterId, cancellationToken) is not { } fleet || await FleetOfAsync(characterId, cancellationToken) != fleet);

    private static readonly int[] Empires = [500_003, 500_001, 500_004, 500_002];

    public int EmpireOf(HomefrontState state)
    {
        var system = _systems.Systems.First(system => system.Id == state.SolarSystemId);
        return HomefrontCatalog.EmpireOf(system.Security, system.FactionId);
    }

    private int RegionOf(int solarSystemId) => _systems.Systems.FirstOrDefault(system => system.Id == solarSystemId)?.RegionId ?? 0;

    /// <summary>The claim when its pilot has left: a pilot of the same fleet who is there takes it over, else the one with the lowest id, else nobody.</summary>
    private async Task<HomefrontClaim?> ClaimOfAsync(HomefrontState state, IReadOnlyList<HomefrontPilot> pilots, IReadOnlyList<long> present, CancellationToken cancellationToken)
    {
        if (state.Claim is { } claim && (present.Contains(claim.CharacterId) || pilots.Any(pilot => pilot.CharacterId == claim.CharacterId && pilot.Position is null)))
            return claim;
        var fleet = state.Claim is { } left ? await FleetOfAsync(left.CharacterId, cancellationToken) : null;
        long? successor = null;
        foreach (var pilot in present.Order())
        {
            successor ??= pilot;
            if (fleet is not null && await FleetOfAsync(pilot, cancellationToken) == fleet)
            {
                successor = pilot;
                break;
            }
        }
        return successor is { } taker ? new HomefrontClaim(taker, _scheduler.Now) : null;
    }

    // ── running ──────────────────────────────────────────────────────────────

    private async Task TickAsync(CancellationToken cancellationToken)
    {
        var gateArrivalSequence = Interlocked.Read(ref _gateArrivalSequence);
        var active = await ActiveAsync(0, cancellationToken);
        var activeIds = active.Select(site => site.InstanceId).ToHashSet();
        var pilotsOf = new Dictionary<int, IReadOnlyList<HomefrontPilot>>();
        foreach (var system in active.Select(site => site.State.SolarSystemId).Concat(_inside.Values.Select(inside => inside.SolarSystemId)).Distinct())
        {
            pilotsOf[system] = _spawner.HasPilotsInSystem(system) ? await _space.PilotsAsync(system, cancellationToken) : [];
        }
        var inside = new HashSet<long>();
        foreach (var (instanceId, seen) in active)
        {
            var pilots = pilotsOf[seen.SolarSystemId];
            if (!_dungeons.ContainsKey(seen.DungeonId) || (pilots.Count == 0 && seen.StartedMs is null && seen.Claim is null))
                continue;
            try
            {
                if (await AdvanceAsync(instanceId, pilots, cancellationToken) is { Outcome: null } state)
                    TellRooms(instanceId, state, pilots, inside, gateArrivalSequence);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                _log?.Invoke($"Homefront operation {instanceId}: {error.Message}");
            }
        }
        foreach (var (characterId, room) in _inside)
        {
            var pilot = pilotsOf.GetValueOrDefault(room.SolarSystemId)?.FirstOrDefault(pilot => pilot.CharacterId == characterId);
            if (room.GateArrival > gateArrivalSequence || inside.Contains(characterId) || (activeIds.Contains(room.InstanceId) && pilot is not null && (pilot.Position is null || IsWithin(pilot.Position, room.Center, room.Radius))))
                continue;
            lock (_inside)
            {
                if (_inside.TryRemove(new KeyValuePair<long, Inside>(characterId, room)) && pilot is not null)
                    _space.Tell(characterId, "OnExitingDungeon", "shipid", new PyInt(room.DungeonId));
            }
        }
    }

    /// <summary>Tells the pilots which room of the operation they have come to, and those in the operation room how the operation stands.</summary>
    private void TellRooms(long instanceId, HomefrontState state, IReadOnlyList<HomefrontPilot> pilots, HashSet<long> inside, long gateArrivalSequence)
    {
        var operation = _catalog.Of(state.DungeonId)!;
        var layout = LayoutOf(state);
        var values = HomefrontValues.Of(state, operation, _scheduler.Now);
        foreach (var pilot in pilots.Where(pilot => pilot.Position is not null))
        {
            if (layout.Rooms.FirstOrDefault(room => IsWithin(pilot.Position!, room.Anchor, operation.PocketRadius)) is not { } room)
                continue;
            inside.Add(pilot.CharacterId);
            lock (_inside)
            {
                if (_inside.GetValueOrDefault(pilot.CharacterId)?.GateArrival > gateArrivalSequence)
                    continue;
                TellRoom(pilot.CharacterId, instanceId, state, operation, room, values);
            }
        }
    }

    private void TellRoom(long characterId, long instanceId, HomefrontState state, HomefrontOperation operation, RoomPlacement room, PyDict values)
    {
        var objectiveRoom = room.Key == operation.RoomKey;
        var now = new Inside(instanceId, state.DungeonId, room.RoomId ?? 0, state.SolarSystemId, room.Anchor, operation.PocketRadius,
            objectiveRoom && state.SiegeUntilMs is not null ? state.Shots : null);
        var before = TellRoomChange(characterId, now, objectiveRoom ? values : Py.Dict());
        if (objectiveRoom && values.Entries.Count > 0)
        {
            // For a known dungeon, the room event updates only dungeon_room_id.
            _space.Tell(characterId, "OnDungeonValues", "charid", new PyInt(now.DungeonId), values);
            if (state.DreadId > 0)
                TellDread(characterId, state, operation, before?.InstanceId == instanceId ? before.SiegeShot : null);
        }
    }

    private Inside? TellRoomChange(long characterId, Inside now, PyDict values)
    {
        var before = _inside.GetValueOrDefault(characterId);
        _inside[characterId] = now with { GateArrival = Math.Max(now.GateArrival, before?.GateArrival ?? 0) };
        if (before?.InstanceId != now.InstanceId || before.RoomId != now.RoomId)
        {
            if (before is not null && before.InstanceId != now.InstanceId)
                _space.Tell(characterId, "OnExitingDungeon", "shipid", new PyInt(before.DungeonId));
            _space.Tell(characterId, "OnEnteringDungeonRoom", "shipid", new PyInt(now.DungeonId), new PyInt(now.RoomId),
                new PyTuple([.. now.Center.Select(value => (PyValue)new PyReal(value))]), new PyInt(now.InstanceId), values);
        }
        return before;
    }

    /// <summary>The dungeon, room, instance and values of the operation the pilot is in, as the client asks for it at a login (null: in none).</summary>
    public async Task<PyValue?> CurrentAsync(long characterId, CancellationToken cancellationToken)
    {
        if (!_inside.TryGetValue(characterId, out var room) || await _content.GetAsync(room.InstanceId, cancellationToken) is not { State: "active" } instance)
            return null;
        var state = instance.Data<HomefrontState>()!;
        return Py.Tuple(new PyInt(room.DungeonId), new PyInt(room.RoomId), new PyInt(room.InstanceId),
            HomefrontValues.Of(state, _catalog.Of(state.DungeonId)!, _scheduler.Now));
    }

    private static bool IsWithin(double[] position, double[] center, double radius)
    {
        var (x, y, z) = (position[0] - center[0], position[1] - center[1], position[2] - center[2]);
        return x * x + y * y + z * z <= radius * radius;
    }

    /// <summary>Moves one operation on. The answer is its state (with its outcome when this ended it), or null when it was over already or another call is at it.</summary>
    private async Task<HomefrontState?> AdvanceAsync(long instanceId, IReadOnlyList<HomefrontPilot> pilots, CancellationToken cancellationToken)
    {
        if (!_busy.TryAdd(instanceId, 0))
            return null;
        try
        {
            var afterCommit = new List<Action>();
            var restoreResources = false;
            HomefrontState state;
            double[] center;
            await using (var connection = await _source.OpenConnectionAsync(cancellationToken))
            await using (var transaction = await connection.BeginTransactionAsync(cancellationToken))
            {
                if (await _content.GetForUpdateAsync(connection, transaction, instanceId, cancellationToken) is not { Kind: Kind, State: "active" } instance)
                    return null;
                state = instance.Data<HomefrontState>()!;
                var operation = _catalog.Of(state.DungeonId)!;
                center = LayoutOf(state).Room(operation.RoomKey)!.Anchor;
                var room = pilots.Where(pilot => pilot.Position is { } at && IsWithin(at, center, operation.PocketRadius)).ToList();
                long[] present = [.. room.Where(pilot => pilot.InShip).Select(pilot => pilot.CharacterId)];
                var claim = state.Claim;
                state.Claim = await ClaimOfAsync(state, pilots, present, cancellationToken);
                if (state.StartedMs is null)
                {
                    if (present.Length == 0 && state.Claim == claim)
                        return state;
                    if (present.Length > 0)
                    {
                        HomefrontRules.Start(state, operation, _scheduler.Now, instanceId);
                        foreach (var array in state.Arrays)
                            array.ItemId = await _space.ReserveIdAsync(cancellationToken);
                        foreach (var node in state.Nodes)
                            node.ItemId = await _space.ReserveIdAsync(cancellationToken);
                        if (operation.Family == HomefrontRules.SalvageResearch)
                        {
                            if (operation.SalvageTargets.Count != HomefrontRules.SalvageGoal)
                                throw new InvalidOperationException("Missing research wreck placements.");
                            state.ResearchWrecks = [.. await _space.CreateResourcesAsync(connection, transaction, state, instanceId, center, operation.SalvageTargets, cancellationToken)];
                        }
                        if (operation.Family is HomefrontRules.EmergencyAid or HomefrontRules.SuspiciousSignal or HomefrontRules.DreadAssault)
                        {
                            state.TargetId = await _space.ReserveIdAsync(cancellationToken);
                            if (operation.Family == HomefrontRules.DreadAssault)
                                state.DreadId = await _space.ReserveIdAsync(cancellationToken);
                        }
                    }
                    if (present.Length > 0 && operation.Family == HomefrontRules.TrafficStop)
                        await AddTrafficAsync(state, operation, cancellationToken);
                    // the operation's own time decides from here on
                    await _content.UpdateDataAndDeadlineAsync(connection, transaction, instanceId, state, present.Length > 0 ? null : instance.ExpiresMs, cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                }
                else
                {
                    // A fixed watermark lets a retry finish even with continuous traffic in other systems.
                    var cutoff = state.LastTickMs + HomefrontRules.MaximumStepMs;
                    var previousPhase = state.Phase;
                    var before = state.ElapsedMs;
                    HomefrontRules.Advance(state, _scheduler.Now, present.Length > 0);
                    if (state.ElapsedMs >= operation.DurationMs && (operation.Family is HomefrontRules.SalvageResearch or HomefrontRules.MetaliminalMeteoroid)
                        && await _bus.HasUnprocessedAsync(connection, transaction, MiningSubscriber,
                            operation.Family == HomefrontRules.SalvageResearch ? Eve.Ships.SalvageWreckedEvent.Topic : Eve.Ships.OreMinedEvent.Topic, cutoff, cancellationToken))
                        return null;
                    if (operation.Family == HomefrontRules.SalvageResearch && state.Nodes.Single() is { UntilMs: > 0, Destroyed: false } post
                        && (_space.DeathPending(post.ItemId) || (!_spawner.IsNpcTracked(state.SolarSystemId, post.ItemId)
                            && await _bus.HasUnprocessedAsync(connection, transaction, KillSubscriber, ShipKillmailEvent.Topic, cutoff, cancellationToken))))
                        return null;
                    if (state.TargetId > 0 && !state.TargetDestroyed)
                    {
                        if (_space.DeathPending(state.TargetId))
                            return null;
                        if (!_spawner.IsNpcTracked(state.SolarSystemId, state.TargetId))
                        {
                            // Do not resurrect a target with a durable destruction awaiting delivery.
                            if (await _bus.HasUnprocessedAsync(connection, transaction, KillSubscriber, ShipKillmailEvent.Topic, cutoff, cancellationToken)
                                || await _bus.HasUnprocessedAsync(connection, transaction, KillSubscriber, HomefrontChange.Topic, cutoff, cancellationToken))
                                return null;
                            if (present.Length > 0 && !state.RestoringTarget)
                                state.ElapsedMs = before;
                            state.RestoringTarget = true;
                        }
                        else
                            state.RestoringTarget = false;
                        HomefrontRules.Progress(state, operation);
                    }
                    if (operation.Family == HomefrontRules.ArtifactRecovery && (state.Phase is "Default" or "Cooldown" or "Wave" or "SuccessEscape")
                        && state.ElapsedMs >= state.PhaseEndMs)
                    {
                        // Settle committed depletion before deciding the wave at its deadline.
                        if (state.Phase == "Wave" && await _bus.HasUnprocessedAsync(connection, transaction, MiningSubscriber,
                            Eve.Ships.OreMinedEvent.Topic, cutoff, cancellationToken))
                            return null;
                        if (HomefrontRules.AdvanceArtifact(state))
                        {
                            if (state.Wave > 1)
                            {
                                var expired = state.Caches.Select(cache => cache.ItemId).Where(id => id > 0).ToArray();
                                if (expired.Length > 0)
                                    await _space.RemoveShipsAsync(expired, cancellationToken);
                                state.Caches.Clear();
                                await _space.RemoveObjectAsync(connection, transaction, state.SolarSystemId, instanceId);
                            }
                            var ids = await _space.CreateResourcesAsync(connection, transaction, state, instanceId, center, operation.Rocks, cancellationToken);
                            state.RockOrder = ids;
                            state.ArtifactRocks = ids.Zip(operation.Rocks).ToDictionary(pair => pair.First, pair => pair.Second.Quantity);
                            var wave = _dungeons[state.DungeonId].Waves.Single(wave => wave.WaveIndex == state.Wave);
                            var composition = _npcs.SelectExact(wave.SpawnQuery!) ?? throw new InvalidOperationException("Unknown artifact wave.");
                            foreach (var entry in composition.Entries)
                                for (var i = 0; i < (int)entry.Weight; i++)
                                    state.Ships.Add(new HomefrontShip { Role = entry.ProfileId });
                        }
                    }
                    if (state.Caches.Count > 0)
                    {
                        foreach (var cache in state.Caches.ToArray())
                        {
                            if (cache.Destroyed)
                            {
                                var wreck = new HomefrontObject(HomefrontRules.WreckType, cache.Offset) { Loot = cache.Loot };
                                await _space.CreateResourcesAsync(connection, transaction, state, instanceId, center, [wreck], cancellationToken);
                                state.Caches.Remove(cache);
                                restoreResources = true;
                            }
                            else if (cache.ItemId == 0)
                                state.Caches[state.Caches.IndexOf(cache)] = cache with { ItemId = await _space.ReserveIdAsync(cancellationToken) };
                            else if (!_spawner.IsNpcTracked(state.SolarSystemId, cache.ItemId)
                                && await _bus.HasUnprocessedAsync(connection, transaction, KillSubscriber, ShipKillmailEvent.Topic, cutoff, cancellationToken))
                                return null;
                        }
                    }
                    if (state.Arrays.Count > 0 && HomefrontRules.OutcomeOf(state, operation) is null)
                    {
                        var step = state.ElapsedMs - before;
                        HomefrontRules.Recharge(state, step);
                        foreach (var support in state.Ships.Where(ship => ship.Role == "batterySupport" && ship.ShipId > 0))
                        {
                            var array = state.Arrays[support.ArrayIndex];
                            if (array.Charge < 1)
                                array.Charge = Math.Min(1, array.Charge + step * await _space.SupportPerSecondAsync(support.ShipId, array.ItemId, cancellationToken) / 1000);
                        }
                    }
                    if (operation.Family == HomefrontRules.TrafficStop && state.Ships.Any(ship => ship.Profile is not null && _space.DeathPending(ship.ShipId)))
                        return null;
                    if (operation.Family == HomefrontRules.TrafficStop
                        && state.Ships.Any(ship => ship.Profile is not null && !_spawner.IsNpcTracked(state.SolarSystemId, ship.ShipId))
                        && (await _bus.HasUnprocessedAsync(connection, transaction, SpaceSessions.NpcDeathSubscriber, SpaceSessions.NpcDeathTopic, cutoff, cancellationToken)
                            || await _bus.HasUnprocessedAsync(connection, transaction, KillSubscriber, ShipKillmailEvent.Topic, cutoff, cancellationToken)))
                        return null;
                    await ForgetLostShipsAsync(connection, transaction, state, pilots.Count > 0, cutoff, cancellationToken);
                    if (operation.Family == HomefrontRules.TrafficStop)
                    {
                        await _space.TrackTrafficAsync(state, center, cancellationToken);
                        if (state.ElapsedMs < operation.DurationMs && state.ElapsedMs >= state.NextArrivalMs)
                            await AddTrafficAsync(state, operation, cancellationToken);
                    }
                    var departedHaulers = new List<long>();
                    var leaving = await HomefrontRules.DepartAsync(state,
                        shipId => !_space.DeathPending(shipId) && _spawner.IsNpcTracked(state.SolarSystemId, shipId),
                        async shipId =>
                        {
                            if (!await _space.TryDepartHaulerAsync(state.SolarSystemId, shipId, cancellationToken))
                                return false;
                            departedHaulers.Add(shipId);
                            return true;
                        });
                    if (departedHaulers.Count > 0)
                        afterCommit.Add(() => _space.ForgetDepartedHaulers(departedHaulers));
                    var othersLeaving = leaving.Except(departedHaulers).ToArray();
                    if (othersLeaving.Length > 0)
                    {
                        if (operation.Family == HomefrontRules.TrafficStop)
                            await _space.RemoveShipsAsync(othersLeaving, cancellationToken);
                        else
                            afterCommit.Add(() => _spawner.Remove(othersLeaving));
                    }
                    if (state.ContainerId > 0)
                    {
                        foreach (var (characterId, quantity) in await _space.TakeFreightAsync(connection, transaction, state.ContainerId, HomefrontRules.FreightTypeId, cancellationToken))
                            HomefrontRules.Delivered(state, characterId, quantity);
                    }
                    var outcome = state.Outcome = HomefrontRules.OutcomeOf(state, operation);
                    var pay = operation.Family == HomefrontRules.ArtifactRecovery
                        ? previousPhase == "Wave" && (state.Phase is "Cooldown" or "SuccessEscape") && outcome is null
                        : outcome == HomefrontRules.Done;
                    if (pay)
                        afterCommit.AddRange(await PayAllAsync(connection, transaction, instanceId, state, operation, present, cancellationToken));
                    await _content.UpdateDataAsync(connection, transaction, instanceId, state, cancellationToken);
                    if (outcome == HomefrontRules.Done)
                        await _content.CompleteAsync(connection, transaction, instanceId, outcome, cancellationToken);
                    else if (outcome is not null)
                        await _content.FailAsync(connection, transaction, instanceId, outcome, cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                    afterCommit.ForEach(act => act());
                    if (outcome is not null)
                        _bus.Wake();
                    // The client sees the result when evacuation starts, before the grid is retired.
                    if (previousPhase is not ("FailureTimeout" or "Drifter") && (outcome is not null || state.Phase is "FailureTimeout" or "Drifter"))
                        TellEnd(state, operation, room);
                    if (outcome is not null)
                        return state;
                }
            }
            if (restoreResources)
                await _space.RestoreResourcesAsync(state.SolarSystemId);
            if (state.ResearchWrecks.Count > 0 && pilots.Count > 0)
                await _space.RestoreResourcesAsync(state.SolarSystemId, state.ResearchWrecks);
            if (state.ArtifactRocks.Count > 0 && pilots.Count > 0)
            {
                // The durable ore can already exist when placement into the simulation has to be retried.
                var remainingRocks = state.ArtifactRocks.Where(rock => rock.Value > 0).Select(rock => rock.Key).ToArray();
                await _space.RestoreResourcesAsync(state.SolarSystemId, remainingRocks);
            }
            if (state.Weather is not null)
                await _space.SyncFieldAsync(instanceId, state, center, pilots, cancellationToken);
            if (state.StartedMs is not null && pilots.Count > 0)
                await PopulateAsync(instanceId, state, cancellationToken);
            return state;
        }
        finally
        {
            _busy.TryRemove(instanceId, out _);
        }
    }

    private async Task AddTrafficAsync(HomefrontState state, HomefrontOperation operation, CancellationToken token)
    {
        var empire = EmpireOf(state).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var profiles = operation.Roles.Single(role => role.Role == empire).Profiles;
        state.Ships.Add(new HomefrontShip
        {
            ShipId = await _space.ReserveIdAsync(token),
            Role = Random.Shared.NextDouble() < 0.35 ? HomefrontRules.Smuggler : HomefrontRules.Civilian,
            Profile = profiles[Random.Shared.Next(profiles.Count)],
            DueMs = state.ElapsedMs,
        });
        state.NextArrivalMs = state.ElapsedMs + Random.Shared.Next(15_000, 25_001);
    }

    /// <summary>A hostile the scene no longer has (it was made anew, or the host was restarted) comes again. A kill that is not settled yet is not lost.</summary>
    private async Task ForgetLostShipsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, HomefrontState state, bool hasScene, long cutoff, CancellationToken cancellationToken)
    {
        var lost = hasScene ? state.Ships.Where(ship => ship.Profile is null && ship.ShipId != 0 && !_spawner.IsNpcTracked(state.SolarSystemId, ship.ShipId)).ToList() : [];
        if (lost.Count == 0
            || await _bus.HasUnprocessedAsync(connection, transaction, SpaceSessions.NpcDeathSubscriber, SpaceSessions.NpcDeathTopic, cutoff, cancellationToken)
            || await _bus.HasUnprocessedAsync(connection, transaction, KillSubscriber, ShipKillmailEvent.Topic, cutoff, cancellationToken))
            return;
        foreach (var ship in lost)
            (ship.ShipId, ship.DueMs) = (0, state.ElapsedMs);
    }

    /// <summary>Brings what the operation lacks in space: the object of its objective and the hostiles that are due.</summary>
    private async Task PopulateAsync(long instanceId, HomefrontState state, CancellationToken cancellationToken)
    {
        var operation = _catalog.Of(state.DungeonId)!;
        var center = LayoutOf(state).Room(operation.RoomKey)!.Anchor;
        if (state.Caches.Count > 0 || operation.Family is HomefrontRules.TrafficStop or HomefrontRules.SalvageResearch || (state.TargetId > 0 && !state.TargetDestroyed) || state.Arrays.Count > 0)
            await _space.PlaceObjectivesAsync(state, operation, center, cancellationToken);
        if (operation.Family == HomefrontRules.MetaliminalMeteoroid && state.RockId == 0)
        {
            var rock = operation.Rocks[state.Rock];
            state.RockId = await _space.PlaceRockAsync(state.SolarSystemId, instanceId, rock.TypeId, rock.Quantity, At(center, rock.Offset));
            await UpdateAsync(instanceId, current => current.RockId = state.RockId, cancellationToken);
        }
        if (operation.Family == HomefrontRules.Raid && state.ContainerId == 0)
        {
            var container = operation.Objectives[0];
            state.ContainerId = await _space.PlaceContainerAsync(state.SolarSystemId, instanceId, container.TypeId, At(center, container.Offset));
            await UpdateAsync(instanceId, current => current.ContainerId = state.ContainerId, cancellationToken);
        }
        if (operation.Family == HomefrontRules.ArtifactRecovery)
        {
            foreach (var group in state.Ships.Where(ship => ship.ShipId == 0).GroupBy(ship => ship.Role))
                await SpawnAsync(instanceId, state, new HomefrontRole(group.Key, group.Count(), [group.Key]), group.Count(), center, cancellationToken);
        }
        foreach (var role in operation.Roles)
        {
            if (role.Role == "batterySupport")
            {
                foreach (var ship in state.Ships.Where(ship => IsDue(ship, role.Role, state.ElapsedMs)))
                    await SpawnAsync(instanceId, state, role, 1, center, cancellationToken, state.Arrays[ship.ArrayIndex].ItemId);
                continue;
            }
            var due = state.Ships.Count(ship => IsDue(ship, role.Role, state.ElapsedMs));
            if (due > 0)
                await SpawnAsync(instanceId, state, role, due, center, cancellationToken);
        }
    }

    private static bool IsDue(HomefrontShip ship, string role, long elapsedMs) => ship.Role == role && ship.ShipId == 0 && ship.DueMs <= elapsedMs;

    private static double[] At(double[] center, double[] offset) => [center[0] + offset[0], center[1] + offset[1], center[2] + offset[2]];

    private async Task SpawnAsync(long instanceId, HomefrontState state, HomefrontRole role, int count, double[] origin, CancellationToken cancellationToken, long arrayId = 0)
    {
        // each hostile is picked from the profiles of its role with equal chance
        var picked = Enumerable.Range(0, count).Select(_ => role.Profiles[Random.Shared.Next(role.Profiles.Count)]).GroupBy(profile => profile).Select(group => $"{group.Key}*{group.Count()}");
        var (selection, refusal) = WaveComposition.Resolve(_npcs, "=" + string.Join(',', picked));
        if (selection is null)
        {
            _log?.Invoke($"Homefront operation {instanceId}: {refusal}");
            return;
        }
        // the ids are kept before the ships are in space, so a kill always finds its ship
        async Task<bool> RegisterAsync(IReadOnlyList<long> shipIds, CancellationToken token)
        {
            var kept = false;
            await UpdateAsync(instanceId, current =>
            {
                var places = current.Ships.Where(ship => IsDue(ship, role.Role, current.ElapsedMs)).Take(shipIds.Count).ToList();
                if (!(kept = places.Count == shipIds.Count))
                    return;
                for (var index = 0; index < places.Count; index++)
                    HomefrontRules.Arrived(current, places[index], shipIds[index]);
            }, token);
            return kept;
        }
        var target = role.Role switch
        {
            "objectiveAttacker" => state.TargetId,
            "focusedNeutralizer" => state.DreadId,
            "batterySupport" => arrayId,
            _ => 0,
        };
        var made = target > 0
            ? await _space.AttackAsync(state.SolarSystemId, target, selection, count, cancellationToken, RegisterAsync)
            : await _spawner.SpawnAsync(state.SolarSystemId, origin, selection, count, cancellationToken, RegisterAsync);
        if (made.Error is not null && !made.SceneUnavailable)
            _log?.Invoke($"Homefront operation {instanceId}: {made.Error}");
    }

    private async Task UpdateAsync(long instanceId, Action<HomefrontState> change, CancellationToken cancellationToken)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (await _content.GetForUpdateAsync(connection, transaction, instanceId, cancellationToken) is not { State: "active" } instance)
            return;
        var state = instance.Data<HomefrontState>()!;
        change(state);
        await _content.UpdateDataAsync(connection, transaction, instanceId, state, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    internal async Task<IReadOnlyList<Action>> PayAllAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long instanceId, HomefrontState state,
        HomefrontOperation operation, IReadOnlyList<long> present, CancellationToken cancellationToken)
    {
        var pilots = HomefrontRules.Recipients(state, operation, present);
        var region = RegionOf(state.SolarSystemId);
        var table = _catalog.RewardOf(operation, region, EmpireOf(state));
        if (operation.Family == HomefrontRules.ArtifactRecovery)
            table = _catalog.WaveReward(table.CorporationId, state.Wave);
        var each = GroupRewards?.ImmediateIsk(table.Id, Eve.Dungeons.Incursions.IncursionBand.HighSec, pilots.Count)
            ?? table.Each(pilots.Count);
        state.Payout = new HomefrontPayout(state.Wave > 0 && region == HomefrontCatalog.ExordiumRegionId ? each / 2 : each, pilots);
        var announcements = new List<Action>();
        if (state.Payout.Each <= 0)
            return announcements;
        foreach (var pilot in pilots.Order())
        {
            if (await PayAsync(connection, transaction, new HomefrontPayment(instanceId, pilot, state.Payout.Each, table.CorporationId, state.SolarSystemId,
                    $"Homefront {operation.Family.Replace('_', ' ')}", _scheduler.Now) { Wave = state.Wave }, cancellationToken) is { } announce)
                announcements.Add(announce);
        }
        return announcements;
    }

    private void TellDread(long pilot, HomefrontState state, HomefrontOperation operation, int? previousShot)
    {
        foreach (var args in HomefrontValues.DreadEffects(state, operation, previousShot, _scheduler.Now))
            _space.Tell(pilot, "OnSpecialFX", "shipID", args);
    }

    private void TellEnd(HomefrontState state, HomefrontOperation operation, IReadOnlyList<HomefrontPilot> room)
    {
        var values = HomefrontValues.Of(state, operation, _scheduler.Now);
        foreach (var pilot in room)
        {
            _space.Tell(pilot.CharacterId, "OnDungeonValues", "charid", new PyInt(operation.DungeonId), values);
            if (state.DreadId > 0 && _inside.TryGetValue(pilot.CharacterId, out var seen) && seen.DungeonId == state.DungeonId)
                TellDread(pilot.CharacterId, state, operation, seen.SiegeShot);
            if (state.Outcome == HomefrontRules.Done || state.Phase == "Drifter")
                _space.Tell(pilot.CharacterId, "OnDungeonCompleted", "charid", new PyInt(operation.DungeonId));
            _space.Tell(pilot.CharacterId, "OnIncomingTransmission", "shipid", HomefrontValues.Transmission(state, operation, pilot.CharacterId), PyBool.False);
        }
    }

    // ── the facts ────────────────────────────────────────────────────────────

    /// <summary>Changes the operation of the system the predicate names, in the transaction of the fact, and looks at it at once after the commit when that may have ended it.</summary>
    private async Task ApplyAsync(EventContext context, int solarSystemId, Func<HomefrontState, bool> isOf, Func<HomefrontState, HomefrontOperation, bool> change, CancellationToken cancellationToken)
    {
        foreach (var (instanceId, seen) in await ActiveAsync(solarSystemId, cancellationToken))
        {
            if (!isOf(seen))
                continue;
            if (await _content.GetForUpdateAsync(context.Connection, context.Transaction, instanceId, cancellationToken) is not { State: "active" } instance)
                return;
            var state = instance.Data<HomefrontState>()!;
            var operation = _catalog.Of(state.DungeonId)!;
            var fieldActive = HomefrontRules.FieldActive(state);
            if (!change(state, operation))
                return;
            await _content.UpdateDataAsync(context.Connection, context.Transaction, instanceId, state, cancellationToken);
            if (HomefrontRules.OutcomeOf(state, operation) is not null || (fieldActive && !HomefrontRules.FieldActive(state)))
                context.AfterCommit(async token => await AdvanceAsync(instanceId, await _space.PilotsAsync(solarSystemId, token), token));
            return;
        }
    }

    /// <summary>What the wreck of a ship holds besides its loot: the freight of a raid's hauler.</summary>
    public async Task<IReadOnlyList<Eve.Ships.WreckContent>> CargoOfAsync(int solarSystemId, long shipId, CancellationToken cancellationToken) =>
        (await ActiveAsync(solarSystemId, cancellationToken)).SelectMany(site => site.State.Ships).FirstOrDefault(ship => ship.ShipId == shipId)?.Role switch
        {
            HomefrontRules.Hauler => [new Eve.Ships.WreckContent(HomefrontRules.FreightTypeId, 1, false)],
            HomefrontRules.Smuggler => [new Eve.Ships.WreckContent(HomefrontRules.Contraband, HomefrontRules.ContrabandUnits, false)],
            _ => [],
        };

    private Task OnShipDestroyedAsync(EventContext context, CancellationToken cancellationToken)
    {
        var death = context.Event.Payload<ShipKillmailEvent>()!;
        return ApplyAsync(context, death.SolarSystemId, state => state.TargetId == death.ShipId || state.Caches.Any(cache => cache.ItemId == death.ShipId) || state.Nodes.Any(node => node.ItemId == death.ShipId)
                || state.Ships.Any(ship => ship.ShipId == death.ShipId),
            (state, operation) => HomefrontRules.Destroyed(state, operation, death.ShipId,
                death.Attackers.Where(attacker => attacker.CharacterId is > 0).Select(attacker => (attacker.CharacterId!.Value, attacker.DamageDone))), cancellationToken);
    }

    public async ValueTask<HackableTarget?> FindNodeAsync(int system, long itemId, CancellationToken token)
    {
        foreach (var (instanceId, state) in await ActiveAsync(system, token))
        {
            var index = state.Nodes.FindIndex(node => node.ItemId == itemId && node.UntilMs <= state.ElapsedMs);
            if (index >= 0)
                return new HackableTarget(itemId, system, state.ResearchWrecks.Count > 0 ? 2 : 1, false, _catalog.Of(state.DungeonId)!.HackTargets[index].TypeId)
                {
                    HomefrontInstanceId = instanceId, PreviousHackUntilMs = state.Nodes[index].UntilMs,
                };
        }
        return null;
    }

    /// <summary>The hacking service already owns the exclusive board. Settle a win once per node generation.</summary>
    public async ValueTask<IReadOnlyList<HackingLootItem>> SettleNodeAsync(HackableTarget target, long pilot, bool won, CancellationToken token)
    {
        if (!won || pilot <= 0 || target.HomefrontInstanceId <= 0)
            return [];
        await UpdateAsync(target.HomefrontInstanceId, state =>
        {
            if (state.Nodes.FirstOrDefault(node => node.ItemId == target.ItemId && node.UntilMs == target.PreviousHackUntilMs) is { } node)
                HomefrontRules.Hack(state, node, pilot);
        }, token);
        await AdvanceAsync(target.HomefrontInstanceId, await _space.PilotsAsync((int)target.SolarSystemId, token), token);
        return [];
    }

    public long? RepairInstance(long source, long target, int system)
    {
        if (source == target || !_inside.TryGetValue(source, out var from) || !_inside.TryGetValue(target, out var to)
            || from.SolarSystemId != system || from.InstanceId != to.InstanceId || from.RoomId != to.RoomId
            || _catalog.Of(from.DungeonId) is not { Universal: true } operation || operation.Family == HomefrontRules.SalvageResearch
            || _dungeons[from.DungeonId].Rooms.Single(room => room.Key == operation.RoomKey).RoomID != from.RoomId)
            return null;
        return from.InstanceId;
    }

    private async Task OnObjectiveChangedAsync(EventContext context, CancellationToken cancellationToken)
    {
        var change = context.Event.Payload<HomefrontChange>()!;
        if (change.RepairInstanceId is { } instanceId)
        {
            if (change.Amount > 0 && double.IsFinite(change.Amount)
                && await _content.GetForUpdateAsync(context.Connection, context.Transaction, instanceId, cancellationToken) is { Kind: Kind, State: "active" } instance)
            {
                var state = instance.Data<HomefrontState>()!;
                HomefrontRules.Repaired(state, _catalog.Of(state.DungeonId)!, change.CharacterId, change.Amount);
                await _content.UpdateDataAsync(context.Connection, context.Transaction, instanceId, state, cancellationToken);
            }
            return;
        }
        await ApplyAsync(context, change.SystemId, state => change.ItemId > 0 && (state.TargetId == change.ItemId || state.DreadId == change.ItemId
                || state.Caches.Any(cache => cache.ItemId == change.ItemId) || state.Arrays.Any(array => array.ItemId == change.ItemId) || state.Ships.Any(ship => ship.Profile is not null && ship.ShipId == change.ItemId)),
            (state, operation) => HomefrontRules.Changed(state, operation, change), cancellationToken);
    }

    private Task OnSalvagedAsync(EventContext context, CancellationToken token)
    {
        var result = context.Event.Payload<Eve.Ships.SalvageWreckedEvent>()!;
        return result.ProductTypeId != Eve.Ships.CharacterShips.ResearchProduct ? Task.CompletedTask
            : ApplyAsync(context, result.SolarSystemId, state => state.ResearchWrecks.Contains(result.WreckId),
                (state, operation) => operation.Family == HomefrontRules.SalvageResearch && HomefrontRules.Salvaged(state, result.WreckId, result.CharacterId), token);
    }

    private Task OnOreMinedAsync(EventContext context, CancellationToken cancellationToken)
    {
        var mined = context.Event.Payload<Eve.Ships.OreMinedEvent>()!;
        return mined.AsteroidId <= 0 ? Task.CompletedTask : ApplyAsync(context, mined.SolarSystemId, state => state.RockId == mined.AsteroidId
            || state.ArtifactRocks.ContainsKey(mined.AsteroidId), (state, operation) =>
        {
            if (operation.Family == HomefrontRules.ArtifactRecovery)
            {
                if (!HomefrontRules.MineArtifact(state, mined.AsteroidId, mined.CharacterId, mined.AsteroidRemaining))
                    return false;
                var index = state.RockOrder.IndexOf(mined.AsteroidId);
                if (mined.AsteroidRemaining == 0 && state.Phase == "Wave" && index >= 0
                    && _space.RollCache(state, mined.AsteroidId, operation.Rocks[index].Offset) is { } cache)
                    state.Caches.Add(cache);
                return true;
            }
            HomefrontRules.Mined(state, mined.CharacterId, mined.AsteroidRemaining);
            return true;
        }, cancellationToken);
    }

    /// <summary>An operation is over, however it ended: its hostiles and its rock or container go, and another operation takes its place.</summary>
    private async Task OnEndedAsync(EventContext context, CancellationToken cancellationToken)
    {
        var instanceId = context.Event.Json().GetProperty("instanceId").GetInt64();
        if (await _content.GetInTransactionAsync(context.Connection, context.Transaction, instanceId, cancellationToken) is not { } instance)
            return;
        var state = instance.Data<HomefrontState>()!;
        if (state.Weather is not null)
        {
            state.Outcome ??= instance.State;
            await _space.SyncFieldAsync(instanceId, state, state.Origin, [], cancellationToken);
        }
        await _space.RemoveObjectAsync(context.Connection, context.Transaction, state.SolarSystemId, instanceId);
        await _scheduler.ScheduleAsync(context.Connection, context.Transaction, new JobSpec(PopulationJob, _scheduler.Now) { Key = "refill" }, cancellationToken);
        // The end has already committed. Retry quiet removals with the subscriber, without creating kills or wrecks.
        await _space.RemoveShipsAsync([.. state.Ships.Select(ship => ship.ShipId).Concat(state.Nodes.Select(node => node.ItemId))
            .Concat(state.Caches.Select(cache => cache.ItemId)).Concat(state.Arrays.Select(array => array.ItemId)).Append(state.DreadId).Append(state.TargetDestroyed ? 0 : state.TargetId).Where(id => id > 0)], cancellationToken);
        context.AfterCommit(_ =>
        {
            _scheduler.Wake();
            return Task.CompletedTask;
        });
    }
}
