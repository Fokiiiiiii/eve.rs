namespace Eve.Ships.Tests;

/// <summary>
/// A module's cycle carries three draws on the wire; the waste and the critical rounding reuse their branch's draw, rescaled to a fresh uniform value over the chance
/// that fired (a draw below a chance is uniform on [0, chance)).
/// </summary>
public class MiningRollsTests
{
    [Theory]
    [InlineData(34, 34)]
    [InlineData(34.25, 35)]
    public void A_module_reuses_its_waste_and_crit_draws_rescaled_to_the_share_of_the_chance_that_fired(double probability, int winningRolls)
    {
        var midpoint = winningRolls / 202d;
        var rolls = MiningRolls.ForModule(midpoint, 0.3, 0.025, probability, 0.05);

        Assert.Equal(midpoint, rolls.Waste);
        Assert.Equal(0.3, rolls.NormalRounding);
        Assert.Equal(0.5, rolls.WasteRounding, 9);
        Assert.Equal(0.025, rolls.Crit);
        Assert.Equal(0.5, rolls.CritRounding, 9);
    }

    [Fact]
    public void A_chance_of_nothing_leaves_its_rounding_roll_at_zero_and_a_share_never_exceeds_one()
    {
        var rolls = MiningRolls.ForModule(0.9, 0.3, 0.9, 0, 0);

        Assert.Equal((0d, 0d), (rolls.WasteRounding, rolls.CritRounding));
        Assert.Equal(1d, MiningRolls.ForModule(0.9, 0.3, 0.9, 50, 0.5).WasteRounding, 9);
    }
}
