using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Eve.Dungeons;
using Eve.Space;

namespace Eve.Host;

internal sealed class AirPocket
{
    public long Instance { get; set; }
    public long Starter { get; set; }
    public long Capsule { get; set; }
    public long Hull { get; set; }
    public HashSet<long> Fitted { get; set; } = [];
    public bool Released { get; set; }
    public bool HullLost { get; set; }
    public bool CapsuleLost { get; set; }
    public int Current { get; set; }
    public Dictionary<int, AirRoom> Rooms { get; set; } = [];

    public bool Lose(long ship, long lost, IReadOnlyList<double> position)
    {
        if (!Rooms.TryGetValue(Current, out var room)) return false;
        if (lost == ship && lost == Hull && !HullLost)
        {
            HullLost = true;
            room.Entry = position.ToArray();
            return true;
        }
        if (lost == ship && lost == Capsule && !CapsuleLost)
        {
            CapsuleLost = true;
            Current = 0;
            return true;
        }
        return room.Npcs.ContainsValue(lost) && room.Destroyed.Add(lost);
    }
}

internal sealed class AirRoom
{
    public long? RoomId { get; set; }
    public long Visitor { get; set; }
    public double[] ReturnPosition { get; set; } = [];
    public long Beacon { get; set; }
    public int SpawnId { get; set; }
    public SimSceneKey Scene { get; set; }
    public double[] Entry { get; set; } = [];
    public double[] Anchor { get; set; } = [];
    public Dictionary<string, JsonNode?> Context { get; set; } = [];
    public HashSet<int> Guides { get; set; } = [];
    public HashSet<long> Destroyed { get; set; } = [];
    public Dictionary<int, long> Npcs { get; set; } = [];
    public Dictionary<int, int> SpawnPoints { get; set; } = [];
    public Dictionary<int, long> Items { get; set; } = [];
    public HashSet<long> Hidden { get; set; } = [];
    public HashSet<long> Untargetable { get; set; } = [];
    public Dictionary<string, long> Waypoints { get; set; } = [];
    public bool Removed { get; set; }
}

internal sealed class AirDungeon
{
    public int EntryObjectId { get; init; }
    public Dictionary<int, Room> Rooms { get; init; } = [];
    public Room Entry => Rooms.Values.Single(r => r.Objects.ContainsKey(EntryObjectId));

    internal sealed class Room
    {
        public Dictionary<int, Placement> Objects { get; init; } = [];
    }

    internal sealed class Placement
    {
        public int ObjectId { get; init; }
        public int TypeId { get; init; }
        public required DungeonPosition Position { get; init; }
        public double? Radius { get; init; }
        public double Yaw { get; init; }
        public double Pitch { get; init; }
        public double Roll { get; init; }
        public string? GroupTag { get; init; }
        public JsonObject? GuardCommand { get; init; }
        public Dictionary<int, Entity> Entities { get; init; } = [];

        public double[] At(double[] origin) => [origin[0] + Position.X!.Value,
            origin[1] + Position.Y!.Value, origin[2] + Position.Z!.Value];
    }

    internal sealed record Entity(int EntityId, int NpcGroupingId, int TriggerSpawn, string? BehaviorName);

    public void Validate(int id)
    {
        if (Rooms.Values.Count(r => r.Objects.ContainsKey(EntryObjectId)) != 1)
            throw new InvalidDataException($"Ambiguous or missing entry in AIR dungeon {id}");
        foreach (var room in Rooms.Values)
            foreach (var (key, obj) in room.Objects)
            {
                if (key <= 0 || obj.ObjectId != key || obj.TypeId <= 0 ||
                    obj.Position is not { X: not null, Y: not null, Z: not null } ||
                    !obj.At([0, 0, 0]).All(double.IsFinite) ||
                    obj.Entities.Any(pair => pair.Key != pair.Value.EntityId || pair.Value.NpcGroupingId <= 0))
                    throw new InvalidDataException($"Invalid AIR dungeon {id} object {key}");
            }
    }
}

internal sealed partial class AirGraphProgram
{
    [JsonIgnore]
    public Dictionary<int, AirDungeon> Dungeons { get; private set; } = [];

    public void ReadRooms(string json)
    {
        var rooms = JsonSerializer.Deserialize<Dictionary<int, AirDungeon>>(json, JsonSerializerOptions.Web)
            ?? throw new InvalidDataException("Empty AIR dungeon export");
        foreach (var (id, dungeon) in rooms) dungeon.Validate(id);
        Dungeons = rooms;
    }

    // ModuleActive predicates in the following combat scene identify required equipment, not a complete fitting.
    public int[] RequiredModules(AirGraphState state)
    {
        var stage = state.Frames.Values.SingleOrDefault(f => f.Exclusive == "air_server");
        if (stage?.Parent is null || stage.Caller is null) return [];
        var master = Graphs[state.Frames[stage.Parent].Graph].Nodes;
        return master[stage.Caller].Port("on_stop").Select(key => master[key]).Where(n => n.NodeType == 13)
            .SelectMany(n => n.Port("on_start")).Select(key => master[key])
            .Where(n => n.Literal("message_key") == "server_start_scene")
            .Select(n => ClientChild(state.ClientGraph, "active_scene", n.Literal("message_value"))).OfType<int>()
            .SelectMany(Reachable).Where(p => p.Node is { NodeType: 9, Atom: 31 })
            .Select(p => p.Node.AtomParameters.GetValueOrDefault("type_id")?["value"]?.GetValue<int>())
            .OfType<int>().Distinct().Order().ToArray();
    }

    public IEnumerable<int> SiteIds() =>
        Reachable(49).Where(pair => pair.Node is { NodeType: 4, Atom: 211 or 409 })
            .Concat(Reachable(716).Where(pair => pair.Node is { NodeType: 9, Atom: 146 }))
            .Select(pair => pair.Node.AtomParameters.GetValueOrDefault("dungeon_id")?["value"]?.GetValue<int>())
            .OfType<int>().Distinct();

    public JsonObject ApplyWorld(AirGraphState state, AirEffect effect, int system)
    {
        var p = effect.Parameters;
        var pocket = state.Pocket;
        int Number(string key) => p[key]?.GetValue<int>() ?? throw new InvalidDataException($"Missing AIR {key}");
        var location = p["solar_system_id"]?.GetValue<int>() ?? system;
        AirRoom Spawn() => pocket.Rooms.Values.Single(r => r.Scene.LocationId == location &&
            r.SpawnId == Number("dungeon_spawn_id") && r.RoomId.HasValue);
        switch (effect.Atom)
        {
            case 208:
                return new JsonObject { ["solar_system_id"] = system, ["position"] = JsonValue.Create(new double[3]) };
            case 211 or 409:
                var id = Number("dungeon_id");
                var room = pocket.Rooms[id];
                if (!Dungeons.TryGetValue(id, out var site))
                    throw new InvalidDataException($"Missing export for AIR dungeon {id}");
                var origin = p["position"]?.Deserialize<double[]>() ?? new double[3];
                if (p["grid_offset"] is JsonObject offset)
                    foreach (var (axis, index) in new[] { ("x", 0), ("y", 1), ("z", 2) })
                        origin[index] += offset[axis]!.GetValue<double>() * DungeonRoomLayout.RoomBaseDistanceMeters;
                var entry = site.Entry;
                room.RoomId = site.Rooms.Single(pair => pair.Value == entry).Key;
                room.Anchor = origin;
                room.Entry = entry.Objects[site.EntryObjectId].At(origin);
                room.Removed = false;
                room.Scene = room.Scene with { LocationId = location };
                if (p["extra_context_key"] is { } key) room.Context[key.ToString()] = p["extra_context_value"]?.DeepClone();
                return new JsonObject
                {
                    ["spawn_id"] = room.SpawnId, ["beacon_id"] = room.Beacon,
                    ["entry_position"] = JsonValue.Create(room.Entry), ["spawn_position"] = JsonValue.Create(room.Anchor)
                };
            case 278:
                var destination = Spawn();
                var message = p["message_key"]!.ToString();
                var value = p["message_value"];
                if (message.EndsWith(" POI", StringComparison.Ordinal))
                {
                    var point = checked((int)value!.GetValue<long>());
                    // A point of interest can also be a ship type. Keep an unresolved type in context only.
                    var group = message[..^4];
                    if (destination.Items.TryGetValue(point, out var marker) || destination.Npcs.TryGetValue(point, out marker))
                        destination.Waypoints[group] = marker;
                    else destination.Waypoints.Remove(group);
                }
                destination.Context[message] = value?.DeepClone();
                break;
            case 457 or 458 or 459 or 464:
                var target = Spawn();
                var item = target.Items[Number("dungeon_object_id")];
                if (effect.Atom == 458) return new JsonObject { ["item_id"] = item };
                if (effect.Atom == 457) target.Untargetable.Remove(item);
                if (effect.Atom == 459) target.Untargetable.Add(item);
                if (effect.Atom == 464) target.Destroyed.Add(item);
                break;
            case 460 or 461:
                var itemId = p["item_id"]!.GetValue<long>();
                var owner = pocket.Rooms.Values.Single(r => r.Scene.LocationId == location && !r.Removed &&
                    r.RoomId.HasValue && r.Items.ContainsValue(itemId));
                if (effect.Atom == 460) owner.Hidden.Add(itemId);
                else owner.Hidden.Remove(itemId);
                break;
            case 214:
                foreach (var pair in pocket.Rooms.Where(pair => pair.Value.SpawnId == p["spawn_id"]?.GetValue<int>() &&
                             pair.Value.Scene.LocationId == location))
                {
                    pair.Value.Removed = true;
                    if (pocket.Current == pair.Key) pocket.Current = 0;
                }
                break;
            case 210:
                if (pocket.Rooms.GetValueOrDefault(pocket.Current)?.Visitor is not > 0) pocket.Current = 0;
                break;
            case 270 or 408:
                var coordinates = p["coordinate"] ?? p["position"];
                pocket.Current = pocket.Rooms.Single(pair => !pair.Value.Removed && pair.Value.RoomId.HasValue &&
                    JsonNode.DeepEquals(JsonValue.Create(pair.Value.Entry), coordinates)).Key;
                break;
            default:
                throw new InvalidDataException($"Unknown AIR world action {effect.Atom} at {effect.Id}");
        }
        return new JsonObject();
    }
}
