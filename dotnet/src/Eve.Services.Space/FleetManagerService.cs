using Eve.Macho;
using Eve.Marshal;
using Eve.Space;

namespace Eve.Services.Space;

[Service("fleetMgr")]
public sealed partial class FleetManagerService(
    FleetStore store,
    Func<long, ClientSession?>? sessionOf = null,
    Func<ClientSession, ClientSession, bool>? sameBubble = null,
    Func<long>? nowUnixMs = null,
    FleetBroadcastRateLimiter? broadcastRateLimiter = null,
    Func<ClientSession, CancellationToken, Task<Func<ClientSession, bool>>>? bubbleRecipients = null)
{
    private const string WatchlistSessionKey = "fleetWatchlist";
    private const int MaxWatchlistInputIds = 500;
    private readonly Func<long> _nowUnixMs = nowUnixMs ?? (static () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    private readonly FleetBroadcastRateLimiter _broadcastRateLimiter = broadcastRateLimiter ?? new();

    public CharacterSessions? OnlineCharacters { get; init; }

    [Method("ForceLeaveFleet")]
    public async ValueTask<PyValue> ForceLeaveFleet(ServiceCall call)
    {
        var characterId = CharacterId(call.Session);
        if (characterId <= 0) return PyNone.Instance;

        var sessionFleetId = call.Session.GetInt("fleetid");
        if (await store.FleetIdForCharacterAsync(characterId, call.Cancellation) is not { } fleetId)
        {
            if (call.Session.GetInt("fleetid") == sessionFleetId)
                ClearSession(call.Session);
            return PyBool.True;
        }

        if (await store.LeaveWithChangesAsync(fleetId, characterId, call.Cancellation) is not { } departure)
            return PyNone.Instance;
        if (departure.After.Count == 0)
        {
            PublishDisband(fleetId, departure, call.Session, sessionOf, OnlineCharacters);
            return PyNone.Instance;
        }
        ClearSession(call.Session);
        PublishMemberChanges(call.Session, fleetId, departure.Before, departure.After);
        return PyBool.True;
    }

    [Method("AddToWatchlist")]
    public async ValueTask<PyValue> AddToWatchlist(ServiceCall call)
    {
        var context = await ContextAsync(call);
        if (context is null) throw MachoErrors.ThrowUserError("FleetNotInFleet");
        var (fleetId, snapshot, _) = context.Value;
        var members = snapshot.Members.Select(member => member.CharacterId).ToHashSet();
        var added = Ids(call.Arg(0));
        var watchlist = call.Args.Count >= 2 && call.Arg(1) is PyNone ? [] :
            Ids(call.Arg(1)).Concat(added).Where(members.Contains).Distinct().Take(100).ToArray();
        SetWatchlist(call.Session, WatchlistSessionKey, watchlist);
        return PyBool.True;
    }

    [Method("RemoveFromWatchlist")]
    public async ValueTask<PyValue> RemoveFromWatchlist(ServiceCall call)
    {
        var context = await ContextAsync(call);
        if (context is null) throw MachoErrors.ThrowUserError("FleetNotInFleet");
        var (fleetId, snapshot, _) = context.Value;
        var members = snapshot.Members.Select(member => member.CharacterId).ToHashSet();
        var removed = WatchlistId(call.Arg(0));
        var remaining = call.Args.Count >= 2 && call.Arg(1) is PyNone ? [] :
            Ids(call.Arg(1)).Where(id => id != removed && members.Contains(id)).Distinct().Take(100).ToArray();
        SetWatchlist(call.Session, WatchlistSessionKey, remaining);
        return PyBool.True;
    }

    [Method("RegisterForDamageUpdates")]
    public async ValueTask<PyValue> RegisterForDamageUpdates(ServiceCall call)
    {
        if (call.Args.Count != 1)
            throw MachoErrors.ThrowUserError("FleetError");
        var ids = call.Arg(0) is PyNone ? Array.Empty<long>() : Ids(call.Arg(0));
        if (ids.Count == 0)
        {
            SetWatchlist(call.Session, WatchlistSessionKey, []);
            return PyBool.True;
        }

        var context = await ContextAsync(call);
        if (context is null) throw MachoErrors.ThrowUserError("FleetNotInFleet");
        var (_, snapshot, _) = context.Value;
        var members = snapshot.Members.Select(member => member.CharacterId).ToHashSet();
        var watchlist = ids.Where(members.Contains).Distinct().Take(100).ToArray();
        SetWatchlist(call.Session, WatchlistSessionKey, watchlist);
        return PyBool.True;
    }

    [Method("BroadcastToBubble")]
    public async ValueTask<PyValue> BroadcastToBubble(ServiceCall call)
    {
        await BroadcastAsync(call, systemOnly: false);
        return PyNone.Instance;
    }

    [Method("BroadcastToSystem")]
    public async ValueTask<PyValue> BroadcastToSystem(ServiceCall call)
    {
        await BroadcastAsync(call, systemOnly: true);
        return PyNone.Instance;
    }

    private async Task BroadcastAsync(ServiceCall call, bool systemOnly)
    {
        var context = await ContextAsync(call);
        if (context is null) return;
        var (fleetId, snapshot, sender) = context.Value;
        var name = WireRead.Text(call.Arg(0));
        var scope = Number(call.Arg(1));
        if (!FleetBroadcasts.Names.Contains(name) || scope is not (1 or 2 or 3)) return;
        if (!_broadcastRateLimiter.TryAccept(fleetId, sender.CharacterId, name, _nowUnixMs())) return;
        var senderSystem = SystemId(call.Session);
        if (senderSystem is null) return;
        var senderIsInSpace = call.Session.GetInt("stationid") is null;
        if (!senderIsInSpace && !systemOnly) return;

        var itemId = Number(call.Arg(2));
        var typeId = Number(call.Arg(3));
        var onGrid = !systemOnly && bubbleRecipients is not null
            ? await bubbleRecipients(call.Session, call.Cancellation) : null;
        var notice = new ClientNotification.Prepared("OnFleetBroadcast", "fleetid",
            new PyStr(name), new PyInt((int)scope.Value), new PyLong(sender.CharacterId),
            new PyLong(senderSystem.Value), Py.LongOrNone(itemId), Py.LongOrNone(typeId));
        foreach (var member in snapshot.Members)
        {
            if (!FleetBroadcasts.ShouldReceive(member, sender, (int)scope.Value)) continue;
            var recipient = member.CharacterId == sender.CharacterId
                ? call.Session
                : sessionOf?.Invoke(member.CharacterId);
            if (recipient?.CharacterId != member.CharacterId || SystemId(recipient) != senderSystem) continue;
            if (systemOnly)
            {
                recipient.SendNotification(notice);
                continue;
            }

            var sameGrid = onGrid?.Invoke(recipient) ?? sameBubble?.Invoke(call.Session, recipient) ??
                (call.Session.GetInt("ballparkid") is { } bubbleId &&
                 recipient.GetInt("ballparkid") == bubbleId);
            if (sameGrid)
                recipient.SendNotification(notice);
        }
    }

    private async Task<(long FleetId, FleetSnapshot Snapshot, FleetMemberSnapshot Member)?> ContextAsync(ServiceCall call)
    {
        var characterId = CharacterId(call.Session);
        if (characterId <= 0 ||
            await store.FleetIdForCharacterAsync(characterId, call.Cancellation) is not { } fleetId ||
            await store.SnapshotAsync(fleetId, call.Cancellation) is not { } snapshot)
            return null;
        var member = snapshot.Members.FirstOrDefault(item => item.CharacterId == characterId);
        return member is null ? null : (fleetId, snapshot, member);
    }

    private void PublishMemberChanges(ClientSession issuer, long fleetId,
        IReadOnlyList<FleetMemberSnapshot> before, IReadOnlyList<FleetMemberSnapshot> after)
    {
        var oldMembers = before.ToDictionary(member => member.CharacterId);
        var newMembers = after.ToDictionary(member => member.CharacterId);
        ClientSession? LiveSession(long characterId)
        {
            var session = characterId == CharacterId(issuer) ? issuer : sessionOf?.Invoke(characterId);
            return session is not null && CharacterId(session) == characterId ? session : null;
        }

        var recipients = new System.Collections.Generic.HashSet<ClientSession> { issuer };
        foreach (var member in before.Concat(after))
            if (LiveSession(member.CharacterId) is { } session)
                recipients.Add(session);

        var changes = oldMembers.Keys.Union(newMembers.Keys).Select(characterId =>
        {
            oldMembers.TryGetValue(characterId, out var oldMember);
            newMembers.TryGetValue(characterId, out var newMember);
            return (CharacterId: characterId, Old: oldMember, New: newMember);
        }).Where(change => change.Old != change.New).ToArray();

        foreach (var change in changes)
        {
            ClientNotification.Prepared notice;
            if (change.New is null)
                notice = new("OnFleetLeave", "fleetid", new PyLong(change.CharacterId));
            else
                notice = new("OnFleetMemberChanged", "fleetid",
                    new PyLong(change.CharacterId), new PyLong(fleetId),
                    Py.LongOrNone(change.Old?.WingId), Py.LongOrNone(change.Old?.SquadId),
                    Py.IntegerOrNone(change.Old?.Role), Py.IntegerOrNone(change.Old?.Job),
                    change.Old is null ? PyNone.Instance : MemberOptOuts(change.Old),
                    Py.LongOrNone(change.New.WingId), Py.LongOrNone(change.New.SquadId),
                    Py.IntegerOrNone(change.New.Role), Py.IntegerOrNone(change.New.Job), MemberOptOuts(change.New),
                    after.Count == 1 ? PyBool.True : PyBool.False);
            foreach (var recipient in recipients)
            {
                var recipientId = CharacterId(recipient);
                if (recipientId <= 0 || !oldMembers.ContainsKey(recipientId) && !newMembers.ContainsKey(recipientId))
                    continue;
                recipient.SendNotification(notice);
            }
        }

        foreach (var change in changes)
        {
            if (change.Old is null || change.New is null ||
                change.Old.WingId == change.New.WingId &&
                change.Old.SquadId == change.New.SquadId &&
                change.Old.Role == change.New.Role)
                continue;
            LiveSession(change.CharacterId)?.SendNotification("OnFleetMove", "fleetid");
        }
    }

    internal static PyValue MemberOptOuts(FleetMemberSnapshot member) => Py.KeyVal([
        ("acceptsFleetWarp", member.AcceptsFleetWarp ? PyBool.True : PyBool.False),
        ("acceptsConduitJumps", member.AcceptsConduitJumps ? PyBool.True : PyBool.False),
        ("acceptsFleetRegroups", member.AcceptsFleetRegroups ? PyBool.True : PyBool.False)
    ]);

    private static IReadOnlyList<long> Ids(PyValue value)
    {
        var values = Sequence(value);
        var pythonSet = PythonSetItems(value) is not null;
        if (value is not (PyList or PyTuple) && !pythonSet)
            throw MachoErrors.ThrowUserError("FleetError");
        if (values.Count > MaxWatchlistInputIds)
            throw MachoErrors.ThrowUserError("FleetError");
        return values.Select(WatchlistId).ToArray();
    }

    private static long WatchlistId(PyValue value) => value switch
    {
        PyInt { Value: > 0 } id => id.Value,
        PyLong { Value: > 0 } id => id.Value,
        _ => throw MachoErrors.ThrowUserError("FleetError"),
    };

    private static IReadOnlyList<PyValue> Sequence(PyValue value)
    {
        if (PythonSetItems(value) is { } items)
            return items.Items;

        return value switch
        {
            PyList list => list.Items,
            PyTuple tuple => tuple.Items,
            _ => []
        };
    }

    private static PyList? PythonSetItems(PyValue value)
    {
        if (PyValue.PythonSetItems(value) is { } setItems)
            return setItems;
        if (value is PyObject { Name: var name, Args: PyTuple { Items.Count: > 0 } args } &&
            WireRead.Text(name) is ("set" or "__builtin__.set" or "builtins.set") &&
            args.Items[0] is PyList objectItems)
            return objectItems;
        if (value is PyObjectEx
            {
                Kind: ObjectExKind.Ex1,
                Header: PyTuple { Items.Count: >= 2 } header
            } && header.Items[0] is PyToken { Value: "__builtin__.set" or "builtins.set" } &&
            header.Items[1] is PyList { Items.Count: > 0 } arguments && arguments.Items[0] is PyList items)
            return items;
        return null;
    }

    private static void SetWatchlist(ClientSession session, string key, IReadOnlyList<long> ids) =>
        session.Set(key, new PyList(ids.Select(id => (PyValue)new PyLong(id)).ToArray()));

    internal static void PublishDisband(long fleetId, FleetDeparture departure, ClientSession? issuer,
        Func<long, ClientSession?>? sessionOf, CharacterSessions? onlineCharacters, long? excludedCharacterId = null)
    {
        var recipients = new List<ClientSession>();
        foreach (var member in departure.Before)
        {
            if (member.CharacterId == excludedCharacterId) continue;
            var session = issuer is not null && CharacterId(issuer) == member.CharacterId
                ? issuer : sessionOf?.Invoke(member.CharacterId);
            if (session is null || session.IsClosed || CharacterId(session) != member.CharacterId ||
                session.GetInt("fleetid") is { } current && current != fleetId)
                continue;
            ClearSession(session);
            recipients.Add(session);
        }

        var disbanded = new ClientNotification.Prepared("OnFleetDisbanded", "fleetid",
            new PyList([.. departure.Before.Select(member => new PyLong(member.CharacterId))]));
        foreach (var recipient in recipients)
            recipient.SendNotification(disbanded);

        if (!departure.RemovedAdvert || onlineCharacters is null) return;
        var unregistered = new ClientNotification.Prepared("OnMemberlessFleetUnregistered", "clientID");
        foreach (var session in onlineCharacters.All())
            if (!session.IsClosed && session.CharacterId is { } id && id != excludedCharacterId)
                session.SendNotification(unregistered);
    }

    internal static void ClearSession(ClientSession session)
    {
        session.Change(
            ("fleetid", PyNone.Instance),
            ("fleetrole", PyNone.Instance),
            ("wingid", PyNone.Instance),
            ("squadid", PyNone.Instance));
    }

    private static long CharacterId(ClientSession session) => session.CharacterId ?? session.GetInt("charid") ?? 0;

    private static long? SystemId(ClientSession session) =>
        session.GetInt("solarsystemid2") ?? session.GetInt("solarsystemid");

    private static long? Number(PyValue? value) => value switch
    {
        PyInt number => number.Value,
        PyLong number => number.Value,
        PyReal number when double.IsFinite(number.Value) && number.Value >= long.MinValue && number.Value <= long.MaxValue => (long)number.Value,
        PyStr text when long.TryParse(text.Value, out var parsed) => parsed,
        PyWString text when long.TryParse(text.Value, out var parsed) => parsed,
        _ => null
    };
}
