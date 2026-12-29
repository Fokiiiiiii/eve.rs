using Eve.Crimewatch;
using Eve.Data;
using Npgsql;
using Xunit;

namespace Eve.Services.Crimewatch.Tests;

public sealed class SecurityPenaltyUpgradeTests
{
    [Fact]
    public void Legacy_rows_are_copied_before_the_released_item_key_migration()
    {
        var names = PgCrimewatchStore.MigrationSet().Select(migration => migration.Name).Order(StringComparer.Ordinal).ToList();
        var preserve = names.IndexOf("0009z_preserve_legacy_security_penalties");
        var convert = names.IndexOf("0010_security_status_penalty_target_items");
        Assert.True(preserve >= 0 && convert > preserve);
    }

    [PgFact]
    public async Task Legacy_penalty_is_preserved_across_the_item_key_upgrade()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        var schema = $"crime_upgrade_{Guid.NewGuid():N}";
        try
        {
            var old = PgCrimewatchStore.MigrationSet().Where(m => string.CompareOrdinal(m.Name, "0010") < 0
                && m.Name != "0009z_preserve_legacy_security_penalties");
            await Migrations.ApplyAsync(source, schema, old);
            await using (var command = source.CreateCommand($"""
                INSERT INTO {schema}.security_status_penalty_memory
                    (attacker_character_id, target_character_id, offense_level, expires_at_ms)
                VALUES (10, 20, 0, 60000)
                """))
                await command.ExecuteNonQueryAsync();
            await PgCrimewatchStore.MigrateAsync(source, schema);
            var store = new PgCrimewatchStore(source, schema);
            var applied = 0;
            Task Apply(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
            {
                applied++;
                return Task.CompletedTask;
            }
            Assert.False(await store.TryRememberSecurityStatusPenaltyAsync(10, 20, 100, false, 90000, 30000, Apply));
            Assert.Equal(0, applied);
            Assert.True(await store.TryRememberSecurityStatusPenaltyAsync(10, 20, 100, true, 90000, 30000, Apply));
            Assert.True(await store.TryRememberSecurityStatusPenaltyAsync(10, 20, 100, false, 120000, 60000, Apply));
            Assert.Equal(2, applied);
        }
        finally
        {
            await using var command = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await command.ExecuteNonQueryAsync();
        }
    }

    [PgFact]
    public async Task Upgrade_after_item_migration_keeps_current_penalty_rows()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        var schema = $"crime_current_{Guid.NewGuid():N}";
        try
        {
            await Migrations.ApplyAsync(source, schema, PgCrimewatchStore.MigrationSet()
                .Where(m => m.Name != "0009z_preserve_legacy_security_penalties"));
            await using (var command = source.CreateCommand($"""
                INSERT INTO {schema}.security_status_penalty_memory
                    (attacker_character_id, target_item_id, target_kind, expires_at_ms)
                VALUES (10, 100, 0, 60000)
                """))
                await command.ExecuteNonQueryAsync();
            await PgCrimewatchStore.MigrateAsync(source, schema);
            var store = new PgCrimewatchStore(source, schema);
            Assert.False(await store.TryRememberSecurityStatusPenaltyAsync(10, 20, 100, false, 90000, 30000,
                (_, _, _) => Task.CompletedTask));
        }
        finally
        {
            await using var command = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await command.ExecuteNonQueryAsync();
        }
    }
}
