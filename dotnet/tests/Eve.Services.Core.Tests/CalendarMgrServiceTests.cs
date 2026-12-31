using Eve.Calendar;
using Eve.Marshal;
using Eve.Macho;
using Eve.Services;
using Eve.Services.Core;

namespace Eve.Services.Core.Tests;

public class CalendarMgrServiceTests
{
    private const long CharacterId = 90_000_001;
    private const long OtherCharacterId = 90_000_002;
    private const long CorporationId = 98_000_001;
    private const long AllianceId = 99_000_001;
    private const long ChatManagerRole = 36_028_797_018_963_968L;

    [Fact]
    public async Task Personal_event_details_check_only_the_callers_invitation_for_that_event()
    {
        var first = Event(101, OtherCharacterId, CalendarTags.Personal, FutureFileTime(), "First");
        var second = first with { EventId = 102 };
        var (services, store) = CalendarServices(first, second);
        store.Responses.Add(new(first.EventId, CharacterId, CalendarResponseStates.Declined));
        store.Responses.Add(new(second.EventId, CharacterId, CalendarResponseStates.Uninvited));
        store.Responses.Add(new(second.EventId, OtherCharacterId, CalendarResponseStates.Accepted));
        var proxy = services.Lookup("calendarProxy")!;
        var visible = await proxy.CallAsync(Request("GetEventDetails", Session(), new PyLong(first.EventId), new PyLong(first.OwnerId)));
        Assert.Equal(MarshalCodec.Encode(Details(first)), MarshalCodec.Encode(visible));
        await Assert.ThrowsAsync<MachoWrappedException>(() => proxy.CallAsync(
            Request("GetEventDetails", Session(), new PyLong(second.EventId), new PyLong(second.OwnerId))).AsTask());
        Assert.Equal(0, store.ResponseHistoryReads);
    }

    [Fact]
    public async Task Automatic_corporation_events_are_visible_only_to_the_owning_corporation()
    {
        var eventDate = DateTime.UtcNow.AddDays(2);
        var own = Event(101, CorporationId, CalendarTags.Automated, eventDate.ToFileTimeUtc(), "Fuel deadline") with { AutoEventType = 1 };
        var other = own with { EventId = 102, OwnerId = CorporationId + 1 };
        var (services, _) = CalendarServices(own, other);
        var proxy = services.Lookup("calendarProxy")!;
        var month = Assert.IsType<PyTuple>(await proxy.CallAsync(Request(
            "GetEventList", Session(), new PyInt(eventDate.Month), new PyInt(eventDate.Year))));
        Assert.Single(month.Items.OfType<PyList>().SelectMany(list => list.Items));
        var details = await proxy.CallAsync(Request("GetEventDetails", Session(), new PyLong(own.EventId), new PyLong(own.OwnerId)));
        Assert.Equal(MarshalCodec.Encode(Details(own)), MarshalCodec.Encode(details));
        await Assert.ThrowsAsync<MachoWrappedException>(() => proxy.CallAsync(
            Request("GetEventDetails", Session(), new PyLong(other.EventId), new PyLong(other.OwnerId))).AsTask());
    }

    [Fact]
    public async Task Client_read_Rpcs_return_stored_events_details_and_responses()
    {
        var eventDate = DateTime.UtcNow.AddDays(2);
        var date = eventDate.ToFileTimeUtc();
        var own = Event(101, CharacterId, CalendarTags.Personal, date, "Personal");
        var invited = Event(102, 90_000_003, CalendarTags.Personal, date, "Invited");
        var corp = Event(103, CorporationId, CalendarTags.Corporation, date, "Corp");
        var alliance = Event(104, AllianceId, CalendarTags.Alliance, date, "Alliance");
        var (services, store) = CalendarServices(own, invited, corp, alliance);
        store.Responses.Add(new(invited.EventId, CharacterId, CalendarResponseStates.Maybe));
        store.Responses.Add(new(own.EventId, CharacterId, CalendarResponseStates.Accepted));

        var proxy = services.Lookup("calendarProxy")!;
        var eventLists = Assert.IsType<PyTuple>(await proxy.CallAsync(Request(
            "GetEventList", Session(), new PyInt(eventDate.Month), new PyInt(eventDate.Year))));
        Assert.Equal(3, eventLists.Items.Count);
        Assert.Equal(2, Assert.IsType<PyList>(eventLists.Items[0]).Items.Count);
        Assert.Single(Assert.IsType<PyList>(eventLists.Items[1]).Items);
        Assert.Single(Assert.IsType<PyList>(eventLists.Items[2]).Items);

        var details = await proxy.CallAsync(Request(
            "GetEventDetails", Session(), new PyLong(invited.EventId), new PyLong(invited.OwnerId)));
        Assert.Equal(MarshalCodec.Encode(Details(invited)), MarshalCodec.Encode(details));
        Assert.Equal((invited.EventId, CharacterId), Assert.Single(store.InvitationLookups));
        Assert.Equal(0, store.ResponseHistoryReads);

        var manager = services.Lookup("calendarMgr")!;
        var characterResponses = Assert.IsType<PyList>(
            await manager.CallAsync(Request("GetResponsesForCharacter", Session())));
        Assert.Equal(2, characterResponses.Items.Count);
        var eventResponses = Assert.IsType<PyList>(await manager.CallAsync(Request(
            "GetResponsesToEvent", Session(), new PyLong(invited.EventId), new PyLong(invited.OwnerId))));
        Assert.Equal(MarshalCodec.Encode(ResponseRow(CharacterId, CalendarResponseStates.Maybe)),
            MarshalCodec.Encode(Assert.Single(eventResponses.Items)));

        var corporationResponses = Assert.IsType<PyList>(await manager.CallAsync(Request(
            "GetResponsesToEvent", Session(), new PyLong(corp.EventId), new PyLong(CorporationId))));
        Assert.Equal(2, corporationResponses.Items.Count);
        Assert.All(corporationResponses.Items, row =>
            Assert.Equal(CalendarResponseStates.Undecided, ReadStatus(row)));
    }

    [Fact]
    public async Task Personal_event_creation_notifies_online_invitees_after_commit_and_excludes_the_creator_session()
    {
        var creatorSink = new Sink();
        var inviteeSink = new Sink();
        var creator = Session();
        creator.Sink = creatorSink;
        var invitee = Session(OtherCharacterId);
        invitee.Sink = inviteeSink;
        var sessions = new CharacterSessions();
        sessions.Enter(CharacterId, creator);
        sessions.Enter(OtherCharacterId, invitee);
        var (services, store) = CalendarServicesWithSessions(sessions);
        var manager = services.Lookup("calendarMgr")!;
        var start = FutureFileTime();

        var created = Assert.IsType<PyLong>(await manager.CallAsync(Request(
            "CreatePersonalEvent", creator, new PyLong(start), new PyInt(60), new PyStr("Fleet form-up"),
            new PyStr("Rally at the undock"), new PyInt(0), new PyList([new PyInt(OtherCharacterId)]))));

        Assert.Single(store.Events);
        Assert.Empty(creatorSink.Packets);
        var packet = Assert.Single(inviteeSink.Packets);
        Assert.Equal(
            MarshalCodec.Encode(ClientNotification.Build(invitee.UserId ?? 0, invitee.NodeId, "OnNewCalendarEvent", "clientID",
            [
                new PyLong(created.Value), new PyLong(CharacterId), new PyLong(start), new PyInt(60),
                new PyStr("Fleet form-up"), new PyInt(0), PyNone.Instance, PyBool.True,
            ], 0)),
            MarshalCodec.Encode(packet));
    }

    [Fact]
    public async Task Calendar_responses_update_only_the_responders_other_session_and_invalidate_the_participant_list_for_viewers()
    {
        var creatorSink = new Sink();
        var inviteeSink = new Sink();
        var addedSink = new Sink();
        var creator = Session(); creator.Sink = creatorSink;
        var invitee = Session(OtherCharacterId); invitee.Sink = inviteeSink;
        var added = Session(90_000_004); added.Sink = addedSink;
        var sessions = new CharacterSessions();
        sessions.Enter(CharacterId, creator);
        sessions.Enter(OtherCharacterId, invitee);
        sessions.Enter(90_000_004, added);
        var (services, _) = CalendarServicesWithSessions(sessions);
        var manager = services.Lookup("calendarMgr")!;
        var start = FutureFileTime();
        var created = Assert.IsType<PyLong>(await manager.CallAsync(Request(
            "CreatePersonalEvent", creator, new PyLong(start), new PyInt(60), new PyStr("Fleet"),
            new PyStr("Meet"), new PyInt(0), new PyList([new PyInt(OtherCharacterId)]))));
        var newStart = start + TimeSpan.FromDays(1).Ticks;

        await manager.CallAsync(Request("EditPersonalEvent", creator, new PyLong(created.Value), new PyLong(start),
            new PyLong(newStart), new PyInt(75), new PyStr("Fleet updated"), new PyStr("Meet elsewhere"), new PyInt(1)));
        await manager.CallAsync(Request("SendEventResponse", Session(OtherCharacterId), new PyLong(created.Value),
            new PyLong(CharacterId), new PyInt(CalendarResponseStates.Maybe)));
        var invalidation = Assert.IsType<PyObject>(creatorSink.Packets.Last());
        Assert.Equal(ClientCallRequest.ClassName, JsSemantics.StringValue(invalidation.Name));
        var callEnvelope = (PyTuple)((PyTuple)((PyTuple)invalidation.Args).Items[4]).Items[0];
        var callBody = (PyTuple)((PySubStream)callEnvelope.Items[1]).Decoded!;
        Assert.Equal("InvalidateCachedMethodCall", JsSemantics.StringValue(callBody.Items[1]));
        Assert.Equal(new PyValue[] { new PyStr("calendarMgr"), new PyStr("GetResponsesToEvent"), created, new PyLong(CharacterId) },
            ((PyTuple)callBody.Items[2]).Items);
        creatorSink.Packets.RemoveAt(creatorSink.Packets.Count - 1);
        var responsePacket = Assert.IsType<PyObject>(inviteeSink.Packets.Last());
        var envelope = ((PyTuple)((PyTuple)((PyTuple)responsePacket.Args).Items[4]).Items[0]).Items;
        var body = (PyTuple)MarshalCodec.Decode(((PyBuffer)envelope[1]).Value);
        var args = ((PyTuple)((PyTuple)body.Items[1]).Items[1]).Items;
        Assert.Equal(3, args.Count);
        var row = Assert.IsType<PyDict>(Assert.IsType<PyObject>(args[1]).Args).Entries
            .ToDictionary(pair => JsSemantics.StringValue(pair.Key)!, pair => pair.Value);
        Assert.Equal(created.Value, Assert.IsType<PyLong>(row["eventID"]).Value);
        Assert.Equal(CharacterId, Assert.IsType<PyLong>(row["flag"]).Value);
        Assert.Equal(newStart, Assert.IsType<PyLong>(row["eventDateTime"]).Value);
        Assert.Equal("Fleet updated", JsSemantics.StringValue(row["eventTitle"]));
        Assert.Equal(PyBool.False, row["isDeleted"]);
        await manager.CallAsync(Request("UpdateEventParticipants", creator, new PyLong(created.Value),
            new PyList([new PyInt(90_000_004)]), new PyList([new PyInt(OtherCharacterId)])));
        await manager.CallAsync(Request("DeleteEvent", creator, new PyLong(created.Value), new PyLong(CharacterId)));
        Assert.Equal(PyNone.Instance, await manager.CallAsync(Request(
            "DeleteEvent", creator, new PyLong(created.Value), new PyLong(CharacterId))));

        Assert.Equal(new[] { "OnEditCalendarEvent", "OnRemoveCalendarEvent" },
            NotificationNames(creatorSink));
        Assert.Equal(new[] { "OnNewCalendarEvent", "OnEditCalendarEvent", "OnEventResponseByExternal", "OnRemoveCalendarEvent" },
            NotificationNames(inviteeSink));
        Assert.Equal(new[] { "OnNewCalendarEvent", "OnRemoveCalendarEvent" }, NotificationNames(addedSink));
    }

    [Fact]
    public async Task Corporation_calendar_creation_notifies_online_members_including_the_creator()
    {
        var creatorSink = new Sink();
        var memberSink = new Sink();
        var creator = Session(); creator.Sink = creatorSink;
        var member = Session(OtherCharacterId); member.Sink = memberSink;
        var sessions = new CharacterSessions();
        sessions.Enter(CharacterId, creator);
        sessions.Enter(OtherCharacterId, member);
        var (services, _) = CalendarServicesWithSessions(sessions);
        var manager = services.Lookup("calendarMgr")!;

        await manager.CallAsync(Request("CreateCorporationEvent", creator, new PyLong(FutureFileTime()), new PyInt(60),
            new PyStr("Corp event"), new PyStr("Details"), new PyInt(0)));

        Assert.Equal(new[] { "OnNewCalendarEvent" }, NotificationNames(creatorSink));
        Assert.Equal(new[] { "OnNewCalendarEvent" }, NotificationNames(memberSink));
    }

    [Fact]
    public async Task Removing_a_participant_does_not_request_the_response_history()
    {
        var calendarEvent = Event(101, CharacterId, CalendarTags.Personal, FutureFileTime(), "Personal");
        var (services, store) = CalendarServices(calendarEvent);
        store.Responses.Add(new(calendarEvent.EventId, OtherCharacterId, CalendarResponseStates.Accepted));
        await services.Lookup("calendarMgr")!.CallAsync(Request("UpdateEventParticipants", Session(),
            new PyLong(calendarEvent.EventId), new PyList([]), new PyList([new PyInt(OtherCharacterId)])));

        Assert.Equal(CalendarResponseStates.Uninvited, ResponseStatus(store, calendarEvent.EventId, OtherCharacterId));
        Assert.Equal(0, store.ResponseHistoryReads);
    }

    [Fact]
    public async Task Personal_event_create_edit_invite_response_and_delete_persist_their_effects()
    {
        var (services, store) = CalendarServices();
        var manager = services.Lookup("calendarMgr")!;
        var start = FutureFileTime();
        var created = Assert.IsType<PyLong>(await manager.CallAsync(Request(
            "CreatePersonalEvent", Session(),
            new PyLong(start), new PyInt(60), new PyStr("Fleet form-up"), new PyStr("Rally at the undock"),
            new PyInt(0), new PyList([new PyInt(OtherCharacterId)]))));
        var calendarEvent = Assert.Single(store.Events);
        Assert.Equal(created.Value, calendarEvent.EventId);
        Assert.Equal(CharacterId, calendarEvent.OwnerId);
        Assert.Equal(CalendarTags.Personal, calendarEvent.Tag);
        Assert.Equal(CalendarResponseStates.Accepted, ResponseStatus(store, created.Value, CharacterId));
        Assert.Equal(CalendarResponseStates.Undecided, ResponseStatus(store, created.Value, OtherCharacterId));

        var newStart = DateTime.UtcNow.AddDays(3).ToFileTimeUtc();
        Assert.IsType<PyNone>(await manager.CallAsync(Request(
            "EditPersonalEvent", Session(), new PyLong(created.Value), new PyLong(start), new PyLong(newStart),
            new PyInt(90), new PyStr("Updated fleet form-up"), new PyStr("New rally point"), new PyInt(1))));
        Assert.Equal("Updated fleet form-up", store.Events.Single().Title);
        Assert.Equal(CalendarResponseStates.Undecided, ResponseStatus(store, created.Value, OtherCharacterId));

        var overLimit = new PyList(Enumerable.Range(100_100, 50)
            .Select(id => (PyValue)new PyInt(id)).ToArray());
        var inviteLimit = await Assert.ThrowsAsync<MachoWrappedException>(() => manager.CallAsync(Request(
            "UpdateEventParticipants", Session(), new PyLong(created.Value), overLimit, new PyList([]))).AsTask());
        Assert.Equal("CustomNotify", inviteLimit.Error.UserErrorMessage);
        Assert.Equal(CalendarResponseStates.Undecided, ResponseStatus(store, created.Value, OtherCharacterId));

        var nextAttendee = 90_000_004L;
        Assert.IsType<PyNone>(await manager.CallAsync(Request(
            "UpdateEventParticipants", Session(), new PyLong(created.Value),
            new PyList([new PyLong(nextAttendee)]),
            new PyList(Enumerable.Range(100_100, 51).Select(id => (PyValue)new PyInt(id))
                .Append(new PyInt(OtherCharacterId)).ToArray()))));
        Assert.Equal(CalendarResponseStates.Uninvited, ResponseStatus(store, created.Value, OtherCharacterId));
        Assert.Equal(CalendarResponseStates.Undecided, ResponseStatus(store, created.Value, nextAttendee));

        Assert.IsType<PyNone>(await manager.CallAsync(Request(
            "SendEventResponse", Session(nextAttendee), new PyLong(created.Value),
            new PyLong(CharacterId), new PyInt(CalendarResponseStates.Accepted))));
        Assert.Equal(CalendarResponseStates.Accepted, ResponseStatus(store, created.Value, nextAttendee));

        Assert.IsType<PyNone>(await manager.CallAsync(Request(
            "DeleteEvent", Session(), new PyLong(created.Value), new PyLong(CharacterId))));
        Assert.True(store.Events.Single().IsDeleted);
        Assert.Equal(CalendarResponseStates.Accepted, ResponseStatus(store, created.Value, CharacterId));
        Assert.Equal(CalendarResponseStates.Uninvited, ResponseStatus(store, created.Value, OtherCharacterId));
        Assert.Equal(CalendarResponseStates.Accepted, ResponseStatus(store, created.Value, nextAttendee));
    }

    [Fact]
    public async Task Corporation_and_alliance_create_Rpcs_use_the_session_owner_and_manager_role()
    {
        var (services, store) = CalendarServices();
        var manager = services.Lookup("calendarMgr")!;
        var date = FutureFileTime();
        var corporation = Assert.IsType<PyLong>(await manager.CallAsync(Request(
            "CreateCorporationEvent", Session(role: ChatManagerRole), new PyLong(date), new PyInt(30),
            new PyStr("Corp meeting"), new PyStr("Agenda"), new PyInt(0))));
        var alliance = Assert.IsType<PyLong>(await manager.CallAsync(Request(
            "CreateAllianceEvent", Session(role: ChatManagerRole), new PyLong(date), new PyInt(30),
            new PyStr("Alliance meeting"), new PyStr("Agenda"), new PyInt(1))));

        Assert.Equal(CorporationId, store.Events.Single(row => row.EventId == corporation.Value).OwnerId);
        Assert.Equal(AllianceId, store.Events.Single(row => row.EventId == alliance.Value).OwnerId);
        Assert.Equal(CalendarResponseStates.Accepted, ResponseStatus(store, corporation.Value, CharacterId));
        Assert.Equal(CalendarResponseStates.Accepted, ResponseStatus(store, alliance.Value, CharacterId));

        var corpNewDate = DateTime.UtcNow.AddDays(4).ToFileTimeUtc();
        Assert.IsType<PyNone>(await manager.CallAsync(Request(
            "EditCorporationEvent", Session(role: ChatManagerRole), new PyLong(corporation.Value),
            new PyLong(date), new PyLong(corpNewDate), new PyInt(45), new PyStr("Updated corp meeting"),
            new PyStr("Revised"), new PyInt(1))));
        Assert.Equal("Updated corp meeting", store.Events.Single(row => row.EventId == corporation.Value).Title);

        var allianceNewDate = DateTime.UtcNow.AddDays(5).ToFileTimeUtc();
        Assert.IsType<PyNone>(await manager.CallAsync(Request(
            "EditAllianceEvent", Session(role: ChatManagerRole), new PyLong(alliance.Value),
            new PyLong(date), new PyLong(allianceNewDate), new PyInt(45), new PyStr("Updated alliance meeting"),
            new PyStr("Revised"), new PyInt(0))));
        Assert.Equal("Updated alliance meeting", store.Events.Single(row => row.EventId == alliance.Value).Title);

        Assert.IsType<PyNone>(await manager.CallAsync(Request(
            "SendEventResponse", Session(OtherCharacterId), new PyLong(corporation.Value),
            new PyLong(CorporationId), new PyInt(CalendarResponseStates.Accepted))));
        Assert.Equal(CalendarResponseStates.Accepted, ResponseStatus(store, corporation.Value, OtherCharacterId));

        var error = await Assert.ThrowsAsync<MachoWrappedException>(() => manager.CallAsync(Request(
            "CreateCorporationEvent", Session(role: 0), new PyLong(date), new PyInt(30),
            new PyStr("Denied"), new PyStr(""), new PyInt(0))).AsTask());
        Assert.Equal("CustomNotify", error.Error.UserErrorMessage);
    }

    [Fact]
    public async Task Calendar_validates_client_title_limits_and_reports_unknown_events()
    {
        var (services, _) = CalendarServices();
        var manager = services.Lookup("calendarMgr")!;
        var proxy = services.Lookup("calendarProxy")!;
        var error = await Assert.ThrowsAsync<MachoWrappedException>(() => manager.CallAsync(Request(
            "CreatePersonalEvent", Session(), new PyLong(FutureFileTime()), new PyInt(60),
            new PyStr(new string('x', 41)), new PyStr(""), new PyInt(0), new PyList([]))).AsTask());
        Assert.Equal("CalendarTitleTooLong", error.Error.UserErrorMessage);

        var tooManyInvitees = new PyList(Enumerable.Range(100_000, 51)
            .Select(id => (PyValue)new PyInt(id)).ToArray());
        var inviteLimit = await Assert.ThrowsAsync<MachoWrappedException>(() => manager.CallAsync(Request(
            "CreatePersonalEvent", Session(), new PyLong(FutureFileTime()), new PyInt(60),
            new PyStr("Fleet"), new PyStr(""), new PyInt(0), tooManyInvitees)).AsTask());
        Assert.Equal("CustomNotify", inviteLimit.Error.UserErrorMessage);

        var missing = await Assert.ThrowsAsync<MachoWrappedException>(() => proxy.CallAsync(Request(
            "GetEventDetails", Session(), new PyLong(123), new PyLong(456))).AsTask());
        Assert.Equal("CustomNotify", missing.Error.UserErrorMessage);
    }

    [Fact]
    public void All_client_calendar_Rpcs_are_registered_under_their_bound_services()
    {
        var (services, _) = CalendarServices();
        var manager = services.Lookup("calendarMgr")!;
        var proxy = services.Lookup("calendarProxy")!;
        string[] managerMethods =
        [
            "GetResponsesForCharacter", "GetResponsesToEvent",
            "CreatePersonalEvent", "CreateCorporationEvent", "CreateAllianceEvent",
            "EditPersonalEvent", "EditCorporationEvent", "EditAllianceEvent",
            "DeleteEvent", "UpdateEventParticipants", "SendEventResponse",
        ];
        foreach (var method in managerMethods) Assert.True(manager.HasMethod(method), method);
        Assert.True(proxy.HasMethod("GetEventList"));
        Assert.True(proxy.HasMethod("GetEventDetails"));
        Assert.False(manager.HasMethod("GetEventList"));
        Assert.False(proxy.HasMethod("SendEventResponse"));
    }

    [Fact]
    public void Native_calendar_migration_is_embedded_in_the_domain_project()
    {
        var migrations = CalendarStore.MigrationSet();
        var migration = Assert.Single(migrations, item => item.Name == "0001_calendar");
        Assert.Contains("CREATE TABLE events", migration.Sql, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE responses", migration.Sql, StringComparison.Ordinal);
        Assert.Contains(migrations, item => item.Name == "0002_active_responses");
    }

    [Fact]
    public async Task Group_calendar_mutations_refuse_a_revoked_persisted_manager_role()
    {
        var date = FutureFileTime();
        var existing = Event(77, CorporationId, CalendarTags.Corporation, date, "Corp meeting");
        var (services, store) = CalendarServicesWithSessions(null, false, existing);
        var manager = services.Lookup("calendarMgr")!;
        var error = await Assert.ThrowsAsync<MachoWrappedException>(() => manager.CallAsync(Request(
            "DeleteEvent", Session(role: ChatManagerRole), new PyLong(existing.EventId),
            new PyLong(existing.OwnerId))).AsTask());

        Assert.Equal("CustomNotify", error.Error.UserErrorMessage);
        Assert.False(store.Events.Single(row => row.EventId == existing.EventId).IsDeleted);
        var detailError = await Assert.ThrowsAsync<MachoWrappedException>(() => services.Lookup("calendarProxy")!
            .CallAsync(Request("GetEventDetails", Session(role: ChatManagerRole), new PyLong(existing.EventId),
                new PyLong(existing.OwnerId))).AsTask());
        Assert.Equal("CustomNotify", detailError.Error.UserErrorMessage);
        var responseError = await Assert.ThrowsAsync<MachoWrappedException>(() => manager.CallAsync(Request(
            "GetResponsesToEvent", Session(role: ChatManagerRole), new PyLong(existing.EventId),
            new PyLong(existing.OwnerId))).AsTask());
        Assert.Equal("CustomNotify", responseError.Error.UserErrorMessage);

        var createError = await Assert.ThrowsAsync<MachoWrappedException>(() => manager.CallAsync(Request(
            "CreateAllianceEvent", Session(role: ChatManagerRole), new PyLong(date), new PyInt(30),
            new PyStr("Denied alliance meeting"), new PyStr(""), new PyInt(0))).AsTask());
        Assert.Equal("CustomNotify", createError.Error.UserErrorMessage);
        Assert.Single(store.Events);
    }

    private static (ServiceRegistry Services, FakeCalendarStore Store) CalendarServices(params CalendarEvent[] events) =>
        CalendarServicesWithSessions(null, events: events);

    private static (ServiceRegistry Services, FakeCalendarStore Store) CalendarServicesWithSessions(
        CharacterSessions? sessions, bool groupAuthority = true, params CalendarEvent[] events)
    {
        var store = new FakeCalendarStore();
        store.Events.AddRange(events);
        var services = new ServiceRegistry();
        services.Register((IService)new CalendarMgrService(store, new FakeCalendarAudienceReader(), sessions,
            (_, _, _, _) => ValueTask.FromResult(groupAuthority),
            (_, _) => ValueTask.FromResult(groupAuthority ? (CorporationId, AllianceId) : (0L, 0L)),
            cspaBilling: new CalendarCspaBilling(
                (_, _) => ValueTask.FromResult<int?>(0),
                (_, _) => _ => ValueTask.FromResult(CalendarCspaRecipientRule.Charge),
                null)));
        services.Register((IService)new CalendarProxyService(store,
            (_, _) => ValueTask.FromResult(groupAuthority ? (CorporationId, AllianceId) : (0L, 0L))));
        return (services, store);
    }

    private static ServiceCall Request(string method, ClientSession session, params PyValue[] args) => new()
    {
        Method = method,
        Session = session,
        Args = args,
    };

    private static ClientSession Session(long characterId = CharacterId, long corporationId = CorporationId,
        long allianceId = AllianceId, long role = ChatManagerRole)
    {
        var session = new ClientSession(new Sink()) { CharacterId = characterId, ClientId = characterId };
        session.Set("corpid", new PyInt(corporationId));
        session.Set("allianceid", new PyInt(allianceId));
        session.Set("corprole", new PyLong(role));
        return session;
    }

    private static string[] NotificationNames(Sink sink) => sink.Packets.OfType<PyObject>().Select(packet =>
    {
        var fields = Assert.IsType<PyTuple>(packet.Args).Items;
        Assert.Equal(MachoMessage.Notification, Assert.IsType<PyInt>(fields[0]).Value);
        var address = Assert.IsType<PyTuple>(Assert.IsType<PyObject>(fields[2]).Args).Items;
        return Assert.IsType<PyStr>(address[1]).Value;
    }).ToArray();

    private static long FutureFileTime() => DateTime.UtcNow.AddDays(2).ToFileTimeUtc();

    private static CalendarEvent Event(long id, long owner, short tag, long dateTime, string title) =>
        new(id, owner, owner, tag, dateTime, 60, title, $"{title} details", 0,
            DateTime.UtcNow.ToFileTimeUtc(), false, null);

    private static PyValue Details(CalendarEvent value) => KeyVal(
        ("eventText", new PyStr(value.Text)),
        ("creatorID", new PyLong(value.CreatorId)));

    private static PyValue ResponseRow(long characterId, short status) => KeyVal(
        ("characterID", new PyLong(characterId)),
        ("status", new PyInt(status)));

    private static PyValue KeyVal(params (string Name, PyValue Value)[] fields) =>
        Py.KeyVal(fields.Select(field => Pair(field.Name, field.Value)));

    private static KeyValuePair<PyValue, PyValue> Pair(string key, PyValue value) =>
        new(new PyStr(key), value);

    private static short ResponseStatus(FakeCalendarStore store, long eventId, long characterId) =>
        store.Responses.Single(row => row.EventId == eventId && row.CharacterId == characterId).Status;

    private static short ReadStatus(PyValue value)
    {
        var row = Assert.IsType<PyDict>(Assert.IsType<PyObject>(value).Args);
        var status = Assert.IsType<PyInt>(row.Entries.Single(pair =>
            Assert.IsType<PyStr>(pair.Key).Value == "status").Value);
        return checked((short)status.Value);
    }

    [Fact]
    public async Task Responses_use_the_stored_owner_and_closed_events_reject_replies()
    {
        var store = new FakeCalendarStore();
        var owner = OtherCharacterId;
        var open = Event(101, owner, CalendarTags.Personal, FutureFileTime(), "Open");
        var past = Event(102, owner, CalendarTags.Personal, DateTime.UtcNow.AddHours(-1).ToFileTimeUtc(), "Past");
        store.Events.AddRange([open, past]);
        store.Responses.Add(new CalendarResponse(open.EventId, CharacterId, CalendarResponseStates.Undecided));
        store.Responses.Add(new CalendarResponse(past.EventId, CharacterId, CalendarResponseStates.Undecided));
        var service = new CalendarMgrService(store);
        ServiceCall Response(CalendarEvent meeting, ClientSession responder) => Request("SendEventResponse", responder,
            new PyLong(meeting.EventId), PyNone.Instance, new PyInt(CalendarResponseStates.Accepted));

        await service.SendEventResponse(Response(open, Session()));
        Assert.Equal(CalendarResponseStates.Accepted, ResponseStatus(store, open.EventId, CharacterId));
        await Assert.ThrowsAsync<MachoWrappedException>(() => service.SendEventResponse(Response(past, Session())));
        await Assert.ThrowsAsync<MachoWrappedException>(() => service.SendEventResponse(Response(open, Session(owner))));
        var invalid = Request("SendEventResponse", Session(), new PyLong(open.EventId), new PyLong(owner),
            new PyInt(CalendarResponseStates.Undecided));
        var error = await Assert.ThrowsAsync<MachoWrappedException>(() => service.SendEventResponse(invalid));
        Assert.Equal("CustomNotify", error.Error.UserErrorMessage);
        Assert.Equal(CalendarResponseStates.Accepted, ResponseStatus(store, open.EventId, CharacterId));
        Assert.Equal(CalendarResponseStates.Undecided, ResponseStatus(store, past.EventId, CharacterId));
    }

    [Fact]
    public async Task Alliance_response_filters_online_viewers_by_current_membership_without_loading_the_roster()
    {
        var sessions = new CharacterSessions();
        var responder = Session();
        var viewer = Session(OtherCharacterId, allianceId: 0);
        var outsider = Session(OtherCharacterId + 1);
        var audience = new FakeCalendarAudienceReader();
        var store = new FakeCalendarStore();
        var meeting = Event(104, AllianceId, CalendarTags.Alliance, FutureFileTime(), "Meeting");
        store.Events.Add(meeting);
        var manager = new CalendarMgrService(store, audience, sessions,
            readCurrentGroups: (_, _) => ValueTask.FromResult((CorporationId, AllianceId)));
        ServiceCall Respond(short status) => Request("SendEventResponse", responder, new PyLong(meeting.EventId),
            new PyLong(AllianceId), new PyInt(status));
        sessions.Enter(CharacterId, responder);
        await manager.SendEventResponse(Respond(CalendarResponseStates.Maybe));
        Assert.Empty(audience.FilterCalls);

        sessions.Enter(OtherCharacterId, viewer);
        sessions.Enter(OtherCharacterId + 1, outsider);
        await manager.SendEventResponse(Respond(CalendarResponseStates.Accepted));
        Assert.Equal(new[] { OtherCharacterId, OtherCharacterId + 1 }, Assert.Single(audience.FilterCalls).Order());
        Assert.Equal(0, audience.RosterReads);
        Assert.Equal(CalendarResponseStates.Accepted, ResponseStatus(store, meeting.EventId, CharacterId));
        var packet = Assert.IsType<PyObject>(Assert.Single(Assert.IsType<Sink>(viewer.Sink).Packets));
        Assert.Equal(ClientCallRequest.ClassName, JsSemantics.StringValue(packet.Name));
        Assert.Empty(Assert.IsType<Sink>(outsider.Sink).Packets);
        Assert.Empty(Assert.IsType<Sink>(responder.Sink).Packets);
    }

    private sealed class FakeCalendarAudienceReader : ICalendarAudienceReader
    {
        public List<long[]> FilterCalls { get; } = [];
        public int RosterReads { get; private set; }

        public Task<IReadOnlyList<long>> FilterAllianceMembersAsync(long allianceId, long[] characterIds, CancellationToken cancellationToken)
        {
            Assert.Equal(AllianceId, allianceId);
            FilterCalls.Add(characterIds);
            return Task.FromResult<IReadOnlyList<long>>(characterIds.Intersect([CharacterId, OtherCharacterId]).ToArray());
        }

        public Task<IReadOnlyList<long>> GetMemberCharacterIdsAsync(
            short eventTag, long ownerId, CancellationToken cancellationToken = default)
        {
            RosterReads++;
            return eventTag switch
            {
                CalendarTags.Corporation when ownerId == CorporationId =>
                    Task.FromResult<IReadOnlyList<long>>([CharacterId, OtherCharacterId]),
                CalendarTags.Alliance when ownerId == AllianceId =>
                    Task.FromResult<IReadOnlyList<long>>([CharacterId, OtherCharacterId]),
                _ => Task.FromResult<IReadOnlyList<long>>([]),
            };
        }
    }

    private sealed class FakeCalendarStore : ICalendarStore
    {
        private long _nextEventId = 500;
        public List<CalendarEvent> Events { get; } = [];
        public List<CalendarResponse> Responses { get; } = [];
        public int ResponseHistoryReads { get; private set; }

        public Task<IReadOnlyList<CalendarEvent>> ListMonthAsync(
            long characterId, long corporationId, long allianceId, int month, int year, CancellationToken cancellationToken = default)
        {
            var start = new DateTime(year, month, 1, 0, 0, 0, DateTimeKind.Utc).ToFileTimeUtc();
            var end = new DateTime(year, month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(1).ToFileTimeUtc();
            IReadOnlyList<CalendarEvent> rows = Events.Where(row =>
                    row.EventDateTime >= start && row.EventDateTime < end &&
                    (row.OwnerId == characterId || row.OwnerId == corporationId || row.OwnerId == allianceId ||
                     row.Tag is CalendarTags.Ccp or CalendarTags.Automated ||
                     Responses.Any(response => response.EventId == row.EventId &&
                         response.CharacterId == characterId && response.Status != CalendarResponseStates.Uninvited)))
                .OrderBy(row => row.EventDateTime).ThenBy(row => row.EventId).ToArray();
            return Task.FromResult(rows);
        }

        public Task<CalendarEvent?> GetEventAsync(long eventId, long ownerId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Events.FirstOrDefault(row => row.EventId == eventId && row.OwnerId == ownerId));

        public Task<CalendarEvent?> GetEventByIdAsync(long eventId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Events.FirstOrDefault(row => row.EventId == eventId));

        public List<(long EventId, long CharacterId)> InvitationLookups { get; } = [];

        public Task<bool> HasInvitationAsync(long eventId, long characterId, CancellationToken cancellationToken = default)
        {
            InvitationLookups.Add((eventId, characterId));
            return Task.FromResult(Responses.Any(row => row.EventId == eventId && row.CharacterId == characterId &&
                row.Status != CalendarResponseStates.Uninvited));
        }

        public Task<IReadOnlyList<CalendarResponse>> GetResponsesForCharacterAsync(long characterId, CancellationToken cancellationToken = default)
        {
            ResponseHistoryReads++;
            return Task.FromResult<IReadOnlyList<CalendarResponse>>(Responses.Where(row => row.CharacterId == characterId).ToArray());
        }

        public Task<IReadOnlyList<CalendarResponse>> GetResponsesToEventAsync(
            long eventId, long ownerId, CancellationToken cancellationToken = default)
        {
            ResponseHistoryReads++;
            return Task.FromResult<IReadOnlyList<CalendarResponse>>(Events.Any(row => row.EventId == eventId && row.OwnerId == ownerId)
                ? Responses.Where(row => row.EventId == eventId).OrderBy(row => row.CharacterId).ToArray()
                : []);
        }

        public async Task<long> CreateEventAsync(
            CalendarEventInput input, IReadOnlyCollection<long> invitees, CancellationToken cancellationToken = default,
            Func<Npgsql.NpgsqlConnection, Npgsql.NpgsqlTransaction, long, IReadOnlyCollection<long>, CancellationToken, Task>? beforeCommitAsync = null)
        {
            var id = _nextEventId;
            var actualInvitees = input.Tag == CalendarTags.Personal
                ? invitees.Where(characterId => characterId > 0 && characterId != input.CreatorId).Distinct().ToArray()
                : [];
            if (beforeCommitAsync is not null)
                await beforeCommitAsync(null!, null!, id, actualInvitees, cancellationToken);
            _nextEventId++;
            Events.Add(new(id, input.OwnerId, input.CreatorId, input.Tag, input.EventDateTime, input.Duration,
                input.Title, input.Text, input.Importance, DateTime.UtcNow.ToFileTimeUtc(), false, null));
            Upsert(id, input.CreatorId, CalendarResponseStates.Accepted);
            foreach (var invitee in actualInvitees)
                Upsert(id, invitee, CalendarResponseStates.Undecided);
            return id;
        }

        public Task<bool> EditEventAsync(
            long eventId, long ownerId, long oldEventDateTime, CalendarEventInput input, CancellationToken cancellationToken = default)
        {
            var index = Events.FindIndex(row => row.EventId == eventId && row.OwnerId == ownerId &&
                row.EventDateTime == oldEventDateTime && !row.IsDeleted);
            if (index < 0) return Task.FromResult(false);
            var existing = Events[index];
            Events[index] = existing with
            {
                EventDateTime = input.EventDateTime,
                Duration = input.Duration,
                Title = input.Title,
                Text = input.Text,
                Importance = input.Importance,
                DateModified = DateTime.UtcNow.ToFileTimeUtc(),
            };
            if (oldEventDateTime != input.EventDateTime)
                for (var i = 0; i < Responses.Count; i++)
                    if (Responses[i].EventId == eventId && Responses[i].CharacterId != existing.CreatorId &&
                        Responses[i].Status is CalendarResponseStates.Undecided or CalendarResponseStates.Accepted or CalendarResponseStates.Maybe)
                        Responses[i] = Responses[i] with { Status = CalendarResponseStates.Undecided };
            return Task.FromResult(true);
        }

        public Task<bool> DeleteEventAsync(long eventId, long ownerId, long dateModified, CancellationToken cancellationToken = default)
        {
            var index = Events.FindIndex(row => row.EventId == eventId && row.OwnerId == ownerId && !row.IsDeleted);
            if (index < 0) return Task.FromResult(false);
            Events[index] = Events[index] with { IsDeleted = true, DateModified = dateModified };
            return Task.FromResult(true);
        }

        public async Task<CalendarParticipantUpdate> UpdateParticipantsAsync(
            long eventId, long ownerId, IReadOnlyCollection<long> add, IReadOnlyCollection<long> remove, CancellationToken cancellationToken = default,
            Func<Npgsql.NpgsqlConnection, Npgsql.NpgsqlTransaction, long, IReadOnlyCollection<long>, CancellationToken, Task>? beforeCommitAsync = null)
        {
            var calendarEvent = Events.FirstOrDefault(row => row.EventId == eventId && row.OwnerId == ownerId && !row.IsDeleted);
            if (calendarEvent is null) return new(CalendarParticipantUpdateResult.EventNotFound, null, [], []);
            var removed = remove.Where(id => id > 0 && id != calendarEvent.CreatorId).ToHashSet();
            var active = Responses.Where(row => row.EventId == eventId && row.CharacterId != calendarEvent.CreatorId &&
                row.Status != CalendarResponseStates.Uninvited).Select(row => row.CharacterId).ToHashSet();
            var actuallyRemoved = active.Where(removed.Contains).ToArray();
            var newlyAdded = add.Where(id => id > 0 && id != calendarEvent.CreatorId && !removed.Contains(id))
                .Distinct().Where(id => !active.Contains(id)).ToArray();
            if (active.Count - actuallyRemoved.Length + newlyAdded.Length > CalendarLimits.MaxInvitees)
                return new(CalendarParticipantUpdateResult.TooManyInvitees, null, [], []);
            if (beforeCommitAsync is not null)
                await beforeCommitAsync(null!, null!, eventId, newlyAdded, cancellationToken);
            foreach (var id in newlyAdded) Upsert(eventId, id, CalendarResponseStates.Undecided);
            foreach (var id in remove.Where(id => id > 0))
                for (var i = 0; i < Responses.Count; i++)
                    if (Responses[i].EventId == eventId && Responses[i].CharacterId == id)
                        Responses[i] = Responses[i] with { Status = CalendarResponseStates.Uninvited };
            return new(CalendarParticipantUpdateResult.Updated, calendarEvent, newlyAdded, actuallyRemoved);
        }

        public Task<CalendarResponseUpdate> SendResponseAsync(
            long eventId, long ownerId, long characterId, short response, CancellationToken cancellationToken = default)
        {
            var calendarEvent = Events.FirstOrDefault(row => row.EventId == eventId && row.OwnerId == ownerId && !row.IsDeleted);
            if (calendarEvent is null ||
                (calendarEvent.Tag == CalendarTags.Personal && characterId != ownerId &&
                    !Responses.Any(row => row.EventId == eventId && row.CharacterId == characterId &&
                        row.Status != CalendarResponseStates.Uninvited)))
                return Task.FromResult(new CalendarResponseUpdate(false, null));
            Upsert(eventId, characterId, response);
            return Task.FromResult(new CalendarResponseUpdate(true, calendarEvent));
        }

        private void Upsert(long eventId, long characterId, short status)
        {
            var index = Responses.FindIndex(row => row.EventId == eventId && row.CharacterId == characterId);
            var response = new CalendarResponse(eventId, characterId, status);
            if (index < 0) Responses.Add(response);
            else Responses[index] = response;
        }
    }

    private sealed class Sink : IPacketSink
    {
        public List<PyValue> Packets { get; } = [];
        public void Send(PyValue packet) => Packets.Add(packet);
    }
}
