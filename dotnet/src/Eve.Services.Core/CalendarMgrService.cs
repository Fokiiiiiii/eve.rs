using Eve.Calendar;
using System.Globalization;
using Eve.Marshal;
using Eve.Wallet;
using Npgsql;
using System.Collections.Generic;

namespace Eve.Services.Core;

public enum CalendarCspaRecipientRule
{
    Charge,
    Exempt,
    Blocked,
}

public sealed record CalendarCspaBilling(
    Func<long, CancellationToken, ValueTask<int?>> ReadContactCostAsync,
    Func<long, CancellationToken, Func<long, ValueTask<CalendarCspaRecipientRule>>> RulesForSender,
    WalletTransactions? Wallets);


// server/src/services/calendar/{calendarMgrService,calendarProxyService,calendarPayloads,calendarRuntimeState}.js.
// Client callers: eve-logic, commit 1dbb5711a072a146e1d228365668ac05655eefe1,
// eve/client/script/ui/services/eveCalendarsvc.py: GetEventResponses, GetResponsesToEvent,
// GetEventsByMonthYear and GetEventDetails.
// Personal/corporation/alliance entries and responses:
// https://www.eveonline.com/news/view/introducing-eve-mobile-portal


/// <summary>Persisted calendar RPCs and their post-commit client notifications.</summary>
/// <remarks>Recurring global-event seeding remains a separate provider concern.</remarks>
[Service("calendarMgr")]
public sealed partial class CalendarMgrService
{
    private readonly ICalendarStore? _store;
    private readonly ICalendarAudienceReader? _audience;
    private readonly CharacterSessions? _sessions;
    private readonly Func<long, long, short, CancellationToken, ValueTask<bool>>? _canManageGroupEvent;
    private readonly Func<long, CancellationToken, ValueTask<(long CorporationId, long AllianceId)>>? _readCurrentGroups;
    private readonly CalendarCspaBilling? _cspaBilling;
    private readonly Func<long> _nowUnixMs;
    private readonly CalendarEventMutationGates _eventMutationGates = new();

    public CalendarMgrService() => _nowUnixMs = static () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public CalendarMgrService(
        ICalendarStore store,
        ICalendarAudienceReader? audience = null,
        CharacterSessions? sessions = null,
        Func<long, long, short, CancellationToken, ValueTask<bool>>? canManageGroupEvent = null,
        Func<long, CancellationToken, ValueTask<(long CorporationId, long AllianceId)>>? readCurrentGroups = null,
        Func<long>? nowUnixMs = null,
        CalendarCspaBilling? cspaBilling = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _audience = audience;
        _sessions = sessions;
        _canManageGroupEvent = canManageGroupEvent;
        _readCurrentGroups = readCurrentGroups;
        _cspaBilling = cspaBilling;
        _nowUnixMs = nowUnixMs ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }
    private ICalendarStore Store => _store ?? throw new InvalidOperationException("Host must inject the PostgreSQL calendar store.");

    [Method("GetResponsesForCharacter")]
    public async Task<PyValue> GetResponsesForCharacter(ServiceCall call)
    {
        var characterId = CalendarWire.CharacterId(call);
        var rows = await Store.GetResponsesForCharacterAsync(characterId, call.Cancellation);
        return new PyList(rows.Select(CalendarWire.ResponseForCharacter).ToArray());
    }

    [Method("GetResponsesToEvent")]
    public async Task<PyValue> GetResponsesToEvent(ServiceCall call)
    {
        var eventId = CalendarWire.LongArg(call, 0);
        var ownerId = CalendarWire.LongArg(call, 1);
        var calendarEvent = await Store.GetEventByIdAsync(eventId, call.Cancellation);
        if (calendarEvent is null) throw EventNotFound();
        if (calendarEvent.OwnerId != ownerId) throw ClientNotify("Calendar event owner mismatch.");
        if (!await CanViewEventAsync(calendarEvent, call))
            throw ClientNotify("You do not have access to those calendar responses.");
        var rows = await Store.GetResponsesToEventAsync(eventId, ownerId, call.Cancellation);
        if (_audience is not null && calendarEvent.Tag is CalendarTags.Corporation or CalendarTags.Alliance)
        {
            var memberIds = await _audience.GetMemberCharacterIdsAsync(
                calendarEvent.Tag, calendarEvent.OwnerId, call.Cancellation);
            rows = CalendarWire.IncludeGroupMembers(eventId, rows, memberIds);
        }
        return new PyList(rows.Select(CalendarWire.ResponseForEvent).ToArray());
    }

    [Method("CreatePersonalEvent")]
    public Task<PyValue> CreatePersonalEvent(ServiceCall call) => CreateEventAsync(call, CalendarTags.Personal, true);

    [Method("CreateCorporationEvent")]
    public Task<PyValue> CreateCorporationEvent(ServiceCall call) => CreateEventAsync(call, CalendarTags.Corporation, false);

    [Method("CreateAllianceEvent")]
    public Task<PyValue> CreateAllianceEvent(ServiceCall call) => CreateEventAsync(call, CalendarTags.Alliance, false);

    private async Task<PyValue> CreateEventAsync(ServiceCall call, short tag, bool personal)
    {
        var characterId = CalendarWire.CharacterId(call);
        var ownerId = CalendarWire.OwnerIdForCreate(call, tag);
        if (!personal && (_canManageGroupEvent is null ||
            !await _canManageGroupEvent(characterId, ownerId, tag, call.Cancellation)))
            throw ClientNotify(CalendarWire.GroupCreateDenied(tag));
        var dateTimeIndex = 0;
        var durationIndex = 1;
        var titleIndex = 2;
        var textIndex = 3;
        var importanceIndex = 4;
        IReadOnlyList<long> invitees = personal
            ? CalendarWire.CharacterIds(call.Arg(5)).Where(id => id > 0 && id != characterId).Distinct().ToArray()
            : Array.Empty<long>();
        var input = CalendarWire.ReadInput(call, dateTimeIndex, durationIndex, titleIndex, textIndex, importanceIndex, ownerId, characterId, tag);
        CalendarWire.Validate(input, invitees.Count);
        decimal? chargedBalance = null;
        var eventId = personal && invitees.Count > 0
            ? await Store.CreateEventAsync(input, invitees, call.Cancellation,
                async (connection, transaction, actualEventId, actualInvitees, cancellationToken) =>
                {
                    chargedBalance = await ApproveAndChargeCspaAsync(
                        call, connection, transaction, actualEventId, actualInvitees, "create", cancellationToken);
                })
            : await Store.CreateEventAsync(input, invitees, call.Cancellation);
        AnnounceCspaWalletBalance(characterId, chargedBalance);
        var created = await Store.GetEventByIdAsync(eventId, call.Cancellation);
        if (created is not null)
            await NotifyNewAsync(created, call, excludeCallingSession: personal);
        return new PyLong(eventId);
    }

    [Method("EditPersonalEvent")]
    public Task<PyValue> EditPersonalEvent(ServiceCall call) => EditEventAsync(call, CalendarTags.Personal);

    [Method("EditCorporationEvent")]
    public Task<PyValue> EditCorporationEvent(ServiceCall call) => EditEventAsync(call, CalendarTags.Corporation);

    [Method("EditAllianceEvent")]
    public Task<PyValue> EditAllianceEvent(ServiceCall call) => EditEventAsync(call, CalendarTags.Alliance);

    private async Task<PyValue> EditEventAsync(ServiceCall call, short expectedTag)
    {
        var eventId = CalendarWire.LongArg(call, 0);
        using var mutation = await _eventMutationGates.EnterAsync(eventId, call.Cancellation);
        var oldEventDateTime = CalendarWire.LongArg(call, 1);
        var calendarEvent = await Store.GetEventByIdAsync(eventId, call.Cancellation);
        if (calendarEvent is null) throw EventNotFound();
        if (calendarEvent.IsDeleted)
            throw ClientNotify("That calendar event has been deleted.");
        if (calendarEvent.Tag != expectedTag || !await CanManageAsync(calendarEvent, call))
            throw ClientNotify("You do not have permission to edit that calendar event.");
        if (calendarEvent.EventDateTime != oldEventDateTime)
            throw ClientNotify("The calendar event changed before it could be edited.");

        var input = CalendarWire.ReadInput(
            call, 2, 3, 4, 5, 6, calendarEvent.OwnerId, calendarEvent.CreatorId, expectedTag);
        CalendarWire.Validate(input, 0);
        if (!await Store.EditEventAsync(eventId, calendarEvent.OwnerId, oldEventDateTime, input, call.Cancellation))
        {
            var latest = await Store.GetEventByIdAsync(eventId, call.Cancellation);
            if (latest is null) throw EventNotFound();
            if (latest.IsDeleted) throw ClientNotify("That calendar event has been deleted.");
            throw ClientNotify("The calendar event changed before it could be edited.");
        }
        var updated = await Store.GetEventByIdAsync(eventId, call.Cancellation);
        if (updated is not null)
            await NotifyEditAsync(updated, oldEventDateTime, call);
        return PyNone.Instance;
    }

    [Method("DeleteEvent")]
    public async Task<PyValue> DeleteEvent(ServiceCall call)
    {
        var eventId = CalendarWire.LongArg(call, 0);
        using var mutation = await _eventMutationGates.EnterAsync(eventId, call.Cancellation);
        var ownerId = CalendarWire.LongArg(call, 1);
        var calendarEvent = await Store.GetEventByIdAsync(eventId, call.Cancellation);
        if (calendarEvent is null) throw EventNotFound();
        if (calendarEvent.OwnerId != ownerId) throw ClientNotify("Calendar event owner mismatch.");
        if (!await CanManageAsync(calendarEvent, call))
            throw ClientNotify("You do not have permission to delete that calendar event.");
        if (calendarEvent.IsDeleted)
            return PyNone.Instance;
        var recipients = await ListViewerCharacterIdsAsync(calendarEvent, call.Cancellation);
        var modified = CalendarWire.NowFileTime();
        if (!await Store.DeleteEventAsync(eventId, ownerId, modified, call.Cancellation))
        {
            var latest = await Store.GetEventByIdAsync(eventId, call.Cancellation);
            if (latest is { IsDeleted: true } && latest.OwnerId == ownerId)
                return PyNone.Instance;
            throw EventNotFound();
        }
        await NotifyRemoveAsync(calendarEvent with { IsDeleted = true, DateModified = modified }, true, call, recipients);
        return PyNone.Instance;
    }

    [Method("UpdateEventParticipants")]
    public async Task<PyValue> UpdateEventParticipants(ServiceCall call)
    {
        var eventId = CalendarWire.LongArg(call, 0);
        using var mutation = await _eventMutationGates.EnterAsync(eventId, call.Cancellation);
        var add = CalendarWire.CharacterIds(call.Arg(1));
        var remove = CalendarWire.CharacterIds(call.Arg(2));
        var calendarEvent = await Store.GetEventByIdAsync(eventId, call.Cancellation);
        if (calendarEvent is null) throw EventNotFound();
        if (!await CanManageAsync(calendarEvent, call))
            throw ClientNotify("You do not have permission to update event participants.");
        if (calendarEvent.Tag != CalendarTags.Personal)
            throw ClientNotify("Only personal events support invitee updates.");
        add = add.Where(id => id != calendarEvent.CreatorId).ToArray();
        remove = remove.Where(id => id != calendarEvent.CreatorId).ToArray();

        decimal? chargedBalance = null;
        var update = add.Count > 0
            ? await Store.UpdateParticipantsAsync(eventId, calendarEvent.OwnerId, add, remove, call.Cancellation,
                async (connection, transaction, actualEventId, actualInvitees, cancellationToken) =>
                {
                    chargedBalance = await ApproveAndChargeCspaAsync(
                        call, connection, transaction, actualEventId, actualInvitees, "participants", cancellationToken);
                })
            : await Store.UpdateParticipantsAsync(eventId, calendarEvent.OwnerId, add, remove, call.Cancellation);
        if (update.Result == CalendarParticipantUpdateResult.TooManyInvitees) throw CalendarWire.TooManyInvitees();
        if (update.Result != CalendarParticipantUpdateResult.Updated)
            throw EventNotFound();
        AnnounceCspaWalletBalance(CalendarWire.CharacterId(call), chargedBalance);
        if (update.Event is { } updated)
        {
            if (update.AddedCharacterIds.Count > 0 || update.RemovedCharacterIds.Count > 0)
                InvalidateResponses(updated, update.RetainedCharacterIds);
            await NotifyNewAsync(updated, call, characterIds: update.AddedCharacterIds);
            await NotifyRemoveAsync(updated, false, call, update.RemovedCharacterIds);
        }
        return PyNone.Instance;
    }

    private const int CspaWalletRefType = 35; // eve-logic eve/common/lib/appConst.py:675

    private async Task<decimal?> ApproveAndChargeCspaAsync(
        ServiceCall call, NpgsqlConnection connection, NpgsqlTransaction transaction, long eventId,
        IReadOnlyCollection<long> invitees, string operation, CancellationToken cancellationToken)
    {
        if (invitees.Count == 0) return null;
        var billing = _cspaBilling ?? throw new InvalidOperationException(
            "Personal calendar invitations require CSPA billing providers.");
        var senderId = CalendarWire.CharacterId(call);
        var readRule = billing.RulesForSender(senderId, cancellationToken);
        var charges = new List<(long RecipientId, int Cost)>();
        foreach (var recipientId in invitees.Distinct().Order())
        {
            switch (await readRule(recipientId))
            {
                case CalendarCspaRecipientRule.Exempt:
                    continue;
                case CalendarCspaRecipientRule.Blocked:
                    throw ClientNotify("A recipient blocks calendar invitations from your character.");
            }

            var cost = await billing.ReadContactCostAsync(recipientId, cancellationToken);
            if (cost is null)
                throw ClientNotify("A recipient blocks calendar invitations from unknown characters.");
            if (cost is < 0 or > 1_000_000)
                throw new InvalidOperationException("The persisted character CSPA charge is invalid.");
            if (cost > 0) charges.Add((recipientId, cost.Value));
        }

        var totalCost = charges.Sum(charge => (long)charge.Cost);
        if (totalCost == 0) return null;
        var approvedCost = call.Kwarg("approvedCost") switch
        {
            PyInt value => (long)value.Value,
            PyLong value => value.Value,
            _ => (long?)null,
        };
        if (approvedCost is not { } approved || approved < totalCost)
        {
            var totalCostIsk = totalCost.ToString("N2", CultureInfo.InvariantCulture) + " ISK";
            throw MachoErrors.ThrowUserError("ContactCostNotApproved",
                ("totalCost", new PyLong(totalCost)), ("totalCostISK", new PyStr(totalCostIsk)));
        }

        var wallets = billing.Wallets ?? throw new InvalidOperationException("CSPA charges require the wallet transaction provider.");
        decimal balance = 0;
        // Only newly invited recipients reach billing under the event lock. A later
        // reinvitation is a separate debit even if its RPC number or price is reused.
        var invitationBatch = Guid.NewGuid();
        foreach (var charge in charges)
        {
            balance = await wallets.AdjustAsync(
                connection, transaction, senderId, -charge.Cost, 0, CspaWalletRefType, string.Empty,
                _nowUnixMs(), $"calendar-cspa:{operation}:{invitationBatch:N}:{eventId}:{charge.RecipientId}",
                cancellationToken, referenceId: charge.RecipientId);
        }
        return balance;
    }

    private void AnnounceCspaWalletBalance(long characterId, decimal? balance)
    {
        if (balance is { } committedBalance)
            _cspaBilling?.Wallets?.AnnounceCommitted(new WalletBalanceChange(characterId, 1000, committedBalance));
    }

    [Method("SendEventResponse")]
    public async Task<PyValue> SendEventResponse(ServiceCall call)
    {
        var eventId = CalendarWire.LongArg(call, 0);
        using var mutation = await _eventMutationGates.EnterAsync(eventId, call.Cancellation);
        var ownerId = call.Arg(1) is PyNone ? (long?)null : CalendarWire.LongArg(call, 1);
        var response = CalendarWire.LongArg(call, 2);
        var characterId = CalendarWire.CharacterId(call);
        var calendarEvent = await Store.GetEventByIdAsync(eventId, call.Cancellation);
        if (calendarEvent is null) throw EventNotFound();
        if (ownerId is { } requestedOwner && calendarEvent.OwnerId != requestedOwner)
            throw ClientNotify("Calendar event owner mismatch.");
        if (!await CanViewEventAsync(calendarEvent, call))
            throw ClientNotify("You do not have access to that calendar event.");
        if (calendarEvent.OwnerId == characterId || calendarEvent.Tag == CalendarTags.Ccp)
            throw ClientNotify("You cannot respond to that calendar event.");
        if (calendarEvent.IsDeleted || calendarEvent.EventDateTime < Py.FileTimeFromUnixMs(_nowUnixMs()))
            throw ClientNotify("That calendar event is no longer open for responses.");
        if (calendarEvent.Tag == CalendarTags.Personal &&
            !await CalendarWire.CanRespondAsync(Store, calendarEvent, call, characterId))
            throw ClientNotify("You are not invited to that calendar event.");
        if (response is not (CalendarResponseStates.Accepted or CalendarResponseStates.Declined or CalendarResponseStates.Maybe))
            throw ClientNotify("Invalid calendar response.");
        var update = await Store.SendResponseAsync(eventId, calendarEvent.OwnerId, characterId, (short)response, call.Cancellation);
        if (!update.Updated || update.Event is null)
            throw ClientNotify(calendarEvent.Tag == CalendarTags.Personal
                ? "You are not invited to that calendar event."
                : "You do not have access to that calendar event.");
        await NotifyResponseAsync(update.Event, characterId, (short)response, call);
        return PyNone.Instance;
    }

    private async Task NotifyNewAsync(
        CalendarEvent calendarEvent, ServiceCall call, bool excludeCallingSession = false, IReadOnlyCollection<long>? characterIds = null)
    {
        var recipients = characterIds ?? await ListViewerCharacterIdsAsync(calendarEvent, call.Cancellation);
        var payload = new PyTuple([
            new PyLong(calendarEvent.EventId), new PyLong(calendarEvent.OwnerId), new PyLong(calendarEvent.EventDateTime),
            calendarEvent.Duration is { } duration ? new PyInt(duration) : PyNone.Instance,
            new PyStr(calendarEvent.Title), new PyInt(calendarEvent.Importance == 0 ? 0 : 1),
            calendarEvent.AutoEventType is { } autoEventType ? new PyInt(autoEventType) : PyNone.Instance,
            PyBool.True,
        ]);
        SendToCharacters(recipients, "OnNewCalendarEvent", payload,
            excludeCallingSession ? call.Session : null);
    }

    private async Task NotifyEditAsync(CalendarEvent calendarEvent, long oldEventDateTime, ServiceCall call)
    {
        var payload = new PyTuple([
            new PyLong(calendarEvent.EventId), new PyLong(calendarEvent.OwnerId), new PyLong(oldEventDateTime),
            new PyLong(calendarEvent.EventDateTime), calendarEvent.Duration is { } duration ? new PyInt(duration) : PyNone.Instance,
            new PyStr(calendarEvent.Title), new PyInt(calendarEvent.Importance == 0 ? 0 : 1),
            calendarEvent.AutoEventType is { } autoEventType ? new PyInt(autoEventType) : PyNone.Instance,
        ]);
        SendToCharacters(await ListViewerCharacterIdsAsync(calendarEvent, call.Cancellation), "OnEditCalendarEvent", payload);
    }

    private async Task NotifyRemoveAsync(
        CalendarEvent calendarEvent, bool isDeleted, ServiceCall call, IReadOnlyCollection<long>? characterIds = null)
    {
        var payload = new PyTuple([
            new PyLong(calendarEvent.EventId), new PyLong(calendarEvent.EventDateTime),
            isDeleted ? PyBool.True : PyBool.False,
        ]);
        SendToCharacters(characterIds ?? await ListViewerCharacterIdsAsync(calendarEvent, call.Cancellation),
            "OnRemoveCalendarEvent", payload);
    }

    private async Task NotifyResponseAsync(CalendarEvent calendarEvent, long responderId, int response, ServiceCall call)
    {
        if (_sessions is null) return;
        var eventId = new PyLong(calendarEvent.EventId);
        var ownerId = new PyLong(calendarEvent.OwnerId);
        if (_sessions.Of(responderId) is { } responder && !ReferenceEquals(responder, call.Session))
        {
            var row = Py.KeyVal([.. CalendarWire.EventRow(calendarEvent).Entries, new(new PyStr("flag"), ownerId)]);
            responder.SendNotification("OnEventResponseByExternal", "clientID", eventId, row, new PyInt(response));
        }
        IReadOnlyCollection<long> viewers;
        if (calendarEvent.Tag == CalendarTags.Alliance)
        {
            var candidates = _sessions.All()
                .Where(session => session.ClientId > 0).Select(session => session.CharacterId.GetValueOrDefault())
                .Where(id => id > 0 && id != responderId).ToArray();
            if (candidates.Length == 0 || _audience is null) return;
            viewers = await _audience.FilterAllianceMembersAsync(calendarEvent.OwnerId, candidates, call.Cancellation);
        }
        else
        {
            viewers = await ListViewerCharacterIdsAsync(calendarEvent, call.Cancellation);
        }
        InvalidateResponses(calendarEvent, viewers.Where(id => id != responderId));
    }

    private void InvalidateResponses(CalendarEvent calendarEvent, IEnumerable<long> viewers)
    {
        if (_sessions is null) return;
        var eventId = new PyLong(calendarEvent.EventId);
        var ownerId = new PyLong(calendarEvent.OwnerId);
        foreach (var id in viewers.Distinct())
        {
            if (_sessions.Of(id) is { ClientId: > 0 } viewer)
                viewer.Send(ClientCallRequest.Build(viewer.ClientId, viewer.UserId ?? 0, "objectCaching", "InvalidateCachedMethodCall",
                    [new PyStr("calendarMgr"), new PyStr("GetResponsesToEvent"), eventId, ownerId], ClientCallRequest.NextCallId()));
        }
    }

    private async Task<IReadOnlyCollection<long>> ListViewerCharacterIdsAsync(
        CalendarEvent calendarEvent, CancellationToken cancellationToken)
    {
        if (calendarEvent.Tag == CalendarTags.Personal)
        {
            var responses = await Store.GetResponsesToEventAsync(calendarEvent.EventId, calendarEvent.OwnerId, cancellationToken);
            return responses.Where(row => row.Status != CalendarResponseStates.Uninvited)
                .Select(row => row.CharacterId).Distinct().ToArray();
        }
        if (calendarEvent.Tag is CalendarTags.Corporation or CalendarTags.Alliance)
            return _audience is null
                ? Array.Empty<long>()
                : await _audience.GetMemberCharacterIdsAsync(calendarEvent.Tag, calendarEvent.OwnerId, cancellationToken);
        return _sessions?.All().Where(session => session.CharacterId is > 0)
            .Select(session => session.CharacterId!.Value).Distinct().ToArray() ?? Array.Empty<long>();
    }

    private void SendToCharacters(
        IEnumerable<long> characterIds, string notification, PyTuple payload, ClientSession? excludedSession = null)
    {
        if (_sessions is null) return;
        foreach (var characterId in characterIds.Where(id => id > 0).Distinct())
        {
            var session = _sessions.Of(characterId);
            if (session is not null && !ReferenceEquals(session, excludedSession))
                session.SendNotification(notification, "clientID", payload.Items.ToArray());
        }
    }

    private async Task<bool> CanViewEventAsync(CalendarEvent calendarEvent, ServiceCall call)
    {
        if (calendarEvent.Tag == CalendarTags.Personal)
            return await CalendarWire.CanViewAsync(Store, calendarEvent, call);
        var actorId = call.Session.CharacterId ?? 0;
        if (actorId <= 0 || _readCurrentGroups is null) return false;
        var groups = await _readCurrentGroups(actorId, call.Cancellation);
        return CalendarWire.CanViewFromGroups(calendarEvent, groups.CorporationId, groups.AllianceId);
    }

    private async Task<bool> CanManageAsync(CalendarEvent calendarEvent, ServiceCall call)
    {
        if (calendarEvent.AutoEventType is not null || !CalendarWire.CanManage(calendarEvent, call)) return false;
        if (calendarEvent.Tag == CalendarTags.Personal) return true;
        var actorId = call.Session.CharacterId ?? 0;
        return actorId > 0 && _canManageGroupEvent is not null &&
            await _canManageGroupEvent(actorId, calendarEvent.OwnerId, calendarEvent.Tag, call.Cancellation);
    }

    internal static MachoWrappedException ClientNotify(string notify) =>
        MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr(notify)));

    internal static MachoWrappedException EventNotFound() =>
        ClientNotify("Calendar event not found.");

    private sealed class CalendarEventMutationGates
    {
        private readonly object _sync = new();
        private readonly Dictionary<long, Gate> _gates = [];

        public async ValueTask<IDisposable> EnterAsync(long eventId, CancellationToken cancellationToken)
        {
            Gate gate;
            lock (_sync)
            {
                if (!_gates.TryGetValue(eventId, out gate!))
                    _gates[eventId] = gate = new Gate();
                gate.Users++;
            }

            try
            {
                await gate.Semaphore.WaitAsync(cancellationToken);
                return new Lease(this, eventId, gate);
            }
            catch
            {
                DropReference(eventId, gate);
                throw;
            }
        }

        private void Exit(long eventId, Gate gate)
        {
            lock (_sync)
            {
                gate.Semaphore.Release();
                DropReferenceLocked(eventId, gate);
            }
        }

        private void DropReference(long eventId, Gate gate)
        {
            lock (_sync)
                DropReferenceLocked(eventId, gate);
        }

        private void DropReferenceLocked(long eventId, Gate gate)
        {
            if (--gate.Users == 0)
            {
                _gates.Remove(eventId);
                gate.Semaphore.Dispose();
            }
        }

        private sealed class Gate
        {
            public SemaphoreSlim Semaphore { get; } = new(1, 1);
            public int Users { get; set; }
        }

        private sealed class Lease(CalendarEventMutationGates owner, long eventId, Gate gate) : IDisposable
        {
            private CalendarEventMutationGates? _owner = owner;

            public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Exit(eventId, gate);
        }
    }
}

/// <summary>Calendar month and event reads, addressed separately by the client's ProxySvc.</summary>
[Service("calendarProxy")]
public sealed partial class CalendarProxyService
{
    private readonly ICalendarStore? _store;
    private readonly Func<long, CancellationToken, ValueTask<(long CorporationId, long AllianceId)>>? _readCurrentGroups;

    public CalendarProxyService() { }
    public CalendarProxyService(
        ICalendarStore store,
        Func<long, CancellationToken, ValueTask<(long CorporationId, long AllianceId)>>? readCurrentGroups = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _readCurrentGroups = readCurrentGroups;
    }
    private ICalendarStore Store => _store ?? throw new InvalidOperationException("Host must inject the PostgreSQL calendar store.");

    [Method("GetEventList")]
    public async Task<PyValue> GetEventList(ServiceCall call)
    {
        var month = CalendarWire.IntArg(call, 0);
        var year = CalendarWire.IntArg(call, 1);
        var characterId = CalendarWire.CharacterId(call);
        var groups = await ReadCurrentGroupsAsync(characterId, call.Cancellation);
        var rows = await Store.ListMonthAsync(
            characterId, groups.CorporationId, groups.AllianceId, month, year, call.Cancellation);
        var visible = rows.Where(row => CalendarWire.CanViewFromGroups(row, groups.CorporationId, groups.AllianceId)).ToArray();
        return new PyTuple(
        [
            new PyList(visible.Where(row => row.Tag is CalendarTags.Personal or CalendarTags.Ccp or CalendarTags.Automated)
                .Select(CalendarWire.EventRow).ToArray()),
            new PyList(visible.Where(row => row.Tag == CalendarTags.Corporation).Select(CalendarWire.EventRow).ToArray()),
            new PyList(visible.Where(row => row.Tag == CalendarTags.Alliance).Select(CalendarWire.EventRow).ToArray()),
        ]);
    }

    [Method("GetEventDetails")]
    public async Task<PyValue> GetEventDetails(ServiceCall call)
    {
        var eventId = CalendarWire.LongArg(call, 0);
        var ownerId = CalendarWire.LongArg(call, 1);
        var calendarEvent = await Store.GetEventByIdAsync(eventId, call.Cancellation);
        if (calendarEvent is null) throw CalendarMgrService.EventNotFound();
        if (calendarEvent.OwnerId != ownerId)
            throw CalendarMgrService.ClientNotify("Calendar event owner mismatch.");
        var characterId = CalendarWire.CharacterId(call);
        var groups = await ReadCurrentGroupsAsync(characterId, call.Cancellation);
        var canView = calendarEvent.Tag == CalendarTags.Personal
            ? await CalendarWire.CanViewAsync(Store, calendarEvent, call)
            : CalendarWire.CanViewFromGroups(calendarEvent, groups.CorporationId, groups.AllianceId);
        if (!canView)
            throw CalendarMgrService.ClientNotify("You do not have access to that calendar event.");
        return CalendarWire.EventDetails(calendarEvent);
    }

    private async ValueTask<(long CorporationId, long AllianceId)> ReadCurrentGroupsAsync(
        long characterId, CancellationToken cancellationToken) =>
        characterId > 0 && _readCurrentGroups is not null
            ? await _readCurrentGroups(characterId, cancellationToken)
            : (0, 0);
}

/// <summary>Converts the native calendar model to the client's KeyVal and row-list wire shapes.</summary>
internal static class CalendarWire
{
    // eve-logic appConst.py (pinned client revision): corpRoleChatManager.
    private const long ChatManagerRole = 36_028_797_018_963_968L;

    public static long CharacterId(ServiceCall call) =>
        call.Session.CharacterId is long id && id > 0 ? id : throw CalendarMgrService.EventNotFound();

    public static long SessionId(ServiceCall call, string key, string alternate) =>
        call.Session.GetInt(key) ?? call.Session.GetInt(alternate) ?? 0;

    public static long LongArg(ServiceCall call, int index) => LongValue(call.Arg(index));

    public static int IntArg(ServiceCall call, int index) => checked((int)LongArg(call, index));

    private static long LongValue(PyValue value) => value switch
    {
        PyInt number => number.Value,
        PyLong number => number.Value,
        _ => throw new RpcArgumentException("Calendar RPC expected an integer argument."),
    };

    private static int? NullableInt(PyValue value) => value switch
    {
        PyNone => null,
        PyInt number => checked((int)number.Value),
        PyLong number => checked((int)number.Value),
        _ => throw new RpcArgumentException("Calendar RPC expected an integer or None."),
    };

    private static string StringValue(PyValue value) => value switch
    {
        var text when Eve.Macho.JsSemantics.StringValue(text) is not null => Eve.Macho.JsSemantics.StringValue(text)!,
        PyNone => string.Empty,
        _ => throw new RpcArgumentException("Calendar RPC expected text."),
    };

    public static IReadOnlyList<long> CharacterIds(PyValue value)
    {
        if (value is PyNone) return Array.Empty<long>();
        var values = value switch
        {
            PyList list => list.Items,
            PyTuple tuple => tuple.Items,
            _ => throw new RpcArgumentException("Calendar RPC expected a character ID list."),
        };
        return values.Select(LongValue).Where(id => id > 0).Distinct().ToArray();
    }

    public static CalendarEventInput ReadInput(
        ServiceCall call, int dateIndex, int durationIndex, int titleIndex, int textIndex, int importanceIndex,
        long ownerId, long creatorId, short tag) =>
        new(ownerId, creatorId, tag, LongArg(call, dateIndex),
            NullableInt(call.Arg(durationIndex)),
            StringValue(call.Arg(titleIndex)).Trim(),
            StringValue(call.Arg(textIndex)),
            IntArg(call, importanceIndex));

    public static void Validate(CalendarEventInput input, int inviteeCount)
    {
        if (string.IsNullOrWhiteSpace(input.Title))
            throw MachoErrors.ThrowUserError("CalendarEventMustSpecifyTitle");
        if (input.Title.Length > 40)
            throw MachoErrors.ThrowUserError("CalendarTitleTooLong");
        if (input.Text.Length > 500)
            throw CalendarMgrService.ClientNotify("Calendar event description is too long.");
        if (input.Duration is < 0)
            throw MachoErrors.ThrowUserError("CalendarInvalidDuration");
        if (inviteeCount > 50)
            throw TooManyInvitees();

        DateTime eventTime;
        try
        {
            eventTime = DateTime.FromFileTimeUtc(input.EventDateTime);
        }
        catch (ArgumentOutOfRangeException)
        {
            throw MachoErrors.ThrowUserError("CalendarCannotPlanThePast");
        }

        var now = DateTime.UtcNow;
        if (eventTime <= now)
            throw MachoErrors.ThrowUserError("CalendarCannotPlanThePast");
        var monthDistance = (eventTime.Year - now.Year) * 12 + eventTime.Month - now.Month;
        if (monthDistance > 12)
            throw MachoErrors.ThrowUserError("CalendarTooFarIntoFuture", ("numMonths", new PyInt(12)));
    }


    public static MachoWrappedException TooManyInvitees() =>
        CalendarMgrService.ClientNotify("Too many invitees selected for that event.");

    public static string GroupCreateDenied(short tag) => tag switch
    {
        CalendarTags.Corporation => "You do not have permission to create corporation calendar events.",
        CalendarTags.Alliance => "You do not have permission to create alliance calendar events.",
        _ => "You do not have permission to create that calendar event.",
    };

    public static long OwnerIdForCreate(ServiceCall call, short tag)
    {
        var characterId = CharacterId(call);
        if (tag == CalendarTags.Personal) return characterId;

        var permissionError = GroupCreateDenied(tag);
        var role = call.Session.GetInt("corprole") ?? 0;
        if ((role & ChatManagerRole) != ChatManagerRole)
            throw CalendarMgrService.ClientNotify(permissionError);

        var ownerId = tag switch
        {
            CalendarTags.Corporation => SessionId(call, "corpid", "corporationID"),
            CalendarTags.Alliance => SessionId(call, "allianceid", "allianceID"),
            _ => 0,
        };
        return ownerId > 0 ? ownerId : throw CalendarMgrService.ClientNotify(permissionError);
    }

    public static bool CanManage(CalendarEvent calendarEvent, ServiceCall call)
    {
        var characterId = call.Session.CharacterId ?? 0;
        var role = call.Session.GetInt("corprole") ?? 0;
        return calendarEvent.Tag switch
        {
            CalendarTags.Personal => calendarEvent.OwnerId == characterId && characterId > 0,
            CalendarTags.Corporation => calendarEvent.OwnerId == SessionId(call, "corpid", "corporationID") &&
                calendarEvent.OwnerId > 0 && (role & ChatManagerRole) == ChatManagerRole,
            CalendarTags.Alliance => calendarEvent.OwnerId == SessionId(call, "allianceid", "allianceID") &&
                calendarEvent.OwnerId > 0 && (role & ChatManagerRole) == ChatManagerRole,
            _ => false,
        };
    }

    public static bool CanViewFromGroups(CalendarEvent calendarEvent, long corporationId, long allianceId) =>
        calendarEvent.Tag switch
        {
            CalendarTags.Personal => true,
            CalendarTags.Corporation or CalendarTags.Automated => calendarEvent.OwnerId == corporationId && corporationId > 0,
            CalendarTags.Alliance => calendarEvent.OwnerId == allianceId && allianceId > 0,
            CalendarTags.Ccp => true,
            _ => false,
        };

    public static async Task<bool> CanViewAsync(ICalendarStore store, CalendarEvent calendarEvent, ServiceCall call)
    {
        if (calendarEvent.Tag != CalendarTags.Personal)
            return false;

        var characterId = call.Session.CharacterId ?? 0;
        if (calendarEvent.OwnerId == characterId && characterId > 0) return true;
        return await store.HasInvitationAsync(calendarEvent.EventId, characterId, call.Cancellation);
    }


    public static IReadOnlyList<CalendarResponse> IncludeGroupMembers(
        long eventId, IReadOnlyList<CalendarResponse> responses, IReadOnlyList<long> memberIds)
    {
        var byCharacter = responses.ToDictionary(row => row.CharacterId);
        foreach (var characterId in memberIds.Where(id => id > 0).Distinct())
            byCharacter.TryAdd(characterId,
                new CalendarResponse(eventId, characterId, CalendarResponseStates.Undecided));
        return byCharacter.Values.OrderBy(row => row.CharacterId).ToArray();
    }

    public static async Task<bool> CanRespondAsync(
        ICalendarStore store, CalendarEvent calendarEvent, ServiceCall call, long characterId)
    {
        return calendarEvent.Tag switch
        {
            CalendarTags.Personal when calendarEvent.OwnerId == characterId => true,
            CalendarTags.Personal => (await store.GetResponsesToEventAsync(
                calendarEvent.EventId, calendarEvent.OwnerId, call.Cancellation))
                .Any(response => response.CharacterId == characterId && response.Status != CalendarResponseStates.Uninvited),
            CalendarTags.Corporation => calendarEvent.OwnerId == SessionId(call, "corpid", "corporationID"),
            CalendarTags.Alliance => calendarEvent.OwnerId == SessionId(call, "allianceid", "allianceID"),
            _ => false,
        };
    }

    public static long NowFileTime() => DateTime.UtcNow.ToFileTimeUtc();

    public static PyDict EventRow(CalendarEvent value) => KeyVal(
        ("eventID", new PyLong(value.EventId)),
        ("ownerID", new PyLong(value.OwnerId)),
        ("creatorID", new PyLong(value.CreatorId)),
        ("eventDateTime", new PyLong(value.EventDateTime)),
        ("eventDuration", value.Duration is { } duration ? new PyInt(duration) : PyNone.Instance),
        ("eventTitle", new PyStr(value.Title)),
        ("importance", new PyInt(value.Importance)),
        ("dateModified", new PyLong(value.DateModified)),
        ("isDeleted", value.IsDeleted ? PyBool.True : PyBool.False),
        ("autoEventType", value.AutoEventType is { } autoEventType ? new PyInt(autoEventType) : PyNone.Instance));

    public static PyValue EventDetails(CalendarEvent value) => KeyValObject(
        ("eventText", new PyStr(value.Text)),
        ("creatorID", new PyLong(value.CreatorId)));

    public static PyValue ResponseForCharacter(CalendarResponse value) => KeyValObject(
        ("eventID", new PyLong(value.EventId)),
        ("status", new PyInt(value.Status)));

    public static PyValue ResponseForEvent(CalendarResponse value) => KeyValObject(
        ("characterID", new PyLong(value.CharacterId)),
        ("status", new PyInt(value.Status)));

    private static PyDict KeyVal(params (string Name, PyValue Value)[] fields) =>
        new(fields.Select(field =>
            new KeyValuePair<PyValue, PyValue>(new PyStr(field.Name), field.Value)).ToArray());

    private static PyValue KeyValObject(params (string Name, PyValue Value)[] fields) =>
        Py.KeyVal(fields.Select(field =>
            new KeyValuePair<PyValue, PyValue>(new PyStr(field.Name), field.Value)));
}
