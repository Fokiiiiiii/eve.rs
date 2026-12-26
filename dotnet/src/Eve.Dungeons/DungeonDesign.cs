using System.Text.Json;
using System.Text.Json.Serialization;

namespace Eve.Dungeons;

public sealed record DesignRoom(long Id, string Name, DungeonPosition? Position = null);
public sealed record DesignObject(long Id, int TypeId, long RoomId, DungeonPosition Position);
public sealed record DesignGate(long Id, int TypeId, long RoomId, long Destination, DungeonPosition Position);
public sealed record DesignGroup(long RoomId, string Query, int Count, string Trigger = "room_entered",
    int? DelaySeconds = null, int? Prerequisite = null, double? RangeMeters = null);
public sealed record DesignLoot(int TypeId, int Quantity);

/// <summary>A complete replacement layout. The first room is the entrance. Group numbers start at one.</summary>
public sealed record DungeonDesign(IReadOnlyList<DesignRoom> Rooms, IReadOnlyList<DesignObject> Objects,
    IReadOnlyList<DesignGate> Gates, IReadOnlyList<DesignGroup> Groups, IReadOnlyList<DesignLoot> Loot)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict,
    };

    public static DungeonDesign Parse(string json) =>
        JsonSerializer.Deserialize<DungeonDesign>(json, Json) ?? throw new InvalidDataException("Missing dungeon design.");

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public Dungeon Build(Dungeon basis)
    {
        if (Rooms is not { Count: > 0 } || Objects is null || Gates is null || Groups is null || Loot is null)
            throw new InvalidDataException("Specify rooms, objects, gates, groups and loot.");
        static bool Valid(DungeonPosition? p) => p is { X: double x, Y: double y, Z: double z }
            && double.IsFinite(x) && double.IsFinite(y) && double.IsFinite(z);
        var names = new Dictionary<long, string>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var room in Rooms)
            if (room is null || room.Id <= 0 || string.IsNullOrWhiteSpace(room.Name) ||
                !names.TryAdd(room.Id, room.Name) || !used.Add(room.Name) || room.Position is not null && !Valid(room.Position))
                throw new InvalidDataException("Rooms need unique positive IDs, names and finite positions.");
        var ids = new HashSet<long>();
        foreach (var prop in Objects)
            if (prop is null || prop.Id <= 0 || !ids.Add(prop.Id) || prop.TypeId <= 0 || !names.ContainsKey(prop.RoomId) || !Valid(prop.Position))
                throw new InvalidDataException("Invalid object ID, type, room or position.");
        foreach (var gate in Gates)
            if (gate is null || gate.Id <= 0 || !ids.Add(gate.Id) || gate.TypeId <= 0 || gate.RoomId == gate.Destination ||
                !names.ContainsKey(gate.RoomId) || !names.ContainsKey(gate.Destination) || !Valid(gate.Position))
                throw new InvalidDataException("Invalid gate ID, type, position or room reference.");
        var reachable = new HashSet<long> { Rooms[0].Id };
        while (Gates.Any(gate => reachable.Contains(gate.RoomId) && reachable.Add(gate.Destination))) { }
        if (reachable.Count != Rooms.Count)
            throw new InvalidDataException("A room cannot be reached from the entrance.");
        foreach (var group in Groups)
            if (group is null || !names.ContainsKey(group.RoomId) || string.IsNullOrWhiteSpace(group.Query) || group.Count <= 0 ||
                WaveRules.ParseTrigger(group.Trigger) is not { } trigger ||
                (trigger is WaveTrigger.Timer or WaveTrigger.RoomTimer ? group.DelaySeconds is not > 0 : group.DelaySeconds.HasValue) ||
                (trigger == WaveTrigger.Proximity ? group.RangeMeters is not > 0 || !double.IsFinite(group.RangeMeters.Value) : group.RangeMeters.HasValue) ||
                group.Prerequisite.HasValue && trigger is not (WaveTrigger.Attacked or WaveTrigger.WaveCleared))
                throw new InvalidDataException("Invalid NPC group, trigger or trigger parameters.");
        if (Loot.Any(item => item is null || item.TypeId <= 0 || item.Quantity <= 0) || Loot.Count > 0 && Groups.Count == 0)
            throw new InvalidDataException("Wreck loot needs a valid type, quantity and NPC group.");
        return basis with
        {
            EntryRoomKey = Rooms[0].Name,
            CompletionMode = Groups.Count == 0 ? WavePlanner.CaptureCompletion : null,
            Rooms = [.. Rooms.Select((r, i) => new DungeonRoom(r.Name, r.Id, i == 0) { PositionOffset = r.Position })],
            Props = [.. Objects.Select(o => new DungeonProp(o.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                o.TypeId, [], names[o.RoomId], o.Position))],
            Gates = [.. Gates.Select(g => new DungeonGate(g.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                g.TypeId, g.Id, null, names[g.Destination], []) { SourceRoomKey = names[g.RoomId], PositionOffset = g.Position })],
            Waves = [.. Groups.Select((g, i) => new DungeonWave(null, i + 1, g.Trigger, names[g.RoomId], g.Query,
                g.Count, true, g.DelaySeconds, null, [], []) { Prerequisite = g.Prerequisite, RangeMeters = g.RangeMeters })],
        };
    }
}
