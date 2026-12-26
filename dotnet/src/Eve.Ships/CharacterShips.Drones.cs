using Eve.Dogma;
using Eve.Fitting;
using Eve.Inventory;
using Eve.Inventory.Mutation;
using Npgsql;

namespace Eve.Ships;

public sealed record DroneBayCondition(Item Drone, ModuleCondition Condition, IReadOnlyDictionary<int, double> Attributes);

/// <summary>A drone that has left the bay: the item it is in space (a singleton in the solar system) and what the client is told changed, in order.</summary>
public sealed record DroneLaunch(Item Drone, IReadOnlyList<ItemChanged> Changes, ItemMutationRecord? Mutation = null, ModuleCondition? Condition = null);

/// <summary>What became of a drone that was to go back into the bay.</summary>
public abstract record DroneScoop;

/// <summary>The drone is in the bay again (the item as the client is told it changed).</summary>
public sealed record DroneScooped(ItemChanged Change) : DroneScoop;

/// <summary>The bay has no room for it (what is left of it, and what the drone takes).</summary>
public sealed record DroneBayFull(long TypeId, double Available, double Volume) : DroneScoop;

/// <summary>The drone is not an item of the character's in the solar system.</summary>
public sealed record DroneNotThere : DroneScoop;

/// <summary>The drone and bay can be scooped; the simulation still decides whether it is within reach.</summary>
public sealed record DroneScoopReady : DroneScoop;

/// <summary>
/// Drones as the ship's character deals with them: an item leaves the drone bay for the solar system when it is launched (one unit of a stack becomes a singleton of its own) and
/// goes back to the bay when it is scooped. The drone in space is the simulation's ball; the item is what the database has of it.
/// </summary>
public sealed partial class CharacterShips
{
    /// <summary>An item as the database has it (what a launch is asked about is read before it is moved).</summary>
    public Task<Item?> ItemAsync(long itemId, CancellationToken cancellationToken = default) => items.GetAsync(itemId, cancellationToken);

    /// <summary>
    /// One drone of <paramref name="itemId"/> (a stack, or a drone of its own, in the drone bay of the ship) goes out into the solar system: a stack gives one unit that becomes an item of
    /// its own, a single drone is the item that moves. Null when the item is not a drone of the character's in that bay.
    /// </summary>
    public async Task<DroneLaunch?> LaunchDroneAsync(long characterId, long shipId, long itemId, int solarSystemId, CancellationToken cancellationToken = default)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, characterId, cancellationToken);

        if (await items.LockAndGetAsync(connection, transaction, itemId, cancellationToken) is not { } item
            || item.OwnerId != characterId || item.LocationId != shipId || item.Flag != DroneBayFlag)
        {
            return null;
        }
        var provenance = await items.Mutations.GetAsync(item.Id, cancellationToken);
        await statics.EnsureTypesAsync(ItemDogma.TypeIdsOf(item, provenance), cancellationToken);
        if (statics.Type(item.TypeId)?.CategoryId != DroneCategory)
        {
            return null;
        }

        DroneLaunch launched;
        if (!item.Singleton && item.Quantity > 1)
        {
            var created = await items.MoveStackAsync(connection, transaction, item, 1, characterId, solarSystemId, InSpaceFlag, cancellationToken);
            await items.MakeSingletonAsync(connection, transaction, created.Id, cancellationToken);
            var drone = created with { Singleton = true };
            launched = new DroneLaunch(drone, [new ItemChanged(item with { Quantity = item.Quantity - 1 }, shipId, DroneBayFlag, item.Quantity), new ItemChanged(drone, 0, InSpaceFlag, 0)]);
        }
        else
        {
            var condition = (await modules.ModuleConditionsAsync(connection, transaction, [item.Id], cancellationToken)).GetValueOrDefault(item.Id);
            await items.MoveToOwnerAsync(connection, transaction, item.Id, characterId, solarSystemId, InSpaceFlag, cancellationToken);
            await items.MakeSingletonAsync(connection, transaction, item.Id, cancellationToken);
            var drone = item with { LocationId = solarSystemId, Flag = InSpaceFlag, Singleton = true, Quantity = 1 };
            launched = new DroneLaunch(drone, [new ItemChanged(drone, shipId, DroneBayFlag, item.Quantity)], provenance, condition);
        }
        await transaction.CommitAsync(cancellationToken);
        return launched;
    }

    /// <summary>
    /// The drone, in the solar system, goes into the drone bay of the character's ship. The bay keeps room for the drones that are still out (<paramref name="stillOut"/>, their item ids),
    /// as the reference's does, so a drone that was launched always has a berth waiting; one that was not (a drone found, one let go) must find real room.
    /// </summary>
    internal Task<DroneScoop> ScoopDroneAsync(long characterId, long shipId, long droneId, int solarSystemId, IReadOnlyCollection<long> stillOut, ModuleCondition? condition = null, CancellationToken cancellationToken = default) =>
        ScoopDroneInSpaceAsync(characterId, shipId, droneId, solarSystemId, stillOut, false, false, condition, cancellationToken);

    internal Task<DroneScoop> CheckAbandonedDroneScoopAsync(long characterId, long shipId, long droneId, int solarSystemId, IReadOnlyCollection<long> stillOut, CancellationToken cancellationToken = default) =>
        ScoopDroneInSpaceAsync(characterId, shipId, droneId, solarSystemId, stillOut, true, true, null, cancellationToken);

    internal Task<DroneScoop> ScoopAbandonedDroneAsync(long characterId, long shipId, long droneId, int solarSystemId, IReadOnlyCollection<long> stillOut, ModuleCondition condition, CancellationToken cancellationToken = default) =>
        ScoopDroneInSpaceAsync(characterId, shipId, droneId, solarSystemId, stillOut, true, false, condition, cancellationToken);

    private async Task<DroneScoop> ScoopDroneInSpaceAsync(long characterId, long shipId, long droneId, int solarSystemId, IReadOnlyCollection<long> stillOut, bool takeOwnership, bool checkOnly, ModuleCondition? condition, CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, characterId, cancellationToken);

        if (await items.LockAndGetAsync(connection, transaction, droneId, cancellationToken) is not { } drone
            || (!takeOwnership && drone.OwnerId != characterId) || drone.LocationId != solarSystemId || drone.Flag != InSpaceFlag
            || await LoadAsync(characterId, cancellationToken) is not { } snapshot || snapshot.Ship.Id != shipId
            || snapshot.Ship.LocationId != solarSystemId || snapshot.Ship.Flag != InSpaceFlag)
        {
            return new DroneNotThere();
        }
        await statics.EnsureTypesAsync([drone.TypeId], cancellationToken);
        if (statics.Type(drone.TypeId) is not { } type || type.CategoryId != DroneCategory)
        {
            return new DroneNotThere();
        }
        var bay = (await items.InContainerAsync(shipId, cancellationToken)).Where(i => i.Flag == DroneBayFlag).ToList();
        var reserved = new List<Item>();
        if (stillOut.Count > 0)
        {
            var rows = (await items.GetManyAsync(stillOut.Where(id => id != droneId), cancellationToken)).ToDictionary(item => item.Id);
            // Sum in the caller's order, just as when each reservation was read individually.
            foreach (var id in stillOut)
            {
                if (rows.TryGetValue(id, out var other) && other.OwnerId == characterId && other.LocationId == solarSystemId && other.Flag == InSpaceFlag)
                    reserved.Add(other);
            }
        }
        var required = ItemVolumes.Of(drone, type.GroupId, ItemVolumeOf(type), type.PackagedVolume);
        var room = new Room(CapacityAttributeOf(DroneBayFlag) is { } capacityAttribute ? snapshot.World.Get(shipId, capacityAttribute) : 0,
            await VolumeOfAsync([.. bay, .. reserved], cancellationToken));
        if (required > room.Free + RoomTolerance)
        {
            return new DroneBayFull(drone.TypeId, Math.Round(room.Free, 6), Math.Round(required, 6));
        }
        if (checkOnly)
        {
            return new DroneScoopReady();
        }
        if (takeOwnership)
        {
            await items.MoveToOwnerAsync(connection, transaction, drone.Id, characterId, shipId, DroneBayFlag, cancellationToken);
        }
        else
        {
            await items.MoveAsync(connection, transaction, drone.Id, shipId, DroneBayFlag, cancellationToken);
        }
        if (condition is not null)
            await modules.SetModuleConditionsAsync(connection, transaction, new Dictionary<long, ModuleCondition> { [drone.Id] = condition }, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new DroneScooped(new ItemChanged(drone with { OwnerId = characterId, LocationId = shipId, Flag = DroneBayFlag }, drone.LocationId, InSpaceFlag, drone.Quantity));
    }

    /// <summary>
    /// The attributes a drone has on its own: its base (the input it was made from, when it was mutated), its rolled values and its result's skill
    /// requirements. The ship's modifiers are not in this world; a launch takes the drone's numbers from the ship's world once the drone is in it.
    /// Used before the drone leaves the bay, to refuse a drone that has no operation and to count its bandwidth.
    /// </summary>
    public async Task<IReadOnlyDictionary<int, double>> DroneAttributesAsync(Item drone, CancellationToken cancellationToken = default)
    {
        var provenance = await items.Mutations.GetAsync(drone.Id, cancellationToken);
        await statics.EnsureTypesAsync(ItemDogma.TypeIdsOf(drone, provenance), cancellationToken);
        var world = new DogmaWorld(statics);
        world.Add(ItemDogma.Of(drone, drone.OwnerId, drone.LocationId, drone.Flag, mutation: provenance));
        return world.Attributes(drone.Id);
    }

    public async Task<IReadOnlyList<DroneBayCondition>> DroneBayConditionsAsync(long characterId, long shipId, IReadOnlyCollection<long> ids, CancellationToken cancellationToken = default)
    {
        var requested = ids.ToHashSet();
        var candidates = (await items.InLocationAsync(shipId, characterId, cancellationToken))
            .Where(item => requested.Contains(item.Id) && item.Flag == DroneBayFlag).ToArray();
        await statics.EnsureTypesAsync(candidates.Select(item => item.TypeId), cancellationToken);
        var drones = candidates.Where(item => statics.Type(item.TypeId)?.CategoryId == DroneCategory).ToArray();
        var conditions = await modules.ModuleConditionsAsync(drones.Select(item => item.Id), cancellationToken);
        var result = new List<DroneBayCondition>(drones.Length);
        foreach (var drone in drones)
            result.Add(new DroneBayCondition(drone, conditions.GetValueOrDefault(drone.Id, ModuleCondition.Mended),
                await DroneAttributesAsync(drone, cancellationToken)));
        return result;
    }

    /// <summary>A drone is gone (it was destroyed, or let go): its item is deleted. Returns the item as it was, or null when it was not there.</summary>
    public async Task<Item?> RemoveDroneAsync(long characterId, long droneId, CancellationToken cancellationToken = default)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, characterId, cancellationToken);
        if (await items.LockAndGetAsync(connection, transaction, droneId, cancellationToken) is not { } drone || drone.OwnerId != characterId || drone.Flag != InSpaceFlag)
        {
            return null;
        }
        await using var secureWrite = PgItemStore.AuthorizeServerSecureContainerItems(connection, transaction);
        await items.DeleteAsync(connection, transaction, drone.Id, cancellationToken);
        await modules.SetModuleConditionsAsync(connection, transaction, new Dictionary<long, ModuleCondition> { [drone.Id] = ModuleCondition.Untouched }, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return drone;
    }

    /// <summary>
    /// The drones a ship left in space when the simulation was lost are taken into the drone bay of the ship that was recovered (what the bay has no room for stays where it is: it is the
    /// character's, in the solar system). Returns how many went back.
    /// </summary>
    private async Task<int> RecoverDronesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long characterId,
        int solarSystemId,
        long shipId,
        CancellationToken cancellationToken,
        ICollection<ItemChanged>? changes = null,
        Item? onlyDrone = null)
    {
        IReadOnlyList<Item> candidates = onlyDrone is null
            ? await items.InLocationAsync(solarSystemId, characterId, cancellationToken)
            : [onlyDrone];
        var strays = candidates.Where(i => i.LocationId == solarSystemId && i.Flag == InSpaceFlag && i.Id != shipId && i.Singleton).ToList();
        if (strays.Count == 0)
        {
            return 0;
        }
        await statics.EnsureTypesAsync(strays.Select(i => i.TypeId), cancellationToken);
        var drones = strays.Where(i => statics.Type(i.TypeId)?.CategoryId == DroneCategory).OrderBy(i => i.Id).ToArray();
        if (drones.Length == 0
            || CapacityAttributeOf(DroneBayFlag) is not { } capacityAttribute
            || await LoadSelectedShipAsync(characterId, shipId, cancellationToken, settleTraining: false) is not { } snapshot)
            return 0;

        var contents = (await items.InContainerAsync(shipId, cancellationToken)).Where(i => i.Flag == DroneBayFlag);
        var room = new Room(snapshot.World.Get(shipId, capacityAttribute), await VolumeOfAsync(contents, cancellationToken));
        var returned = 0;
        foreach (var drone in drones)
        {
            var type = statics.Type(drone.TypeId)!;
            var required = ItemVolumes.Of(drone, type.GroupId, ItemVolumeOf(type), type.PackagedVolume);
            if (required > room.Free + RoomTolerance)
                continue;

            await items.MoveAsync(connection, transaction, drone.Id, shipId, DroneBayFlag, cancellationToken);
            changes?.Add(new ItemChanged(drone with { LocationId = shipId, Flag = DroneBayFlag }, drone.LocationId, drone.Flag, drone.Quantity));
            room = room with { Used = room.Used + required };
            returned++;
        }
        return returned;
    }

    /// <summary>Recover just the missing ball. Other drones in the same system may still be flying.</summary>
    internal async Task<ItemChanged?> RecoverStrandedDroneAsync(long characterId, long droneId, int systemId, CancellationToken cancellationToken)
    {
        var drone = await items.GetAsync(droneId, cancellationToken);
        if (drone is not { Flag: InSpaceFlag } || drone.OwnerId != characterId || drone.LocationId != systemId)
            return null;
        return (await RecoverStrandedDronesAsync(drone, cancellationToken)).SingleOrDefault();
    }

    public Task<IReadOnlyList<ItemChanged>> RecoverStrandedDronesAfterSimulationLossAsync(CancellationToken cancellationToken = default) =>
        RecoverStrandedDronesAsync(null, cancellationToken);

    private async Task<IReadOnlyList<ItemChanged>> RecoverStrandedDronesAsync(Item? onlyDrone, CancellationToken cancellationToken)
    {
        IReadOnlyList<Item> inSpace = onlyDrone is null
            ? await items.InFlagAsync(InSpaceFlag, cancellationToken).ConfigureAwait(false)
            : [onlyDrone];
        if (inSpace.Count == 0)
            return [];

        await statics.EnsureTypesAsync(inSpace.Select(item => item.TypeId), cancellationToken).ConfigureAwait(false);
        var drones = inSpace.Where(item => statics.Type(item.TypeId)?.CategoryId == DroneCategory).ToArray();
        if (drones.Length == 0)
            return [];

        var changes = new List<ItemChanged>();
        foreach (var owner in drones.GroupBy(item => item.OwnerId).OrderBy(group => group.Key))
        {
            await using var connection = await source.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await LockAsync(connection, transaction, owner.Key, cancellationToken).ConfigureAwait(false);
            if (onlyDrone is not null)
            {
                var current = await items.LockAndGetAsync(connection, transaction, onlyDrone.Id, cancellationToken);
                if (current is not { Flag: InSpaceFlag } || current.OwnerId != owner.Key || current.LocationId != onlyDrone.LocationId)
                    continue;
                onlyDrone = current;
            }
            if (await characters.LockAndGetAsync(connection, transaction, owner.Key, cancellationToken).ConfigureAwait(false) is not { } character)
                continue;
            var hangar = character.StationId > 0 ? character.StationId : character.HomeStationId;
            if (hangar <= 0)
                continue;

            var bayChanges = new List<ItemChanged>();
            if (character.ShipId is { } activeShipId
                && await items.LockAndGetAsync(connection, transaction, activeShipId, cancellationToken).ConfigureAwait(false) is { } activeShip
                && activeShip.OwnerId == owner.Key && activeShip.Flag == InSpaceFlag
                && activeShip.LocationId is > 0 and <= int.MaxValue)
            {
                await RecoverDronesAsync(connection, transaction, owner.Key, (int)activeShip.LocationId, activeShip.Id,
                    cancellationToken, bayChanges, onlyDrone).ConfigureAwait(false);
                changes.AddRange(bayChanges);
            }
            var recoveredToBay = bayChanges.Select(change => change.After.Id).ToHashSet();
            foreach (var candidate in owner)
            {
                if (recoveredToBay.Contains(candidate.Id))
                    continue;
                if (await items.LockAndGetAsync(connection, transaction, candidate.Id, cancellationToken).ConfigureAwait(false) is not { } item
                    || item.OwnerId != owner.Key || item.LocationId != candidate.LocationId || item.Flag != InSpaceFlag
                    || statics.Type(item.TypeId)?.CategoryId != DroneCategory)
                    continue;

                await items.MoveAsync(connection, transaction, item.Id, hangar, ItemFlags.Hangar, cancellationToken).ConfigureAwait(false);
                changes.Add(new ItemChanged(item with { LocationId = hangar, Flag = ItemFlags.Hangar }, item.LocationId, item.Flag, item.Quantity));
            }
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        return changes.AsReadOnly();
    }

    /// <summary>The in-space <c>invbroker.GetCapacity(87)</c> answer: the active ship's drone capacity and the volume physically in its bay.</summary>
    public async Task<Room?> DroneBayRoomInSpaceAsync(long characterId, long shipId, int solarSystemId, CancellationToken cancellationToken = default)
    {
        if (await items.GetAsync(shipId, cancellationToken) is not { } ship
            || ship.OwnerId != characterId || ship.LocationId != solarSystemId || ship.Flag != InSpaceFlag
            || await LoadAsync(characterId, cancellationToken) is not { } snapshot || snapshot.Ship.Id != shipId
            || snapshot.Ship.LocationId != solarSystemId || snapshot.Ship.Flag != InSpaceFlag)
        {
            return null;
        }

        var contents = (await items.InContainerAsync(shipId, cancellationToken)).Where(i => i.Flag == DroneBayFlag);
        return new Room(CapacityAttributeOf(DroneBayFlag) is { } capacityAttribute ? snapshot.World.Get(shipId, capacityAttribute) : 0,
            await VolumeOfAsync(contents, cancellationToken));
    }

    /// <summary>The in-space <c>invbroker.Add</c> destination for a drone bay. A valid Add moves one owned drone item into the active ship's bay.</summary>
}
