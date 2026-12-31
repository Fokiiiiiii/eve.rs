using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;
using Eve.Universe;

namespace Eve.Services.Core.Tests;

public sealed class FactionActivityRpcServicesTests
{
    private static ServiceCall Call(IService service, string method, ClientSession? session = null, params PyValue[] args) => new()
    {
        Method = method,
        Args = args,
        Session = session ?? new ClientSession(),
    };

    [Fact]
    public void Registers_all_twelve_EveJS_methods_without_service_aliases()
    {
        IService[] services =
        [
            new RWManagerService(),
            new FwCharacterEnlistmentMgrService(),
            new FwVictoryPointMgrService(),
            new InsurgencySolarsystemService(),
        ];

        Assert.Equal(["RWManager", "fwCharacterEnlistmentMgr", "fwVictoryPointMgr", "insurgencySolarsystem"], services.Select(service => service.Name));
        Assert.Equal(12, services.Sum(service => new[]
        {
            "get_closest_rw_stations", "solarsystem_contains_rw_instances",
            "CreateMyDirectEnlistment", "GetCorpAllowedEnlistmentFactions", "GetMyDirectEnlistmentCooldownTimestamp",
            "GetMyEnlistment", "RemoveMyDirectEnlistment", "SetMyCorpAllowedEnlistmentFactions",
            "GetAllVictoryPointStates", "GetLocalVictoryPointState",
            "GetAllVisibleCampaigns", "GetLocalCampaignClientSnapshot",
        }.Count(service.HasMethod)));
    }

    [Fact]
    public async Task Insurgency_without_a_campaign_provider_returns_reference_empty_shapes()
    {
        var service = new InsurgencySolarsystemService();
        var session = new ClientSession();
        session.Set("solarsystemid2", new PyInt(30000142));

        Assert.Equal(new PyList([]),
            await service.CallAsync(Call(service, "GetAllVisibleCampaigns", session)));
        Assert.Equal(new PyList([new PyInt(30000142), PyNone.Instance]),
            await service.CallAsync(Call(service, "GetLocalCampaignClientSnapshot", session)));
    }

    [Fact]
    public async Task Resource_wars_use_per_system_callbacks_and_only_return_known_LP_corporations()
    {
        var requestedSystem = 30000142L;
        var service = new RWManagerService(new RwManagerRpcCallbacks(
            (systemId, _) =>
            {
                Assert.Equal(requestedSystem, systemId);
                return ValueTask.FromResult<IReadOnlyDictionary<long, long>>(
                    new Dictionary<long, long> { [1000284] = 60000002, [1000283] = 60000001, [90000001] = 60000003 });
            },
            (systemId, _) => ValueTask.FromResult(systemId == requestedSystem)));
        var session = new ClientSession();
        session.Set("solarsystemid2", new PyInt((int)requestedSystem));

        var stations = Assert.IsType<PyDict>(await service.CallAsync(Call(service, "get_closest_rw_stations", session, new PyInt((int)requestedSystem))));
        Assert.Equal(
            [new KeyValuePair<PyValue, PyValue>(new PyInt(1000283), new PyInt(60000001)), new KeyValuePair<PyValue, PyValue>(new PyInt(1000284), new PyInt(60000002))],
            stations.Entries);
        Assert.Equal(PyBool.True, await service.CallAsync(Call(service, "solarsystem_contains_rw_instances", session)));
    }

    [Fact]
    public async Task Resource_wars_find_the_nearest_reachable_high_security_npc_station_for_each_issuer()
    {
        const int source = 30_000_001, near = 30_000_002, far = 30_000_003, low = 30_000_004,
            second = 30_000_005, unreachable = 30_000_006, withoutStation = 30_000_007;
        const int faction = 500_001, secondFaction = 500_003;
        Station StationAt(long id, int system) => new(
            id, 1, "", 1_000_001, "", null, "", 1, 0, system, "", 1, "", 1, "", 0, 0, 0);
        var systems = new SolarSystemCatalog(
        [
            new(source, "", 1, 1, 0.5),
            new(near, "", 1, 1, 0.45, faction),
            new(far, "", 1, 1, 0.9, faction),
            new(low, "", 1, 1, 0.44, faction),
            new(second, "", 1, 1, 0.5, secondFaction),
            new(unreachable, "", 1, 1, 0.5, secondFaction),
            new(withoutStation, "", 1, 1, 0.5, secondFaction),
        ]);
        var stations = new StationCatalog(
        [
            StationAt(60_000_001, far), StationAt(60_000_002, low),
            StationAt(60_000_003, near), StationAt(60_000_004, near),
            StationAt(60_000_005, second), StationAt(60_000_006, unreachable),
            StationAt(60_000_007, source),
        ]);
        var gates = new StargateGraph([(source, low), (low, near), (near, far), (source, second), (source, withoutStation)]);
        var service = RWManagerService.WithStationCatalog(stations, systems, gates,
            new Dictionary<int, long> { [faction] = 1_000_284, [secondFaction] = 1_000_283 });

        var result = Assert.IsType<PyDict>(await service.CallAsync(Call(service, "get_closest_rw_stations", null, new PyInt(source))));
        Assert.Equal(
            [new KeyValuePair<PyValue, PyValue>(new PyInt(1_000_283), new PyInt(60_000_005)), new(new PyInt(1_000_284), new PyInt(60_000_003))],
            result.Entries);
        var fromIsolated = Assert.IsType<PyDict>(await service.CallAsync(Call(service, "get_closest_rw_stations", null, new PyInt(unreachable))));
        Assert.Equal(new KeyValuePair<PyValue, PyValue>(new PyInt(1_000_283), new PyInt(60_000_006)), Assert.Single(fromIsolated.Entries));
    }

    [Fact]
    public async Task Resource_wars_refuse_malformed_system_queries_before_callbacks()
    {
        var callbackCalls = 0;
        var service = new RWManagerService(new RwManagerRpcCallbacks(
            (_, _) =>
            {
                callbackCalls++;
                return ValueTask.FromResult<IReadOnlyDictionary<long, long>>(new Dictionary<long, long>());
            },
            (_, _) =>
            {
                callbackCalls++;
                return ValueTask.FromResult(false);
            }));
        var session = new ClientSession();
        session.Set("solarsystemid2", new PyInt(30000142));

        foreach (var call in new[]
        {
            Call(service, "get_closest_rw_stations", session),
            Call(service, "get_closest_rw_stations", session, new PyReal(30000142)),
            Call(service, "get_closest_rw_stations", session, new PyInt(-1)),
            new ServiceCall
            {
                Method = "get_closest_rw_stations", Args = [new PyInt(30000142)],
                Kwargs = new PyDict([]), Session = session,
            },
            Call(service, "solarsystem_contains_rw_instances", session, new PyInt(30000142)),
        })
        {
            var error = await Assert.ThrowsAsync<MachoWrappedException>(() => service.CallAsync(call).AsTask());
            Assert.Contains(error.Error.UserErrorMessage, new[]
            {
                "RESOURCE_WARS_ARGUMENTS_INVALID", "RESOURCE_WARS_SYSTEM_ID_INVALID",
            });
        }

        Assert.Equal(0, callbackCalls);
    }

    [Fact]
    public async Task Enlistment_reads_corporation_policy_persists_direct_membership_and_changes_session()
    {
        var fileTime = 133000000000000000L;
        FwCharacterWarfareState? character = new(null, 0);
        long savedActor = 0;
        long savedCorporation = 0;
        IReadOnlyList<long> savedAllowedFactions = [];
        var service = new FwCharacterEnlistmentMgrService(new FwCharacterEnlistmentRpcCallbacks(
            (characterId, _) => ValueTask.FromResult(characterId == 42 ? character : null),
            (corporationId, _) => ValueTask.FromResult<long?>(corporationId == 99 ? 500002 : null),
            (corporationId, _) => ValueTask.FromResult<IReadOnlyList<long>>(corporationId == 99 ? [500001, 500002] : []),
            (actorId, corporationId, factions, _) =>
            {
                savedActor = actorId;
                savedCorporation = corporationId;
                savedAllowedFactions = factions;
                return ValueTask.FromResult(true);
            },
            (characterId, factionId, cooldown, _) =>
            {
                if (characterId != 42)
                    return ValueTask.FromResult(false);
                character = new FwCharacterWarfareState(factionId, cooldown);
                return ValueTask.FromResult(true);
            },
            () => fileTime,
            (_, _, _) => ValueTask.FromResult(0d)));
        var session = new ClientSession();
        session.Set("charid", new PyInt(42));
        session.Set("corpid", new PyInt(99));

        Assert.Equal(new PyList([new PyInt(500002), PyNone.Instance, new PyInt(500002)]),
            await service.CallAsync(Call(service, "GetMyEnlistment", session)));
        Assert.Equal(new PyInt(500002), session.Get("warfactionid"));
        Assert.Equal(new PyLong(0), await service.CallAsync(Call(service, "GetMyDirectEnlistmentCooldownTimestamp", session)));
        Assert.Equal(new PyList([new PyInt(500001), new PyInt(500002)]),
            await service.CallAsync(Call(service, "GetCorpAllowedEnlistmentFactions", session, new PyInt(99))));

        var requestedPolicy = new PyList([new PyInt(500002), new PyInt(500001)]);
        Assert.Equal(requestedPolicy,
            await service.CallAsync(Call(service, "SetMyCorpAllowedEnlistmentFactions", session, requestedPolicy)));
        Assert.Equal((42L, 99L), (savedActor, savedCorporation));
        Assert.Equal(new long[] { 500002, 500001 }, savedAllowedFactions);

        var alreadyEnlisted = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            service.CallAsync(Call(service, "CreateMyDirectEnlistment", session, new PyInt(500002))).AsTask());
        Assert.Equal("CustomInfo", alreadyEnlisted.Error.UserErrorMessage);
        Assert.Equal(new FwCharacterWarfareState(null, 0), character);
        character = new FwCharacterWarfareState(500002, 0);
        Assert.Same(PyNone.Instance,
            await service.CallAsync(Call(service, "CreateMyDirectEnlistment", session, new PyInt(500002))));
        Assert.Equal(new PyInt(500002), session.Get("warfactionid"));

        Assert.Same(PyNone.Instance, await service.CallAsync(Call(service, "RemoveMyDirectEnlistment", session)));
        Assert.Equal(new FwCharacterWarfareState(null, fileTime + TimeSpan.TicksPerDay), character);
        Assert.Equal(new PyInt(500002), session.Get("warfactionid"));
        session.Set("warfactionid", new PyInt(500003));
        Assert.Equal(new PyValue[] { new PyInt(500002), PyNone.Instance, new PyInt(500002) },
            Assert.IsType<PyList>(await service.CallAsync(Call(service, "GetMyEnlistment", session))).Items);
        Assert.Equal(new PyInt(500002), session.Get("warfactionid"));
        Assert.Equal(new PyLong(fileTime + TimeSpan.TicksPerDay),
            await service.CallAsync(Call(service, "GetMyDirectEnlistmentCooldownTimestamp", session)));
    }

    [Fact]
    public async Task Retiring_from_direct_enlistment_twice_keeps_the_original_deadline()
    {
        const int faction = 500001;
        var now = 133000000000000000L;
        var state = new FwCharacterWarfareState(faction, 0);
        var writes = 0;
        var service = new FwCharacterEnlistmentMgrService(new(
            ReadCharacterStateAsync: (_, _) => ValueTask.FromResult<FwCharacterWarfareState?>(state),
            SaveCharacterStateAsync: (_, factionId, cooldown, _) =>
            {
                writes++;
                state = new(factionId, cooldown);
                return ValueTask.FromResult(true);
            },
            CurrentFileTime: () => now));
        var session = new ClientSession { CharacterId = 42 };
        var retire = Call(service, "RemoveMyDirectEnlistment", session);

        Assert.Same(PyNone.Instance, await service.CallAsync(retire));
        var deadline = now + TimeSpan.TicksPerDay;
        now += TimeSpan.TicksPerHour;
        Assert.Same(PyNone.Instance, await service.CallAsync(retire));
        Assert.Equal(new FwCharacterWarfareState(null, deadline), state);
        Assert.Equal(1, writes);
    }

    [Theory]
    [InlineData(500010)]
    [InlineData(500011)]
    public async Task Pirate_direct_enlistment_honors_a_pending_corporation_application(long factionId)
    {
        long? pending = 500003;
        var service = new FwCharacterEnlistmentMgrService(new(
            ReadStandingAsync: (_, _, _) => ValueTask.FromResult(0d),
            ReadPendingCorporationFactionIdAsync: (_, _) => ValueTask.FromResult(pending)));
        var session = new ClientSession();
        session.Set("charid", new PyInt(42));
        session.Set("corpid", new PyInt(99));

        Assert.Equal(new PyList([PyNone.Instance, PyNone.Instance, new PyInt(500003)]),
            await service.CallAsync(Call(service, "GetMyEnlistment", session)));
        await Assert.ThrowsAsync<MachoWrappedException>(() =>
            service.CallAsync(Call(service, "CreateMyDirectEnlistment", session, new PyInt(factionId))).AsTask());
        Assert.Null(session.GetInt("warfactionid"));

        pending = null;
        Assert.Same(PyNone.Instance,
            await service.CallAsync(Call(service, "CreateMyDirectEnlistment", session, new PyInt(factionId))));
        Assert.Equal(new PyList([new PyInt(factionId), new PyInt(factionId), PyNone.Instance]),
            await service.CallAsync(Call(service, "GetMyEnlistment", session)));
    }

    [Fact]
    public async Task The_victory_point_list_shares_a_cache_until_invalidation()
    {
        var cache = new FwRpcResultCache(() => 1_700_000_000_000);
        var reads = 0;
        var service = new FwVictoryPointMgrService(new(_ =>
        {
            reads++;
            return ValueTask.FromResult<IReadOnlyDictionary<long, FwVictoryPointState>>(
                new Dictionary<long, FwVictoryPointState> { [1] = new(reads) });
        }), cache);
        var session = new ClientSession();
        var call = Call(service, "GetAllVictoryPointStates", session);
        var first = Assert.IsType<PyObject>(await service.CallAsync(call));
        Assert.Equal(new PyStr(ObjectCaching.ResultClass), first.Name);
        Assert.Same(first, await service.CallAsync(Call(service, "GetAllVictoryPointStates", new ClientSession())));
        Assert.Equal(1, reads);
        cache.Invalidate();
        Assert.NotEqual(first, await service.CallAsync(call));
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task Direct_enlistment_refuses_an_active_persisted_cooldown_and_allows_its_expiry()
    {
        var now = 133000000000000000L;
        FwCharacterWarfareState? character = new(null, now + 1);
        var saves = 0;
        var service = new FwCharacterEnlistmentMgrService(new FwCharacterEnlistmentRpcCallbacks(
            ReadCharacterStateAsync: (id, _) => ValueTask.FromResult(id == 42 ? character : null),
            ReadAllowedFactionsAsync: (_, _) => ValueTask.FromResult<IReadOnlyList<long>>([500001]),
            ReadStandingAsync: (_, _, _) => ValueTask.FromResult(0d),
            SaveCharacterStateAsync: (id, factionId, cooldown, _) =>
            {
                if (id != 42)
                    return ValueTask.FromResult(false);
                saves++;
                character = new FwCharacterWarfareState(factionId, cooldown);
                return ValueTask.FromResult(true);
            },
            CurrentFileTime: () => now));
        var session = new ClientSession();
        session.Set("charid", new PyInt(42));

        var refusal = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            service.CallAsync(Call(service, "CreateMyDirectEnlistment", session, new PyInt(500001))).AsTask());
        Assert.Equal("CustomInfo", refusal.Error.UserErrorMessage);
        var errorPayload = Assert.IsType<PyObjectEx>(refusal.Error.Payload);
        var errorArgs = Assert.IsType<PyTuple>(errorPayload.Header).Items;
        var errorValues = Assert.IsType<PyDict>(Assert.IsType<PyTuple>(errorArgs[1]).Items[1]);
        Assert.Contains(errorValues.Entries, entry =>
            entry.Key == new PyStr("info") && entry.Value == new PyStr("UI/FactionWarfare/CooldownActive"));
        Assert.Equal(new FwCharacterWarfareState(null, now + 1), character);
        Assert.Equal(0, saves);
        Assert.Null(session.Get("warfactionid"));

        now++;
        Assert.Same(PyNone.Instance,
            await service.CallAsync(Call(service, "CreateMyDirectEnlistment", session, new PyInt(500001))));
        Assert.Equal(new FwCharacterWarfareState(500001, 0), character);
        Assert.Equal(new PyInt(500001), session.Get("warfactionid"));
        Assert.Equal(1, saves);
    }

    [Fact]
    public async Task Direct_enlistment_requires_a_warfare_faction_and_minimum_unmodified_standing()
    {
        var saves = 0;
        var service = new FwCharacterEnlistmentMgrService(new FwCharacterEnlistmentRpcCallbacks(
            ReadCharacterStateAsync: (_, _) => ValueTask.FromResult<FwCharacterWarfareState?>(new(null, 0)),
            ReadAllowedFactionsAsync: (_, _) => ValueTask.FromResult<IReadOnlyList<long>>([500001]),
            ReadStandingAsync: (_, _, _) => ValueTask.FromResult(-0.1d),
            SaveCharacterStateAsync: (_, _, _, _) =>
            {
                saves++;
                return ValueTask.FromResult(true);
            }));
        var session = new ClientSession();
        session.Set("charid", new PyInt(42));
        session.Set("corpid", new PyInt(99));

        Assert.Same(PyNone.Instance,
            await service.CallAsync(Call(service, "CreateMyDirectEnlistment", session, new PyInt(1))));
        var refusal = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            service.CallAsync(Call(service, "CreateMyDirectEnlistment", session, new PyInt(500001))).AsTask());

        Assert.Equal("CustomInfo", refusal.Error.UserErrorMessage);
        Assert.Equal(0, saves);
        Assert.Null(session.Get("warfactionid"));
    }

    [Fact]
    public async Task Victory_point_and_insurgency_responses_match_EveJS_object_and_collection_shapes()
    {
        var points = new FwVictoryPointMgrService(new FwVictoryPointRpcCallbacks(
            _ => ValueTask.FromResult<IReadOnlyDictionary<long, FwVictoryPointState>>(
                new Dictionary<long, FwVictoryPointState> { [30000142] = new(125, 75000) })));
        var session = new ClientSession();
        session.Set("solarsystemid2", new PyInt(30000142));

        var allPoints = Assert.IsType<PyDict>(await points.CallAsync(Call(points, "GetAllVictoryPointStates", session)));
        var pointObject = Assert.IsType<PyObjectEx>(Assert.Single(allPoints.Entries, entry => entry.Key == new PyInt(30000142)).Value);
        Assert.Equal(ObjectExKind.Ex1, pointObject.Kind);
        Assert.Equal(new PyToken("factionwarfare.victoryPointState.VictoryPointState"), Assert.IsType<PyTuple>(pointObject.Header).Items[0]);
        Assert.Equal(Py.Tuple(new PyInt(125), new PyInt(75000)), Assert.IsType<PyTuple>(pointObject.Header).Items[1]);
        var localPoint = Assert.IsType<PyList>(await points.CallAsync(Call(points, "GetLocalVictoryPointState", session)));
        Assert.Equal(new PyInt(30000142), localPoint.Items[0]);
        Assert.Equal(pointObject, localPoint.Items[1]);

        var campaign = new InsurgencyCampaignSnapshot(
            10, 133000000000000000L, 500012, 7000001, [30000142, 30000143], 7,
            1000, 250, 90000001, 3, 30000141, 500);
        var insurgency = new InsurgencySolarsystemService(new InsurgencySolarsystemRpcCallbacks(
            (systemId, _) => ValueTask.FromResult<IReadOnlyList<InsurgencyCampaignSnapshot>>(
                systemId is null or 30000142 ? [campaign] : [])));

        var allCampaigns = Assert.IsType<PyList>(await insurgency.CallAsync(Call(insurgency, "GetAllVisibleCampaigns", session)));
        var campaignObject = Assert.IsType<PyObjectEx>(Assert.Single(allCampaigns.Items));
        Assert.Equal(ObjectExKind.Ex2, campaignObject.Kind);
        var campaignHeader = Assert.IsType<PyTuple>(campaignObject.Header).Items;
        Assert.Equal(new PyToken("pirateinsurgency.campaignClientSnapshot.CampaignClientSnapshot"),
            Assert.IsType<PyTuple>(campaignHeader[0]).Items[0]);
        var fields = Assert.IsType<PyDict>(campaignHeader[1]);
        Assert.Contains(fields.Entries, entry => entry.Key == new PyStr("_campaignID") && entry.Value == new PyInt(7));
        Assert.Contains(fields.Entries, entry => entry.Key == new PyStr("_stateExpiryTimestamp") && entry.Value == new PyLong(133000000000000000L));
        Assert.Contains(fields.Entries, entry => entry.Key == new PyStr("_coveredSolarsystemIDs") && entry.Value is PyObjectEx { Kind: ObjectExKind.Ex1 });

        var localCampaign = Assert.IsType<PyList>(await insurgency.CallAsync(Call(insurgency, "GetLocalCampaignClientSnapshot", session)));
        Assert.Equal(new PyInt(30000142), localCampaign.Items[0]);
        Assert.Equal(campaignObject, localCampaign.Items[1]);
        session.Set("solarsystemid2", new PyInt(30000144));
        var absentCampaign = Assert.IsType<PyList>(await insurgency.CallAsync(Call(insurgency, "GetLocalCampaignClientSnapshot", session)));
        Assert.Equal(new PyInt(30000144), absentCampaign.Items[0]);
        Assert.Same(PyNone.Instance, absentCampaign.Items[1]);
    }
}
