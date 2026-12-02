using System.Text.Json;
using Eve.Data;
using Eve.Sde;
using Npgsql;

namespace Eve.Host.Tests;

public sealed class ShipSkinrCatalogDataTests
{
    [Fact]
    public async Task Startup_compares_the_simulation_metadata_to_the_database_build()
    {
        using var selected = new StringReader("""{"_key":"sde","buildNumber":100}""");
        using var newer = new StringReader("""{"_key":"sde","buildNumber":200}""");

        await HostComposition.VerifySimulationSdeBuildAsync(100, selected);
        var mismatch = await Assert.ThrowsAsync<InvalidOperationException>(
            () => HostComposition.VerifySimulationSdeBuildAsync(100, newer));
        Assert.Contains("build 200 does not match the database build 100", mismatch.Message);
    }

    [Fact]
    public void Keyed_maps_read_official_sde_jsonl_value_arrays()
    {
        using var pointValues = JsonDocument.Parse(
            "[{\"_key\":1,\"_value\":25},{\"_key\":2,\"_value\":50}]");

        var actual = ShipSkinrCatalog.ReadKeyedIntMap(pointValues.RootElement);

        Assert.Equal(new[] { (1, 25), (2, 50) },
            actual.OrderBy(pair => pair.Key).Select(pair => (pair.Key, pair.Value)));
    }

    [Fact]
    public void Slot_configurations_apply_ship_overrides_before_the_default()
    {
        var configurations = new[]
        {
            Row(5, "{\"allowAllShips\":true,\"config\":[1,2,3,4,5,6,7,8],\"priority\":3}"),
            Row(6, "{\"priority\":0,\"ships\":[100,200]}"),
            Row(7, "{\"priority\":1,\"config\":[1,3,4],\"ships\":[200,300]}"),
        };
        var groupByType = new Dictionary<int, int>
        {
            [100] = 10,
            [200] = 10,
            [300] = 10,
            [400] = 10,
            [500] = 20,
        };
        var categoryByGroup = new Dictionary<int, int>
        {
            [10] = 6,
            [20] = 1,
        };

        var actual = ShipSkinrCatalog.BuildSlotsByShipType(
            configurations, groupByType, categoryByGroup, shipCategoryId: 6);

        Assert.False(actual.ContainsKey(100));
        Assert.False(actual.ContainsKey(200));
        Assert.Equal(new[] { 1, 3, 4 }, actual[300].Order().ToArray());
        Assert.Equal(Enumerable.Range(1, 8), actual[400].Order());
        Assert.False(actual.ContainsKey(500));
    }

    [PgFact]
    public async Task The_type_projection_preserves_slots_and_keeps_explicit_inventory_types()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        var schema = $"skinr_types_{Guid.NewGuid():N}";
        await using var create = source.CreateCommand($$"""
            CREATE SCHEMA {{schema}};
            CREATE TABLE {{schema}}."types" (ord bigint GENERATED ALWAYS AS IDENTITY, key text, doc jsonb);
            INSERT INTO {{schema}}."types" (key, doc) VALUES
                ('100', '{"groupID":10}'), ('200', '{"groupId":"10"}'),
                ('300', '{"groupID":20}'), ('400', '{"groupID":20}'), ('500', '{"groupID":20}');
            """);
        await create.ExecuteNonQueryAsync();
        try
        {
            var projected = await new SdeReader(source, schema).ReadTypeGroupsAsync([10], [300, 400]);
            var configurations = new[]
            {
                Row(1, """{"priority":0,"ships":[100,300],"config":[1]}"""),
                Row(2, """{"priority":1,"allowAllShips":true,"config":[2]}"""),
            };
            var categories = new Dictionary<int, int> { [10] = 6, [20] = 1 };

            var slots = ShipSkinrCatalog.BuildSlotsByShipType(configurations, projected, categories, shipCategoryId: 6);

            Assert.Equal(new[] { 100, 200, 300, 400 }, projected.Keys.Order());
            Assert.Equal(20, projected[400]); // A binder or license still needs its group in inventory notifications.
            Assert.Equal(new[] { 100, 200, 300 }, slots.Keys.Order());
            Assert.Equal(1, Assert.Single(slots[100]));
            Assert.Equal(2, Assert.Single(slots[200]));
            Assert.Equal(1, Assert.Single(slots[300]));
        }
        finally
        {
            await using var drop = source.CreateCommand($"DROP SCHEMA {schema} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public void Unlimited_license_types_use_the_runtime_unlimited_sentinel()
    {
        using var associatedTypes = JsonDocument.Parse(
            """[{"typeID":9001,"licenseUsesGranted":-1},{"typeID":9002,"licenseUsesGranted":-2},{"typeID":9003,"licenseUsesGranted":3}]""");

        var actual = ShipSkinrCatalog.ReadLicenseUsesByType(associatedTypes.RootElement);

        Assert.Equal(0, actual[9001]);
        Assert.False(actual.ContainsKey(9002));
        Assert.Equal(3, actual[9003]);
    }

    private static SdeRow Row(long key, string json)
    {
        using var document = JsonDocument.Parse(json);
        return new SdeRow(key, document.RootElement.Clone());
    }
}
