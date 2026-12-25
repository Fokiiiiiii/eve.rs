using Eve.Inventory;
using Npgsql;

namespace Eve.Ships;

/// <summary>What is put in a wreck that is made: a type, how many of it, and whether it is a unit of its own (a module, a ship) rather than a stack.</summary>
public sealed record WreckContent(int TypeId, long Quantity, bool Singleton)
{
    /// <summary>The runs of a blueprint copy, or null for anything else.</summary>
    public int? BlueprintRuns { get; init; }
}

/// <summary>A wreck that was made in space with what it holds (as it is in the wreck).</summary>
public sealed record MadeWreck(Item Wreck, IReadOnlyList<Item> Contents);

public sealed partial class CharacterShips
{
    private readonly PgSpaceItemStore _wreckSpaceItems = new(source, spaceSchema);

    /// <summary>
    /// (at the hangar flag, as what a destroyed ship leaves is). A ship that was destroyed leaves what the rules of its death decide (<see cref="DestroyShipAsync"/>); this is for the wreck of
    /// something that was never a character's, an NPC, with what its loot table gave.
    /// </summary>
    public async Task<MadeWreck> LeaveWreckAsync(
        int wreckTypeId, long ownerId, int solarSystemId, IReadOnlyList<WreckContent> contents,
        CancellationToken cancellationToken = default, int warFactionId = 0, SpaceItem? pose = null, int destroyedTypeId = 0)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var wreck = await LeaveWreckInTransactionAsync(connection, transaction, wreckTypeId, ownerId, solarSystemId, contents, cancellationToken, warFactionId, pose, destroyedTypeId);
        await transaction.CommitAsync(cancellationToken);
        return wreck;
    }

    public async Task<MadeWreck> LeaveWreckInTransactionAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        int wreckTypeId, long ownerId, int solarSystemId, IReadOnlyList<WreckContent> contents,
        CancellationToken cancellationToken, int warFactionId, SpaceItem? pose = null, int destroyedTypeId = 0)
    {
        var id = await items.CreateAsync(connection, transaction, new NewItem(wreckTypeId, ownerId, solarSystemId, InSpaceFlag, 1, true), cancellationToken);
        var salvageRewards = await RollWreckSalvageAsync(wreckTypeId, destroyedTypeId, warFactionId, cancellationToken);
        await _wreckSalvage.SaveAsync(connection, transaction, id, salvageRewards, cancellationToken);
        if (pose is not null)
            await _wreckSpaceItems.SaveAsync(connection, transaction, pose with { ItemId = id, SolarSystemId = solarSystemId }, cancellationToken);
        var held = new List<Item>(contents.Count);
        foreach (var content in contents)
        {
            var quantity = content.Singleton ? 1 : Math.Max(1, content.Quantity);
            var inside = await items.CreateAsync(connection, transaction, new NewItem(content.TypeId, ownerId, id, ItemFlags.Hangar, quantity, content.Singleton,
                BlueprintCopy: content.BlueprintRuns is not null, BlueprintRuns: content.BlueprintRuns), cancellationToken);
            held.Add(new Item(inside, content.TypeId, ownerId, id, ItemFlags.Hangar, quantity, content.Singleton, null, content.BlueprintRuns is not null, BlueprintRuns: content.BlueprintRuns));
        }
        return new MadeWreck(new Item(id, wreckTypeId, ownerId, solarSystemId, InSpaceFlag, 1, true, null), held);
    }
}
