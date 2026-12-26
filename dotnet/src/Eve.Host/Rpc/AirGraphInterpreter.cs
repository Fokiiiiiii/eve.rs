using System.Globalization;
using System.Text.Json.Nodes;
using Node = Eve.Host.AirGraphProgram.Node;

namespace Eve.Host;

internal sealed record AirEffect(string Id, int Atom, JsonObject Parameters);
internal sealed record AirSignal(string Key, JsonNode? Value);

// A turn runs to the next wait. The caller commits the resulting state and effects together
// before sending signals. Only the frame state (never the graph definitions) is persisted.
internal sealed class AirGraphInterpreter(AirGraphProgram program, AirGraphState state, long now,
    Func<AirEffect, JsonObject>? world = null)
{
    internal Action<int, string>? Trace { get; init; }
    public List<AirEffect> Effects { get; } = [];
    public List<AirSignal> Signals { get; } = [];
    public string? Error { get; private set; }

    private readonly HashSet<(string Frame, string Key)> executing = [];
    private readonly HashSet<(string Frame, string Key)> resolving = [];

    public void Start(int graph) => Run(() => Open(graph, null, null, null));

    public void Wake() => Run(() =>
    {
        foreach (var (frame, data) in state.Frames.ToArray())
            foreach (var (key, due) in data.Delays.ToArray())
                if (due <= now && data.Delays.Remove(key)) Follow(frame, key);
    });

    public void Skip()
    {
        state.Status = 3;
        state.Frames.Clear();
        state.ClientGraph = 0;
        Effects.Clear();
        Signals.Clear();
    }

    public string? StageGap()
    {
        var stage = state.Frames.Values.SingleOrDefault(f => f.Exclusive == "air_server");
        if (stage is null || state.Status != 1) return null;
        var nodes = program.Reachable(stage.Graph).Where(p => p.GraphId == stage.Graph).Select(p => p.Node).ToArray();
        if (nodes.Any(n => n is { NodeType: 5, Atom: 190 }))
            return "Only required modules are known. The remote repair sequence is missing.";
        if (nodes.Any(n => n.Atom == 464))
            return "Mining yields and wreck contents are missing.";
        if (nodes.Any(n => n.Atom == 278))
            return "The combat fleet composition and repair orders are missing.";
        if (nodes.Any(n => n.Atom == 419))
            return "The previous site could not supply the market cargo.";
        var scene = program.ClientChild(state.ClientGraph, "active_scene", state.Scene);
        if (scene is not null && program.Reachable(scene.Value).Any(p => p.Node.Atom == 146))
            return "The pickup containers have no exported contents.";
        return null;
    }

    public bool SkipStage(string scene)
    {
        if (scene != state.Scene || StageGap() is null) return false;
        var (frame, data) = state.Frames.Single(pair => pair.Value.Exclusive == "air_server");
        var nodes = program.Graphs[data.Graph].Nodes;
        // Resume at the authored exit only. Never synthesize a task event or settle the missed rewards.
        var exits = program.Reachable(data.Graph).Where(p => p.GraphId == data.Graph &&
            (p.Node is { NodeType: 4, Atom: 204 } || p.Node.NodeType == 32) &&
            p.Node.Port("output") is [var end] && nodes[end].NodeType == 12).ToArray();
        if (exits.Length != 1) return false;
        var key = nodes.Single(pair => pair.Value == exits[0].Node).Key;
        Run(() => Execute(frame, key, key, null));
        return Error is null && state.Scene != scene;
    }

    public bool Message(int graph, string key, string? value)
    {
        if (state.Status != 1 || state.ClientGraph == 0 || !key.StartsWith("client_", StringComparison.Ordinal))
            return false;
        if (key is "client_task_complete" or "client_complete_task" &&
            (state.TaskValue is null || state.TaskValue != value)) return false;
        var scene = program.ClientChild(state.ClientGraph, "active_scene", state.Scene) ?? state.ClientGraph;
        var task = program.ClientChild(scene, "active_task", state.TaskValue);
        if (task.HasValue && graph != scene && !program.Reachable(task.Value).Any(p => p.GraphId == graph)) return false;
        var delivered = false;
        Run(() =>
        {
            if (!program.Reachable(scene).Any(p => p.GraphId == graph && p.Node.NodeType == 33 &&
                p.Node.Literal("message_key") == key && p.Node.Literal("message_value") == value)) return;
            delivered = Broadcast(31, key, value);
        });
        return delivered;
    }

    public void Event(int atom, JsonObject payload) => Run(() =>
    {
        foreach (var (frame, data) in state.Frames.ToArray())
            foreach (var key in data.Listeners.ToArray())
            {
                var node = Lookup(frame, key);
                if (node is not { NodeType: 5 } || node.Atom != atom) continue;
                var expected = Parameters(frame, node.AtomParameters);
                if (expected.All(pair => Equal(pair.Value, payload[pair.Key]))) Fire(frame, key, payload);
            }
    });

    public static bool Supports(Node node) => node.NodeType switch
    {
        1 or 7 or 12 or 13 or 17 or 18 or 19 or 20 or 21 or 22 or 31 or 32 or 39 or 40 or 42 or 44 or 49 => true,
        4 => node.Atom is 204 or 208 or 210 or 211 or 214 or 269 or 270 or 278 or 290 or 363 or 364 or 365
            or 408 or 409 or 419 or 457 or 459 or 460 or 461 or 464,
        5 => node.Atom is 190 or 305,
        9 => node.Atom is 34 or 308 or 368,
        30 => node.Atom is 285 or 302 or 446 or 458,
        _ => false
    };

    private void Run(Action turn)
    {
        if (state.Status != 1) return;
        try
        {
            turn();
        }
        catch (Exception e) when (e is InvalidDataException or KeyNotFoundException or FormatException or NullReferenceException
            or OverflowException or InvalidOperationException or ArgumentException)
        {
            Error = e.Message;
            Console.Error.WriteLine($"AIR: stopping graph: {Error}");
            Skip();
        }
    }

    private Node? Lookup(string frame, string key) => state.Frames.TryGetValue(frame, out var data)
        ? program.Graphs[data.Graph].Nodes[key] : null;

    private void Open(int graph, string? parent, string? caller, string? exclusive)
    {
        if (exclusive is not null)
            foreach (var pair in state.Frames.Where(p => p.Value.Exclusive == exclusive).ToArray())
                Close(pair.Key, false);
        for (var ancestor = parent; ancestor is not null; ancestor = state.Frames[ancestor].Parent)
            if (state.Frames[ancestor].Graph == graph) throw new InvalidDataException($"Recursive subgraph {graph}");
        var frame = Guid.NewGuid().ToString("N");
        state.Frames.Add(frame, new AirFrame { Graph = graph, Parent = parent, Caller = caller, Exclusive = exclusive });
        var nodes = program.Graphs[graph].Nodes;
        if (!nodes.Values.Any(n => n.NodeType == 1)) throw new InvalidDataException($"No root in graph {graph}");
        if (parent is not null) Follow(parent, caller!, "on_start");
        foreach (var (key, node) in nodes)
            if (node.NodeType == 1) Follow(frame, key);
    }

    private void Close(string frame, bool resume)
    {
        if (!state.Frames.TryGetValue(frame, out var data)) return;
        foreach (var child in state.Frames.Where(p => p.Value.Parent == frame).ToArray()) Close(child.Key, false);
        foreach (var (key, node) in program.Graphs[data.Graph].Nodes)
            if (node.NodeType == 20) Follow(frame, key);
        state.Frames.Remove(frame);
        if (resume && data.Parent is { } parent) Follow(parent, data.Caller!, "on_stop");
        else if (data.Parent is null && state.Status == 1) Skip();
    }

    private void Follow(string frame, string key, string port = "output", JsonObject? args = null)
    {
        if (Lookup(frame, key) is not { } node) return;
        Trace?.Invoke(state.Frames[frame].Graph, key);
        foreach (var next in node.Port(port)) Execute(frame, next, key, args);
    }

    private bool Broadcast(int type, string name, JsonNode? value)
    {
        var delivered = false;
        foreach (var (frame, data) in state.Frames.ToArray())
            foreach (var key in data.Listeners.ToArray())
            {
                var node = Lookup(frame, key);
                if (node?.NodeType != type || node.Literal(type == 31 ? "message_key" : "blackboard_key") != name)
                    continue;
                var args = new JsonObject { ["key"] = name, ["value"] = value?.DeepClone() };
                args[name] = value?.DeepClone();
                delivered |= Fire(frame, key, args);
            }
        return delivered;
    }

    private bool Fire(string frame, string key, JsonObject args)
    {
        if (Lookup(frame, key) is not { } node) return false;
        var data = state.Frames[frame];
        data.Outputs[key] = args;
        foreach (var validation in node.Port("validation"))
            if (!Execute(frame, validation, key, args)) return false;
        if (node.Number("keep_listening") == 0) data.Listeners.Remove(key);
        Follow(frame, key, args: args);
        return true;
    }

    private bool Execute(string frame, string key, string from, JsonObject? args)
    {
        if (Lookup(frame, key) is not { } node) return false;
        var data = state.Frames[frame];
        Trace?.Invoke(data.Graph, key);
        if (!Supports(node)) throw new InvalidDataException($"Graph {data.Graph}, node {key}: unsupported type {node.NodeType}, atom {node.Atom}");
        if (!executing.Add((frame, key))) throw new InvalidDataException($"Cycle at {data.Graph}/{key}");
        try
        {
            var p = Parameters(frame, node.NodeParameters);
            var name = p["blackboard_key"]?.ToString() ?? "";
            var message = p["message_key"]?.ToString() ?? "";
            var value = p["message_value"];
            bool Branch(bool pass)
            {
                Follow(frame, key, pass ? "on_success" : "on_failure", args);
                return pass;
            }
            switch (node.NodeType)
            {
                case 4:
                    Act(frame, key, node);
                    break;
                case 5 or 21 or 31:
                    if (data.Listeners.Add(key) && node.NodeType == 21 && node.Number("validate_on_start") != 0)
                        Fire(frame, key, new JsonObject { [name] = state.Board.GetValueOrDefault(name)?.DeepClone() });
                    return true;
                case 7:
                    var all = node.Literal("require_all") != "0";
                    var result = all;
                    foreach (var child in node.Port("validation"))
                    {
                        if (Execute(frame, child, key, args) == all) continue;
                        result = !all;
                        if (node.Number("run_all") == 0) break;
                    }
                    return Branch(result);
                case 9:
                    var atom = Parameters(frame, node.AtomParameters);
                    var valid = node.Atom switch
                    {
                        34 => Compare(args?[atom["parameter_key"]!.ToString()], atom["parameter_value"], atom),
                        308 => Compare(atom["value_a"], atom["value_b"], atom),
                        368 => atom["value"] is null,
                        _ => throw new InvalidDataException($"Invalid condition {node.Atom}")
                    };
                    return Branch(valid != (node.Number("is_not") != 0));
                case 12:
                    Close(frame, true);
                    return true;
                case 13:
                    if (!state.Frames.Values.Any(f => f.Parent == frame && f.Caller == key))
                        Open(node.Number("node_graph_id"), frame, key, node.Literal("exclusive_key"));
                    return true;
                case 17:
                    var seconds = double.Parse(p["delay"]?.ToString() ?? "1", CultureInfo.InvariantCulture);
                    data.Delays[key] = checked(now + (long)(seconds * 1000));
                    return true;
                case 19:
                    var changed = !JsonNode.DeepEquals(state.Board.GetValueOrDefault(name), p["blackboard_value"]);
                    state.Board[name] = p["blackboard_value"]?.DeepClone();
                    if (changed || node.Number("force_scatter") != 0)
                        Broadcast(21, name, state.Board[name]);
                    break;
                case 22:
                    return Branch(Compare(state.Board.GetValueOrDefault(name), p["blackboard_value"], p));
                case 32:
                    if (message == "server_start_scene")
                    {
                        state.Scene = value?.ToString();
                        if (program.ClientChild(state.ClientGraph, "active_scene", state.Scene) is { } scene &&
                            program.ClientChild(scene, "active_task", state.TaskValue) is null)
                        {
                            state.TaskKey = null;
                            state.TaskValue = null;
                        }
                    }
                    if (message is "server_start_task" or "server_on_activate_task")
                    {
                        state.TaskKey = message;
                        state.TaskValue = value?.ToString();
                    }
                    Signals.Add(new(message, value));
                    break;
                case 39:
                    state.ClientGraph = node.Number("node_graph_id");
                    if (!program.Graphs.ContainsKey(state.ClientGraph)) throw new InvalidDataException("Missing client graph");
                    Signals.Add(new("start", state.ClientGraph));
                    break;
                case 40:
                    state.ClientGraph = 0;
                    Signals.Add(new("stop", null));
                    break;
                case 42:
                    if (!Broadcast(31, message, value)) Signals.Add(new("local", message));
                    break;
                case 44:
                    Signals.Add(new("analytics", p["datapoint"]));
                    break;
                case 49:
                    if (!data.Inputs.TryGetValue(key, out var seen)) data.Inputs[key] = seen = [];
                    seen.Add(from);
                    if (program.Graphs[data.Graph].Nodes.Any(pair => !seen.Contains(pair.Key) &&
                        pair.Value.Connections.Values.Any(port => port.Contains(key)))) return true;
                    break;
                default:
                    throw new InvalidDataException($"Unexpected execution of type {node.NodeType}");
            }
            Follow(frame, key, args: args);
            return true;
        }
        finally { executing.Remove((frame, key)); }
    }

    private JsonObject Parameters(string frame, Dictionary<string, JsonObject> source)
    {
        var result = new JsonObject();
        foreach (var (key, parameter) in source)
        {
            var value = parameter["connection"] is JsonObject link
                ? Read(frame, link["node"]!.ToString(), link["parameter"]!.ToString())
                : parameter["value"];
            result[key] = value?.DeepClone();
        }
        return result;
    }

    private JsonNode? Read(string frame, string key, string output)
    {
        var data = state.Frames[frame];
        var node = program.Graphs[data.Graph].Nodes[key];
        Trace?.Invoke(data.Graph, key);
        if (node.NodeType is 18 or 19 or 21) return state.Board.GetValueOrDefault(node.Literal("blackboard_key")!);
        if (data.Outputs.TryGetValue(key, out var cached)) return cached[output];
        if (node.NodeType != 30 || !resolving.Add((frame, key)))
            throw new InvalidDataException($"Invalid output {data.Graph}/{key}/{output}");
        try
        {
            var p = Parameters(frame, node.AtomParameters);
            var values = node.Atom switch
            {
                285 => new JsonObject { ["checkpoint_id"] = state.Checkpoint },
                302 => new JsonObject { ["value"] = long.Parse(p["value"]!.ToString(), CultureInfo.InvariantCulture) },
                446 => new JsonObject { ["value"] = null },
                458 => World(new($"{data.Graph}/{key}", node.Atom, p)),
                _ => throw new InvalidDataException($"Unsupported getter {node.Atom}")
            };
            if (node.Number("cache_values") != 0) data.Outputs[key] = values;
            return values[output];
        }
        finally { resolving.Remove((frame, key)); }
    }

    private JsonObject World(AirEffect effect) => world?.Invoke(effect)
        ?? throw new InvalidDataException($"World action {effect.Atom} unavailable at {effect.Id}");

    private void Act(string frame, string key, Node node)
    {
        var data = state.Frames[frame];
        var p = Parameters(frame, node.AtomParameters);
        if (p["character_id"] is { } target && !Equal(target, state.Board.GetValueOrDefault("character_id")))
            throw new InvalidDataException("Foreign AIR target");
        var effect = new AirEffect($"{data.Graph}/{key}", node.Atom, p);
        switch (node.Atom)
        {
            case 204:
                var checkpoint = p["checkpoint_id"]!.GetValue<int>();
                if (state.Checkpoint != checkpoint) Signals.Add(new("checkpoint", checkpoint));
                state.Checkpoint = checkpoint;
                break;
            case 290:
                state.Status = 2;
                state.ClientGraph = 0;
                state.Frames.Clear();
                break;
            case 269 or 363 or 364 or 365 or 419:
                if (state.Receipts.Add(effect.Id)) Effects.Add(effect);
                break;
            default:
                data.Outputs[key] = World(effect);
                break;
        }
    }

    private static bool Equal(JsonNode? left, JsonNode? right) =>
        JsonNode.DeepEquals(left, right) || left is not null && right is not null && left.ToString() == right.ToString();

    private static bool Compare(JsonNode? left, JsonNode? right, JsonObject parameters)
    {
        var result = (parameters["operator"]?.ToString() ?? "equalTo") switch
        {
            "equalTo" => Equal(left, right),
            "greaterThan" => decimal.TryParse(left?.ToString(), CultureInfo.InvariantCulture, out var a) &&
                decimal.TryParse(right?.ToString(), CultureInfo.InvariantCulture, out var b) && a > b,
            "in" => right?.ToString().Trim('[', ']').Split(',', StringSplitOptions.TrimEntries |
                StringSplitOptions.RemoveEmptyEntries).Contains(left?.ToString()) == true,
            var op => throw new InvalidDataException($"Unknown AIR comparison {op}")
        };
        return result != (parameters["flipped"]?.ToString() == "1");
    }
}
