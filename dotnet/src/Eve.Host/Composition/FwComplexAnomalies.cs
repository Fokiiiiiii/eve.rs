using Eve.Content;
using Eve.Dungeons;
using Eve.FactionWarfare;
using Eve.Services.Space.Waves;
using Npgsql;

namespace Eve.Host;

internal sealed class FwComplexAnomalies(
    NpgsqlDataSource source, FwStore store, ContentRuntime content, DungeonCatalog catalog,
    IReadOnlyDictionary<long, double> gateRadii,
    Func<int, long, long, double, double[], CancellationToken, Task> placeGate,
    Func<long> now,
    Func<CancellationToken, Task<IReadOnlyDictionary<long, long>>> dungeonNames) : GatedSiteAnomalies(placeGate, dungeonNames)
{
    protected override async Task<List<Entrance>> EntrancesAsync(long system, long siteId, CancellationToken cancellationToken)
    {
        var entries = new List<Entrance>();
        foreach (var (instance, systemId, factionId) in await OpenInstancesAsync(system, siteId, cancellationToken))
        {
            if (instance.Data<DungeonInstanceData>() is not { } data || data.SolarSystemId != systemId
                || catalog.GetDungeon(data.DungeonID) is not DungeonFound found)
                continue;
            entries.Add(EntranceOf(instance.Id, systemId, factionId, found.Dungeon, data.Origin, gateRadii));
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
}
