using Eve.Dogma;
using Eve.Marshal;
using Eve.Scheduler;
using Eve.Universe;
using Npgsql;

namespace Eve.Host.Tests;

public sealed class RoamingWeatherTests
{
    private static readonly StargateGraph Gates = new([(1, 2), (2, 3), (3, 4), (4, 5)]);
    private static readonly SolarSystemCatalog Systems = new(Enumerable.Range(1, 5)
        .Select(id => new SolarSystemInfo(id, "", 1, 1, -0.5)));
    private static readonly RoamingWeatherPhase[] Plan =
    [
        new(1_000, 2_000, 2, 56057, 1, 2),
        new(2_000, 3_000, 3, 56057, 1, 2),
    ];

    [Fact]
    public void Roaming_weather_map_and_dogma_share_the_same_footprint_as_the_centre_moves()
    {
        long now = 999;
        var statics = ElectricalStormDogma();
        var weather = new RoamingWeather(Plan, Gates, Systems, Beacons(), () => now);
        var ship = new DogmaWorld(statics, shipId: 10);
        ship.Add(new DogmaItem(10, 587, 1, 0));
        Assert.Empty(weather.EffectsFor(2));
        Assert.Equal(1_000L, weather.NextChangeAfter(now));

        now = 1_000;
        Assert.Equal(56057, Assert.Single(weather.EffectsFor(2)).Id);
        ship.SetBuffs(10, weather.EffectsFor(1));
        Assert.Equal(75, ship.Get(10, 55), 9);
        Assert.Equal(56057, Assert.Single(weather.EffectsFor(3)).Id);
        Assert.Equal(56064, Assert.Single(weather.EffectsFor(4)).Id);
        Assert.Empty(weather.EffectsFor(5));
        var rowset = weather.MapRows();
        var row = Assert.IsType<PyDict>(Assert.IsType<PyObject>(rowset).Args);
        var lines = Assert.IsType<PyList>(row.Entries.Single(entry => entry.Key == new PyStr("lines")).Value);
        Assert.Equal(new PyInt(100), Assert.IsType<PyTuple>(lines.Items[1]).Items[1]);

        now = 2_000;
        Assert.Equal(56064, Assert.Single(weather.EffectsFor(1)).Id);
        ship.SetBuffs(10, weather.EffectsFor(1));
        Assert.Equal(90, ship.Get(10, 55), 9);
        Assert.Equal(56057, Assert.Single(weather.EffectsFor(3)).Id);
        Assert.Equal(56064, Assert.Single(weather.EffectsFor(5)).Id);
        Assert.Equal(new[] { 1, 4, 5 }, weather.ChangedSystems(1_999, now).Order());

        now = 3_000;
        Assert.Empty(weather.EffectsFor(3));
        ship.SetBuffs(10, weather.EffectsFor(1));
        Assert.Equal(100, ship.Get(10, 55), 9);
        Assert.Null(weather.NextChangeAfter(now));
    }

    [PgFact]
    public async Task Roaming_weather_retries_only_failed_ships_with_the_effect_at_retry_time()
    {
        await using var source = NpgsqlDataSource.Create(Eve.Data.PgConnection.ForTest(
            Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        var schema = "weather_" + Guid.NewGuid().ToString("N");
        await DurableScheduler.MigrateAsync(source, schema);
        long now = 1_000;
        try
        {
            await using (var scheduler = new DurableScheduler(source, () => now, schema: schema))
            {
                var weather = await RoamingWeather.StartAsync(scheduler,
                    System.Text.Json.JsonSerializer.Serialize(Plan, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)),
                    Gates, Systems, _ => Task.FromResult(Beacons()), _ => [], (_, _, _) => Task.CompletedTask);
                Assert.Equal(56057, Assert.Single(weather.EffectsFor(1)).Id);
            }

            var attempts = new System.Collections.Concurrent.ConcurrentDictionary<ulong, int>();
            var effects = new System.Collections.Concurrent.ConcurrentDictionary<ulong, int[]>();
            effects[1] = [56057];
            await using var restarted = new DurableScheduler(source, () => now, new SchedulerOptions { Concurrency = 1 }, schema);
            RoamingWeather? recovered = null;
            recovered = await RoamingWeather.StartAsync(restarted, "", Gates, Systems,
                _ => Task.FromResult(Beacons()), affected => [.. affected.Select(id => ((ulong)id, (long)id))],
                (pilot, _, _) =>
                {
                    var attempt = attempts.AddOrUpdate(pilot, 1, (_, count) => count + 1);
                    if (pilot == 1 && attempt == 1)
                        throw new InvalidOperationException("Transient ship refresh failure");
                    effects[pilot] = [.. recovered!.EffectsFor((int)pilot).Select(effect => effect.Id)];
                    return Task.CompletedTask;
                });
            Assert.Equal(56057, Assert.Single(recovered.EffectsFor(1)).Id);
            now = 2_000;
            await restarted.RunDueAsync();
            Assert.Equal(new ulong[] { 1, 4, 5 }, attempts.Keys.Order());
            Assert.Equal(new[] { 56057 }, effects[1]);
            Assert.Equal(new[] { 56064 }, effects[5]);

            now = 3_000;
            await restarted.RunDueAsync();
            Assert.Equal(2, attempts[1]);
            Assert.Equal(2, attempts[5]);
            Assert.All(effects.Values, value => Assert.Empty(value));
        }
        finally
        {
            await using var drop = source.CreateCommand($"DROP SCHEMA {schema} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static IReadOnlyDictionary<int, EffectDef> Beacons()
    {
        var statics = ElectricalStormDogma();
        return new[] { 56057, 56064 }.ToDictionary(id => id,
            id => Assert.IsType<EffectDef>(SystemEnvironment.EffectOf(statics, id)));
    }

    private static DogmaStatic ElectricalStormDogma() => new([], [
        new EffectDef(8111, "systemElectricalStorm", EffectDef.System,
            [new Modifier(ModifierFunc.Item, "shipID", Operation.PostMul, 55, 1500)]),
    ], [
        new TypeDef(587, 25, 6, new Dictionary<int, double> { [55] = 100 }, []),
        new TypeDef(56057, 920, 2, new Dictionary<int, double> { [1500] = 0.75 }, [8111]),
        new TypeDef(56064, 920, 2, new Dictionary<int, double> { [1500] = 0.9 }, [8111]),
    ]);
}
