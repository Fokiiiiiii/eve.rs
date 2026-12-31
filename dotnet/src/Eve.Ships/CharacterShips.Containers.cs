using Eve.Dogma;
using Eve.Fitting;
using Eve.Inventory;
using Npgsql;

namespace Eve.Ships;

/// <summary>
/// Cans and wrecks in space as the character's ship deals with them: cargo jettisoned into a can, and goods moved between the ship's hold and what a can or a wreck
/// holds. A can is an item of its own (it is in the solar system, and what is in it is in it); the simulation only has its ball (see <c>SpaceContainers</c>). What a pilot may
/// open, and from how far, is decided before these are called; here is what is moved, with the stacks read under their row locks as the market does.
/// </summary>
public sealed partial class CharacterShips
{
    /// <summary>The type of the can cargo is jettisoned into (<c>Cargo Container</c>).</summary>
    public const int CargoContainerTypeId = 23;
    public const int PosShipMaintenanceArrayGroup = 363;
    public const int PosCorporateHangarArrayGroup = 471;
    private const int PosAssemblyArrayGroup = 397;
    private const int PosLaboratoryGroup = 413;
    private const int PosPersonalHangarGroup = 1212;
    public const int PosLaserBatteryGroup = 430;

    // The initial inventory flag from invControllers.py. Only lasers have a second, reserve bay.
    public static int? PosStorageFlag(TypeDef? type) => type switch
    {
        { CategoryId: 23, GroupId: PosCorporateHangarArrayGroup or PosAssemblyArrayGroup or PosLaboratoryGroup } => ItemFlags.CorpSAG1,
        { CategoryId: 23, GroupId: PosPersonalHangarGroup } => ItemFlags.Hangar,
        { CategoryId: 23 } when AmmoRules.ChargeGroupAttributes.Any(id => type.Attributes.GetValueOrDefault(id) > 0) => ItemFlags.HiSlot0,
        _ => null,
    };

    public static bool IsPosStorageBay(TypeDef type, int flag) => PosStorageFlag(type) switch
    {
        ItemFlags.CorpSAG1 => flag is >= ItemFlags.CorpSAG1 and <= ItemFlags.CorpSAG7,
        ItemFlags.Hangar => flag == ItemFlags.Hangar,
        ItemFlags.HiSlot0 => flag == ItemFlags.HiSlot0 || type.GroupId == PosLaserBatteryGroup && flag == ContainerFlag,
        _ => false,
    };

    public static bool BatteryAccepts(DogmaStatic statics, TypeDef battery, TypeDef? charge) =>
        charge is { CategoryId: 8 } && AmmoRules.Capacity(statics, battery, charge) > 0;

    /// <summary>The flag what is in a can (or a wreck) is kept under.</summary>
    public const int ContainerFlag = 0;

    /// <summary>The holds of a ship that can be emptied into a can in space: the cargo hold (the reference lists the specialised holds too).</summary>
    /// <summary>The item flags the pinned client allows a pilot to empty into a can in space.</summary>
    public static bool IsJettisonable(int flag) => flag is CargoFlag or 134 or 135 or 136 or 143 or 149 or 172 or 181 or 182 or 185 or 188;

    public async Task<long> AllocateSiloIdAsync(CancellationToken token)
    {
        await using var connection = await source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        var id = await items.AllocateItemIdAsync(connection, transaction, token);
        await transaction.CommitAsync(token);
        return id;
    }

    public async Task<long> CreateReagentCanAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long character, SpaceItem pose, int reagent, long quantity, CancellationToken token)
    {
        var id = await items.CreateAsync(connection, transaction,
            new NewItem(CargoContainerTypeId, character, pose.SolarSystemId, InSpaceFlag, 1, true, "Orbital Skyhook Reagents"), token);
        await items.CreateAsync(connection, transaction, new NewItem(reagent, character, id, ContainerFlag, quantity), token);
        await _wreckSpaceItems.SaveAsync(connection, transaction, pose with { ItemId = id }, token);
        return id;
    }

    /// <summary>The can for cargo a pilot jettisons: an item of the character's, in the solar system, with nothing in it yet.</summary>
    public async Task<Item> CreateCanAsync(
        long characterId,
        int solarSystemId,
        CancellationToken cancellationToken = default,
        RunSpaceItemScope? runSpaceScope = null)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        RunSpaceItemProvenance? provenance = null;
        if (runSpaceScope is not null)
        {
            ValidateRunSpaceScope(runSpaceScope, characterId, solarSystemId, requireSettlementKey: false);
            await LockAsync(connection, transaction, characterId, cancellationToken);
            if (await characters.GetAsync(characterId, cancellationToken) is not { ShipId: { } shipId } character ||
                character.SolarSystemId != solarSystemId)
            {
                throw new InvalidOperationException("A run-space can requires the recipient's active ship in the scoped system.");
            }
            var ship = await items.LockAndGetAsync(connection, transaction, shipId, cancellationToken);
            if (ship is null || ship.OwnerId != characterId || ship.LocationId != solarSystemId ||
                ship.Flag != InSpaceFlag || ship.TypeId == CapsuleTypeId)
            {
                throw new InvalidOperationException("The run-space can source ship no longer matches the active character ship.");
            }
            provenance = new RunSpaceItemProvenance(
                runSpaceScope, RunSpaceItemRole.Can, characterId, ship.Id, ship.Id);
        }

        var id = await items.CreateAsync(
            connection,
            transaction,
            new NewItem(CargoContainerTypeId, characterId, solarSystemId, InSpaceFlag, 1, Singleton: true)
            {
                RunSpaceProvenance = provenance,
            },
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return (await items.GetAsync(id, cancellationToken))!;
    }

    private static void ValidateRunSpaceScope(
        RunSpaceItemScope scope,
        long characterId,
        long solarSystemId,
        bool requireSettlementKey)
    {
        if (scope.ContentId == Guid.Empty || scope.InstanceId <= 0 || scope.RoomOrdinal is < 1 or > 3 ||
            scope.SpaceLocationId <= 0 || scope.RecipientCharacterId <= 0 ||
            (scope.SettlementKey is not null && string.IsNullOrWhiteSpace(scope.SettlementKey)))
        {
            throw new ArgumentException("The run-space item scope is invalid.", nameof(scope));
        }
        if (scope.RecipientCharacterId != characterId || scope.SpaceLocationId != solarSystemId)
        {
            throw new ArgumentException("The run-space item scope does not match the authorized character and system.", nameof(scope));
        }
        if (requireSettlementKey && string.IsNullOrWhiteSpace(scope.SettlementKey))
        {
            throw new ArgumentException("Death-created run-space items require a settlement key.", nameof(scope));
        }
    }

    /// <summary>
    /// Takes a can or a wreck out of the world (and what is in it, when <paramref name="withContents"/>): a can that could not be put in space, one that was emptied, one
    /// whose time ran out. Returns the item that was removed, or null when there was none.
    /// </summary>
    public async Task<Item?> RemoveContainerAsync(long containerId, bool withContents, CancellationToken cancellationToken = default)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var removed = await RemoveContainerAsync(connection, transaction, containerId, withContents, cancellationToken);
        if (removed is not null)
            await transaction.CommitAsync(cancellationToken);
        return removed;
    }

    /// <summary>Removes a container and, when requested, its current contents inside the caller's transaction.</summary>
    public async Task<Item?> RemoveContainerAsync(
        Npgsql.NpgsqlConnection connection,
        Npgsql.NpgsqlTransaction transaction,
        long containerId,
        bool withContents,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        if (await items.LockAndGetAsync(connection, transaction, containerId, cancellationToken) is not { } container)
            return null;

        await using var secureWrite = PgItemStore.AuthorizeServerSecureContainerItems(connection, transaction);
        if (withContents)
            await RemoveContainerContentsAsync(connection, transaction, containerId, new HashSet<long>(), cancellationToken);
        else if ((await items.InContainerAsync(connection, transaction, containerId, cancellationToken)).Count > 0)
            return null; // somebody put goods in since it was seen empty; a move into it waits for this lock

        await items.DeleteAsync(connection, transaction, containerId, cancellationToken);
        return container;
    }

    /// <summary>Removes a due placement and its inventory together after locking both rows.</summary>
    public async Task<bool> RemoveExpiredSpaceContainerAsync(PgSpaceItemStore spaceItems, SpaceItem due, long now,
        Func<SpaceItem, Item, bool> remainsInSpace, CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var item = await items.LockAndGetAsync(connection, transaction, due.ItemId, cancellationToken);
        var current = await spaceItems.GetAsync(connection, transaction, due.ItemId, cancellationToken, forUpdate: true);
        if (current is null || current.SolarSystemId != due.SolarSystemId || current.Kind != due.Kind ||
            current.MoonExtractionId != 0 || current.ExpiresAtMs > now)
            return false;

        if (item is { Flag: InSpaceFlag, RunSpaceProvenance: null } && item.LocationId == current.SolarSystemId)
        {
            await statics.EnsureTypesAsync([item.TypeId], cancellationToken);
            var type = statics.Type(item.TypeId);
            if (type is null)
                return false;
            if (type.CategoryId != 6)
            {
                if (remainsInSpace(current, item))
                    return false;
                await RemoveContainerAsync(connection, transaction, item.Id, withContents: true, cancellationToken);
            }
            else if (current.CharacterId == item.OwnerId && current.LauncherId == 0 &&
                await characters.HasActiveShipAsync(connection, transaction, item.Id, cancellationToken))
            {
                await spaceItems.SaveAsync(connection, transaction,
                    current with { Kind = SpaceItemKind.ActiveShip, ExpiresAtMs = long.MaxValue }, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return false;
            }
        }

        if (!await spaceItems.RemoveExpiredAsync(connection, transaction, current, cancellationToken))
            return false;
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private async Task RemoveContainerContentsAsync(
        Npgsql.NpgsqlConnection connection,
        Npgsql.NpgsqlTransaction transaction,
        long containerId,
        HashSet<long> ancestors,
        CancellationToken cancellationToken)
    {
        if (!ancestors.Add(containerId))
            throw new InvalidOperationException("A cycle exists in the container contents.");

        foreach (var snapshot in await items.LockContainerAsync(connection, transaction, containerId, cancellationToken))
        {
            if (snapshot.LocationId != containerId)
                continue;

            var child = await items.LockAndGetAsync(connection, transaction, snapshot.Id, cancellationToken);
            if (child is null || child.LocationId != containerId)
                continue;
            if (ancestors.Contains(child.Id))
                throw new InvalidOperationException("A cycle exists in the container contents.");

            await RemoveContainerContentsAsync(connection, transaction, child.Id, ancestors, cancellationToken);

            var current = await items.LockAndGetAsync(connection, transaction, child.Id, cancellationToken);
            if (current is null || current.LocationId != containerId)
                continue;
            await items.DeleteAsync(connection, transaction, child.Id, cancellationToken);
        }

        ancestors.Remove(containerId);
    }

    /// <summary>
    /// The stacks in the ship's hold go into the can, whole and with the ids they have, in the order asked. What is not the character's, not in the ship's hold or is not a thing
    /// that can be jettisoned stays where it is (it is not in the answer). Each stack is told as what it was before: where it was and the flag.
    /// </summary>
    public async Task<IReadOnlyList<ItemChanged>> JettisonIntoAsync(long characterId, long shipId, long canId, IReadOnlyList<long> itemIds, CancellationToken cancellationToken = default)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, characterId, cancellationToken);

        var moved = new List<ItemChanged>();
        foreach (var id in itemIds.Distinct())
        {
            if (await items.LockAndGetAsync(connection, transaction, id, cancellationToken) is not { } item
                || item.OwnerId != characterId || item.LocationId != shipId || !IsJettisonable(item.Flag) || item.Id == canId)
            {
                continue;
            }
            await items.MoveAsync(connection, transaction, item.Id, canId, ContainerFlag, cancellationToken);
            moved.Add(new ItemChanged(item with { LocationId = canId, Flag = ContainerFlag }, shipId, item.Flag, item.Quantity));
        }
        await transaction.CommitAsync(cancellationToken);
        return moved;
    }

    public bool IsCargoContainerType(TypeDef type) => IsCargoContainerType(statics, type);

    internal static bool IsCargoContainerType(DogmaStatic statics, TypeDef type)
    {
        if (type.TypeId == CargoContainerTypeId) return true;
        var capacityAttribute = statics.AttributeId("capacity");
        return statics.GroupName(type.GroupId).Contains("container", StringComparison.OrdinalIgnoreCase)
            && capacityAttribute is { } attribute
            && type.Attributes.GetValueOrDefault(attribute, 0) > 0;
    }

    public async Task<ShipRefused?> ContainerNestingRefusalAsync(
        IReadOnlyCollection<int> itemTypeIds, int destinationTypeId, CancellationToken cancellationToken = default)
    {
        await statics.EnsureTypesAsync(itemTypeIds.Append(destinationTypeId).Distinct().ToArray(), cancellationToken);
        if (statics.Type(destinationTypeId) is not { } destinationType || !IsCargoContainerType(destinationType))
            return null;
        var restricted = itemTypeIds.Where(statics.IsAcademyType).Distinct().Order().ToArray();
        if (restricted.Length > 0)
            return new ShipRefused(ShipRefusal.CannotAddToContainer) { RestrictedTypes = restricted };
        foreach (var itemTypeId in itemTypeIds.Distinct())
        {
            if (statics.Type(itemTypeId) is { } itemType && IsCargoContainerType(itemType))
                return new ShipRefused(ShipRefusal.ContainerNesting, ModuleTypeId: itemTypeId);
        }
        return null;
    }

    /// <summary>How big a can or a wreck is (its type's capacity) and how much is in it.</summary>
    public async Task<Room?> ContainerRoomAsync(long containerId, CancellationToken cancellationToken = default)
    {
        if (await items.GetAsync(containerId, cancellationToken) is not { Singleton: true, Quantity: 1 } container)
            return null;
        await statics.EnsureTypesAsync([container.TypeId], cancellationToken);
        if (statics.Type(container.TypeId) is not { } type ||
            !IsCargoContainerType(type) && type.GroupId is not (1246 or 1250) && type is not { CategoryId: 23, GroupId: PosShipMaintenanceArrayGroup } &&
            PosStorageFlag(type) != ItemFlags.CorpSAG1)
            return null;
        var capacity = statics.AttributeId("capacity") is { } attribute
            ? type.Attributes.GetValueOrDefault(attribute, 0)
            : 0;
        return new Room(capacity, await VolumeOfAsync(await items.InContainerAsync(containerId, cancellationToken), cancellationToken));
    }

    public async Task<bool> IsOwnedDockedInventoryAsync(long itemId, long ownerId, long stationId, CancellationToken cancellationToken)
    {
        var seen = new HashSet<long>();
        var current = itemId;
        for (var depth = 0; depth < 32; depth++)
        {
            if (current == stationId) return true;
            if (!seen.Add(current)
                || await items.GetAsync(current, cancellationToken) is not { OwnerId: var owner, LocationId: var parentLocation, TypeId: var typeId }
                || owner != ownerId)
                return false;
            await statics.EnsureTypesAsync([typeId], cancellationToken);
            if (statics.Type(typeId) is not { } type
                || (!string.Equals(statics.CategoryName(type.CategoryId), "Ship", StringComparison.OrdinalIgnoreCase)
                    && !IsCargoContainerType(type)))
                return false;
            current = parentLocation;
        }
        return false;
    }

    public async Task<bool> IsOwnedDockedContainerAsync(long containerId, long ownerId, long stationId, CancellationToken cancellationToken = default)
    {
        if (await items.GetAsync(containerId, cancellationToken) is not { OwnerId: var owner, Singleton: true, Quantity: 1, TypeId: var typeId }
            || owner != ownerId)
            return false;
        await statics.EnsureTypesAsync([typeId], cancellationToken);
        return statics.Type(typeId) is { } type && IsCargoContainerType(type)
            && await IsOwnedDockedInventoryAsync(containerId, ownerId, stationId, cancellationToken);
    }

    private async Task<bool> IsNestedUnderAsync(long itemId, long ancestorId, CancellationToken cancellationToken)
    {
        var current = itemId;
        for (var depth = 0; depth < 32; depth++)
        {
            if (current == ancestorId) return true;
            if (current <= 0 || await items.GetAsync(current, cancellationToken) is not { } item)
                return false;
            current = item.LocationId;
        }
        return false;
    }

    /// <summary>Moves an owned item between the docked hangar and an owned cargo container in one transaction.</summary>
    public async Task<ShipOutcome> MoveContainerAsync(
        long characterId, long itemId, long sourceLocationId, long destinationLocationId,
        long? quantity, int? requestedFlag = null, CancellationToken cancellationToken = default, long? sourceOwnerId = null,
        long? destinationOwnerId = null, int? structureSourceFlag = null, (long StationId, int Flag)? officeSource = null,
        Func<NpgsqlConnection, NpgsqlTransaction, CancellationToken, Task<bool>>? authorizeOfficeTake = null)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, characterId, cancellationToken);
        if (await characters.GetAsync(characterId, cancellationToken) is not { } character)
            return new NothingHappened();
        var dockedLocation = character.StructureId ?? character.StationId;
        if (dockedLocation <= 0
            || await items.LockAndGetAsync(connection, transaction, itemId, cancellationToken) is not { } item
            || (item.OwnerId != characterId && item.OwnerId != sourceOwnerId) || item.LocationId != sourceLocationId
            || item.Flag == ItemFlags.StructureDeed
            || structureSourceFlag is { } sourceFlag && (dockedLocation != sourceLocationId
                || sourceFlag != item.Flag || item.OwnerId != sourceOwnerId)
            || officeSource is { } office && (item.Flag != office.Flag || item.OwnerId != sourceOwnerId
                || character.StructureId is not null || character.StationId != office.StationId)
            || item.Id == sourceLocationId || item.Id == destinationLocationId
            || officeSource is null && sourceLocationId != dockedLocation &&
                !await IsOwnedDockedInventoryAsync(sourceLocationId, sourceOwnerId ?? characterId, dockedLocation, cancellationToken))
            return new NothingHappened();
        if (sourceOwnerId is not null && structureSourceFlag is null && (authorizeOfficeTake is null ||
            !await authorizeOfficeTake(connection, transaction, cancellationToken)))
            return new NothingHappened();
        if (structureSourceFlag is not null && (character.CorporationId != sourceOwnerId || character.ShipId is not { } activeId
                || await items.GetAsync(activeId, cancellationToken) is not { Flag: ItemFlags.Hangar } activeShip
                || activeShip.LocationId != dockedLocation))
            return new NothingHappened();

        var toHangar = destinationLocationId == dockedLocation;
        var destinationItemOwnerId = destinationOwnerId ?? characterId;
        var inPlace = sourceLocationId == destinationLocationId;
        var splits = quantity is { } some && !item.Singleton && some < item.Quantity;
        if (inPlace && (toHangar || !splits || destinationItemOwnerId != item.OwnerId || item.Flag == ItemFlags.Locked))
            return new NothingHappened();
        Item? container = null;
        var destinationFlag = ItemFlags.Hangar;
        if (toHangar)
        {
            if (requestedFlag is not null and not 0 and not ItemFlags.Hangar)
                return new NothingHappened();
        }
        else
        {
            if (requestedFlag is not null and not 0
                || await items.LockAndGetAsync(connection, transaction, destinationLocationId, cancellationToken) is not { } target
                || (target.OwnerId != characterId && target.OwnerId != destinationOwnerId)
                || !target.Singleton || target.Quantity != 1
                || !await IsOwnedDockedInventoryAsync(target.Id, destinationOwnerId ?? characterId, dockedLocation, cancellationToken)
                || target.Id == item.Id)
                return new NothingHappened();
            await statics.EnsureTypesAsync([target.TypeId], cancellationToken);
            if (statics.Type(target.TypeId) is not { } targetType || !IsCargoContainerType(targetType)
                || await IsNestedUnderAsync(target.Id, item.Id, cancellationToken))
                return new NothingHappened();
            if (!inPlace && await ContainerNestingRefusalAsync([item.TypeId], target.TypeId, cancellationToken) is { } nesting)
                return nesting;
            await items.LockContainerAsync(connection, transaction, target.Id, cancellationToken);
            container = target;
            destinationFlag = inPlace ? item.Flag : targetType.GroupId == 448
                ? await items.AuditDepositFlagAsync(connection, transaction, target.Id, cancellationToken) : ContainerFlag;
        }

        if (quantity is { } asked && !item.Singleton && (asked <= 0 || asked > item.Quantity))
            return new NothingHappened();
        var moving = splits ? quantity!.Value : item.Quantity;
        if (!inPlace && container is not null && await RefuseWhatDoesNotFitContainerAsync(container, item, moving, cancellationToken) is { } full)
            return full;

        Item? split = null;
        if (splits)
            split = await items.MoveStackAsync(connection, transaction, item, moving, destinationItemOwnerId, destinationLocationId, destinationFlag, cancellationToken);
        else if (item.OwnerId == destinationItemOwnerId)
            await items.MoveAsync(connection, transaction, item.Id, destinationLocationId, destinationFlag, cancellationToken);
        else
            await items.MoveToOwnerAsync(connection, transaction, item.Id, destinationItemOwnerId, destinationLocationId, destinationFlag, cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        var stacks = split is { } created
            ? new List<ItemChanged> { new(item with { Quantity = item.Quantity - created.Quantity }, item.LocationId, item.Flag, item.Quantity), new(created, 0, created.Flag, 0) }
            : [new ItemChanged(item with { OwnerId = destinationItemOwnerId, LocationId = destinationLocationId, Flag = destinationFlag }, item.LocationId, item.Flag, item.Quantity, item.OwnerId)];
        return new ShipChanged(split?.Id ?? item.Id, 0, [], [], stacks);
    }

    /// <summary>
    /// Goods go between the ship the character flies, in space, and a can or a wreck beside it: taken from the container into the hold (they are the character's from then on), or
    /// put from the hold into the container (they stay whose they were). A quantity below the stack splits it into a stack of its own where it goes. What does not fit is refused
    /// with the room that is left (<c>NotEnoughCargoSpace</c> for the hold, <c>NoSpaceForThat</c> for a container), and what is not where the call says it is, or is not the
    /// character's to put, is nothing.
    /// </summary>
    public async Task<ShipOutcome> MoveInSpaceAsync(
        long characterId, long itemId, long sourceId, long destinationId, long? quantity, int? requestedFlag = null,
        CancellationToken cancellationToken = default, int? personalSourceFlag = null,
        Func<NpgsqlConnection, NpgsqlTransaction, CancellationToken, Task>? beforeCommit = null,
        Func<Item, NpgsqlConnection, NpgsqlTransaction, CancellationToken, Task<bool>>? authorizeMaintenanceArray = null)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, characterId, cancellationToken);

        if (await LoadAsync(characterId, cancellationToken) is not { } snapshot || snapshot.Ship.Flag != InSpaceFlag)
            return new NothingHappened();
        var ship = snapshot.Ship;
        var toShip = destinationId == ship.Id;
        var fromShip = sourceId == ship.Id;
        if (toShip == fromShip)
            return new NothingHappened();
        var containerId = toShip ? sourceId : destinationId;
        // Lock the container before the item so a concurrent scoop cannot race a move into or out of its contents.
        if (containerId == itemId)
            return new NothingHappened();
        var container = await items.LockAndGetAsync(connection, transaction, containerId, cancellationToken);
        if (container is null || container.LocationId != ship.LocationId || container.Id == ship.Id)
            return new NothingHappened();
        if (authorizeMaintenanceArray is not null &&
            !await authorizeMaintenanceArray(container, connection, transaction, cancellationToken))
            return new NothingHappened();
        var item = await items.LockAndGetAsync(connection, transaction, itemId, cancellationToken);
        if (item is null || item.LocationId != sourceId || item.Id == ship.Id || item.Id == destinationId)
            return new NothingHappened();
        if (fromShip && (item.OwnerId != characterId || !IsJettisonable(item.Flag)
                && !(authorizeMaintenanceArray is not null && item.Flag == ShipMaintenanceBayFlag))
            || personalSourceFlag is { } sourceFlag && (item.OwnerId != characterId || item.Flag != sourceFlag))
            return new NothingHappened();
        await statics.EnsureTypesAsync([item.TypeId, container.TypeId], cancellationToken);
        if (authorizeMaintenanceArray is not null &&
            (toShip && item.Flag != ContainerFlag ||
             !CanAddToShipHold(ShipMaintenanceBayFlag, statics.Type(item.TypeId), item.Singleton, item.Quantity) ||
             fromShip && !await ShipContentsAllowedInBayAsync(item, ShipMaintenanceBayFlag, snapshot.World, characterId, cancellationToken)))
            return new ShipRefused(ShipRefusal.NotAllowedInHold, ModuleTypeId: item.TypeId, ShipTypeId: ship.TypeId);
        if (quantity is { } asked && !item.Singleton && (asked <= 0 || asked > item.Quantity))
            return new NothingHappened();
        if (fromShip && await ContainerNestingRefusalAsync([item.TypeId], container.TypeId, cancellationToken) is { } nestingRefusal)
            return nestingRefusal;
        var splits = quantity is { } some && !item.Singleton && some < item.Quantity;
        var moving = splits ? quantity!.Value : item.Quantity;
        var destinationFlag = toShip ? requestedFlag ?? CargoFlag : statics.Type(container.TypeId)?.GroupId switch
        {
            448 => await items.AuditDepositFlagAsync(connection, transaction, container.Id, cancellationToken),
            1246 or 1250 => CargoFlag,
            _ => ContainerFlag
        };
        if (toShip && !IsShipHoldFlag(destinationFlag))
            return new NothingHappened();
        var itemType = statics.Type(item.TypeId);
        if (toShip && (itemType is null && destinationFlag != CargoFlag ||
            !CanAddToShipHold(destinationFlag, itemType, item.Singleton, moving)))
            return RefuseHoldItem(destinationFlag, item.TypeId, ship.TypeId);
        if (toShip && (destinationFlag is ShipMaintenanceBayFlag or FrigateEscapeBayFlag)
            && !await ShipContentsAllowedInBayAsync(item, destinationFlag, snapshot.World, characterId, cancellationToken))
            return destinationFlag == ShipMaintenanceBayFlag
                ? new ShipRefused(ShipRefusal.MaintenanceBayCargoRestricted, ModuleTypeId: item.TypeId, ShipTypeId: ship.TypeId)
                : RefuseHoldItem(destinationFlag, item.TypeId, ship.TypeId);

        if (toShip)
        {
            if (await RefuseWhatDoesNotFitAsync(snapshot, item, moving, destinationFlag, cancellationToken) is { } full)
                return full;
        }
        else if (await RefuseWhatDoesNotFitContainerAsync(container, item, moving, cancellationToken) is { } crowded)
            return crowded;

        var owner = toShip ? characterId : item.OwnerId;
        Item? split = null;
        if (splits)
            split = await items.MoveStackAsync(connection, transaction, item, moving, owner, destinationId, destinationFlag, cancellationToken);
        else if (toShip && IsWreck(container) && IsAssembledCargoContainer(item))
            await items.MoveWreckContainerToOwnerAsync(connection, transaction, item, owner, destinationId, destinationFlag, cancellationToken);
        else
        {
            if (authorizeMaintenanceArray is not null && owner != item.OwnerId)
                await TransferContainerContentsAsync(connection, transaction, item.Id, owner, cancellationToken);
            await items.MoveToOwnerAsync(connection, transaction, item.Id, owner, destinationId, destinationFlag, cancellationToken);
        }
        if (beforeCommit is not null)
            await beforeCommit(connection, transaction, cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        var stacks = split is { } created
            ? new List<ItemChanged> { new(item with { Quantity = item.Quantity - created.Quantity }, item.LocationId, item.Flag, item.Quantity), new(created, 0, created.Flag, 0) }
            : [new ItemChanged(item with { OwnerId = owner, LocationId = destinationId, Flag = destinationFlag }, item.LocationId, item.Flag, item.Quantity, item.OwnerId)];
        return new ShipChanged(split?.Id ?? item.Id, ship.Id, [], [], stacks);
    }

    private bool IsWreck(Item container) => statics.Type(container.TypeId)?.GroupId == 186;

    private bool IsAssembledCargoContainer(Item item) =>
        item.Singleton && statics.Type(item.TypeId) is { } type && IsCargoContainerType(type);

    public async Task TransferContainerContentsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long containerId, long ownerId, CancellationToken cancellationToken)
    {
        foreach (var child in await items.TreeAsync(connection, transaction, containerId, cancellationToken))
            if (child.Id != containerId && child.OwnerId != ownerId)
                await items.MoveToOwnerAsync(connection, transaction, child.Id, ownerId, child.LocationId, child.Flag, cancellationToken);
    }

    public async Task<ShipOutcome> MoveCorporateHangarStacksAsync(
        long characterId, long shipId, Item array, bool deposit, IReadOnlyList<long> ids, long? quantity, int flag,
        Func<NpgsqlConnection, NpgsqlTransaction, CancellationToken, Task> authorize,
        Func<int, bool> mayTakeFromDivision, CancellationToken token)
    {
        if (quantity is <= 0 || statics.Type(array.TypeId) is not { } type ||
            (deposit ? !IsPosStorageBay(type, flag) : !IsShipHoldFlag(flag)))
            return new NothingHappened();

        await using var connection = await source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await LockAsync(connection, transaction, characterId, token);
        if (await LoadAsync(characterId, token) is not { } active || active.Ship.Id != shipId ||
            active.Ship.Flag != InSpaceFlag || active.Ship.LocationId != array.LocationId)
            return new NothingHappened();

        // Starbase state transitions lock the tower and module before changing the inventory item.
        await authorize(connection, transaction, token);
        if (await items.LockAndGetAsync(connection, transaction, array.Id, token) is not { Flag: InSpaceFlag } locked ||
            locked.TypeId != array.TypeId || locked.OwnerId != array.OwnerId || locked.LocationId != array.LocationId)
            return new NothingHappened();

        var storageOwner = type.GroupId == PosPersonalHangarGroup ? characterId : array.OwnerId;
        return await MoveSpaceHoldBatchAsync(connection, transaction, active, ids,
            deposit ? shipId : array.Id, deposit ? storageOwner : characterId, flag, quantity,
            item => deposit ? item.OwnerId == characterId && IsJettisonable(item.Flag)
                : item.OwnerId == storageOwner && IsPosStorageBay(type, item.Flag) &&
                    (PosStorageFlag(type) != ItemFlags.CorpSAG1 || mayTakeFromDivision(item.Flag)),
            token, storage: deposit ? locked : null, transferContainerContents: true);
    }

    /// <summary>
    /// "Loot All": everything of <paramref name="itemIds"/> that is in a can or a wreck beside the ship goes into the hold of the ship the character flies, as stacks whole (they are the
    /// character's from then on). It is all or nothing for room: what the batch takes in all is checked against what is left of the hold, and when it does not fit nothing moves
    /// (<c>NotEnoughCargoSpace</c> with the room left and the room it takes). An id that is not in the container is left out of the batch; when none is, nothing happens.
    /// The same batch check handles the active ship's own cargo moving into its maintenance bay.
    /// </summary>
    public async Task<ShipOutcome> MoveAllInSpaceAsync(long characterId, IReadOnlyList<long> itemIds, long containerId, int? requestedFlag = null,
        CancellationToken cancellationToken = default, long? quantity = null, int? personalSourceFlag = null,
        Func<NpgsqlConnection, NpgsqlTransaction, CancellationToken, Task>? beforeCommit = null, bool betweenHolds = false,
        Func<Item, NpgsqlConnection, NpgsqlTransaction, CancellationToken, Task<bool>>? authorizeDepotDeposit = null,
        Item? cargoContainerDeposit = null)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, characterId, cancellationToken);

        if (quantity is <= 0 || await LoadAsync(characterId, cancellationToken) is not { } snapshot || snapshot.Ship.Flag != InSpaceFlag)
            return new NothingHappened();
        var ship = snapshot.Ship;
        if (betweenHolds != (containerId == ship.Id))
            return new NothingHappened();
        var fromWreck = false;
        if (!betweenHolds)
        {
            if (await items.LockAndGetAsync(connection, transaction, containerId, cancellationToken) is not { } container
                || container.LocationId != ship.LocationId)
                return new NothingHappened();
            await statics.EnsureTypesAsync([container.TypeId], cancellationToken);
            if (cargoContainerDeposit is not null)
            {
                if (container != cargoContainerDeposit || container is not { Singleton: true, Flag: InSpaceFlag } ||
                    statics.Type(container.TypeId) is not { } type || !IsCargoContainerType(type))
                    return new NothingHappened();
                var depositFlag = type.GroupId == 448
                    ? await items.AuditDepositFlagAsync(connection, transaction, container.Id, cancellationToken) : ContainerFlag;
                return await MoveSpaceHoldBatchAsync(connection, transaction, snapshot, itemIds, ship.Id, characterId,
                    depositFlag, quantity, item => item.OwnerId == characterId && IsJettisonable(item.Flag),
                    cancellationToken, beforeCommit, storage: container);
            }
            if (authorizeDepotDeposit is not null)
            {
                if (container.OwnerId != characterId || container.Flag != InSpaceFlag ||
                    statics.Type(container.TypeId)?.GroupId != 1246 ||
                    !await authorizeDepotDeposit(container, connection, transaction, cancellationToken))
                    return new NothingHappened();
                return await MoveSpaceHoldBatchAsync(connection, transaction, snapshot, itemIds, ship.Id,
                    characterId, CargoFlag, quantity, item => item.OwnerId == characterId && IsJettisonable(item.Flag),
                    cancellationToken, storage: container);
            }
            fromWreck = IsWreck(container);
        }
        var destinationFlag = requestedFlag ?? CargoFlag;
        if (!IsShipHoldFlag(destinationFlag)) return new NothingHappened();
        return await MoveSpaceHoldBatchAsync(connection, transaction, snapshot, itemIds, containerId,
            ship.OwnerId, destinationFlag, quantity,
            item => (!betweenHolds || item.OwnerId == characterId && IsShipHoldFlag(item.Flag) && item.Flag != destinationFlag)
                && (personalSourceFlag is null || item.OwnerId == characterId && item.Flag == personalSourceFlag),
            cancellationToken, beforeCommit, fromWreck);
    }

    private async Task<ShipOutcome> MoveSpaceHoldBatchAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, ShipSnapshot destination,
        IReadOnlyList<long> itemIds, long fromId, long owner, int destinationFlag, long? quantity, Func<Item, bool> mayMove,
        CancellationToken cancellationToken,
        Func<NpgsqlConnection, NpgsqlTransaction, CancellationToken, Task>? beforeCommit = null, bool fromWreck = false,
        Item? storage = null, bool transferContainerContents = false, bool transferOwnedContents = false)
    {
        var ship = destination.Ship;
        var destinationId = storage?.Id ?? ship.Id;
        var batch = new List<Item>();
        foreach (var id in itemIds.Distinct())
        {
            if (id != ship.Id && id != fromId && await items.LockAndGetAsync(connection, transaction, id, cancellationToken) is { } item
                && item.LocationId == fromId && (item.Singleton || quantity is null || quantity <= item.Quantity)
                && mayMove(item))
                batch.Add(item);
        }
        if (batch.Count == 0) return new NothingHappened();
        await statics.EnsureTypesAsync(batch.Select(i => i.TypeId), cancellationToken);
        long MovingQuantity(Item item) => item.Singleton ? item.Quantity : quantity ?? item.Quantity;
        foreach (var item in batch)
        {
            if (storage is not null)
            {
                if (await ContainerNestingRefusalAsync([item.TypeId], storage.TypeId, cancellationToken) is { } nesting)
                    return nesting;
                continue;
            }
            var itemType = statics.Type(item.TypeId);
            if (itemType is null && destinationFlag != CargoFlag ||
                !CanAddToShipHold(destinationFlag, itemType, item.Singleton, MovingQuantity(item)))
                return RefuseHoldItem(destinationFlag, item.TypeId, ship.TypeId);
            if (!await ShipContentsAllowedInBayAsync(item, destinationFlag, destination.World, owner, cancellationToken))
                return destinationFlag == ShipMaintenanceBayFlag
                    ? new ShipRefused(ShipRefusal.MaintenanceBayCargoRestricted, ModuleTypeId: item.TypeId, ShipTypeId: ship.TypeId)
                    : RefuseHoldItem(destinationFlag, item.TypeId, ship.TypeId);
        }
        // Capacity is checked once for the units that will actually move, before any stack is changed.
        var movingBatch = batch.Select(item => item with { Quantity = MovingQuantity(item) }).ToArray();
        ShipRefused? full;
        if (storage is null)
            full = await RefuseWhatDoesNotFitTogetherAsync(destination, movingBatch, destinationFlag, cancellationToken);
        else
        {
            var type = statics.Type(storage.TypeId)!;
            // Corporate divisions share capacity. Each pilot's personal hangar and each charge bay have their own.
            var storageFlag = PosStorageFlag(type);
            var usesContainerCapacity = type.GroupId == 1246 || IsCargoContainerType(type);
            var contents = storageFlag == ItemFlags.CorpSAG1 || usesContainerCapacity
                ? await items.LockContainerAsync(connection, transaction, storage.Id, cancellationToken)
                : await items.LockInLocationFlagRangeAsync(connection, transaction, storage.Id, owner, destinationFlag, destinationFlag, cancellationToken);
            if (storageFlag == ItemFlags.HiSlot0)
            {
                var active = destinationFlag == ItemFlags.HiSlot0;
                var mixed = active && contents.Concat(movingBatch).Any(item => item.TypeId != movingBatch[0].TypeId);
                var extraCrystal = active && type.GroupId == PosLaserBatteryGroup &&
                    (contents.Count != 0 || movingBatch.Length != 1 || movingBatch[0].Quantity != 1);
                if (mixed || extraCrystal || movingBatch.Any(item => !BatteryAccepts(statics, type, statics.Type(item.TypeId))))
                    return new ShipRefused(ShipRefusal.NotAllowedInHold, ModuleTypeId: movingBatch[0].TypeId, ShipTypeId: type.TypeId);
            }
            full = await RefuseWhatDoesNotFitTogetherAsync(storage.TypeId, type.Attributes.GetValueOrDefault(AmmoRules.CapacityAttribute),
                contents, movingBatch, destinationFlag, cancellationToken);
            if (usesContainerCapacity && full is not null)
                return new ShipRefused(ShipRefusal.NoSpaceForThat, ModuleTypeId: full.ModuleTypeId,
                    Available: full.Available, Volume: full.Volume);
        }
        if (full is not null)
            return full;
        var stacks = new List<ItemChanged>();
        long? firstMovedId = null;
        foreach (var item in batch)
        {
            var amount = MovingQuantity(item);
            Item moved;
            if (!item.Singleton && amount < item.Quantity)
            {
                moved = await items.MoveStackAsync(connection, transaction, item, amount, owner, destinationId, destinationFlag, cancellationToken);
                stacks.Add(new ItemChanged(item with { Quantity = item.Quantity - amount }, item.LocationId, item.Flag, item.Quantity));
                stacks.Add(new ItemChanged(moved, 0, moved.Flag, 0));
            }
            else
            {
                if (fromWreck && IsAssembledCargoContainer(item))
                    await items.MoveWreckContainerToOwnerAsync(connection, transaction, item, owner, ship.Id, destinationFlag, cancellationToken);
                else
                {
                    if (transferContainerContents && item.OwnerId != owner && item.Singleton)
                        await TransferContainerContentsAsync(connection, transaction, item.Id, owner, cancellationToken);
                    if (transferOwnedContents)
                        await items.TransferOwnedContentsAsync(connection, transaction, item, owner, cancellationToken);
                    await items.MoveToOwnerAsync(connection, transaction, item.Id, owner, destinationId, destinationFlag, cancellationToken);
                }
                moved = item with { OwnerId = owner, LocationId = destinationId, Flag = destinationFlag };
                stacks.Add(new ItemChanged(moved, item.LocationId, item.Flag, item.Quantity, item.OwnerId));
            }
            firstMovedId ??= moved.Id;
        }
        if (beforeCommit is not null)
            await beforeCommit(connection, transaction, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new ShipChanged(firstMovedId!.Value, ship.Id, [], [], stacks);
    }

    /// <summary>What a batch takes in all is more than is left of a hold: refused whole, with the room that is left and the room the batch takes.</summary>
    private async Task<ShipRefused?> RefuseWhatDoesNotFitTogetherAsync(ShipSnapshot snapshot, IReadOnlyList<Item> batch, int flag, CancellationToken cancellationToken)
    {
        if (CapacityAttributeOf(flag) is not { } attribute)
        {
            return null;
        }
        var contents = (await items.InContainerAsync(snapshot.Ship.Id, cancellationToken))
            .Where(i => i.Flag == flag)
            .ToArray();
        return await RefuseWhatDoesNotFitTogetherAsync(snapshot.Ship.TypeId, snapshot.World.Get(snapshot.Ship.Id, attribute), contents, batch, flag, cancellationToken);
    }

    private async Task<ShipRefused?> RefuseWhatDoesNotFitTogetherAsync(int shipTypeId, double capacity, IReadOnlyList<Item> contents,
        IReadOnlyList<Item> batch, int flag, CancellationToken cancellationToken)
    {
        if (flag == FrigateEscapeBayFlag)
        {
            var used = contents.Sum(item => Math.Max(1, item.Quantity));
            var requiredShips = batch.Sum(item => Math.Max(1, item.Quantity));
            var room = new Room(capacity, used);
            if (requiredShips <= room.Free)
                return null;
            return new ShipRefused(ShipRefusal.NotEnoughCargoSpace, ModuleTypeId: batch[0].TypeId, ShipTypeId: shipTypeId,
                Available: Math.Max(0, room.Free), Volume: requiredShips);
        }
        var required = batch.Sum(item => statics.Type(item.TypeId) is { } type
            ? ItemVolumes.Of(item, type.GroupId, ItemVolumeOf(type), type.PackagedVolume)
            : 0);
        var roomByVolume = new Room(capacity, await VolumeOfAsync(contents, cancellationToken));
        if (required <= 0 || required <= roomByVolume.Free + RoomTolerance)
        {
            return null;
        }
        return new ShipRefused(HoldSpaceRefusal(flag), ModuleTypeId: batch[0].TypeId, ShipTypeId: shipTypeId,
            Available: Math.Round(roomByVolume.Free, 6), Volume: Math.Round(required, 6));
    }

    /// <summary>Checks generated stacks against the ship hold after any removals in the caller's inventory transaction.</summary>
    public Task<ShipRefused?> CheckReprocessingOutputAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Item place, int flag, IReadOnlyDictionary<int, long> outputs, CancellationToken cancellationToken) =>
        CheckIncomingStacksAsync(connection, transaction, place, flag, outputs, cancellationToken);

    private async Task<ShipRefused?> CheckIncomingStacksAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Item place, int flag, IReadOnlyDictionary<int, long> outputs, CancellationToken cancellationToken)
    {
        if (outputs.Count == 0) return null;
        await statics.EnsureTypesAsync([place.TypeId], cancellationToken);
        if (statics.Type(place.TypeId) is not { } placeType)
            return null;
        if (placeType.CategoryId != 6)
        {
            if (!IsCargoContainerType(placeType) || statics.AttributeId("capacity") is not { } capacityAttribute)
                return null;
            await statics.EnsureTypesAsync(outputs.Keys, cancellationToken);
            var containerContents = await items.InContainerAsync(connection, transaction, place.Id, cancellationToken);
            var used = await VolumeOfAsync(containerContents, cancellationToken);
            var required = outputs.Sum(pair => statics.Type(pair.Key) is { } type
                ? ItemVolumes.Of(new Item(0, pair.Key, place.OwnerId, place.Id, flag, pair.Value, false, null),
                    type.GroupId, ItemVolumeOf(type), type.PackagedVolume) : 0);
            var free = Math.Max(0, placeType.Attributes.GetValueOrDefault(capacityAttribute, 0) - used);
            return required <= free + RoomTolerance ? null :
                new ShipRefused(ShipRefusal.NoSpaceForThat, ModuleTypeId: outputs.Keys.First(),
                    Available: Math.Round(free, 6), Volume: Math.Round(required, 6));
        }
        var shipType = placeType;
        await statics.EnsureTypesAsync(outputs.Keys, cancellationToken);
        var batch = new List<Item>(outputs.Count);
        foreach (var (typeId, quantity) in outputs)
        {
            if (!CanAddToShipHold(flag, statics.Type(typeId), singleton: false, quantity))
                return new ShipRefused(ShipRefusal.NotAllowedInHold, ModuleTypeId: typeId, ShipTypeId: place.TypeId);
            batch.Add(new Item(0, typeId, place.OwnerId, place.Id, flag, quantity, false, null));
        }
        if (CapacityAttributeOf(flag) is not { } attribute)
            return null;

        var capacity = shipType.Attributes.GetValueOrDefault(attribute, 0);
        if ((await characters.GetAsync(place.OwnerId, cancellationToken))?.ShipId == place.Id
            && await LoadAsync(place.OwnerId, cancellationToken) is { } snapshot && snapshot.Ship.Id == place.Id)
            capacity = snapshot.World.Get(place.Id, attribute);

        var contents = (await items.InContainerAsync(connection, transaction, place.Id, cancellationToken))
            .Where(item => item.Flag == flag).ToArray();
        return await RefuseWhatDoesNotFitTogetherAsync(place.TypeId, capacity, contents, batch, flag, cancellationToken);
    }

    /// <summary>A container takes what its capacity allows: what does not fit is refused as the reference does for a container (<c>NoSpaceForThat</c>, with the type and the room).</summary>
    private async Task<ShipRefused?> RefuseWhatDoesNotFitContainerAsync(Item container, Item item, long quantity, CancellationToken cancellationToken)
    {
        if (statics.Type(item.TypeId) is not { } type || await ContainerRoomAsync(container.Id, cancellationToken) is not { } room)
        {
            return null;
        }
        var moved = item.Singleton ? item : item with { Quantity = Math.Max(1, quantity) };
        var required = ItemVolumes.Of(moved, type.GroupId, ItemVolumeOf(type), type.PackagedVolume);
        if (required <= 0 || required <= room.Free + RoomTolerance)
        {
            return null;
        }
        return new ShipRefused(ShipRefusal.NoSpaceForThat, ModuleTypeId: item.TypeId, Available: Math.Round(room.Free, 6), Volume: Math.Round(required, 6));
    }
}
