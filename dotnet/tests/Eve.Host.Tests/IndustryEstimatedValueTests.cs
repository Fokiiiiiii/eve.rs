using System.Text.Json;
using Eve.Sde;
using Eve.Services.Core;

namespace Eve.Host.Tests;

public sealed class IndustryEstimatedValueTests
{
    [Fact]
    public async Task Pricing_reuses_the_root_and_batches_shared_and_nested_materials()
    {
        using var root = JsonDocument.Parse("""
            {"activities":{"manufacturing":{"materials":[{"typeID":11,"quantity":2},{"typeID":12,"quantity":3},{"typeID":13,"quantity":7}]}}}
            """);
        using var nested = JsonDocument.Parse("""
            {"activities":{"manufacturing":{"materials":[{"typeID":12,"quantity":4},{"typeID":14,"quantity":1},{"typeID":10,"quantity":1}]}}}
            """);
        var blueprintBatches = new List<long[]>();
        var priceBatches = new List<int[]>();

        var value = await PersistenceIndustryJobOperations.ReadEstimatedValueAsync(
            10, IndustryRules.Manufacturing, root.RootElement,
            (ids, _) =>
            {
                blueprintBatches.Add(ids.Order().ToArray());
                IReadOnlyList<SdeRow> rows = ids.Contains(11) ? [new SdeRow(11, nested.RootElement)] : [];
                return Task.FromResult(rows);
            },
            (ids, _) =>
            {
                priceBatches.Add(ids.Order().ToArray());
                IReadOnlyDictionary<int, double> prices = new Dictionary<int, double>
                    { [10] = 6, [11] = 200, [12] = 5, [14] = 8 };
                return Task.FromResult(prices);
            },
            CancellationToken.None);

        // The missing material is zero, and the cycle from 11 to 10 uses 10's adjusted price.
        Assert.Equal(83d, value);
        Assert.Collection(blueprintBatches,
            batch => Assert.Equal(new long[] { 11, 12, 13 }, batch),
            batch => Assert.Equal(new long[] { 14 }, batch));
        Assert.Equal(new[] { 10, 11, 12, 13, 14 }, Assert.Single(priceBatches));
    }
}
