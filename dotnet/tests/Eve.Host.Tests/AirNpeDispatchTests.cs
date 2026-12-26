using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;

namespace Eve.Host.Tests;

public sealed partial class CharacterHostTests
{
    [Fact]
    public async Task Air_dispatch_scopes_the_entry_child_and_releases_the_pilot_when_the_server_graph_is_missing()
    {
        const long pilot = 90000001;
        var state = 1;
        var writes = 0;
        var checkpoint = 12;
        var messages = new List<NodeGraphRequest>();
        var sink = new RecordingPacketSink();
        var session = new ClientSession(sink) { UserId = 42, CharacterId = pilot };
        session.Set("stationid", new PyInt(60000001));
        session.Set("shipid", new PyLong(100000001));
        var open = new SessionOpen(1, 2, 42, 0, "127.0.0.1", "EN", "GB");
        long callId = 0;

        Task<AirNpeCharacterState?> Read(long character, CancellationToken ct)
        {
            Assert.Equal(pilot, character);
            return Task.FromResult<AirNpeCharacterState?>(new("tutorial", state, 60000001, 30000001));
        }

        PacketDispatcher Dispatch(NodeGraphService graphs)
        {
            var registry = new ServiceRegistry();
            registry.Register(graphs);
            registry.Register(new AirNpeService(() => "tutorial", Read, (character, tutorial, _) =>
            {
                Assert.Equal(pilot, character);
                Assert.True(tutorial);
                if (state != 1) return Task.FromResult<int?>(null);
                writes++;
                return Task.FromResult<int?>(state = 3);
            }, (character, _) =>
            {
                Assert.Equal(pilot, character);
                return Task.FromResult(checkpoint);
            }) { Graphs = graphs });
            registry.Register(new OperationsManagerService(newCharacterExperienceMode: () => "tutorial",
                readTutorialState: Read));
            return new PacketDispatcher(registry);
        }

        var dispatcher = Dispatch(new NodeGraphService((request, _) =>
        {
            messages.Add(request);
            return ValueTask.CompletedTask;
        }));
        async Task<PyValue> Call(string service, string method, params PyValue[] args)
        {
            sink.Sent.Clear();
            Assert.True(await dispatcher.DispatchAsync(Packets.Call(open, ++callId, service, method, args), session));
            var reply = Assert.IsType<PyTuple>(Assert.IsType<PyObject>(sink.Sent[^1]).Args).Items;
            Assert.Equal(new PyInt(MachoMessage.CallRsp), reply[0]);
            return Assert.IsAssignableFrom<PyValue>(Assert.IsType<PySubStream>(Assert.IsType<PyTuple>(reply[4]).Items[0]).Decoded);
        }

        async Task<PyValue> StartGraph()
        {
            Assert.Equal(new PyInt(1), await Call("air_npe", "get_air_npe_state"));
            var events = Notifications(sink);
            Assert.Equal(["OnStartClientNodeGraph", "OnClientNodeGraphMessage"], events.Select(e => e.Name));
            Assert.Equal(new PyInt(716), events[0].Args[0]);
            Assert.Equal("1.1", JsSemantics.StringValue(events[1].Args[2]));
            var board = Assert.IsType<PyDict>(events[0].Args[2]);
            return board.Entries.Single(p => JsSemantics.StringValue(p.Key) == "server_graph_instance_id").Value;
        }

        var first = await StartGraph();
        Assert.Equal(new PyInt(12), await Call("air_npe", "get_air_npe_checkpoint_for_player"));
        Assert.Equal(new PyInt(60000001), await Call("node_graph", "process_client_blackboard_request",
            new PyLong(725), first, new PyStr("birth_station_id")));
        messages.Clear();
        async Task Complete(int graph, PyValue instance) =>
            Assert.Same(PyNone.Instance, await Call("node_graph", "process_client_graph_message",
                new PyInt(graph), instance, new PyStr("client_complete_task"), new PyStr("board_ship")));
        await Complete(726, first);
        Assert.Empty(messages);
        await Complete(725, first);
        Assert.Single(messages);
        Assert.Equal(1, state);
        session.Close();
        session = new ClientSession(sink) { UserId = 42, CharacterId = pilot };
        var second = await StartGraph();
        Assert.NotEqual(JsSemantics.StringValue(first), JsSemantics.StringValue(second));
        await Complete(725, first);
        Assert.Single(messages);
        await Complete(725, second);
        Assert.Equal(2, messages.Count);
        Assert.Equal(0, writes);
        Assert.Same(PyNone.Instance, await Call("air_npe", "skip_air_npe"));
        Assert.Equal(["OnStopClientNodeGraph", "OnTutorialSkipped", "OnAirNpeStateChanged"],
            Notifications(sink).Select(e => e.Name));
        Assert.Same(PyNone.Instance, await Call("air_npe", "skip_air_npe"));
        Assert.Empty(Notifications(sink));
        Assert.Equal(1, writes);
        await Complete(725, second);
        Assert.Equal(2, messages.Count);
        Assert.Empty(Notifications(sink));

        state = 1;
        checkpoint = 0;
        dispatcher = Dispatch(new NodeGraphService());
        session.Set("stationid", new PyInt(60000001));
        session.Set("shipid", new PyLong(100000001));
        Assert.Equal(new PyInt(0), await Call("air_npe", "get_air_npe_checkpoint_for_player"));
        Assert.Equal(new PyInt(3), await Call("air_npe", "get_air_npe_state"));
        Assert.Equal(["OnTutorialSkipped", "OnAirNpeStateChanged"], Notifications(sink).Select(e => e.Name));
        Assert.Equal(60000001, session.GetInt("stationid"));
        Assert.Equal(100000001, session.GetInt("shipid"));
        Assert.Equal(new PyInt(23), await Call("operationsManager", "get_tutorial_state"));
        Assert.Equal(new PyInt(23), await Call("operationsManager", "get_category_state", new PyInt(2122)));
        Assert.Same(PyBool.False, await Call("operationsManager", "is_category_complete", new PyInt(2122)));
        Assert.Equal(new PyInt(3), await Call("air_npe", "get_air_npe_state"));
        Assert.Empty(Notifications(sink));
        Assert.Equal(2, writes);

        state = 2;
        Assert.Equal(new PyInt(22), await Call("operationsManager", "get_category_state", new PyInt(2122)));
        Assert.Same(PyBool.True, await Call("operationsManager", "is_category_complete", new PyInt(2122)));
        Assert.Equal(new PyInt(2), await Call("air_npe", "get_air_npe_state"));
        Assert.Empty(Notifications(sink));
        Assert.Equal(2, writes);
    }

    [PgFact]
    public async Task Air_restart_rebinds_the_saved_listener_and_credits_only_once()
    {
        var mode = Environment.GetEnvironmentVariable("EVE_NEW_CHARACTER_EXPERIENCE_MODE");
        var directory = Environment.GetEnvironmentVariable(Eve.Universe.ClientStaticData.DirectoryVariable);
        var export = Directory.CreateTempSubdirectory();
        try
        {
            Environment.SetEnvironmentVariable("EVE_NEW_CHARACTER_EXPERIENCE_MODE", "tutorial");
            Environment.SetEnvironmentVariable(Eve.Universe.ClientStaticData.DirectoryVariable, export.FullName);
            await File.WriteAllTextAsync(Path.Combine(export.FullName, "air-dungeons.json"), """
                {"8":{"entryObjectID":31,"rooms":{"9":{"objects":{
                    "31":{"objectID":31,"typeID":15,"position":{"x":1,"y":2,"z":3}},
                    "32":{"objectID":32,"typeID":15,"position":{"x":4,"y":5,"z":6}}}}}}}
                """);
            await File.WriteAllTextAsync(Path.Combine(export.FullName, "node-graphs.json"), """
                {"graphs":{
                  "49":{"nodes":{
                    "root":{"nodeType":1,"connections":{"output":["spawn"]}},
                    "spawn":{"nodeType":4,"nodeParameters":{"atom_id":{"value":211}},"atomParameters":{"dungeon_id":{"value":8}},"connections":{"output":["lock"]}},
                    "lock":{"nodeType":4,"nodeParameters":{"atom_id":{"value":459}},"atomParameters":{"dungeon_object_id":{"value":32},"dungeon_spawn_id":{"connection":{"node":"spawn","parameter":"spawn_id"}}},"connections":{"output":["open"]}},
                    "open":{"nodeType":39,"nodeParameters":{"node_graph_id":{"value":716}},"connections":{"output":["save"]}},
                    "save":{"nodeType":4,"nodeParameters":{"atom_id":{"value":204}},"atomParameters":{"checkpoint_id":{"value":700}},"connections":{"output":["wait"]}},
                    "wait":{"nodeType":31,"nodeParameters":{"message_key":{"value":"client_confirm"}},"connections":{"output":["credit"]}},
                    "credit":{"nodeType":4,"nodeParameters":{"atom_id":{"value":365}},"atomParameters":{"skill_points":{"value":23}},"connections":{"output":["finish"]}},
                    "finish":{"nodeType":4,"nodeParameters":{"atom_id":{"value":290}}}
                  }},
                  "716":{"nodes":{
                    "root":{"nodeType":1,"connections":{"output":["send"]}},
                    "send":{"nodeType":33,"nodeParameters":{"message_key":{"value":"client_confirm"},"message_value":{"value":"ack"}}}
                  }}
                },"types":{}}
                """);
            await using var rig = await CharacterHostRig.CreateAsync();
            var pilot = await rig.CreateCharacterAsync("tutorial", 1);
            var skills = new Eve.Skills.PgSkillStore(rig.Source, rig.SkillsSchema);
            var initial = await skills.FreeSkillPointsAsync(pilot);
            var sink = new RecordingPacketSink();
            var session = new ClientSession(sink) { CharacterId = pilot };

            async Task<PyValue> Enter()
            {
                var service = Assert.IsAssignableFrom<IService>(rig.Registry.Lookup("air_npe"));
                Assert.Equal(new PyInt(1), await CallAsync(service, "get_air_npe_state", session));
                Assert.Equal(new PyInt(700), await CallAsync(service, "get_air_npe_checkpoint_for_player", session));
                var start = Notifications(sink).Single(n => n.Name == "OnStartClientNodeGraph");
                return Assert.IsType<PyDict>(start.Args[2]).Entries.Single(p =>
                    JsSemantics.StringValue(p.Key) == "server_graph_instance_id").Value;
            }

            async Task<long> LockedItem()
            {
                await using var query = rig.Source.CreateCommand(
                    $"SELECT air_graph::text FROM {rig.CharactersSchema}.characters WHERE id=$1");
                query.Parameters.AddWithValue(pilot);
                var json = Assert.IsType<string>(await query.ExecuteScalarAsync());
                var room = System.Text.Json.JsonSerializer.Deserialize<AirGraphState>(json)!.Pocket.Rooms[8];
                Assert.NotEqual(room.Beacon, room.Items[32]);
                Assert.Equal(room.Items[32], Assert.Single(room.Untargetable));
                return room.Items[32];
            }

            var stale = await Enter();
            var locked = await LockedItem();
            session.Close();
            await rig.RestartAsync();
            sink = new RecordingPacketSink();
            session = new ClientSession(sink) { CharacterId = pilot };
            var current = await Enter();
            Assert.Equal(locked, await LockedItem());
            var graph = Assert.IsAssignableFrom<IService>(rig.Registry.Lookup("node_graph"));
            Task<PyValue> Confirm(PyValue instance) => graph.CallAsync(new ServiceCall
            {
                Method = "process_client_graph_message", Session = session,
                Args = [new PyInt(716), instance, new PyStr("client_confirm"), new PyStr("ack")]
            }).AsTask();
            await Confirm(stale);
            Assert.Equal(initial, await skills.FreeSkillPointsAsync(pilot));
            await Task.WhenAll(Confirm(current), Confirm(current));
            Assert.Equal(initial + 23, await skills.FreeSkillPointsAsync(pilot));
            Assert.Equal(2, (await rig.Characters.GetAsync(pilot))!.AirNpeState);
            Assert.Single(Notifications(sink), n => n.Name == "OnAirNpeStateChanged");
        }
        finally
        {
            Environment.SetEnvironmentVariable("EVE_NEW_CHARACTER_EXPERIENCE_MODE", mode);
            Environment.SetEnvironmentVariable(Eve.Universe.ClientStaticData.DirectoryVariable, directory);
            export.Delete(true);
        }
    }

    [PgFact]
    public async Task Missing_air_entry_preserves_the_home_and_ship_across_host_restart()
    {
        var previousMode = Environment.GetEnvironmentVariable("EVE_NEW_CHARACTER_EXPERIENCE_MODE");
        var previousDirectory = Environment.GetEnvironmentVariable(Eve.Universe.ClientStaticData.DirectoryVariable);
        var export = Directory.CreateTempSubdirectory();
        await File.WriteAllTextAsync(Path.Combine(export.FullName, "node-graphs.json"), "{}");
        Environment.SetEnvironmentVariable(Eve.Universe.ClientStaticData.DirectoryVariable, export.FullName);
        Environment.SetEnvironmentVariable("EVE_NEW_CHARACTER_EXPERIENCE_MODE", "tutorial");
        try
        {
            await using var rig = await CharacterHostRig.CreateAsync();
            var id = await rig.CreateCharacterAsync("tutorial", 1);
            var ship = await GiveItemAsync(rig, id, 601, rig.Station, 4, singleton: true);
            await SetShipAsync(rig, id, ship);
            var sink = new RecordingPacketSink();
            var session = new ClientSession(sink) { CharacterId = id };
            session.Set("stationid", new PyInt(rig.Station));
            session.Set("shipid", new PyLong(ship));
            var air = Assert.IsAssignableFrom<IService>(rig.Registry.Lookup("air_npe"));
            Assert.Equal(new PyInt(0), await CallAsync(air, "get_air_npe_checkpoint_for_player", session));
            await using (var seed = rig.Source.CreateCommand(
                $"INSERT INTO {rig.GameStoreSchema}.\"characters\" (key, doc) " +
                "VALUES ($1::text, '{\"serverNodeGraphCheckpoints\":{\"49\":44}}'::jsonb) " +
                "ON CONFLICT (key) DO UPDATE SET doc = EXCLUDED.doc"))
            {
                seed.Parameters.Add(new Npgsql.NpgsqlParameter { Value = id });
                await seed.ExecuteNonQueryAsync();
            }
            Assert.Equal(new PyInt(44), await CallAsync(air, "get_air_npe_checkpoint_for_player", session));
            Assert.Equal(new PyInt(3), await CallAsync(air, "get_air_npe_state", session));
            Assert.Equal(["OnTutorialSkipped", "OnAirNpeStateChanged"], Notifications(sink).Select(e => e.Name));
            await rig.RestartAsync();
            var saved = Assert.IsType<Eve.Characters.Character>(await rig.Characters.GetAsync(id));
            Assert.Equal(3, saved.AirNpeState);
            Assert.Equal(rig.Station, saved.HomeStationId);
            Assert.Equal(rig.Station, saved.StationId);
            Assert.Equal(ship, saved.ShipId);
            sink.Sent.Clear();
            air = Assert.IsAssignableFrom<IService>(rig.Registry.Lookup("air_npe"));
            var reconnected = new ClientSession(sink) { CharacterId = id };
            Assert.Equal(new PyInt(44), await CallAsync(air, "get_air_npe_checkpoint_for_player", reconnected));
            Assert.Equal(new PyInt(3), await CallAsync(air, "get_air_npe_state", reconnected));
            Assert.Empty(sink.Sent);
        }
        finally
        {
            Environment.SetEnvironmentVariable("EVE_NEW_CHARACTER_EXPERIENCE_MODE", previousMode);
            Environment.SetEnvironmentVariable(Eve.Universe.ClientStaticData.DirectoryVariable, previousDirectory);
            export.Delete(true);
        }
    }
}
