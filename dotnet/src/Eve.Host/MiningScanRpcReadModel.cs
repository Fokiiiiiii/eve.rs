using Eve.Dogma;
using Eve.Inventory;
using Eve.Services;
using Eve.Services.Core;
using Eve.Services.Space;
using Eve.Ships;

namespace Eve.Host;

/// <summary>Reads the quantities visible to the ship's integrated mining scanner.</summary>
public sealed class MiningScanRpcReadModel(
    SpaceSessions space,
    PgItemStore items,
    PgSpaceItemStore spaceItems,
    DogmaStatic statics)
{
    // V24.02 mining_util.py and mining_const.py: the integrated scanner uses the hull and fitting attributes and a 250 km wave.
    private const int IntegratedMiningScanner = 5978;
    private const int MiningScannerUpgrade = 5979;
    private const double ScanDistanceMeters = 250_000;

    public async ValueTask<IReadOnlyList<MiningScanResult>?> ReadAsync(
        ClientSession session,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!space.IsInSpace(session) || space.IsWarping(session) ||
            space.SolarSystemOf(session) is not int systemId || systemId <= 0 ||
            space.ShipIdOf(session) is not long shipId || shipId <= 0 ||
            session.GetInt("shipid") != shipId ||
            await space.ScanFittingAsync(session, shipId, cancellationToken).ConfigureAwait(false) is not { } fitting ||
            !ReportsQuantities(fitting.World, shipId) ||
            await space.PositionOfAsync(session, shipId, cancellationToken).ConfigureAwait(false) is not { } origin ||
            origin.SolarSystemId != systemId)
            return null;

        var inSpace = await spaceItems.InSystemAsync(systemId, cancellationToken).ConfigureAwait(false);
        var nearby = inSpace.Where(candidate => candidate.Position.Count >= 3 &&
            IsInRange(ScanDistance(origin, candidate.Position[0], candidate.Position[1], candidate.Position[2], candidate.Radius)))
            .ToArray();
        if (nearby.Length == 0)
            return [];

        var stored = await items.GetManyAsync(nearby.Select(candidate => candidate.ItemId), cancellationToken).ConfigureAwait(false);
        var live = stored.Where(item => item.LocationId == systemId && item.Flag == ItemFlags.InSpace && item.Quantity > 0)
            .ToDictionary(item => item.Id);
        await statics.EnsureTypesAsync(live.Values.Select(item => item.TypeId).Distinct().ToArray(), cancellationToken)
            .ConfigureAwait(false);

        var results = new List<MiningScanResult>();
        foreach (var candidate in nearby)
        {
            if (!live.TryGetValue(candidate.ItemId, out var item) ||
                statics.Type(item.TypeId) is not { } type || !MiningTargets.IsMineable(statics, type) ||
                await space.PositionOfAsync(session, item.Id, cancellationToken).ConfigureAwait(false) is not { } current ||
                current.SolarSystemId != systemId)
                continue;

            var distance = ScanDistance(origin, current.X, current.Y, current.Z, current.Radius ?? candidate.Radius);
            if (!IsInRange(distance))
                continue;

            int? yieldTypeId = MiningTargets.IsGasCloud(statics, type)
                ? await statics.GasYieldTypeAsync(item.TypeId, cancellationToken).ConfigureAwait(false)
                : item.TypeId;
            if (yieldTypeId is > 0)
                results.Add(new(item.Id, yieldTypeId.Value, item.Quantity, distance));
        }

        return !space.IsInSpace(session) || space.IsWarping(session) ||
            space.ShipIdOf(session) != shipId || space.SolarSystemOf(session) != systemId ? null : results;
    }

    private static bool ReportsQuantities(DogmaWorld world, long shipId) =>
        world.Get(shipId, IntegratedMiningScanner) > 0 && world.Get(shipId, MiningScannerUpgrade) >= 1;

    private static bool IsInRange(double distance) => distance <= ScanDistanceMeters;

    // The client measures where the wave clears the far edge of the rock (asteroid_scanning_service.py).
    private static double ScanDistance(WarpCoordinates origin, double x, double y, double z, double radius)
    {
        var dx = origin.X - x;
        var dy = origin.Y - y;
        var dz = origin.Z - z;
        return Math.Sqrt(dx * dx + dy * dy + dz * dz) + Math.Max(0, radius);
    }
}
