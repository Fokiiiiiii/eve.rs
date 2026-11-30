using System.Globalization;
using System.Text.Json.Nodes;
using Eve.Content;
using Eve.Dungeons;
using Eve.FactionWarfare;
using Eve.Services.Space;
using Eve.Services.Space.Gates;
using Eve.Services.Space.Waves;
using Npgsql;

namespace Eve.Host;

internal sealed class FwComplexAnomalies(
    NpgsqlDataSource source, FwStore store, ContentRuntime content, DungeonCatalog catalog,
    IReadOnlyDictionary<long, double> gateRadii,
    Func<int, long, long, double, double[], CancellationToken, Task> placeGate)
{
    public async Task<IReadOnlyList<JsonObject>> ReadAsync(long system, CancellationToken cancellationToken)
    {
        var entries = await EntrancesAsync(system, 0, cancellationToken);
        return entries.Select(entry => new JsonObject
        {
            ["siteID"] = entry.InstanceId,
            ["instanceID"] = entry.InstanceId,
            ["solarSystemID"] = system,
            ["targetID"] = entry.TargetId.ToString(CultureInfo.InvariantCulture),
            ["difficulty"] = entry.Dungeon.Difficulty ?? 1,
            ["dungeonID"] = entry.Dungeon.DungeonID,
            ["archetypeID"] = entry.Dungeon.ArchetypeID,
            ["position"] = new JsonArray(entry.Position[0], entry.Position[1], entry.Position[2]),
            ["allowedTypes"] = new JsonArray(),
        }).ToArray();
    }

    public async Task<AnomalyWarpTarget?> ResolveAsync(int system, long siteId, string? targetCode, CancellationToken cancellationToken)
    {
        long? scannedTarget = null;
        if (targetCode is not null)
        {
            if (!long.TryParse(targetCode.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var target))
                return null;
            siteId = SpaceAccelerationGates.GateOf(target)?.InstanceId ?? target;
            scannedTarget = target;
        }
        if (siteId <= 0)
            return null;

        var entries = await EntrancesAsync(system, siteId, cancellationToken);
        var entry = entries.FirstOrDefault(candidate => scannedTarget is null || candidate.TargetId == scannedTarget);
        if (entry is null)
            return null;

        // The scanner's instance ID is not a ball; publish the gate before issuing an item warp.
        if (entry.Gate is { } gate)
        {
            await placeGate(system, entry.TargetId, gate.TypeId, gate.Radius, gate.Position, cancellationToken);
            return new AnomalyWarpTarget(entry.TargetId, null);
        }
        return new AnomalyWarpTarget(null, new WarpCoordinates(system, entry.Position[0], entry.Position[1], entry.Position[2]));
    }

    private async Task<List<Entrance>> EntrancesAsync(long system, long siteId, CancellationToken cancellationToken)
    {
        if (system <= 0)
            return [];
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        var entries = new List<Entrance>();
        foreach (var complex in await store.OpenComplexesAsync(connection, null, cancellationToken, system, siteId))
        {
            if (complex.InstanceId <= 0
                || await content.GetAsync(complex.InstanceId, cancellationToken) is not { Kind: DungeonWaveDirector.Kind, State: "active" or "completed" } instance
                || instance.Data<DungeonInstanceData>() is not { } data || data.SolarSystemId != system
                || catalog.GetDungeon(data.DungeonID) is not DungeonFound found)
                continue;
            var layout = DungeonRoomLayout.Build(found.Dungeon, data.Origin, gateRadii);
            var gate = layout.Gates.FirstOrDefault(candidate => layout.Room(candidate.SourceRoomKey)?.Index == 0);
            entries.Add(new Entrance(instance.Id, found.Dungeon, data.Origin, gate));
        }
        return entries;
    }

    private sealed record Entrance(long InstanceId, Dungeon Dungeon, double[] Origin, GatePlacement? Gate)
    {
        public long TargetId => Gate is { } gate ? SpaceContainers.AccelerationGateDeployableId(InstanceId, gate.GateIndex) : InstanceId;
        public double[] Position => Gate?.Position ?? Origin;
    }
}
