namespace Eve.Npc.Tests;

/// <summary>Which NPCs leave a blueprint copy, of what and with how many runs.</summary>
public sealed class NpcBlueprintsTests
{
    private static NpcDropper Npc(NpcRank rank = NpcRank.Normal, string? pirate = null, string? hullClass = null, int hull = 1, bool commander = false) =>
        new("n", "h", rank, pirate, hullClass, new HashSet<string>(), null, null) { HullTypeId = hull, IsCommander = commander };

    private static List<LootDrop> Kill(NpcDropper npc, NpcDeathPlace? place = null, int kills = 20_000)
    {
        var random = new Random(7);
        return [.. Enumerable.Range(0, kills).SelectMany(_ => NpcBlueprints.Roll(npc, place ?? new NpcDeathPlace("nullsec"), random.NextDouble, id => $"type {id}"))];
    }

    [Fact]
    public void A_patrol_ship_of_mordus_legion_always_leaves_a_one_run_copy_of_itself()
    {
        var left = Kill(Npc(hull: 33865), kills: 10);
        Assert.Equal(10, left.Count);
        Assert.All(left, drop => Assert.Equal((33819, 1, 1L, true), (drop.TypeId, drop.BlueprintRuns, drop.Quantity, drop.Singleton)));
    }

    [Fact]
    public void An_overseer_leaves_a_ship_of_its_pirates_and_its_size_and_in_a_ded_complex_of_the_sites()
    {
        var overseer = Npc(NpcRank.Overseer, "guristas", "cruiser");
        var left = Kill(overseer);
        Assert.InRange(left.Count, 900, 1100);
        Assert.All(left, drop => Assert.Equal(17716, drop.TypeId));

        Assert.All(Kill(overseer, new NpcDeathPlace("nullsec", 10, "blood")), drop => Assert.Equal(17921, drop.TypeId));
        Assert.All(Kill(overseer, new NpcDeathPlace("highsec", 3, "blood")), drop => Assert.Equal(17927, drop.TypeId));
        Assert.Empty(Kill(overseer, new NpcDeathPlace("highsec", 2, "rogue_drones")));
        Assert.Equal(3, Kill(Npc(NpcRank.Overseer, "angel")).Select(drop => drop.TypeId).Distinct().Count());
    }

    [Fact]
    public void Only_a_pirate_commander_or_an_officer_leaves_a_prototype()
    {
        foreach (var npc in new[] { Npc(pirate: "serpentis", commander: true), Npc(NpcRank.Officer) })
        {
            var left = Kill(npc);
            Assert.InRange(left.Count, 320, 480);
            Assert.All(left, drop => Assert.InRange(drop.BlueprintRuns!.Value, 1, 50));
            Assert.All(left.Where(drop => drop.TypeId is 33077 or 33102 or 33104), drop => Assert.InRange(drop.BlueprintRuns!.Value, 1, 5));
        }
        Assert.Empty(Kill(Npc(commander: true)));
        Assert.Empty(Kill(Npc(NpcRank.Faction, "serpentis", "battleship")));
    }

    [Fact]
    public void The_revenant_comes_from_a_mothership_in_low_security_only()
    {
        Assert.Contains(Kill(Npc(hull: 3071), new NpcDeathPlace("lowsec")), drop => drop.TypeId == 3515);
        Assert.DoesNotContain(Kill(Npc(hull: 3071), new NpcDeathPlace("highsec")), drop => drop.TypeId == 3515);
    }
}
