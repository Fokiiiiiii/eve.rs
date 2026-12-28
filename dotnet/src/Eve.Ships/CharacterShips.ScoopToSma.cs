using Eve.Inventory;
using Npgsql;

namespace Eve.Ships;

public sealed partial class CharacterShips
{
    /// <summary>
    /// Transfers one unpiloted ship into the active ship's maintenance bay. The caller has checked the scene and range;
    /// the scene removal is acknowledged while the inventory transaction is still open so a refused removal leaves the item untouched.
    /// </summary>
    public async Task<ShipOutcome> ScoopShipToMaintenanceBayAsync(
        long characterId,
        long expectedShipId,
        int solarSystemId,
        long targetShipId,
        long expectedOwnerId,
        Func<NpgsqlConnection, NpgsqlTransaction, CancellationToken, Task<bool>> removeFromScene,
        CancellationToken cancellationToken = default,
        PgSpaceItemStore? spaceItems = null)
    {
        if (characterId <= 0 || expectedShipId <= 0 || solarSystemId <= 0 || targetShipId <= 0)
            return new NothingHappened();

        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, characterId, cancellationToken);

        if (await LoadAsync(characterId, cancellationToken) is not { } snapshot ||
            snapshot.Ship.Id != expectedShipId || snapshot.Ship.Flag != InSpaceFlag || snapshot.Ship.LocationId != solarSystemId)
            return new NothingHappened();

        var item = await items.LockAndGetAsync(connection, transaction, targetShipId, cancellationToken);
        if (item is null || item.Id == expectedShipId || item.LocationId != solarSystemId || item.Flag != InSpaceFlag ||
            !item.Singleton || item.Quantity != 1 || expectedOwnerId <= 0 || item.OwnerId != expectedOwnerId ||
            await characters.HasActiveShipAsync(connection, transaction, targetShipId, cancellationToken))
            return new NothingHappened();

        await statics.EnsureTypesAsync([item.TypeId], cancellationToken);
        var type = statics.Type(item.TypeId)
            ?? throw new InvalidOperationException($"SDE type {item.TypeId} for ship {targetShipId} is missing.");
        if (type.CategoryId != 6 || !CanAddToShipHold(ShipMaintenanceBayFlag, type, item.Singleton, item.Quantity))
            return new ShipRefused(ShipRefusal.NotAllowedInHold, ModuleTypeId: item.TypeId, ShipTypeId: snapshot.Ship.TypeId);
        if (!await ShipContentsAllowedInBayAsync(item, ShipMaintenanceBayFlag, snapshot.World, characterId, cancellationToken))
            return new ShipRefused(ShipRefusal.NotAllowedInHold, ModuleTypeId: item.TypeId, ShipTypeId: snapshot.Ship.TypeId);
        if (await RefuseWhatDoesNotFitAsync(snapshot, item, 1, ShipMaintenanceBayFlag, cancellationToken) is { } full)
            return full;

        if (spaceItems is not null &&
            await spaceItems.GetAsync(connection, transaction, targetShipId, cancellationToken, forUpdate: true) is { } placement &&
            placement.SolarSystemId != solarSystemId)
            return new NothingHappened();

        await items.TransferOwnedContentsAsync(connection, transaction, item, characterId, cancellationToken);
        await items.MoveToOwnerAsync(connection, transaction, item.Id, characterId, snapshot.Ship.Id, ShipMaintenanceBayFlag, cancellationToken);
        if (!await removeFromScene(connection, transaction, cancellationToken))
            return new NothingHappened();
        if (spaceItems is not null)
            await spaceItems.RemoveAsync(connection, transaction, targetShipId, cancellationToken);

        await transaction.CommitAsync(CancellationToken.None);
        var changed = item with { OwnerId = characterId, LocationId = snapshot.Ship.Id, Flag = ShipMaintenanceBayFlag };
        return new ShipChanged(item.Id, snapshot.Ship.Id, [], [], [new ItemChanged(changed, item.LocationId, item.Flag, item.Quantity, item.OwnerId)]);
    }
}
