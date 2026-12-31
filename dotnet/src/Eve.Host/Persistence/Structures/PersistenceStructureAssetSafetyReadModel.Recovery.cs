using Eve.Inventory;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Inventory;
using Eve.Ships;
using Eve.Wallet;
using Npgsql;

namespace Eve.Host;

public sealed partial class PersistenceStructureAssetSafetyReadModel : IAssetSafetyInventory
{
    internal Action<ClientSession?, ItemChanged, bool>? DeliveredWrapCommitted { get; set; }
    internal Eve.Structures.StructureStore? DeliveryStructures { get; set; }

    private async Task<bool> LockDeliveryLocationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long locationId, CancellationToken cancellationToken)
    {
        if (DeliveryStructures is not { } structures || (await CatalogAsync(cancellationToken)).Stations.Get(locationId) is not null)
            return true;
        return await structures.GetAsync(connection, transaction, locationId, true, cancellationToken) is { Snapshot.DestroyedMs: <= 0 };
    }

    private async Task<ItemChanged> PlaceDeliveredWrapAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, WrapRecord wrap,
        long destination, CancellationToken cancellationToken)
    {
        if (await _items.LockAndGetAsync(connection, transaction, wrap.Id, cancellationToken) is not { } marker
            || marker.OwnerId != wrap.OwnerId || marker.LocationId != 0 || marker.TypeId != InvBrokerService.AssetSafetyWrapTypeId)
            throw new InvalidOperationException("The stored asset safety wrap is missing.");
        await _items.RelocateAsync(connection, transaction, wrap.Id, destination, ItemFlags.AssetSafety, cancellationToken);
        await SetDeliveredAsync(connection, transaction, wrap.Id, destination, _now(), cancellationToken);
        return new(marker with { LocationId = destination, Flag = ItemFlags.AssetSafety }, 0, marker.Flag, marker.Quantity);
    }

    private async Task RequeueDeliveredWrapsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long locationId, long ownerId, CancellationToken cancellationToken)
    {
        var ids = new List<long>();
        await using (var command = new NpgsqlCommand($"""
            UPDATE {_schema}.asset_safety_wraps
            SET state = $1
            WHERE state = $2 AND destination_id = $3 AND owner_id = $4
              AND EXISTS (SELECT 1 FROM {_inventorySchema}.items item WHERE item.id = wrap_id
                          AND item.location_id = $3 AND item.flag = $5)
            RETURNING wrap_id
            """, connection, transaction))
        {
            foreach (var value in new object[] { Stored, Delivered, locationId, ownerId, ItemFlags.AssetSafety })
                command.Parameters.Add(new NpgsqlParameter { Value = value });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                ids.Add(reader.GetInt64(0));
        }
        foreach (var id in ids)
            await _items.RelocateAsync(connection, transaction, id, 0, 0, cancellationToken);
    }

    public async Task<bool> CanOpenAsync(ClientSession session, Item marker, CancellationToken cancellationToken)
    {
        if (marker.Flag != ItemFlags.AssetSafety || marker.TypeId != InvBrokerService.AssetSafetyWrapTypeId)
            return false;
        if (session.CharacterId == marker.OwnerId)
            return true;
        return session.CharacterId is { } character && session.GetInt("corpid") == marker.OwnerId
            && await IsCorporationExecutiveAsync(character, marker.OwnerId, cancellationToken);
    }

    public async Task<ShipChanged> RecoverAsync(ServiceCall call, long wrapId, long sourceId, IReadOnlyList<long> ids,
        long? quantity, long destinationId, int destinationFlag, long destinationOwner,
        Func<IReadOnlyList<Item>, CancellationToken, Task>? validateCapacity)
    {
        var cancellationToken = call.Cancellation;
        if (call.Session.CharacterId is not { } character)
            throw MachoErrors.ThrowUserError("FakeItemNotFound");
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await CharacterShips.LockInventoryAsync(connection, transaction, character, cancellationToken);
        var key = RequestKey(call, "recover", [wrapId, sourceId, destinationId, destinationFlag, destinationOwner, quantity ?? 0, .. ids.Order()]);
        if (await BeginReceiptAsync(connection, transaction, key, "recover", cancellationToken) is { } prior)
            return new ShipChanged(prior.RecoveredItemId ?? throw new InvalidOperationException("The recovery receipt has no item."), 0, [], []);

        var (wrap, marker, contents) = await LockRecoveryAsync(call.Session, connection, transaction, wrapId, cancellationToken);
        if (destinationId != marker.LocationId)
        {
            if (await _items.LockAndGetAsync(connection, transaction, destinationId, cancellationToken) is not { } target
                || target.LocationId != marker.LocationId || target.OwnerId != destinationOwner || target.Flag != ItemFlags.Hangar)
                throw MachoErrors.ThrowUserError("FakeItemNotFound");
        }
        var selected = RecoverySelection(wrap, contents, ids, sourceId, quantity);
        var roots = selected.Where(item => ids.Contains(item.Id)).ToArray();
        if (validateCapacity is not null)
            await validateCapacity(roots, cancellationToken);

        var system = await DeliverySystemAsync(marker.LocationId, cancellationToken);
        var fee = await FeeAsync(selected, system == wrap.SourceSystemId, cancellationToken);
        decimal? balance = null;
        if (fee > 0)
        {
            try
            {
                balance = await _wallets.AdjustAsync(connection, transaction, wrap.OwnerId, -fee,
                    marker.LocationId, AssetSafetyRecoveryTaxRefTypeId, "Asset Safety recovery", _now(), key,
                    cancellationToken, wrapId);
            }
            catch (Exception error) when (error is InsufficientFundsException or WalletNotFoundException)
            {
                throw MachoErrors.ThrowUserError("NotEnoughMoney", ("amount", new PyReal((double)fee)),
                    ("balance", new PyReal((double)((error as InsufficientFundsException)?.AvailableBalance ?? 0m))));
            }
        }

        var itemChanges = new List<ItemChanged>();
        long movedId = 0;
        foreach (var root in roots)
        {
            var before = contents[root.Id];
            if (!root.Singleton && root.Quantity < before.Quantity)
            {
                var remaining = before with { Quantity = before.Quantity - root.Quantity };
                await _items.SetQuantityAsync(connection, transaction, root.Id, remaining.Quantity, cancellationToken);
                movedId = await _items.CreateAsync(connection, transaction,
                    new NewItem(root.TypeId, destinationOwner, destinationId, destinationFlag, root.Quantity,
                        CustomName: root.CustomName, CustomInfo: root.CustomInfo) { RunSpaceProvenance = root.RunSpaceProvenance },
                    cancellationToken);
                itemChanges.Add(new(remaining, before.LocationId, before.Flag, before.Quantity));
                itemChanges.Add(new(root with { Id = movedId, OwnerId = destinationOwner, LocationId = destinationId, Flag = destinationFlag },
                    0, 0, 0));
            }
            else
            {
                await _items.RelocateAsync(connection, transaction, root.Id, destinationId, destinationFlag, cancellationToken,
                    newOwnerId: destinationOwner);
                movedId = root.Id;
                itemChanges.Add(new(root with { LocationId = destinationId, OwnerId = destinationOwner, Flag = destinationFlag },
                    before.LocationId, before.Flag, before.Quantity, before.OwnerId));
            }
        }
        if (destinationOwner != wrap.OwnerId)
        {
            foreach (var child in selected.Where(item => !ids.Contains(item.Id) && item.OwnerId == wrap.OwnerId))
                await _items.RelocateAsync(connection, transaction, child.Id, child.LocationId, child.Flag, cancellationToken,
                    newOwnerId: destinationOwner);
        }
        if ((await _items.InContainerAsync(connection, transaction, wrapId, cancellationToken)).Count == 0)
        {
            await _items.DeleteAsync(connection, transaction, wrapId, cancellationToken);
            itemChanges.Add(new(marker with { LocationId = 0, Flag = 0, Quantity = 0, Singleton = false },
                marker.LocationId, marker.Flag, marker.Quantity));
        }

        await FinishReceiptAsync(connection, transaction, key, Services.Core.AssetSafetyActionState.WrapDelivered, wrapId, cancellationToken, movedId);
        if (balance is { } committed)
            _wallets.AnnounceCommitted(new(wrap.OwnerId, 1000, committed));
        return new ShipChanged(movedId, 0, [], [], itemChanges);
    }

    private async Task<(WrapRecord Wrap, Item Marker, Dictionary<long, Item> Contents)> LockRecoveryAsync(
        ClientSession session, NpgsqlConnection connection, NpgsqlTransaction transaction, long wrapId,
        CancellationToken cancellationToken)
    {
        var location = session.DockedLocationId ?? session.GetInt("structureid");
        if (location is null || session.CharacterId is not { } character
            || !await LockDeliveryLocationAsync(connection, transaction, location.Value, cancellationToken)
            || await ReadWrapForUpdateAsync(connection, transaction, wrapId, cancellationToken) is not { State: Delivered } wrap
            || await _items.LockAndGetAsync(connection, transaction, wrapId, cancellationToken) is not
                { TypeId: InvBrokerService.AssetSafetyWrapTypeId, Flag: ItemFlags.AssetSafety } marker
            || marker.LocationId != location || marker.OwnerId != wrap.OwnerId
            || (wrap.Scope == Personal ? character != wrap.OwnerId
                : session.GetInt("corpid") != wrap.OwnerId
                    || !await IsCorporationExecutiveAsync(connection, transaction, character, wrap.OwnerId, cancellationToken)))
            throw MachoErrors.ThrowUserError("FakeItemNotFound");

        var contents = await LockItemTreeAsync(connection, transaction, wrapId, wrap.OwnerId, cancellationToken);
        return (wrap, marker, contents.ToDictionary(item => item.Id));
    }

    private static Item[] RecoverySelection(WrapRecord wrap, Dictionary<long, Item> contents, IReadOnlyList<long> ids, long? sourceId, long? quantity)
    {
        if (ids.Count == 0 || quantity is <= 0 || quantity.HasValue && ids.Count != 1)
            throw MachoErrors.ThrowUserError("FakeItemNotFound");
        var chosen = new Dictionary<long, Item>();
        var children = contents.Values.ToLookup(item => item.LocationId);
        foreach (var id in ids)
        {
            if (!contents.TryGetValue(id, out var item) || item.OwnerId != wrap.OwnerId ||
                sourceId is { } source && item.LocationId != source)
                throw MachoErrors.ThrowUserError("FakeItemNotFound");
            var parent = item;
            var seen = new HashSet<long>();
            while (parent.LocationId != wrap.Id)
            {
                if (!seen.Add(parent.Id) || !contents.TryGetValue(parent.LocationId, out parent))
                    throw MachoErrors.ThrowUserError("FakeItemNotFound");
            }
            if (parent.OwnerId != wrap.OwnerId)
                throw MachoErrors.ThrowUserError("FakeItemNotFound");
            var available = item.Singleton || item.Quantity <= 0 ? 1 : item.Quantity;
            if (quantity > available || quantity < available && children[id].Any())
                throw MachoErrors.ThrowUserError("FakeItemNotFound");
            var pending = new Queue<Item>();
            pending.Enqueue(quantity < available ? item with { Quantity = quantity!.Value } : item);
            while (pending.TryDequeue(out var child))
            {
                if (!chosen.TryAdd(child.Id, child))
                    continue;
                foreach (var descendant in children[child.Id])
                    pending.Enqueue(descendant);
            }
        }
        return [.. chosen.Values];
    }

    private async Task<int> DeliverySystemAsync(long locationId, CancellationToken cancellationToken)
    {
        var data = await CatalogAsync(cancellationToken);
        if (data.Stations.Get(locationId) is { } station)
            return station.SolarSystemId;
        if (await ReadPersistedStructureAsync(locationId, data, cancellationToken) is { } structure)
            return structure.SystemId;
        throw MachoErrors.ThrowUserError("FakeItemNotFound");
    }
}
