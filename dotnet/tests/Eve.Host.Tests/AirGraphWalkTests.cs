using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit.Abstractions;

namespace Eve.Host.Tests;

public sealed class AirGraphWalkTests(ITestOutputHelper output)
{
    private static AirGraphState Restart(AirGraphState state) =>
        JsonSerializer.Deserialize<AirGraphState>(JsonSerializer.Serialize(state))!;

    [AirGraphTests.ExportFact]
    public void Export_walk_reports_executed_nodes_and_external_dependencies()
    {
        var program = Assert.IsType<AirGraphProgram>(AirGraphProgram.Load(
            Environment.GetEnvironmentVariable(Eve.Universe.ClientStaticData.DirectoryVariable)));
        var state = new AirGraphState();
        state.Board["character_id"] = 1L;
        state.Board["birth_station_id"] = 2L;
        state.Board["birth_system_id"] = 3;
        state.Board["solar_system_id"] = 3;
        state.Board["root_graph_instance_id"] = state.Instance;
        state.Board["airnpe_started_by"] = "character_login";
        long next = 100;
        foreach (var id in program.SiteIds())
        {
            var site = program.Dungeons[id];
            var room = state.Pocket.Rooms[id] = new AirRoom { Scene = new(3, ++next, 1), SpawnId = state.Pocket.Rooms.Count + 2, Beacon = ++next };
            foreach (var key in site.Entry.Objects.Keys)
                room.Items[key] = key == site.EntryObjectId ? room.Beacon : ++next;
        }
        var visited = new HashSet<(int Graph, string Key)>();
        var inputs = new HashSet<(string? Scene, string? Task)>();
        long now = 0;
        AirGraphInterpreter Turn() => new(program, state, now, e => program.ApplyWorld(state, e, 3))
        {
            Trace = (graph, key) =>
            {
                if (!visited.Add((graph, key))) return;
                var n = program.Graphs[graph].Nodes[key];
                var result = (n.NodeType, n.Atom) switch
                {
                    (4, 269 or 363 or 364 or 365 or 419) => "settlement requested, database not exercised",
                    (4, 278) => "context only, NPC behavior unverified",
                    (4, 457 or 459 or 460 or 461 or 464) => "object state, simulation unverified",
                    (4, 208 or 210 or 211 or 270 or 408 or 409 or 214) => "room state, transport unverified",
                    (5, _) => "event listener, synthetic input",
                    (32 or 39 or 40, _) => "signal, delivery unverified",
                    _ => "interpreter"
                };
                output.WriteLine($"AIR {graph}/{key} type={n.NodeType} atom={n.Atom} {result}");
            }
        };
        var turn = Turn();
        turn.Start(49);
        while (state.Status == 1)
        {
            Assert.Null(turn.Error);
            state = Restart(state);
            var skipped = Restart(state);
            new AirGraphInterpreter(program, skipped, now).Skip();
            Assert.Empty(skipped.Frames);
            Assert.Equal(3, skipped.Status);
            if (state.Frames.Values.SelectMany(f => f.Delays.Values).Cast<long?>().Min() is { } due)
            {
                now = due;
                turn = Turn();
                turn.Wake();
                continue;
            }
            if (turn.StageGap() is not null && state.Scene is { } currentScene)
            {
                var branch = Restart(state);
                var skip = new AirGraphInterpreter(program, branch, now, e => program.ApplyWorld(branch, e, 3));
                Assert.True(skip.SkipStage(currentScene), skip.Error ?? $"No exit from {currentScene}");
                Assert.NotEqual(currentScene, branch.Scene);
                Assert.False(skip.SkipStage(currentScene));
                Assert.DoesNotContain(skip.Effects, e => e.Atom is 363 or 364 or 365 or 269);
            }
            Assert.True(inputs.Add((state.Scene, state.TaskValue)), $"Stalled at {state.Scene} / {state.TaskValue}");
            turn = Turn();
            var active = state.Frames.Values.Select(f => program.Graphs[f.Graph]).ToArray();
            if (active.Any(graph => graph.Nodes.Values.Any(n => n is { NodeType: 5, Atom: 190 })) && inputs.Count == 1)
            {
                Assert.NotEmpty(program.RequiredModules(state));
                var type = active.SelectMany(graph => graph.Nodes.Values).Single(n => n.Atom == 308 &&
                    n.AtomParameters.GetValueOrDefault("value_b")?["connection"]?["parameter"]?.ToString() == "type_id");
                turn.Event(190, new JsonObject { ["character_id"] = 1L, ["solar_system_id"] = 3,
                    ["type_id"] = type.AtomParameters["value_a"]["value"]!.DeepClone() });
                continue;
            }
            var scene = program.ClientChild(state.ClientGraph, "active_scene", state.Scene)!.Value;
            var senders = program.Reachable(scene).Where(p => p.Node.NodeType == 33).ToArray();
            var action = senders.FirstOrDefault(p => p.Node.Literal("message_key") == "client_action");
            if (action.Node is not null && !state.Board.ContainsKey("mining_dungeon_spawn_id"))
            {
                Assert.True(turn.Message(action.GraphId, "client_action", action.Node.Literal("message_value")));
                Assert.Null(turn.Error);
            }
            var task = program.ClientChild(scene, "active_task", state.TaskValue);
            Assert.NotNull(task);
            var sender = senders.First(p => p.Node.Literal("message_key") is "client_task_complete" or "client_complete_task"
                && p.Node.Literal("message_value") == state.TaskValue);
            Assert.True(turn.Message(sender.GraphId, sender.Node.Literal("message_key")!, state.TaskValue),
                turn.Error ?? $"Undelivered task in scene {state.Scene}");
        }
        Assert.Null(turn.Error);
        Assert.Equal(2, state.Status);
        Assert.Empty(state.Frames);
        output.WriteLine($"AIR walk: {inputs.Count} task inputs, {visited.Count} distinct server nodes");
    }

    [Fact]
    public void A_room_keeps_distinct_objects_across_a_wait_loss_and_restart()
    {
        var program = AirGraphProgram.Parse("""
            {"graphs":{
              "1":{"nodes":{
                "root":{"nodeType":1,"connections":{"output":["spawn"]}},
                "spawn":{"nodeType":4,"nodeParameters":{"atom_id":{"value":211}},"atomParameters":{"dungeon_id":{"value":8}},"connections":{"output":["open"]}},
                "open":{"nodeType":39,"nodeParameters":{"node_graph_id":{"value":2}},"connections":{"output":["remember"]}},
                "remember":{"nodeType":19,"nodeParameters":{"blackboard_key":{"value":"target"},"blackboard_value":{"connection":{"node":"get","parameter":"item_id"}}},"connections":{"output":["hide"]}},
                "get":{"nodeType":30,"nodeParameters":{"atom_id":{"value":458}},"atomParameters":{"dungeon_object_id":{"value":72},"dungeon_spawn_id":{"connection":{"node":"spawn","parameter":"spawn_id"}}}},
                "hide":{"nodeType":4,"nodeParameters":{"atom_id":{"value":460}},"atomParameters":{"item_id":{"connection":{"node":"get","parameter":"item_id"}}},"connections":{"output":["listen"]}},
                "listen":{"nodeType":31,"nodeParameters":{"message_key":{"value":"client_ready"}},"connections":{"output":["show"]}},
                "show":{"nodeType":4,"nodeParameters":{"atom_id":{"value":461}},"atomParameters":{"item_id":{"connection":{"node":"get","parameter":"item_id"}}},"connections":{"output":["done"]}},
                "done":{"nodeType":4,"nodeParameters":{"atom_id":{"value":290}}}
              }},
              "2":{"nodes":{"root":{"nodeType":1,"connections":{"output":["send"]}},
                "send":{"nodeType":33,"nodeParameters":{"message_key":{"value":"client_ready"},"message_value":{"value":"ok"}}}}}
            }}
            """);
        program.ReadRooms("""
            {"8":{"entryObjectID":71,"rooms":{"21":{"objects":{
              "71":{"objectID":71,"typeID":9,"position":{"x":2,"y":1,"z":-5}},
              "72":{"objectID":72,"typeID":9,"position":{"x":4,"y":2,"z":1}},
              "73":{"objectID":73,"typeID":10,"position":{"x":7,"y":3,"z":0},"entities":{"6":{"entityID":6,"npcGroupingID":99,"triggerSpawn":1}}}
            }}}}}
            """);
        var state = new AirGraphState();
        var room = state.Pocket.Rooms[8] = new AirRoom { Scene = new(3, 4, 1), SpawnId = 1, Beacon = 900 };
        long next = 900;
        foreach (var key in program.Dungeons[8].Entry.Objects.Keys)
            room.Items[key] = key == 71 ? room.Beacon : ++next;
        var turn = new AirGraphInterpreter(program, state, 0, e => program.ApplyWorld(state, e, 3));
        turn.Start(1);
        Assert.Null(turn.Error);
        Assert.Equal(new double[] { 2, 1, -5 }, room.Entry);
        Assert.Equal(901, state.Board["target"]!.GetValue<long>());
        Assert.Contains(901L, room.Hidden);
        Assert.DoesNotContain(room.Beacon, room.Hidden);
        state.Pocket.Current = 8;
        state.Pocket.Hull = 38;
        state.Pocket.Capsule = 39;
        Assert.True(state.Pocket.Lose(38, 38, [6, 7, 8]));
        Assert.False(state.Pocket.Lose(38, 38, [6, 7, 8]));
        var copy = Restart(state);
        Assert.True(copy.Pocket.HullLost);
        Assert.Equal(new double[] { 6, 7, 8 }, copy.Pocket.Rooms[8].Entry);
        Assert.True(copy.Pocket.Lose(39, 39, [7, 8, 9]));
        Assert.True(Restart(copy).Pocket.CapsuleLost);
        new AirGraphInterpreter(program, copy, 1).Skip();
        Assert.Empty(copy.Frames);
        Assert.Equal(3, copy.Status);
        state = Restart(state);
        var resume = new AirGraphInterpreter(program, state, 1, e => program.ApplyWorld(state, e, 3));
        Assert.True(resume.Message(2, "client_ready", "ok"));
        Assert.Empty(state.Pocket.Rooms[8].Hidden);
        Assert.Equal(2, state.Status);
        Assert.Empty(state.Frames);
        Assert.False(resume.Message(2, "client_ready", "ok"));
    }
}
