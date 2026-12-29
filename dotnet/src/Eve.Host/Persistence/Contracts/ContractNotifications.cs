using Eve.Events;
using Eve.Inventory;
using Eve.Marshal;
using Eve.Services;

namespace Eve.Host.Persistence;

internal sealed class ContractNotifications(CharacterSessions sessions, ItemTypeCatalog? types = null)
{
    internal const string Topic = "contracts.client_notification";
    internal const string SplitTopic = "contracts.inventory_split";
    internal sealed record SplitPayload(long CharacterId, Eve.Ships.ItemChanged[] Changes);

    internal sealed record Payload(string Name, long ContractId, long CharacterId, long CorporationId, long AllianceId,
        ItemChange? Inventory = null);

    internal sealed record ItemChange(long ItemId, int TypeId, long OwnerId, long LocationId, int Flag, long Quantity,
        long PreviousOwnerId, long PreviousLocationId, int PreviousFlag, long PreviousQuantity);

    public void Subscribe(EventBus events) => events.Subscribe(
        "contracts.client_notifications",
        [Topic],
        async (context, cancellationToken) =>
        {
            var payload = context.Event.Payload<Payload>()
                ?? throw new InvalidOperationException("Contract notification event has no payload.");
            if (string.IsNullOrWhiteSpace(payload.Name) || payload.ContractId <= 0 ||
                payload.CharacterId < 0 || payload.CorporationId < 0 || payload.AllianceId < 0 ||
                (payload.CharacterId > 0 ? 1 : 0) + (payload.CorporationId > 0 ? 1 : 0) + (payload.AllianceId > 0 ? 1 : 0) != 1)
                throw new InvalidOperationException("Contract notification event has invalid recipients or content.");

            PyValue[] args;
            if (payload.Inventory is { } item)
            {
                var type = types is null ? null : await types.GetAsync(item.TypeId, cancellationToken);
                if (type is null)
                    return;
                var changes = new List<KeyValuePair<PyValue, PyValue>>();
                if (item.PreviousOwnerId != item.OwnerId)
                    changes.Add(new(new PyInt(2), InventoryWire.Id(item.PreviousOwnerId)));
                if (item.PreviousLocationId != item.LocationId)
                    changes.Add(new(new PyInt(3), InventoryWire.Id(item.PreviousLocationId)));
                if (item.PreviousFlag != item.Flag)
                    changes.Add(new(new PyInt(4), new PyInt(item.PreviousFlag)));
                if (item.PreviousQuantity != item.Quantity)
                    changes.Add(new(new PyInt(9), InventoryWire.Id(item.PreviousQuantity)));
                args = [InventoryWire.PackedRow(new ItemRow(item.ItemId, item.TypeId, item.OwnerId, item.LocationId,
                    item.Flag, item.Quantity, type.GroupId, type.CategoryId)), new PyDict(changes), PyNone.Instance];
            }
            else
                args = payload.Name == "OnContractCreated" ? [] : [new PyLong(payload.ContractId)];

            context.AfterCommit(_ =>
            {
                foreach (var recipient in Recipients(payload, sessions))
                    recipient.SendNotification(payload.Name, "clientID", args);
                return Task.CompletedTask;
            });
        });

    public void SubscribeSplit(EventBus events, Eve.Services.Inventory.InvBrokerService inventory) => events.Subscribe(
        "contracts.inventory_splits", [SplitTopic], (context, _) =>
        {
            var payload = context.Event.Payload<SplitPayload>()
                ?? throw new InvalidOperationException("Contract split event has no payload.");
            if (payload.CharacterId <= 0 || payload.Changes is not { Length: 2 })
                throw new InvalidOperationException("Contract split event is invalid.");
            context.AfterCommit(_ => inventory.NotifyContractSplitAsync(payload.CharacterId, payload.Changes));
            return Task.CompletedTask;
        });

    internal static IReadOnlyList<ClientSession> Recipients(Payload payload, CharacterSessions sessions) =>
        payload.CorporationId > 0
            ? sessions.OfCorporation(payload.CorporationId)
            : payload.AllianceId > 0
                ? sessions.All().Where(session => session.GetInt("allianceid") == payload.AllianceId).ToArray()
                : sessions.Of(payload.CharacterId) is { } session ? [session] : [];
}
