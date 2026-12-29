using Eve.Calendar;
using Eve.Events;
using Eve.Marshal;
using Eve.Services;
using Eve.Structures;
using Npgsql;

namespace Eve.Host;

internal sealed class MoonExtractionCalendar(CalendarStore calendar, EventBus events, Func<long> now)
{
    private const string ChangedTopic = "moon.calendar_changed";
    private sealed record CalendarChanged(long CorporationId, MoonCalendarChange Change);

    internal async Task<long> SyncAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        MoonExtraction extraction, CancellationToken token)
    {
        var (id, change) = await calendar.SetMoonExtractionEventAsync(connection, transaction, extraction.ExtractionId,
            extraction.OwnerCorporationId, extraction.State == "completed" ? null : Py.FileTimeFromUnixMs(extraction.ChunkAvailableMs),
            Py.FileTimeFromUnixMs(now()), token);
        if (change is not null)
            await events.PublishInTransactionAsync(connection, transaction, ChangedTopic,
                new CalendarChanged(extraction.OwnerCorporationId, change), $"moon:{extraction.ExtractionId}", token);
        return id;
    }

    internal void Subscribe(CharacterSessions sessions) =>
        events.Subscribe("moon.calendar_notify", [ChangedTopic], (context, _) =>
        {
            var update = context.Event.Payload<CalendarChanged>()
                ?? throw new InvalidOperationException("Missing moon extraction calendar update.");
            context.AfterCommit(_ =>
            {
                var change = update.Change;
                var id = new PyLong(change.EventId);
                var owner = new PyLong(update.CorporationId);
                var title = new PyStr(CalendarStore.MoonExtractionEventTitle);
                var kind = new PyInt(CalendarStore.MoonExtractionAutoEventType);
                foreach (var session in sessions.OfCorporation(update.CorporationId))
                {
                    if (change.NewDateTime is not { } date)
                        session.SendNotification("OnRemoveCalendarEvent", "clientID", id, new PyLong(change.OldDateTime!.Value), PyBool.True);
                    else if (change.OldDateTime is { } oldDate)
                        session.SendNotification("OnEditCalendarEvent", "clientID", id, owner, new PyLong(oldDate), new PyLong(date),
                            PyNone.Instance, title, new PyInt(0), kind);
                    else
                        session.SendNotification("OnNewCalendarEvent", "clientID", id, owner, new PyLong(date),
                            PyNone.Instance, title, new PyInt(0), kind, PyBool.True);
                }
                return Task.CompletedTask;
            });
            return Task.CompletedTask;
        }, startAt: StartAt.Beginning);
}
