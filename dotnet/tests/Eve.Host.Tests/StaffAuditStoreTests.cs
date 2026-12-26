using Eve.Data;
using Eve.Host.Persistence;
using Eve.Identity;
using Eve.Marshal;
using Eve.Services;
using Npgsql;

namespace Eve.Host.Tests;

public sealed class StaffAuditStoreTests
{
    [PgFact]
    public async Task Staff_action_is_recorded_before_execution_and_updated_in_place()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        var schema = "staff_audit_" + Guid.NewGuid().ToString("N");
        await PgAccountDirectory.MigrateAsync(source, schema);
        try
        {
            var audit = new StaffAuditStore(source, schema);
            var session = new ClientSession { UserId = 12, CharacterId = 42 };
            var call = new ServiceCall { Session = session, Method = "SlashCmd", Args = [] };
            var answer = await audit.RunAsync(call, "/createitem", "601 1", async () =>
            {
                await using var pending = source.CreateCommand($"SELECT result FROM {schema}.staff_action_audit");
                Assert.Equal("started", await pending.ExecuteScalarAsync());
                return new PyLong(6001);
            });
            Assert.Equal(new PyLong(6001), answer);
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await audit.RunAsync(call,
                "/load", "me 601 1", () => throw new InvalidOperationException()));

            await using var rows = source.CreateCommand(
                $"SELECT account_id, character_id, command, target, result, occurred_at FROM {schema}.staff_action_audit ORDER BY id");
            await using var reader = await rows.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(12, reader.GetInt64(0));
            Assert.Equal(42, reader.GetInt64(1));
            Assert.Equal("/createitem", reader.GetString(2));
            Assert.Equal("601 1", reader.GetString(3));
            Assert.Equal("returned: 6001", reader.GetString(4));
            Assert.False(reader.IsDBNull(5));
            Assert.True(await reader.ReadAsync());
            Assert.Equal("/load", reader.GetString(2));
            Assert.Equal("threw: InvalidOperationException", reader.GetString(4));
            Assert.False(await reader.ReadAsync());
        }
        finally
        {
            await using var drop = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }
}
