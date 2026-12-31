using System.Text.Json;
using Eve.Marshal;
using Eve.Services;
using Eve.FactionWarfare;
using Eve.Sde;
using Eve.Universe;

namespace Eve.Services.Core;

public sealed record RwManagerRpcCallbacks(
    Func<long, CancellationToken, ValueTask<IReadOnlyDictionary<long, long>>>? ReadClosestStationsAsync = null,
    Func<long, CancellationToken, ValueTask<bool>>? HasInstancesAsync = null);

public sealed class RWManagerService(RwManagerRpcCallbacks? callbacks = null) : IService
{
    private static readonly long[] ResourceWarCorporations = [1000283, 1000284, 1000285, 1000286];

    public static async Task<RWManagerService> WithStationCatalogAsync(
        StationCatalog stations, SolarSystemCatalog systems, StargateGraph gates, SdeReader sde)
    {
        var issuers = await sde.ReadAsync("npcCorporations", ResourceWarCorporations);
        var issuerByFaction = issuers
            .Where(row => row.Doc.TryGetProperty("factionID", out var faction)
                && faction.ValueKind == JsonValueKind.Number && faction.TryGetInt32(out _))
            .ToDictionary(row => row.Doc.GetProperty("factionID").GetInt32(), row => row.Key);
        return WithStationCatalog(stations, systems, gates, issuerByFaction);
    }

    internal static RWManagerService WithStationCatalog(
        StationCatalog stations, SolarSystemCatalog systems, StargateGraph gates, IReadOnlyDictionary<int, long> issuerByFaction)
    {
        // The NPC station catalog already excludes structures. The client uses the system's faction,
        // not the station owner's faction, and accepts high security without a Resource Wars site.
        var candidates = new List<(int System, long Issuer, long Station)>();
        foreach (var group in stations.All.GroupBy(station => station.SolarSystemId))
        {
            if (systems.Get(group.Key) is { } system
                && Security.IsHighSecOrHigher(Security.ClassFromLevel(system.Security))
                && issuerByFaction.TryGetValue(system.FactionId, out var issuer))
                candidates.Add((system.Id, issuer, group.Min(station => station.Id)));
        }
        var candidatesByIssuer = candidates.ToLookup(candidate => candidate.Issuer);

        return new RWManagerService(new RwManagerRpcCallbacks(ReadClosestStationsAsync: (source, token) =>
        {
            token.ThrowIfCancellationRequested();
            var closest = new Dictionary<long, long>();
            if (source is <= 0 or > int.MaxValue || systems.Get((int)source) is null)
                return ValueTask.FromResult<IReadOnlyDictionary<long, long>>(closest);

            var distances = gates.JumpsFrom((int)source);
            foreach (var issuer in candidatesByIssuer)
            {
                var bestDistance = int.MaxValue;
                var bestStation = long.MaxValue;
                foreach (var candidate in issuer)
                {
                    if (distances.TryGetValue(candidate.System, out var jumps)
                        && (jumps < bestDistance || (jumps == bestDistance && candidate.Station < bestStation)))
                    {
                        bestDistance = jumps;
                        bestStation = candidate.Station;
                    }
                }
                if (bestDistance != int.MaxValue)
                    closest.Add(issuer.Key, bestStation);
            }
            return ValueTask.FromResult<IReadOnlyDictionary<long, long>>(closest);
        }));
    }

    public string Name => "RWManager";

    public bool HasMethod(string method) => method is "get_closest_rw_stations" or "solarsystem_contains_rw_instances";

    public async ValueTask<PyValue> CallAsync(ServiceCall call)
    {
        if (!HasMethod(call.Method)) return PyNone.Instance;
        call.Cancellation.ThrowIfCancellationRequested();
        var systemId = RequestedSystemId(call);
        switch (call.Method)
        {
            case "get_closest_rw_stations":
            {
                var stations = callbacks?.ReadClosestStationsAsync is { } read
                    ? await read(systemId, call.Cancellation)
                    : null;
                var entries = (stations ?? new Dictionary<long, long>())
                    .Where(entry => ResourceWarCorporations.Contains(entry.Key) && entry.Key > 0 && entry.Value > 0)
                    .OrderBy(entry => entry.Key)
                    .Select(entry => new KeyValuePair<PyValue, PyValue>(new PyInt(entry.Key), new PyInt(entry.Value)))
                    .ToArray();
                return new PyDict(entries);
            }
            case "solarsystem_contains_rw_instances":
                return callbacks?.HasInstancesAsync is { } hasInstances
                    ? (await hasInstances(systemId, call.Cancellation) ? PyBool.True : PyBool.False)
                    : PyBool.False;
            default:
                return PyNone.Instance;
        }
    }

    private static long RequestedSystemId(ServiceCall call)
    {
        if (call.Kwargs is not PyNone)
            throw MachoErrors.ThrowUserError("RESOURCE_WARS_ARGUMENTS_INVALID");
        if (call.Method == "get_closest_rw_stations")
        {
            if (call.Args.Count != 1)
                throw MachoErrors.ThrowUserError("RESOURCE_WARS_ARGUMENTS_INVALID");
            var requested = WireRead.Positive(call.Arg(0));
            if (requested <= 0)
                throw MachoErrors.ThrowUserError("RESOURCE_WARS_SYSTEM_ID_INVALID");
            return requested;
        }

        if (call.Args.Count != 0)
            throw MachoErrors.ThrowUserError("RESOURCE_WARS_ARGUMENTS_INVALID");
        return call.Session.GetInt("solarsystemid2") ?? call.Session.GetInt("solarsystemid") ?? 0;
    }

    internal static long PositiveInteger(PyValue? value) => value switch
    {
        PyInt number when number.Value > 0 => number.Value,
        PyLong number when number.Value > 0 => number.Value,
        PyReal number when double.IsFinite(number.Value) && number.Value > 0 && number.Value <= long.MaxValue && Math.Truncate(number.Value) == number.Value => (long)number.Value,
        _ => 0,
    };
}

public sealed record FwCharacterWarfareState(long? DirectFactionId, long DirectEnlistmentCooldownFileTime);

public sealed record FwCharacterEnlistmentRpcCallbacks(
    Func<long, CancellationToken, ValueTask<FwCharacterWarfareState?>>? ReadCharacterStateAsync = null,
    Func<long, CancellationToken, ValueTask<long?>>? ReadCorporationFactionIdAsync = null,
    Func<long, CancellationToken, ValueTask<IReadOnlyList<long>>>? ReadAllowedFactionsAsync = null,
    Func<long, long, IReadOnlyList<long>, CancellationToken, ValueTask<bool>>? SetAllowedFactionsAsync = null,
    Func<long, long?, long, CancellationToken, ValueTask<bool>>? SaveCharacterStateAsync = null,
    Func<long>? CurrentFileTime = null,
    Func<long, long, CancellationToken, ValueTask<double>>? ReadStandingAsync = null,
    Func<long, long, CancellationToken, ValueTask<long?>>? ReadDirectEnlistmentDateAsync = null,
    Func<long, CancellationToken, ValueTask<long?>>? ReadPendingCorporationFactionIdAsync = null);

public sealed class FwCharacterEnlistmentMgrService(FwCharacterEnlistmentRpcCallbacks? callbacks = null) : IService
{
    private readonly Dictionary<long, FwCharacterWarfareState> _characters = [];
    private readonly Dictionary<long, IReadOnlyList<long>> _allowedFactions = [];
    private readonly object _gate = new();

    public string Name => "fwCharacterEnlistmentMgr";

    public bool HasMethod(string method) => method is
        "CreateMyDirectEnlistment" or "GetCorpAllowedEnlistmentFactions" or
        "GetMyDirectEnlistmentCooldownTimestamp" or "GetMyDirectEnlistmentDate" or "GetMyEnlistment" or
        "RemoveMyDirectEnlistment" or "SetMyCorpAllowedEnlistmentFactions";

    public async ValueTask<PyValue> CallAsync(ServiceCall call)
    {
        switch (call.Method)
        {
            case "GetMyEnlistment":
            {
                var state = await ReadCharacterStateAsync(CharacterId(call.Session).GetValueOrDefault(), call.Cancellation);
                var directFactionId = Positive(state?.DirectFactionId ?? 0);
                var corporationId = CorporationId(call.Session);
                var corporationFactionId = Positive(await ReadCorporationFactionIdAsync(corporationId, call.Cancellation) ?? 0);
                var effectiveFactionId = directFactionId ?? corporationFactionId;
                var corporationApplicationId = corporationFactionId;
                if (corporationApplicationId is null && callbacks?.ReadPendingCorporationFactionIdAsync is { } pending)
                    corporationApplicationId = Positive(await pending(corporationId, call.Cancellation) ?? 0);
                if (call.Session.GetInt("warfactionid") != effectiveFactionId)
                    call.Session.Change(("warfactionid", Number(effectiveFactionId)));
                return new PyList(
                [
                    Number(effectiveFactionId),
                    Number(directFactionId),
                    Number(corporationApplicationId),
                ]);
            }
            case "GetCorpAllowedEnlistmentFactions":
            {
                var corporationId = RWManagerService.PositiveInteger(call.Arg(0));
                var factions = await ReadAllowedFactionsAsync(corporationId, call.Cancellation);
                return ToList(factions);
            }
            case "SetMyCorpAllowedEnlistmentFactions":
            {
                var characterId = CharacterId(call.Session).GetValueOrDefault();
                var corporationId = CorporationId(call.Session);
                if (characterId <= 0 || corporationId <= 0)
                    return PyNone.Instance;
                var factions = ReadFactionIds(call.Arg(0));
                var saved = callbacks?.SetAllowedFactionsAsync is { } save
                    ? await save(characterId, corporationId, factions, call.Cancellation)
                    : SetFallbackAllowedFactions(corporationId, factions);
                return saved ? ToList(factions) : PyNone.Instance;
            }
            case "GetMyDirectEnlistmentDate":
            {
                var characterId = CharacterId(call.Session).GetValueOrDefault();
                var state = await ReadCharacterStateAsync(characterId, call.Cancellation);
                if (state?.DirectFactionId is not { } factionId || factionId <= 0 || callbacks?.ReadDirectEnlistmentDateAsync is not { } read)
                    return PyNone.Instance;
                var date = await read(characterId, factionId, call.Cancellation);
                return date.HasValue ? new PyLong(date.Value) : PyNone.Instance;
            }
            case "GetMyDirectEnlistmentCooldownTimestamp":
            {
                var state = await ReadCharacterStateAsync(CharacterId(call.Session).GetValueOrDefault(), call.Cancellation);
                return new PyLong(Math.Max(0, state?.DirectEnlistmentCooldownFileTime ?? 0));
            }
            case "CreateMyDirectEnlistment":
            {
                var factionId = RWManagerService.PositiveInteger(call.Arg(0));
                var characterId = CharacterId(call.Session).GetValueOrDefault();
                if (characterId <= 0 || !FwFactions.IsWarfareFaction(factionId))
                    return PyNone.Instance;
                var state = await ReadCharacterStateAsync(characterId, call.Cancellation);
                if (state?.DirectFactionId == factionId)
                    return PyNone.Instance;
                if (state?.DirectFactionId is > 0 ||
                    await ReadCorporationFactionIdAsync(CorporationId(call.Session), call.Cancellation) is > 0)
                    throw MachoErrors.ThrowUserError("CustomInfo", ("info", Py.Tuple(new PyInt(101), new PyStr("UI/FactionWarfare/AlreadyInMilitia"))));
                var now = callbacks?.CurrentFileTime?.Invoke() ?? DateTimeOffset.UtcNow.ToFileTime();
                if (state is not null && state.DirectEnlistmentCooldownFileTime > now)
                    throw MachoErrors.ThrowUserError("CustomInfo", ("info", new PyStr("UI/FactionWarfare/CooldownActive")));
                var allowedFactions = await ReadAllowedFactionsAsync(CorporationId(call.Session), call.Cancellation);
                if (!allowedFactions.Contains(factionId))
                    return PyNone.Instance;
                if (callbacks?.ReadPendingCorporationFactionIdAsync is { } readPending
                    && await readPending(CorporationId(call.Session), call.Cancellation) is > 0)
                    throw MachoErrors.ThrowUserError("CustomNotify", ("notify", Py.Tuple(new PyInt(101), new PyStr("UI/FactionWarfare/Enlistment/CorpHasJoinPending"))));
                if (callbacks?.ReadStandingAsync is not { } readStanding
                    || !FwRules.MeetsEnlistmentStanding(await readStanding(characterId, factionId, call.Cancellation)))
                    throw MachoErrors.ThrowUserError("CustomInfo", ("info", new PyStr("UI/FactionWarfare/StandingTooLow")));
                if (await SaveCharacterStateAsync(characterId, factionId, 0, call.Cancellation))
                {
                    call.Session.Change(("warfactionid", new PyInt(factionId)));
                    var corporationFactionId = Positive(await ReadCorporationFactionIdAsync(CorporationId(call.Session), call.Cancellation) ?? 0);
                    call.Session.AfterResponse(() => call.Session.SendNotification("OnEnlistmentStateUpdated", "charid",
                        new PyInt(factionId), new PyInt(factionId), Number(corporationFactionId)));
                }
                return PyNone.Instance;
            }
            case "RemoveMyDirectEnlistment":
            {
                var characterId = CharacterId(call.Session).GetValueOrDefault();
                if (await ReadCharacterStateAsync(characterId, call.Cancellation) is not { DirectFactionId: > 0 })
                    return PyNone.Instance;
                var corporationFactionId = await ReadCorporationFactionIdAsync(CorporationId(call.Session), call.Cancellation);
                var cooldown = checked((callbacks?.CurrentFileTime?.Invoke() ?? DateTimeOffset.UtcNow.ToFileTime()) + TimeSpan.TicksPerDay);
                if (await SaveCharacterStateAsync(characterId, null, cooldown, call.Cancellation))
                {
                    call.Session.Change(("warfactionid", Number(Positive(corporationFactionId ?? 0))));
                    var effectiveFactionId = Number(Positive(corporationFactionId ?? 0));
                    call.Session.AfterResponse(() => call.Session.SendNotification("OnEnlistmentStateUpdated", "charid",
                        effectiveFactionId, PyNone.Instance, effectiveFactionId));
                }
                return PyNone.Instance;
            }
            default:
                return PyNone.Instance;
        }
    }

    private async ValueTask<FwCharacterWarfareState?> ReadCharacterStateAsync(long characterId, CancellationToken cancellationToken)
    {
        if (characterId <= 0)
            return null;
        if (callbacks?.ReadCharacterStateAsync is { } read)
            return await read(characterId, cancellationToken);
        lock (_gate)
            return _characters.GetValueOrDefault(characterId, new FwCharacterWarfareState(null, 0));
    }

    private async ValueTask<long?> ReadCorporationFactionIdAsync(long corporationId, CancellationToken cancellationToken) =>
        corporationId > 0 && callbacks?.ReadCorporationFactionIdAsync is { } read
            ? await read(corporationId, cancellationToken)
            : null;

    private async ValueTask<bool> SaveCharacterStateAsync(long characterId, long? factionId, long cooldown, CancellationToken cancellationToken)
    {
        if (callbacks?.SaveCharacterStateAsync is { } save)
        {
            var saved = await save(characterId, factionId, cooldown, cancellationToken);
            if (saved)
                lock (_gate)
                    _characters[characterId] = new FwCharacterWarfareState(factionId, cooldown);
            return saved;
        }
        lock (_gate)
            _characters[characterId] = new FwCharacterWarfareState(factionId, cooldown);
        return true;
    }

    private IReadOnlyList<long> GetFallbackAllowedFactions(long corporationId)
    {
        lock (_gate)
            return _allowedFactions.GetValueOrDefault(corporationId, corporationId > 0 ? FwFactions.DirectEnlistment : []);
    }

    private bool SetFallbackAllowedFactions(long corporationId, IReadOnlyList<long> factions)
    {
        lock (_gate)
            _allowedFactions[corporationId] = factions.ToArray();
        return true;
    }

    private async ValueTask<IReadOnlyList<long>> ReadAllowedFactionsAsync(long corporationId, CancellationToken cancellationToken) =>
        callbacks?.ReadAllowedFactionsAsync is { } read
            ? await read(corporationId, cancellationToken)
            : GetFallbackAllowedFactions(corporationId);

    private static IReadOnlyList<long> ReadFactionIds(PyValue? value) => value switch
    {
        PyList list => list.Items.Select(RWManagerRpcServiceId).Where(id => id is not null).Select(id => id!.Value).ToArray(),
        PyTuple tuple => tuple.Items.Select(RWManagerRpcServiceId).Where(id => id is not null).Select(id => id!.Value).ToArray(),
        _ => [],
    };

    private static long? RWManagerRpcServiceId(PyValue value) => value switch
    {
        PyInt number => number.Value,
        PyLong number => number.Value,
        PyReal number when double.IsFinite(number.Value) && number.Value >= long.MinValue && number.Value <= long.MaxValue && Math.Truncate(number.Value) == number.Value => (long)number.Value,
        _ => null,
    };

    private static PyList ToList(IEnumerable<long> values) => new([.. values.Select(value => (PyValue)new PyInt(value))]);

    private static long? CharacterId(ClientSession session) =>
        session.GetInt("charid") ?? session.GetInt("characterID");

    private static long CorporationId(ClientSession session) =>
        session.GetInt("corpid") ?? session.GetInt("corporationID") ?? 0;

    private static long? Positive(long value) => value > 0 ? value : null;

    private static PyValue Number(long? value) => value is { } number ? new PyInt(number) : PyNone.Instance;
}

public sealed record FwVictoryPointState(double Score, double Threshold = 75000);

public sealed record FwVictoryPointRpcCallbacks(
    Func<CancellationToken, ValueTask<IReadOnlyDictionary<long, FwVictoryPointState>>>? ReadStateBySolarSystemAsync = null);

public sealed class FwVictoryPointMgrService(FwVictoryPointRpcCallbacks? callbacks = null, FwRpcResultCache? listCache = null) : IService
{
    private const string VictoryPointStateClass = "factionwarfare.victoryPointState.VictoryPointState";
    private const double DefaultThreshold = 75000;

    public string Name => "fwVictoryPointMgr";

    public bool HasMethod(string method) => method is "GetAllVictoryPointStates" or "GetLocalVictoryPointState";

    public async ValueTask<PyValue> CallAsync(ServiceCall call)
    {
        if (call.Method == "GetAllVictoryPointStates")
            return listCache is null ? await ListAsync(call.Cancellation) : await listCache.ReadAsync(ListAsync, call.Cancellation);

        if (call.Method == "GetLocalVictoryPointState")
        {
            var systemId = RWManagerService.PositiveInteger(call.Arg(0));
            if (systemId <= 0)
                systemId = call.Session.GetInt("solarsystemid2") ?? call.Session.GetInt("solarsystemid") ?? 0;
            var states = await ReadAsync(call.Cancellation);
            return new PyList([new PyInt(systemId), systemId > 0 && states.TryGetValue(systemId, out var state)
                ? StatePayload(Normalize(state)) : PyNone.Instance]);
        }

        return PyNone.Instance;
    }

    private ValueTask<IReadOnlyDictionary<long, FwVictoryPointState>> ReadAsync(CancellationToken cancellationToken) =>
        callbacks?.ReadStateBySolarSystemAsync is { } read ? read(cancellationToken)
            : ValueTask.FromResult<IReadOnlyDictionary<long, FwVictoryPointState>>(new Dictionary<long, FwVictoryPointState>());

    private async ValueTask<PyValue> ListAsync(CancellationToken cancellationToken) =>
        new PyDict((await ReadAsync(cancellationToken)).Where(entry => entry.Key > 0).OrderBy(entry => entry.Key)
            .Select(entry => new KeyValuePair<PyValue, PyValue>(new PyInt(entry.Key), StatePayload(Normalize(entry.Value)))).ToArray());

    private static FwVictoryPointState Normalize(FwVictoryPointState state) => new(
        double.IsFinite(state.Score) ? Math.Max(0, state.Score) : 0,
        double.IsFinite(state.Threshold) ? Math.Max(1, state.Threshold) : DefaultThreshold);

    public static PyValue StatePayload(FwVictoryPointState state) => new PyObjectEx(
        ObjectExKind.Ex1,
        Py.Tuple(new PyToken(VictoryPointStateClass), Py.Tuple(Number(state.Score), Number(state.Threshold))),
        [],
        []);

    private static PyValue Number(double value) =>
        value <= long.MaxValue && value >= long.MinValue && Math.Truncate(value) == value
            ? new PyInt((long)value)
            : new PyReal(value);
}

public sealed record InsurgencyCampaignSnapshot(
    long AntipiratePointsScored,
    long StateExpiryTimestamp,
    long PirateFactionId,
    long WarzoneId,
    IReadOnlyList<long> CoveredSolarSystemIds,
    long CampaignId,
    long PiratePointsRequired,
    long PiratePointsScored,
    long StructureId,
    int FsmState,
    long OriginSolarSystemId,
    long AntipiratePointsRequired);

public sealed record InsurgencySolarsystemRpcCallbacks(
    Func<long?, CancellationToken, ValueTask<IReadOnlyList<InsurgencyCampaignSnapshot>>>? ReadCampaignSnapshotsAsync = null);

public sealed class InsurgencySolarsystemService(InsurgencySolarsystemRpcCallbacks? callbacks = null) : IService
{
    private const string CampaignSnapshotClass = "pirateinsurgency.campaignClientSnapshot.CampaignClientSnapshot";

    public string Name => "insurgencySolarsystem";

    public bool HasMethod(string method) => method is "GetAllVisibleCampaigns" or "GetLocalCampaignClientSnapshot";

    public async ValueTask<PyValue> CallAsync(ServiceCall call)
    {
        if (call.Method == "GetAllVisibleCampaigns")
        {
            var snapshots = callbacks?.ReadCampaignSnapshotsAsync is { } read
                ? await read(null, call.Cancellation)
                : [];
            return new PyList([.. snapshots.Select(CampaignPayload)]);
        }

        if (call.Method == "GetLocalCampaignClientSnapshot")
        {
            var systemId = call.Session.GetInt("solarsystemid2") ?? call.Session.GetInt("solarsystemid") ?? 0;
            var snapshots = callbacks?.ReadCampaignSnapshotsAsync is { } read
                ? await read(systemId > 0 ? systemId : null, call.Cancellation)
                : [];
            var snapshot = systemId > 0
                ? snapshots.FirstOrDefault(candidate => candidate.OriginSolarSystemId == systemId || candidate.CoveredSolarSystemIds.Contains(systemId))
                : null;
            return new PyList([new PyInt(systemId), snapshot is null ? PyNone.Instance : CampaignPayload(snapshot)]);
        }

        return PyNone.Instance;
    }

    /// <summary>The client's CampaignClientSnapshot object for a campaign (the payload of a campaign notice too).</summary>
    public static PyValue CampaignPayload(InsurgencyCampaignSnapshot campaign) => new PyObjectEx(
        ObjectExKind.Ex2,
        new PyTuple(
        [
            new PyTuple([new PyToken(CampaignSnapshotClass)]),
            new PyDict(
            [
                Entry("_antipiratePointsScored", new PyInt(campaign.AntipiratePointsScored)),
                Entry("_stateExpiryTimestamp", new PyLong(campaign.StateExpiryTimestamp)),
                Entry("_pirateFactionID", new PyInt(campaign.PirateFactionId)),
                Entry("_warzoneID", new PyInt(campaign.WarzoneId)),
                Entry("_coveredSolarsystemIDs", InventoryWire.Set(campaign.CoveredSolarSystemIds.Select(id => (PyValue)new PyInt(id)))),
                Entry("_campaignID", new PyInt(campaign.CampaignId)),
                Entry("_piratePointsRequired", new PyInt(campaign.PiratePointsRequired)),
                Entry("_piratePointsScored", new PyInt(campaign.PiratePointsScored)),
                Entry("_structureID", campaign.StructureId > 0 ? new PyInt(campaign.StructureId) : PyNone.Instance),
                Entry("_fsmState", new PyInt(campaign.FsmState)),
                Entry("_originSolarsystemID", new PyInt(campaign.OriginSolarSystemId)),
                Entry("_antipiratePointsRequired", new PyInt(campaign.AntipiratePointsRequired)),
            ]),
        ]),
        [],
        []);

    private static KeyValuePair<PyValue, PyValue> Entry(string name, PyValue value) => new(new PyStr(name), value);
}
