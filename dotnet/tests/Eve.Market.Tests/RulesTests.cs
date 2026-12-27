using System.Text.Json;

namespace Eve.Market.Tests;

public class RulesTests
{
    [Fact]
    public void Fees_and_skill_limits_replay_the_reference()
    {
        using var fixture = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "rules.json")));
        Assert.Equal("828823a75f211fdecb945b087a26c225f111491f", fixture.RootElement.GetProperty("sourceCommit").GetString());
        var count = 0;
        foreach (var test in fixture.RootElement.GetProperty("cases").EnumerateArray())
        {
            var level = test.GetProperty("level").GetInt32();
            var skills = new MarketSkillLevels(level, level, level, level, level, level, level, level, level, level, level);
            var context = MarketRules.Context(skills, test.GetProperty("isStation").GetBoolean(),
                test.GetProperty("factionStanding").GetDouble(), test.GetProperty("corpStanding").GetDouble(),
                test.GetProperty("warFaction").GetInt32(), test.GetProperty("solarSystem").GetInt32());
            var expected = test.GetProperty("context");
            Assert.Equal(expected.GetProperty("brokerCommissionRate").GetDouble(), context.BrokerCommissionRate);
            Assert.Equal(expected.GetProperty("sccSurchargeRate").GetDouble(), context.SccSurchargeRate);
            Assert.Equal(expected.GetProperty("modificationFeeDiscount").GetDouble(), context.ModificationFeeDiscount);
            var limits = expected.GetProperty("limits");
            Assert.Equal(limits.GetProperty("cnt").GetInt32(), context.Limits.Count);
            Assert.Equal(limits.GetProperty("acc").GetDouble(), context.Limits.TransactionTaxRate);
            Assert.Equal(limits.GetProperty("ask").GetInt32(), context.Limits.SellRange);
            Assert.Equal(limits.GetProperty("bid").GetInt32(), context.Limits.BuyRange);
            Assert.Equal(limits.GetProperty("vis").GetInt32(), context.Limits.Visibility);
            Assert.Equal(limits.GetProperty("mod").GetInt32(), context.Limits.ModifyRange);
            foreach (var fees in test.GetProperty("fees").EnumerateArray())
            {
                double? old = fees.GetProperty("oldAmount").ValueKind == JsonValueKind.Null ? null : fees.GetProperty("oldAmount").GetDouble();
                var amount = fees.GetProperty("newAmount").GetDouble();
                Check(fees.GetProperty("broker"), MarketRules.BrokerFee(context, old, amount));
                Check(fees.GetProperty("scc"), MarketRules.SccSurcharge(context, old, amount));
                Assert.Equal(fees.GetProperty("tax").GetDouble(), MarketRules.SalesTax(context, amount));
                count++;
            }
        }
        Assert.Equal(504, count);
    }

    [Fact]
    public void Station_broker_fee_uses_faction_and_corporation_standings_after_skill_and_warfare_adjustments()
    {
        var context = MarketRules.Context(new MarketSkillLevels(Broker: 5), true,
            factionStanding: 5, corpStanding: 10, factionWarfareUpgradeLevel: 2);

        Assert.Equal(0.0085, context.BrokerCommissionRate, 12);
        Assert.Equal(850, MarketRules.BrokerFee(context, null, 100_000).Amount);
    }

    [Fact]
    public void Structure_market_tax_is_a_broker_rate_separate_from_accounting_sales_tax()
    {
        var skills = new MarketSkillLevels(Accounting: 5);
        var context = MarketRules.StructureContext(skills, 1.0);

        Assert.Equal(0.01, context.BrokerCommissionRate);
        Assert.Equal(0.005, context.SccSurchargeRate);
        Assert.Equal(0.03375, context.Limits.TransactionTaxRate, 10);
        Assert.Equal(1_000, MarketRules.BrokerFee(context, null, 100_000).Amount);
        Assert.Equal(500, MarketRules.SccSurcharge(context, null, 100_000).Amount);
        Assert.Equal(3_375, MarketRules.SalesTax(context, 100_000));

        var defaultRate = MarketRules.StructureContext(skills, null);
        Assert.Equal(0.01, defaultRate.BrokerCommissionRate);
        Assert.Equal(0.115, MarketRules.StructureContext(skills, 20).BrokerCommissionRate);
    }

    [Fact]
    public void Structure_broker_and_scc_components_keep_their_own_minimums()
    {
        var context = MarketRules.StructureContext(new MarketSkillLevels(), 1.0);

        var broker = MarketRules.BrokerFee(context, null, 1_000);
        var scc = MarketRules.SccSurcharge(context, null, 1_000);

        Assert.Equal(100, broker.Amount);
        Assert.Equal(25, scc.Amount);
        Assert.Equal(125, broker.Amount + scc.Amount);
        Assert.True(broker.UsingMinimumValue);
        Assert.True(scc.UsingMinimumValue);
    }

    [Theory]
    [InlineData(null, 5_000.00, true)]
    [InlineData(null, 5_000.01, false)]
    [InlineData(11_000.0, 10_000.00, true)]
    [InlineData(11_000.0, 10_000.01, false)]
    public void Minimum_flags_follow_the_unrounded_quote_for_placement_and_relisting(
        double? oldValue, double newValue, bool usesMinimum)
    {
        var context = MarketRules.StructureContext(new MarketSkillLevels(), 2.0);

        var broker = MarketRules.BrokerFee(context, oldValue, newValue);
        var scc = MarketRules.SccSurcharge(context, oldValue, newValue);

        Assert.Equal(100, broker.Amount);
        Assert.Equal(25, scc.Amount);
        Assert.Equal(usesMinimum, broker.UsingMinimumValue);
        Assert.Equal(usesMinimum, scc.UsingMinimumValue);
    }

    [Fact]
    public void Rounding_preserves_an_odd_cent_when_the_scaled_amount_is_already_integral()
    {
        const double amount = 45_035_996_273_704.97;
        Assert.Equal(amount, MarketRules.RoundIsk(amount));
        Assert.Equal(-amount, MarketRules.RoundIsk(-amount));
    }

    [Fact]
    public void Large_market_charges_keep_the_quoted_cents_at_settlement()
    {
        var context = MarketRules.StructureContext(new MarketSkillLevels(Accounting: 1), 11.5);
        const long quantity = 2_100_000_001;
        const double value = 99_990d * quantity;
        var placement = MarketRules.BrokerFee(context, null, value);
        var relist = MarketRules.BrokerFee(context, value, 99_980d * quantity);

        Assert.Equal(24_147_585_011_498.85m, MarketRules.ToWalletAmount(placement.Amount));
        Assert.Equal(12_072_585_005_748.85m, MarketRules.ToWalletAmount(relist.Amount));
        Assert.Equal(14_016_098_256_674.34m, MarketRules.ToWalletAmount(MarketRules.SalesTax(context, value)));
    }

    [Theory]
    [InlineData(500010)]
    [InlineData(500011)]
    public void Pirate_faction_sales_tax_discount_uses_the_client_factions_and_current_system(int warFaction)
    {
        var skills = new MarketSkillLevels();
        var pirateSystem = MarketRules.Context(skills, true, warFaction: warFaction, solarSystem: 30100000);
        var elsewhere = MarketRules.Context(skills, true, warFaction: warFaction, solarSystem: 30000142);
        var wrongFaction = MarketRules.Context(skills, true, warFaction: 500018, solarSystem: 30100000);

        Assert.Equal(37.5, MarketRules.SalesTax(pirateSystem, 1_000));
        Assert.Equal(75, MarketRules.SalesTax(elsewhere, 1_000));
        Assert.Equal(75, MarketRules.SalesTax(wrongFaction, 1_000));
    }

    [Fact]
    public void Sales_tax_charge_is_rounded_to_wallet_cents_after_the_client_rate_calculation()
    {
        var context = MarketRules.Context(new MarketSkillLevels(), true);

        Assert.Equal(2.51, MarketRules.SalesTax(context, 33.50));
    }

    private static void Check(JsonElement expected, FeeInfo actual)
    {
        Assert.Equal(expected.GetProperty("amount").GetDouble(), actual.Amount);
        Assert.Equal(expected.GetProperty("rawPercentage").GetDouble(), actual.RawPercentage);
        Assert.Equal(expected.GetProperty("usingMinimumValue").GetBoolean(), actual.UsingMinimumValue);
    }

    [Fact]
    public void The_station_discount_precedes_broker_standings_and_also_halves_sales_tax()
    {
        var skills=new MarketSkillLevels(Broker:2,Accounting:3);
        var discounted=MarketRules.Context(skills,true,2,3,factionWarfareUpgradeLevel:2,stationId:60008494);
        var standard=MarketRules.Context(skills,true,2,3,factionWarfareUpgradeLevel:2,stationId:60000001);

        Assert.Equal(0.0084,discounted.BrokerCommissionRate,10);
        Assert.Equal(0.018,standard.BrokerCommissionRate,10);
        Assert.Equal(standard.Limits.TransactionTaxRate/2,discounted.Limits.TransactionTaxRate,10);
        Assert.Equal(840,MarketRules.BrokerFee(discounted,null,100000).Amount);
        Assert.Equal(210,MarketRules.BrokerFee(discounted,100000,50000).Amount);
        Assert.Equal(2512.5,MarketRules.SalesTax(discounted,100000));
    }

    [Fact]
    public void Only_the_references_durations_and_ranges_are_accepted()
    {
        Assert.Equal(new[] { 0, 1, 3, 7, 14, 30, 90 }, Enumerable.Range(-2, 95).Where(MarketRules.IsAllowedDuration));
        Assert.Equal(new[] { -1, 0, 1, 2, 3, 4, 5, 10, 20, 30, 40 }, Enumerable.Range(-2, 45).Where(MarketRules.IsAllowedBuyRange));
        Assert.True(MarketRules.IsAllowedBuyRange(32767));
        Assert.False(MarketRules.IsAllowedBuyRange(32766));
    }

    [Fact]
    public void Rounding_uses_the_reference_half_toward_positive_infinity_rule()
    {
        Assert.Equal(1.13, MarketRules.RoundIsk(1.125));
        Assert.Equal(-1.12, MarketRules.RoundIsk(-1.125));
        Assert.Equal(0, MarketRules.RoundIsk(double.NaN));
        Assert.Equal(0, MarketRules.RoundIsk(double.PositiveInfinity));
    }

    [Fact]
    public void Prices_have_at_most_four_significant_figures_and_two_decimals()
    {
        // The client's ticks.is_tick (marketutil/ticks.py): 1234.00 is a tick; 1234.50 (five figures) and 1.005 (three decimals) are not.
        foreach (var price in new[] { 1m, 0.01m, 0.12m, 123.4m, 100m, 1234m, 12340m, 9999m })
            Assert.True(MarketRules.IsTick(price), price.ToString());
        foreach (var price in new[] { 0m, -1m, 1234.5m, 12345m, 9999.9m, 1.005m, 0.001m, 1234.56m })
            Assert.False(MarketRules.IsTick(price), price.ToString());
    }
}
