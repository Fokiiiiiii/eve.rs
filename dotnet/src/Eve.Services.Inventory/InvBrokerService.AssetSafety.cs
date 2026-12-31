using Eve.Inventory;
using Eve.Marshal;
using Eve.Services.Ships;
using Eve.Ships;

namespace Eve.Services.Inventory;

public interface IAssetSafetyInventory
{
    Task<bool> CanOpenAsync(ClientSession session, Item marker, CancellationToken cancellationToken);
    Task<ShipChanged> RecoverAsync(ServiceCall call, long wrapId, long sourceId, IReadOnlyList<long> ids,
        long? quantity, long destinationId, int destinationFlag, long destinationOwner,
        Func<IReadOnlyList<Item>, CancellationToken, Task>? validateCapacity);
}

public sealed partial class InvBrokerService
{
    public Func<ServiceCall, long, IReadOnlySet<long>?, Task<decimal?>>? AssetSafetySelectionPriceAsync { get; set; }

    public const int AssetSafetyWrapTypeId = 60;

    public IAssetSafetyInventory? AssetSafety { get; set; }

    [Method("GetPriceForItems")]
    public async ValueTask<PyValue> GetPriceForItems(ServiceCall call)
    {
        var ids = call.Arg(0) switch { PyList list => list.Items, PyTuple tuple => tuple.Items, _ => [] };
        var selected = ids.Select(WireRead.Integer).OfType<long>().ToHashSet();
        if (ContextOf(call) is not { Kind: Kind.AssetSafetyWrap } wrap
            || selected.Count == 0 || ids.Any(id => WireRead.Integer(id) is not > 0)
            || AssetSafetySelectionPriceAsync is not { } price
            || await price(call, wrap.ItemId, selected) is not { } fee)
            throw MachoErrors.ThrowUserError("FakeItemNotFound");
        return Py.Number((double)fee);
    }

    public void NotifyAssetSafetyWrap(ClientSession session, ItemChanged change) =>
        ShipNotifications.SendItemChange(session, change, DogmaRow);

    private async Task<Item?> FindSafetyWrapAsync(long sourceId, CancellationToken cancellationToken)
    {
        var seen = new HashSet<long>();
        for (var current = sourceId; current > 0 && seen.Add(current);)
        {
            if (await items.GetAsync(current, cancellationToken) is not { } item)
                break;
            if (item is { TypeId: AssetSafetyWrapTypeId, Flag: ItemFlags.AssetSafety })
                return item;
            current = item.LocationId;
        }
        return null;
    }

    private async Task<PyValue?> RecoverAssetSafetyAsync(ServiceCall call, Context destination, long sourceId,
        IReadOnlyList<long> ids, long? quantity, int? flag, bool bulk)
    {
        if (AssetSafety is not { } safety || DockedLocationOf(call.Session) is not { } docked
            || call.Session.CharacterId is not { } character || sourceId == docked || sourceId == call.Session.GetInt("shipid")
            || await FindSafetyWrapAsync(sourceId, call.Cancellation) is not { } wrap)
            return null;

        if (docked != wrap.LocationId || !await safety.CanOpenAsync(call.Session, wrap, call.Cancellation))
            throw MachoErrors.ThrowUserError("FakeItemNotFound");

        var locationId = destination.ItemId;
        var ownerId = character;
        NpcCorporationOffice? office = null;
        Func<IReadOnlyList<Item>, CancellationToken, Task>? validateCapacity = null;
        var outputFlag = flag ?? (destination.Kind == Kind.Ship ? ItemFlags.Cargo : ItemFlags.Hangar);

        switch (destination.Kind)
        {
            case Kind.Hangar when locationId == docked && outputFlag == ItemFlags.Hangar:
                break;
            case Kind.Hangar when locationId == docked && ItemFlags.IsCorporationHangar(outputFlag):
                ownerId = call.Session.CorporationId;
                if (ownerId <= 0 || !await CorporationAccessAsync(character, ownerId, docked, outputFlag,
                        CorporationHangarOperation.Deposit, call.Cancellation))
                    throw OfficeAccessDenied();
                break;
            case Kind.CorporationOffice:
                office = await RequireOfficeDestinationAsync(destination, call, flag);
                locationId = office.StationId;
                ownerId = office.CorporationId;
                break;
            case Kind.Ship when locationId == call.Session.GetInt("shipid") && outputFlag == ItemFlags.Cargo:
                validateCapacity = async (moved, ct) =>
                {
                    if (await ships.RoomAsync(character, locationId, ItemFlags.Cargo, ct) is not { } room)
                        throw MachoErrors.ThrowUserError("FakeItemNotFound");
                    await CheckRecoveryCapacityAsync(moved, room.Capacity - room.Used, ShipRefusal.NotEnoughCargoSpace, ct);
                };
                break;
            case Kind.Container when flag is null or CharacterShips.ContainerFlag:
                outputFlag = CharacterShips.ContainerFlag;
                validateCapacity = async (moved, ct) =>
                {
                    if (!await ships.IsOwnedDockedContainerAsync(locationId, character, docked, ct)
                        || await ships.ContainerRoomAsync(locationId, ct) is not { } room)
                        throw MachoErrors.ThrowUserError("FakeItemNotFound");
                    await statics.EnsureTypesAsync(moved.Select(item => item.TypeId).Distinct(), ct);
                    if (moved.Any(item => statics.Type(item.TypeId) is { } type && ships.IsCargoContainerType(type)))
                        throw ShipErrors.Of(new ShipRefused(ShipRefusal.ContainerNesting), statics);
                    await CheckRecoveryCapacityAsync(moved, room.Capacity - room.Used, ShipRefusal.NoSpaceForThat, ct);
                };
                break;
            default:
                throw MachoErrors.ThrowUserError("FakeItemNotFound");
        }
        var changed = await safety.RecoverAsync(call, wrap.Id, sourceId, ids, quantity, locationId, outputFlag,
            ownerId, validateCapacity);
        if (changed.Stacks is { Count: > 0 } changes)
            await statics.EnsureTypesAsync(changes.Select(change => change.After.TypeId).Distinct().ToArray(), call.Cancellation);
        await SendDockedMoveAsync(call.Session, character, changed, office);
        return bulk ? PyBool.True : InventoryWire.Id(changed.ItemId);
    }

    private async Task CheckRecoveryCapacityAsync(IReadOnlyList<Item> itemsToMove, double free, ShipRefusal reason,
        CancellationToken cancellationToken)
    {
        var volume = await ships.VolumeOfAsync(itemsToMove, cancellationToken);
        if (volume > Math.Max(0, free) + 1e-7)
            throw ShipErrors.Of(new ShipRefused(reason, ModuleTypeId: itemsToMove[0].TypeId, Available: free, Volume: volume), statics);
    }
}
