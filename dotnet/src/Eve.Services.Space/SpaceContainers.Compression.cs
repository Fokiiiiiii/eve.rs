using Eve.Inventory;
using Eve.Marshal;
using Eve.Space;

namespace Eve.Services.Space;

/// <summary>A ship in space that runs a compressor: its pilot, system, radius and the SDE type lists it compresses, each with the metres it reaches.</summary>
public sealed record CompressionFacility(long CharacterId, int SolarSystemId, double Radius, IReadOnlyDictionary<int, int> TypeLists);

/// <summary>What <c>inSpaceCompressionMgr.CompressItemInSpace</c> answers: the stack that was compressed and the stack it became (the client's six values).</summary>
public sealed record InSpaceCompression(long SourceItemId, int SourceTypeId, long SourceQuantity, long OutputItemId, int OutputTypeId, long OutputQuantity);

public sealed partial class SpaceContainers
{
    /// <summary>
    /// Compresses a stack in the active ship at a compatible compressor on that ship or on a fleet member within range.
    /// Returns null when the item cannot be compressed. On success the pilot is notified after the inventory transaction commits.
    /// </summary>
    public async Task<InSpaceCompression?> CompressInSpaceAsync(ClientSession session, Item item, long facilityShipId, CancellationToken cancellationToken)
    {
        if (session.CharacterId is not { } characterId || !_space.IsInSpace(session) || _space.ShipIdOf(session) is not { } shipId
            || _space.SolarSystemOf(session) is not { } system)
        {
            return null;
        }
        if (_space.IsTethered(session)) return null;
        await _statics.EnsureTypesAsync([item.TypeId], cancellationToken);
        if (await _statics.CompressedTypeOfAsync(item.TypeId, cancellationToken) is not { } compressedTypeId)
        {
            return null;
        }
        if (await _space.CompressionFacilityOfAsync(facilityShipId, cancellationToken) is not { } facility || facility.SolarSystemId != system)
        {
            return null;
        }
        var own = facilityShipId == shipId;
        if (!own && !await InOneFleetAsync(characterId, facility.CharacterId, cancellationToken))
        {
            return null;
        }
        var reach = 0;
        foreach (var (listId, range) in facility.TypeLists)
        {
            if (await _statics.TypeListNamesAsync(listId, item.TypeId, cancellationToken))
            {
                reach = Math.Max(reach, range);
            }
        }
        if (reach <= 0)
        {
            return null;
        }
        if (!own)
        {
            if (await SurfaceDistanceToShipAsync(session, characterId, shipId, facility, facilityShipId, cancellationToken) is not { } distance)
            {
                return null;
            }
            if (distance > reach)
            {
                return null;
            }
        }

        var commit = await _ships.CompressAsync(characterId, shipId, system, item.Id, compressedTypeId, cancellationToken);
        if (!commit.Accepted)
        {
            return null;
        }
        if (commit.Change is { } change)
        {
            try
            {
                await _statics.EnsureTypesAsync([.. (change.Stacks ?? []).Select(stack => stack.After.TypeId).Distinct()], cancellationToken);
                Eve.Services.Ships.ShipNotifications.Send(session, characterId, change, RowOf, Py.FileTimeFromUnixMs(_nowUnixMs()));
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                _log?.Invoke($"the compression of item {item.Id} was saved but its item notification failed: {error.Message}");
            }
        }
        return new InSpaceCompression(commit.SourceItemId, commit.SourceTypeId, commit.SourceQuantity, commit.OutputItemId, commit.OutputTypeId, commit.OutputQuantity);
    }

    /// <summary>Whether two different pilots are in one fleet (the fleet of each, equal and not none).</summary>
    private async Task<bool> InOneFleetAsync(long first, long second, CancellationToken cancellationToken) =>
        first != second && _space.FleetIdOfAsync is { } fleetOf
        && await fleetOf(first, cancellationToken) is { } firstFleet && await fleetOf(second, cancellationToken) is { } secondFleet && firstFleet == secondFleet;

    /// <summary>
    /// The metres between the surface of the pilot's ship and the surface of another ship (the client measures the same, <c>GetSurfaceDist</c>): the simulation gives
    /// the position of each ball, and the two radii come off the distance between the centres. Null when the simulation does not have either ship in the scene.
    /// </summary>
    private async Task<double?> SurfaceDistanceToShipAsync(ClientSession session, long characterId, long shipId, CompressionFacility facility, long facilityShipId, CancellationToken cancellationToken)
    {
        if (await _space.PositionOfAsync(session, shipId, cancellationToken) is not { } own
            || await _space.PositionOfAsync(session, facilityShipId, cancellationToken) is not { } other)
        {
            return null;
        }
        var centres = Math.Sqrt(Math.Pow(own.X - other.X, 2) + Math.Pow(own.Y - other.Y, 2) + Math.Pow(own.Z - other.Z, 2));
        var ownRadius = await _ships.LoadAsync(characterId, cancellationToken) is { } snapshot && snapshot.Ship.Id == shipId ? snapshot.World.Get(shipId, SimShips.Radius) : 0d;
        return Math.Max(0d, centres - Math.Max(0d, ownRadius) - Math.Max(0d, facility.Radius));
    }

}
