using Eve.Dogma;
using Eve.Fitting;
using Eve.Inventory;
using Eve.Inventory.Mutation;
using Npgsql;

namespace Eve.Ships;

public sealed partial class CharacterShips
{
    /// <summary>
    /// Puts mutated items in the places of fitted modules and drones of the ship, in one transaction: a module's state, damage and weapon group go to its
    /// replacement, and a stack of drones becomes single drones. An item that changed since it was read is left alone.
    /// </summary>
    public async Task<ShipChanged> MutateAsync(ShipSnapshot before, IReadOnlyDictionary<Item, BestMutation> chosen, ItemMutationService mutations,
        CancellationToken cancellationToken = default)
    {
        var (characterId, shipId) = (before.Character.Id, before.Ship.Id);
        var changes = new List<ItemChanged>();
        var replacements = new Dictionary<long, long>();
        await using (var connection = await source.OpenConnectionAsync(cancellationToken))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken))
        {
            await LockAsync(connection, transaction, characterId, cancellationToken);
            foreach (var (item, mutation) in chosen)
            {
                if (await items.LockAndGetAsync(connection, transaction, item.Id, cancellationToken) != item) continue;
                changes.Add(new ItemChanged(item with { LocationId = JunkLocation, Quantity = item.Singleton ? item.Quantity : 0 },
                    item.LocationId, item.Flag, item.Quantity));
                for (var unit = 0L; unit < (item.Singleton ? 1 : item.Quantity); unit++)
                {
                    var made = await mutations.CreateBestAsync(connection, transaction, item, mutation, cancellationToken);
                    changes.Add(new ItemChanged(made, 0, 0, 0));
                    if (item.Singleton) replacements[item.Id] = made.Id;
                }
                await items.DeleteAsync(connection, transaction, item.Id, cancellationToken);
            }
            await modules.ReplaceItemsAsync(connection, transaction, shipId, replacements, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        mutations.Wake();

        var events = new List<DogmaEvent>();
        if (await LoadShipAsync(characterId, shipId, cancellationToken) is { } after)
        {
            events.AddRange(ShipChanges(shipId, before.World.Attributes(shipId), after.World.Attributes(shipId)));
            foreach (var (oldId, newId) in replacements)
                if (after.World.Item(newId) is { State: >= ItemState.Online })
                    events.AddRange([new EffectChanged(oldId, BuiltInEffects.Online, Started: false), new EffectChanged(newId, BuiltInEffects.Online, Started: true)]);
        }
        return new ShipChanged(shipId, shipId, [], events, changes);
    }

    /// <summary>Transfers the existing item-keyed state to its restored ID within the caller's transaction.</summary>
    public Task ReplaceRestoredItemStateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long activeShipId, long oldItemId, long newItemId, CancellationToken cancellationToken) =>
        modules.ReplaceItemsAsync(connection, transaction, activeShipId,
            new Dictionary<long, long> { [oldItemId] = newItemId }, cancellationToken);
}
