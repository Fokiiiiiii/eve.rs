using Eve.Universe;
using Npgsql;

namespace Eve.Services.Space.Sites;

/// <summary>The dungeons that are the rooms of the sites with acceleration gates (the wave runtime of the host).</summary>
public interface ISiteRooms
{
    Task StartAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, int dungeonId, int solarSystemId, double[] origin, long siteId, TimeSpan lifetime,
        CancellationToken cancellationToken);

    /// <summary>Where the rooms are, by key, when the site is at the origin.</summary>
    IReadOnlyDictionary<string, double[]> AnchorsOf(int dungeonId, double[] origin);
}

/// <summary>A place for one site of a system. With a <see cref="Window"/> the site comes once under that key, and not again when it is cleared.</summary>
public sealed record SiteSlot(int Index, string Kind, string Pool, IReadOnlyList<SiteTemplate> Candidates, string? Window = null);

/// <summary>
/// The sites a known-space system draws by itself: how many of each pool it holds, and which sites of the pool may come there. The counts are the reference's spawn
/// profiles; the pirates are those at home in the region, the ore follows the true security, and the gas its regions (DEVIATIONS "Known-space sites").
/// </summary>
public sealed class SiteDraw(SiteTemplates templates, SolarSystemInfo system, string band, string? pirates, bool withRooms)
{
    private const string Drones = "rogue_drones";
    private const int Pochven = 10_000_070;

    /// <summary>The slots of the pools. The first four are the slots a system had before the pools; a running site keeps its slot.</summary>
    public const int ComplexSlot = 1, DataSlot = 2, RelicSlot = 3, CombatSlots = 4, DroneSlots = 10, OreSlots = 20, GasSlot = 30, GhostSlot = 40, BoosterSlot = 41, DedSlot = 42;

    public const int CombatAnomalies = 5, DroneAnomaliesOfDroneRegions = 5, OreAnomalies = 3;

    /// <summary>How long a chance for a ghost or a booster site holds, and how many systems of a hundred have one.</summary>
    public static readonly TimeSpan ChanceWindow = TimeSpan.FromHours(48);
    public const int GhostPercent = 4, BoosterLowsecPercent = 5, BoosterNullsecPercent = 3;

    public IEnumerable<SiteSlot> Slots(long nowMs)
    {
        // a drone region has no pirates of its own to hold anomalies
        if (pirates != Drones)
        {
            var combat = Of("combat");
            for (var i = 0; i < CombatAnomalies; i++)
            {
                yield return new(i == 0 ? 0 : CombatSlots + i - 1, SiteTemplate.Anomaly, "combat", combat);
            }
        }
        yield return new(ComplexSlot, SiteTemplate.Signature, "complex", Of("complex"));
        yield return new(DataSlot, SiteTemplate.Signature, "data", Of("data"));
        yield return new(RelicSlot, SiteTemplate.Signature, "relic", Of("relic"));
        var drones = Of("drones", anyPirates: true);
        for (var i = 0; i < (pirates == Drones ? DroneAnomaliesOfDroneRegions : 1); i++)
        {
            yield return new(DroneSlots + i, SiteTemplate.Anomaly, "drones", drones);
        }
        if (OreBand is { } ores)
        {
            var ore = templates.All.Where(site => site.Pool == "ore" && site.Bands.Contains(ores)).ToArray();
            for (var i = 0; i < OreAnomalies; i++)
            {
                yield return new(OreSlots + i, SiteTemplate.Anomaly, "ore", ore);
            }
        }
        yield return new(GasSlot, SiteTemplate.Signature, "gas", Gas());
        yield return new(DedSlot, SiteTemplate.Signature, "ded", Of("ded"));

        var window = nowMs / (long)ChanceWindow.TotalMilliseconds;
        if (Chance("ghost", GhostPercent) is { } ghost)
        {
            yield return new(GhostSlot, SiteTemplate.Signature, "ghost", Of("ghost"), ghost);
        }
        if (Chance("booster", band switch { "lowsec" => BoosterLowsecPercent, "nullsec" => BoosterNullsecPercent, _ => 0 }) is { } booster)
        {
            yield return new(BoosterSlot, SiteTemplate.Signature, "booster", Of("booster"), booster);
        }

        string? Chance(string pool, int percent)
        {
            var key = $"system:{system.Id}:{pool}:{window}";
            return SiteSeed.Hash(key) % 100 < (uint)percent ? key : null;
        }
    }

    /// <summary>The band of the ore sites: none in the safest systems, and the line between the ores of high and low security is at 0.45.</summary>
    private string? OreBand => system.Security switch { >= 0.85 => null, >= 0.45 => "highsec", >= 0 => "lowsec", _ => "nullsec" };

    private IReadOnlyList<SiteTemplate> Of(string pool, bool anyPirates = false) =>
        [.. templates.All.Where(site => site.Pool == pool && site.Bands.Contains(band) && (withRooms || !site.Gated)
            && (anyPirates || pirates is null || site.Pirates is null || site.Pirates == pirates))];

    private IReadOnlyList<SiteTemplate> Gas()
    {
        if (system.RegionId == Pochven)
        {
            return [];
        }
        var gas = templates.All.Where(site => site.Pool == "gas").ToArray();
        var here = gas.Where(site => site.Places.Any(place => place.Region == system.RegionId
            && (place.Constellation == 0 || place.Constellation == system.ConstellationId) && (!place.LowsecOnly || band == "lowsec"))).ToArray();
        return here.Length > 0 ? here : [.. gas.Where(site => !site.OnlyThere && site.Bands.Contains(band))];
    }
}
