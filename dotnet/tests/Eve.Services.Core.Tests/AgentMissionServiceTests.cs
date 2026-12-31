using System.Text.Json.Nodes;
using Eve.Agents;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;

namespace Eve.Services.Core.Tests;

public sealed class AgentMissionServiceTests
{
    [Fact]
    public async Task The_journal_reads_one_snapshot_and_warp_uses_the_selected_agents_instance()
    {
        const long owner = 101;
        var reads = 0;
        var content = new AgentMissionContent(900, 901, "Encounter", "encounter", false);
        AgentMissionRecord Held(long agent, long instance) => new(owner, agent, AgentMissionState.Accepted, content,
            DateTimeOffset.UnixEpoch, null, DateTimeOffset.UnixEpoch, null, null, null, DungeonInstanceId: instance);
        var snapshot = AgentMissionStoreRecords.Overlay(null, [Held(201, 51), Held(202, 74)]);
        AgentMissionTravelTarget? arrival = null;
        var service = CreateAgentRpcService((id, _) =>
        {
            Assert.Equal(owner, id);
            reads++;
            return ValueTask.FromResult<JsonObject?>(snapshot);
        }, new AgentMissionRpcCallbacks(
            ReadAgents: _ => MissionAgents(202),
            ReadHeldMission: (_, _, _) => throw new InvalidOperationException("The journal already has the mission records"),
            ReadMissionDungeon: (_, _, record, _) =>
                ValueTask.FromResult<MissionDungeonLocation?>(new(3001, record["dungeonInstanceID"]!.GetValue<long>(), 2, 3)),
            TravelToLocation: (_, target, _, _, _, _, _) => { arrival = target; return ValueTask.CompletedTask; }));
        var session = new ClientSession();
        session.Set("charid", new PyInt(owner));
        var journal = Assert.IsType<PyTuple>(await service.CallAsync(RpcCall("GetMyJournalDetails", session)));
        var rows = Assert.IsType<PyList>(journal.Items[0]).Items;
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row => Assert.Single(Assert.IsType<PyList>(Assert.IsType<PyTuple>(row).Items[6]).Items));
        Assert.Equal(1, reads);
        var binding = await service.CallAsync(RpcCall("MachoBindObject", session, new PyInt(202), PyNone.Instance));
        await service.CallAsync(new ServiceCall
        {
            Method = "WarpToLocation", Session = session, BoundObjectId = Assert.Single(BoundObjects.Registrations(binding)).Oid,
            Args = [new PyStr("dungeon"), new PyInt(0), new PyInt(0), PyBool.False, PyNone.Instance, PyNone.Instance],
        });
        Assert.Equal(new AgentMissionTravelTarget(3001, null, 74, 2, 3), arrival);
    }

    [Fact]
    public async Task Epic_status_uses_native_history_even_when_there_is_no_legacy_mission_record()
    {
        const long date = 133801234567890123;
        var history = new EpicMissionHistory(JsonNode.Parse("""{"10":{"21":{"acceptedDate":"133801234567890123"}}}""")!.AsObject(),
            new HashSet<long> { 10 });
        var service = CreateAgentRpcService(rpcCallbacks: new AgentMissionRpcCallbacks(ReadEpicArcHistory: (id, _) =>
        {
            Assert.Equal(101, id);
            return ValueTask.FromResult(history);
        }));
        var session = new ClientSession();
        session.Set("charid", new PyInt(101));
        Assert.Equal(NumericDict((10, NumericDict((21, Py.KeyVal(("acceptedDate", Py.FileTimeLong(date)),
            ("completedDate", PyNone.Instance), ("quitDate", PyNone.Instance), ("nameID", PyNone.Instance)))))),
            await service.CallAsync(RpcCall("GetMyEpicArcStatus", session)));
    }

    [Fact]
    public async Task Completed_career_agent_reads_use_the_selected_character_state()
    {
        const long firstCharacterId = 90000001;
        const long secondCharacterId = 90000002;
        const long firstAgentId = 7001;
        const long secondAgentId = 7002;
        var states = new Dictionary<long, JsonObject>
        {
            [firstCharacterId] = JsonNode.Parse("""{"completedCareerAgentIDs":{"7001":true}}""")!.AsObject(),
            [secondCharacterId] = JsonNode.Parse("""{"completedCareerAgentIDs":{"7002":true}}""")!.AsObject(),
        };
        var service = CreateAgentRpcService((characterId, _) =>
            ValueTask.FromResult<JsonObject?>(states[characterId].DeepClone().AsObject()));
        var agentIds = new PyList([new PyInt(firstAgentId), new PyInt(secondAgentId)]);
        var firstSession = new ClientSession();
        firstSession.Set("charid", new PyInt(firstCharacterId));
        var secondSession = new ClientSession();
        secondSession.Set("charid", new PyInt(secondCharacterId));

        Assert.Equal(NumericDict((firstAgentId, PyBool.True), (secondAgentId, PyBool.False)),
            await service.CallAsync(RpcCall("GetCompletedCareerAgentIDs", firstSession, agentIds)));
        Assert.Equal(NumericDict((firstAgentId, PyBool.False), (secondAgentId, PyBool.True)),
            await service.CallAsync(RpcCall("GetCompletedCareerAgentIDs", secondSession, agentIds)));
    }

    [Fact]
    public async Task GetMyJournalDetails_projects_saved_missions_bookmarks_and_research_to_the_wire_shape()
    {
        const long characterId = 90000001;
        const long firstAgentId = 7001;
        const long secondAgentId = 7002;
        const long bookmarkId = 99001;
        const long missionFileTime = 133801234567890123;
        var state = JsonNode.Parse("""
            {
              "missionsByAgentID": {
                "7002": {
                  "agentID": 7002,
                  "runtimeStatus": "accepted",
                  "missionNameID": 123456,
                  "missionTypeLabel": "UI/Agents/StandardMission/Encounter",
                  "importantMission": false,
                  "expiresAtFileTime": "133801234567890123",
                  "objectiveMode": "dungeon",
                  "contentID": "123456",
                  "bookmarkIDsByRole": {},
                  "remoteCompletable": false,
                  "clientMissionRecord": { "remoteOfferable": true }
                },
                "7001": {
                  "agentID": 7001,
                  "runtimeStatus": "offered",
                  "missionTitle": "Courier Assignment",
                  "missionTypeLabel": "UI/Agents/StandardMission/Courier",
                  "importantMission": true,
                  "expiresAtFileTime": "133801234567890123",
                  "objectiveMode": "transport",
                  "contentID": "courier-12",
                  "bookmarkIDsByRole": { "destination": 99001 },
                  "remoteCompletable": true,
                  "clientMissionRecord": { "remoteOfferable": false }
                }
              }
            }
            """)!.AsObject();
        var originalState = state.ToJsonString();
        var bookmarks = new Dictionary<long, JsonObject>
        {
            [bookmarkId] = JsonNode.Parse("""
                {
                  "itemID": 600001,
                  "typeID": 5,
                  "locationID": 30000142,
                  "creatorID": 7001,
                  "created": "133801234500000000",
                  "x": 1.25,
                  "y": 2.5,
                  "z": 3.75,
                  "metadata": {
                    "agentID": 7001,
                    "hint": "Mission destination",
                    "locationType": "destination",
                    "role": "destination",
                    "solarsystemID": 30000142
                  }
                }
                """)!.AsObject(),
        };
        IReadOnlyList<long>? requestedBookmarkIds = null;
        long? missionStateCharacter = null;
        long? researchCharacter = null;
        var service = new AgentMissionService(
            (id, _) =>
            {
                missionStateCharacter = id;
                return ValueTask.FromResult<JsonObject?>(id == characterId ? state : null);
            },
            (id, ids, _) =>
            {
                Assert.Equal(characterId, id);
                requestedBookmarkIds = ids;
                return ValueTask.FromResult<IReadOnlyDictionary<long, JsonObject>>(bookmarks);
            },
            (id, _) =>
            {
                researchCharacter = id;
                return ValueTask.FromResult<JsonArray?>(JsonNode.Parse("""
                    [[8001, 3339, 24.5, 3.25, 5, 0, 600001]]
                    """)!.AsArray());
            });

        var result = await service.CallAsync(Call(characterId));

        var journal = Assert.IsType<PyTuple>(result);
        Assert.Equal(2, journal.Items.Count);
        Assert.Equal(characterId, missionStateCharacter);
        Assert.Equal(characterId, researchCharacter);
        Assert.Equal([bookmarkId], requestedBookmarkIds);

        var missions = Assert.IsType<PyList>(journal.Items[0]);
        Assert.Equal(2, missions.Items.Count);
        var offered = Assert.IsType<PyTuple>(missions.Items[0]);
        Assert.Equal(10, offered.Items.Count);
        Assert.Equal(new PyInt(1), offered.Items[0]);
        Assert.Equal(new PyInt(1), offered.Items[1]);
        Assert.Equal(new PyStr("UI/Agents/MissionTypes/Courier"), offered.Items[2]);
        Assert.Equal(new PyStr("Courier Assignment"), offered.Items[3]);
        Assert.Equal(new PyInt(firstAgentId), offered.Items[4]);
        Assert.Equal(new PyLong(missionFileTime), offered.Items[5]);
        Assert.Equal(new PyInt(0), offered.Items[7]);
        Assert.Equal(new PyInt(1), offered.Items[8]);
        Assert.Equal(new PyStr("courier-12"), offered.Items[9]);

        var missionBookmarks = Assert.IsType<PyList>(offered.Items[6]);
        var bookmark = Assert.IsType<PyObject>(Assert.Single(missionBookmarks.Items));
        Assert.Equal(new PyStr("util.KeyVal"), bookmark.Name);
        Assert.Equal(new PyInt(600001), Field(bookmark, "itemID"));
        Assert.Equal(new PyInt(7001), Field(bookmark, "agentID"));
        Assert.Equal(new PyStr("Mission destination"), Field(bookmark, "hint"));
        Assert.Equal(new PyLong(133801234500000000), Field(bookmark, "created"));
        Assert.Equal(new PyReal(1.25), Field(bookmark, "x"));

        var accepted = Assert.IsType<PyTuple>(missions.Items[1]);
        Assert.Equal(new PyInt(2), accepted.Items[0]);
        Assert.Equal(new PyInt(0), accepted.Items[1]);
        Assert.Equal(new PyInt(secondAgentId), accepted.Items[4]);
        Assert.Equal(new PyInt(123456), accepted.Items[9]);
        Assert.Empty(Assert.IsType<PyList>(accepted.Items[6]).Items);

        var research = Assert.IsType<PyList>(journal.Items[1]);
        var researchProject = Assert.IsType<PyTuple>(Assert.Single(research.Items));
        Assert.Equal(7, researchProject.Items.Count);
        Assert.Equal(new PyInt(8001), researchProject.Items[0]);
        Assert.Equal(new PyInt(3339), researchProject.Items[1]);
        Assert.Equal(new PyReal(24.5), researchProject.Items[2]);
        Assert.Equal(new PyReal(3.25), researchProject.Items[3]);
        Assert.Equal(new PyInt(5), researchProject.Items[4]);
        Assert.Equal(new PyInt(0), researchProject.Items[5]);
        Assert.Equal(new PyInt(600001), researchProject.Items[6]);
        Assert.Equal(originalState, state.ToJsonString());
    }

    [Fact]
    public async Task GetMyJournalDetails_excludes_completed_missions_for_bound_and_unbound_reads()
    {
        const long characterId = 90000042;
        const long offeredAgentId = 7042;
        const long acceptedAgentId = 7043;
        const long completedAgentId = 7044;
        var state = JsonNode.Parse("""
            {
              "missionsByAgentID": {
                "7042": {
                  "agentID": 7042,
                  "runtimeStatus": "offered",
                  "missionTitle": "Offered courier",
                  "missionTypeLabel": "UI/Agents/StandardMission/Courier",
                  "objectiveMode": "transport",
                  "contentID": "offered-courier",
                  "bookmarkIDsByRole": {}
                },
                "7043": {
                  "agentID": 7043,
                  "runtimeStatus": "accepted",
                  "missionTitle": "Accepted courier",
                  "missionTypeLabel": "UI/Agents/StandardMission/Courier",
                  "objectiveMode": "transport",
                  "contentID": "accepted-courier",
                  "bookmarkIDsByRole": {}
                },
                "7044": {
                  "agentID": 7044,
                  "runtimeStatus": "completed",
                  "missionTitle": "Completed courier",
                  "missionTypeLabel": "UI/Agents/StandardMission/Courier",
                  "objectiveMode": "transport",
                  "contentID": "completed-courier",
                  "bookmarkIDsByRole": {}
                }
              }
            }
            """)!.AsObject();
        static AgentMissionAgentData MissionAgent(long agentId) => new(
            agentId, 2, 22, 1, 6000031, 1000031, false, false, null, false,
            "courier", "", null, null, null, 30000142, null, null, null);
        IReadOnlyList<AgentMissionAgentData> agents =
            [MissionAgent(offeredAgentId), MissionAgent(acceptedAgentId), MissionAgent(completedAgentId)];
        var service = CreateAgentRpcService(
            (id, _) => ValueTask.FromResult<JsonObject?>(id == characterId ? state : null),
            new AgentMissionRpcCallbacks(ReadAgents: _ => ValueTask.FromResult(agents)));
        var session = new ClientSession();
        session.Set("charid", new PyInt(characterId));

        var unbound = Assert.IsType<PyTuple>(await service.CallAsync(RpcCall("GetMyJournalDetails", session)));
        var missionRows = Assert.IsType<PyList>(unbound.Items[0]);
        Assert.Collection(
            missionRows.Items,
            row =>
            {
                var mission = Assert.IsType<PyTuple>(row);
                Assert.Equal(new PyInt(1), mission.Items[0]);
                Assert.Equal(new PyInt(offeredAgentId), mission.Items[4]);
            },
            row =>
            {
                var mission = Assert.IsType<PyTuple>(row);
                Assert.Equal(new PyInt(2), mission.Items[0]);
                Assert.Equal(new PyInt(acceptedAgentId), mission.Items[4]);
            });

        var bound = Assert.IsType<PyTuple>(await service.CallAsync(RpcCall(
            "MachoBindObject", session, new PyInt(completedAgentId),
            Py.Tuple(new PyStr("GetMyJournalDetails"), Py.Tuple(), PyNone.Instance))));
        var boundJournal = Assert.IsType<PyTuple>(bound.Items[1]);
        Assert.Empty(Assert.IsType<PyList>(boundJournal.Items[0]).Items);
        var registration = Assert.Single(BoundObjects.Registrations(bound));
        service.OnBoundObjectReleased(registration.Oid, session);
    }

    [Fact]
    public async Task GetMyJournalDetails_returns_two_empty_lists_for_an_unselected_character_without_reading()
    {
        var reads = 0;
        var service = new AgentMissionService(
            (_, _) => { reads++; return ValueTask.FromResult<JsonObject?>(null); },
            (_, _, _) => { reads++; return ValueTask.FromResult<IReadOnlyDictionary<long, JsonObject>>(new Dictionary<long, JsonObject>()); },
            (_, _) => { reads++; return ValueTask.FromResult<JsonArray?>(null); });

        var result = await service.CallAsync(Call(0));

        var journal = Assert.IsType<PyTuple>(result);
        Assert.Equal(2, journal.Items.Count);
        Assert.Empty(Assert.IsType<PyList>(journal.Items[0]).Items);
        Assert.Empty(Assert.IsType<PyList>(journal.Items[1]).Items);
        Assert.Equal(0, reads);
    }

    [Fact]
    public async Task GetMyJournalDetails_keeps_research_rows_when_the_character_has_no_mission_state()
    {
        const long characterId = 90000002;
        var service = new AgentMissionService(
            (_, _) => ValueTask.FromResult<JsonObject?>(null),
            (_, _, _) => ValueTask.FromResult<IReadOnlyDictionary<long, JsonObject>>(new Dictionary<long, JsonObject>()),
            (id, _) =>
            {
                Assert.Equal(characterId, id);
                return ValueTask.FromResult<JsonArray?>(JsonNode.Parse("[[8002, 3340, 10, 0, 3, 0, null]]")!.AsArray());
            });
        var session = new ClientSession();
        session.Set("charid", new PyInt(characterId));

        var result = Assert.IsType<PyTuple>(await service.CallAsync(new ServiceCall
        {
            Method = "GetMyJournalDetails", Args = [], Session = session,
        }));

        Assert.Empty(Assert.IsType<PyList>(result.Items[0]).Items);
        var research = Assert.IsType<PyTuple>(Assert.Single(Assert.IsType<PyList>(result.Items[1]).Items));
        Assert.Equal(PyNone.Instance, research.Items[6]);
    }

    [Fact]
    public async Task GetMyJournalDetails_disables_remote_completion_when_the_character_is_at_the_agent()
    {
        const long characterId = 90000003;
        const long agentId = 7003;
        var state = JsonNode.Parse("""
            {
              "missionsByAgentID": {
                "7003": {
                  "agentID": 7003,
                  "runtimeStatus": "accepted",
                  "missionNameID": 123457,
                  "missionTypeLabel": "UI/Agents/StandardMission/Encounter",
                  "expiresAtFileTime": "133801234567890123",
                  "contentID": 123457,
                  "bookmarkIDsByRole": {},
                  "remoteCompletable": true
                }
              }
            }
            """)!.AsObject();
        var service = new AgentMissionService(
            (_, _) => ValueTask.FromResult<JsonObject?>(state),
            (_, _, _) => ValueTask.FromResult<IReadOnlyDictionary<long, JsonObject>>(new Dictionary<long, JsonObject>()),
            (_, _) => ValueTask.FromResult<JsonArray?>(null),
            (character, agent, session) =>
                character == characterId && agent == agentId &&
                session.Get("stationid") is PyInt station && station.Value == 60001234);

        var result = Assert.IsType<PyTuple>(await service.CallAsync(Call(characterId, stationId: 60001234)));
        var mission = Assert.IsType<PyTuple>(Assert.Single(Assert.IsType<PyList>(result.Items[0]).Items));

        Assert.Equal(new PyInt(0), mission.Items[8]);
    }

    [Fact]
    public async Task ReadMissionInfoItemsAsync_projects_an_accepted_mission_for_mission_tracker_rpcs()
    {
        const long characterId = 90000004;
        const long agentId = 7004;
        var state = JsonNode.Parse("""
            {
              "missionsByAgentID": {
                "7004": {
                  "runtimeStatus": "accepted",
                  "missionNameID": 123458,
                  "missionTypeLabel": "UI/Agents/StandardMission/Encounter",
                  "expiresAtFileTime": "133801234567890123",
                  "objectiveMode": "agent",
                  "contentID": "mission-4",
                  "bookmarkIDsByRole": {}
                }
              }
            }
            """)!.AsObject();
        var service = new AgentMissionService(
            (id, _) => ValueTask.FromResult<JsonObject?>(id == characterId ? state : null),
            (_, ids, _) =>
            {
                Assert.Empty(ids);
                return ValueTask.FromResult<IReadOnlyDictionary<long, JsonObject>>(new Dictionary<long, JsonObject>());
            },
            (_, _) => ValueTask.FromResult<JsonArray?>(null));
        var session = new ClientSession();
        session.Set("charid", new PyInt(characterId));

        var result = Assert.IsType<PyList>(await service.ReadMissionInfoItemsAsync(
            characterId, agentId, session, CancellationToken.None));

        Assert.Equal(10, result.Items.Count);
        Assert.Equal(new PyInt(2), result.Items[0]);
        Assert.Equal(new PyStr("UI/Agents/MissionTypes/Encounter"), result.Items[2]);
        Assert.Equal(new PyInt(123458), result.Items[3]);
        Assert.Equal(new PyInt(agentId), result.Items[4]);
        Assert.Equal(new PyStr("mission-4"), result.Items[9]);
        Assert.Null(await service.ReadMissionInfoItemsAsync(
            characterId, agentId + 1, session, CancellationToken.None));
    }
    [Fact]
    public async Task MissionTrackerMgrService_uses_the_existing_agent_mission_reader()
    {
        const long characterId = 90000005;
        const long agentId = 7005;
        var state = JsonNode.Parse("""
            {
              "missionsByAgentID": {
                "7005": {
                  "runtimeStatus": "accepted",
                  "missionNameID": 123459,
                  "missionTypeLabel": "UI/Agents/StandardMission/Encounter",
                  "expiresAtFileTime": "133801234567890123",
                  "objectiveMode": "agent",
                  "contentID": "mission-5",
                  "bookmarkIDsByRole": {}
                }
              }
            }
            """)!.AsObject();
        var agentMissions = new AgentMissionService(
            (id, _) => ValueTask.FromResult<JsonObject?>(id == characterId ? state : null),
            (_, _, _) => ValueTask.FromResult<IReadOnlyDictionary<long, JsonObject>>(new Dictionary<long, JsonObject>()),
            (_, _) => ValueTask.FromResult<JsonArray?>(null));
        var session = new ClientSession();
        session.Set("charid", new PyInt(characterId));
        var tracker = (IService)new MissionTrackerMgrService(agentMissions.ReadMissionInfoItemsAsync);

        var info = Assert.IsType<PyList>(await tracker.CallAsync(new ServiceCall
        {
            Method = "GetMissionInfoItems",
            Args = [new PyInt(agentId)],
            Session = session,
        }));

        Assert.Equal(new PyInt(2), info.Items[0]);
        Assert.Equal(new PyInt(agentId), info.Items[4]);
        Assert.Equal(new PyStr("mission-5"), info.Items[9]);
    }
    [Fact]
    public void Agent_mgr_advertises_the_seven_reference_rpcs()
    {
        var service = new AgentMissionService(
            (_, _) => ValueTask.FromResult<JsonObject?>(null),
            (_, _, _) => ValueTask.FromResult<IReadOnlyDictionary<long, JsonObject>>(new Dictionary<long, JsonObject>()),
            (_, _) => ValueTask.FromResult<JsonArray?>(null));
        string[] methods =
        [
            "GetAgents",
            "GetMissionJournalInfo",
            "GetMissionKeywords",
            "GetStandingGainsForMission",
            "RemoveOfferFromJournal",
            "GetCompletedCareerAgentIDs",
            "GetDisabledMissions",
            "GetMessagesForEpicArcMissions",
            "GetMyEpicArcStatus",
            "GetPlausibleMissionIDs",
            "GetSolarSystemOfAgent",
        ];

        Assert.All(methods, method => Assert.True(service.HasMethod(method), method));
    }

    [Fact]
    public async Task Bound_agent_mission_queries_project_courier_cargo_keywords_standing_gains_and_offer_removal()
    {
        const long characterId = 90000031;
        const long agentId = 7031;
        const long missionId = 62031;
        var agent = new AgentMissionAgentData(
            agentId, 2, 22, 1, 6000031, 1000031, false, false, null, false,
            "courier", "UI/Agents/StandardMission/Courier", null, 1531, null, 30000031, null, null, null);
        var content = new AgentMissionContent(missionId, 93031, "Courier Job", agent.MissionTypeLabel, false);
        var record = new AgentMissionRecord(
            characterId, agentId, AgentMissionState.Accepted, content,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null, null, null);
        var mission = new MissionStatic(
            missionId, "Courier Job", true, 60, null, null, null, null,
            new MissionStaticCourier(34, 3, false),
            new MissionStaticReward(29, 1500, null, 0, null),
            null, 0, [], new Dictionary<string, string>(), 93031);
        var held = new HeldMissionView(
            mission, record, 94131, null,
            new CourierObjectiveView(34, 3, 0.1, true, new(6000031, 1531, 30000001), new(6000032, 1532, 30000002), 1000031));
        var removeCalls = 0;
        var offerAvailable = true;
        var service = CreateAgentRpcService(rpcCallbacks: new AgentMissionRpcCallbacks(
            ReadAgents: _ => ValueTask.FromResult<IReadOnlyList<AgentMissionAgentData>>([agent]),
            ReadHeldMission: (character, boundAgent, _) => ValueTask.FromResult<HeldMissionView?>(
                character == characterId && boundAgent == agentId ? held : null),
            ReadStandingGainsForMission: (character, boundAgent, requestedMission, _) =>
                ValueTask.FromResult<IReadOnlyDictionary<long, double>>(
                    character == characterId && boundAgent == agentId && requestedMission == missionId
                        ? new Dictionary<long, double> { [500003] = 0.25 }
                        : new Dictionary<long, double>()),
            RemoveOfferFromJournal: (character, boundAgent, _) =>
            {
                if (!offerAvailable)
                    throw new AgentMissionRefusedException("not_offered", "there is no offer to remove");
                if (character == characterId && boundAgent == agentId) removeCalls++;
                return ValueTask.CompletedTask;
            }));
        var session = new ClientSession();
        session.Set("charid", new PyInt(characterId));
        var binding = await service.CallAsync(RpcCall("MachoBindObject", session, new PyInt(agentId), PyNone.Instance));
        var oid = Assert.Single(BoundObjects.Registrations(binding)).Oid;

        var journal = Assert.IsType<PyDict>(await service.CallAsync(new ServiceCall
        {
            Method = "GetMissionJournalInfo", Args = [], Session = session, BoundObjectId = oid,
        }));
        var objectives = Assert.IsType<PyDict>(DictField(journal, "objectives"));
        var objective = Assert.IsType<PyTuple>(Assert.Single(Assert.IsType<PyList>(DictField(objectives, "objectives")).Items));
        Assert.Equal(new PyStr("transport"), objective.Items[0]);
        var transport = Assert.IsType<PyTuple>(objective.Items[1]);
        Assert.Equal(new PyInt(34), DictField(Assert.IsType<PyDict>(transport.Items[4]), "typeID"));
        Assert.Equal(PyBool.True, DictField(Assert.IsType<PyDict>(transport.Items[4]), "hasCargo"));
        Assert.Equal(new PyLong(DateTimeOffset.UnixEpoch.ToFileTime()), DictField(journal, "expirationTime"));
        Assert.Equal(new PyInt((int)AgentMissionState.Accepted), DictField(objectives, "missionState"));

        var keywords = Assert.IsType<PyDict>(await service.CallAsync(new ServiceCall
        {
            Method = "GetMissionKeywords", Args = [new PyInt(content.NameId)], Session = session, BoundObjectId = oid,
        }));
        Assert.Equal(new PyStr("Courier Job"), DictField(keywords, "missionName"));
        Assert.Equal(new PyInt(6000032), DictField(keywords, "objectiveDestinationID"));
        Assert.Equal(new PyInt(1500), DictField(keywords, "rewardQuantity"));

        var gains = Assert.IsType<PyDict>(await service.CallAsync(new ServiceCall
        {
            Method = "GetStandingGainsForMission", Args = [new PyInt(missionId)], Session = session, BoundObjectId = oid,
        }));
        Assert.Equal(new PyReal(0.25), DictField(gains, new PyInt(500003)));

        Assert.Equal(PyNone.Instance, await service.CallAsync(new ServiceCall
        {
            Method = "RemoveOfferFromJournal", Args = [], Session = session, BoundObjectId = oid,
        }));
        Assert.Equal(1, removeCalls);

        offerAvailable = false;
        Assert.Equal(PyNone.Instance, await service.CallAsync(new ServiceCall
        {
            Method = "RemoveOfferFromJournal", Args = [], Session = session, BoundObjectId = oid,
        }));
        Assert.Equal(1, removeCalls);

        held = null;
        Assert.Equal(PyNone.Instance, await service.CallAsync(new ServiceCall
        {
            Method = "GetMissionJournalInfo", Args = [], Session = session, BoundObjectId = oid,
        }));
        var fallbackKeywords = Assert.IsType<PyDict>(await service.CallAsync(new ServiceCall
        {
            Method = "GetMissionKeywords", Args = [new PyInt(content.NameId)], Session = session, BoundObjectId = oid,
        }));
        Assert.Equal(new PyStr("Unknown Agent"), DictField(fallbackKeywords, "agentName"));
        Assert.Equal(new PyStr("93031"), DictField(fallbackKeywords, "missionName"));
        Assert.Equal(new PyStr("UI/Agents/MissionTypes/Courier"), DictField(fallbackKeywords, "missionTypeLabel"));
        Assert.Empty(Assert.IsType<PyDict>(await service.CallAsync(new ServiceCall
        {
            Method = "GetStandingGainsForMission", Args = [new PyInt(999999)], Session = session, BoundObjectId = oid,
        })).Entries);
    }

    [Fact]
    public async Task Bound_agent_mission_briefing_projects_keywords_and_persisted_times()
    {
        const long characterId = 90000032;
        const long agentId = 7032;
        const long missionId = 62032;
        var agent = new AgentMissionAgentData(
            agentId, 2, 22, 1, 6000031, 1000031, false, false, null, false,
            "courier", "UI/Agents/StandardMission/Courier", null, 1531, null, 30000031, null, null, null);
        var acceptedAt = DateTimeOffset.UtcNow.AddHours(-1);
        var expiration = DateTimeOffset.UtcNow.AddHours(1);
        var record = new AgentMissionRecord(
            characterId, agentId, AgentMissionState.Accepted,
            new AgentMissionContent(missionId, 93032, "Courier Briefing", agent.MissionTypeLabel, false),
            acceptedAt, expiration, acceptedAt, null, null, null);
        var mission = new MissionStatic(
            missionId, "Courier Briefing", true, 60, null, null, null, null,
            new MissionStaticCourier(34, 3, false),
            new MissionStaticReward(29, 1500, null, 0, null),
            null, 0, [], new Dictionary<string, string>(), 93032);
        HeldMissionView held = new(
            mission, record, 94132, null,
            new CourierObjectiveView(34, 3, 0.1, true, new(6000031, 1531, 30000001), new(6000032, 1532, 30000002), 1000031));
        var service = CreateAgentRpcService(rpcCallbacks: new AgentMissionRpcCallbacks(
            ReadAgents: _ => ValueTask.FromResult<IReadOnlyList<AgentMissionAgentData>>([agent]),
            ReadHeldMission: (character, boundAgent, _) => ValueTask.FromResult<HeldMissionView?>(
                character == characterId && boundAgent == agentId ? held : null)));
        var session = new ClientSession();
        session.Set("charid", new PyInt(characterId));
        var binding = await service.CallAsync(RpcCall("MachoBindObject", session, new PyInt(agentId), PyNone.Instance));
        var oid = Assert.Single(BoundObjects.Registrations(binding)).Oid;

        var briefing = Assert.IsType<PyDict>(await service.CallAsync(new ServiceCall
        {
            Method = "GetMissionBriefingInfo", Args = [], Session = session, BoundObjectId = oid,
        }));
        var keywords = Assert.IsType<PyDict>(DictField(briefing, "Mission Keywords"));
        Assert.Equal(new PyStr("Courier Briefing"), DictField(keywords, "missionName"));
        Assert.Equal(new PyStr("UI/Agents/MissionTypes/Courier"), DictField(keywords, "missionTypeLabel"));
        Assert.Equal(new PyInt(6000032), DictField(keywords, "objectiveDestinationID"));
        Assert.Equal(new PyInt(1500), DictField(keywords, "rewardQuantity"));
        Assert.Equal(new PyInt(93032), DictField(briefing, "Mission Title ID"));
        Assert.Equal(new PyInt(missionId), DictField(briefing, "ContentID"));
        Assert.Equal(new PyLong(acceptedAt.ToFileTime()), DictField(briefing, "AcceptTimestamp"));
        Assert.Equal(new PyLong(expiration.ToFileTime()), DictField(briefing, "Expiration Time"));
        Assert.Equal(PyNone.Instance, DictField(briefing, "Decline Time"));
        Assert.Equal(new PyInt(94132), DictField(briefing, "Mission Briefing ID"));

        var declineUntil = DateTimeOffset.UtcNow.AddMinutes(1);
        var offerExpiry = DateTimeOffset.UtcNow.AddDays(7);
        held = held with { Record = record with { State = AgentMissionState.Offered, AcceptedAt = null, ExpiresAt = offerExpiry, DeclineUntil = declineUntil } };
        var offerBriefing = Assert.IsType<PyDict>(await service.CallAsync(new ServiceCall
        {
            Method = "GetMissionBriefingInfo", Args = [], Session = session, BoundObjectId = oid,
        }));
        var declineRemaining = Assert.IsType<PyLong>(DictField(offerBriefing, "Decline Time"));
        Assert.InRange(declineRemaining.Value, 1, TimeSpan.FromMinutes(1).Ticks);
        Assert.Equal(PyNone.Instance, DictField(offerBriefing, "AcceptTimestamp"));
        Assert.Equal(new PyLong(offerExpiry.ToFileTime()), DictField(offerBriefing, "Expiration Time"));
    }

    [Fact]
    public void Mission_objectives_report_important_standing_status_from_the_held_record()
    {
        const long characterId = 90000033;
        const long agentId = 7033;
        const long missionId = 62033;
        var mission = new MissionStatic(
            missionId, "Important Mission", true, 0, null, null, null, null,
            null, null, null, 0, [], new Dictionary<string, string>(), 93033);
        var ordinary = new AgentMissionRecord(
            characterId, agentId, AgentMissionState.Accepted,
            new AgentMissionContent(missionId, 93033, "Important Mission", "courier", false),
            DateTimeOffset.UnixEpoch, null, DateTimeOffset.UnixEpoch, null, null, null);
        var held = new HeldMissionView(mission, ordinary, 94133);

        Assert.Equal(new PyInt(0), DictField(MissionViews.Objective(held), "importantStandings"));
        var important = held with { Record = ordinary with { Content = ordinary.Content with { Important = true } } };
        Assert.Equal(new PyInt(1), DictField(MissionViews.Objective(important), "importantStandings"));
    }

    private static PyValue DictField(PyDict dict, string key) =>
        Assert.Single(dict.Entries, pair => pair.Key == new PyStr(key)).Value;

    private static PyValue DictField(PyDict dict, PyValue key) =>
        Assert.Single(dict.Entries, pair => pair.Key == key).Value;

    [Fact]
    public async Task Binding_an_agent_gives_a_bound_object_for_that_agent_until_it_is_released()
    {
        var agent = new AgentMissionAgentData(
            7004, 8, 24, 3, null, 1000036, false, true, 17, false, "", "",
            18, 1531, 1, 30000165, 416, 4239, 20520);
        var service = CreateAgentRpcService(rpcCallbacks: new AgentMissionRpcCallbacks(
            ReadAgents: _ => ValueTask.FromResult<IReadOnlyList<AgentMissionAgentData>>([agent])));
        var session = new ClientSession();

        var answer = await service.CallAsync(RpcCall("MachoBindObject", session, new PyInt(7004), PyNone.Instance));

        var registration = Assert.Single(Eve.Macho.BoundObjects.Registrations(answer));
        Assert.Equal(7004, service.BoundAgentId(new ServiceCall { Method = "Bound", Args = [], BoundObjectId = registration.Oid, Session = session, CallId = new PyInt(1) }));
        Assert.Equal(0, service.BoundAgentId(new ServiceCall { Method = "Bound", Args = [], BoundObjectId = "N=1:1", Session = session, CallId = new PyInt(1) }));
        service.OnBoundObjectReleased(registration.Oid, session);
        Assert.Equal(0, service.BoundAgentId(new ServiceCall { Method = "Bound", Args = [], BoundObjectId = registration.Oid, Session = session, CallId = new PyInt(1) }));
    }

    [Fact]
    public async Task Agent_monikers_resolve_to_the_live_node()
    {
        var service = CreateAgentRpcService();
        Assert.True(service.HasMethod("MachoResolveObject"));
        Assert.Equal(new PyInt(MachoMessage.ProxyNodeId),
            await service.CallAsync(RpcCall("MachoResolveObject", new ClientSession(), new PyInt(7004))));
    }

    [Fact]
    public async Task An_agent_bind_can_make_the_first_briefing_or_objective_call()
    {
        var agent = new AgentMissionAgentData(
            7004, 8, 24, 3, null, 1000036, false, true, 17, false, "", "",
            18, 1531, 1, 30000165, 416, 4239, 20520);
        var queried = new List<(long CharacterId, long AgentId)>();
        var service = CreateAgentRpcService(rpcCallbacks: new AgentMissionRpcCallbacks(
            ReadAgents: _ => ValueTask.FromResult<IReadOnlyList<AgentMissionAgentData>>([agent]),
            ReadHeldMission: (character, boundAgent, _) =>
            {
                queried.Add((character, boundAgent));
                return ValueTask.FromResult<HeldMissionView?>(null);
            }));
        var session = new ClientSession();
        session.Set("charid", new PyInt(42));
        foreach (var method in new[] { "GetMissionBriefingInfo", "GetMissionObjectiveInfo" })
        foreach (var parameter in new PyValue[] { new PyInt(7004), Py.Tuple(new PyInt(7004)), new PyList([new PyInt(7004)]) })
        {
            var answer = Assert.IsType<PyTuple>(await service.CallAsync(RpcCall("MachoBindObject", session,
                parameter, Py.Tuple(new PyStr(method), Py.Tuple(), PyNone.Instance))));
            Assert.Equal(PyNone.Instance, answer.Items[1]);
            var bound = Assert.Single(BoundObjects.Registrations(answer));
            service.OnBoundObjectReleased(bound.Oid, session);
        }
        Assert.Equal(Enumerable.Repeat((42L, 7004L), 6), queried);
    }

    [Fact]
    public async Task GetMissionObjectiveInfo_returns_a_completed_held_mission()
    {
        const long characterId = 90000044;
        const long agentId = 7044;
        const long missionId = 62044;
        var mission = new MissionStatic(
            missionId, "Completed Courier", false, 0, null, null, null, null,
            null, null, null, 0, [], new Dictionary<string, string>(), 93044);
        var completed = new AgentMissionRecord(
            characterId, agentId, AgentMissionState.Completed,
            new AgentMissionContent(missionId, 93044, "Completed Courier", "courier", false),
            DateTimeOffset.UnixEpoch, null, DateTimeOffset.UnixEpoch, null, null, null);
        var held = new HeldMissionView(mission, completed, 94144);
        var service = CreateAgentRpcService(rpcCallbacks: new AgentMissionRpcCallbacks(
            ReadAgents: _ => MissionAgents(agentId),
            ReadHeldMission: (owner, boundAgent, _) => ValueTask.FromResult<HeldMissionView?>(
                owner == characterId && boundAgent == agentId ? held : null)));
        var session = new ClientSession();
        session.Set("charid", new PyInt(characterId));

        var answer = Assert.IsType<PyTuple>(await service.CallAsync(RpcCall(
            "MachoBindObject", session, new PyInt(agentId),
            Py.Tuple(new PyStr("GetMissionObjectiveInfo"), Py.Tuple(), PyNone.Instance))));
        var objective = Assert.IsType<PyDict>(answer.Items[1]);
        Assert.Equal(new PyInt(1), DictField(objective, new PyStr("completionStatus")));
        Assert.Equal(new PyInt((int)AgentMissionState.Completed), DictField(objective, new PyStr("missionState")));
        var registration = Assert.Single(BoundObjects.Registrations(answer));
        service.OnBoundObjectReleased(registration.Oid, session);
    }

    [Fact]
    public async Task Binding_an_agent_the_catalog_does_not_hold_is_refused_and_a_nested_method_nobody_binds_is_not_answered()
    {
        var agent = new AgentMissionAgentData(
            7004, 8, 24, 3, null, 1000036, false, true, 17, false, "", "",
            18, 1531, 1, 30000165, 416, 4239, 20520);
        var service = CreateAgentRpcService(rpcCallbacks: new AgentMissionRpcCallbacks(
            ReadAgents: _ => ValueTask.FromResult<IReadOnlyList<AgentMissionAgentData>>([agent])));
        var session = new ClientSession();

        await Assert.ThrowsAsync<MachoWrappedException>(() =>
            service.CallAsync(RpcCall("MachoBindObject", session, new PyInt(9999), PyNone.Instance)).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CallAsync(RpcCall("MachoBindObject", session, new PyInt(7004),
                new PyTuple([new PyStr("DoAction"), new PyTuple([new PyInt(3)]), PyNone.Instance]))).AsTask());
    }

    [Fact]
    public async Task Agent_mgr_agents_and_location_match_the_reference_rowset_and_scalar()
    {
        var agent = new AgentMissionAgentData(
            7004, 8, 24, 3, null, 1000036, false, true, 17, false, "", "",
            18, 1531, 1, 30000165, 416, 4239, 20520);
        var service = CreateAgentRpcService(rpcCallbacks: new AgentMissionRpcCallbacks(
            ReadAgents: _ => ValueTask.FromResult<IReadOnlyList<AgentMissionAgentData>>([agent]),
            ReadSolarSystemOfAgent: (agentId, _) =>
                ValueTask.FromResult<long?>(agentId == agent.AgentId ? agent.SolarSystemId : null)));
        var session = new ClientSession();

        var rowset = await service.CallAsync(RpcCall("GetAgents", session));
        Assert.Equal(Py.Rowset(
        [
            "agentID", "agentTypeID", "divisionID", "level", "stationID", "corporationID",
            "isLocatorAgent", "isInSpace", "careerID", "importantMission", "missionKind",
            "missionTypeLabel", "specialityID", "stationTypeID", "bloodlineID", "solarsystemID", "factionID",
        ],
        [
            new PyList([
                new PyInt(7004), new PyInt(8), new PyInt(24), new PyInt(3), PyNone.Instance,
                new PyInt(1000036), PyBool.False, PyBool.True, new PyInt(17), PyBool.False,
                new PyStr(""), new PyStr(""), new PyInt(18), new PyInt(1531), new PyInt(1),
                new PyInt(30000165), PyNone.Instance,
            ]),
        ]), rowset);
        Assert.Equal(new PyInt(30000165),
            await service.CallAsync(RpcCall("GetSolarSystemOfAgent", session, new PyInt(7004))));
    }

    [Fact]
    public async Task Agent_mgr_career_completion_and_mission_lists_keep_the_reference_shapes()
    {
        const long characterId = 90000021;
        long requestedAgentId = 0;
        var state = JsonNode.Parse("""
            {"completedCareerAgentIDs":{"7001":true,"7002":false,"7003":1}}
            """)!.AsObject();
        var service = CreateAgentRpcService(
            (id, _) => ValueTask.FromResult<JsonObject?>(id == characterId ? state : null),
            new AgentMissionRpcCallbacks(
                ReadDisabledMissions: _ => ValueTask.FromResult<IReadOnlyList<long>>([5101, 5102]),
                ReadPlausibleMissionIds: (agentId, _) =>
                {
                    requestedAgentId = agentId;
                    return ValueTask.FromResult<IReadOnlyList<long>>([6101, 6102]);
                }));
        var session = new ClientSession();
        session.Set("charid", new PyInt(characterId));

        Assert.Equal(NumericDict(
                (7001, PyBool.True),
                (7002, PyBool.False),
                (7003, PyBool.False)),
            await service.CallAsync(RpcCall(
                "GetCompletedCareerAgentIDs",
                session,
                new PyList([new PyInt(7001), new PyInt(7002), new PyInt(7003), new PyInt(7001), new PyInt(0)]))));
        Assert.Equal(new PyList([new PyInt(5101), new PyInt(5102)]),
            await service.CallAsync(RpcCall("GetDisabledMissions", session)));
        Assert.Equal(new PyList([new PyInt(6101), new PyInt(6102)]),
            await service.CallAsync(RpcCall("GetPlausibleMissionIDs", session, new PyInt(7004))));
        Assert.Equal(7004, requestedAgentId);
    }

    [Fact]
    public async Task Agent_mgr_epic_arc_status_and_message_maps_use_numeric_nested_keys()
    {
        const long characterId = 90000022;
        const long acceptedDate = 133801234567890123;
        const long completedDate = 133802345678901234;
        var state = JsonNode.Parse("""
            {
              "epicArcProgress": {
                "missionStatusByArcID": {
                  "1200": {
                    "430001": {
                      "acceptedDate": "133801234567890123",
                      "completedDate": "",
                      "quitDate": "",
                      "nameID": 123456
                    }
                  }
                },
                "completedArcsByID": {
                  "arc-1201": {
                    "epicArcID": 1201,
                    "completedMissionID": 430002,
                    "completedAtFileTime": "133802345678901234"
                  }
                }
              },
              "missionsByAgentID": {
                "7004": {
                  "runtimeStatus": "accepted",
                  "acceptedAtFileTime": "133801234567890123",
                  "missionNameID": 123457,
                  "clientMissionRecord": {
                    "isEpicArc": true,
                    "epicArcID": 1202,
                    "missionID": 430003
                  }
                },
                "7005": {
                  "runtimeStatus": "completed",
                  "completedAtFileTime": "133802345678901234",
                  "missionNameID": 123458,
                  "clientMissionRecord": {
                    "isEpicArc": true,
                    "epicArcID": 1203,
                    "missionID": 430004
                  }
                }
              }
            }
            """)!.AsObject();
        var messages = JsonNode.Parse("""
            {"start":{"430001":"UI/Agent/EpicArc/Start","430002":123}}
            """)!.AsObject();
        var service = CreateAgentRpcService(
            (id, _) => ValueTask.FromResult<JsonObject?>(id == characterId ? state : null),
            new AgentMissionRpcCallbacks(
                ReadEpicArcMessages: _ => ValueTask.FromResult<JsonObject?>(messages)));
        var session = new ClientSession();
        session.Set("charid", new PyInt(characterId));

        var firstArcMissions = NumericDict((430001, Py.KeyVal(
            ("acceptedDate", Py.FileTimeLong(acceptedDate)),
            ("completedDate", PyNone.Instance),
            ("quitDate", PyNone.Instance),
            ("nameID", new PyInt(123456)))));
        var completedArcMissions = NumericDict((430002, Py.KeyVal(
            ("acceptedDate", PyNone.Instance),
            ("completedDate", Py.FileTimeLong(completedDate)),
            ("quitDate", PyNone.Instance),
            ("nameID", PyNone.Instance))));
        var activeArcMissions = NumericDict((430003, Py.KeyVal(
            ("acceptedDate", Py.FileTimeLong(acceptedDate)),
            ("completedDate", PyNone.Instance),
            ("quitDate", PyNone.Instance),
            ("nameID", new PyInt(123457)))));
        var journalCompletedArcMissions = NumericDict((430004, Py.KeyVal(
            ("acceptedDate", PyNone.Instance),
            ("completedDate", Py.FileTimeLong(completedDate)),
            ("quitDate", PyNone.Instance),
            ("nameID", new PyInt(123458)))));
        var expectedArcStatus = NumericDict(
            (1200, firstArcMissions),
            (1201, completedArcMissions),
            (1202, activeArcMissions),
            (1203, journalCompletedArcMissions));
        Assert.Equal(expectedArcStatus, await service.CallAsync(RpcCall("GetMyEpicArcStatus", session)));

        var cachedMessages = Assert.IsType<PyObject>(await service.CallAsync(RpcCall("GetMessagesForEpicArcMissions", session)));
        Assert.Equal(ObjectCaching.ResultClass, JsSemantics.StringValue(cachedMessages.Name));
        var cachedParts = Assert.IsType<PyTuple>(cachedMessages.Args).Items;
        Assert.Equal(new PyDict([
            new KeyValuePair<PyValue, PyValue>(
                new PyStr("start"),
                NumericDict(
                    (430001, new PyStr("UI/Agent/EpicArc/Start")),
                    (430002, new PyInt(123)))
            ),
        ]), Assert.IsType<PySubStream>(cachedParts[1]).Decoded);
    }

    [Theory]
    [InlineData("GetMissionJournalInfo", false)]
    [InlineData("GetMissionObjectiveInfo", true)]
    public async Task Shared_mission_reads_use_the_named_fleet_members_record(string method, bool keyword)
    {
        const long viewer = 101, owner = 102, agent = 201;
        var sameFleet = true;
        var reads = new List<long>();
        var service = CreateAgentRpcService(rpcCallbacks: new AgentMissionRpcCallbacks(
            ReadAgents: _ => MissionAgents(agent),
            AreFleetMates: (left, right, _) => Task.FromResult(sameFleet && left == viewer && right == owner),
            ReadHeldMission: (character, agentId, _) =>
            {
                Assert.Equal(agent, agentId);
                reads.Add(character);
                var content = new AgentMissionContent(character + 1000, 0, "", "courier", false);
                var record = new AgentMissionRecord(character, agent, AgentMissionState.Accepted, content,
                    null, null, null, null, null, null);
                var mission = new MissionStatic(content.MissionId, "", true, 60, null, null, null, null,
                    null, null, null, 0, [], new Dictionary<string, string>(), 0);
                return ValueTask.FromResult<HeldMissionView?>(new HeldMissionView(mission, record, null));
            }));
        var session = new ClientSession();
        session.Set("charid", new PyLong(viewer));
        var binding = await service.CallAsync(RpcCall("MachoBindObject", session, new PyLong(agent), PyNone.Instance));
        var oid = Assert.Single(BoundObjects.Registrations(binding)).Oid;
        var call = new ServiceCall
        {
            Method = method, Session = session, BoundObjectId = oid,
            Args = keyword ? [] : [new PyLong(owner), PyNone.Instance],
            Kwargs = keyword ? Py.Dict(("charID", new PyStr("102"))) : PyNone.Instance,
        };

        var result = Assert.IsType<PyDict>(await service.CallAsync(call));
        Assert.Equal(new PyInt(owner + 1000), DictField(result, "contentID"));

        async ValueTask<PyValue> ReadContent(PyValue contentId) => await service.CallAsync(new ServiceCall
        {
            Method = method, Session = session, BoundObjectId = oid,
            Args = keyword ? [] : [new PyLong(owner), contentId],
            Kwargs = keyword ? Py.Dict(("charID", new PyLong(owner)), ("contentID", contentId)) : PyNone.Instance,
        });

        Assert.Equal(result, await ReadContent(new PyLong(owner + 1000)));
        Assert.Equal(result, await ReadContent(new PyStr("1102")));
        Assert.Same(PyNone.Instance, await ReadContent(new PyInt(owner + 999)));
        Assert.Same(PyNone.Instance, await ReadContent(new PyInt(0)));

        sameFleet = false;
        Assert.Same(PyNone.Instance, await service.CallAsync(call));
        Assert.Same(PyNone.Instance, await ReadContent(new PyLong(owner + 1000)));
        Assert.Equal(new[] { owner, owner, owner, owner }, reads);
    }

    private static ValueTask<IReadOnlyList<AgentMissionAgentData>> MissionAgents(long agent) =>
        ValueTask.FromResult<IReadOnlyList<AgentMissionAgentData>>([
            new(agent, 2, 22, 1, 6000031, 1000031, false, false, null, false,
                "courier", "", null, null, null, 30000142, null, null, null)]);

    [Fact]
    public async Task Decline_penalty_is_not_a_replay_cooldown()
    {
        const long agent = 201;
        var state = new JsonObject { ["declineTimersByAgentID"] = new JsonObject
            { ["201"] = DateTimeOffset.UtcNow.AddHours(4).ToFileTime() } };
        var service = CreateAgentRpcService((_, _) => ValueTask.FromResult<JsonObject?>(state),
            new AgentMissionRpcCallbacks(ReadAgents: _ => MissionAgents(agent)));
        var session = new ClientSession();
        session.Set("charid", new PyLong(101));
        var binding = await service.CallAsync(RpcCall("MachoBindObject", session, new PyLong(agent), PyNone.Instance));
        Assert.Equal(PyNone.Instance, await service.CallAsync(new ServiceCall
        {
            Method = "GetReplayTimestamp", Session = session, Args = [new PyLong(101)],
            BoundObjectId = Assert.Single(BoundObjects.Registrations(binding)).Oid,
        }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Mission_warp_preserves_fleet_scope_formation_and_resolved_destination(bool fleet)
    {
        const long agent = 201;
        var state = JsonNode.Parse("""
            {"missionsByAgentID":{"202":{"missionSystemID":30000142,"missionPosition":{"x":11,"y":22,"z":33}}}}
            """)!.AsObject();
        var formation = new PyDict([new(new PyStr("formationType"), new PyInt(5))]);
        var called = false;
        var service = CreateAgentRpcService((_, _) => ValueTask.FromResult<JsonObject?>(state),
            new AgentMissionRpcCallbacks(ReadAgents: _ => MissionAgents(agent),
                TravelToLocation: (_, target, warp, range, fleetWarp, settings, _) =>
                {
                    called = true;
                    Assert.True(warp);
                    Assert.Equal(fleet, fleetWarp);
                    Assert.Equal(formation, settings);
                    Assert.Equal(2500, range);
                    Assert.Equal(new AgentMissionTravelTarget(30000142, null, 11, 22, 33), target);
                    return ValueTask.CompletedTask;
                }));
        var session = new ClientSession();
        session.Set("charid", new PyLong(101));
        var binding = await service.CallAsync(RpcCall("MachoBindObject", session, new PyLong(agent), PyNone.Instance));
        await service.CallAsync(new ServiceCall
        {
            Method = "WarpToLocation", Session = session,
            BoundObjectId = Assert.Single(BoundObjects.Registrations(binding)).Oid,
            Args = [new PyStr("dungeon"), new PyInt(0), new PyReal(2500), fleet ? PyBool.True : PyBool.False, new PyLong(202), formation],
        });
        Assert.True(called);
    }

    [Fact]
    public async Task Dungeon_warp_uses_the_active_entry_instead_of_treating_the_bookmarks_system_as_a_ball()
    {
        const long agent = 201;
        var state = JsonNode.Parse("""
            {"missionsByAgentID":{"201":{"status":"accepted","missionSystemID":30000142,"bookmarkIDsByRole":{"dungeon":71}}}}
            """)!.AsObject();
        var bookmark = JsonNode.Parse("""
            {"locationID":30000142,"x":11,"y":22,"z":33,"metadata":{"role":"dungeon","agentID":201,"solarsystemID":30000142}}
            """)!.AsObject();
        AgentMissionTravelTarget? destination = null;
        var service = new AgentMissionService(
            (_, _) => ValueTask.FromResult<JsonObject?>(state),
            (_, _, _) => ValueTask.FromResult<IReadOnlyDictionary<long, JsonObject>>(new Dictionary<long, JsonObject> { [71] = bookmark }),
            (_, _) => ValueTask.FromResult<JsonArray?>(null),
            rpcCallbacks: new AgentMissionRpcCallbacks(ReadAgents: _ => MissionAgents(agent),
                ReadMissionDungeon: (_, _, _, _) => ValueTask.FromResult<MissionDungeonLocation?>(new(30000142, 41, 42, 43)),
                TravelToLocation: (_, target, _, _, _, _, _) =>
                {
                    destination = target;
                    return ValueTask.CompletedTask;
                }));
        var session = new ClientSession();
        session.Change(("charid", new PyLong(101)), ("solarsystemid2", new PyInt(30000142)));
        var binding = await service.CallAsync(RpcCall("MachoBindObject", session, new PyLong(agent), PyNone.Instance));

        Assert.Equal(PyNone.Instance, await service.CallAsync(new ServiceCall
        {
            Method = "WarpToLocation",
            Session = session,
            BoundObjectId = Assert.Single(BoundObjects.Registrations(binding)).Oid,
            Args = [new PyStr("dungeon"), new PyInt(0), new PyReal(0), PyBool.False, PyNone.Instance, new PyDict([])],
        }));
        Assert.Equal(new AgentMissionTravelTarget(30000142, null, 41, 42, 43), destination);
    }

    private static AgentMissionService CreateAgentRpcService(
        Func<long, CancellationToken, ValueTask<JsonObject?>>? readMissionState = null,
        AgentMissionRpcCallbacks? rpcCallbacks = null) =>
        new(
            readMissionState ?? ((_, _) => ValueTask.FromResult<JsonObject?>(null)),
            (_, _, _) => ValueTask.FromResult<IReadOnlyDictionary<long, JsonObject>>(new Dictionary<long, JsonObject>()),
            (_, _) => ValueTask.FromResult<JsonArray?>(null),
            rpcCallbacks: rpcCallbacks);

    private static ServiceCall RpcCall(string method, ClientSession session, params PyValue[] args) =>
        new() { Method = method, Args = args, Session = session };

    private static PyDict NumericDict(params (long Key, PyValue Value)[] entries) =>
        new(entries.Select(entry => new KeyValuePair<PyValue, PyValue>(
            new PyInt(entry.Key), entry.Value)).ToArray());

    private static ServiceCall Call(long characterId, long stationId = 0)
    {
        var session = new ClientSession();
        if (characterId > 0) session.Set("charid", new PyInt(characterId));
        if (stationId > 0) session.Set("stationid", new PyInt(stationId));
        return new ServiceCall { Method = "GetMyJournalDetails", Args = [], Session = session };
    }

    private static PyValue Field(PyObject value, string key) =>
        Assert.Single(Assert.IsType<PyDict>(value.Args).Entries, pair => pair.Key == new PyStr(key)).Value;
}
