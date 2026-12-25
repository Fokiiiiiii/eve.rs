using System.Net;
using System.Text;
using Eve.Data;
using Npgsql;

namespace Eve.Market.Tests;

/// <summary>The ESI system cost indices: the parse, the daily refresh, the offline switch, a failed fetch that keeps what is stored, and the store.</summary>
public sealed class IndustryCostIndexTests
{
    private sealed class FakeEsi : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _answer;
        private int _calls;

        public FakeEsi(Func<HttpRequestMessage, HttpResponseMessage> answer) =>
            _answer = (request, _) => Task.FromResult(answer(request));

        public FakeEsi(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer) => _answer = answer;

        public int Calls => Volatile.Read(ref _calls);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            return _answer(request, cancellationToken);
        }
    }

    private sealed class MemoryStore(IEnumerable<IndustryCostIndexRow>? rows = null, long? fetchedAt = null) : IIndustryCostIndexStore
    {
        private readonly object _gate = new();
        private readonly Dictionary<(long SystemId, int ActivityId), double> _rows = rows?.ToDictionary(
            row => (row.SolarSystemId, row.ActivityId), row => row.CostIndex) ?? [];
        private long? _fetchedAt = fetchedAt;
        private int _fetchedAtReads;

        public int FetchedAtReads => Volatile.Read(ref _fetchedAtReads);
        public Exception? ReplaceError { get; set; }

        public Task<double?> ReadAsync(long solarSystemId, int activityId, CancellationToken cancellationToken = default)
        {
            lock (_gate)
                return Task.FromResult(_rows.TryGetValue((solarSystemId, activityId), out var value) ? value : (double?)null);
        }

        public Task<IReadOnlyDictionary<long, double>> ReadActivityAsync(int activityId, CancellationToken cancellationToken = default)
        {
            lock (_gate)
                return Task.FromResult<IReadOnlyDictionary<long, double>>(_rows
                    .Where(row => row.Key.ActivityId == activityId)
                    .ToDictionary(row => row.Key.SystemId, row => row.Value));
        }

        public Task<long?> FetchedAtAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _fetchedAtReads);
            lock (_gate) return Task.FromResult(_fetchedAt);
        }

        public Task ReplaceAsync(IReadOnlyList<IndustryCostIndexRow> rows, long fetchedMs, CancellationToken cancellationToken = default)
        {
            if (ReplaceError is { } error) return Task.FromException(error);
            lock (_gate)
            {
                _rows.Clear();
                foreach (var row in rows) _rows[(row.SolarSystemId, row.ActivityId)] = row.CostIndex;
                _fetchedAt = fetchedMs;
            }
            return Task.CompletedTask;
        }
    }

    private static HttpClient Client(FakeEsi handler) => new(handler) { BaseAddress = EsiIndustrySystems.DefaultBase };

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private const string Systems = """
        [
          {"solar_system_id": 30000142, "cost_indices": [
            {"activity": "manufacturing", "cost_index": 0.0321},
            {"activity": "researching_time_efficiency", "cost_index": 0.0110},
            {"activity": "researching_material_efficiency", "cost_index": 0.0120},
            {"activity": "copying", "cost_index": 0.0130},
            {"activity": "invention", "cost_index": 0.0140},
            {"activity": "reaction", "cost_index": 0.0150},
            {"activity": "duplicating", "cost_index": 0.0900},
            {"activity": "manufacturing", "cost_index": 2.5}
          ]},
          {"solar_system_id": 30000144, "cost_indices": [
            {"activity": "manufacturing", "cost_index": 0.0400}
          ]}
        ]
        """;

    [Fact]
    public async Task The_cache_answers_from_storage_while_a_slow_first_refresh_is_running()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new FakeEsi((_, token) =>
        {
            started.TrySetResult();
            return response.Task.WaitAsync(token);
        });
        using var http = Client(handler);
        var store = new MemoryStore();
        Task<double?>? announcedIndex = null;
        await using var cache = new IndustryCostIndexCache(
            store, new EsiIndustrySystems(http, EsiIndustrySystems.DefaultBase), () => 1_900_000_000_000L,
            refreshed: () => announcedIndex = store.ReadAsync(30000142, 1));

        using var request = new CancellationTokenSource();
        var answer = cache.GetAsync(30000142, 1, request.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var answeredBeforeDownload = answer.IsCompleted;
        Assert.Null(announcedIndex);
        request.Cancel();
        response.SetResult(Json(Systems));
        var storedAnswer = await answer;
        await cache.WaitForRefreshAsync();

        Assert.True(answeredBeforeDownload, "A stale-index refresh must not hold the facility request open.");
        Assert.Null(storedAnswer);
        Assert.Equal(0.0321, await cache.GetAsync(30000142, 1));
        Assert.NotNull(announcedIndex);
        Assert.Equal(0.0321, await announcedIndex);
    }

    [Fact]
    public async Task Concurrent_cache_reads_start_only_one_refresh()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new FakeEsi((_, token) =>
        {
            started.TrySetResult();
            return response.Task.WaitAsync(token);
        });
        using var http = Client(handler);
        var store = new MemoryStore([new IndustryCostIndexRow(30000142, 1, 0.05)], fetchedAt: 1);
        await using var cache = new IndustryCostIndexCache(
            store, new EsiIndustrySystems(http, EsiIndustrySystems.DefaultBase), () => 1_900_000_000_000L);

        var results = await Task.WhenAll(cache.GetActivityAsync(1), cache.GetActivityAsync(1))
            .WaitAsync(TimeSpan.FromSeconds(5));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0.05, results[0][30000142]);
        Assert.Equal(results[0], results[1]);
        Assert.Equal(1, handler.Calls);

        response.SetResult(Json(Systems));
        await cache.WaitForRefreshAsync();
    }

    [Fact]
    public async Task A_failed_refresh_is_not_retried_before_the_retry_delay()
    {
        var clock = 1_900_000_000_000L;
        var handler = new FakeEsi(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        using var http = Client(handler);
        var store = new MemoryStore([new IndustryCostIndexRow(30000142, 1, 0.05)], fetchedAt: 1);
        var logged = new List<string>();
        await using var cache = new IndustryCostIndexCache(
            store, new EsiIndustrySystems(http, EsiIndustrySystems.DefaultBase), () => clock, logged.Add);

        Assert.Equal(0.05, await cache.GetAsync(30000142, 1));
        await cache.WaitForRefreshAsync();
        Assert.Single(logged);
        Assert.Equal(1, handler.Calls);
        Assert.Equal(TimeSpan.FromMinutes(15), cache.FailureRetryDelay);

        await cache.GetAsync(30000142, 1);
        await cache.WaitForRefreshAsync();
        clock += (long)cache.FailureRetryDelay.TotalMilliseconds - 1;
        await cache.GetAsync(30000142, 1);
        await cache.WaitForRefreshAsync();
        Assert.Equal(1, handler.Calls);

        clock++;
        await cache.GetAsync(30000142, 1);
        await cache.WaitForRefreshAsync();
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task The_cache_serves_new_values_after_a_refresh_and_reuses_the_fetched_time()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new FakeEsi((_, token) =>
        {
            started.TrySetResult();
            return response.Task.WaitAsync(token);
        });
        using var http = Client(handler);
        var store = new MemoryStore([new IndustryCostIndexRow(30000142, 1, 0.05)], fetchedAt: 1);
        await using var cache = new IndustryCostIndexCache(
            store, new EsiIndustrySystems(http, EsiIndustrySystems.DefaultBase), () => 1_900_000_000_000L);

        Assert.Equal(0.05, await cache.GetAsync(30000142, 1));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        response.SetResult(Json("""
            [{"solar_system_id":30000142,"cost_indices":[{"activity":"manufacturing","cost_index":0.07}]}]
            """));
        await cache.WaitForRefreshAsync();

        Assert.Equal(0.07, await cache.GetAsync(30000142, 1));
        Assert.Equal(0.07, await cache.GetAsync(30000142, 1));
        Assert.Equal(1, store.FetchedAtReads);
    }

    [Fact]
    public async Task Skip_seed_makes_no_refresh_call()
    {
        var handler = new FakeEsi(_ => Json(Systems));
        using var http = Client(handler);
        var esi = EsiIndustrySystems.ForSeed(http, "skip");
        var store = new MemoryStore([new IndustryCostIndexRow(30000142, 1, 0.05)], fetchedAt: 1);
        await using var cache = new IndustryCostIndexCache(store, esi, () => 1_900_000_000_000L);

        cache.StartRefreshIfStale();
        Assert.Equal(0.05, await cache.GetAsync(30000142, 1));
        await cache.WaitForRefreshAsync();

        Assert.Equal(0, handler.Calls);
        Assert.Equal(0, store.FetchedAtReads);
    }

    [Fact]
    public async Task Unexpected_store_errors_are_logged_and_do_not_escape_a_request()
    {
        var handler = new FakeEsi(_ => Json(Systems));
        using var http = Client(handler);
        var store = new MemoryStore([new IndustryCostIndexRow(30000142, 1, 0.05)], fetchedAt: 1)
        {
            ReplaceError = new InvalidOperationException("store write failed"),
        };
        var logged = new List<string>();
        await using var cache = new IndustryCostIndexCache(
            store, new EsiIndustrySystems(http, EsiIndustrySystems.DefaultBase), () => 1_900_000_000_000L, logged.Add);

        Assert.Equal(0.05, await cache.GetAsync(30000142, 1));
        await cache.WaitForRefreshAsync();

        Assert.Single(logged);
        Assert.Contains("store write failed", logged[0], StringComparison.Ordinal);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Disposing_the_cache_cancels_and_awaits_the_refresh()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new FakeEsi(async (_, token) =>
        {
            started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                throw new InvalidOperationException("The canceled request unexpectedly completed.");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                canceled.TrySetResult();
                throw;
            }
        });
        using var http = Client(handler);
        var store = new MemoryStore(fetchedAt: 1);
        await using var cache = new IndustryCostIndexCache(
            store, new EsiIndustrySystems(http, EsiIndustrySystems.DefaultBase), () => 1_900_000_000_000L);

        cache.StartRefreshIfStale();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cache.DisposeAsync();

        Assert.True(canceled.Task.IsCompleted);
        await cache.WaitForRefreshAsync();
    }

    [Fact]
    public async Task The_parse_maps_every_activity_it_knows_and_skips_the_rest()
    {
        var handler = new FakeEsi(_ => Json(Systems));
        var rows = await new EsiIndustrySystems(Client(handler), EsiIndustrySystems.DefaultBase).FetchAsync();

        Assert.Equal(1, handler.Calls);
        Assert.Equal(6, rows.Count(row => row.SolarSystemId == 30000142));
        Assert.Contains(rows, row => row.SolarSystemId == 30000142 && row.ActivityId == 1 && row.CostIndex == 0.0321);
        Assert.Contains(rows, row => row.SolarSystemId == 30000142 && row.ActivityId == 3 && row.CostIndex == 0.0110);
        Assert.Contains(rows, row => row.SolarSystemId == 30000142 && row.ActivityId == 4 && row.CostIndex == 0.0120);
        Assert.Contains(rows, row => row.SolarSystemId == 30000142 && row.ActivityId == 5 && row.CostIndex == 0.0130);
        Assert.Contains(rows, row => row.SolarSystemId == 30000142 && row.ActivityId == 8 && row.CostIndex == 0.0140);
        Assert.Contains(rows, row => row.SolarSystemId == 30000142 && row.ActivityId == 9 && row.CostIndex == 0.0150);
        Assert.DoesNotContain(rows, row => row.CostIndex > 1);
    }

    [PgFact]
    public async Task The_cache_fetches_once_a_day_and_answers_from_the_store_in_between()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ToConnectionString(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        var schema = "ici_" + Guid.NewGuid().ToString("N")[..10];
        await MarketStore.MigrateAsync(source, schema);
        var store = new IndustryCostIndexStore(source, schema);
        var clock = 1_790_000_000_000L;
        var firstRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new FakeEsi(async (_, token) =>
        {
            await firstRead.Task.WaitAsync(token); // the refresh runs beside the read that starts it, and must not be done before it
            return Json(Systems);
        });
        await using var cache = new IndustryCostIndexCache(store, new EsiIndustrySystems(Client(handler), EsiIndustrySystems.DefaultBase), () => clock);

        Assert.Null(await cache.GetAsync(30000142, 1));
        firstRead.SetResult();
        await cache.WaitForRefreshAsync();
        Assert.Equal(0.0321, await cache.GetAsync(30000142, 1));
        Assert.Equal(1, handler.Calls);

        clock += 60 * 60 * 1000;
        await cache.GetAsync(30000144, 1);
        Assert.Equal(1, handler.Calls);

        clock += 24 * 60 * 60 * 1000;
        await cache.GetAsync(30000144, 1);
        await cache.WaitForRefreshAsync();
        Assert.Equal(2, handler.Calls);
    }

    [PgFact]
    public async Task With_the_offline_switch_the_cache_answers_what_is_stored_and_calls_nothing()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ToConnectionString(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        var schema = "ici_" + Guid.NewGuid().ToString("N")[..10];
        await MarketStore.MigrateAsync(source, schema);
        var store = new IndustryCostIndexStore(source, schema);
        await store.ReplaceAsync([new IndustryCostIndexRow(30000142, 1, 0.05)], 1_790_000_000_000L);

        await using var offline = new IndustryCostIndexCache(store, esi: null, () => 1_900_000_000_000L);

        Assert.Equal(0.05, await offline.GetAsync(30000142, 1));
        Assert.Null(await offline.GetAsync(30000142, 8));
        Assert.Null(await offline.GetAsync(30000999, 1));
        Assert.Equal(new Dictionary<long, double> { [30000142] = 0.05 }, await offline.GetActivityAsync(1));
    }

    [PgFact]
    public async Task A_failed_fetch_keeps_what_is_stored_and_invents_nothing()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ToConnectionString(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        var schema = "ici_" + Guid.NewGuid().ToString("N")[..10];
        await MarketStore.MigrateAsync(source, schema);
        var store = new IndustryCostIndexStore(source, schema);
        await store.ReplaceAsync([new IndustryCostIndexRow(30000142, 1, 0.05)], 1_790_000_000_000L);
        var logged = new List<string>();
        var handler = new FakeEsi(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        await using var cache = new IndustryCostIndexCache(store, new EsiIndustrySystems(Client(handler), EsiIndustrySystems.DefaultBase), () => 1_900_000_000_000L, logged.Add);

        Assert.Equal(0.05, await cache.GetAsync(30000142, 1));
        await cache.WaitForRefreshAsync();
        Assert.Equal(1, handler.Calls);
        Assert.Single(logged);
        Assert.Null(await cache.GetAsync(30000142, 8));
    }

    [PgFact]
    public async Task A_replace_takes_out_the_rows_it_no_longer_has_and_reads_by_activity()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ToConnectionString(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        var schema = "ici_" + Guid.NewGuid().ToString("N")[..10];
        await MarketStore.MigrateAsync(source, schema);
        var store = new IndustryCostIndexStore(source, schema);
        await store.ReplaceAsync([new IndustryCostIndexRow(30000142, 1, 0.05), new IndustryCostIndexRow(30000142, 8, 0.02)], 1_790_000_000_000L);
        await store.ReplaceAsync([new IndustryCostIndexRow(30000144, 1, 0.07)], 1_790_000_100_000L);

        Assert.Null(await store.ReadAsync(30000142, 1));
        Assert.Equal(new Dictionary<long, double> { [30000144] = 0.07 }, await store.ReadActivityAsync(1));
        Assert.Equal(1_790_000_100_000L, await store.FetchedAtAsync());
    }
}
