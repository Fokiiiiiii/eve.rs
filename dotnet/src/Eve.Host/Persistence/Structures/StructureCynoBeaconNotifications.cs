using Eve.Events;
using Eve.Services;
using Eve.Structures;

namespace Eve.Host;

/// <summary>Refreshes corporation services and the local beacon directory after a service change.</summary>
internal static class StructureCynoBeaconNotifications
{
    private const string SubscriberName = "structure-cyno-beacon-directory";

    public static void Subscribe(EventBus events, StructureStore store, CharacterSessions sessions)
    {
        events.Subscribe(SubscriberName, [StructureTimers.ServiceChangedTopic], async (context, cancellationToken) =>
        {
            var change = context.Event.Payload<StructureServiceChanged>()!;
            var affected = new HashSet<ClientSession>();
            if (change.ServiceId is StructureServiceIds.CynoBeacon or StructureServiceIds.CynoJammer)
                affected.UnionWith(sessions.InSpace(change.SolarSystemId));
            if (await store.GetAsync(context.Connection, context.Transaction, change.StructureId, false, cancellationToken) is { OwnerCorporationId: > 0 } record)
            {
                foreach (var session in sessions.OfCorporation(record.OwnerCorporationId))
                    affected.Add(session);
            }
            foreach (var session in affected)
                session.SendNotification("OnCorporationStructuresUpdated", "*corpid&corprole");
        });
    }
}
