using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;

namespace Eve.Services.Core.Tests;

public sealed class UnportedFeatureRpcServicesTests
{
    private static readonly FittingMgrCalls NoFittings = new(null!, null!, () => 0);

    private static ServiceCall Call(string method, ClientSession? session = null, params PyValue[] args) => new()
    {
        Method = method,
        Args = args,
        Session = session ?? new ClientSession(),
    };

    [Fact]
    public async Task Tournament_binding_retains_system_and_is_restricted_to_its_session_until_release()
    {
        var service = new TourneyMgrService(nowUnixMs: () => 1_700_000_000_000);
        var session = new ClientSession { SessionId = 11 };
        session.Set("accountRole", new PyLong(GameMasterRoles.Tournament));
        var nested = Py.Tuple(new PyStr("GetMatchSystem"), Py.Tuple());
        var result = Assert.IsType<PyTuple>(await service.MachoBindObject(
            Call("MachoBindObject", session, new PyLong(30_000_142), nested)));
        Assert.Equal(new PyInt(30_000_142), result.Items[1]);
        var oid = Assert.Single(BoundObjects.Registrations(result)).Oid;
        var call = new ServiceCall { Method = "GetMatchSystem", Args = [], Session = session, BoundObjectId = oid };
        Assert.Equal(new PyInt(30_000_142), service.GetMatchSystem(call));
        var otherSession = new ClientSession { SessionId = 12 };
        otherSession.Set("accountRole", new PyLong(GameMasterRoles.Tournament));
        var other = new ServiceCall { Method = "GetMatchSystem", Args = [], Session = otherSession, BoundObjectId = oid };
        Assert.ThrowsAny<Exception>(() => service.GetMatchSystem(other));
        service.OnBoundObjectReleased(oid, session);
        Assert.ThrowsAny<Exception>(() => service.GetMatchSystem(call));
    }

    [Fact]
    public async Task Tournament_match_creation_requires_bound_staff_in_system_and_returns_client_tuple()
    {
        var calls = 0;
        var service = new TourneyMgrService(matches: new TourneyMatchCallbacks(
            (request, _) =>
            {
                calls++;
                Assert.Equal(0, request.SeriesId);
                Assert.Equal(540, request.MatchLength);
                Assert.Equal(0, request.OvertimeLength);
                return ValueTask.FromResult(new TourneyCreateMatchResult(123, [456, 789], null, null));
            }, (_, _) => ValueTask.CompletedTask));
        var owner = new ClientSession { SessionId = 11, CharacterId = 42 };
        owner.Set("accountRole", new PyLong(GameMasterRoles.Tournament));
        owner.Set("solarsystemid", new PyInt(30_000_142));
        var result = await service.MachoBindObject(Call("MachoBindObject", owner, new PyInt(30_000_142)));
        owner.Set("accountRole", new PyLong(GameMasterRoles.Qa));
        await Assert.ThrowsAsync<MachoWrappedException>(() => service.MachoBindObject(
            Call("MachoBindObject", owner, new PyInt(30_000_142))).AsTask());
        var oid = Assert.Single(BoundObjects.Registrations(result)).Oid;
        PyValue[] args = [new PyInt(5), new PyInt(0), new PyInt(100), new PyInt(540), new PyInt(0), PyNone.Instance];
        ServiceCall Create(ClientSession session) => new() { Method = "CreateMatch", Args = args, Session = session, BoundObjectId = oid };
        var foreign = new ClientSession { SessionId = 12, CharacterId = 43 };
        foreign.Set("solarsystemid", new PyInt(30_000_142));
        await Assert.ThrowsAnyAsync<Exception>(() => service.CreateMatch(Create(foreign)).AsTask());
        await Assert.ThrowsAsync<MachoWrappedException>(() => service.CreateMatch(Create(owner)).AsTask());
        owner.Set("accountRole", new PyLong(0));
        await Assert.ThrowsAnyAsync<Exception>(() => service.CreateMatch(Create(owner)).AsTask());
        owner.Set("accountRole", new PyLong(GameMasterRoles.Tournament));
        owner.Set("solarsystemid", new PyInt(30_000_143));
        await Assert.ThrowsAnyAsync<Exception>(() => service.CreateMatch(Create(owner)).AsTask());
        Assert.Equal(0, calls);
        owner.Set("solarsystemid", new PyInt(30_000_142));
        args[3] = new PyInt(599);
        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateMatch(Create(owner)).AsTask());
        args[3] = new PyInt(540);
        args[4] = new PyInt(1);
        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateMatch(Create(owner)).AsTask());
        args[4] = new PyInt(0);
        var response = Assert.IsType<PyTuple>(await service.CreateMatch(Create(owner)));
        Assert.Equal(3, response.Items.Count);
        Assert.Equal(new PyInt(123), response.Items[0]);
        Assert.Equal(new PyList([new PyInt(456), new PyInt(789)]), response.Items[1]);
        Assert.Equal(Py.Tuple(PyNone.Instance, PyNone.Instance), response.Items[2]);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Editor_revisions_require_the_bound_content_role_and_use_the_selected_dungeon()
    {
        var catalog = DungeonEditorCatalog.Empty with
        {
            RoomsByDungeonId = new Dictionary<long, IReadOnlyList<DungeonEditorRoom>> { [12] = [new(24, "Entry")] },
        };
        var published = new List<long?>();
        var service = new KeeperService(new KeeperRpcCallbacks(ReadEditorCatalogAsync: _ => ValueTask.FromResult(catalog),
            SaveDesignAsync: (id, json, author, _) =>
            {
                Assert.Equal((12L, "layout", 42L), (id, json, author));
                return Task.FromResult(8L);
            },
            LoadDesignAsync: (_, revision, _) => Task.FromResult<EditorRevision?>(revision == 8
                ? new EditorRevision(8, "layout", [new(25, "Annex", new HashSet<long> { 9 })]) : null),
            PublishDesignAsync: (id, revision, _) =>
            {
                Assert.Equal(12, id);
                published.Add(revision);
                return Task.CompletedTask;
            }));
        var session = new ClientSession { UserId = 1, CharacterId = 42 };
        session.Set("accountRole", new PyLong(GameMasterRoles.Content));
        var oid = Assert.Single(BoundObjects.Registrations(service.GetLevelEditor(Call("GetLevelEditor", session)))).Oid;
        ServiceCall Request(string method, params PyValue[] args) => new()
        {
            Session = session, Method = method, BoundObjectId = oid, Args = args,
        };
        IService rpc = service;
        await rpc.CallAsync(Request("EditDungeon", new PyInt(12)));
        await Assert.ThrowsAsync<MachoWrappedException>(() => rpc.CallAsync(Request("SaveRoom")).AsTask());
        await Assert.ThrowsAsync<MachoWrappedException>(() => rpc.CallAsync(Request("PublishRevision", new PyInt(-1))).AsTask());
        Assert.Equal(Py.Number(8), await rpc.CallAsync(Request("SaveRoom", new PyStr("layout"))));
        Assert.Equal(Py.Tuple(Py.Number(8), new PyStr("layout")), await rpc.CallAsync(Request("LoadRevision", new PyInt(8))));
        Assert.Equal(Py.Number(25), await rpc.CallAsync(Request("GetCurrentlyEditedRoomID")));
        await rpc.CallAsync(Request("ObjectSelection", new PyList([new PyInt(9)])));
        await rpc.CallAsync(Request("PublishRevision", new PyInt(8)));
        await rpc.CallAsync(Request("RestoreShipped"));
        Assert.Equal(Py.Number(24), await rpc.CallAsync(Request("GetCurrentlyEditedRoomID")));
        session.Set("accountRole", new PyLong(GameMasterRoles.Qa));
        foreach (var method in new[] { "SaveRoom", "LoadRevision", "PublishRevision", "RestoreShipped" })
            await Assert.ThrowsAsync<MachoWrappedException>(() => rpc.CallAsync(Request(method, new PyInt(8))).AsTask());
        Assert.Equal(new long?[] { 8, null }, published);
    }

    [Fact]
    public async Task Editor_play_checks_the_room_and_role_then_releases_only_the_owned_instance()
    {
        var catalog = DungeonEditorCatalog.Empty with
        {
            RoomsByDungeonId = new Dictionary<long, IReadOnlyList<DungeonEditorRoom>> { [12] = [new(24, "Entry")] },
        };
        var stopped = new List<long>();
        long? running = 99;
        var started = 0;
        var service = new KeeperService(new KeeperRpcCallbacks(ReadEditorCatalogAsync: _ => ValueTask.FromResult(catalog),
            PlayEditorAsync: (_, dungeon, room, revision, godmode, _) =>
            {
                Assert.True(godmode);
                Assert.Null(revision);
                Assert.Equal((12L, 24L), (dungeon, room));
                Assert.Null(running);
                var instance = 100L + ++started;
                running = instance;
                return Task.FromResult(instance);
            },
            StopEditorAsync: (owner, id, _) =>
            {
                Assert.Equal(42, owner);
                long? requested = id;
                if ((requested ?? running) is { } instance && instance == running)
                {
                    stopped.Add(instance);
                    running = null;
                }
                return ValueTask.CompletedTask;
            }));
        var session = new ClientSession { UserId = 1, CharacterId = 42 };
        Assert.Same(PyNone.Instance, service.GetLevelEditor(Call("GetLevelEditor", session)));
        session.Set("accountRole", new PyLong(GameMasterRoles.Content));
        var oid = Assert.Single(BoundObjects.Registrations(service.GetLevelEditor(Call("GetLevelEditor", session)))).Oid;
        ServiceCall Request(string method, int room = 24) => new()
        {
            Session = session, Method = method, BoundObjectId = oid, Args = [new PyInt(12)],
            Kwargs = Py.Dict(("roomID", new PyInt(room)), ("godmode", new PyInt(1))),
        };
        await Assert.ThrowsAsync<MachoWrappedException>(() => service.PlayDungeon(Request("PlayDungeon", 25)).AsTask());
        await service.ResetEditor(Request("Reset"));
        Assert.Null(running);

        // A fresh binding can also replace a playtest left by a previous Host.
        running = 100;
        await service.PlayDungeon(Request("PlayDungeon"));
        session.Set("accountRole", new PyLong(0));
        await Assert.ThrowsAsync<MachoWrappedException>(() => service.PlayDungeon(Request("PlayDungeon")).AsTask());
        Assert.Equal(new long[] { 99, 100 }, stopped);
        session.Set("accountRole", new PyLong(GameMasterRoles.Content));
        await service.ResetEditor(Request("Reset"));
        await service.ResetEditor(Request("Reset"));
        await service.PlayDungeon(Request("PlayDungeon"));
        var release = service.CaptureBoundObjectRelease(oid, session);
        service.OnBoundObjectReleased(oid, session);
        await release!(CancellationToken.None);
        Assert.Equal(new long[] { 99, 100, 101, 102 }, stopped);
    }

    [Fact]
    public async Task Direct_service_rows_are_registered_with_reference_fallbacks()
    {
        IService[] services =
        [
            new AbyssalContentManagerService(),
            new DungeonExplorationMgrService(nowUnixMs: () => 1_700_000_000_000L),
            new KeeperService(),
            new MiningScanMgrService(),
            new NodeGraphService(),
            new PeaceTreatyMgrService(),
            new PublicQaToolsServerService(),
            new CorpFittingMgrService(NoFittings),
            new CustomAgencyProviderService(),
            new EpicArcStatusService(),
            new SuperWeaponMgrService(),
            new TourneyMgrService(),
        ];
        var methods = new Dictionary<string, string[]>
        {
            ["abyssal_content_manager"] = ["generate_abyss_npc_spawn_report"],
            ["dungeonExplorationMgr"] = ["GetMyEscalatingPathDetails"],
            ["keeper"] = ["ActivateAccelerationGate", "GetCurrentDungeonForCharacter", "GetLevelEditor", "GetOperationSpawnpointSolarSystem", "IsOperationSite"],
            ["miningScanMgr"] = ["perform_scan"],
            ["node_graph"] = ["process_client_graph_message", "process_client_blackboard_request", "qa_subscribe", "qa_unsubscribe", "qa_start_node_graph", "qa_stop_node_graph", "qa_start_node", "qa_stop_node", "qa_stop_active_nodes"],
            ["peaceTreatyMgr"] = ["GetPeaceTreatiesForSession"],
            ["publicQaToolsServer"] = ["MoveMeTo", "SlashCmd", "CanGiveItemForMultifit"],
            ["corpFittingMgr"] = ["GetCommunityFittings"],
            ["custom_agency_provider"] = ["get_content_data", "warp_to_content"],
            ["epicArcStatus"] = ["AgentHasEpicMissionsForCharacter"],
            ["superWeaponMgr"] = ["ActivateSinglePointTargetedModule", "ActivateSlashModule"],
            ["tourneyMgr"] = ["GetTourneySetup", "QueryShipList", "GetPotentialMatches", "GetAllCurrentSeriesMatchDetails", "QueryTournamentDetails"],
        };
        Assert.Equal(methods.Keys.Order(), services.Select(service => service.Name).Order());
        foreach (var service in services)
            foreach (var method in methods[service.Name])
                Assert.True(service.HasMethod(method), $"{service.Name}.{method}");

        var abyssalService = new AbyssalContentManagerService((request, _) => ValueTask.FromResult<PyValue?>(Py.Dict(
            ("difficulty_tier", new PyInt(request.DifficultyTier)),
            ("spawn_table_id", new PyInt(request.SpawnTableId)),
            ("repetitions", new PyInt(request.Repetitions)))));
        var staff = new ClientSession();
        staff.Set("accountRole", new PyLong(GameMasterRoles.Staff));
        var abyssal = Assert.IsType<PyDict>(await ((IService)abyssalService).CallAsync(new ServiceCall
        {
            Method = "generate_abyss_npc_spawn_report",
            Args = [new PyInt(172), new PyInt(50), new PyInt(35)],
            Session = staff,
        }));
        Assert.Equal(new PyInt(172), Field(abyssal, "difficulty_tier"));
        Assert.Equal(new PyInt(50), Field(abyssal, "spawn_table_id"));
        Assert.Equal(new PyInt(35), Field(abyssal, "repetitions"));

        var dungeon = Assert.IsType<PyObject>(await ((IService)new DungeonExplorationMgrService(
            nowUnixMs: () => 1_700_000_000_000L)).CallAsync(Call("GetMyEscalatingPathDetails")));
        var cachedArgs = Assert.IsType<PyTuple>(dungeon.Args);
        Assert.Equal(3, cachedArgs.Items.Count);
        Assert.IsType<PySubStream>(cachedArgs.Items[1]);

        Assert.Empty(Assert.IsType<PyList>(await ((IService)new MiningScanMgrService()).CallAsync(Call("perform_scan"))).Items);
        Assert.Empty(Assert.IsType<PyDict>(await ((IService)new NodeGraphService()).CallAsync(Call("qa_subscribe"))).Entries);
        Assert.Same(PyNone.Instance, await ((IService)new NodeGraphService()).CallAsync(Call("process_client_graph_message")));
        Assert.Same(PyBool.False, await ((IService)new PublicQaToolsServerService()).CallAsync(Call("CanGiveItemForMultifit")));
        Assert.Same(PyNone.Instance, await ((IService)new PublicQaToolsServerService()).CallAsync(Call("SlashCmd")));

        var treaties = Assert.IsType<PyTuple>(await ((IService)new PeaceTreatyMgrService()).CallAsync(Call("GetPeaceTreatiesForSession")));
        Assert.Equal(2, treaties.Items.Count);
        Assert.All(treaties.Items, value =>
        {
            var rowset = Assert.IsType<PyObjectEx>(value);
            Assert.Equal(ObjectExKind.Ex2, rowset.Kind);
            Assert.Empty(rowset.List);
        });

        var community = Assert.IsType<PyObject>(await ((IService)new CorpFittingMgrService(NoFittings)).CallAsync(Call("GetCommunityFittings")));
        Assert.Empty(Assert.IsType<PyDict>(Assert.IsType<PySubStream>(Assert.IsType<PyTuple>(community.Args).Items[1]).Decoded).Entries);
        var agency = (IService)new CustomAgencyProviderService();
        Assert.Empty(Assert.IsType<PyList>(await agency.CallAsync(Call("get_content_data"))).Items);
        Assert.Same(PyNone.Instance, await agency.CallAsync(Call("warp_to_content", args: [new PyInt(42)])));
        Assert.Same(PyBool.False, await ((IService)new EpicArcStatusService()).CallAsync(Call("AgentHasEpicMissionsForCharacter", args: [new PyInt(300)])));
        // unwired: an explicit user error, never PyNone (which the client reads as an activation that went through)
        var superWeapon = (IService)new SuperWeaponMgrService();
        var point = await Assert.ThrowsAsync<Eve.Services.MachoWrappedException>(async () => await superWeapon.CallAsync(Call("ActivateSinglePointTargetedModule", args: [new PyInt(5), new PyInt(6), new PyStr("target")])));
        Assert.Equal("Superweapon activation is not wired on this server.", NotifyText(point));
        var slash = await Assert.ThrowsAsync<Eve.Services.MachoWrappedException>(async () => await superWeapon.CallAsync(Call("ActivateSlashModule", args: [new PyInt(5), new PyStr("start"), new PyStr("end")])));
        Assert.Equal("Superweapon activation is not wired on this server.", NotifyText(slash));

        var tourney = (IService)new TourneyMgrService();
        var referee = new ClientSession();
        referee.Set("accountRole", new PyLong(GameMasterRoles.Tournament));
        var setup = Assert.IsType<PyTuple>(await tourney.CallAsync(Call("GetTourneySetup", referee)));
        Assert.Equal(3, setup.Items.Count);
        Assert.Empty(Assert.IsType<PyDict>(setup.Items[0]).Entries);
        Assert.Empty(Assert.IsType<PyDict>(setup.Items[1]).Entries);
        Assert.Empty(Assert.IsType<PyList>(setup.Items[2]).Items);
        var shipList = Assert.IsType<PyDict>(await tourney.CallAsync(Call("QueryShipList", args: [new PyInt(9)])));
        Assert.Empty(Assert.IsType<PyList>(Field(shipList, "allowedShipList")).Items);
        Assert.Empty(Assert.IsType<PyDict>(await tourney.CallAsync(Call("GetPotentialMatches", referee, args: [new PyInt(9)]))).Entries);
        Assert.Empty(Assert.IsType<PyDict>(await tourney.CallAsync(Call("GetAllCurrentSeriesMatchDetails", referee, args: [new PyInt(9)]))).Entries);
        var details = Assert.IsType<PyDict>(await tourney.CallAsync(Call("QueryTournamentDetails", referee, args: [new PyInt(9)])));
        Assert.Empty(Assert.IsType<PyList>(Field(details, "allowedShipList")).Items);
        Assert.Equal(new PyInt(0), Field(details, "maximumPointsMatch"));
        Assert.Equal(new PyInt(600), Field(details, "matchLength"));
        Assert.Equal(new PyInt(300), Field(details, "overtimeLength"));
        Assert.Same(PyNone.Instance, Field(details, "externalRulesetID"));
    }

    [Fact]
    public async Task Escalation_details_read_refuses_client_arguments_before_the_callback()
    {
        var callbackCalls = 0;
        var service = (IService)new DungeonExplorationMgrService(
            readDetails: (_, _) =>
            {
                callbackCalls++;
                return ValueTask.FromResult<PyValue?>(PyNone.Instance);
            });
        foreach (var call in new[]
        {
            Call("GetMyEscalatingPathDetails", args: [new PyInt(1)]),
            new ServiceCall { Method = "GetMyEscalatingPathDetails", Args = [], Kwargs = new PyDict([]), Session = new ClientSession() },
        })
        {
            var refusal = await Assert.ThrowsAsync<MachoWrappedException>(() => service.CallAsync(call).AsTask());
            Assert.Equal(MachoErrors.UserErrorClass, refusal.Error.ClassName);
            Assert.Equal("DUNGEON_EXPLORATION_ARGUMENTS_INVALID", refusal.Error.UserErrorMessage);
        }

        Assert.Equal(0, callbackCalls);
    }

    [Fact]
    public async Task Epic_arc_status_refuses_malformed_agent_ids_before_callback()
    {
        var callbackCalls = 0;
        IService service = new EpicArcStatusService((_, characterId, _) =>
        {
            Assert.Equal(42, characterId);
            callbackCalls++;
            return ValueTask.FromResult(true);
        });
        var session = new ClientSession { CharacterId = 42 };
        foreach (var call in new[]
        {
            new ServiceCall { Method = "AgentHasEpicMissionsForCharacter", Args = [], Session = session },
            new ServiceCall { Method = "AgentHasEpicMissionsForCharacter", Args = [new PyInt(300), new PyInt(42)], Session = session },
            new ServiceCall { Method = "AgentHasEpicMissionsForCharacter", Args = [new PyInt(300)], Kwargs = Py.Dict(("characterID", new PyInt(42))), Session = session },
        })
        {
            var error = await Assert.ThrowsAsync<MachoWrappedException>(() => service.CallAsync(call).AsTask());
            Assert.Equal("EPIC_ARC_STATUS_ARGUMENTS_INVALID", error.Error.UserErrorMessage);
        }

        foreach (var invalid in new PyValue[] { new PyInt(0), new PyInt(-1), new PyReal(300), PyNone.Instance })
        {
            var error = await Assert.ThrowsAsync<MachoWrappedException>(() => service.CallAsync(Call(
                "AgentHasEpicMissionsForCharacter", session, invalid)).AsTask());
            Assert.Equal("EPIC_ARC_STATUS_AGENT_INVALID", error.Error.UserErrorMessage);
        }

        Assert.Equal(0, callbackCalls);
        Assert.Equal(PyBool.True, await service.CallAsync(Call("AgentHasEpicMissionsForCharacter", session, new PyLong(300))));
        Assert.Equal(1, callbackCalls);
    }

    [Fact]
    public async Task Abyssal_spawn_report_requires_staff_bounded_wire_inputs_and_a_provider()
    {
        var callbackCalls = 0;
        var service = (IService)new AbyssalContentManagerService((_, _) =>
        {
            callbackCalls++;
            return ValueTask.FromResult<PyValue?>(PyNone.Instance);
        });
        var player = new ClientSession();
        var staff = new ClientSession();
        staff.Set("accountRole", new PyLong(GameMasterRoles.Staff));
        var calls = new[]
        {
            new ServiceCall { Method = "generate_abyss_npc_spawn_report", Args = [new PyInt(172), new PyInt(50), new PyInt(35)], Session = player },
            new ServiceCall { Method = "generate_abyss_npc_spawn_report", Args = [], Session = staff },
            new ServiceCall { Method = "generate_abyss_npc_spawn_report", Args = [new PyReal(172), new PyInt(50), new PyInt(35)], Session = staff },
            new ServiceCall { Method = "generate_abyss_npc_spawn_report", Args = [new PyInt(171), new PyInt(50), new PyInt(35)], Session = staff },
            new ServiceCall { Method = "generate_abyss_npc_spawn_report", Args = [new PyInt(172), new PyInt(0), new PyInt(35)], Session = staff },
            new ServiceCall { Method = "generate_abyss_npc_spawn_report", Args = [new PyInt(172), new PyInt(50), new PyInt(1001)], Session = staff },
            new ServiceCall { Method = "generate_abyss_npc_spawn_report", Args = [new PyInt(172), new PyInt(50), new PyInt(35)], Kwargs = new PyDict([]), Session = staff },
        };

        foreach (var call in calls)
        {
            var refusal = await Assert.ThrowsAsync<MachoWrappedException>(() => service.CallAsync(call).AsTask());
            Assert.Equal(MachoErrors.UserErrorClass, refusal.Error.ClassName);
            Assert.StartsWith("ABYSSAL_SPAWN_REPORT_", refusal.Error.UserErrorMessage);
        }

        Assert.Equal(0, callbackCalls);
        var unwired = (IService)new AbyssalContentManagerService();
        var missingProvider = await Assert.ThrowsAsync<MachoWrappedException>(() => unwired.CallAsync(new ServiceCall
        {
            Method = "generate_abyss_npc_spawn_report",
            Args = [new PyInt(172), new PyInt(50), new PyInt(35)],
            Session = staff,
        }).AsTask());
        Assert.Equal("ABYSSAL_SPAWN_REPORT_UNAVAILABLE", missingProvider.Error.UserErrorMessage);
    }

    [Fact]
    public async Task Additional_services_are_registered_and_forward_typed_callback_data()
    {
        var session = new ClientSession();
        session.Set("charid", new PyInt(42));
        ClientSession? fittingSession = null;
        CustomAgencyContentRequest? agencyRequest = null;
        ClientSession? warpSession = null;
        long warpedContentId = 0;
        long queriedAgentId = 0;
        long queriedCharacterId = 0;
        SuperWeaponPointRequest? pointRequest = null;
        SuperWeaponSlashRequest? slashRequest = null;
        TourneyQueryRequest? tourneyRequest = null;

        var services = CoreServices.Create(
            new PolicyOmegaAccounts(),
            () => 0,
            customAgencyProviderRpcCallbacks: new CustomAgencyProviderRpcCallbacks(
                ReadContentAsync: (request, _) =>
                {
                    agencyRequest = request;
                    return ValueTask.FromResult<IReadOnlyList<PyValue>>([new PyStr("agency content")]);
                },
                WarpToContentAsync: (contentId, actualSession, _) =>
                {
                    warpedContentId = contentId;
                    warpSession = actualSession;
                    return ValueTask.CompletedTask;
                }),
            readEpicArcStatus: (agentId, characterId, _) =>
            {
                queriedAgentId = agentId;
                queriedCharacterId = characterId;
                return ValueTask.FromResult(true);
            },
            superWeaponRpcCallbacks: new SuperWeaponRpcCallbacks(
                ActivatePointTargetedAsync: (request, _) =>
                {
                    pointRequest = request;
                    return ValueTask.FromResult(true);
                },
                ActivateSlashAsync: (request, _) =>
                {
                    slashRequest = request;
                    return ValueTask.FromResult(true);
                }),
            tourneyQueryCallback: (request, _) =>
            {
                tourneyRequest = request;
                return ValueTask.FromResult<PyValue?>(new PyStr("tournament details"));
            });

        var byName = services.ToDictionary(service => service.Name);
        var corp = new CorpFittingMgrService(NoFittings, (actualSession, _) =>
        {
            fittingSession = actualSession;
            return ValueTask.FromResult<IReadOnlyDictionary<long, PyValue>>(new Dictionary<long, PyValue>
            {
                [17] = Py.KeyVal(("fittingID", new PyLong(17)), ("name", new PyStr("community fitting")))
            });
        });
        var community = Assert.IsType<PyObject>(await ((IService)corp).CallAsync(Call("GetCommunityFittings", session)));
        Assert.Equal(ObjectCaching.ResultClass, JsSemantics.StringValue(community.Name));
        var communityFits = Assert.IsType<PyDict>(Assert.IsType<PySubStream>(Assert.IsType<PyTuple>(community.Args).Items[1]).Decoded);
        var fitting = Assert.Single(communityFits.Entries);
        Assert.Equal(new PyLong(17), fitting.Key);
        Assert.Equal("community fitting", Assert.IsType<PyStr>(Field(Assert.IsType<PyDict>(Assert.IsType<PyObject>(fitting.Value).Args), "name")).Value);
        Assert.Same(session, fittingSession);

        var content = Assert.IsType<PyList>(await byName["custom_agency_provider"].CallAsync(Call("get_content_data", session)));
        Assert.Equal(new PyStr("agency content"), Assert.Single(content.Items));
        Assert.Same(session, agencyRequest!.Session);
        Assert.Empty(agencyRequest.Arguments);
        Assert.Same(PyNone.Instance, await byName["custom_agency_provider"].CallAsync(Call("warp_to_content", session, new PyInt(88))));
        Assert.Equal(88, warpedContentId);
        Assert.Same(session, warpSession);

        Assert.Same(PyBool.True, await byName["epicArcStatus"].CallAsync(Call("AgentHasEpicMissionsForCharacter", session, new PyInt(300))));
        Assert.Equal(300, queriedAgentId);
        Assert.Equal(42, queriedCharacterId);

        var pointDestination = new PyTuple([new PyInt(1), new PyInt(2), new PyInt(3)]);
        Assert.Equal(new PyInt(1), await byName["superWeaponMgr"].CallAsync(Call("ActivateSinglePointTargetedModule", session,
            new PyInt(5), new PyInt(6), pointDestination)));
        Assert.Equal(5, pointRequest!.ModuleId);
        Assert.Equal(6, pointRequest.EffectId);
        Assert.Equal(pointDestination, pointRequest.Destination);
        Assert.Same(session, pointRequest.Session);
        Assert.Equal(new PyInt(1), await byName["superWeaponMgr"].CallAsync(Call("ActivateSlashModule", session,
            new PyInt(7), new PyStr("start"), new PyStr("end"))));
        Assert.Equal(7, slashRequest!.ModuleId);
        Assert.Equal(new PyStr("start"), slashRequest.StartPoint);
        Assert.Equal(new PyStr("end"), slashRequest.EndPoint);

        session.Set("accountRole", new PyLong(GameMasterRoles.Tournament));
        Assert.Equal(new PyStr("tournament details"), await byName["tourneyMgr"].CallAsync(Call("QueryTournamentDetails", session, new PyInt(12))));
        Assert.Equal(TourneyQuery.QueryTournamentDetails, tourneyRequest!.Query);
        Assert.Equal(12, tourneyRequest.TournamentId);
        Assert.Same(session, tourneyRequest.Session);
    }

    [Fact]
    public async Task Custom_agency_provider_refuses_client_selected_or_malformed_content_targets()
    {
        var callbackCalls = 0;
        var service = (IService)new CustomAgencyProviderService(new CustomAgencyProviderRpcCallbacks(
            ReadContentAsync: (_, _) =>
            {
                callbackCalls++;
                return ValueTask.FromResult<IReadOnlyList<PyValue>>([]);
            },
            WarpToContentAsync: (_, _, _) =>
            {
                callbackCalls++;
                return ValueTask.CompletedTask;
            }));
        var session = new ClientSession();
        var calls = new[]
        {
            Call("get_content_data", session, new PyInt(1)),
            Call("warp_to_content", session),
            Call("warp_to_content", session, new PyReal(42.5)),
            Call("warp_to_content", session, new PyLong(0)),
            new ServiceCall { Method = "get_content_data", Args = [], Kwargs = new PyDict([]), Session = session },
        };

        foreach (var call in calls)
        {
            var refusal = await Assert.ThrowsAsync<MachoWrappedException>(() => service.CallAsync(call).AsTask());
            Assert.Equal(MachoErrors.UserErrorClass, refusal.Error.ClassName);
            Assert.StartsWith("CUSTOM_AGENCY_", refusal.Error.UserErrorMessage);
        }

        Assert.Equal(0, callbackCalls);
    }

    [Fact]
    public async Task Keeper_and_nodegraph_callbacks_receive_typed_requests()
    {
        var session = new ClientSession();
        session.Set("charid", new PyInt(20));
        session.Set("solarsystemid2", new PyInt(30000142));
        long? actualCharacterId = null;
        long? actualSiteId = null;
        var keeper = new KeeperService(new KeeperRpcCallbacks(
            ReadOperationSpawnpointSolarSystemAsync: (characterId, siteId, _) =>
            {
                actualCharacterId = characterId;
                actualSiteId = siteId;
                return ValueTask.FromResult<long?>(30000142);
            }));

        Assert.Equal(new PyInt(30000142), await ((IService)keeper).CallAsync(Call(
            "GetOperationSpawnpointSolarSystem", session, new PyInt(901))));
        Assert.Equal(20, actualCharacterId);
        Assert.Equal(901, actualSiteId);

        var currentDungeon = Py.Tuple(new PyInt(5001), new PyInt(17), new PyInt(81), Py.Dict());
        ClientSession? currentDungeonSession = null;
        var currentDungeonKeeper = new KeeperService(new KeeperRpcCallbacks(
            ReadCurrentDungeonAsync: (actualSession, _) =>
            {
                currentDungeonSession = actualSession;
                return ValueTask.FromResult<PyValue?>(currentDungeon);
            }));
        Assert.Equal(currentDungeon, await ((IService)currentDungeonKeeper).CallAsync(Call(
            "GetCurrentDungeonForCharacter", session)));
        Assert.Same(session, currentDungeonSession);
        Assert.Same(PyNone.Instance, await ((IService)currentDungeonKeeper).CallAsync(Call("GetLevelEditor", session)));
        Assert.Same(PyNone.Instance, await ((IService)new KeeperService()).CallAsync(Call(
            "GetOperationSpawnpointSolarSystem", session, new PyInt(901))));
        Assert.Same(PyBool.False, await ((IService)new KeeperService()).CallAsync(Call(
            "IsOperationSite", session, new PyInt(901))));
        var missingGateRuntime = await Assert.ThrowsAsync<MachoWrappedException>(async () =>
            await ((IService)new KeeperService()).CallAsync(Call(
                "ActivateAccelerationGate", session, new PyInt(902))));
        Assert.Equal("DeniedShipChanged", missingGateRuntime.Error.UserErrorMessage);

        NodeGraphRequest? observed = null;
        var nodeGraph = new NodeGraphService((request, _) =>
        {
            observed = request;
            return ValueTask.CompletedTask;
        });
        Assert.Same(PyNone.Instance, await ((IService)nodeGraph).CallAsync(Call(
            "process_client_graph_message", session,
            new PyInt(1), new PyStr("message"), new PyStr("client_health"))));
        Assert.Equal(NodeGraphOperation.ProcessClientGraphMessage, observed!.Operation);
        Assert.Same(session, observed.Session);

        observed = null;
        await ((IService)nodeGraph).CallAsync(Call(
            "process_client_graph_message", session,
            new PyInt(1), new PyStr("message"), new PyStr("server_local")));
        Assert.Null(observed);
    }

[Fact]
    public async Task Every_nodegraph_qa_rpc_refuses_non_staff_before_forwarding()
    {
        var methods = new (string Method, PyValue Refusal)[]
        {
            ("qa_subscribe", new PyDict([])),
            ("qa_unsubscribe", PyNone.Instance),
            ("qa_start_node_graph", PyNone.Instance),
            ("qa_stop_node_graph", PyNone.Instance),
            ("qa_start_node", PyNone.Instance),
            ("qa_stop_node", PyNone.Instance),
            ("qa_stop_active_nodes", PyNone.Instance),
        };
        var forwarded = 0;
        var service = (IService)new NodeGraphService((_, _) =>
        {
            forwarded++;
            return ValueTask.CompletedTask;
        });

        foreach (var (method, refusal) in methods)
        {
            var nonStaff = new ClientSession();
            nonStaff.Set("role", new PyLong(1L << 52));
            nonStaff.Set("rolesAtAll", new PyLong(1L << 52));
            var result = await service.CallAsync(Call(method, nonStaff));
            Assert.Equal(refusal, result);
        }

        Assert.Equal(0, forwarded);
    }

    [Fact]
    public async Task Nodegraph_rpc_shapes_match_evelogic_calls_and_evejs_fallbacks()
    {
        var session = new ClientSession();
        session.Set("accountRole", new PyLong(1L << 52));
        var kwargs = new PyDict([
            new KeyValuePair<PyValue, PyValue>(new PyStr("source"), new PyStr("client")),
        ]);
        var calls = new (string Method, NodeGraphOperation Operation, PyValue[] Args, bool ReturnsEmptyDict)[]
        {
            ("process_client_graph_message", NodeGraphOperation.ProcessClientGraphMessage,
                [new PyInt(10), new PyInt(20), new PyStr("client_health"), new PyStr("ok")], false),
            ("process_client_blackboard_request", NodeGraphOperation.ProcessClientBlackboardRequest,
                [new PyInt(10), new PyInt(20), new PyStr("health")], false),
            ("qa_subscribe", NodeGraphOperation.QaSubscribe, [], true),
            ("qa_unsubscribe", NodeGraphOperation.QaUnsubscribe, [], false),
            ("qa_start_node_graph", NodeGraphOperation.QaStartNodeGraph, [new PyInt(20)], false),
            ("qa_stop_node_graph", NodeGraphOperation.QaStopNodeGraph, [new PyInt(20)], false),
            ("qa_start_node", NodeGraphOperation.QaStartNode, [new PyInt(20), new PyInt(3)], false),
            ("qa_stop_node", NodeGraphOperation.QaStopNode, [new PyInt(20), new PyInt(3)], false),
            ("qa_stop_active_nodes", NodeGraphOperation.QaStopActiveNodes, [new PyInt(20)], false),
        };
        var observed = new List<NodeGraphRequest>();
        var service = (IService)new NodeGraphService((request, _) =>
        {
            observed.Add(request);
            return ValueTask.CompletedTask;
        });

        foreach (var (method, operation, args, returnsEmptyDict) in calls)
        {
            var call = new ServiceCall { Method = method, Args = args, Kwargs = kwargs, Session = session };
            var fallback = await ((IService)new NodeGraphService()).CallAsync(call);
            if (returnsEmptyDict)
                Assert.Empty(Assert.IsType<PyDict>(fallback).Entries);
            else
                Assert.Same(PyNone.Instance, fallback);

            var callbackCount = observed.Count;
            var result = await service.CallAsync(call);
            if (returnsEmptyDict)
                Assert.Empty(Assert.IsType<PyDict>(result).Entries);
            else
                Assert.Same(PyNone.Instance, result);

            Assert.Equal(callbackCount + 1, observed.Count);
            var request = observed[callbackCount];
            Assert.Equal(operation, request.Operation);
            Assert.Equal(args, request.Arguments);
            Assert.Same(kwargs, request.KeywordArguments);
            Assert.Same(session, request.Session);
        }
    }

    private static PyValue Field(PyDict source, string name) =>
        source.Entries.Single(entry => entry.Key == new PyStr(name)).Value;

    private sealed class PolicyOmegaAccounts : IOmegaAccountStore
    {
        public string? GetOmegaExpiry(long accountId) => OmegaLicenses.DefaultOmegaExpiryText;
    }

    /// <summary>The text a CustomNotify user error shows the client (its "notify" argument).</summary>
    private static string? NotifyText(Eve.Services.MachoWrappedException error) =>
        error.Error.Payload is Eve.Marshal.PyObjectEx { Header: Eve.Marshal.PyTuple { Items: [_, Eve.Marshal.PyTuple { Items: [_, Eve.Marshal.PyDict arguments] }, ..] } }
            && arguments.Entries.FirstOrDefault(entry => entry.Key is Eve.Marshal.PyStr { Value: "notify" }).Value is Eve.Marshal.PyStr text
                ? text.Value
                : null;
}
