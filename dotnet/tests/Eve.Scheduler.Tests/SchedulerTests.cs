using System.Diagnostics;
using Eve.Data;
using Npgsql;

namespace Eve.Scheduler.Tests;

public class SchedulerTests
{
    private sealed record Ping(int N, string Who);

    [PgFact]
    public async Task A_job_runs_once_when_it_is_due_with_its_payload_and_is_then_gone()
    {
        await using var rig = await Rig.Create();
        var seen = new List<Ping>();
        rig.Scheduler.Register("t.ping", (ctx, _) => { seen.Add(ctx.Payload<Ping>()!); return Task.CompletedTask; });
        await rig.Scheduler.ScheduleAsync(new JobSpec("t.ping", rig.Now + 500) { Payload = new Ping(7, "x") });

        Assert.Equal(0, await rig.Scheduler.RunDueAsync());
        Assert.Empty(seen);
        rig.Now += 500;
        Assert.Equal(1, await rig.Scheduler.RunDueAsync());
        Assert.Equal([new Ping(7, "x")], seen);
        Assert.Equal(0, await rig.Scheduler.RunDueAsync());
        Assert.Equal(0, await rig.Count());
    }

    [PgFact]
    public async Task Batch_keep_schedules_missing_jobs_and_preserves_existing_jobs()
    {
        await using var rig = await Rig.Create();
        var existing = await rig.Scheduler.ScheduleAsync(new JobSpec("t.batch", rig.Now + 100)
        {
            Key = "existing", Payload = new Ping(1, "original"), MaxAttempts = 3,
        });
        await rig.Scheduler.ScheduleKeepingAsync([
            new JobSpec("t.batch", rig.Now + 900) { Key = "existing", Payload = new Ping(2, "replacement"), OnDuplicate = OnDuplicate.Keep },
            new JobSpec("t.batch", rig.Now + 200) { Key = "new", Payload = new Ping(3, "new"), MaxAttempts = 4, OnDuplicate = OnDuplicate.Keep },
        ]);
        var jobs = await rig.Scheduler.ListAsync("t.batch");
        var kept = Assert.Single(jobs, job => job.Key == "existing");
        var added = Assert.Single(jobs, job => job.Key == "new");
        Assert.Equal((existing, rig.Now + 100, 3), (kept.Id, kept.RunAtMs, kept.MaxAttempts));
        Assert.Contains("original", kept.PayloadJson);
        Assert.Equal((rig.Now + 200, 4), (added.RunAtMs, added.MaxAttempts));
        Assert.Contains("new", added.PayloadJson);
    }

    [PgFact]
    public async Task Clock_rollback_after_claim_keeps_paid_work_waiting_without_an_attempt()
    {
        await using var rig = await Rig.Create();
        var due = rig.Now;
        var clockReads = 0;
        await using var beforeRestart = new DurableScheduler(rig.Source, () =>
        {
            if (Interlocked.Increment(ref clockReads) == 2)
                rig.Now = due - 1;
            return rig.Now;
        }, rig.Options, rig.Schema);
        var dispatches = 0;
        var settlements = 0;
        JobHandler finish = (context, _) =>
        {
            dispatches++;
            if (context.NowMs >= due)
                context.AfterCommit(_ => { settlements++; return Task.CompletedTask; });
            return Task.CompletedTask;
        };
        beforeRestart.Register("t.paid", finish);
        var id = await rig.Scheduler.ScheduleAsync(new JobSpec("t.paid", due) { Key = "paid", MaxAttempts = 1 });

        Assert.Equal(0, await beforeRestart.RunDueAsync());
        var waiting = Assert.Single(await beforeRestart.ListAsync("t.paid"));
        Assert.Equal((id, "pending", due, 0), (waiting.Id, waiting.State, waiting.RunAtMs, waiting.Attempts));
        Assert.Equal(0, dispatches);

        await using var afterRestart = rig.Make();
        afterRestart.Register("t.paid", finish);
        Assert.Equal(0, await afterRestart.RunDueAsync());
        rig.Now = due;
        Assert.True(await afterRestart.RunNowAsync("t.paid", "paid"));
        Assert.Equal(0, await afterRestart.RunDueAsync());
        Assert.Equal((1, 1), (dispatches, settlements));
        Assert.Empty(await afterRestart.ListAsync("t.paid"));
    }

    [PgFact]
    public async Task A_retried_cycle_keeps_its_business_deadline_and_commits_one_movement_and_successor()
    {
        await using var rig = await Rig.Create();
        var due = rig.Now;
        const long period = 10_000;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        {
            await Sql.ExecuteAsync(connection, null, $"""
                CREATE TABLE {rig.Schema}.production (due_ms bigint NOT NULL, source_units int NOT NULL, destination_units int NOT NULL);
                INSERT INTO {rig.Schema}.production VALUES ({due}, 3, 0)
                """, CancellationToken.None);
        }

        var fail = true;
        var deadlines = new List<long>();
        JobHandler production = async (context, token) =>
        {
            deadlines.Add(context.ScheduledForMs);
            var next = context.NowMs + period + 1;
            var moved = await Sql.ExecuteAsync(context.Connection, context.Transaction, $"""
                UPDATE {rig.Schema}.production
                SET due_ms = $2, destination_units = destination_units + source_units, source_units = 0
                WHERE due_ms = $1
                """, token, context.ScheduledForMs, next);
            if (moved == 0)
                return;
            if (fail)
                throw new InvalidOperationException("temporary transfer failure");
            await context.ScheduleAsync(new JobSpec(context.Kind, next) { Key = context.Key }, token);
        };
        const string kind = "t.production";
        rig.Scheduler.Register(kind, production);
        var id = await rig.Scheduler.ScheduleAsync(new JobSpec(kind, due) { Key = "tower" });
        Assert.Equal(1, await rig.Scheduler.RunDueAsync());
        var pending = Assert.Single(await rig.Scheduler.ListAsync(kind));
        Assert.Equal((id, due + rig.Options.BackoffBaseMs, 1), (pending.Id, pending.RunAtMs, pending.Attempts));
        await AssertBalances(3, 0);

        fail = false;
        await using var afterRestart = rig.Make();
        afterRestart.Register(kind, production);
        rig.Now = pending.RunAtMs - 1;
        Assert.False(await afterRestart.RunNowAsync(kind, "tower"));
        rig.Now++;
        Assert.True(await afterRestart.RunNowAsync(kind, "tower"));
        Assert.Equal(0, await afterRestart.RunDueAsync());
        Assert.Equal([due, due], deadlines);
        await AssertBalances(0, 3);
        var successor = Assert.Single(await afterRestart.ListAsync(kind));
        Assert.NotEqual(id, successor.Id);
        Assert.Equal((rig.Now + period + 1, 0), (successor.RunAtMs, successor.Attempts));

        async Task AssertBalances(int source, int destination)
        {
            await using var connection = await rig.Source.OpenConnectionAsync();
            Assert.Equal(1L, (long)(await Sql.ScalarAsync(connection, null, $"""
                SELECT count(*) FROM {rig.Schema}.production WHERE source_units = $1 AND destination_units = $2
                """, CancellationToken.None, source, destination))!);
        }
    }

    [PgFact]
    public async Task Restart_registration_keeps_the_claimed_recurring_job_until_its_lease_expires()
    {
        await using var rig = await Rig.Create(new SchedulerOptions { LeaseMs = 3_000, Concurrency = 2 });
        const string kind = "t.recurring";
        const string key = "tick";
        var period = TimeSpan.FromSeconds(1);
        var id = await rig.Scheduler.EnsureRecurringAsync(kind, key, period);
        rig.Now += 1_000;
        var due = rig.Now;
        var leaseUntil = due + rig.Options.LeaseMs;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        {
            await Sql.ExecuteAsync(connection, null, $"""
                UPDATE {rig.Schema}.jobs
                SET state = 'running', attempts = 1, lease_owner = 'stopped', lease_until_ms = $1
                WHERE id = $2
                """, CancellationToken.None, leaseUntil, id);
        }

        await using var afterRestart = rig.Make();
        await using var secondRegistrar = rig.Make();
        var invocations = new System.Collections.Concurrent.ConcurrentQueue<long>();
        afterRestart.Register(kind, (context, _) =>
        {
            invocations.Enqueue(context.ScheduledForMs);
            return Task.CompletedTask;
        });
        var registrations = await Task.WhenAll(
            afterRestart.EnsureRecurringAsync(kind, key, period),
            secondRegistrar.EnsureRecurringAsync(kind, key, period));
        Assert.All(registrations, registeredId => Assert.Equal(id, registeredId));
        Assert.Single(await afterRestart.ListAsync(kind));
        Assert.Equal(0, await afterRestart.RunDueAsync());

        rig.Now = leaseUntil + 1;
        Assert.Equal(1, await afterRestart.RunDueAsync());
        Assert.Equal(due, Assert.Single(invocations));
        var next = Assert.Single(await afterRestart.ListAsync(kind));
        Assert.Equal((id, "pending", leaseUntil + 1_000), (next.Id, next.State, next.RunAtMs));
    }

    [PgFact]
    public async Task A_kind_without_a_handler_in_this_process_is_left_alone()
    {
        await using var rig = await Rig.Create();
        rig.Scheduler.Register("t.known", (_, _) => Task.CompletedTask);
        await rig.Scheduler.ScheduleAsync(new JobSpec("t.other", rig.Now));
        Assert.Equal(0, await rig.Scheduler.RunDueAsync());
        var job = Assert.Single(await rig.Scheduler.ListAsync("t.other"));
        Assert.Equal("pending", job.State);
        Assert.Equal(0, job.Attempts);
    }

    [PgFact]
    public async Task One_waiting_job_per_key_and_the_policy_says_which_time_wins()
    {
        await using var rig = await Rig.Create();
        var t = rig.Now;
        var first = await rig.Scheduler.ScheduleAsync(new JobSpec("t.k", t + 1000) { Key = "a", Payload = new Ping(1, "first") });
        var second = await rig.Scheduler.ScheduleAsync(new JobSpec("t.k", t + 5000) { Key = "a", Payload = new Ping(2, "second") });
        Assert.Equal(first, second);
        var job = (await rig.Scheduler.FindAsync("t.k", "a"))!;
        Assert.Equal(t + 5000, job.RunAtMs);
        Assert.Contains("second", job.PayloadJson);
        Assert.Equal(1, await rig.Count());

        await rig.Scheduler.ScheduleAsync(new JobSpec("t.k", t + 100) { Key = "a", OnDuplicate = OnDuplicate.Keep });
        Assert.Equal(t + 5000, (await rig.Scheduler.FindAsync("t.k", "a"))!.RunAtMs);

        await rig.Scheduler.ScheduleAsync(new JobSpec("t.k", t + 200) { Key = "a", Payload = new Ping(3, "earlier"), OnDuplicate = OnDuplicate.Earlier });
        job = (await rig.Scheduler.FindAsync("t.k", "a"))!;
        Assert.Equal(t + 200, job.RunAtMs);
        Assert.Contains("earlier", job.PayloadJson);

        await rig.Scheduler.ScheduleAsync(new JobSpec("t.k", t + 50) { Key = "a", Payload = new Ping(4, "ignored"), OnDuplicate = OnDuplicate.Later });
        job = (await rig.Scheduler.FindAsync("t.k", "a"))!;
        Assert.Equal(t + 200, job.RunAtMs);
        Assert.Contains("earlier", job.PayloadJson);

        // different kinds and different keys do not collide
        await rig.Scheduler.ScheduleAsync(new JobSpec("t.k", t) { Key = "b" });
        await rig.Scheduler.ScheduleAsync(new JobSpec("t.other", t) { Key = "a" });
        Assert.Equal(3, await rig.Count());
    }

    [PgFact]
    public async Task A_waiting_job_can_be_cancelled_by_its_key()
    {
        await using var rig = await Rig.Create();
        var ran = 0;
        rig.Scheduler.Register("t.c", (_, _) => { ran++; return Task.CompletedTask; });
        await rig.Scheduler.ScheduleAsync(new JobSpec("t.c", rig.Now) { Key = "x" });
        Assert.True(await rig.Scheduler.CancelAsync("t.c", "x"));
        Assert.False(await rig.Scheduler.CancelAsync("t.c", "x"));
        Assert.Equal(0, await rig.Scheduler.RunDueAsync());
        Assert.Equal(0, ran);
    }

    [PgFact]
    public async Task A_single_job_without_a_limit_of_its_own_is_tried_until_it_succeeds()
    {
        await using var rig = await Rig.Create();
        var tries = 0;
        rig.Scheduler.Register("t.settle", (_, _) => ++tries <= 12 ? throw new InvalidOperationException("not yet") : Task.CompletedTask);
        await rig.Scheduler.ScheduleAsync(new JobSpec("t.settle", rig.Now));

        for (var run = 0; run < 13; run++)
        {
            Assert.Equal(1, await rig.Scheduler.RunDueAsync());
            rig.Now += 300_000;   // the longest back-off
        }

        Assert.Equal(13, tries);
        Assert.Empty(await rig.Scheduler.ListAsync("t.settle"));
    }

    [PgFact]
    public async Task A_failing_job_is_retried_with_a_back_off_then_parked_and_can_be_revived()
    {
        await using var rig = await Rig.Create();
        var tries = 0;
        var succeed = false;
        rig.Scheduler.Register("t.f", (_, _) => { tries++; return succeed ? Task.CompletedTask : throw new InvalidOperationException("nope"); });
        await rig.Scheduler.ScheduleAsync(new JobSpec("t.f", rig.Now) { MaxAttempts = 3 });

        Assert.Equal(1, await rig.Scheduler.RunDueAsync());
        var job = Assert.Single(await rig.Scheduler.ListAsync("t.f"));
        Assert.Equal(("pending", 1, "nope"), (job.State, job.Attempts, job.LastError));
        Assert.Equal(rig.Now + 1000, job.RunAtMs);   // the first back-off
        Assert.Equal(0, await rig.Scheduler.RunDueAsync());

        rig.Now += 1000;
        Assert.Equal(1, await rig.Scheduler.RunDueAsync());
        job = Assert.Single(await rig.Scheduler.ListAsync("t.f"));
        Assert.Equal(rig.Now + 2000, job.RunAtMs);   // doubled

        rig.Now += 2000;
        Assert.Equal(1, await rig.Scheduler.RunDueAsync());
        job = Assert.Single(await rig.Scheduler.ListAsync("t.f"));
        Assert.Equal(("failed", 3), (job.State, job.Attempts));
        rig.Now += 1_000_000;
        Assert.Equal(0, await rig.Scheduler.RunDueAsync());
        Assert.Equal(3, tries);

        succeed = true;
        Assert.True(await rig.Scheduler.RetryAsync(job.Id));
        Assert.Equal(1, await rig.Scheduler.RunDueAsync());
        Assert.Equal(0, await rig.Count());
    }

    [PgFact]
    public async Task A_recurring_job_runs_every_interval_and_skips_the_runs_it_missed()
    {
        await using var rig = await Rig.Create();
        var times = new List<long>();
        rig.Scheduler.Register("t.r", (ctx, _) => { times.Add(ctx.ScheduledForMs); return Task.CompletedTask; });
        var t = rig.Now;
        await rig.Scheduler.EnsureRecurringAsync("t.r", "tick", TimeSpan.FromMilliseconds(1000));
        // registering it again changes nothing
        await rig.Scheduler.EnsureRecurringAsync("t.r", "tick", TimeSpan.FromMilliseconds(1000));
        Assert.Equal(1, await rig.Count());

        rig.Now = t + 1000;
        await rig.Scheduler.RunDueAsync();
        rig.Now = t + 2000;
        await rig.Scheduler.RunDueAsync();
        // the server was away for 10 seconds: one run, not ten
        rig.Now = t + 12_500;
        await rig.Scheduler.RunDueAsync();
        Assert.Equal([t + 1000, t + 2000, t + 3000], times);
        Assert.Equal(t + 13_000, (await rig.Scheduler.FindAsync("t.r", "tick"))!.RunAtMs);
    }

    [PgFact]
    public async Task A_job_can_ask_to_run_again_with_a_new_payload_and_a_job_can_schedule_a_job()
    {
        await using var rig = await Rig.Create();
        var steps = new List<string>();
        rig.Scheduler.Register("t.sm", async (ctx, _) =>
        {
            var p = ctx.Payload<Ping>()!;
            steps.Add($"sm{p.N}");
            if (p.N < 3)
            {
                ctx.RunAgainAt(ctx.NowMs, new Ping(p.N + 1, p.Who));
            }
            else
            {
                await ctx.ScheduleAsync(new JobSpec("t.after", ctx.NowMs));
            }
        });
        rig.Scheduler.Register("t.after", (_, _) => { steps.Add("after"); return Task.CompletedTask; });
        await rig.Scheduler.ScheduleAsync(new JobSpec("t.sm", rig.Now) { Key = "s", Payload = new Ping(1, "w") });
        Assert.Equal(4, await rig.Scheduler.RunDueAsync());
        Assert.Equal(["sm1", "sm2", "sm3", "after"], steps);
        Assert.Equal(0, await rig.Count());
    }

    [PgFact]
    public async Task A_job_scheduled_in_a_transaction_exists_exactly_when_the_transaction_commits()
    {
        await using var rig = await Rig.Create();
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Scheduler.ScheduleAsync(connection, transaction, new JobSpec("t.tx", rig.Now));
            await rig.Scheduler.CancelAsync(connection, transaction, "t.tx", "nothing");
            await transaction.RollbackAsync();
        }
        Assert.Equal(0, await rig.Count());
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Scheduler.ScheduleAsync(connection, transaction, new JobSpec("t.tx", rig.Now));
            await transaction.CommitAsync();
        }
        Assert.Equal(1, await rig.Count());
    }

    [PgFact]
    public async Task What_a_handler_writes_is_committed_with_the_job_and_rolled_back_when_it_fails()
    {
        await using var rig = await Rig.Create();
        await using (var connection = await rig.Source.OpenConnectionAsync())
        {
            await Sql.ExecuteAsync(connection, null, $"CREATE TABLE {rig.Schema}.effects (note text)", CancellationToken.None);
        }
        var fail = true;
        rig.Scheduler.Register("t.w", async (ctx, token) =>
        {
            await Sql.ExecuteAsync(ctx.Connection, ctx.Transaction, $"INSERT INTO {rig.Schema}.effects VALUES ('done')", token);
            if (fail)
            {
                throw new InvalidOperationException("after the write");
            }
        });
        await rig.Scheduler.ScheduleAsync(new JobSpec("t.w", rig.Now));
        await rig.Scheduler.RunDueAsync();
        Assert.Equal(0L, await Effects(rig));
        fail = false;
        rig.Now += 5000;
        await rig.Scheduler.RunDueAsync();
        Assert.Equal(1L, await Effects(rig));
        Assert.Equal(0, await rig.Count());

        static async Task<long> Effects(Rig rig)
        {
            await using var connection = await rig.Source.OpenConnectionAsync();
            return (long)(await Sql.ScalarAsync(connection, null, $"SELECT count(*) FROM {rig.Schema}.effects", CancellationToken.None))!;
        }
    }

    [PgFact]
    public async Task A_claim_that_lapsed_is_taken_over_and_one_that_lapsed_on_every_attempt_is_parked()
    {
        await using var rig = await Rig.Create();
        var ran = 0;
        rig.Scheduler.Register("t.l", (_, _) => { ran++; return Task.CompletedTask; });
        var id = await rig.Scheduler.ScheduleAsync(new JobSpec("t.l", rig.Now) { MaxAttempts = 2 });
        // a runner claimed it and died
        await using (var connection = await rig.Source.OpenConnectionAsync())
        {
            await Sql.ExecuteAsync(connection, null,
                $"UPDATE {rig.Schema}.jobs SET state='running', attempts=1, lease_owner='dead', lease_until_ms=$1 WHERE id=$2", CancellationToken.None, rig.Now + 10_000, id);
        }
        Assert.Equal(0, await rig.Scheduler.RunDueAsync());   // the lease still holds
        rig.Now += 10_001;
        Assert.Equal(1, await rig.Scheduler.RunDueAsync());   // taken over, second and last try
        Assert.Equal(1, ran);

        var doomed = await rig.Scheduler.ScheduleAsync(new JobSpec("t.l", rig.Now) { MaxAttempts = 1 });
        await using (var connection = await rig.Source.OpenConnectionAsync())
        {
            await Sql.ExecuteAsync(connection, null,
                $"UPDATE {rig.Schema}.jobs SET state='running', attempts=1, lease_owner='dead', lease_until_ms=$1 WHERE id=$2", CancellationToken.None, rig.Now - 1, doomed);
        }
        Assert.Equal(0, await rig.Scheduler.RunDueAsync());
        Assert.Equal(1, ran);
        Assert.Equal("failed", Assert.Single(await rig.Scheduler.ListAsync("t.l")).State);
    }

    [PgFact]
    public async Task An_expired_final_recurring_lease_runs_the_next_occurrence_without_a_restart()
    {
        await using var rig = await Rig.Create();
        var ran = new List<long>();
        rig.Scheduler.Register("t.recover", (ctx, _) => { ran.Add(ctx.ScheduledForMs); return Task.CompletedTask; });
        var due = rig.Now;
        var id = await rig.Scheduler.ScheduleAsync(new JobSpec("t.recover", due) { Key = "k", EveryMs = 1000, MaxAttempts = 1 });
        await using (var connection = await rig.Source.OpenConnectionAsync())
        {
            await Sql.ExecuteAsync(connection, null,
                $"UPDATE {rig.Schema}.jobs SET state='running', attempts=1, lease_owner='dead', lease_until_ms=$1 WHERE id=$2", CancellationToken.None, rig.Now - 1, id);
        }

        Assert.Equal(1, await rig.Scheduler.RunDueAsync());
        var job = (await rig.Scheduler.FindAsync("t.recover", "k"))!;
        Assert.Equal(("pending", 0, due + 1000), (job.State, job.Attempts, job.RunAtMs));
        Assert.Equal([due], ran);

        rig.Now = due + 1000;
        Assert.Equal(1, await rig.Scheduler.RunDueAsync());
        Assert.Equal([due, due + 1000], ran);
        job = (await rig.Scheduler.FindAsync("t.recover", "k"))!;
        Assert.Equal(("pending", 0, due + 2000), (job.State, job.Attempts, job.RunAtMs));
    }

    [PgFact]
    public async Task An_expired_final_attempt_does_not_block_claiming_an_unrelated_job()
    {
        await using var rig = await Rig.Create(new SchedulerOptions { Concurrency = 1, BatchSize = 4, LeaseMs = 10 });
        await using var other = rig.Make();
        var heldStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unrelatedStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Scheduler.Register("t.held", async (_, _) =>
        {
            heldStarted.TrySetResult();
            await releaseHeld.Task;
        });
        other.Register("t.unrelated", (_, _) => { unrelatedStarted.TrySetResult(); return Task.CompletedTask; });
        await rig.Scheduler.ScheduleAsync(new JobSpec("t.held", rig.Now) { Key = "held", MaxAttempts = 1 });
        await rig.Scheduler.ScheduleAsync(new JobSpec("t.unrelated", rig.Now));

        var heldRun = rig.Scheduler.RunDueAsync();
        Task<int>? unrelatedRun = null;
        try
        {
            await heldStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var held = (await rig.Scheduler.FindAsync("t.held", "held"))!;
            Assert.Equal(("running", 1), (held.State, held.Attempts));
            rig.Now += 11;
            unrelatedRun = other.RunDueAsync();
            await unrelatedStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await unrelatedRun.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            releaseHeld.TrySetResult();
            await heldRun;
            if (unrelatedRun is not null)
            {
                await unrelatedRun;
            }
        }

        Assert.Equal(0, await rig.Count());
    }

    [PgFact]
    public async Task Runners_do_not_consume_attempts_for_jobs_waiting_beyond_concurrency()
    {
        await using var rig = await Rig.Create(new SchedulerOptions { Concurrency = 1, BatchSize = 4, LeaseMs = 10 });
        await using var other = rig.Make();
        var started = Enumerable.Range(0, 3)
            .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
            .ToArray();
        var releaseStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runs = new int[3];
        JobHandler handler = async (ctx, _) =>
        {
            var n = ctx.Payload<Ping>()!.N;
            Interlocked.Increment(ref runs[n]);
            started[n].TrySetResult();
            if (n < 2)
            {
                await releaseStarted.Task;
            }
        };
        rig.Scheduler.Register("t.queued", handler);
        other.Register("t.queued", handler);
        for (var i = 0; i < started.Length; i++)
        {
            await rig.Scheduler.ScheduleAsync(new JobSpec("t.queued", rig.Now) { Key = $"k:{i}", Payload = new Ping(i, ""), MaxAttempts = 1 });
        }

        var firstRun = rig.Scheduler.RunDueAsync();
        Task<int>? secondRun = null;
        try
        {
            await started[0].Task.WaitAsync(TimeSpan.FromSeconds(10));
            foreach (var key in new[] { "k:1", "k:2" })
            {
                var waiting = (await rig.Scheduler.FindAsync("t.queued", key))!;
                Assert.Equal(("pending", 0), (waiting.State, waiting.Attempts));
            }

            rig.Now += 11;
            secondRun = other.RunDueAsync();
            await started[1].Task.WaitAsync(TimeSpan.FromSeconds(10));
            var waitingForWorker = (await rig.Scheduler.FindAsync("t.queued", "k:2"))!;
            Assert.Equal(("pending", 0), (waitingForWorker.State, waitingForWorker.Attempts));
        }
        finally
        {
            releaseStarted.TrySetResult();
            await firstRun;
            if (secondRun is not null)
            {
                await secondRun;
            }
        }

        Assert.All(runs, count => Assert.Equal(1, count));
        Assert.Equal(0, await rig.Count());
    }

    [PgFact]
    public async Task Two_runners_on_the_same_jobs_run_each_job_once()
    {
        await using var rig = await Rig.Create(new SchedulerOptions { Concurrency = 4, BatchSize = 5 });
        var other = rig.Make();
        var counts = new System.Collections.Concurrent.ConcurrentDictionary<int, int>();
        JobHandler handler = async (ctx, _) =>
        {
            await Task.Delay(2);
            counts.AddOrUpdate(ctx.Payload<Ping>()!.N, 1, (_, n) => n + 1);
        };
        rig.Scheduler.Register("t.m", handler);
        other.Register("t.m", handler);
        for (var i = 0; i < 60; i++)
        {
            await rig.Scheduler.ScheduleAsync(new JobSpec("t.m", rig.Now) { Payload = new Ping(i, "") });
        }
        await Task.WhenAll(rig.Scheduler.RunDueAsync(), other.RunDueAsync(), rig.Scheduler.RunDueAsync());
        Assert.Equal(60, counts.Count);
        Assert.All(counts.Values, n => Assert.Equal(1, n));
        Assert.Equal(0, await rig.Count());
    }

    [PgFact]
    public async Task A_job_that_is_replaced_while_it_runs_leaves_the_replacement_waiting()
    {
        await using var rig = await Rig.Create();
        var runs = 0;
        rig.Scheduler.Register("t.s", async (ctx, _) =>
        {
            runs++;
            if (runs == 1)
            {
                // someone reschedules the same thing while this run is in progress
                await rig.Make().ScheduleAsync(new JobSpec("t.s", ctx.NowMs + 9000) { Key = "k" });
            }
            ctx.RunAgainAt(ctx.NowMs + 100);
        });
        await rig.Scheduler.ScheduleAsync(new JobSpec("t.s", rig.Now) { Key = "k" });
        Assert.Equal(1, await rig.Scheduler.RunDueAsync());
        var job = Assert.Single(await rig.Scheduler.ListAsync("t.s"));
        Assert.Equal(rig.Now + 9000, job.RunAtMs);
    }

    [PgFact]
    public async Task The_background_runner_picks_up_work_scheduled_in_this_process_and_stops()
    {
        await using var rig = await Rig.Create(new SchedulerOptions { Concurrency = 2, MaxPollMs = 50 });
        var done = new TaskCompletionSource();
        var real = new DurableScheduler(rig.Source, () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), new SchedulerOptions { MaxPollMs = 50 }, rig.Schema, rig.Log.Add);
        real.Register("t.bg", (_, _) => { done.TrySetResult(); return Task.CompletedTask; });
        real.Register("t.other.kind", (_, _) => Task.CompletedTask);   // the host registers many kinds: the loop's queries take them all
        real.Start();
        await real.ScheduleAsync(new JobSpec("t.bg", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 300));   // not due yet: the loop has to sleep until it is
        await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await real.StopAsync();
        Assert.Equal(0, await rig.Count());
        Assert.True(rig.Log.Count == 0, string.Join(" | ", rig.Log));   // the loop ran without an error of its own
    }

    [PgFact]
    public async Task Stop_waits_for_a_claim_statement_then_rolls_back_the_open_transaction()
    {
        var schema = "sched_cancel_" + Guid.NewGuid().ToString("N")[..12];
        var applicationName = $"SchedulerCancel/{Environment.ProcessId}/{schema}";
        var connectionString = new NpgsqlConnectionStringBuilder(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!))
        {
            ApplicationName = applicationName,
        }.ConnectionString;
        await using var source = NpgsqlDataSource.Create(connectionString);
        await DurableScheduler.MigrateAsync(source, schema);

        try
        {
            var logs = new List<string>();
            await using var scheduler = new DurableScheduler(source, () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                new SchedulerOptions { MaxPollMs = 50 }, schema, logs.Add);
            scheduler.Register("t.cancel", (_, _) => Task.CompletedTask);

            await using var blocker = await source.OpenConnectionAsync();
            await using var lockTransaction = await blocker.BeginTransactionAsync();
            await using (var lockTable = new NpgsqlCommand($"LOCK TABLE \"{schema}\".jobs IN ACCESS EXCLUSIVE MODE", blocker, lockTransaction))
                await lockTable.ExecuteNonQueryAsync();

            scheduler.Start();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (true)
            {
                await using var probe = await source.OpenConnectionAsync(timeout.Token);
                await using var command = probe.CreateCommand();
                command.CommandText = """
                    SELECT EXISTS (
                        SELECT 1 FROM pg_stat_activity
                        WHERE application_name = $1 AND state = 'active' AND wait_event_type = 'Lock'
                          AND position($2 IN query) > 0
                    )
                    """;
                command.Parameters.AddWithValue(applicationName);
                command.Parameters.AddWithValue(schema);
                if ((bool)(await command.ExecuteScalarAsync(timeout.Token) ?? false))
                    break;
                await Task.Delay(10, timeout.Token);
            }

            var stopping = scheduler.StopAsync();
            await Task.Delay(100);
            Assert.False(stopping.IsCompleted);

            await lockTransaction.RollbackAsync();
            await stopping.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Empty(logs);

            await using var check = source.CreateCommand();
            check.CommandText = """
                SELECT count(*) FROM pg_stat_activity
                WHERE application_name = $1 AND state IS DISTINCT FROM 'idle'
                  AND position($2 IN coalesce(query, '')) > 0
                """;
            check.Parameters.AddWithValue(applicationName);
            check.Parameters.AddWithValue(schema);
            Assert.Equal(0L, (long)(await check.ExecuteScalarAsync())!);
        }
        finally
        {
            await using var cleanup = await source.OpenConnectionAsync();
            await Sql.ExecuteAsync(cleanup, null, $"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE", CancellationToken.None);
        }
    }

    [PgFact]
    public async Task A_burst_of_due_jobs_finishes_with_bounded_scheduler_latency()
    {
        await using var rig = await Rig.Create(new SchedulerOptions { Concurrency = 8, BatchSize = 64 });
        var completed = 0;
        rig.Scheduler.Register("t.expire", (_, _) => { Interlocked.Increment(ref completed); return Task.CompletedTask; });
        for (var i = 0; i < 512; i++)
        {
            await rig.Scheduler.ScheduleAsync(new JobSpec("t.expire", rig.Now) { Key = $"site:{i}" });
        }

        var timer = Stopwatch.StartNew();
        Assert.Equal(512, await rig.Scheduler.RunDueAsync(maxJobs: 512));
        timer.Stop();

        Assert.Equal(512, completed);
        Assert.Equal(0, await rig.Count());
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(20), $"512 due jobs took {timer.Elapsed}");
    }

    [PgFact]
    public async Task A_recurring_job_that_keeps_failing_is_never_parked_it_waits_for_its_next_time()
    {
        await using var rig = await Rig.Create();
        var tries = 0;
        rig.Scheduler.Register("t.rf", (_, _) => { tries++; throw new InvalidOperationException("down"); });
        var t = rig.Now;
        await rig.Scheduler.ScheduleAsync(new JobSpec("t.rf", t) { Key = "k", EveryMs = 10_000, MaxAttempts = 2 });
        await rig.Scheduler.RunDueAsync();                     // try 1: back-off
        rig.Now = t + 1000;
        await rig.Scheduler.RunDueAsync();                     // try 2: the last one
        var job = (await rig.Scheduler.FindAsync("t.rf", "k"))!;
        Assert.Equal(("pending", 0, t + 10_000), (job.State, job.Attempts, job.RunAtMs));   // a period after the run that was due at t: a retry does not move the next one
        Assert.Equal("down", job.LastError);
        rig.Now = t + 10_000;
        await rig.Scheduler.RunDueAsync();
        Assert.Equal(3, tries);
    }
}
