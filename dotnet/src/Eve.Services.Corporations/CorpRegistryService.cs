using Eve.Characters;
using Eve.Corporations;
using Eve.Macho;
using Eve.Marshal;

namespace Eve.Services.Corporations;

public sealed record CorpWarDeclarationRequest(long CorporationId,long DeclaredByCharacterId,long AgainstId,long? WarHQId,
    long TimeDeclaredFiletime,long TimeStartedFiletime,long DueFiletime,int BillTypeId,decimal BillAmount,long CreditorId,
    string OperationKey);
public sealed record CorpWarDeclarationResult(long WarId,long BillId,long DueFiletime = 0,bool Replayed = false);

[Service("corpRegistry")]
public sealed partial class CorpRegistryService(CorporationStore store,PgCharacterStore characters,Func<long> now,CharacterSessions? characterSessions = null,Eve.Inventory.PgItemStore? items = null,Func<long,bool,int,long?,CancellationToken,ValueTask<IReadOnlyList<PyValue>>>? readRecentCorporationKillmails = null,Func<long,CancellationToken,ValueTask<long>>? readCharacterAllyBaseCost = null,Func<CorpWarDeclarationRequest,CancellationToken,ValueTask<CorpWarDeclarationResult>>? declareWar = null,Func<ServiceCall,long,long,CancellationToken,ValueTask<bool>>? validateWarHQ = null,Func<long,CancellationToken,ValueTask<bool>>? readWarEligibility = null,Func<long,CancellationToken,ValueTask<long?>>? readWarFaction = null)
{
    private const int MaxBulkMemberIds = 500;
    private const int MaxBulkCorporationActions = 500;
    private const int MaxCorporationQueryCriteria = 100;
    private const int MaxCorporationQueryTextLength = 256;
    private const int MaxRecentCorporationKillmailPage = 25;

    public AllianceAffiliationMutationCallback? AllianceAffiliationWriter
    {
        get => store.AllianceAffiliationWriter;
        set => store.AllianceAffiliationWriter = value;
    }

    private async Task<Corporation?> Current(ServiceCall call) =>
        call.Session.CharacterId is { } id && await characters.GetAsync(id,call.Cancellation) is { } c
            ? await store.GetAsync(c.CorporationId,call.Cancellation) : null;
    [Method("GetCorporation")]
    public async ValueTask<PyValue> GetCorporation(ServiceCall call)
    {
        if (await Current(call) is not { } corp) return PyNone.Instance;
        var memberCount = await store.MemberCountAsync(corp.Id,call.Cancellation);
        return CorporationWire.Row(corp,memberCount,
            readWarEligibility is not null && await readWarEligibility(corp.Id,call.Cancellation),
            corp.IsNpc ? null : await store.IssuedSharesAsync(corp.Id,call.Cancellation));
    }

    private static long Number(PyValue value) => value switch
    {
        PyInt number => number.Value,
        PyLong number => number.Value,
        PyTuple { Items.Count: > 0 } tuple => Number(tuple.Items[0]),
        _ => 0
    };

    private static MachoWrappedException CorporationAccessDenied() =>
        MachoErrors.ThrowUserError("CrpAccessDenied",
            ("reason",Py.List(new PyInt(101),new PyStr("UI/Corporations/AccessRestrictions/InsufficientRoles"))));

    [Method("ApplyToJoinAlliance")]
    public async ValueTask<PyValue> ApplyToJoinAlliance(ServiceCall call)
    {
        var actor = call.Session.CharacterId ?? 0;
        if (actor <= 0 ||
            await characters.GetAsync(actor,call.Cancellation) is not { } character ||
            await store.GetAsync(character.CorporationId,call.Cancellation) is not { IsNpc:false } corporation ||
            corporation.CeoId != actor || corporation.CeoRolesSuspended)
            throw CorporationAccessDenied();

        var applicationText = JsSemantics.StringValue(call.Arg(1)) ?? "";
        if (applicationText.Length > 1000)
            throw new CorporationError("ALLIANCE_APPLICATION_TEXT_TOO_LONG");
        var alliance = Number(call.Arg(0));
        AllianceApplication application;
        try
        {
            application = await store.ApplyToAllianceRowAsync(actor,alliance,applicationText,true,true,call.Cancellation);
        }
        catch (CorporationError error) when (error.Code is "CORPORATION_ACCESS_DENIED" or "CHARACTER_NOT_FOUND" or "ALLIANCE_NOT_FOUND" or "CORPORATION_ALREADY_IN_ALLIANCE")
        {
            throw CorporationAccessDenied();
        }
        catch (CorporationError error) when (error.Code == "ALLIANCE_APPLICATION_ALREADY_EXISTS")
        {
            throw MachoErrors.ThrowUserError("CantApplyTwiceToAlliance");
        }
        var recipients = await CorporationNotificationAdapter.AllianceApplicationRecipientCharacterIdsAsync(
            store,alliance,application.CorporationId,call.Cancellation);
        CorporationNotificationAdapter.AllianceApplicationChanged(
            characterSessions,call,alliance,application.CorporationId,null,application,recipients);
        return PyNone.Instance;
    }

    [Method("DeleteAllianceApplication")]
    public async ValueTask<PyValue> DeleteAllianceApplication(ServiceCall call)
    {
        if (call.Session.CharacterId is not { } actor ||
            await characters.GetAsync(actor,call.Cancellation) is not { } character ||
            await store.GetAsync(character.CorporationId,call.Cancellation) is not { } corporation)
            throw CorporationAccessDenied();

        var alliance = Number(call.Arg(0));
        var before = (await store.AllianceApplicationsAsync(alliance,call.Cancellation))
            .LastOrDefault(application => application.CorporationId == corporation.Id);
        bool withdrawn;
        try
        {
            withdrawn = await store.WithdrawAllianceApplicationAsync(actor,alliance,call.Cancellation);
        }
        catch (CorporationError error) when (error.Code is "CORPORATION_ACCESS_DENIED" or "CORPORATION_NOT_FOUND" or "CHARACTER_NOT_FOUND" or "ALLIANCE_APPLICATION_INVALID_STATE")
        {
            throw CorporationAccessDenied();
        }
        if (withdrawn && before is not null)
        {
            var recipients = await CorporationNotificationAdapter.AllianceApplicationRecipientCharacterIdsAsync(
                store,alliance,corporation.Id,call.Cancellation);
            CorporationNotificationAdapter.AllianceApplicationChanged(
                characterSessions,call,alliance,corporation.Id,before,null,recipients);
        }
        return PyNone.Instance;
    }
    [Method("GetMember")]
    public async ValueTask<PyValue> GetMember(ServiceCall call) => PositiveId(call.Arg(0)) is { } id &&
        await Current(call) is { } c && await store.MemberAsync(id,call.Cancellation) is { } m && m.CorporationId == c.Id &&
        await characters.GetAsync(m.CharacterId,call.Cancellation) is { } member
            ? CorporationWire.Member(m,member.Name) : PyNone.Instance;

    [Method("MoveCompanyShares")]
    public ValueTask<PyValue> MoveCompanyShares(ServiceCall call) => MoveShareholding(call,true);

    [Method("MovePrivateShares")]
    public ValueTask<PyValue> MovePrivateShares(ServiceCall call) => MoveShareholding(call,false);

    private async ValueTask<PyValue> MoveShareholding(ServiceCall call,bool companyShares)
    {
        var corporationId = Number(call.Arg(0));
        var toShareholderId = Number(call.Arg(1));
        var numberOfShares = Number(call.Arg(2));
        var actorId = call.Session.CharacterId ?? 0;
        if (corporationId <= 0 || toShareholderId <= 0 || actorId <= 0)
            throw new CorporationError("CORPORATION_ACCESS_DENIED");
        if (numberOfShares <= 0)
            throw new CorporationError("CORPORATION_INVALID_SHARE_TRANSFER");

        var callId = Number(call.CallId);
        var operationKey = callId > 0
            ? $"corporation-share:{corporationId}:{actorId}:{call.Session.SessionId}:{callId}"
            : Guid.NewGuid().ToString("N");
        if (companyShares)
            await store.MoveCompanySharesAsync(corporationId,actorId,toShareholderId,numberOfShares,operationKey,call.Cancellation);
        else
            await store.MovePrivateSharesAsync(corporationId,actorId,toShareholderId,numberOfShares,operationKey,call.Cancellation);
        return PyNone.Instance;
    }

    [Method("GetShareholders")]
    public async ValueTask<PyValue> GetShareholders(ServiceCall call)
    {
        var corporationId = Number(call.Arg(0));
        if (corporationId <= 0 || call.Session.CharacterId is not { } actor ||
            await Current(call) is not { IsNpc:false,Deleted:false } corporation)
            throw new CorporationError("CORPORATION_ACCESS_DENIED");

        IReadOnlyList<CorporationShareholding> holdings;
        if (corporation.Id == corporationId)
        {
            if (!await CanReadShares(call)) throw new CorporationError("CORPORATION_ACCESS_DENIED");
            holdings = await store.ShareholdersAsync(corporationId,call.Cancellation);
        }
        else
            holdings = await store.ForeignShareholdersForCeoAsync(corporationId,actor,call.Cancellation);
        var shareholderCorporations = (await characters.GetManyAsync(
            holdings.Select(holding => holding.ShareholderId),call.Cancellation))
            .ToDictionary(character => character.Id,character => character.CorporationId);
        return CorporationWire.ShareholdersRowset(holdings.Select(holding =>
            (holding.ShareholderId,holding.CorporationId,
                shareholderCorporations.TryGetValue(holding.ShareholderId,out var affiliation) ? (long?)affiliation : null,
                holding.Shares)));
    }

    [Method("GetSharesByShareholder")]
    public async ValueTask<PyValue> GetSharesByShareholder(ServiceCall call)
    {
        if (call.Session.CharacterId is not { } actor ||
            await characters.GetAsync(actor,call.Cancellation) is null)
            throw new CorporationError("CORPORATION_ACCESS_DENIED");

        var ownerId = actor;
        long? corporationFilter = null;
        if (call.Arg(0) is PyBool { Value:true } || Number(call.Arg(0)) == 1)
        {
            if (await Current(call) is not { IsNpc:false,Deleted:false } corporation ||
                !await CanReadShares(call))
                throw new CorporationError("CORPORATION_ACCESS_DENIED");
            ownerId = corporation.Id;
            corporationFilter = null;
        }

        var holdings = await store.SharesByShareholderAsync(ownerId,corporationFilter,call.Cancellation);
        return CorporationWire.ShareholderCRowset(holdings.Select(holding =>
            (holding.ShareholderId,holding.CorporationId,holding.Shares)));
    }

    private static readonly Descriptor EveOwnerDescriptor = CorporationWire.DescriptorOf(
        ("ownerID",20),("ownerName",130),("typeID",3),("gender",3),("ownerNameID",3));

    [Method("GetEveOwners")]
    public async ValueTask<PyValue> GetEveOwners(ServiceCall call)
    {
        var corporation = await Current(call);
        if (corporation is null)
            return Py.List([]);

        var rows = new List<PyValue>();
        foreach (var owner in await store.MemberOwnersAsync(corporation,call.Cancellation))
        {
            var ownerName = string.IsNullOrEmpty(owner.Name) ? $"Character {owner.Id}" : owner.Name;
            // The client reads both owner.ownerID and the five values in column order.
            rows.Add(new PyPackedRow(EveOwnerDescriptor,
            [
                new PyInt(owner.Id),new PyWString(ownerName),
                new PyInt(owner.TypeId > 0 ? owner.TypeId : 1373),new PyInt(owner.Gender),PyNone.Instance
            ]));
        }
        return Py.List([.. rows]);
    }

    [Method("ExecuteActions")]
    public async ValueTask<PyValue> ExecuteActions(ServiceCall call)
    {
        const long ctvAdd = 1;
        const long ctvRemove = 2;
        const long ctvSet = 3;
        const long ctvGive = 4;

        if (call.Session.CharacterId is not { } actor || await Current(call) is not { } corp)
            throw new CorporationError("CORPORATION_ACCESS_DENIED");

        var targetValues = RequiredBatchItems(call.Arg(0));
        if (targetValues.Count > MaxBulkMemberIds)
            throw new CorporationError("CORPORATION_BULK_LIMIT_EXCEEDED");
        var targetIDs = new long[targetValues.Count];
        var distinctTargets = new HashSet<long>();
        for (var index = 0; index < targetValues.Count; index++)
        {
            var target = Number(targetValues[index]);
            if (target <= 0 || !distinctTargets.Add(target))
                throw new CorporationError("CORPORATION_ACCESS_DENIED");
            targetIDs[index] = target;
        }

        var actionValues = RequiredBatchItems(call.Arg(1));
        if (actionValues.Count > MaxBulkCorporationActions)
            throw new CorporationError("CORPORATION_BULK_LIMIT_EXCEEDED");
        var actions = new List<(long Verb,PyValue Property,PyValue Value)>();
        foreach (var rawAction in actionValues)
        {
            var values = Items(rawAction);
            if (values.Count < 3)
                throw new CorporationError("CORPORATION_ACCESS_DENIED");
            actions.Add((Number(values[0]),values[1],values[2]));
        }

        var members = await store.MembersByIdsAsync(corp.Id,targetIDs,call.Cancellation);
        if (members.Count != targetIDs.Length)
            throw new CorporationError("CORPORATION_ACCESS_DENIED");
        if (actions.Count == 0)
            return PyNone.Instance;

        var memberActions = actions.Where(action => action.Verb != ctvGive).ToArray();
        var grants = new List<CorporationMemberGrant>();
        foreach (var action in actions.Where(action => action.Verb == ctvGive))
        {
            var property = Number(action.Property);
            if (property is not (6 or 7) || action.Value is not PyInt and not PyLong and not PyReal ||
                action.Value is PyReal real && !double.IsFinite(real.Value))
                throw new CorporationError("CORPORATION_ACCESS_DENIED");

            decimal amount;
            try { amount = DecimalValue(action.Value); }
            catch (OverflowException) { throw new CorporationError("CORPORATION_ACCESS_DENIED"); }
            if (amount <= 0m)
                throw new CorporationError("CORPORATION_INVALID_MEMBER_GRANT");
            grants.Add(new CorporationMemberGrant((int)property,amount));
        }

        IReadOnlyList<(Member Before,Member After)> changed;
        if (grants.Count > 0)
        {
            var walletAccountKey = CorporationWalletKey(new PyInt(
                call.Session.GetInt("corpAccountKey") ?? call.Session.GetInt("corpaccountkey") ?? 1000));
            var callId = Number(call.CallId);
            var operationKey = callId > 0
                ? $"corporation-share:{corp.Id}:{actor}:{call.Session.SessionId}:{callId}"
                : Guid.NewGuid().ToString("N");
            // Fingerprint the requested actions so a retry has the same identity after the masks have changed.
            var fingerprint = memberActions.Length == 0 ? null : Convert.ToBase64String(MarshalCodec.Encode(
                new PyList([.. memberActions.Select(action => Py.Tuple(new PyInt(action.Verb),action.Property,action.Value))])));
            changed = await store.ExecuteMemberGrantsAsync(corp.Id,actor,targetIDs,grants,walletAccountKey,operationKey,
                memberActions.Length == 0 ? null : ApplyActions,fingerprint,call.Cancellation);
        }
        else if (targetIDs.Length > 0)
            changed = await store.UpdateMemberActionsAsync(actor,targetIDs,ApplyActions,call.Cancellation);
        else
            changed = [];

        foreach (var (before,after) in changed)
            CorporationNotificationAdapter.MemberChanged(characterSessions,call,corp.Id,after.CharacterId,before,after);
        await RefreshRoleSessionsAsync(changed.Select(change => change.After.CharacterId),call);
        return PyNone.Instance;

        Member ApplyActions(Member member)
        {
            var row = new List<PyValue>
            {
                new PyInt(member.CharacterId),PyNone.Instance,PyNone.Instance,PyNone.Instance,
                new PyLong(member.Masks.Roles),new PyLong(member.Masks.GrantableRoles),
                new PyLong(member.Masks.AtHq),new PyLong(member.Masks.GrantableHq),
                new PyLong(member.Masks.AtBase),new PyLong(member.Masks.GrantableBase),
                new PyLong(member.Masks.AtOther),new PyLong(member.Masks.GrantableOther),
                CorporationWire.Id(member.BaseId),new PyInt(member.TitleMask),PyNone.Instance
            };

            foreach (var action in memberActions)
            {
                var (index,allowed) = Text(action.Property) switch
                {
                    "roles" => (4,CorporationRoles.Administrative),
                    "grantableRoles" => (5,CorporationRoles.Grantable),
                    "rolesAtHQ" => (6,CorporationRoles.Locational),
                    "grantableRolesAtHQ" => (7,CorporationRoles.Locational),
                    "rolesAtBase" => (8,CorporationRoles.Locational),
                    "grantableRolesAtBase" => (9,CorporationRoles.Locational),
                    "rolesAtOther" => (10,CorporationRoles.Locational),
                    "grantableRolesAtOther" => (11,CorporationRoles.Locational),
                    _ => (-1,0L)
                };
                if (index >= 0)
                {
                    var current = RoleMask(row[index],allowed);
                    var value = action.Value is PyNone ? 0 : RoleMask(action.Value,allowed);
                    row[index] = new PyLong(action.Verb switch
                    {
                        ctvAdd => current | value,
                        ctvRemove => current & ~value,
                        ctvSet => value,
                        _ => throw new CorporationError("CORPORATION_ACCESS_DENIED")
                    });
                }
                else if (Text(action.Property) == "titleMask")
                {
                    var current = RoleMask(row[13],65535);
                    var value = action.Value is PyNone ? 0 : RoleMask(action.Value,65535);
                    row[13] = new PyInt((int)(action.Verb switch
                    {
                        ctvAdd => current | value,
                        ctvRemove => current & ~value,
                        ctvSet => value,
                        _ => throw new CorporationError("CORPORATION_ACCESS_DENIED")
                    }));
                }
                else if (Text(action.Property) == "baseID" && action.Verb == ctvSet)
                    row[12] = new PyInt(PositiveId(action.Value) ?? 0);
                else
                    throw new CorporationError("CORPORATION_ACCESS_DENIED");
            }

            return ApplyMemberUpdate(member,row,true);
        }
    }

    [Method("GetNumberOfPotentialCEOs")]
    public async ValueTask<PyValue> GetNumberOfPotentialCEOs(ServiceCall call)
    {
        var corporation = await Current(call);
        return corporation is { IsNpc: false, Deleted: false }
            ? await CeoCandidatesAsync(corporation, call.Cancellation)
            : new PyList([]);
    }

    private async Task<PyList> CeoCandidatesAsync(Corporation corporation, CancellationToken cancellationToken)
    {
        var members = await store.MembersAsync(corporation.Id, cancellationToken);
        var memberIds = members.Select(member => member.CharacterId).Where(id => id != corporation.CeoId).ToArray();
        var candidates = await characters.ForCorporationByIdsAsync(corporation.Id, memberIds, cancellationToken);
        return new PyList([.. candidates.OrderBy(character => character.Id)
            .Select(character => CorporationWire.Id(character.Id))]);
    }
    [Method("GetMembersByIds")]
    public async ValueTask<PyValue> GetMembersByIds(ServiceCall call)
    {
        var memberIds = RequiredBatchItems(call.Arg(0));
        if (await Current(call) is not { } corporation)
            return new PyList([]);
        var requestedIds = memberIds.Select(Number).Where(id => id > 0).ToArray();
        var members = (await store.MembersByIdsAsync(corporation.Id, requestedIds, call.Cancellation))
            .ToDictionary(member => member.CharacterId);
        var charactersById = (await characters.ForCorporationByIdsAsync(corporation.Id, requestedIds, call.Cancellation))
            .ToDictionary(character => character.Id);
        var rows = new List<PyValue>();
        foreach (var id in requestedIds.Distinct())
        {
            if (members.TryGetValue(id, out var member) && charactersById.TryGetValue(id, out var character))
                rows.Add(CorporationWire.Member(member, character.Name));
        }
        return new PyList(rows);
    }

    [Method("GetMembersPaged")]
    public async ValueTask<PyValue> GetMembersPaged(ServiceCall call)
    {
        var page = call.Arg(0) switch
        {
            PyInt number => Math.Max(1, number.Value),
            PyLong number => Math.Max(1, number.Value),
            _ => 1,
        };
        const int perPage = 50;
        var pageOffset = page - 1;
        var skip = pageOffset > long.MaxValue / perPage ? long.MaxValue : pageOffset * perPage;
        var (members,total) = await Current(call) is { } c
            ? await store.MemberPageAsync(c,skip,perPage,call.Cancellation)
            : (Array.Empty<(Member Member,string Name)>(),0L);
        var rows = members.Select(m => CorporationWire.Member(m.Member,m.Name)).ToArray();
        return new PyObjectEx(ObjectExKind.Ex1,Py.Tuple(new PyToken("eve.common.script.util.pagedCollection.PagedResultSet"),
            Py.Tuple(new PyList(rows),new PyInt(total),new PyInt(page-1),new PyInt(perPage))),[],[]);
    }

    [Method("GetMemberIDsByQuery")]
    public async ValueTask<PyValue> GetMemberIDsByQuery(ServiceCall call)
    {
        if (await Current(call) is not { } corporation)
            return new PyList([]);

        var rawCriteria = RequiredBatchItems(call.Arg(0));
        if (rawCriteria.Count > MaxCorporationQueryCriteria)
            throw new CorporationError("CORPORATION_QUERY_LIMIT_EXCEEDED");
        var criteria = new List<(long? Join,string Property,long Operator,PyValue Value)>();
        foreach (var raw in rawCriteria)
        {
            var values = raw is PyPackedRow row ? row.Values : Items(raw);
            if (values.Count < 3)
                continue;
            var offset = values.Count >= 4 ? 1 : 0;
            var operation = Number(values[offset+1]);
            var value = values[offset+2];
            if (operation is >= 9 and <= 13 && Text(value).Length > MaxCorporationQueryTextLength)
                throw new CorporationError("CORPORATION_QUERY_LIMIT_EXCEEDED");
            criteria.Add((offset == 0 || values[0] is PyNone ? null : Number(values[0]),
                Text(values[offset]),operation,value));
        }
        if (criteria.Count == 0)
            return new PyList([]);

        var members = await store.MembersAsync(corporation.Id,call.Cancellation);
        var includeImplied = Truth(call.Arg(1));
        var searchTitles = Truth(call.Arg(2));
        var titles = includeImplied || searchTitles
            ? await store.TitlesAsync(corporation.Id,call.Cancellation)
            : [];
        var charactersById = (await characters.GetManyAsync(
            members.Select(member => member.CharacterId),call.Cancellation)).ToDictionary(character => character.Id);
        var results = new List<PyValue>();

        foreach (var member in members)
        {
            if (!charactersById.TryGetValue(member.CharacterId,out var character))
                continue;

            var masks = includeImplied ? EffectiveMemberMasks(corporation,member,titles) : member.Masks;
            bool? matched = null;
            foreach (var criterion in criteria)
            {
                var next = Matches(member,character,titles,masks,criterion.Property,criterion.Operator,criterion.Value,
                    searchTitles);
                if (matched is null || criterion.Join is null)
                    matched = next;
                else if (criterion.Join == 2)
                    matched = matched.GetValueOrDefault() && next;
                else
                    matched = matched.GetValueOrDefault() || next;
            }

            if (matched ?? true)
                results.Add(CorporationWire.Id(member.CharacterId));
        }

        return new PyList(results);

        static bool Matches(Member member,Character character,IReadOnlyList<CorporationTitle> titles,RoleMasks masks,
            string property,long op,PyValue rawValue,bool searchTitles)
        {
            if (op is >= 9 and <= 13)
            {
                var expected = Text(rawValue).ToLowerInvariant();
                if (expected.Length == 0)
                    return true;
                return StringCandidates(member,character,titles,masks,property,searchTitles)
                    .Any(candidate => StringMatch(candidate,expected,op));
            }

            var left = NumericValue(member,character,masks,property);
            var right = Number(rawValue);
            return op switch
            {
                1 => left == right,
                2 => left > right,
                3 => left >= right,
                4 => left < right,
                5 => left <= right,
                6 => left != right,
                7 => right == 0 || (left & right) == right,
                8 => right != 0 && (left & right) == 0,
                _ => false
            };
        }

        static IEnumerable<string> StringCandidates(Member member,Character character,IReadOnlyList<CorporationTitle> titles,
            RoleMasks masks,string property,bool searchTitles)
        {
            if (property == "characterID")
            {
                yield return character.Name;
                if (searchTitles)
                {
                    yield return member.Title;
                    foreach (var title in AssignedTitles(member,titles))
                        yield return title.Name;
                }
                yield break;
            }
            if (property == "title")
            {
                yield return member.Title;
                yield break;
            }

            if (property is "corporationID" or "baseID" or "divisionID" or "squadronID" or "titleMask" or
                "startDateTime" or "locationID" or "factionID" or "roles" or "grantableRoles" or
                "rolesAtHQ" or "grantableRolesAtHQ" or "rolesAtBase" or "grantableRolesAtBase" or
                "rolesAtOther" or "grantableRolesAtOther" or "accountKey" or "blockRoles")
                yield return NumericValue(member,character,masks,property)
                    .ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        static long NumericValue(Member member,Character character,RoleMasks masks,string property) =>
            property switch
            {
                "characterID" => member.CharacterId,
                "corporationID" => member.CorporationId,
                "baseID" => member.BaseId ?? 0,
                "divisionID" => member.DivisionId,
                "squadronID" => member.SquadronId,
                "titleMask" => member.TitleMask,
                "startDateTime" => Number(CorporationWire.Time(member.StartedMs)),
                "locationID" => (long)character.SolarSystemId,
                "factionID" => character.FactionId ?? 0,
                "accountKey" => member.AccountKey,
                "blockRoles" => member.BlockRoles ? 1 : 0,
                "roles" => masks.Roles,
                "grantableRoles" => masks.GrantableRoles,
                "rolesAtHQ" => masks.AtHq,
                "grantableRolesAtHQ" => masks.GrantableHq,
                "rolesAtBase" => masks.AtBase,
                "grantableRolesAtBase" => masks.GrantableBase,
                "rolesAtOther" => masks.AtOther,
                "grantableRolesAtOther" => masks.GrantableOther,
                _ => 0
            };

        static IEnumerable<CorporationTitle> AssignedTitles(Member member,IReadOnlyList<CorporationTitle> titles) =>
            titles.Where(title => title.Id > 0 && (title.Id & (title.Id-1)) == 0 &&
                (member.TitleMask & title.Id) == title.Id);

        static bool StringMatch(string candidate,string expected,long op)
        {
            var left = candidate.ToLowerInvariant();
            return op switch
            {
                9 => left.Contains(expected,StringComparison.Ordinal),
                10 => WildcardMatch(left,expected),
                11 => left.StartsWith(expected,StringComparison.Ordinal),
                12 => left.EndsWith(expected,StringComparison.Ordinal),
                13 => left == expected,
                _ => false
            };
        }

        static bool WildcardMatch(string value,string pattern)
        {
            var valueIndex = 0;
            var patternIndex = 0;
            var starIndex = -1;
            var retryIndex = 0;
            while (valueIndex < value.Length)
            {
                if (patternIndex < pattern.Length &&
                    (pattern[patternIndex] == '?' || pattern[patternIndex] == value[valueIndex]))
                {
                    valueIndex++;
                    patternIndex++;
                }
                else if (patternIndex < pattern.Length && pattern[patternIndex] is '*' or '%')
                {
                    starIndex = patternIndex++;
                    retryIndex = valueIndex;
                }
                else if (starIndex >= 0)
                {
                    patternIndex = starIndex + 1;
                    valueIndex = ++retryIndex;
                }
                else
                    return false;
            }

            while (patternIndex < pattern.Length && pattern[patternIndex] is '*' or '%')
                patternIndex++;
            return patternIndex == pattern.Length;
        }
    }

    [Method("GetMemberIDsWithMoreThanAvgShares")]
    public async ValueTask<PyValue> GetMemberIDsWithMoreThanAvgShares(ServiceCall call)
    {
        if (await Current(call) is not { } corporation)
            return new PyList([]);
        var candidates = await store.ExpulsionCandidatesAsync(corporation.Id,call.Cancellation);
        return new PyList(candidates.Select(id => CorporationWire.Id(id)).ToArray());
    }

    [Method("GetInfoWindowDataForChar")]
    public async ValueTask<PyValue> GetInfoWindowDataForChar(ServiceCall call)
    {
        var characterId = Number(call.Arg(0));
        if (characterId <= 0)
            characterId = call.Session.CharacterId ?? 0;
        if (characterId <= 0 || await characters.GetAsync(characterId,call.Cancellation) is not { } character)
            return PyNone.Instance;

        var member = await store.MemberAsync(characterId,call.Cancellation);
        var corporation = await store.GetAsync(character.CorporationId,call.Cancellation);
        var titles = corporation is null
            ? []
            : await store.TitlesAsync(corporation.Id,call.Cancellation);
        var fields = new List<(string Name,PyValue Value)>
        {
            ("corpID",CorporationWire.Id(character.CorporationId)),
            ("allianceID",CorporationWire.Id(character.AllianceId)),
            ("factionID",CorporationWire.Id(character.FactionId)),
            ("title",new PyWString(member?.Title ?? ""))
        };
        for (var index = 0; index < 16; index++)
        {
            var titleId = 1 << index;
            var titleName = (member?.TitleMask & titleId) != 0
                ? titles.FirstOrDefault(title => title.Id == titleId)?.Name
                : null;
            fields.Add(($"title{index+1}",titleName is null ? PyValue.None : new PyWString(titleName)));
        }
        return Py.KeyVal(fields.ToArray());
    }

    [Method("GetSuggestedTickerNames")]
    public async ValueTask<PyValue> GetSuggestedTickerNames(ServiceCall call)
    {
        var ticker = await store.SuggestTickerAsync(Text(call.Arg(0)), call.Cancellation);
        return ticker is null ? new PyList([]) : new PyList([Py.KeyVal([("tickerName",new PyStr(ticker))])]);
    }

    [Method("DoesMyCorpAcceptStructures")]
    public async ValueTask<PyValue> DoesMyCorpAcceptStructures(ServiceCall call) =>
        await Current(call) is { } corporation && SettingBoolean(corporation,"acceptStructures")
            ? new PyInt(1) : new PyInt(0);

    [Method("RegisterNewAcceptStructureSettings")]
    public async ValueTask<PyValue> RegisterNewAcceptStructureSettings(ServiceCall call)
    {
        if (call.Session.CharacterId is not { } actor || await Current(call) is not { } corporation ||
            !await CanAdminister(call))
            throw CorporationAccessDenied();
        var before = SettingBoolean(corporation,"acceptStructures");
        var after = Truth(call.Arg(0));
        await store.UpdateSettingsAsync(actor,corporation.Id,
            System.Text.Json.JsonSerializer.Serialize(new { acceptStructures = after }),call.Cancellation);
        CorporationNotificationAdapter.CorporationChanged(characterSessions,call,corporation.Id,
            "acceptStructures",new PyInt(before ? 1 : 0),new PyInt(after ? 1 : 0));
        return PyNone.Instance;
    }

    [Method("DoesCorpRestrictCorpMails")]
    public async ValueTask<PyValue> DoesCorpRestrictCorpMails(ServiceCall call) =>
        await Current(call) is { } corporation && SettingBoolean(corporation,"restrictCorpMails")
            ? new PyInt(1) : new PyInt(0);

    [Method("RegisterNewCorpMailRestrictionSettings")]
    public async ValueTask<PyValue> RegisterNewCorpMailRestrictionSettings(ServiceCall call)
    {
        if (call.Session.CharacterId is not { } actor || await Current(call) is not { } corporation ||
            !await CanAdminister(call))
            throw CorporationAccessDenied();
        var before = SettingBoolean(corporation,"restrictCorpMails");
        var after = Truth(call.Arg(0));
        await store.UpdateSettingsAsync(actor,corporation.Id,
            System.Text.Json.JsonSerializer.Serialize(new { restrictCorpMails = after }),call.Cancellation);
        CorporationNotificationAdapter.CorporationChanged(characterSessions,call,corporation.Id,
            "restrictCorpMails",new PyInt(before ? 1 : 0),new PyInt(after ? 1 : 0));
        return PyNone.Instance;
    }

    [Method("GetStructureReinforceDefault")]
    public async ValueTask<PyValue> GetStructureReinforceDefault(ServiceCall call)
    {
        var hour = await Current(call) is { } corporation
            ? SettingInteger(corporation,"structureReinforceDefault",20) : 20;
        return Py.Tuple(new PyInt(255),new PyInt(hour));
    }

    [Method("SetStructureReinforceDefault")]
    public async ValueTask<PyValue> SetStructureReinforceDefault(ServiceCall call)
    {
        if (call.Session.CharacterId is not { } actor || await Current(call) is not { } corporation ||
            !await CanAdminister(call))
            throw CorporationAccessDenied();
        var hour = call.Arg(0) switch
        {
            PyInt value => value.Value,
            PyLong value => value.Value,
            _ => throw new CorporationError("CORPORATION_INVALID_REINFORCE_HOUR"),
        };
        if (hour is < 0 or > 23)
            throw new CorporationError("CORPORATION_INVALID_REINFORCE_HOUR");
        var before = SettingInteger(corporation,"structureReinforceDefault",20);
        await store.UpdateSettingsAsync(actor,corporation.Id,
            System.Text.Json.JsonSerializer.Serialize(new { structureReinforceDefault = hour }),call.Cancellation);
        CorporationNotificationAdapter.CorporationChanged(characterSessions,call,corporation.Id,
            "structureReinforceDefault",new PyInt(before),new PyInt(hour));
        return PyNone.Instance;
    }

    private static bool SettingBoolean(Corporation corporation,string name) =>
        corporation.Settings.ValueKind == System.Text.Json.JsonValueKind.Object &&
        corporation.Settings.TryGetProperty(name,out var value) &&
        (value.ValueKind == System.Text.Json.JsonValueKind.True ||
            value.ValueKind == System.Text.Json.JsonValueKind.Number && value.TryGetInt32(out var number) && number != 0);

    private static int SettingInteger(Corporation corporation,string name,int fallback) =>
        corporation.Settings.ValueKind == System.Text.Json.JsonValueKind.Object &&
        corporation.Settings.TryGetProperty(name,out var value) && value.TryGetInt32(out var result)
            ? result : fallback;

    [Method("GetMemberTrackingInfoSimple")]
    public async ValueTask<PyValue> GetMemberTrackingInfoSimple(ServiceCall call)
    {
        return CorporationWire.MemberTrackingCRowset(await Current(call) is { } corporation
            ? await MemberTrackingRows(call,corporation,await store.TitlesAsync(corporation.Id,call.Cancellation),includePrivateDetails:false)
            : []);
    }

    [Method("GetMemberTrackingInfo")]
    public async ValueTask<PyValue> GetMemberTrackingInfo(ServiceCall call)
    {
        if (await Current(call) is not { } corporation ||
            call.Session.CharacterId is not { } actor ||
            await characters.GetAsync(actor,call.Cancellation) is not { } character ||
            await store.MemberAsync(actor,call.Cancellation) is not { } member)
            throw CorporationAccessDenied();

        var titles = await store.TitlesAsync(corporation.Id,call.Cancellation);
        var roles = CorporationRoles.Session(corporation,member,character.StationId,titles).CorpRole;
        if ((roles & CorporationRoles.Director) == 0)
            throw CorporationAccessDenied();
        return CorporationWire.MemberTrackingCRowset(await MemberTrackingRows(call,corporation,titles,includePrivateDetails:true));
    }

    private static RoleMasks EffectiveMemberMasks(Corporation corporation,Member member,IReadOnlyList<CorporationTitle> titles)
    {
        if (member.TitleMask == 0 && member.CharacterId != corporation.CeoId &&
            (member.Masks.Roles & CorporationRoles.Director) == 0)
            return member.Masks;
        var roles = CorporationRoles.Session(corporation,member,null,titles);
        return CorporationRoles.GrantableFor(corporation,member,member.CorporationId,titles) with
        {
            Roles = roles.AtAll, AtHq = roles.AtHq, AtBase = roles.AtBase, AtOther = roles.AtOther
        };
    }

    private async Task<IReadOnlyList<PyValue[]>> MemberTrackingRows(ServiceCall call,Corporation corporation,
        IReadOnlyList<CorporationTitle> titles,bool includePrivateDetails)
    {
        var members = await store.MembersAsync(corporation.Id,call.Cancellation);
        var charactersById = (await characters.GetManyAsync(
            members.Select(member => member.CharacterId),call.Cancellation)).ToDictionary(character => character.Id);
        var shipsById = includePrivateDetails && items is not null
            ? (await items.GetManyAsync(charactersById.Values.Where(character => character.ShipId.HasValue)
                .Select(character => character.ShipId!.Value),call.Cancellation)).ToDictionary(ship => ship.Id)
            : null;
        var nowFileTime = Number(CorporationWire.Time(now()));
        const long fileTimeTicksPerHour = 36_000_000_000;
        var rows = new List<PyValue[]>(members.Count);
        foreach (var member in members)
        {
            if (!charactersById.TryGetValue(member.CharacterId,out var character))
                continue;
            var session = characterSessions?.Of(member.CharacterId);
            var lastOnline = PyValue.None;
            if (session is not null)
                lastOnline = new PyInt(-1);
            else if (character.LastLogoffAt is { } lastLogoff)
                lastOnline = new PyInt(Math.Max(0,(nowFileTime-lastLogoff.ToFileTime())/fileTimeTicksPerHour));
            var ship = character.ShipId is { } shipId ? shipsById?.GetValueOrDefault(shipId) : null;
            var shipTypeId = ship is null ? PyValue.None : new PyInt(ship.TypeId);
            var dockedLocation = session?.DockedLocationId;
            if (includePrivateDetails && session is null)
            {
                dockedLocation = character.StructureId;
                if (dockedLocation is null && ship?.LocationId == character.StationId)
                    dockedLocation = character.StationId;
            }
            var locationId = dockedLocation is > 0 ? dockedLocation.Value : character.SolarSystemId;
            var masks = EffectiveMemberMasks(corporation,member,titles);

            rows.Add([
                CorporationWire.Id(member.CharacterId),CorporationWire.Id(member.CorporationId),
                new PyWString(member.Title),new PyLong(masks.Roles),new PyLong(masks.GrantableRoles),
                CorporationWire.Id(member.BaseId),CorporationWire.Time(member.StartedMs),
                includePrivateDetails && session?.CharacterEnteredFiletime is { } entered ? new PyLong(entered) : PyValue.None,
                includePrivateDetails && character.LastLogoffAt is { } ended ? new PyLong(ended.ToFileTime()) : PyValue.None,lastOnline,
                includePrivateDetails && locationId > 0 ? new PyLong(locationId) : PyValue.None,shipTypeId,
                VisibleRole(masks.AtHq),VisibleRole(masks.GrantableHq),
                VisibleRole(masks.AtBase),VisibleRole(masks.GrantableBase),
                VisibleRole(masks.AtOther),VisibleRole(masks.GrantableOther),
                includePrivateDetails ? CorporationWire.Id(character.DirectFactionId ?? character.FactionId) : PyValue.None
            ]);
        }
        return rows;

        PyValue VisibleRole(long mask) => includePrivateDetails ? new PyLong(mask) : PyValue.None;
    }
    [Method("GetTitles")]
    public async ValueTask<PyValue> GetTitles(ServiceCall call) =>
        CorporationWire.Titles(await Current(call) is { } c ? await store.TitlesAsync(c.Id,call.Cancellation) : []);
    [Method("GetLocationalRoles")]
    public PyValue GetLocationalRoles(ServiceCall call) => new PyList([.. Enumerable.Range(0,63)
        .Select(bit => 1L << bit).Where(role => (CorporationRoles.Locational & role) != 0).Select(role => (PyValue)new PyLong(role))]);
    [Method("GetMyGrantableRoles")]
    public async ValueTask<PyValue> GetMyGrantableRoles(ServiceCall call)
    {
        var masks = await Current(call) is { } c && call.Session.CharacterId is { } id && await store.MemberAsync(id,call.Cancellation) is { } m
            ? CorporationRoles.GrantableFor(c,m,c.Id,await store.TitlesAsync(c.Id,call.Cancellation)) : new RoleMasks();
        return Py.Tuple(new PyLong(masks.GrantableRoles),new PyLong(masks.GrantableHq),new PyLong(masks.GrantableBase),new PyLong(masks.GrantableOther));
    }

    private static readonly Descriptor ApplicationDescriptor = CorporationWire.DescriptorOf(
        ("applicationID",3),("corporationID",3),("characterID",3),("applicationText",130),
        ("status",3),("applicationDateTime",64),("deleted",11),("responseText",130));
    private static PyValue ApplicationRow(Application application) => new PyPackedRow(ApplicationDescriptor,
    [
        new PyInt(application.Id),new PyInt(application.CorporationId),new PyInt(application.CharacterId),
        new PyWString(application.Text),new PyInt(application.Status),CorporationWire.Time(application.CreatedMs),
        PyBool.False,application.Status == 0 ? PyNone.Instance : new PyWString(application.Response),
    ]);
    private static PyValue GroupApplications(IReadOnlyList<Application> applications,Func<Application,long> key) =>
        new PyDict([.. applications.GroupBy(key).Select(group => new KeyValuePair<PyValue,PyValue>(
            new PyInt(group.Key),new PyList([.. group.Select(ApplicationRow)])))]);
    private static long? PositiveId(PyValue value) => value switch
    {
        PyInt id when id.Value > 0 => id.Value,
        PyLong id when id.Value > 0 => id.Value,
        _ => null,
    };
    private static string Text(PyValue value) => JsSemantics.StringValue(value) ?? "";
    private static int Status(PyValue value) => value switch
    {
        PyInt n when n.Value is >= int.MinValue and <= int.MaxValue => (int)n.Value,
        PyLong n when n.Value is >= int.MinValue and <= int.MaxValue => (int)n.Value,
        _ => 0,
    };
    private async Task<Corporation> RecruitmentCorporation(ServiceCall call)
    {
        var corporation = await Current(call);
        if (corporation is null || corporation.Deleted || corporation.IsNpc ||
            call.Session.CharacterId is not { } actor)
            throw new CorporationError("CORPORATION_ACCESS_DENIED");
        var member = await store.MemberAsync(actor,call.Cancellation);
        if (member is null || member.CorporationId != corporation.Id ||
            (CorporationRoles.Session(corporation,member,null,
                await store.TitlesAsync(corporation.Id,call.Cancellation)).AtAll & CorporationRoles.PersonnelManager) == 0)
            throw new CorporationError("CORPORATION_ACCESS_DENIED");
        return corporation;
    }

    [Method("GetCorpWelcomeMail")]
    public async ValueTask<PyValue> GetCorpWelcomeMail(ServiceCall call)
    {
        var corporation = await Current(call);
        if (corporation is null || corporation.Deleted || call.Session.CharacterId is not { } actor)
            throw new CorporationError("CORPORATION_ACCESS_DENIED");
        var member = await store.MemberAsync(actor,call.Cancellation);
        if (member is null || member.CorporationId != corporation.Id)
            throw new CorporationError("CORPORATION_ACCESS_DENIED");
        var welcomeMail = await store.GetCorpWelcomeMailAsync(corporation.Id,call.Cancellation);
        return Py.KeyVal(
            ("characterID",welcomeMail.CharacterId is { } characterId ? CorporationWire.Id(characterId) : PyNone.Instance),
            ("changeDate",new PyLong(welcomeMail.ChangeFiletime ?? 0)),
            ("welcomeMail",new PyWString(welcomeMail.WelcomeMail)));
    }

    [Method("SetCorpWelcomeMail")]
    public async ValueTask<PyValue> SetCorpWelcomeMail(ServiceCall call)
    {
        if (call.Session.CharacterId is not { } actor || await Current(call) is not { } corporation)
            throw new CorporationError("CORPORATION_ACCESS_DENIED");
        var welcomeMail = Text(call.Arg(0));
        if (welcomeMail.Length > 10_000)
            throw new CorporationError("CORPORATION_WELCOME_MAIL_LIMIT_EXCEEDED");
        var changeFiletime = Py.FileTimeFromUnixMs(now());
        var after = await store.SetCorpWelcomeMailAsync(actor,corporation.Id,welcomeMail,changeFiletime,call.Cancellation);
        if (after.Changed)
            CorporationNotificationAdapter.CorporationWelcomeMailChanged(characterSessions,call,corporation.Id,
                actor,changeFiletime);
        return PyNone.Instance;
    }

    [Method("GetMyApplications")]
    public async ValueTask<PyValue> GetMyApplications(ServiceCall call)
    {
        if (call.Session.CharacterId is not { } character) return new PyDict([]);
        return GroupApplications(await store.ApplicationsAsync(character:character,token:call.Cancellation),a => a.CorporationId);
    }
    [Method("GetMyOldApplications")]
    public async ValueTask<PyValue> GetMyOldApplications(ServiceCall call)
    {
        if (call.Session.CharacterId is not { } character) return new PyList([]);
        return new PyList([.. (await store.ApplicationsAsync(character:character,archived:true,token:call.Cancellation)).Select(ApplicationRow)]);
    }
    [Method("GetApplications")]
    public async ValueTask<PyValue> GetApplications(ServiceCall call)
    {
        var corporation = await RecruitmentCorporation(call);
        return GroupApplications(await store.ApplicationsAsync(corporation:corporation.Id,token:call.Cancellation),a => a.CharacterId);
    }
    [Method("GetOldApplications")]
    public async ValueTask<PyValue> GetOldApplications(ServiceCall call)
    {
        var corporation = await RecruitmentCorporation(call);
        return new PyList([.. (await store.ApplicationsAsync(corporation:corporation.Id,archived:true,token:call.Cancellation)).Select(ApplicationRow)]);
    }
    [Method("GetMyOpenInvitations")]
    public async ValueTask<PyValue> GetMyOpenInvitations(ServiceCall call)
    {
        if (call.Session.CharacterId is not { } character) return new PyList([]);
        var applications = await store.ApplicationsAsync(character:character,token:call.Cancellation);
        return new PyList([.. applications.Where(a => a.Status is 6 or 8).Select(a => (PyValue)Py.KeyVal(
            ("invitationID",new PyInt(a.Id)), // EVE.js exposes applicationID in this field.
            ("corporationID",new PyInt(a.CorporationId)),
            ("characterID",new PyInt(a.CharacterId)),("status",new PyInt(a.Status)),
            ("invitationDateTime",CorporationWire.Time(a.CreatedMs))))]);
    }
    [Method("InsertApplication")]
    public async ValueTask<PyValue> InsertApplication(ServiceCall call)
    {
        if (call.Session.CharacterId is not { } character || PositiveId(call.Arg(0)) is not { } corporation)
            return PyNone.Instance;
        var text = Text(call.Arg(1));
        if (text.Length > 1000)
            throw new CorporationError("CORPORATION_APPLICATION_TEXT_TOO_LONG");
        var application = await store.SubmitApplicationAsync(character,corporation,text,call.Cancellation);
        await NotifyApplicationChangedAsync(call,application,character);
        return new PyInt(application.Id);
    }
    [Method("InsertInvitation")]
    public async ValueTask<PyValue> InsertInvitation(ServiceCall call)
    {
        var corporation = await Current(call);
        if (corporation is null || call.Session.CharacterId is not { } inviter)
            throw new CorporationError("CORPORATION_ACCESS_DENIED");
        if (PositiveId(call.Arg(0)) is not { } character)
            throw new CorporationError("CHARACTER_NOT_FOUND");
        var invitation = await store.CreateInvitationWithApplicationAsync(character,corporation.Id,inviter,call.Cancellation);
        await NotifyApplicationChangedAsync(call,invitation.Application,inviter);
        return new PyInt(invitation.InvitationId);
    }
    [Method("UpdateApplicationOffer")]
    public async ValueTask<PyValue> UpdateApplicationOffer(ServiceCall call)
    {
        if (PositiveId(call.Arg(0)) is not { } applicationId || PositiveId(call.Arg(2)) is not { } corporation)
            return PyNone.Instance;
        var status = Status(call.Arg(4));
        if (status is not (1 or 2 or 3 or 4 or 5 or 6 or 7) || call.Session.CharacterId is not { } actor)
            throw new CorporationError("CORPORATION_ACCESS_DENIED");
        if (status is 4 or 5 or 6)
        {
            var current = await Current(call);
            if (current?.Id == corporation)
            {
                _ = await RecruitmentCorporation(call);
            }
            else
            {
                if (await store.ApplicationAsync(applicationId,corporation,call.Cancellation) is null)
                    return PyNone.Instance;
                throw new CorporationError("CORPORATION_ACCESS_DENIED");
            }
        }

        var application = await store.ApplicationAsync(applicationId,corporation,call.Cancellation);
        if (application is null) return PyNone.Instance;
        if (PositiveId(call.Arg(1)) is { } character && character != application.CharacterId)
            throw new CorporationError("CORPORATION_ACCESS_DENIED");
        var applicationText = Text(call.Arg(3));
        var responseText = Text(call.Arg(5));
        if (applicationText.Length > 1000)
            throw new CorporationError("CORPORATION_APPLICATION_TEXT_TOO_LONG");
        if (responseText.Length > 1000)
            throw new CorporationError("CORPORATION_APPLICATION_RESPONSE_TOO_LONG");
        var outcome = await store.RespondWithOutcomeAsync(actor,applicationId,status,applicationText,responseText,call.Cancellation);
        if (!outcome.Changed) return PyNone.Instance;
        var updated = outcome.Application;
        await NotifyApplicationChangedAsync(call,updated,actor);
        if (outcome.PreviousMember != outcome.NewMember)
            CorporationNotificationAdapter.MemberChanged(characterSessions,call,corporation,
                updated.CharacterId,outcome.PreviousMember,outcome.NewMember);
        if (status == 2)
            await new CorporationLoginHook(store,characters,readWarFaction).OnCharacterEnteredAsync(call.Session,actor,call.Cancellation);
        return PyNone.Instance;
    }

    private async Task NotifyApplicationChangedAsync(ServiceCall call,Application application,long actor)
    {
        if (characterSessions is null) return;
        var corporation = application.CorporationId;
        var recipients = new HashSet<long> { application.CharacterId, actor };
        if (await store.GetAsync(corporation,call.Cancellation) is { } corp)
        {
            recipients.Add(corp.CeoId);
            var titles = await store.TitlesAsync(corporation,call.Cancellation);
            foreach (var member in await store.MembersAsync(corporation,call.Cancellation))
                if (characterSessions.Of(member.CharacterId) is not null &&
                    (CorporationRoles.Session(corp,member,null,titles).AtAll & CorporationRoles.PersonnelManager) != 0)
                    recipients.Add(member.CharacterId);
        }
        CorporationNotificationAdapter.ApplicationChanged(characterSessions,call,corporation,application.CharacterId,
            application.Id,ApplicationRow(application),recipients);
    }
    private static IReadOnlyList<PyValue> Items(PyValue v) => v switch { PyTuple t => t.Items,PyList l => l.Items,_ => [] };
    private static IReadOnlyList<PyValue> RequiredBatchItems(PyValue value) => value switch
    {
        PyTuple tuple => tuple.Items,
        PyList list => list.Items,
        _ => throw new CorporationError("CORPORATION_BULK_ARGUMENT_INVALID"),
    };

    private static long[] CorporationBulkIds(PyValue value)
    {
        var requested = Items(value);
        if (requested.Count > MaxBulkCorporationActions)
            throw new CorporationError("CORPORATION_BULK_LIMIT_EXCEEDED");
        var ids = requested.Select(Number).ToArray();
        if (ids.Any(id => id <= 0))
            throw new CorporationError("CORPORATION_ACCESS_DENIED");
        return ids.Distinct().ToArray();
    }
    [Method("MachoResolveObject")]
    public PyValue MachoResolveObject(ServiceCall call) => new PyInt(MachoMessage.ProxyNodeId);
    [Method("MachoBindObject")]
    public async ValueTask<PyValue> MachoBindObject(ServiceCall call)
    {
        var oid = Py.Tuple(new PyStr($"N={MachoMessage.ProxyNodeId}:{BoundObjectIds.Next()}"),CorporationWire.Time(now()));
        PyValue result = PyNone.Instance;
        if (call.Arg(1) is PyTuple { Items.Count:>0 } nested)
            result = await ((IService)this).CallAsync(new ServiceCall { Method=JsSemantics.StringValue(nested.Items[0]) ?? "",Args=nested.Items.Count>1 ? Items(nested.Items[1]) : [],
                Kwargs=nested.Items.Count>2 ? nested.Items[2] : PyNone.Instance,Session=call.Session,CallId=call.CallId,Cancellation=call.Cancellation });
        return Py.Tuple(new PySubStruct(new PySubStream(oid)),result);
    }

    [Method("AddCorporation")]
    public async ValueTask<PyValue> AddCorporation(ServiceCall call)
    {
        if (call.Session.CharacterId is not { } founder) return PyNone.Instance;
        var settings = new Dictionary<string,object?>
        {
            ["shape1"] = SettingValue(call.Arg(5)),["shape2"] = SettingValue(call.Arg(6)),["shape3"] = SettingValue(call.Arg(7)),
            ["color1"] = SettingValue(call.Arg(8)),["color2"] = SettingValue(call.Arg(9)),["color3"] = SettingValue(call.Arg(10)),
            ["typeface"] = SettingValue(call.Arg(11)),
        };
        using var document = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(settings));
        var created = await store.CreateAsync(founder,new NewCorporation(Text(call.Arg(0)),Text(call.Arg(1)),Text(call.Arg(2)),Text(call.Arg(3)),
            DecimalValue(call.Arg(4)),DecimalValue(call.Arg(14)),Truth(call.Arg(12)),Truth(call.Arg(13)),document.RootElement.Clone()),
            $"corp-found:{founder}:{call.Session.SessionId}:{Number(call.CallId)}",call.Cancellation);
        await new CorporationLoginHook(store,characters,readWarFaction).OnCharacterEnteredAsync(call.Session,founder,call.Cancellation);
        var members = await store.MembersAsync(created.Id,call.Cancellation);
        if (members.FirstOrDefault(m => m.CharacterId == founder) is { } member)
            CorporationNotificationAdapter.MemberChanged(characterSessions,call,created.Id,founder,null,member);
        return CorporationWire.Row(created,members.Count);
    }

    [Method("UpdateCorporation")]
    public async ValueTask<PyValue> UpdateCorporation(ServiceCall call)
    {
        if (call.Session.CharacterId is not { } actor || await Current(call) is not { } corp)
            throw new CorporationError("CORPORATION_ACCESS_DENIED");
        var before = await store.UpdateCorporationAsync(actor,corp.Id,Text(call.Arg(0)),Text(call.Arg(1)),DecimalValue(call.Arg(2)),
            DecimalValue(call.Arg(4)),Truth(call.Arg(3)),call.Cancellation);
        await NotifyCorporationRowChangedAsync(call,before,
            ["description","url","taxRate","loyaltyPointTaxRate","applicationsEnabled","isRecruiting"]);
        return PyNone.Instance;
    }

    /// The client caches the corporation row and refreshes it only from OnCorporationChanged.
    private async Task NotifyCorporationRowChangedAsync(ServiceCall call,Corporation before,string[] columns)
    {
        if (characterSessions is null || await store.GetAsync(before.Id,call.Cancellation) is not { } after) return;
        var previous = CorporationWire.Fields(before,0).ToDictionary(field => field.Key,field => field.Value);
        var changes = CorporationWire.Fields(after,0)
            .Where(field => columns.Contains(field.Key) && previous.TryGetValue(field.Key,out var old) && !old.Equals(field.Value))
            .Select(field => new KeyValuePair<PyValue,PyValue>(new PyStr(field.Key),new PyList([previous[field.Key],field.Value])))
            .ToList();
        CorporationNotificationAdapter.CorporationChanged(characterSessions,call,before.Id,new PyDict(changes));
    }

    [Method("UpdateLogo")]
    public async ValueTask<PyValue> UpdateLogo(ServiceCall call)
    {
        if (call.Session.CharacterId is not { } actor || await Current(call) is not { } corp)
            throw new CorporationError("CORPORATION_ACCESS_DENIED");
        var patch = new Dictionary<string,long?>
        {
            ["shape1"] = PositiveId(call.Arg(0)),["shape2"] = PositiveId(call.Arg(1)),["shape3"] = PositiveId(call.Arg(2)),
            ["color1"] = PositiveId(call.Arg(3)),["color2"] = PositiveId(call.Arg(4)),["color3"] = PositiveId(call.Arg(5)),
            ["typeface"] = PositiveId(call.Arg(6))
        };
        var before = await store.UpdateSettingsAsync(actor,corp.Id,System.Text.Json.JsonSerializer.Serialize(patch),call.Cancellation);
        await NotifyCorporationRowChangedAsync(call,before,["shape1","shape2","shape3","color1","color2","color3","typeface"]);
        return PyNone.Instance;
    }

    [Method("UpdateDivisionNames")]
    public async ValueTask<PyValue> UpdateDivisionNames(ServiceCall call)
    {
        if (call.Session.CharacterId is not { } actor || await Current(call) is not { } corp)
            throw new CorporationError("CORPORATION_ACCESS_DENIED");
        var names = new Dictionary<string,string>();
        for (var i = 0; i < 14; i++)
            if (call.Arg(i) is not PyNone) names[(i+1).ToString(System.Globalization.CultureInfo.InvariantCulture)] = Text(call.Arg(i));
        var before = await store.UpdateDivisionNamesAsync(actor,corp.Id,System.Text.Json.JsonSerializer.Serialize(names),call.Cancellation);
        var changes = new List<KeyValuePair<PyValue,PyValue>>();
        // Names 1-7 are the hangar divisions, 8-14 the wallet divisions (columns walletDivision1-7).
        for (var i = 1; i <= 14; i++)
        {
            if (!names.TryGetValue(i.ToString(System.Globalization.CultureInfo.InvariantCulture),out var name)) continue;
            var old = CorporationWire.Division(before,i);
            var updated = new PyStr(name);
            if (!old.Equals(updated))
                changes.Add(new(new PyStr(i <= 7 ? $"division{i}" : $"walletDivision{i-7}"),new PyList([old,updated])));
        }
        CorporationNotificationAdapter.CorporationChanged(characterSessions,call,corp.Id,new PyDict(changes));
        return PyNone.Instance;
    }

    [Method("UpdateCorporationAbilities")]
    public async ValueTask<PyValue> UpdateCorporationAbilities(ServiceCall call)
    {
        if (call.Session.CharacterId is not { } actor || await Current(call) is not { } corp)
            throw new CorporationError("CORPORATION_ACCESS_DENIED");
        var (previousLimit,newLimit) = await store.UpdateMemberLimitAsync(actor,corp.Id,call.Cancellation);
        CorporationNotificationAdapter.CorporationChanged(characterSessions,call,corp.Id,"memberLimit",
            new PyInt(previousLimit),new PyInt(newLimit));
        return PyBool.True;
    }

    [Method("SetAccountKey")]
    public async ValueTask<PyValue> SetAccountKey(ServiceCall call)
    {
        if (call.Session.CharacterId is not { } character) return PyBool.True;
        var key = CorporationWalletKey(call.Arg(0));
        var before = await store.MemberAsync(character,call.Cancellation);
        await store.SetAccountKeyAsync(character,key,call.Cancellation);
        if (before is not null)
            CorporationNotificationAdapter.MemberChanged(characterSessions,call,before.CorporationId,character,before,before with { AccountKey=key });
        call.Session.Set("corpaccountkey",new PyInt(key));
        await new CorporationLoginHook(store,characters,readWarFaction).OnCharacterEnteredAsync(call.Session,character,call.Cancellation);
        return PyBool.True;
    }

    [Method("CanLeaveCurrentCorporation")]
    public async ValueTask<PyValue> CanLeaveCurrentCorporation(ServiceCall call)
    {
        var corp = await Current(call);
        var actor = call.Session.CharacterId;
        var member = actor is { } id ? await store.MemberAsync(id,call.Cancellation) : null;
        if (corp is null || actor is null || member is null || member.CorporationId != corp.Id)
            return Py.Tuple(new PyInt(0),new PyStr("CrpAccessDenied"),new PyDict([]));
        if (corp.CeoId == actor)
            return Py.Tuple(new PyInt(0),new PyStr("CrpCEOCanNotQuit"),new PyDict([]));
        // The client puts this text in its confirmation as it is.
        var active = RoleFields(member).Where(r => r.Value != 0).Select(r => r.Name switch
        {
            "roles" => "general roles",
            "grantableRoles" => "grantable general roles",
            "rolesAtHQ" => "roles at headquarters",
            "grantableRolesAtHQ" => "grantable roles at headquarters",
            "rolesAtBase" => "roles at base",
            "grantableRolesAtBase" => "grantable roles at base",
            "rolesAtOther" => "roles at other locations",
            _ => "grantable roles at other locations",
        }).ToList();
        if (member.TitleMask != 0) active.Add("titles");
        if (active.Count != 0)
            return Py.Tuple(new PyInt(0),new PyStr("CrpCantQuitNotInStasis"),Py.Dict(("rolelist",new PyStr(string.Join(", ",active)))));
        return Py.Tuple(new PyInt(1),PyNone.Instance,new PyDict([]));
    }

    [Method("CanBeKickedOut")]
    public async ValueTask<PyValue> CanBeKickedOut(ServiceCall call)
    {
        var corp = await Current(call);
        var actor = call.Session.CharacterId;
        var target = PositiveId(call.Arg(0));
        if (corp is null || actor is null || target is null)
            return new PyInt(0);
        if (target.Value != actor && !await CanAdminister(call))
            return new PyInt(0);
        if (target.Value == actor)
            return new PyInt(AssertCanLeave(await CanLeaveCurrentCorporation(call)) ? 1 : 0);
        if (await store.MemberAsync(target.Value,call.Cancellation) is not { } member ||
            member.CorporationId != corp.Id || corp.CeoId == target || !Kickable(member))
            return new PyInt(0);
        return new PyInt(1);
    }

    [Method("KickOutMember")]
    public async ValueTask<PyValue> KickOutMember(ServiceCall call)
    {
        if (call.Session.CharacterId is not { } actor || await Current(call) is not { } corp || PositiveId(call.Arg(0)) is not { } target)
            throw new CorporationError("CORPORATION_ACCESS_DENIED");
        if (target == actor)
        {
            if (!AssertCanLeave(await CanLeaveCurrentCorporation(call))) return PyNone.Instance;
            var character = await characters.GetAsync(actor,call.Cancellation) ?? throw new CorporationError("CHARACTER_NOT_FOUND");
            var destination = await store.GetAsync(StarterCorporation(character),call.Cancellation) ?? throw new CorporationError("NPC_CORPORATION_REQUIRED");
            var before = await store.MemberAsync(actor,call.Cancellation);
            await store.LeaveAsync(actor,destination.Id,call.Cancellation);
            CorporationNotificationAdapter.MemberChanged(characterSessions,call,corp.Id,actor,before,null);
            await new CorporationLoginHook(store,characters,readWarFaction).OnCharacterEnteredAsync(call.Session,actor,call.Cancellation);
            return MoveResult(actor,destination);
        }
        if (await store.MemberAsync(target,call.Cancellation) is not { } member || member.CorporationId != corp.Id || !Kickable(member))
            return PyNone.Instance;
        var kicked = await characters.GetAsync(target,call.Cancellation) ?? throw new CorporationError("CHARACTER_NOT_FOUND");
        var fallback = await store.GetAsync(StarterCorporation(kicked),call.Cancellation) ?? throw new CorporationError("NPC_CORPORATION_REQUIRED");
        var removed = await store.RequestMemberKickAsync(actor, target, fallback.Id, () => MustWaitForDockOrLogoff(target), call.Cancellation);
        if (removed is null) return PyNone.Instance;
        CorporationNotificationAdapter.MemberChanged(characterSessions,call,corp.Id,target,removed,null);
        await RefreshRoleSessionsAsync([target],call);
        return MoveResult(target,fallback);
    }

    [Method("KickOutMembers")]
    public async ValueTask<PyValue> KickOutMembers(ServiceCall call)
    {
        if (call.Session.CharacterId is not { } actor || !await CanAdminister(call))
            throw new CorporationError("CORPORATION_ACCESS_DENIED");
        var requested = RequiredBatchItems(call.Arg(0));
        if (requested.Count > MaxBulkMemberIds)
            throw new CorporationError("CORPORATION_BULK_LIMIT_EXCEEDED");
        var kicked = new List<PyValue>();
        var kickedCharacterIds = new List<long>();
        var notKicked = new List<PyValue>();
        foreach (var raw in requested)
        {
            if (PositiveId(raw) is not { } target || target == actor ||
                await CanBeKickedOut(new ServiceCall { Method="CanBeKickedOut",Args=[new PyInt(target)],Session=call.Session,Cancellation=call.Cancellation }) is not PyInt { Value: 1 })
            {
                if (PositiveId(raw) is { } skipped) notKicked.Add(new PyInt(skipped));
                continue;
            }
            var character = await characters.GetAsync(target,call.Cancellation);
            if (character is null)
            {
                notKicked.Add(new PyInt(target));
                continue;
            }
            var before = await store.MemberAsync(target,call.Cancellation);
            if (before is null)
            {
                notKicked.Add(new PyInt(target));
                continue;
            }
            var removed = await store.RequestMemberKickAsync(actor, target, StarterCorporation(character),
                () => MustWaitForDockOrLogoff(target), call.Cancellation);
            if (removed is null)
            {
                notKicked.Add(new PyInt(target));
                continue;
            }
            CorporationNotificationAdapter.MemberChanged(characterSessions,call,removed.CorporationId,target,removed,null);
            kicked.Add(new PyInt(target));
            kickedCharacterIds.Add(target);
        }
        await RefreshRoleSessionsAsync(kickedCharacterIds,call);
        return Py.Dict(("kicked",new PyList(kicked)),("notKicked",new PyList(notKicked)));
    }

    private static PyValue MoveResult(long character,Corporation corporation) => Py.Dict(
        ("success",PyBool.True),
        ("data",Py.Dict(("characterID",new PyInt(character)),("corporationID",new PyInt(corporation.Id)),
            ("allianceID",corporation.AllianceId is { } alliance ? new PyInt(alliance) : PyNone.Instance))));

    [Method("ResignFromCEO")]
    public async ValueTask<PyValue> ResignFromCEO(ServiceCall call)
    {
        if (call.Session.CharacterId is not { } actor ||
            await Current(call) is not { CeoId: var ceo,CeoRolesSuspended:false } corp || ceo != actor)
            throw new CorporationError("CORPORATION_ACCESS_DENIED");
        if (PositiveId(call.Arg(0)) is { } successor)
        {
            var actorBefore = await store.MemberAsync(actor,call.Cancellation);
            var successorBefore = await store.MemberAsync(successor,call.Cancellation);
            await store.ResignAsync(actor,successor,call.Cancellation);
            var actorAfter = actorBefore is null ? null : actorBefore with
            {
                Masks = actorBefore.Masks with { Roles=actorBefore.Masks.Roles & ~CorporationRoles.Director }
            };
            var successorAfter = successorBefore is null ? null : successorBefore with
            {
                Masks = successorBefore.Masks with { Roles=successorBefore.Masks.Roles | CorporationRoles.Director }
            };
            CorporationNotificationAdapter.MemberChanged(characterSessions,call,corp.Id,actor,actorBefore,actorAfter);
            CorporationNotificationAdapter.MemberChanged(characterSessions,call,corp.Id,successor,successorBefore,successorAfter);
            CorporationNotificationAdapter.CorporationChanged(characterSessions,call,corp.Id,"ceoID",
                CorporationWire.Id(actor),CorporationWire.Id(successor));
            await RefreshRoleSessionsAsync([actor,successor],call);
            return PyNone.Instance;
        }
        var candidates = await CeoCandidatesAsync(corp, call.Cancellation);
        return candidates.Items.Count == 0 ? PyNone.Instance : candidates;
    }

    [Method("UpdateMember")]
    public async ValueTask<PyValue> UpdateMember(ServiceCall call)
    {
        if (call.Session.CharacterId is not { } actor || await Current(call) is not { } corp ||
            PositiveId(call.Arg(0)) is not { } target)
            throw new CorporationError("CORPORATION_ACCESS_DENIED");
        var (before,desired) = await MemberUpdate(target,call.Args,false,corp.Id,call.Cancellation);
        var after = await store.UpdateMemberAsync(actor,desired,call.Cancellation);
        CorporationNotificationAdapter.MemberChanged(characterSessions,call,corp.Id,target,before,after);
        await RefreshRoleSessionsAsync([target],call);
        return PyNone.Instance;
    }

    [Method("UpdateMembers")]
    public async ValueTask<PyValue> UpdateMembers(ServiceCall call)
    {
        if (call.Session.CharacterId is not { } actor || await Current(call) is not { } corp)
            throw new CorporationError("CORPORATION_ACCESS_DENIED");
        var batch = call.Arg(0);
        var rowset = batch is PyObject value && MemberUpdateText(value.Name) == "eve.common.script.sys.rowset.Rowset" ? value : null;
        var requested = rowset is null ? RequiredBatchItems(batch) : UpdateRowsetLines(rowset,MemberUpdateHeader);
        if (requested.Count > MaxBulkMemberIds)
            throw new CorporationError("CORPORATION_BULK_LIMIT_EXCEEDED");
        List<IReadOnlyList<PyValue>> memberRows = [];
        HashSet<long> targetIds = [];
        foreach (var raw in requested)
        {
            var row = Items(raw);
            if (rowset is not null && row.Count != MemberUpdateHeader.Length)
                throw new CorporationError("CORPORATION_BULK_ARGUMENT_INVALID");
            if (row.Count == 0 || PositiveId(row[0]) is not { } target || !targetIds.Add(target))
                throw new CorporationError("CORPORATION_ACCESS_DENIED");
            memberRows.Add(row);
        }
        var updates = new List<Member>();
        var beforeById = new Dictionary<long,Member>();
        foreach (var row in memberRows)
        {
            var target = PositiveId(row[0])!.Value;
            var (before,after) = await MemberUpdate(target,row,true,corp.Id,call.Cancellation);
            beforeById.Add(target,before);
            updates.Add(after);
        }
        var changed = await store.UpdateMembersAsync(actor,updates,call.Cancellation);
        foreach (var member in changed)
            CorporationNotificationAdapter.MemberChanged(characterSessions,call,corp.Id,member.CharacterId,beforeById[member.CharacterId],member);
        await RefreshRoleSessionsAsync(updates.Select(member => member.CharacterId),call);
        return PyNone.Instance;
    }

    private static readonly string[] MemberUpdateHeader =
        ["characterID","title","divisionID","squadronID","roles","grantableRoles","rolesAtHQ","grantableRolesAtHQ",
            "rolesAtBase","grantableRolesAtBase","rolesAtOther","grantableRolesAtOther","baseID","titleMask"];

    private static string? MemberUpdateText(PyValue value) => value is PyStr or PyBytes or PyWString
        ? JsSemantics.StringValue(value) : null;

    private static IReadOnlyList<PyValue> UpdateRowsetLines(PyObject rowset,string[] header)
    {
        if (rowset.Args is not PyDict state)
            throw new CorporationError("CORPORATION_BULK_ARGUMENT_INVALID");
        PyValue Field(string name) => state.Entries.FirstOrDefault(field => MemberUpdateText(field.Key) == name)
            .Value ?? PyNone.Instance;
        if (!Items(Field("header")).Select(MemberUpdateText).SequenceEqual(header))
            throw new CorporationError("CORPORATION_BULK_ARGUMENT_INVALID");
        return RequiredBatchItems(Field("lines"));
    }

    [Method("UpdateTitle")]
    public async ValueTask<PyValue> UpdateTitle(ServiceCall call)
    {
        if (call.Session.CharacterId is not { } actor || await Current(call) is not { } corp)
            throw new CorporationError("CORPORATION_ACCESS_DENIED");
        var title = Title(call.Args);
        var before = (await store.TitlesAsync(corp.Id,call.Cancellation)).FirstOrDefault(t => t.Id == title.Id);
        var updated = title with { Name=title.Name.Length > 100 ? title.Name[..100] : title.Name };
        await store.UpdateTitleAsync(actor,corp.Id,updated,call.Cancellation);
        CorporationNotificationAdapter.TitleChanged(characterSessions,call,corp.Id,before,updated);
        if (before is null || before.Masks != updated.Masks)
            await RefreshCorporationRoleSessionsAsync(corp.Id,call);
        return PyNone.Instance;
    }

    internal static CorporationTitle[] ParseTitleUpdates(PyValue batch)
    {
        var rowset = batch is PyObject value && MemberUpdateText(value.Name) == "eve.common.script.sys.rowset.Rowset" ? value : null;
        var requested = rowset is null ? RequiredBatchItems(batch) : UpdateRowsetLines(rowset,CorporationWire.TitleHeader);
        if (requested.Count > MaxBulkCorporationActions)
            throw new CorporationError("CORPORATION_BULK_LIMIT_EXCEEDED");
        if (rowset is not null && requested.Any(row => Items(row).Count != CorporationWire.TitleHeader.Length))
            throw new CorporationError("CORPORATION_BULK_ARGUMENT_INVALID");
        return requested.Select(row => Title(Items(row)))
            .Select(title => title with { Name=title.Name.Length > 100 ? title.Name[..100] : title.Name }).ToArray();
    }

    [Method("UpdateTitles")]
    public async ValueTask<PyValue> UpdateTitles(ServiceCall call)
    {
        if (call.Session.CharacterId is not { } actor || await Current(call) is not { } corp)
            throw new CorporationError("CORPORATION_ACCESS_DENIED");
        var titles = ParseTitleUpdates(call.Arg(0));
        var before = await store.TitlesAsync(corp.Id,call.Cancellation);
        await store.UpdateTitlesAsync(actor,corp.Id,titles,call.Cancellation);
        foreach (var title in titles)
            CorporationNotificationAdapter.TitleChanged(characterSessions,call,corp.Id,
                before.FirstOrDefault(t => t.Id == title.Id),title);
        var roleMasksChanged = titles.Any(title =>
        {
            var previous = before.FirstOrDefault(candidate => candidate.Id == title.Id);
            return previous is null || previous.Masks != title.Masks;
        });
        if (roleMasksChanged)
            await RefreshCorporationRoleSessionsAsync(corp.Id,call);
        return PyNone.Instance;
    }

    [Method("DeleteTitle")]
    public async ValueTask<PyValue> DeleteTitle(ServiceCall call)
    {
        if (call.Session.CharacterId is not { } actor || await Current(call) is not { } corp)
            throw new CorporationError("CORPORATION_ACCESS_DENIED");
        var titleId = Number(call.Arg(0));
        if (titleId is < 1 or > 32768) throw new CorporationError("CORPORATION_ACCESS_DENIED");
        var (before,affected) = await store.DeleteTitleAsync(actor,corp.Id,(int)titleId,call.Cancellation);
        var cleared = new CorporationTitle((int)titleId,"",new RoleMasks());
        if (before != cleared)
            CorporationNotificationAdapter.TitleChanged(characterSessions,call,corp.Id,before,cleared);
        foreach (var member in affected)
        {
            var previous = member with { TitleMask = member.TitleMask | (int)titleId };
            CorporationNotificationAdapter.MemberChanged(characterSessions,call,corp.Id,member.CharacterId,previous,member);
        }
        await RefreshRoleSessionsAsync(affected.Select(member => member.CharacterId),call);
        return PyNone.Instance;
    }

    private static bool AssertCanLeave(PyValue value) =>
        value is PyTuple { Items.Count: > 0 } tuple && tuple.Items[0] is PyInt { Value: 1 };

    private bool Kickable(Member member) =>
        RoleFields(member).All(r => r.Value == 0) && member.TitleMask == 0 &&
        (member.StasisUntilMs is null || member.StasisUntilMs <= now());

    private async Task RefreshRoleSessionsAsync(IEnumerable<long> characterIds, ServiceCall call)
    {
        var hook = new CorporationLoginHook(store,characters,readWarFaction);
        foreach (var characterId in characterIds.Distinct().Order())
        {
            var session = characterId == call.Session.CharacterId
                ? call.Session
                : characterSessions?.Of(characterId);
            if (session is not null)
                await hook.OnCharacterEnteredAsync(session,characterId,call.Cancellation);
        }
    }

    private async Task RefreshCorporationRoleSessionsAsync(long corporationId, ServiceCall call)
    {
        var characterIds = characterSessions?.OfCorporation(corporationId)
            .Select(session => session.CharacterId ?? 0).Where(characterId => characterId > 0)
            ?? [];
        if (call.Session.CharacterId is { } actor)
            characterIds = characterIds.Append(actor);
        await RefreshRoleSessionsAsync(characterIds,call);
    }

    private static (string Name,long Value)[] RoleFields(Member m) =>
    [
        ("roles",m.Masks.Roles),("grantableRoles",m.Masks.GrantableRoles),
        ("rolesAtHQ",m.Masks.AtHq),("grantableRolesAtHQ",m.Masks.GrantableHq),
        ("rolesAtBase",m.Masks.AtBase),("grantableRolesAtBase",m.Masks.GrantableBase),
        ("rolesAtOther",m.Masks.AtOther),("grantableRolesAtOther",m.Masks.GrantableOther),
    ];

    private Task<bool> CanAdminister(ServiceCall call) => CanAdminister(call,0);

    /// The corporation shares panels are shown to Accountants and Junior Accountants as well as to the CEO and Directors.
    private Task<bool> CanReadShares(ServiceCall call) =>
        CanAdminister(call,CorporationRoles.Accountant | CorporationRoles.JuniorAccountant);

    private async Task<bool> CanAdminister(ServiceCall call,long alsoAllowed)
    {
        if (call.Session.CharacterId is not { } actor || await characters.GetAsync(actor,call.Cancellation) is not { } character ||
            await store.GetAsync(character.CorporationId,call.Cancellation) is not { IsNpc: false,Deleted: false } corp ||
            await store.MemberAsync(actor,call.Cancellation) is not { } member || member.CorporationId != corp.Id)
            return false;
        if (corp.CeoId == actor && !corp.CeoRolesSuspended) return true;
        return (CorporationRoles.Session(corp,member,character.StationId,await store.TitlesAsync(corp.Id,call.Cancellation)).AtAll &
            (CorporationRoles.Director | alsoAllowed)) != 0;
    }

    private static long StarterCorporation(Eve.Characters.Character character) =>
        Eve.Characters.CreationCatalog.ResolveSchool(character.SchoolId,character.RaceId)?.CorporationId ?? 1000004;

private static int MemberFieldInteger(PyValue value)
    {
        int narrowed;
        try { narrowed = checked((int)Number(value)); }
        catch (OverflowException) { throw new CorporationError("CORPORATION_INTEGER_OUT_OF_RANGE"); }
        if (narrowed < 0)
            throw new CorporationError("CORPORATION_INVALID_MEMBER_FIELD");
        return narrowed;
    }

    private async Task<(Member Before,Member After)> MemberUpdate(long character,IReadOnlyList<PyValue> values,bool bulk,long corporation,CancellationToken token)
    {
        var old = await store.MemberAsync(character,token);
        if (old is null || old.CorporationId != corporation) throw new CorporationError("CORPORATION_ACCESS_DENIED");
        return (old,ApplyMemberUpdate(old,values,bulk));
    }

    private static Member ApplyMemberUpdate(Member old,IReadOnlyList<PyValue> values,bool bulk)
    {
        PyValue At(int index) => index < values.Count ? values[index] : PyNone.Instance;
        long OptionalMask(int index,long current,long allowed) => At(index) is PyNone ? current : RoleMask(At(index),allowed);
        var masks = new RoleMasks(OptionalMask(4,old.Masks.Roles,CorporationRoles.Administrative),
            OptionalMask(5,old.Masks.GrantableRoles,CorporationRoles.Grantable),
            OptionalMask(6,old.Masks.AtHq,CorporationRoles.Locational),OptionalMask(7,old.Masks.GrantableHq,CorporationRoles.Locational),
            OptionalMask(8,old.Masks.AtBase,CorporationRoles.Locational),OptionalMask(9,old.Masks.GrantableBase,CorporationRoles.Locational),
            OptionalMask(10,old.Masks.AtOther,CorporationRoles.Locational),OptionalMask(11,old.Masks.GrantableOther,CorporationRoles.Locational));
        var titleMask = At(13) is PyNone ? old.TitleMask : (int)RoleMask(At(13),65535);
        var blockRoles = At(14) is PyNone ? old.BlockRoles : BlockRoles(At(14));
        // The client sends all eight masks with the base picker, including None for No Base.
        // A block/resign request also carries the base slot but leaves it unset.
        var editsBase = At(14) is PyNone && Enumerable.Range(4,8).All(index => At(index) is not PyNone);
        var baseId = At(12) is PyNone && !editsBase ? old.BaseId : PositiveId(At(12));
        return old with
        {
            Title = bulk || At(1) is PyNone ? old.Title : Text(At(1))[..Math.Min(100,Text(At(1)).Length)],
            DivisionId = bulk || At(2) is PyNone ? old.DivisionId : MemberFieldInteger(At(2)),
            SquadronId = bulk || At(3) is PyNone ? old.SquadronId : MemberFieldInteger(At(3)),
            Masks = masks,TitleMask = titleMask,BlockRoles = blockRoles,BaseId = baseId
        };
    }

    private static CorporationTitle Title(IReadOnlyList<PyValue> values)
    {
        if (values.Count == 0 || PositiveId(values[0]) is not { } id || id > 32768 || (id & (id-1)) != 0)
            throw new CorporationError("CORPORATION_ACCESS_DENIED");
        long At(int index,long allowed) => index < values.Count ? RoleMask(values[index],allowed) : throw new CorporationError("CORPORATION_ACCESS_DENIED");
        return new CorporationTitle((int)id,values.Count > 1 ? Text(values[1]) : "",new RoleMasks(
            At(2,CorporationRoles.Grantable),At(3,CorporationRoles.Grantable),
            At(4,CorporationRoles.Locational),At(5,CorporationRoles.Locational),
            At(6,CorporationRoles.Locational),At(7,CorporationRoles.Locational),
            At(8,CorporationRoles.Locational),At(9,CorporationRoles.Locational)));
    }

    private static long RoleMask(PyValue value,long allowed)
    {
        var mask = value switch { PyInt n => n.Value,PyLong n => n.Value,_ => throw new CorporationError("CORPORATION_ACCESS_DENIED") };
        if (!CorporationRoles.IsKnown(mask,allowed)) throw new CorporationError("CORPORATION_ACCESS_DENIED");
        return mask;
    }

    private static int CorporationWalletKey(PyValue value)
    {
        var number = Number(value);
        if (number is >= 1000 and <= 1006) return (int)number;
        var text = Text(value).Trim().ToLowerInvariant();
        return text switch
        {
            "cash2" => 1001,"cash3" => 1002,"cash4" => 1003,"cash5" => 1004,
            "cash6" => 1005,"cash7" => 1006,_ => 1000
        };
    }

    private static bool BlockRoles(PyValue value) => value switch
    {
        PyBool boolean => boolean == PyBool.True,
        PyInt number when number.Value is 0 or 1 => number.Value == 1,
        PyLong number when number.Value is 0 or 1 => number.Value == 1,
        _ => throw new CorporationError("CORPORATION_ACCESS_DENIED")
    };

    private static decimal DecimalValue(PyValue value) => value switch
    {
        PyInt n => n.Value,PyLong n => n.Value,PyReal n when double.IsFinite(n.Value) => (decimal)n.Value,_ => 0m
    };

    private static bool Truth(PyValue value) => value switch
    {
        PyNone => false,PyBool boolean => boolean == PyBool.True,PyInt n => n.Value != 0,PyLong n => n.Value != 0,
        PyReal n => n.Value != 0,PyStr s => s.Value.Length != 0,PyWString => !string.IsNullOrEmpty(JsSemantics.StringValue(value)),_ => true
    };

    private static bool NormalizeBoolean(PyValue value,bool fallback)
    {
        if (value is PyNone) return fallback;
        if (value is PyStr or PyWString)
        {
            var text = JsSemantics.StringValue(value)?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(text)) return fallback;
            if (text is "0" or "false") return false;
            if (text is "1" or "true") return true;
        }
        return Truth(value);
    }

    private static object? SettingValue(PyValue value) => value switch
    {
        PyInt n => n.Value,PyLong n => n.Value,PyReal n => n.Value,PyBool b => b == PyBool.True,
        PyStr s => s.Value,PyWString => JsSemantics.StringValue(value),_ => null
    };

      private async Task<Corporation> RequireCorporationSocialRole(ServiceCall call,long role)
      {
          var actor = call.Session.CharacterId ?? 0;
          if (actor <= 0 || await characters.GetAsync(actor,call.Cancellation) is not { } character ||
              await store.GetAsync(character.CorporationId,call.Cancellation) is not { IsNpc:false,Deleted:false } corporation ||
              await store.MemberAsync(actor,call.Cancellation) is not { } member || member.CorporationId != corporation.Id)
              throw CorporationAccessDenied();
          var roles = CorporationRoles.Session(corporation,member,character.StationId,
              await store.TitlesAsync(corporation.Id,call.Cancellation)).AtAll;
          if ((roles & (CorporationRoles.Director | role)) == 0)
              throw CorporationAccessDenied();
          return corporation;
      }

      private static PyValue CorporationMaskValue(long value) =>
          value <= int.MaxValue ? new PyInt(value) : new PyLong(value);

      [Method("GetCorporateContacts")]
      public async ValueTask<PyValue> GetCorporateContacts(ServiceCall call)
      {
          var corporation = await Current(call);
          var contacts = corporation is null ? [] : await store.CorporationContactsAsync(corporation.Id,call.Cancellation);
          return new PyDict(contacts.Select(contact => new KeyValuePair<PyValue,PyValue>(
              CorporationMaskValue(contact.ContactId),Py.KeyVal(
                  ("contactID",CorporationMaskValue(contact.ContactId)),
                  ("relationshipID",Py.Number(contact.RelationshipId)),
                  ("labelMask",CorporationMaskValue(contact.LabelMask)),
                  ("inWatchlist",new PyInt(contact.InWatchlist ? 1 : 0))))).ToArray());
      }

      [Method("GetContactList")]
      public ValueTask<PyValue> GetContactList(ServiceCall call) => GetCorporateContacts(call);

      private static double ContactStanding(PyValue value) => value is PyReal real ? real.Value : Number(value);

      [Method("AddCorporateContact")]
      public async ValueTask<PyValue> AddCorporateContact(ServiceCall call)
      {
          var corporation = await RequireCorporationSocialRole(call,CorporationRoles.Diplomat);
          var contactId = PositiveId(call.Arg(0));
          var relationship = ContactStanding(call.Arg(1));
          if (contactId is null || relationship is not (>= -10 and <= 10))
              return PyNone.Instance;
          await store.AddCorporationContactAsync(corporation.Id,contactId.Value,relationship,call.Cancellation);
          CorporationNotificationAdapter.OrganizationContactsUpdated(characterSessions,call,corporation.Id,false,
              [(contactId.Value,(double?)relationship,(long?)null)]);
          return PyNone.Instance;
      }

      [Method("EditCorporateContact")]
      public ValueTask<PyValue> EditCorporateContact(ServiceCall call) => AddCorporateContact(call);

      [Method("RemoveCorporateContacts")]
      public async ValueTask<PyValue> RemoveCorporateContacts(ServiceCall call)
      {
          var corporation = await RequireCorporationSocialRole(call,CorporationRoles.Diplomat);
          var contactIds = CorporationBulkIds(call.Arg(0));
          await store.RemoveCorporationContactsAsync(corporation.Id,contactIds,call.Cancellation);
          CorporationNotificationAdapter.OrganizationContactsUpdated(characterSessions,call,corporation.Id,false,
              [.. contactIds.Select(contactId => (contactId,(double?)null,(long?)null))]);
          return PyNone.Instance;
      }

      [Method("EditContactsRelationshipID")]
      public async ValueTask<PyValue> EditContactsRelationshipID(ServiceCall call)
      {
          var corporation = await RequireCorporationSocialRole(call,CorporationRoles.Diplomat);
          var relationship = ContactStanding(call.Arg(1));
          if (relationship is not (>= -10 and <= 10))
              return PyNone.Instance;
          var contactIds = CorporationBulkIds(call.Arg(0));
          await store.EditCorporationContactRelationshipsAsync(corporation.Id,
              contactIds,relationship,call.Cancellation);
          CorporationNotificationAdapter.OrganizationContactsUpdated(characterSessions,call,corporation.Id,false,
              [.. contactIds.Select(contactId => (contactId,(double?)relationship,(long?)null))]);
          return PyNone.Instance;
      }

      [Method("GetLabels")]
      public async ValueTask<PyValue> GetLabels(ServiceCall call)
      {
          var corporation = await Current(call);
          var labels = corporation is null ? [] : await store.CorporationContactLabelsAsync(corporation.Id,call.Cancellation);
          return new PyDict(labels.Select(label => new KeyValuePair<PyValue,PyValue>(
              CorporationMaskValue(label.LabelId),Py.KeyVal(
                  ("labelID",CorporationMaskValue(label.LabelId)),("name",new PyWString(label.Name)),
                  ("color",label.Color is { } color ? new PyInt(color) : PyNone.Instance)))).ToArray());
      }

      [Method("CreateLabel")]
    public async ValueTask<PyValue> CreateLabel(ServiceCall call)
    {
        var corporation = await RequireCorporationSocialRole(call,CorporationRoles.Diplomat);
        var rawName = Text(call.Arg(0));
        if (rawName.Length > 40)
            throw new CorporationError("CORPORATION_CONTACT_LABEL_NAME_LIMIT_EXCEEDED");
        var name = rawName.Trim();
        var color = call.Args.Count > 1 && call.Arg(1) is not PyNone ? Number(call.Arg(1)) : (long?)null;
        if (color is < 0 or > 16777215)
            throw CorporationAccessDenied();
        var label = await store.CreateCorporationContactLabelAsync(corporation.Id,name,
            color is { } value ? (int)value : null,call.Cancellation);
        return CorporationMaskValue(label.LabelId);
    }

      [Method("DeleteLabel")]
      public async ValueTask<PyValue> DeleteLabel(ServiceCall call)
      {
          var corporation = await RequireCorporationSocialRole(call,CorporationRoles.Diplomat);
          var labelId = Number(call.Arg(0));
          if (labelId > 0)
          {
              var before = await store.CorporationContactsAsync(corporation.Id,call.Cancellation);
              await store.DeleteCorporationContactLabelAsync(corporation.Id,labelId,call.Cancellation);
              var after = await store.CorporationContactsAsync(corporation.Id,call.Cancellation);
              CorporationNotificationAdapter.OrganizationContactsUpdated(characterSessions,call,corporation.Id,false,
                  CorporationNotificationAdapter.ChangedContacts(before,after));
          }
          return PyNone.Instance;
      }

      [Method("EditLabel")]
    public async ValueTask<PyValue> EditLabel(ServiceCall call)
    {
        var corporation = await RequireCorporationSocialRole(call,CorporationRoles.Diplomat);
        var labelId = Number(call.Arg(0));
        var hasName = call.Args.Count > 1 && call.Arg(1) is not PyNone;
        var name = hasName ? JsSemantics.StringValue(call.Arg(1)) : null;
        if (name is { Length: > 40 })
            throw new CorporationError("CORPORATION_CONTACT_LABEL_NAME_LIMIT_EXCEEDED");
        var rawColor = call.Args.Count > 2 && call.Arg(2) is not PyNone ? Number(call.Arg(2)) : (long?)null;
        if (rawColor is < 0 or > 16777215)
            throw CorporationAccessDenied();
        await store.EditCorporationContactLabelAsync(corporation.Id,labelId,name,rawColor is { } color ? (int)color : null,call.Cancellation);
        return PyNone.Instance;
    }

      [Method("AssignLabels")]
      public async ValueTask<PyValue> AssignLabels(ServiceCall call)
      {
          var corporation = await RequireCorporationSocialRole(call,CorporationRoles.Diplomat);
          var contactIds = CorporationBulkIds(call.Arg(0));
          var changes = await store.ChangeCorporationContactLabelsAsync(corporation.Id,contactIds,Number(call.Arg(1)),true,call.Cancellation);
          CorporationNotificationAdapter.OrganizationContactsUpdated(characterSessions,call,corporation.Id,false,
              changes);
          return PyNone.Instance;
      }

      [Method("RemoveLabels")]
      public async ValueTask<PyValue> RemoveLabels(ServiceCall call)
      {
          var corporation = await RequireCorporationSocialRole(call,CorporationRoles.Diplomat);
          var contactIds = CorporationBulkIds(call.Arg(0));
          var changes = await store.ChangeCorporationContactLabelsAsync(corporation.Id,contactIds,Number(call.Arg(1)),false,call.Cancellation);
          CorporationNotificationAdapter.OrganizationContactsUpdated(characterSessions,call,corporation.Id,false,
              changes);
          return PyNone.Instance;
      }

      private async ValueTask<PyValue> CorporationBulletins(ServiceCall call)
      {
          var corporation = await Current(call);
          return CorporationWire.BulletinsCRowset(corporation is null
              ? Array.Empty<CorporationBulletin>()
              : await store.CorporationBulletinsAsync(corporation.Id,call.Cancellation));
      }

      [Method("GetBulletins")]
      public ValueTask<PyValue> GetBulletins(ServiceCall call) => CorporationBulletins(call);

      [Method("GetBulletinEntries")]
      public ValueTask<PyValue> GetBulletinEntries(ServiceCall call) => CorporationBulletins(call);

      [Method("GetBulletin")]
      public async ValueTask<PyValue> GetBulletin(ServiceCall call)
      {
          var corporation = await Current(call);
          var bulletinId = PositiveId(call.Arg(0));
          var bulletin = corporation is null || bulletinId is null
              ? null
              : await store.CorporationBulletinAsync(corporation.Id,bulletinId.Value,call.Cancellation);
          return bulletin is null ? PyNone.Instance : CorporationWire.BulletinRow(bulletin);
      }

      private async ValueTask<PyValue> UpsertCorporationBulletin(ServiceCall call,long? bulletinId,PyValue title,PyValue body,PyValue editTime)
      {
          var corporation = await RequireCorporationSocialRole(call,CorporationRoles.ChatManager);
          var actor = call.Session.CharacterId!.Value;
          var createFiletime = Number(CorporationWire.Time(now()));
          var editFiletime = editTime is PyNone ? createFiletime : Number(editTime);
          if (editFiletime <= 0) editFiletime = createFiletime;
          var titleText = Text(title);
          var bodyText = Text(body);
          if (titleText.Length > 100 || bodyText.Length > 4_000)
              throw new CorporationError("CORPORATION_BULLETIN_LIMIT_EXCEEDED");
          long id;
          try
          {
              id = await store.AddCorporationBulletinAsync(corporation.Id,actor,titleText,bodyText,bulletinId,
                  createFiletime,editFiletime,call.Cancellation);
          }
          catch (CorporationError error) when (error.Code == "CORPORATION_BULLETIN_COUNT_EXCEEDED")
          {
              throw MachoErrors.ThrowUserError("CorpTooManyBulletins");
          }
          return CorporationMaskValue(id);
      }

      [Method("AddBulletin")]
      public ValueTask<PyValue> AddBulletin(ServiceCall call) =>
          UpsertCorporationBulletin(call,PositiveId(call.Kwarg("bulletinID") ?? call.Arg(2)),
              call.Arg(0),call.Arg(1),call.Kwarg("editDateTime") ?? call.Arg(3));

      [Method("UpdateBulletin")]
      public ValueTask<PyValue> UpdateBulletin(ServiceCall call) =>
          UpsertCorporationBulletin(call,PositiveId(call.Arg(0)),call.Arg(1),call.Arg(2),
              call.Args.Count > 3 ? call.Arg(3) : PyNone.Instance);

      [Method("DeleteBulletin")]
      public async ValueTask<PyValue> DeleteBulletin(ServiceCall call)
      {
          var corporation = await RequireCorporationSocialRole(call,CorporationRoles.ChatManager);
          var bulletinId = PositiveId(call.Arg(0));
          if (bulletinId is { } id)
              await store.DeleteCorporationBulletinAsync(corporation.Id,id,call.Cancellation);
          return PyNone.Instance;
      }

      [Method("UpdateBulletinOrder")]
      public async ValueTask<PyValue> UpdateBulletinOrder(ServiceCall call)
      {
          var corporation = await RequireCorporationSocialRole(call,CorporationRoles.ChatManager);
          await store.UpdateCorporationBulletinOrderAsync(corporation.Id,CorporationBulkIds(call.Arg(0)),call.Cancellation);
          return PyNone.Instance;
      }

      [Method("GetPendingAutoKicks")]
      public async ValueTask<PyValue> GetPendingAutoKicks(ServiceCall call)
      {
          if (await Current(call) is not { IsNpc: false } corp || !await CanAdminister(call))
              return new PyList([]);

          var pending = await store.PendingAutoKicksAsync(corp.Id, call.Cancellation);
          return new PyList([.. pending.Select(kick => (PyValue)Py.Tuple(
              CorporationWire.Id(kick.CharacterId), CorporationWire.Id(kick.RequestedBy)))]);
      }

      private bool MustWaitForDockOrLogoff(long target) =>
          characterSessions?.Of(target) is { DockedLocationId: null };

      [Method("PayoutDividend")]
      public async ValueTask<PyValue> PayoutDividend(ServiceCall call)
      {
          Corporation corporation;
          try
          {
              corporation = await RequireCorporationSocialRole(call, CorporationRoles.WalletTakeRole(1000));
          }
          catch (MachoWrappedException)
          {
              return PyNone.Instance;
          }
          decimal payoutAmount;
          try
          {
              payoutAmount = decimal.Round(DecimalValue(call.Arg(1)),2,MidpointRounding.AwayFromZero);
          }
          catch (OverflowException)
          {
              return PyNone.Instance;
          }
          if (payoutAmount <= 0)
              return PyNone.Instance;

          var payShareholders = call.Args.Count == 0 || Truth(call.Arg(0));
          var recipients = new List<(Eve.Wallet.WalletAccount Account,decimal Weight)>();
          if (payShareholders)
          {
              foreach (var holding in await store.ShareholdersAsync(corporation.Id,call.Cancellation))
              {
                  if (holding.Shares <= 0)
                      continue;
                  if (await characters.GetAsync(holding.ShareholderId,call.Cancellation) is not null)
                      recipients.Add((new Eve.Wallet.WalletAccount(holding.ShareholderId),holding.Shares));
                  else if (await store.GetAsync(holding.ShareholderId,call.Cancellation) is not null)
                      recipients.Add((new Eve.Wallet.WalletAccount(holding.ShareholderId,1000),holding.Shares));
              }
          }
          else
          {
              foreach (var member in await store.MembersAsync(corporation.Id,call.Cancellation))
                  recipients.Add((new Eve.Wallet.WalletAccount(member.CharacterId),1m));
          }

          var totalWeight = recipients.Sum(recipient => recipient.Weight);
          if (totalWeight <= 0)
              return PyNone.Instance;
          var remainingAmount = payoutAmount;
          var allocations = new List<Eve.Wallet.WalletAllocation>(recipients.Count);
          for (var index = 0; index < recipients.Count; index++)
          {
              var recipient = recipients[index];
              var amount = index == recipients.Count-1
                  ? remainingAmount
                  : decimal.Round(payoutAmount*(recipient.Weight/totalWeight),2,MidpointRounding.AwayFromZero);
              if (amount > remainingAmount)
                  amount = remainingAmount;
              remainingAmount -= amount;
              if (amount > 0)
                  allocations.Add(new Eve.Wallet.WalletAllocation(recipient.Account,amount));
          }

          var actor = call.Session.CharacterId ?? 0;
          var callId = Number(call.CallId);
          var operationKey = callId > 0
              ? $"corporation-dividend:{corporation.Id}:{actor}:{call.Session.SessionId}:{callId}"
              : Guid.NewGuid().ToString("N");
          try
          {
              await store.DistributeDividendAsync(corporation.Id,allocations,operationKey,call.Cancellation,isMembers: !payShareholders);
          }
          catch (Eve.Wallet.InsufficientFundsException error) when (error.AvailableBalance is decimal balance)
          {
              throw MachoErrors.ThrowUserError("NotEnoughMoney",
                  ("amount", new PyReal((double)payoutAmount)), ("balance", new PyReal((double)balance)));
          }
          catch (Exception error) when (error is Eve.Wallet.MoneyLimitException or
              Eve.Wallet.WalletNotFoundException or Eve.Wallet.WalletOperationConflictException)
          {
              throw new InvalidOperationException("Corporation dividend settlement failed.", error);
          }
          return PyNone.Instance;
      }

      private async ValueTask<PyValue> RecentCorporationKillmails(ServiceCall call,bool losses)
      {
          var corporation = await Current(call);
          if (corporation is null)
              return CorporationWire.KillmailCRowset([]);
          var requestedLimit = Number(call.Arg(0));
           if (requestedLimit < 0 || requestedLimit > MaxRecentCorporationKillmailPage)
               throw new CorporationError("CORPORATION_KILLMAIL_PAGE_LIMIT_EXCEEDED");
           var limit = (int)requestedLimit;
          var startKillId = call.Args.Count > 1 ? PositiveId(call.Arg(1)) : null;
          var records = readRecentCorporationKillmails is null
              ? Array.Empty<PyValue>()
              : await readRecentCorporationKillmails(corporation.Id,losses,limit,startKillId,call.Cancellation);
          return CorporationWire.KillmailCRowset(records);
      }

      [Method("GetRecentKills")]
      public ValueTask<PyValue> GetRecentKills(ServiceCall call) => RecentCorporationKillmails(call,false);

      [Method("GetRecentLosses")]
      public ValueTask<PyValue> GetRecentLosses(ServiceCall call) => RecentCorporationKillmails(call,true);

      private static (long? EnableAfter,long? DisableAfter) AggressionSettings(Corporation? corporation)
      {
          long? enableAfter = corporation?.IsNpc == true ? null : 0L;
          long? disableAfter = corporation?.IsNpc == true ? 0L : null;
          if (corporation?.Settings.ValueKind != System.Text.Json.JsonValueKind.Object ||
              !corporation.Settings.TryGetProperty("aggressionSettings",out var settings) ||
              settings.ValueKind != System.Text.Json.JsonValueKind.Object)
              return (enableAfter,disableAfter);
          return (
              AggressionFiletime(settings,"enableAfter",enableAfter),
              AggressionFiletime(settings,"disableAfter",disableAfter));
      }

      private static long? AggressionFiletime(System.Text.Json.JsonElement settings,string name,long? fallback)
      {
          if (!settings.TryGetProperty(name,out var value) || value.ValueKind == System.Text.Json.JsonValueKind.Null)
              return fallback;
          if (value.ValueKind == System.Text.Json.JsonValueKind.Number && value.TryGetInt64(out var number))
              return number;
          if (value.ValueKind == System.Text.Json.JsonValueKind.String &&
              long.TryParse(value.GetString(),System.Globalization.NumberStyles.Integer,
                  System.Globalization.CultureInfo.InvariantCulture,out number))
              return number;
          return fallback;
      }

      private static bool AggressionTimePassed(long? time,long nowFiletime) =>
          time is { } value && value > 0 && value <= nowFiletime;

      private static bool FriendlyFireLegalAt((long? EnableAfter,long? DisableAfter) settings,long nowFiletime)
      {
          var disablePast = AggressionTimePassed(settings.DisableAfter,nowFiletime);
          var enablePast = AggressionTimePassed(settings.EnableAfter,nowFiletime);
          if (disablePast && enablePast)
              return settings.DisableAfter < settings.EnableAfter;
          if (disablePast)
              return false;
          if (enablePast)
              return true;
          return true;
      }

      private static bool AggressionChangePending((long? EnableAfter,long? DisableAfter) settings,long nowFiletime) =>
          settings.EnableAfter is { } enable && enable > nowFiletime ||
          settings.DisableAfter is { } disable && disable > nowFiletime;

      private static PyValue AggressionSettingsPayload((long? EnableAfter,long? DisableAfter) settings) =>
          new PyObject(new PyStr("crimewatch.corp_aggression.settings.AggressionSettings"),Py.Dict(
              ("_enableAfter",settings.EnableAfter is { } enable ? new PyLong(enable) : PyNone.Instance),
              ("_disableAfter",settings.DisableAfter is { } disable ? new PyLong(disable) : PyNone.Instance)));

      [Method("GetAggressionSettings")]
      public async ValueTask<PyValue> GetAggressionSettings(ServiceCall call)
      {
          var corporation = await Current(call);
          return AggressionSettingsPayload(AggressionSettings(corporation));
      }

      public Func<Npgsql.NpgsqlConnection, Npgsql.NpgsqlTransaction, long, long, bool, long, CancellationToken, Task>?
          FriendlyFireTimerStartedAsync { get; init; }

      [Method("RegisterNewAggressionSettings")]
      public async ValueTask<PyValue> RegisterNewAggressionSettings(ServiceCall call)
      {
          if (call.Session.CharacterId is not { } actor || !await CanAdminister(call) ||
              await Current(call) is not { IsNpc:false,Deleted:false } corporation)
              throw CorporationAccessDenied();
          var desired = Truth(call.Arg(0));
          (long? EnableAfter, long? DisableAfter) updated = default;
          long nowFiletime = 0;
          await store.UpdateAggressionSettingsAsync(actor, corporation.Id, async (connection, transaction, before) =>
          {
              nowFiletime = Number(CorporationWire.Time(now()));
              var settings = AggressionSettings(before);
              var current = FriendlyFireLegalAt(settings, nowFiletime);
              updated = settings;
              var pending = AggressionChangePending(settings, nowFiletime);
              if ((!pending && current == desired) ||
                  (desired ? settings.EnableAfter : settings.DisableAfter) > nowFiletime)
                  return null;

              var finish = checked(nowFiletime + TimeSpan.TicksPerDay);
              // Keep the last effective timestamp while the opposite setting is pending.
              updated = desired ? (finish, settings.DisableAfter) : (settings.EnableAfter, finish);
              if (current != desired && FriendlyFireTimerStartedAsync is { } publish)
                  await publish(connection, transaction, corporation.Id, actor, desired, finish, call.Cancellation);
              else if (current == desired)
                  updated = desired ? (settings.EnableAfter, null) : (null, settings.DisableAfter);

              var json = System.Text.Json.JsonSerializer.Serialize(new
              {
                  aggressionSettings = new
                  {
                      enableAfter = updated.EnableAfter?.ToString(System.Globalization.CultureInfo.InvariantCulture),
                      disableAfter = updated.DisableAfter?.ToString(System.Globalization.CultureInfo.InvariantCulture)
                  }
              });
              return (json, current);
          }, call.Cancellation);
          CorporationNotificationAdapter.CorporationChanged(characterSessions,call,corporation.Id,"friendlyFire",
              new PyInt(corporation.FriendlyFire ? 1 : 0),new PyInt(FriendlyFireLegalAt(updated,nowFiletime) ? 1 : 0));
          var payload = AggressionSettingsPayload(updated);
          if (characterSessions is not null)
          {
              var notice = new ClientNotification.Prepared("OnCorpAggressionSettingsChange", "corpid", payload);
              foreach (var session in characterSessions.OfCorporation(corporation.Id))
                  session.SendNotification(notice);
          }
          return payload;
      }

      [Method("CharGetAllyBaseCost")]
      public async ValueTask<PyValue> CharGetAllyBaseCost(ServiceCall call)
      {
          var characterId = call.Session.CharacterId ?? 0;
          if (characterId <= 0)
              return new PyInt(10_000_000);
          var cost = readCharacterAllyBaseCost is null
              ? 10_000_000L
              : await readCharacterAllyBaseCost(characterId,call.Cancellation);
          return new PyInt(Math.Max(0,cost));
      }

      [Method("DeclareWarAgainst")]
      public async ValueTask<PyValue> DeclareWarAgainst(ServiceCall call)
      {
          var corporation = await Current(call);
          var actor = call.Session.CharacterId ?? 0;
          var againstId = PositiveId(call.Arg(0));
          if (corporation is not { IsNpc:false,Deleted:false } || actor <= 0 ||
              againstId is null || againstId.Value == corporation.Id)
              return PyNone.Instance;
          if (!await CanAdminister(call))
              throw CorporationAccessDenied();
          if (declareWar is null)
              throw new CorporationError("WAR_DECLARATION_UNAVAILABLE");
          var declaredAt = Number(CorporationWire.Time(now()));
          var startedAt = checked(declaredAt+864_000_000_000L);
          var dueAt = checked(declaredAt+6_048_000_000_000L);
          var warHqId = PositiveId(call.Arg(1));
          if (warHqId is not { } hqId || validateWarHQ is null ||
              !await validateWarHQ(call, corporation.Id, hqId, call.Cancellation))
              throw new CorporationError("WAR_HEADQUARTERS_INVALID");
          var callId = Number(call.CallId);
          var operationKey = callId > 0
              ? $"corporation-war:{corporation.Id}:{actor}:{call.Session.SessionId}:{callId}"
              : Guid.NewGuid().ToString("N");
          CorpWarDeclarationResult result;
          try
          {
              result = await declareWar(new CorpWarDeclarationRequest(
                  corporation.Id,actor,againstId.Value,warHqId,declaredAt,startedAt,dueAt,4,CorporationStore.WarDeclarationFeeIsk,1_000_125,operationKey),
                  call.Cancellation);
          }
          catch (Eve.Wallet.InsufficientFundsException error)
          {
              throw CorporationWire.WarDeclarationFundsError(corporation, error);
          }
          if (result.DueFiletime > 0)
          {
              declaredAt = result.DueFiletime - 6_048_000_000_000L;
              startedAt = declaredAt + 864_000_000_000L;
          }
          var warRecord = WarRegistryService.DeclarationPayload(result.WarId, corporation.Id, againstId.Value,
              hqId, declaredAt, startedAt, result.BillId);
          if (!result.Replayed) CorporationNotificationAdapter.WarChanged(characterSessions,call,corporation.Id,againstId.Value,warRecord);
          return warRecord;
      }
}

[Service("corpRecProxy")]
public sealed partial class CorpRecruitmentProxyService(
    CorporationStore store,PgCharacterStore characters,Func<long> now,CharacterSessions? sessions = null)
{
    private const int MaxRecruiterIds = 100;
    private const int MaxTitleLength = 40;
    private const int MaxDescriptionLength = 1000;
    private const int MaxAdDurationDays = 28;
    private const long FileTimeTicksPerDay = 864_000_000_000L;

    [Method("MachoResolveObject")]
    public PyValue MachoResolveObject(ServiceCall call) => new PyInt(MachoMessage.ProxyNodeId);

    [Method("MachoBindObject")]
    public async ValueTask<PyValue> MachoBindObject(ServiceCall call)
    {
        var oid = Py.Tuple(new PyStr($"N={MachoMessage.ProxyNodeId}:{BoundObjectIds.Next()}"),CorporationWire.Time(now()));
        PyValue result = PyNone.Instance;
        if (call.Arg(1) is PyTuple { Items.Count:>0 } nested)
            result = await ((IService)this).CallAsync(new ServiceCall
            {
                Method=Text(nested.Items[0],100),
                Args=nested.Items.Count>1 ? Items(nested.Items[1]) : [],
                Kwargs=nested.Items.Count>2 ? nested.Items[2] : PyNone.Instance,
                Session=call.Session,
                CallId=call.CallId,
                Cancellation=call.Cancellation
            });
        return Py.Tuple(new PySubStruct(new PySubStream(oid)),result);
    }

    [Method("GetRecruitmentAdsForCorporation")]
    public async ValueTask<PyValue> GetRecruitmentAdsForCorporation(ServiceCall call)
    {
        if (call.Session.CharacterId is not { } actor ||
            await characters.GetAsync(actor,call.Cancellation) is not { } character ||
            await store.GetAsync(character.CorporationId,call.Cancellation) is not { } corporation)
            return new PyList([]);
        return await AdsForCorporation(corporation,call.Cancellation);
    }

    [Method("GetRecruitmentAdsByCorpID")]
    public async ValueTask<PyValue> GetRecruitmentAdsByCorpID(ServiceCall call)
    {
        var corporationId = Number(call.Arg(0));
        if (corporationId <= 0 || await store.GetAsync(corporationId,call.Cancellation) is not { } corporation)
            return new PyList([]);
        return await AdsForCorporation(corporation,call.Cancellation);
    }

    [Method("GetRecruiters")]
    public async ValueTask<PyValue> GetRecruiters(ServiceCall call)
    {
        if (call.Session.CharacterId is not { } actor ||
            await characters.GetAsync(actor,call.Cancellation) is null)
            return new PyList([]);
        var recruiters = await store.PublicRecruitersAsync(Number(call.Arg(0)),call.Cancellation);
        return new PyList([.. recruiters.Select(id => CorporationWire.Id(id))]);
    }

    [Method("GetRecruitmentAd")]
    public async ValueTask<PyValue> GetRecruitmentAd(ServiceCall call)
    {
        var corporationId = Number(call.Arg(0));
        var adId = Number(call.Arg(1));
        if (corporationId <= 0 || adId <= 0 ||
            await store.GetAsync(corporationId,call.Cancellation) is not { } corporation ||
            await store.RecruitmentAdAsync(corporationId,adId,call.Cancellation) is not { } ad)
            return PyNone.Instance;
        var count = await store.MemberCountAsync(corporationId,call.Cancellation);
        return CorporationWire.RecruitmentAdRow(ad,corporation.AllianceId,count);
    }

    [Method("SearchCorpAds")]
    public async ValueTask<PyValue> SearchCorpAds(ServiceCall call)
    {
        var ads = await store.RecruitmentAdsAsync(token:call.Cancellation);
        if (ads.Count == 0)
            return new PyList([]);
        var corporationIds = ads.Select(ad => ad.CorporationId).Distinct().ToArray();
        var corporations = (await store.GetManyAsync(corporationIds,call.Cancellation))
            .ToDictionary(corporation => corporation.Id);
        var memberCounts = await store.MemberCountsAsync(corporationIds,call.Cancellation);
        var nowFiletime = Number(CorporationWire.Time(now()));
        var typeMask = Number(call.Arg(0));
        var langMask = Number(call.Arg(1));
        var excludeAlliances = Truth(call.Arg(2));
        var excludeFriendlyFire = Truth(call.Arg(3));
        var spRestriction = Number(call.Arg(4));
        var minMembers = Number(call.Arg(5));
        var maxMembers = Number(call.Arg(6));
        var maxIskTaxRate = DecimalLimit(call.Arg(7));
        var maxLpTaxRate = DecimalLimit(call.Arg(8));
        var searchTimeMask = Number(call.Arg(9));
        var otherMask = Number(call.Arg(10));
        var rows = new List<PyValue>();

        foreach (var ad in ads)
        {
            if (ad.ExpiryFiletime <= nowFiletime ||
                !corporations.TryGetValue(ad.CorporationId,out var corporation))
                continue;
            var memberCount = memberCounts.GetValueOrDefault(ad.CorporationId);
            if (typeMask > 0 && (ad.TypeMask & typeMask) == 0 ||
                langMask > 0 && (ad.LangMask & langMask) == 0 ||
                excludeAlliances && corporation.AllianceId is > 0 ||
                excludeFriendlyFire && corporation.FriendlyFire ||
                spRestriction > 0 && ad.MinSP > spRestriction ||
                minMembers > 0 && memberCount < minMembers ||
                maxMembers > 0 && memberCount > maxMembers ||
                maxIskTaxRate is >= 0 && corporation.TaxRate > maxIskTaxRate ||
                maxLpTaxRate is >= 0 && corporation.LoyaltyPointTaxRate > maxLpTaxRate ||
                searchTimeMask > 0 && ad.HourMask1 > 0 && (ad.HourMask1 & searchTimeMask) == 0 ||
                otherMask > 0 && (ad.OtherMask & otherMask) == 0)
                continue;
            rows.Add(Py.Tuple(PyNone.Instance, CorporationWire.RecruitmentAdRow(ad,corporation.AllianceId,memberCount)));
        }
        return new PyList(rows);
    }

    [Method("CreateRecruitmentAd")]
    public async ValueTask<PyValue> CreateRecruitmentAd(ServiceCall call)
    {
        if (call.Session.CharacterId is not { } actor ||
            await characters.GetAsync(actor,call.Cancellation) is not { } character ||
            await store.GetAsync(character.CorporationId,call.Cancellation) is not { } corporation)
            throw new CorporationError("CORPORATION_ACCESS_DENIED");

        var days = call.Arg(0) is PyNone ? 1 : Number(call.Arg(0));
        if (days is <= 0 or > MaxAdDurationDays)
            throw new CorporationError("CORPORATION_INVALID_RECRUITMENT_DURATION");
        var typeMask = Number(call.Arg(1));
        var langMask = Number(call.Arg(2));
        var description = Text(call.Arg(3),MaxDescriptionLength);
        var recruiters = RecruiterIds(call.Arg(4));
        var title = Text(call.Arg(5),MaxTitleLength);
        var hourMask = Number(call.Arg(6));
        var minSP = Number(call.Arg(7));
        var otherMask = Number(call.Arg(8));
        var createFiletime = Number(CorporationWire.Time(now()));
        long expiryFiletime;
        try { expiryFiletime = checked(createFiletime + checked(days*FileTimeTicksPerDay)); }
        catch (OverflowException) { throw new CorporationError("CORPORATION_INVALID_RECRUITMENT_DURATION"); }

        var callId = Number(call.CallId);
        var requestKey = callId > 0 ? $"corp-recruitment:{corporation.Id}:{actor}:{call.Session.SessionId}:{callId}" : null;
        var fingerprint = requestKey is null ? null : System.Text.Json.JsonSerializer.Serialize(new
        {
            CorporationId=corporation.Id,Actor=actor,Days=days,TypeMask=typeMask,LangMask=langMask,
            Description=description,Recruiters=recruiters,Title=title,HourMask=hourMask,MinSP=minSP,OtherMask=otherMask
        });
        var adId = await store.CreateRecruitmentAdAsync(corporation.Id,actor,0,typeMask,langMask,description,title,
            createFiletime,expiryFiletime,hourMask,minSP,otherMask,recruiters,requestKey,fingerprint,call.Cancellation);
        CorporationNotificationAdapter.RecruitmentAdChanged(sessions,call);
        return new PyInt(adId);
    }

    [Method("UpdateRecruitmentAd")]
    public async ValueTask<PyValue> UpdateRecruitmentAd(ServiceCall call)
    {
        if (call.Session.CharacterId is not { } actor ||
            await characters.GetAsync(actor,call.Cancellation) is not { } character)
            throw new CorporationError("CORPORATION_ACCESS_DENIED");
        var corporationId = character.CorporationId;
        var adId = Number(call.Arg(0));
        var ad = await store.RecruitmentAdAsync(corporationId,adId,call.Cancellation);
        if (ad is null)
            return PyNone.Instance;
        var addedDays = Number(call.Arg(6));
        var nowFiletime = Number(CorporationWire.Time(now()));
        if (addedDays < 0)
            throw new CorporationError("CORPORATION_INVALID_RECRUITMENT_DURATION");
        long projectedExpiry;
        try
        {
            projectedExpiry = checked(Math.Max(ad.ExpiryFiletime,nowFiletime) +
                checked(addedDays * FileTimeTicksPerDay));
            if (projectedExpiry > checked(nowFiletime + MaxAdDurationDays * FileTimeTicksPerDay))
                throw new CorporationError("CORPORATION_INVALID_RECRUITMENT_DURATION");
        }
        catch (OverflowException)
        {
            throw new CorporationError("CORPORATION_INVALID_RECRUITMENT_DURATION");
        }
        var changed = await store.UpdateRecruitmentAdAsync(corporationId,actor,adId,
            OptionalNumber(call.Arg(1),ad.TypeMask),OptionalNumber(call.Arg(2),ad.LangMask),
            call.Arg(3) is PyNone ? ad.Description : Text(call.Arg(3),MaxDescriptionLength),
            call.Arg(5) is PyNone ? ad.Title : Text(call.Arg(5),MaxTitleLength),
            OptionalNumber(call.Arg(7),ad.HourMask1),OptionalNumber(call.Kwarg("minSP") ?? call.Arg(8),ad.MinSP),
            OptionalNumber(call.Kwarg("otherMask") ?? call.Arg(9),ad.OtherMask),addedDays,nowFiletime,
            call.Arg(4) is PyNone ? ad.Recruiters : RecruiterIds(call.Arg(4)),call.Cancellation);
        if (changed)
            CorporationNotificationAdapter.RecruitmentAdChanged(sessions,call);
        return PyNone.Instance;
    }

    [Method("DeleteRecruitmentAd")]
    public async ValueTask<PyValue> DeleteRecruitmentAd(ServiceCall call)
    {
        if (call.Session.CharacterId is not { } actor ||
            await characters.GetAsync(actor,call.Cancellation) is not { } character)
            throw new CorporationError("CORPORATION_ACCESS_DENIED");
        if (await store.DeleteRecruitmentAdAsync(character.CorporationId,actor,Number(call.Arg(0)),call.Cancellation))
            CorporationNotificationAdapter.RecruitmentAdChanged(sessions,call);
        return PyNone.Instance;
    }

    private async Task<PyValue> AdsForCorporation(Corporation corporation,CancellationToken token)
    {
        var ads = await store.RecruitmentAdsAsync(corporation.Id,token);
        var memberCount = await store.MemberCountAsync(corporation.Id,token);
        return new PyList(ads.Select(ad => (PyValue)CorporationWire.RecruitmentAdRow(ad,corporation.AllianceId,memberCount)).ToArray());
    }

    private static long[] RecruiterIds(PyValue value)
    {
        var requested = Items(value);
        if (requested.Count > MaxRecruiterIds)
            throw new CorporationError("CORPORATION_BULK_LIMIT_EXCEEDED");
        var ids = requested.Select(Number).ToArray();
        if (ids.Any(id => id <= 0) || ids.Distinct().Count() != ids.Length)
            throw new CorporationError("CORPORATION_INVALID_RECRUITER");
        return ids;
    }

    private static long OptionalNumber(PyValue value,long fallback) => value is PyNone ? fallback : Number(value);

    private static decimal? DecimalLimit(PyValue value) => value switch
    {
        PyInt number => number.Value,
        PyLong number => number.Value,
        PyReal number when double.IsFinite(number.Value) => (decimal)number.Value,
        PyStr text when decimal.TryParse(text.Value,System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture,out var result) => result,
        _ => null
    };

    private static long Number(PyValue value) => value switch
    {
        PyInt number => number.Value,
        PyLong number => number.Value,
        PyReal number when double.IsFinite(number.Value) => (long)Math.Truncate(number.Value),
        PyTuple { Items.Count: >0 } tuple => Number(tuple.Items[0]),
        _ => 0
    };

    private static string Text(PyValue value,int maxLength)
    {
        var text = JsSemantics.StringValue(value) ?? "";
        if (text.Length > maxLength)
            throw new CorporationError("CORPORATION_INVALID_RECRUITMENT_AD");
        return text;
    }

    private static bool Truth(PyValue value) => value switch
    {
        PyBool boolean => boolean == PyBool.True,
        PyNone => false,
        PyInt integer => integer.Value != 0,
        PyLong integer => integer.Value != 0,
        PyReal real => real.Value != 0,
        var text when Eve.Macho.JsSemantics.StringValue(text) is not null => Eve.Macho.JsSemantics.StringValue(text)!.Length != 0,
        _ => true
    };

    private static IReadOnlyList<PyValue> Items(PyValue value) => value switch
    {
        PyTuple tuple => tuple.Items,
        PyList list => list.Items,
        PyPackedRow row => row.Values,
        _ => []
    };
}
