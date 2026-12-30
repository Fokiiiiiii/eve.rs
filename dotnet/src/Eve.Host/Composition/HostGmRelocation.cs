using Eve.Services;
using Eve.Services.Slash;
using Eve.Services.Space;
using Eve.Universe;

namespace Eve.Host;

/// <summary>
/// The game master's relocation on this host (<see cref="IGmRelocation"/>): the system names are the solar system catalogue's, the characters are the character
/// store's (<paramref name="characters"/>, by ID or exact name), the pilot's session is the one that is connected, and the move is the space sessions' relocation.
/// </summary>
internal sealed class HostGmRelocation(SpaceSessions space, SolarSystemCatalog systems, StationCatalog stations, IStandingDirectory characters, CharacterSessions sessions) : IGmRelocation
{
    public Task<GmSolarSystem?> FindSolarSystemAsync(string token, CancellationToken cancellationToken)
    {
        var found = int.TryParse(token, out var id)
            ? systems.Get(id)
            : systems.Systems.FirstOrDefault(system => system.Name.Equals(token, StringComparison.OrdinalIgnoreCase));
        return Task.FromResult(found is null ? null : SolarSystem(found));
    }

    private static GmSolarSystem SolarSystem(SolarSystemInfo system)
    {
        if (system.GateX is not { } x || system.GateY is not { } y || system.GateZ is not { } z)
            return new GmSolarSystem(system.Id, system.Name);
        var magnitude = Math.Sqrt(x * x + y * y + z * z);
        var direction = magnitude > 0 ? new[] { x / magnitude, y / magnitude, z / magnitude } : new[] { 1d, 0d, 0d };
        var offset = Math.Max(Math.Max(system.GateRadius, 0) * 0.4, 5_000);
        var position = new[] { x + direction[0] * offset, y + direction[1] * offset, z + direction[2] * offset };
        return new GmSolarSystem(system.Id, system.Name, position, direction, system.GateName ?? $"Stargate {system.Id}");
    }

    public async Task<GmPilot?> FindPilotAsync(string token, CancellationToken cancellationToken)
    {
        if (await characters.FindCharacterAsync(token, cancellationToken) is not { } characterId)
            return null;
        return new GmPilot(characterId, sessions.Of(characterId));
    }

    public async Task<GmDestination?> DestinationNearAsync(ClientSession pilot, CancellationToken cancellationToken)
    {
        if (await space.PilotDestinationAsync(pilot, cancellationToken) is not { } place)
            return null;
        return new GmDestination(place.SolarSystemId, systems.Get(place.SolarSystemId)?.Name ?? place.SolarSystemId.ToString(), place.Position, place.Direction);
    }

    public async Task<GmDestination?> ItemPlaceAsync(ClientSession caller, long itemId, CancellationToken cancellationToken)
    {
        if (await space.ItemPlaceAsync(caller, itemId, cancellationToken) is not { } place)
            return null;
        return new GmDestination(place.SolarSystemId, systems.Get(place.SolarSystemId)?.Name ?? place.SolarSystemId.ToString(), place.Position);
    }

    public async Task<GmDestination?> PlaceOfAsync(ClientSession pilot, CancellationToken cancellationToken)
    {
        if (await space.PilotPlaceAsync(pilot, cancellationToken) is not { } place)
            return null;
        return new GmDestination(place.SolarSystemId, systems.Get(place.SolarSystemId)?.Name ?? place.SolarSystemId.ToString(), place.Position);
    }

    public Task<GmDestination?> StationAsync(long stationId, CancellationToken cancellationToken)
    {
        var station = stations.Get(stationId);
        return Task.FromResult(station is null ? null : new GmDestination(station.SolarSystemId, station.SolarSystemName,
            [station.X, station.Y, station.Z], StationId: station.Id));
    }

    public async Task<GmDestination?> StructureAsync(long structureId, CancellationToken cancellationToken)
    {
        if (space.StructureSolarSystemAsync is not { } systemOf ||
            await systemOf(structureId, cancellationToken) is not { } systemId || systems.Get(systemId) is not { } system ||
            space.StructurePositionAsync is not { } positionOf ||
            await positionOf(structureId, cancellationToken) is not { Count: 3 } position ||
            space.StructureRadiusAsync is not { } radiusOf ||
            await radiusOf(structureId, cancellationToken) is not { } radius)
            return null;
        return new GmDestination(systemId, system.Name, position, StructureId: structureId, StructureRadius: radius);
    }

    public Task<string?> MoveAsync(ClientSession session, GmDestination destination, CancellationToken cancellationToken) =>
        destination.StationId is { } stationId
            ? session.GetInt("shipid") is { } stationShipId
                ? space.RelocateToStationAsync(session, destination.SolarSystemId, stationId, stationShipId, cancellationToken)
                : Task.FromResult<string?>("The session has no active ship.")
            : destination is { StructureId: { } structureId, Position: { } structurePosition, StructureRadius: { } structureRadius }
                ? session.GetInt("shipid") is { } structureShipId
                    ? space.RelocateToStructureAsync(session, destination.SolarSystemId, structureId, structurePosition, structureRadius, structureShipId, cancellationToken)
                    : Task.FromResult<string?>("The session has no active ship.")
                : destination.StructureId is not null
                    ? Task.FromResult<string?>("The structure safe docking position is unavailable.")
                    : space.RelocateAsync(session, destination.SolarSystemId, destination.Position, destination.Direction, cancellationToken);
}
