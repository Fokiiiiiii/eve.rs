using Eve.Fitting;
using Eve.Inventory;
using Npgsql;

namespace Eve.Ships;

public sealed partial class CharacterShips
{
    public async Task<(IReadOnlyList<ItemChanged> Changes, int Refused)> TrashDockedItemsAsync(
        long characterId, long dockedLocation, long requestedLocation, IReadOnlyList<long> itemIds,
        Func<Item, CancellationToken, ValueTask<bool>> canTrashCorporationItem,
        Func<int, CancellationToken, ValueTask<bool>>? canTrashType, CancellationToken token)
    {
        await using var connection = await source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await LockAsync(connection, transaction, characterId, token);
        var character = await characters.LockAndGetAsync(connection, transaction, characterId, token);
        if (character is null || (character.StructureId ?? character.StationId) != dockedLocation)
            return ([], itemIds.Count);

        var authorized = new List<Item>();
        var refused = 0;
        int? lockedType = null;
        // Check the whole selection before deleting any row. Missing IDs are already gone.
        foreach (var id in itemIds.Order())
        {
            var item = await items.LockAndGetAsync(connection, transaction, id, token);
            if (item is null) continue;

            var allowed = item.OwnerId == characterId
                ? await IsLocalTrashSourceAsync(connection, transaction, item, dockedLocation, requestedLocation,
                    character.StructureId == dockedLocation, token)
                : item.OwnerId == character.CorporationId && await canTrashCorporationItem(item, token);
            if (!allowed || item.Id == character.ShipId)
            {
                refused++;
                continue;
            }

            if (item.BlueprintLocked || item.Flag is ItemFlags.Locked or ItemFlags.RaffleEscrow)
            {
                lockedType ??= item.TypeId;
                continue;
            }

            if (await items.IsInCustodyAsync(connection, transaction, item, token)
                || canTrashType is not null && !await canTrashType(item.TypeId, token)
                || await items.CountInLocationAsync(connection, transaction, id, token) != 0)
            {
                refused++;
                continue;
            }
            authorized.Add(item);
        }

        if (lockedType is { } typeId) throw new ItemLockedException(typeId);
        if (refused != 0) return ([], refused);
        if (authorized.Count == 0) return ([], 0);

        await statics.EnsureTypesAsync(authorized.Select(item => item.TypeId), token);
        var changes = new List<ItemChanged>(authorized.Count);
        foreach (var item in authorized)
        {
            await items.DeleteAsync(connection, transaction, item.Id, token);
            changes.Add(new ItemChanged(item with { LocationId = JunkLocation }, item.LocationId, item.Flag, item.Quantity));
        }
        await transaction.CommitAsync(token);
        return (changes, 0);
    }

    private async Task<bool> IsLocalTrashSourceAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Item item, long dockedLocation, long requestedLocation, bool atStructure, CancellationToken token)
    {
        if (requestedLocation != item.LocationId && requestedLocation != dockedLocation ||
            Slots.IsSlotFlag(item.Flag) || ItemCustody.Holds(item.LocationId))
            return false;

        var current = item;
        var visited = new HashSet<long> { item.Id };
        while (current.LocationId != dockedLocation)
        {
            if (current.Flag == ItemFlags.RaffleEscrow || ItemCustody.Holds(current.LocationId)
                || !visited.Add(current.LocationId)
                || await items.LockAndGetAsync(connection, transaction, current.LocationId, token) is not
                    { Singleton: true, Quantity: 1 } parent || parent.OwnerId != item.OwnerId)
                return false;

            await statics.EnsureTypesAsync([parent.TypeId], token);
            if (statics.Type(parent.TypeId) is not { } type || type.CategoryId != ShipCategory && !IsCargoContainerType(type))
                return false;
            current = parent;
        }

        return current.Flag is ItemFlags.Hangar or ItemFlags.Locked ||
            atStructure && current.Flag == ItemFlags.StructureDeliveries;
    }
}
