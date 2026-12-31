using Eve.Services.Station;

namespace Eve.Services.Station.Tests;

public sealed class ReprocessingRulesTests
{
    [Fact]
    public void Random_quantity_quote_uses_expected_value_and_rolls_each_portion_only_for_delivery()
    {
        using var row = System.Text.Json.JsonDocument.Parse("""
            {"randomizedMaterials":[{"materialTypeID":2,"quantityMin":7,"quantityMax":12}]}
            """);
        var output = Assert.IsType<ReprocessingRules.RangedMaterial>(SdeReprocessingData.ReadRangedOutput(row.RootElement));
        var quote = ReprocessingRules.Build(1, 1, 350, 100, 0.5m, 0.1, [], new Dictionary<int, double> { [2] = 10 }, output);
        Assert.Empty(quote.Recoverables);
        Assert.Equal(50, quote.LeftOvers);
        Assert.Equal(13.5, quote.TotalIskCost);
        var expected = new Random(42);
        var total = Enumerable.Range(0, 3).Sum(_ => expected.NextInt64(7, 13));
        Assert.Equal(total / 2, quote.RangedOutput!.Yield(quote.Portions, quote.Efficiency, new Random(42)));
    }

    [Theory]
    [InlineData(0.0, 0.05)]
    // the reference rounds the reduced rate to two decimals (round2 in reprocessingRuntime.js): 2.5% becomes 3%
    [InlineData(3.335, 0.03)]
    [InlineData(6.67, 0.0)]
    [InlineData(9.0, 0.0)]
    public void The_station_tax_falls_from_five_percent_to_zero_at_standing_6_67(double standing, double expected)
    {
        Assert.Equal(expected, ReprocessingRules.StationTax(0.05, standing), 6);
    }

    [Fact]
    public void The_efficiency_multiplies_the_station_by_the_skills_and_never_exceeds_one()
    {
        Assert.Equal(0.5m, ReprocessingRules.Efficiency(0.5m, 1.0m));
        Assert.Equal(0.5m * 1.15m * 1.10m * 1.10m, ReprocessingRules.Efficiency(0.5m, 1.15m * 1.10m * 1.10m));
        Assert.Equal(1.0m, ReprocessingRules.Efficiency(0.5m, 3.0m));
    }

    [Theory]
    [InlineData(60000001, 60000001, true)]
    [InlineData(60000001, 60000002, false)]
    [InlineData(0, 60000002, true)]
    public void A_reprocess_call_is_scoped_to_its_source_location(long requestedLocation, long actualLocation, bool expected)
    {
        Assert.Equal(expected, ReprocessingRules.MatchesSourceLocation(requestedLocation, actualLocation));
    }

    [Theory]
    [InlineData(5, 3.0, 1.15)]
    [InlineData(0, 3.0, 1.0)]
    [InlineData(4, 2.0, 1.08)]
    public void A_skill_gives_its_percentage_per_level(int level, double percentage, double expected)
    {
        Assert.Equal((decimal)expected, ReprocessingRules.SkillMultiplier(level, percentage));
    }

    [Fact]
    public void A_stack_yields_whole_portions_and_keeps_the_leftovers()
    {
        var materials = new[] { new ReprocessingRules.Material(34, 415), new ReprocessingRules.Material(35, 83) };
        var quote = ReprocessingRules.Build(7, 1230, stackQuantity: 250, portionSize: 100, efficiency: 0.5m, taxRate: 0.05,
            materials, new Dictionary<int, double> { [34] = 5.0, [35] = 10.0 });

        Assert.Equal(200, quote.QuantityToProcess);
        Assert.Equal(50, quote.LeftOvers);
        Assert.Equal(2, quote.Portions);
        // per portion 415 and 83; two portions give 830 and 166; at 50% the yield is 415 and 83
        Assert.Equal(new long[] { 415, 83 }, quote.Recoverables.Select(r => r.Client).ToArray());
        Assert.Equal(new long[] { 415, 83 }, quote.Recoverables.Select(r => r.Unrecoverable).ToArray());
    }

    [Fact]
    public void Each_yield_is_rounded_down_after_the_efficiency_and_the_tax_is_charged_on_it()
    {
        // The mathematical yield is exactly 115 units.
        var quote = ReprocessingRules.Build(1, 1, stackQuantity: 200, portionSize: 1, efficiency: 0.575m, taxRate: 0.05,
            [new ReprocessingRules.Material(34, 1)], new Dictionary<int, double> { [34] = 4.0 });

        var yield = quote.Recoverables.Single();
        Assert.Equal(115, yield.Client);
        Assert.Equal(200 - 115, yield.Unrecoverable);
        Assert.Equal(23.00, yield.IskCost);
        Assert.Equal(yield.IskCost, quote.TotalIskCost);
    }

    [Fact]
    public void Recycling_tax_applies_the_rate_to_recovered_units_before_multiplying_by_price()
    {
        // One Veldspar batch yields 400 * 0.50 * 1.15 = 230 Tritanium.
        var quote = ReprocessingRules.Build(1, 1230, stackQuantity: 100, portionSize: 100, efficiency: 0.575m,
            taxRate: 0.05, [new ReprocessingRules.Material(34, 400)], new Dictionary<int, double> { [34] = 0.11 });

        Assert.Equal(230, Assert.Single(quote.Recoverables).Client);
        // 0.11 * (230 * 0.05) lies below the half-cent in the client's double arithmetic.
        Assert.Equal(1.26, quote.Recoverables[0].IskCost);
        Assert.Equal(1.26, quote.TotalIskCost);
    }

    [Fact]
    public void Combined_yield_bonuses_floor_large_outputs_at_the_exact_whole_unit_boundary()
    {
        var efficiency = ReprocessingRules.Efficiency(0.5m,
            ReprocessingRules.SkillMultiplier(5, 3) * ReprocessingRules.SkillMultiplier(3, 2)
            * ReprocessingRules.SkillMultiplier(4, 2) * 1.02m);
        long Yield(decimal yield) => Assert.Single(
            ReprocessingRules.Build(1, 1, 1_000_000, 1, yield, 0, [new(34, 40)], new Dictionary<int, double>()).Recoverables).Client;

        const decimal step = 0.00000000000000001m;
        Assert.Equal(0.6714252m, efficiency);
        Assert.Equal(26_857_007, Yield(efficiency - step));
        Assert.Equal(26_857_008, Yield(efficiency));
        Assert.Equal(26_857_008, Yield(efficiency + step));
    }

    [Fact]
    public void A_stack_smaller_than_one_portion_yields_nothing()
    {
        var quote = ReprocessingRules.Build(1, 1, stackQuantity: 40, portionSize: 100, efficiency: 0.5m, taxRate: 0.05,
            [new ReprocessingRules.Material(34, 415)], new Dictionary<int, double>());

        Assert.Equal(0, quote.Portions);
        Assert.Equal(0, quote.QuantityToProcess);
        Assert.Equal(40, quote.LeftOvers);
        Assert.Empty(quote.Recoverables);
        Assert.Equal(0.0, quote.TotalIskCost);
    }

    [Fact]
    public void A_material_without_a_price_is_taxed_at_zero()
    {
        var quote = ReprocessingRules.Build(1, 1, stackQuantity: 100, portionSize: 1, efficiency: 1.0m, taxRate: 0.05,
            [new ReprocessingRules.Material(34, 1)], new Dictionary<int, double>());

        Assert.Equal(100, quote.Recoverables.Single().Client);
        Assert.Equal(0.0, quote.TotalIskCost);
    }

    [Fact]
    public void A_stack_is_split_into_aligned_chunks_that_add_up_to_the_stack()
    {
        // every unit yields one Tritanium at efficiency 1: a chunk is safe while it yields at most 2^31 - 1
        var chunks = ReprocessingRules.SplitChunks(3_000_000_000, 100,
            q => ReprocessingRules.IsClientSafe(ReprocessingRules.Build(1, 1, q, 100, 1.0m, 0, [new ReprocessingRules.Material(34, 100)], new Dictionary<int, double>())));

        Assert.NotNull(chunks);
        Assert.Equal(3_000_000_000L, chunks!.Sum());
        Assert.All(chunks.Take(chunks.Count - 1), c => Assert.Equal(0L, c % 100));
        Assert.True(chunks[0] <= ReprocessingRules.ClientInventoryStackLimit);
    }

    [Fact]
    public void The_root_of_a_split_keeps_the_leftovers_of_the_stack()
    {
        var chunks = ReprocessingRules.SplitChunks(3_000_000_037, 100,
            q => ReprocessingRules.IsClientSafe(ReprocessingRules.Build(1, 1, q, 100, 1.0m, 0, [new ReprocessingRules.Material(34, 100)], new Dictionary<int, double>())));

        Assert.NotNull(chunks);
        Assert.Equal(3_000_000_037L, chunks!.Sum());
        Assert.Equal(37L, chunks[0] % 100);
    }

    [Fact]
    public void A_stack_with_no_safe_quantity_has_no_split()
    {
        Assert.Null(ReprocessingRules.SplitChunks(100, 1, _ => false));
    }

    [Fact]
    public void The_sum_of_quotes_adds_the_yields_and_the_taxes_of_the_chunks()
    {
        var one = ReprocessingRules.Build(7, 1, 100, 100, 0.5m, 0.05, [new ReprocessingRules.Material(34, 415)], new Dictionary<int, double> { [34] = 5.0 });
        var total = ReprocessingRules.Sum(7, 1, [one, one]);

        Assert.Equal(200, total.QuantityToProcess);
        Assert.Equal(2 * one.TotalIskCost, total.TotalIskCost, 6);
        Assert.Equal(2 * one.Recoverables.Single().Client, total.Recoverables.Single().Client);
    }
}
