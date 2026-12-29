using Eve.Dogma;
using Eve.Fitting;
using Eve.Inventory;
using Eve.Services;
using Eve.Services.Dogma;
using Eve.Services.Ships;
using Eve.Ships;
using Eve.Structures;
using Npgsql;

namespace Eve.Host;

/// <summary>Validates and commits DogmaIM service-module toggles against the structure, inventory, fitting and fuel stores.</summary>
internal sealed class StructureServiceModuleAuthority(
    NpgsqlDataSource source,
    StructureStore structures,
    StructurePilotStore pilots,
    StructureControlReadModel control,
    PgItemStore items,
    PgModuleStateStore modules,
    DogmaStatic dogma,
    StructureFuel fuel,
    CharacterShips? ships = null)
{
    private const long StationManagerRole = 1L << 11;

    public async ValueTask<StructureServiceModuleToggleResult?> ToggleAsync(
        ClientSession session,
        long boundLocationId,
        long locationId,
        long moduleId,
        bool online,
        CancellationToken cancellationToken)
    {
        if (dogma.CategoryId("Structure") is not { } structureCategory)
            return null;
        var requested = locationId > 0 ? await structures.GetAsync(locationId, cancellationToken) : null;
        var bound = boundLocationId == locationId ? requested
            : boundLocationId > 0 ? await structures.GetAsync(boundLocationId, cancellationToken) : null;
        if (requested is not null || bound is not null)
            await dogma.EnsureTypesAsync(new[] { requested?.TypeId, bound?.TypeId }.OfType<int>().Distinct(), cancellationToken);
        var boundIsStructure = bound is not null && dogma.Type(bound.TypeId)?.CategoryId == structureCategory;
        var requestedIsStructure = requested is not null && dogma.Type(requested.TypeId)?.CategoryId == structureCategory;
        if (!boundIsStructure && !requestedIsStructure)
            return null;

        var controlling = session.GetInt("shipid") == locationId;
        // The client can retain its solar-system Dogma moniker when docking or taking control in that system.
        var boundHere = boundLocationId == locationId || requested is not null
            && boundLocationId == requested.SolarSystemId && session.GetInt("solarsystemid") == boundLocationId;
        if (!boundHere || !requestedIsStructure || moduleId <= 0 || session.GetInt("structureid") != locationId)
            return Refused("DeniedShipChanged");
        if (session.CharacterId is not { } character)
            return Refused("CrpAccessDenied");

        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var record = await structures.GetAsync(connection, transaction, locationId, true, cancellationToken);
        if (record is null || record.Snapshot.DestroyedMs > 0 || record.OwnerCorporationId <= 0
            || (session.GetInt("corpid") ?? session.GetInt("corporationID")) != record.OwnerCorporationId)
            return await RollbackAsync(transaction, Refused("CrpAccessDenied"), cancellationToken);

        if (controlling)
        {
            var pilot = await pilots.GetBySessionAsync(connection, transaction, session.SessionId, cancellationToken, forUpdate: true);
            if (pilot is null || pilot.CharacterId != character || pilot.StructureId != locationId || pilot.SessionId != session.SessionId)
                return await RollbackAsync(transaction, Refused("CrpAccessDenied"), cancellationToken);
        }

        var item = await items.LockAndGetAsync(connection, transaction, moduleId, cancellationToken);
        if (item is null || item.LocationId != locationId
            || item.OwnerId != character && item.OwnerId != record.OwnerCorporationId)
            return await RollbackAsync(transaction, Refused("DeniedShipChanged"), cancellationToken);

        if (Slots.FamilyOfFlag(item.Flag) is SlotFamily.High or SlotFamily.Medium or SlotFamily.Low)
        {
            if (!controlling || ships is null || item.OwnerId != record.OwnerCorporationId
                || await ships.LoadAsync(character, cancellationToken) is not { } personal
                || await control.DogmaAsync(session, personal, cancellationToken) is not { } snapshot)
                return await RollbackAsync(transaction, Refused("DeniedShipChanged"), cancellationToken);
            switch (await ships.SetOnlineWithSnapshotAsync(connection, transaction, snapshot, moduleId, online, cancellationToken))
            {
                case ShipChanged changed:
                    await transaction.CommitAsync(cancellationToken);
                    return new StructureServiceModuleToggleResult(null, changed.Events, RefreshFitting: true);
                case ShipRefused refused:
                    throw ShipErrors.Of(refused, dogma);
                default:
                    return await RollbackAsync(transaction, Refused("DeniedShipChanged"), cancellationToken);
            }
        }

        var serviceIds = fuel.ServicesOfModule(item.TypeId);
        if (Slots.FamilyOfFlag(item.Flag) != SlotFamily.Service || serviceIds.Count == 0 || session.DockedLocationId != locationId)
            return await RollbackAsync(transaction, Refused("DeniedShipChanged"), cancellationToken);
        if (!await control.CanManageDockedServicesAsync(session, locationId, cancellationToken))
            return await RollbackAsync(transaction, Refused("CrpAccessDenied"), cancellationToken);

        var previous = await modules.StateAsync(connection, transaction, moduleId, cancellationToken);
        var wasOnline = previous >= ItemState.Online;
        var roles = session.GetInt("corprole") ?? session.GetInt("corpRole") ?? session.GetInt("rolesAtAll") ?? 0;
        if (!online && wasOnline && (item.OwnerId != record.OwnerCorporationId || (roles & StationManagerRole) != StationManagerRole))
            return await RollbackAsync(transaction, Refused("CrpAccessDenied"), cancellationToken);

        var outcome = online
            ? await fuel.OnlineModuleAsync(connection, transaction, locationId, moduleId, item.TypeId, serviceIds, cancellationToken)
            : await fuel.OfflineModuleAsync(connection, transaction, locationId, moduleId, cancellationToken);
        if (outcome == StructureServiceModuleOutcome.Disabled)
            return await RollbackAsync(transaction, new StructureServiceModuleToggleResult(null, []), cancellationToken);
        if (outcome == StructureServiceModuleOutcome.NotEnoughFuel)
            return await RollbackAsync(transaction, Refused("NotEnoughFuel"), cancellationToken);
        if (outcome is StructureServiceModuleOutcome.NoStructure or StructureServiceModuleOutcome.UnknownService)
            return await RollbackAsync(transaction, Refused("DeniedShipChanged"), cancellationToken);

        await modules.SetAsync(connection, transaction, moduleId, online ? ItemState.Online : ItemState.Offline, cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        var events = new List<DogmaEvent>();
        if (wasOnline != online && dogma.AttributeId("isOnline") is { } isOnlineAttribute)
            events.Add(new AttributeChanged(moduleId, isOnlineAttribute, wasOnline ? 1 : 0, online ? 1 : 0));
        events.Add(new EffectChanged(moduleId, 16, online));
        return new StructureServiceModuleToggleResult(null, events);
    }

    private static StructureServiceModuleToggleResult Refused(string error) => new(error, []);

    private static async ValueTask<StructureServiceModuleToggleResult> RollbackAsync(
        NpgsqlTransaction transaction,
        StructureServiceModuleToggleResult result,
        CancellationToken cancellationToken)
    {
        await transaction.RollbackAsync(cancellationToken);
        return result;
    }
}
