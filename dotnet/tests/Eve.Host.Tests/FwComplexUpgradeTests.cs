using Eve.Content;
using Eve.Data;
using Eve.Events;
using Eve.FactionWarfare;
using Eve.Scheduler;
using Npgsql;
using Xunit;

namespace Eve.Host.Tests;

public sealed class FwComplexUpgradeTests
{
    [PgFact]
    public async Task Upgrade_reconciles_orphan_dungeons_transactionally_without_touching_live_sites()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        var suffix = Guid.NewGuid().ToString("N");
        var fwSchema = $"fwu_{suffix}";
        var contentSchema = $"contentu_{suffix}";
        var schedulerSchema = $"scheduleru_{suffix}";
        var eventSchema = $"eventu_{suffix}";
        try
        {
            await Migrations.ApplyAsync(source, fwSchema, FwStore.MigrationSet().Where(m => string.CompareOrdinal(m.Name, "0012") < 0));
            await ContentRuntime.MigrateAsync(source, contentSchema);
            await DurableScheduler.MigrateAsync(source, schedulerSchema);
            await EventBus.MigrateAsync(source, eventSchema);
            await using var scheduler = new DurableScheduler(source, () => 1000, schema: schedulerSchema);
            var events = new EventBus(source, scheduler, schema: eventSchema);
            var content = new ContentRuntime(source, scheduler, events, contentSchema);
            var store = new FwStore(source, fwSchema);
            var definition = new ContentDefinition("dungeon", "test", [new ObjectiveDef("stay", "manual")]);
            long orphan, live, battlefield;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await store.SeedSystemsAsync(connection, transaction, [new FwSystem(300001, 1, 500001, 0, 0, 0)]);
                orphan = (await content.StartSnapshotAsync(connection, transaction, definition, 0, new { }, "factionwarfare:41", 60000, CancellationToken.None)).Id;
                battlefield = (await content.StartSnapshotAsync(connection, transaction, definition, 0, new { }, "factionwarfare:battlefield:1", 60000, CancellationToken.None)).Id;
                await using var command = new NpgsqlCommand($"""
                    INSERT INTO {fwSchema}.fw_complexes (complex_id, solar_system_id, size, spawned_ms, instance_id)
                    VALUES (41, 300001, 1, 0, $1)
                    """, connection, transaction);
                command.Parameters.AddWithValue(orphan);
                await command.ExecuteNonQueryAsync();
                await transaction.CommitAsync();
            }
            await FwStore.MigrateAsync(source, fwSchema);
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                live = (await content.StartSnapshotAsync(connection, transaction, definition, 0, new { }, "factionwarfare:42", 60000, CancellationToken.None)).Id;
                await using var command = new NpgsqlCommand($"""
                    INSERT INTO {fwSchema}.fw_complexes (complex_id, solar_system_id, size, spawned_ms, instance_id)
                    VALUES (42, 300001, 1, 0, $1)
                    """, connection, transaction);
                command.Parameters.AddWithValue(live);
                await command.ExecuteNonQueryAsync();
                await transaction.CommitAsync();
            }
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await FwComplexSites.ReconcileOrphanedComplexesAsync(connection, transaction, store, content, CancellationToken.None);
                await transaction.RollbackAsync();
            }
            Assert.Equal("active", (await content.GetAsync(orphan))!.State);
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await FwComplexSites.ReconcileOrphanedComplexesAsync(connection, transaction, store, content, CancellationToken.None);
                await transaction.CommitAsync();
            }
            Assert.Equal("abandoned", (await content.GetAsync(orphan))!.State);
            Assert.Equal("active", (await content.GetAsync(live))!.State);
            Assert.Equal("active", (await content.GetAsync(battlefield))!.State);
        }
        finally
        {
            await using var connection = await source.OpenConnectionAsync();
            foreach (var schema in new[] { fwSchema, contentSchema, schedulerSchema, eventSchema })
            {
                await using var command = new NpgsqlCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE", connection);
                await command.ExecuteNonQueryAsync();
            }
        }
    }
}
