namespace Eve.Host.Tests;

public sealed class StarbaseAssemblySovereigntyTests
{
    [Theory]
    [InlineData(5L, 5L, 20L, 2d, false)]
    [InlineData(5L, 5L, 21L, 2d, true)]
    [InlineData(5L, 6L, 100L, 2d, false)]
    [InlineData(5L, null, 100L, 2d, false)]
    public void Strategic_level_requires_the_owning_alliances_claim(long alliance, long? claim, long days, double level, bool expected) =>
        Assert.Equal(expected, CharacterServicesComposition.StarbaseSovereigntyLevelMet(alliance, claim, days, level));

    [Fact]
    public void Supercapital_assembly_matches_the_modern_powered_upgrade()
    {
        Assert.True(CharacterServicesComposition.StarbaseHubUpgradeOnline(2009, [81623]));
        Assert.False(CharacterServicesComposition.StarbaseHubUpgradeOnline(2009, [2009, 81621]));
        Assert.False(CharacterServicesComposition.StarbaseHubUpgradeOnline(2009, null));
    }
}
