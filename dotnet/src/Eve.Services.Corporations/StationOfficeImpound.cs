using Eve.Corporations;
using Eve.Inventory;
using Npgsql;

namespace Eve.Services.Corporations;

/// <summary>
/// The impound of a station office whose rent is not paid, and the un-rent by a Director (EVE.js impoundStationOfficeForUnpaidBill, eve.rs UnrentOffice): the
/// corporation's hangar items at the station and its legacy office/folder roots move to the Impounded location, the office
/// folder goes, and the office ends with its open bills. The items come back by paying the release fee
/// (GetItemsFromImpound). The caller holds the station lock and the transaction.
/// </summary>
public static class StationOfficeImpound
{
    public static async Task<(bool HadAssets, bool CancelledBill)> ImpoundAsync(PgItemStore items, CorporationOfficeStore store, NpgsqlConnection connection,
        NpgsqlTransaction transaction, CorporationOffice office, long nowMs, CancellationToken cancellationToken, bool askedByCorporation = false)
    {
        var corporationId = office.CorporationId;
        var stationId = office.StationId;
        var hangarLocationIds = new[] { office.HangarLocationId, office.OfficeId, office.OfficeFolderId }
            .Where(office.HoldsLocation).Distinct().ToArray();
        var assetsById = new Dictionary<long, Eve.Inventory.Item>();
        foreach (var locationId in hangarLocationIds)
            foreach (var item in await items.InLocationAsync(locationId, corporationId, cancellationToken))
                assetsById.TryAdd(item.Id, item);
        var assets = assetsById.Values.OrderBy(item => item.Id).ToArray();
        var hadAssets = assets.Any(item => ItemFlags.IsCorporationHangar(item.Flag));
        foreach (var item in assets.Where(item => ItemFlags.IsCorporationHangar(item.Flag)))
            await MoveIfCurrentAsync(items, connection, transaction, item, office, item.Flag,
                CorporationOfficeStore.ImpoundedFlag, askedByCorporation, cancellationToken);
        var folder = await items.LockAndGetAsync(connection, transaction, office.OfficeFolderId, cancellationToken);
        if (folder is { OwnerId: var folderOwner, LocationId: var folderLocation, TypeId: CorporationOfficeStore.OfficeFolderTypeId } &&
            folderOwner == corporationId && folderLocation == stationId)
            await items.DeleteAsync(connection, transaction, folder.Id, cancellationToken);
        var cancelledBill = await store.UnrentAsync(connection, transaction, office, nowMs, cancellationToken);
        return (hadAssets, cancelledBill);
    }

    /// <summary>Moves a current impound item at the station to another station flag.</summary>
    public static async Task MoveIfCurrentAsync(PgItemStore items, NpgsqlConnection connection, NpgsqlTransaction transaction,
        Eve.Inventory.Item snapshot, long corporationId, long stationId, int expectedFlag, int destinationFlag, CancellationToken token)
    {
        var current = await items.LockAndGetAsync(connection, transaction, snapshot.Id, token);
        if (current is { OwnerId: var owner, LocationId: var location, Flag: var flag } &&
            owner == corporationId && location == stationId && flag == expectedFlag)
            await items.RelocateAsync(connection, transaction, current.Id, stationId, destinationFlag, token);
    }

    /// <summary>Moves one item to <paramref name="destinationFlag"/> if it is still owned by the office's corporation in one of its hangar roots.</summary>
    private static async Task MoveIfCurrentAsync(PgItemStore items, NpgsqlConnection connection, NpgsqlTransaction transaction,
        Eve.Inventory.Item snapshot, CorporationOffice office, int expectedFlag, int destinationFlag, bool askedByCorporation, CancellationToken token)
    {
        var current = await items.LockAndGetAsync(connection, transaction, snapshot.Id, token);
        if (current is { OwnerId: var owner, LocationId: var location, Flag: var flag } &&
            owner == office.CorporationId && office.HoldsLocation(location) && flag == expectedFlag)
        {
            // a Director's own un-rent respects the lock of a voted blueprint; an unpaid office does not wait for it
            if (askedByCorporation)
                await items.MoveAsync(connection, transaction, current.Id, office.HangarLocationId, destinationFlag, token);
            else
                await items.RelocateAsync(connection, transaction, current.Id, office.HangarLocationId, destinationFlag, token);
        }
    }
}
