using System.Text.Json;
using System.Text.Json.Nodes;
using Eve.Universe;

namespace Eve.Host;

internal sealed partial class AirGraphProgram
{
    public sealed class Graph
    {
        public Dictionary<string, Node> Nodes { get; init; } = [];
    }

    public sealed class Node
    {
        public int NodeType { get; init; }
        public Dictionary<string, JsonObject> NodeParameters { get; init; } = [];
        public Dictionary<string, JsonObject> AtomParameters { get; init; } = [];
        public Dictionary<string, string[]> Connections { get; init; } = [];

        public string[] Port(string key) => Connections.GetValueOrDefault(key) ?? [];
        public string? Literal(string key) => NodeParameters.GetValueOrDefault(key)?["value"]?.ToString();
        public int Number(string key) => int.TryParse(Literal(key), out var value) ? value : 0;
        public int Atom => Number("atom_id");
    }

    public Dictionary<int, Graph> Graphs { get; init; } = [];
    public Dictionary<int, JsonObject> Types { get; init; } = [];

    public static AirGraphProgram Parse(string json)
    {
        var program = JsonSerializer.Deserialize<AirGraphProgram>(json, JsonSerializerOptions.Web)
            ?? throw new InvalidDataException("Empty node graph export");
        foreach (var node in program.Graphs.Values.SelectMany(g => g.Nodes.Values))
        {
            if (program.Types.GetValueOrDefault(node.NodeType)?["parameters"]?["inputs"] is not JsonArray inputs)
                continue;
            foreach (var input in inputs)
                if (input?["parameterKey"] is { } key && input["defaultValue"] is { } value &&
                    !node.NodeParameters.ContainsKey(key.ToString()))
                    node.NodeParameters[key.ToString()] = new JsonObject { ["value"] = value.DeepClone() };
        }
        return program;
    }

    public static AirGraphProgram? Load(string? directory)
    {
        string Read(string name)
        {
            using var reader = new StreamReader(ClientStaticData.OpenJson(typeof(AirGraphProgram).Assembly, directory, name));
            return reader.ReadToEnd();
        }
        try
        {
            var program = Parse(Read("node-graphs.json"));
            program.ReadRooms(Read("air-dungeons.json"));
            if (program.Graphs.ContainsKey(49) && program.Graphs.ContainsKey(716))
            {
                // Validate references before attaching a session. Unknown executable nodes are
                // diagnosed at the point of execution, not on unrelated client branches.
                foreach (var root in new[] { 49, 716 })
                    if (!program.Reachable(root).ToArray().Any(p => p.GraphId == root && p.Node.NodeType == 1))
                        throw new InvalidDataException($"Missing root in AIR graph {root}");
                return program;
            }
            Console.Error.WriteLine("AIR: missing master graph in client export");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or KeyNotFoundException or InvalidOperationException)
        {
            Console.Error.WriteLine($"AIR: cannot load node graph export: {e.Message}");
        }
        return null;
    }

    public int? ClientChild(int root, string key, string? value)
    {
        if (value is null || !Graphs.TryGetValue(root, out var graph)) return null;
        var pending = new Queue<string>(graph.Nodes.Values.Where(n => n.NodeType == 22 &&
            n.Literal("blackboard_key") == key && n.Literal("blackboard_value") == value)
            .SelectMany(n => n.Port("on_success")));
        var seen = new HashSet<string>();
        while (pending.TryDequeue(out var id))
        {
            if (!seen.Add(id)) continue;
            var node = graph.Nodes[id];
            if (node.NodeType == 13) return node.Number("node_graph_id");
            if (node.NodeType == 4)
                foreach (var next in node.Port("output")) pending.Enqueue(next);
        }
        return null;
    }

    // Only execution edges and parameter dependencies are live. Old disconnected branches
    // in the same graph can refer to an entirely different set of chapters.
    public IEnumerable<(int GraphId, Node Node)> Reachable(int root)
    {
        var pending = new Stack<int>();
        pending.Push(root);
        var graphs = new HashSet<int>();
        while (pending.TryPop(out var id))
        {
            if (!graphs.Add(id)) continue;
            var nodes = Graphs[id].Nodes;
            var work = new Stack<string>(nodes.Where(p => p.Value.NodeType is 1 or 20).Select(p => p.Key));
            var seen = new HashSet<string>();
            while (work.TryPop(out var key))
            {
                if (!seen.Add(key)) continue;
                var node = nodes[key];
                yield return (id, node);
                if (node.NodeType == 13) pending.Push(node.Number("node_graph_id"));
                foreach (var next in node.Connections.Values.SelectMany(port => port)) work.Push(next);
                foreach (var parameter in node.NodeParameters.Values.Concat(node.AtomParameters.Values))
                    if (parameter["connection"]?["node"] is { } source) work.Push(source.ToString());
            }
        }
    }
}

internal sealed class AirGraphState
{
    public AirPocket Pocket { get; set; } = new();
    public int Status { get; set; } = 1;
    public int? Checkpoint { get; set; }
    public string? Connection { get; set; }
    public int ClientGraph { get; set; }
    public string? Scene { get; set; }
    public string? TaskKey { get; set; }
    public string? TaskValue { get; set; }
    public string Instance { get; set; } = Guid.NewGuid().ToString("N");
    public Dictionary<string, JsonNode?> Board { get; set; } = [];
    public Dictionary<string, AirFrame> Frames { get; set; } = [];
    public HashSet<string> Receipts { get; set; } = [];
}

internal sealed class AirFrame
{
    public int Graph { get; set; }
    public string? Parent { get; set; }
    public string? Caller { get; set; }
    public string? Exclusive { get; set; }
    public HashSet<string> Listeners { get; set; } = [];
    public Dictionary<string, long> Delays { get; set; } = [];
    public Dictionary<string, HashSet<string>> Inputs { get; set; } = [];
    public Dictionary<string, JsonObject> Outputs { get; set; } = [];
}
