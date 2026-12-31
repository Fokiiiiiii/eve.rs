using Eve.Scheduler;
using Eve.Services.Core;
using Xunit;

namespace Eve.Host.Tests;

/// <summary>
/// The durable readiness of installed jobs over PostgreSQL: the job becomes ready at its end (status 3), once; it survives a
/// restart; the startup sweep readies overdue jobs whose durable entry was lost; a waiting job keeps its entry.
/// </summary>
public sealed class IndustryReadyTests
{
    private const int Blueprint = 681;
    private const int ManufacturingSeconds = 600;

    private static async Task<(IndustryRig Rig, long Owner, long Job)> InstallAsync()
    {
        var rig = await IndustryRig.CreateAsync();
        var owner = await rig.Owner();
        var blueprint = await rig.Give(owner, Blueprint, 1, blueprint: true);
        await rig.Give(owner, 38, 86);
        var job = await rig.Install(owner, blueprint, IndustryRules.Manufacturing);
        return (rig, owner, job);
    }

    [Fact]
    public async Task The_job_becomes_ready_at_its_end_and_can_then_be_delivered()
    {
        var (rig, owner, job) = await InstallAsync();
        await using var _ = rig;

        rig.Now += (ManufacturingSeconds - 100) * 1000L;
        await rig.Scheduler.RunDueAsync();
        Assert.Equal(1, (await rig.JobRow(job)).Status);

        rig.Now += 101 * 1000L;
        await rig.Scheduler.RunDueAsync();
        Assert.Equal(IndustryReadyJobs.StatusReady, (await rig.JobRow(job)).Status);

        await rig.Complete(owner, job);
        Assert.Equal(101, (await rig.JobRow(job)).Status);
    }

    [Fact]
    public async Task The_jobs_of_a_facility_that_goes_away_end_and_unlock_their_blueprints()
    {
        var (rig, owner, job) = await InstallAsync();
        await using var _ = rig;
        var blueprint = Assert.Single(await rig.Items(owner, Blueprint));
        Assert.True(blueprint.BlueprintLocked);

        for (var pass = 0; pass < 2; pass++)
        {
            await using var connection = await rig.Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            Assert.Equal(pass == 0 ? 1 : 0, await rig.ReadyJobs.EndFacilityJobsAsync(connection, transaction, rig.ItemStore, rig.Station.Id, default));
            await transaction.CommitAsync();
        }

        Assert.Equal(102, (await rig.JobRow(job)).Status);
        Assert.False((await rig.Blueprint(blueprint.Id)).BlueprintLocked);
        rig.Now += (ManufacturingSeconds + 1) * 1000L;
        await rig.Scheduler.RunDueAsync();
        Assert.Equal(102, (await rig.JobRow(job)).Status);
    }

    [Fact]
    public async Task Readiness_is_idempotent_a_second_run_changes_nothing()
    {
        var (rig, _, job) = await InstallAsync();
        await using var _ = rig;
        rig.Now += (ManufacturingSeconds + 1) * 1000L;

        Assert.True(await rig.ReadyJobs.MarkReadyAsync(job, default));
        Assert.False(await rig.ReadyJobs.MarkReadyAsync(job, default));
        await rig.Scheduler.RunDueAsync();
        Assert.Equal(IndustryReadyJobs.StatusReady, (await rig.JobRow(job)).Status);
    }

    [Fact]
    public async Task The_durable_entry_survives_a_restart_and_readies_the_job_after_it()
    {
        var (rig, _, job) = await InstallAsync();
        await using var _ = rig;
        rig.Now += (ManufacturingSeconds + 1) * 1000L;

        await rig.RestartAndRunDueAsync();

        Assert.Equal(IndustryReadyJobs.StatusReady, (await rig.JobRow(job)).Status);
    }

    [Fact]
    public async Task The_startup_sweep_readies_an_overdue_job_whose_durable_entry_was_lost()
    {
        var (rig, _, job) = await InstallAsync();
        await using var _ = rig;
        Assert.True(await rig.Scheduler.CancelAsync(IndustryReadyJobs.ReadyKind, IndustryReadyJobs.KeyFor(job)));
        rig.Now += (ManufacturingSeconds + 1) * 1000L;

        Assert.Equal(1, await rig.ReadyJobs.SweepAsync(default));
        Assert.Equal(IndustryReadyJobs.StatusReady, (await rig.JobRow(job)).Status);
        Assert.Equal(0, await rig.ReadyJobs.SweepAsync(default));
    }

    [Fact]
    public async Task The_sweep_keeps_a_waiting_job_scheduled_and_does_not_ready_it_early()
    {
        var (rig, _, job) = await InstallAsync();
        await using var _ = rig;
        rig.Now += 60_000L;

        Assert.Equal(0, await rig.ReadyJobs.SweepAsync(default));
        Assert.Equal(1, (await rig.JobRow(job)).Status);
        Assert.NotNull(await rig.Scheduler.FindAsync(IndustryReadyJobs.ReadyKind, IndustryReadyJobs.KeyFor(job)));
    }

    [PgFact]
    public async Task The_sweep_restores_only_missing_timers_without_rewriting_existing_rows()
    {
        var (rig, _, job) = await InstallAsync();
        await using var fixture = rig;
        var owner = await rig.Owner();
        var blueprint = await rig.Give(owner, Blueprint, 1, blueprint: true);
        await rig.Give(owner, 38, 86);
        var missing = await rig.Install(owner, blueprint, IndustryRules.Manufacturing);
        var missingKey = IndustryReadyJobs.KeyFor(missing);
        Assert.True(await rig.Scheduler.CancelAsync(IndustryReadyJobs.ReadyKind, missingKey));
        var deadline = rig.Now + ManufacturingSeconds * 1000L;
        rig.Now += 60_000L;

        await using var updatedAt = rig.Source.CreateCommand(
            $"SELECT updated_ms FROM {rig.SchedulerSchema}.jobs WHERE kind = $1 AND key = $2");
        updatedAt.Parameters.Add(new Npgsql.NpgsqlParameter { Value = IndustryReadyJobs.ReadyKind });
        updatedAt.Parameters.Add(new Npgsql.NpgsqlParameter { Value = IndustryReadyJobs.KeyFor(job) });
        var originalWrite = Assert.IsType<long>(await updatedAt.ExecuteScalarAsync());
        Assert.Equal(0, await rig.ReadyJobs.SweepAsync(default));
        Assert.Equal(originalWrite, Assert.IsType<long>(await updatedAt.ExecuteScalarAsync()));
        Assert.Equal(deadline, (await rig.Scheduler.FindAsync(IndustryReadyJobs.ReadyKind, missingKey))?.RunAtMs);
    }

    [PgFact]
    public async Task Only_the_offlined_service_pauses_its_jobs_and_the_remaining_time_survives_restart()
    {
        const int manufacturing = Eve.Structures.StructureServiceIds.ManufacturingBasic;
        const int copying = Eve.Structures.StructureServiceIds.LaboratoryCopying;
        await using var rig = await IndustryRig.CreateAsync();
        rig.Structure = true;
        rig.ServiceTaxRates = new Dictionary<int, decimal> { [manufacturing] = 0, [copying] = 0 };
        var owner = await rig.Owner();
        var manufacturingBlueprint = await rig.Give(owner, Blueprint, 1, blueprint: true);
        var copyingBlueprint = await rig.Give(owner, Blueprint, 1, blueprint: true);
        await rig.Give(owner, 38, 86);
        var job = await rig.Install(owner, manufacturingBlueprint, IndustryRules.Manufacturing);
        var other = await rig.Install(owner, copyingBlueprint, IndustryRules.Copying);
        rig.Now += 120_000L;
        await SetService(false);
        Assert.Equal(2, (await rig.JobRow(job)).Status);
        Assert.Equal(1, (await rig.JobRow(other)).Status);

        rig.Now += 600_000L;
        await rig.RestartAndRunDueAsync();
        Assert.Equal(0, await rig.ReadyJobs.SweepAsync(default));
        Assert.Equal(2, (await rig.JobRow(job)).Status);
        Assert.Equal(3, (await rig.JobRow(other)).Status);
        var pausedError = await Assert.ThrowsAsync<IndustryJobUserErrorException>(() => rig.Complete(owner, job));
        Assert.Equal("IndustryJobPaused", pausedError.MessageKey);

        await SetService(true);
        Assert.Equal(1, (await rig.JobRow(job)).Status);
        var timer = await rig.Scheduler.FindAsync(IndustryReadyJobs.ReadyKind, IndustryReadyJobs.KeyFor(job));
        Assert.Equal(rig.Now + 480_000L, timer?.RunAtMs);
        rig.Now += 479_999L;
        await rig.RestartAndRunDueAsync();
        Assert.Equal(1, (await rig.JobRow(job)).Status);
        rig.Now++;
        await rig.RestartAndRunDueAsync();
        Assert.Equal(3, (await rig.JobRow(job)).Status);

        rig.OfflineFacilityId = rig.Station.Id;
        await SetService(false);
        Assert.Equal(3, (await rig.JobRow(job)).Status);
        await rig.Complete(owner, job);
        Assert.Equal(101, (await rig.JobRow(job)).Status);

        async Task SetService(bool online)
        {
            await using var connection = await rig.Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await rig.ReadyJobs.ChangeStructureServiceAsync(connection, transaction, rig.Station.Id, manufacturing,
                online, rig.Now, default);
            await transaction.CommitAsync();
        }
    }
}
