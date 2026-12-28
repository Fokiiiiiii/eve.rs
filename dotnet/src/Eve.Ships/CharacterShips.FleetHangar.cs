using Eve.Inventory;
using Npgsql;

namespace Eve.Ships;

public sealed partial class CharacterShips
{
    public async Task<ShipOutcome> MoveFleetHangarStacksAsync(
        long characterId, long activeShipId, Item sharedHull, bool deposit, IReadOnlyList<long> itemIds, long? quantity, int flag,
        Func<NpgsqlConnection, NpgsqlTransaction, Item, CancellationToken, Task<bool>> authorize,
        CancellationToken token)
    {
        var owner = sharedHull.OwnerId;
        if (owner == characterId || sharedHull.Id == activeShipId || quantity is <= 0
            || (deposit ? flag != FleetHangarFlag : !IsShipHoldFlag(flag)))
            return new NothingHappened();

        await using var connection = await source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        // Use the same locks as the pilots' own inventory operations, in a stable order.
        await LockAsync(connection, transaction, Math.Min(characterId, owner), token);
        await LockAsync(connection, transaction, Math.Max(characterId, owner), token);
        if (await LoadAsync(characterId, token) is not { } active
            || active.Ship.Id != activeShipId || active.Ship.Flag != InSpaceFlag
            || await items.LockAndGetAsync(connection, transaction, sharedHull.Id, token) is not { } shared
            || shared.OwnerId != owner || shared.TypeId != sharedHull.TypeId
            || shared.LocationId != active.Ship.LocationId || shared.Flag != InSpaceFlag
            || !await authorize(connection, transaction, shared, token))
            return new NothingHappened();

        var destination = deposit ? await LoadShipAsync(owner, shared.Id, token) : active;
        if (destination is null)
            return new NothingHappened();
        return await MoveSpaceHoldBatchAsync(connection, transaction, destination, itemIds,
            deposit ? activeShipId : shared.Id, deposit ? owner : characterId, flag, quantity,
            item => deposit ? item.OwnerId == characterId && IsShipHoldFlag(item.Flag) : item.Flag == FleetHangarFlag,
            token, transferOwnedContents: true);
    }
}
