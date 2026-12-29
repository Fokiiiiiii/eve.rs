using System.Text.Json.Nodes;
using Eve.Data;
using Eve.Events;
using Eve.Scheduler;
using Eve.Ships;
using Npgsql;

namespace Eve.Host.Tests;

public sealed class SovDevelopmentIndexTests
{
    private const long Day = 86_400_000;
    private static readonly long Eleven = new DateTimeOffset(2026, 12, 24, 11, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

    [Fact]
    public void The_daily_loss_is_taken_at_eleven_also_for_days_nobody_looked()
    {
        Assert.Equal(Eleven, SovIndexRules.LossTimeBefore(Eleven));
        Assert.Equal(Eleven - Day, SovIndexRules.LossTimeBefore(Eleven - 1));
        var points = new SovIndexPoints(10_000_000, 3_000_000, 5, 6, Eleven);
        Assert.Equal(points, SovIndexRules.Settle(points, Eleven + Day - 1, 1));
        Assert.Equal(new SovIndexPoints(7_600_000, 600_000, 0, 0, Eleven + Day), SovIndexRules.Settle(points, Eleven + Day, 1));
        Assert.Equal(new SovIndexPoints(2_800_000, 0, 0, 0, Eleven + 3 * Day), SovIndexRules.Settle(points, Eleven + 3 * Day + 5, 1));
        Assert.Equal(10_000_000, SovIndexRules.Settle(points, Eleven + 900 * Day, 0).Military);
        Assert.Equal(SovIndexRules.MaxPoints, SovIndexRules.Add(points, long.MaxValue / 4, 0).Military);
        Assert.Throws<InvalidOperationException>(() => SovDevelopmentIndexRates.FromEnvironment(_ => "-1"));
        Assert.Equal(new SovDevelopmentIndexRates(), SovDevelopmentIndexRates.FromEnvironment(_ => null));
    }

    [PgFact]
    public async Task Kills_and_mining_raise_the_indices_of_a_claimed_system_only()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        var suffix = Guid.NewGuid().ToString("N")[..12];
        var (schedulerSchema, eventsSchema, schema) = ($"sovidx_s_{suffix}", $"sovidx_e_{suffix}", $"sovidx_{suffix}");
        try
        {
            var now = Eleven + 1000;
            await DurableScheduler.MigrateAsync(source, schedulerSchema);
            await EventBus.MigrateAsync(source, eventsSchema);
            await SovDevelopmentIndex.MigrateAsync(source, schema);
            await using var scheduler = new DurableScheduler(source, () => now, schema: schedulerSchema);
            var bus = new EventBus(source, scheduler, schema: eventsSchema);
            var table = JsonNode.Parse("""
                {"systems":{
                  "30000001":{"solarSystemID":30000001,"allianceID":99000001,"infrastructureHubID":7,"devIndices":{"militaryPoints":100,"industrialPoints":0,"claimedForDays":3}},
                  "30000002":{"solarSystemID":30000002,"allianceID":null,"infrastructureHubID":null}}}
                """)!.AsObject();
            table["systems"]!["30000001"]!["claimTime"] = DateTimeOffset.FromUnixTimeMilliseconds(Eleven - 3 * Day).ToFileTime();
            Task<JsonObject> Read(string name, CancellationToken token) => Task.FromResult(table);
            var notified = new List<int>();
            var index = new SovDevelopmentIndex(source, Read, (_, _) => Task.FromResult(0.1), () => now, new SovDevelopmentIndexRates(), schema, notified.Add);
            index.Attach(bus);
            await bus.PumpAsync();
            Task KillAsync(int system, long pilot, decimal bounty) =>
                bus.PublishAsync("npc.killed", new { characterId = pilot, typeId = 1, profile = "rat", solarSystemId = system, shipId = 5, site = (long?)null, bounty });

            await KillAsync(30_000_001, 9, 5000);
            await KillAsync(30_000_001, 9, 5000);
            await KillAsync(30_000_001, 9, 0);    // no bounty
            await KillAsync(30_000_001, 0, 5000); // not killed by a pilot
            await KillAsync(30_000_002, 9, 5000); // nobody holds the system
            await bus.PublishAsync(OreMinedEvent.Topic, new OreMinedEvent(9, 1, 30_000_001, 5, 1, 1, 1, default, 1230, "ore", 2_000_000, 0, 0));
            await bus.PumpAsync();

            Assert.Equal([30_000_001, 30_000_001, 30_000_001], notified);
            var points = Assert.Single(await index.ReadAsync());
            Assert.Equal(30_000_001, points.Key);
            Assert.Equal((80_100, 4_000_000), (points.Value.Military, points.Value.Industrial));
            var model = new PersistenceSovFwReadModel(Read, (_, _) => throw new InvalidOperationException(), index,
                nowUnixMs: () => now);
            var all = await model.ReadAllDevelopmentIndicesAsync(CancellationToken.None);
            Assert.Equal([(30_000_001L, 80_100L, 4_000_000L), (30_000_002L, 0L, 0L)], all.Select(row => (row.SolarSystemId, row.MilitaryPoints, row.IndustrialPoints)));
            var one = await model.ReadDevelopmentIndicesForSystemAsync(30_000_001, CancellationToken.None);
            Assert.Equal([(80_100L, false), (4_000_000L, true), (3 * 86_400L, false)], one.Select(value => (value.Points, value.Increasing)));

            now += Day;
            Assert.Equal((0, 1_600_000), (await index.ReadAsync())[30_000_001] is var later ? (later.Military, later.Industrial) : default);
            await KillAsync(30_000_001, 9, 5000);
            await bus.PumpAsync();
            Assert.Equal(new SovIndexPoints(40_000, 1_600_000, 40_000, 0, Eleven + Day), (await index.ReadAsync())[30_000_001]);
            Assert.False(await index.BoostAsync(30_000_002, default));
            Assert.True(await index.BoostAsync(30_000_001, default));
            var boosted = await model.ReadDevelopmentIndicesForSystemAsync(30_000_001, default);
            Assert.Equal([SovIndexRules.MaxPoints, SovIndexRules.MaxPoints, 4 * 86_400L], boosted.Select(row => row.Points));
        }
        finally
        {
            foreach (var name in new[] { schedulerSchema, eventsSchema, schema })
            {
                await using var drop = source.CreateCommand($"DROP SCHEMA IF EXISTS {name} CASCADE");
                await drop.ExecuteNonQueryAsync();
            }
        }
    }
}
