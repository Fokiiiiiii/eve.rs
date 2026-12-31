using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Ships;
using Eve.Ships;

namespace Eve.Services.Inventory;

public interface IStructureCoreInventory
{
    ValueTask<Item?> HullAsync(ClientSession session, long structureId, CancellationToken cancellationToken);

    ValueTask<long?> InstallAsync(ClientSession session, long structureId, long sourceId,
        IReadOnlyList<long> itemIds, CancellationToken cancellationToken);
}

public sealed partial class InvBrokerService
{
    public IStructureCoreInventory? StructureCores { get; init; }

    private static bool IsStructureBayFlag(int flag) =>
        CharacterShips.IsDockedStructureStorageFlag(flag) || flag == ItemFlags.StructureDeed
        || Eve.Fitting.Slots.IsSlotFlag(flag) || FighterTubes.IsTube(flag);

    private async ValueTask<Item?> OwnedStructureHullAsync(ClientSession session, long structureId, CancellationToken token)
    {
        var owner = CorporationIdOf(session);
        if (owner <= 0 || DockedLocationOf(session) != structureId || session.GetInt("structureid") != structureId
            || StructureCores is null || await StructureCores.HullAsync(session, structureId, token) is not { } hull
            || hull.Id != structureId || hull.OwnerId != owner)
            return null;
        return hull;
    }

    private async Task<IReadOnlyList<Item>> StructureBayContentsAsync(ClientSession session, long structureId, CancellationToken token)
    {
        if (await OwnedStructureHullAsync(session, structureId, token) is not { } hull)
            return [];
        return await StructureBayContentsAsync(hull, null, token);
    }

    private async Task<IReadOnlyList<Item>> StructureBayContentsAsync(Item hull, int? flag, CancellationToken token)
    {
        var contents = await items.InLocationAsync(hull.Id, hull.OwnerId, token);
        return [.. contents.Where(item => flag is { } requested ? item.Flag == requested : IsStructureBayFlag(item.Flag))];
    }

    private async Task<double> StructureBayCapacityAsync(Item hull, int flag, CancellationToken token)
    {
        if (flag != CharacterShips.FighterBayFlag)
            return HangarCapacity;
        await statics.EnsureTypesAsync([hull.TypeId], token);
        return CharacterShips.StructureFighterBayCapacity(statics, hull.TypeId);
    }

    private async ValueTask<Item?> StructureMoveHullAsync(ServiceCall call, Item source, long? destination)
    {
        if (destination is { } id)
            return await OwnedStructureHullAsync(call.Session, id, call.Cancellation);
        return source.LocationId == call.Session.GetInt("structureid") && source.OwnerId == CorporationIdOf(call.Session)
            && CharacterShips.IsDockedStructureStorageFlag(source.Flag)
            ? await OwnedStructureHullAsync(call.Session, source.LocationId, call.Cancellation)
            : null;
    }

    private static bool IsStructureBaySource(Item item, Item? hull) =>
        hull is not null && item.LocationId == hull.Id && item.OwnerId == hull.OwnerId
        && CharacterShips.IsDockedStructureStorageFlag(item.Flag);

    private static MachoWrappedException StructureBayAccessDenied() =>
        MachoErrors.ThrowUserError("CrpAccessDenied",
            ("reason", Py.Tuple(new PyInt(101), new PyStr("UI/Corporations/AccessRestrictions/InsufficientRoles"))));

    private void NotifyStructureBayMove(ClientSession actor, Item? hull, ShipChanged changed)
    {
        if (hull is null || characterSessions is null)
            return;
        var observers = characterSessions.InStructure(hull.Id)
            .Where(session => session != actor && DockedLocationOf(session) == hull.Id && CorporationIdOf(session) == hull.OwnerId)
            .ToArray();
        if (observers.Length == 0)
            return;
        var changes = (changed.Stacks ?? []).Concat(changed.Items.Select(move =>
            new ItemChanged(move.After, move.PreviousLocationId, move.PreviousFlag, move.After.Quantity, move.PreviousOwnerId)));
        foreach (var change in changes)
        {
            var wasInBay = change.PreviousLocationId == hull.Id && CharacterShips.IsDockedStructureStorageFlag(change.PreviousFlag)
                && (change.PreviousOwnerId ?? change.After.OwnerId) == hull.OwnerId;
            var isInBay = IsStructureBaySource(change.After, hull);
            if (!wasInBay && !isInBay)
                continue;
            var projected = wasInBay && isInBay ? change : wasInBay
                ? new ItemChanged(change.After with
                {
                    OwnerId = hull.OwnerId, LocationId = CharacterShips.JunkLocation, Flag = change.PreviousFlag,
                }, hull.Id, change.PreviousFlag, change.PreviousQuantity, hull.OwnerId)
                : new ItemChanged(change.After, 0, change.After.Flag, 0, hull.OwnerId);
            foreach (var observer in observers)
                ShipNotifications.SendItemChange(observer, projected, DogmaRow);
        }
    }

    private async ValueTask RejectDeedRemovalAsync(ServiceCall call, long sourceId, IReadOnlyList<long> itemIds)
    {
        if (StructureCores is not null && call.Session.GetInt("structureid") == sourceId
            && (await items.GetManyAsync(itemIds, call.Cancellation)).Any(item => item.LocationId == sourceId && item.Flag == ItemFlags.StructureDeed))
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("Installed Quantum Cores cannot be moved from a structure.")));
    }

    private ValueTask<long?> InstallCoreAsync(ServiceCall call, Context context, long sourceId, IReadOnlyList<long> itemIds)
    {
        if (StructureCores is null || context.Kind is not (Kind.Hangar or Kind.Structure))
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("A Quantum Core cannot be installed here.")));
        return StructureCores.InstallAsync(call.Session, context.ItemId, sourceId, itemIds, call.Cancellation);
    }
}
