namespace Eve.Ships.Tests;

public class SalvageWreckSizeTests
{
    [Fact]
    public void Wreck_size_matches_the_hull_class_for_salvage_yield()
    {
        Assert.Equal(CharacterShips.WreckSize.Small, CharacterShips.SalvageWreckSizeOf("Caldari Frigate Wreck"));
        Assert.Equal(CharacterShips.WreckSize.Medium, CharacterShips.SalvageWreckSizeOf("Caldari Destroyer Wreck"));
        Assert.Equal(CharacterShips.WreckSize.Medium, CharacterShips.SalvageWreckSizeOf("Caldari Cruiser Wreck"));
        Assert.Equal(CharacterShips.WreckSize.Large, CharacterShips.SalvageWreckSizeOf("Caldari Battlecruiser Wreck"));
        Assert.Equal(CharacterShips.WreckSize.Capital, CharacterShips.SalvageWreckSizeOf("Caldari Carrier Wreck"));
    }
}
