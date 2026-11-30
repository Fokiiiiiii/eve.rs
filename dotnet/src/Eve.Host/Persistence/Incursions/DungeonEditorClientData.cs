using Eve.Dungeons;
using Eve.Services.Core;

namespace Eve.Host;

internal static class DungeonEditorClientData
{
    public static IReadOnlyDictionary<long, IReadOnlyList<DungeonEditorRoom>> ReadInstalledRooms() =>
        DungeonCatalog.LoadEmbedded().Dungeons
            .Where(dungeon => dungeon.Rooms.Any(room => room.RoomID is > 0))
            .ToDictionary(dungeon => dungeon.DungeonID, dungeon => (IReadOnlyList<DungeonEditorRoom>)dungeon.Rooms
                .Where(room => room.RoomID is > 0)
                .Select(room => new DungeonEditorRoom(room.RoomID!.Value, room.Key,
                    dungeon.Gates.Where(gate => gate.FromObjectID is > 0 &&
                        (gate.SourceRoomKey == room.Key || gate.SourceRoomKey is null && dungeon.Rooms.Count == 1))
                    .Select(gate => gate.FromObjectID!.Value).ToHashSet()))
                .ToArray());
}
