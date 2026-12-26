using Eve.Dogma;
using Eve.Fitting;
using Eve.Inventory;
using Npgsql;

namespace Eve.Ships;

public sealed partial class CharacterShips
{
    private const int CannotBeUnfittedTypeList = 338;

    public async Task<ShipOutcome> StripFittingAsync(
        long characterId, long shipId, long stationId, CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, characterId, cancellationToken);
        if (await LoadShipAsync(characterId, shipId, cancellationToken) is not { } snapshot
            || snapshot.Character.StationId != stationId || snapshot.Character.StructureId is not null
            || snapshot.Ship is not { Singleton: true, Flag: ItemFlags.Hangar } ship
            || ship.OwnerId != characterId || ship.LocationId != stationId)
            return new NothingHappened();

        var canRemoveRigs = statics.Type(ship.TypeId) is { } shipType && FittingRules.CanUnfitRigWithoutDestruction(shipType);
        var removable = new List<Item>();
        var removableSlots = new HashSet<int>();
        foreach (var module in snapshot.Fitted)
        {
            if (Slots.FamilyOfFlag(module.Flag) is SlotFamily.Subsystem
                || Slots.FamilyOfFlag(module.Flag) is SlotFamily.Rig && !canRemoveRigs
                || await statics.TypeListNamesAsync(CannotBeUnfittedTypeList, module.TypeId, cancellationToken))
                continue;
            removable.Add(module);
            removableSlots.Add(module.Flag);
        }
        removable.AddRange(snapshot.Charges.Where(charge => removableSlots.Contains(charge.Flag)));
        if (removable.Count == 0)
            return new NothingHappened();

        var world = snapshot.World;
        var before = world.Attributes(shipId);
        var events = new List<DogmaEvent>();
        var capacityAttribute = CapacityAttributeOf(CargoFlag);
        var capacityBefore = capacityAttribute is { } cargo ? world.Get(shipId, cargo) : 0d;
        foreach (var item in removable)
            RemoveFittingFromWorld(world, item, events);
        if (capacityAttribute is { } attribute && await RefuseCargoCapacityLossAsync(
            snapshot, capacityBefore, world.Get(shipId, attribute), 0, cancellationToken) is { } refused)
            return refused;

        var moves = new List<ItemMoved>(removable.Count);
        foreach (var item in removable)
            moves.Add(await MoveFittingToHangarAsync(connection, transaction, ship, item, cancellationToken));
        await transaction.CommitAsync(cancellationToken);
        return new ShipChanged(shipId, shipId, moves, [.. ShipChanges(shipId, before, world.Attributes(shipId)), .. events]);
    }

    private static void RemoveFittingFromWorld(DogmaWorld world, Item item, List<DogmaEvent> events)
    {
        if (Changed(item.Id, IsOnline, world.Get(item.Id, IsOnline), 0) is { } switched)
            events.Add(switched);
        events.Add(new EffectChanged(item.Id, BuiltInEffects.Online, Started: false));
        world.Remove(item.Id);
    }

    private async Task<ItemMoved> MoveFittingToHangarAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Item ship, Item item, CancellationToken token, bool toCargo = false)
    {
        var destination = toCargo ? ship.Id : ship.LocationId;
        var flag = toCargo ? CargoFlag : ItemFlags.Hangar;
        await items.MoveAsync(connection, transaction, item.Id, destination, flag, token);
        await modules.SetAsync(connection, transaction, item.Id, ItemState.Offline, token);
        await modules.RemoveFromWeaponBanksAsync(connection, transaction, ship.Id, item.Id, token);
        return new ItemMoved(item with { LocationId = destination, Flag = flag }, ship.Id, item.Flag, item.OwnerId);
    }
}
