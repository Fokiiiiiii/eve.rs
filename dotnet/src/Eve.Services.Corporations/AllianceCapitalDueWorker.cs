using Eve.Corporations;
using Eve.Events;
using Eve.Scheduler;
using Npgsql;

namespace Eve.Services.Corporations;

public sealed class AllianceCapitalDueWorker(CorporationStore store, DurableScheduler scheduler, EventBus events,
    Func<long, CancellationToken, Task<AllianceSovSnapshot?>> readSovereignty)
{
    public const string JobKind = "alliance.capital.effective";

    public async Task RegisterAsync(CancellationToken token = default)
    {
        scheduler.Register(JobKind, HandleAsync);
        store.CapitalReservationWriter = ScheduleChangeAsync;
        foreach (var pending in await store.PendingAllianceCapitalJobsAsync(token))
            await scheduler.ScheduleAsync(Spec(pending), token);
    }

    private async Task ScheduleChangeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        CorporationStore.AllianceCapitalDueJob? previous, CorporationStore.AllianceCapitalDueJob? current,
        CancellationToken token)
    {
        if (previous is not null)
            await scheduler.CancelAsync(connection, transaction, JobKind, Key(previous), token);
        if (current is not null)
            await scheduler.ScheduleAsync(connection, transaction, Spec(current), token);
    }

    public static string Key(CorporationStore.AllianceCapitalDueJob job) =>
        $"alliance-capital:{job.AllianceId}:{job.SystemId}:{job.ValidAfterFileTime}";

    private static long DueAtMs(long fileTime) => checked(DateTimeOffset.FromFileTime(fileTime).ToUnixTimeMilliseconds()
        + (fileTime % TimeSpan.TicksPerMillisecond == 0 ? 0 : 1));

    private static JobSpec Spec(CorporationStore.AllianceCapitalDueJob job) => new(JobKind, DueAtMs(job.ValidAfterFileTime))
    {
        Key = Key(job), Payload = job, OnDuplicate = OnDuplicate.Keep,
    };

    private async Task<CorporationStore.AllianceCapitalOwnership> ReadOwnershipAsync(long allianceId, CancellationToken token)
    {
        var snapshot = await readSovereignty(allianceId, token)
            ?? throw new CorporationError("ALLIANCE_SOV_SNAPSHOT_UNAVAILABLE");
        return AllianceRegistryService.CapitalOwnership(snapshot, allianceId)!;
    }

    private async Task HandleAsync(JobContext job, CancellationToken token)
    {
        var payload = job.Payload<CorporationStore.AllianceCapitalDueJob>()
            ?? throw new InvalidOperationException("alliance capital job has no payload");
        var early = await store.ProcessDueAllianceCapitalAsync(job.Connection, job.Transaction, payload, ReadOwnershipAsync, token);
        if (early is { } fileTime)
            job.RunAgainAt(DueAtMs(fileTime));
        job.AfterCommit(_ => { events.Wake(); return Task.CompletedTask; });
    }
}
