using System.Text.Json;
using Eve.Dogma;
using Eve.Inventory;
using Eve.Inventory.Mutation;
using Npgsql;

namespace Eve.Ships;

/// <summary>Why a squadron did not move between the fighter bay and a launch tube.</summary>
public enum FighterMoveRefusal
{
    NoShip,
    NotInBay,
    NotInSpace,
    NotASquadron,
    NoSuchTube,
    TubeOccupied,
    TubeEmpty,
    NoSlotForClass,
    ClassSlotsFull,
    TubesFull,
    BayFull,
}

/// <summary>
/// The answer to a squadron moved between the fighter bay and a tube: <paramref name="Change"/> is the item as the client is told it changed when it moved;
/// <paramref name="Refusal"/> says why it did not, with the room the bay had and the volume asked for when it was the bay that was full.
/// </summary>
public sealed record FighterMove(FighterMoveRefusal? Refusal, ItemChanged? Change = null, double Available = 0, double Volume = 0)
{
    public ItemChanged? Remainder { get; init; }
    public bool Accepted => Refusal is null;
}

/// <summary>The launch origin, control state and ability slots stored on a squadron item.</summary>
public sealed record FighterFlightState(long Ship, int Tube, Dictionary<string, FighterSlotState> Slots, bool Abandoned = false,
    long RefuelStartedMs = 0, long RefuelUntilMs = 0)
{
    public static FighterFlightState? Read(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        try
        {
            return JsonSerializer.Deserialize<FighterFlightState>(text);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public bool IsAssignedTo(long hostId, int? tubeFlag = null) =>
        !Abandoned && Ship == hostId && (!tubeFlag.HasValue || Tube == tubeFlag.Value);

    public string Write() => JsonSerializer.Serialize(this);
}

public sealed record FighterSlotState(int? Charges, long CooldownUntilMs, long NextChargeMs = 0, long ReactivateNotBeforeMs = 0);

public sealed record FighterHost(long HostId, long OwnerId, int SolarSystemId,
    Func<int, double> Attribute, double BayCapacity, bool IsStructure = false, ShipSnapshot? Snapshot = null, bool CanLaunch = true);

public delegate ValueTask<FighterHost?> FighterHostResolver(NpgsqlConnection connection, NpgsqlTransaction transaction,
    CancellationToken cancellationToken);

/// <summary>
/// The fighter bay and launch tubes of a ship (EVE.js <c>fighterMgrService</c>, loading and unloading). A squadron is an item in the bay (flag 158) or in a
/// tube (flags 159-163) of the ship; the tubes do not count against the bay's volume, so a squadron that leaves a tube must find room in the bay.
/// Launching, recalling and abandoning move a squadron out of the ship into space and belong to the simulation (<c>ISpaceFighters</c>).
/// </summary>
public sealed partial class CharacterShips
{
    /// <summary>The fighter category of the static data: a squadron is an item of it.</summary>
    public const int FighterCategory = 87;

    public Task<FighterHost?> ReadFighterHostAsync(FighterHostResolver resolveHost, CancellationToken cancellationToken) =>
        WithFighterHostAsync<FighterHost?>(resolveHost, ValueTask.FromResult, cancellationToken);

    public async Task<T> WithFighterHostAsync<T>(FighterHostResolver resolveHost, Func<FighterHost?, ValueTask<T>> work,
        CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        return await work(await resolveHost(connection, transaction, cancellationToken));
    }

    private async ValueTask<FighterHost?> ResolveFighterHostAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long characterId, long shipId, FighterHostResolver? resolveHost, CancellationToken cancellationToken)
    {
        if (resolveHost is not null)
        {
            var host = await resolveHost(connection, transaction, cancellationToken);
            return host?.HostId == shipId ? host : null;
        }
        if (await LoadAsync(characterId, cancellationToken) is not { } snapshot || snapshot.Ship.Id != shipId)
            return null;
        double Attribute(int id) => snapshot.World.Get(shipId, id);
        var capacity = CapacityAttributeOf(FighterBayFlag) is { } attribute ? Attribute(attribute) : 0;
        return new(shipId, characterId, snapshot.Character.SolarSystemId, Attribute, capacity, Snapshot: snapshot);
    }

    private async Task<double> FighterBayFreeAsync(FighterHost host, CancellationToken cancellationToken)
    {
        var contents = (await items.InContainerAsync(host.HostId, cancellationToken)).Where(i => i.Flag == FighterBayFlag);
        return Math.Max(0, host.BayCapacity - await VolumeOfAsync(contents, cancellationToken));
    }

    /// <summary>A squadron in the fighter bay goes into a launch tube (the tube must be empty and fit the squadron's class).</summary>
    public async Task<FighterMove> LoadFighterToTubeAsync(long characterId, long shipId, long fighterId, int tubeFlag, CancellationToken cancellationToken = default, FighterHostResolver? resolveHost = null)
    {
        if (!FighterTubes.IsTube(tubeFlag))
        {
            return new(FighterMoveRefusal.NoSuchTube);
        }
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, characterId, cancellationToken);

        if (await ResolveFighterHostAsync(connection, transaction, characterId, shipId, resolveHost, cancellationToken) is not { } host)
        {
            return new(FighterMoveRefusal.NoShip);
        }
        if (await items.LockAndGetAsync(connection, transaction, fighterId, cancellationToken) is not { } fighter
            || fighter.OwnerId != host.OwnerId || !IsFighterLoadSource(host, fighter))
        {
            return new(FighterMoveRefusal.NotInBay);
        }
        if (await SquadronTypeAsync(fighter.TypeId, cancellationToken) is not { } squadron)
        {
            return new(FighterMoveRefusal.NotASquadron);
        }

        var occupied = await FighterTubeOccupancyAsync(host, cancellationToken);
        if (occupied.Any(i => i.Tube == tubeFlag))
        {
            return new(FighterMoveRefusal.TubeOccupied);
        }
        var classes = await BroadClassesAsync(occupied.Select(i => i.Type).ToArray(), cancellationToken);
        double HostAttribute(string name) => FighterHostAttribute(host, name);
        double SquadronAttribute(string name) => TypeAttribute(squadron, name);
        if (FighterTubes.RefusalOf(HostAttribute, SquadronAttribute, tubeFlag, classes) is { } tubeRefusal)
        {
            return new(FighterMoveRefusalOf(tubeRefusal));
        }

        var capacity = FighterTubes.MaxSquadronSize(SquadronAttribute);
        if (!fighter.Singleton && capacity > 0 && fighter.Quantity > capacity)
        {
            var moved = await items.MoveStackAsync(connection, transaction, fighter, capacity, host.OwnerId, shipId, tubeFlag, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new(null, new ItemChanged(moved, 0, 0, 0))
            {
                Remainder = new ItemChanged(fighter with { Quantity = fighter.Quantity - capacity }, fighter.LocationId, fighter.Flag, fighter.Quantity),
            };
        }
        await items.MoveAsync(connection, transaction, fighterId, shipId, tubeFlag, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(null, new ItemChanged(fighter with { LocationId = shipId, Flag = tubeFlag }, fighter.LocationId, fighter.Flag, fighter.Quantity));
    }

    private static bool IsFighterLoadSource(FighterHost host, Item fighter)
    {
        if (fighter.LocationId == host.HostId && fighter.Flag == FighterBayFlag) return true;
        if (host.IsStructure) return false;
        var snapshot = host.Snapshot!;
        var dockedAt = snapshot.Character.StructureId ?? snapshot.Character.StationId;
        return dockedAt > 0 && snapshot.Ship.LocationId == dockedAt && fighter.LocationId == dockedAt && fighter.Flag == ItemFlags.Hangar;
    }

    /// <summary>The squadron in a tube goes back into the fighter bay, when the bay has the volume for it.</summary>
    public async Task<FighterMove> UnloadTubeToBayAsync(long characterId, long shipId, int tubeFlag, CancellationToken cancellationToken = default, FighterHostResolver? resolveHost = null)
    {
        if (!FighterTubes.IsTube(tubeFlag))
        {
            return new(FighterMoveRefusal.NoSuchTube);
        }
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, characterId, cancellationToken);

        if (await ResolveFighterHostAsync(connection, transaction, characterId, shipId, resolveHost, cancellationToken) is not { } host)
        {
            return new(FighterMoveRefusal.NoShip);
        }
        var inTube = (await items.InContainerAsync(shipId, cancellationToken)).FirstOrDefault(i => i.Flag == tubeFlag && i.OwnerId == host.OwnerId);
        if (inTube is null || await items.LockAndGetAsync(connection, transaction, inTube.Id, cancellationToken) is not { } fighter
            || fighter.OwnerId != host.OwnerId || fighter.LocationId != shipId || fighter.Flag != tubeFlag)
        {
            return new(FighterMoveRefusal.TubeEmpty);
        }
        if (await SquadronTypeAsync(fighter.TypeId, cancellationToken) is not { } squadron)
        {
            return new(FighterMoveRefusal.NotASquadron);
        }

        var free = await FighterBayFreeAsync(host, cancellationToken);
        var required = ItemVolumes.Of(fighter, squadron.GroupId, ItemVolumeOf(squadron), squadron.PackagedVolume);
        if (required > free + RoomTolerance)
        {
            return new(FighterMoveRefusal.BayFull, null, Math.Round(free, 6), Math.Round(required, 6));
        }

        await items.MoveAsync(connection, transaction, fighter.Id, shipId, FighterBayFlag, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(null, new ItemChanged(fighter with { Flag = FighterBayFlag }, shipId, tubeFlag, fighter.Quantity));
    }

    /// <summary>
    /// The squadron in a launch tube goes out of the ship into its solar system, flagged as in space: the simulation then has it (a launch that the
    /// simulation refuses is taken back with <see cref="TakeFighterIntoTubeAsync"/>).
    /// </summary>
    public async Task<FighterMove> LaunchFighterFromTubeAsync(long characterId, long shipId, int tubeFlag, int solarSystemId, CancellationToken cancellationToken = default, FighterHostResolver? resolveHost = null)
    {
        if (!FighterTubes.IsTube(tubeFlag))
        {
            return new(FighterMoveRefusal.NoSuchTube);
        }
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, characterId, cancellationToken);

        if (await ResolveFighterHostAsync(connection, transaction, characterId, shipId, resolveHost, cancellationToken) is not { } host
            || !host.CanLaunch || host.IsStructure && host.SolarSystemId != solarSystemId)
        {
            return new(FighterMoveRefusal.NoShip);
        }
        var inTube = (await items.InContainerAsync(shipId, cancellationToken)).FirstOrDefault(i => i.Flag == tubeFlag && i.OwnerId == host.OwnerId);
        if (inTube is null || await items.LockAndGetAsync(connection, transaction, inTube.Id, cancellationToken) is not { } fighter
            || fighter.OwnerId != host.OwnerId || fighter.LocationId != shipId || fighter.Flag != tubeFlag)
        {
            return new(FighterMoveRefusal.TubeEmpty);
        }
        if (await SquadronTypeAsync(fighter.TypeId, cancellationToken) is not { } type)
        {
            return new(FighterMoveRefusal.NotASquadron);
        }
        if (host.IsStructure && FighterTubes.RefusalOf(
            name => FighterHostAttribute(host, name),
            name => TypeAttribute(type, name), tubeFlag, []) is { } refusal)
        {
            return new(FighterMoveRefusalOf(refusal));
        }

        var state = new FighterFlightState(shipId, tubeFlag, FighterFlightState.Read(fighter.CustomInfo)?.Slots ?? []).Write();
        await items.SetCustomInfoAsync(connection, transaction, fighter.Id, state, cancellationToken);
        await items.MoveAsync(connection, transaction, fighter.Id, solarSystemId, InSpaceFlag, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(null, new ItemChanged(fighter with { LocationId = solarSystemId, Flag = InSpaceFlag, CustomInfo = state }, shipId, tubeFlag, fighter.Quantity));
    }

    /// <summary>A squadron that is out in the solar system goes back into a launch tube of its ship: a recall that has landed, or a launch the simulation refused.</summary>
    public async Task<FighterMove> TakeFighterIntoTubeAsync(long characterId, long shipId, long fighterId, int tubeFlag, int solarSystemId, CancellationToken cancellationToken = default,
        int? remainingMembers = null, long refuelStartedMs = 0, long refuelUntilMs = 0, FighterHostResolver? resolveHost = null)
    {
        if (!FighterTubes.IsTube(tubeFlag))
        {
            return new(FighterMoveRefusal.NoSuchTube);
        }
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, characterId, cancellationToken);

        if (await ResolveFighterHostAsync(connection, transaction, characterId, shipId, resolveHost, cancellationToken) is not { } host
            || host.IsStructure && host.SolarSystemId != solarSystemId)
        {
            return new(FighterMoveRefusal.NoShip);
        }
        if (await items.LockAndGetAsync(connection, transaction, fighterId, cancellationToken) is not { } fighter
            || fighter.OwnerId != host.OwnerId || fighter.LocationId != solarSystemId || fighter.Flag != InSpaceFlag
            || FighterFlightState.Read(fighter.CustomInfo)?.IsAssignedTo(shipId, tubeFlag) != true)
        {
            return new(FighterMoveRefusal.NotInSpace);
        }
        if (await SquadronTypeAsync(fighter.TypeId, cancellationToken) is null)
        {
            return new(FighterMoveRefusal.NotASquadron);
        }
        var tubes = (await items.InContainerAsync(shipId, cancellationToken)).Where(i => FighterTubes.IsTube(i.Flag)).ToList();
        if (tubes.Any(i => i.Flag == tubeFlag))
        {
            return new(FighterMoveRefusal.TubeOccupied);
        }

        var quantity = !fighter.Singleton && remainingMembers is > 0 ? Math.Min(fighter.Quantity, remainingMembers.Value) : fighter.Quantity;
        if (quantity != fighter.Quantity)
            await items.SetQuantityAsync(connection, transaction, fighter.Id, quantity, cancellationToken);
        if (refuelUntilMs > refuelStartedMs)
        {
            var flight = FighterFlightState.Read(fighter.CustomInfo) ?? new FighterFlightState(shipId, tubeFlag, []);
            var state = flight with { RefuelStartedMs = refuelStartedMs, RefuelUntilMs = refuelUntilMs };
            fighter = fighter with { CustomInfo = state.Write() };
            await items.SetCustomInfoAsync(connection, transaction, fighter.Id, fighter.CustomInfo, cancellationToken);
        }
        await items.MoveAsync(connection, transaction, fighter.Id, shipId, tubeFlag, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(null, new ItemChanged(fighter with { LocationId = shipId, Flag = tubeFlag, Quantity = quantity }, solarSystemId, InSpaceFlag, fighter.Quantity));
    }

    /// <summary>
    /// Moves an abandoned squadron to the requested hold or tube after the simulation accepts the scoop.
    /// </summary>
    public async Task<FighterMove> ScoopFighterAsync(long characterId, long shipId, long fighterId, long sourceOwnerId,
        int solarSystemId, int flag, Func<Task<bool>> confirmScoop, CancellationToken cancellationToken = default, FighterHostResolver? resolveHost = null,
        Func<int?>? remainingMembers = null)
    {
        if (flag is not (CargoFlag or FleetHangarFlag or FighterBayFlag) && !FighterTubes.IsTube(flag))
        {
            return new(FighterMoveRefusal.NoSuchTube);
        }
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, characterId, cancellationToken);

        if (await ResolveFighterHostAsync(connection, transaction, characterId, shipId, resolveHost, cancellationToken) is not { } host
            || host.IsStructure && host.SolarSystemId != solarSystemId)
        {
            return new(FighterMoveRefusal.NoShip);
        }
        if (await items.LockAndGetAsync(connection, transaction, fighterId, cancellationToken) is not { } fighter
            || fighter.OwnerId != sourceOwnerId || fighter.LocationId != solarSystemId || fighter.Flag != InSpaceFlag
            || host.IsStructure && (sourceOwnerId != host.OwnerId
                || FighterFlightState.Read(fighter.CustomInfo) is not { Abandoned: true } flight || flight.Ship != host.HostId))
        {
            return new(FighterMoveRefusal.NotInSpace);
        }
        if (await SquadronTypeAsync(fighter.TypeId, cancellationToken) is not { } squadron)
        {
            return new(FighterMoveRefusal.NotASquadron);
        }
        var originalQuantity = fighter.Quantity;
        if (!fighter.Singleton && remainingMembers?.Invoke() is int initialSize && initialSize > 0)
            fighter = fighter with { Quantity = Math.Min(fighter.Quantity, initialSize) };
        if (FighterTubes.IsTube(flag))
        {
            var occupied = await FighterTubeOccupancyAsync(host, cancellationToken);
            if (occupied.Any(i => i.Tube == flag))
            {
                return new(FighterMoveRefusal.TubeOccupied);
            }
            var classes = await BroadClassesAsync(occupied.Select(i => i.Type).ToArray(), cancellationToken);
            double HostAttribute(string name) => FighterHostAttribute(host, name);
            double SquadronAttribute(string name) => TypeAttribute(squadron, name);
            if (FighterTubes.RefusalOf(HostAttribute, SquadronAttribute, flag, classes) is { } tubeRefusal)
            {
                return new(FighterMoveRefusalOf(tubeRefusal));
            }
        }
        else
        {
            var free = flag == FighterBayFlag ? await FighterBayFreeAsync(host, cancellationToken)
                : (await RoomAsync(characterId, shipId, flag, cancellationToken))?.Free ?? 0;
            var required = ItemVolumes.Of(fighter, squadron.GroupId, ItemVolumeOf(squadron), squadron.PackagedVolume);
            if (required > free + RoomTolerance)
            {
                return new(FighterMoveRefusal.BayFull, null, Math.Round(free, 6), Math.Round(required, 6));
            }
        }

        await items.MoveToOwnerAsync(connection, transaction, fighterId, host.OwnerId, shipId, flag, cancellationToken);
        // Keep ownership and capacity reserved until the scene replies. A refusal rolls the inventory move back.
        if (!await confirmScoop())
            return new(FighterMoveRefusal.NotInSpace);
        if (!fighter.Singleton && remainingMembers?.Invoke() is int finalSize && finalSize > 0)
            fighter = fighter with { Quantity = Math.Min(fighter.Quantity, finalSize) };
        if (fighter.Quantity != originalQuantity)
            await items.SetQuantityAsync(connection, transaction, fighterId, fighter.Quantity, CancellationToken.None);
        await transaction.CommitAsync(CancellationToken.None);
        return new(null, new ItemChanged(fighter with { OwnerId = host.OwnerId, LocationId = shipId, Flag = flag },
            solarSystemId, InSpaceFlag, originalQuantity, sourceOwnerId));
    }

    /// <summary>A squadron out in space that was destroyed: its item is deleted. Null when it is not the character's squadron out in space.</summary>
    public async Task<Item?> RemoveFighterAsync(long ownerId, long fighterId, CancellationToken cancellationToken = default)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, ownerId, cancellationToken);
        if (await items.LockAndGetAsync(connection, transaction, fighterId, cancellationToken) is not { } fighter
            || fighter.OwnerId != ownerId || fighter.Flag != InSpaceFlag)
        {
            return null;
        }
        await using var secureWrite = PgItemStore.AuthorizeServerSecureContainerItems(connection, transaction);
        await items.DeleteAsync(connection, transaction, fighter.Id, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return fighter;
    }

    /// <summary>
    /// A squadron out in space lost members: the item is the members it has left (a stack's quantity), so the database keeps the size the pilot was told.
    /// Returns false when the squadron is not the character's squadron out in space or is a single one (which has no members to lose).
    /// </summary>
    public async Task<bool> SetSquadronSizeAsync(long ownerId, long fighterId, int size, CancellationToken cancellationToken = default)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, ownerId, cancellationToken);
        if (await items.LockAndGetAsync(connection, transaction, fighterId, cancellationToken) is not { } fighter
            || fighter.OwnerId != ownerId || fighter.Flag != InSpaceFlag || fighter.Singleton || size < 1)
        {
            return false;
        }
        if (size < fighter.Quantity)
            await items.SetQuantityAsync(connection, transaction, fighterId, size, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <summary>
    /// The state a squadron keeps between its launches (the ship and tube it came from, and its ability charges and cooldowns), as the text of its item's
    /// custom info. Returns false when the squadron is not the character's.
    /// </summary>
    public async Task<bool> SetSquadronStateAsync(long ownerId, long fighterId, string? state, CancellationToken cancellationToken = default)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, ownerId, cancellationToken);
        if (await items.LockAndGetAsync(connection, transaction, fighterId, cancellationToken) is not { } fighter || fighter.OwnerId != ownerId)
        {
            return false;
        }
        await items.SetCustomInfoAsync(connection, transaction, fighterId, state, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public Task SetSquadronAbandonedAsync(long ownerId, long fighterId, long shipId) =>
        UpdateFighterFlightAsync(ownerId, fighterId, (item, state) => item.Flag == InSpaceFlag && state.Ship == shipId
            ? state with { Abandoned = true } : state);

    public Task SetSquadronSlotsAsync(long ownerId, long fighterId, Dictionary<string, FighterSlotState> slots) =>
        UpdateFighterFlightAsync(ownerId, fighterId, (_, state) => state with { Slots = slots });

    public Task<bool> SetSquadronSlotAsync(long ownerId, long fighterId, int slot, FighterSlotState value) =>
        UpdateFighterFlightAsync(ownerId, fighterId, (_, state) =>
        {
            var slots = new Dictionary<string, FighterSlotState>(state.Slots) { [slot.ToString()] = value };
            return state with { Slots = slots };
        });

    internal Task ClearFighterRefuelAsync(long ownerId, long fighterId, long started, long deadline) =>
        UpdateFighterFlightAsync(ownerId, fighterId, (_, state) =>
            state.RefuelStartedMs == started && state.RefuelUntilMs == deadline
                ? state with { RefuelStartedMs = 0, RefuelUntilMs = 0 }
                : state);

    private async Task<bool> UpdateFighterFlightAsync(long ownerId, long fighterId, Func<Item, FighterFlightState, FighterFlightState> update)
    {
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await LockAsync(connection, transaction, ownerId, CancellationToken.None);
        if (await items.LockAndGetAsync(connection, transaction, fighterId) is not { } fighter || fighter.OwnerId != ownerId
            || FighterFlightState.Read(fighter.CustomInfo) is not { } state)
            return false;
        var next = update(fighter, state);
        if (next == state) return true;
        await items.SetCustomInfoAsync(connection, transaction, fighterId, next.Write());
        await transaction.CommitAsync();
        return true;
    }

    /// <summary>The squadrons of a ship: the ones in its tubes and the ones in its fighter bay, as the database has them.</summary>
    public async Task<IReadOnlyList<Item>> FightersOfShipAsync(long shipId, CancellationToken cancellationToken = default)
    {
        var contents = (await items.InContainerAsync(shipId, cancellationToken))
            .Where(i => i.Flag == FighterBayFlag || FighterTubes.IsTube(i.Flag))
            .ToList();
        await statics.EnsureTypesAsync(contents.Select(i => i.TypeId), cancellationToken);
        return [.. contents.Where(i => statics.Type(i.TypeId)?.CategoryId == FighterCategory)];
    }

    /// <summary>The squadrons of a character that are out in a solar system (the ones launched and not yet taken back).</summary>
    public async Task<IReadOnlyList<Item>> FightersInSpaceAsync(long ownerId, int solarSystemId, CancellationToken cancellationToken = default, long? hostId = null)
    {
        var contents = (await items.InLocationAsync(solarSystemId, ownerId, cancellationToken))
            .Where(i => i.Flag == InSpaceFlag && (hostId is null || FighterFlightState.Read(i.CustomInfo)?.Ship == hostId))
            .ToList();
        await statics.EnsureTypesAsync(contents.Select(i => i.TypeId), cancellationToken);
        return [.. contents.Where(i => statics.Type(i.TypeId)?.CategoryId == FighterCategory)];
    }

    private async Task<TypeDef?> SquadronTypeAsync(int typeId, CancellationToken cancellationToken)
    {
        await statics.EnsureTypesAsync([typeId], cancellationToken);
        return statics.Type(typeId) is { CategoryId: FighterCategory } type ? type : null;
    }

    public async Task<HashSet<long>> FightersInSpaceByIdAsync(long ownerId, long shipId, int system, IReadOnlyList<long> ids, CancellationToken cancellationToken)
    {
        var local = (await items.GetManyAsync(ids, cancellationToken))
            .Where(i => i.OwnerId == ownerId && i.LocationId == system && i.Flag == InSpaceFlag
                && FighterFlightState.Read(i.CustomInfo)?.IsAssignedTo(shipId) == true).ToArray();
        await statics.EnsureTypesAsync(local.Select(i => i.TypeId), cancellationToken);
        return local.Where(i => statics.Type(i.TypeId)?.CategoryId == FighterCategory).Select(i => i.Id).ToHashSet();
    }

    private async Task<List<(int Tube, int Type)>> FighterTubeOccupancyAsync(FighterHost host, CancellationToken cancellationToken)
    {
        var occupied = (await items.InContainerAsync(host.HostId, cancellationToken))
            .Where(i => i.OwnerId == host.OwnerId && FighterTubes.IsTube(i.Flag)).Select(i => (Tube: i.Flag, Type: i.TypeId)).ToList();
        var inSpace = await FightersInSpaceAsync(host.OwnerId, host.SolarSystemId, cancellationToken, host.HostId);
        foreach (var item in inSpace)
            if (FighterFlightState.Read(item.CustomInfo) is { Abandoned: false } flight
                && FighterTubes.IsTube(flight.Tube))
                occupied.Add((flight.Tube, item.TypeId));
        return occupied;
    }

    private async Task<List<FighterBroadClass>> BroadClassesAsync(IReadOnlyCollection<int> types, CancellationToken cancellationToken)
    {
        await statics.EnsureTypesAsync(types, cancellationToken);
        var classes = new List<FighterBroadClass>(types.Count);
        foreach (var typeId in types)
        {
            if (statics.Type(typeId) is { } type && FighterTubes.ClassOf(name => TypeAttribute(type, name)) is { } definition)
            {
                classes.Add(definition.Broad);
            }
        }
        return classes;
    }

    private double FighterHostAttribute(FighterHost host, string name)
    {
        if (FighterTubes.Classes.Any(fighterClass => fighterClass.SlotAttribute == name)
            && name.StartsWith("fighterStandup", StringComparison.Ordinal) != host.IsStructure)
            return 0;
        return statics.AttributeId(name) is { } id ? host.Attribute(id) : 0;
    }

    private double TypeAttribute(TypeDef type, string name) =>
        statics.AttributeId(name) is { } id ? type.Attributes.GetValueOrDefault(id, 0) : 0;

    private static FighterMoveRefusal FighterMoveRefusalOf(FighterTubeRefusal refusal) => refusal switch
    {
        FighterTubeRefusal.NoSuchTube => FighterMoveRefusal.NoSuchTube,
        FighterTubeRefusal.NotASquadron => FighterMoveRefusal.NotASquadron,
        FighterTubeRefusal.NoSlotForClass => FighterMoveRefusal.NoSlotForClass,
        FighterTubeRefusal.ClassSlotsFull => FighterMoveRefusal.ClassSlotsFull,
        FighterTubeRefusal.TubesFull => FighterMoveRefusal.TubesFull,
        _ => throw new ArgumentOutOfRangeException(nameof(refusal)),
    };
}
