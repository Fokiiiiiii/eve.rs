using Eve.Inventory;

namespace Eve.Ships;

public sealed partial class CharacterShips
{
    public async Task<IReadOnlyList<ItemChanged>?> CopyActiveDockedShipAsync(
        long characterId, long shipId, long locationId, CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, characterId, cancellationToken);
        if (await characters.GetAsync(characterId, cancellationToken) is not { } character ||
            character.ShipId != shipId || HangarLocationOf(character) != locationId ||
            await items.LockAndGetAsync(connection, transaction, shipId, cancellationToken) is not { } ship ||
            ship.OwnerId != characterId || ship.LocationId != locationId || ship.Flag != ItemFlags.Hangar || !ship.Singleton)
            return null;

        var changes = new List<ItemChanged>();
        var copies = new Dictionary<long, long>();
        var pending = new Queue<(long Source, long Copy)>();
        pending.Enqueue((shipId, await CopyAsync(ship, locationId)));
        while (pending.TryDequeue(out var pair))
        {
            foreach (var child in await items.LockAllInLocationAsync(connection, transaction, pair.Source, characterId, cancellationToken))
            {
                if (child.Flag is ItemFlags.HiddenModifiers or ShipSnapshot.PilotFlag || child.RunSpaceProvenance is not null)
                    continue;
                pending.Enqueue((child.Id, await CopyAsync(child, pair.Copy)));
            }
        }
        await items.Mutations.CopyAsync(connection, transaction, copies, cancellationToken);
        await modules.CopyFittingAsync(connection, transaction, shipId, copies, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return changes;

        async Task<long> CopyAsync(Item original, long destination)
        {
            var id = await items.CreateAsync(connection, transaction, new NewItem(
                original.TypeId, characterId, destination, original.Flag, original.Quantity, original.Singleton,
                original.CustomName, BlueprintCopy: original.BlueprintCopy, BlueprintRuns: original.BlueprintRuns,
                MaterialEfficiency: original.MaterialEfficiency, TimeEfficiency: original.TimeEfficiency), cancellationToken);
            copies.Add(original.Id, id);
            changes.Add(new ItemChanged(original with
            {
                Id = id, LocationId = destination, BlueprintLocked = false, CustomInfo = null,
            }, 0, 0, original.Quantity));
            return id;
        }
    }
}
