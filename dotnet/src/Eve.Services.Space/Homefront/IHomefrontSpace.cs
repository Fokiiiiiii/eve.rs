using Eve.Content;
using Eve.Marshal;
using Eve.Npc;
using Eve.Services.Space.Waves;
using Eve.Space;
using Npgsql;

namespace Eve.Services.Space.Homefront;

/// <summary>One applied simulation change, including the effective HP restored or GJ delivered by a pilot.</summary>
public sealed record HomefrontChange(int SystemId, long ItemId, long CharacterId, double Amount, long At, SimCondition? Health)
{
    public const string Topic = "homefront.objective_changed";
    public long? RepairInstanceId { get; init; }
}

/// <param name="Position">Where the ship is, or null while it warps.</param>
/// <param name="InShip">Not in a capsule.</param>
public sealed record HomefrontPilot(long CharacterId, double[]? Position, bool InShip = true);

/// <summary>What the operations ask of the space beside the NPCs (<see cref="Waves.IDungeonNpcSpawner"/>): the pilots, the objects of the objectives and the messages.</summary>
public interface IHomefrontSpace
{
    /// <summary>The pilots in space in the system.</summary>
    Task<IReadOnlyList<HomefrontPilot>> PilotsAsync(int solarSystemId, CancellationToken cancellationToken);

    Task<List<long>> CreateResourcesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, HomefrontState state, long instanceId,
        double[] center, IReadOnlyList<HomefrontObject> objects, CancellationToken token);
    HomefrontCache? RollCache(HomefrontState state, long rock, double[] offset);
    Task SyncFieldAsync(long instanceId, HomefrontState state, double[] center, IReadOnlyList<HomefrontPilot> pilots, CancellationToken token);
    Task RestoreResourcesAsync(int system, IReadOnlyCollection<long>? resourceIds = null);
    bool DeathPending(long itemId);
    Task<bool> HaulerCanWarpAsync(int solarSystemId, long shipId, CancellationToken token);
    Task RemoveShipsAsync(IReadOnlyList<long> ids, CancellationToken token);
    Task<long> ReserveIdAsync(CancellationToken token);
    Task PlaceObjectivesAsync(HomefrontState state, HomefrontOperation operation, double[] center, CancellationToken token);
    Task<DungeonSpawnResult> AttackAsync(int system, long targetId, NpcSelection selection, int amount, CancellationToken token,
        Func<IReadOnlyList<long>, CancellationToken, Task<bool>> register);
    Task TrackTrafficAsync(HomefrontState state, double[] center, CancellationToken token);
    Task<double> SupportPerSecondAsync(long shipId, long arrayId, CancellationToken token);
    Task<double> DrainPerSecondAsync(long shipId, long dreadId, CancellationToken token);

    /// <summary>The rock of an operation, made once: a second call answers the one that is there. 0 when it could not be made.</summary>
    Task<long> PlaceRockAsync(int solarSystemId, long instanceId, int typeId, long quantity, double[] position);

    /// <summary>The container of a raid, made once as the rock is.</summary>
    Task<long> PlaceContainerAsync(int solarSystemId, long instanceId, int typeId, double[] position);

    /// <summary>Takes what pilots have put into the container out of the world. The answer is how much of it each brought.</summary>
    Task<IReadOnlyList<(long CharacterId, long Quantity)>> TakeFreightAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long containerId, int typeId,
        CancellationToken cancellationToken);

    /// <summary>Takes the rock or the container of an operation that is over out of the world, in the transaction of the end.</summary>
    Task RemoveObjectAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, int solarSystemId, long instanceId);

    void Tell(long characterId, string notification, string idType, params PyValue[] arguments);
}

/// <summary>The operations' view of the running space.</summary>
public sealed class HomefrontSpace(SpaceSessions space, SpaceContainers containers, CharacterSessions sessions, Func<AbyssalStaticCatalog> abyssal) : IHomefrontSpace
{
    public async Task<IReadOnlyList<HomefrontPilot>> PilotsAsync(int solarSystemId, CancellationToken cancellationToken)
    {
        var pilots = new List<HomefrontPilot>();
        foreach (var session in space.SessionsInSystem(solarSystemId))
        {
            if (session.CharacterId is not { } characterId || space.ShipIdOf(session) is not { } shipId)
                continue;
            var at = space.IsWarping(session) ? null : await space.PositionOfAsync(session, shipId, cancellationToken);
            pilots.Add(new HomefrontPilot(characterId, at is { } place && place.SolarSystemId == solarSystemId ? [place.X, place.Y, place.Z] : null,
                space.ShipTypeIdOf(session) is { } type && type != Eve.Ships.CharacterShips.CapsuleTypeId));
        }
        return pilots;
    }

    public Task<List<long>> CreateResourcesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, HomefrontState state, long instanceId,
        double[] center, IReadOnlyList<HomefrontObject> objects, CancellationToken token) =>
        containers.CreateOperationResourcesAsync(connection, transaction, state, instanceId, center, objects, token);

    public HomefrontCache? RollCache(HomefrontState state, long rock, double[] offset)
    {
        var key = $"homefront:{rock}";
        if (Sites.SiteSeed.Hash(key) % 4 != 0)
            return null;
        // Room two has an extraction node at all three tiers. Keep its own empty roll.
        var node = abyssal().BuildProceduralArtifacts(HomefrontRules.Stage(state.Wave), state.Weather!, AbyssalGameMode.SoloCruiser, rock, key, 2)
            .Single(entry => entry.Kind == AbyssalArtifactKind.ExtractionNode);
        return new HomefrontCache(0, node.TypeId, offset, [.. node.Loot.Select(item => new Eve.Ships.WreckContent(item.TypeId, item.Count, false))]);
    }

    public Task SyncFieldAsync(long instanceId, HomefrontState state, double[] center, IReadOnlyList<HomefrontPilot> pilots, CancellationToken token)
    {
        var weather = state.Outcome is null && state.Weather is not null
            ? abyssal().WeatherStages.Single(stage => stage.WeatherType == state.Weather && stage.Stage == HomefrontRules.Stage(state.Wave))
            : null;
        return space.SyncHomefrontFieldAsync(instanceId, state, center, weather, HomefrontRules.FieldActive(state), pilots, token);
    }

    public Task RestoreResourcesAsync(int system, IReadOnlyCollection<long>? resourceIds = null) =>
        containers.RestoreAsync(system, resourceIds);

    public bool DeathPending(long itemId) => space.ObjectiveDeathPending(itemId);

    public Task<bool> HaulerCanWarpAsync(int solarSystemId, long shipId, CancellationToken token) =>
        space.HaulerCanWarpAsync(solarSystemId, shipId, token);

    public Task RemoveShipsAsync(IReadOnlyList<long> ids, CancellationToken token) => space.RemoveAsync(ids, token);

    public Task<long> ReserveIdAsync(CancellationToken token) => space.ReserveObjectiveIdAsync(token);

    public Task PlaceObjectivesAsync(HomefrontState state, HomefrontOperation operation, double[] center, CancellationToken token) =>
        space.PlaceObjectivesAsync(state, operation, center, token);

    public Task<DungeonSpawnResult> AttackAsync(int system, long targetId, NpcSelection selection, int amount, CancellationToken token,
        Func<IReadOnlyList<long>, CancellationToken, Task<bool>> register) =>
        space.SpawnDungeonWaveAsync(system, [0, 0, 0], selection, amount, token, register, targetId);

    public Task TrackTrafficAsync(HomefrontState state, double[] center, CancellationToken token) => space.TrackTrafficAsync(state, center, token);

    public Task<double> SupportPerSecondAsync(long shipId, long arrayId, CancellationToken token) => space.SupportPerSecondAsync(shipId, arrayId, token);

    public Task<double> DrainPerSecondAsync(long shipId, long dreadId, CancellationToken token) => space.DrainPerSecondAsync(shipId, dreadId, token);

    public Task<long> PlaceRockAsync(int solarSystemId, long instanceId, int typeId, long quantity, double[] position) =>
        containers.EnsureSiteRockAsync(solarSystemId, instanceId, typeId, quantity, position);

    public Task<long> PlaceContainerAsync(int solarSystemId, long instanceId, int typeId, double[] position) =>
        containers.EnsureMissionContainerAsync(solarSystemId, instanceId, typeId, position);

    public Task<IReadOnlyList<(long CharacterId, long Quantity)>> TakeFreightAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long containerId, int typeId,
        CancellationToken cancellationToken) => containers.TakeDeliveredAsync(connection, transaction, containerId, typeId, cancellationToken);

    public Task RemoveObjectAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, int solarSystemId, long instanceId) =>
        containers.RemoveSiteResourcesAsync(connection, transaction, solarSystemId, instanceId);

    public void Tell(long characterId, string notification, string idType, params PyValue[] arguments) =>
        sessions.Of(characterId)?.SendNotification(notification, idType, arguments);
}
