using Eve.Scheduler;
using Eve.Universe;
using Npgsql;

namespace Eve.Wormholes.Tests;

/// <summary>The host's view of the world: the ends it places (body IDs, far ends, positions), the generation once, and the transit's capture.</summary>
public sealed class WormholeWorldTests
{
    private static WormholeWorld WorldOf(Rig rig) =>
        new(rig.Source, rig.Scheduler, rig.WormholeSchema, rig.Types, rig.Classes, WormholePlannerTests.World());

    [Fact]
    public void The_exit_is_a_k162_and_uses_the_connection_types_mass_limit()
    {
        using var source = NpgsqlDataSource.Create("Host=localhost");
        var scheduler = new DurableScheduler(source, () => 1_000_000, new SchedulerOptions { Concurrency = 1 });
        var world = new WormholeWorld(source, scheduler, WormholeStore.DefaultSchema,
            WormholePlannerTests.Types(), WormholePlannerTests.Classes(), WormholePlannerTests.World());
        var connection = new StoredConnection(7, 31000001, 30000001, 1001, "AAA", true, 5e8, 5e8,
            1_000_000, 4_600_000, true, 42);

        var entrance = world.EndOf(connection, far: false);
        var exit = world.EndOf(connection, far: true);

        Assert.Equal(("Wormhole AAA", 1001), (entrance.Name, entrance.TypeId));
        Assert.Equal(("Wormhole K162", 30831), (exit.Name, exit.TypeId));
        Assert.Equal(100_000_000d, exit.MaxJumpMass);
        Assert.Equal(entrance.MaxShipJumpMassCategory, exit.MaxShipJumpMassCategory);
    }

    private static WormholeType RegeneratingType =>
        new(34134, 1, 270, 3_000_000_000, 3_000_000_000, 5_000_000, 0);

    [Theory]
    [InlineData(1_499_000_000d, 28_799, 0.4)]
    [InlineData(1_499_000_000d, 28_800, 0.7)]
    [InlineData(2_999_000_000d, 28_799, 0.7)]
    [InlineData(2_999_000_000d, 28_800, 1.0)]
    public void Regenerating_wormhole_mouths_show_the_current_size(double massAfterTransit, long elapsedMs, double size)
    {
        const long created = 1_000_000;
        const long massUpdated = created + 30_000;
        var type = RegeneratingType;
        using var source = NpgsqlDataSource.Create("Host=localhost");
        var scheduler = new DurableScheduler(source, () => massUpdated + elapsedMs, new SchedulerOptions { Concurrency = 1 });
        var world = new WormholeWorld(source, scheduler, WormholeStore.DefaultSchema,
            new Dictionary<int, WormholeType> { [type.TypeId] = type }, WormholePlannerTests.Classes(), WormholePlannerTests.World());
        var connection = new StoredConnection(7, 31000001, 31000002, type.TypeId, "E004", false, massAfterTransit,
            3_000_000_000, created, WormholeLifecycle.ExpiresAt(created, type), true, 42)
        {
            MassUpdatedMs = massUpdated,
        };

        Assert.Equal(size, world.EndOf(connection, far: false).Size);
        Assert.Equal(size, world.EndOf(connection, far: true).Size);
    }

    [PgFact]
    public async Task Wormhole_regeneration_refreshes_both_ends_after_restart_and_is_applied_before_the_next_jump()
    {
        var type = RegeneratingType;
        await using var rig = await Rig.CreateAsync(new Dictionary<int, WormholeType> { [type.TypeId] = type },
            WormholePlannerTests.Classes());
        var world = WorldOf(rig);
        var id = await rig.OpenAsync(new PlannedConnection(31000001, 31000002, "E004", type.TypeId, 3_000_000_000, 42),
            isStatic: false);
        var first = await world.AttemptJumpAsync(id * 2, 31000001, 90_000_001, 1_000_000, rig.Now,
            _ => Task.FromResult(true));
        Assert.True(first.Accepted);
        Assert.Equal(2_999_000_000d, first.Transit!.MassKg);

        rig.Restart();
        world = WorldOf(rig);
        var synced = 0;
        rig.Jobs.SlimStateSyncRequested += async (connectionId, token) =>
        {
            Assert.Equal(id, connectionId);
            var ends = await world.EndsForConnectionAsync(connectionId, token);
            Assert.Equal(2, ends.Count);
            Assert.All(ends, end => Assert.Equal(1.0, end.Size));
            synced++;
        };
        rig.Now += 28_799;
        await rig.Scheduler.RunDueAsync();
        Assert.Equal(0, synced);

        rig.Now++;
        await rig.Scheduler.RunDueAsync();
        Assert.Equal(1, synced);

        var preview = await world.PreviewAsync(id, 1_000_000);
        Assert.Equal(2_999_000_000d, preview!.MassKg);
        var second = await world.AttemptJumpAsync(id * 2 + 1, 31000002, 90_000_002, 1_000_000, rig.Now,
            _ => Task.FromResult(true));
        Assert.True(second.Accepted);
        Assert.Equal(2_999_000_000d, second.Transit!.MassKg);
    }

    [PgFact]
    public async Task Each_connection_has_two_ends_that_lead_to_each_other_in_their_own_bodies_and_systems()
    {
        await using var rig = await Rig.CreateAsync(WormholePlannerTests.Types(), WormholePlannerTests.Classes());
        var world = WorldOf(rig);
        var id = await rig.OpenAsync(new PlannedConnection(31000001, 30000001, "AAA", 1001, 5e8, 42), isStatic: true);
        var stored = (await rig.ActiveFromAsync(31000001)).Single();

        var near = world.EndOf(stored, far: false);
        var far = world.EndOf(stored, far: true);

        Assert.Equal((id * 2, 31000001, id * 2 + 1, 30000001), (near.BodyId, near.SolarSystemId, near.DestinationEnd, near.DestinationSystemId));
        Assert.Equal((id * 2 + 1, 30000001, id * 2, 31000001), (far.BodyId, far.SolarSystemId, far.DestinationEnd, far.DestinationSystemId));
        Assert.Equal((7, 1), (near.DestinationClass, far.DestinationClass));
        Assert.Equal("Wormhole AAA", near.Name);
        Assert.Equal(("Wormhole K162", 30831), (far.Name, far.TypeId));
        Assert.Equal((988, 1001, WormholeWorld.EndRadiusMeters, 100_000_000d), (near.GroupId, near.TypeId, near.Radius, near.MaxJumpMass));
        Assert.Equal(WormholeWorld.EndPosition(42, far: true), near.DestinationPosition);
        Assert.Equal(WormholeWorld.EndPosition(42, far: false), far.DestinationPosition);
    }

    [PgFact]
    public async Task A_new_wormhole_is_full_size_whatever_mass_it_rolled_and_shrinks_against_its_own_total()
    {
        await using var rig = await Rig.CreateAsync(WormholePlannerTests.Types(), WormholePlannerTests.Classes());
        var world = WorldOf(rig);
        // 90% and 110% of the type's 1e9 stable mass, the two ends of the planner's roll
        var low = await rig.OpenAsync(new PlannedConnection(31000001, 30000001, "AAA", 1001, 9e8, 1), isStatic: true);
        var high = await rig.OpenAsync(new PlannedConnection(31000001, 30000002, "AAA", 1001, 1.1e9, 2), isStatic: false);
        var stored = (await rig.ActiveFromAsync(31000001)).ToDictionary(connection => connection.Id);

        Assert.Equal(9e8, stored[low].MaxStableMassKg);
        Assert.Equal(1.1e9, stored[high].MaxStableMassKg);
        Assert.Equal(1.0, world.EndOf(stored[low], far: false).Size);
        Assert.Equal(1.0, world.EndOf(stored[high], far: true).Size);

        // 1e8 is the individual limit; 9e8 - 1e8 is under 1 but over half of its own total
        Assert.Equal(TransitOutcome.Passed, (await rig.TransitAsync(low, 1e8)).Outcome);
        Assert.Equal(0.7, world.EndOf((await rig.ActiveFromAsync(31000001)).Single(connection => connection.Id == low), far: false).Size);
        for (var i = 0; i < 4; i++)
            await rig.TransitAsync(low, 1e8);
        // 4e8 left of 9e8 is under half
        Assert.Equal(0.4, world.EndOf((await rig.ActiveFromAsync(31000001)).Single(connection => connection.Id == low), far: false).Size);
    }

    [PgFact]
    public async Task A_jump_the_simulation_took_is_debited_and_polarized_even_when_the_caller_goes_away_after_it()
    {
        await using var rig = await Rig.CreateAsync(WormholePlannerTests.Types(), WormholePlannerTests.Classes());
        var world = WorldOf(rig);
        var id = await rig.OpenAsync(new PlannedConnection(31000001, 30000001, "AAA", 1001, 9e8, 1), isStatic: true);
        using var caller = new CancellationTokenSource();

        var attempt = await world.AttemptJumpAsync(id * 2, 31000001, 90_000_001, 4e7, rig.Now, _ =>
        {
            caller.Cancel();
            return Task.FromResult(true);
        }, caller.Token);

        Assert.Equal(WormholeJumpRejection.None, attempt.Rejection);
        var stored = (await rig.ActiveFromAsync(31000001)).Single();
        Assert.Equal(9e8 - 4e7, stored.MassKg);
        Assert.NotNull(await world.PolarizedUntilAsync(id * 2 + 1, 90_000_001, rig.Now));
    }

    [Fact]
    public void The_positions_are_fifty_kilometres_from_the_centre_on_the_seeded_bearing_and_the_far_end_uses_another_bearing()
    {
        var near = WormholeWorld.EndPosition(42, far: false);
        var far = WormholeWorld.EndPosition(42, far: true);

        Assert.Equal(WormholeWorld.EndOffsetMeters, Math.Sqrt(near[0] * near[0] + near[2] * near[2]), 6);
        Assert.Equal(0, near[1]);
        Assert.NotEqual(near, far);
        Assert.Equal(near, WormholeWorld.EndPosition(42, far: false));
    }

    [PgFact]
    public async Task The_world_is_generated_once_and_a_captured_collapse_is_not_published_until_the_caller_takes_it()
    {
        var types = new Dictionary<int, WormholeType>(WormholePlannerTests.Types())
        {
            [1001] = WormholePlannerTests.HighSecType with { MaxStableMinutes = 300 },
        };
        await using var rig = await Rig.CreateAsync(types, WormholePlannerTests.Classes());
        var world = WorldOf(rig);
        var published = new List<WormholeChange>();
        world.Changed += (change, _) =>
        {
            published.Add(change);
            return Task.CompletedTask;
        };

        await world.EnsureWorldAsync(7, rig.Now);
        await world.EnsureWorldAsync(7, rig.Now);
        var stored = await rig.ActiveFromAsync(31000001);
        Assert.Equal(2, stored.Count);
        Assert.Empty(published);
        foreach (var opened in stored)
        {
            var expiry = Assert.IsType<Eve.Scheduler.JobInfo>(await rig.Scheduler.FindAsync(WormholeJobs.ExpireKind, opened.Id.ToString()));
            Assert.Equal(opened.ExpiresMs, expiry.RunAtMs);
            using var payload = System.Text.Json.JsonDocument.Parse(expiry.PayloadJson);
            Assert.Equal(opened.Id, payload.RootElement.GetProperty("connectionId").GetInt64());
            Assert.Equal(opened.Seed, payload.RootElement.GetProperty("seed").GetUInt64());
            Assert.Null(await rig.Scheduler.FindAsync(WormholeJobs.SlimStateKind, $"{opened.Id}:1"));
            var lastHour = await rig.Scheduler.FindAsync(WormholeJobs.SlimStateKind, $"{opened.Id}:3");
            if (opened.TypeId == 1001)
            {
                var slimJob = Assert.IsType<Eve.Scheduler.JobInfo>(lastHour);
                Assert.Equal(opened.ExpiresMs - 60 * 60_000, slimJob.RunAtMs);
                using var slimPayload = System.Text.Json.JsonDocument.Parse(slimJob.PayloadJson);
                Assert.Equal(opened.Id, slimPayload.RootElement.GetProperty("connectionId").GetInt64());
            }
            else
                Assert.Null(lastHour);
        }

        var connection = stored.Single(c => c.TypeId == 1001);
        var captured = new List<WormholeChange>();
        var first = await world.TransitAsync(connection.Id, 5e7, rig.Now, captured.Add);
        Assert.Equal(TransitOutcome.Passed, first.Outcome);
        var refused = await world.TransitAsync(connection.Id, 1e12, rig.Now, captured.Add);
        Assert.Equal(TransitOutcome.Refused, refused.Outcome);
        Assert.Empty(captured);
        Assert.Empty(published);
    }
}
