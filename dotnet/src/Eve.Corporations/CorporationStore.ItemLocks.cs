using Npgsql;

namespace Eve.Corporations;

/// <summary>A corporation item that a blueprint vote locked: the item row carries the lock, this is the corporation's list of them.</summary>
public sealed record ItemLockChange(long ItemId, long CorporationId, long LocationId, bool Locked);

/// <summary>A locked corporation item, as the client's <c>itemLocking</c> service lists it.</summary>
public sealed record LockedCorporationItem(long ItemId, int TypeId, long CorporationId, long LocationId);

/// <summary>
/// Tracks blueprint locks created by corporation votes for the V24.01 <c>itemLocking</c> reads.
/// Vote outcomes update this index with the item's lock flag in one transaction.
/// </summary>
public sealed partial class CorporationStore
{
    private static readonly AsyncLocal<List<ItemLockChange>?> PendingItemLockChanges = new();

    /// <summary>Raised once per lock change after its transaction has committed; never inside the transaction.</summary>
    public event Action<ItemLockChange>? ItemLockChanged;

    private async Task SetBlueprintLockAsync(NpgsqlConnection connection, NpgsqlTransaction tx, long corporationId,
        long itemId, long typeId, long locationId, bool locked, CancellationToken token)
    {
        if (_setBlueprintLock is null)
            throw new InvalidOperationException("CorporationStore requires setBlueprintLock for blueprint votes.");
        await _setBlueprintLock(connection, tx, corporationId, itemId, typeId, locationId, locked, token);
        if (locked)
        {
            await using var insert = Command(connection, tx,
                $"INSERT INTO {_schema}.item_locks(item_id,corporation_id,type_id,location_id,locked_filetime) VALUES($1,$2,$3,$4,$5)",
                itemId, corporationId, typeId, locationId, VoteNowFiletime);
            await insert.ExecuteNonQueryAsync(token);
        }
        else
        {
            await using var delete = Command(connection, tx,
                $"DELETE FROM {_schema}.item_locks WHERE item_id=$1 AND corporation_id=$2", itemId, corporationId);
            await delete.ExecuteNonQueryAsync(token);
        }
        var change = new ItemLockChange(itemId, corporationId, locationId, locked);
        if (PendingItemLockChanges.Value is { } pending) pending.Add(change);
        else ItemLockChanged?.Invoke(change);
    }

    /// <summary>A voted blueprint was moved by the server (its structure or office went away): the list follows it, or drops it when it lost its lock.</summary>
    public async Task LockedItemRelocatedAsync(NpgsqlConnection connection, NpgsqlTransaction tx, long itemId, long locationId, bool keepsLock,
        CancellationToken token = default)
    {
        await using var command = keepsLock
            ? Command(connection, tx, $"UPDATE {_schema}.item_locks SET location_id=$2 WHERE item_id=$1", itemId, locationId)
            : Command(connection, tx, $"DELETE FROM {_schema}.item_locks WHERE item_id=$1", itemId);
        await command.ExecuteNonQueryAsync(token);
    }

    private void NotifyItemLockChanges(IEnumerable<ItemLockChange> changes)
    {
        foreach (var change in changes)
            ItemLockChanged?.Invoke(change);
    }

    /// <summary>The corporation's locked items, at one location or at all of them (by item id).</summary>
    public async Task<IReadOnlyList<LockedCorporationItem>> LockedItemsAsync(long corporationId, long? locationId, CancellationToken token = default)
    {
        await using var connection = await _source.OpenConnectionAsync(token);
        await using var command = Command(connection, null,
            $"SELECT item_id,type_id,corporation_id,location_id FROM {_schema}.item_locks WHERE corporation_id=$1 AND ($2::bigint IS NULL OR location_id=$2) ORDER BY item_id",
            corporationId, locationId);
        await using var reader = await command.ExecuteReaderAsync(token);
        var items = new List<LockedCorporationItem>();
        while (await reader.ReadAsync(token))
            items.Add(new LockedCorporationItem(reader.GetInt64(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt64(3)));
        return items;
    }

    public async Task<bool> IsItemLockedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long corporationId, long itemId, CancellationToken token = default)
    {
        await using var command = Command(connection, transaction,
            $"SELECT EXISTS(SELECT 1 FROM {_schema}.item_locks WHERE corporation_id=$1 AND item_id=$2)", corporationId, itemId);
        return (bool)(await command.ExecuteScalarAsync(token))!;
    }

    /// <summary>The locations where the corporation has a locked item.</summary>
    public async Task<IReadOnlyList<long>> LockedItemLocationsAsync(long corporationId, CancellationToken token = default)
    {
        await using var connection = await _source.OpenConnectionAsync(token);
        await using var command = Command(connection, null,
            $"SELECT DISTINCT location_id FROM {_schema}.item_locks WHERE corporation_id=$1 ORDER BY location_id", corporationId);
        await using var reader = await command.ExecuteReaderAsync(token);
        var locations = new List<long>();
        while (await reader.ReadAsync(token))
            locations.Add(reader.GetInt64(0));
        return locations;
    }
}
