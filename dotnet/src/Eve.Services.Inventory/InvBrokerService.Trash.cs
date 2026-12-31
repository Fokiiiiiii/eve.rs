using Eve.Inventory;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Ships;
using Eve.Ships;

namespace Eve.Services.Inventory;

public sealed partial class InvBrokerService
{
    public Func<int, CancellationToken, ValueTask<bool>>? CanTrashTypeAsync { get; set; }

    [Method("TrashItems")]
    public ValueTask<PyValue> TrashItems(ServiceCall call) => WithSecureMoveAsync(call, TrashItemsCoreAsync);

    private async ValueTask<PyValue> TrashItemsCoreAsync(ServiceCall call)
    {
        static PyList Refusals(int count) => new(Enumerable.Repeat<PyValue>(new PyStr("CannotTrashItem"), count).ToArray());

        IReadOnlyList<PyValue>? selection = call.Arg(0) switch
        {
            PyList list => list.Items,
            PyTuple tuple => tuple.Items,
            _ => null,
        };
        if (selection is null) return Refusals(1);
        if (selection.Count == 0) return None;
        var ids = new HashSet<long>();
        foreach (var value in selection)
        {
            if (WireRead.Integer(value) is not { } id || id <= 0) return Refusals(1);
            ids.Add(id);
        }

        var session = call.Session;
        if (session.CharacterId is not { } character || WireRead.Integer(call.Arg(1)) is not { } requested || requested <= 0)
            return Refusals(ids.Count);

        space?.RequirePublicMoveSettled(session);
        var docked = DockedLocationOf(session);
        var corporation = session.CorporationId;
        NpcCorporationOffice? office = null;
        async ValueTask<bool> CanTrashCorporationItem(Item item, CancellationToken token)
        {
            if (docked is not { } at || item.OwnerId != corporation || item.Flag is < ItemFlags.CorpSAG1 or > ItemFlags.CorpSAG7)
                return false;
            office ??= await OfficeAtAsync(session, token);
            if (office is null || office.StationId != docked || !MatchesOfficeSource(item, office)
                || requested != docked && !office.Matches(requested))
                return false;
            return await CorporationAccessAsync(character, corporation, at, item.Flag,
                CorporationHangarOperation.Trash, token);
        }

        async ValueTask<bool> IsDockableLocation(long location, CancellationToken token) =>
            stations.Get(location) is not null || await GlobalAssetStructureAsync(location, token) is not null;

        var (changes, refused) = await ships.TrashItemsAsync(character, docked, requested, [.. ids],
            IsDockableLocation, CanTrashCorporationItem, CanTrashTypeAsync, call.Cancellation);
        if (refused != 0) return Refusals(refused);

        foreach (var change in changes)
        {
            var projected = office is not null ? ProjectOfficeChange(change, office) : change;
            ShipNotifications.SendItemChange(session, projected, DogmaRow);
        }
        await NotifyCorporationHangarObserversAsync(changes, session);
        return None;
    }
}
