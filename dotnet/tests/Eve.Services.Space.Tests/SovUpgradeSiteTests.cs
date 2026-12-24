using Eve.Services.Space.Sites;

namespace Eve.Services.Space.Tests;

/// <summary>The sites that the upgrades of a sovereignty hub keep in their system.</summary>
public sealed class SovUpgradeSiteTests
{
    private const int NullSystem = 30_000_001;
    private const int MinorOne = 82499, MinorThree = 82492, MajorOne = 82496, MajorThree = 82498, DetectorTwo = 87953;
    private static readonly SovUpgradeSites Sites = new(SiteTemplates.Load());

    private static string[] Names(IEnumerable<SovUpgradeSite> sites) => [.. sites.Select(site => site.Candidates[0].Name)];

    [Fact]
    public void An_array_gives_the_sites_of_its_tier_and_the_systems_security()
    {
        Assert.Equal(["Angel Refuge", "Angel Refuge", "Angel Den", "Angel Den", "Angel Hidden Den"], Names(Sites.ThreatDetection([MinorOne], NullSystem, -0.1, "angels")));
        Assert.Equal(["Angel Den", "Angel Den", "Angel Hidden Den", "Angel Forsaken Den", "Angel Forsaken Den", "Angel Forlorn Den", "Angel Forlorn Den"],
            Names(Sites.ThreatDetection([MinorOne], NullSystem, -1, "angels")));
        Assert.Empty(Sites.ThreatDetection([DetectorTwo], NullSystem, -1, "angels"));
        // the better of two minor arrays counts; minor and major sites have their own slots
        var both = Sites.ThreatDetection([MinorOne, MinorThree, MajorOne], NullSystem, -0.1, "guristas");
        Assert.Equal((15, 7), (both.Count(site => site.Slot < SovUpgradeSites.MajorSlots), both.Count(site => site.Slot >= SovUpgradeSites.MajorSlots)));
        Assert.Equal(both.Count, both.Select(site => site.Slot).Distinct().Count());
        Assert.Equal(["Drone Horde"], Names(Sites.ThreatDetection([MajorThree], NullSystem, -0.9, SovUpgradeSites.Drones)).Except(["Drone Patrol"]));
    }

    [Fact]
    public void Every_row_has_a_dungeon_for_every_faction()
    {
        foreach (var pirates in new[] { "guristas", "angels", "blood", "sanshas", "serpentis", SovUpgradeSites.Drones, null })
        {
            foreach (var security in new[] { 0.0, -0.3, -0.5, -0.7, -1.0 })
            {
                foreach (var array in new[] { MinorOne, 82500, MinorThree, MajorOne, 82497, MajorThree })
                {
                    var sites = Sites.ThreatDetection([array], NullSystem, security, pirates);
                    Assert.True(sites.Count >= 4 && sites.Max(site => site.Slot) % 100 == sites.Count - 1, $"{pirates} {security} {array}: {sites.Count} sites, some without a dungeon");
                }
            }
        }
    }

    [Fact]
    public void Each_signature_of_a_detector_is_in_one_system_within_reach_and_moves_with_the_day()
    {
        int[] reach = [.. Enumerable.Range(NullSystem, 40)];
        var places = Enumerable.Range(0, 10).Select(day => reach.SelectMany(system =>
            SovUpgradeSites.OfDetectors([new(NullSystem, DetectorTwo)], system, day, _ => reach).Select(found => (system, found.Family))).ToArray()).ToArray();
        Assert.All(places, day => Assert.Equal(["data", "relic"], day.Select(site => site.Family).Order()));
        Assert.True(places.Select(day => day.Single(site => site.Family == "data").system).Distinct().Count() > 3);
        Assert.Empty(SovUpgradeSites.OfDetectors([new(NullSystem, DetectorTwo)], NullSystem, 1, _ => []));
    }
}
