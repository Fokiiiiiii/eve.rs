using Eve.Data;
using Npgsql;

namespace Eve.Agents.Tests;

public class ResearchProjectStoreTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 11, 12, 0, 0, TimeSpan.Zero);
    private const long Character = 140000031;
    private const long AgentA = 3009318;
    private const long AgentB = 3009320;
    private const long Skill = 3380;

    [Fact]
    public void Accrual_does_not_subtract_points_before_the_saved_anchor()
    {
        var project = new ResearchProject(Character, AgentA, Skill, Start, 24, 6);
        Assert.Equal(6, ResearchProjectStore.AccruedPoints(project, Start.AddDays(-1)));
        Assert.Equal(6, ResearchProjectStore.AccruedPoints(project, Start));
        Assert.Equal(30, ResearchProjectStore.AccruedPoints(project, Start.AddDays(1)));
    }

    [PgFact]
    public async Task A_rebase_before_the_saved_anchor_does_not_accrue_the_same_time_twice()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        var schema = "rsp_" + Guid.NewGuid().ToString("N")[..12];
        try
        {
            await ResearchProjectStore.MigrateAsync(source, schema);
            var store = new ResearchProjectStore(source, schema);
            var project = new ResearchProject(Character, AgentA, Skill, Start, 24, 100);
            await store.StartAsync(project, maxConcurrent: 1);
            await using var connection = await source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await store.LockAsync(connection, transaction, Character);
            await store.RebaseAsync(connection, transaction, project with { StartedAt = Start.AddDays(-1), RemainderPoints = 50 });
            await transaction.CommitAsync();

            var saved = Assert.IsType<ResearchProject>(await store.ReadAsync(Character, AgentA));
            Assert.Equal(Start, saved.StartedAt);
            Assert.Equal(50, ResearchProjectStore.AccruedPoints(saved, Start));
            Assert.Equal(74, ResearchProjectStore.AccruedPoints(saved, Start.AddDays(1)));
        }
        finally
        {
            await using var connection = await source.OpenConnectionAsync();
            await using var drop = new NpgsqlCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE", connection);
            await drop.ExecuteNonQueryAsync();
        }
    }

    [PgFact]
    public async Task A_project_accrues_its_remainder_and_the_rate_and_survives_a_restart()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        var schema = "rsp_" + Guid.NewGuid().ToString("N")[..12];
        try
        {
            await ResearchProjectStore.MigrateAsync(source, schema);
            var store = new ResearchProjectStore(source, schema);
            await store.StartAsync(new ResearchProject(Character, AgentA, Skill, Start, 24.0, 0), maxConcurrent: 1);

            var restarted = new ResearchProjectStore(source, schema);
            var project = Assert.IsType<ResearchProject>(await restarted.ReadAsync(Character, AgentA));
            Assert.Equal((Skill, 24.0, Start), (project.SkillTypeId, project.PointsPerDay, project.StartedAt));
            Assert.Equal(48.0, ResearchProjectStore.AccruedPoints(project, Start.AddDays(2)), 9);
            Assert.Equal(0.0, ResearchProjectStore.AccruedPoints(project, Start), 9);
        }
        finally
        {
            await using var connection = await source.OpenConnectionAsync();
            await using var drop = new NpgsqlCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE", connection);
            await drop.ExecuteNonQueryAsync();
        }
    }

    [PgFact]
    public async Task A_start_over_the_slot_limit_or_with_the_same_agent_is_refused_and_writes_nothing()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        var schema = "rsp_" + Guid.NewGuid().ToString("N")[..12];
        try
        {
            await ResearchProjectStore.MigrateAsync(source, schema);
            var store = new ResearchProjectStore(source, schema);
            await store.StartAsync(new ResearchProject(Character, AgentA, Skill, Start, 10.0, 0), maxConcurrent: 1);

            var limit = await Assert.ThrowsAsync<ResearchRefusedException>(() =>
                store.StartAsync(new ResearchProject(Character, AgentB, Skill, Start, 10.0, 0), maxConcurrent: 1));
            Assert.Equal("too_many_projects", limit.Reason);

            var same = await Assert.ThrowsAsync<ResearchRefusedException>(() =>
                store.StartAsync(new ResearchProject(Character, AgentA, Skill, Start, 10.0, 0), maxConcurrent: 5));
            Assert.Equal("already_researching", same.Reason);

            var rows = await store.ReadAllAsync(Character);
            Assert.Equal(new[] { AgentA }, rows.Select(row => row.AgentId).ToArray());
        }
        finally
        {
            await using var connection = await source.OpenConnectionAsync();
            await using var drop = new NpgsqlCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE", connection);
            await drop.ExecuteNonQueryAsync();
        }
    }

    [PgFact]
    public async Task Cancelling_deletes_the_project_and_its_points_are_gone()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        var schema = "rsp_" + Guid.NewGuid().ToString("N")[..12];
        try
        {
            await ResearchProjectStore.MigrateAsync(source, schema);
            var store = new ResearchProjectStore(source, schema);
            await store.StartAsync(new ResearchProject(Character, AgentA, Skill, Start, 10.0, 0), maxConcurrent: 1);

            Assert.True(await store.CancelAsync(Character, AgentA));
            Assert.False(await store.CancelAsync(Character, AgentA));
            Assert.Null(await store.ReadAsync(Character, AgentA));
            // A new start is allowed again, from zero points.
            var again = await store.StartAsync(new ResearchProject(Character, AgentA, Skill, Start.AddDays(1), 10.0, 0), maxConcurrent: 1);
            Assert.Equal(0.0, again.RemainderPoints, 9);
        }
        finally
        {
            await using var connection = await source.OpenConnectionAsync();
            await using var drop = new NpgsqlCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE", connection);
            await drop.ExecuteNonQueryAsync();
        }
    }
}
