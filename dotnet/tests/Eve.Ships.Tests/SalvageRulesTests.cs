namespace Eve.Ships.Tests;

public class SalvageRulesTests
{
    [Theory]
    [InlineData("Angel Small Wreck", "", "", "", SalvageFamily.Angel, WreckSize.Small, SalvageTier.Basic)]
    [InlineData("Sanshas Medium Commander Wreck", "", "", "", SalvageFamily.Sansha, WreckSize.Medium, SalvageTier.Elite)]
    [InlineData("Blood Officer Wreck", "", "", "", SalvageFamily.BloodRaiders, WreckSize.Large, SalvageTier.Officer)]
    [InlineData("Guristas Titan Wreck", "", "", "", SalvageFamily.Guristas, WreckSize.Capital, SalvageTier.Elite)]
    [InlineData("Caldari Destroyer Wreck", "", "", "", SalvageFamily.Caldari, WreckSize.Small, SalvageTier.Basic)]
    [InlineData("Caldari Battlecruiser Wreck", "", "", "", SalvageFamily.Caldari, WreckSize.Medium, SalvageTier.Basic)]
    [InlineData("Gallente Elite Cruiser Wreck", "", "", "", SalvageFamily.Gallente, WreckSize.Medium, SalvageTier.Elite)]
    [InlineData("Republic Fleet Battleship Wreck", "", "", "", SalvageFamily.Minmatar, WreckSize.Large, SalvageTier.Basic)]
    [InlineData("Khanid Large Wreck", "", "", "", SalvageFamily.Amarr, WreckSize.Large, SalvageTier.Basic)]
    // a wreck that says nothing is asked by the ship, its group, and last its faction
    [InlineData("Mission Generic Large Wreck", "Gistatis Praefectus", "Mission Generic Battleships", "", SalvageFamily.Angel, WreckSize.Large, SalvageTier.Basic)]
    [InlineData("Wreck", "Corelior Artillery", "Asteroid Serpentis Destroyer", "", SalvageFamily.Serpentis, WreckSize.Small, SalvageTier.Basic)]
    [InlineData("Wreck", "Harbinger", "Asteroid Battlecruiser", "Rogue Drones", SalvageFamily.RogueDrone, WreckSize.Medium, SalvageTier.Basic)]
    [InlineData("Mordu Small Wreck", "Garmur", "Asteroid Mordus Legion Commander Frigate", "Mordu's Legion Command", SalvageFamily.Generic, WreckSize.Small, SalvageTier.Elite)]
    // the ships of a pirate navy are better than their wrecks say
    [InlineData("Guristas Large Wreck", "Dread Guristas Eradicator", "Asteroid Guristas Battleship", "", SalvageFamily.Guristas, WreckSize.Large, SalvageTier.Elite)]
    public void A_wreck_is_of_a_family_a_size_and_a_tier(string wreck, string ship, string group, string faction, SalvageFamily family, WreckSize size, SalvageTier tier) =>
        Assert.Equal(new SalvageProfile(family, size, tier), SalvageRules.ProfileOf(wreck, ship, group, faction));

    [Fact]
    public void Each_family_gives_its_own_materials_besides_the_shared_circuits()
    {
        int[] circuits = [25598, 25599, 25600, 25601];
        foreach (var family in Enum.GetValues<SalvageFamily>().Except([SalvageFamily.Sleeper, SalvageFamily.Edencom]))
            Assert.Subset(Damaged(family), circuits.ToHashSet());
        Assert.Equal(circuits.ToHashSet(), Damaged(SalvageFamily.Generic));
        // Alloyed Tritanium Bar is Angel and Minmatar, Melted Capacitor Console is Amarr, Blood Raider and Sansha
        Assert.Equal([SalvageFamily.Angel, SalvageFamily.RogueDrone, SalvageFamily.Minmatar], With(25595));
        Assert.Equal([SalvageFamily.BloodRaiders, SalvageFamily.Sansha, SalvageFamily.RogueDrone, SalvageFamily.Amarr], With(25603));
        Assert.Equal(18, Damaged(SalvageFamily.RogueDrone).Count);

        static HashSet<int> Damaged(SalvageFamily family) =>
            [.. SalvageRules.PoolOf(new SalvageProfile(family, WreckSize.Small, SalvageTier.Basic), intact: false).Select(entry => entry.TypeId)];
        static IEnumerable<SalvageFamily> With(int type) => Enum.GetValues<SalvageFamily>().Where(family => Damaged(family).Contains(type));
    }

    [Fact]
    public void Only_a_good_ship_leaves_intact_materials_and_rogue_drones_and_sleepers_never_do()
    {
        Assert.Equal(0, Chance(SalvageFamily.Angel, SalvageTier.Basic));
        Assert.Equal(0.15, Chance(SalvageFamily.Angel, SalvageTier.Elite));
        Assert.Equal(0.35, Chance(SalvageFamily.Angel, SalvageTier.Officer));
        Assert.Equal(0, Chance(SalvageFamily.RogueDrone, SalvageTier.Officer));
        Assert.Equal(0, Chance(SalvageFamily.Sleeper, SalvageTier.Elite));

        static double Chance(SalvageFamily family, SalvageTier tier) => SalvageRules.IntactChance(new SalvageProfile(family, WreckSize.Large, tier));
    }

    [Fact]
    public void Thermoelectric_catalysts_are_only_in_advanced_sleepers()
    {
        Assert.Contains(30252, Of("Sleeper Large Advanced Wreck"));
        Assert.DoesNotContain(30252, Of("Sleeper Large Basic Wreck"));

        static IEnumerable<int> Of(string wreck) => SalvageRules.PoolOf(SalvageRules.ProfileOf(wreck), intact: false).Select(entry => entry.TypeId);
    }

    [Theory]
    [InlineData(WreckSize.Small, 0.21, 0L)]
    [InlineData(WreckSize.Small, 0.99, 1L)]
    [InlineData(WreckSize.Medium, 0.13, 0L)]
    [InlineData(WreckSize.Medium, 0.99, 4L)]
    [InlineData(WreckSize.Large, 0.99, 9L)]
    [InlineData(WreckSize.Capital, 0.99, 40L)]
    public void The_size_decides_how_much_a_wreck_gives(WreckSize size, double roll, long quantity) =>
        Assert.Equal(quantity, SalvageRules.Roll(new SalvageProfile(SalvageFamily.Amarr, size, SalvageTier.Basic), () => roll).Sum(reward => reward.Quantity));

    [Fact]
    public void An_officers_wreck_gives_an_intact_material_when_the_roll_says_so()
    {
        // not empty, one draw, intact, the first of the pool, one unit
        var rolls = new Queue<double>([0.9, 0.0, 0.34, 0.0, 0.0]);
        Assert.Equal([(25617, 1L)], SalvageRules.Roll(SalvageRules.ProfileOf("Angel Officer Wreck"), rolls.Dequeue));
        Assert.Empty(rolls);
    }

    [Fact]
    public void A_draw_follows_the_weights()
    {
        IReadOnlyList<(int TypeId, int Weight)> pool = [(101, 1), (102, 1), (103, 2)];
        Assert.Equal([101, 101, 102, 103, 103], new[] { 0, 0.24, 0.25, 0.5, 0.999 }.Select(roll => SalvageRules.Draw(pool, roll)));
    }
}
