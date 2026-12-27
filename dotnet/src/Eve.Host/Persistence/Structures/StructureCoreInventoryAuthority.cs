using Eve.Dogma;
using Eve.Events;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Scheduler;
using Eve.Services;
using Eve.Services.Inventory;
using Eve.Services.Ships;
using Eve.Ships;
using Eve.Structures;
using Npgsql;

namespace Eve.Host;

internal sealed class StructureCoreInventoryAuthority(
    NpgsqlDataSource source,
    StructureStore structures,
    PgItemStore items,
    CharacterShips ships,
    DogmaStatic statics,
    StructureTimers timers,
    DurableScheduler scheduler,
    EventBus events,
    CorporationHangarAccess? hangarAccess = null,
    Func<long, long, CancellationToken, ValueTask<bool>>? deliveriesAccess = null) : IStructureCoreInventory
{
    private const int CoreTypeAttribute = 3101; // structureRequiresDeedType
    private const int DeedGroup = 4086;
    private const int ShipCategory = 6;

    internal static int? RequiredCoreType(TypeDef? hull)
    {
        var value = hull?.Attributes.GetValueOrDefault(CoreTypeAttribute) ?? 0;
        return value is > 0 and <= int.MaxValue && value == Math.Truncate(value) ? (int)value : null;
    }

    private static bool IsDockedAt(ClientSession session, long structureId) =>
        structureId > 0 && session.DockedLocationId == structureId && session.GetInt("structureid") == structureId;

    private static bool IsLive(StructureRecord record) =>
        record.Snapshot is { DestroyedMs: 0, State: not StructureState.Unanchored };

    public async ValueTask<Item?> HullAsync(ClientSession session, long structureId, CancellationToken cancellationToken) =>
        IsDockedAt(session, structureId) && await structures.GetAsync(structureId, cancellationToken) is { } record && IsLive(record)
            ? StructureControlReadModel.ItemOf(record)
            : null;

    public async ValueTask<long?> InstallAsync(ClientSession session, long structureId, long sourceId,
        IReadOnlyList<long> itemIds, CancellationToken cancellationToken)
    {
        // The client opens the deed bay only while docked at this structure; a retained binding is not access.
        if (!IsDockedAt(session, structureId) || session.CharacterId is not { } characterId || characterId <= 0)
            throw Notify("You must be docked at the structure to install a Quantum Core.");
        var corporationId = CorporationOf(session);

        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        // Installation, damage and unanchoring serialize on the same structure row.
        if (await structures.GetAsync(connection, transaction, structureId, true, cancellationToken) is not { } structure
            || !IsLive(structure))
            throw MachoErrors.ThrowUserError("NoSpaceForThat");
        if (corporationId <= 0 || structure.OwnerCorporationId != corporationId)
            throw MachoErrors.ThrowUserError("CrpAccessDenied",
                ("reason", Py.Tuple(new PyInt(101), new PyStr("UI/Corporations/AccessRestrictions/InsufficientRoles"))));
        if (structure.Snapshot.CoreInstalled || (await items.InContainerAsync(connection, transaction, structureId, cancellationToken))
                .Any(item => item.Flag == ItemFlags.StructureDeed))
            throw Notify("This structure already has a Quantum Core installed.");

        await statics.EnsureTypesAsync([structure.TypeId], cancellationToken);
        if (RequiredCoreType(statics.Type(structure.TypeId)) is not { } requiredType)
            throw MachoErrors.ThrowUserError("NoSpaceForThat");

        foreach (var itemId in itemIds)
        {
            if (await items.LockAndGetAsync(connection, transaction, itemId, cancellationToken) is not { } item
                || item.LocationId != sourceId)
                continue;
            if (item.Flag == ItemFlags.StructureDeed)
                throw Notify("Installed Quantum Cores cannot be moved from a structure.");
            if (item.BlueprintLocked)
                throw MachoErrors.ThrowUserError("CrpItemIsLocked");
            if (item.Quantity <= 0 || !await CanTakeAsync(connection, transaction, item, structureId, characterId, corporationId, cancellationToken))
                throw MachoErrors.ThrowUserError("FakeItemNotFound");

            await statics.EnsureTypesAsync([item.TypeId], cancellationToken);
            if (statics.Type(item.TypeId) is not { GroupId: DeedGroup } coreType)
                throw MachoErrors.ThrowUserError("NoSpaceForThat", ("type", new PyInt(item.TypeId)));
            if (item.TypeId != requiredType)
                throw Notify($"This structure requires core type {requiredType}.");

            var installed = item;
            if (item.Singleton)
            {
                await items.MoveToOwnerAsync(connection, transaction, item.Id, corporationId, structureId, ItemFlags.StructureDeed, cancellationToken);
            }
            else
            {
                installed = await items.MoveStackAsync(connection, transaction, item, 1, corporationId, structureId, ItemFlags.StructureDeed, cancellationToken);
                await items.MakeSingletonAsync(connection, transaction, installed.Id, cancellationToken);
            }
            installed = installed with { OwnerId = corporationId, LocationId = structureId, Flag = ItemFlags.StructureDeed, Quantity = 1, Singleton = true };
            if (await timers.ApplyAsync(connection, transaction, structureId, new CoreInserted(), cancellationToken) is not { Changed: true, Refusal: null })
                throw new InvalidOperationException("The structure state did not accept the locked Quantum Core installation.");
            if (!IsDockedAt(session, structureId))
                throw Notify("You must be docked at the structure to install a Quantum Core.");
            if (session.CharacterId != characterId || CorporationOf(session) != corporationId)
                throw MachoErrors.ThrowUserError("FakeItemNotFound");

            await transaction.CommitAsync(cancellationToken);
            try
            {
                ItemRow Row(Item row) => new(row.Id, row.TypeId, row.OwnerId, row.LocationId, row.Flag,
                    row.Singleton ? -1 : row.Quantity, coreType.GroupId, coreType.CategoryId);
                if (installed.Id != item.Id)
                    ShipNotifications.SendItemChange(session, new ItemChanged(item with { Quantity = item.Quantity - 1 },
                        item.LocationId, item.Flag, item.Quantity), Row);
                var change = new ItemChanged(installed, item.LocationId, item.Flag, 1, item.OwnerId);
                ShipNotifications.SendItemsChanged(session, change, Row);
                ShipNotifications.SendItemsChanged(session, change, Row, idType: "charid");
                session.SendNotification("OnClientEvent_MoveFromCargoToHangar", "clientID",
                    InventoryWire.Id(sourceId), InventoryWire.Id(structureId), new PyInt(ItemFlags.StructureDeed));
            }
            finally
            {
                scheduler.Wake();
                events.Wake();
            }
            // MultiAdd leaves the rest of its selection in the source once the slot is filled.
            return installed.Id;
        }
        return null;
    }

    private async Task<bool> CanTakeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Item item,
        long structureId, long characterId, long corporationId, CancellationToken cancellationToken)
    {
        if (item.OwnerId != characterId && item.OwnerId != corporationId)
            return false;
        var root = item;
        var seen = new HashSet<long> { item.Id };
        for (var depth = 0; root.LocationId != structureId; depth++)
        {
            if (depth == 32 || !seen.Add(root.LocationId)
                || await items.LockAndGetAsync(connection, transaction, root.LocationId, cancellationToken) is not
                    { Singleton: true, Quantity: 1 } parent || parent.OwnerId != item.OwnerId)
                return false;
            await statics.EnsureTypesAsync([parent.TypeId], cancellationToken);
            if (statics.Type(parent.TypeId) is not { } parentType || (parentType.CategoryId == ShipCategory
                    ? !CharacterShips.IsShipHoldFlag(root.Flag)
                    : !ships.IsCargoContainerType(parentType) || root.Flag is not (CharacterShips.ContainerFlag or ItemFlags.Hangar)))
                return false;
            root = parent;
        }
        if (root.OwnerId == characterId)
            return root.Flag == ItemFlags.Hangar;
        if (root.Flag == ItemFlags.CapsuleerDeliveries)
            return deliveriesAccess is not null && await deliveriesAccess(characterId, corporationId, cancellationToken);
        return ItemFlags.IsCorporationHangar(root.Flag) && hangarAccess is not null
            && await hangarAccess(characterId, corporationId, structureId, root.Flag, CorporationHangarOperation.Take, cancellationToken);
    }

    private static MachoWrappedException Notify(string message) =>
        MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr(message)));

    private static long CorporationOf(ClientSession session) => session.GetInt("corporationID") is { } corporation and not 0
        ? corporation : session.GetInt("corpid") ?? 0;
}
