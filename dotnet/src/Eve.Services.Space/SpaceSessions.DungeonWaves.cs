using Eve.Npc;
using Eve.Services.Space.Waves;
using Eve.Space;

namespace Eve.Services.Space;

/// <summary>The NPCs of the dungeon waves (<see cref="DungeonWaveDirector"/>): made with the same roll and the same spawn as the NPCs of <c>/npc</c>, and taken out of space.</summary>
public sealed partial class SpaceSessions
{
    /// <summary>
    /// Makes the NPCs of one wave beside <paramref name="origin"/> in the system: the selection rolled for <paramref name="amount"/> hulls that can be hurt, each spawned with the
    /// authority's profile and armament (<see cref="SpawnGroupAsync"/>). A refusal by the simulation stops the batch; the answer lists what was made.
    /// </summary>
    public async Task<DungeonSpawnResult> SpawnDungeonWaveAsync(int solarSystemId, double[] origin, NpcSelection selection, int amount, CancellationToken cancellationToken,
        Func<IReadOnlyList<long>, CancellationToken, Task<bool>>? register = null, long objectiveId = 0)
    {
        if (Npcs is not { } selector)
        {
            return new DungeonSpawnResult([], "the host has no NPC authority");
        }
        if (!HasPilotsIn(solarSystemId))
        {
            return new DungeonSpawnResult([], "NO_SCENE", SceneUnavailable: true);
        }
        await EnsureNpcTypesAsync(selection.ShipTypes, cancellationToken);
        var plan = selector.Roll(selection, amount, type => NpcHull.HasHitPoints(_statics.Type(type)), Random.Shared.NextDouble);
        if (!plan.Succeeded)
        {
            return new DungeonSpawnResult([], $"the NPCs of '{selection.Name}' could not be rolled: {plan.Error}");
        }
        IReadOnlyList<long>? reservedIds = null;
        if (register is not null)
        {
            reservedIds = _bounties is { } npcStore
                ? await npcStore.ReserveNpcShipIdsAsync(plan.Profiles.Count, cancellationToken)
                : Enumerable.Range(0, plan.Profiles.Count).Select(_ => NpcIdBase + Interlocked.Increment(ref _npcs)).ToArray();
            if (!await register(reservedIds, cancellationToken))
                return new DungeonSpawnResult([], null);
        }
        var ships = new List<long>();
        var sceneUnavailable = false;
        try
        {
            await SpawnGroupAsync(plan.Profiles, new SpawnAnchor(solarSystemId, objectiveId, origin), cancellationToken,
                // The fixed-target behavior follows its anchor ship and never switches to a pilot.
                behavior: objectiveId == 0 ? NpcBehavior : _npcShips.GetValueOrDefault(objectiveId)?.Objective == "homefront array"
                    ? "homefront support" : "concord response",
                aggressionRangeOverride: objectiveId == 0 ? 0 : 250_000,
                shipIds: ships, sceneUnavailable: () => sceneUnavailable = true, reservedShipIds: reservedIds);
            return new DungeonSpawnResult(ships, sceneUnavailable ? "NO_SCENE" : null, sceneUnavailable);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return new DungeonSpawnResult(ships, error.Message, sceneUnavailable);
        }
    }

    /// <summary>Whether the character is in space in the solar system (a pilot that docked, jumped away or logged off is not).</summary>
    public bool IsPilotInSystem(long characterId, int solarSystemId) =>
        _pilots.Values.Any(pilot => pilot.CharacterId == characterId && pilot.SolarSystemId == solarSystemId);

    /// <summary>The sessions of the pilots in space in the solar system (a complex's presence reads each one's current dungeon).</summary>
    public IReadOnlyList<ClientSession> SessionsInSystem(int solarSystemId) =>
        _pilots.Values.Where(pilot => pilot.SolarSystemId == solarSystemId).Select(pilot => pilot.Session).ToArray();

    public async Task<IReadOnlyList<(long FactionId, double[] Position)>> DungeonNpcPositionsAsync(
        int solarSystemId, IReadOnlyList<long> shipIds, CancellationToken cancellationToken)
    {
        var result = new List<(long, double[])>();
        var observer = _pilots.Values.FirstOrDefault(pilot =>
            !pilot.Session.IsClosed && IsInPublicSystem(pilot.Session, solarSystemId));
        if (observer is null)
            return result;
        foreach (long shipId in shipIds)
        {
            if (_npcShips.TryGetValue(shipId, out var npc) && npc.SolarSystemId == solarSystemId &&
                npc.Profile is { FactionId: > 0 } profile &&
                await PositionOfAsync(observer.Session, shipId, cancellationToken) is { } at && at.SolarSystemId == solarSystemId)
                result.Add((profile.FactionId, [at.X, at.Y, at.Z]));
        }
        return result;
    }

    internal void WatchDungeonAttack(long shipId, Func<Task> attacked) => _firstAttacks[shipId] = attacked;

    internal async Task<bool> IsNearRoomAsync(long owner, int systemId, double[] point, double meters, CancellationToken token)
    {
        foreach (var pilot in _pilots.Values)
            if ((owner == DungeonWaveDirector.NoPilotOwner || pilot.CharacterId == owner) && pilot.SolarSystemId == systemId
                && await PositionOfAsync(pilot.Session, pilot.ShipId, token) is { } at && at.SolarSystemId == systemId
                && Math.Pow(at.X - point[0], 2) + Math.Pow(at.Y - point[1], 2) + Math.Pow(at.Z - point[2], 2) <= meters * meters)
                return true;
        return false;
    }

    public bool IsDungeonNpcTracked(int solarSystemId, long shipId) =>
        (_npcShips.TryGetValue(shipId, out var npc) && npc.SolarSystemId == solarSystemId) || _pendingNpcKills.ContainsKey(shipId) ||
        (_departedHomefrontHaulers.TryGetValue(shipId, out var departedFrom) && departedFrom == solarSystemId);

    /// <summary>
    /// Takes NPCs out of space. The host forgets them first, so their death is not announced as a kill; the simulation destroys them (it has no other way to take a ship out).
    /// </summary>
    public void RemoveDungeonNpcs(IReadOnlyList<long> shipIds)
    {
        foreach (var shipId in shipIds)
        {
            _firstAttacks.TryRemove(shipId, out _);
            _npcShips.TryRemove(shipId, out _);
            try
            {
                _sim.Destroy(shipId, new SimCredit(0, 0, 0, 0));
            }
            catch (SimUnavailableException error)
            {
                _log?.Invoke($"dungeon NPC {shipId} could not be taken out: {error.Message}");
            }
        }
    }
}

/// <summary>The space as the dungeon waves see it (<see cref="IDungeonNpcSpawner"/>).</summary>
public sealed class SpaceDungeonNpcs(SpaceSessions space) : IDungeonNpcSpawner, IDungeonRoomActivity
{
    public Task<bool> IsNearAsync(long owner, int systemId, double[] point, double meters, CancellationToken token) =>
        space.IsNearRoomAsync(owner, systemId, point, meters, token);

    public void WatchAttack(long shipId, Func<Task> attacked) => space.WatchDungeonAttack(shipId, attacked);

    public Task<DungeonSpawnResult> SpawnAsync(int solarSystemId, double[] origin, NpcSelection selection, int amount, CancellationToken cancellationToken,
        Func<IReadOnlyList<long>, CancellationToken, Task<bool>>? register = null) =>
        space.SpawnDungeonWaveAsync(solarSystemId, origin, selection, amount, cancellationToken, register);

    public bool HasPilotsInSystem(int solarSystemId) => space.HasPilotsIn(solarSystemId);

    public bool IsPilotInSystem(long characterId, int solarSystemId) => space.IsPilotInSystem(characterId, solarSystemId);

    public bool IsNpcTracked(int solarSystemId, long shipId) => space.IsDungeonNpcTracked(solarSystemId, shipId);

    public void Remove(IReadOnlyList<long> shipIds) => space.RemoveDungeonNpcs(shipIds);
}
