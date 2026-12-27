using System.Collections.Concurrent;
using Eve.Characters;
using Eve.Corporations;
using Eve.Macho;
using Eve.Marshal;

namespace Eve.Services.Corporations;

public sealed record AllianceSovSnapshot(
    IReadOnlyDictionary<long,long?> ClaimAllianceIdsBySolarSystemId,
    IReadOnlyDictionary<long,(long? AllianceId,long? HubId)> HubsBySolarSystemId,
    long? NextVulnerabilityWindowEndFileTime)
{
    public IReadOnlyDictionary<long,long?> ClaimStructureIdsBySolarSystemId { get; init; } =
        new Dictionary<long,long?>();
    public IReadOnlyDictionary<long,IReadOnlyList<AllianceSovStructure>> StructuresBySolarSystemId { get; init; } =
        new Dictionary<long,IReadOnlyList<AllianceSovStructure>>();
}

public sealed record AllianceSovStructure(
    long ItemId,
    long SolarSystemId,
    long? CorporationId,
    long? AllianceId,
    int? CampaignEventType,
    long? CampaignStartTimeFileTime,
    IReadOnlyDictionary<long,double>? CampaignScoresByTeam,
    long? VulnerableStartTimeFileTime,
    long? VulnerableEndTimeFileTime,
    double DefenseMultiplier);

public sealed record AllianceOwnerLookupRecord(long Id, string Name, int TypeId, int Gender);

public static class EveOwnerTypeIds
{
    public const int Character = 1373;
    public const int Corporation = 2;
    public const int Alliance = 16159;
    public const int Faction = 30;
}

[Service("allianceRegistry")]
public sealed partial class AllianceRegistryService(CorporationStore store,PgCharacterStore characters,Func<long> now,AllianceApplicationScheduleCallback? scheduleAllianceApplication = null,Action? wakeAllianceApplicationScheduler = null,Eve.Relations.RelationStore? relations = null,Func<long,CancellationToken,Task<AllianceSovSnapshot?>>? readSovSnapshot = null,CharacterSessions? characterSessions = null,Func<IReadOnlyList<long>,CancellationToken,Task<IReadOnlyDictionary<long,AllianceOwnerLookupRecord>>>? readStaticOwners = null,Func<ServiceCall,long,long,CancellationToken,ValueTask<bool>>? validateWarHQ = null,Func<IReadOnlyList<long>,CancellationToken,ValueTask<IReadOnlyDictionary<long,bool>>>? readWarEligibility = null) : IBoundObjectReleaseHandler
{
public AllianceRegistryService(CorporationStore store, PgCharacterStore characters, Func<long> now,
        Func<long, CancellationToken, Task>? legacyAffiliationChanged)
        : this(store, characters, now)
    {
        _ = legacyAffiliationChanged;
    }

    public Func<CancellationToken, Task<Action?>>? PlanSharedFolderAffiliationChangesAsync { get; set; }
    private readonly ConcurrentDictionary<string,long> _alliancesByObject = new(StringComparer.Ordinal);
    private const int MaxAllianceContactIds = 500;

    private static readonly Descriptor AllianceDescriptor = CorporationWire.DescriptorOf(
        ("allianceID",3),("allianceName",130),("shortName",130),("executorCorpID",3),("creatorCorpID",3),
        ("creatorCharID",3),("warFactionID",3),("description",130),("url",130),("startDate",64),
        ("memberCount",3),("dictatorial",11),("allowWar",11),("currentCapital",3),("currentPrimeHour",2),
        ("newPrimeHour",2),("newPrimeHourValidAfter",64),("deleted",11));

    private static readonly string[] AllianceHeader = [.. AllianceDescriptor.Columns.Select(column => column.Name)];

    internal static (string Key,PyValue Value)[] AllianceFields(
        Alliance a,
        long memberCount,
        short currentPrimeHour = 0,
        short newPrimeHour = 0,
        long newPrimeHourValidAfter = 0,
        long? currentCapitalSystemId = null,
        bool allowWar = false) =>
    [
        ("allianceID",new PyInt(a.Id)),("allianceName",new PyStr(a.Name)),("shortName",new PyStr(a.ShortName)),
        ("executorCorpID",CorporationWire.Id(a.ActiveExecutorId)),("creatorCorpID",new PyInt(a.CreatorCorporationId)),
        ("creatorCharID",new PyInt(a.CreatorCharacterId)),("warFactionID",PyNone.Instance),("description",new PyStr(a.Description)),
        ("url",string.IsNullOrWhiteSpace(a.Url) ? PyNone.Instance : new PyStr(a.Url)),("startDate",CorporationWire.Time(a.CreatedMs)),
        ("memberCount",new PyInt(memberCount)),("dictatorial",new PyInt(a.Dictatorial ? 1 : 0)),("allowWar",new PyInt(allowWar ? 1 : 0)),
        ("currentCapital",currentCapitalSystemId is { } capital ? new PyLong(capital) : PyNone.Instance),
        ("currentPrimeHour",new PyInt(currentPrimeHour)),("newPrimeHour",new PyInt(newPrimeHour)),
        ("newPrimeHourValidAfter",new PyLong(newPrimeHourValidAfter)),("deleted",new PyInt(a.Deleted ? 1 : 0))
    ];

    private static PyValue AllianceRow(Alliance a,long memberCount,bool allowWar)
    {
        var fields = AllianceFields(a,memberCount,allowWar:allowWar);
        return Py.Row(AllianceHeader, fields.Select(field => field.Value));
    }

    private long AllianceMembershipDays(long startedMs)
    {
        var elapsed = now() - startedMs;
        return elapsed > 0 ? elapsed / 86400000 : 0;
    }

    private static long Number(PyValue value) => value switch { PyInt n => n.Value,PyLong n => n.Value,PyTuple { Items.Count:>0 } t => Number(t.Items[0]),_ => 0 };
private static double RelationshipValue(PyValue value)
    {
        var number = value switch
        {
            PyInt integer => integer.Value,
            PyLong integer => (double)integer.Value,
            PyReal real when double.IsFinite(real.Value) => real.Value,
            _ => throw new CorporationError("ALLIANCE_RELATIONSHIP_INVALID")
        };
        if (!double.IsFinite(number) || number is < -10 or > 10)
            throw new CorporationError("ALLIANCE_RELATIONSHIP_INVALID");
        return number;
    }

    private async Task<long> Id(ServiceCall call)
    {
        if (Number(call.Arg(0)) is > 0 and var requested) return requested;
        if (call.BoundObjectId is { } oid && _alliancesByObject.TryGetValue(oid,out var bound)) return bound;
        return call.Session.CharacterId is { } id ? (await characters.GetAsync(id,call.Cancellation))?.AllianceId ?? 0 : 0;
    }
    [Method("IsAllianceLocal")]
    public async ValueTask<PyValue> IsAllianceLocal(ServiceCall call) =>
        new PyInt(await store.AllianceAsync(await Id(call),call.Cancellation) is null ? 0 : 1);

    [Method("GetAlliance")]
    public async ValueTask<PyValue> GetAlliance(ServiceCall call)
    {
        var allianceId = await Id(call);
        if (allianceId <= 0 || await store.AllianceAsync(allianceId,call.Cancellation) is not { } alliance)
            throw new InvalidOperationException("NoSuchAlliance");
        var counts = await store.AllianceCharacterCountsAsync([alliance.Id],call.Cancellation);
        var prime = await store.AlliancePrimeTimeAsync(alliance.Id,call.Cancellation);
        var sovereignty = readSovSnapshot is null ? null : await readSovSnapshot(alliance.Id,call.Cancellation);
        var soleSystemId = sovereignty is null ? null : SoleSovereigntySystemId(sovereignty,alliance.Id);
        var capital = await store.AllianceCapitalSystemAsync(alliance.Id,soleSystemId,call.Cancellation);
        var fields = AllianceFields(
            alliance,
            counts.GetValueOrDefault(alliance.Id),
            prime.CurrentHour,
            prime.NewHour,
            prime.ValidAfterFileTime,
            capital.CurrentSystemId,
            await CanDeclareWarAsync(alliance, call.Cancellation));
        return Py.KeyVal([
            .. fields,
            ("__header__",AllianceDescriptor.Header),
            ("currentCapitalSystem",capital.CurrentSystemId is { } current ? new PyLong(current) : PyNone.Instance),
            ("newCapitalSystem",capital.NewSystemId is { } pending ? new PyLong(pending) : PyNone.Instance),
            ("newCapitalSystemValidAfter",new PyLong(capital.ValidAfterFileTime))
        ]);
    }

    [Method("GetAllianceSovereigntyStructuresInfo")]
    public async ValueTask<PyValue> GetAllianceSovereigntyStructuresInfo(ServiceCall call)
    {
        var (_, allianceId) = await RequireAllianceMember(call);
        var snapshot = readSovSnapshot is null
            ? null
            : await readSovSnapshot(allianceId, call.Cancellation);
        if (snapshot is null)
            return Py.Tuple(Py.List([]), Py.List([]), Py.List([]));

        var tcuRows = new List<PyValue>();
        var iHubRows = new List<PyValue>();
        var campaignScoreRows = new List<PyValue>();
        foreach (var (solarSystemId, structures) in snapshot.StructuresBySolarSystemId
                     .OrderBy(pair => pair.Key))
        {
            var hub = snapshot.HubsBySolarSystemId.GetValueOrDefault(solarSystemId);
            if (hub.AllianceId == allianceId && hub.HubId is { } hubId)
            {
                var iHub = structures.FirstOrDefault(structure =>
                    structure.ItemId == hubId && structure.AllianceId == allianceId);
                if (iHub is not null)
                {
                    var row = AllianceSovStructureRow(iHub, false);
                    iHubRows.Add(AllianceSovStructureRow(iHub, true));
                    // V24.01 consumes a TCU-type row for an IHub that carries the system claim.
                    if (snapshot.ClaimStructureIdsBySolarSystemId.GetValueOrDefault(solarSystemId) == hubId)
                        tcuRows.Add(row);
                }
            }
            foreach (var structure in structures.Where(structure => structure.AllianceId == allianceId))
                foreach (var (teamId, score) in (structure.CampaignScoresByTeam ??
                             new Dictionary<long,double>()).OrderBy(pair => pair.Key))
                    campaignScoreRows.Add(Py.KeyVal(
                        ("sourceItemID", CorporationWire.Id(structure.ItemId)),
                        ("teamID", CorporationWire.Id(teamId)),
                        ("score", Py.Number(score))));
        }

        return Py.Tuple(Py.List([.. tcuRows]), Py.List([.. iHubRows]), Py.List([.. campaignScoreRows]));
    }

    [Method("GetEveOwners")]
    public async ValueTask<PyValue> GetEveOwners(ServiceCall call)
    {
        var ownerIds = OwnerIds(call.Arg(0));
        if (ownerIds.Length == 0) return Py.List([]);
        var charactersById = (await characters.GetManyAsync(ownerIds, call.Cancellation))
            .ToDictionary(character => character.Id);
        var corporationsById = (await store.GetManyAsync(ownerIds, call.Cancellation))
            .ToDictionary(corporation => corporation.Id);
        var alliancesById = (await store.AlliancesByIdsAsync(ownerIds, call.Cancellation))
            .ToDictionary(alliance => alliance.Id);
        var unknownIds = ownerIds.Where(id => !charactersById.ContainsKey(id) &&
            !corporationsById.ContainsKey(id) && !alliancesById.ContainsKey(id))
            .Distinct().ToArray();
        var staticOwners = readStaticOwners is not null && unknownIds.Length > 0
            ? await readStaticOwners(unknownIds, call.Cancellation)
            : new Dictionary<long,AllianceOwnerLookupRecord>();

        var rows = new List<PyValue>(ownerIds.Length);
        foreach (var ownerId in ownerIds)
        {
            if (charactersById.TryGetValue(ownerId, out var character))
            {
                rows.Add(EveOwnerRow(ownerId,
                    string.IsNullOrEmpty(character.Name) ? $"Character {ownerId}" : character.Name,
                    character.TypeId > 0 ? character.TypeId : EveOwnerTypeIds.Character,
                    character.Gender));
            }
            else if (corporationsById.TryGetValue(ownerId, out var corporation))
            {
                rows.Add(EveOwnerRow(ownerId,
                    string.IsNullOrEmpty(corporation.Name) ? $"Corporation {ownerId}" : corporation.Name,
                    EveOwnerTypeIds.Corporation, 0));
            }
            else if (alliancesById.TryGetValue(ownerId, out var alliance))
            {
                rows.Add(EveOwnerRow(ownerId,
                    string.IsNullOrEmpty(alliance.Name) ? $"Alliance {ownerId}" : alliance.Name,
                    EveOwnerTypeIds.Alliance, 0));
            }
            else if (staticOwners.TryGetValue(ownerId, out var owner))
            {
                rows.Add(EveOwnerRow(owner.Id, owner.Name, owner.TypeId, owner.Gender));
            }
        }
        return Py.List([.. rows]);
    }

    private static PyValue AllianceSovStructureRow(
        AllianceSovStructure structure, bool includeCorporation)
    {
        var fields = new List<(string Key, PyValue Value)>
        {
            ("structureID", CorporationWire.Id(structure.ItemId)),
            ("solarSystemID", CorporationWire.Id(structure.SolarSystemId)),
            ("campaignStartTime", FileTime(structure.CampaignStartTimeFileTime)),
            ("campaignEventType", structure.CampaignEventType is { } eventType
                ? new PyInt(eventType) : PyNone.Instance),
            ("campaignOccupancyLevel", Py.Number(structure.DefenseMultiplier)),
            ("vulnerableStartTime", FileTime(structure.VulnerableStartTimeFileTime)),
            ("vulnerableEndTime", FileTime(structure.VulnerableEndTimeFileTime)),
            ("vulnerabilityOccupancyLevel", Py.Number(structure.DefenseMultiplier))
        };
        if (includeCorporation)
            fields.Add(("corporationID", CorporationWire.Id(structure.CorporationId)));
        return Py.KeyVal([.. fields]);
    }

    private static PyValue FileTime(long? value) =>
        value is > 0 ? Py.FileTimeLong(value.Value) : PyNone.Instance;
    [Method("GetAlliancePublicInfo")]
    public ValueTask<PyValue> GetAlliancePublicInfo(ServiceCall call) => GetAlliance(call);

    [Method("GetRankedAlliances")]
    public async ValueTask<PyValue> GetRankedAlliances(ServiceCall call)
    {
        var maxLength = call.Arg(0) switch
        {
            PyNone => 100,
            PyInt { Value: >= 0 } value => value.Value,
            PyLong { Value: >= 0 } value => value.Value,
            _ => throw new CorporationError("ALLIANCE_RANKED_LIMIT_INVALID"),
        };
        var alliances = await store.RankedAlliancesAsync(maxLength == 0 ? null : maxLength,call.Cancellation);
        var counts = await store.AllianceCharacterCountsAsync(alliances.Select(alliance => alliance.Id).ToArray(),call.Cancellation);
        var permits = readWarEligibility is null || alliances.Count == 0 ? null :
            await readWarEligibility(alliances.Select(alliance => alliance.Id).ToArray(), call.Cancellation);
        return new PyList([.. alliances.Select(alliance => AllianceRow(alliance,counts.GetValueOrDefault(alliance.Id),
            permits?.GetValueOrDefault(alliance.Id) == true))]);
    }

    private static readonly string[] MemberHeader = ["corporationID","allianceID","chosenExecutorID","startDate","deleted"];
    private static readonly Descriptor MemberDescriptor = CorporationWire.DescriptorOf(
        ("corporationID",3),("allianceID",3),("chosenExecutorID",3),("startDate",64),("deleted",11));
    private static PyValue[] Line(AllianceMember m,long? viewer) => [new PyInt(m.CorporationId),new PyInt(m.AllianceId),
        m.CorporationId == viewer ? CorporationWire.Id(m.ChosenExecutorId) : PyNone.Instance,CorporationWire.Time(m.StartedMs),new PyInt(0)];
    [Method("GetAllianceMembers")]
    public async ValueTask<PyValue> GetAllianceMembers(ServiceCall call)
    {
        return Py.Rowset(MemberHeader,(await store.AllianceMembersAsync(await Id(call),call.Cancellation)).Select(m => (PyValue)new PyList(Line(m,null))));
    }

    [Method("GetMembers")]
    public async ValueTask<PyValue> GetMembers(ServiceCall call)
    {
        if (call.Session.CharacterId is not { } id || await characters.GetAsync(id,call.Cancellation) is not { AllianceId:not null } c)
            throw MachoErrors.ThrowUserError("CustomInfo",("info",new PyStr("Alliance membership required.")));
        var members = await store.AllianceMembersAsync(c.AllianceId.Value,call.Cancellation);
        return new PyObjectEx(ObjectExKind.Ex2,Py.Tuple(Py.Tuple(new PyToken("carbon.common.script.sys.crowset.CIndexedRowset")),
            Py.Dict(("header",MemberDescriptor.Header),("idName",new PyStr("corporationID")),("columnName",new PyStr("corporationID")))),[],
            [.. members.Select(m => new KeyValuePair<PyValue,PyValue>(new PyInt(m.CorporationId),new PyPackedRow(MemberDescriptor,Line(m,c.CorporationId))))]);
    }

    [Method("GetEmploymentRecord")]
    public async ValueTask<PyValue> GetEmploymentRecord(ServiceCall call)
    {
        var requested = Number(call.Arg(0));
        if (requested > 0 && await store.GetAsync(requested,call.Cancellation) is { } corporation)
        {
            var history = (await store.CorporationAllianceHistoryAsync(requested,call.Cancellation))
                .Select(row => ((long?)row.AllianceId,row.StartedMs,row.Deleted)).ToList();
            if (corporation.AllianceId is { } current && history.All(row => row.Item1 != current))
            {
                var member = (await store.AllianceMembersAsync(current,call.Cancellation))
                    .FirstOrDefault(row => row.CorporationId == corporation.Id);
                if (member is not null)
                {
                    var currentAlliance = await store.AllianceAsync(current,call.Cancellation);
                    history.Add((current,member.StartedMs,currentAlliance?.Deleted ?? false));
                }
            }
            var rows = history.OrderByDescending(row => row.StartedMs).ThenByDescending(row => row.Item1 ?? 0)
                .Select(row => (PyValue)Py.List(CorporationWire.Id(row.Item1),CorporationWire.Time(row.StartedMs),new PyInt(row.Deleted ? 1 : 0))).ToList();
            rows.Add(Py.List(PyNone.Instance,CorporationWire.Time(corporation.CreatedMs),new PyInt(corporation.Deleted ? 1 : 0)));
            return Py.Rowset(["allianceID","startDate","deleted"],rows);
        }

        var allianceRecord = await store.AllianceAsync(await Id(call),call.Cancellation);
        var allianceRows = allianceRecord is { } alliance
            ? new PyValue[] { Py.List(new PyInt(alliance.Id),CorporationWire.Time(alliance.CreatedMs),new PyInt(alliance.Deleted ? 1 : 0)) }
            : [];
        return Py.Rowset(["allianceID","startDate","deleted"],allianceRows);
    }

    [Method("GetDaysInAlliance")]
    public async ValueTask<PyValue> GetDaysInAlliance(ServiceCall call)
    {
        var alliance = await Id(call);
        var corporationId = Number(call.Arg(1));
        if (alliance <= 0 || corporationId <= 0 || await store.GetAsync(corporationId,call.Cancellation) is not { } corporation || corporation.AllianceId != alliance)
            return new PyInt(0);
        var member = (await store.AllianceMembersAsync(alliance,call.Cancellation)).FirstOrDefault(row => row.CorporationId == corporationId);
        return new PyInt(member is null ? 0 : AllianceMembershipDays(member.StartedMs));
    }

    [Method("GetAllianceMembersOlderThan")]
    public async ValueTask<PyValue> GetAllianceMembersOlderThan(ServiceCall call)
    {
        var alliance = await Id(call);
        var minimumDays = call.Arg(1) switch
        {
            PyInt { Value: >= 0 } value => value.Value,
            PyLong { Value: >= 0 } value => value.Value,
            _ => throw new CorporationError("ALLIANCE_MEMBERSHIP_DAYS_INVALID"),
        };
        var members = await store.AllianceMembersAsync(alliance,call.Cancellation);
        return new PyList([.. members.Where(member => AllianceMembershipDays(member.StartedMs) >= minimumDays)
            .Select(member => (PyValue)new PyInt(member.CorporationId))]);
    }

    private static readonly Descriptor ApplicationDescriptor = CorporationWire.DescriptorOf(
        ("allianceID",3),("corporationID",3),("applicationText",130),("state",3),("applicationDateTime",64));

    private static Exception AllianceAccessDenied() => MachoErrors.ThrowUserError("CrpAccessDenied",
        ("reason",Py.List(new PyInt(101),new PyStr("UI/Corporations/AccessRestrictions/InsufficientRoles"))));

    private Task<(long Actor,long Alliance)> RequireAllianceExecutorDirector(ServiceCall call) =>
        RequireAllianceExecutorRole(call,CorporationRoles.Director);

    private async Task<(long Actor,long Alliance)> RequireAllianceExecutorRole(ServiceCall call,long role)
    {
        if (call.Session.CharacterId is not { } actor) throw AllianceAccessDenied();
        if (await characters.GetAsync(actor,call.Cancellation) is not { } character) throw AllianceAccessDenied();
        var corporation = await store.GetAsync(character.CorporationId,call.Cancellation);
        if (corporation is null || corporation.IsNpc || corporation.AllianceId is not { } allianceId)
            throw AllianceAccessDenied();

        var alliance = await store.AllianceAsync(allianceId,call.Cancellation);
        if (alliance is not { Deleted:false } || alliance.ActiveExecutorId != corporation.Id)
            throw AllianceAccessDenied();

        var member = await store.MemberAsync(actor,call.Cancellation);
        if (member is null || member.CorporationId != corporation.Id ||
            (CorporationRoles.Session(corporation,member,null,
                await store.TitlesAsync(corporation.Id,call.Cancellation)).AtAll & (CorporationRoles.Director | role)) == 0)
            throw AllianceAccessDenied();
        return (actor,allianceId);
    }

    [Method("UpdateAlliance")]
    public async ValueTask<PyValue> UpdateAlliance(ServiceCall call)
    {
        var (actor,alliance) = await RequireAllianceExecutorDirector(call);
        var beforeAlliance = await AllianceNotificationFieldsAsync(alliance,call.Cancellation);
        var description = JsSemantics.StringValue(call.Arg(0)) ?? "";
        var url = JsSemantics.StringValue(call.Arg(1)) ?? "";
        try
        {
            await store.UpdateAllianceAsync(actor,alliance,description,url,call.Cancellation);
        }
        catch (CorporationError error) when (error.Code is "CHARACTER_NOT_FOUND" or "CORPORATION_NOT_FOUND" or
            "CORPORATION_ACCESS_DENIED" or "ALLIANCE_EXECUTOR_REQUIRED" or "ALLIANCE_PUBLIC_INFO_INVALID_LENGTH")
        {
            throw AllianceAccessDenied();
        }
        var afterAlliance = await AllianceNotificationFieldsAsync(alliance,call.Cancellation);
        CorporationNotificationAdapter.AllianceChanged(characterSessions,call,alliance,beforeAlliance,afterAlliance);
        return PyNone.Instance;
    }

    [Method("SetPrimeHour")]
    public async ValueTask<PyValue> SetPrimeHour(ServiceCall call)
    {
        var (actor,alliance) = await RequireAllianceExecutorDirector(call);
        var beforeAlliance = await AllianceNotificationFieldsAsync(alliance,call.Cancellation);
        var hour = call.Arg(0) is PyInt or PyLong ? Number(call.Arg(0)) : -1;
        if (hour is < 0 or > 23) throw AllianceAccessDenied();

        var sovereignty = await ReadAllianceSovSnapshotAsync(alliance, call.Cancellation);
        var effectiveAfter = sovereignty.NextVulnerabilityWindowEndFileTime;
        if (effectiveAfter is not > 0 || effectiveAfter <= store.VoteNowFiletime)
            throw new CorporationError("ALLIANCE_PRIME_TIME_WINDOW_UNAVAILABLE");
        try
        {
            await store.SetAlliancePrimeHourAsync(actor,alliance,(int)hour,effectiveAfter.Value,call.Cancellation);
        }
        catch (CorporationError error) when (error.Code is "CHARACTER_NOT_FOUND" or "CORPORATION_NOT_FOUND" or
            "CORPORATION_ACCESS_DENIED" or "ALLIANCE_EXECUTOR_REQUIRED" or "ALLIANCE_NOT_FOUND" or "ALLIANCE_PRIME_HOUR_INVALID")
        {
            throw AllianceAccessDenied();
        }
        var afterAlliance = await AllianceNotificationFieldsAsync(alliance,call.Cancellation);
        CorporationNotificationAdapter.AllianceChanged(characterSessions,call,alliance,beforeAlliance,afterAlliance);
        return PyNone.Instance;
    }

[Method("GetPrimeTimeInfo")]
    public async ValueTask<PyValue> GetPrimeTimeInfo(ServiceCall call)
    {
        var (_, alliance) = await RequireAllianceMember(call);
        var state = await store.AlliancePrimeTimeAsync(alliance, call.Cancellation);
        return Py.KeyVal([
            ("currentPrimeHour", new PyInt(state.CurrentHour)),
            ("newPrimeHour", new PyInt(state.NewHour)),
            ("newPrimeHourValidAfter", new PyLong(state.ValidAfterFileTime))
        ]);
    }

    [Method("GetCapitalSystemInfo")]
    public async ValueTask<PyValue> GetCapitalSystemInfo(ServiceCall call)
    {
        var (_, alliance) = await RequireAllianceMember(call);
        var sovereignty = await ReadAllianceSovSnapshotAsync(alliance, call.Cancellation);
        var soleSystemId = SoleSovereigntySystemId(sovereignty, alliance);
        var state = await store.AllianceCapitalSystemAsync(alliance, soleSystemId, call.Cancellation);
        return Py.KeyVal([
            ("currentCapitalSystem", state.CurrentSystemId is { } current ? new PyLong(current) : PyNone.Instance),
            ("newCapitalSystem", state.NewSystemId is { } pending ? new PyLong(pending) : PyNone.Instance),
            ("newCapitalSystemValidAfter", new PyLong(state.ValidAfterFileTime))
        ]);
    }

    [Method("SetCapitalSystem")]
    public async ValueTask<PyValue> SetCapitalSystem(ServiceCall call)
    {
        var (actor, alliance) = await RequireAllianceExecutorDirector(call);
        var beforeAlliance = await AllianceNotificationFieldsAsync(alliance,call.Cancellation);
        var solarSystemId = call.Arg(0) is PyInt or PyLong ? Number(call.Arg(0)) : 0;
        if (solarSystemId <= 0) throw new CorporationError("ALLIANCE_CAPITAL_SYSTEM_INVALID");

        var sovereignty = await ReadAllianceSovSnapshotAsync(alliance, call.Cancellation);
        var soleSystemId = SoleSovereigntySystemId(sovereignty, alliance);
        if (!sovereignty.HubsBySolarSystemId.TryGetValue(solarSystemId, out var hub) ||
            hub.AllianceId != alliance || hub.HubId is not > 0)
            throw new CorporationError("ALLIANCE_CAPITAL_SYSTEM_NOT_SOV_HUB");
        if (soleSystemId is { } sole && sole != solarSystemId)
            throw new CorporationError("ALLIANCE_CAPITAL_SYSTEM_NOT_SOV_HUB");

        await store.SetAllianceCapitalSystemAsync(actor, alliance, solarSystemId, soleSystemId, call.Cancellation);
        var afterAlliance = await AllianceNotificationFieldsAsync(alliance,call.Cancellation);
        CorporationNotificationAdapter.AllianceChanged(characterSessions,call,alliance,beforeAlliance,afterAlliance);
        return PyNone.Instance;
    }

    [Method("CancelCapitalSystemTransition")]
    public async ValueTask<PyValue> CancelCapitalSystemTransition(ServiceCall call)
    {
        var (actor, alliance) = await RequireAllianceExecutorDirector(call);
        var beforeAlliance = await AllianceNotificationFieldsAsync(alliance,call.Cancellation);
        var sovereignty = await ReadAllianceSovSnapshotAsync(alliance, call.Cancellation);
        await store.CancelAllianceCapitalSystemTransitionAsync(
            actor, alliance, SoleSovereigntySystemId(sovereignty, alliance), call.Cancellation);
        var afterAlliance = await AllianceNotificationFieldsAsync(alliance,call.Cancellation);
        CorporationNotificationAdapter.AllianceChanged(characterSessions,call,alliance,beforeAlliance,afterAlliance);
        return PyNone.Instance;
    }

    private async Task<AllianceSovSnapshot> ReadAllianceSovSnapshotAsync(long alliance, CancellationToken cancellationToken) =>
        readSovSnapshot is not null && await readSovSnapshot(alliance, cancellationToken) is { } snapshot
            ? snapshot
            : throw new CorporationError("ALLIANCE_SOV_SNAPSHOT_UNAVAILABLE");

    private static long? SoleSovereigntySystemId(AllianceSovSnapshot snapshot, long alliance)
    {
        var systems = snapshot.ClaimAllianceIdsBySolarSystemId
            .Where(system => system.Value == alliance)
            .Select(system => system.Key)
            .Take(2)
            .ToArray();
        return systems.Length == 1 ? systems[0] : null;
    }

    [Method("GetApplications")]
    public async ValueTask<PyValue> GetApplications(ServiceCall call)
    {
        var (_,allianceId) = await RequireAllianceExecutorDirector(call);
        var applications = await store.AllianceApplicationsAsync(allianceId,call.Cancellation);
        return new PyObjectEx(ObjectExKind.Ex2,
            Py.Tuple(Py.Tuple(new PyToken("carbon.common.script.sys.crowset.CIndexedRowset")),
                Py.Dict(("header",ApplicationDescriptor.Header),("idName",new PyStr("corporationID")),
                    ("columnName",new PyStr("corporationID")))),[],
            [.. applications.Select(application => new KeyValuePair<PyValue,PyValue>(
                new PyInt(application.CorporationId),
                new PyPackedRow(ApplicationDescriptor,[
                    new PyInt(application.AllianceId),new PyInt(application.CorporationId),new PyWString(application.Text),
                    new PyInt(application.Status),CorporationWire.Time(application.CreatedMs)])))]);
    }

    [Method("UpdateApplication")]
    public async ValueTask<PyValue> UpdateApplication(ServiceCall call)
    {
        var (actor, allianceId) = await RequireAllianceExecutorDirector(call);
        var corporationId = Number(call.Arg(0));
        var applicationText = JsSemantics.StringValue(call.Arg(1)) ?? "";
        if (applicationText.Length > 1000)
            throw new CorporationError("ALLIANCE_APPLICATION_TEXT_TOO_LONG");
        var state = Number(call.Arg(2));
        if (corporationId <= 0) throw new CorporationError("ALLIANCE_APPLICATION_NOT_FOUND");
        if (state is not (2 or 4)) throw new CorporationError("ALLIANCE_APPLICATION_INVALID_STATE");

        var application = (await store.AllianceApplicationsAsync(allianceId, call.Cancellation))
            .LastOrDefault(item => item.CorporationId == corporationId);
        if (application is null) throw new CorporationError("ALLIANCE_APPLICATION_NOT_FOUND");

        AllianceApplication updated;
        if (state == 2)
        {
            if (scheduleAllianceApplication is null) throw new CorporationError("ALLIANCE_DUE_SCHEDULER_UNAVAILABLE");
            updated = await store.RespondToAllianceAsync(actor, application.Id, applicationText, (int)state,
                scheduleAllianceApplication, call.Cancellation);
            wakeAllianceApplicationScheduler?.Invoke();
        }
        else
        {
            updated = await store.RespondToAllianceAsync(actor, application.Id, applicationText, (int)state,
                call.Cancellation);
        }
        var recipients = await CorporationNotificationAdapter.AllianceApplicationRecipientCharacterIdsAsync(
            store,allianceId,corporationId,call.Cancellation);
        CorporationNotificationAdapter.AllianceApplicationChanged(
            characterSessions,call,allianceId,corporationId,application,updated,recipients);
        return PyNone.Instance;
    }

    [Method("DeclareExecutorSupport")]
    public async ValueTask<PyValue> DeclareExecutorSupport(ServiceCall call)
    {
        var (actor, allianceId) = await RequireAllianceDirector(call);
        var beforeAlliance = await AllianceNotificationFieldsAsync(allianceId, call.Cancellation);

        var (beforeMember,afterMember) = await store.ChooseExecutorAsync(actor, Number(call.Arg(0)), call.Cancellation);

        var afterAlliance = await AllianceNotificationFieldsAsync(allianceId, call.Cancellation);
        CorporationNotificationAdapter.AllianceMemberChanged(
            characterSessions, call, allianceId, beforeMember.CorporationId, beforeMember, afterMember);
        CorporationNotificationAdapter.AllianceChanged(
            characterSessions, call, allianceId, beforeAlliance, afterAlliance);
        return PyNone.Instance;
    }

    [Method("DeleteMember")]
    public async ValueTask<PyValue> DeleteMember(ServiceCall call)
    {
        var actor = call.Session.CharacterId ?? throw AllianceAccessDenied();
        var character = await characters.GetAsync(actor, call.Cancellation) ?? throw AllianceAccessDenied();
        var actorCorporation = await store.GetAsync(character.CorporationId, call.Cancellation)
            ?? throw AllianceAccessDenied();
        var corporationId = Number(call.Arg(0));
        if (corporationId <= 0) throw AllianceAccessDenied();
        var mode = corporationId == actorCorporation.Id ? "self-leave" : "executor-kick";
        var allianceId = call.BoundObjectId is { } oid && _alliancesByObject.TryGetValue(oid, out var bound)
            ? bound
            : actorCorporation.AllianceId ?? call.Session.GetInt("allianceid") ?? 0;

        if (allianceId <= 0) throw AllianceAccessDenied();
        var target = await store.GetAsync(corporationId, call.Cancellation);
        if (target?.AllianceId != allianceId)
        {
            if (await store.HasAllianceDepartureReceiptAsync(allianceId, corporationId, actor, mode, call.Cancellation))
                return PyNone.Instance;
            throw AllianceAccessDenied();
        }

        var authority = mode == "self-leave"
            ? await RequireAllianceDirector(call)
            : await RequireAllianceExecutorDirector(call);
        if (authority.Alliance != allianceId) throw AllianceAccessDenied();
        var beforeMember = (await store.AllianceMembersAsync(allianceId, call.Cancellation))
            .SingleOrDefault(member => member.CorporationId == corporationId);
        if (beforeMember is null) throw AllianceAccessDenied();
        var beforeAlliance = await AllianceNotificationFieldsAsync(allianceId, call.Cancellation);
        var previousAffiliations = PlanSharedFolderAffiliationChangesAsync is { } planAffiliationChanges
            ? await planAffiliationChanges(call.Cancellation)
            : null;
        var result = await store.RemoveAllianceMemberAsync(allianceId, corporationId, actor, mode, now(),
            WriteAllianceAffiliationAsync, call.Cancellation);
        if (result.Duplicate) return PyNone.Instance;
        var afterAlliance = await AllianceNotificationFieldsAsync(allianceId, call.Cancellation);
        CorporationNotificationAdapter.AllianceMemberChanged(
            characterSessions, call, allianceId, corporationId, result.Member, null);
        CorporationNotificationAdapter.AllianceChanged(
            characterSessions, call, allianceId, beforeAlliance, afterAlliance);
        CorporationNotificationAdapter.CorporationChanged(
            characterSessions, call, corporationId, "allianceID",
            new PyInt(allianceId), PyNone.Instance);
        if (previousAffiliations is not null) call.Session.AfterResponse(previousAffiliations);
        if (PlanSharedFolderAffiliationChangesAsync is { } planResultingAffiliations
            && await planResultingAffiliations(call.Cancellation) is { } affiliationChanges)
            call.Session.AfterResponse(affiliationChanges);
        return PyNone.Instance;
    }

    private async Task WriteAllianceAffiliationAsync(System.Data.Common.DbConnection connection,
        System.Data.Common.DbTransaction transaction,long corporationId,long? allianceId,CancellationToken token)
    {
        if (relations is null) throw new CorporationError("ALLIANCE_RELATIONS_UNAVAILABLE");
        var pgConnection = (Npgsql.NpgsqlConnection)connection;
        var pgTransaction = (Npgsql.NpgsqlTransaction)transaction;
        var kind = Eve.Relations.RelationKinds.AllianceMember.Name;
        if (allianceId is > 0)
        {
            await relations.SetAsync(pgConnection,pgTransaction,kind,corporationId,allianceId.Value,1,
                "alliance membership",cancellationToken:token);
            return;
        }
        foreach (var current in await relations.FromAsync(kind,corporationId,pgConnection,pgTransaction,token))
            await relations.EndAsync(pgConnection,pgTransaction,kind,corporationId,current.Object,
                "alliance membership ended",token);
    }

    [Method("GetBills")]
    public async ValueTask<PyValue> GetBills(ServiceCall call)
    {
        var authority = await RequireAllianceRole(call,
            CorporationRoles.Accountant | CorporationRoles.JuniorAccountant,false);
        return Py.List((await store.AllianceBillsAsync(authority.Alliance,call.Cancellation))
            .Select(AllianceBill).ToArray());
    }

    [Method("GetBillsReceivable")]
    public async ValueTask<PyValue> GetBillsReceivable(ServiceCall call)
    {
        var authority = await RequireAllianceRole(call,
            CorporationRoles.Accountant | CorporationRoles.JuniorAccountant,false);
        return Py.List((await store.AllianceBillsReceivableAsync(authority.Alliance,call.Cancellation))
            .Select(AllianceBill).ToArray());
    }

    [Method("GetBillBalance")]
    public async ValueTask<PyValue> GetBillBalance(ServiceCall call)
    {
        var authority = await RequireAllianceRole(call,
            CorporationRoles.Accountant | CorporationRoles.JuniorAccountant,false);
        var accountKey = call.Session.GetInt("corpAccountKey") ?? call.Session.GetInt("corpaccountkey") ?? 1000;
        if (accountKey is < 1000 or > 1006) accountKey = 1000;
        var balance = await store.CorporationWalletBalanceAsync(authority.Corporation,(int)accountKey,call.Cancellation);
        return Py.Number((double)(balance ?? 0m));
    }

    [Method("PayBill")]
    public async ValueTask<PyValue> PayBill(ServiceCall call)
    {
        var authority = await RequireAllianceRole(call,CorporationRoles.Accountant,true);
        var billId = PositiveIntegerId(call.Arg(0));
        var accountKey = Number(call.Kwarg("fromAccountKey") ?? call.Arg(1));
        if (accountKey is < 1000 or > 1006) accountKey = 1000;
        var paid = await store.PayAllianceBillAsync(billId,authority.Alliance,authority.Corporation,
            authority.Actor,(int)accountKey,now(),call.Cancellation);
        if (!paid) throw new CorporationError("BILL_NOT_PAYABLE");
        return PyNone.Instance;
    }

    [Method("DeclareWarAgainst")]
    public async ValueTask<PyValue> DeclareWarAgainst(ServiceCall call)
    {
        var (actor,allianceId) = await RequireAllianceExecutorDirector(call);
        if (relations is null) throw new CorporationError("WAR_DECLARATION_UNAVAILABLE");
        var againstId = PositiveIntegerId(call.Arg(0));
        if (againstId == allianceId)
            throw new CorporationError("ALLIANCE_WAR_DECLARATION_INVALID");
        var warHqId = call.Arg(1) switch
        {
            PyInt { Value: > 0 } id => id.Value,
            PyLong { Value: > 0 } id => id.Value,
            _ => 0
        };
        if (warHqId <= 0 || validateWarHQ is null ||
            !await validateWarHQ(call, allianceId, warHqId, call.Cancellation))
            throw new CorporationError("ALLIANCE_WAR_HEADQUARTERS_INVALID");
        var declaredAt = Number(CorporationWire.Time(now()));
        var startedAt = checked(declaredAt + 864_000_000_000L);
        var dueAt = checked(declaredAt + 6_048_000_000_000L);
        var callId = Number(call.CallId);
        var operationKey = callId > 0
            ? $"alliance-war:{allianceId}:{actor}:{call.Session.SessionId}:{callId}"
            : Guid.NewGuid().ToString("N");
        var result = await store.CreateAllianceWarDeclarationAsync(
            allianceId,actor,againstId,warHqId,declaredAt,startedAt,dueAt,4,CorporationStore.WarDeclarationFeeIsk,1_000_125,
            operationKey,
            async (connection,transaction,billId,token) =>
            {
                var target = await store.GetForUpdateAsync(connection,transaction,againstId,token);
                if (target?.AllianceId is not null)
                    throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("Wars involving an alliance member must be declared by and against the alliance.")));
                if (readWarEligibility is null) throw new CorporationError("WAR_DECLARATION_UNAVAILABLE");
                var eligibility = await readWarEligibility([allianceId,againstId],token);
                if (!eligibility.GetValueOrDefault(allianceId) || !eligibility.GetValueOrDefault(againstId))
                    throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("Both sides must be eligible for war.")));
                await WarRegistryService.ValidateDeclarationAsync(relations, store.WarNegotiations, connection,
                    transaction, allianceId, againstId, declaredAt, token);
                var attributes = new
                {
                    declaredByCharacterID=actor,
                    timeDeclared=declaredAt.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    timeStarted=startedAt.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    timeFinished=(string?)null,
                    retracted=(string?)null,
                    retractedBy=(long?)null,
                    billID=billId,
                    mutual=0,
                    fightingLegalNotified=0,
                    openForAllies=0,
                    createdFromWarID=(long?)null,
                    warHQID=warHqId,
                    warHQ=warHqId,
                    reasonEnded=0,
                    reasonStarted=0,
                    reward=0
                };
                var change = await relations.SetAsync(connection,transaction,"war",allianceId,againstId,1.0,
                    "declared",attributes,cancellationToken:token);
                if (change is not null) return change.RelationId;
                return (await relations.GetAsync("war",allianceId,againstId,connection,transaction,token,forUpdate:true))?.Id ?? 0;
            },call.Cancellation);
        declaredAt = result.DueFiletime - 6_048_000_000_000L;
        startedAt = declaredAt + 864_000_000_000L;
        var warRecord = Py.KeyVal(
            ("warID",CorporationWire.Id(result.WarId)),("declaredByID",CorporationWire.Id(allianceId)),
            ("againstID",CorporationWire.Id(againstId)),
            ("warHQID",CorporationWire.Id(warHqId)),("warHQ",CorporationWire.Id(warHqId)),("timeDeclared",new PyLong(declaredAt)),
            ("timeStarted",new PyLong(startedAt)),("timeFinished",PyNone.Instance),("retracted",PyNone.Instance),
            ("retractedBy",PyNone.Instance),("billID",CorporationWire.Id(result.BillId)),
            ("mutual",new PyInt(0)),("fightingLegalNotified",new PyInt(0)),("openForAllies",new PyInt(0)),
            ("allies",new PyDict([])),("createdFromWarID",PyNone.Instance),("reward",Py.Number(0)));
        if (!result.Replayed) CorporationNotificationAdapter.WarChanged(characterSessions,call,allianceId,againstId,warRecord);
        return warRecord;
    }

    private static PyValue AllianceBill(CorporationBill bill) => Py.KeyVal(
        ("billID",Py.Number(bill.BillId)),
        ("billTypeID",new PyInt(bill.BillTypeId)),
        ("amount",Py.Number((double)bill.AmountIsk)),
        ("interest",Py.Number((double)bill.Interest)),
        ("debtorID",Py.Number(bill.DebtorId)),
        ("creditorID",Py.Number(bill.CreditorId)),
        ("dueDateTime",new PyLong(bill.DueFiletime)),
        ("paid",new PyInt(bill.Paid ? 1 : 0)),
        ("paidDateTime",bill.PaidFiletime is { } paidAt ? new PyLong(paidAt) : PyNone.Instance),
        ("paidByOwnerID",Py.Number(bill.PaidByOwnerId ?? 0)),
        ("externalID",Py.Number(bill.ExternalId)),
        ("externalID2",Py.Number(bill.ExternalId2)));

    [Method("GMForceAcceptApplication")]
    public async ValueTask<PyValue> GMForceAcceptApplication(ServiceCall call)
    {
        if (!Eve.Services.GameMasterRoles.Has(call.Session, Eve.Services.GameMasterRoles.Gml))
            throw AllianceAccessDenied();
        var allianceId = call.BoundObjectId is { } oid && _alliancesByObject.TryGetValue(oid,out var bound)
            ? bound
            : call.Session.GetInt("allianceid") ?? 0;
        if (allianceId <= 0 && call.Session.CharacterId is { } characterId)
            allianceId = (await characters.GetAsync(characterId,call.Cancellation))?.AllianceId ?? 0;
        if (allianceId <= 0) throw new CorporationError("ALLIANCE_NOT_FOUND");
        RequireBoundAlliance(call,allianceId);
        if (scheduleAllianceApplication is null)
            throw new CorporationError("ALLIANCE_DUE_SCHEDULER_UNAVAILABLE");
        var corporationId = PositiveIntegerId(call.Arg(0));
        var application = (await store.AllianceApplicationsAsync(allianceId,call.Cancellation))
            .LastOrDefault(item => item.CorporationId == corporationId);
        if (application is null) throw new CorporationError("ALLIANCE_APPLICATION_NOT_FOUND");
        var updated = await store.ForceAcceptAllianceApplicationAsync(
            application.Id,scheduleAllianceApplication,call.Cancellation);
        wakeAllianceApplicationScheduler?.Invoke();
        var recipients = await CorporationNotificationAdapter.AllianceApplicationRecipientCharacterIdsAsync(
            store,allianceId,corporationId,call.Cancellation);
        CorporationNotificationAdapter.AllianceApplicationChanged(
            characterSessions,call,allianceId,corporationId,application,updated,recipients);
        return PyNone.Instance;
    }

    [Method("GetRelationships")]
    public async ValueTask<PyValue> GetRelationships(ServiceCall call)
    {
        var (_,alliance) = await RequireAllianceMember(call);
        var relationStore = relations ?? throw new InvalidOperationException("Alliance relationship RPCs require RelationStore registration.");
        var rows = await relationStore.FromAsync(Eve.Relations.RelationKinds.Standing.Name,alliance,cancellationToken:call.Cancellation);
        var descriptor = CorporationWire.DescriptorOf(("toID",3),("relationship",5));
        return new PyObjectEx(ObjectExKind.Ex2,
            Py.Tuple(Py.Tuple(new PyToken("carbon.common.script.sys.crowset.CIndexedRowset")),
                Py.Dict(("header",descriptor.Header),("idName",new PyStr("toID")),("columnName",new PyStr("toID")))),
            [],[.. rows.Select(row => new KeyValuePair<PyValue,PyValue>(new PyInt(row.Object),
                new PyPackedRow(descriptor,[new PyInt(row.Object),Py.Number(row.Value)])))]);
    }

    [Method("SetRelationship")]
    public async ValueTask<PyValue> SetRelationship(ServiceCall call)
    {
        var (actor,alliance) = await RequireAllianceExecutorDirector(call);
        RequireBoundAlliance(call,alliance);
        var relationship = RelationshipValue(call.Arg(0));
        var toId = Number(call.Arg(1));
        if (toId <= 0 || toId == alliance) throw AllianceAccessDenied();
        var relationStore = relations ?? throw new InvalidOperationException("Alliance relationship RPCs require RelationStore registration.");
        var kind = Eve.Relations.RelationKinds.Standing.Name;
        var before = await relationStore.GetAsync(kind,alliance,toId,cancellationToken:call.Cancellation);
        await store.WriteAllianceRelationshipAsync(actor,alliance,async (connection,transaction) =>
        {
            await relationStore.SetAsync(connection,transaction,kind,
                alliance,toId,relationship,"alliance relationship",cancellationToken:call.Cancellation);
        },call.Cancellation);
        var after = await relationStore.GetAsync(kind,alliance,toId,cancellationToken:call.Cancellation);
        var recipients = (await store.AllianceMembersAsync(alliance,call.Cancellation))
            .Select(member => member.CorporationId).ToArray();
        CorporationNotificationAdapter.AllianceRelationshipChanged(
            characterSessions,call,alliance,toId,before?.Value,after?.Value,recipients);
        return PyNone.Instance;
    }

    [Method("DeleteRelationship")]
    public async ValueTask<PyValue> DeleteRelationship(ServiceCall call)
    {
        var (actor,alliance) = await RequireAllianceExecutorDirector(call);
        RequireBoundAlliance(call,alliance);
        var toId = Number(call.Arg(0));
        if (toId <= 0 || toId == alliance) throw AllianceAccessDenied();
        var relationStore = relations ?? throw new InvalidOperationException("Alliance relationship RPCs require RelationStore registration.");
        var kind = Eve.Relations.RelationKinds.Standing.Name;
        var before = await relationStore.GetAsync(kind,alliance,toId,cancellationToken:call.Cancellation);
        await store.WriteAllianceRelationshipAsync(actor,alliance,async (connection,transaction) =>
        {
            await relationStore.EndAsync(connection,transaction,kind,
                alliance,toId,"alliance relationship deleted",call.Cancellation);
        },call.Cancellation);
        var after = await relationStore.GetAsync(kind,alliance,toId,cancellationToken:call.Cancellation);
        var recipients = (await store.AllianceMembersAsync(alliance,call.Cancellation))
            .Select(member => member.CorporationId).ToArray();
        CorporationNotificationAdapter.AllianceRelationshipChanged(
            characterSessions,call,alliance,toId,before?.Value,after?.Value,recipients);
        return PyNone.Instance;
    }

    [Method("GetContactList")]
    public ValueTask<PyValue> GetContactList(ServiceCall call) => GetAllianceContacts(call);

    [Method("GetAllianceContacts")]
    public async ValueTask<PyValue> GetAllianceContacts(ServiceCall call)
    {
        var (_,alliance) = await RequireAllianceMember(call);
        var contacts = await store.AllianceContactsAsync(alliance,call.Cancellation);
        return new PyDict(contacts.Select(contact => new KeyValuePair<PyValue,PyValue>(
            new PyInt(contact.ContactId),Py.KeyVal(
                ("contactID",new PyInt(contact.ContactId)),
                ("relationshipID",Py.Number(contact.RelationshipId)),
                ("labelMask",new PyInt(contact.LabelMask))))).ToArray());
    }

    [Method("AddAllianceContact")]
    public async ValueTask<PyValue> AddAllianceContact(ServiceCall call)
    {
        var (actor,alliance) = await RequireAllianceExecutorDirector(call);
        RequireBoundAlliance(call,alliance);
        var contactId = PositiveIntegerId(call.Arg(0));
        var relationship = ContactStanding(call.Arg(1));
        await store.AddAllianceContactAsync(actor,alliance,contactId,relationship,call.Cancellation);
        CorporationNotificationAdapter.OrganizationContactsUpdated(characterSessions,call,alliance,true,
            [(contactId,(double?)relationship,(long?)null)]);
        return PyNone.Instance;
    }

    [Method("EditAllianceContact")]
    public async ValueTask<PyValue> EditAllianceContact(ServiceCall call)
    {
        var (actor,alliance) = await RequireAllianceExecutorDirector(call);
        RequireBoundAlliance(call,alliance);
        var contactId = PositiveIntegerId(call.Arg(0));
        var relationship = ContactStanding(call.Arg(1));
        await store.EditAllianceContactAsync(actor,alliance,contactId,relationship,call.Cancellation);
        CorporationNotificationAdapter.OrganizationContactsUpdated(characterSessions,call,alliance,true,
            [(contactId,(double?)relationship,(long?)null)]);
        return PyNone.Instance;
    }

    [Method("RemoveAllianceContacts")]
    public async ValueTask<PyValue> RemoveAllianceContacts(ServiceCall call)
    {
        var (actor,alliance) = await RequireAllianceExecutorRole(call,CorporationRoles.Diplomat);
        RequireBoundAlliance(call,alliance);
        var contactIds = ContactIds(call.Arg(0));
        await store.RemoveAllianceContactsAsync(actor,alliance,contactIds,call.Cancellation);
        CorporationNotificationAdapter.OrganizationContactsUpdated(characterSessions,call,alliance,true,
            [.. contactIds.Select(contactId => (contactId,(double?)null,(long?)null))]);
        return PyNone.Instance;
    }

    [Method("EditContactsRelationshipID")]
    public async ValueTask<PyValue> EditContactsRelationshipID(ServiceCall call)
    {
        var (actor,alliance) = await RequireAllianceExecutorDirector(call);
        RequireBoundAlliance(call,alliance);
        var contactIds = ContactIds(call.Arg(0));
        var relationship = ContactStanding(call.Arg(1));
        await store.EditAllianceContactsRelationshipAsync(actor,alliance,contactIds,relationship,call.Cancellation);
        CorporationNotificationAdapter.OrganizationContactsUpdated(characterSessions,call,alliance,true,
            [.. contactIds.Select(contactId => (contactId,(double?)relationship,(long?)null))]);
        return PyNone.Instance;
    }

    [Method("GetLabels")]
    public async ValueTask<PyValue> GetLabels(ServiceCall call)
    {
        var (_,alliance) = await RequireAllianceMember(call);
        var labels = await store.AllianceContactLabelsAsync(alliance,call.Cancellation);
        return new PyDict(labels.Select(label => new KeyValuePair<PyValue,PyValue>(new PyInt(label.LabelId),
            Py.KeyVal(("labelID",new PyInt(label.LabelId)),("name",new PyStr(label.Name)),
                ("color",label.Color is { } color ? new PyInt(color) : PyNone.Instance)))).ToArray());
    }

    [Method("CreateLabel")]
    public async ValueTask<PyValue> CreateLabel(ServiceCall call)
    {
        var (actor,alliance) = await RequireAllianceExecutorDirector(call);
        RequireBoundAlliance(call,alliance);
        var name = JsSemantics.StringValue(call.Arg(0)) ?? "";
        if (name.Length > 40)
            throw new CorporationError("ALLIANCE_CONTACT_LABEL_NAME_LIMIT_EXCEEDED");
        var color = call.Args.Count > 1 && call.Arg(1) is not PyNone ? Number(call.Arg(1)) : (long?)null;
        if (color is < 0 or > 16777215) throw AllianceAccessDenied();
        var label = await store.CreateAllianceContactLabelAsync(actor,alliance,name,
            color is { } value ? (int)value : null,call.Cancellation);
        return new PyInt(label.LabelId);
    }

    [Method("DeleteLabel")]
    public async ValueTask<PyValue> DeleteLabel(ServiceCall call)
    {
        var (actor,alliance) = await RequireAllianceExecutorDirector(call);
        RequireBoundAlliance(call,alliance);
        var before = await store.AllianceContactsAsync(alliance,call.Cancellation);
        await store.DeleteAllianceContactLabelAsync(actor,alliance,Number(call.Arg(0)),call.Cancellation);
        var after = await store.AllianceContactsAsync(alliance,call.Cancellation);
        CorporationNotificationAdapter.OrganizationContactsUpdated(characterSessions,call,alliance,true,
            CorporationNotificationAdapter.ChangedContacts(before,after));
        return PyNone.Instance;
    }

    [Method("EditLabel")]
    public async ValueTask<PyValue> EditLabel(ServiceCall call)
    {
        var (actor,alliance) = await RequireAllianceExecutorDirector(call);
        RequireBoundAlliance(call,alliance);
        var name = call.Arg(1) is PyNone ? null : JsSemantics.StringValue(call.Arg(1));
        if (name is { Length: > 40 })
            throw new CorporationError("ALLIANCE_CONTACT_LABEL_NAME_LIMIT_EXCEEDED");
        int? color = null;
        if (call.Arg(2) is not PyNone)
        {
            var value = Number(call.Arg(2));
            if (value is < 0 or > 16777215) throw AllianceAccessDenied();
            color = (int)value;
        }
        await store.EditAllianceContactLabelAsync(actor,alliance,Number(call.Arg(0)),name,color,call.Cancellation);
        return PyNone.Instance;
    }

    [Method("AssignLabels")]
    public async ValueTask<PyValue> AssignLabels(ServiceCall call)
    {
        var (actor,alliance) = await RequireAllianceExecutorDirector(call);
        RequireBoundAlliance(call,alliance);
        var mask = Number(call.Arg(1));
        if (mask < 0) throw AllianceAccessDenied();
        var contactIds = ContactIds(call.Arg(0));
        var changes = await store.AssignAllianceContactLabelsAsync(actor,alliance,contactIds,mask,call.Cancellation);
        CorporationNotificationAdapter.OrganizationContactsUpdated(characterSessions,call,alliance,true,
            changes);
        return PyNone.Instance;
    }

    [Method("RemoveLabels")]
    public async ValueTask<PyValue> RemoveLabels(ServiceCall call)
    {
        var (actor,alliance) = await RequireAllianceExecutorDirector(call);
        RequireBoundAlliance(call,alliance);
        var mask = Number(call.Arg(1));
        if (mask < 0) throw AllianceAccessDenied();
        var contactIds = ContactIds(call.Arg(0));
        var changes = await store.RemoveAllianceContactLabelsAsync(actor,alliance,contactIds,mask,call.Cancellation);
        CorporationNotificationAdapter.OrganizationContactsUpdated(characterSessions,call,alliance,true,
            changes);
        return PyNone.Instance;
    }

    private async Task<(long Actor,long Alliance)> RequireAllianceMember(ServiceCall call)
    {
        if (call.Session.CharacterId is not { } actor ||
            await characters.GetAsync(actor,call.Cancellation) is not { } character)
            throw AllianceAccessDenied();
        var corporation = await store.GetAsync(character.CorporationId,call.Cancellation);
        if (corporation is null || corporation.IsNpc || corporation.AllianceId is not { } alliance ||
            await store.AllianceAsync(alliance,call.Cancellation) is not { Deleted:false })
            throw AllianceAccessDenied();
        RequireBoundAlliance(call,alliance);
        return (actor,alliance);
    }

    private void RequireBoundAlliance(ServiceCall call,long alliance)
    {
        if (call.BoundObjectId is not { } oid) return;
        if (!_alliancesByObject.TryGetValue(oid,out var bound) || bound != alliance)
            throw AllianceAccessDenied();
    }

    private static long PositiveIntegerId(PyValue value) => value switch
    {
        PyInt { Value: > 0 } id => id.Value,
        PyLong { Value: > 0 } id => id.Value,
        _ => throw AllianceAccessDenied(),
    };

    private static double ContactStanding(PyValue value) => value switch
    {
        PyInt id => id.Value,
        PyLong id => id.Value,
        PyReal number => number.Value,
        _ => throw AllianceAccessDenied(),
    };

    private static long[] ContactIds(PyValue value)
    {
        var items = value switch
        {
            PyList list => list.Items,
            PyTuple tuple => tuple.Items,
            _ => throw AllianceAccessDenied(),
        };
        if (items.Count > MaxAllianceContactIds)
            throw new CorporationError("ALLIANCE_BULK_LIMIT_EXCEEDED");
        var ids = items.Select(item => item switch
        {
            PyInt { Value: > 0 } id => id.Value,
            PyLong { Value: > 0 } id => id.Value,
            _ => throw AllianceAccessDenied(),
        }).ToArray();
        return ids.Distinct().ToArray();
    }

    private static long[] OwnerIds(PyValue value)
    {
        var items = value switch
        {
            PyList list => list.Items,
            PyTuple tuple => tuple.Items,
            _ => throw new CorporationError("ALLIANCE_OWNER_IDS_INVALID"),
        };
        if (items.Count > MaxAllianceContactIds)
            throw new CorporationError("ALLIANCE_BULK_LIMIT_EXCEEDED");
        var ids = items.Select(value => value switch
        {
            PyInt { Value: > 0 } id => id.Value,
            PyLong { Value: > 0 } id => id.Value,
            _ => throw new CorporationError("ALLIANCE_OWNER_ID_INVALID"),
        }).ToArray();
        return ids.Distinct().ToArray();
    }

    private static PyValue EveOwnerRow(long ownerId, string ownerName, int typeId, int gender) =>
        Py.Row(["ownerID", "ownerName", "typeID", "gender", "ownerNameID"], [
            CorporationWire.Id(ownerId), new PyWString(ownerName), new PyInt(typeId),
            new PyInt(gender), PyNone.Instance]);

    [Method("MachoResolveObject")]
    public async ValueTask<PyValue> MachoResolveObject(ServiceCall call) =>
        await store.AllianceAsync(await Id(call),call.Cancellation) is not null ? new PyInt(MachoMessage.ProxyNodeId) : PyNone.Instance;

    [Method("MachoBindObject")]
    public async ValueTask<PyValue> MachoBindObject(ServiceCall call)
    {
        var alliance = await Id(call);
        if (await store.AllianceAsync(alliance,call.Cancellation) is null) return PyNone.Instance;
        var oid = $"N={MachoMessage.ProxyNodeId}:{BoundObjectIds.Next()}";
        _alliancesByObject[oid] = alliance;
        PyValue result = PyNone.Instance;
        if (call.Arg(1) is PyTuple { Items.Count:>0 } nested)
        {
            var args = nested.Items.Count>1 ? nested.Items[1] switch { PyTuple t => t.Items,PyList l => l.Items,_ => [] } : [];
            result = await ((IService)this).CallAsync(new ServiceCall { Method=JsSemantics.StringValue(nested.Items[0]) ?? "",Args=args,
                Kwargs=nested.Items.Count>2 ? nested.Items[2] : PyNone.Instance,Session=call.Session,CallId=call.CallId,BoundObjectId=oid,Cancellation=call.Cancellation });
        }
        return Py.Tuple(new PySubStruct(new PySubStream(Py.Tuple(new PyStr(oid),CorporationWire.Time(now())))),result);
    }
    public void OnBoundObjectReleased(string oid,ClientSession? session) => _alliancesByObject.TryRemove(oid,out _);

    [Method("GetBulletins")]
    public async ValueTask<PyValue> GetBulletins(ServiceCall call)
    {
        var authority = await RequireAllianceMember(call);
        var bulletins = await store.AllianceBulletinsAsync(authority.Alliance, call.Cancellation);
        var descriptor = AllianceBulletinDescriptor;
        return new PyObject(new PyStr("carbon.common.script.sys.crowset.CRowset"), Py.Dict(
            ("header", descriptor.Header),
            ("RowClass", new PyToken("util.Row")),
            ("lines", new PyList([.. bulletins.Select(bulletin => AllianceBulletinRow(descriptor, bulletin))]))));
    }

    [Method("GetBulletinEntries")]
    public ValueTask<PyValue> GetBulletinEntries(ServiceCall call) => GetBulletins(call);

    [Method("GetBulletin")]
    public async ValueTask<PyValue> GetBulletin(ServiceCall call)
    {
        var authority = await RequireAllianceMember(call);
        var bulletin = await store.AllianceBulletinAsync(authority.Alliance, PositiveIntegerId(call.Arg(0)), call.Cancellation);
        return bulletin is null ? PyNone.Instance : AllianceBulletinRow(AllianceBulletinDescriptor, bulletin);
    }

    internal static (PyValue BulletinId,PyValue EditDateTime) BulletinEditArguments(ServiceCall call) =>
        (call.Kwarg("bulletinID") ?? call.Arg(2),call.Kwarg("editDateTime") ?? call.Arg(3));

    [Method("AddBulletin")]
    public async ValueTask<PyValue> AddBulletin(ServiceCall call)
    {
        var (actor, alliance) = await RequireAllianceDirector(call);
        var title = JsSemantics.StringValue(call.Arg(0)) ?? "";
        var body = JsSemantics.StringValue(call.Arg(1)) ?? "";
        if (title.Length > 100 || body.Length > 4000)
            throw new CorporationError("ALLIANCE_BULLETIN_LIMIT_EXCEEDED");
        var nowFiletime = Number(CorporationWire.Time(now()));
        var (bulletinIdArgument,editDateTimeArgument) = BulletinEditArguments(call);
        var editFiletime = Number(editDateTimeArgument);
        var bulletinId = bulletinIdArgument is PyNone ? 0 : PositiveIntegerId(bulletinIdArgument);
        long id;
        try
        {
            id = await store.AddAllianceBulletinAsync(alliance, actor, title, body,
                bulletinId > 0 ? bulletinId : null, nowFiletime,
                editFiletime > 0 ? editFiletime : nowFiletime, call.Cancellation);
        }
        catch (CorporationError error) when (error.Code == "ALLIANCE_BULLETIN_COUNT_EXCEEDED")
        {
            throw MachoErrors.ThrowUserError("CorpTooManyBulletins");
        }
        return new PyInt(id);
    }

    [Method("UpdateBulletin")]
    public async ValueTask<PyValue> UpdateBulletin(ServiceCall call)
    {
        var (actor, alliance) = await RequireAllianceDirector(call);
        var bulletinId = PositiveIntegerId(call.Arg(0));
        var title = JsSemantics.StringValue(call.Arg(1)) ?? "";
        var body = JsSemantics.StringValue(call.Arg(2)) ?? "";
        if (title.Length > 100 || body.Length > 4000)
            throw new CorporationError("ALLIANCE_BULLETIN_LIMIT_EXCEEDED");
        var nowFiletime = Number(CorporationWire.Time(now()));
        var editFiletime = Number(call.Arg(3));
        try
        {
            return new PyInt(await store.AddAllianceBulletinAsync(alliance, actor, title, body,
                bulletinId, nowFiletime, editFiletime > 0 ? editFiletime : nowFiletime, call.Cancellation));
        }
        catch (CorporationError error) when (error.Code == "ALLIANCE_BULLETIN_COUNT_EXCEEDED")
        {
            throw MachoErrors.ThrowUserError("CorpTooManyBulletins");
        }
    }

    [Method("DeleteBulletin")]
    public async ValueTask<PyValue> DeleteBulletin(ServiceCall call)
    {
        var (actor, alliance) = await RequireAllianceDirector(call);
        if (call.Arg(0) is not PyNone)
            await store.DeleteAllianceBulletinAsync(alliance, actor, PositiveIntegerId(call.Arg(0)), call.Cancellation);
        return PyNone.Instance;
    }

    [Method("UpdateBulletinOrder")]
    public async ValueTask<PyValue> UpdateBulletinOrder(ServiceCall call)
    {
        var (actor, alliance) = await RequireAllianceDirector(call);
        await store.UpdateAllianceBulletinOrderAsync(alliance, actor, ContactIds(call.Arg(0)), call.Cancellation);
        return PyNone.Instance;
    }

    private async Task<(long Actor,long Alliance)> RequireAllianceDirector(ServiceCall call)
    {
        var (actor, allianceId) = await RequireAllianceMember(call);
        var character = await characters.GetAsync(actor, call.Cancellation);
        var corporation = character is null
            ? null
            : await store.GetAsync(character.CorporationId, call.Cancellation);
        var member = await store.MemberAsync(actor, call.Cancellation);
        if (corporation is null || corporation.IsNpc || member is null || member.CorporationId != corporation.Id ||
            (CorporationRoles.Session(corporation, member, null,
                await store.TitlesAsync(corporation.Id, call.Cancellation)).AtAll & CorporationRoles.Director) == 0)
            throw AllianceAccessDenied();
        return (actor, allianceId);
    }

    private async Task<(long Actor,long Alliance,long Corporation)> RequireAllianceRole(
        ServiceCall call,long roleMask,bool executorOnly)
    {
        var (actor,allianceId) = await RequireAllianceMember(call);
        var character = await characters.GetAsync(actor,call.Cancellation);
        var corporation = character is null
            ? null
            : await store.GetAsync(character.CorporationId,call.Cancellation);
        var member = await store.MemberAsync(actor,call.Cancellation);
        if (corporation is null || corporation.IsNpc || member?.CorporationId != corporation.Id)
            throw AllianceAccessDenied();
        var roles = CorporationRoles.Session(corporation,member,call.Session.GetInt("stationid"),
            await store.TitlesAsync(corporation.Id,call.Cancellation));
        if ((roles.AtAll & roleMask) == 0)
            throw AllianceAccessDenied();
        if (executorOnly && (await store.AllianceAsync(allianceId,call.Cancellation))?.ActiveExecutorId != corporation.Id)
            throw AllianceAccessDenied();
        return (actor,allianceId,corporation.Id);
    }

    private async Task<(string Key,PyValue Value)[]?> AllianceNotificationFieldsAsync(
        long allianceId, CancellationToken token)
    {
        var alliance = await store.AllianceAsync(allianceId, token);
        if (alliance is null) return null;
        var counts = await store.AllianceCharacterCountsAsync([allianceId], token);
        var prime = await store.AlliancePrimeTimeAsync(allianceId, token);
        var sovereignty = readSovSnapshot is null ? null : await readSovSnapshot(allianceId, token);
        var soleSystemId = sovereignty is null ? null : SoleSovereigntySystemId(sovereignty, allianceId);
        var capital = await store.AllianceCapitalSystemAsync(allianceId, soleSystemId, token);
        return AllianceFields(alliance, counts.GetValueOrDefault(allianceId),
            prime.CurrentHour, prime.NewHour, prime.ValidAfterFileTime, capital.CurrentSystemId,
            await CanDeclareWarAsync(alliance, token));
    }

    private async ValueTask<bool> CanDeclareWarAsync(Alliance alliance, CancellationToken token) =>
        !alliance.Deleted && readWarEligibility is not null &&
        (await readWarEligibility([alliance.Id], token)).GetValueOrDefault(alliance.Id);

    private static Descriptor AllianceBulletinDescriptor => CorporationWire.DescriptorOf(
        ("bulletinID", 0x03), ("ownerID", 0x03), ("createDateTime", 0x40), ("editDateTime", 0x40),
        ("editCharacterID", 0x03), ("title", 0x82), ("body", 0x82), ("sortOrder", 0x03));

    private static PyValue AllianceBulletinRow(Descriptor descriptor, CorporationBulletin bulletin) =>
        new PyPackedRow(descriptor,
        [
            new PyInt(bulletin.BulletinId), new PyInt(bulletin.CorporationId),
            new PyLong(bulletin.CreateDateTime), new PyLong(bulletin.EditDateTime),
            new PyInt(bulletin.EditCharacterId), new PyWString(bulletin.Title),
            new PyWString(bulletin.Body), new PyInt(bulletin.SortOrder)
        ]);
}

// Alliance application deadlines, war holds and affiliations use the shared Scheduler, Relations and EventBus.
public sealed class AllianceApplicationDueWorker(
    CorporationStore store,
    PgCharacterStore characters,
    Eve.Scheduler.DurableScheduler scheduler,
    Eve.Relations.RelationStore relations,
    Eve.Events.EventBus events,
    Func<long, CancellationToken, Task> affiliationChanged,CharacterSessions? characterSessions = null,
    Func<long, CancellationToken, ValueTask<bool>>? readWarEligibility = null)
{
    public const string JobKind = "alliance.application.effective";
    private const string AffiliationSubscriber = "alliance.affiliation.sessions";

    public async Task RegisterAsync(CancellationToken token = default)
    {
        store.CorporationMemberAffiliationWriter = WriteCorporationMemberAffiliationAsync;
        scheduler.Register(JobKind, HandleAsync);
        events.Subscribe(AffiliationSubscriber,
            ["relation.affiliation.corporation.changed", "relation.affiliation.corporation.ended",
             "relation.affiliation.alliance.changed", "relation.affiliation.alliance.ended"],
            NotifyAffiliationChangedAsync);
        await ReconcileCorporationMemberAffiliationsAsync(token);
        await ReconcileAllianceAffiliationsAsync(token);
        foreach (var job in await store.PendingAllianceApplicationJobsAsync(token))
            await scheduler.ScheduleAsync(Spec(job), token);
    }

    private async Task ReconcileCorporationMemberAffiliationsAsync(CancellationToken token)
    {
        var kind = Eve.Relations.RelationKinds.CorporationMember.Name;
        var existing = await relations.ListAsync(kind, token);
        var staleSubjects = existing.Select(relation => relation.Subject).ToHashSet();
        long afterCharacterId = 0;
        while (true)
        {
            var page = await characters.AffiliationsAfterAsync(
                afterCharacterId, Eve.Characters.PgCharacterStore.CorporationAffiliationPageSize, token);
            if (page.Count == 0) break;
            var desired = new Dictionary<long, long?>(page.Count);
            foreach (var affiliation in page)
            {
                if (affiliation.CorporationId <= 0)
                    throw new InvalidOperationException($"character {affiliation.CharacterId} has no valid corporation id");
                desired[affiliation.CharacterId] = affiliation.CorporationId;
                staleSubjects.Remove(affiliation.CharacterId);
            }
            await relations.ReconcileOnePerSubjectBatchAsync(kind, desired,
                "corporation membership reconciliation", token);
            afterCharacterId = page[^1].CharacterId;
        }

        foreach (var batch in staleSubjects.Order().Chunk(Eve.Relations.RelationStore.ReconciliationBatchSize))
        {
            var desired = batch.ToDictionary(subject => subject, _ => (long?)null);
            await relations.ReconcileOnePerSubjectBatchAsync(kind, desired,
                "stale corporation membership reconciliation", token);
        }
    }

    private async Task ReconcileAllianceAffiliationsAsync(CancellationToken token)
    {
        var kind = Eve.Relations.RelationKinds.AllianceMember.Name;
        var desired = (await store.CorporationAllianceAffiliationsAsync(token))
            .ToDictionary(affiliation => affiliation.CorporationId,
                affiliation => affiliation.AllianceId is > 0 ? affiliation.AllianceId : null);
        foreach (var relation in await relations.ListAsync(kind, token))
            desired.TryAdd(relation.Subject, null);

        foreach (var batch in desired.OrderBy(pair => pair.Key).Chunk(Eve.Relations.RelationStore.ReconciliationBatchSize))
        {
            var changes = batch.ToDictionary(pair => pair.Key, pair => pair.Value);
            await relations.ReconcileOnePerSubjectBatchAsync(kind, changes,
                "alliance affiliation reconciliation", token);
        }
    }

    public async Task ScheduleAcceptedAsync(System.Data.Common.DbConnection connection,
        System.Data.Common.DbTransaction transaction, AllianceApplicationDueJob job, CancellationToken token)
    {
        await scheduler.ScheduleAsync((Npgsql.NpgsqlConnection)connection, (Npgsql.NpgsqlTransaction)transaction,
            Spec(job), token);
    }

    public void Wake() => scheduler.Wake();

    private async Task WriteCorporationMemberAffiliationAsync(System.Data.Common.DbConnection connection,
        System.Data.Common.DbTransaction transaction, long characterId, long corporationId, CancellationToken token)
    {
        await relations.SetAsync((Npgsql.NpgsqlConnection)connection, (Npgsql.NpgsqlTransaction)transaction,
            Eve.Relations.RelationKinds.CorporationMember.Name, characterId, corporationId, 1,
            "corporation membership", cancellationToken: token);
    }

    public async Task WriteAffiliationAsync(System.Data.Common.DbConnection connection,
        System.Data.Common.DbTransaction transaction, long corporationId, long? allianceId, CancellationToken token)
    {
        var kind = Eve.Relations.RelationKinds.AllianceMember.Name;
        var pgConnection = (Npgsql.NpgsqlConnection)connection;
        var pgTransaction = (Npgsql.NpgsqlTransaction)transaction;
        if (allianceId is > 0)
        {
            await relations.SetAsync(pgConnection, pgTransaction, kind, corporationId, allianceId.Value, 1,
                "alliance membership", cancellationToken: token);
            return;
        }

        foreach (var current in await relations.FromAsync(kind, corporationId, pgConnection, pgTransaction, token))
            await relations.EndAsync(pgConnection, pgTransaction, kind, corporationId, current.Object,
                "alliance membership ended", token);
    }

    private async Task<IReadOnlyList<AllianceApplicationWar>> ReadWarsAsync(
        long corporationId, long allianceId, CancellationToken token)
    {
        var outgoing = await relations.FromAsync(Eve.Relations.RelationKinds.War.Name, corporationId, cancellationToken: token);
        var incoming = await relations.ToAsync(Eve.Relations.RelationKinds.War.Name, corporationId, cancellationToken: token);
        return outgoing.Concat(incoming)
            .DistinctBy(war => war.Id)
            .Where(war => war.UntilMs is null || war.UntilMs > scheduler.Now)
            .Select(war =>
            {
                var attrs = war.Attrs<System.Text.Json.JsonElement>();
                var mutual = attrs.ValueKind == System.Text.Json.JsonValueKind.Object &&
                    attrs.TryGetProperty("mutual", out var value) &&
                    value.ValueKind == System.Text.Json.JsonValueKind.True;
                return new AllianceApplicationWar(war.Subject, war.Object, mutual);
            })
            .ToArray();
    }

    private async Task HandleAsync(Eve.Scheduler.JobContext job, CancellationToken token)
    {
        var payload = job.Payload<AllianceApplicationDueJob>()
            ?? throw new InvalidOperationException("alliance application job has no payload");
        var result = await store.ProcessDueAllianceApplicationAsync(
            job.Connection, job.Transaction, payload, ReadWarsAsync, WriteAffiliationAsync, token);
        if (result.RescheduleAtMs is { } at)
            job.RunAgainAt(at, payload with { DueAtMs = at });
    }

    private async Task NotifyAffiliationChangedAsync(Eve.Events.EventContext context, CancellationToken token)
    {
        var change = context.Event.Payload<Eve.Relations.RelationChange>()
            ?? throw new InvalidOperationException("affiliation event has no payload");
        var current = await relations.FromAsync(change.Kind, change.Subject,
            (Npgsql.NpgsqlConnection)context.Connection, (Npgsql.NpgsqlTransaction)context.Transaction, token);
        var ended = context.Event.Topic.EndsWith(".ended", StringComparison.Ordinal);
        if (ended ? current.Count != 0 : !current.Any(relation => relation.Object == change.Object))
            return;

        if (change.Kind == Eve.Relations.RelationKinds.CorporationMember.Name)
        {
            await affiliationChanged(change.Subject, token);
            return;
        }
        if (change.Kind == Eve.Relations.RelationKinds.AllianceMember.Name)
        {
            foreach (var character in await characters.ForCorporationAsync(change.Subject, token))
                await affiliationChanged(character.Id, token);
            if (!ended && characterSessions is not null)
            {
                var alliance = await store.AllianceAsync(change.Object,token);
                var member = (await store.AllianceMembersAsync(change.Object,token))
                    .SingleOrDefault(row => row.CorporationId == change.Subject);
                if (alliance is not null && member is not null && member.StartedMs != alliance.CreatedMs)
                {
                    var counts = await store.AllianceCharacterCountsAsync([alliance.Id],token);
                    var prime = await store.AlliancePrimeTimeAsync(alliance.Id,token);
                    var capital = await store.AllianceCapitalSystemAsync(alliance.Id,null,token);
                    var fields = AllianceRegistryService.AllianceFields(alliance,
                        counts.GetValueOrDefault(alliance.Id),prime.CurrentHour,prime.NewHour,
                        prime.ValidAfterFileTime,capital.CurrentSystemId,
                        readWarEligibility is not null && await readWarEligibility(alliance.Id,token));
                    CorporationNotificationAdapter.AllianceChanged(
                        characterSessions,alliance.Id,null,fields);
                    CorporationNotificationAdapter.AllianceMemberChanged(
                        characterSessions,alliance.Id,change.Subject,null,member);
                    CorporationNotificationAdapter.CorporationChanged(
                        characterSessions,change.Subject,"allianceID",PyNone.Instance,new PyInt(alliance.Id));
                }
            }
            return;
        }
        throw new InvalidOperationException($"unexpected affiliation event kind '{change.Kind}'");
    }

    private static Eve.Scheduler.JobSpec Spec(AllianceApplicationDueJob job) =>
        new(JobKind, job.DueAtMs)
        {
            Key = $"alliance-application:{job.ApplicationId}",
            Payload = job,
            OnDuplicate = Eve.Scheduler.OnDuplicate.Replace
        };
}

public sealed partial class CorpRegistryService
{
    private const int MaxAllianceApplications = 5000;
    private static readonly Descriptor AllianceApplicationDescriptor = CorporationWire.DescriptorOf(
        ("allianceID",3),("corporationID",3),("applicationText",130),("state",3),("applicationDateTime",64));

    private async Task<long> RequireAllianceApplicationDirector(ServiceCall call)
    {
        if (call.Session.CharacterId is not { } actor ||
            await characters.GetAsync(actor,call.Cancellation) is not { } character ||
            await store.GetAsync(character.CorporationId,call.Cancellation) is not { IsNpc:false } corporation)
            throw CorporationAccessDenied();
        if (corporation.CeoId != actor)
        {
            var member = await store.MemberAsync(actor,call.Cancellation);
            if (member is null || member.CorporationId != corporation.Id ||
                (CorporationRoles.Session(corporation,member,null,await store.TitlesAsync(corporation.Id,call.Cancellation)).AtAll & CorporationRoles.Director) == 0)
                throw CorporationAccessDenied();
        }
        return corporation.Id;
    }

    [Method("CreateAlliance")]
    public async ValueTask<PyValue> CreateAlliance(ServiceCall call)
    {
        if (call.Session.CharacterId is not { } actor ||
            await characters.GetAsync(actor, call.Cancellation) is not { } character ||
            await store.GetAsync(character.CorporationId, call.Cancellation) is not { IsNpc: false } corporation ||
            corporation.CeoId != actor)
            throw CorporationAccessDenied();

        var wasAlreadyInAlliance = corporation.AllianceId is not null;
        var request = new NewAlliance(
            JsSemantics.StringValue(call.Arg(0)) ?? "", JsSemantics.StringValue(call.Arg(1)) ?? "",
            JsSemantics.StringValue(call.Arg(2)) ?? "", JsSemantics.StringValue(call.Arg(3)) ?? "");
        var operationKey = $"alliance-create:{call.Session.SessionId}:{actor}:{Number(call.CallId)}";
        if (store.AllianceAffiliationWriter is not { } writer)
            throw new CorporationError("ALLIANCE_AFFILIATION_UNAVAILABLE");
        var alliance = await store.CreateAllianceAsync(actor, request, operationKey, writer, call.Cancellation);
        if (store.AllianceMaintenanceBillWriter is { } writeMaintenanceBill)
            await writeMaintenanceBill(alliance.Id, call.Cancellation);
        if (!wasAlreadyInAlliance)
        {
            var counts = await store.AllianceCharacterCountsAsync([alliance.Id],call.Cancellation);
            var fields = AllianceRegistryService.AllianceFields(alliance,counts.GetValueOrDefault(alliance.Id),
                allowWar: readWarEligibility is not null && await readWarEligibility(alliance.Id, call.Cancellation));
            var member = (await store.AllianceMembersAsync(alliance.Id,call.Cancellation))
                .Single(item => item.CorporationId == corporation.Id);
            CorporationNotificationAdapter.AllianceChanged(characterSessions,call,alliance.Id,null,fields);
            CorporationNotificationAdapter.AllianceMemberChanged(
                characterSessions,call,alliance.Id,corporation.Id,null,member);
            CorporationNotificationAdapter.CorporationChanged(
                characterSessions,call,corporation.Id,"allianceID",PyNone.Instance,new PyInt(alliance.Id));
        }
        return new PyInt(alliance.Id);
    }

    [Method("GetAllianceApplications")]
    public async ValueTask<PyValue> GetAllianceApplications(ServiceCall call)
    {
        var corporationId = await RequireAllianceApplicationDirector(call);
        var applications = await store.AllianceApplicationsForCorporationAsync(
            corporationId, MaxAllianceApplications + 1, call.Cancellation);
        if (applications.Count > MaxAllianceApplications)
            throw new CorporationError("ALLIANCE_APPLICATION_LIMIT_EXCEEDED");
        return new PyObjectEx(ObjectExKind.Ex2,
            Py.Tuple(Py.Tuple(new PyToken("carbon.common.script.sys.crowset.CIndexedRowset")),
                Py.Dict(("header",AllianceApplicationDescriptor.Header),("idName",new PyStr("allianceID")),
                    ("columnName",new PyStr("allianceID")))),[],
            [.. applications.Select(application => new KeyValuePair<PyValue,PyValue>(
                new PyInt(application.AllianceId),new PyPackedRow(AllianceApplicationDescriptor,[
                    new PyInt(application.AllianceId),new PyInt(application.CorporationId),new PyWString(application.Text),
                    new PyInt(application.Status),CorporationWire.Time(application.CreatedMs)])))]);
    }

    [Method("GetSuggestedAllianceShortNames")]
    public ValueTask<PyValue> GetSuggestedAllianceShortNames(ServiceCall call)
    {
        var allianceName = JsSemantics.StringValue(call.Arg(0)) ?? "";
        if (allianceName.Length > 50)
            throw new CorporationError("ALLIANCE_NAME_LIMIT_EXCEEDED");
        var normalized = new string(allianceName
            .Where(char.IsAsciiLetterOrDigit).Select(char.ToUpperInvariant).Take(5).ToArray());
        var basis = normalized.Length == 0 ? "ALLY" : normalized;
        var suggestions = new[] { basis,basis[..Math.Min(4,basis.Length)],basis[..Math.Min(3,basis.Length)] + "X" }
            .Select(value => value.Length == 0 ? "ALLY" : value).Distinct(StringComparer.Ordinal);
        return ValueTask.FromResult<PyValue>(new PyList([.. suggestions.Select(value =>
            (PyValue)Py.KeyVal(("shortName",new PyStr(value))))]));
    }
}

public sealed class AllianceMaintenanceBillWorker(
    CorporationStore store,
    Eve.Corporations.CorporationOfficeStore officeStore,
    Eve.Scheduler.DurableScheduler scheduler,
    Func<long> now,
    Func<long, long, long, CancellationToken, Task>? notifyBillIssued = null)
{
    private const int BillTypeId = 5;
    private const long FiletimeEpochOffsetMs = 11_644_473_600_000L;
    private const string JobKind = "alliance-maintenance-bill";

    public Func<long, long, long, CancellationToken, Task>? BillNotificationWriter { get; set; } = notifyBillIssued;
    public Func<long, long>? NextDowntimeAtMs { get; set; }
    public Func<long, long, CancellationToken, Task<bool>>? DropSovereigntyClaimsAsync { get; set; }
    public CharacterSessions? CharacterSessions { get; set; }

    public Func<long, IReadOnlyList<AllianceMember>, long, CancellationToken, Task>? InheritAllianceWarsForClosureAsync { get; set; }
    public Func<long, long, CancellationToken, Task>? EndAllianceWarsAtClosureAsync { get; set; }

    public async Task RegisterAsync(CancellationToken token = default)
    {
        scheduler.Register(JobKind, HandleAsync);
        store.AllianceMaintenanceBillWriter = EnsureAndScheduleAsync;
        store.AllianceEmptyClosureWriter = ScheduleEmptyAllianceClosureAsync;
        await ReconcileAsync(token);
    }

    public async Task ReconcileAsync(CancellationToken token = default)
    {
        foreach (var alliance in await store.AllAlliancesAsync(token))
        {
            var members = await store.AllianceMembersAsync(alliance.Id, token);
            if (alliance.Suspended && members.Count == 0)
            {
                if (await store.AllianceEmptySinceMsAsync(alliance.Id, token) is { } emptySinceMs)
                    await ScheduleEmptyAllianceClosureAsync(alliance.Id, emptySinceMs, token);
                continue;
            }
            if ((await store.AllianceMaintenanceBillsAsync(alliance.Id, token)).Count == 0)
                await EnsureAndScheduleAsync(alliance.Id, token);
        }

        foreach (var bill in await store.PendingAllianceMaintenanceBillsAsync(token))
        {
            if (!bill.Paid) await NotifyBillAsync(bill, token);
            await scheduler.ScheduleAsync(Spec(bill), token);
        }
    }

    private async Task EnsureAndScheduleAsync(long allianceId, CancellationToken token)
    {
        var bill = await store.EnsureInitialAllianceMaintenanceBillAsync(allianceId, token);
        if (bill is { Paid: false })
        {
            await NotifyBillAsync(bill, token);
            await scheduler.ScheduleAsync(Spec(bill), token);
        }
    }

    private async Task NotifyBillAsync(CorporationBill bill, CancellationToken token)
    {
        if (BillNotificationWriter is not { } notify) return;
        var alliance = await store.AllianceAsync(bill.DebtorId, token);
        if (alliance is not { Deleted: false } || alliance.ActiveExecutorId is not { } executorCorporationId)
            return;
        foreach (var member in await store.MembersAsync(executorCorporationId, token))
            await notify(member.CharacterId, alliance.Id, bill.BillId, token);
    }

    private async Task CloseAllianceAtDowntimeAsync(
    AllianceMaintenanceBillDue payload, CancellationToken token)
{
    if (payload.MemberSnapshots is { } members &&
        InheritAllianceWarsForClosureAsync is { } inheritWars)
        await inheritWars(payload.AllianceId, members, now(), token);
    if (DropSovereigntyClaimsAsync is not { } dropSovereignty ||
        !await dropSovereignty(payload.AllianceId, now(), token))
        throw new InvalidOperationException($"could not drop sovereignty for alliance {payload.AllianceId}");
    if (store.AllianceAffiliationWriter is not { } writeAffiliation)
        throw new InvalidOperationException("alliance affiliation writer is not registered");

    var closed = await store.CloseAllianceForMaintenanceAsync(
        payload.AllianceId, now(), writeAffiliation, token,
        payload.BillId > 0 ? payload.BillId : null);
    if (!closed.After.Deleted)
        throw new InvalidOperationException($"alliance {payload.AllianceId} did not close");
    if (EndAllianceWarsAtClosureAsync is { } endWars)
        await endWars(payload.AllianceId, now(), token);

    if (CharacterSessions is not { } sessions || payload.AllianceSnapshot is not { } before)
        return;
    foreach (var member in payload.MemberSnapshots ?? [])
        CorporationNotificationAdapter.AllianceMemberChanged(
            sessions, payload.AllianceId, member.CorporationId, member, null);
    var beforeFields = AllianceRegistryService.AllianceFields(before, payload.CharacterCount);
    CorporationNotificationAdapter.AllianceChanged(sessions, payload.AllianceId, beforeFields, null);
    foreach (var member in payload.MemberSnapshots ?? [])
        CorporationNotificationAdapter.CorporationChanged(
            sessions, member.CorporationId, "allianceID",
            new PyInt(payload.AllianceId), PyNone.Instance);
}

    public async Task ScheduleEmptyAllianceClosureAsync(
    System.Data.Common.DbConnection connection,
    System.Data.Common.DbTransaction transaction,
    long allianceId,
    long emptySinceMs,
    CancellationToken token)
{
    if (allianceId <= 0 || emptySinceMs <= 0) return;
    if (connection is not Npgsql.NpgsqlConnection npgsqlConnection ||
        transaction is not Npgsql.NpgsqlTransaction npgsqlTransaction ||
        !ReferenceEquals(transaction.Connection, connection))
        throw new ArgumentException("empty-alliance closure must be scheduled in the membership transaction");
    var closeAt = NextDowntimeAtMs?.Invoke(emptySinceMs)
        ?? throw new InvalidOperationException("alliance closure downtime is not configured");
    await scheduler.ScheduleAsync(npgsqlConnection, npgsqlTransaction,
        EmptyClosureSpec(allianceId, emptySinceMs, Math.Max(now(), closeAt)), token);
}

private async Task ScheduleEmptyAllianceClosureAsync(long allianceId, long emptySinceMs, CancellationToken token)
{
    if (allianceId <= 0 || emptySinceMs <= 0) return;
    var alliance = await store.AllianceAsync(allianceId, token);
    if (alliance is not { Deleted: false, Suspended: true } ||
        (await store.AllianceMembersAsync(allianceId, token)).Count != 0)
        return;
    var closeAt = NextDowntimeAtMs?.Invoke(emptySinceMs)
        ?? throw new InvalidOperationException("alliance closure downtime is not configured");
    await scheduler.ScheduleAsync(
        EmptyClosureSpec(allianceId, emptySinceMs, Math.Max(now(), closeAt)), token);
}

private static Eve.Scheduler.JobSpec EmptyClosureSpec(long allianceId, long emptySinceMs, long closeAtMs) =>
    new(JobKind, closeAtMs)
    {
        Key = $"alliance-empty-closure:{allianceId}:{emptySinceMs}",
        Payload = new AllianceMaintenanceBillDue(allianceId, 0, CloseAtDowntime: true),
        OnDuplicate = Eve.Scheduler.OnDuplicate.Replace
    };

    private async Task HandleAsync(Eve.Scheduler.JobContext job, CancellationToken token)
{
    var payload = job.Payload<AllianceMaintenanceBillDue>()
        ?? throw new InvalidOperationException("alliance maintenance bill job has no payload");
    CorporationBill? bill = payload.BillId > 0
        ? (await store.AllianceMaintenanceBillsAsync(payload.AllianceId, token))
            .SingleOrDefault(entry => entry.BillId == payload.BillId)
        : null;
    if (payload.BillId > 0 && bill is null && !payload.CloseAtDowntime) return;

    var nowMs = now();
    var dueAtMs = bill is null ? nowMs : UnixMilliseconds(bill.DueFiletime);
    if (dueAtMs > nowMs)
    {
        job.RunAgainAt(dueAtMs, payload);
        return;
    }
    if (payload.CloseAtDowntime)
    {
        if (bill is { Paid: true })
        {
            await RenewAsync(bill, token);
            return;
        }
        if (payload.AllianceSnapshot is null || payload.MemberSnapshots is null)
        {
            var alliance = await store.AllianceAsync(payload.AllianceId, token);
            if (alliance is null) return;
            var members = await store.AllianceMembersAsync(payload.AllianceId, token);
            var counts = await store.AllianceCharacterCountsAsync([payload.AllianceId], token);
            job.RunAgainAt(checked(nowMs + 1), payload with
            {
                AllianceSnapshot = alliance,
                MemberSnapshots = members.ToArray(),
                CharacterCount = counts.GetValueOrDefault(payload.AllianceId)
            });
            return;
        }
        await CloseAllianceAtDowntimeAsync(payload, token);
        return;
    }
    if (bill is null) return;
    if (bill.Paid)
    {
        await RenewAsync(bill, token);
        return;
    }

    var allianceState = await store.AllianceAsync(payload.AllianceId, token);
    if (allianceState is not { Deleted: false } || allianceState.ActiveExecutorId is not { } executorCorporationId)
        return;
    var allianceSettings = await officeStore.AutomaticPaySettingsAsync([allianceState.Id], token);
    if (allianceSettings.TryGetValue(allianceState.Id, out var payerPolicy) &&
        payerPolicy.EnabledBillTypes.GetValueOrDefault(BillTypeId))
    {
        var executorSettings = await officeStore.AutomaticPaySettingsAsync([executorCorporationId], token);
        var accountKey = executorSettings.TryGetValue(executorCorporationId, out var settings) &&
            settings.DivisionId is >= 1000 and <= 1006 ? settings.DivisionId : 1000;
        if (await store.PayAllianceMaintenanceBillAsync(
                bill.BillId, allianceState.Id, executorCorporationId, accountKey, nowMs, token))
        {
            await RenewAsync(bill, token);
            return;
        }
    }

    var closeAt = NextDowntimeAtMs?.Invoke(dueAtMs)
        ?? throw new InvalidOperationException("alliance closure downtime is not configured");
    job.RunAgainAt(Math.Max(nowMs, closeAt), payload with { CloseAtDowntime = true });
}

    private async Task RenewAsync(CorporationBill paidBill, CancellationToken token)
    {
        var next = await store.CreateNextAllianceMaintenanceBillAsync(
            paidBill.DebtorId, paidBill.DueFiletime, token);
        if (next is not null)
        {
            await NotifyBillAsync(next, token);
            await scheduler.ScheduleAsync(Spec(next), token);
        }
    }

    private static Eve.Scheduler.JobSpec Spec(CorporationBill bill) =>
        new(JobKind, UnixMilliseconds(bill.DueFiletime))
        {
            Key = $"alliance-maintenance:{bill.BillId}",
            Payload = new AllianceMaintenanceBillDue(bill.DebtorId, bill.BillId),
            OnDuplicate = Eve.Scheduler.OnDuplicate.Replace
        };

    private static long UnixMilliseconds(long filetime) =>
        Math.Max(0, filetime / 10_000L - FiletimeEpochOffsetMs);

    private sealed record AllianceMaintenanceBillDue(
    long AllianceId,
    long BillId,
    bool CloseAtDowntime = false,
    Alliance? AllianceSnapshot = null,
    AllianceMember[]? MemberSnapshots = null,
    long CharacterCount = 0);
}

public sealed class AllianceWarInheritanceWorker(
    Npgsql.NpgsqlDataSource source,
    CorporationStore store,
    Eve.Corporations.CorporationOfficeStore officeStore,
    Eve.Relations.RelationStore relations,
    Eve.Scheduler.DurableScheduler scheduler,
    Func<long> now,
    CharacterSessions? characterSessions = null)
{
    private const string JobKind = "alliance-war-inheritance";
    private const string WarBillJobKind = "alliance-war-bill-due";
    private const int WarBillTypeId = 4;
    private const long ConcordCorporationId = 1_000_125;
    private const long FiletimeEpochOffsetMs = 11_644_473_600_000L;
    private const long WeekFiletime = 7L * 24 * 60 * 60 * 10_000_000;
    private const long WarCooldownMs = 24L * 60 * 60 * 1000;

    private const string HeadquartersLostTopic = "war.headquarters.lost";

    public void SubscribeToHeadquartersLoss(Eve.Events.EventBus events,
        Func<IReadOnlyList<long>, long, int, System.Text.Json.Nodes.JsonObject, string, CancellationToken, Eve.Events.EventContext?, Task> notifyOwners)
    {
        events.Subscribe("war.headquarters.notifications", [HeadquartersLostTopic], async (context, token) =>
        {
            var notice = context.Event.Payload<HeadquartersLost>()
                ?? throw new InvalidOperationException("War headquarters loss event has no payload.");
            var war = notice.War;
            var data = new System.Text.Json.Nodes.JsonObject
            {
                ["againstID"] = war.AgainstId,
                ["declaredByID"] = war.DeclaredById,
                ["timeDeclared"] = new System.Text.Json.Nodes.JsonObject
                {
                    ["type"] = "long",
                    ["value"] = war.TimeDeclared.ToString(System.Globalization.CultureInfo.InvariantCulture),
                },
                ["warHQ"] = notice.StructureName,
            };
            await notifyOwners([war.DeclaredById, war.AgainstId, .. war.Allies.Select(ally => ally.AllyId)],
                ConcordCorporationId, 223, data, $"war-headquarters-lost:{war.WarId}", token, context);
            context.AfterCommit(_ =>
            {
                CorporationNotificationAdapter.WarChangedBackground(characterSessions, war.DeclaredById,
                    war.AgainstId, WarRegistryService.Payload(war));
                return Task.CompletedTask;
            });
        });
    }

    public async Task HandleHeadquartersLossAsync(Eve.Events.EventContext context, long structureId,
        string structureName, CancellationToken token)
    {
        var wars = await relations.WarsForHeadquartersAsync([structureId], context.Connection, context.Transaction, token);
        foreach (var candidate in wars)
        {
            var ended = await EndForHeadquartersLossAsync(context.Connection, context.Transaction,
                candidate, structureId, context.Event.OccurredMs, token);
            if (ended is null) continue;
            await context.PublishAsync(HeadquartersLostTopic, new HeadquartersLost(ended, structureName),
                $"war:{ended.WarId}", token);
        }
    }

    private sealed record HeadquartersLost(WarsInfoMgrService.WarRecord War, string StructureName);

    private async Task<WarsInfoMgrService.WarRecord?> EndForHeadquartersLossAsync(
        Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction transaction,
        Eve.Relations.Relation candidate, long structureId, long lostAtMs, CancellationToken token)
    {
        var before = WarsInfoMgrService.Record(candidate, []);
        if (before.Mutual || before.TimeFinished.HasValue) return null;
        if (before.BillId is { } billId)
            await store.WarNegotiations.InvalidateUnpaidWarBillAsync(connection, transaction, billId, candidate.Id, token);
        var current = await relations.GetAsync("war", candidate.Subject, candidate.Object,
            connection, transaction, token, forUpdate: true);
        if (current?.Id != candidate.Id || current.AttrsJson != candidate.AttrsJson)
            throw new InvalidOperationException("War changed while processing headquarters loss.");
        var allies = await relations.ToAsync("war.ally", current.Id, connection, transaction, token);
        var war = WarsInfoMgrService.Record(current, allies);
        if ((war.WarHqId ?? war.WarHq) != structureId) return null;
        var finish = checked(lostAtMs + WarCooldownMs);
        var attributes = Attributes(current.Attrs<System.Text.Json.JsonElement>());
        attributes["timeFinished"] = Filetime(finish).ToString(System.Globalization.CultureInfo.InvariantCulture);
        attributes["reasonEnded"] = 3;
        await relations.SetAsync(connection, transaction, "war", current.Subject, current.Object, current.Value,
            "war-headquarters-lost", attributes, finish, token);
        await store.WarNegotiations.CreatePeaceTreatiesAsync(connection, transaction, war.WarId, war.DeclaredById,
            war.AgainstId, peaceReason: 1, createdDateTime: Filetime(lostAtMs),
            expiryDateTime: checked(Filetime(lostAtMs) + 2 * WeekFiletime), token: token);
        return war with { TimeFinished = Filetime(finish), ReasonEnded = 3 };
    }

    public Task RegisterAsync()
    {
        scheduler.Register(JobKind, HandleAsync);
        scheduler.Register(WarBillJobKind, HandleWarBillAsync);
        store.AllianceWarInheritanceWriter = ScheduleAsync;
        store.WarBillDueWriter = ScheduleWarBillAsync;
        store.WarBillPayable = IsWarBillPayableAsync;
        return ReconcileWarBillsAsync();
    }

    private async Task<bool> IsWarBillPayableAsync(Npgsql.NpgsqlConnection connection,
        Npgsql.NpgsqlTransaction transaction, CorporationBill bill, CancellationToken token)
    {
        var war = await relations.GetByIdAsync(bill.WarId, connection, transaction, token);
        if (war is not { Kind: "war" }) return false;
        var current = await relations.GetAsync("war", war.Subject, war.Object, connection, transaction, token, forUpdate: true);
        return current?.Id == bill.WarId && !(current.UntilMs <= now()) && WarBillInvalidStatus(bill, current) is null;
    }

    public async Task ScheduleAsync(
        System.Data.Common.DbConnection databaseConnection,
        System.Data.Common.DbTransaction databaseTransaction,
        long allianceId, long corporationId, long membershipStartedMs, long leftAtMs,
        CancellationToken token)
    {
        if (databaseConnection is not Npgsql.NpgsqlConnection connection ||
            databaseTransaction is not Npgsql.NpgsqlTransaction transaction ||
            !ReferenceEquals(databaseTransaction.Connection, databaseConnection))
            throw new ArgumentException("alliance war inheritance must share the departure transaction");
        var wars = await ReadWarSnapshotsAsync(connection, transaction, allianceId, leftAtMs, token);
        if (wars.Length == 0) return;
        var payload = new AllianceWarInheritanceDue(
            allianceId, corporationId, membershipStartedMs, leftAtMs, wars);
        await scheduler.ScheduleAsync(connection, transaction, Spec(payload), token);
    }

    public async Task ReconcileWarBillsAsync(CancellationToken token = default)
    {
        foreach (var bill in await store.PendingWarBillsAsync(token))
        {
            var war = bill.WarId > 0
                ? await relations.GetByIdAsync(bill.WarId, cancellationToken: token)
                : null;
            if (WarBillInvalidStatus(bill, war) is { } status)
            {
                await store.MarkWarBillProcessedAsync(bill.BillId, status, token);
                continue;
            }
            await scheduler.ScheduleAsync(WarBillSpec(bill), token);
        }
    }

    public async Task ScheduleWarBillAsync(long billId, CancellationToken token = default)
    {
        var bill = await store.PendingWarBillAsync(billId, token);
        if (bill is null || bill.WarId <= 0) return;
        var war = await relations.GetByIdAsync(bill.WarId, cancellationToken: token);
        if (war is null || Long(war.Attrs<System.Text.Json.JsonElement>(), "billID") != bill.BillId) return;
        await scheduler.ScheduleAsync(WarBillSpec(bill), token);
    }

    private Task ScheduleWarBillAsync(
        Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction transaction,
        long billId, long dueFiletime, CancellationToken token) =>
        scheduler.ScheduleAsync(connection, transaction, WarBillSpec(billId, dueFiletime), token);

    private async Task HandleWarBillAsync(Eve.Scheduler.JobContext job, CancellationToken token)
    {
        var payload = job.Payload<WarBillDue>()
            ?? throw new InvalidOperationException("war bill job has no payload");
        var bill = await store.PendingWarBillAsync(payload.BillId, token);
        if (bill is null) return;
        var nowMs = now();
        var dueAtMs = UnixMilliseconds(bill.DueFiletime);
        if (dueAtMs > nowMs)
        {
            job.RunAgainAt(dueAtMs, payload);
            return;
        }
        if (bill.WarId <= 0)
        {
            await store.MarkWarBillProcessedAsync(bill.BillId, "orphaned", token);
            return;
        }
        var war = await relations.GetByIdAsync(bill.WarId, cancellationToken: token);
        if (WarBillInvalidStatus(bill, war) is { } status)
        {
            await store.MarkWarBillProcessedAsync(bill.BillId, status, token);
            return;
        }
        if (war!.UntilMs is { } untilMs && untilMs <= nowMs)
        {
            await store.MarkWarBillProcessedAsync(bill.BillId, "inactive", token);
            return;
        }

        if (!bill.Paid)
            await TryAutoPayWarBillAsync(bill, nowMs, token);
        var currentBill = await store.PendingWarBillAsync(payload.BillId, token);
        if (currentBill is null) return;
        if (currentBill.Paid)
        {
            await RenewPaidWarBillAsync(currentBill, war, token);
            return;
        }
        await DefaultWarBillAsync(currentBill, war, nowMs, payload, job, token);
    }

    private async Task TryAutoPayWarBillAsync(CorporationBill bill, long paidAtMs, CancellationToken token)
    {
        var debtorSettings = await officeStore.AutomaticPaySettingsAsync([bill.DebtorId], token);
        if (!debtorSettings.TryGetValue(bill.DebtorId, out var policy) ||
            !policy.EnabledBillTypes.GetValueOrDefault(WarBillTypeId))
            return;

        var corporation = await store.GetAsync(bill.DebtorId, token);
        if (corporation is not null)
        {
            if (corporation is not { IsNpc: false, Deleted: false }) return;
            var accountKey = policy.DivisionId is >= 1000 and <= 1006 ? policy.DivisionId : 1000;
            await store.PayCorporationWarBillAsync(bill.BillId, corporation.Id, accountKey, paidAtMs, token);
            return;
        }

        var alliance = await store.AllianceAsync(bill.DebtorId, token);
        if (alliance is not { Deleted: false, ActiveExecutorId: { } executorCorporationId })
            return;
        var executorSettings = await officeStore.AutomaticPaySettingsAsync([executorCorporationId], token);
        var executorPolicy = executorSettings[executorCorporationId];
        var walletDivision = executorPolicy.DivisionId is >= 1000 and <= 1006
            ? executorPolicy.DivisionId
            : 1000;
        await store.PayAllianceWarBillAsync(
            bill.BillId, alliance.Id, executorCorporationId, walletDivision, paidAtMs, token);
    }

    private async Task RenewPaidWarBillAsync(
        CorporationBill bill, Eve.Relations.Relation war, CancellationToken token)
    {
        WarsInfoMgrService.WarRecord? updatedWar = null;
        var nextDueFiletime = checked(bill.DueFiletime + WeekFiletime);
        await store.RenewWarBillAsync(
            bill.BillId,
            async (connection, transaction, warId, nextBillId, cancellationToken) =>
            {
                var current = await relations.GetAsync(
                    "war", war.Subject, war.Object, connection, transaction, cancellationToken, forUpdate: true);
                if (current is null || current.Id != warId ||
                    WarBillInvalidStatus(bill, current) is not null)
                    throw new CorporationError("WAR_BILL_RENEWAL_WAR_INACTIVE");
                var attributes = Attributes(current.Attrs<System.Text.Json.JsonElement>());
                attributes["billID"] = nextBillId;
                await relations.SetAsync(
                    connection, transaction, "war", current.Subject, current.Object, current.Value,
                    "war-bill-renewed", attributes, current.UntilMs, cancellationToken);
                await scheduler.ScheduleAsync(
                    connection, transaction, WarBillSpec(nextBillId, nextDueFiletime), cancellationToken);
                var allies = await relations.ToAsync("war.ally", current.Id, connection, transaction, cancellationToken);
                updatedWar = WarsInfoMgrService.Record(current, allies) with { BillId = nextBillId };
            },
            token);
        if (updatedWar is not null)
            CorporationNotificationAdapter.WarChangedBackground(
                characterSessions, war.Subject, war.Object, WarRegistryService.Payload(updatedWar));
    }

    private async Task DefaultWarBillAsync(
        CorporationBill bill, Eve.Relations.Relation war, long nowMs,
        WarBillDue payload, Eve.Scheduler.JobContext job, CancellationToken token)
    {
        var finishAtMs = checked(nowMs + 24L * 60 * 60 * 1000);
        var finishAtFiletime = Filetime(finishAtMs);
        WarsInfoMgrService.WarRecord? endedWar = null;
        var processed = await store.MarkWarBillProcessedAsync(
            bill.BillId, "defaulted", token,
            async (connection, transaction, pendingBill, cancellationToken) =>
            {
                var current = await relations.GetAsync(
                    "war", war.Subject, war.Object, connection, transaction, cancellationToken, forUpdate: true);
                if (current is null || current.Id != pendingBill.WarId ||
                    current.UntilMs is { } until && until <= nowMs ||
                    WarBillInvalidStatus(pendingBill, current) is not null)
                    return false;
                var attributes = Attributes(current.Attrs<System.Text.Json.JsonElement>());
                attributes["timeFinished"] = finishAtFiletime.ToString(
                    System.Globalization.CultureInfo.InvariantCulture);
                attributes["reasonEnded"] = 10;
                await relations.SetAsync(
                    connection, transaction, "war", current.Subject, current.Object, current.Value,
                    "war-unpaid-bill", attributes, finishAtMs, cancellationToken);
                await store.WarNegotiations.CreatePeaceTreatiesAsync(connection, transaction, current.Id,
                    current.Subject, current.Object, peaceReason: 5, createdDateTime: Filetime(nowMs),
                    expiryDateTime: checked(Filetime(nowMs) + 2 * WeekFiletime), token: cancellationToken);
                var allies = await relations.ToAsync("war.ally", current.Id, connection, transaction, cancellationToken);
                endedWar = WarsInfoMgrService.Record(current, allies) with { TimeFinished = finishAtFiletime, ReasonEnded = 10 };
                return true;
            });
        if (!processed)
        {
            var latest = await store.PendingWarBillAsync(bill.BillId, token);
            if (latest is { Paid: true })
            {
                await RenewPaidWarBillAsync(latest, war, token);
                return;
            }
            if (latest is not null)
                job.RunAgainAt(checked(nowMs + 1000), payload);
            return;
        }
        if (endedWar is not null)
            CorporationNotificationAdapter.WarChangedBackground(
                characterSessions, war.Subject, war.Object, WarRegistryService.Payload(endedWar));
    }

    private static string? WarBillInvalidStatus(
        CorporationBill bill, Eve.Relations.Relation? war)
    {
        if (bill.WarId <= 0 || war is null) return "orphaned";
        var attributes = war.Attrs<System.Text.Json.JsonElement>();
        if (Long(attributes, "billID") != bill.BillId) return "superseded";
        if (Bool(attributes, "mutual") || NullableLong(attributes, "timeFinished") is not null ||
            war.Subject != bill.DebtorId || war.Subject <= 0 || war.Object <= 0)
            return "inactive";
        return null;
    }

    private static Eve.Scheduler.JobSpec WarBillSpec(CorporationBill bill) =>
        WarBillSpec(bill.BillId, bill.DueFiletime);

    private static Eve.Scheduler.JobSpec WarBillSpec(long billId, long dueFiletime) =>
        new(WarBillJobKind, UnixMilliseconds(dueFiletime))
        {
            Key = $"war-bill:{billId}",
            Payload = new WarBillDue(billId),
            OnDuplicate = Eve.Scheduler.OnDuplicate.Replace
        };

    public async Task InheritForAllianceClosureAsync(
        long allianceId, IReadOnlyList<AllianceMember> members, long closedAtMs,
        CancellationToken token = default)
    {
        foreach (var member in members.OrderBy(member => member.CorporationId))
        {
            var wars = await ReadWarSnapshotsAsync(allianceId, closedAtMs, token);
            if (wars.Length == 0) continue;
            await InheritAsync(new AllianceWarInheritanceDue(
                allianceId, member.CorporationId, member.StartedMs, closedAtMs, wars), token);
        }
    }

    public async Task EndAllianceWarsAsync(long allianceId, long endedAtMs, CancellationToken token = default)
    {
        if (allianceId <= 0 || endedAtMs < 0) return;
        var endedAtFiletime = Filetime(endedAtMs);
        var endedWars = new List<WarsInfoMgrService.WarRecord>();
        await using (var connection = await source.OpenConnectionAsync(token))
        await using (var transaction = await connection.BeginTransactionAsync(token))
        {
            var wars = (await relations.FromAsync("war", allianceId, connection, transaction, token))
                .Concat(await relations.ToAsync("war", allianceId, connection, transaction, token))
                .DistinctBy(war => war.Id)
                .ToArray();
            foreach (var war in wars)
            {
                var attributes = Attributes(war.Attrs<System.Text.Json.JsonElement>());
                var finished = NullableLong(attributes, "timeFinished");
                if (finished is { } finish && finish <= endedAtFiletime) continue;
                var updated = (System.Text.Json.Nodes.JsonObject)attributes.DeepClone();
                updated["timeFinished"] = endedAtFiletime.ToString(System.Globalization.CultureInfo.InvariantCulture);
                updated["reasonEnded"] = 13;
                await relations.SetAsync(connection, transaction, "war", war.Subject, war.Object,
                    war.Value, "alliance-closed", updated, null, token);
                await relations.EndAsync(connection, transaction, "war", war.Subject, war.Object,
                    "alliance-closed", token);
                var allies = await relations.ToAsync("war.ally", war.Id, connection, transaction, token);
                endedWars.Add(WarsInfoMgrService.Record(war, allies) with { TimeFinished = endedAtFiletime, ReasonEnded = 13 });
            }
            await transaction.CommitAsync(token);
        }
        foreach (var war in endedWars)
            CorporationNotificationAdapter.WarChangedBackground(
                characterSessions, war.DeclaredById, war.AgainstId, WarRegistryService.Payload(war));
    }

    private async Task HandleAsync(Eve.Scheduler.JobContext job, CancellationToken token)
    {
        var payload = job.Payload<AllianceWarInheritanceDue>()
            ?? throw new InvalidOperationException("alliance war inheritance job has no payload");
        if (payload.LeftAtMs > now())
        {
            job.RunAgainAt(payload.LeftAtMs, payload);
            return;
        }
        await InheritAsync(payload, token);
    }

    private async Task InheritAsync(AllianceWarInheritanceDue job, CancellationToken token)
    {
        foreach (var sourceWar in job.Wars.OrderBy(war => war.WarId))
        {
            if (sourceWar.AllianceAlly is { } ally)
                await InheritAllyAsync(job, sourceWar, ally, token);
            else
                await InheritPrincipalAsync(job, sourceWar, token);
        }
    }

    private async Task InheritPrincipalAsync(
        AllianceWarInheritanceDue job, AllianceWarSnapshot sourceWar, CancellationToken token)
    {
        var allianceIsAggressor = sourceWar.DeclaredById == job.AllianceId;
        var allianceIsDefender = sourceWar.AgainstId == job.AllianceId;
        if (allianceIsAggressor == allianceIsDefender) return;

        var declaredById = allianceIsAggressor ? job.CorporationId : sourceWar.DeclaredById;
        var againstId = allianceIsDefender ? job.CorporationId : sourceWar.AgainstId;
        if (declaredById <= 0 || againstId <= 0 || declaredById == againstId) return;
        var operationKey = $"alliance-war-inheritance:{job.AllianceId}:{job.CorporationId}:{job.MembershipStartedMs}:{sourceWar.WarId}";
        var inheritedFinish = sourceWar.TimeFinishedFiletime;
        if (!sourceWar.Mutual && inheritedFinish is null && sourceWar.CycleInferred)
            inheritedFinish = sourceWar.CycleEndFiletime;
        var needsBill = !sourceWar.Mutual && sourceWar.TimeFinishedFiletime is null &&
            !sourceWar.CycleInferred && sourceWar.CycleEndFiletime is not null;
        var warHqId = allianceIsDefender ? sourceWar.WarHqId : null;

        if (needsBill)
        {
            var due = sourceWar.CycleEndFiletime!.Value;
            var payerCorporation = await store.GetAsync(declaredById, token);
            if (payerCorporation is not null)
            {
                var actorId = sourceWar.DeclaredByCharacterId > 0
                    ? sourceWar.DeclaredByCharacterId
                    : payerCorporation.CeoId;
                var result = await store.CreateWarDeclarationAsync(
                    declaredById, actorId, againstId, warHqId,
                    sourceWar.TimeDeclaredFiletime, sourceWar.TimeStartedFiletime, due,
                    WarBillTypeId, CorporationStore.WarDeclarationFeeIsk, ConcordCorporationId, operationKey,
                    (connection, transaction, billId, cancellationToken) =>
                        CreateInheritedRelationAsync(connection, transaction, job, sourceWar,
                            declaredById, againstId, warHqId, inheritedFinish, billId, operationKey, cancellationToken),
                    token);
                var attrs = BuildInheritedAttributes(job, sourceWar, declaredById, againstId,
                    warHqId, inheritedFinish, result.BillId);
                CorporationNotificationAdapter.WarChangedBackground(
                    characterSessions, declaredById, againstId, WireWar(result.WarId, declaredById, againstId, attrs));
                return;
            }

            if (await store.AllianceAsync(declaredById, token) is not { Deleted: false })
                throw new CorporationError("INHERITED_WAR_OWNER_NOT_FOUND");
            var inherited = await store.CreateInheritedAllianceWarAsync(
                declaredById, againstId, warHqId, sourceWar.TimeDeclaredFiletime,
                sourceWar.TimeStartedFiletime, due, WarBillTypeId, CorporationStore.WarDeclarationFeeIsk,
                ConcordCorporationId, operationKey,
                (connection, transaction, billId, cancellationToken) =>
                    CreateInheritedRelationAsync(connection, transaction, job, sourceWar,
                        declaredById, againstId, warHqId, inheritedFinish, billId, operationKey, cancellationToken),
                token);
            var inheritedAttrs = BuildInheritedAttributes(job, sourceWar, declaredById, againstId,
                warHqId, inheritedFinish, inherited.BillId);
            CorporationNotificationAdapter.WarChangedBackground(
                characterSessions, declaredById, againstId, WireWar(inherited.WarId, declaredById, againstId, inheritedAttrs));
            return;
        }

        await using var connection = await source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        var existing = await relations.GetAsync("war", declaredById, againstId,
            connection, transaction, token, forUpdate: true);
        if (existing is not null)
        {
            var existingAttributes = Attributes(existing.Attrs<System.Text.Json.JsonElement>());
            if (Long(existingAttributes, "createdFromWarID") == sourceWar.WarId &&
                Long(existingAttributes, "inheritedFromAllianceID") == job.AllianceId)
            {
                await transaction.CommitAsync(token);
                return;
            }
            await transaction.CommitAsync(token);
            return;
        }
        var attributesWithoutBill = BuildInheritedAttributes(
            job, sourceWar, declaredById, againstId, warHqId, inheritedFinish, null);
        var untilMs = inheritedFinish is { } finish ? UnixMilliseconds(finish) : (long?)null;
        var change = await relations.SetAsync(connection, transaction, "war", declaredById, againstId,
            1.0, "alliance-inherited", attributesWithoutBill, untilMs, token);
        var relationId = change?.RelationId ??
            (await relations.GetAsync("war", declaredById, againstId, connection, transaction, token))?.Id ?? 0;
        await transaction.CommitAsync(token);
        if (relationId > 0)
            CorporationNotificationAdapter.WarChangedBackground(
                characterSessions, declaredById, againstId, WireWar(relationId, declaredById, againstId, attributesWithoutBill));
    }

    private async Task<long> CreateInheritedRelationAsync(
        Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction transaction,
        AllianceWarInheritanceDue job, AllianceWarSnapshot sourceWar, long declaredById,
        long againstId, long? warHqId, long? inheritedFinish, long billId, string operationKey,
        CancellationToken token)
    {
        var existing = await relations.GetAsync("war", declaredById, againstId,
            connection, transaction, token, forUpdate: true);
        if (existing is not null)
        {
            var existingAttributes = Attributes(existing.Attrs<System.Text.Json.JsonElement>());
            if (Long(existingAttributes, "createdFromWarID") == sourceWar.WarId &&
                Long(existingAttributes, "inheritedFromAllianceID") == job.AllianceId)
                return existing.Id;
            throw new CorporationError("INHERITED_WAR_ALREADY_EXISTS");
        }
        var attributes = BuildInheritedAttributes(job, sourceWar, declaredById, againstId,
            warHqId, inheritedFinish, billId);
        var untilMs = inheritedFinish is { } finish ? UnixMilliseconds(finish) : (long?)null;
        var change = await relations.SetAsync(connection, transaction, "war", declaredById, againstId,
            1.0, "alliance-inherited", attributes, untilMs, token);
        return change?.RelationId ??
            (await relations.GetAsync("war", declaredById, againstId, connection, transaction, token))?.Id ?? 0;
    }

    private async Task InheritAllyAsync(
        AllianceWarInheritanceDue job, AllianceWarSnapshot sourceWar, AllianceWarAlly allianceAlly,
        CancellationToken token)
    {
        await using var connection = await source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        var relation = await relations.GetAsync("war", sourceWar.SubjectId, sourceWar.ObjectId,
            connection, transaction, token, forUpdate: true);
        if (relation is null)
        {
            await transaction.CommitAsync(token);
            return;
        }
        var attrs = System.Text.Json.Nodes.JsonNode.Parse(relation.AttrsJson) as System.Text.Json.Nodes.JsonObject
            ?? new System.Text.Json.Nodes.JsonObject();
        var allies = attrs["allies"] as System.Text.Json.Nodes.JsonObject ?? new System.Text.Json.Nodes.JsonObject();
        var corporationKey = job.CorporationId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (allies[corporationKey] is not null) return;
        attrs["inheritedAllyAllianceID"] = job.AllianceId;
        attrs["inheritedAllyCorporationID"] = job.CorporationId;
        allies[corporationKey] = new System.Text.Json.Nodes.JsonObject
        {
            ["timeStarted"] = allianceAlly.TimeStartedFiletime.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["timeFinished"] = allianceAlly.TimeFinishedFiletime?.ToString(System.Globalization.CultureInfo.InvariantCulture)
        };
        attrs["allies"] = allies;
        await relations.SetAsync(connection, transaction, "war", relation.Subject, relation.Object,
            relation.Value, "alliance-ally-inherited", attrs, relation.UntilMs, token);
        await transaction.CommitAsync(token);
        var wire = WireWar(relation.Id, sourceWar.DeclaredById, sourceWar.AgainstId, attrs);
        CorporationNotificationAdapter.WarChangedBackground(
            characterSessions, sourceWar.DeclaredById, sourceWar.AgainstId, wire);
    }

    private async Task<AllianceWarSnapshot[]> ReadWarSnapshotsAsync(
        Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction transaction,
        long allianceId, long atMs, CancellationToken token)
    {
        var atFiletime = Filetime(atMs);
        var relationsForAlliance = (await relations.FromAsync("war", allianceId, connection, transaction, token))
            .Concat(await relations.ToAsync("war", allianceId, connection, transaction, token))
            .DistinctBy(war => war.Id)
            .ToArray();
        var result = new List<AllianceWarSnapshot>();
        foreach (var relation in relationsForAlliance)
        {
            var element = relation.Attrs<System.Text.Json.JsonElement>();
            if (element.ValueKind != System.Text.Json.JsonValueKind.Object) continue;
            var attrs = Attributes(element);
            var declaredBy = Long(attrs, "declaredByID", relation.Subject);
            var against = Long(attrs, "againstID", relation.Object);
            var principal = declaredBy == allianceId || against == allianceId;
            var allianceAlly = ReadAllianceAlly(element, allianceId);
            if (!principal && allianceAlly is null) continue;
            if (relation.UntilMs is { } until && until <= atMs) continue;

            var declaredAt = Long(attrs, "timeDeclared");
            var startedAt = Long(attrs, "timeStarted", declaredAt);
            var finishedAt = NullableLong(attrs, "timeFinished");
            if ((declaredAt > 0 && declaredAt > atFiletime) ||
                (finishedAt is { } finish && finish <= atFiletime))
                continue;

            var mutual = Bool(attrs, "mutual");
            var billId = NullableLong(attrs, "billID");
            var bill = billId is { } id
                ? await store.ReadBillByIdAsync(connection, transaction, id, token)
                : null;
            long? cycleEnd = null;
            var cycleInferred = false;
            if (!mutual)
            {
                if (bill is { DueFiletime: > 0 } && bill.DueFiletime >= atFiletime)
                    cycleEnd = bill.DueFiletime;
                else if (finishedAt is { } explicitFinish && explicitFinish > atFiletime)
                    cycleEnd = explicitFinish;
                else
                {
                    var start = declaredAt > 0 ? declaredAt : atFiletime;
                    var elapsed = Math.Max(0, atFiletime - start);
                    cycleEnd = checked(start + (elapsed / WeekFiletime + 1) * WeekFiletime);
                    cycleInferred = true;
                }
            }
            result.Add(new AllianceWarSnapshot(
                relation.Id, relation.Subject, relation.Object, declaredBy, against,
                Long(attrs, "declaredByCharacterID"), declaredAt, startedAt, finishedAt,
                billId, Long(attrs, "warHQID", Long(attrs, "warHQ")) is var hq && hq > 0 ? hq : null,
                attrs["retracted"]?.ToString(), NullableLong(attrs, "retractedBy"),
                mutual, Bool(attrs, "fightingLegalNotified"), Bool(attrs, "openForAllies"),
                (int)Long(attrs, "reasonEnded"), (int)Long(attrs, "reasonStarted"),
                Double(attrs, "reward"), cycleEnd, cycleInferred, allianceAlly, ReadWarAllies(element),
                relation.AttrsJson));
        }
        return result.ToArray();
    }

    private async Task<AllianceWarSnapshot[]> ReadWarSnapshotsAsync(
        long allianceId, long atMs, CancellationToken token)
    {
        await using var connection = await source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        var wars = await ReadWarSnapshotsAsync(connection, transaction, allianceId, atMs, token);
        await transaction.CommitAsync(token);
        return wars;
    }

    private async Task<AllianceWarSnapshot[]> ReadWarSnapshotsAsync(
        Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction transaction,
        long allianceId, long corporationId, long membershipStartedMs, long leftAtMs,
        CancellationToken token) =>
        await ReadWarSnapshotsAsync(connection, transaction, allianceId, leftAtMs, token);

    private static AllianceWarInheritanceDue SpecPayload(
        long allianceId, long corporationId, long membershipStartedMs, long leftAtMs,
        AllianceWarSnapshot[] wars) =>
        new(allianceId, corporationId, membershipStartedMs, leftAtMs, wars);

    private static Eve.Scheduler.JobSpec Spec(AllianceWarInheritanceDue payload) =>
        new(JobKind, payload.LeftAtMs)
        {
            Key = $"alliance-war-inheritance:{payload.AllianceId}:{payload.CorporationId}:{payload.MembershipStartedMs}",
            Payload = payload,
            OnDuplicate = Eve.Scheduler.OnDuplicate.Replace
        };

    private static System.Text.Json.Nodes.JsonObject BuildInheritedAttributes(
        AllianceWarInheritanceDue job, AllianceWarSnapshot sourceWar, long declaredById,
        long againstId, long? warHqId, long? finishedAt, long? billId)
    {
        var attrs = System.Text.Json.Nodes.JsonNode.Parse(sourceWar.AttrsJson) as System.Text.Json.Nodes.JsonObject
            ?? new System.Text.Json.Nodes.JsonObject();
        attrs["declaredByCharacterID"] = sourceWar.DeclaredByCharacterId > 0 ? sourceWar.DeclaredByCharacterId : null;
        attrs["timeDeclared"] = sourceWar.TimeDeclaredFiletime.ToString(System.Globalization.CultureInfo.InvariantCulture);
        attrs["timeStarted"] = sourceWar.TimeStartedFiletime.ToString(System.Globalization.CultureInfo.InvariantCulture);
        attrs["timeFinished"] = finishedAt?.ToString(System.Globalization.CultureInfo.InvariantCulture);
        attrs["retracted"] = sourceWar.Retracted;
        attrs["retractedBy"] = sourceWar.RetractedBy;
        attrs["billID"] = billId;
        attrs["mutual"] = sourceWar.Mutual ? 1 : 0;
        attrs["fightingLegalNotified"] = sourceWar.FightingLegalNotified ? 1 : 0;
        attrs["openForAllies"] = sourceWar.OpenForAllies ? 1 : 0;
        attrs["createdFromWarID"] = sourceWar.WarId;
        attrs["warHQID"] = warHqId;
        attrs["warHQ"] = warHqId;
        attrs["reasonEnded"] = sourceWar.ReasonEnded;
        attrs["reasonStarted"] = sourceWar.ReasonStarted;
        attrs["reward"] = sourceWar.Reward;
        attrs["inheritedFromAllianceID"] = job.AllianceId;
        attrs["inheritedFromCorporationID"] = job.CorporationId;
        attrs["inheritanceOperationID"] = $"alliance-war-inheritance:{job.AllianceId}:{job.CorporationId}:{job.MembershipStartedMs}:{sourceWar.WarId}";
        return attrs;
    }

    private static Eve.Marshal.PyValue WireWar(
        long warId, long declaredById, long againstId,
        System.Text.Json.Nodes.JsonObject attrs)
    {
        Eve.Marshal.PyValue Id(long? value) => value is { } id ? new Eve.Marshal.PyInt(id) : Eve.Marshal.PyNone.Instance;
        Eve.Marshal.PyValue Time(string key)
        {
            var value = NullableLong(attrs, key);
            return value is { } filetime ? new Eve.Marshal.PyLong(filetime) : Eve.Marshal.PyNone.Instance;
        }
        return Py.KeyVal(
            ("warID", new Eve.Marshal.PyInt(warId)),
            ("declaredByID", new Eve.Marshal.PyInt(declaredById)),
            ("againstID", new Eve.Marshal.PyInt(againstId)),
            ("warHQID", Id(NullableLong(attrs, "warHQID"))),
            ("warHQ", Id(NullableLong(attrs, "warHQID") ?? NullableLong(attrs, "warHQ"))),
            ("timeDeclared", new Eve.Marshal.PyLong(Long(attrs, "timeDeclared"))),
            ("timeStarted", new Eve.Marshal.PyLong(Long(attrs, "timeStarted"))),
            ("timeFinished", Time("timeFinished")),
            ("retracted", Time("retracted")),
            ("retractedBy", Id(NullableLong(attrs, "retractedBy"))),
            ("billID", Id(NullableLong(attrs, "billID"))),
            ("mutual", new Eve.Marshal.PyInt(Bool(attrs, "mutual") ? 1 : 0)),
            ("fightingLegalNotified", new Eve.Marshal.PyInt(Bool(attrs, "fightingLegalNotified") ? 1 : 0)),
            ("openForAllies", new Eve.Marshal.PyInt(Bool(attrs, "openForAllies") ? 1 : 0)),
            ("allies", new Eve.Marshal.PyDict([])),
            ("createdFromWarID", Id(NullableLong(attrs, "createdFromWarID"))),
            ("reward", Py.Number(Double(attrs, "reward"))));
    }

    private static AllianceWarAlly? ReadAllianceAlly(System.Text.Json.JsonElement attrs, long allianceId)
    {
        if (!attrs.TryGetProperty("allies", out var allies) ||
            allies.ValueKind != System.Text.Json.JsonValueKind.Object ||
            !allies.TryGetProperty(allianceId.ToString(System.Globalization.CultureInfo.InvariantCulture), out var ally) ||
            ally.ValueKind != System.Text.Json.JsonValueKind.Object)
            return null;
        return new AllianceWarAlly(allianceId, Long(ally, "timeStarted"),
            NullableLong(ally, "timeFinished"));
    }

    private static AllianceWarAlly[] ReadWarAllies(System.Text.Json.JsonElement attrs)
    {
        if (!attrs.TryGetProperty("allies", out var allies) ||
            allies.ValueKind != System.Text.Json.JsonValueKind.Object)
            return [];
        return allies.EnumerateObject()
            .Select(entry => new AllianceWarAlly(
                long.TryParse(entry.Name, System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out var id) ? id : 0,
                Long(entry.Value, "timeStarted"), NullableLong(entry.Value, "timeFinished")))
            .Where(ally => ally.AllianceId > 0)
            .ToArray();
    }

    private static System.Text.Json.Nodes.JsonObject Attributes(System.Text.Json.JsonElement element) =>
        System.Text.Json.Nodes.JsonNode.Parse(element.GetRawText()) as System.Text.Json.Nodes.JsonObject
        ?? new System.Text.Json.Nodes.JsonObject();

    private static long Long(System.Text.Json.JsonElement element, string name, long fallback = 0) =>
        element.ValueKind == System.Text.Json.JsonValueKind.Object &&
        element.TryGetProperty(name, out var value) ? Long(value, fallback) : fallback;

    private static long Long(System.Text.Json.Nodes.JsonObject attrs, string name, long fallback = 0) =>
        attrs[name] is { } value ? Long(value, fallback) : fallback;

    private static long Long(System.Text.Json.JsonElement value, long fallback = 0)
    {
        if (value.ValueKind == System.Text.Json.JsonValueKind.Number && value.TryGetInt64(out var number)) return number;
        return long.TryParse(value.ToString(), System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var parsed) ? parsed : fallback;
    }

    private static long Long(System.Text.Json.Nodes.JsonNode? value, long fallback = 0) =>
        value is not null && long.TryParse(value.ToString(), System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var parsed) ? parsed : fallback;

    private static long? NullableLong(System.Text.Json.JsonElement element, string name)
    {
        var value = Long(element, name);
        return value > 0 ? value : null;
    }

    private static long? NullableLong(System.Text.Json.Nodes.JsonObject attrs, string name)
    {
        var value = Long(attrs, name);
        return value > 0 ? value : null;
    }

    private static bool Bool(System.Text.Json.JsonElement attrs, string name) =>
        attrs.ValueKind == System.Text.Json.JsonValueKind.Object &&
        attrs.TryGetProperty(name, out var value) && Bool(value);

    private static bool Bool(System.Text.Json.Nodes.JsonObject attrs, string name) =>
        attrs[name] is { } value && Bool(value);

    private static bool Bool(System.Text.Json.JsonElement value) =>
        value.ValueKind == System.Text.Json.JsonValueKind.True ||
        value.ValueKind == System.Text.Json.JsonValueKind.Number && Long(value) != 0 ||
        string.Equals(value.ToString(), "true", StringComparison.OrdinalIgnoreCase) ||
        value.ToString() == "1";

    private static bool Bool(System.Text.Json.Nodes.JsonNode? value) =>
        value is not null && (bool.TryParse(value.ToString(), out var boolean) ? boolean : Long(value) != 0);

    private static double Double(System.Text.Json.Nodes.JsonObject attrs, string name) =>
        attrs[name] is { } value &&
        double.TryParse(value.ToString(), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var number) ? number : 0;

    private static long Filetime(long unixMs) => checked((unixMs + FiletimeEpochOffsetMs) * 10_000L);
    private static long UnixMilliseconds(long filetime) => Math.Max(0, filetime / 10_000L - FiletimeEpochOffsetMs);

    private sealed record WarBillDue(long BillId);

    private sealed record AllianceWarInheritanceDue(
        long AllianceId, long CorporationId, long MembershipStartedMs, long LeftAtMs,
        AllianceWarSnapshot[] Wars);
    private sealed record AllianceWarSnapshot(
    long WarId, long SubjectId, long ObjectId, long DeclaredById, long AgainstId,
    long DeclaredByCharacterId, long TimeDeclaredFiletime, long TimeStartedFiletime,
    long? TimeFinishedFiletime, long? BillId, long? WarHqId,
    string? Retracted, long? RetractedBy,
    bool Mutual, bool FightingLegalNotified, bool OpenForAllies, int ReasonEnded,
    int ReasonStarted, double Reward, long? CycleEndFiletime, bool CycleInferred,
    AllianceWarAlly? AllianceAlly, AllianceWarAlly[] Allies, string AttrsJson);
    private sealed record AllianceWarAlly(long AllianceId, long TimeStartedFiletime, long? TimeFinishedFiletime);
}

public sealed class AllianceSovereigntyTransferWorker(
    CorporationStore store,
    Eve.Scheduler.DurableScheduler scheduler,
    Func<long> now)
{
    private const string JobKind = "alliance-sovereignty-transfer";

    public Func<long, long, long, CancellationToken, Task<bool>>? TransferSovereigntyAsync { get; set; }

    public Task RegisterAsync()
    {
        scheduler.Register(JobKind, HandleAsync);
        store.AllianceSovereigntyTransferWriter = ScheduleAsync;
        return Task.CompletedTask;
    }

    public async Task ScheduleAsync(
        Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction transaction,
        long allianceId, long corporationId, long membershipStartedMs, long leftAtMs,
        CancellationToken token)
    {
        if (!ReferenceEquals(transaction.Connection, connection))
            throw new ArgumentException("alliance sovereignty transfer must share the departure transaction");
        if (allianceId <= 0 || corporationId <= 0 || membershipStartedMs <= 0 || leftAtMs <= 0)
            throw new ArgumentOutOfRangeException(nameof(allianceId));
        var payload = new AllianceSovereigntyTransferDue(
            allianceId, corporationId, membershipStartedMs, leftAtMs);
        await scheduler.ScheduleAsync(connection, transaction, Spec(payload), token);
    }

    private async Task HandleAsync(Eve.Scheduler.JobContext job, CancellationToken token)
    {
        var payload = job.Payload<AllianceSovereigntyTransferDue>()
            ?? throw new InvalidOperationException("alliance sovereignty transfer job has no payload");
        var nowMs = now();
        if (payload.LeftAtMs > nowMs)
        {
            job.RunAgainAt(payload.LeftAtMs, payload);
            return;
        }

        var alliance = await store.AllianceAsync(payload.AllianceId, token);
        if (alliance is not { Deleted: false })
            return;
        var members = await store.AllianceMembersAsync(payload.AllianceId, token);
        if (members.Count == 0 || members.Any(member => member.CorporationId == payload.CorporationId))
            return;
        var corporation = await store.GetAsync(payload.CorporationId, token);
        if (corporation?.AllianceId == payload.AllianceId)
        {
            job.RunAgainAt(checked(nowMs + 1000), payload);
            return;
        }

        if (alliance.ActiveExecutorId is not { } executorId ||
            !members.Any(member => member.CorporationId == executorId))
        {
            job.RunAgainAt(checked(nowMs + 60_000), payload);
            return;
        }
        if (executorId == payload.CorporationId)
            return;
        if (TransferSovereigntyAsync is not { } transfer)
            throw new InvalidOperationException("alliance sovereignty writer is not registered");
        if (!await transfer(payload.AllianceId, payload.CorporationId, executorId, token))
            throw new InvalidOperationException(
                $"could not transfer sovereignty for alliance {payload.AllianceId}");
    }

    private static Eve.Scheduler.JobSpec Spec(AllianceSovereigntyTransferDue payload) =>
        new(JobKind, payload.LeftAtMs)
        {
            Key = $"alliance-sov-transfer:{payload.AllianceId}:{payload.CorporationId}:{payload.MembershipStartedMs}",
            Payload = payload,
            OnDuplicate = Eve.Scheduler.OnDuplicate.Replace
        };

    private sealed record AllianceSovereigntyTransferDue(
        long AllianceId, long CorporationId, long MembershipStartedMs, long LeftAtMs);
}
