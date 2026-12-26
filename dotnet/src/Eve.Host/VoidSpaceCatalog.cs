using System.Globalization;
using System.Text.Json;
using Eve.Content;
using Eve.Marshal;
using Eve.Sde;
using Eve.Services;
using Eve.Universe;

namespace Eve.Host;

internal sealed class VoidSpaceCatalog(JsonElement root)
{
    // inventorycommon/const.py and voidspace/common/constants.py
    internal const int ExitGate = 80_944;
    internal const int PickupRange = 6_000;
    internal sealed record Placement(string Key, int TypeId, AbyssalPosition Offset, AbyssalRotation Rotation,
        bool Triggered, double? AggressionRange, double? Radius);
    internal sealed record Room(int Id, Placement[] Objects);
    internal sealed record Encounter(int Dungeon, int Maximum, int List, int Nebula, Room Room);

    internal static MachoWrappedException Error(int code, params PyValue[] args) =>
        MachoErrors.ThrowUserError("VoidSpaceJumpError", ("errors", PyList.Of(new PyTuple([new PyInt(code), new PyTuple(args)]))));

    internal static MachoWrappedException Unavailable() =>
        MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("The Void Space encounter data for this filament is unavailable.")));

    internal static void CheckShip(SdeTypeList list, int type, int group, int category, long pilot)
    {
        if (category != 6 || !list.Names(type, group, category)) throw Error(4, new PyLong(pilot));
    }

    internal static void CheckFleet(int maximum, int count, bool boss)
    {
        if (count == 0) throw Error(23);
        if (count > maximum) throw Error(24, new PyInt(maximum));
        if (maximum > 1 && !boss) throw Error(28);
    }

    internal static bool InRange(AbyssalPosition a, AbyssalPosition b)
    {
        var x = a.X - b.X;
        var y = a.Y - b.Y;
        var z = a.Z - b.Z;
        return x * x + y * y + z * z <= PickupRange * PickupRange;
    }

    internal static VoidSpaceCatalog Installed()
    {
        var path = ClientStaticData.ExportPath(Environment.GetEnvironmentVariable(ClientStaticData.DirectoryVariable), "void-space.json");
        if (path is null) return new(default);
        try
        {
            using var stream = File.OpenRead(path);
            using var file = JsonDocument.Parse(stream);
            return new(file.RootElement.Clone());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return new(default);
        }
    }

    internal bool HasKey(int typeId) => root.ValueKind == JsonValueKind.Object &&
        root.TryGetProperty("encounters", out var rows) && rows.ValueKind == JsonValueKind.Object &&
        rows.TryGetProperty(typeId.ToString(CultureInfo.InvariantCulture), out _);

    internal Encounter Load(int typeId)
    {
        if (!HasKey(typeId)) throw Unavailable();
        try
        {
            var row = root.GetProperty("encounters").GetProperty(typeId.ToString(CultureInfo.InvariantCulture));
            int Pick(string field)
            {
                var values = row.GetProperty(field);
                return values[Random.Shared.Next(values.GetArrayLength())].GetInt32();
            }
            var dungeon = Pick("dungeonIDs");
            var room = ReadRoom(root.GetProperty("dungeons").GetProperty(dungeon.ToString(CultureInfo.InvariantCulture)));
            var encounter = new Encounter(dungeon, row.GetProperty("numberOfPlayers").GetInt32(),
                row.GetProperty("validShipTypeListID").GetInt32(), Pick("nebulaGraphicIDs"), room);
            if (encounter is { Maximum: <= 0 } or { List: <= 0 } or { Nebula: <= 0 } or { Dungeon: <= 0 })
                throw new InvalidDataException("Incomplete Void Space encounter.");
            return encounter;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or
            JsonException or KeyNotFoundException or InvalidOperationException or FormatException or IndexOutOfRangeException)
        {
            throw Unavailable();
        }
    }

    internal static Room ReadRoom(JsonElement dungeon)
    {
        if (!dungeon.TryGetProperty("rooms", out var rooms) || rooms.EnumerateObject().Count() != 1)
            throw new InvalidDataException("Expected a single Void Space room.");
        var room = rooms.EnumerateObject().Single();
        var objects = room.Value.GetProperty("objects");
        var entry = dungeon.GetProperty("entryObjectID").GetInt64().ToString(CultureInfo.InvariantCulture);
        var origin = objects.GetProperty(entry).GetProperty("position");
        var placements = new List<Placement>();
        foreach (var property in objects.EnumerateObject())
        {
            var key = property.Name;
            var obj = property.Value;
            if (key == entry) continue;
            var point = obj.GetProperty("position");
            double Offset(string axis) => point.GetProperty(axis).GetDouble() - origin.GetProperty(axis).GetDouble();
            double? Number(JsonElement parent, string name) =>
                parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) &&
                value.ValueKind == JsonValueKind.Number ? value.GetDouble() : null;
            obj.TryGetProperty("guardCommand", out var guard);
            placements.Add(new Placement(key, obj.GetProperty("typeID").GetInt32(),
                new(Offset("x"), Offset("y"), Offset("z")),
                new(Number(obj, "pitch") ?? 0, Number(obj, "yaw") ?? 0, Number(obj, "roll") ?? 0),
                Number(guard, "objectTriggerSpawn") > 0, Number(guard, "aggressionRange"), Number(obj, "radius")));
        }
        if (placements.Count(o => o.TypeId == ExitGate && !o.Triggered) != 1)
            throw new InvalidDataException("Missing or ambiguous Void Space exit.");
        return new Room(int.Parse(room.Name, CultureInfo.InvariantCulture), [.. placements]);
    }
}
