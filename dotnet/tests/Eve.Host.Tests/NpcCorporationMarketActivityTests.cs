using System.Text.Json;
using Eve.Data;
using Eve.Market;
using Eve.Marshal;
using Eve.Services;
using Npgsql;

namespace Eve.Host.Tests;

public sealed class NpcCorporationMarketActivityTests
{
    private const long Issued = 1_700_000_000_000;
    private static readonly MarketLocation Station = new(60_000_001, 30_000_142, 20_000_142, 10_000_002);

    [Fact]
    public void Static_trade_sides_and_seed_quotes_produce_the_client_market_fields()
    {
        using var corporation = JsonDocument.Parse("""
            {"corporationTrades":[{"_key":34,"_value":0.5},{"_key":35,"_value":-0.4},{"_key":36,"_value":0.1}]}
            """);
        var supply = new MarketOrder(1, 34, false, 12.5m, 18, 20, 1, 0, Station, Issued, 365, true);
        var demand = new MarketOrder(2, 35, true, 9m, 7, 10, 1, 0, Station, Issued, 365, true);
        var result = NpcCorporationMarketActivity.Build(corporation.RootElement,
            [supply, supply with { Bid = true }, demand, demand with { Bid = false }]);

        Assert.Equal(2, result.Items.Count);
        Assert.Equal(new PyInt(34), Field(result.Items[0], "typeID"));
        Assert.Equal(new PyReal(12.5), Field(result.Items[0], "sellPrice"));
        Assert.Equal(new PyInt(18), Field(result.Items[0], "sellQuantity"));
        Assert.Equal(new PyLong(Py.FileTimeFromUnixMs(Issued)), Field(result.Items[0], "sellDate"));
        Assert.Equal(new PyInt(60_000_001), Field(result.Items[0], "sellStationID"));
        Assert.Same(PyNone.Instance, Field(result.Items[0], "buyPrice"));
        Assert.Equal(new PyInt(35), Field(result.Items[1], "typeID"));
        Assert.Equal(new PyReal(9), Field(result.Items[1], "buyPrice"));
        Assert.Same(PyNone.Instance, Field(result.Items[1], "sellPrice"));
        Assert.Empty(NpcCorporationMarketActivity.Build(corporation.RootElement, []).Items);
    }

    [PgFact]
    public async Task Seeded_station_quotes_read_only_available_orders_from_the_requested_stations()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        var schema = "npc_market_" + Guid.NewGuid().ToString("N");
        try
        {
            await MarketStore.MigrateAsync(source, schema);
            var store = new MarketStore(source, schema);
            await store.SeedNpcAsync(
            [
                new("ask", 34, false, 12.5m, 10, 0, Station, Issued),
                new("ask-worse", 34, false, 14m, 10, 0, Station, Issued),
                new("bid", 34, true, 8m, 10, 0, Station, Issued),
                new("sold-out", 35, false, 1m, 10, 0, Station, Issued, VolumeRemaining: 0),
                new("other-station", 36, false, 1m, 10, 0, Station with { StationId = Station.StationId + 1 }, Issued),
            ]);
            var quotes = await store.ReadNpcStationQuotesAsync([Station.StationId], CancellationToken.None);
            Assert.Equal(2, quotes.Count);
            Assert.Equal(12.5m, Assert.Single(quotes, order => !order.Bid).Price);
            Assert.Equal(8m, Assert.Single(quotes, order => order.Bid).Price);
        }
        finally
        {
            await using var connection = await source.OpenConnectionAsync();
            await using var command = new NpgsqlCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE", connection);
            await command.ExecuteNonQueryAsync();
        }
    }

    private static PyValue Field(PyValue row, string name)
    {
        var fields = Assert.IsType<PyDict>(Assert.IsType<PyObject>(row).Args);
        return Assert.Single(fields.Entries, entry => entry.Key == new PyStr(name)).Value;
    }
}
