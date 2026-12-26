using System.Globalization;
using Eve.Events;
using Eve.Scheduler;
using Eve.Services.Core;
using Eve.Structures;
using Npgsql;

namespace Eve.Host;

/// <summary>
/// The readiness of installed industry jobs (EVE.js industryRuntimeState.js: a durable job per installed job, due at its end
/// date, that moves it to ready and publishes the change). The job is scheduled in the install transaction; its handler is
/// idempotent (a conditional update), so a retry or a restart changes nothing twice. A recurring sweep readies every installed
/// job whose end has passed and restores only missing durable entries for the ones still waiting.
/// Client status 3 is READY (industry/const.py STATUS_READY); the client's OnIndustryJob is sent by the change subscriber.
/// </summary>
public sealed class IndustryReadyJobs(NpgsqlDataSource source, string schema, EventBus events, DurableScheduler scheduler, Func<long> nowMs)
{
    public const string ReadyKind = "industry.job.ready";
    public const string SweepKind = "industry.job.sweep";
    internal const string FacilityJobsChangedTopic = "industry.facility.jobs_changed";
    public const int StatusInstalled = 1;
    public const int StatusPaused = 2;
    public const int StatusReady = 3;
    public const int StatusDelivered = 101;
    public const int StatusCancelled = 102;
    private const long FileTimeEpochOffset = 116444736000000000L;

    public sealed record ReadyPayload(long JobId);
    internal sealed record FacilityJobsChanged(long FacilityId, IndustryJobChangedEvent[] Jobs);

    public static string KeyFor(long jobId) => "job:" + jobId.ToString(CultureInfo.InvariantCulture);

    /// <summary>The unix milliseconds of a FILETIME (the jobs' end dates are FILETIMEs).</summary>
    public static long UnixMsOfFileTime(long fileTime) => (fileTime - FileTimeEpochOffset) / 10_000;

    private static long FileTimeOf(long unixMs) => FileTimeEpochOffset + unixMs * 10_000L;

    /// <summary>Registers the two handlers with the scheduler; call once before the scheduler runs.</summary>
    public void Register()
    {
        scheduler.Register(ReadyKind, async (context, token) =>
        {
            var payload = context.Payload<ReadyPayload>() ?? throw new InvalidOperationException("the industry readiness job has no payload");
            await MarkReadyAsync(payload.JobId, token);
        });
        scheduler.Register(SweepKind, async (_, token) => await SweepAsync(token));
    }

    /// <summary>Starts the recurring recovery sweep; existing durable timers survive restart.</summary>
    public async Task StartAsync() =>
        await scheduler.EnsureRecurringAsync(SweepKind, "industry-jobs", TimeSpan.FromMinutes(1));

    /// <summary>Within the install transaction: the job becomes ready at its end date. Replaces an earlier entry for the same job.</summary>
    public async Task ScheduleAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long jobId, long endFileTime, CancellationToken token) =>
        await scheduler.ScheduleAsync(connection, transaction, new JobSpec(ReadyKind, UnixMsOfFileTime(endFileTime))
        {
            Key = KeyFor(jobId),
            Payload = new ReadyPayload(jobId),
        }, token);

    /// <summary>Pauses or resumes jobs in the transaction that changes their required Upwell service.</summary>
    public async Task ChangeStructureServiceAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long facilityId, int serviceId, bool online, long changedMs, CancellationToken token)
    {
        if (serviceId is not (>= StructureServiceIds.ManufacturingBasic and <= StructureServiceIds.ManufacturingSupercapital or
            >= StructureServiceIds.LaboratoryResearchTime and <= StructureServiceIds.LaboratoryInvention or
            >= StructureServiceIds.Reactions and <= StructureServiceIds.ReactionsHybrid))
            return;

        var time = FileTimeOf(changedMs);
        var status = online ? StatusInstalled : StatusPaused;
        var update = online
            ? $"""
                UPDATE {schema}.jobs
                   SET status = {StatusInstalled}, end_date_filetime = $3 + end_date_filetime - pause_date_filetime,
                       pause_date_filetime = NULL
                 WHERE facility_id = $1 AND structure_service_id = $2 AND status = {StatusPaused}
                """
            : $"""
                UPDATE {schema}.jobs SET status = {StatusPaused}, pause_date_filetime = $3
                 WHERE facility_id = $1 AND structure_service_id = $2 AND status = {StatusInstalled} AND end_date_filetime > $3
                """;
        var jobs = new List<IndustryJobChangedEvent>();
        var timers = new List<(long JobId, long EndDate)>();
        var key = "industry-facility:" + facilityId.ToString(CultureInfo.InvariantCulture);
        await using (var command = new NpgsqlCommand(update +
            " RETURNING job_id, owner_id, blueprint_item_id, installer_id, successful_runs, end_date_filetime", connection, transaction))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = facilityId });
            command.Parameters.Add(new NpgsqlParameter { Value = serviceId });
            command.Parameters.Add(new NpgsqlParameter { Value = time });
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                var jobId = reader.GetInt64(0);
                jobs.Add(new IndustryJobChangedEvent(jobId, reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3),
                    status, reader.GetInt64(4), key));
                if (online)
                    timers.Add((jobId, reader.GetInt64(5)));
            }
        }
        foreach (var (jobId, endDate) in timers)
            await ScheduleAsync(connection, transaction, jobId, endDate, token);
        if (jobs.Count != 0)
            await events.PublishInTransactionAsync(connection, transaction, FacilityJobsChangedTopic,
                new FacilityJobsChanged(facilityId, jobs.ToArray()), key, token);
    }

    /// <summary>
    /// Cancels every unfinished job of a facility that goes away, in the transaction that removes it: a job cannot be delivered there any
    /// more, and its blueprint is unlocked so that it can go to asset safety.
    /// </summary>
    public async Task<int> EndFacilityJobsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Eve.Inventory.PgItemStore items,
        long facilityId, CancellationToken token)
    {
        var jobs = new List<IndustryJobChangedEvent>();
        var key = "industry-facility:" + facilityId.ToString(CultureInfo.InvariantCulture);
        await using (var command = new NpgsqlCommand($"""
            UPDATE {schema}.jobs SET status = {StatusCancelled}, completed_at = clock_timestamp()
             WHERE facility_id = $1 AND status < 100
            RETURNING job_id, owner_id, blueprint_item_id, installer_id, successful_runs
            """, connection, transaction))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = facilityId });
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
                jobs.Add(new IndustryJobChangedEvent(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3),
                    StatusCancelled, reader.GetInt64(4), key));
        }
        await using var secureWrite = Eve.Inventory.PgItemStore.AuthorizeServerSecureContainerItems(connection, transaction);
        foreach (var job in jobs)
            if (await items.LockAndGetAsync(connection, transaction, job.BlueprintId, token) is { BlueprintLocked: true } blueprint)
                await items.SetJobBlueprintLockedAsync(connection, transaction, blueprint.OwnerId, blueprint.Id, blueprint.TypeId,
                    blueprint.LocationId, blueprint.Flag, blueprint.BlueprintCopy, false, token, relicStack: !blueprint.Singleton);
        if (jobs.Count != 0)
            await events.PublishInTransactionAsync(connection, transaction, FacilityJobsChangedTopic,
                new FacilityJobsChanged(facilityId, jobs.ToArray()), key, token);
        return jobs.Count;
    }

    /// <summary>An active job's blueprint was moved by the server: the job shows its new place.</summary>
    public async Task BlueprintRelocatedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long blueprintId, long locationId, int flag,
        CancellationToken token)
    {
        await using var command = new NpgsqlCommand(
            $"UPDATE {schema}.jobs SET blueprint_location_id = $2, blueprint_location_flag_id = $3 WHERE active_blueprint_item_id = $1", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = blueprintId });
        command.Parameters.Add(new NpgsqlParameter { Value = locationId });
        command.Parameters.Add(new NpgsqlParameter { Value = flag });
        await command.ExecuteNonQueryAsync(token);
    }

    /// <summary>
    /// Moves one installed job whose end has passed to ready and publishes the change in the same transaction. Returns false
    /// when the job is not installed, its end has not passed, or it is unknown (a repeat or a late handler changes nothing).
    /// </summary>
    public async Task<bool> MarkReadyAsync(long jobId, CancellationToken token)
    {
        var now = FileTimeOf(nowMs());
        await using var connection = await source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        long ownerId = 0, blueprintId = 0, installerId = 0, successfulRuns = 0;
        bool found;
        await using (var update = new NpgsqlCommand($"""
            UPDATE {schema}.jobs SET status = {StatusReady}
             WHERE job_id = $1 AND status = {StatusInstalled} AND end_date_filetime <= $2
            RETURNING owner_id, blueprint_item_id, installer_id, successful_runs
            """, connection, transaction))
        {
            update.Parameters.Add(new NpgsqlParameter { Value = jobId });
            update.Parameters.Add(new NpgsqlParameter { Value = now });
            await using var reader = await update.ExecuteReaderAsync(token);
            found = await reader.ReadAsync(token);
            if (found)
            {
                ownerId = reader.GetInt64(0);
                blueprintId = reader.GetInt64(1);
                installerId = reader.GetInt64(2);
                successfulRuns = reader.GetInt64(3);
            }
        }
        if (!found)
        {
            await transaction.CommitAsync(token);
            return false;
        }
        await events.PublishAsync(connection, transaction, IndustryJobEvents.Changed,
            new IndustryJobChangedEvent(jobId, ownerId, blueprintId, installerId, StatusReady, successfulRuns, "industry-ready:" + jobId),
            "industry-ready:" + jobId, token);
        await transaction.CommitAsync(token);
        return true;
    }

    /// <summary>
    /// The startup sweep: every installed job whose end has passed is readied; the others keep their durable entry (registered
    /// again when missing). Returns the number readied.
    /// </summary>
    public async Task<int> SweepAsync(CancellationToken token)
    {
        var now = FileTimeOf(nowMs());
        var installed = new List<(long JobId, long EndFileTime)>();
        await using (var connection = await source.OpenConnectionAsync(token))
        await using (var command = new NpgsqlCommand($"SELECT job_id, end_date_filetime FROM {schema}.jobs WHERE status = {StatusInstalled}", connection))
        await using (var reader = await command.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token))
                installed.Add((reader.GetInt64(0), reader.GetInt64(1)));

        var readied = 0;
        var waiting = new List<(string Key, long RunAtMs, ReadyPayload Payload)>();
        foreach (var (jobId, endFileTime) in installed)
        {
            if (endFileTime <= now)
            {
                if (await MarkReadyAsync(jobId, token))
                    readied++;
                continue;
            }
            waiting.Add((KeyFor(jobId), UnixMsOfFileTime(endFileTime), new ReadyPayload(jobId)));
        }
        await scheduler.EnsureScheduledAsync(ReadyKind, waiting, token);
        return readied;
    }
}
