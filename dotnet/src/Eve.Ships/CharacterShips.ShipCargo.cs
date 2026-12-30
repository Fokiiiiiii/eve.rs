using Eve.Inventory;
using Npgsql;

namespace Eve.Ships;

public sealed partial class CharacterShips
{
    /// <summary>
    /// Puts items in a ship's cargo hold, inside the caller's transaction (the rewards of a CRAB's completed scan): a stack joins the first stack of its kind there, and
    /// otherwise one is made. Answers what the client is told changed; null when the ship is not the character's, so nothing is put in.
    /// </summary>
    public async Task<IReadOnlyList<ItemChanged>?> GrantToShipCargoAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long characterId, long shipId, int typeId, long quantity, CancellationToken cancellationToken, bool merge = true, int flag = CargoFlag, bool checkCapacity = false)
    {
        if (await items.LockAndGetAsync(connection, transaction, shipId, cancellationToken) is not { } ship || ship.OwnerId != characterId)
        {
            return null;
        }
        if (checkCapacity && !await HasRoomForCargoGrantAsync(characterId, shipId, typeId, quantity, flag, cancellationToken))
            return null;
        var changes = new List<ItemChanged>();
        var existing = merge
            ? (await items.InLocationAsync(shipId, characterId, cancellationToken))
                .Where(i => i.Flag == flag && !i.Singleton && i.TypeId == typeId)
                .OrderBy(i => i.Id)
                .FirstOrDefault()
            : null;
        if (existing is not null && await items.LockAndGetAsync(connection, transaction, existing.Id, cancellationToken) is { } stack
            && (stack.TypeId, stack.OwnerId, stack.LocationId, stack.Flag, stack.Singleton) == (typeId, characterId, shipId, flag, false))
        {
            // the stack is locked and grown from what the lock finds
            var grown = stack with { Quantity = stack.Quantity + quantity };
            await items.SetQuantityAsync(connection, transaction, stack.Id, grown.Quantity, cancellationToken);
            changes.Add(new ItemChanged(grown, stack.LocationId, stack.Flag, stack.Quantity));
        }
        else
        {
            var id = await items.CreateAsync(connection, transaction, new NewItem(typeId, characterId, shipId, flag, quantity), cancellationToken);
            changes.Add(new ItemChanged(new Item(id, typeId, characterId, shipId, flag, quantity, false, null), 0, 0, quantity));
        }
        return changes;
    }

    private async Task<bool> HasRoomForCargoGrantAsync(long characterId, long shipId, int typeId, long quantity, int flag,
        CancellationToken cancellationToken)
    {
        if (await LoadSelectedShipAsync(characterId, shipId, cancellationToken, settleTraining: false) is not { } snapshot ||
            statics.Type(typeId) is not { } type || flag == DroneBayFlag && type.CategoryId != 18 ||
            CapacityAttributeOf(flag) is not { } capacityAttribute)
            return false;

        var packagedVolume = ItemVolumes.Packaged(typeId, type.GroupId, ItemVolumeOf(type), type.PackagedVolume);
        var cargo = (await items.InLocationAsync(shipId, characterId, cancellationToken)).Where(item => item.Flag == flag);
        return await VolumeOfAsync(cargo, cancellationToken) + packagedVolume * quantity <=
            snapshot.World.Get(shipId, capacityAttribute) + RoomTolerance;
    }

    /// <summary>
    /// Creates units of a type in the holds of a ship that take it: its special holds (drone and fighter bays, fuel bay, ammunition hold...) first, then the cargo
    /// hold, then the fleet hangar. Answers what changed and how many units found no room.
    /// </summary>
    public async Task<(IReadOnlyList<ItemChanged> Changes, long Left)> CreateInShipHoldsAsync(long characterId, long shipId, int typeId, long quantity,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, characterId, cancellationToken);
        await statics.EnsureTypesAsync([typeId], cancellationToken);
        if (await LoadSelectedShipAsync(characterId, shipId, cancellationToken, settleTraining: false) is not { } snapshot
            || statics.Type(typeId) is not { } type)
            return ([], quantity);

        var volume = ItemVolumes.Packaged(typeId, type.GroupId, ItemVolumeOf(type), type.PackagedVolume);
        var aboard = await items.InLocationAsync(shipId, characterId, cancellationToken);
        var changes = new List<ItemChanged>();
        foreach (var (flag, rule) in ShipHoldRules.OrderBy(hold => hold.Value is { Categories: null, Groups: null, Types: null }).ThenBy(hold => hold.Key))
        {
            if (quantity == 0)
                break;
            if (!CanAddToShipHold(flag, type, false, quantity) || statics.AttributeId(rule.AttributeName) is not { } capacity)
                continue;
            var free = snapshot.World.Get(shipId, capacity) - await VolumeOfAsync(aboard.Where(item => item.Flag == flag), cancellationToken);
            var units = volume > 0 ? Math.Min(quantity, (long)Math.Floor((free + RoomTolerance) / volume)) : quantity;
            if (units <= 0 || await GrantToShipCargoAsync(connection, transaction, characterId, shipId, typeId, units, cancellationToken, flag: flag) is not { } granted)
                continue;
            changes.AddRange(granted);
            quantity -= units;
        }
        await transaction.CommitAsync(cancellationToken);
        return (changes, quantity);
    }

    /// <summary>Grants a stack to the cargo hold or drone bay, checking the selected hold when requested.</summary>
    public async Task<IReadOnlyList<ItemChanged>?> CreateInShipCargoAsync(long characterId, long shipId, int typeId, long quantity, CancellationToken cancellationToken = default, bool merge = true, bool checkCapacity = false, int flag = CargoFlag)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, characterId, cancellationToken);
        if (flag is not (CargoFlag or DroneBayFlag)) return null;
        var changes = await GrantToShipCargoAsync(connection, transaction, characterId, shipId, typeId, quantity,
            cancellationToken, merge, flag, checkCapacity || flag == DroneBayFlag);
        if (changes is null) return null;
        await transaction.CommitAsync(cancellationToken);
        return changes;
    }
}
