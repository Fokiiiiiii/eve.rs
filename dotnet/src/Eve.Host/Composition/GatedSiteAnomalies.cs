using System.Globalization;
using System.Text.Json.Nodes;
using Eve.Dungeons;
using Eve.Services.Space;
using Eve.Services.Space.Gates;

namespace Eve.Host;

/// <summary>Sites with rooms that the scanner lists as anomalies: a pilot warps to the acceleration gate of the entry room.</summary>
internal abstract class GatedSiteAnomalies(
    Func<int, long, long, double, double[], CancellationToken, Task> placeGate,
    Func<CancellationToken, Task<IReadOnlyDictionary<long, long>>> dungeonNames)
{
    public async Task<IReadOnlyList<JsonObject>> ReadAsync(long system, CancellationToken cancellationToken)
    {
        var entries = await EntrancesAsync(system, 0, cancellationToken);
        if (entries.Count == 0)
            return [];
        var names = await dungeonNames(cancellationToken);
        return entries.Select(entry => new JsonObject
        {
            ["siteID"] = entry.InstanceId,
            ["instanceID"] = entry.InstanceId,
            ["solarSystemID"] = entry.SystemId,
            ["factionID"] = entry.FactionId,
            ["dungeonNameID"] = names.TryGetValue(entry.Dungeon.DungeonID, out var name) ? JsonValue.Create(name) : null,
            ["siteKind"] = "anomaly",
            ["lifecycleState"] = "active",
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

    /// <summary>The open sites of a system (0: of every system), or the one of <paramref name="siteId"/> when it is not 0.</summary>
    protected abstract Task<List<Entrance>> EntrancesAsync(long system, long siteId, CancellationToken cancellationToken);

    /// <summary>Where a pilot comes into a site: its gate out of the entry room, or its origin when it has none.</summary>
    protected static Entrance EntranceOf(long instanceId, long systemId, long factionId, Dungeon dungeon, double[] origin, IReadOnlyDictionary<long, double> gateRadii)
    {
        var layout = DungeonRoomLayout.Build(dungeon, origin, gateRadii);
        return new Entrance(instanceId, systemId, factionId, dungeon, origin, layout.Gates.FirstOrDefault(candidate => layout.Room(candidate.SourceRoomKey)?.Index == 0));
    }

    protected sealed record Entrance(long InstanceId, long SystemId, long FactionId, Dungeon Dungeon, double[] Origin, GatePlacement? Gate)
    {
        public long TargetId => Gate is { } gate ? SpaceContainers.AccelerationGateDeployableId(InstanceId, gate.GateIndex) : InstanceId;
        public double[] Position => Gate?.Position ?? Origin;
    }
}
