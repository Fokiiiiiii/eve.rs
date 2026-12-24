using System.Globalization;

namespace Eve.Services.Space.Sites;

/// <summary>A site an upgrade of the sovereignty hub keeps in its system: the slot it has there and the dungeons it may be.</summary>
public sealed record SovUpgradeSite(int Slot, IReadOnlyList<SiteTemplate> Candidates);

/// <summary>An exploration detector running in a hub's system.</summary>
public readonly record struct SovDetector(int SolarSystemId, int TypeId);

/// <summary>
/// Which sites the online upgrades of a sovereignty hub supply. The combat sites of the threat detection arrays are CCP's table (support article "Sovereignty Hub Combat Anomalies"),
/// by the security of the system, the array and its tier. The number, the families and the range of the exploration detectors' signatures are the reference's assumption
/// (<c>sovUpgradeSiteRules.js</c>): CCP publishes none.
/// </summary>
public sealed class SovUpgradeSites(SiteTemplates templates)
{
    /// <summary>The first slot of each kind of array: a system's own sites have the slots below.</summary>
    public const int MinorSlots = 100, MajorSlots = 200, DetectorSlots = 300, ProspectingSlots = 400;
    public const int DetectorMaxJumps = 5;
    public const string Drones = "rogue_drones";

    private static readonly Dictionary<int, (int Row, int FirstSlot)> ThreatArrays = new()
    {
        [82499] = (0, MinorSlots), [82500] = (1, MinorSlots), [82492] = (2, MinorSlots),
        [82496] = (3, MajorSlots), [82497] = (4, MajorSlots), [82498] = (5, MajorSlots),
    };

    /// <summary>How many signatures each exploration detector supplies.</summary>
    public static readonly IReadOnlyDictionary<int, int> Detectors = new Dictionary<int, int> { [87948] = 1, [87953] = 2, [87954] = 3 };

    /// <summary>The families of a detector's signatures, in turn.</summary>
    public static readonly IReadOnlyList<string> DetectorFamilies = ["data", "relic", "combat"];

    private static readonly Dictionary<string, (int FactionId, string[] Names)> Pirates = new(StringComparer.Ordinal)
    {
        ["guristas"] = (500010, ["Guristas"]), ["angels"] = (500011, ["Angel"]), ["blood"] = (500012, ["Blood Raider", "Blood"]),
        ["sanshas"] = (500019, ["Sansha"]), ["serpentis"] = (500020, ["Serpentis"]),
    };
    private static readonly string[] PirateKeys = [.. Pirates.Keys.Order(StringComparer.Ordinal)];

    /// <summary>The lower end of each row's security, from the best system to the worst.</summary>
    private static readonly double[] SecurityFloors = [-0.25, -0.45, -0.65, -0.85, -1];

    // each row: the minor arrays 1 to 3, then the major arrays 1 to 3
    private static readonly string[][] PirateSites =
    [
        // 0.0 to -0.25
        [
            "2 Refuge, 2 Den, 1 Hidden Den",
            "1 Refuge, 3 Den, 1 Hidden Den, 1 Forsaken Den, 1 Forlorn Den, 2 Rally Point, 1 Hidden Rally Point",
            "2 Refuge, 4 Den, 3 Hidden Den, 2 Forsaken Den, 1 Forlorn Den, 2 Rally Point, 1 Hidden Rally Point",
            "2 Hub, 3 Hidden Hub, 2 Forsaken Hub",
            "3 Hub, 3 Hidden Hub, 2 Forsaken Hub, 2 Forlorn Hub, 1 Haven",
            "4 Hub, 3 Hidden Hub, 3 Forsaken Hub, 3 Forlorn Hub, 2 Haven",
        ],
        // -0.25 to -0.45
        [
            "1 Refuge, 2 Den, 1 Hidden Den, 1 Forsaken Den",
            "1 Refuge, 3 Den, 2 Hidden Den, 1 Forsaken Den, 1 Forlorn Den, 2 Rally Point, 1 Hidden Rally Point",
            "2 Refuge, 4 Den, 2 Hidden Den, 2 Forsaken Den, 1 Forlorn Den, 2 Rally Point, 2 Hidden Rally Point, 1 Forsaken Rally Point",
            "2 Hub, 2 Hidden Hub, 2 Forsaken Hub, 1 Forlorn Hub",
            "2 Hub, 3 Hidden Hub, 2 Forsaken Hub, 2 Forlorn Hub, 2 Haven",
            "2 Hub, 3 Hidden Hub, 3 Forsaken Hub, 3 Forlorn Hub, 4 Haven, 1 Sanctum",
        ],
        // -0.45 to -0.65
        [
            "1 Refuge, 2 Den, 2 Hidden Den, 1 Forsaken Den",
            "1 Refuge, 2 Den, 2 Hidden Den, 2 Forsaken Den, 1 Forlorn Den, 2 Rally Point, 1 Hidden Rally Point",
            "1 Refuge, 4 Den, 2 Hidden Den, 2 Forsaken Den, 2 Forlorn Den, 2 Rally Point, 1 Hidden Rally Point, 2 Forsaken Rally Point, 1 Forlorn Rally Point",
            "2 Hidden Hub, 2 Forsaken Hub, 2 Forlorn Hub, 1 Haven",
            "3 Hidden Hub, 3 Forsaken Hub, 3 Forlorn Hub, 3 Haven",
            "3 Hidden Hub, 3 Forsaken Hub, 3 Forlorn Hub, 6 Haven, 2 Sanctum",
        ],
        // -0.65 to -0.85
        [
            "2 Den, 1 Hidden Den, 2 Forsaken Den, 1 Forlorn Den",
            "2 Den, 2 Hidden Den, 2 Forsaken Den, 2 Forlorn Den, 3 Rally Point, 1 Hidden Rally Point",
            "2 Den, 2 Hidden Den, 2 Forsaken Den, 2 Forlorn Den, 4 Rally Point, 2 Hidden Rally Point, 2 Forsaken Rally Point, 2 Forlorn Rally Point",
            "2 Hidden Hub, 2 Forsaken Hub, 2 Forlorn Hub, 2 Haven",
            "2 Hidden Hub, 2 Forsaken Hub, 2 Forlorn Hub, 4 Haven, 2 Sanctum",
            "2 Hidden Hub, 3 Forsaken Hub, 2 Forlorn Hub, 7 Haven, 3 Sanctum, 1 Forsaken Sanctum",
        ],
        // -0.85 to -1.0
        [
            "2 Den, 1 Hidden Den, 2 Forsaken Den, 2 Forlorn Den",
            "2 Den, 2 Hidden Den, 2 Forsaken Den, 2 Forlorn Den, 2 Rally Point, 1 Hidden Rally Point, 2 Forsaken Rally Point",
            "2 Den, 2 Hidden Den, 2 Forsaken Den, 2 Forlorn Den, 2 Rally Point, 3 Hidden Rally Point, 3 Forsaken Rally Point, 3 Forlorn Rally Point",
            "3 Forsaken Hub, 2 Forlorn Hub, 2 Haven, 1 Sanctum",
            "3 Forsaken Hub, 3 Forlorn Hub, 5 Haven, 2 Sanctum",
            "2 Forsaken Hub, 2 Forlorn Hub, 8 Haven, 4 Sanctum, 3 Forsaken Sanctum",
        ],
    ];

    private static readonly string[][] DroneSites =
    [
        // 0.0 to -0.25
        [
            "4 Drone Assembly, 1 Drone Gathering",
            "5 Drone Assembly, 2 Drone Gathering, 2 Drone Surveillance, 2 Drone Menagerie, 1 Drone Herd",
            "5 Drone Assembly, 3 Drone Gathering, 2 Drone Surveillance, 3 Drone Menagerie, 2 Drone Herd, 1 Drone Squad",
            "2 Drone Patrol, 2 Drone Horde",
            "3 Drone Patrol, 3 Drone Horde, 1 Teeming Drone Horde",
            "4 Drone Patrol, 4 Drone Horde, 2 Teeming Drone Horde",
        ],
        // -0.25 to -0.45
        [
            "3 Drone Assembly, 2 Drone Gathering",
            "5 Drone Assembly, 2 Drone Gathering, 2 Drone Surveillance, 3 Drone Menagerie, 2 Drone Herd",
            "5 Drone Assembly, 3 Drone Gathering, 3 Drone Surveillance, 3 Drone Menagerie, 3 Drone Herd, 1 Drone Squad",
            "2 Drone Patrol, 3 Drone Horde",
            "3 Drone Patrol, 3 Drone Horde, 2 Teeming Drone Horde",
            "4 Drone Patrol, 4 Drone Horde, 3 Teeming Drone Horde",
        ],
        // -0.45 to -0.65
        [
            "2 Drone Assembly, 3 Drone Gathering",
            "4 Drone Assembly, 3 Drone Gathering, 3 Drone Surveillance, 3 Drone Menagerie, 2 Drone Herd",
            "5 Drone Assembly, 3 Drone Gathering, 3 Drone Surveillance, 4 Drone Menagerie, 3 Drone Herd, 2 Drone Squad",
            "1 Drone Patrol, 4 Drone Horde",
            "2 Drone Patrol, 3 Drone Horde, 3 Teeming Drone Horde",
            "3 Drone Patrol, 4 Drone Horde, 4 Teeming Drone Horde",
        ],
        // -0.65 to -0.85
        [
            "1 Drone Assembly, 4 Drone Gathering",
            "3 Drone Assembly, 3 Drone Gathering, 4 Drone Surveillance, 3 Drone Menagerie, 3 Drone Herd",
            "4 Drone Assembly, 3 Drone Gathering, 3 Drone Surveillance, 5 Drone Menagerie, 3 Drone Herd, 3 Drone Squad",
            "4 Drone Horde, 2 Teeming Drone Horde",
            "2 Drone Patrol, 2 Drone Horde, 4 Teeming Drone Horde",
            "2 Drone Patrol, 3 Drone Horde, 5 Teeming Drone Horde",
        ],
        // -0.85 to -1.0
        [
            "4 Drone Gathering, 1 Drone Surveillance",
            "2 Drone Assembly, 3 Drone Gathering, 3 Drone Surveillance, 4 Drone Menagerie, 4 Drone Herd",
            "3 Drone Assembly, 4 Drone Gathering, 3 Drone Surveillance, 4 Drone Menagerie, 4 Drone Herd, 4 Drone Squad",
            "4 Drone Horde, 3 Teeming Drone Horde",
            "1 Drone Patrol, 2 Drone Horde, 5 Teeming Drone Horde",
            "2 Drone Patrol, 2 Drone Horde, 6 Teeming Drone Horde",
        ],
    ];

    /// <summary>The sites of the threat detection arrays among the online upgrades. At most one minor and one major array runs in a system: of two of a kind the better one counts.</summary>
    /// <param name="onlineUpgrades">The types of the upgrades that run.</param>
    /// <param name="solarSystemId">The system (it chooses the pirates where no faction holds the region).</param>
    /// <param name="security">The system's security status.</param>
    /// <param name="pirates">The pirates of the region (the keys of <c>NpcAuthority.PirateOfRegion</c>), or null.</param>
    public IReadOnlyList<SovUpgradeSite> ThreatDetection(IEnumerable<int> onlineUpgrades, int solarSystemId, double security, string? pirates)
    {
        var table = pirates == Drones ? DroneSites : PirateSites;
        var bracket = Array.FindIndex(SecurityFloors, floor => security >= floor);
        var sites = new List<SovUpgradeSite>();
        foreach (var kind in onlineUpgrades.Where(ThreatArrays.ContainsKey).Select(type => ThreatArrays[type]).GroupBy(array => array.FirstSlot).OrderBy(kind => kind.Key))
        {
            var slot = kind.Key;
            foreach (var (label, count) in Parse(table[bracket < 0 ? ^1 : bracket][kind.Max(array => array.Row)]))
            {
                var candidates = OfLabel(label, solarSystemId, pirates);
                for (var i = 0; i < count; i++, slot++)
                {
                    if (candidates.Count > 0)
                    {
                        sites.Add(new SovUpgradeSite(slot, candidates));
                    }
                }
            }
        }
        return sites;
    }

    private static IEnumerable<(string Label, int Count)> Parse(string row) =>
        row.Split(", ").Select(entry => (entry[(entry.IndexOf(' ') + 1)..], int.Parse(entry.AsSpan(0, entry.IndexOf(' ')), CultureInfo.InvariantCulture)));

    /// <summary>
    /// The dungeons of a name of the table. Where the static data has none of that name for the faction, the plain site of the kind stands in for it: a sanctum for the forsaken
    /// sanctum, a drone horde for the teeming one.
    /// </summary>
    private IReadOnlyList<SiteTemplate> OfLabel(string label, int solarSystemId, string? pirates)
    {
        for (var name = label; ;)
        {
            var found = pirates == Drones
                ? Named([name], null)
                : Pirates[pirates is not null && Pirates.ContainsKey(pirates) ? pirates : PirateKeys[solarSystemId % PirateKeys.Length]] is var faction
                    ? Named(faction.Names.Select(prefix => $"{prefix} {name}"), faction.FactionId) : [];
            if (found.Count > 0 || !name.Contains(' ') || name == "Rally Point")
            {
                return found;
            }
            name = name[(name.IndexOf(' ') + 1)..];
        }
    }

    private IReadOnlyList<SiteTemplate> Named(IEnumerable<string> names, int? factionId)
    {
        var wanted = names.ToHashSet(StringComparer.Ordinal);
        return [.. templates.All.Where(site => site.IsAnomaly && site.Family == "combat" && !site.IsWormhole && wanted.Contains(site.Name) && (factionId is null || site.FactionId == factionId))];
    }

    /// <summary>
    /// The signatures that detectors put into a system. Each one looks among the null-security systems within five jumps of its hub (<paramref name="reachable"/>, in a fixed order) and moves to
    /// another every day, so every system can tell by itself which of them it has.
    /// </summary>
    public static IEnumerable<(string Key, string Family)> OfDetectors(IEnumerable<SovDetector> detectors, int solarSystemId, long day, Func<int, IReadOnlyList<int>> reachable)
    {
        foreach (var detector in detectors.OrderBy(detector => detector.SolarSystemId).ThenBy(detector => detector.TypeId))
        {
            if (reachable(detector.SolarSystemId) is not { Count: > 0 } systems)
            {
                continue;
            }
            for (var i = 0; i < Detectors.GetValueOrDefault(detector.TypeId); i++)
            {
                var key = $"{detector.SolarSystemId}:{detector.TypeId}:{i}";
                if (systems[(int)(SiteSeed.Hash($"detector:{key}:{day}") % (uint)systems.Count)] == solarSystemId)
                {
                    yield return (key, DetectorFamilies[i % DetectorFamilies.Count]);
                }
            }
        }
    }
}

/// <summary>What the director asks about the sovereignty of a system to place the sites of its hub's upgrades.</summary>
/// <param name="UpgradesOf">The types of the upgrades that run in a system.</param>
/// <param name="Detectors">The exploration detectors that run anywhere.</param>
/// <param name="ReachableFrom">The null-security systems within <see cref="SovUpgradeSites.DetectorMaxJumps"/> of a system, in a fixed order.</param>
/// <param name="PiratesOf">The pirates that hold a system's region, or null.</param>
public sealed record SovUpgradeSource(
    Func<int, IReadOnlyCollection<int>> UpgradesOf, Func<IReadOnlyList<SovDetector>> Detectors, Func<int, IReadOnlyList<int>> ReachableFrom, Func<int, string?> PiratesOf);
