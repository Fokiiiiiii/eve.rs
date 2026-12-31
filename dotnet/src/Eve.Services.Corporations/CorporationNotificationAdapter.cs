using Eve.Characters;
using Eve.Corporations;
using Eve.Macho;
using Eve.Marshal;

namespace Eve.Services.Corporations;

internal static class CorporationNotificationAdapter
{
    public static void OrganizationContactsUpdated(CharacterSessions? sessions,ServiceCall call,long ownerId,
        bool allianceOwner,IReadOnlyList<(long ContactId,double? RelationshipId,long? LabelMask)> updates)
    {
        if (sessions is null || updates.Count == 0) return;
        static PyValue Number(long value) => value is >= int.MinValue and <= int.MaxValue
            ? new PyInt(value)
            : new PyLong(value);
        var rows = new PyList([.. updates.Select(update => (PyValue)Py.Tuple(
            CorporationWire.Id(update.ContactId),
            update.RelationshipId is { } relationship ? Py.Number(relationship) : PyNone.Instance,
            update.LabelMask is { } labelMask ? Number(labelMask) : PyNone.Instance))]);
        call.Session.AfterResponse(() =>
        {
            var notice = new ClientNotification.Prepared("OnOrganizationContactsUpdated",
                allianceOwner ? "allianceid" : "corpid",CorporationWire.Id(ownerId),rows);
            foreach (var session in sessions.All())
            {
                var corporationId = session.GetInt("corporationID") ?? session.GetInt("corpid");
                var sessionAllianceId = session.GetInt("allianceID") ?? session.GetInt("allianceid");
                var matches = allianceOwner ? sessionAllianceId == ownerId : corporationId == ownerId;
                if (!matches) continue;
                Send(session,notice);
            }
        });
    }

    public static IReadOnlyList<(long ContactId,double? RelationshipId,long? LabelMask)> ChangedContacts(
        IReadOnlyList<CorporationContact> before,IReadOnlyList<CorporationContact> after)
    {
        var previous = before.ToDictionary(contact => contact.ContactId);
        return after.Where(contact => !previous.TryGetValue(contact.ContactId,out var old) ||
                old.RelationshipId != contact.RelationshipId || old.LabelMask != contact.LabelMask)
            .Select(contact =>
            {
                var existed = previous.TryGetValue(contact.ContactId,out var old);
                return (contact.ContactId,
                    existed && old is not null && old.RelationshipId == contact.RelationshipId ? null : (double?)contact.RelationshipId,
                    existed && old is not null && old.LabelMask == contact.LabelMask ? null : (long?)contact.LabelMask);
            })
            .ToArray();
    }

    public static IReadOnlyList<(long ContactId,double? RelationshipId,long? LabelMask)> ChangedContacts(
        IReadOnlyList<CorporationStore.AllianceContact> before,IReadOnlyList<CorporationStore.AllianceContact> after)
    {
        var previous = before.ToDictionary(contact => contact.ContactId);
        return after.Where(contact => !previous.TryGetValue(contact.ContactId,out var old) ||
                old.RelationshipId != contact.RelationshipId || old.LabelMask != contact.LabelMask)
            .Select(contact =>
            {
                var existed = previous.TryGetValue(contact.ContactId,out var old);
                return (contact.ContactId,
                    existed && old is not null && old.RelationshipId == contact.RelationshipId ? null : (double?)contact.RelationshipId,
                    existed && old is not null && old.LabelMask == contact.LabelMask ? null : (long?)contact.LabelMask);
            })
            .ToArray();
    }

    public static void MemberChanged(CharacterSessions? sessions,ServiceCall? call,long corporationId,long characterId,
        Member? before,Member? after)
    {
        if (sessions is null || before == after) return;
        PyValue[] payload = [CorporationWire.Id(corporationId),CorporationWire.Id(characterId),MemberChange(before,after)];
        void Notify()
        {
            IEnumerable<ClientSession> recipients = sessions.OfCorporation(corporationId);
            if (before is not null && before.CorporationId != corporationId)
                recipients = recipients.Concat(sessions.OfCorporation(before.CorporationId));
            if (after is not null && after.CorporationId != corporationId && after.CorporationId != before?.CorporationId)
                recipients = recipients.Concat(sessions.OfCorporation(after.CorporationId));
            var sent = new HashSet<ClientSession>();
            var notice = new ClientNotification.Prepared("OnCorporationMemberChanged","corpid",payload);
            foreach (var session in recipients)
                if (sent.Add(session))
                    Send(session,notice);
            if (sessions.Of(characterId) is { } member && sent.Add(member))
                Send(member,"OnCorporationMemberChanged","clientID",payload);
        }

        if (call is null)
            Notify();
        else
            call.Session.AfterResponse(Notify);
    }

    public static void MemberRolesChanged(CharacterSessions sessions,long corporationId,Member before,Member after)
    {
        var change = MemberChange(before,after);
        if (change.Entries.Count == 0) return;
        PyValue[] payload = [CorporationWire.Id(corporationId),CorporationWire.Id(after.CharacterId),change];
        var notice = new ClientNotification.Prepared("OnCorporationMemberChanged","corpid",payload);
        foreach (var session in sessions.OfCorporation(corporationId))
            Send(session,notice);
    }

    public static void TitleChanged(CharacterSessions? sessions,ServiceCall call,long corporationId,
        CorporationTitle? before,CorporationTitle? after)
    {
        if (sessions is null) return;
        var titleId = after?.Id ?? before?.Id ?? 0;
        PyValue[] payload = [CorporationWire.Id(corporationId),new PyInt(titleId),TitleChange(before,after)];
        call.Session.AfterResponse(() =>
        {
            var notice = new ClientNotification.Prepared("OnTitleChanged","corpid",payload);
            foreach (var session in sessions.OfCorporation(corporationId))
                Send(session,notice);
        });
    }

    public static void ApplicationChanged(CharacterSessions? sessions,ServiceCall call,long corporationId,
        long applicantId,long applicationId,PyValue applicationRow,IEnumerable<long> recipientIds)
    {
        if (sessions is null) return;
        var ids = recipientIds.Distinct().ToArray();
        PyValue[] args = [CorporationWire.Id(corporationId),CorporationWire.Id(applicantId),
            CorporationWire.Id(applicationId),applicationRow];
        call.Session.AfterResponse(() =>
        {
            var targets = new HashSet<ClientSession>();
            foreach (var id in ids)
                if (sessions.Of(id) is { } recipient) targets.Add(recipient);
            if (call.Session.CharacterId is { } actor && ids.Contains(actor)) targets.Add(call.Session);
            var notice = new ClientNotification.Prepared("OnCorporationApplicationChanged","clientID",args);
            foreach (var recipient in targets)
                Send(recipient,notice);
        });
    }

    public static void MedalsReceived(CharacterSessions? sessions,ServiceCall call,IEnumerable<long> recipients)
    {
        if (sessions is null) return;
        var uniqueRecipients = recipients.Distinct().ToArray();
        call.Session.AfterResponse(() =>
        {
            var notice = new ClientNotification.Prepared("OnMedalIssued","clientID");
            foreach (var id in uniqueRecipients)
                if (sessions.Of(id) is { } member)
                    Send(member,notice);
        });
    }

    public static void CorporationMedalAdded(CharacterSessions? sessions,ServiceCall call,long corporationId,long medalId)
    {
        if (sessions is null) return;
        call.Session.AfterResponse(() =>
        {
            var notice = new ClientNotification.Prepared("OnCorporationMedalAdded","corpid",CorporationWire.Id(medalId));
            foreach (var session in sessions.OfCorporation(corporationId))
                Send(session,notice);
        });
    }

    public static void CorporationChanged(CharacterSessions? sessions,ServiceCall call,long corporationId,
        string name,PyValue before,PyValue after)
    {
        if (sessions is null || before.Equals(after)) return;
        CorporationChanged(sessions,call,corporationId,Py.Dict((name,new PyList([before,after]))));
    }

    public static void CorporationChanged(CharacterSessions? sessions,ServiceCall call,long corporationId,PyDict change)
    {
        if (sessions is null || change.Entries.Count == 0) return;
        call.Session.AfterResponse(() => SendCorporationChange(sessions,corporationId,change));
    }

    public static void CorporationChanged(CharacterSessions? sessions,long corporationId,string name,
        PyValue before,PyValue after)
    {
        if (sessions is null || before.Equals(after)) return;
        SendCorporationChange(sessions,corporationId,Py.Dict((name,new PyList([before,after]))));
    }

    private static void SendCorporationChange(CharacterSessions sessions,long corporationId,PyDict change)
    {
        // bco_corporations caches other corporations too. Keep settings outside CORPORATION_HEADER local.
        var membersOnly = change.Entries.Any(entry => entry.Key is PyStr
            { Value: "acceptStructures" or "restrictCorpMails" or "structureReinforceDefault" or "solarSystemID" });
        var notice = new ClientNotification.Prepared("OnCorporationChanged",membersOnly ? "ownerid" : "clientID",
            CorporationWire.Id(corporationId),change);
        foreach (var session in membersOnly ? sessions.OfCorporation(corporationId) : sessions.All())
            Send(session,notice);
    }

      public static void WarChanged(CharacterSessions? sessions,ServiceCall call,long declaredById,long againstId,PyValue war,
          IEnumerable<long>? previousAllies = null)
      {
          if (sessions is null || war is not PyObject { Args: PyDict fields }) return;
          var owners = WarOwners(declaredById, againstId, fields, previousAllies);
          var changes = new PyDict(fields.Entries.Select(entry =>
              new KeyValuePair<PyValue,PyValue>(entry.Key,new PyList([PyNone.Instance,entry.Value]))).ToArray());
          PyValue[] payload = [war,owners,changes];
          call.Session.AfterResponse(() =>
          {
              var notice = new ClientNotification.Prepared("OnWarChanged","ownerid",payload);
              foreach (var session in sessions.All())
                  Send(session,notice);
          });
      }

    public static void WarChangedBackground(
        CharacterSessions? sessions, long declaredById, long againstId, PyValue war, IEnumerable<long>? previousAllies = null)
    {
        if (sessions is null || war is not PyObject { Args: PyDict fields }) return;
        var owners = WarOwners(declaredById, againstId, fields, previousAllies);
        var changes = new PyDict(fields.Entries.Select(entry =>
            new KeyValuePair<PyValue, PyValue>(entry.Key, new PyList([PyNone.Instance, entry.Value]))).ToArray());
        PyValue[] payload = [war, owners, changes];
        var notice = new ClientNotification.Prepared("OnWarChanged","ownerid",payload);
        foreach (var session in sessions.All())
            Send(session,notice);
    }

    private static PyValue WarOwners(long declaredById, long againstId, PyDict fields, IEnumerable<long>? previousAllies)
    {
        var allies = fields.Entries.FirstOrDefault(entry => entry.Key is PyStr { Value: "allies" }).Value as PyDict;
        return PyValue.PythonSet(new PyValue[] { new PyInt(declaredById), new PyInt(againstId) }
            .Concat(allies?.Entries.Select(entry => entry.Key) ?? [])
            .Concat((previousAllies ?? []).Select(id => (PyValue)new PyInt(id)))
            .Select(id => id is PyLong number ? new PyInt(number.Value) : id).Distinct());
    }

    public static void RecruitmentAdChanged(CharacterSessions? sessions,ServiceCall call)
    {
        if (sessions is null) return;
        call.Session.AfterResponse(() =>
        {
            var notice = new ClientNotification.Prepared("OnCorporationRecruitmentAdChanged","ownerid");
            foreach (var session in sessions.All())
                Send(session,notice);
        });
    }

    public static void CorporationWelcomeMailChanged(CharacterSessions? sessions,ServiceCall call,long corporationId,
        long characterId,long changeFiletime)
    {
        if (sessions is null) return;
        call.Session.AfterResponse(() =>
        {
            var notice = new ClientNotification.Prepared("OnCorporationWelcomeMailChanged","ownerid",CorporationWire.Id(characterId),
                    new PyLong(changeFiletime));
            foreach (var session in sessions.OfCorporation(corporationId))
                Send(session,notice);
        });
    }

    public static void MutualWarsUpdated(CharacterSessions? sessions, ServiceCall call, params long[] ownerIds)
    {
        if (sessions is null) return;
        var owners = ownerIds.Where(id => id > 0).ToHashSet();
        if (owners.Count == 0) return;
        call.Session.AfterResponse(() =>
        {
            var notice = new ClientNotification.Prepared("OnMutualWarsUpdated_Remote", "clientID");
            foreach (var session in sessions.All())
            {
                var corporationId = session.GetInt("corporationID") ?? session.GetInt("corpid") ?? 0;
                var allianceId = session.GetInt("allianceID") ?? session.GetInt("allianceid") ?? 0;
                if (!owners.Contains(corporationId) && !owners.Contains(allianceId))
                    continue;
                Send(session,notice);
            }
        });
    }

    private static PyDict MemberChange(Member? before,Member? after)
    {
        var changes = new List<KeyValuePair<PyValue,PyValue>>();
        void Add(string name,PyValue oldValue,PyValue newValue)
        {
            if (oldValue.Equals(newValue)) return;
            changes.Add(new(new PyStr(name),new PyList([oldValue,newValue])));
        }
        Add("characterID",CorporationWire.Id(before?.CharacterId),CorporationWire.Id(after?.CharacterId));
        Add("corporationID",CorporationWire.Id(before?.CorporationId),CorporationWire.Id(after?.CorporationId));
        Add("startDate",before is null ? PyNone.Instance : CorporationWire.Time(before.StartedMs),
            after is null ? PyNone.Instance : CorporationWire.Time(after.StartedMs));
        Add("title",before is null ? PyNone.Instance : new PyWString(before.Title),
            after is null ? PyNone.Instance : new PyWString(after.Title));
        Add("divisionID",before is null ? PyNone.Instance : new PyInt(before.DivisionId),
            after is null ? PyNone.Instance : new PyInt(after.DivisionId));
        Add("squadronID",before is null ? PyNone.Instance : new PyInt(before.SquadronId),
            after is null ? PyNone.Instance : new PyInt(after.SquadronId));
        Add("roles",before is null ? PyNone.Instance : new PyLong(before.Masks.Roles),
            after is null ? PyNone.Instance : new PyLong(after.Masks.Roles));
        Add("grantableRoles",before is null ? PyNone.Instance : new PyLong(before.Masks.GrantableRoles),
            after is null ? PyNone.Instance : new PyLong(after.Masks.GrantableRoles));
        Add("rolesAtHQ",before is null ? PyNone.Instance : new PyLong(before.Masks.AtHq),
            after is null ? PyNone.Instance : new PyLong(after.Masks.AtHq));
        Add("grantableRolesAtHQ",before is null ? PyNone.Instance : new PyLong(before.Masks.GrantableHq),
            after is null ? PyNone.Instance : new PyLong(after.Masks.GrantableHq));
        Add("rolesAtBase",before is null ? PyNone.Instance : new PyLong(before.Masks.AtBase),
            after is null ? PyNone.Instance : new PyLong(after.Masks.AtBase));
        Add("grantableRolesAtBase",before is null ? PyNone.Instance : new PyLong(before.Masks.GrantableBase),
            after is null ? PyNone.Instance : new PyLong(after.Masks.GrantableBase));
        Add("rolesAtOther",before is null ? PyNone.Instance : new PyLong(before.Masks.AtOther),
            after is null ? PyNone.Instance : new PyLong(after.Masks.AtOther));
        Add("grantableRolesAtOther",before is null ? PyNone.Instance : new PyLong(before.Masks.GrantableOther),
            after is null ? PyNone.Instance : new PyLong(after.Masks.GrantableOther));
        Add("baseID",CorporationWire.Id(before?.BaseId),CorporationWire.Id(after?.BaseId));
        Add("titleMask",before is null ? PyNone.Instance : new PyInt(before.TitleMask),
            after is null ? PyNone.Instance : new PyInt(after.TitleMask));
        Add("blockRoles",before is null || !before.BlockRoles ? PyNone.Instance : new PyLong(1),
            after is null || !after.BlockRoles ? PyNone.Instance : new PyLong(1));
        Add("accountKey",before is null ? PyNone.Instance : new PyInt(before.AccountKey),
            after is null ? PyNone.Instance : new PyInt(after.AccountKey));
        return new PyDict(changes);
    }

    private static PyDict TitleChange(CorporationTitle? before,CorporationTitle? after)
    {
        var changes = new List<KeyValuePair<PyValue,PyValue>>();
        void Add(string name,PyValue oldValue,PyValue newValue)
        {
            if (oldValue.Equals(newValue)) return;
            changes.Add(new(new PyStr(name),new PyList([oldValue,newValue])));
        }
        Add("titleID",before is null ? PyNone.Instance : new PyInt(before.Id),
            after is null ? PyNone.Instance : new PyInt(after.Id));
        Add("titleName",before is null ? PyNone.Instance : new PyWString(before.Name),
            after is null ? PyNone.Instance : new PyWString(after.Name));
        Add("roles",before is null ? PyNone.Instance : new PyLong(before.Masks.Roles),
            after is null ? PyNone.Instance : new PyLong(after.Masks.Roles));
        Add("grantableRoles",before is null ? PyNone.Instance : new PyLong(before.Masks.GrantableRoles),
            after is null ? PyNone.Instance : new PyLong(after.Masks.GrantableRoles));
        Add("rolesAtHQ",before is null ? PyNone.Instance : new PyLong(before.Masks.AtHq),
            after is null ? PyNone.Instance : new PyLong(after.Masks.AtHq));
        Add("grantableRolesAtHQ",before is null ? PyNone.Instance : new PyLong(before.Masks.GrantableHq),
            after is null ? PyNone.Instance : new PyLong(after.Masks.GrantableHq));
        Add("rolesAtBase",before is null ? PyNone.Instance : new PyLong(before.Masks.AtBase),
            after is null ? PyNone.Instance : new PyLong(after.Masks.AtBase));
        Add("grantableRolesAtBase",before is null ? PyNone.Instance : new PyLong(before.Masks.GrantableBase),
            after is null ? PyNone.Instance : new PyLong(after.Masks.GrantableBase));
        Add("rolesAtOther",before is null ? PyNone.Instance : new PyLong(before.Masks.AtOther),
            after is null ? PyNone.Instance : new PyLong(after.Masks.AtOther));
        Add("grantableRolesAtOther",before is null ? PyNone.Instance : new PyLong(before.Masks.GrantableOther),
            after is null ? PyNone.Instance : new PyLong(after.Masks.GrantableOther));
        return new PyDict(changes);
    }

    private static void Send(ClientSession session,ClientNotification.Prepared notice)
    {
        try { session.SendNotification(notice); }
        catch (Exception) { }
    }

    private static void Send(ClientSession session,string name,string idType,params PyValue[] payload)
    {
        try { session.SendNotification(name,idType,payload); }
        catch (Exception) { }
    }

    public static void AllianceMemberChanged(CharacterSessions? sessions,ServiceCall call,long allianceId,
        long corporationId,Eve.Corporations.AllianceMember? before,Eve.Corporations.AllianceMember? after)
    {
        if (sessions is null) return;
        call.Session.AfterResponse(() =>
        {
            var targets = sessions.All()
                .Where(session => session.GetInt("allianceid") == allianceId ||
                    session.GetInt("corpid") == corporationId)
                .ToHashSet();
            targets.Add(call.Session);
            foreach (var session in targets)
            {
                var change = AllianceMemberChange(before,after,session.GetInt("corpid") == corporationId);
                if (change.Entries.Count > 0)
                    Send(session,"OnAllianceMemberChanged","ownerid",
                        CorporationWire.Id(allianceId),CorporationWire.Id(corporationId),change);
            }
        });
    }

    public static void AllianceMemberChanged(CharacterSessions? sessions,long allianceId,long corporationId,
        Eve.Corporations.AllianceMember? before,Eve.Corporations.AllianceMember? after)
    {
        if (sessions is null) return;
        foreach (var session in sessions.All()
                     .Where(session => session.GetInt("allianceid") == allianceId ||
                         session.GetInt("corpid") == corporationId))
        {
            var change = AllianceMemberChange(before,after,session.GetInt("corpid") == corporationId);
            if (change.Entries.Count > 0)
                Send(session,"OnAllianceMemberChanged","ownerid",
                    CorporationWire.Id(allianceId),CorporationWire.Id(corporationId),change);
        }
    }

    public static void AllianceChanged(CharacterSessions? sessions,ServiceCall call,long allianceId,
        IReadOnlyList<(string Key,PyValue Value)>? before,IReadOnlyList<(string Key,PyValue Value)>? after)
    {
        if (sessions is null) return;
        var change = AllianceChange(before,after);
        if (change.Entries.Count == 0) return;
        PyValue[] payload = [CorporationWire.Id(allianceId),change];
        call.Session.AfterResponse(() =>
        {
            var targets = sessions.All().ToHashSet();
            targets.Add(call.Session);
            var notice = new ClientNotification.Prepared("OnAllianceChanged","ownerid",payload);
            foreach (var session in targets)
                Send(session,notice);
        });
    }

    public static void AllianceChanged(CharacterSessions? sessions,long allianceId,
        IReadOnlyList<(string Key,PyValue Value)>? before,IReadOnlyList<(string Key,PyValue Value)>? after)
    {
        if (sessions is null) return;
        var change = AllianceChange(before,after);
        if (change.Entries.Count == 0) return;
        PyValue[] payload = [CorporationWire.Id(allianceId),change];
        var notice = new ClientNotification.Prepared("OnAllianceChanged","ownerid",payload);
        foreach (var session in sessions.All())
            Send(session,notice);
    }

    public static void AllianceApplicationChanged(CharacterSessions? sessions,ServiceCall call,long allianceId,
        long corporationId,Eve.Corporations.AllianceApplication? before,Eve.Corporations.AllianceApplication? after,
        IEnumerable<long> recipientCharacterIds)
    {
        if (sessions is null) return;
        var change = AllianceApplicationChange(before,after);
        if (change.Entries.Count == 0) return;
        var recipients = recipientCharacterIds.Distinct().ToArray();
        PyValue[] payload = [CorporationWire.Id(allianceId),CorporationWire.Id(corporationId),change];
        call.Session.AfterResponse(() =>
        {
            var targets = new HashSet<ClientSession>();
            foreach (var recipientId in recipients)
                if (sessions.Of(recipientId) is { } session)
                    targets.Add(session);
            if (call.Session.CharacterId is { } actor && recipients.Contains(actor))
                targets.Add(call.Session);
            var notice = new ClientNotification.Prepared("OnAllianceApplicationChanged","ownerid",payload);
            foreach (var session in targets)
                Send(session,notice);
        });
    }

    public static async Task<IReadOnlyList<long>> AllianceApplicationRecipientCharacterIdsAsync(
        Eve.Corporations.CorporationStore store,long allianceId,long applicantCorporationId,
        CancellationToken token = default)
    {
        var recipients = new HashSet<long>();
        await AddDirectors(applicantCorporationId);
        if (await store.AllianceAsync(allianceId,token) is { Deleted:false,ActiveExecutorId: { } executorId })
            await AddDirectors(executorId);
        return [.. recipients];

        async Task AddDirectors(long corporationId)
        {
            var corporation = await store.GetAsync(corporationId,token);
            if (corporation is null || corporation.IsNpc || corporation.Deleted) return;
            var titles = await store.TitlesAsync(corporationId,token);
            foreach (var member in await store.MembersAsync(corporationId,token))
                if ((Eve.Corporations.CorporationRoles.Session(corporation,member,null,titles).AtAll &
                    Eve.Corporations.CorporationRoles.Director) != 0)
                    recipients.Add(member.CharacterId);
        }
    }

    public static void AllianceRelationshipChanged(CharacterSessions? sessions,ServiceCall call,long allianceId,
        long toId,double? before,double? after,IEnumerable<long> memberCorporations)
    {
        if (sessions is null) return;
        var changes = new List<KeyValuePair<PyValue,PyValue>>();
        void Add(string name,PyValue oldValue,PyValue newValue)
        {
            if (!oldValue.Equals(newValue))
                changes.Add(new(new PyStr(name),new PyList([oldValue,newValue])));
        }
        Add("toID",before is null ? PyNone.Instance : new PyInt(toId),after is null ? PyNone.Instance : new PyInt(toId));
        Add("relationship",before is { } old ? Py.Number(old) : PyNone.Instance,
            after is { } current ? Py.Number(current) : PyNone.Instance);
        if (changes.Count == 0) return;
        PyValue[] payload = [CorporationWire.Id(allianceId),CorporationWire.Id(toId),new PyDict(changes)];
        call.Session.AfterResponse(() =>
        {
            var targets = new HashSet<ClientSession>();
            foreach (var corporationId in memberCorporations.Distinct())
                foreach (var session in sessions.OfCorporation(corporationId))
                    targets.Add(session);
            targets.Add(call.Session);
            var notice = new ClientNotification.Prepared("OnAllianceRelationshipChanged","ownerid",payload);
            foreach (var session in targets)
                Send(session,notice);
        });
    }

    private static PyDict AllianceApplicationChange(Eve.Corporations.AllianceApplication? before,
        Eve.Corporations.AllianceApplication? after)
    {
        var changes = new List<KeyValuePair<PyValue,PyValue>>();
        void Add(string name,PyValue oldValue,PyValue newValue)
        {
            if (!oldValue.Equals(newValue))
                changes.Add(new(new PyStr(name),new PyList([oldValue,newValue])));
        }
        Add("allianceID",CorporationWire.Id(before?.AllianceId),CorporationWire.Id(after?.AllianceId));
        Add("corporationID",CorporationWire.Id(before?.CorporationId),CorporationWire.Id(after?.CorporationId));
        Add("applicationText",before is null ? PyNone.Instance : new PyWString(before.Text),
            after is null ? PyNone.Instance : new PyWString(after.Text));
        Add("state",before is null ? PyNone.Instance : new PyInt(before.Status),
            after is null ? PyNone.Instance : new PyInt(after.Status));
        Add("applicationDateTime",before is null ? PyNone.Instance : CorporationWire.Time(before.CreatedMs),
            after is null ? PyNone.Instance : CorporationWire.Time(after.CreatedMs));
        return new PyDict(changes);
    }

    private static PyDict AllianceMemberChange(Eve.Corporations.AllianceMember? before,
        Eve.Corporations.AllianceMember? after,bool revealSupport)
    {
        var changes = new List<KeyValuePair<PyValue,PyValue>>();
        void Add(string name,PyValue oldValue,PyValue newValue)
        {
            if (before is null || after is null || !oldValue.Equals(newValue))
                changes.Add(new(new PyStr(name),new PyList([oldValue,newValue])));
        }
        Add("corporationID",CorporationWire.Id(before?.CorporationId),CorporationWire.Id(after?.CorporationId));
        Add("allianceID",CorporationWire.Id(before?.AllianceId),CorporationWire.Id(after?.AllianceId));
        Add("chosenExecutorID",revealSupport ? CorporationWire.Id(before?.ChosenExecutorId) : PyNone.Instance,
            revealSupport ? CorporationWire.Id(after?.ChosenExecutorId) : PyNone.Instance);
        Add("startDate",before is null ? PyNone.Instance : CorporationWire.Time(before.StartedMs),
            after is null ? PyNone.Instance : CorporationWire.Time(after.StartedMs));
        Add("deleted",before is null ? PyNone.Instance : new PyInt(0),
            after is null ? PyNone.Instance : new PyInt(0));
        return new PyDict(changes);
    }

    private static PyDict AllianceChange(IReadOnlyList<(string Key,PyValue Value)>? before,
        IReadOnlyList<(string Key,PyValue Value)>? after)
    {
        var changes = new List<KeyValuePair<PyValue,PyValue>>();
        var fields = after ?? before ?? [];
        PyValue Value(IReadOnlyList<(string Key,PyValue Value)>? values,string key)
        {
            if (values is not null)
                foreach (var field in values)
                    if (field.Key == key) return field.Value;
            return PyNone.Instance;
        }
        foreach (var field in fields)
        {
            var oldValue = Value(before,field.Key);
            var newValue = Value(after,field.Key);
            if (before is null || !oldValue.Equals(newValue))
                changes.Add(new(new PyStr(field.Key),new PyList([oldValue,newValue])));
        }
        if (before is not null && after is not null && changes.Any(entry =>
            entry.Key is PyStr { Value: "executorCorpID" } &&
            entry.Value is PyList values && values.Items.Any(value => value is PyNone)))
        {
            // The client classifies a delta with only null old or new values as an insertion or removal.
            var id = Value(after, "allianceID");
            changes.Add(new(new PyStr("allianceID"), new PyList([id, id])));
        }
        return new PyDict(changes);
    }
}
