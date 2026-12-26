using System.Text.Json.Nodes;
using Eve.Dungeons;
using Eve.Inventory;
using Eve.Services;
using Eve.Ships;
using Eve.Space;
using Npgsql;

namespace Eve.Host;

internal sealed class AirPocket
{
    public long Instance { get; set; }
    public long Starter { get; set; }
    public long Capsule { get; set; }
    public long Hull { get; set; }
    public bool HullLost { get; set; }
    public bool CapsuleLost { get; set; }
    public int Current { get; set; }
    public Dictionary<int, AirRoom> Rooms { get; set; } = [];
}

internal sealed class AirRoom
{
    public long? RoomId { get; set; }
    public long Beacon { get; set; }
    public SimSceneKey Scene { get; set; }
    public double[] Entry { get; set; } = [];
    public double[] Anchor { get; set; } = [];
    public Dictionary<string, JsonNode?> Context { get; set; } = [];
    public HashSet<int> Guides { get; set; } = [];
    public HashSet<long> Destroyed { get; set; } = [];
    public Dictionary<int, long> Npcs { get; set; } = [];
    public bool Removed { get; set; }
}

internal sealed partial class CharacterServicesComposition
{
    private static readonly Lazy<DungeonCatalog> AirDungeons = new(DungeonCatalog.LoadEmbedded);

    private async Task ReserveAirRoomsAsync(NpgsqlConnection connection, NpgsqlTransaction tx, AirGraphProgram program,
        AirPocket pocket, int system, CancellationToken ct)
    {
        foreach (var (_, node) in program.Reachable(49))
        {
            if (node.NodeType != 4 || node.Atom is not (211 or 409)) continue;
            var dungeon = node.AtomParameters["dungeon_id"]["value"]!.GetValue<int>();
            if (pocket.Rooms.ContainsKey(dungeon)) continue;
            if (pocket.Instance == 0) pocket.Instance = await items.AllocateItemIdAsync(connection, tx, ct);
            pocket.Rooms.Add(dungeon, new AirRoom
            {
                Beacon = await items.AllocateItemIdAsync(connection, tx, ct),
                Scene = new SimSceneKey(system, pocket.Instance, pocket.Rooms.Count + 1)
            });
        }
    }

    private JsonObject ApplyAirWorld(AirGraphState state, AirEffect effect, int system)
    {
        if (spaceSessions is null) throw new InvalidDataException("AIR private simulation is unavailable");
        var p = effect.Parameters;
        var pocket = state.Pocket;
        var origin = new double[3];
        switch (effect.Atom)
        {
            case 208:
                return new JsonObject { ["solar_system_id"] = system, ["position"] = JsonValue.Create(origin) };
            case 211 or 409:
                var dungeon = p["dungeon_id"]!.GetValue<int>();
                var room = pocket.Rooms[dungeon];
                if (AirDungeons.Value.GetDungeon(dungeon) is not DungeonFound found)
                    throw new InvalidDataException($"No room layout for AIR dungeon {dungeon}");
                if (p["grid_offset"] is JsonObject offset)
                    origin = [.. new[] { "x", "y", "z" }.Select(k => offset[k]!.GetValue<double>() * DungeonRoomLayout.RoomBaseDistanceMeters)];
                var layout = DungeonRoomLayout.Build(found.Dungeon, origin, new Dictionary<long, double>());
                if (layout.Rooms.Count == 0) throw new InvalidDataException($"No entry room for AIR dungeon {dungeon}");
                room.RoomId = layout.Rooms[0].RoomId;
                room.Entry = layout.Rooms[0].EntryPoint;
                room.Anchor = layout.Rooms[0].Anchor;
                room.Removed = false;
                room.Scene = room.Scene with { LocationId = p["solar_system_id"]?.GetValue<int>() ?? system };
                if (p["extra_context_key"] is { } key) room.Context[key.ToString()] = p["extra_context_value"]?.DeepClone();
                return new JsonObject
                {
                    ["spawn_id"] = room.Scene.RoomIndex, ["beacon_id"] = room.Beacon,
                    ["entry_position"] = JsonValue.Create(room.Entry), ["spawn_position"] = JsonValue.Create(room.Anchor)
                };
            case 278:
                var destination = pocket.Rooms.Values.Single(r => r.Scene.RoomIndex == p["dungeon_spawn_id"]!.GetValue<int>() && !r.Removed);
                destination.Context[p["message_key"]!.ToString()] = p["message_value"]?.DeepClone();
                return new JsonObject();
            case 214:
                foreach (var site in pocket.Rooms.Values.Where(r => r.Scene.RoomIndex == p["spawn_id"]?.GetValue<int>()))
                    site.Removed = true;
                return new JsonObject();
            case 210:
                pocket.Current = 0;
                return new JsonObject();
            case 270 or 408:
                var target = p["coordinate"] ?? p["position"];
                pocket.Current = pocket.Rooms.Single(pair => !pair.Value.Removed &&
                    JsonNode.DeepEquals(JsonValue.Create(pair.Value.Entry), target)).Key;
                return new JsonObject();
            default:
                throw new InvalidDataException($"AIR dungeon object binding unavailable for atom {effect.Atom} at {effect.Id}");
        }
    }

    private async Task PrepareAirPocketAsync(NpgsqlConnection connection, NpgsqlTransaction tx, AirGraphProgram program,
        AirGraphState state, long character, long ship, CancellationToken ct)
    {
        var pocket = state.Pocket;
        if (state.Status != 1 || pocket.Current == 0 || pocket.CapsuleLost)
        {
            if (pocket.Starter == 0) return;
            if (ship == pocket.Capsule || ship == pocket.Hull)
                await characters.SetShipAsync(connection, tx, character, pocket.Starter, ct);
            foreach (var temporary in new[] { pocket.Capsule, pocket.Hull })
                if (await items.LockAndGetAsync(connection, tx, temporary, ct) is { } item && item.OwnerId == character &&
                    item.Flag == ItemFlags.InSpace && item.LocationId == pocket.Rooms.Values.First().Scene.LocationId)
                    await items.DeleteAsync(connection, tx, item.Id, ct);
            pocket.Current = 0;
            return;
        }
        var room = pocket.Rooms[pocket.Current];
        var scene = program.ClientChild(state.ClientGraph, "active_scene", state.Scene);
        if (scene is null) return;
        if (pocket.Starter == 0 && state.Frames.Values.Any(f => f.Listeners.Any(k =>
                program.Graphs[f.Graph].Nodes[k] is { NodeType: 5, Atom: 190 })))
        {
            // The boarding event's type condition must agree with the client's object search.
            var candidates = program.Graphs[scene.Value].Nodes.Values.Where(n => n is { NodeType: 30, Atom: 182 })
                .Select(n => n.AtomParameters.GetValueOrDefault("type_id")?["value"]?.GetValue<int>()).OfType<int>();
            var required = state.Frames.Values.SelectMany(f => program.Graphs[f.Graph].Nodes.Values)
                .Where(n => n is { NodeType: 9, Atom: 308 } && n.AtomParameters.GetValueOrDefault("value_b")?["connection"]?["parameter"]?.ToString() == "type_id")
                .Select(n => n.AtomParameters["value_a"]["value"]!.ToString());
            var types = candidates.Where(t => required.Contains(t.ToString(System.Globalization.CultureInfo.InvariantCulture))).Distinct().ToArray();
            if (types.Length != 1) throw new InvalidDataException("Missing or ambiguous AIR boarding hull");
            var hullType = types[0];
            if (ship <= 0 || await items.LockAndGetAsync(connection, tx, ship, ct) is not { Flag: ItemFlags.Hangar } original ||
                original.OwnerId != character || (await itemTypes.GetAsync(hullType, ct))?.CategoryId != 6)
                throw new InvalidDataException("Cannot establish AIR boarding inventory");
            pocket.Starter = ship;
            pocket.Capsule = await items.CreateAsync(connection, tx,
                new NewItem(CharacterShips.CapsuleTypeId, character, room.Scene.LocationId, ItemFlags.InSpace, Singleton: true), ct);
            pocket.Hull = await items.CreateAsync(connection, tx,
                new NewItem(hullType, character, room.Scene.LocationId, ItemFlags.InSpace, Singleton: true), ct);
            await characters.SetShipAsync(connection, tx, character, pocket.Capsule, ct);
        }

        var task = program.ClientChild(scene.Value, "active_task", state.TaskValue);
        if (task is null || pocket.Hull == 0) return;
        foreach (var node in program.Graphs[task.Value].Nodes.Values)
        {
            if (node.Atom is not (182 or 98) || node.AtomParameters.GetValueOrDefault("type_id")?["value"] is not { } value) continue;
            var type = value.GetValue<int>();
            if (room.Npcs.ContainsKey(type) || (await itemTypes.GetAsync(type, ct))?.CategoryId != 11) continue;
            // A movement target shared by the guidance tasks must not acquire the hostile NPC AI.
            if (program.Reachable(state.ClientGraph).Any(p => p.Node.Atom == 114 &&
                p.Node.AtomParameters.GetValueOrDefault("type_id")?["value"]?.GetValue<int>() == type))
                room.Guides.Add(type);
            room.Npcs[type] = await items.AllocateItemIdAsync(connection, tx, ct);
        }
    }

    private async Task PublishAirPocketAsync(ClientSession session, long character, long station, AirGraphState state,
        bool restore, IReadOnlySet<long> existingNpcs, CancellationToken ct)
    {
        var pocket = state.Pocket;
        if (spaceSessions is null || pocket.Instance == 0) return;
        var leaving = state.Status != 1 || pocket.CapsuleLost || pocket.Current == 0 && pocket.Starter != 0;
        if (leaving) await spaceSessions.LeaveAirAsync(session, pocket.Instance, pocket.Starter, station, ct);
        foreach (var (id, room) in pocket.Rooms)
        {
            if (room.Entry.Length == 0) continue;
            if (room.Removed || state.Status != 1)
            {
                if (await spaceSessions.RemoveAbyssalSceneAsync(room.Scene, room.Npcs.Values.ToArray(), [], ct) is { } error)
                    Console.Error.WriteLine($"AIR room cleanup: {error}");
                continue;
            }
            if (leaving || id != pocket.Current) continue;
            // Private scene transport requires a boundary. AIR has no Abyssal weather, damage or expiry.
            var boundary = new SimAbyssalBoundaryProfile(room.Anchor, double.MaxValue, 1000, [new(0, 0)]);
            var spec = new SimAbyssalSceneSpec(room.Scene, new([], []), boundary, long.MaxValue);
            if (await spaceSessions.EnsureAbyssalSceneAsync(spec, ct) is { } refusal)
                throw new InvalidDataException(refusal);
            if (pocket.Capsule != 0)
                await spaceSessions.EnterAirAsync(session, character, room.Scene, pocket.Capsule, pocket.HullLost ? 0 : pocket.Hull, room.Entry, room.Anchor, ct);
            foreach (var (type, npc) in room.Npcs)
            {
                if (room.Destroyed.Contains(npc) || !restore && existingNpcs.Contains(npc)) continue;
                var spawn = room.Guides.Contains(type)
                    ? await spaceSessions.SpawnAirGuideAsync(state.Instance, room.Scene, npc, type, room.Anchor, ct)
                    : await spaceSessions.SpawnAbyssalNpcAsync(state.Instance, room.Scene, npc, type, room.Anchor, [1, 0, 0], ct);
                if (spawn.Error is not null) throw new InvalidDataException(spawn.Error);
            }
        }
    }
}
