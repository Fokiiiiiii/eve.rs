using Eve.Inventory;

namespace Eve.Ships;

public sealed partial class CharacterShips
{
    /// <summary>Transfers authorized station stock into a member's personal hangar in one transaction.</summary>
    public async Task<ShipOutcome> DeliverCorporationItemsAsync(long characterId, long corporationId, long recipientId,
        long stationId, int sourceFlag, long? officeId, long? officeFolderId, IReadOnlyList<long> itemIds,
        long? quantity, CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, characterId, cancellationToken);
        var firstId = Math.Min(characterId, recipientId);
        var first = await characters.LockAndGetAsync(connection, transaction, firstId, cancellationToken);
        var second = characterId == recipientId ? first
            : await characters.LockAndGetAsync(connection, transaction, Math.Max(characterId, recipientId), cancellationToken);
        var sender = firstId == characterId ? first : second;
        if (first?.CorporationId != corporationId || second?.CorporationId != corporationId ||
            sender is null || (sender.StructureId ?? sender.StationId) != stationId ||
            sender.StructureId is not null && sourceFlag != ItemFlags.CorpDeliveries)
            return new NothingHappened();

        var changes = new List<ItemChanged>();
        foreach (var id in itemIds.Order())
        {
            if (await items.LockAndGetAsync(connection, transaction, id, cancellationToken) is not { } item
                || item.OwnerId != corporationId || item.Flag != sourceFlag
                || item.LocationId != stationId && item.LocationId != officeId && item.LocationId != officeFolderId
                || quantity is { } requested && requested > item.Quantity)
                return new NothingHappened();

            if (!item.Singleton && quantity is { } amount && amount < item.Quantity)
            {
                var split = await items.MoveStackAsync(connection, transaction, item, amount, recipientId, stationId,
                    ItemFlags.Hangar, cancellationToken);
                changes.Add(new ItemChanged(item with { Quantity = item.Quantity - amount }, item.LocationId, item.Flag, item.Quantity));
                changes.Add(new ItemChanged(split, 0, split.Flag, 0));
                continue;
            }

            if (item.Singleton)
            {
                var subtree = await items.TreeAsync(connection, transaction, item.Id, cancellationToken);
                if (subtree.Any(child => child.OwnerId != corporationId))
                    return new NothingHappened();
                foreach (var child in subtree.Where(child => child.Id != item.Id))
                    await items.MoveToOwnerAsync(connection, transaction, child.Id, recipientId, child.LocationId, child.Flag, cancellationToken);
            }
            await items.MoveToOwnerAsync(connection, transaction, item.Id, recipientId, stationId, ItemFlags.Hangar, cancellationToken);
            changes.Add(new ItemChanged(item with { OwnerId = recipientId, LocationId = stationId, Flag = ItemFlags.Hangar },
                item.LocationId, item.Flag, item.Quantity, item.OwnerId));
        }
        await transaction.CommitAsync(cancellationToken);
        return changes.Count > 0 ? new ShipChanged(changes[0].After.Id, 0, [], [], changes) : new NothingHappened();
    }
}
