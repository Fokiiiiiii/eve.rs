using Eve.FactionWarfare;
using Eve.Sde;

namespace Eve.Host;

internal sealed partial class CharacterServicesComposition
{
    private readonly SemaphoreSlim _fwWarzoneNeighborsLock = new(1, 1);
    private IReadOnlyDictionary<long, IReadOnlyCollection<long>>? _fwWarzoneNeighbors;
    private IReadOnlyDictionary<long, long>? _fwWarzoneHeadquarters;

    private async ValueTask<IReadOnlyDictionary<long, long>> ReadFwWarzoneHeadquartersAsync(CancellationToken cancellationToken)
    {
        if (_fwWarzoneHeadquarters is { } cached)
            return cached;

        await _fwWarzoneNeighborsLock.WaitAsync(cancellationToken);
        try
        {
            if (_fwWarzoneHeadquarters is { } loaded)
                return loaded;

            return _fwWarzoneHeadquarters = await LoadFwWarzoneHeadquartersAsync(sde, cancellationToken);
        }
        finally
        {
            _fwWarzoneNeighborsLock.Release();
        }
    }

    internal static async ValueTask<IReadOnlyDictionary<long, long>> LoadFwWarzoneHeadquartersAsync(
        SdeReader sde, CancellationToken cancellationToken)
    {
        // factions.solarSystemID identifies a faction's home system, which is different from its War HQ.
        var headquarters = FwWarzones.Headquarters;
        var rows = await sde.ReadAsync("mapSolarSystems", headquarters.Select(entry => entry.System), cancellationToken);
        if (rows.Count != headquarters.Count)
            throw new InvalidDataException("Faction Warfare headquarters systems are missing from the SDE.");

        return headquarters.ToDictionary(entry => entry.Faction, entry => entry.System);
    }

    private async ValueTask<IReadOnlyDictionary<long, IReadOnlyCollection<long>>> ReadFwWarzoneNeighborsAsync(CancellationToken cancellationToken)
    {
        if (_fwWarzoneNeighbors is { } cached)
            return cached;

        await _fwWarzoneNeighborsLock.WaitAsync(cancellationToken);
        try
        {
            if (_fwWarzoneNeighbors is { } loaded)
                return loaded;

            var systems = FwWarzones.Ids.SelectMany(FwWarzones.SystemsOf).Distinct().ToArray();
            var gates = await sde.ReadByFieldAsync("mapStargates", "solarSystemID", systems, cancellationToken);
            var neighbors = new Dictionary<long, HashSet<long>>();
            foreach (var gate in gates)
            {
                var from = gate.Doc.GetProperty("solarSystemID").GetInt64();
                var to = gate.Doc.GetProperty("destination").GetProperty("solarSystemID").GetInt64();
                if (from <= 0 || to <= 0 || from == to)
                    continue;
                if (!neighbors.TryGetValue(from, out var fromNeighbors))
                    neighbors[from] = fromNeighbors = [];
                if (!neighbors.TryGetValue(to, out var toNeighbors))
                    neighbors[to] = toNeighbors = [];
                fromNeighbors.Add(to);
                toNeighbors.Add(from);
            }

            return _fwWarzoneNeighbors = neighbors.ToDictionary(
                entry => entry.Key,
                entry => (IReadOnlyCollection<long>)entry.Value);
        }
        finally
        {
            _fwWarzoneNeighborsLock.Release();
        }
    }
}
