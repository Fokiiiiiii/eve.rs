using Eve.Inventory;
using Eve.Services;
using Eve.Services.Inventory;
using Eve.Ships;
using Eve.Space;

namespace Eve.Services.Planets;

public sealed partial class PlanetMgrService : IOrbitalConstruction
{
    public async Task<Item?> OpenMaterialBayAsync(ClientSession session, long gantryId, CancellationToken token)
    {
        if (simulation is null || session.DockedLocationId is not null || session.CharacterId is not { } character ||
            session.GetInt("corpid") is not { } corporation || corporation <= 0 || session.GetInt("shipid") is not { } ship || ship <= 0 ||
            (session.GetInt("solarsystemid2") ?? session.GetInt("solarsystemid")) is not { } system ||
            await items.GetAsync(gantryId, token) is not { TypeId: CustomsOfficeGantryTypeId, Flag: ItemFlags.InSpace } gantry ||
            gantry.LocationId != system || gantry.OwnerId != corporation ||
            canManageCustomsOffice is null || !await canManageCustomsOffice(character, corporation, token))
            return null;
        var measured = await simulation.CommandAsync((ulong)session.SessionId, SimCommands.Measure, [gantryId, ship], token);
        return measured.Accepted && measured.Distance is >= 0 and <= 2500 ? gantry : null;
    }

    public async Task<IReadOnlyList<long>> LoadMaterialsAsync(ClientSession session, long gantryId, long ship,
        IReadOnlyList<long> materialIds, long? quantity, CancellationToken token)
    {
        if (dogma is null || session.GetInt("shipid") != ship || session.CharacterId is not { } character ||
            await OpenMaterialBayAsync(session, gantryId, token) is not { } open)
            return [];

        await using var connection = await source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        if (await items.LockAndGetAsync(connection, transaction, gantryId, token) != open ||
            await store.LockOrbitalStateAsync(connection, transaction, gantryId, token) is not
                { State: OrbitalUnanchored or OrbitalAnchoring or OrbitalAnchored })
            return [];

        await dogma.EnsureTypesAsync([open.TypeId], token);
        if (dogma.Type(open.TypeId) is not { } gantryType) return [];
        var requirements = await ReadOrbitalUpgradeMaterialsAsync(connection, transaction, gantryType, token);
        var materialTypes = requirements.Select(row => row.TypeId).ToHashSet();
        var capacity = TypeAttributeValue(gantryType, "specialMaterialBayCapacity") ?? 0;
        var existing = (await items.InContainerAsync(connection, transaction, gantryId, token))
            .Where(row => row.Flag == ItemFlags.SpecializedMaterialBay).ToArray();
        await dogma.EnsureTypesAsync(existing.Select(row => row.TypeId).Distinct(), token);
        var volumeAttribute = dogma.AttributeId("volume");
        double Volume(Item row) => dogma.Type(row.TypeId) is { } type
            ? ItemVolumes.Of(row, type.GroupId,
                volumeAttribute is { } attribute ? type.Attributes.GetValueOrDefault(attribute) : 0, type.PackagedVolume)
            : double.PositiveInfinity;
        var used = existing.Sum(Volume);

        var moves = new List<(Item Item, long Quantity)>();
        foreach (var id in materialIds.Order())
        {
            if (await items.LockAndGetAsync(connection, transaction, id, token) is not { } row ||
                row.OwnerId != character || row.LocationId != ship || !CharacterShips.IsShipHoldFlag(row.Flag) ||
                !materialTypes.Contains(row.TypeId))
                return [];
            var moving = quantity ?? row.Quantity;
            if (moving <= 0 || moving > row.Quantity || row.Singleton && moving != 1)
                return [];
            used += Volume(row with { Quantity = moving });
            moves.Add((row, moving));
        }
        if (moves.Count == 0 || used > capacity)
            return [];

        var changes = new List<ItemChanged>();
        var movedIds = new List<long>();
        foreach (var (row, moving) in moves)
        {
            Item moved;
            if (row.Singleton)
            {
                await items.MoveAsync(connection, transaction, row.Id, gantryId, ItemFlags.SpecializedMaterialBay, token);
                moved = row with { LocationId = gantryId, Flag = ItemFlags.SpecializedMaterialBay };
            }
            else
            {
                moved = await items.MoveStackAsync(connection, transaction, row, moving, row.OwnerId, gantryId,
                    ItemFlags.SpecializedMaterialBay, token);
            }
            if (moved.Id == row.Id)
                changes.Add(new ItemChanged(moved, ship, row.Flag, row.Quantity));
            else
            {
                changes.Add(new ItemChanged(row with { Quantity = row.Quantity - moving }, ship, row.Flag, row.Quantity));
                changes.Add(new ItemChanged(moved, 0, moved.Flag, 0));
            }
            movedIds.Add(moved.Id);
        }
        await transaction.CommitAsync(token);
        await NotifyCustomsItemsAsync(session, changes, planetaryTransfer: false);
        return movedIds;
    }
}
