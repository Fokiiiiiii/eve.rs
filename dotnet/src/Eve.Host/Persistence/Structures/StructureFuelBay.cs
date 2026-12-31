using Eve.Dogma;
using Eve.Events;
using Eve.Ships;
using Eve.Inventory;
using Eve.Structures;
using Npgsql;

namespace Eve.Host;

/// <summary>

/// <c>STRUCTURE_FUEL_BAY_FLAG</c>). A burn takes the oldest stacks first, inside the caller's transaction: a stack is deleted or shrunk.
/// </summary>
public sealed class InventoryStructureFuelBay(PgItemStore items, DogmaStatic dogma, EventBus events) : IStructureFuelBay
{
    internal const int FuelBlockGroup = 1136;

    public async Task<long> QuantityAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, long structureId, CancellationToken cancellationToken) =>
        (await FuelBlocksAsync(connection, transaction, structureId, cancellationToken)).Sum(stack => stack.Quantity);

    public Task<StructureFuelTake> TakeAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long structureId,
        long quantity,
        bool allowPartial,
        CancellationToken cancellationToken) =>
        quantity <= 0
            ? Task.FromResult(new StructureFuelTake(0, []))
            : TakeSelectedAsync(connection, transaction, structureId,
                available => available >= quantity ? quantity : allowPartial ? available : 0, cancellationToken);

    public async Task<StructureFuelTake> TakeSelectedAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long structureId,
        Func<long, long> selectQuantity,
        CancellationToken cancellationToken,
        double dailyFuel = 0)
    {
        var lockedStacks = new List<Item>();
        var stacks = await FuelBlocksAsync(connection, transaction, structureId, cancellationToken);
        var rows = await items.LockManyAsync(connection, transaction, stacks.Select(stack => stack.Id), cancellationToken);
        foreach (var stack in stacks)
        {
            if (rows.GetValueOrDefault(stack.Id) is
                { Quantity: > 0, Flag: ItemFlags.StructureFuel } locked && locked.LocationId == structureId
                && locked.TypeId == stack.TypeId)
                lockedStacks.Add(locked);
        }

        var available = lockedStacks.Sum(stack => stack.Quantity);
        var quantity = selectQuantity(available);
        if (quantity < 0 || quantity > available)
            throw new ArgumentOutOfRangeException(nameof(selectQuantity), "Selected fuel must fit the available stock.");
        if (quantity == 0)
            return new StructureFuelTake(0, []);

        var taken = 0L;
        var remaining = quantity;
        var itemChanges = new List<ItemChanged>();
        var fuelChanges = new List<StructureFuelItemChange>();
        var left = lockedStacks.ToDictionary(stack => stack.Id, stack => stack.Quantity);
        await using var secureWrite = PgItemStore.AuthorizeServerSecureContainerItems(connection, transaction);
        foreach (var locked in lockedStacks)
        {
            if (remaining <= 0)
                break;
            var part = Math.Min(remaining, locked.Quantity);
            Item after;
            if (part == locked.Quantity)
            {
                await items.DeleteAsync(connection, transaction, locked.Id, cancellationToken);
                after = locked with { LocationId = Eve.Ships.CharacterShips.JunkLocation };
            }
            else
            {
                after = locked with { Quantity = locked.Quantity - part };
                await items.SetQuantityAsync(connection, transaction, locked.Id, after.Quantity, cancellationToken);
            }
            itemChanges.Add(new ItemChanged(after, structureId, locked.Flag, locked.Quantity));
            left[locked.Id] = locked.Quantity - part;
            fuelChanges.Add(new StructureFuelItemChange(
                after.Id,
                after.TypeId,
                after.OwnerId,
                after.LocationId,
                after.Flag,
                after.Quantity,
                after.Singleton,
                structureId,
                locked.Flag,
                locked.Quantity));
            taken += part;
            remaining -= part;
        }
        if (itemChanges.Count > 0)
        {
            await events.PublishInTransactionAsync(
                connection,
                transaction,
                StructureFuelBayNotifications.Topic,
                new StructureFuelBayItemsChanged(structureId, itemChanges, lockedStacks
                    .GroupBy(stack => stack.TypeId)
                    .Select(group => new StructureFuelRemaining(group.Key, group.Sum(stack => left[stack.Id])))
                    .Where(entry => entry.Quantity > 0)
                    .ToArray(), available >= dailyFuel && available - taken < dailyFuel),
                $"structure:{structureId}",
                cancellationToken);
        }
        return new StructureFuelTake(taken, fuelChanges);
    }

    private async Task<IEnumerable<Item>> FuelBlocksAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        long structureId, CancellationToken cancellationToken)
    {
        var candidates = (await items.InContainerAsync(connection, transaction, structureId, cancellationToken))
            .Where(stack => stack.Flag == ItemFlags.StructureFuel).ToArray();
        await dogma.EnsureTypesAsync(candidates.Select(stack => stack.TypeId), cancellationToken);
        return candidates.Where(stack => dogma.Type(stack.TypeId)?.GroupId == FuelBlockGroup);
    }
}
