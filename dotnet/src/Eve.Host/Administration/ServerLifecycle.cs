using System.Text.Json;
using Eve.Marshal;
using Eve.Scheduler;
using Eve.Services;

namespace Eve.Host;

internal sealed record PlannedStop(long When, bool Restart, string Reason)
{
    internal int ExitCode => Restart ? 75 : 0;
    internal bool Due(long now) => When <= now;

    // machoNet.__BroadcastShutdownInformation warns at one hour, fifteen and five minutes.
    internal long Next(long now)
    {
        foreach (var minutes in new[] { 60, 15, 5 })
            if (When - minutes * 60_000 > now) return When - minutes * 60_000;
        return When;
    }

    public override string ToString() =>
        $"{(Restart ? "Restart" : "Shutdown")} at {DateTimeOffset.FromUnixTimeMilliseconds(When):u} — {Reason}";
}

internal sealed class ServerLifecycle(DurableScheduler scheduler, ConnectedSessions sessions)
{
    private const string Kind = "host.shutdown";
    private const string Key = "cluster";
    private readonly SemaphoreSlim _changes = new(1);
    private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile PlannedStop? _plan;
    private volatile bool _maintenance;

    internal Task<int> Exit => _exit.Task;
    internal string Status => $"maintenance={_maintenance} plan={_plan?.ToString() ?? "none"}";

    internal async Task InitializeAsync()
    {
        scheduler.Register(Kind, TickAsync);
        if (await scheduler.FindAsync(Kind, Key) is { } job)
        {
            var plan = JsonSerializer.Deserialize<PlannedStop>(job.PayloadJson, JsonSerializerOptions.Web);
            // The time passed while the host was down: a tick must not stop the host that was just started.
            if (plan?.Due(scheduler.Now) == true)
                await scheduler.CancelAsync(Kind, Key);
            else
                _plan = plan;
        }
    }

    internal static bool MayLogin(bool maintenance, long roles) =>
        !maintenance || (roles & GameMasterRoles.Staff) != 0;

    internal string? Refusal(long roles) => Exit.IsCompleted ? "ACL_SHUTTINGDOWN" :
        MayLogin(_maintenance, roles) ? null : "ACL_NOTACCEPTING";

    internal void OnSessionChanged(ClientSession session, IReadOnlyList<string> changes)
    {
        if (changes.Contains("charid") && session.CharacterId is not null && _plan is { } plan)
            Notify(session, plan);
    }

    internal string Maintenance(bool enabled)
    {
        _maintenance = enabled;
        return Status;
    }

    internal async Task<string> ScheduleAsync(PlannedStop? plan, CancellationToken ct)
    {
        await _changes.WaitAsync(ct);
        try
        {
            if (Exit.IsCompleted) throw new ArgumentException("Shutdown has started.");
            if (plan is null)
            {
                if (_plan is not { } previous) throw new ArgumentException("No stop scheduled.");
                if (!await scheduler.CancelAsync(Kind, Key, ct))
                    throw new ArgumentException("The shutdown job is running. Check status.");
                _plan = null;
                foreach (var session in sessions.Snapshot())
                {
                    session.SendNotification("OnClusterShutdownCancelled", "clientID", new PyStr(previous.Reason));
                    session.SendNotification("OnServerMessage", "clientID", new PyStr($"Cancelled: {previous}"));
                }
                return "Cancelled.";
            }
            if (_plan is not null) throw new ArgumentException("Cancel the existing stop first.");
            if (plan.Due(scheduler.Now)) throw new ArgumentException("Choose a future time.");
            await scheduler.ScheduleAsync(new JobSpec(Kind, plan.Next(scheduler.Now)) { Key = Key, Payload = plan }, ct);
            _plan = plan;
            foreach (var session in sessions.Snapshot()) Notify(session, plan);
            return plan.ToString();
        }
        finally { _changes.Release(); }
    }

    private Task TickAsync(JobContext job, CancellationToken ct)
    {
        var plan = job.Payload<PlannedStop>() ?? throw new InvalidOperationException("Missing shutdown plan.");
        var due = plan.Due(job.NowMs);
        if (!due) job.RunAgainAt(plan.Next(job.NowMs));
        job.AfterCommit(async _ =>
        {
            await _changes.WaitAsync();
            try
            {
                if (_plan != plan) return;
                if (due) _exit.TrySetResult(plan.ExitCode);
                else foreach (var session in sessions.Snapshot()) Notify(session, plan);
            }
            finally { _changes.Release(); }
        });
        return Task.CompletedTask;
    }

    private static void Notify(ClientSession session, PlannedStop plan)
    {
        session.SendNotification("OnClusterShutdownInitiated", "clientID", new PyStr(plan.Reason),
            new PyLong(DateTimeOffset.FromUnixTimeMilliseconds(plan.When).ToFileTime()), new PyInt(0));
        session.SendNotification("OnServerMessage", "clientID", new PyStr(plan.ToString()));
    }

    internal async Task DrainAsync()
    {
        if (sessions.DisconnectAll("ACL_SHUTTINGDOWN") > 0)
            await Task.Delay(TimeSpan.FromMilliseconds(500));
    }
}
