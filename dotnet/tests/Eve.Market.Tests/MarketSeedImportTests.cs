using System.Net;
using System.Security.Cryptography;

namespace Eve.Market.Tests;

/// <summary>
/// The import path of the host's first start (CorporationComposition.MarketSeed, M9): the ESI capture writes an artifact, the artifact is
/// read back, its orders are streamed into the store as v4 seeds, and the book serves them. The orders of an unknown type and of a station
/// the SDE does not list, or of a player with the V24 maximum 90-day duration are not imported.
/// </summary>
public class MarketSeedImportTests
{
    private static readonly DateTimeOffset LastModified = new(2025,9,30,12,0,0,TimeSpan.Zero);

    [PgFact]
    public async Task Reimport_preserves_all_local_fills_after_a_smaller_snapshot_exhausts_the_order()
    {
        await using var r = await TradeRig.Create();
        var buyer = await r.Actor();
        var seed = new MarketNpcSeed("reimport-ask", 34, false, 10, 100, -1, MarketLocation.From(r.Station), r.Now);
        Task<long> Import(long remaining, string fingerprint) => r.Book.SeedNpcV4Async(
            Rows(seed with { VolumeRemaining = remaining }), fingerprint, 3396210, r.Now, () => r.Now);
        Task<MarketBook> Book() => r.Book.BookAsync(r.Station.RegionId, 34, r.Now);

        await Import(100, "initial");
        var id = Assert.Single((await Book()).Asks).Id;
        Assert.Equal(60, (await r.Trading.PlaceAsync(r.Buy(buyer, 10, 60), "local-purchase")).FilledQuantity);
        using var preview = System.Text.Json.JsonDocument.Parse(await r.Book.PreviewSeedV4Async(
            Rows(seed with { VolumeRemaining = 20, Price = 12 })));
        Assert.Equal(1, preview.RootElement.GetProperty("update").GetInt32());
        var change = Assert.Single(preview.RootElement.GetProperty("sample").EnumerateArray());
        Assert.Equal(0, change.GetProperty("new_volume").GetInt64());
        Assert.Equal(12m, change.GetProperty("new_price").GetDecimal());
        Assert.Equal(40, Assert.Single((await Book()).Asks).VolumeRemaining);
        await Import(20, "small");
        Assert.Empty((await Book()).Asks);
        await Import(100, "larger");

        var order = Assert.Single((await Book()).Asks);
        Assert.Equal(id, order.Id);
        Assert.Equal(40, order.VolumeRemaining);

        static async IAsyncEnumerable<MarketNpcSeed> Rows(MarketNpcSeed row)
        {
            await Task.CompletedTask;
            yield return row;
        }
    }

    [PgFact]
    public async Task A_captured_artifact_imports_the_sde_npc_station_orders_and_the_book_serves_them()
    {
        await using var r = await TradeRig.Create();
        var station = r.Station;
        using var handler = new FakeHandler((_, _) => Task.FromResult(Response(
            $"[{Order(1, 34, station.Id, false, 12.50m, 365)},{Order(2, 34, station.Id, true, 10.25m, 365)},{Order(3, 999, station.Id, true, 1m, 365)},{Order(4, 34, 1000000000001, true, 1m, 365)},{Order(5, 34, station.Id, false, 11.50m, 90)}]",
            1,LastModified,DateTimeOffset.UtcNow.AddMinutes(5),"\"import-1\"")));
        using var client = new HttpClient(handler);
        await using var artifact = new MemoryStream();
        var captured = await MarketSeedV4.CaptureAsync(client,artifact,[station.RegionId],new HashSet<long> { 34 },
            new HashSet<long> { station.Id },3396210,DateTimeOffset.FromUnixTimeMilliseconds(1_800_000_000_000));
        Assert.Equal(2,captured.RetainedOrderCount);

        var fingerprint = Convert.ToHexString(SHA256.HashData(artifact.ToArray())).ToLowerInvariant();
        artifact.Position = 0;
        var snapshot = MarketSeedV4.Read(artifact);
        var imported = await r.Book.SeedNpcV4Async(MarketSeedV4.ToSeedsAsync(snapshot.Orders,r.Stations),fingerprint,3396210,
            captured.CapturedAtUtc.ToUnixTimeMilliseconds(),() => r.Now);
        Assert.Equal(2L,imported);
        Assert.Equal(captured.RetainedOrderCount,(await snapshot.Completion).RetainedOrderCount);
        Assert.True(await r.Book.HasSeedV4Async(3396210)); // the host's first-start gate: a second start does not capture again

        var book = await r.Book.BookAsync(station.RegionId,34,r.Now);
        Assert.Equal(12.50m,Assert.Single(book.Asks).Price);
        Assert.Equal(10.25m,Assert.Single(book.Bids).Price);
        Assert.Empty((await r.Book.BookAsync(station.RegionId,999,r.Now)).Asks);
    }

    private static string Order(long id,long type,long location,bool buy,decimal price,long duration) =>
        $"{{\"order_id\":{id},\"type_id\":{type},\"location_id\":{location},\"system_id\":30000142,\"is_buy_order\":{buy.ToString().ToLowerInvariant()},\"price\":{price.ToString(System.Globalization.CultureInfo.InvariantCulture)},\"volume_total\":1000,\"volume_remain\":800,\"min_volume\":1,\"range\":\"4\",\"issued\":\"2025-09-30T12:00:00Z\",\"duration\":{duration}}}";

    private static HttpResponseMessage Response(string json,int pages,DateTimeOffset modified,DateTimeOffset expires,string etag)
    {
        var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent(json,System.Text.Encoding.UTF8,"application/json")
        };
        response.Headers.TryAddWithoutValidation("X-Pages",pages.ToString(System.Globalization.CultureInfo.InvariantCulture));
        response.Headers.TryAddWithoutValidation("ETag",etag);
        response.Content.Headers.LastModified = modified;
        response.Content.Headers.Expires = expires;
        return response;
    }

    private static string? Query(Uri uri,string name)
    {
        var pair = uri.Query.TrimStart('?').Split('&').Select(part => part.Split('=',2))
            .FirstOrDefault(parts => parts.Length == 2 && parts[0] == name);
        return pair is null ? null : Uri.UnescapeDataString(pair[1]);
    }

    private sealed class FakeHandler(Func<HttpRequestMessage,CancellationToken,Task<HttpResponseMessage>> reply) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.ToString());
            return reply(request,cancellationToken);
        }
    }
}
