using System.Text.Json.Nodes;
using Eve.Characters;
using Eve.Corporations;
using Eve.Macho;
using Eve.Marshal;
using Eve.Relations;
using Eve.Services;
using Eve.Wallet;

namespace Eve.Services.Corporations;

/// <summary>
/// The client's <c>warRegistry</c>: wars and pending negotiations read from authoritative relations and persistent corporation state.
/// </summary>
[Service("warRegistry")]
public sealed partial class WarRegistryService(
    Npgsql.NpgsqlDataSource source,
    RelationStore relations,
    WarNegotiationStore negotiations,
    WalletTransactions wallets,
    CharacterSessions? sessions,
    Func<long> nowMs,
    Func<long, long, CancellationToken, Task<bool>>? canManageWarAsync = null,
    Func<long, CancellationToken, ValueTask<long?>>? resolveWalletOwnerAsync = null,
    Func<long, CancellationToken, ValueTask<long>>? readCharacterAllyBaseCostAsync = null,
    Func<IReadOnlyList<long>, long, int, JsonObject, string, CancellationToken, Task>? notifyWarOwnersAsync = null,
    Func<long, CancellationToken, ValueTask<bool>>? isAllianceAsync = null,
    StaffActionAudit? staffAudit = null)
{
    private const string WarKind = "war";

    public Func<long, long, int, CancellationToken, ValueTask<(string Owner, string Division)>>? DescribePaymentAsync { get; init; }

    public static async Task ValidateDeclarationAsync(RelationStore relations, WarNegotiationStore negotiations,
        Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction transaction, long ownerId, long otherOwnerId,
        long declaredAt, CancellationToken token)
    {
        var existing = await relations.GetAsync(WarKind, ownerId, otherOwnerId, connection, transaction,
            token, forUpdate: true);
        if (await negotiations.HasPeaceTreatyAsync(connection, transaction, ownerId, otherOwnerId, declaredAt, token))
            throw MachoErrors.ThrowUserError("CustomInfo", ("info", new PyStr("A peace treaty is still in effect.")));

        if (existing is null) return;
        var now = UnixMsFromFileTime(declaredAt);
        var attrs = existing.Attrs<System.Text.Json.JsonElement>();
        if (!(existing.UntilMs <= now || WarRelationTimes.ReadUnixMs(attrs, "timeFinished") <= now))
            throw new CorporationError("WAR_ALREADY_DECLARED");
        await relations.EndAsync(connection, transaction, WarKind, ownerId, otherOwnerId, "finished", token);
    }

    /// <summary><c>MachoBindObject((allianceOrCorpID, isMaster), (method, args, kwargs))</c>: binds, then makes the nested call.</summary>
    [Method("MachoResolveObject")]
    public PyValue MachoResolveObject(ServiceCall call) => new PyInt(MachoMessage.ProxyNodeId);

    [Method("MachoBindObject")]
    public async ValueTask<PyValue> MachoBindObject(ServiceCall call)
    {
        var oid = $"N={MachoMessage.ProxyNodeId}:{BoundObjectIds.Next()}";
        var bound = new PySubStruct(new PySubStream(Py.Tuple(new PyStr(oid), new PyLong(Py.FileTimeFromUnixMs(nowMs())))));
        PyValue result = PyNone.Instance;
        if (call.Arg(1) is PyTuple { Items.Count: > 0 } nested && Eve.Macho.JsSemantics.StringValue(nested.Items[0]) is { } method)
        {
            result = await ((IService)this).CallAsync(new ServiceCall
            {
                Method = method,
                Args = [.. ArgsOf(nested.Items.Count > 1 ? nested.Items[1] : PyNone.Instance)],
                Kwargs = nested.Items.Count > 2 ? nested.Items[2] : PyNone.Instance,
                Session = call.Session,
                CallId = call.CallId,
                BoundObjectId = oid,
                Cancellation = call.Cancellation,
            });
        }
        return Py.Tuple(bound, result);
    }

    /// <summary>The reference's answer: the registry is the local one, so the moniker is the master's (<c>eveMoniker.py:197</c>).</summary>
    [Method("IsAllianceOrCorpLocal")]
    public PyValue IsAllianceOrCorpLocal(ServiceCall call) => new PyInt(1);

    [Method("GetWars")]
    public async ValueTask<PyValue> GetWars(ServiceCall call)
    {
        var given = Integral(call.Arg(0)) ?? 0;
        var owner = given > 0 ? given : EntityOf(call.Session);
        var wars = await WarsAsync(call.Cancellation);
        var entries = wars.Where(war => WarsInfoMgrService.Owns(war, owner))
            .OrderBy(war => war.WarId)
            .Select(war => new KeyValuePair<PyValue, PyValue>(InventoryWire.Id(war.WarId), Payload(war)));
        return new PyDict([.. entries]);
    }

    /// <summary>
    /// <c>SetOpenForAllies(warID, state)</c>: the defender (the entity the war is against) opens or closes its war for allies. Another
    /// entity's war is left as it is, as the reference answers.
    /// </summary>
    [Method("SetOpenForAllies")]
    public async ValueTask<PyValue> SetOpenForAllies(ServiceCall call)
    {
        var warId = Integral(call.Arg(0)) ?? 0;
        var state = call.Arg(1);
        if (state is not PyBool && Integral(state) is not (0 or 1))
            return PyNone.Instance;
        var open = Truthy(state);
        var entity = EntityOf(call.Session);
        await RequireWarDirectorAsync(call, entity);
        await ChangeWarAsync(warId, war => war.AgainstId == entity && !war.Mutual && war.Retracted is null,
            (attrs, _) => attrs["openForAllies"] = open ? 1 : 0, null, call.Cancellation);
        return PyNone.Instance;
    }

    /// <summary>
    /// <c>RetractMutualWar(warID)</c>: a mutual war ends now when the entity is one of its two sides. Any other war is left as it is.
    /// </summary>
    [Method("RetractMutualWar")]
    public async ValueTask<PyValue> RetractMutualWar(ServiceCall call)
    {
        var warId = Integral(call.Arg(0)) ?? 0;
        var entity = EntityOf(call.Session);
        await RequireWarDirectorAsync(call, entity);
        var now = nowMs();
        await ChangeWarAsync(warId, war => war.Mutual && (war.DeclaredById == entity || war.AgainstId == entity),
            (attrs, _) =>
            {
                attrs["retracted"] = Py.FileTimeFromUnixMs(now).ToString(System.Globalization.CultureInfo.InvariantCulture);
                attrs["timeFinished"] = Py.FileTimeFromUnixMs(now).ToString(System.Globalization.CultureInfo.InvariantCulture);
                attrs["reasonEnded"] = 6; // evewar.const.ENDED_RETRACTED
                attrs["retractedBy"] = entity;
                attrs["retractedByCharacterID"] = call.Session.CharacterId;
            }, now, call.Cancellation);
        return PyNone.Instance;
    }

    /// <summary>
    /// Applies a change to one war when it passes <paramref name="allowed"/>, in one transaction under the war's row lock. The war is ended
    /// when <paramref name="endAtMs"/> is given. The change is announced to the war's sides after it commits.
    /// </summary>
    private async Task ChangeWarAsync(long warId, Func<WarsInfoMgrService.WarRecord, bool> allowed, Action<JsonObject, WarsInfoMgrService.WarRecord> change, long? endAtMs, CancellationToken token)
    {
        var war = (await WarsAsync(token)).FirstOrDefault(candidate => candidate.WarId == warId);
        if (war is null || !allowed(war)) return;
        await using var connection = await source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        var current = await relations.GetAsync(WarKind, war.DeclaredById, war.AgainstId, connection, transaction, token, forUpdate: true);
        if (current is null || current.Id != warId) return;
        var attrs = (JsonNode.Parse(string.IsNullOrWhiteSpace(current.AttrsJson) ? "{}" : current.AttrsJson) as JsonObject) ?? new JsonObject();
        var currentWar = WarsInfoMgrService.Record(current, []);
        if (!allowed(currentWar) || currentWar.TimeFinished is not null ||
            (endAtMs.HasValue && (currentWar.Retracted is not null || current.UntilMs <= endAtMs))) return;
        change(attrs, currentWar);
        await relations.SetAsync(connection, transaction, WarKind, current.Subject, current.Object, current.Value,
            endAtMs.HasValue ? "mutual retracted" : null, attrs, endAtMs ?? current.UntilMs, token);
        await transaction.CommitAsync(token);
        var updated = await WarsAsync(token);
        var after = updated.FirstOrDefault(candidate => candidate.WarId == warId);
        if (after is not null) CorporationNotificationAdapter.WarChangedBackground(sessions, after.DeclaredById, after.AgainstId, Payload(after));
    }

    private async Task RequireWarDirectorAsync(ServiceCall call, long ownerId)
    {
        var characterId = call.Session.CharacterId ?? 0;
        if (characterId <= 0 || ownerId <= 0 || canManageWarAsync is not { } canManage ||
            !await canManage(characterId, ownerId, call.Cancellation))
            throw MachoErrors.ThrowUserError("CrpAccessDenied",
                ("reason", Py.Tuple(new PyInt(101), new PyStr("UI/Corporations/AccessRestrictions/NotDirector"))));
    }

    private async Task<IReadOnlyList<WarsInfoMgrService.WarRecord>> WarsAsync(CancellationToken token) => await WarsInfoMgrService.ReadWarsAsync(relations, token);

    public static async Task NotifyAllyExpiredAsync(RelationStore relations, CharacterSessions sessions, long warId,
        long expiredAlly, CancellationToken token)
    {
        if (await WarsInfoMgrService.ReadWarAsync(relations, warId, token) is { } war)
            CorporationNotificationAdapter.WarChangedBackground(sessions, war.DeclaredById, war.AgainstId, Payload(war), [expiredAlly]);
    }

    public static async Task<(PyValue War, PyValue Allies, long AttackerId, long DefenderId, long[] DefenderAllyIds)?> ReadReportWarAsync(
        RelationStore relations, long warId, CancellationToken token)
    {
        var war = await WarsInfoMgrService.ReadWarAsync(relations, warId, token);
        if (war is null)
            return null;

        return (Payload(war), AlliesPayload(war), war.DeclaredById, war.AgainstId, [.. war.Allies.Select(ally => ally.AllyId)]);
    }

    internal static PyValue DeclarationPayload(long warId, long declaredById, long againstId, long warHqId,
        long declaredAt, long startedAt, long billId) =>
        Payload(new WarsInfoMgrService.WarRecord(warId, declaredById, againstId, declaredAt, startedAt,
            null, null, null, billId, false, false, null, warHqId, warHqId, 0, 0, 0, [], false));

    internal static PyValue Payload(WarsInfoMgrService.WarRecord war) => Py.KeyVal(
        ("warID", InventoryWire.Id(war.WarId)),
        ("declaredByID", InventoryWire.Id(war.DeclaredById)),
        ("againstID", InventoryWire.Id(war.AgainstId)),
        ("warHQID", OptionalId(war.WarHqId)),
        ("warHQ", OptionalId(war.WarHqId ?? war.WarHq)),
        ("timeDeclared", new PyLong(war.TimeDeclared)),
        ("timeStarted", new PyLong(war.TimeStarted)),
        ("timeFinished", OptionalTime(war.TimeFinished)),
        ("retracted", OptionalTime(war.Retracted)),
        ("retractedBy", OptionalId(war.RetractedBy)),
        ("billID", OptionalId(war.BillId)),
        ("mutual", new PyInt(war.Mutual ? 1 : 0)),
        ("fightingLegalNotified", new PyInt(war.FightingLegalNotified ? 1 : 0)),
        ("openForAllies", new PyInt(war.OpenForAllies ? 1 : 0)),
        ("createdFromWarID", OptionalId(war.CreatedFromWarId)),
        ("canBeRetracted", new PyInt(war.TimeFinished is null && war.Retracted is null ? 1 : 0)),
        ("noOfAllies", new PyInt(war.Allies.Count)),
        ("reasonEnded", new PyInt(war.ReasonEnded)),
        ("reasonStarted", new PyInt(war.ReasonStarted)),
        ("reward", Py.Number(war.Reward)),
        ("allies", AlliesPayload(war)));

    private static PyDict AlliesPayload(WarsInfoMgrService.WarRecord war) =>
        new([.. war.Allies.Select(ally => new KeyValuePair<PyValue, PyValue>(InventoryWire.Id(ally.AllyId), Py.KeyVal(
            ("allyID", InventoryWire.Id(ally.AllyId)),
            ("timeStarted", new PyLong(ally.TimeStarted)),
            ("timeFinished", OptionalTime(ally.TimeFinished)))))]);

    private static PyValue OptionalId(long? id) => id is > 0 ? InventoryWire.Id(id.Value) : PyNone.Instance;

    private static PyValue OptionalTime(long? filetime) => filetime is { } value ? new PyLong(value) : PyNone.Instance;

    private static long EntityOf(ClientSession session)
    {
        var alliance = session.GetInt("allianceid") ?? 0;
        return alliance > 0 ? alliance : session.GetInt("corpid") ?? 0;
    }

    private static long? Integral(PyValue value) => value switch
    {
        PyInt number => number.Value,
        PyLong number => number.Value,
        _ => null,
    };

    private static bool Truthy(PyValue value) => JsSemantics.Truthy(value);

    private static IEnumerable<PyValue> ArgsOf(PyValue value) => value switch
    {
        PyList list => list.Items,
        PyTuple tuple => tuple.Items,
        _ => [],
    };
}
