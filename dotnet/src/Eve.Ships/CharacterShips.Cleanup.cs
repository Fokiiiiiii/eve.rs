using Eve.Inventory;

namespace Eve.Ships;

public sealed record CleanupTarget(long ItemId, int TypeId, long OwnerId, long LocationId, int Flag, SpaceItemKind? PlacementKind);

public sealed record CleanupRemoval(CleanupTarget Target, Item Original);

public sealed partial class CharacterShips
{
    private const int CleanupWreckGroup = 186;

    private static bool CleanupLocation(Item ship, long? dockedLocation, int system) =>
        dockedLocation is { } dock
            ? ship.Flag == ItemFlags.Hangar && ship.LocationId == dock
            : ship.Flag == InSpaceFlag && ship.LocationId == system;

    private bool CleanupEligible(Item item, long ownerId, long? dockedLocation, int system, SpaceItem? placement)
    {
        if (item.OwnerId != ownerId || !item.Singleton || item.Quantity != 1 || item.BlueprintLocked ||
            item.RunSpaceProvenance is not null || statics.Type(item.TypeId) is not { } type)
            return false;
        var capsule = type.CategoryId == 6 && type.GroupId == CapsuleGroupId;
        if (item.Flag == ItemFlags.Hangar)
            return capsule && dockedLocation == item.LocationId && placement is null;
        if (item.Flag != InSpaceFlag || item.LocationId != system || placement is null ||
            placement.ItemId != item.Id || placement.CharacterId != ownerId || placement.SolarSystemId != system ||
            placement.MoonExtractionId != 0 || placement.SourceContainerId != 0 || placement.GroupId != type.GroupId)
            return false;
        return capsule
            ? placement.Kind == SpaceItemKind.EjectedShip && placement.LauncherId == 0
            : type.GroupId == CleanupWreckGroup && placement.Kind == SpaceItemKind.ContainerOrWreck;
    }

    public async Task<IReadOnlyList<CleanupTarget>?> PreviewCleanupAsync(long ownerId, long shipId,
        long? dockedLocation, int system, PgSpaceItemStore spaceItems, CancellationToken cancellationToken = default)
    {
        if (ownerId <= 0 || shipId <= 0 || system <= 0 || spaceItems.Schema != spaceSchema ||
            await characters.GetAsync(ownerId, cancellationToken) is not { IsDeleted: false } character ||
            character.ShipId != shipId || character.SolarSystemId != system ||
            dockedLocation is { } dock && HangarLocationOf(character) != dock ||
            await items.GetAsync(shipId, cancellationToken) is not { } active || active.OwnerId != ownerId ||
            !CleanupLocation(active, dockedLocation, system))
            return null;

        var owned = (await items.OwnedByAsync(ownerId, cancellationToken)).Where(item =>
            item.Id != shipId && (item.Flag == InSpaceFlag && item.LocationId == system ||
                item.Flag == ItemFlags.Hangar && item.LocationId == dockedLocation)).ToArray();
        await statics.EnsureTypesAsync(owned.Select(item => item.TypeId), cancellationToken);
        var targets = new List<CleanupTarget>();
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        foreach (var item in owned.OrderBy(item => item.Id))
        {
            if (statics.Type(item.TypeId) is not { } type ||
                type.GroupId is not (CapsuleGroupId or CleanupWreckGroup)) continue;
            var placement = await spaceItems.GetAsync(connection, transaction, item.Id, cancellationToken);
            if (!CleanupEligible(item, ownerId, dockedLocation, system, placement) ||
                await characters.HasActiveShipAsync(connection, transaction, item.Id, cancellationToken) ||
                (await items.InContainerAsync(connection, transaction, item.Id, cancellationToken)).Count != 0)
                continue;
            targets.Add(new CleanupTarget(item.Id, item.TypeId, ownerId, item.LocationId, item.Flag, placement?.Kind));
        }
        return targets;
    }

    public async Task<IReadOnlyList<CleanupRemoval>?> ConfirmCleanupAsync(long ownerId, long shipId,
        long? dockedLocation, int system, PgSpaceItemStore spaceItems, IReadOnlyList<CleanupTarget> approved,
        CancellationToken cancellationToken = default)
    {
        if (ownerId <= 0 || shipId <= 0 || system <= 0 || spaceItems.Schema != spaceSchema ||
            approved.Count == 0 || approved.Any(target => target.OwnerId != ownerId || target.ItemId == shipId) ||
            approved.Select(target => target.ItemId).Distinct().Count() != approved.Count)
            return null;

        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, ownerId, cancellationToken);
        if (await characters.LockAndGetAsync(connection, transaction, ownerId, cancellationToken) is not { IsDeleted: false } character ||
            character.ShipId != shipId || character.SolarSystemId != system ||
            dockedLocation is { } dock && HangarLocationOf(character) != dock ||
            await items.LockAndGetAsync(connection, transaction, shipId, cancellationToken) is not { } active ||
            active.OwnerId != ownerId || !CleanupLocation(active, dockedLocation, system))
            return null;

        await statics.EnsureTypesAsync(approved.Select(target => target.TypeId), cancellationToken);
        var ordered = approved.OrderBy(target => target.ItemId).ToArray();
        foreach (var target in ordered)
        {
            if (await items.LockAndGetAsync(connection, transaction, target.ItemId, cancellationToken) is not { } item)
                return null;
            var placement = await spaceItems.GetAsync(connection, transaction, item.Id, cancellationToken, forUpdate: true);
            if (target != new CleanupTarget(item.Id, item.TypeId, item.OwnerId, item.LocationId, item.Flag, placement?.Kind) ||
                !CleanupEligible(item, ownerId, dockedLocation, system, placement) ||
                await characters.HasActiveShipAsync(connection, transaction, item.Id, cancellationToken) ||
                (await items.InContainerAsync(connection, transaction, item.Id, cancellationToken)).Count != 0)
                return null;
        }

        var removed = new List<CleanupRemoval>(ordered.Length);
        foreach (var target in ordered)
        {
            if (await RemoveContainerAsync(connection, transaction, target.ItemId, withContents: false, cancellationToken) is not { } original)
                return null;
            removed.Add(new CleanupRemoval(target, original));
            if (target.PlacementKind is not null &&
                !await spaceItems.RemoveAsync(connection, transaction, target.ItemId, cancellationToken))
                return null;
        }
        await transaction.CommitAsync(cancellationToken);
        return removed;
    }
}
