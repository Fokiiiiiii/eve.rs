using Eve.Characters;
using Eve.Dogma;
using Eve.Fitting;
using Eve.Inventory;
using Eve.Skills;
using Npgsql;

namespace Eve.Ships;

public interface IWeaponBankStore
{
    Task<IReadOnlyDictionary<long, IReadOnlyList<long>>> WeaponBanksAsync(long shipId, CancellationToken cancellationToken = default);
    Task<IReadOnlyDictionary<long, IReadOnlyList<long>>> UpdateWeaponBanksAsync(
        long shipId,
        Func<IReadOnlyDictionary<long, IReadOnlyList<long>>, IReadOnlyDictionary<long, IReadOnlyList<long>>> update,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// A character's ship as a whole: what is in it, what is fitted to it, and what its modules are doing. A change to it runs in one
/// transaction across the modules that own the parts (ADR 0003): the item moves, the module state is kept, and the answer says what
/// dogma reports of the change. Only the character's active ship is handled.
/// </summary>
public sealed partial class CharacterShips(
    NpgsqlDataSource source, DogmaStatic statics, PgCharacterStore characters, PgItemStore items, PgSkillStore skills, PgModuleStateStore modules,
    CharacterTraining? training = null, ExpertSystems? expertSystems = null, string spaceSchema = PgSpaceItemStore.DefaultSchema) : IWeaponBankStore
{
    /// <summary>The inventory flags a ship's contents can be in besides its slots: the cargo hold.</summary>
    public const int CargoFlag = 5;

    public Func<Character, IReadOnlyList<CharacterSkill>, IReadOnlyList<CharacterSkill>>? CloneSkillLimits { get; init; }

    public Func<NpgsqlConnection, NpgsqlTransaction, Item, long?, CancellationToken, Task<Item?>>? LockFittingDepotAsync { get; set; }
    public Func<NpgsqlConnection, NpgsqlTransaction, Item, CancellationToken, Task<bool>>? LockMaintenanceBayFittingAsync { get; set; }

    private async Task<bool> HasSpaceFittingServiceAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Item ship, CancellationToken cancellationToken) =>
        LockMaintenanceBayFittingAsync is { } maintenance && await maintenance(connection, transaction, ship, cancellationToken)
        || LockFittingDepotAsync is { } depot && await depot(connection, transaction, ship, null, cancellationToken) is not null;

    public Func<NpgsqlConnection, NpgsqlTransaction, long, long, long, Item, long, CancellationToken, Task>? DeliverProjectItemsAsync { get; init; }

    private const int IsOnline = 2;
    private const int ChargeCategory = 8;
    private const int CapacitorCapacityAttribute = 482;
    public const int CapacitorChargeAttribute = 18;
    private const double OnlineCapacitorChargePercent = 95;
    private const double OnlineCapacitorRemainder = 0.33;
    private const double Tolerance = 1e-9;

    /// <summary>The character's unscaled learning attributes in dogma; only the skill handler's training estimate includes server speed.</summary>
    private Func<int, double>? LearningOf(long characterId) =>
        training is null ? null : attribute => training.Settings.Attribute(characterId, attribute);

    /// <summary>The skill levels the character's installed expert systems grant now (none without expert systems in this host).</summary>
    private async Task<IReadOnlyDictionary<int, int>?> GrantsOfAsync(long characterId, CancellationToken cancellationToken) =>
        expertSystems is null ? null : await expertSystems.GrantsAsync(characterId, cancellationToken);

    public async Task<bool> IsActiveHullInSystemAsync(long characterId, long shipId, int systemId, CancellationToken token)
    {
        var character = await characters.GetAsync(characterId, token);
        return character is not null && character.ShipId == shipId &&
            character.SolarSystemId == systemId && await items.GetAsync(shipId, token) is { } ship &&
            ship.OwnerId == characterId && ship.LocationId == systemId && ship.Flag == InSpaceFlag;
    }

    /// <summary>Reads the selected hull ID without loading fitting or inventory state.</summary>
    public async Task<long?> SelectedShipIdAsync(long characterId, CancellationToken cancellationToken) =>
        (await characters.GetAsync(characterId, cancellationToken).ConfigureAwait(false))?.ShipId;

    /// <summary>The character's active ship, or null when it has none. What the character's training has finished is settled into its skills first.</summary>
    public Task<ShipSnapshot?> LoadAsync(long characterId, CancellationToken cancellationToken = default) =>
        LoadSelectedShipAsync(characterId, null, cancellationToken);

    /// <summary>Reads the character's bound inventory and optionally its effective skill rows.</summary>
    public async Task<(Character Character, long ShipId, IReadOnlyList<CharacterSkill> Skills)?> ReadPilotInventoryAsync(
        long characterId, bool includeSkills, CancellationToken cancellationToken)
    {
        await SettleTrainingAsync(characterId, cancellationToken);
        var grants = includeSkills ? await GrantsOfAsync(characterId, cancellationToken) : null;
        if (await ShipSnapshot.ReadPilotAsync(characters, items, characterId, cancellationToken) is not { } pilot)
            return null;

        var effective = includeSkills
            ? await ShipSnapshot.ReadEffectiveSkillsAsync(skills, pilot.Character, grants, CloneSkillLimits, cancellationToken)
            : [];
        return (pilot.Character, pilot.Ship.Id, effective);
    }

    /// <summary>Loads the current ship after a skill change whose training settlement is already in progress or complete.</summary>
    public Task<ShipSnapshot?> LoadAfterTrainingSettledAsync(long characterId, CancellationToken cancellationToken = default) =>
        LoadSelectedShipAsync(characterId, null, cancellationToken, settleTraining: false);

    public Task<ShipSnapshot?> LoadShipAsync(long characterId, long shipId, CancellationToken cancellationToken = default) =>
        LoadSelectedShipAsync(characterId, shipId, cancellationToken);

    /// <summary>Loads an unfitted inventory item's static and persisted instance dogma.</summary>
    public async Task<DogmaWorld> LoadInventoryDogmaAsync(Item item, CancellationToken token)
    {
        var provenance = await items.Mutations.GetAsync(item.Id, token);
        await statics.EnsureTypesAsync(ItemDogma.TypeIdsOf(item, provenance), token);

        var world = new DogmaWorld(statics, item.OwnerId, 0);
        var damage = CrystalDamageState.IsDamageable(statics, item.TypeId) ? statics.AttributeId("damage") : null;
        world.Add(ItemDogma.Of(item, item.OwnerId, item.LocationId, item.Flag,
            mutation: provenance, crystalDamageAttributeId: damage));
        if (statics.AttributeId("quantity") is { } quantity)
            world.SetValue(item.Id, quantity, item.Singleton ? 1 : item.Quantity);
        return world;
    }

    public Task<IReadOnlyDictionary<long, IReadOnlyList<long>>> WeaponBanksAsync(long shipId, CancellationToken cancellationToken = default) =>
        modules.WeaponBanksAsync(shipId, cancellationToken);

    public Task<IReadOnlyDictionary<long, IReadOnlyList<long>>> UpdateWeaponBanksAsync(
        long shipId,
        Func<IReadOnlyDictionary<long, IReadOnlyList<long>>, IReadOnlyDictionary<long, IReadOnlyList<long>>> update,
        CancellationToken cancellationToken = default) =>
        modules.UpdateWeaponBanksAsync(shipId, update, cancellationToken);

    private async Task<ShipSnapshot?> LoadSelectedShipAsync(long characterId, long? shipId, CancellationToken cancellationToken,
        long? shipOwnerIdOverride = null, bool settleTraining = true)
    {
        if (settleTraining) await SettleTrainingAsync(characterId, cancellationToken);
        return await ShipSnapshot.LoadAsync(statics, characters, items, skills, modules, characterId, LearningOf(characterId), cancellationToken, shipId, shipOwnerIdOverride, await GrantsOfAsync(characterId, cancellationToken), CloneSkillLimits);
    }

    private async Task SettleTrainingAsync(long characterId, CancellationToken cancellationToken)
    {
        if (training is not null && await characters.GetAsync(characterId, cancellationToken) is { } owner)
        {
            await training.SettleAsync(characterId, owner.AccountId, cancellationToken);
        }
    }

    /// <summary>
    /// What changed in the character's ship when its skills went from <paramref name="before"/> to what they are now: the ship's attributes
    /// that differ, in the order of the attributes.
    /// </summary>
    public async Task<(ShipSnapshot? Snapshot, IReadOnlyList<AttributeChanged> Changes, bool CloneJumpCooldownChanged, bool LevelsChanged)> LoadSkillChangesAsync(long characterId, IReadOnlyList<CharacterSkill> before,
        IReadOnlyDictionary<int, int>? grantsBefore = null, CancellationToken cancellationToken = default,
        bool trainingAlreadySettled = false, bool previousWasOmega = false)
    {
        if (!trainingAlreadySettled) await SettleTrainingAsync(characterId, cancellationToken);
        var grants = await GrantsOfAsync(characterId, cancellationToken);
        var now = await ShipSnapshot.LoadAsync(statics, characters, items, skills, modules, characterId, LearningOf(characterId), cancellationToken, expertGrants: grants, cloneSkillLimits: CloneSkillLimits);
        if (now is null) return (null, [], false, false);
        var previous = !previousWasOmega && CloneSkillLimits is { } limits ? limits(now.Character, before) : before;
        if ((grantsBefore ?? grants) is { Count: > 0 } priorGrants)
            previous = ExpertSystemRules.Effective(previous, priorGrants);
        await statics.EnsureTypesAsync(previous.Select(skill => skill.TypeId), cancellationToken);
        var was = now.WithPreviousSkills(statics, previous);
        const int cloneJumpCooldown = 1921;
        static IEnumerable<(int TypeId, int Level)> TrainedLevels(IReadOnlyList<CharacterSkill> list) =>
            list.Where(skill => skill.Level > 0).OrderBy(skill => skill.TypeId).Select(skill => (skill.TypeId, skill.Level));

        var previousLevels = TrainedLevels(previous).ToArray();
        var currentLevels = TrainedLevels(now.Skills).ToDictionary(skill => skill.TypeId, skill => skill.Level);
        var changes = ShipChanges(now.Ship.Id, was.Attributes(now.Ship.Id), now.World.Attributes(now.Ship.Id)).ToList();
        if (previousLevels.Any(skill => currentLevels.GetValueOrDefault(skill.TypeId) < skill.Level))
        {
            foreach (var module in now.Fitted)
                changes.AddRange(ShipChanges(module.Id, was.Attributes(module.Id), now.World.Attributes(module.Id)));
        }
        return (now, changes, was.Get(characterId, cloneJumpCooldown) != now.World.Get(characterId, cloneJumpCooldown),
            !previousLevels.SequenceEqual(TrainedLevels(now.Skills)));
    }

    /// <summary>One character's changes to its ships and items happen one after the other.</summary>
    public static async Task LockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long characterId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock($1)", connection, transaction) { Parameters = { new() { Value = characterId } } };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public static Task LockInventoryAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long characterId, CancellationToken cancellationToken) =>
        LockAsync(connection, transaction, characterId, cancellationToken);

    /// <summary>A refusal about a skill names the skill, so its type is made known to the static data.</summary>
    private async Task NameTheSkillAsync(FitFailure failure, CancellationToken cancellationToken)
    {
        if (failure.Error != FitError.SkillRequired)
        {
            return;
        }
        int[] skills;
        if (failure.MissingSkills.Count > 0)
        {
            skills = failure.MissingSkills.Select(requirement => requirement.SkillTypeId).ToArray();
        }
        else if (failure.Data.TryGetValue("skillTypeID", out var skill))
        {
            skills = [(int)skill];
        }
        else
        {
            skills = [];
        }
        await statics.EnsureTypesAsync(skills, cancellationToken);
    }

    private static bool Differs(double? old, double now) => old is not { } value || Math.Abs(value - now) > Tolerance * Math.Max(1d, Math.Abs(now));

    /// <summary>The ship's attributes that changed between two states, in the order of the attributes.</summary>
    private static IEnumerable<AttributeChanged> ShipChanges(long shipId, IReadOnlyDictionary<int, double> before, IReadOnlyDictionary<int, double> after) =>
        after.Keys.Union(before.Keys).Order()
            .Where(id => after.TryGetValue(id, out var now) && Differs(before.TryGetValue(id, out var old) ? old : null, now))
            .Select(id => new AttributeChanged(shipId, id, before.TryGetValue(id, out var old) ? old : null, after[id]));

    private static AttributeChanged? Changed(long itemId, int attribute, double before, double after) =>
        Math.Abs(before - after) > Tolerance ? new AttributeChanged(itemId, attribute, before, after) : null;

    /// <summary>Updates the ship's Dogma with the replacement stance item and returns the attribute changes for its fitting.</summary>
    public static IReadOnlyList<DogmaEvent> ApplyStanceModifier(ShipSnapshot snapshot, IEnumerable<long> previousIds, Item modifier)
    {
        var world = snapshot.World;
        var affectedIds = snapshot.Fitted.Select(module => module.Id).Prepend(snapshot.Ship.Id).ToArray();
        var before = affectedIds.ToDictionary(id => id, world.Attributes);
        foreach (var id in previousIds)
            world.Remove(id);
        world.Add(ItemDogma.Of(modifier, snapshot.Character.Id, snapshot.Ship.Id, ItemFlags.HiddenModifiers, ItemState.Online));
        return [.. affectedIds.SelectMany(id => ShipChanges(id, before[id], world.Attributes(id)))];
    }

    /// <summary>
    /// Moves an item the character owns to the ship it flies or to the hangar of the station the ship is in: fitting it (in the slot asked
    /// for, or the first that suits), taking it out of its slot, or putting it in the cargo hold.
    /// </summary>
    public async Task<ShipOutcome> SplitStackAsync(
        long characterId, long itemId, long stationId, long ownerId, long quantity, CancellationToken cancellationToken = default,
        (long LocationId, int Flag)? authorizedOfficeStack = null)
    {
        if (quantity <= 0) return new NothingHappened();

        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, characterId, cancellationToken);

        var character = await characters.LockAndGetAsync(connection, transaction, characterId, cancellationToken);
        var item = await items.LockAndGetAsync(connection, transaction, itemId, cancellationToken);
        if ((character?.StructureId ?? character?.StationId) != stationId || item is null || item.OwnerId != ownerId
            || item.Singleton || quantity >= item.Quantity
            || await items.IsInCustodyAsync(connection, transaction, item, cancellationToken))
            return new NothingHappened();

        if (authorizedOfficeStack is { } officeStack)
        {
            if (character?.CorporationId != ownerId || item.LocationId != officeStack.LocationId ||
                item.Flag != officeStack.Flag || !ItemFlags.IsCorporationHangar(item.Flag))
                return new NothingHappened();
        }
        else if ((item.LocationId != stationId
                && !await IsOwnedDockedInventoryAsync(item.LocationId, ownerId, stationId, cancellationToken))
            || (item.LocationId == stationId && item.Flag != ItemFlags.Hangar && !ItemFlags.IsCorporationHangar(item.Flag)))
        {
            return new NothingHappened();
        }

        var created = await items.MoveStackAsync(
            connection, transaction, item, quantity, ownerId, item.LocationId, item.Flag, cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return new ShipChanged(created.Id, 0, [], [],
        [
            new(item with { Quantity = item.Quantity - quantity }, item.LocationId, item.Flag, item.Quantity),
            new(created, 0, created.Flag, 0, item.OwnerId)
        ]);
    }

    public async Task<ShipOutcome> MoveAsync(
        long characterId, long itemId, long sourceLocationId, long destinationLocationId, int? flag, long? quantity,
        CancellationToken cancellationToken = default, long? sourceOwnerId = null, long? destinationOwnerId = null,
        Item? structureHull = null, int? structureSourceFlag = null, (long StationId, int Flag)? officeSource = null,
        Func<ShipSnapshot, Item, CancellationToken, ValueTask<ShipSnapshot?>>? structureFitting = null,
        int? replacementTypeId = null,
        Func<NpgsqlConnection, NpgsqlTransaction, CancellationToken, Task<bool>>? lockStructure = null,
        Func<NpgsqlConnection, NpgsqlTransaction, Item, CancellationToken, Task>? removeServiceFitting = null,
        bool depotRefit = false, Func<NpgsqlConnection, NpgsqlTransaction, CancellationToken, Task<bool>>? authorizeOfficeTake = null,
        bool loadFittedCharge = false)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, characterId, cancellationToken);
        if (structureHull is not null && destinationLocationId == structureHull.Id && flag == FighterBayFlag)
            await LockAsync(connection, transaction, structureHull.Id, cancellationToken);
        if (lockStructure is not null && !await lockStructure(connection, transaction, cancellationToken))
            return new NothingHappened();

        var activeSnapshot = await LoadAsync(characterId, cancellationToken);
        if (activeSnapshot is null
            || await items.LockAndGetAsync(connection, transaction, itemId, cancellationToken) is not { } item
            || (item.OwnerId != characterId && item.OwnerId != sourceOwnerId) || item.Id == activeSnapshot.Ship.Id
            || item.Flag == ItemFlags.StructureDeed
            || structureSourceFlag is { } sourceFlag && (sourceFlag != item.Flag || item.OwnerId != sourceOwnerId
                || item.LocationId != sourceLocationId || item.LocationId != structureHull?.Id)
            || officeSource is { } office &&
                (item.Flag != office.Flag || item.OwnerId != sourceOwnerId || item.LocationId != sourceLocationId
                    || activeSnapshot.Character.StructureId is not null || activeSnapshot.Character.StationId != office.StationId
                    || activeSnapshot.Ship.LocationId != office.StationId))
        {
            return new NothingHappened();
        }

        var unfittingStructure = structureFitting is not null && flag == ItemFlags.Hangar;
        // Controlled unfitting is authorized by the structure lock and fitting checks in this transaction.
        if (sourceOwnerId is not null && structureSourceFlag is null
            && !(unfittingStructure && lockStructure is not null && officeSource is null)
            && (authorizeOfficeTake is null || !await authorizeOfficeTake(connection, transaction, cancellationToken)))
            return new NothingHappened();

        var activeShip = activeSnapshot.Ship;
        var station = activeShip.LocationId;
        var dockedAt = activeSnapshot.Character.StructureId ?? activeSnapshot.Character.StationId;
        var fittingStructure = structureFitting is not null;
        if (structureHull is not null &&
            (station != structureHull.Id || dockedAt != station || activeShip.Flag != ItemFlags.Hangar
                || activeSnapshot.Character.CorporationId != structureHull.OwnerId))
            return new NothingHappened();
        var selectedShipId = destinationLocationId != station && destinationLocationId != activeShip.Id
            ? destinationLocationId
            : officeSource is null && sourceLocationId != station && sourceLocationId != activeShip.Id
                ? sourceLocationId
                : activeShip.Id;
        var snapshot = activeSnapshot;
        Item? depot = null;
        if (depotRefit)
        {
            if (activeShip.Flag != InSpaceFlag || activeShip.OwnerId != characterId || item.OwnerId != characterId ||
                (sourceLocationId != activeShip.Id && destinationLocationId != activeShip.Id) ||
                sourceLocationId != item.LocationId)
                return new NothingHappened();
            if (sourceLocationId == activeShip.Id && destinationLocationId == activeShip.Id)
            {
                if (!await HasSpaceFittingServiceAsync(connection, transaction, activeShip, cancellationToken))
                    return new NothingHappened();
            }
            else
            {
                if (LockFittingDepotAsync is not { } authorize ||
                    await authorize(connection, transaction, activeShip, selectedShipId, cancellationToken) is not { } storage ||
                    sourceLocationId != activeShip.Id && (sourceLocationId != storage.Id || item.Flag != ContainerFlag) ||
                    destinationLocationId != activeShip.Id && destinationLocationId != storage.Id)
                    return new NothingHappened();
                depot = storage;
            }
        }
        else if (structureFitting is not null)
        {
            await LockAsync(connection, transaction, station, cancellationToken);
            // Docking can store an Upwell location in station_id. The structure authority validates the live hull and session.
            if (dockedAt != station || activeShip.Flag != ItemFlags.Hangar
                || sourceLocationId != station || destinationLocationId != station
                || item.LocationId != station
                || (unfittingStructure
                    ? !Slots.IsSlotFlag(item.Flag) || item.OwnerId != sourceOwnerId
                    : item.Flag != ItemFlags.Hangar || item.OwnerId != characterId)
                || await structureFitting(activeSnapshot, item, cancellationToken) is not { } structure
                || structure.Ship.Id != station || structure.Ship.OwnerId != activeSnapshot.Character.CorporationId
                || unfittingStructure && item.OwnerId != structure.Ship.OwnerId)
                return new NothingHappened();
            snapshot = structure;
            destinationOwnerId = unfittingStructure ? characterId : structure.Ship.OwnerId;
        }
        else if (selectedShipId != activeShip.Id
            && !(selectedShipId == sourceLocationId && dockedAt == station
                && (destinationLocationId == station || destinationLocationId == activeShip.Id)
                && await IsOwnedDockedContainerAsync(sourceLocationId, sourceOwnerId ?? characterId, station, cancellationToken)))
        {
            if (await items.LockAndGetAsync(connection, transaction, selectedShipId, cancellationToken) is not { } selectedShip
                || (selectedShip.OwnerId != characterId && selectedShip.OwnerId != destinationOwnerId)
                || selectedShip.LocationId != station
                || (selectedShip.Flag != ItemFlags.Hangar && !ItemFlags.IsCorporationHangar(selectedShip.Flag))
                || selectedShip.Quantity != 1)
            {
                return new NothingHappened();
            }
            await statics.EnsureTypesAsync([selectedShip.TypeId], cancellationToken);
            if (statics.Type(selectedShip.TypeId)?.CategoryId != 6)
            {
                return new NothingHappened();
            }
            if (sourceLocationId != destinationLocationId
                && (sourceLocationId == activeShip.Id || destinationLocationId == activeShip.Id)
                && (sourceLocationId == selectedShipId || destinationLocationId == selectedShipId))
            {
                if (dockedAt != station || activeShip.Flag != ItemFlags.Hangar || !activeShip.Singleton
                    || activeShip.OwnerId != characterId || selectedShip.OwnerId != characterId
                    || selectedShip.Flag != ItemFlags.Hangar || !selectedShip.Singleton
                    || item.OwnerId != characterId || item.LocationId != sourceLocationId
                    || !IsShipHoldFlag(item.Flag))
                    return new NothingHappened();
                if (destinationLocationId == activeShip.Id)
                    snapshot = activeSnapshot;
                else
                    snapshot = await LoadSelectedShipAsync(characterId, selectedShipId, cancellationToken, selectedShip.OwnerId);
            }
            else
                snapshot = await LoadSelectedShipAsync(characterId, selectedShipId, cancellationToken, selectedShip.OwnerId);
            if (snapshot is null)
            {
                return new NothingHappened();
            }
        }

        var outcome = await MoveWithSnapshotAsync(connection, transaction, snapshot, item, characterId,
            sourceLocationId, destinationLocationId, flag, quantity, station, dockedAt, cancellationToken,
            sourceOwnerId, destinationOwnerId, structureHull, officeSource, fittingStructure, unfittingStructure,
            replacementTypeId: replacementTypeId, removeServiceFitting: removeServiceFitting, depot: depot, inSpaceRefit: depotRefit,
            loadFittedCharge: loadFittedCharge);
        if (outcome is ShipChanged or Reloaded)
            await transaction.CommitAsync(cancellationToken);
        return outcome;
    }

    public async Task<ShipOutcome> FitNewModuleAsync(long characterId, long shipId, int typeId, int? flag,
        long? dockedLocation, int? system, CancellationToken token)
    {
        await using var connection = await source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await LockAsync(connection, transaction, characterId, token);
        if (await LoadShipAsync(characterId, shipId, token) is not { } snapshot ||
            snapshot.Ship.OwnerId != characterId || !snapshot.Ship.Singleton ||
            (dockedLocation is { } dock
                ? snapshot.Ship.Flag != ItemFlags.Hangar || snapshot.Ship.LocationId != dock || HangarLocationOf(snapshot.Character) != dock
                : snapshot.Character.ShipId != shipId || snapshot.Ship.Flag != InSpaceFlag || snapshot.Ship.LocationId != system))
            return new NothingHappened();

        var id = await items.CreateAsync(connection, transaction,
            new NewItem(typeId, characterId, shipId, CargoFlag, 1, Singleton: true), token);
        var module = new Item(id, typeId, characterId, shipId, CargoFlag, 1, true, null);
        var result = await MoveWithSnapshotAsync(connection, transaction, snapshot, module, characterId,
            shipId, shipId, flag, null, snapshot.Ship.LocationId, dockedLocation, token);
        if (result is ShipChanged)
            await transaction.CommitAsync(token);
        return result;
    }

    private async Task<ShipOutcome> MoveWithSnapshotAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, ShipSnapshot snapshot, Item item, long characterId,
        long sourceLocationId, long destinationLocationId, int? flag, long? quantity, long station, long? dockedAt,
        CancellationToken cancellationToken, long? sourceOwnerId = null, long? destinationOwnerId = null,
        Item? structureHull = null, (long StationId, int Flag)? officeSource = null,
        bool fittingStructure = false, bool unfittingStructure = false, bool reuseSnapshot = false,
        int? replacementTypeId = null,
        Func<NpgsqlConnection, NpgsqlTransaction, Item, CancellationToken, Task>? removeServiceFitting = null, Item? depot = null,
        bool inSpaceRefit = false, bool loadFittedCharge = false)
    {
        inSpaceRefit |= depot is not null;
        var ship = snapshot.Ship;
        if (item.Id == ship.Id)
        {
            return new NothingHappened();
        }
        var inShip = fittingStructure ? unfittingStructure : item.LocationId == ship.Id;
        var inHangar = !inShip && item.LocationId == station || officeSource is not null;
        var inContainer = item.LocationId == depot?.Id || !inShip && !inHangar && dockedAt == station
            && await IsOwnedDockedInventoryAsync(item.LocationId, sourceOwnerId ?? characterId, station, cancellationToken);
        var toShip = fittingStructure ? !unfittingStructure : destinationLocationId == ship.Id;
        var toHangar = !toShip && (destinationLocationId == station || destinationLocationId == depot?.Id);
        if ((!inShip && !inHangar && !inContainer) || (!toShip && !toHangar) || (sourceLocationId != item.LocationId && !(inShip && sourceLocationId == station)))
        {
            return new NothingHappened();
        }
        if (quantity is { } asked && !item.Singleton && (asked <= 0 || asked > item.Quantity))
        {
            return new NothingHappened();
        }
        var splits = quantity is { } some && !item.Singleton && some < item.Quantity;
        if (inShip && !ship.Singleton)
        {
            return new NothingHappened();
        }
        if (inShip && Slots.FamilyOfFlag(item.Flag) == SlotFamily.Rig && (!toShip || flag is { } rigDestination && IsShipHoldFlag(rigDestination)) &&
            (statics.Type(ship.TypeId) is not { } shipType || !FittingRules.CanUnfitRigWithoutDestruction(shipType)))
        {
            return new NothingHappened(); // rigs on other hulls remain non-removable here
        }

        var unpack = toShip && !ship.Singleton;
        var provenance = await items.Mutations.GetAsync(item.Id, cancellationToken);
        await statics.EnsureTypesAsync(ItemDogma.TypeIdsOf(item, provenance), cancellationToken);
        var world = snapshot.World;
        var type = statics.Type(item.TypeId);
        var wasInSlot = inShip && Slots.IsSlotFlag(item.Flag);
        if (loadFittedCharge && toShip && !fittingStructure && ship.Singleton && ship.OwnerId == characterId
            && dockedAt == station && ship.Flag == ItemFlags.Hangar && !wasInSlot
            && type is { CategoryId: ChargeCategory } && flag is { } chargeSlot && Slots.IsSlotFlag(chargeSlot)
            && await LoadFittedChargeAsync(connection, transaction, snapshot, item, type, chargeSlot, quantity, cancellationToken) is { } loaded)
            return loaded;

        if (inSpaceRefit && wasInSlot && (!toShip || flag is { } destinationHold && IsShipHoldFlag(destinationHold))
            && await statics.TypeListNamesAsync(CannotBeUnfittedTypeList, item.TypeId, cancellationToken))
            return new ShipRefused(ShipRefusal.CannotUnfitItem, ModuleTypeId: item.TypeId);
        if (inSpaceRefit && (flag is { } target && Slots.FamilyOfFlag(target) == SlotFamily.Rig ||
            toShip && flag is null or 0 && type is not null && Slots.FamilyOfType(type) == SlotFamily.Rig))
            return new ShipRefused(ShipRefusal.CannotFit, FitFailure.Of(FitError.TypeNotFittable), item.TypeId, ship.TypeId);
        var state = wasInSlot ? world.Item(item.Id)?.State ?? ItemState.Offline : ItemState.Offline;
        if (fittingStructure && (type is not { Published: true } || type.CategoryId != statics.CategoryId("Structure Module")))
            return new ShipRefused(ShipRefusal.CannotFit, FitFailure.Of(FitError.TypeNotFittable), item.TypeId, ship.TypeId);
        var removingService = unfittingStructure && Slots.FamilyOfFlag(item.Flag) == SlotFamily.Service && removeServiceFitting is not null;
        if (unfittingStructure && (state != ItemState.Offline && !removingService || snapshot.Charges.Any(charge => charge.Flag == item.Flag)))
            return new ShipRefused(ShipRefusal.NotAllowedInHold, ModuleTypeId: item.TypeId, ShipTypeId: ship.TypeId);
        var shipBefore = world.Attributes(ship.Id);
        var moduleBefore = wasInSlot ? world.Get(item.Id, IsOnline) : 0d;
        var cargoCapacityAttribute = CapacityAttributeOf(CargoFlag);
        var cargoCapacityBefore = cargoCapacityAttribute is { } cargoAttribute ? world.Get(ship.Id, cargoAttribute) : 0d;

        Item[] replaced = [];
        List<DogmaEvent>? replacementEvents = null;
        if (inSpaceRefit && wasInSlot && type?.CategoryId != ChargeCategory &&
            (!toShip || flag is { } holdFlag && IsShipHoldFlag(holdFlag)))
        {
            replaced = snapshot.Charges.Where(row => row.Flag == item.Flag).ToArray();
            foreach (var charge in replaced)
                world.Remove(charge.Id);
        }
        if (replacementTypeId is { } expectedType)
        {
            if (item.TypeId != expectedType || item.OwnerId != characterId || !toShip ||
                (!inSpaceRefit && (dockedAt != station || ship.Flag != ItemFlags.Hangar)) || flag is not { } replacementSlot
                || !CanReplaceSavedFittingSlot(ship.TypeId, replacementSlot)
                || snapshot.Fitted.Any(row => row.Flag == replacementSlot && row.TypeId == expectedType))
                return new NothingHappened();
            replaced = snapshot.Fitted.Concat(snapshot.Charges).Where(row => row.Flag == replacementSlot).ToArray();
            foreach (var occupant in replaced)
                if (await statics.TypeListNamesAsync(CannotBeUnfittedTypeList, occupant.TypeId, cancellationToken))
                    return new NothingHappened();
            foreach (var occupant in replaced)
                RemoveFittingFromWorld(world, occupant, replacementEvents ??= []);
        }

        // the item is held in the hangar, out of any slot, while it is worked out where it goes
        world.Remove(item.Id);
        var fittingCandidate = item.Singleton || type?.CategoryId == ChargeCategory ? item : item with { Quantity = 1, Singleton = true };
        var candidate = world.Add(ItemDogma.Of(fittingCandidate, characterId, station, ItemFlags.Hangar, mutation: provenance));

        int destinationFlag;
        if (toHangar)
        {
            if (depot is not null)
            {
                if (await RefuseWhatDoesNotFitContainerAsync(depot, item, splits ? quantity!.Value : item.Quantity, cancellationToken) is { } crowded)
                    return crowded;
                destinationFlag = ContainerFlag;
            }
            else if (structureHull is not null && flag is { } bay && IsDockedStructureStorageFlag(bay)
                && destinationOwnerId == structureHull.OwnerId)
            {
                if (!CanStoreInStructureBay(bay, structureHull.TypeId, type))
                    return new ShipRefused(ShipRefusal.NotAllowedInHold, ModuleTypeId: item.TypeId, ShipTypeId: structureHull.TypeId);
                if (bay == FighterBayFlag && !(item.LocationId == station && item.Flag == bay && item.OwnerId == structureHull.OwnerId))
                {
                    await statics.EnsureTypesAsync([structureHull.TypeId], cancellationToken);
                    var contents = await items.InContainerAsync(connection, transaction, station, cancellationToken);
                    var used = await VolumeOfAsync(contents.Where(row => row.Flag == bay && row.OwnerId == structureHull.OwnerId), cancellationToken);
                    var requested = await VolumeOfAsync([item with { Quantity = splits ? quantity!.Value : item.Quantity }], cancellationToken);
                    var capacity = StructureFighterBayCapacity(statics, structureHull.TypeId);
                    if (used + requested > capacity || capacity <= 0)
                        return new ShipRefused(ShipRefusal.NotAllowedInHold, ModuleTypeId: item.TypeId, ShipTypeId: structureHull.TypeId);
                }
                destinationFlag = bay;
            }
            else if (flag is { } requestedHangarFlag && ItemFlags.IsCorporationHangar(requestedHangarFlag))
            {
                if (destinationOwnerId is not { } corporationId || corporationId <= 0 || corporationId == characterId)
                    return new NothingHappened();
                destinationFlag = requestedHangarFlag;
            }
            else
            {
                if (flag is not null and not 0 && flag != ItemFlags.Hangar)
                    return new NothingHappened();
                if (destinationOwnerId is { } unexpectedOwner && unexpectedOwner != characterId)
                    return new NothingHappened();
                destinationFlag = ItemFlags.Hangar;
            }
        }
        else if (flag is { } slot and > 0 && Slots.IsSlotFlag(slot))
        {
            if (FittingRules.Check(world, statics, ship.Id, candidate, slot) is { } failure)
            {
                await NameTheSkillAsync(failure, cancellationToken);
                return new ShipRefused(ShipRefusal.CannotFit, failure, item.TypeId, ship.TypeId);
            }
            destinationFlag = slot;
        }
        else if (flag is null or 0 && type is not null && Slots.FamilyOfType(type) is not null && type.CategoryId != ChargeCategory)
        {
            if (FittingRules.FirstFreeSlot(world, statics, ship.Id, candidate) is not { } free)
            {
                return new ShipRefused(ShipRefusal.NoSuitableSlot, null, item.TypeId, ship.TypeId);
            }
            destinationFlag = free;
        }
        else if (toShip && flag is { } hold && IsShipHoldFlag(hold))
        {
            destinationFlag = hold;
        }
        else if (flag is null or 0 || flag == CargoFlag)
        {
            destinationFlag = CargoFlag;
        }
        else
        {
            return new NothingHappened();
        }

        if (toShip && IsShipHoldFlag(destinationFlag) && !CanAddToShipHold(destinationFlag, type, item.Singleton, item.Quantity))
            return RefuseHoldItem(destinationFlag, item.TypeId, ship.TypeId);
        if (toShip && (destinationFlag is ShipMaintenanceBayFlag or FrigateEscapeBayFlag)
            && !await ShipContentsAllowedInBayAsync(item, destinationFlag, world, characterId, cancellationToken))
            return destinationFlag == ShipMaintenanceBayFlag
                ? new ShipRefused(ShipRefusal.MaintenanceBayCargoRestricted, ModuleTypeId: item.TypeId, ShipTypeId: ship.TypeId)
                : RefuseHoldItem(destinationFlag, item.TypeId, ship.TypeId);

        var destinationItemOwnerId = destinationOwnerId ?? characterId;
        if (structureHull is not null && destinationLocationId == item.LocationId
            && destinationFlag == item.Flag && destinationItemOwnerId == item.OwnerId)
            return new NothingHappened();

        // what the ship is once the item is where it goes
        var landsInSlot = toShip && Slots.IsSlotFlag(destinationFlag);
        var fitStackAsSingleton = landsInSlot && type?.CategoryId != ChargeCategory && !item.Singleton;
        var movedQuantity = fitStackAsSingleton ? 1 : quantity;
        splits = movedQuantity is { } move && !item.Singleton && move < item.Quantity;
        if (splits && landsInSlot && !fitStackAsSingleton)
        {
            return new NothingHappened();
        }
        if (toShip && IsShipHoldFlag(destinationFlag) && !(inShip && item.Flag == destinationFlag)
            && await RefuseWhatDoesNotFitAsync(snapshot, item, splits ? quantity!.Value : item.Quantity, destinationFlag, cancellationToken) is { } full)
        {
            return full;
        }
        var newState = wasInSlot && landsInSlot ? state : ItemState.Offline;
        world.Remove(item.Id);
        if (landsInSlot)
        {
            world.Add(ItemDogma.Of(fittingCandidate, characterId, ship.Id, destinationFlag, newState, provenance));
        }
        if (replaced.Length != 0 && Slots.FamilyOfFlag(destinationFlag) == SlotFamily.Subsystem)
        {
            if (FittingRules.CheckRetainedFitting(world, statics, ship.Id, item.Id, shipBefore) is { } failure)
                return new ShipRefused(ShipRefusal.CannotFit, failure, item.TypeId, ship.TypeId);
            if (CapacityAttributeOf(DroneBayFlag) is { } droneCapacity)
            {
                var capacity = world.Get(ship.Id, droneCapacity);
                if (capacity < shipBefore.GetValueOrDefault(droneCapacity) - RoomTolerance
                    && await VolumeOfAsync((await items.InContainerAsync(ship.Id, cancellationToken))
                        .Where(row => row.Flag == DroneBayFlag), cancellationToken) > capacity + RoomTolerance)
                    return new ShipRefused(ShipRefusal.NotAllowedInHold, ModuleTypeId: item.TypeId, ShipTypeId: ship.TypeId);
            }
        }
        if ((wasInSlot || replaced.Length != 0) && cargoCapacityAttribute is { } cargoAttributeAfter)
        {
            var addedCargoVolume = inSpaceRefit && wasInSlot && destinationFlag == CargoFlag
                ? await VolumeOfAsync([item], cancellationToken)
                : 0d;
            if (await RefuseCargoCapacityLossAsync(
                    snapshot,
                    cargoCapacityBefore,
                    world.Get(ship.Id, cargoAttributeAfter),
                    addedCargoVolume,
                    cancellationToken) is { } cargoRefusal)
            {
                return inSpaceRefit ? AsCargoSpaceError(cargoRefusal) : cargoRefusal;
            }
        }
        var shipAfter = world.Attributes(ship.Id);

        if (removingService)
            await removeServiceFitting!(connection, transaction, item, cancellationToken);

        if (unpack)
        {
            await items.MakeSingletonAsync(connection, transaction, ship.Id, cancellationToken);
        }

        if (inSpaceRefit && replaced.Length > 0)
        {
            if (cargoCapacityAttribute is not { } capacityId) return new NothingHappened();
            var cargo = (await items.InContainerAsync(ship.Id, cancellationToken))
                .Where(row => row.Flag == CargoFlag && (row.Id != item.Id || splits))
                .Select(row => row.Id == item.Id ? row with { Quantity = row.Quantity - 1 } : row).ToArray();
            var unloaded = destinationFlag == CargoFlag ? replaced.Append(item).ToArray() : replaced;
            if (await RefuseWhatDoesNotFitTogetherAsync(ship.TypeId, world.Get(ship.Id, capacityId),
                cargo, unloaded, CargoFlag, cancellationToken) is { } refusal)
                return refusal;
        }
        List<ItemMoved>? replacementMoves = null;
        foreach (var occupant in replaced)
            (replacementMoves ??= []).Add(await MoveFittingToHangarAsync(connection, transaction, ship, occupant, cancellationToken, toCargo: inSpaceRefit));

        if (destinationFlag == ItemFlags.Deliveries)
        {
            if (DeliverProjectItemsAsync is null || item.OwnerId != characterId || dockedAt != station ||
                snapshot.Character.CorporationId != destinationItemOwnerId || item.Flag == ItemFlags.Deliveries ||
                item.Singleton && type?.CategoryId == 6 || (await items.InContainerAsync(connection, transaction, item.Id, cancellationToken)).Count != 0)
                return new NothingHappened();
            var conditions = await modules.ModuleConditionsAsync([item.Id], cancellationToken);
            if (conditions.TryGetValue(item.Id, out var condition) && (condition.Damage > 0 || condition.ArmorDamage > 0))
                return new NothingHappened();
            await DeliverProjectItemsAsync(connection, transaction, characterId, destinationItemOwnerId, station,
                item, splits ? movedQuantity!.Value : item.Quantity, cancellationToken);
        }

        // A module slot holds one assembled item. Split one unit out of a hangar stack and assemble that unit there.
        // For non-slot destinations, a partial move remains a stack as before.
        Item? movedStack = null;
        if (splits || fitStackAsSingleton)
        {
            movedStack = await items.MoveStackAsync(connection, transaction, item, movedQuantity!.Value, destinationItemOwnerId, destinationLocationId, destinationFlag, cancellationToken);
            if (fitStackAsSingleton)
            {
                await items.MakeSingletonAsync(connection, transaction, movedStack.Id, cancellationToken);
                movedStack = movedStack with { Quantity = 1, Singleton = true };
            }
        }
        else
        {
            if (item.OwnerId == destinationItemOwnerId)
                await items.MoveAsync(connection, transaction, item.Id, destinationLocationId, destinationFlag, cancellationToken);
            else
                await items.MoveToOwnerAsync(connection, transaction, item.Id, destinationItemOwnerId, destinationLocationId, destinationFlag, cancellationToken);
        }
        var movedItem = movedStack ?? item;
        if (wasInSlot || landsInSlot)
        {
            await modules.SetAsync(connection, transaction, movedItem.Id, newState, cancellationToken);
        }
        if (wasInSlot && !landsInSlot)
        {
            await modules.RemoveFromWeaponBanksAsync(connection, transaction, ship.Id, item.Id, cancellationToken);
        }
        if (reuseSnapshot && landsInSlot && movedItem.Id != item.Id)
        {
            world.Remove(item.Id);
            world.Add(ItemDogma.Of(movedItem, characterId, ship.Id, destinationFlag, newState));
        }

        var events = new List<DogmaEvent>(ShipChanges(ship.Id, shipBefore, shipAfter));
        if (replacementEvents is not null)
            events.AddRange(replacementEvents);
        if (wasInSlot)
        {
            var moduleAfter = landsInSlot ? (newState >= ItemState.Online ? 1d : 0d) : 0d;
            if (Changed(movedItem.Id, IsOnline, moduleBefore, moduleAfter) is { } switched)
            {
                events.Add(switched);
            }
            if (!landsInSlot)
            {
                // the reference says the online effect stops whether or not it was running
                events.Add(new EffectChanged(movedItem.Id, BuiltInEffects.Online, Started: false));
            }
        }
        const int cpuOutput = 48, powerOutput = 11;
        if (dockedAt is not null && snapshot.Character.ShipId == ship.Id && wasInSlot && !landsInSlot &&
            (ChangedResource(cpuOutput) || ChangedResource(powerOutput) ||
                ChangedResource(BuiltInEffects.CpuLoad) || ChangedResource(BuiltInEffects.PowerLoad)))
            await RebalanceOnlineModulesAsync(connection, transaction, world, ship.Id, shipAfter, events, cancellationToken);

        bool ChangedResource(int attribute) => shipBefore.GetValueOrDefault(attribute) != shipAfter.GetValueOrDefault(attribute);

        ItemChanged? assembled = unpack
            ? new ItemChanged(ship with { Singleton = true, Quantity = 1 }, ship.LocationId, ship.Flag, ship.Quantity)
            : null;
        if (!wasInSlot && !landsInSlot)
        {
            var stacks = new List<ItemChanged>();
            if (assembled is not null) stacks.Add(assembled);
            if (movedStack is { } created)
                stacks.AddRange([new(item with { Quantity = item.Quantity - created.Quantity }, item.LocationId, item.Flag, item.Quantity), new(created, 0, created.Flag, 0, item.OwnerId)]);
            else
                stacks.Add(new(item with { OwnerId = destinationItemOwnerId, LocationId = destinationLocationId, Flag = destinationFlag }, item.LocationId, item.Flag, item.Quantity, item.OwnerId));
            return new ShipChanged(movedItem.Id, ship.Id, [], events, stacks);
        }
        var moved = new ItemMoved(movedItem with { OwnerId = destinationItemOwnerId, LocationId = destinationLocationId, Flag = destinationFlag }, item.LocationId, item.Flag, item.OwnerId);
        var stacksChanged = new List<ItemChanged>();
        if (assembled is { } assembly)
        {
            stacksChanged.Add(assembly);
        }
        if (movedStack is { } slotSplit && slotSplit.Id != item.Id)
        {
            stacksChanged.Add(new(item with { Quantity = item.Quantity - slotSplit.Quantity }, item.LocationId, item.Flag, item.Quantity));
        }
        replacementMoves?.Add(moved);
        return new ShipChanged(movedItem.Id, ship.Id, replacementMoves is not null ? replacementMoves : [moved],
            events, stacksChanged.Count == 0 ? null : stacksChanged);
    }

    private bool CanReplaceSavedFittingSlot(int shipTypeId, int flag) => Slots.FamilyOfFlag(flag) switch
    {
        SlotFamily.High or SlotFamily.Medium or SlotFamily.Low => true,
        SlotFamily.Rig => statics.Type(shipTypeId) is { } hull && FittingRules.CanUnfitRigWithoutDestruction(hull),
        SlotFamily.Subsystem => statics.Type(shipTypeId)?.GroupId == StrategicCruisers.GroupId,
        _ => false,
    };

    /// <summary>Destroys a fitted rig after the client confirms its permanent removal.</summary>
    public async Task<ShipOutcome> DestroyRigAsync(
        long characterId, long shipId, long rigId, long? stationId, CancellationToken cancellationToken = default)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, characterId, cancellationToken);
        if (await items.LockAndGetAsync(connection, transaction, shipId, cancellationToken) is not { Singleton: true } ship
            || ship.OwnerId != characterId
            || await LoadShipAsync(characterId, shipId, cancellationToken) is not { } snapshot
            || statics.Type(ship.TypeId) is not { CategoryId: 6 } hull
            || FittingRules.CanUnfitRigWithoutDestruction(hull)
            || snapshot.Fitted.All(item => item.Id != rigId)
            || await items.LockAndGetAsync(connection, transaction, rigId, cancellationToken) is not { } rig
            || rig.OwnerId != characterId || rig.LocationId != shipId || Slots.FamilyOfFlag(rig.Flag) != SlotFamily.Rig
            || await statics.TypeListNamesAsync(CannotBeUnfittedTypeList, rig.TypeId, cancellationToken))
            return new NothingHappened();

        if (stationId is { } station)
        {
            if (ship.Flag != ItemFlags.Hangar || ship.LocationId != station || HangarLocationOf(snapshot.Character) != station)
                return new NothingHappened();
        }
        else if (ship.Flag != InSpaceFlag || snapshot.Character.ShipId != shipId
            || !await HasSpaceFittingServiceAsync(connection, transaction, ship, cancellationToken))
        {
            return new NothingHappened();
        }

        var outcome = await DestroyFittedRigAsync(connection, transaction, snapshot, rig, cancellationToken);
        if (outcome is ShipRefused { Reason: ShipRefusal.CargoWouldOverflow } cargoRefusal)
            return AsCargoSpaceError(cargoRefusal);
        if (outcome is ShipChanged)
            await transaction.CommitAsync(cancellationToken);
        return outcome;
    }

    private static ShipRefused AsCargoSpaceError(ShipRefused refusal) =>
        refusal with { Reason = ShipRefusal.NotEnoughCargoSpace, Available = refusal.CapacityAfter, Volume = refusal.Used };

    /// <summary>Removes a rig from an authorized fitting within the caller's transaction.</summary>
    public async Task<ShipOutcome> DestroyFittedRigAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, ShipSnapshot snapshot, Item rig, CancellationToken cancellationToken)
    {
        var shipId = snapshot.Ship.Id;
        if (rig.LocationId != shipId || rig.OwnerId != snapshot.Ship.OwnerId
            || Slots.FamilyOfFlag(rig.Flag) != SlotFamily.Rig || snapshot.Fitted.All(item => item.Id != rig.Id)
            || statics.Type(snapshot.Ship.TypeId) is not { } hull || FittingRules.CanUnfitRigWithoutDestruction(hull))
            return new NothingHappened();

        var rigId = rig.Id;
        var world = snapshot.World;
        var before = world.Attributes(shipId);
        world.Remove(rigId);
        if (CapacityAttributeOf(CargoFlag) is { } capacity
            && await RefuseCargoCapacityLossAsync(snapshot, before.GetValueOrDefault(capacity), world.Get(shipId, capacity),
                addedCargoVolume: 0, cancellationToken) is { } refusal)
            return refusal;

        await modules.SetAsync(connection, transaction, rigId, ItemState.Offline, cancellationToken);
        await items.DeleteAsync(connection, transaction, rigId, cancellationToken);
        return new ShipChanged(rigId, shipId,
            [new ItemMoved(rig with { LocationId = JunkLocation }, shipId, rig.Flag)],
            [.. ShipChanges(shipId, before, world.Attributes(shipId))]);
    }

    /// <summary>Repackages eligible items at the character's current docked location.</summary>
    public async Task<(IReadOnlyList<ShipChanged> Changes, IReadOnlyList<long> ConfirmationItemIds, bool HasDamagedItem)> RepackageItemsAsync(
        long characterId,
        IReadOnlyList<RepackageItemRequest> requests,
        bool destroyable,
        long nowMs,
        CancellationToken cancellationToken = default)
    {
        if (characterId <= 0 || requests.Count == 0) return ([], [], false);
        var active = await LoadAsync(characterId, cancellationToken);
        if (active is null || (active.Character.StructureId ?? active.Character.StationId) <= 0) return ([], [], false);
        var unique = requests.Where(request => request.ItemId > 0).DistinctBy(request => request.ItemId).ToArray();

        if (!destroyable)
        {
            var confirm = new List<long>();
            foreach (var request in unique)
                if (await NeedsRigConfirmationAsync(characterId, active, request, cancellationToken))
                    confirm.Add(request.ItemId);
            if (confirm.Count > 0) return ([], confirm, false);
        }

        var changes = new List<ShipChanged>();
        var confirmations = new List<long>();
        var hasDamagedItem = false;
        foreach (var request in unique)
        {
            var (change, confirmationRequired, damaged) = await RepackageItemAsync(characterId, request, destroyable, nowMs, cancellationToken);
            if (change is not null) changes.Add(change);
            if (confirmationRequired) confirmations.Add(request.ItemId);
            hasDamagedItem |= damaged;
        }
        return (changes, confirmations, hasDamagedItem);
    }

    private async Task<bool> NeedsRigConfirmationAsync(
        long characterId,
        ShipSnapshot active,
        RepackageItemRequest request,
        CancellationToken cancellationToken)
    {
        var dockedLocationId = active.Character.StructureId ?? active.Character.StationId;
        if (request.StationId != dockedLocationId || request.OwnerId != characterId
            || request.LocationId != dockedLocationId || request.Flag != ItemFlags.Hangar
            || await items.GetAsync(request.ItemId, cancellationToken) is not { } item
            || item.OwnerId != characterId || item.LocationId != dockedLocationId
            || item.Flag != ItemFlags.Hangar || !item.Singleton || item.Id == active.Ship.Id || statics.IsAcademyType(item.TypeId))
            return false;

        await statics.EnsureTypesAsync([item.TypeId], cancellationToken);
        var type = statics.Type(item.TypeId);
        if (type is null || type.CategoryId != 6 ||
            string.Equals(statics.GroupName(type.GroupId), "Strategic Cruiser", StringComparison.OrdinalIgnoreCase))
            return false;

        var ship = await LoadShipAsync(characterId, item.Id, cancellationToken);
        if (ship is null || ship.Condition.Damage > 0 || ship.Condition.ArmorDamage > 0 || ship.Condition.Incapacitated)
            return false;
        var contents = await items.InContainerAsync(item.Id, cancellationToken);
        return contents.All(content => content.OwnerId == characterId)
            && contents.Any(content => Slots.FamilyOfFlag(content.Flag) == SlotFamily.Rig);
    }

    private async Task<(ShipChanged? Change, bool ConfirmationRequired, bool Damaged)> RepackageItemAsync(
        long characterId,
        RepackageItemRequest request,
        bool destroyable,
        long nowMs,
        CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, characterId, cancellationToken);

        var active = await LoadAsync(characterId, cancellationToken);
        if (active is null || (active.Character.StructureId ?? active.Character.StationId) is not (> 0 and var dockedLocationId)
            || request.StationId != dockedLocationId)
            return (null, false, false);

        var item = await items.LockAndGetAsync(connection, transaction, request.ItemId, cancellationToken);
        if (item is null || item.OwnerId != request.OwnerId
            || item.LocationId != request.LocationId || item.Flag != request.Flag || !item.Singleton)
            return (null, false, false);

        var personalHangar = item.OwnerId == characterId
            && item.LocationId == request.StationId && item.Flag == ItemFlags.Hangar;
        var corporationHangar = item.OwnerId != characterId
            && ItemFlags.IsCorporationHangar(item.Flag);
        if (!personalHangar && !corporationHangar)
            return (null, false, false);

        await statics.EnsureTypesAsync([item.TypeId], cancellationToken);
        var type = statics.Type(item.TypeId);
        if (type is null || statics.IsAcademyType(item.TypeId)) return (null, false, false);
        var category = statics.CategoryName(type.CategoryId);
        var isShip = string.Equals(category, "Ship", StringComparison.OrdinalIgnoreCase);
        var isDrone = string.Equals(category, "Drone", StringComparison.OrdinalIgnoreCase);
        if (corporationHangar &&
            (isShip || string.Equals(category, "Blueprint", StringComparison.OrdinalIgnoreCase)))
            return (null, false, false);
        if (isShip && (item.OwnerId != characterId || item.Id == active.Ship.Id))
            return (null, false, false);

        const int auditLogSecureContainerGroup = 448;
        const int auditRepackageAction = 2;
        if (type.GroupId == auditLogSecureContainerGroup &&
            (await items.ReadSecureLogAsync(connection, transaction, item.Id,
                nowMs - (long)TimeSpan.FromDays(21).TotalMilliseconds, null, true, cancellationToken)).Count > 0)
        {
            await items.AppendSecureLogAsync(connection, transaction, item.Id,
                new(0, nowMs, dockedLocationId, item.LocationId, item.Flag, characterId, auditRepackageAction, 0, 0, false),
                cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return (null, false, false);
        }

        var contents = await items.LockContainerAsync(connection, transaction, item.Id, cancellationToken);
        if (contents.Any(content => content.OwnerId != item.OwnerId))
            return (null, false, false);

        ShipSnapshot? ship = null;
        var returnRigs = false;
        if (isShip)
        {
            ship = await LoadShipAsync(characterId, item.Id, cancellationToken);
            if (ship is null)
                return (null, false, false);
            if (ship.Condition.Damage > 0 || ship.Condition.ArmorDamage > 0)
                return (null, false, true);
            if (ship.Condition.Incapacitated)
                return (null, false, false);
            returnRigs = string.Equals(statics.GroupName(type.GroupId), "Strategic Cruiser", StringComparison.OrdinalIgnoreCase);
            if (!destroyable && !returnRigs && contents.Any(content => Slots.FamilyOfFlag(content.Flag) == SlotFamily.Rig))
                return (null, true, false);
        }
        else
        {
            if (contents.Count != 0 && (!personalHangar || type.GroupId is not (12 or 649)))
                return (null, false, false);
            var conditions = await modules.ModuleConditionsAsync([item.Id], cancellationToken);
            if (conditions.TryGetValue(item.Id, out var condition)
                && (condition.Damage > 0 || (isDrone && condition.ArmorDamage > 0)))
                return (null, false, true);
        }

        if (!isShip)
        {
            var unloaded = new List<ItemMoved>(contents.Count);
            foreach (var content in contents)
            {
                await items.MoveAsync(connection, transaction, content.Id,
                    dockedLocationId, ItemFlags.Hangar, cancellationToken);
                unloaded.Add(new ItemMoved(content with { LocationId = dockedLocationId, Flag = ItemFlags.Hangar },
                    content.LocationId, content.Flag));
            }

            var packaged = await items.RepackageAsync(connection, transaction, item.Id, ship: false, cancellationToken,
                resetContainerState: type.GroupId is 12 or 340 or auditLogSecureContainerGroup or 649);
            if (packaged is null) return (null, false, false);
            await transaction.CommitAsync(cancellationToken);
            return (new ShipChanged(item.Id, active.Ship.Id, unloaded, [],
                [new ItemChanged(packaged, item.LocationId, item.Flag, item.Quantity)]), false, false);
        }

        var world = ship!.World;
        var shipBefore = world.Attributes(item.Id);
        var movedItems = new List<ItemMoved>();
        var stoppedEffects = new List<DogmaEvent>();
        foreach (var content in contents)
        {
            var family = Slots.FamilyOfFlag(content.Flag);
            var slotted = Slots.IsSlotFlag(content.Flag);
            if (world.Item(content.Id) is not null)
                world.Remove(content.Id);
            if (slotted || content.Flag == ItemFlags.HiddenModifiers)
                await modules.SetAsync(connection, transaction, content.Id, ItemState.Offline, cancellationToken);
            if (slotted)
                stoppedEffects.Add(new EffectChanged(content.Id, BuiltInEffects.Online, Started: false));

            var destroy = content.Flag == ItemFlags.HiddenModifiers
                || (!returnRigs && family == SlotFamily.Rig);
            if (destroy)
            {
                await items.DeleteAsync(connection, transaction, content.Id, cancellationToken);
                movedItems.Add(new ItemMoved(
                    content with { LocationId = JunkLocation },
                    content.LocationId,
                    content.Flag));
            }
            else
            {
                await items.MoveAsync(connection, transaction, content.Id,
                    dockedLocationId, ItemFlags.Hangar, cancellationToken);
                movedItems.Add(new ItemMoved(
                    content with { OwnerId = characterId, LocationId = dockedLocationId, Flag = ItemFlags.Hangar },
                    content.LocationId,
                    content.Flag));
            }
        }

        var events = new List<DogmaEvent>(ShipChanges(item.Id, shipBefore, world.Attributes(item.Id)));
        events.AddRange(stoppedEffects);
        var packagedShip = await items.RepackageAsync(connection, transaction, item.Id, ship: true, cancellationToken);
        if (packagedShip is null) return (null, false, false);
        await transaction.CommitAsync(cancellationToken);
        return (new ShipChanged(
            item.Id,
            item.Id,
            movedItems,
            events,
            [new ItemChanged(packagedShip, item.LocationId, item.Flag, item.Quantity)]), false, false);
    }

    /// <summary>Checks a batch that takes fitted modules out of the active ship before its per-item moves begin.</summary>
    public async Task<ShipRefused?> CheckBatchUnfitCargoCapacityAsync(
        long characterId,
        long shipId,
        IReadOnlyCollection<long> itemIds,
        bool toCargo,
        CancellationToken cancellationToken = default)
    {
        if (itemIds.Count == 0)
            return null;

        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, characterId, cancellationToken);
        if (await LoadShipAsync(characterId, shipId, cancellationToken) is not { } snapshot
            || CapacityAttributeOf(CargoFlag) is not { } capacityAttribute)
            return null;

        var leaving = snapshot.Fitted
            .Where(item => itemIds.Contains(item.Id)
                && Slots.IsSlotFlag(item.Flag)
                && statics.Type(item.TypeId)?.CategoryId != ChargeCategory)
            .ToArray();
        if (leaving.Length == 0)
            return null;

        var world = snapshot.World;
        var capacityBefore = world.Get(shipId, capacityAttribute);
        foreach (var item in leaving)
            world.Remove(item.Id);
        var addedCargoVolume = toCargo ? await VolumeOfAsync(leaving, cancellationToken) : 0d;
        return await RefuseCargoCapacityLossAsync(
            snapshot,
            capacityBefore,
            world.Get(shipId, capacityAttribute),
            addedCargoVolume,
            cancellationToken);
    }

    /// <summary>The attribute that caps how many modules of one group may be online at once (the SDE's <c>maxGroupOnline</c>).</summary>
    private const int MaxGroupOnlineAttribute = 978;

    /// <summary>
    /// A module that would be the one too many of its group online: the group's limit is the lowest <c>maxGroupOnline</c> of the modules fitted in it (a module without
    /// one does not limit), and the modules of the group that are online already count against it. The reference refuses the online with
    /// <c>CannotOnlineReachedMaxGroupOnline</c> after its processor and power checks (<c>locationDogmaItem.py</c> CheckCanOnlineItem).
    /// </summary>
    internal static ShipRefused? MaxGroupOnlineRefusal(IReadOnlyList<Eve.Inventory.Item> fitted, int shipTypeId, DogmaStatic statics, DogmaWorld world, Eve.Inventory.Item module)
    {
        var group = statics.Type(module.TypeId)?.GroupId ?? 0;
        if (group <= 0)
        {
            return null;
        }
        var members = fitted.Where(m => (statics.Type(m.TypeId)?.GroupId ?? 0) == group).ToArray();
        var limits = members.Select(m => world.Get(m.Id, MaxGroupOnlineAttribute)).Where(limit => limit > 0).ToArray();
        if (limits.Length == 0)
        {
            return null;
        }
        var limit = (int)Math.Floor(limits.Min());
        var online = members.Count(m => m.Id != module.Id && world.Item(m.Id) is { State: >= ItemState.Online });
        return online >= limit
            ? new ShipRefused(ShipRefusal.MaxGroupOnline, null, module.TypeId, shipTypeId, GroupId: group, MaxGroupOnline: limit)
            : null;
    }

    /// <summary>Switches a module fitted to the character's ship on or off.</summary>
    public async Task<ShipOutcome> SetOnlineAsync(
        long characterId,
        long shipId,
        long moduleId,
        bool online,
        CancellationToken cancellationToken = default,
        ShipCondition? inSpaceCondition = null,
        long? inSpaceConditionRevision = null)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, characterId, cancellationToken);

        if (await LoadShipAsync(characterId, shipId, cancellationToken) is not { } snapshot)
        {
            return new ShipRefused(ShipRefusal.NotFitted);
        }
        var outcome = await SetOnlineWithSnapshotAsync(connection, transaction, snapshot, moduleId, online,
            cancellationToken, inSpaceCondition, inSpaceConditionRevision);
        if (outcome is ShipChanged)
            await transaction.CommitAsync(cancellationToken);
        return outcome;
    }

    /// <summary>Applies a fitting toggle in the caller's transaction after it has authorized and locked the fitting location.</summary>
    public async Task<ShipOutcome> SetOnlineWithSnapshotAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, ShipSnapshot snapshot, long moduleId,
        bool online, CancellationToken cancellationToken, ShipCondition? inSpaceCondition = null,
        long? inSpaceConditionRevision = null)
    {
        var characterId = snapshot.Character.Id;
        var shipId = snapshot.Ship.Id;
        var world = snapshot.World;
        if (snapshot.Fitted.FirstOrDefault(i => i.Id == moduleId) is not { } module || world.Item(moduleId) is not { } fitted)
        {
            return new ShipRefused(ShipRefusal.NotFitted);
        }
        var events = new List<DogmaEvent>();
        var wasOnline = fitted.State >= ItemState.Online;
        var moduleHp = world.Get(moduleId, StructureHitPointsAttribute);
        if (online && !wasOnline && moduleHp > 0 && snapshot.ConditionOf(moduleId).DamageHp(moduleHp) >= moduleHp)
        {
            return new ShipRefused(ShipRefusal.ModuleTooDamagedToBeOnlined);
        }
        double? capacitorCapacityBefore = null;
        var cargoCapacityAttribute = CapacityAttributeOf(CargoFlag);
        var cargoCapacityBefore = cargoCapacityAttribute is { } capacityAttribute ? world.Get(shipId, capacityAttribute) : 0d;
        if (online && !wasOnline)
        {
            if (Slots.FamilyOfFlag(module.Flag) == SlotFamily.Rig)
            {
                return new ShipRefused(ShipRefusal.NotFitted, ModuleTypeId: module.TypeId, ShipTypeId: snapshot.Ship.TypeId); // rigs have nothing to switch
            }
            if (statics.Type(module.TypeId) is { } type && FittingRules.MissingSkill(world, characterId, type) is { } missing)
            {
                await NameTheSkillAsync(missing, cancellationToken);
                return new ShipRefused(ShipRefusal.SkillRequired, missing, module.TypeId, snapshot.Ship.TypeId);
            }
            if (inSpaceCondition is { } condition
                && (LockFittingDepotAsync is not { } lockDepot
                    || await lockDepot(connection, transaction, snapshot.Ship, null, cancellationToken) is null))
            {
                var capacity = world.Get(shipId, CapacitorCapacityAttribute);
                capacitorCapacityBefore = capacity;
                var charge = capacity * condition.Charge;
                var capacitorPercent = capacity > 0 && double.IsFinite(capacity) && double.IsFinite(charge)
                    ? charge / capacity * 100
                    : 0;
                if (!double.IsFinite(capacitorPercent) || capacitorPercent < OnlineCapacitorChargePercent)
                {
                    return new ShipRefused(ShipRefusal.NotEnoughCapacitor, ModuleTypeId: module.TypeId, ShipTypeId: snapshot.Ship.TypeId)
                    {
                        CapacitorPercent = double.IsFinite(capacitorPercent) ? capacitorPercent : 0,
                        RequiredCapacitorPercent = OnlineCapacitorChargePercent,
                    };
                }
                if (capacity <= 0 || inSpaceConditionRevision is null)
                {
                    return new ShipRefused(ShipRefusal.ConditionChanged, ModuleTypeId: module.TypeId, ShipTypeId: snapshot.Ship.TypeId);
                }
            }
            if (FittingRules.OnlineShortageFailure(world, shipId, moduleId) is { } shortage)
            {
                return new ShipRefused(
                    shortage.Error == FitError.NotEnoughCpu ? ShipRefusal.NotEnoughCpu : ShipRefusal.NotEnoughPower,
                    shortage, module.TypeId, snapshot.Ship.TypeId);
            }
            if (MaxGroupOnlineRefusal(snapshot.Fitted, snapshot.Ship.TypeId, statics, world, module) is { } limited)
            {
                return limited;
            }
        }

        if (online == wasOnline)
        {
            // asking for what already is: the client is told the effect runs, nothing else changes
            if (online)
            {
                events.Add(new EffectChanged(moduleId, BuiltInEffects.Online, Started: true));
            }
            return new ShipChanged(moduleId, shipId, [], events);
        }

        var shipBefore = world.Attributes(shipId);
        var moduleBefore = world.Get(moduleId, IsOnline);
        world.SetState(moduleId, online ? ItemState.Online : ItemState.Offline);
        if (!online && cargoCapacityAttribute is { } capacityAttributeAfter
            && await RefuseCargoCapacityLossAsync(
                snapshot,
                cargoCapacityBefore,
                world.Get(shipId, capacityAttributeAfter),
                addedCargoVolume: 0,
                cancellationToken) is { } cargoRefusal)
        {
            return cargoRefusal;
        }
        var shipAfter = world.Attributes(shipId);
        AttributeChanged? capacitorChange = null;
        if (online && !wasOnline && inSpaceCondition is { } currentCondition && capacitorCapacityBefore is { } capacityBefore)
        {
            var capacityAfter = world.Get(shipId, CapacitorCapacityAttribute);
            var chargeAfter = capacityBefore * OnlineCapacitorRemainder;
            var afterCondition = currentCondition with
            {
                Charge = capacityAfter > 0 ? chargeAfter / capacityAfter : 0,
                Incapacitated = snapshot.Condition.Incapacitated,
            };
            if (!await modules.TrySetShipConditionAsync(
                connection, transaction, shipId, inSpaceConditionRevision!.Value, afterCondition, cancellationToken))
            {
                return new ShipRefused(ShipRefusal.ConditionChanged, ModuleTypeId: module.TypeId, ShipTypeId: snapshot.Ship.TypeId);
            }
            var beforeCharge = Math.Round(capacityBefore * currentCondition.Charge, 6, MidpointRounding.AwayFromZero);
            var afterCharge = Math.Round(chargeAfter, 6, MidpointRounding.AwayFromZero);
            capacitorChange = Changed(shipId, CapacitorChargeAttribute, beforeCharge, afterCharge);
        }
        await modules.SetAsync(connection, transaction, moduleId, online ? ItemState.Online : ItemState.Offline, cancellationToken);

        if (Changed(moduleId, IsOnline, moduleBefore, world.Get(moduleId, IsOnline)) is { } switched)
        {
            events.Add(switched);
        }
        events.AddRange(ShipChanges(shipId, shipBefore, shipAfter));
        if (capacitorChange is not null)
        {
            events.Add(capacitorChange);
        }
        events.Add(new EffectChanged(moduleId, BuiltInEffects.Online, Started: online));

        if (!online)
            await RebalanceOnlineModulesAsync(connection, transaction, world, shipId, shipAfter, events, cancellationToken);
        return new ShipChanged(moduleId, shipId, [], events);
    }

    private async Task RebalanceOnlineModulesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        DogmaWorld world, long shipId, IReadOnlyDictionary<int, double> attributes, List<DogmaEvent> events,
        CancellationToken cancellationToken)
    {
        while (FittingRules.ModuleToOffline(world, shipId) is { } excess)
        {
            world.SetState(excess.Id, ItemState.Offline);
            await modules.SetAsync(connection, transaction, excess.Id, ItemState.Offline, cancellationToken);
            events.Add(new AttributeChanged(excess.Id, IsOnline, 1, 0));
            var rebalanced = world.Attributes(shipId);
            events.AddRange(ShipChanges(shipId, attributes, rebalanced));
            events.Add(new EffectChanged(excess.Id, BuiltInEffects.Online, Started: false));
            attributes = rebalanced;
        }
    }
}
