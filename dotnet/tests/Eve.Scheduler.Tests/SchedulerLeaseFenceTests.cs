namespace Eve.Scheduler.Tests;

public sealed class SchedulerLeaseFenceTests
{
    private static TaskCompletionSource Gate() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
    private const string Kind = "fixture.scheduler", Key = "local";

    [PgFact]
    public async Task An_old_failed_attempt_cannot_release_a_newer_claim_from_the_same_scheduler()
    {
        await using var rig = await Rig.Create(new SchedulerOptions { Concurrency = 1, BatchSize = 1, LeaseMs = 10 });
        var entered = new[] { Gate(), Gate() };
        var release = new[] { Gate(), Gate() };
        var logged = 0;
        void Log(string _)
        {
            var n = Interlocked.Increment(ref logged) - 1;
            if (n >= entered.Length) throw new InvalidOperationException("Unexpected log");
            entered[n].TrySetResult();
            release[n].Task.GetAwaiter().GetResult();
        }

        await using var scheduler = new DurableScheduler(rig.Source, () => rig.Now, rig.Options, rig.Schema, Log);
        scheduler.Register(Kind, (_, _) => Task.FromException(new InvalidOperationException("fixture")));
        await scheduler.ScheduleAsync(new JobSpec(Kind, rig.Now) { Key = Key, MaxAttempts = 3 });
        var a = Task.Run(() => scheduler.RunDueAsync(maxJobs: 1));
        Task<int>? b = null;
        try
        {
            await entered[0].Task.WaitAsync(Deadline);
            rig.Now += rig.Options.LeaseMs + 1;
            b = Task.Run(() => scheduler.RunDueAsync(maxJobs: 1));
            await entered[1].Task.WaitAsync(Deadline);
            release[0].TrySetResult();
            await a.WaitAsync(Deadline);
            var running = Assert.IsType<JobInfo>(await scheduler.FindAsync(Kind, Key));
            Assert.Equal(("running", 2), (running.State, running.Attempts));
        }
        finally
        {
            release[0].TrySetResult();
            release[1].TrySetResult();
            await a.WaitAsync(Deadline);
            if (b is not null) await b.WaitAsync(Deadline);
        }

        var retry = Assert.IsType<JobInfo>(await scheduler.FindAsync(Kind, Key));
        Assert.Equal(("pending", 2), (retry.State, retry.Attempts));
        Assert.Equal(rig.Now + 2 * rig.Options.BackoffBaseMs, retry.RunAtMs);
        Assert.Equal("fixture", retry.LastError);
        Assert.Equal(1L, await rig.Count());
    }

    [PgFact]
    public async Task An_old_claim_cannot_release_a_new_recurring_occurrence_with_the_same_attempt_number()
    {
        await using var rig = await Rig.Create(new SchedulerOptions { Concurrency = 1, BatchSize = 1, LeaseMs = 10 });
        var entered = new[] { Gate(), Gate() };
        var release = new[] { Gate(), Gate() };
        var logged = 0;
        var calls = 0;
        void Log(string _)
        {
            var n = Interlocked.Increment(ref logged) - 1;
            if (n >= entered.Length) throw new InvalidOperationException("Unexpected log");
            entered[n].TrySetResult();
            release[n].Task.GetAwaiter().GetResult();
        }

        await using var scheduler = new DurableScheduler(rig.Source, () => rig.Now, rig.Options, rig.Schema, Log);
        scheduler.Register(Kind, (_, _) => Interlocked.Increment(ref calls) == 2
            ? Task.CompletedTask : Task.FromException(new InvalidOperationException("fixture")));
        var initialDue = rig.Now;
        var id = await scheduler.ScheduleAsync(new JobSpec(Kind, initialDue) { Key = Key, EveryMs = 1_000, MaxAttempts = 3 });
        var a = Task.Run(() => scheduler.RunDueAsync(maxJobs: 1));
        Task<int>? later = null;
        try
        {
            await entered[0].Task.WaitAsync(Deadline);
            rig.Now += rig.Options.LeaseMs + 1;
            Assert.Equal(1, await scheduler.RunDueAsync(maxJobs: 1).WaitAsync(Deadline));
            var next = Assert.IsType<JobInfo>(await scheduler.FindAsync(Kind, Key));
            Assert.Equal((id, "pending", 0, initialDue + 1_000), (next.Id, next.State, next.Attempts, next.RunAtMs));
            rig.Now = next.RunAtMs;
            later = Task.Run(() => scheduler.RunDueAsync(maxJobs: 1));
            await entered[1].Task.WaitAsync(Deadline);
            release[0].TrySetResult();
            await a.WaitAsync(Deadline);
            var running = Assert.IsType<JobInfo>(await scheduler.FindAsync(Kind, Key));
            Assert.Equal((id, "running", 1), (running.Id, running.State, running.Attempts));
        }
        finally
        {
            release[0].TrySetResult();
            release[1].TrySetResult();
            await a.WaitAsync(Deadline);
            if (later is not null) await later.WaitAsync(Deadline);
        }

        var retry = Assert.IsType<JobInfo>(await scheduler.FindAsync(Kind, Key));
        Assert.Equal((id, "pending", 1), (retry.Id, retry.State, retry.Attempts));
        Assert.Equal(rig.Now + rig.Options.BackoffBaseMs, retry.RunAtMs);
        Assert.Equal("fixture", retry.LastError);
        Assert.Equal(3, calls);
        Assert.Equal(1L, await rig.Count());
    }

    [PgFact]
    public async Task Run_now_claim_completes_generic_waiting_work_once()
    {
        await using var rig = await Rig.Create();
        var calls = 0;
        rig.Scheduler.Register(Kind, (_, _) => { Interlocked.Increment(ref calls); return Task.CompletedTask; });
        await rig.Scheduler.ScheduleAsync(new JobSpec(Kind, rig.Now) { Key = Key });
        Assert.True(await rig.Scheduler.RunNowAsync(Kind, Key));
        Assert.False(await rig.Scheduler.RunNowAsync(Kind, Key));
        Assert.Equal(1, calls);
        Assert.Equal(0L, await rig.Count());
    }
}
