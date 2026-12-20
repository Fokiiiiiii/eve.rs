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
    Func<int, long, long, double, double[], CancellationToken, Task> placeGate,
    Func<long> now,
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

    private async Task<List<Entrance>> EntrancesAsync(long system, long siteId, CancellationToken cancellationToken)
    {
        var entries = new List<Entrance>();
        foreach (var (instance, systemId, factionId) in await OpenInstancesAsync(system, siteId, cancellationToken))
        {
            if (instance.Data<DungeonInstanceData>() is not { } data || data.SolarSystemId != systemId
                || catalog.GetDungeon(data.DungeonID) is not DungeonFound found)
                continue;
            var layout = DungeonRoomLayout.Build(found.Dungeon, data.Origin, gateRadii);
            var gate = layout.Gates.FirstOrDefault(candidate => layout.Room(candidate.SourceRoomKey)?.Index == 0);
            entries.Add(new Entrance(instance.Id, systemId, factionId, found.Dungeon, data.Origin, gate));
        }
        return entries;
    }

    public async Task<IReadOnlyList<ContentInstance>> ClearedOpenSitesAsync(CancellationToken cancellationToken) =>
        (await OpenInstancesAsync(0, 0, cancellationToken)).Select(site => site.Instance)
            .Where(instance => instance.State == "completed").ToArray();

    private async Task<List<(ContentInstance Instance, long SystemId, long FactionId)>> OpenInstancesAsync(long system, long siteId,
        CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        var sites = await store.OpenSitesAsync(connection, system, siteId, cancellationToken);
        var instances = await content.ReadInstancesAsync(connection, null, sites.Select(site => site.InstanceId).ToArray(), cancellationToken);
        var byId = instances.ToDictionary(instance => instance.Id);
        var time = now();
        var open = new List<(ContentInstance, long, long)>();
        foreach (var site in sites)
            if (byId.GetValueOrDefault(site.InstanceId) is { Kind: DungeonWaveDirector.Kind, State: "active" or "completed" } instance
                && (instance.ExpiresMs is null || instance.ExpiresMs > time))
                open.Add((instance, site.SystemId, site.FactionId));
        return open;
    }

    private sealed record Entrance(long InstanceId, long SystemId, long FactionId, Dungeon Dungeon, double[] Origin, GatePlacement? Gate)
    {
        public long TargetId => Gate is { } gate ? SpaceContainers.AccelerationGateDeployableId(InstanceId, gate.GateIndex) : InstanceId;
        public double[] Position => Gate?.Position ?? Origin;
    }
}
