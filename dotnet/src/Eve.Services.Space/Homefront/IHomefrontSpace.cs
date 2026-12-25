using Eve.Marshal;
using Npgsql;

namespace Eve.Services.Space.Homefront;

/// <param name="Position">Where the ship is, or null while it warps.</param>
/// <param name="InShip">Not in a capsule.</param>
public sealed record HomefrontPilot(long CharacterId, double[]? Position, bool InShip = true);

/// <summary>What the operations ask of the space beside the NPCs (<see cref="Waves.IDungeonNpcSpawner"/>): the pilots, the objects of the objectives and the messages.</summary>
public interface IHomefrontSpace
{
    /// <summary>The pilots in space in the system.</summary>
    Task<IReadOnlyList<HomefrontPilot>> PilotsAsync(int solarSystemId, CancellationToken cancellationToken);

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
public sealed class HomefrontSpace(SpaceSessions space, SpaceContainers containers, CharacterSessions sessions) : IHomefrontSpace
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
