using Eve.Dogma;
using Eve.Fitting;
using Eve.Inventory;

namespace Eve.Ships;

/// <summary>
/// <c>AssembleShip</c>: assemble a packaged hull in place. In a station hangar a Strategic Cruiser takes its subsystems in the same transaction.
/// </summary>
public sealed partial class CharacterShips
{
    private const int ShipCategory = 6, SubsystemCategory = 32;

    public const int ShipNameMaxLength = 32;

    /// <summary>
    /// Assembles the character's packaged ships in the hangar or active cargo hold at <paramref name="locationId"/>. Ships that cannot be assembled are left out (the
    /// reference leaves them out, and logs why). Answers what changed of each ship that was assembled, in the order asked.
    /// </summary>
    public async Task<IReadOnlyList<ShipChanged>> AssembleAsync(
        long characterId, long locationId, IReadOnlyList<long> shipIds, IReadOnlyList<long> subsystemIds, string? name,
        CancellationToken cancellationToken = default, bool inShipCargo = false, long? subsystemContainerId = null)
    {
        var changes = new List<ShipChanged>();
        foreach (var shipId in shipIds.Distinct())
        {
            if (await AssembleOneAsync(characterId, locationId, shipId, subsystemIds, name, inShipCargo, subsystemContainerId, cancellationToken) is { } changed)
            {
                changes.Add(changed);
            }
        }
        return changes;
    }

    /// <summary>Assembles one container from a docked stack while keeping the other units in place.</summary>
    public async Task<ShipOutcome> AssembleCargoContainerAsync(long characterId, long dockedLocation, long itemId,
        Func<Item, CancellationToken, ValueTask<bool>> canTakeCorporationItem, CancellationToken token, long? auditTimeMs = null)
    {
        await using var connection = await source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await LockAsync(connection, transaction, characterId, token);
        if (await characters.LockAndGetAsync(connection, transaction, characterId, token) is not { } character
            || (character.StructureId ?? character.StationId) != dockedLocation
            || await items.LockAndGetAsync(connection, transaction, itemId, token) is not { Singleton: false } item)
            return new NothingHappened();

        await statics.EnsureTypesAsync([item.TypeId], token);
        if (statics.Type(item.TypeId) is not { } type || !IsCargoContainerType(type)
            || await items.IsInCustodyAsync(connection, transaction, item, token))
            return new NothingHappened();

        if (item.OwnerId != characterId)
        {
            if (item.OwnerId != character.CorporationId || !await canTakeCorporationItem(item, token))
                return new NothingHappened();
        }
        else if (item.LocationId != dockedLocation || item.Flag != ItemFlags.Hangar)
        {
            if (item.Flag != CargoFlag ||
                await items.LockAndGetAsync(connection, transaction, item.LocationId, token) is not
                    { Singleton: true, Flag: ItemFlags.Hangar } carrier ||
                carrier.OwnerId != characterId || carrier.LocationId != dockedLocation)
                return new NothingHappened();
            await statics.EnsureTypesAsync([carrier.TypeId], token);
            if (statics.Type(carrier.TypeId) is not { CategoryId: ShipCategory }
                || await RoomAsync(characterId, carrier.Id, CargoFlag, token, settleTraining: false) is not { } room)
                return new NothingHappened();
            var unpackedVolume = ItemVolumeOf(type);
            var extraVolume = unpackedVolume - ItemVolumes.Packaged(item.TypeId, type.GroupId, unpackedVolume, type.PackagedVolume);
            var available = Math.Max(0, room.Capacity - room.Used);
            if (extraVolume > available + RoomTolerance)
                return new ShipRefused(ShipRefusal.NotEnoughCargoSpace, Available: available, Volume: extraVolume);
        }

        var unit = item.Quantity > 1
            ? await items.MoveStackAsync(connection, transaction, item, 1, item.OwnerId, item.LocationId, item.Flag, token)
            : item;
        await items.MakeSingletonAsync(connection, transaction, unit.Id, token);
        if (auditTimeMs is { } time && type.GroupId == 448)
        {
            var config = await items.ReadSecureConfigurationAsync(connection, transaction, unit.Id, token);
            await items.SetSecureConfigurationAsync(connection, transaction, unit.Id, config, token);
            await items.AppendSecureLogAsync(connection, transaction, unit.Id,
                new(0, time, dockedLocation, unit.LocationId, unit.Flag, characterId, 1, unit.OwnerId, unit.TypeId, true), token);
        }
        await transaction.CommitAsync(token);

        var changes = new List<ItemChanged>();
        if (unit.Id != item.Id)
            changes.Add(new ItemChanged(item with { Quantity = item.Quantity - 1 }, item.LocationId, item.Flag, item.Quantity));
        changes.Add(new ItemChanged(unit with { Singleton = true, Quantity = 1 },
            unit.Id == item.Id ? item.LocationId : 0, item.Flag, unit.Id == item.Id ? item.Quantity : 0));
        return new ShipChanged(unit.Id, 0, [], [], changes);
    }

    private async Task<ShipChanged?> AssembleOneAsync(
        long characterId, long locationId, long shipId, IReadOnlyList<long> subsystemIds, string? name, bool inShipCargo,
        long? subsystemContainerId, CancellationToken cancellationToken)
    {
        var before = await LoadShipAsync(characterId, shipId, cancellationToken);
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, characterId, cancellationToken);
        if (!inShipCargo && (await characters.LockAndGetAsync(connection, transaction, characterId, cancellationToken) is not { } character
            || (character.StructureId ?? character.StationId) != locationId))
            return null;
        if (await items.LockAndGetAsync(connection, transaction, shipId, cancellationToken) is not { } ship
            || ship.OwnerId != characterId || ship.LocationId != locationId || ship.Flag != (inShipCargo ? CargoFlag : ItemFlags.Hangar) || ship.Singleton)
        {
            return null;
        }
        await statics.EnsureTypesAsync([ship.TypeId], cancellationToken);
        if (statics.Type(ship.TypeId) is not { CategoryId: ShipCategory } shipType)
        {
            return null;
        }

        if (inShipCargo)
        {
            if (shipType.GroupId == StrategicCruisers.GroupId
                || await LoadSelectedShipAsync(characterId, null, cancellationToken, settleTraining: false) is not { } carrier
                || carrier.Ship.Id != locationId || carrier.Ship.Flag != InSpaceFlag || carrier.Ship.LocationId != carrier.Character.SolarSystemId
                || CapacityAttributeOf(CargoFlag) is not { } capacityAttribute)
                return null;
            var volume = ItemVolumeOf(shipType);
            var extraVolume = volume - ItemVolumes.Packaged(ship.TypeId, shipType.GroupId, volume, shipType.PackagedVolume);
            var cargo = (await items.InContainerAsync(locationId, cancellationToken)).Where(item => item.Flag == CargoFlag);
            if (await VolumeOfAsync(cargo, cancellationToken) + extraVolume > carrier.World.Get(locationId, capacityAttribute) + RoomTolerance)
                return null;
        }

        // FitShips assembles one hull from a packaged stack. Split exactly one hull in this
        // transaction so changing its packaging state cannot consume the other hulls.
        var assemblyShip = ship.Quantity > 1
            ? await items.MoveStackAsync(connection, transaction, ship, 1, characterId, locationId, ship.Flag, cancellationToken)
            : ship;

        var plan = new List<(Item Subsystem, int Flag)>();
        if (shipType.GroupId == StrategicCruisers.GroupId)
        {
            if (subsystemContainerId is { } containerId)
            {
                if (await items.LockAndGetAsync(connection, transaction, containerId, cancellationToken) is not
                    { Singleton: true, Flag: ItemFlags.Hangar } container || container.OwnerId != characterId || container.LocationId != locationId)
                    return null;
                await statics.EnsureTypesAsync([container.TypeId], cancellationToken);
                if (statics.Type(container.TypeId) is not { } containerType || !IsCargoContainerType(containerType))
                    return null;
            }
            if (await PlanSubsystemsAsync(connection, transaction, characterId, subsystemContainerId ?? locationId,
                    subsystemContainerId is null, assemblyShip, subsystemIds, cancellationToken) is not { } chosen)
            {
                return null;
            }
            plan.AddRange(chosen);
        }

        var moved = new List<ItemMoved>();
        var stacks = new List<ItemChanged>();
        foreach (var (subsystem, flag) in plan)
        {
            Item fitted;
            if (subsystem.Singleton)
            {
                await items.MoveAsync(connection, transaction, subsystem.Id, assemblyShip.Id, flag, cancellationToken);
                fitted = subsystem with { LocationId = assemblyShip.Id, Flag = flag };
            }
            else
            {
                fitted = await items.MoveStackAsync(connection, transaction, subsystem, 1, characterId, assemblyShip.Id, flag, cancellationToken);
                await items.MakeSingletonAsync(connection, transaction, fitted.Id, cancellationToken);
                fitted = fitted with { Singleton = true };
                if (fitted.Id != subsystem.Id)
                    stacks.Add(new ItemChanged(subsystem with { Quantity = subsystem.Quantity - 1 },
                        subsystem.LocationId, subsystem.Flag, subsystem.Quantity));
            }
            await modules.SetAsync(connection, transaction, fitted.Id, ItemState.Offline, cancellationToken);
            moved.Add(new ItemMoved(fitted, subsystem.LocationId, subsystem.Flag));
        }
        await items.MakeSingletonAsync(connection, transaction, assemblyShip.Id, cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        var label = NormalizeName(name);
        var assembled = assemblyShip with { Singleton = true, Quantity = 1 };
        if (label is not null && await items.SetCustomNameAsync(assemblyShip.Id, label, cancellationToken))
        {
            assembled = assembled with { CustomName = label };
        }
        var after = await LoadShipAsync(characterId, assemblyShip.Id, cancellationToken);
        var events = before is null || after is null
            ? []
            : ShipChanges(assemblyShip.Id, before.World.Attributes(ship.Id), after.World.Attributes(assemblyShip.Id)).Cast<DogmaEvent>().ToList();
        if (assemblyShip.Id != ship.Id)
            stacks.Add(new ItemChanged(ship with { Quantity = ship.Quantity - 1 }, ship.LocationId, ship.Flag, ship.Quantity));
        stacks.Add(new ItemChanged(assembled, ship.LocationId, ship.Flag, assemblyShip.Id == ship.Id ? ship.Quantity : 0));
        return new ShipChanged(assemblyShip.Id, assemblyShip.Id, moved, events, stacks);
    }

    /// <summary>
    /// The subsystems a Strategic Cruiser takes to be complete: one chosen subsystem for each class the hull lacks, from the selected supply inventory, for this hull, and
    /// no class chosen twice. Null when the hull already has duplicate subsystems or the choice does not complete it.
    /// </summary>
    private async Task<List<(Item Subsystem, int Flag)>?> PlanSubsystemsAsync(
        Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction transaction, long characterId, long sourceId, bool fromHangar, Item ship,
        IReadOnlyList<long> subsystemIds, CancellationToken cancellationToken)
    {
        var contents = await items.InLocationAsync(ship.Id, characterId, cancellationToken);
        await statics.EnsureTypesAsync(contents.Select(i => i.TypeId), cancellationToken);
        var fittedFlags = contents.Where(i => IsSubsystem(i.TypeId)).Select(i => i.Flag).ToList();
        if (fittedFlags.Count != fittedFlags.Distinct().Count())
        {
            return null;
        }
        var missing = StrategicCruisers.Missing(fittedFlags);
        var chosen = new List<(Item Subsystem, int Flag)>();
        var taken = new HashSet<int>();
        foreach (var id in subsystemIds.Distinct())
        {
            if (await items.LockAndGetAsync(connection, transaction, id, cancellationToken) is not { } subsystem
                || subsystem.OwnerId != characterId || subsystem.LocationId != sourceId || fromHangar && subsystem.Flag != ItemFlags.Hangar
                || subsystem.Quantity <= 0)
            {
                return null;
            }
            await statics.EnsureTypesAsync([subsystem.TypeId], cancellationToken);
            if (!IsSubsystem(subsystem.TypeId) || statics.Type(subsystem.TypeId) is not { } type)
            {
                return null;
            }
            if (!type.Attributes.TryGetValue(StrategicCruisers.FitsToShipTypeAttribute, out var fitsTo) || (int)fitsTo != ship.TypeId
                || !type.Attributes.TryGetValue(StrategicCruisers.SubSystemSlotAttribute, out var slot))
            {
                return null;
            }
            var flag = (int)slot;
            if (!missing.Contains(flag) || !taken.Add(flag))
            {
                return null;
            }
            chosen.Add((subsystem, flag));
        }
        return chosen.Count == missing.Count ? chosen : null;
    }

    private bool IsSubsystem(int typeId) => statics.Type(typeId)?.CategoryId == SubsystemCategory;

    public static string? NormalizeName(string? name)
    {
        if (name is null)
        {
            return null;
        }
        var label = System.Text.RegularExpressions.Regex.Replace(name, "[\r\n]+", " ").Trim();
        if (label.Length > ShipNameMaxLength)
        {
            label = label[..ShipNameMaxLength].Trim();
        }
        return label.Length == 0 ? null : label;
    }
}
