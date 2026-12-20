using System.Text.Json;

namespace Eve.FactionWarfare;

/// <summary>
/// The two Faction Warfare warzones and their solar systems. The map is the client's <c>warzonespositiondata</c> (warzone 1: Amarr and Minmatar,
/// 103 systems; warzone 2: Caldari and Gallente, 149 systems; the same embedded file Eve.Insurgency reads). The initial occupier of a system is
/// its SDE faction (<c>mapSolarSystems.factionID</c>) when that faction is one of the warzone's two; a system with another or no faction starts
/// unoccupied (DEVIATIONS "Factional warfare").
/// </summary>
public static class FwWarzones
{
    public const long AmarrMinmatar = 1;
    public const long CaldariGallente = 2;

    private static readonly IReadOnlyDictionary<long, long[]> FactionsByWarzone = new Dictionary<long, long[]>
    {
        [AmarrMinmatar] = [FwFactions.AmarrEmpire, FwFactions.MinmatarRepublic],
        [CaldariGallente] = [FwFactions.CaldariState, FwFactions.GallenteFederation],
    };

    private static readonly Lazy<(IReadOnlyDictionary<long, long[]> Systems, IReadOnlyDictionary<long, long> WarzoneBySystem)> Map = new(Load);

    /// <summary>The warzone ids, in order.</summary>
    public static IReadOnlyList<long> Ids { get; } = [AmarrMinmatar, CaldariGallente];

    /// <summary>The War HQ systems listed in CCP's Cradle of War expansion notes, with IDs from SDE mapSolarSystems.</summary>
    public static IReadOnlyList<(long Faction, long System)> Headquarters { get; } =
    [
        (FwFactions.AmarrEmpire, 30_002_974), // Mehatoor
        (FwFactions.CaldariState, 30_045_324), // Onnamon
        (FwFactions.GallenteFederation, 30_003_788), // Intaki
        (FwFactions.MinmatarRepublic, 30_002_055), // Amo
    ];

    /// <summary>The two factions of a warzone (empty for an unknown warzone).</summary>
    public static IReadOnlyList<long> FactionsOf(long warzoneId) => FactionsByWarzone.GetValueOrDefault(warzoneId) ?? [];

    /// <summary>The solar systems of a warzone on the client's map (empty for an unknown warzone).</summary>
    public static IReadOnlyList<long> SystemsOf(long warzoneId) => Map.Value.Systems.GetValueOrDefault(warzoneId) ?? [];

    /// <summary>The warzone a solar system belongs to, or 0 when it is not on any warzone map.</summary>
    public static long WarzoneOf(long solarSystemId) => Map.Value.WarzoneBySystem.GetValueOrDefault(solarSystemId, 0);

    /// <summary>
    /// The occupier a system starts with, from its SDE faction: the faction when it is one of the warzone's two, else 0 (unoccupied).
    /// </summary>
    public static long InitialOccupier(long warzoneId, long systemFactionId) =>
        FactionsOf(warzoneId).Contains(systemFactionId) ? systemFactionId : 0;

    /// <summary>Classifies occupied systems from stargate neighbors and the current occupier of each system.</summary>
    public static IReadOnlyDictionary<long, string> AdjacencyStates(
        long warzoneId,
        IReadOnlyDictionary<long, long> occupierBySystem,
        IReadOnlyDictionary<long, IReadOnlyCollection<long>> neighborsBySystem)
    {
        var factions = FactionsOf(warzoneId);
        if (factions.Count != 2)
            return new Dictionary<long, string>();

        bool HasEnemyNeighbor(long systemId, long occupierId) =>
            (neighborsBySystem.GetValueOrDefault(systemId) ?? Array.Empty<long>())
                .Any(neighbor => occupierBySystem.TryGetValue(neighbor, out var neighborOccupier) &&
                    neighborOccupier != occupierId && factions.Contains(neighborOccupier));

        var frontlines = occupierBySystem
            .Where(entry => factions.Contains(entry.Value) && HasEnemyNeighbor(entry.Key, entry.Value))
            .Select(entry => entry.Key)
            .ToHashSet();
        return occupierBySystem
            .Where(entry => factions.Contains(entry.Value))
            .ToDictionary(
                entry => entry.Key,
                entry => frontlines.Contains(entry.Key) ? "FL"
                    : (neighborsBySystem.GetValueOrDefault(entry.Key) ?? Array.Empty<long>()).Any(frontlines.Contains) ? "SL" : "BL");
    }

    public const int MaxAdvantagePoints = 100_000;
    private const int TerrainPointsPerNeighbor = 10_000;

    public static IReadOnlyDictionary<long, IReadOnlyDictionary<long, int>> TerrainScores(
        IReadOnlyList<FwSystem> systems, IReadOnlyDictionary<long, IReadOnlyCollection<long>> neighbors)
    {
        var scores = new Dictionary<long, IReadOnlyDictionary<long, int>>();
        foreach (var warzone in systems.GroupBy(system => system.WarzoneId))
        {
            var occupiers = warzone.ToDictionary(system => system.SolarSystemId, system => system.OccupierId);
            var adjacency = AdjacencyStates(warzone.Key, occupiers, neighbors);
            foreach (var (systemId, occupier) in occupiers)
            {
                var floors = new Dictionary<long, int>();
                foreach (var neighbor in neighbors.GetValueOrDefault(systemId) ?? Array.Empty<long>())
                {
                    if (!occupiers.TryGetValue(neighbor, out var neighborOccupier)
                        || adjacency.GetValueOrDefault(neighbor) != (neighborOccupier == occupier ? "SL" : "FL"))
                        continue;
                    floors[neighborOccupier] = Math.Min(MaxAdvantagePoints, floors.GetValueOrDefault(neighborOccupier) + TerrainPointsPerNeighbor);
                }
                scores[systemId] = floors;
            }
        }
        return scores;
    }

    public static long ApplyTerrainAdvantage(long basePoints, int factionFloor, int opposingFloor)
    {
        int net = factionFloor - opposingFloor;
        return net > 0 ? basePoints + Math.Max(1, basePoints * net / MaxAdvantagePoints) : basePoints;
    }

    private static (IReadOnlyDictionary<long, long[]> Systems, IReadOnlyDictionary<long, long> WarzoneBySystem) Load()
    {
        using var stream = typeof(FwWarzones).Assembly.GetManifestResourceStream("fw-warzone-systems.json")
            ?? throw new InvalidOperationException("fw-warzone-systems.json is not embedded in Eve.FactionWarfare");
        var raw = JsonSerializer.Deserialize<Dictionary<string, long[]>>(stream)
            ?? throw new InvalidOperationException("fw-warzone-systems.json is empty");
        var systems = raw.ToDictionary(pair => long.Parse(pair.Key), pair => pair.Value.Distinct().OrderBy(id => id).ToArray());
        var warzoneBySystem = new Dictionary<long, long>();
        foreach (var (warzoneId, ids) in systems)
        {
            foreach (var id in ids)
                warzoneBySystem[id] = warzoneId;
        }
        return (systems, warzoneBySystem);
    }
}
