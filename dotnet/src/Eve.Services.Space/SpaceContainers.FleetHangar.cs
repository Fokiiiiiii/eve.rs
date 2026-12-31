using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services.Ships;
using Eve.Ships;

namespace Eve.Services.Space;

public sealed partial class SpaceContainers
{
    private async Task<bool> LockMaintenanceBayFittingAsync(Npgsql.NpgsqlConnection connection,
        Npgsql.NpgsqlTransaction transaction, Item ship, CancellationToken cancellationToken)
    {
        if (_space.SessionOfShip(ship.Id) is not { } session || session.CharacterId != ship.OwnerId
            || _space.SolarSystemOf(session) is not { } system || ship.LocationId != system
            || _space.IsCloaked(session)
            || _statics.AttributeId("shipMaintenanceBayCapacity") is not { } capacity)
            return false;

        foreach (var provider in _space.MaintenanceBayShipsInScene(session, capacity))
        {
            if (provider != ship.Id)
            {
                var reply = await _sim.CommandAsync((ulong)session.SessionId, Eve.Space.SimCommands.Measure, [provider], cancellationToken);
                if (!reply.Accepted || reply.Distance is not (>= 0 and <= MaintenanceBayUseRange))
                    continue;
            }
            var hull = provider == ship.Id ? ship : await _items.GetAsync(provider, cancellationToken);
            if (hull is { Flag: CharacterShips.InSpaceFlag } && hull.LocationId == system
                && _statics.Type(hull.TypeId) is { CategoryId: 6 } type && type.Attributes.GetValueOrDefault(capacity) > 0
                && await MayUseMaintenanceBayAsync(ship.OwnerId, hull, cancellationToken, connection, transaction))
                return true;
        }
        return false;
    }

    private async Task<Item?> OpenFleetHangarAsync(ClientSession session, long shipId, CancellationToken token) =>
        (await OpenSharedShipBaysAsync(session, shipId, token, CharacterShips.FleetHangarFlag))?.Ship;

    public async Task<SharedShipBays?> OpenSharedShipBaysAsync(ClientSession session, long shipId, CancellationToken token, int? flag = null)
    {
        if (_shipConfigurations is null || session.CharacterId is not { } character || !_space.IsInSpace(session)
            || _space.SolarSystemOf(session) is not { } system || session.GetInt("shipid") == shipId
            || await _items.GetAsync(shipId, token) is not { Flag: CharacterShips.InSpaceFlag } ship
            || ship.LocationId != system)
            return null;
        await _statics.EnsureTypesAsync([ship.TypeId], token);
        if (_statics.Type(ship.TypeId) is not { CategoryId: 6 } type)
            return null;
        var fleet = flag is null or CharacterShips.FleetHangarFlag
            && _statics.AttributeId("fleetHangarCapacity") is { } fleetCapacity
            && type.Attributes.GetValueOrDefault(fleetCapacity) > 0
            && await MayUseShipBayAsync(character, ship, token, fleetHangar: true);
        var maintenance = flag is null or CharacterShips.ShipMaintenanceBayFlag
            && _statics.AttributeId("shipMaintenanceBayCapacity") is { } maintenanceCapacity
            && type.Attributes.GetValueOrDefault(maintenanceCapacity) > 0
            && await MayUseMaintenanceBayAsync(character, ship, token);
        if (!fleet && !maintenance)
            return null;
        var distance = await MeasureContainerAsync(session, [(double)shipId], token);
        fleet &= distance <= OpenRange;
        maintenance &= distance <= MaintenanceBayUseRange;
        if (!fleet && !maintenance)
            throw MachoErrors.ThrowUserError("NotCloseEnoughToOpen", ("maxdist", new PyInt((int)OpenRange)));
        return new SharedShipBays(ship, fleet, maintenance);
    }

    private async Task<long?> MoveSharedFleetHangarAsync(ClientSession session, long character, long activeShip,
        long sharedShip, bool deposit, IReadOnlyList<long> itemIds, long? quantity, int flag, CancellationToken token)
    {
        if (deposit && flag != CharacterShips.FleetHangarFlag
            || await OpenFleetHangarAsync(session, sharedShip, token) is not { } shared)
            return null;
        switch (await _ships.MoveFleetHangarStacksAsync(character, activeShip, shared, deposit, itemIds, quantity, flag,
            (connection, transaction, hull, ct) => MayUseShipBayAsync(character, hull, ct, connection, transaction, fleetHangar: true),
            token))
        {
            case ShipRefused refused:
                throw ShipErrors.Of(refused, _statics);
            case ShipChanged { Stacks: { } changes } moved:
                var ownerSession = _space.SessionOfShip(sharedShip);
                foreach (var change in changes)
                {
                    ShipNotifications.SendItemChange(session, change, RowOf);
                    if (ownerSession is not null && ownerSession.CharacterId == shared.OwnerId
                        && (change.After.LocationId == sharedShip || change.PreviousLocationId == sharedShip))
                        ShipNotifications.SendItemChange(ownerSession, change, RowOf);
                }
                return moved.ItemId;
            default:
                return null;
        }
    }
}
