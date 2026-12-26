using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;
using Eve.Services.Space.Scanning;
using Eve.Services.Space.Sites;

namespace Eve.Host;

internal sealed class DeadspaceMapReadModel(
    Func<int, CancellationToken, Task<IReadOnlyList<SiteRecord>>> readSites,
    SiteTemplates templates,
    ProbeScanWarpAuthority scans,
    Func<long> now)
{
    private const int SiteRefreshMs = 5_000;
    private readonly Dictionary<int, (long Until, Task<IReadOnlyList<SiteRecord>> Rows)> _siteCache = [];

    public async ValueTask<PyValue> ComplexesAsync(ClientSession session, CancellationToken token)
    {
        if (session.CharacterId is not > 0)
            return PyNone.Instance;
        var currentSystem = session.GetInt("solarsystemid2") ?? session.GetInt("solarsystemid") ?? 0;
        var systems = scans.KnownSignatureSystems(session).ToHashSet();
        if (currentSystem is > 0 and <= int.MaxValue)
            systems.Add((int)currentSystem);

        var result = new List<PyValue>();
        foreach (var system in systems.Where(id => MapTelemetryState.IsPublicSystem(id)).Order())
        {
            var sites = await SitesAsync(system).WaitAsync(token);
            foreach (var site in sites)
            {
                if (site.ExpiresMs <= now() ||
                    (site.IsAnomaly ? system != currentSystem :
                        !scans.KnowsSignature(session, system, site.Code, site.InstanceId, site.Position)) ||
                    templates.ById(site.TemplateId) is not { IsWormhole: false, Family: "combat", Rating: >= 1 and <= 10 } template ||
                    template.DungeonId <= 0 || template.Name.Length == 0)
                    continue;
                result.Add(Row(system, template.DungeonId, new PyInt(template.Rating.Value), template.Name));
            }
        }
        return Rows(result);
    }

    private Task<IReadOnlyList<SiteRecord>> SitesAsync(int system)
    {
        lock (_siteCache)
        {
            var time = now();
            if (_siteCache.TryGetValue(system, out var entry) &&
                (!entry.Rows.IsCompleted || (time < entry.Until && entry.Rows.IsCompletedSuccessfully)))
                return entry.Rows;

            var rows = readSites(system, CancellationToken.None);
            _siteCache[system] = (time + SiteRefreshMs, rows);
            return rows;
        }
    }

    internal static PyValue Agents(IReadOnlyList<AgentMissionAgentData> agents, DungeonEditorCatalog catalog,
        Func<AgentMissionAgentData, string?>? localizedAgentName = null)
    {
        var names = catalog.Dungeons.Where(dungeon => !string.IsNullOrWhiteSpace(dungeon.DungeonName))
            .ToDictionary(dungeon => dungeon.DungeonId, dungeon => dungeon.DungeonName);
        var rows = agents.Where(agent => agent.IsInSpace && agent.DungeonId is > 0 &&
                agent.SolarSystemId is { } system && MapTelemetryState.IsPublicSystem(system))
            .GroupBy(agent => (System: agent.SolarSystemId!.Value, Dungeon: agent.DungeonId!.Value))
            .OrderBy(group => group.Key.System).ThenBy(group => group.Key.Dungeon);
        var result = new List<PyValue>();
        foreach (var group in rows)
        {
            var name = names.GetValueOrDefault(group.Key.Dungeon)
                ?? group.Select(agent => localizedAgentName?.Invoke(agent) ?? agent.AgentName)
                    .FirstOrDefault(name => !string.IsNullOrWhiteSpace(name));
            if (name is not null)
                result.Add(Row(group.Key.System, group.Key.Dungeon, PyNone.Instance, name));
        }
        return Rows(result);
    }

    private static PyValue Row(long system, long dungeon, PyValue difficulty, string name) =>
        Py.Tuple(Py.Number(system), Py.Number(dungeon), difficulty, new PyWString(name));

    private static PyValue Rows(List<PyValue> rows) => rows.Count == 0 ? PyNone.Instance : new PyList(rows);
}
