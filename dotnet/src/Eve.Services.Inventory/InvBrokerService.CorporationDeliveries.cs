using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Ships;
using Eve.Ships;

namespace Eve.Services.Inventory;

public sealed partial class InvBrokerService
{
    [Method("DeliverToCorpMember")]
    public async ValueTask<PyValue> DeliverToCorpMember(ServiceCall call)
    {
        var rawIds = call.Arg(2) switch { PyList list => list.Items, PyTuple tuple => tuple.Items, _ => [] };
        if (rawIds.Count == 0)
            return None;

        if (call.Session.CharacterId is not { } characterId
            || DockedLocationOf(call.Session) is not { } stationId
            || WireRead.Integer(call.Arg(0)) is not { } recipientId || recipientId <= 0
            || WireRead.Integer(call.Arg(1)) != stationId
            || WireRead.Integer(call.Arg(4)) is not { } ownerId
            || WireRead.Integer(call.Arg(5)) is not { } sourceFlag || sourceFlag is < 0 or > int.MaxValue)
            throw MachoErrors.ThrowUserError("CanOnlyDoInStations");

        var corporationId = call.Session.CorporationId;
        var flag = (int)sourceFlag;
        if (stations.Get(stationId) is null
            && (call.Session.GetInt("structureid") != stationId || flag != ItemFlags.CorpDeliveries))
            throw MachoErrors.ThrowUserError("CanOnlyDoInStations");
        if (corporationId <= 0 || ownerId != corporationId ||
            (!ItemFlags.IsCorporationHangar(flag) && flag != ItemFlags.CapsuleerDeliveries))
            throw OfficeAccessDenied();

        var mayTake = flag == ItemFlags.CapsuleerDeliveries
            ? await CapsuleerDeliveriesAccessAsync(characterId, corporationId, call.Cancellation)
            : await CorporationAccessAsync(characterId, corporationId, stationId, flag, CorporationHangarOperation.Take, call.Cancellation);
        if (!mayTake)
            throw OfficeAccessDenied();

        var office = ItemFlags.IsCorporationHangar(flag) ? await NpcOfficeAtAsync(call.Session, call.Cancellation) : null;
        if (flag is >= ItemFlags.CorpSAG1 and <= ItemFlags.CorpSAG7 && office is null)
            throw OfficeAccessDenied();

        var itemIds = rawIds.Select(WireRead.Integer).OfType<long>().Distinct().ToArray();
        var quantity = WireRead.Integer(call.Arg(3));
        if (itemIds.Length == 0 || itemIds.Any(id => id <= 0) || rawIds.Any(value => WireRead.Integer(value) is null)
            || call.Arg(3) is not PyNone && quantity is null
            || quantity is <= 0 || quantity is not null && itemIds.Length != 1)
            throw MachoErrors.ThrowUserError("FakeItemNotFound");

        var outcome = await ships.DeliverCorporationItemsAsync(characterId, corporationId, recipientId, stationId, flag,
            office?.OfficeId, office?.ItemId, itemIds, quantity, call.Cancellation);
        if (outcome is ShipRefused { Reason: ShipRefusal.DeliveryRecipientNotCorporationMember })
            throw MachoErrors.Notice("That character is not a member of your corporation.");
        if (outcome is not ShipChanged { Stacks: { } changes } moved)
            throw MachoErrors.ThrowUserError("FakeItemNotFound");

        await SendDockedMoveAsync(call.Session, characterId, moved, office);
        if (recipientId != characterId && characterSessions?.Of(recipientId) is { } recipient)
        {
            foreach (var change in changes.Where(change => change.After.OwnerId == recipientId))
                ShipNotifications.SendItemChange(recipient,
                    new ItemChanged(change.After, 0, change.After.Flag, 0), DogmaRow);
        }
        return PyBool.True;
    }

    [Method("DeliverToCorpHangar")]
    public async ValueTask<PyValue> DeliverToCorpHangar(ServiceCall call)
    {
        if (call.Session.CharacterId is not { } characterId
            || DockedLocationOf(call.Session) is not { } dockedStation
            || WireRead.Integer(call.Arg(0)) is not { } sourceLocation
            || WireRead.Integer(call.Arg(1)) != dockedStation
            || WireRead.Integer(call.Arg(4)) is not { } ownerId
            || WireRead.Integer(call.Arg(5)) is not { } destinationFlag
            || destinationFlag is < ItemFlags.CorpSAG1 or > ItemFlags.CorpSAG7)
            return None;

        var corporationId = call.Session.CorporationId;
        if (corporationId <= 0 || ownerId != characterId && ownerId != corporationId
            || hasCorporationOffice is null
            || !await hasCorporationOffice(corporationId, dockedStation, call.Cancellation))
            return None;
        if (!await CorporationAccessAsync(characterId, corporationId, dockedStation,
                (int)destinationFlag, CorporationHangarOperation.Deposit, call.Cancellation))
            throw OfficeAccessDenied();

        var rawIds = call.Arg(2) switch
        {
            PyList list => list.Items,
            PyTuple tuple => tuple.Items,
            _ => [],
        };
        if (rawIds.Count is 0 or > MaxGetItemsIds)
            return None;
        var itemIds = rawIds.Select(WireRead.Integer).ToArray();
        if (itemIds.Any(id => id is null or <= 0))
            return None;

        var office = ownerId == corporationId ? await NpcOfficeAtAsync(call.Session, call.Cancellation) : null;
        var fromOffice = office is not null && office.Matches(sourceLocation);
        var selected = new List<Item>(itemIds.Length);
        foreach (var itemId in itemIds.Select(id => id!.Value).Distinct())
        {
            if (await items.GetAsync(itemId, call.Cancellation) is not { } item || item.OwnerId != ownerId
                || (fromOffice ? !MatchesOfficeSource(item, office!) : item.LocationId != sourceLocation))
                throw MachoErrors.ThrowUserError("FakeItemNotFound");
            if (ownerId == corporationId && !(fromOffice
                ? await CanTakeFromOfficeAsync(characterId, item, office!, call.Cancellation)
                : await CanAccessCorporationItemAsync(call.Session, item, CorporationHangarOperation.Take, call.Cancellation)))
                throw OfficeAccessDenied();
            selected.Add(item);
        }

        var quantity = WireRead.Integer(call.Arg(3));
        if (quantity is <= 0 || quantity is { } count &&
                (selected.Count != 1 || count > selected[0].Quantity))
            return None;

        var boundId = $"N={MachoMessage.ProxyNodeId}:{BoundObjectIds.Next()}";
        _bound[boundId] = new Context(Kind.Hangar, dockedStation, call.Session.SessionId);
        try
        {
            var moved = 0;
            foreach (var item in selected)
            {
                var kwargs = new PyDict([
                    new(new PyStr("flag"), new PyInt((int)destinationFlag)),
                    new(new PyStr("qty"), quantity is { } requestedQty ? new PyLong(requestedQty) : PyNone.Instance),
                ]);
                var result = await Add(new ServiceCall
                {
                    Method = "Add",
                    Args = [InventoryWire.Id(item.Id), InventoryWire.Id(sourceLocation)],
                    Kwargs = kwargs,
                    Session = call.Session,
                    CallId = call.CallId,
                    BoundObjectId = boundId,
                    Cancellation = call.Cancellation,
                });
                if (result is not PyNone)
                    moved++;
                else if (fromOffice)
                    throw MachoErrors.ThrowUserError("FakeItemNotFound");
            }
            return moved > 0 ? PyBool.True : None;
        }
        finally
        {
            _bound.TryRemove(boundId, out _);
        }
    }
}
