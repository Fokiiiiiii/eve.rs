using Eve.Fitting;
using Eve.Inventory;

namespace Eve.Ships;

public sealed record ShipRefillResult(
    Item Ship,
    ShipCondition Before,
    ShipCondition After,
    double CapacitorCapacity,
    long AmmoUnits,
    long FuelUnits,
    IReadOnlyList<ItemChanged> Changes);

public sealed partial class CharacterShips
{
    public static long RefillUnits(double capacity, double used, double unitVolume)
    {
        if (!double.IsFinite(capacity) || !double.IsFinite(used) || !double.IsFinite(unitVolume)
            || capacity <= 0 || used < 0 || used >= capacity || unitVolume <= 0)
            return 0;
        var units = Math.Floor((capacity - used) / unitVolume);
        const double MaxExactCount = 9_007_199_254_740_992d;
        if (!double.IsFinite(units) || units > MaxExactCount || units <= 0)
            return 0;
        var count = (long)units;
        if (used + count * unitVolume > capacity) count--;
        return count > 0 && used + count * unitVolume <= capacity ? count : 0;
    }

    public async Task<ShipRefillResult?> RefillReservesAsync(long characterId, long expectedShipId, long locationId,
        bool inSpace, ShipCondition? observedCondition, long? expectedRevision, CancellationToken cancellationToken = default)
    {
        if (characterId <= 0 || expectedShipId <= 0 || locationId <= 0
            || inSpace && (observedCondition is null || expectedRevision is null))
            return null;
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, characterId, cancellationToken);
        if (await LoadSelectedShipAsync(characterId, expectedShipId, cancellationToken, settleTraining: false) is not { } snapshot
            || snapshot.Character.ShipId != expectedShipId
            || await items.LockAndGetAsync(connection, transaction, expectedShipId, cancellationToken) is not { } ship
            || ship.OwnerId != characterId || ship.Id != snapshot.Ship.Id || ship.LocationId != locationId
            || ship.Flag != (inSpace ? ItemFlags.InSpace : ItemFlags.Hangar)
            || inSpace && snapshot.Character.SolarSystemId != locationId
            || !inSpace && (snapshot.Character.StructureId ?? snapshot.Character.StationId) != locationId)
            return null;

        var contents = await items.InContainerAsync(ship.Id, cancellationToken);
        foreach (var item in contents.OrderBy(i => i.Id))
            if (await items.LockAndGetAsync(connection, transaction, item.Id, cancellationToken) != item)
                return null;
        await statics.EnsureTypesAsync(contents.Select(i => i.TypeId).Append(ship.TypeId), cancellationToken);
        var capacity = snapshot.World.Get(ship.Id, CapacitorCapacityAttribute);
        if (!double.IsFinite(capacity) || capacity < 0) return null;
        var persisted = await modules.ShipConditionAsync(connection, transaction, ship.Id, cancellationToken);
        var before = inSpace ? observedCondition! with { Incapacitated = persisted.Incapacitated } : persisted;
        if (!double.IsFinite(before.Charge) || !double.IsFinite(before.Damage)
            || !double.IsFinite(before.ShieldCharge) || !double.IsFinite(before.ArmorDamage)) return null;
        var after = capacity > 0 ? before with { Charge = 1 } : before;
        if (inSpace)
        {
            if (!await modules.TrySetShipConditionAsync(connection, transaction, ship.Id, expectedRevision!.Value, after, cancellationToken))
                return null;
        }
        else if (after != before)
            await modules.SetShipConditionAsync(connection, transaction, ship.Id, after, cancellationToken);

        var changes = new List<ItemChanged>();
        var occupied = new Dictionary<int, double>();
        var cargoTypes = contents.Where(i => i.OwnerId == characterId && !i.Singleton
                && i.Flag is CargoFlag or AmmoBayFlag && statics.Type(i.TypeId)?.CategoryId == ChargeCategory)
            .Select(i => i.TypeId);
        var ammoTypes = snapshot.Charges.Where(i => i.OwnerId == characterId && !i.Singleton)
            .Select(i => i.TypeId).Concat(cargoTypes).Distinct()
            .Where(typeId => statics.Type(typeId)?.CategoryId == ChargeCategory
                && !CrystalDamageState.IsDamageable(statics, typeId)).Order().ToArray();
        var jumpFuel = statics.AttributeId("jumpDriveConsumptionType") is { } fuelAttribute
            ? snapshot.World.Get(ship.Id, fuelAttribute) : 0;
        long fuelAdded = 0;
        long ammoAdded = 0;

        async Task<long> AddToHoldAsync(int typeId, int flag, int shares)
        {
            if (CapacityAttributeOf(flag) is not { } holdAttribute || statics.Type(typeId) is not { } type
                || !CanAddToShipHold(flag, type, false, 1))
                return 0;
            var holdCapacity = snapshot.World.Get(ship.Id, holdAttribute);
            if (!occupied.TryGetValue(flag, out var used))
            {
                var held = contents.Where(i => i.Flag == flag).ToArray();
                if (held.Any(i => statics.Type(i.TypeId) is null)) return 0;
                used = await VolumeOfAsync(held, cancellationToken);
                occupied.Add(flag, used);
            }
            var unitVolume = ItemVolumes.Packaged(typeId, type.GroupId, ItemVolumeOf(type), type.PackagedVolume);
            if (shares <= 0 || !double.IsFinite(holdCapacity) || !double.IsFinite(used)) return 0;
            var shareCapacity = used + Math.Max(0, holdCapacity - used) / shares;
            var count = RefillUnits(shareCapacity, used, unitVolume);
            if (count == 0) return 0;
            var stackTotal = contents.Where(i => i.OwnerId == characterId && i.TypeId == typeId && i.Flag == flag && !i.Singleton)
                .OrderBy(i => i.Id).Select(i => i.Quantity).FirstOrDefault();
            if (stackTotal < 0 || count > long.MaxValue - stackTotal) return 0;
            var granted = await GrantToShipCargoAsync(connection, transaction, characterId, ship.Id, typeId, count,
                cancellationToken, flag: flag, checkCapacity: false);
            if (granted is null) throw new InvalidOperationException("The selected ship changed during refill.");
            changes.AddRange(granted);
            occupied[flag] = used + count * unitVolume;
            return count;
        }

        var ammoFlag = CapacityAttributeOf(AmmoBayFlag) is { } ammoCapacity && snapshot.World.Get(ship.Id, ammoCapacity) > 0
            ? AmmoBayFlag : CargoFlag;
        var supplies = new List<(int TypeId, int Flag, bool IsFuel)>();
        supplies.AddRange(ammoTypes.Select(typeId => (typeId, ammoFlag, false)));
        if (double.IsFinite(jumpFuel) && jumpFuel > 0 && jumpFuel <= int.MaxValue && Math.Truncate(jumpFuel) == jumpFuel)
        {
            var fuelTypeId = (int)jumpFuel;
            await statics.EnsureTypesAsync([fuelTypeId], cancellationToken);
            if (statics.Type(fuelTypeId) is { } fuel)
            {
                var fuelFlag = CapacityAttributeOf(FuelBayFlag) is { } fuelCapacity
                    && snapshot.World.Get(ship.Id, fuelCapacity) > 0 && CanAddToShipHold(FuelBayFlag, fuel, false, 1)
                    ? FuelBayFlag : CargoFlag;
                supplies.Add((fuelTypeId, fuelFlag, true));
            }
        }
        var eligible = supplies.Select(supply =>
        {
            var type = statics.Type(supply.TypeId);
            var volume = type is not null && CanAddToShipHold(supply.Flag, type, false, 1)
                ? ItemVolumes.Packaged(supply.TypeId, type.GroupId, ItemVolumeOf(type), type.PackagedVolume) : 0;
            return (Supply: supply, Volume: volume);
        }).Where(entry => double.IsFinite(entry.Volume) && entry.Volume > 0);
        foreach (var hold in eligible.GroupBy(entry => entry.Supply.Flag).OrderBy(group => group.Key))
        {
            var ordered = hold.OrderByDescending(entry => entry.Volume).ThenBy(entry => entry.Supply.TypeId).ToArray();
            for (var i = 0; i < ordered.Length; i++)
            {
                var supply = ordered[i].Supply;
                var added = await AddToHoldAsync(supply.TypeId, supply.Flag, ordered.Length - i);
                if (supply.IsFuel) fuelAdded = checked(fuelAdded + added);
                else ammoAdded = checked(ammoAdded + added);
            }
        }
        await transaction.CommitAsync(cancellationToken);
        return new ShipRefillResult(ship, before, after, capacity, ammoAdded, fuelAdded, changes);
    }
}
