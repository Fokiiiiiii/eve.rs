using System.Net;
using Eve.Data;
using Npgsql;

namespace Eve.Wallet.Tests;

/// <summary>Skips a test, loudly, when there is no PostgreSQL to test against (see tools/dev/pg18.sh).</summary>
public sealed class LpStorePgFactAttribute : FactAttribute
{
    public LpStorePgFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("EVE_PG_URL") is null) Skip = "EVE_PG_URL is not set (see tools/dev/pg18.sh)";
    }
}

/// <summary>The loyalty store's offers: the ESI route parsed (a fake handler answers it), the table replaced atomically, and the daily cache policy.</summary>
public class LpStoreOffersTests
{
    private const long Corporation = 1000125;
    private static readonly DateTimeOffset Start = new(2026, 10, 11, 12, 0, 0, TimeSpan.Zero);

    private const string Sample = """
    [
      { "offer_id": 20001, "type_id": 1234, "quantity": 1, "lp_cost": 5000, "isk_cost": 100000, "ak_cost": 3,
        "required_items": [ { "type_id": 34, "quantity": 10 }, { "type_id": 35, "quantity": 2 } ] },
      { "offer_id": 20002, "type_id": 5678, "quantity": 5, "lp_cost": 900, "isk_cost": 0,
        "required_items": [] }
    ]
    """;

    private sealed class Handler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];
        public HttpStatusCode Status { get; set; } = status;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(body) });
        }
    }

    private static EsiLpStoreOffers Esi(Handler handler) => new(new HttpClient(handler), EsiLpStoreOffers.DefaultBase);

    private static LpStoreOffer Offer(long offerId, long typeId) => new(Corporation, offerId, typeId, 1, 500, 0, 0,
        [new LpStoreRequirement(34, 4)]);

    [Fact]
    public async Task The_esi_route_is_parsed_into_offers_with_their_required_items()
    {
        var handler = new Handler(HttpStatusCode.OK, Sample);

        var offers = await Esi(handler).FetchAsync(Corporation);

        Assert.Equal("https://esi.evetech.net/latest/loyalty/stores/1000125/offers/?datasource=tranquility", handler.Requests.Single().ToString());
        Assert.Equal(2, offers.Count);
        Assert.Equal((20001L, 1234L, 1L, 5000L, 100000L, 3L), (offers[0].OfferId, offers[0].TypeId, offers[0].Quantity, offers[0].LpCost, offers[0].IskCost, offers[0].AkCost));
        Assert.Equal(new[] { new LpStoreRequirement(34, 10), new LpStoreRequirement(35, 2) }, offers[0].RequiredItems);
        Assert.Equal((20002L, 5678L, 5L, 900L), (offers[1].OfferId, offers[1].TypeId, offers[1].Quantity, offers[1].LpCost));
        Assert.Empty(offers[1].RequiredItems);
    }

    [Fact]
    public async Task An_offer_without_an_id_or_a_type_is_refused_so_nothing_half_read_is_stored()
    {
        var handler = new Handler(HttpStatusCode.OK, """[ { "type_id": 1234, "quantity": 1, "lp_cost": 5, "isk_cost": 0 } ]""");

        await Assert.ThrowsAsync<FormatException>(() => Esi(handler).FetchAsync(Corporation));
    }

    [LpStorePgFact]
    public async Task Replacing_a_corporations_offers_keeps_only_the_new_ones_and_records_the_fetch_time()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        var schema = "lps_" + Guid.NewGuid().ToString("N")[..12];
        try
        {
            await PgWalletStore.MigrateAsync(source, schema);
            var store = new LpStoreOfferStore(source, schema);

            await store.ReplaceAsync(Corporation, [Offer(1, 100), Offer(2, 200)], Start);
            await store.ReplaceAsync(Corporation, [Offer(3, 300)], Start.AddHours(2));
            await store.ReplaceAsync(Corporation + 1, [new LpStoreOffer(Corporation + 1, 9, 9, 1, 1, 1, 0, [])], Start);

            var read = await store.ReadAsync(Corporation);
            Assert.Equal([3L], read.Offers.Select(offer => offer.OfferId));
            Assert.Equal(new LpStoreRequirement(34, 4), read.Offers.Single().RequiredItems.Single());
            Assert.Equal(Start.AddHours(2), read.FetchedAt);
            Assert.Equal([9L], (await store.ReadAsync(Corporation + 1)).Offers.Select(offer => offer.OfferId));
            Assert.Null((await store.ReadAsync(Corporation + 2)).FetchedAt);
        }
        finally
        {
            await using var drop = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }

    [LpStorePgFact]
    public async Task An_empty_catalog_is_cacheable_only_after_a_successful_fetch()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        var schema = "lps_" + Guid.NewGuid().ToString("N")[..12];
        try
        {
            await PgWalletStore.MigrateAsync(source, schema);
            var store = new LpStoreOfferStore(source, schema);
            var handler = new Handler(HttpStatusCode.ServiceUnavailable, "[]");
            var now = Start;
            var cache = new LpStoreOfferCache(store, Esi(handler), () => now);

            await Assert.ThrowsAsync<LpStoreCatalogUnavailableException>(() => cache.GetAsync(Corporation));
            Assert.Null((await store.ReadAsync(Corporation)).FetchedAt);
            handler.Status = HttpStatusCode.OK;
            Assert.Empty(await cache.GetAsync(Corporation));
            Assert.Equal(Start, (await store.ReadAsync(Corporation)).FetchedAt);

            now = Start.AddDays(1);
            handler.Status = HttpStatusCode.ServiceUnavailable;
            Assert.Empty(await cache.GetAsync(Corporation));
            Assert.Equal(3, handler.Requests.Count);
            Assert.Equal(Start, (await store.ReadAsync(Corporation)).FetchedAt);
        }
        finally
        {
            await using var drop = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }

    [LpStorePgFact]
    public async Task Catalog_replacement_inserts_each_table_in_one_statement_and_rolls_back_on_a_bad_requirement()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        var schema = "lps_" + Guid.NewGuid().ToString("N")[..12];
        try
        {
            await PgWalletStore.MigrateAsync(source, schema);
            await using (var audit = source.CreateCommand($"""
                CREATE TABLE {schema}.insert_audit (table_name text);
                CREATE FUNCTION {schema}.count_insert() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    INSERT INTO {schema}.insert_audit VALUES (TG_TABLE_NAME);
                    RETURN NULL;
                END;
                $$;
                CREATE TRIGGER count_offer_insert AFTER INSERT ON {schema}.lp_store_offers
                    FOR EACH STATEMENT EXECUTE FUNCTION {schema}.count_insert();
                CREATE TRIGGER count_requirement_insert AFTER INSERT ON {schema}.lp_store_offer_requirements
                    FOR EACH STATEMENT EXECUTE FUNCTION {schema}.count_insert();
                """))
                await audit.ExecuteNonQueryAsync();

            var store = new LpStoreOfferStore(source, schema);
            await store.ReplaceAsync(Corporation,
                [Offer(1, 100), Offer(2, 200) with { RequiredItems = [new(34, 2), new(35, 1)] }], Start);
            await Assert.ThrowsAsync<PostgresException>(() => store.ReplaceAsync(Corporation,
                [Offer(3, 300) with { RequiredItems = [new(34, 0)] }], Start.AddHours(1)));

            var read = await store.ReadAsync(Corporation);
            Assert.Equal(Start, read.FetchedAt);
            Assert.Equal([1L, 2L], read.Offers.Select(offer => offer.OfferId));
            Assert.Equal([new LpStoreRequirement(34, 2), new LpStoreRequirement(35, 1)], read.Offers[1].RequiredItems);
            await using var count = source.CreateCommand($"SELECT count(*) FROM {schema}.insert_audit");
            Assert.Equal(2L, Assert.IsType<long>(await count.ExecuteScalarAsync()));
        }
        finally
        {
            await using var drop = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }

    [LpStorePgFact]
    public async Task Purchase_lookup_reads_only_the_requested_offer_and_its_materials()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        var schema = "lps_" + Guid.NewGuid().ToString("N")[..12];
        try
        {
            await PgWalletStore.MigrateAsync(source, schema);
            var store = new LpStoreOfferStore(source, schema);
            await store.ReplaceAsync(Corporation, [Offer(1, 100), Offer(2, 200)], Start);
            await store.ReplaceAsync(Corporation + 1, [Offer(1, 300) with { CorporationId = Corporation + 1 }], Start);
            // Make reading the unrelated offer or its materials fail, even if the caller later discards them.
            foreach (var table in new[] { "lp_store_offers", "lp_store_offer_requirements" })
            {
                var extra = table == "lp_store_offers" ? ", lp_cost, isk_cost, ak_cost" : "";
                await using var probe = source.CreateCommand($"""
                    ALTER TABLE {schema}.{table} RENAME TO {table}_base;
                    CREATE VIEW {schema}.{table} AS SELECT corporation_id, offer_id, type_id,
                        quantity / CASE WHEN offer_id = 2 THEN 0 ELSE 1 END AS quantity {extra} FROM {schema}.{table}_base
                    """);
                await probe.ExecuteNonQueryAsync();
            }
            var handler = new Handler(HttpStatusCode.OK, Sample);
            var cache = new LpStoreOfferCache(store, Esi(handler), () => Start);
            var selected = Assert.IsType<LpStoreOffer>(await cache.GetOfferAsync(Corporation, 1));
            Assert.Equal(100L, selected.TypeId);
            Assert.Equal(new LpStoreRequirement(34, 4), Assert.Single(selected.RequiredItems));
            Assert.Equal(300L, (await cache.GetOfferAsync(Corporation + 1, 1))!.TypeId);
            Assert.Null(await cache.GetOfferAsync(Corporation, 7));
            Assert.Empty(handler.Requests);
        }
        finally
        {
            await using var drop = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }

    private sealed class BlockingHandler : HttpMessageHandler
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Requests;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            if (request.RequestUri!.AbsolutePath.Contains($"/{Corporation}/", StringComparison.Ordinal))
            {
                Started.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Sample) };
        }
    }

    [LpStorePgFact]
    public async Task Listing_and_purchase_share_a_refresh_without_blocking_another_store()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        var schema = "lps_" + Guid.NewGuid().ToString("N")[..12];
        var handler = new BlockingHandler();
        using var http = new HttpClient(handler);
        try
        {
            await PgWalletStore.MigrateAsync(source, schema);
            var cache = new LpStoreOfferCache(new LpStoreOfferStore(source, schema), new EsiLpStoreOffers(http, EsiLpStoreOffers.DefaultBase), () => Start);
            var listing = cache.GetAsync(Corporation);
            await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var purchase = cache.GetOfferAsync(Corporation, 20001);
            using var cancelled = new CancellationTokenSource();
            var abandoned = cache.GetAsync(Corporation, cancelled.Token);
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
            Assert.Equal(2, (await cache.GetAsync(Corporation + 1).WaitAsync(TimeSpan.FromSeconds(10))).Count);
            handler.Release.SetResult();
            Assert.Equal(2, (await listing).Count);
            Assert.Equal(20001L, (await purchase)!.OfferId);
            Assert.Equal(2, handler.Requests);
        }
        finally
        {
            handler.Release.TrySetResult();
            await using var drop = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }

    [LpStorePgFact]
    public async Task The_cache_refreshes_once_a_day_and_answers_what_it_holds_when_the_refresh_fails_or_is_switched_off()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        var schema = "lps_" + Guid.NewGuid().ToString("N")[..12];
        try
        {
            await PgWalletStore.MigrateAsync(source, schema);
            var store = new LpStoreOfferStore(source, schema);
            var now = Start;
            var log = new List<string>();
            var handler = new Handler(HttpStatusCode.OK, Sample);
            var cache = new LpStoreOfferCache(store, Esi(handler), () => now, log.Add);

            var first = await cache.GetAsync(Corporation);
            now = Start.AddHours(23);
            var within = await cache.GetAsync(Corporation);
            Assert.Equal(2, first.Count);
            Assert.Equal(2, within.Count);
            Assert.Single(handler.Requests);

            now = Start.AddDays(1);
            var failing = new LpStoreOfferCache(store, Esi(new Handler(HttpStatusCode.InternalServerError, "")), () => now, log.Add);
            var kept = await failing.GetAsync(Corporation);
            Assert.Equal(2, kept.Count);
            Assert.Single(log);

            var off = new LpStoreOfferCache(store, null, () => now, log.Add);
            Assert.Equal(2, (await off.GetAsync(Corporation)).Count);
            Assert.Empty(await off.GetAsync(Corporation + 7));
        }
        finally
        {
            await using var drop = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }
}
