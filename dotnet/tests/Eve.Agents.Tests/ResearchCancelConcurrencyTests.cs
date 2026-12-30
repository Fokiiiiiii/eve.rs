using Eve.Data;
using Npgsql;

namespace Eve.Agents.Tests;

public sealed class ResearchCancelConcurrencyTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private const long Owner = 91001, Other = 91002, Agent = 92001, OtherAgent = 92002, Skill = 93001;

    [PgFact]
    public async Task Cancel_waits_for_rebase_only_for_the_same_owner_and_cancelled_wait_preserves_state()
    {
        var suffix = Guid.NewGuid().ToString("N")[..12];
        var schema = "research_cancel_" + suffix;
        var cs = PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!);
        var app = "research_cancel_worker_" + suffix;
        await using var source = NpgsqlDataSource.Create(cs);
        await using var cancelSource = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(cs) { ApplicationName = app }.ConnectionString);
        var store = new ResearchProjectStore(source, schema);
        var canceller = new ResearchProjectStore(cancelSource, schema);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = limit.Token;
        Task<bool>? pending = null;
        var project = new ResearchProject(Owner, Agent, Skill, Start, 12, 6);
        var sameOwnerOther = project with { AgentId = OtherAgent, RemainderPoints = 17 };
        var unrelated = project with { CharacterId = Other, RemainderPoints = 19 };
        try
        {
            await ResearchProjectStore.MigrateAsync(source, schema, ct);
            await store.StartAsync(project, 2, ct);
            await store.StartAsync(sameOwnerOther, 2, ct);
            await store.StartAsync(unrelated, 2, ct);
            await using (var connection = await source.OpenConnectionAsync(ct))
            await using (var tx = await connection.BeginTransactionAsync(ct))
            {
                await store.LockAsync(connection, tx, Owner, ct);
                Assert.Equal(project, await store.ReadAsync(connection, tx, Owner, Agent, ct));
                pending = canceller.CancelAsync(Owner, Agent, ct);
                await AwaitAdvisoryWaitAsync(source, app, pending, ct);
                Assert.Equal(project, await store.ReadAsync(Owner, Agent, ct));
                using var otherDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                otherDeadline.CancelAfter(TimeSpan.FromSeconds(5));
                Assert.True(await store.CancelAsync(Other, Agent, otherDeadline.Token));
                Assert.Null(await store.ReadAsync(Other, Agent, ct));
                var rebased = project with { StartedAt = Start.AddDays(1), RemainderPoints = 18, PointsPerDay = 24 };
                await store.RebaseAsync(connection, tx, rebased, ct);
                Assert.Equal(rebased, await store.ReadAsync(connection, tx, Owner, Agent, ct));
                await tx.CommitAsync(ct);
            }
            Assert.True(await pending);
            Assert.Null(await store.ReadAsync(Owner, Agent, ct));
            Assert.Equal(sameOwnerOther, await store.ReadAsync(Owner, OtherAgent, ct));
            Assert.False(await store.CancelAsync(Owner, Agent, ct));

            var fresh = project with { StartedAt = Start.AddDays(2), RemainderPoints = 0 };
            await store.StartAsync(fresh, 2, ct);
            await using (var connection = await source.OpenConnectionAsync(ct))
            await using (var tx = await connection.BeginTransactionAsync(ct))
            {
                await store.LockAsync(connection, tx, Owner, ct);
                using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(ct);
                pending = canceller.CancelAsync(Owner, Agent, cancelled.Token);
                await AwaitAdvisoryWaitAsync(source, app, pending, ct);
                cancelled.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending!);
                Assert.Equal(fresh, await store.ReadAsync(connection, tx, Owner, Agent, ct));
                await tx.CommitAsync(ct);
            }
            Assert.Equal(fresh, await store.ReadAsync(Owner, Agent, ct));
            Assert.Equal(sameOwnerOther, await store.ReadAsync(Owner, OtherAgent, ct));
            Assert.True(await store.CancelAsync(Owner, Agent, ct));
            Assert.Null(await store.ReadAsync(Owner, Agent, ct));
            Assert.Equal(sameOwnerOther, await store.ReadAsync(Owner, OtherAgent, ct));
        }
        finally
        {
            limit.Cancel();
            if (pending is not null) { try { await pending; } catch { } }
            await using var drop = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static async Task AwaitAdvisoryWaitAsync(NpgsqlDataSource source, string app, Task worker, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (worker.IsCompleted)
            {
                await worker;
                throw new InvalidOperationException("The target cancellation completed while its research owner lock was held.");
            }
            await using var query = source.CreateCommand("""
                SELECT EXISTS (SELECT 1 FROM pg_locks l JOIN pg_stat_activity a ON a.pid=l.pid
                    WHERE a.application_name=$1 AND l.locktype='advisory' AND NOT l.granted)
                """);
            query.Parameters.AddWithValue(app);
            if (await query.ExecuteScalarAsync(ct) is true) return;
            await Task.Delay(20, ct);
        }
    }
}
