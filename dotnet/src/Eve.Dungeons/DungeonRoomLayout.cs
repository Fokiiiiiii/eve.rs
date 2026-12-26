using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Eve.Dungeons;

/// <summary>A room of a dungeon site in its system: its order (0 is the entry), its anchor, and the point a pilot warps to on entering it.</summary>
public sealed record RoomPlacement(int Index, string Key, long? RoomId, double[] Anchor, double[] EntryPoint);

/// <summary>
/// An acceleration gate of a dungeon: <paramref name="GateIndex"/> is its place in the dungeon's gate list (its id within the instance),
/// <paramref name="SourceRoomKey"/> anchors its position, <see cref="ClearanceRoomKey"/> controls when it unlocks, and
/// <paramref name="DestinationRoomKey"/> is the room it leads to.
/// </summary>
public sealed record GatePlacement(int GateIndex, string Key, long TypeId, string DestinationRoomKey, string SourceRoomKey, IReadOnlyList<long> AllowedRaces, double Radius, double[] Position)
{
    /// <summary>The room whose completion unlocks the gate; it can differ from the room used to anchor its position.</summary>
    public string? ClearanceRoomKey { get; init; }

    /// <summary>The authored gate object ID used by the client's ship restrictions window.</summary>
    public long? DungeonObjectId { get; init; }

    /// <summary>The type list of the ships the gate takes, and of the types a ship must not have fitted.</summary>
    public (int? Ships, int? Fitted) TypeLists { get; init; }
}

/// <summary>The rooms and the placed gates of one dungeon instance in its system.</summary>
public sealed record DungeonLayout(IReadOnlyList<RoomPlacement> Rooms, IReadOnlyList<GatePlacement> Gates)
{
    /// <summary>The room with the key, or null when the dungeon has none.</summary>
    public RoomPlacement? Room(string key) => Rooms.FirstOrDefault(room => room.Key == key);
}

public static class DungeonRoomLayout
{
    /// <summary>The acceleration gate type (the client's gate, group 366, radius from the SDE). A gate whose type has no radius in the SDE is not placed.</summary>
    public const long AccelerationGateTypeId = 17_831;

    /// <summary>The group of every gate between the rooms of a dungeon.</summary>
    public const long AccelerationGateGroupId = 366;

    public const double RoomBaseDistanceMeters = 1_000_000;

    public const double RoomDistanceStepMeters = 400_000;

    public const double RoomVerticalStepMeters = 10_000;

    public const double GateRingMeters = 22_000;

    /// <summary>How far in front of its room's anchor a pilot arrives, away from the site, metres.</summary>
    public const double EntryOffsetMeters = 15_000;

    // the golden angle: rooms spread around the site without two of them on one bearing
    private const double GoldenAngle = 2.399963229728653;

    /// <summary>Lays out a dungeon's rooms and gates around <paramref name="origin"/> (the site's position in its system, metres).</summary>
    public static DungeonLayout Build(Dungeon dungeon, double[] origin, IReadOnlyDictionary<long, double> gateRadii)
    {
        ArgumentNullException.ThrowIfNull(gateRadii);
        ArgumentNullException.ThrowIfNull(dungeon);
        ArgumentNullException.ThrowIfNull(origin);
        if (origin.Length != 3)
        {
            throw new ArgumentException("the origin has three coordinates", nameof(origin));
        }
        var ordered = dungeon.Rooms
            .OrderBy(room => room.Entry || room.Key == dungeon.EntryRoomKey
                ? 0
                : string.Equals(room.InitialState, "active", StringComparison.OrdinalIgnoreCase) ? 1 : 2)
            .ThenBy(room => SuffixOf(room.Key))
            .ToList();
        var rooms = new RoomPlacement[ordered.Count];
        for (var index = 0; index < ordered.Count; index++)
        {
            var anchor = ordered[index].PositionOffset is { } offset
                ? Translate(origin, offset)
                : AnchorOf(index, origin);
            rooms[index] = new RoomPlacement(index, ordered[index].Key, ordered[index].RoomID, anchor, EntryPointOf(anchor, origin));
        }
        var indexOf = rooms.ToDictionary(room => room.Key, room => room.Index, StringComparer.Ordinal);
        var entryKey = dungeon.EntryRoomKey is { } explicitEntry && indexOf.ContainsKey(explicitEntry)
            ? explicitEntry
            : ordered.FirstOrDefault(room => room.Entry)?.Key ?? ordered.FirstOrDefault(room =>
                string.Equals(room.InitialState, "active", StringComparison.OrdinalIgnoreCase))?.Key ?? ordered.FirstOrDefault()?.Key;
        var entryIndex = entryKey is not null && indexOf.TryGetValue(entryKey, out var foundEntry) ? foundEntry : 0;

        // Use an authored source room; EveJS places gates with no source room at the entry site.
        var placed = new List<(int GateIndex, DungeonGate Gate, int PositionSource, int ClearanceSource)>();
        for (var gateIndex = 0; gateIndex < dungeon.Gates.Count; gateIndex++)
        {
            var gate = dungeon.Gates[gateIndex];
            if (gate.TypeID is not { } typeId || !gateRadii.ContainsKey(typeId) || gate.DestinationRoomKey is null || !indexOf.TryGetValue(gate.DestinationRoomKey, out var destination))
            {
                continue;
            }
            var positionSource = entryIndex;
            // EveJS unlocks a gate to the next ordered room after the preceding room completes. That progression relation is separate from
            // the roomKey used to anchor the gate; when roomKey is absent, the gate is placed at the entry site.
            var clearanceSource = Math.Max(0, destination - 1);
            if (gate.SourceRoomKey is { } sourceKey)
            {
                if (!indexOf.TryGetValue(sourceKey, out positionSource))
                {
                    continue;
                }
                clearanceSource = positionSource;
            }
            placed.Add((gateIndex, gate, positionSource, clearanceSource));
        }
        var perSource = placed.GroupBy(entry => entry.PositionSource).ToDictionary(group => group.Key, group => group.Count());
        var seen = new Dictionary<int, int>();
        var gates = new GatePlacement[placed.Count];
        for (var i = 0; i < placed.Count; i++)
        {
            var (gateIndex, gate, source, clearanceSource) = placed[i];
            var ordinal = seen.GetValueOrDefault(source);
            seen[source] = ordinal + 1;
            var angle = 2 * Math.PI * ordinal / perSource[source];
            var anchor = rooms[source].Anchor;
            double[] position = gate.PositionOffset is { } offset
                ? Translate(anchor, offset)
                : [
                    anchor[0] + Math.Cos(angle) * GateRingMeters,
                    anchor[1],
                    anchor[2] + Math.Sin(angle) * GateRingMeters,
                ];
            gates[i] = new GatePlacement(gateIndex, gate.Key, gate.TypeID!.Value, gate.DestinationRoomKey!, rooms[source].Key, gate.AllowedRaces, gateRadii[gate.TypeID!.Value], position)
            {
                ClearanceRoomKey = rooms[clearanceSource].Key,
                DungeonObjectId = gate.FromObjectID,
                TypeLists = gate.TypeLists,
            };
        }
        return new DungeonLayout(rooms, gates);
    }

    /// <summary>The anchor of the room at <paramref name="index"/>: the site for the first room, and a bearing and distance from the site for the others.</summary>
    public static double[] AnchorOf(int index, double[] origin)
    {
        if (index <= 0)
        {
            return [origin[0], origin[1], origin[2]];
        }
        var bearing = index * GoldenAngle;
        var distance = RoomBaseDistanceMeters + (index - 1) * RoomDistanceStepMeters;
        var vertical = (index % 2 == 0 ? 1 : -1) * RoomVerticalStepMeters * index;
        return
        [
            origin[0] + Math.Cos(bearing) * distance,
            origin[1] + vertical,
            origin[2] + Math.Sin(bearing) * distance,
        ];
    }

    private static double[] Translate(double[] origin, DungeonPosition offset) =>
        [origin[0] + (offset.X ?? 0), origin[1] + (offset.Y ?? 0), origin[2] + (offset.Z ?? 0)];

    /// <summary>The point a pilot arrives at in a room: 15 km out from its anchor, on the side away from the site.</summary>
    public static double[] EntryPointOf(double[] anchor, double[] origin)
    {
        var dx = anchor[0] - origin[0];
        var dy = anchor[1] - origin[1];
        var dz = anchor[2] - origin[2];
        var length = Math.Sqrt(dx * dx + dy * dy + dz * dz);
        var (ux, uy, uz) = length > 0 ? (dx / length, dy / length, dz / length) : (1d, 0d, 0d);
        return [anchor[0] + ux * EntryOffsetMeters, anchor[1] + uy * EntryOffsetMeters, anchor[2] + uz * EntryOffsetMeters];
    }

    // the number after the last colon of a room key ("room:13850" is 13850); the entry has none and sorts first
    private static long SuffixOf(string key)
    {
        var text = key[(key.LastIndexOf(':') + 1)..];
        return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : 0;
    }
}
