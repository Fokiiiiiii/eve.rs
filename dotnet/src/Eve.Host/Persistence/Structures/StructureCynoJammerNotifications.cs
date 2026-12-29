using Eve.Events;
using Eve.Marshal;
using Eve.Services;
using Eve.Structures;
using Npgsql;

namespace Eve.Host.Persistence.Structures;

/// <summary>

/// with the system and the state GetCynoJammerState answers (the warm-up FILETIME, 0 once it runs, or None without a jammer).
/// </summary>
internal sealed class StructureCynoJammerNotifications(
    Func<NpgsqlConnection, NpgsqlTransaction?, long, CancellationToken, Task<long?>> jammerState,
    CharacterSessions sessions,
    Func<NpgsqlConnection, NpgsqlTransaction?, long, CancellationToken, Task<long?>> jammerServiceState)
{
    public const string Subscriber = "structure.cyno_jammer_notice";

    public void Subscribe(EventBus events) => events.Subscribe(Subscriber,
        [StructureTimers.ServiceChangedTopic, PersistenceSovHubGateway.CynoSuppressionChangedTopic], async (context, cancellation) =>
    {
        long solarSystemId;
        long? state;
        if (context.Event.Topic == StructureTimers.ServiceChangedTopic)
        {
            var change = context.Event.Payload<StructureServiceChanged>()!;
            if (change.ServiceId != StructureServiceIds.CynoJammer)
                return;
            solarSystemId = change.SolarSystemId;
            state = await jammerState(context.Connection, context.Transaction, solarSystemId, cancellation);
        }
        else
        {
            var change = context.Event.Payload<PersistenceSovHubGateway.CynoSuppressionChanged>()!;
            solarSystemId = change.SolarSystemId;
            var serviceState = await jammerServiceState(context.Connection, context.Transaction, solarSystemId, cancellation);
            if (serviceState is null)
                return;
            state = change.Online ? serviceState : null;
        }
        foreach (var session in sessions.InSpace(solarSystemId))
            session.SendNotification("OnCynoJammerChanged", "solarsystemid2", new PyLong(solarSystemId), state is { } value ? new PyLong(value) : PyNone.Instance);
    });
}
