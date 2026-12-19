using Eve.Services;
using Eve.Inventory;
using Eve.Services.Core;
using Eve.Marshal;

namespace Eve.Host;

internal static class IndustryJobClientNotifications
{
    internal const long ViewCorporationJobsRoles = 1024L | 1125899906842624L | 2251799813685248L;

    internal static async Task SendInventoryChangesAsync(CharacterSessions characterSessions,
        IndustryJobChangedEvent change, IReadOnlyDictionary<int, ItemType> types,
        Func<long, long, long, CancellationToken, ValueTask<IReadOnlyList<IndustryJobLocation>>> readLocations,
        CancellationToken cancellationToken)
    {
        if (change.InventoryChanges is not { Length: > 0 } inventoryChanges)
            return;

        if (characterSessions.Of(change.OwnerId) is { } owner)
        {
            foreach (var inventoryChange in inventoryChanges)
                if (types.TryGetValue(inventoryChange.After.TypeId, out var type))
                    SendInventoryChange(owner, inventoryChange, type);
            return;
        }

        if (change.FacilityId is not { } facilityId)
            return;
        foreach (var member in characterSessions.OfCorporation(change.OwnerId))
        {
            if (member.CharacterId is not { } characterId || member.DockedLocationId != facilityId)
                continue;
            var locations = await readLocations(facilityId, change.OwnerId, characterId, cancellationToken);
            if (characterSessions.Of(characterId) != member || member.DockedLocationId != facilityId ||
                member.GetInt("corpid") != change.OwnerId)
                continue;

            foreach (var inventoryChange in inventoryChanges)
            {
                if (!types.TryGetValue(inventoryChange.After.TypeId, out var type) ||
                    VisibleLocation(inventoryChange, locations) is not { } location)
                    continue;
                SendInventoryChange(member, inventoryChange, type, location.LocationId);
            }
        }
    }

    internal static async Task SendOutputsAsync(CharacterSessions characterSessions, IndustryJobChangedEvent change,
        IReadOnlyList<ItemRow> rows,
        Func<long, long, long, CancellationToken, ValueTask<IReadOnlyList<IndustryJobLocation>>> readLocations,
        CancellationToken cancellationToken)
    {
        if (rows.Count == 0) return;
        if (characterSessions.Of(change.OwnerId) is { } owner)
        {
            SendOutputRows(owner, rows);
            return;
        }
        if (change.FacilityId is not { } facilityId) return;
        foreach (var member in characterSessions.OfCorporation(change.OwnerId))
        {
            if (member.CharacterId is not { } characterId || member.DockedLocationId != facilityId) continue;
            var locations = await readLocations(facilityId, change.OwnerId, characterId, cancellationToken);
            if (characterSessions.Of(characterId) != member || member.DockedLocationId != facilityId ||
                member.GetInt("corpid") != change.OwnerId)
                continue;
            var visibleRows = new List<ItemRow>();
            foreach (var row in rows)
            {
                var location = locations.FirstOrDefault(location => location.CanView && location.OwnerId == row.OwnerId &&
                    location.EffectiveInventoryLocationId == row.LocationId && location.EffectiveInventoryFlagId == row.Flag);
                if (location is not null) visibleRows.Add(row with { LocationId = location.LocationId });
            }
            SendOutputRows(member, visibleRows);
        }
    }

    private static void SendOutputRows(ClientSession session, IEnumerable<ItemRow> rows)
    {
        var packed = rows.Select(row => InventoryWire.PackedRow(row)).ToArray();
        if (packed.Length == 0) return;
        var previous = new PyDict([
            new(new PyInt(3), new PyInt(0)),
            new(new PyInt(9), new PyInt(0)),
        ]);
        session.SendNotification("OnItemsChanged", "charid", new PyList(packed), previous, PyNone.Instance);
    }

    private static IndustryJobLocation? VisibleLocation(IndustryJobInventoryChange change,
        IReadOnlyList<IndustryJobLocation> locations)
    {
        var item = change.Before ?? change.After;
        if (item.OwnerId <= 0 || item.LocationId <= 0)
            return null;
        return locations.FirstOrDefault(location => location.CanView && location.OwnerId == item.OwnerId &&
            location.EffectiveInventoryLocationId == item.LocationId &&
            location.EffectiveInventoryFlagId == item.Flag);
    }

    private static void SendInventoryChange(ClientSession session, IndustryJobInventoryChange change,
        ItemType type, long? visibleLocationId = null)
    {
        var after = change.After;
        var before = change.Before;
        var currentLocationId = after.OwnerId > 0 && visibleLocationId is { } visible
            ? visible
            : after.LocationId;
        var previousLocationId = before is null
            ? 0
            : visibleLocationId ?? before.LocationId;
        var differences = new List<KeyValuePair<PyValue, PyValue>>();
        if (before is not null)
        {
            if (before.OwnerId != after.OwnerId)
                differences.Add(new(new PyInt(2), InventoryWire.Id(before.OwnerId)));
            if (previousLocationId != currentLocationId)
                differences.Add(new(new PyInt(3), InventoryWire.Id(previousLocationId)));
            if (before.Flag != after.Flag)
                differences.Add(new(new PyInt(4), new PyInt(before.Flag)));
            if (before.Quantity >= 0 && after.Quantity >= 0 && before.Quantity != after.Quantity)
                differences.Add(new(new PyInt(9), InventoryWire.Id(before.Quantity)));
        }

        session.SendNotification("OnItemChange", "clientID",
            InventoryWire.PackedRow(new ItemRow(after.ItemId, after.TypeId, after.OwnerId, currentLocationId,
                after.Flag, after.Quantity, type.GroupId, type.CategoryId)),
            new PyDict(differences), PyNone.Instance);
    }

    internal static void Send(CharacterSessions characterSessions, IndustryJobChangedEvent change)
    {
        foreach (var session in Recipients(characterSessions, change))
            SendJob(session, change);
    }

    internal static void SendFacilityChange(CharacterSessions characterSessions, IndustryReadyJobs.FacilityJobsChanged change)
    {
        var refreshed = new HashSet<ClientSession>();
        foreach (var job in change.Jobs)
            foreach (var session in Recipients(characterSessions, job))
            {
                // The status notice carries no dates. Refresh the facility to reload the saved dates.
                if (refreshed.Add(session))
                    session.SendNotification("OnFacilitiesUpdated", "clientID", new PyList([new PyLong(change.FacilityId)]));
                SendJob(session, job);
            }
    }

    private static HashSet<ClientSession> Recipients(CharacterSessions characterSessions, IndustryJobChangedEvent change)
    {
        var recipients = new HashSet<ClientSession>();
        foreach (var characterId in new[] { change.OwnerId, change.InstallerId }.Distinct())
            if (characterSessions.Of(characterId) is { } owned)
                recipients.Add(owned);
        foreach (var member in characterSessions.OfCorporation(change.OwnerId))
            if (((member.GetInt("corprole") ?? 0) & ViewCorporationJobsRoles) != 0)
                recipients.Add(member);

        return recipients;
    }

    private static void SendJob(ClientSession session, IndustryJobChangedEvent change)
    {
        if (change.BlueprintsChanged)
            session.SendNotification("OnBlueprintsUpdated", "charid", new PyInt(change.OwnerId));
        session.SendNotification(
            "OnIndustryJob", "charid",
            new PyInt(change.JobId), new PyInt(change.OwnerId), new PyInt(change.BlueprintId),
            new PyInt(change.InstallerId), new PyInt(change.Status),
            change.SuccessfulRuns is { } runs ? new PyInt(runs) : PyNone.Instance);
    }
}
