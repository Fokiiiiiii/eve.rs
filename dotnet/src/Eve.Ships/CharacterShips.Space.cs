using Eve.Characters;
using Eve.Fitting;
using Eve.Inventory;
using Eve.Skills;
using Npgsql;

namespace Eve.Ships;

/// <summary>A ship that went into space or came out of it: where it is now and where it was.</summary>
using Eve.Dogma;

public sealed record MaintenanceBayStorage(long DestinationId, int TypeId, bool IsShipBay,
    Func<NpgsqlConnection, NpgsqlTransaction, Item, CancellationToken, Task<bool>> Authorize);

public enum MaintenanceBayStorageRefusal
{
    DisallowedCargo,
    Full,
}

public sealed class MaintenanceBayStorageException(MaintenanceBayStorageRefusal refusal) : Exception(refusal.ToString())
{
    public MaintenanceBayStorageRefusal Refusal { get; } = refusal;
}

public sealed record ShipEjection(
    Item Ship,
    Item? Capsule,
    Item? EscapeShip,
    IReadOnlyList<DogmaEvent> Events,
    ShipSnapshot EjectedSnapshot,
    IReadOnlyList<long> ModulesToStop,
    bool HullCollapsed)
{
    public Item PilotShip => EscapeShip ?? Capsule ?? throw new InvalidOperationException("ejection has no pilot hull");
}

public sealed record ShipBoarding(long ShipId, long PreviousOwnerId, long BoarderCharacterId, long BoarderCorporationId)
{
    public Item? ConsumedCapsule { get; init; }
}

public sealed record BoardingSkillDeficit(int ShipTypeId, (int Skill, int Level)[] Missing);

/// <summary>The committed inventory changes made when a pilot boards a ship from a maintenance bay.</summary>
public sealed record StoredShipBoarding(ShipBoarding Boarding, ShipChanged Change, int ShipTypeId);

public sealed record SpaceMove(Item Ship, long PreviousLocationId, int PreviousFlag, Character Character)
{
    public long? PreviousStructureId { get; init; }
}

public sealed record SpaceRelocationRequest(long CharacterId, long ShipId, int FromSolarSystemId, int ToSolarSystemId, int ToConstellationId, int ToRegionId);

/// <summary>What happened to an undock or a dock: the move, or why the ship stayed where it was.</summary>
public sealed record SpaceTransition(SpaceMove? Moved, string? Refusal)
{
    public static SpaceTransition Done(SpaceMove moved) => new(moved, null);

    public static SpaceTransition Refused(string reason) => new(null, reason);
}

/// <summary>The active ship changed while its previous and next ships remain in the same hangar.</summary>
public sealed record ShipTransitionEvent(
    string Kind,
    long CharacterId,
    long ShipId,
    long? RelatedShipId,
    long? FromLocationId,
    int? FromFlag,
    long? ToLocationId,
    int? ToFlag);

public sealed partial class CharacterShips
{
    /// <summary>The flag of an item that is in space, not in any inventory place.</summary>
    public const int InSpaceFlag = ItemFlags.InSpace;

    private static long HangarLocationOf(Character character) => character.StructureId ?? character.StationId;

    /// <summary>
    /// The character's active ship leaves the hangar of the station the character is at and is in the solar system, in space. The character's
    /// station stays what it was (it is where the ship docks again if the simulation loses it).
    /// </summary>
public Func<Npgsql.NpgsqlConnection, Npgsql.NpgsqlTransaction, ShipTransitionEvent, CancellationToken, Task>? TransitionEventWriter { get; set; }

    private Task WriteTransitionAsync(
        Npgsql.NpgsqlConnection connection,
        Npgsql.NpgsqlTransaction transaction,
        ShipTransitionEvent transition,
        CancellationToken cancellationToken) =>
        TransitionEventWriter?.Invoke(connection, transaction, transition, cancellationToken) ?? Task.CompletedTask;

    public async Task EvacuateStructureAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long structureId, (int System, int Constellation, int Region) location, double x, double y, double z, double yaw,
        double structureRadius, PgSpaceItemStore poses, CancellationToken cancellationToken)
    {
        var distance = structureRadius;
        double[] heading = [Math.Sin(yaw), 0d, Math.Cos(yaw)];
        foreach (var characterId in await characters.DockedCharacterIdsAsync(connection, transaction, structureId, cancellationToken))
        {
            await LockAsync(connection, transaction, characterId, cancellationToken);
            var character = await characters.LockAndGetAsync(connection, transaction, characterId, cancellationToken);
            if (character is null || character.IsDeleted || HangarLocationOf(character) != structureId)
                continue;

            var ship = character.ShipId is { } shipId
                ? await items.LockAndGetAsync(connection, transaction, shipId, cancellationToken)
                : null;
            // Legacy docking used station_id. An undocked character can retain that ID as their last dock.
            if (character.StructureId is null && ship is { Flag: InSpaceFlag } && ship.LocationId == character.SolarSystemId)
                continue;
            if (ship is not { Flag: ItemFlags.Hangar, Singleton: true, Quantity: 1 } ||
                ship.OwnerId != characterId || ship.LocationId != structureId)
            {
                // A previously wrapped or looted ship remains where its current custody puts it.
                var capsuleId = await items.CreateAsync(connection, transaction,
                    new NewItem(CapsuleTypeId, characterId, structureId, ItemFlags.Hangar, 1, true), cancellationToken);
                ship = new Item(capsuleId, CapsuleTypeId, characterId, structureId, ItemFlags.Hangar, 1, true, null);
                await characters.SetShipAsync(connection, transaction, characterId, ship.Id, cancellationToken);
            }

            await statics.EnsureTypesAsync([ship.TypeId], cancellationToken);
            var type = statics.Type(ship.TypeId)
                ?? throw new InvalidOperationException($"Missing SDE type {ship.TypeId} for an evacuated ship.");
            var radius = Math.Max(1d, type.Attributes.GetValueOrDefault(162));
            distance += radius + 1d;
            double[] position = [x + heading[0] * distance, y, z + heading[2] * distance];
            distance += radius;

            await items.MoveAsync(connection, transaction, ship.Id, location.System, InSpaceFlag, cancellationToken);
            if (character.StationId == structureId)
                await characters.SetStationAsync(connection, transaction, characterId, character.HomeStationId, cancellationToken);
            else
                await characters.SetStructureAsync(connection, transaction, characterId, null, cancellationToken);
            await characters.SetLocationAsync(connection, transaction, characterId, location.System, location.Constellation, location.Region, cancellationToken);
            await poses.SaveAsync(connection, transaction,
                new SpaceItem(ship.Id, location.System, position, heading, radius, type.GroupId, 0,
                    characterId, character.CorporationId, character.AllianceId ?? 0, 0, long.MaxValue,
                    Kind: SpaceItemKind.ActiveShip, SourceContainerId: structureId), cancellationToken);
            await WriteTransitionAsync(connection, transaction,
                new ShipTransitionEvent("structure-evacuate", characterId, ship.Id, null, structureId, ItemFlags.Hangar,
                    location.System, InSpaceFlag), cancellationToken);
        }
    }

    public async Task<SpaceTransition> UndockAsync(long characterId, CancellationToken cancellationToken = default,
        long? expectedShipId = null, long? expectedStructureId = null)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, characterId, cancellationToken);

        if (await characters.LockAndGetAsync(connection, transaction, characterId, cancellationToken) is not { ShipId: { } shipId } character
            || (expectedShipId.HasValue && shipId != expectedShipId.Value)
            || await items.LockAndGetAsync(connection, transaction, shipId, cancellationToken) is not { } ship || ship.OwnerId != characterId)
        {
            return SpaceTransition.Refused("NO_SHIP");
        }
        if (ship.LocationId != HangarLocationOf(character) || ship.Flag != ItemFlags.Hangar ||
            expectedStructureId is { } expected && ship.LocationId != expected)
        {
            return SpaceTransition.Refused(ship.LocationId == character.SolarSystemId ? "ALREADY_IN_SPACE" : "NOT_DOCKED");
        }
        await items.MoveAsync(connection, transaction, ship.Id, character.SolarSystemId, InSpaceFlag, cancellationToken);
        if (character.StructureId is not null)
            await characters.SetStructureAsync(connection, transaction, characterId, null, cancellationToken);
        await WriteTransitionAsync(connection, transaction,
            new ShipTransitionEvent("undock", characterId, ship.Id, null, ship.LocationId, ship.Flag,
                character.SolarSystemId, InSpaceFlag), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return SpaceTransition.Done(new SpaceMove(ship with { LocationId = character.SolarSystemId, Flag = InSpaceFlag }, ship.LocationId, ship.Flag,
            character with { StructureId = null }) { PreviousStructureId = expectedStructureId ?? character.StructureId });
    }

    /// <summary>Restores the ship and its original structure when the simulation refuses an undock.</summary>
    public async Task<bool> RollbackUndockAsync(SpaceMove move, CancellationToken cancellationToken = default)
    {
        if (move.PreviousStructureId is not { } structureId)
            return false;
        var characterId = move.Character.Id;
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (LockDockingStructureAsync is { } lockStructure &&
            !await lockStructure(connection, transaction, structureId, cancellationToken))
            return false;
        await LockAsync(connection, transaction, characterId, cancellationToken);

        if (await characters.LockAndGetAsync(connection, transaction, characterId, cancellationToken) is not { } character
            || character.ShipId != move.Ship.Id || character.StructureId is not null
            || character.SolarSystemId != move.Character.SolarSystemId
            || await items.LockAndGetAsync(connection, transaction, move.Ship.Id, cancellationToken) is not { } ship
            || ship.OwnerId != characterId || ship.LocationId != move.Ship.LocationId || ship.Flag != move.Ship.Flag)
            return false;

        await RecoverDronesAsync(connection, transaction, characterId, character.SolarSystemId, ship.Id, cancellationToken);
        await items.MoveAsync(connection, transaction, ship.Id, move.PreviousLocationId, move.PreviousFlag, cancellationToken);
        await characters.SetStructureAsync(connection, transaction, characterId, structureId, cancellationToken);
        if (SettleRemovedDockAsync is { } settle)
            await settle(connection, transaction, structureId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <summary>The character's active ship, in space, is put in the hangar of a station of the solar system it is in, and the character is there.</summary>
    public Task<SpaceTransition> DockAsync(long characterId, long stationId, CancellationToken cancellationToken = default) =>
        DockAsync(characterId, stationId, null, cancellationToken);

    public Task<SpaceTransition> DockAsync(
        long characterId,
        long stationId,
        ShipCondition? condition,
        CancellationToken cancellationToken = default) =>
        DockCoreAsync(characterId, stationId, condition, null, cancellationToken);

    public Func<NpgsqlConnection, NpgsqlTransaction, long, CancellationToken, Task<bool>>? LockDockingStructureAsync { get; set; }
    public Func<NpgsqlConnection, NpgsqlTransaction, long, CancellationToken, Task>? SettleRemovedDockAsync { get; set; }

    internal Task<SpaceTransition> DockAtStructureAsync(long characterId, long structureId, ShipCondition? condition,
        CancellationToken cancellationToken, (int SolarSystemId, int ConstellationId, int RegionId)? destination = null) =>
        DockCoreAsync(characterId, structureId, condition, destination, cancellationToken, inStructure: true);

    internal Task<SpaceTransition> DockAtStationAsync(long characterId, long stationId, ShipCondition? condition,
        (int SolarSystemId, int ConstellationId, int RegionId) destination, CancellationToken cancellationToken) =>
        DockCoreAsync(characterId, stationId, condition, destination, cancellationToken);

    private async Task<SpaceTransition> DockCoreAsync(long characterId, long stationId, ShipCondition? condition,
        (int SolarSystemId, int ConstellationId, int RegionId)? destination, CancellationToken cancellationToken, bool inStructure = false)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (inStructure && LockDockingStructureAsync is { } check &&
            !await check(connection, transaction, stationId, cancellationToken))
            return SpaceTransition.Refused("STRUCTURE_NOT_FOUND");
        await LockAsync(connection, transaction, characterId, cancellationToken);

        if (await characters.GetAsync(characterId, cancellationToken) is not { ShipId: { } shipId } character
            || await items.GetAsync(shipId, cancellationToken) is not { } ship || ship.OwnerId != characterId)
        {
            return SpaceTransition.Refused("NO_SHIP");
        }
        if (ship.LocationId != character.SolarSystemId || ship.Flag != InSpaceFlag)
        {
            return SpaceTransition.Refused("NOT_IN_SPACE");
        }
        await items.MoveAsync(connection, transaction, ship.Id, stationId, ItemFlags.Hangar, cancellationToken);
        await characters.SetStationAsync(connection, transaction, characterId, stationId, cancellationToken, destination);
        if (condition is not null)
            await modules.SetShipConditionAsync(connection, transaction, ship.Id, condition, cancellationToken);
        await WriteTransitionAsync(connection, transaction,
            new ShipTransitionEvent("dock", characterId, ship.Id, null, ship.LocationId, ship.Flag,
                stationId, ItemFlags.Hangar), cancellationToken);
        // The simulator has already removed the pilot. If destruction won the structure lock, persist the ejection too.
        if (inStructure && SettleRemovedDockAsync is { } settle)
            await settle(connection, transaction, stationId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return SpaceTransition.Done(new SpaceMove(
            ship with { LocationId = stationId, Flag = ItemFlags.Hangar },
            ship.LocationId,
            ship.Flag,
            character with { StationId = stationId, SolarSystemId = destination?.SolarSystemId ?? character.SolarSystemId,
                ConstellationId = destination?.ConstellationId ?? character.ConstellationId, RegionId = destination?.RegionId ?? character.RegionId }));
    }

    public async Task<BoardingSkillDeficit?> MissingBoardingSkillsAsync(
        long characterId, long shipId, CancellationToken cancellationToken)
    {
        if (await items.GetAsync(shipId, cancellationToken) is not { } ship)
            return null;
        await statics.EnsureTypesAsync([ship.TypeId], cancellationToken);
        if (statics.Type(ship.TypeId) is not { CategoryId: 6 } type)
            return null;
        return await MissingBoardingSkillsAsync(type, () => skills.ForCharacterAsync(characterId, cancellationToken));
    }

    /// <summary>What a Strategic Cruiser of this owner lacks before it can be boarded, or null for a complete one and for every other hull.</summary>
    public async Task<string?> IncompleteStrategicCruiserAsync(long shipId, long? ownerId, CancellationToken cancellationToken)
    {
        if (await items.GetAsync(shipId, cancellationToken) is not { } ship || ownerId is { } owner && ship.OwnerId != owner)
            return null;
        await statics.EnsureTypesAsync([ship.TypeId], cancellationToken);
        if (statics.Type(ship.TypeId)?.GroupId != StrategicCruisers.GroupId)
            return null;
        var contents = await items.InLocationAsync(ship.Id, ship.OwnerId, cancellationToken);
        await statics.EnsureTypesAsync(contents.Select(item => item.TypeId), cancellationToken);
        return StrategicCruisers.IncompleteFit(contents.Where(item => IsSubsystem(item.TypeId)).Select(item => item.Flag));
    }

    private async Task<BoardingSkillDeficit?> MissingBoardingSkillsAsync(
        TypeDef type, Func<Task<IReadOnlyList<CharacterSkill>>> readSkills)
    {
        if (statics.IsAcademyType(type.TypeId))
            return null;
        var required = FittingRules.RequiredSkills(type).ToArray();
        if (required.Length == 0)
            return null;
        var levels = (await readSkills()).ToDictionary(skill => skill.TypeId, skill => skill.Level);
        var missing = required.Where(skill => levels.GetValueOrDefault(skill.Skill) < skill.Level).ToArray();
        return missing.Length == 0 ? null : new BoardingSkillDeficit(type.TypeId, missing);
    }

    /// <summary>Changes the active ship to a ship in the current station hangar without moving either item.</summary>
    public async Task<bool> BoardAsync(long characterId, long stationId, long currentShipId, long shipId, CancellationToken cancellationToken = default) =>
        (await BoardDockedAsync(characterId, stationId, currentShipId, shipId, requireSkills: false, cancellationToken)).Changed;

    /// <summary>Validates the docked ship change and checks skills for an eligible target before committing.</summary>
    public Task<(bool Changed, BoardingSkillDeficit? MissingSkills, Item? ConsumedCapsule)> BoardDockedAsync(
        long characterId, long stationId, long currentShipId, long shipId, CancellationToken cancellationToken) =>
        BoardDockedAsync(characterId, stationId, currentShipId, shipId, requireSkills: true, cancellationToken);

    private async Task<(bool Changed, BoardingSkillDeficit? MissingSkills, Item? ConsumedCapsule)> BoardDockedAsync(
        long characterId, long stationId, long currentShipId, long shipId, bool requireSkills, CancellationToken cancellationToken)
    {
        if (currentShipId <= 0 || shipId <= 0 || currentShipId == shipId)
        {
            return default;
        }

        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, characterId, cancellationToken);

        if (await characters.GetAsync(characterId, cancellationToken) is not { ShipId: { } activeShipId } character
            || activeShipId != currentShipId || HangarLocationOf(character) != stationId
            || await items.LockAndGetAsync(connection, transaction, shipId, cancellationToken) is not { } next
            || next.OwnerId != characterId || next.LocationId != stationId || next.Flag != ItemFlags.Hangar || !next.Singleton)
        {
            return default;
        }

        // A pilot whose active ship is gone (traded away, lost, or put into asset safety) may still take another one.
        var current = await items.LockAndGetAsync(connection, transaction, currentShipId, cancellationToken);
        var hasCurrent = current is not null && current.OwnerId == characterId
            && (current.LocationId == stationId || await items.LockAndGetAsync(connection, transaction, current.LocationId, cancellationToken) is null);
        await statics.EnsureTypesAsync(hasCurrent ? [current!.TypeId, next.TypeId] : [next.TypeId], cancellationToken);
        if (hasCurrent && (
            // A clone jump may have left the active capsule in its former hangar.
            (current!.LocationId != stationId && statics.Type(current.TypeId)?.GroupId != 29)
            || current.Flag != ItemFlags.Hangar || !current.Singleton))
        {
            return default;
        }

        var currentType = hasCurrent ? statics.Type(current!.TypeId) : null;
        if (hasCurrent && currentType?.CategoryId != 6 || statics.Type(next.TypeId) is not { CategoryId: 6 } nextType)
        {
            return default;
        }
        if (requireSkills && await MissingBoardingSkillsAsync(nextType,
            () => skills.ForCharacterAsync(connection, transaction, characterId, cancellationToken)) is { } missing)
        {
            return (false, missing, null);
        }

        var consumedCapsule = hasCurrent && currentType?.GroupId == 29 && nextType.GroupId != 29 ? current : null;
        await SelectDockedShipAsync(connection, transaction, characterId, stationId, shipId, currentShipId, consumedCapsule, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return (true, null, consumedCapsule);
    }

    private async Task SelectDockedShipAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long characterId,
        long stationId, long shipId, long currentShipId, Item? consumedCapsule, CancellationToken cancellationToken)
    {
        if (consumedCapsule is not null)
        {
            await items.DeleteAsync(connection, transaction, consumedCapsule.Id, cancellationToken);
        }

        await characters.SetShipAsync(connection, transaction, characterId, shipId, cancellationToken);
        await WriteTransitionAsync(connection, transaction,
            new ShipTransitionEvent("board", characterId, shipId, currentShipId, stationId, ItemFlags.Hangar,
                stationId, ItemFlags.Hangar), cancellationToken);
    }

    /// <summary>
    /// The character's active ship, in space, has gone through a stargate: it is in space in the other solar system, and so is the character.
    /// </summary>
    public async Task<SpaceTransition> JumpAsync(long characterId, int solarSystemId, int constellationId, int regionId,
        CancellationToken cancellationToken = default, (PgJumpSpoolStore Store, JumpSpool Spool)? driveJump = null,
        Func<Npgsql.NpgsqlConnection, Npgsql.NpgsqlTransaction, CancellationToken, Task<bool>>? settleGate = null,
        (long ShipId, int SystemId)? origin = null)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, characterId, cancellationToken);

        if (await characters.GetAsync(characterId, cancellationToken) is not { ShipId: { } shipId } character
            || await items.GetAsync(shipId, cancellationToken) is not { } ship || ship.OwnerId != characterId)
        {
            return SpaceTransition.Refused("NO_SHIP");
        }
        if (ship.LocationId != character.SolarSystemId || ship.Flag != InSpaceFlag)
        {
            return SpaceTransition.Refused("NOT_IN_SPACE");
        }
        if (origin is { } expected && (shipId != expected.ShipId || ship.LocationId != expected.SystemId))
            return SpaceTransition.Refused("STALE_JUMP_ARRIVAL");
        // Arrival and refund compete for the same reservation under the character lock.
        if (driveJump is { } jump &&
            (jump.Spool.ShipId != shipId || jump.Spool.DestinationSystem != solarSystemId ||
             await jump.Store.TakeAsync(connection, transaction, characterId, jump.Spool.EndsAtMs, cancellationToken) != jump.Spool))
            return SpaceTransition.Refused("JUMP_SPOOL_MISMATCH");

        if (settleGate is not null && !await settleGate(connection, transaction, cancellationToken))
            return SpaceTransition.Refused("GATE_TOLL_REFUNDED");

        var moved = await MoveJumpAsync(connection, transaction, character, ship, solarSystemId, constellationId, regionId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return SpaceTransition.Done(moved);
    }

    private async Task<SpaceMove> MoveJumpAsync(Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction transaction,
        Character character, Item ship, int solarSystemId, int constellationId, int regionId, CancellationToken cancellationToken)
    {
        await items.MoveAsync(connection, transaction, ship.Id, solarSystemId, InSpaceFlag, cancellationToken);
        await characters.SetLocationAsync(connection, transaction, character.Id, solarSystemId, constellationId, regionId, cancellationToken);
        await WriteTransitionAsync(connection, transaction,
            new ShipTransitionEvent("gate-jump", character.Id, ship.Id, null, ship.LocationId, ship.Flag,
                solarSystemId, InSpaceFlag), cancellationToken);
        return new SpaceMove(
            ship with { LocationId = solarSystemId },
            ship.LocationId,
            ship.Flag,
            character with { SolarSystemId = solarSystemId, ConstellationId = constellationId, RegionId = regionId });
    }

    /// <summary>Ejects from a docked ship into the character's capsule, keeping the ship in its hangar.</summary>
    public async Task<(Item? Capsule, bool Created)> LeaveShipAsync(long characterId, long stationId, long shipId, CancellationToken cancellationToken = default)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, characterId, cancellationToken);

        if (await characters.GetAsync(characterId, cancellationToken) is not { ShipId: { } activeShipId } character
            || activeShipId != shipId || HangarLocationOf(character) != stationId)
        {
            return default;
        }
        var ship = await items.LockAndGetAsync(connection, transaction, shipId, cancellationToken);
        if (ship is null || ship.OwnerId != characterId || ship.LocationId != stationId || ship.Flag != ItemFlags.Hangar)
        {
            return default;
        }
        if (ship.TypeId == CapsuleTypeId)
        {
            await transaction.CommitAsync(cancellationToken);
            return (ship, false);
        }

        var result = await SelectCapsuleAsync(connection, transaction, characterId, stationId, shipId, cancellationToken);
        if (result.Capsule is not null)
            await transaction.CommitAsync(cancellationToken);
        return result;
    }

    private async Task<(Item? Capsule, bool Created)> SelectCapsuleAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long characterId, long stationId, long shipId,
        CancellationToken cancellationToken)
    {
        var inventory = await items.InLocationAsync(stationId, characterId, cancellationToken) ?? [];
        var capsule = inventory.FirstOrDefault(item => item.TypeId == CapsuleTypeId && item.Singleton && item.Flag == ItemFlags.Hangar);
        var created = capsule is null;
        if (capsule is not null)
        {
            capsule = await items.LockAndGetAsync(connection, transaction, capsule.Id, cancellationToken);
            if (capsule is null || capsule.OwnerId != characterId || capsule.LocationId != stationId || capsule.Flag != ItemFlags.Hangar || !capsule.Singleton)
            {
                return default;
            }
        }
        else
        {
            var capsuleId = await items.CreateAsync(connection, transaction, new NewItem(CapsuleTypeId, characterId, stationId, ItemFlags.Hangar, 1, true), cancellationToken);
            capsule = new Item(capsuleId, CapsuleTypeId, characterId, stationId, ItemFlags.Hangar, 1, true, null);
        }

        await WriteTransitionAsync(connection, transaction,
            new ShipTransitionEvent("leave-ship", characterId, shipId, capsule.Id, stationId, ItemFlags.Hangar,
                stationId, ItemFlags.Hangar), cancellationToken);
        await characters.SetShipAsync(connection, transaction, characterId, capsule.Id, cancellationToken);
        return (capsule, created);
    }

    /// <summary>
    /// What a host that has just started does before it takes a client: every ship that a host which stopped without closing its sessions left in space is put back
    /// where its character last was (the simulation starts empty with the host's connection, so no ship of a character is in it). Returns how many were put back.
    /// </summary>
    public async Task<int> RecoverAllFromSpaceAsync(
        Func<long, (int SolarSystemId, int ConstellationId, int RegionId)?>? placeOf,
        CancellationToken cancellationToken = default,
        Func<long, CancellationToken, Task<bool>>? shouldRecover = null)
    {
        var recovered = 0;

        foreach (var owner in await items.OwnersWithFlagAsync(InSpaceFlag, cancellationToken))
        {
            if (shouldRecover is not null && !await shouldRecover(owner, cancellationToken))
                continue;
            if (await RecoverFromSpaceAsync(owner, placeOf, cancellationToken))
            {
                recovered++;
            }
        }
        return recovered;
    }

    /// <summary>
    /// A game master's relocation (<c>/tele</c>, <c>/solar</c>): the character's active ship goes into space in the solar system, from the hangar of its station
    /// or from space, and the character is in that system. The station the character last docked at stays (it is where the ship is recovered to if the
    /// simulation loses it). No gate, range or fuel rule applies: the relocation is the game master's.
    /// </summary>
    public Task<long> ShipConditionRevisionAsync(long shipId, CancellationToken cancellationToken = default) =>
        modules.ShipConditionRevisionAsync(shipId, cancellationToken);

    public Task<bool> TrySaveSpaceConditionAsync(long characterId, long shipId, int solarSystemId, long expectedRevision,
        ShipCondition condition, CancellationToken cancellationToken = default) =>
        SaveSpaceConditionAsync(characterId, shipId, solarSystemId, expectedRevision, condition, null, cancellationToken);

    public Task<bool> SaveDepartureAsync(long expectedRevision, ShipCondition? condition,
        PgSpaceItemStore poses, SpaceItem pose, CancellationToken cancellationToken = default) =>
        SaveSpaceConditionAsync(pose.CharacterId, pose.ItemId, pose.SolarSystemId, expectedRevision, condition, (poses, pose), cancellationToken);

    private async Task<bool> SaveSpaceConditionAsync(long characterId, long shipId, int solarSystemId, long expectedRevision,
        ShipCondition? condition, (PgSpaceItemStore Store, SpaceItem Pose)? departure, CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, characterId, cancellationToken);
        if (await characters.GetAsync(characterId, cancellationToken) is not { ShipId: { } activeShipId } character ||
            activeShipId != shipId || character.SolarSystemId != solarSystemId ||
            await items.LockAndGetAsync(connection, transaction, shipId, cancellationToken) is not { } ship ||
            ship.OwnerId != characterId || ship.LocationId != solarSystemId || ship.Flag != InSpaceFlag)
            return false;
        if (condition is not null)
        {
            var existing = await modules.ShipConditionAsync(connection, transaction, shipId, cancellationToken);
            if (!await modules.TrySetShipConditionAsync(connection, transaction, shipId, expectedRevision,
                condition with { Incapacitated = existing.Incapacitated }, cancellationToken) && departure is null)
                return false;
        }
        // A competing condition writer already kept a newer revision. Preserve it and still record the departure pose.
        if (departure is { } saved)
            await saved.Store.SaveAsync(connection, transaction, saved.Pose, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<SpaceTransition> RelocateAsync(long characterId, int solarSystemId, int constellationId, int regionId,
        CancellationToken cancellationToken = default, Character? offlineCharacter = null,
        (double X, double Y, double Z, double Radius)? gate = null)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, characterId, cancellationToken);

        if (await characters.GetAsync(characterId, cancellationToken) is not { ShipId: { } shipId } character
            || await items.LockAndGetAsync(connection, transaction, shipId, cancellationToken) is not { } ship || ship.OwnerId != characterId)
        {
            return SpaceTransition.Refused("NO_SHIP");
        }
        var docked = ship.Flag == ItemFlags.Hangar && ship.LocationId == character.StationId;
        if (!docked && ship.Flag != InSpaceFlag)
        {
            return SpaceTransition.Refused("NOT_DOCKED_OR_IN_SPACE");
        }

        if (offlineCharacter is { } expected)
        {
            if (character.AccountId != expected.AccountId || ship.Id != expected.ShipId ||
                ship.Flag != InSpaceFlag || ship.LocationId != character.SolarSystemId ||
                character.SolarSystemId != expected.SolarSystemId ||
                await _wreckSpaceItems.GetAsync(connection, transaction, ship.Id, cancellationToken, forUpdate: true)
                    is not { Kind: SpaceItemKind.ActiveShip } pose ||
                pose.CharacterId != characterId || pose.SolarSystemId != character.SolarSystemId)
                return SpaceTransition.Refused("NOT_IN_SPACE");

            // Use the public relocation anchor and facing for the next space login.
            var position = gate is { } anchor
                ? new[] { anchor.X + anchor.Radius + pose.Radius + 5_000, anchor.Y, anchor.Z }
                : [1_000_000d, 0d, 0d];
            await _wreckSpaceItems.SaveAsync(connection, transaction, pose with
            {
                SolarSystemId = solarSystemId,
                Position = position,
                Direction = gate is null ? [1d, 0d, 0d] : [-1d, 0d, 0d],
            }, cancellationToken);
        }

        await items.MoveAsync(connection, transaction, ship.Id, solarSystemId, InSpaceFlag, cancellationToken);
        await characters.SetLocationAsync(connection, transaction, characterId, solarSystemId, constellationId, regionId, cancellationToken);
        await WriteTransitionAsync(connection, transaction,
            new ShipTransitionEvent("gm-relocate", characterId, ship.Id, null, ship.LocationId, ship.Flag,
                solarSystemId, InSpaceFlag), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return SpaceTransition.Done(new SpaceMove(ship with { LocationId = solarSystemId, Flag = InSpaceFlag }, ship.LocationId, ship.Flag,
            character with { SolarSystemId = solarSystemId, ConstellationId = constellationId, RegionId = regionId }));
    }

    /// <summary>Moves a set of already-validated public-space ships in the caller's transaction.</summary>
    public async Task<IReadOnlyList<SpaceMove>?> RelocateFleetInTransactionAsync(
        Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction transaction,
        IReadOnlyList<SpaceRelocationRequest> requests, CancellationToken cancellationToken = default)
    {
        if (requests.Count == 0 || requests.Select(request => request.CharacterId).Distinct().Count() != requests.Count ||
            requests.Any(request => request.CharacterId <= 0 || request.ShipId <= 0 || request.FromSolarSystemId <= 0 ||
                request.ToSolarSystemId <= 0 || request.ToConstellationId <= 0 || request.ToRegionId <= 0))
            throw new ArgumentException("A fleet relocation needs distinct characters and valid public-system ships.", nameof(requests));

        var ordered = requests.OrderBy(request => request.CharacterId).ToArray();
        var characterIds = ordered.Select(request => request.CharacterId).ToArray();
        // Keep lock acquisition in character ID order before reading any ship rows.
        await using (var locks = new Npgsql.NpgsqlCommand("""
            SELECT pg_advisory_xact_lock(member_id)
            FROM (
                SELECT member_id FROM unnest($1::bigint[]) AS members(member_id)
                ORDER BY member_id
                OFFSET 0
            ) AS ordered_members
            """, connection, transaction))
        {
            locks.Parameters.AddWithValue(characterIds);
            await locks.ExecuteNonQueryAsync(cancellationToken);
        }

        var characterRows = (await characters.GetManyAsync(connection, transaction, characterIds, cancellationToken))
            .ToDictionary(character => character.Id);
        if (ordered.Any(request =>
            !characterRows.TryGetValue(request.CharacterId, out var character) || character.ShipId != request.ShipId))
            return null;

        var shipIds = ordered.Select(request => request.ShipId).ToArray();
        var shipRows = (await items.GetManyAsync(connection, transaction, shipIds, forUpdate: true, cancellationToken))
            .ToDictionary(ship => ship.Id);
        var loaded = new List<(SpaceRelocationRequest Request, Character Character, Item Ship)>(ordered.Length);
        foreach (var request in ordered)
        {
            if (!shipRows.TryGetValue(request.ShipId, out var ship) ||
                ship.OwnerId != request.CharacterId || ship.LocationId != request.FromSolarSystemId || ship.Flag != InSpaceFlag)
                return null;
            loaded.Add((request, characterRows[request.CharacterId], ship));
        }

        var moved = new List<SpaceMove>(loaded.Count);
        foreach (var (request, character, ship) in loaded)
        {
            await items.MoveAsync(connection, transaction, ship.Id, request.ToSolarSystemId, InSpaceFlag, cancellationToken);
            await characters.SetLocationAsync(connection, transaction, request.CharacterId, request.ToSolarSystemId,
                request.ToConstellationId, request.ToRegionId, cancellationToken);
            await WriteTransitionAsync(connection, transaction,
                new ShipTransitionEvent("needlejack", request.CharacterId, ship.Id, null, ship.LocationId, ship.Flag,
                    request.ToSolarSystemId, InSpaceFlag), cancellationToken);
            moved.Add(new SpaceMove(ship with { LocationId = request.ToSolarSystemId, Flag = InSpaceFlag }, ship.LocationId, ship.Flag,
                character with { SolarSystemId = request.ToSolarSystemId, ConstellationId = request.ToConstellationId, RegionId = request.ToRegionId }));
        }
        return moved;
    }

    /// <summary>
    /// A ship left in space (the simulation was lost, the host restarted) is put back in the hangar of the station the character last was at,
    /// so that a character never wakes up in a ship the simulation does not have. Returns whether anything was moved.
    /// </summary>
    /// <summary>Ejects the pilot into a newly-created capsule while leaving the owned hull in its solar system.</summary>
    public async Task<ShipEjection?> EjectAsync(long characterId, long shipId, CancellationToken cancellationToken = default,
        SpaceItem? abandonedPose = null, MaintenanceBayStorage? storage = null)
    {
        var fitting = await LoadAsync(characterId, cancellationToken);
        if (fitting is null || fitting.Ship.Id != shipId || fitting.Ship.TypeId == CapsuleTypeId
            || fitting.Ship.LocationId != fitting.Character.SolarSystemId || fitting.Ship.Flag != InSpaceFlag)
            return null;

        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, characterId, cancellationToken);
        if (await characters.GetAsync(characterId, cancellationToken) is not { ShipId: { } activeShipId } character
            || activeShipId != shipId
            || await items.LockAndGetAsync(connection, transaction, shipId, cancellationToken) is not { } ship
            || ship.OwnerId != characterId || ship.LocationId != character.SolarSystemId || ship.Flag != InSpaceFlag || ship.TypeId == CapsuleTypeId)
            return null;

        if (storage is not null && !await TryStoreEjectingHullAsync(connection, transaction, ship, storage, cancellationToken))
            return null;

        var hullAttribute = statics.AttributeId("hp");
        var armorAttribute = statics.AttributeId("armorHP");
        var shieldAttribute = statics.AttributeId("shieldCapacity");
        if (hullAttribute is not { } hull || armorAttribute is not { } armor || shieldAttribute is not { } shield)
            return null;

        var before = fitting.World.Attributes(ship.Id);
        var oldHull = fitting.World.Get(ship.Id, hull);
        var oldArmor = fitting.World.Get(ship.Id, armor);
        var oldShield = fitting.World.Get(ship.Id, shield);
        var escapeCandidate = storage is null ? await EscapeBayShipAsync(ship, fitting.World, characterId, cancellationToken) : null;
        var moduleChanges = FittingRules.RemovePilotModifiersAndRevalidate(
            fitting.World,
            statics,
            characterId,
            ship.Id,
            fitting.Skills.Select(skill => ShipSnapshot.SkillItemId(characterId, skill.TypeId)),
            fitting.Fitted.Select(module => module.Id));

        var events = new List<DogmaEvent>();
        foreach (var change in moduleChanges)
        {
            var module = fitting.Fitted.FirstOrDefault(item => item.Id == change.ModuleId);
            var wasOnline = change.Before >= ItemState.Online ? 1d : 0d;
            var isOnline = change.After >= ItemState.Online ? 1d : 0d;
            if (Changed(change.ModuleId, IsOnline, wasOnline, isOnline) is { } switched)
                events.Add(switched);
            if (change.After == ItemState.Offline)
                events.Add(new EffectChanged(change.ModuleId, BuiltInEffects.Online, Started: false));
            if (change.Before >= ItemState.Active && module is not null && statics.Type(module.TypeId) is { } type)
            {
                foreach (var effectId in type.EffectIds)
                {
                    if (statics.Effect(effectId) is { } effect && IsStoppedEffectCategory(effect.Category))
                        events.Add(new EffectChanged(change.ModuleId, effectId, Started: false));
                }
            }
            await modules.SetAsync(connection, transaction, change.ModuleId, change.After, cancellationToken);
        }
        var after = fitting.World.Attributes(ship.Id);
        events.AddRange(ShipChanges(ship.Id, before, after));

        var (condition, hullCollapsed) = storage is null
            ? fitting.Condition.RebaseHitpoints(oldHull, oldArmor, oldShield, fitting.World.Get(ship.Id, hull),
                fitting.World.Get(ship.Id, armor), fitting.World.Get(ship.Id, shield))
            : (fitting.Condition, false);
        await modules.SetShipConditionAsync(connection, transaction, ship.Id, condition, cancellationToken);

        Item? escapeShip = escapeCandidate;
        if (escapeShip is not null)
        {
            if (await items.LockAndGetAsync(connection, transaction, escapeShip.Id, cancellationToken) is not { } lockedEscape
                || lockedEscape.OwnerId != characterId || lockedEscape.LocationId != ship.Id
                || lockedEscape.Flag != FrigateEscapeBayFlag || !lockedEscape.Singleton || lockedEscape.Quantity != 1)
                return null;
            escapeShip = lockedEscape;
            await items.MoveAsync(connection, transaction, lockedEscape.Id, ship.LocationId, InSpaceFlag, cancellationToken);
            await characters.SetShipAsync(connection, transaction, characterId, lockedEscape.Id, cancellationToken);
        }

        Item? capsule = null;
        if (escapeShip is null)
        {
            var capsuleId = await items.CreateAsync(connection, transaction,
                new NewItem(CapsuleTypeId, characterId, ship.LocationId, InSpaceFlag, 1, true), cancellationToken);
            capsule = new Item(capsuleId, CapsuleTypeId, characterId, ship.LocationId, InSpaceFlag, 1, true, null);
            await characters.SetShipAsync(connection, transaction, characterId, capsuleId, cancellationToken);
        }
        if (storage is not null)
            await _wreckSpaceItems.RemoveAsync(connection, transaction, ship.Id, cancellationToken);
        else if (abandonedPose is not null)
            await _wreckSpaceItems.SaveAsync(connection, transaction, abandonedPose with
            {
                ItemId = ship.Id,
                SolarSystemId = character.SolarSystemId,
                CharacterId = character.Id,
                CorporationId = character.CorporationId,
                AllianceId = character.AllianceId ?? 0,
                WarFactionId = character.FactionId ?? 0,
                Kind = SpaceItemKind.EjectedShip,
                ExpiresAtMs = long.MaxValue,
            }, cancellationToken);

        var nextShipId = escapeShip?.Id ?? capsule?.Id ?? 0;
        await WriteTransitionAsync(connection, transaction,
            new ShipTransitionEvent(storage is null ? "eject" : "store-vessel", characterId, ship.Id, nextShipId, ship.LocationId, ship.Flag,
                storage?.DestinationId ?? ship.LocationId,
                storage is null ? InSpaceFlag : storage.IsShipBay ? ShipMaintenanceBayFlag : ContainerFlag), cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        var ejectedSnapshot = fitting.WithDogma(fitting.World, condition, []);
        return new ShipEjection(ship, capsule, escapeShip, events, ejectedSnapshot,
            [.. moduleChanges.Select(change => change.ModuleId)], hullCollapsed);
    }

    private async Task<bool> TryStoreEjectingHullAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Item ship, MaintenanceBayStorage storage, CancellationToken token)
    {
        if (storage.DestinationId == ship.Id ||
            await items.LockAndGetAsync(connection, transaction, storage.DestinationId, token) is not
                { Flag: InSpaceFlag } destination || destination.TypeId != storage.TypeId ||
            destination.LocationId != ship.LocationId ||
            !await storage.Authorize(connection, transaction, destination, token))
            return false;

        var contents = await items.LockContainerAsync(connection, transaction, destination.Id, token);
        var carriedTypes = (await items.LockContainerAsync(connection, transaction, ship.Id, token))
            .Select(item => item.TypeId).Distinct().ToArray();
        await statics.EnsureTypesAsync([ship.TypeId, destination.TypeId, .. carriedTypes, .. contents.Select(item => item.TypeId)], token);
        if (!ship.Singleton || ship.Quantity != 1 ||
            statics.Type(ship.TypeId) is not { CategoryId: 6, GroupId: not 29 } shipType ||
            statics.Type(destination.TypeId) is not { } destinationType)
            return false;
        if (storage.IsShipBay && destinationType.GroupId == 883 && shipType.Attributes.GetValueOrDefault(1891) <= 0)
            return false;
        foreach (var typeId in carriedTypes)
        {
            if (!await statics.TypeListNamesAsync(11, typeId, token))
                throw new MaintenanceBayStorageException(MaintenanceBayStorageRefusal.DisallowedCargo);
        }

        var attribute = statics.AttributeId(storage.IsShipBay ? "shipMaintenanceBayCapacity" : "capacity");
        var capacity = attribute is { } id ? destinationType.Attributes.GetValueOrDefault(id) : 0;
        if (capacity > 0)
        {
            var used = 0d;
            foreach (var item in contents)
            {
                if (storage.IsShipBay && item.Flag != ShipMaintenanceBayFlag)
                    continue;
                if (statics.Type(item.TypeId) is not { } type)
                    return false;
                used += ItemVolumeOf(type) * (item.Singleton ? 1 : Math.Max(1, item.Quantity));
            }
            if (used + ItemVolumeOf(shipType) > capacity + 0.0001)
                throw new MaintenanceBayStorageException(MaintenanceBayStorageRefusal.Full);
        }

        await items.MoveAsync(connection, transaction, ship.Id, destination.Id,
            storage.IsShipBay ? ShipMaintenanceBayFlag : ContainerFlag, token);
        return true;
    }

    internal static bool IsStoppedEffectCategory(int category) =>
        category is EffectDef.Activation or EffectDef.Target or EffectDef.Overload;

    /// <summary>Boards an unpiloted ship in the same solar system and transfers its hull and contents to the pilot.</summary>
    public async Task<ShipBoarding?> BoardInSpaceAsync(long characterId, int solarSystemId, long currentShipId, long shipId, long expectedOwnerId,
        CancellationToken cancellationToken = default, PgSpaceItemStore? spaceItems = null)
    {
        if (currentShipId <= 0 || shipId <= 0 || currentShipId == shipId || expectedOwnerId <= 0)
            return null;

        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, characterId, cancellationToken);
        var character = await characters.GetAsync(characterId, cancellationToken);
        if (character is not { ShipId: { } activeShipId, SolarSystemId: { } currentSystem }
            || activeShipId != currentShipId || currentSystem != solarSystemId
            || await items.LockAndGetAsync(connection, transaction, currentShipId, cancellationToken) is not { } current
            || await items.LockAndGetAsync(connection, transaction, shipId, cancellationToken) is not { } next
            || current.OwnerId != characterId || current.LocationId != solarSystemId || current.Flag != InSpaceFlag
            || next.LocationId != solarSystemId || next.Flag != InSpaceFlag || !next.Singleton
            || next.OwnerId != expectedOwnerId
            || await characters.HasActiveShipAsync(connection, transaction, shipId, cancellationToken))
            return null;

        await statics.EnsureTypesAsync([current.TypeId, next.TypeId], cancellationToken);
        if (statics.Type(current.TypeId) is not { CategoryId: 6, GroupId: 29 }
            || statics.Type(next.TypeId) is not { CategoryId: 6 } nextType || nextType.GroupId == 29)
            return null;

        if (spaceItems is not null &&
            await spaceItems.GetAsync(connection, transaction, shipId, cancellationToken, forUpdate: true) is { } placement &&
            placement.SolarSystemId != solarSystemId)
            return null;

        var previousOwnerId = next.OwnerId;
        var contents = new Dictionary<long, Item>();
        await TreeAsync(connection, transaction, next.Id, contents, cancellationToken);
        foreach (var item in contents.Values)
        {
            await items.MoveToOwnerAsync(connection, transaction, item.Id, characterId, item.LocationId, item.Flag, cancellationToken);
        }
        await items.MoveToOwnerAsync(connection, transaction, next.Id, characterId, solarSystemId, InSpaceFlag, cancellationToken);
        await items.DeleteAsync(connection, transaction, current.Id, cancellationToken);
        await characters.SetShipAsync(connection, transaction, characterId, next.Id, cancellationToken);
        if (spaceItems is not null)
            await spaceItems.RemoveAsync(connection, transaction, next.Id, cancellationToken);
        await WriteTransitionAsync(connection, transaction,
            new ShipTransitionEvent("board-in-space", characterId, next.Id, currentShipId,
                current.LocationId, current.Flag, next.LocationId, next.Flag), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new ShipBoarding(next.Id, previousOwnerId, characterId, character.CorporationId)
        {
            ConsumedCapsule = current,
        };
    }

    /// <summary>
    /// Boards a ship directly from an accessible maintenance container. The current non-capsule ship is stored in that same container,
    /// the target and its complete item tree transfer to the pilot, and the active-ship pointer changes in one PostgreSQL transaction.
    /// Source visibility and access rights are checked by the space service before this inventory authority is called.
    /// </summary>
    public async Task<StoredShipBoarding?> BoardStoredShipFromMaintenanceBayAsync(
        long characterId,
        int solarSystemId,
        long currentShipId,
        long sourceId,
        long shipId,
        bool sourceIsShipBay,
        bool mayTakeForeignShip,
        CancellationToken cancellationToken = default,
        Func<Npgsql.NpgsqlConnection, Npgsql.NpgsqlTransaction, CancellationToken, Task<bool>>? authorizeSource = null,
        PgSpaceItemStore? spaceItems = null)
    {
        if (characterId <= 0 || solarSystemId <= 0 || currentShipId <= 0 || sourceId <= 0 || shipId <= 0 ||
            currentShipId == sourceId || shipId == sourceId || shipId == currentShipId)
            return null;

        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, characterId, cancellationToken);
        var character = await characters.GetAsync(characterId, cancellationToken);
        if (character is not { ShipId: { } activeShipId, SolarSystemId: { } currentSystem } ||
            activeShipId != currentShipId || currentSystem != solarSystemId ||
            await items.LockAndGetAsync(connection, transaction, currentShipId, cancellationToken) is not { } current ||
            current.OwnerId != characterId || current.LocationId != solarSystemId || current.Flag != InSpaceFlag ||
            await items.LockAndGetAsync(connection, transaction, sourceId, cancellationToken) is not { } sourceItem ||
            sourceItem.LocationId != solarSystemId || sourceItem.Flag != InSpaceFlag ||
            await items.LockContainerAsync(connection, transaction, sourceId, cancellationToken) is not { } sourceContents ||
            await items.LockAndGetAsync(connection, transaction, shipId, cancellationToken) is not { } target ||
            target.LocationId != sourceId || target.Id == currentShipId || !target.Singleton || target.Quantity != 1 ||
            sourceIsShipBay && target.Flag != ShipMaintenanceBayFlag ||
            target.OwnerId != characterId && !mayTakeForeignShip)
            return null;

        if (authorizeSource is not null && !await authorizeSource(connection, transaction, cancellationToken))
            return null;

        await statics.EnsureTypesAsync([current.TypeId, sourceItem.TypeId, target.TypeId, .. sourceContents.Select(item => item.TypeId)], cancellationToken);
        var currentType = statics.Type(current.TypeId);
        var sourceType = statics.Type(sourceItem.TypeId);
        var targetType = statics.Type(target.TypeId);
        if (currentType?.CategoryId != 6 || sourceType is null || targetType?.CategoryId != 6 || target.TypeId == CapsuleTypeId)
            return null;
        if (target.TypeId == CapsuleTypeId || sourceIsShipBay &&
            !((statics.AttributeId("hasShipMaintenanceBay") is { } hasBay && sourceType.Attributes.GetValueOrDefault(hasBay) > 0) ||
              (statics.AttributeId("shipMaintenanceBayCapacity") is { } bayCapacity && sourceType.Attributes.GetValueOrDefault(bayCapacity) > 0)))
            return null;

        var targetContents = new List<Item>();
        async Task LockDescendantsAsync(long parentId, int depth)
        {
            if (depth > 16)
                throw new InvalidOperationException($"Ship {shipId} has an inventory tree deeper than 16 levels.");
            foreach (var child in await items.LockContainerAsync(connection, transaction, parentId, cancellationToken))
            {
                targetContents.Add(child);
                await LockDescendantsAsync(child.Id, depth + 1);
            }
        }
        await LockDescendantsAsync(target.Id, 0);
        await statics.EnsureTypesAsync(targetContents.Select(item => item.TypeId), cancellationToken);
        var activeSnapshot = await LoadAsync(characterId, cancellationToken);
        if (activeSnapshot is null || activeSnapshot.Ship.Id != currentShipId)
            return null;
        if (!await ShipContentsAllowedInBayAsync(target, ShipMaintenanceBayFlag, activeSnapshot.World, characterId, cancellationToken))
            return null;

        if (current.TypeId != CapsuleTypeId)
        {
            if (currentType is not { } storedType ||
                !await ShipContentsAllowedInBayAsync(current, ShipMaintenanceBayFlag, activeSnapshot.World, characterId, cancellationToken))
                return null;
            var capacityName = sourceIsShipBay ? "shipMaintenanceBayCapacity" : "capacity";
            var capacity = statics.AttributeId(capacityName) is { } capacityId
                ? sourceType.Attributes.GetValueOrDefault(capacityId, 0)
                : 0;
            if (capacity > 0)
            {
                var used = 0d;
                foreach (var stored in sourceContents.Where(item => item.Id != target.Id && (!sourceIsShipBay || item.Flag == ShipMaintenanceBayFlag)))
                {
                    if (statics.Type(stored.TypeId) is not { } storedHullType)
                        return null;
                    used += ItemVolumeOf(storedHullType) * (stored.Singleton ? 1 : Math.Max(1, stored.Quantity));
                }
                var shipVolume = ItemVolumeOf(storedType);
                if (used + shipVolume > capacity + 0.0001)
                    return null;
            }
        }

        var previousOwnerId = target.OwnerId;
        foreach (var item in targetContents)
        {
            if (item.OwnerId != characterId)
                await items.MoveToOwnerAsync(connection, transaction, item.Id, characterId, item.LocationId, item.Flag, cancellationToken);
        }
        await items.MoveToOwnerAsync(connection, transaction, target.Id, characterId, solarSystemId, InSpaceFlag, cancellationToken);
        var storedChanges = new List<ItemChanged>
        {
            new(target with { OwnerId = characterId, LocationId = solarSystemId, Flag = InSpaceFlag }, target.LocationId, target.Flag, target.Quantity, target.OwnerId),
        };
        if (current.TypeId != CapsuleTypeId)
        {
            var storedFlag = sourceIsShipBay ? ShipMaintenanceBayFlag : ContainerFlag;
            await items.MoveToOwnerAsync(connection, transaction, current.Id, characterId, sourceId, storedFlag, cancellationToken);
            storedChanges.Add(new(current with { LocationId = sourceId, Flag = storedFlag }, current.LocationId, current.Flag, current.Quantity));
            if (spaceItems is not null)
                await spaceItems.RemoveAsync(connection, transaction, current.Id, cancellationToken);
        }
        if (spaceItems is not null)
            await spaceItems.RemoveAsync(connection, transaction, target.Id, cancellationToken);
        await characters.SetShipAsync(connection, transaction, characterId, target.Id, cancellationToken);
        await WriteTransitionAsync(connection, transaction,
            new ShipTransitionEvent("board-stored", characterId, target.Id, currentShipId,
                current.LocationId, current.Flag, sourceId, sourceIsShipBay ? ShipMaintenanceBayFlag : ContainerFlag), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new StoredShipBoarding(
            new ShipBoarding(target.Id, previousOwnerId, characterId, character.CorporationId),
            new ShipChanged(target.Id, target.Id, [], [], storedChanges),
            target.TypeId);
    }

    public Task<bool> RecoverFromSpaceAsync(long characterId, CancellationToken cancellationToken = default) => RecoverFromSpaceAsync(characterId, null, cancellationToken);

    /// <summary>
    /// As <see cref="RecoverFromSpaceAsync(long, CancellationToken)"/>, and the character is put in the solar system of that station too when
    /// <paramref name="placeOf"/> says where it is (a ship that has jumped left the system its character docked in last).
    /// </summary>
    public async Task<bool> RecoverFromSpaceAsync(long characterId, Func<long, (int SolarSystemId, int ConstellationId, int RegionId)?>? placeOf, CancellationToken cancellationToken = default)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, characterId, cancellationToken);

        if (await characters.GetAsync(characterId, cancellationToken) is not { ShipId: { } shipId } character
            || await items.GetAsync(shipId, cancellationToken) is not { } ship || ship.OwnerId != characterId
            || ship.LocationId != character.SolarSystemId || ship.Flag != InSpaceFlag)
        {
            return false;
        }
        var stationId = character.StationId;
        var destination = placeOf?.Invoke(stationId);
        if (placeOf is not null && destination is null)
        {
            stationId = character.HomeStationId;
            destination = placeOf(stationId);
            if (destination is null)
                return false;
        }
        if (stationId <= 0)
            return false;

        await RecoverDronesAsync(connection, transaction, characterId, character.SolarSystemId, ship.Id, cancellationToken);
        await items.MoveAsync(connection, transaction, ship.Id, stationId, ItemFlags.Hangar, cancellationToken);
        var currentPlace = (character.SolarSystemId, character.ConstellationId, character.RegionId);
        var changedPlace = destination == currentPlace ? null : destination;
        if (stationId != character.StationId)
            await characters.SetStationAsync(connection, transaction, characterId, stationId, cancellationToken, changedPlace);
        else if (changedPlace is { } place)
            await characters.SetLocationAsync(connection, transaction, characterId, place.SolarSystemId, place.ConstellationId, place.RegionId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }
}
