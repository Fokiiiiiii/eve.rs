using Eve.Data;
using Eve.Fitting;
using Npgsql;
using Xunit;

namespace Eve.Services.Space.Tests;

public sealed class GhostRevisionRetryTests
{
    [PgFact]
    public async Task Cached_blast_cannot_overwrite_a_newer_condition_after_transaction_failure_and_restart()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        var suffix = Guid.NewGuid().ToString("N");
        var siteSchema = $"ghost_site_{suffix}";
        var fittingSchema = $"ghost_fit_{suffix}";
        try
        {
            await SiteContainerStore.MigrateAsync(source, siteSchema);
            await PgModuleStateStore.MigrateAsync(source, fittingSchema);
            var sites = new SiteContainerStore(source, siteSchema);
            var conditions = new PgModuleStateStore(source, fittingSchema);
            const long site = 100, ship = 200;
            var original = await sites.GhostRevisionsAsync(site, 1000, async token =>
                new Dictionary<long, long> { [ship] = await conditions.ShipConditionRevisionAsync(ship, token) });
            var blast = new ShipCondition(0.5, 0.4, 0.3, 0.2, false);
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                Assert.True(await conditions.TrySetShipConditionAsync(connection, transaction, ship, original[ship], blast));
                await sites.RemoveGhostRevisionsAsync(connection, transaction, site, CancellationToken.None);
                await transaction.RollbackAsync();
            }
            var newer = new ShipCondition(0.1, 0.8, 0.9, 0.1, false);
            await conditions.SetShipConditionAsync(ship, newer);
            sites = new SiteContainerStore(source, siteSchema);
            var saved = await sites.GhostRevisionsAsync(site, 2000,
                _ => throw new InvalidOperationException("The original revision must be reused."));
            Assert.Equal(0, saved[ship]);
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                Assert.False(await conditions.TrySetShipConditionAsync(connection, transaction, ship, saved[ship], blast));
                await sites.RemoveGhostRevisionsAsync(connection, transaction, site, CancellationToken.None);
                await transaction.CommitAsync();
            }
            Assert.Equal(newer, await conditions.ShipConditionAsync(ship));
        }
        finally
        {
            await using var connection = await source.OpenConnectionAsync();
            foreach (var schema in new[] { siteSchema, fittingSchema })
            {
                await using var command = new NpgsqlCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE", connection);
                await command.ExecuteNonQueryAsync();
            }
        }
    }
}
