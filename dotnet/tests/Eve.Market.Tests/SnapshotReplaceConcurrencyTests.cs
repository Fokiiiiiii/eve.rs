using Eve.Data;
using Npgsql;

namespace Eve.Market.Tests;

public sealed class SnapshotReplaceConcurrencyTests
{
    private const long StampA = 1000, StampB = 2000;

    [PgFact]
    public Task Adjusted_prices_replaces_are_whole_snapshots() => VerifyAsync(
        "adjusted_prices", "adjusted_price_state",
        (ds, schema, second, ct) => new AdjustedPriceStore(ds, schema).ReplaceAsync(
            second ? [new(920002, 22.0, 21.0)] : [new(920001, 11.0, 10.0)], second ? StampB : StampA, ct),
        async (ds, schema, ct) =>
        {
            var store = new AdjustedPriceStore(ds, schema);
            var row = Assert.Single(await store.ReadAllAsync(ct));
            Assert.Equal(22.0, row.Value);
            Assert.Equal(920002, row.Key);
            Assert.Equal(StampB, await store.FetchedAtAsync(ct));
        });

    [PgFact]
    public Task Cost_index_replaces_are_whole_snapshots() => VerifyAsync(
        "industry_cost_indices", "industry_cost_index_state",
        (ds, schema, second, ct) => new IndustryCostIndexStore(ds, schema).ReplaceAsync(
            second ? [new(920002, 1, 0.25)] : [new(920001, 1, 0.5)], second ? StampB : StampA, ct),
        async (ds, schema, ct) =>
        {
            var store = new IndustryCostIndexStore(ds, schema);
            var row = Assert.Single(await store.ReadActivityAsync(1, ct));
            Assert.Equal(0.25, row.Value);
            Assert.Equal(920002L, row.Key);
            Assert.Equal(StampB, await store.FetchedAtAsync(ct));
        });

    private static async Task VerifyAsync(string data, string state,
        Func<NpgsqlDataSource, string, bool, CancellationToken, Task> replace,
        Func<NpgsqlDataSource, string, CancellationToken, Task> assertFinal)
    {
        var suffix = Guid.NewGuid().ToString("N")[..12];
        var schema = "snapshot_" + suffix;
        var cs = PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!);
        var appA = "snapshot_a_" + suffix;
        var appB = "snapshot_b_" + suffix;
        await using var observer = NpgsqlDataSource.Create(cs);
        await using var aSource = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(cs) { ApplicationName = appA }.ConnectionString);
        await using var bSource = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(cs) { ApplicationName = appB }.ConnectionString);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        Task? a = null, b = null;
        try
        {
            await MarketStore.MigrateAsync(observer, schema, ct);
            await using (var connection = await observer.OpenConnectionAsync(ct))
            await using (var blocker = await connection.BeginTransactionAsync(ct))
            {
                await using (var gate = new NpgsqlCommand($"LOCK TABLE {schema}.{state} IN SHARE MODE", connection, blocker))
                    await gate.ExecuteNonQueryAsync(ct);
                a = replace(aSource, schema, false, ct);
                await WaitBlockedAsync(observer, appA, [$"{schema}.{state}"], a, ct);
                b = replace(bSource, schema, true, ct);
                await WaitBlockedAsync(observer, appB, [$"{schema}.{data}", $"{schema}.{state}"], b, ct);
                using var readDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                readDeadline.CancelAfter(TimeSpan.FromSeconds(5));
                await using var readerCommand = observer.CreateCommand($"SELECT (SELECT count(*) FROM {schema}.{data}), (SELECT count(*) FROM {schema}.{state})");
                await using (var reader = await readerCommand.ExecuteReaderAsync(readDeadline.Token))
                {
                    Assert.True(await reader.ReadAsync(readDeadline.Token));
                    Assert.Equal(0L, reader.GetInt64(0));
                    Assert.Equal(0L, reader.GetInt64(1));
                }
                await blocker.CommitAsync(ct);
            }

            await Task.WhenAll(a, b);
            await assertFinal(observer, schema, ct);

            await using (var connection = await observer.OpenConnectionAsync(ct))
            await using (var blocker = await connection.BeginTransactionAsync(ct))
            {
                await using (var gate = new NpgsqlCommand($"LOCK TABLE {schema}.{data} IN SHARE ROW EXCLUSIVE MODE", connection, blocker))
                    await gate.ExecuteNonQueryAsync(ct);
                using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(ct);
                a = replace(aSource, schema, false, cancelled.Token);
                await WaitBlockedAsync(observer, appA, [$"{schema}.{data}"], a, ct);
                cancelled.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => a);
                await blocker.CommitAsync(ct);
            }

            await assertFinal(observer, schema, ct);
        }
        finally
        {
            timeout.Cancel();
            try { await Task.WhenAll(new[] { a, b }.OfType<Task>()); } catch { }
            await using var cleanup = observer.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    private static async Task WaitBlockedAsync(NpgsqlDataSource observer, string app, string[] relations, Task worker, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (worker.IsCompleted)
            {
                await worker;
                throw new InvalidOperationException("Replacement completed before barrier");
            }
            await using var query = observer.CreateCommand("""
                SELECT EXISTS (SELECT 1 FROM pg_locks l JOIN pg_stat_activity a ON a.pid=l.pid
                    JOIN pg_class c ON c.oid=l.relation JOIN pg_namespace n ON n.oid=c.relnamespace
                    WHERE a.application_name=$1 AND l.locktype='relation' AND NOT l.granted
                      AND (n.nspname || '.' || c.relname)=ANY($2))
                """);
            query.Parameters.AddWithValue(app);
            query.Parameters.AddWithValue(relations);
            if (await query.ExecuteScalarAsync(ct) is true) return;
            await Task.Delay(20, ct);
        }
    }
}
