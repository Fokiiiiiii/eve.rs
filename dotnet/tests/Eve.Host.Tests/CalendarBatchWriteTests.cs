using Eve.Calendar;
using Eve.Data;
using Npgsql;

namespace Eve.Host.Tests;

public sealed class CalendarBatchWriteTests
{
    private const long CreatorId = 90_800_001;

    [PgFact]
    public async Task Monthly_global_events_are_visible_to_every_pilot_and_keep_their_ids_after_reopening()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        await CalendarStore.MigrateAsync(source);
        var first = new CalendarStore(source);
        var second = new CalendarStore(source);
        var year = DateTime.UtcNow.Year + 1;

        await Task.WhenAll(first.EnsureMonthlyGlobalEventsAsync(), second.EnsureMonthlyGlobalEventsAsync());
        var reopened = new CalendarStore(source);
        for (var month = 1; month <= 12; month++)
        {
            var events = await first.ListMonthAsync(CreatorId, 0, 0, month, year);
            var recurring = Assert.Single(events, row => row.OwnerId == 1 && row.Title == "Make a wish");
            Assert.Equal(CalendarTags.Ccp, recurring.Tag);
            Assert.Equal(11, recurring.Duration);
            Assert.Equal(new DateTime(year, month, 11, 11, 11, 0, DateTimeKind.Utc).ToFileTimeUtc(), recurring.EventDateTime);
            Assert.Equal(recurring, await reopened.GetEventAsync(recurring.EventId, 1));
            Assert.Contains(recurring, await reopened.ListMonthAsync(CreatorId + 1, 0, 0, month, year));
        }
    }

    [PgFact]
    public async Task Rescheduling_preserves_only_the_event_owners_response_and_nonresettable_states()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        await CalendarStore.MigrateAsync(source);
        var store = new CalendarStore(source);
        var eventIds = new List<long>();
        var maybeId = CreatorId + 1;
        var declinedId = CreatorId + 2;
        var start = DateTime.UtcNow.AddDays(2).ToFileTimeUtc();

        try
        {
            foreach (var (ownerId, tag, expected) in new[]
            {
                (CreatorId, CalendarTags.Personal, CalendarResponseStates.Accepted),
                (CreatorId + 100, CalendarTags.Corporation, CalendarResponseStates.Undecided),
                (CreatorId + 101, CalendarTags.Alliance, CalendarResponseStates.Undecided),
            })
            {
                var input = new CalendarEventInput(ownerId, CreatorId, tag, start, 60, "Event", "", 0);
                var eventId = await store.CreateEventAsync(input, [maybeId, declinedId]);
                eventIds.Add(eventId);
                Assert.True((await store.SendResponseAsync(eventId, ownerId, maybeId, CalendarResponseStates.Maybe)).Updated);
                Assert.True((await store.SendResponseAsync(eventId, ownerId, declinedId, CalendarResponseStates.Declined)).Updated);

                Assert.True(await store.EditEventAsync(eventId, ownerId, start, input with { Title = "Renamed" }));
                Assert.Contains(new CalendarResponse(eventId, CreatorId, CalendarResponseStates.Accepted),
                    await store.GetResponsesToEventAsync(eventId, ownerId));

                Assert.True(await store.EditEventAsync(eventId, ownerId, start, input with { EventDateTime = start + TimeSpan.TicksPerHour }));
                var reopened = new CalendarStore(source);
                Assert.Collection(await reopened.GetResponsesToEventAsync(eventId, ownerId),
                    row => Assert.Equal(new CalendarResponse(eventId, CreatorId, expected), row),
                    row => Assert.Equal(new CalendarResponse(eventId, maybeId, CalendarResponseStates.Undecided), row),
                    row => Assert.Equal(new CalendarResponse(eventId, declinedId, CalendarResponseStates.Declined), row));
                Assert.Contains(new CalendarResponse(eventId, CreatorId, expected), await reopened.GetResponsesForCharacterAsync(CreatorId));
            }
        }
        finally
        {
            foreach (var eventId in eventIds)
            {
                await using var command = source.CreateCommand("DELETE FROM calendar.events WHERE event_id = $1");
                command.Parameters.AddWithValue(eventId);
                await command.ExecuteNonQueryAsync();
            }
        }
    }

    [PgFact]
    public async Task Create_and_update_batch_writes_preserve_calendar_response_states()
    {
        var pgUrl = Environment.GetEnvironmentVariable("EVE_PG_URL");
        Assert.False(string.IsNullOrWhiteSpace(pgUrl));
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(pgUrl!));
        await CalendarStore.MigrateAsync(source);
        var store = new CalendarStore(source);
        var eventIds = new List<long>();
        var inviteeId = CreatorId + 1;
        var removedId = CreatorId + 2;
        var addedId = CreatorId + 3;

        try
        {
            var personalEventId = await store.CreateEventAsync(
                new CalendarEventInput(CreatorId, CreatorId, CalendarTags.Personal,
                    DateTime.UtcNow.AddDays(2).ToFileTimeUtc(), 60, "Personal", "Details", 0),
                [CreatorId, inviteeId, inviteeId, removedId, 0, -1]);
            eventIds.Add(personalEventId);

            var initialResponses = await store.GetResponsesToEventAsync(personalEventId, CreatorId);
            Assert.Collection(initialResponses,
                row => Assert.Equal(new CalendarResponse(personalEventId, CreatorId, CalendarResponseStates.Accepted), row),
                row => Assert.Equal(new CalendarResponse(personalEventId, inviteeId, CalendarResponseStates.Undecided), row),
                row => Assert.Equal(new CalendarResponse(personalEventId, removedId, CalendarResponseStates.Undecided), row));

            var corporationId = CreatorId + 100;
            var groupEventId = await store.CreateEventAsync(
                new CalendarEventInput(corporationId, CreatorId, CalendarTags.Corporation,
                    DateTime.UtcNow.AddDays(3).ToFileTimeUtc(), 60, "Group", "Details", 0),
                [inviteeId, addedId]);
            eventIds.Add(groupEventId);

            var groupResponses = await store.GetResponsesToEventAsync(groupEventId, corporationId);
            Assert.Collection(groupResponses,
                row => Assert.Equal(new CalendarResponse(groupEventId, CreatorId, CalendarResponseStates.Accepted), row));

            var responseUpdate = await store.SendResponseAsync(
                personalEventId, CreatorId, inviteeId, CalendarResponseStates.Accepted);
            Assert.True(responseUpdate.Updated);
            Assert.Equal(personalEventId, responseUpdate.Event?.EventId);
            var update = await store.UpdateParticipantsAsync(
                personalEventId, CreatorId,
                [inviteeId, addedId, addedId, CreatorId, 0, -1],
                [inviteeId, removedId, removedId, CreatorId, 0, -1]);

            Assert.Equal(CalendarParticipantUpdateResult.Updated, update.Result);
            Assert.True(await store.HasInvitationAsync(personalEventId, addedId));
            Assert.False(await store.HasInvitationAsync(personalEventId, removedId));
            Assert.False(await store.HasInvitationAsync(groupEventId, addedId));
            var updatedResponses = await store.GetResponsesToEventAsync(personalEventId, CreatorId);
            Assert.Collection(updatedResponses,
                row => Assert.Equal(new CalendarResponse(personalEventId, CreatorId, CalendarResponseStates.Accepted), row),
                row => Assert.Equal(new CalendarResponse(personalEventId, inviteeId, CalendarResponseStates.Uninvited), row),
                row => Assert.Equal(new CalendarResponse(personalEventId, removedId, CalendarResponseStates.Uninvited), row),
                row => Assert.Equal(new CalendarResponse(personalEventId, addedId, CalendarResponseStates.Undecided), row));
        }
        finally
        {
            foreach (var eventId in eventIds)
            {
                await using var connection = await source.OpenConnectionAsync();
                await using var command = new NpgsqlCommand(
                    "DELETE FROM calendar.events WHERE event_id = $1", connection);
                command.Parameters.AddWithValue(eventId);
                await command.ExecuteNonQueryAsync();
            }
        }
    }

    [PgFact]
    public async Task Participant_limit_rejection_does_not_persist_batched_additions()
    {
        var pgUrl = Environment.GetEnvironmentVariable("EVE_PG_URL");
        Assert.False(string.IsNullOrWhiteSpace(pgUrl));
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(pgUrl!));
        await CalendarStore.MigrateAsync(source);
        var store = new CalendarStore(source);
        var eventId = await store.CreateEventAsync(
            new CalendarEventInput(CreatorId, CreatorId, CalendarTags.Personal,
                DateTime.UtcNow.AddDays(2).ToFileTimeUtc(), 60, "Full", "Details", 0),
            Enumerable.Range(1, CalendarLimits.MaxInvitees).Select(offset => CreatorId + offset).ToArray());

        try
        {
            var result = await store.UpdateParticipantsAsync(
                eventId, CreatorId, [CreatorId + CalendarLimits.MaxInvitees + 1], []);

            Assert.Equal(CalendarParticipantUpdateResult.TooManyInvitees, result.Result);
            var responses = await store.GetResponsesToEventAsync(eventId, CreatorId);
            Assert.Equal(CalendarLimits.MaxInvitees + 1, responses.Count);
            Assert.DoesNotContain(responses, row => row.CharacterId == CreatorId + CalendarLimits.MaxInvitees + 1);
        }
        finally
        {
            await using var connection = await source.OpenConnectionAsync();
            await using var command = new NpgsqlCommand(
                "DELETE FROM calendar.events WHERE event_id = $1", connection);
            command.Parameters.AddWithValue(eventId);
            await command.ExecuteNonQueryAsync();
        }
    }
}
