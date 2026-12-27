using System.Collections.Concurrent;
using Eve.Sde;
using Eve.Universe;

namespace Eve.Market;

public readonly record struct MarketLocation(long StationId,int SolarSystemId,int ConstellationId,int RegionId)
{
    public static MarketLocation From(Station station) => new(station.Id,station.SolarSystemId,station.ConstellationId,station.RegionId);
}

/// <summary>Market distances and eligibility ported from marketTopology.js. The stargate graph is undirected.</summary>
public sealed class MarketTopology
{
    private readonly Dictionary<int,int[]> _neighbors;
    private readonly Dictionary<int,(int ConstellationId,int RegionId)> _systemLocations;
    private readonly ConcurrentDictionary<(int From,int To),int> _distances = new();
    private HashSet<int> SafeSecSystems { get; init; } = [];

    public MarketTopology(
        IEnumerable<(int From,int To)> links,
        IEnumerable<(int SystemId,int ConstellationId,int RegionId)>? systems = null)
    {
        _neighbors = links
            .Where(e => e.From > 0 && e.To > 0).SelectMany(e => new[]{e,(e.To,e.From)})
            .GroupBy(e => e.Item1).ToDictionary(g => g.Key,g => g.Select(e => e.Item2).Distinct().ToArray());
        _systemLocations = (systems ?? []).Where(system => system.SystemId > 0 &&
                system.ConstellationId > 0 && system.RegionId > 0)
            .ToDictionary(system => system.SystemId, system => (system.ConstellationId,system.RegionId));
    }

    /// <summary>Builds the full market location for a persisted structure from the pinned SDE solar-system hierarchy.</summary>
    public MarketLocation? StructureLocation(long structureId,int solarSystemId) =>
        _systemLocations.TryGetValue(solarSystemId,out var system)
            ? new MarketLocation(structureId,solarSystemId,system.ConstellationId,system.RegionId)
            : null;

    public static async Task<MarketTopology> LoadAsync(SdeReader sde,CancellationToken token = default)
    {
        var gates = await sde.ReadAsync("mapStargates",cancellationToken:token);
        var systems = await sde.ReadAsync("mapSolarSystems",cancellationToken:token);
        return new MarketTopology(
            gates.Select(r => (r.Doc.GetProperty("solarSystemID").GetInt32(),r.Doc.GetProperty("destination").GetProperty("solarSystemID").GetInt32())),
            systems.Select(r => ((int)r.Key,r.Doc.GetProperty("constellationID").GetInt32(),r.Doc.GetProperty("regionID").GetInt32())))
        {
            SafeSecSystems = systems
                .Where(row => row.Doc.TryGetProperty("securityStatus", out var status) &&
                    status.ValueKind == System.Text.Json.JsonValueKind.Number && Security.IsSafeSec(Security.ClassFromLevel(status.GetDouble())))
                .Select(row => (int)row.Key).ToHashSet(),
        };
    }

    internal bool IsSafeSec(int solarSystemId) => SafeSecSystems.Contains(solarSystemId);

    public IReadOnlyDictionary<int,int> DistancesFrom(int from,IEnumerable<int> destinations)
    {
        var distances = new Dictionary<int,int>();
        var missing = new HashSet<int>();
        foreach (var to in destinations.Distinct())
        {
            if (from <= 0 || to <= 0) distances[to] = MarketRules.RangeRegion;
            else if (from == to) distances[to] = 0;
            else if (_distances.TryGetValue(from < to ? (from,to) : (to,from),out var known)) distances[to] = known;
            else missing.Add(to);
        }
        if (missing.Count == 0) return distances;
        var visited = new HashSet<int>{from};
        var queue = new Queue<(int System,int Distance)>();
        queue.Enqueue((from,0));
        while (missing.Count > 0 && queue.TryDequeue(out var current))
        {
            foreach (var neighbor in _neighbors.GetValueOrDefault(current.System) ?? [])
            {
                if (!visited.Add(neighbor)) continue;
                if (missing.Remove(neighbor))
                {
                    distances[neighbor] = current.Distance + 1;
                    if (missing.Count == 0) break;
                }
                queue.Enqueue((neighbor,current.Distance + 1));
            }
        }
        foreach (var to in missing) distances[to] = MarketRules.RangeRegion;
        if (_distances.Count >= 4096) _distances.Clear();
        foreach (var (to,distance) in distances)
            if (to > 0 && to != from) _distances[from < to ? (from,to) : (to,from)] = distance;
        return distances;
    }

    public int Jumps(int from,int to)
    {
        if (from <= 0 || to <= 0) return MarketRules.RangeRegion;
        if (from == to) return 0;
        var key = from < to ? (from,to) : (to,from);
        return _distances.TryGetValue(key,out var known) ? known : DistancesFrom(from,[to])[to];
    }

    public int OrderDistance(MarketLocation viewer,MarketLocation order) =>
        viewer.StationId > 0 && viewer.StationId == order.StationId ? -1 : Jumps(viewer.SolarSystemId,order.SolarSystemId);

    public bool BidInRange(MarketLocation bid,int range,MarketLocation seller) => range switch
    {
        MarketRules.RangeStation => bid.StationId > 0 && bid.StationId == seller.StationId,
        MarketRules.RangeSolarSystem => bid.SolarSystemId > 0 && bid.SolarSystemId == seller.SolarSystemId,
        MarketRules.RangeEsiFourJumps => Jumps(bid.SolarSystemId,seller.SolarSystemId) <= 4,
        MarketRules.RangeRegion => bid.RegionId > 0 && bid.RegionId == seller.RegionId,
        > 0 => Jumps(bid.SolarSystemId,seller.SolarSystemId) <= range,
        _ => false,
    };
    public bool AskInRange(MarketLocation ask,MarketLocation buyer,int buyRange) => buyRange switch
    {
        MarketRules.RangeStation => ask.StationId > 0 && ask.StationId == buyer.StationId,
        MarketRules.RangeSolarSystem => ask.SolarSystemId > 0 && ask.SolarSystemId == buyer.SolarSystemId,
        MarketRules.RangeEsiFourJumps => Jumps(buyer.SolarSystemId,ask.SolarSystemId) <= 4,
        MarketRules.RangeRegion => ask.RegionId <= 0 || buyer.RegionId <= 0 || ask.RegionId == buyer.RegionId,
        > 0 => Jumps(buyer.SolarSystemId,ask.SolarSystemId) <= buyRange,
        _ => false,
    };
}
