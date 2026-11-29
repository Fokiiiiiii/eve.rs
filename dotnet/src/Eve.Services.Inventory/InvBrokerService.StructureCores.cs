using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;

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

    private async Task<IReadOnlyList<Item>> DeedBayAsync(Context context, ServiceCall call)
    {
        var owner = CorporationIdOf(call.Session);
        if (owner <= 0 || StructureCores is null
            || await StructureCores.HullAsync(call.Session, context.ItemId, call.Cancellation) is not { OwnerId: var hullOwner }
            || hullOwner != owner)
            return [];

        var contents = await items.InLocationAsync(context.ItemId, owner, call.Cancellation);
        return [.. contents.Where(item => item.Flag == ItemFlags.StructureDeed)];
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
            throw MachoErrors.ThrowUserError("NoSpaceForThat");
        return StructureCores.InstallAsync(call.Session, context.ItemId, sourceId, itemIds, call.Cancellation);
    }
}
