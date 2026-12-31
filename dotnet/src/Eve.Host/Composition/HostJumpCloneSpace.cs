using Eve.Dogma;
using Eve.Inventory;
using Eve.Services;
using Eve.Services.Core;
using Eve.Services.Space;
using Eve.Services.Space.Pochven;
using Eve.Ships;
using Eve.Universe;

namespace Eve.Host;

/// <summary>
/// The space side of the jump clone installs: the pilot's active ship and its Clone Vat Bay (the fittings and the hull's dogma), the
/// distance of two ships in the scene, the online sessions, and the structures' clone bays.
/// </summary>
internal sealed class HostJumpCloneSpace(SpaceSessions? space, CharacterShips ships, DogmaStatic dogma, CharacterSessions sessions,
    Func<long, long, CancellationToken, ValueTask<StructureCloneBay?>> structureBay, PgItemStore items,
    StationCatalog stations, Func<long, CancellationToken, ValueTask<Eve.Structures.StructureRecord?>> structureOf) : IJumpCloneSpace
{

    private const int CloneVatBayI = 23735;

    /// <summary>The SDE attributes of a hull: maxJumpClones (979), canReceiveCloneJumps (982) and maxOperationalDistance (715).</summary>
    private const int MaxJumpClonesAttribute = 979, CanReceiveCloneJumpsAttribute = 982, MaxOperationalDistanceAttribute = 715;

    public async ValueTask<ShipCloneBay?> ActiveShipAsync(ClientSession session, CancellationToken cancellationToken)
    {
        var shipId = (long?)session.GetInt("shipid") ?? 0;
        if (session.CharacterId is not { } characterId || shipId <= 0)
            return null;
        if (await ships.LoadAsync(characterId, cancellationToken) is not { } snapshot || snapshot.Ship.Id != shipId)
            return null;
        if (space is not null)
            await space.PrepareFlownShipDogmaAsync(session, snapshot, cancellationToken);
        return CloneBayOf(snapshot, dogma.Type(snapshot.Ship.TypeId));
    }

    public async ValueTask<long?> ActiveShipIdAsync(ClientSession session, CancellationToken cancellationToken) =>
        session.CharacterId is { } characterId && session.GetInt("shipid") is > 0 and var shipId &&
        await ships.ShipTypeOfAsync(characterId, shipId, cancellationToken) is not null ? shipId : null;

    internal static ShipCloneBay CloneBayOf(ShipSnapshot snapshot, TypeDef? hull)
    {
        return new ShipCloneBay(
            snapshot.Ship.Id,
            hull?.Attributes.GetValueOrDefault(CanReceiveCloneJumpsAttribute) > 0,
            snapshot.Fitted.Any(module => module.TypeId == CloneVatBayI && snapshot.StateOf(module.Id) >= ItemState.Online),
            (int)Math.Max(0, snapshot.World.Get(snapshot.Ship.Id, MaxJumpClonesAttribute)),
            hull?.Attributes.GetValueOrDefault(MaxOperationalDistanceAttribute) ?? 0);
    }

    public async ValueTask<double?> DistanceAsync(ClientSession first, long firstShipId, ClientSession second, long secondShipId, CancellationToken cancellationToken)
    {
        // no space scene on this server: no ship is in space
        if (space is null || await space.PositionOfAsync(first, firstShipId, cancellationToken) is not { } at)
            return null;
        return await space.PositionOfAsync(second, secondShipId, cancellationToken) is { } other ? SurfaceDistance(at, other) : null;
    }

    internal static double? SurfaceDistance(WarpCoordinates at, WarpCoordinates other)
    {
        if (at.SolarSystemId != other.SolarSystemId)
            return null;
        var (dx, dy, dz) = (at.X - other.X, at.Y - other.Y, at.Z - other.Z);
        return Math.Max(0, Math.Sqrt(dx * dx + dy * dy + dz * dz) - Math.Max(0, at.Radius ?? 0) - Math.Max(0, other.Radius ?? 0));
    }

    public ClientSession? SessionOf(long characterId) => sessions.Of(characterId);
    public ClientSession? PilotOf(long shipId) => sessions.PilotOf(shipId);

    public async ValueTask<ShipCloneDestination?> ShipDestinationAsync(long shipId, CancellationToken cancellationToken)
    {
        if (space is null || await items.GetAsync(shipId, cancellationToken) is not { } ship ||
            ship.Flag != CharacterShips.InSpaceFlag ||
            sessions.Of(ship.OwnerId) is not { } pilot || (long?)pilot.GetInt("shipid") != shipId ||
            !space.IsInSpace(pilot) || space.SolarSystemOf(pilot) is not { } system || ship.LocationId != system)
            return null;

        await dogma.EnsureTypesAsync([ship.TypeId], cancellationToken);
        if (dogma.Type(ship.TypeId) is not { CategoryId: 6 } hull ||
            hull.Attributes.GetValueOrDefault(CanReceiveCloneJumpsAttribute) <= 0 || !space.IsCloneVatAccepting(pilot, shipId) ||
            await space.PositionOfAsync(pilot, shipId, cancellationToken) is not { } pose || pose.SolarSystemId != system ||
            !space.IsCloneVatAccepting(pilot, shipId) ||
            pose.Direction is not { Count: 3 } direction || pose.Radius is not { } radius || radius < 0)
            return null;

        return new ShipCloneDestination(shipId, system, [pose.X, pose.Y, pose.Z], direction, radius);
    }

    public Task<string?> RelocateForCloneJumpAsync(ClientSession session, ShipCloneDestination destination,
        IReadOnlyList<double> position, IReadOnlyList<double> direction,
        Func<CancellationToken, ValueTask<string?>> settle, CancellationToken cancellationToken) =>
        space is null
            ? Task.FromResult<string?>("Space is not available right now. Try again in a moment.")
            : space.RelocateForCloneJumpAsync(session, destination.SolarSystemId, position, direction, settle, cancellationToken);

    public ValueTask<StructureCloneBay?> StructureBayAsync(long characterId, long structureId, CancellationToken cancellationToken) =>
        structureBay(characterId, structureId, cancellationToken);

    public async ValueTask<string> StructureNameAsync(long structureId, CancellationToken cancellationToken) =>
        await structureOf(structureId, cancellationToken) is { Name.Length: > 0 } structure ? structure.Name : structureId.ToString();

    public async ValueTask<bool> IsInPochvenAsync(JumpCloneRecord clone, CancellationToken cancellationToken)
    {
        if (clone.LocationKind == "station")
            return stations.Get(clone.LocationId) is { } station && PochvenRules.IsPochvenRegion(station.RegionId);
        var system = clone.LocationKind == "structure"
            ? (await structureOf(clone.LocationId, cancellationToken))?.SolarSystemId
            : (await items.GetAsync(clone.LocationId, cancellationToken))?.LocationId;
        return system is > 0 and <= int.MaxValue && space?.RegionOfSystem((int)system) is { } region && PochvenRules.IsPochvenRegion(region);
    }
}
