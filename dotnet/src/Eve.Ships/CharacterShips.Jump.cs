using Eve.Inventory;
using Npgsql;

namespace Eve.Ships;

public sealed partial class CharacterShips
{
    /// <summary>The type of a ship the character owns, or null when the ship is not theirs.</summary>
    public async Task<int?> ShipTypeOfAsync(long characterId, long shipId, CancellationToken cancellationToken = default)
    {
        if (await items.GetAsync(shipId, cancellationToken) is not { } ship || ship.OwnerId != characterId)
            return null;
        await statics.EnsureTypesAsync([ship.TypeId], cancellationToken);
        return statics.Type(ship.TypeId)?.CategoryId == 6 ? ship.TypeId : null;
    }

    /// <summary>How many units of a fuel type the ship holds in its fuel bay and cargo hold (what a jump's debit can take).</summary>
    public async Task<long> FuelHeldAsync(long characterId, long shipId, int fuelTypeId, CancellationToken cancellationToken = default) =>
        (await items.InLocationAsync(shipId, characterId, cancellationToken))
        .Where(item => item.TypeId == fuelTypeId && item.Flag is FuelBayFlag or CargoFlag)
        .Sum(item => item.Quantity);

    /// <summary>The modules fitted to the ship (its low, medium and high slots), with their type and the dogma attributes each carries.</summary>
    public async Task<IReadOnlyList<(long ItemId, int TypeId, IReadOnlyDictionary<int, double> Attributes)>> FittedModulesAsync(
        long characterId, long shipId, CancellationToken cancellationToken = default)
    {
        var fitted = (await items.InLocationAsync(shipId, characterId, cancellationToken))
            .Where(item => item.Flag is >= Eve.Inventory.ItemFlags.LowSlot0 and <= Eve.Inventory.ItemFlags.HiSlot0 + 7)
            .ToList();
        await statics.EnsureTypesAsync(fitted.Select(item => item.TypeId).Distinct().ToArray(), cancellationToken);
        var modules = new List<(long, int, IReadOnlyDictionary<int, double>)>();
        foreach (var item in fitted)
        {
            if (statics.Type(item.TypeId) is { } module)
            {
                modules.Add((item.Id, item.TypeId, module.Attributes));
            }
        }
        return modules;
    }

    /// <summary>Takes units of a fuel type from the ship in its own transaction (the fuel bay first); false, with nothing taken, when the ship holds too little.</summary>
    public async Task<bool> DebitFuelAsync(long characterId, long shipId, int fuelTypeId, long quantity, CancellationToken cancellationToken = default)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, characterId, cancellationToken);
        if (await TakeFuelAsync(connection, transaction, characterId, shipId, fuelTypeId, quantity, cancellationToken) > 0)
        {
            return false;
        }
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    internal async Task<bool> ReserveBridgeActivationFuelAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long characterId, long shipId, int fuelTypeId, long quantity, CancellationToken token) =>
        await items.LockAndGetAsync(connection, transaction, shipId, token) is { LocationId: > 0 and not JunkLocation } ship &&
        ship.OwnerId == characterId &&
        await TakeFuelAsync(connection, transaction, characterId, shipId, fuelTypeId, quantity, token) == 0;

    /// <summary>Returns fuel to the original ship or to the owner's home hangar.</summary>
    internal async Task<ItemChanged?> RefundFuelAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long characterId, long shipId, int fuelTypeId, long quantity, CancellationToken cancellationToken)
    {
        if (quantity <= 0)
            return null;
        var ship = await items.LockAndGetAsync(connection, transaction, shipId, cancellationToken);
        var toShip = ship is { LocationId: > 0 and not JunkLocation } && ship.OwnerId == characterId;
        var location = toShip ? ship!.Id :
            (await characters.LockAndGetAsync(connection, transaction, characterId, cancellationToken))?.HomeStationId ?? 0;
        if (location <= 0)
            throw new InvalidOperationException($"No home station for jump fuel owner {characterId}.");
        await statics.EnsureTypesAsync([fuelTypeId], cancellationToken);
        var group = statics.Type(fuelTypeId) is { } fuel ? statics.GroupName(fuel.GroupId) : "";
        var flag = !toShip ? ItemFlags.Hangar :
            FuelBayGroups.Contains(group, StringComparer.OrdinalIgnoreCase) ? FuelBayFlag : CargoFlag;
        var id = await items.CreateAsync(connection, transaction,
            new Eve.Inventory.NewItem(fuelTypeId, characterId, location, flag, quantity, Singleton: false), cancellationToken);
        return new ItemChanged(new Eve.Inventory.Item(id, fuelTypeId, characterId, location, flag, quantity, false, null),
            JunkLocation, flag, 0);
    }

    /// <summary>Commits the entire conduit arrival, its anchor's fuel, and every pilot's timers together.</summary>
    public async Task<(Dictionary<long, (SpaceMove Move, JumpFatigueState Fatigue)>? Moved, string? Refusal)> CommitGroupJumpAsync(
        PgJumpFatigueStore fatigue, long anchorCharacterId, long anchorShipId, int fuelTypeId, long quantity,
        IReadOnlyList<(long CharacterId, long ShipId)> participants, int origin, int destination, int constellation, int region,
        Func<long, JumpFatigueState, JumpFatigueState?> afterJump, Func<CancellationToken, Task> confirmArrival,
        CancellationToken cancellationToken, List<ItemChanged>? fuelChanges = null)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var ordered = participants.OrderBy(member => member.CharacterId).ToArray();
        foreach (var (characterId, _) in ordered)
            await LockAsync(connection, transaction, characterId, cancellationToken);

        var moved = new Dictionary<long, (SpaceMove Move, JumpFatigueState Fatigue)>();
        foreach (var (characterId, shipId) in ordered)
        {
            if (await characters.LockAndGetAsync(connection, transaction, characterId, cancellationToken) is not { } character
                || character.ShipId != shipId || character.SolarSystemId != origin
                || await items.LockAndGetAsync(connection, transaction, shipId, cancellationToken) is not { } ship
                || ship.OwnerId != characterId || ship.LocationId != origin || ship.Flag != InSpaceFlag)
                return (null, "NOT_IN_SPACE");

            var prior = await fatigue.GetAsync(connection, transaction, characterId, cancellationToken);
            if (afterJump(characterId, prior) is not { } next)
                return (null, "JUMP_COOLDOWN");

            await fatigue.SaveAsync(connection, transaction, characterId, next, cancellationToken);
            var arrival = await MoveJumpAsync(connection, transaction, character, ship, destination, constellation, region, cancellationToken);
            moved.Add(characterId, (arrival, next));
        }

        if (await TakeFuelAsync(connection, transaction, anchorCharacterId, anchorShipId, fuelTypeId, quantity, cancellationToken, fuelChanges) > 0)
            return (null, "NOT_ENOUGH_FUEL");

        // The immediate conduit uses the simulation's normal arrival receipts. A refusal, link loss
        // or host restart before all receipts leaves the transaction uncommitted.
        await confirmArrival(cancellationToken);
        await transaction.CommitAsync(CancellationToken.None);
        return (moved, null);
    }

    /// <summary>Reserve a drive or bridge jump, including its fuel and the passenger's prior timers.</summary>
    public async Task<bool> DebitJumpAsync(
        PgJumpFatigueStore fatigue, PgJumpSpoolStore spools, JumpSpool spool, JumpFatigueState? next,
        CancellationToken cancellationToken = default, List<ItemChanged>? changes = null)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        foreach (var id in new[] { spool.FuelOwnerId, spool.CharacterId }.Distinct().Order())
            await LockAsync(connection, transaction, id, cancellationToken);
        if (spool.FuelQuantity > 0 &&
            (await items.LockAndGetAsync(connection, transaction, spool.FuelShipId, cancellationToken) is not { LocationId: > 0 and not JunkLocation } fuelShip ||
             fuelShip.OwnerId != spool.FuelOwnerId))
            return false;
        if (await TakeFuelAsync(connection, transaction, spool.FuelOwnerId, spool.FuelShipId, spool.FuelTypeId,
            spool.FuelQuantity, cancellationToken, changes) > 0)
            return false;
        if (next is not null)
            await fatigue.SaveAsync(connection, transaction, spool.CharacterId, next, cancellationToken);
        await spools.InsertAsync(connection, transaction, spool, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <summary>
    /// Cancels a jump spool that will not complete: the fuel it took goes back into the ship's fuel bay, and the fatigue state the jump replaced is restored,
    /// in one transaction. Returns the restored timers, or null when the character has no matching spool.
    /// Fuel is returned to the owner's home hangar if the original ship is no longer theirs.
    /// </summary>
    public async Task<JumpFatigueState?> CancelJumpAsync(PgJumpFatigueStore fatigue, PgJumpSpoolStore spools,
        JumpSpool spool, CancellationToken cancellationToken = default, List<ItemChanged>? changes = null)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        foreach (var id in new[] { spool.FuelOwnerId, spool.CharacterId }.Distinct().Order())
            await LockAsync(connection, transaction, id, cancellationToken);
        if (await spools.TakeAsync(connection, transaction, spool.CharacterId, spool.EndsAtMs, cancellationToken) != spool)
            return null;

        if (await RefundFuelAsync(connection, transaction, spool.FuelOwnerId, spool.FuelShipId,
            spool.FuelTypeId, spool.FuelQuantity, cancellationToken) is { } restored)
            changes?.Add(restored);
        await fatigue.SaveAsync(connection, transaction, spool.CharacterId, spool.Prior, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return spool.Prior;
    }
}
