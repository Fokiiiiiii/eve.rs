using System.Text.Json;
using System.Text.Json.Nodes;

namespace Eve.Host.Tests;

public sealed class AirGraphTests
{
    [Fact]
    public void The_embedded_void_space_rooms_load_for_every_player_filament()
    {
        var catalog = VoidSpaceCatalog.Installed();
        using var json = System.Text.Json.JsonDocument.Parse(
            Eve.Universe.ClientStaticData.OpenJson(typeof(VoidSpaceCatalog).Assembly, null, "void-space.json"));
        var keys = json.RootElement.GetProperty("encounters").EnumerateObject().Select(e => int.Parse(e.Name)).ToArray();
        Assert.NotEmpty(keys);
        const int qaFilament = 62448; // CCP's own test filament: its room has no exit gate
        var missing = Assert.Throws<InvalidOperationException>(() => catalog.Load(qaFilament));
        Assert.Equal("The Void Space encounter data is missing.", missing.Message);
        Assert.All(keys.Where(key => key != qaFilament), key => Assert.NotEmpty(catalog.Load(key).Room.Objects));
    }

    [Fact]
    public void Live_server_graphs_have_recognized_node_and_atom_dispatch()
    {
        var program = Assert.IsType<AirGraphProgram>(AirGraphProgram.Load(
            Environment.GetEnvironmentVariable(Eve.Universe.ClientStaticData.DirectoryVariable)));
        var reachable = program.Reachable(49).ToArray();
        Assert.NotEmpty(reachable);
        var unsupported = reachable.Where(p => !AirGraphInterpreter.Supports(p.Node))
            .Select(p => $"graph {p.GraphId}, type {p.Node.NodeType}, atom {p.Node.Atom}").Distinct();
        Assert.Empty(unsupported);
    }

    [Fact]
    public void Graph_branches_waits_for_the_right_message_and_resumes_once()
    {
        var program = AirGraphProgram.Parse("""
            {"graphs":{
              "1":{"nodes":{
                "root":{"nodeType":1,"connections":{"output":["set"]}},
                "set":{"nodeType":19,"nodeParameters":{"blackboard_key":{"value":"gate"},"blackboard_value":{"value":7}},"connections":{"output":["branch"]}},
                "branch":{"nodeType":22,"nodeParameters":{"blackboard_key":{"value":"gate"},"blackboard_value":{"value":"7"}},"connections":{"on_success":["open"],"on_failure":["bad"]}},
                "bad":{"nodeType":999},
                "open":{"nodeType":39,"nodeParameters":{"node_graph_id":{"value":3}},"connections":{"output":["child"]}},
                "child":{"nodeType":13,"nodeParameters":{"node_graph_id":{"value":2}},"connections":{"on_stop":["done"]}},
                "done":{"nodeType":4,"nodeParameters":{"atom_id":{"value":290}}}
              }},
              "2":{"nodes":{
                "root":{"nodeType":1,"connections":{"output":["wait","tell"]}},
                "tell":{"nodeType":32,"nodeParameters":{"message_key":{"value":"server_start_task"},"message_value":{"value":"inspect"}}},
                "wait":{"nodeType":31,"nodeParameters":{"message_key":{"value":"client_task_complete"}},"connections":{"output":["credit"]}},
                "credit":{"nodeType":4,"nodeParameters":{"atom_id":{"value":365}},"atomParameters":{"skill_points":{"value":17}},"connections":{"output":["end"]}},
                "end":{"nodeType":12}
              }},
              "3":{"nodes":{
                "root":{"nodeType":1,"connections":{"output":["send"]}},
                "send":{"nodeType":33,"nodeParameters":{"message_key":{"value":"client_task_complete"},"message_value":{"value":"inspect"}}}
              }}
            },"types":{}}
            """);
        var state = new AirGraphState();
        var interpreter = new AirGraphInterpreter(program, state, 100);
        interpreter.Start(1);
        Assert.Equal("inspect", state.TaskValue);
        Assert.Equal(2, state.Frames.Count);
        Assert.False(interpreter.Message(3, "client_task_complete", "forged"));
        Assert.False(interpreter.Message(4, "client_task_complete", "inspect"));
        var saved = JsonSerializer.Serialize(state);
        var restored = JsonSerializer.Deserialize<AirGraphState>(saved)!;
        var resumed = new AirGraphInterpreter(program, restored, 200);
        Assert.True(resumed.Message(3, "client_task_complete", "inspect"));
        Assert.False(resumed.Message(3, "client_task_complete", "inspect"));
        Assert.Equal("17", Assert.Single(resumed.Effects).Parameters["skill_points"]!.ToString());
        Assert.Equal(2, restored.Status);
        Assert.Empty(restored.Frames);
        Assert.Equal("7", restored.Board["gate"]!.ToString());

        var skipped = JsonSerializer.Deserialize<AirGraphState>(saved)!;
        var other = new AirGraphInterpreter(program, skipped, 300);
        other.Skip();
        Assert.False(other.Message(3, "client_task_complete", "inspect"));
        Assert.Empty(other.Effects);
        Assert.Empty(skipped.Frames);
        Assert.Equal(3, skipped.Status);
    }

    [Fact]
    public void Boarding_requires_the_server_event_and_repeated_delivery_does_not_repeat_the_reward()
    {
        var program = AirGraphProgram.Parse("""
            {"graphs":{"8":{"nodes":{
              "root":{"nodeType":1,"connections":{"output":["listen"]}},
              "listen":{"nodeType":5,"nodeParameters":{"atom_id":{"value":190},"keep_listening":{"value":1}},
                "atomParameters":{"character_id":{"connection":{"node":"actor","parameter":"blackboard_value"}}},
                "connections":{"validation":["match"],"output":["copy"]}},
              "actor":{"nodeType":18,"nodeParameters":{"blackboard_key":{"value":"pilot"}}},
              "match":{"nodeType":9,"nodeParameters":{"atom_id":{"value":308}},
                "atomParameters":{"value_a":{"connection":{"node":"listen","parameter":"type_id"}},"operator":{"value":"in"},"value_b":{"value":"[4, 6]"}}},
              "copy":{"nodeType":19,"nodeParameters":{"blackboard_key":{"value":"observed"},"blackboard_value":{"connection":{"node":"listen","parameter":"type_id"}}}},
              "watch":{"nodeType":1,"connections":{"output":["changed"]}},
              "changed":{"nodeType":21,"nodeParameters":{"blackboard_key":{"value":"observed"},"keep_listening":{"value":1}},"connections":{"output":["reward"]}},
              "reward":{"nodeType":4,"nodeParameters":{"atom_id":{"value":269}},"atomParameters":{"type_id":{"value":42}}}
            }}},"types":{}}
            """);
        var state = new AirGraphState();
        state.Board["pilot"] = 9;
        var first = new AirGraphInterpreter(program, state, 1);
        first.Start(8);
        first.Event(190, new JsonObject { ["character_id"] = 7, ["type_id"] = 4 });
        first.Event(190, new JsonObject { ["character_id"] = 9, ["type_id"] = 3 });
        Assert.Empty(first.Effects);
        first.Event(190, new JsonObject { ["character_id"] = 9, ["type_id"] = 4 });
        Assert.Equal(269, Assert.Single(first.Effects).Atom);
        var saved = JsonSerializer.Deserialize<AirGraphState>(JsonSerializer.Serialize(state))!;
        var second = new AirGraphInterpreter(program, saved, 2);
        second.Event(190, new JsonObject { ["character_id"] = 9, ["type_id"] = 6 });
        Assert.Equal("6", saved.Board["observed"]!.ToString());
        Assert.Empty(second.Effects);
        Assert.Equal(1, saved.Status);
    }

    [Fact]
    public void Unknown_node_releases_the_pilot_with_a_diagnostic()
    {
        var program = AirGraphProgram.Parse("""
            {"graphs":{"1":{"nodes":{"root":{"nodeType":1,"connections":{"output":["unexpected"]}},"unexpected":{"nodeType":999}}}},"types":{}}
            """);
        var state = new AirGraphState();
        var interpreter = new AirGraphInterpreter(program, state, 0);
        interpreter.Start(1);
        Assert.Equal(3, state.Status);
        Assert.Contains("999", interpreter.Error);
        Assert.Empty(state.Frames);
    }

    [Fact]
    public void Delay_and_sync_resume_only_after_both_inputs()
    {
        var program = AirGraphProgram.Parse("""
            {"graphs":{"1":{"nodes":{
              "root":{"nodeType":1,"connections":{"output":["delay","sync"]}},
              "delay":{"nodeType":17,"nodeParameters":{"delay":{"value":0.5}},"connections":{"output":["sync"]}},
              "sync":{"nodeType":49,"connections":{"output":["save"]}},
              "save":{"nodeType":4,"nodeParameters":{"atom_id":{"value":204}},"atomParameters":{"checkpoint_id":{"value":81}}}
            }}},"types":{}}
            """);
        var state = new AirGraphState();
        new AirGraphInterpreter(program, state, 100).Start(1);
        var restored = JsonSerializer.Deserialize<AirGraphState>(JsonSerializer.Serialize(state))!;
        new AirGraphInterpreter(program, restored, 599).Wake();
        Assert.Null(restored.Checkpoint);
        new AirGraphInterpreter(program, restored, 600).Wake();
        Assert.Equal(81, restored.Checkpoint);
    }
}
