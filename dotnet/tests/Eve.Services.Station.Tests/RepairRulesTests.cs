using Eve.Services.Station;
using Xunit;

namespace Eve.Services.Station.Tests;

public sealed class RepairRulesTests
{
    [Fact]
    public void Partial_repair_keeps_the_quoted_cents_above_ten_trillion()
    {
        var steps = RepairRules.Plan([new RepairRules.Target(1, false, 2, 10_000_000_000_000d)], 10_000_000_000_000.03);
        Assert.Equal(10_000_000_000_000.03m, RepairRules.Charge(steps));
    }

    [Fact]
    public void Structure_repair_quote_includes_tax_and_splits_it_to_cents()
    {
        Assert.Equal(0.115, RepairRules.UnitCostWithStructureTax(0.1, 0.15), 6);
        Assert.Equal(0.13m, RepairRules.StructureTaxCredit(1m, 0.15));
    }

    [Fact]
    public void A_zero_cost_target_is_repaired_without_a_wallet_charge()
    {
        var step = Assert.Single(RepairRules.Plan([new RepairRules.Target(77, false, 12.5, 0)], 0));

        Assert.Equal(new RepairRules.Step(77, 12.5, 0), step);
    }

    [Fact]
    public void Full_repair_clears_damage_exactly_and_partial_repair_preserves_visible_damage()
    {
        var health = new RepairRules.Health(450, 450, 350, 1, 1, 0.1776);

        Assert.Equal(new RepairRules.Repaired(0, 0, 1), RepairRules.Apply(health, health.Damage));
        Assert.Equal(new RepairRules.Repaired(0, 0, 1), RepairRules.Apply(health, health.Damage - 0.0000001));
        var partial = RepairRules.Apply(health, health.Damage - 1);
        Assert.Equal(0, partial.StructureDamage);
        Assert.Equal(1d / 450, partial.ArmorDamage, 12);
        Assert.Equal(1, partial.ShieldCharge);
    }
}
