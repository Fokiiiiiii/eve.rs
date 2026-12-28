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
    Func<long> now,
    Func<CancellationToken, ValueTask<DungeonEditorCatalog>> readDungeonCatalog)
{
    private const int SiteRefreshMs = 5_000;
    private readonly Dictionary<int, (long Until, Task<IReadOnlyList<SiteRecord>> Rows)> _siteCache = [];

    public async ValueTask<PyValue> ComplexesAsync(ClientSession session, string language, CancellationToken token)
    {
        if (session.CharacterId is not > 0)
            return PyNone.Instance;
        var currentSystem = session.GetInt("solarsystemid2") ?? session.GetInt("solarsystemid") ?? 0;
        var systems = scans.KnownSignatureSystems(session).ToHashSet();
        if (currentSystem is > 0 and <= int.MaxValue)
            systems.Add((int)currentSystem);

        DungeonEditorCatalog? catalog = null;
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
                    template.DungeonId <= 0)
                    continue;

                catalog ??= await readDungeonCatalog(token);
                var dungeon = catalog.Dungeons.FirstOrDefault(dungeon => dungeon.DungeonId == template.DungeonId);
                var name = DungeonName(dungeon, language) ?? template.Name;
                if (!string.IsNullOrWhiteSpace(name))
                    result.Add(Row(system, template.DungeonId, new PyInt(template.Rating.Value), name));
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
        string language, Func<AgentMissionAgentData, string?> localizedAgentName)
    {
        var dungeons = catalog.Dungeons.ToDictionary(dungeon => dungeon.DungeonId);
        var rows = agents.Where(agent => agent.IsInSpace && agent.DungeonId is > 0 &&
                agent.SolarSystemId is { } system && MapTelemetryState.IsPublicSystem(system))
            .GroupBy(agent => (System: agent.SolarSystemId!.Value, Dungeon: agent.DungeonId!.Value))
            .OrderBy(group => group.Key.System).ThenBy(group => group.Key.Dungeon);
        var result = new List<PyValue>();
        foreach (var group in rows)
        {
            var name = DungeonName(dungeons.GetValueOrDefault(group.Key.Dungeon), language)
                ?? group.Select(agent =>
                {
                    var localized = localizedAgentName(agent);
                    return string.IsNullOrWhiteSpace(localized) ? agent.AgentName : localized;
                })
                    .FirstOrDefault(name => !string.IsNullOrWhiteSpace(name));
            if (name is not null)
                result.Add(Row(group.Key.System, group.Key.Dungeon, PyNone.Instance, name));
        }
        return Rows(result);
    }

    private static string? DungeonName(DungeonEditorDungeon? dungeon, string language)
    {
        if (dungeon is null)
            return null;
        return dungeon.LocalizedNames.GetValueOrDefault(language)
            ?? (string.IsNullOrWhiteSpace(dungeon.DungeonName) ? null : dungeon.DungeonName);
    }

    private static PyValue Row(long system, long dungeon, PyValue difficulty, string name) =>
        Py.Tuple(Py.Number(system), Py.Number(dungeon), difficulty, new PyWString(name));

    private static PyValue Rows(List<PyValue> rows) => rows.Count == 0 ? PyNone.Instance : new PyList(rows);
}
