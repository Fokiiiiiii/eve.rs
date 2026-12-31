using Eve.Data;
using Eve.Dogma;
using Eve.Macho;
using Npgsql;
using Eve.Marshal;
using Eve.Space;
using Eve.Universe;
using Eve.Wormholes;
using Eve.Services.Space;

namespace Eve.Services.Space.Tests;

/// <summary>
/// and the end the destination gets, the polarization of an end, and the collapse of an emptied connection taken out of the simulation.
/// </summary>
public sealed class WormholeJumpServiceTests
{
    private const int JSystem = 31_000_001, OtherJSystem = 31_000_002, KSystem = 30_000_001;

    private static WormholeType Type(int typeId, double maxStableMassKg, double maxJumpMassKg) => new(typeId, 7, 60, maxStableMassKg, 0, maxJumpMassKg, 302);

    private static void AssertWormholeNotice(MachoWrappedException error, string text)
    {
        Assert.Equal("CustomNotify", error.Error.UserErrorMessage);
        var header = Assert.IsType<PyTuple>(Assert.IsType<PyObjectEx>(error.Error.Payload).Header);
        var args = Assert.IsType<PyTuple>(header.Items[1]);
        Assert.Equal(new PyStr(text), Assert.Single(Assert.IsType<PyDict>(args.Items[1]).Entries).Value);
    }

    private sealed class PacketSink : Eve.Services.IPacketSink
    {
        public List<PyValue> Packets { get; } = [];
        public void Send(PyValue packet) => Packets.Add(packet);
    }

    /// <summary>A world in its own schema, with one J-system whose static (type <paramref name="type"/>) leads to the class 7 system of the test.</summary>
    private sealed class JWorld : IAsyncDisposable
    {
        private readonly NpgsqlDataSource _source;
        private readonly string _schema;

        private JWorld(NpgsqlDataSource source, string schema, WormholeWorld world)
        {
            _source = source;
            _schema = schema;
            World = world;
        }

        public WormholeWorld World { get; }
        public string Schema => _schema;

        public WormholeWorld Reopen(Rig rig, WormholeType type, Eve.Scheduler.DurableScheduler? scheduler = null)
        {
            var classes = new Dictionary<int, int> { [JSystem] = 1, [OtherJSystem] = 2, [KSystem] = 7 };
            var systems = new[]
            {
                new JSpaceSystem(JSystem, "J1", 1, null, null, null, [new JSpaceStatic("AAA", type.TypeId)], "test"),
                new JSpaceSystem(OtherJSystem, "J2", 2, null, null, null, [], "test"),
            };
            return new WormholeWorld(rig.Source, scheduler ?? rig.Scheduler, _schema,
                new Dictionary<int, WormholeType> { [type.TypeId] = type }, classes, systems,
                new Dictionary<int, int> { [JSystem] = 111, [OtherJSystem] = 222, [KSystem] = 333 });
        }

        public static async Task<JWorld> CreateAsync(Rig rig, WormholeType type)
        {
            var schema = "wh_svc_" + Guid.NewGuid().ToString("N")[..12];
            await WormholeWorld.MigrateAsync(rig.Source, schema);
            var classes = new Dictionary<int, int> { [JSystem] = 1, [OtherJSystem] = 2, [KSystem] = 7 };
            var systems = new[]
            {
                new JSpaceSystem(JSystem, "J1", 1, null, null, null, [new JSpaceStatic("AAA", type.TypeId)], "test"),
                new JSpaceSystem(OtherJSystem, "J2", 2, null, null, null, [], "test"),
            };
            var world = new WormholeWorld(rig.Source, rig.Scheduler, schema, new Dictionary<int, WormholeType> { [type.TypeId] = type }, classes, systems,
                new Dictionary<int, int> { [JSystem] = 111, [OtherJSystem] = 222, [KSystem] = 333 });
            await world.EnsureWorldAsync(7, rig.Now);
            world.RegisterJobs();
            rig.Space.BindWormholes(world);
            return new JWorld(rig.Source, schema, world);
        }

        public async ValueTask DisposeAsync()
        {
            await using var connection = await _source.OpenConnectionAsync();
            await Sql.ExecuteAsync(connection, null, $"DROP SCHEMA IF EXISTS {_schema} CASCADE", CancellationToken.None);
        }
    }

    /// <summary>A pilot undocked in the J-system: its location is set before the undock, as the drone tests do.</summary>
    private static async Task<(ClientSession Session, Eve.Characters.Created Character, string Oid)> PilotInJSpaceAsync(Rig rig, long id = 1)
    {
        var place = rig.Systems.Get(JSystem) ?? throw new InvalidOperationException($"the static data has no solar system {JSystem}");
        var character = await rig.NewCharacterAsync($"Wormhole Pilot {id}");
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Characters.SetLocationAsync(connection, transaction, character.CharacterId, JSystem, place.ConstellationId, place.RegionId);
            await transaction.CommitAsync();
        }
        var session = await rig.SessionAsync(character, id);
        var oid = await rig.BindShipAsync(session);
        await rig.ShipCallAsync(session, "Undock", oid, new PyLong(session.GetInt("shipid")!.Value), PyBool.False);
        rig.Space.Transitions.EndSessionChange((ulong)session.SessionId);
        await rig.BindBeyonceAsync(session);
        return (session, character, oid);
    }

    private static string NotifyOf(MachoWrappedException error)
    {
        var arguments = ((PyTuple)((PyTuple)((PyObjectEx)error.Error.Payload).Header).Items[1]).Items;
        Assert.Equal("CustomNotify", ((PyStr)arguments[0]).Value);
        return ((PyStr)((PyDict)arguments[1]).Entries.Single().Value).Value;
    }

    [PgFact]
    public async Task A_systems_ends_are_placed_once_per_link_even_with_concurrent_entries()
    {
        await using var rig = await Rig.CreateAsync();
        await using var world = await JWorld.CreateAsync(rig, Type(1001, 1e9, 1e8));
        var end = Assert.Single(await world.World.EndsInSystemAsync(JSystem));

        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
            rig.Space.PlaceWormholeEndsAsync(JSystem, CancellationToken.None)));
        await rig.Space.PlaceWormholeEndsAsync(JSystem, CancellationToken.None);

        Assert.Single(rig.Sim.Heard.OfType<SimPlaceWormhole>(), placement => placement.WormholeId == end.BodyId);
        rig.Sim.LoseLink();
        rig.Sim.IsConnected = true;
        rig.Sim.Heard.Clear();

        await rig.Space.PlaceWormholeEndsAsync(JSystem, CancellationToken.None);
        await rig.Space.PlaceWormholeEndsAsync(JSystem, CancellationToken.None);
        Assert.Single(rig.Sim.Heard.OfType<SimPlaceWormhole>(), placement => placement.WormholeId == end.BodyId);
    }

    [PgFact]
    public async Task A_slow_first_load_does_not_block_a_prepared_system()
    {
        await using var rig = await Rig.CreateAsync();
        await using var world = await JWorld.CreateAsync(rig, Type(1001, 1e9, 1e8));
        await rig.Space.PlaceWormholeEndsAsync(JSystem, CancellationToken.None);

        await using var blocker = await rig.Source.OpenConnectionAsync();
        await using var transaction = await blocker.BeginTransactionAsync();
        await using (var command = new NpgsqlCommand($"LOCK TABLE {world.Schema}.wormhole_connections IN ACCESS EXCLUSIVE MODE", blocker, transaction))
            await command.ExecuteNonQueryAsync();

        var slowLoad = rig.Space.PlaceWormholeEndsAsync(KSystem, CancellationToken.None);
        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var isWaiting = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM pg_locks WHERE relation = $1::regclass AND NOT granted)", blocker, transaction)
        {
            Parameters = { new() { Value = $"{world.Schema}.wormhole_connections" } },
        };
        while (true)
        {
            if ((bool)(await isWaiting.ExecuteScalarAsync(wait.Token))!)
                break;
            await Task.Yield();
        }
        await rig.Space.PlaceWormholeEndsAsync(JSystem, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));

        await transaction.RollbackAsync();
        await slowLoad;
    }

    [PgFact]
    public async Task A_static_respawn_places_only_the_end_with_a_prepared_scene()
    {
        await using var rig = await Rig.CreateAsync();
        await using var world = await JWorld.CreateAsync(rig, Type(1001, 1e9, 1e8));
        await rig.Space.PlaceWormholeEndsAsync(JSystem, CancellationToken.None);
        rig.Sim.Heard.Clear();

        rig.Now += (long)TimeSpan.FromHours(1).TotalMilliseconds + 1;
        await rig.Scheduler.RunDueAsync();
        rig.Now += WormholeJobs.StaticRespawnDelayMs;
        await rig.Scheduler.RunDueAsync();

        var end = Assert.Single(await world.World.EndsInSystemAsync(JSystem));
        var placement = Assert.Single(rig.Sim.Heard.OfType<SimPlaceWormhole>());
        Assert.Equal(end.BodyId, placement.WormholeId);

        await rig.Space.PlaceWormholeEndsAsync(KSystem, CancellationToken.None);
        Assert.Single(rig.Sim.Heard.OfType<SimPlaceWormhole>(), message => message.WormholeId == end.DestinationEnd);
    }

    [PgFact]
    public async Task A_ship_over_the_mass_limit_of_the_connection_is_refused_with_the_notice_and_the_simulation_hears_nothing()
    {
        await using var rig = await Rig.CreateAsync();
        await using var world = await JWorld.CreateAsync(rig, Type(1001, 1e9, 1_000));
        var (session, _, oid) = await PilotInJSpaceAsync(rig);
        var end = Assert.Single(await world.World.EndsInSystemAsync(JSystem));
        var before = rig.Sim.Heard.Count;

        var error = await Assert.ThrowsAsync<MachoWrappedException>(() => rig.Space.WormholeJumpAsync(session, end.BodyId, oid, CancellationToken.None));

        Assert.Equal("Your ship is too large for this wormhole.", NotifyOf(error));
        Assert.DoesNotContain(rig.Sim.Heard.Skip(before), message => message is SimCommand { Code: SimCommands.Jump });
        Assert.Single(await world.World.EndsInSystemAsync(JSystem));
    }

    [PgFact]
    public async Task A_jump_is_taken_by_the_simulation_places_the_destination_end_and_polarizes_the_pilot_so_the_second_try_is_refused()
    {
        await using var rig = await Rig.CreateAsync();
        await using var world = await JWorld.CreateAsync(rig, Type(1001, 1e9, 1e8));
        var (session, character, oid) = await PilotInJSpaceAsync(rig);
        var end = Assert.Single(await world.World.EndsInSystemAsync(JSystem));
        var placement = Assert.Single(rig.Sim.Heard.OfType<SimPlaceWormhole>(), message => message.WormholeId == end.BodyId);
        Assert.Equal(333, placement.NebulaTypeId);
        Assert.Equal(3, placement.WormholeAge);
        Assert.InRange(placement.WormholeSize, 0.5, 1.0);
        Assert.Equal(2, placement.MaxShipJumpMassCategory);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var stored = await world.World.Store.GetAsync(connection, transaction, end.BodyId / 2, forUpdate: true)
                ?? throw new InvalidOperationException("test wormhole is missing");
            await world.World.Store.UpdateAsync(connection, transaction, stored with { MassKg = stored.MaxStableMassKg * 0.5005 });
            await transaction.CommitAsync();
        }
        rig.Sim.JumpAnswer = new CommandReply(true, 0, null, null, KSystem, 0);
        var before = rig.Sim.Heard.Count;

        var answer = Assert.IsType<PyTuple>(await rig.Space.WormholeJumpAsync(session, end.BodyId, oid, CancellationToken.None));

        Assert.Equal(oid, ((PyStr)answer.Items[0]).Value);
        var jump = Assert.Single(rig.Sim.Heard.Skip(before).OfType<SimCommand>(), command => command.Code == SimCommands.Jump);
        Assert.Equal(new double[] { end.BodyId, 0 }, jump.Args);
        Assert.Contains(rig.Sim.Heard.Skip(before), message => message is SimPlaceWormhole);
        var sizeChanges = rig.Sim.Heard.Skip(before).OfType<SimSetSlimField>().Where(message => message.FieldName == "wormholeSize").ToArray();
        Assert.Equal(new[] { end.BodyId, end.DestinationEnd }, sizeChanges.Select(message => message.ItemId).Order());
        Assert.All(sizeChanges, message => Assert.Equal(new SimSlimReal(0.4), message.Value));
        Assert.NotNull(await rig.Space.PolarizationOfAsync(end.BodyId, character.CharacterId));
        var reloaded = world.Reopen(rig, Type(1001, 1e9, 1e8));
        Assert.Equal(rig.Now + (long)WormholeRules.Polarization.TotalMilliseconds,
            await reloaded.PolarizedUntilAsync(end.DestinationEnd, character.CharacterId, rig.Now));

        var refused = await Assert.ThrowsAsync<MachoWrappedException>(() => rig.Space.WormholeJumpAsync(session, end.BodyId, oid, CancellationToken.None));
        Assert.Equal("You are polarized to this wormhole: you cannot go into it from this side yet.", NotifyOf(refused));
    }

    [PgFact]
    public async Task A_durable_age_bucket_transition_updates_both_wormhole_ends_in_the_simulation()
    {
        await using var rig = await Rig.CreateAsync();
        await using var world = await JWorld.CreateAsync(rig, new WormholeType(1001, 7, 25 * 60, 1e9, 0, 1e8, 302));
        var end = Assert.Single(await world.World.EndsInSystemAsync(JSystem));
        Assert.Equal(0, end.AgeState);
        rig.Sim.Heard.Clear();

        rig.Now += (long)TimeSpan.FromHours(1).TotalMilliseconds;
        await rig.Scheduler.RunDueAsync();

        var changes = rig.Sim.Heard.OfType<SimSetSlimField>().Where(message => message.FieldName == "wormholeAge").ToArray();
        Assert.Equal(new[] { end.BodyId, end.DestinationEnd }, changes.Select(message => message.ItemId).Order());
        Assert.All(changes, message => Assert.Equal(new SimSlimInt(1), message.Value));
    }

    [PgFact]
    public async Task A_failed_age_bucket_slim_update_retries_after_a_scheduler_restart()
    {
        await using var rig = await Rig.CreateAsync();
        const int maxStableMinutes = 25 * 60;
        var type = new WormholeType(1001, 7, maxStableMinutes, 1e9, 0, 1e8, 302);
        await using var world = await JWorld.CreateAsync(rig, type);
        var end = Assert.Single(await world.World.EndsInSystemAsync(JSystem));
        var jobKey = $"{end.BodyId / 2}:1";
        rig.Sim.Heard.Clear();
        rig.Sim.FailNextSlimField = true;

        rig.Now += (long)TimeSpan.FromHours(1).TotalMilliseconds;
        Assert.Equal(1, await rig.Scheduler.RunDueAsync());

        Assert.Empty(rig.Sim.Heard.OfType<SimSetSlimField>());
        var pending = await rig.Scheduler.FindAsync(WormholeJobs.SlimStateKind, jobKey);
        Assert.NotNull(pending);
        Assert.Equal(("pending", 1), (pending.State, pending.Attempts));

        await using var restartedScheduler = new Eve.Scheduler.DurableScheduler(rig.Source, () => rig.Now, null, rig.SchedulerSchema);
        var restartedWorld = world.Reopen(rig, type, restartedScheduler);
        rig.Space.BindWormholes(restartedWorld);
        restartedWorld.RegisterJobs();

        rig.Now += 5_000;
        Assert.Equal(1, await restartedScheduler.RunDueAsync());

        Assert.Null(await restartedScheduler.FindAsync(WormholeJobs.SlimStateKind, jobKey));
        var expectedEnds = await restartedWorld.EndsForConnectionAsync(end.BodyId / 2);
        var updates = rig.Sim.Heard.OfType<SimSetSlimField>().ToArray();
        var expectedUpdates = expectedEnds.SelectMany(wormholeEnd => new[]
        {
            new SimSetSlimField(wormholeEnd.BodyId, "wormholeAge", new SimSlimInt(wormholeEnd.AgeState)),
            new SimSetSlimField(wormholeEnd.BodyId, "wormholeSize", new SimSlimReal(wormholeEnd.Size)),
        });
        Assert.Equal(expectedUpdates, updates);
    }

    [PgFact]
    public async Task A_slim_state_job_is_not_consumed_when_the_simulation_is_offline()
    {
        await using var rig = await Rig.CreateAsync();
        var type = new WormholeType(1001, 7, 25 * 60, 1e9, 0, 1e8, 302);
        await using var world = await JWorld.CreateAsync(rig, type);
        var end = Assert.Single(await world.World.EndsInSystemAsync(JSystem));
        var jobKey = $"{end.BodyId / 2}:1";
        rig.Sim.Heard.Clear();
        rig.Sim.IsConnected = false;

        rig.Now += (long)TimeSpan.FromHours(1).TotalMilliseconds;
        Assert.Equal(1, await rig.Scheduler.RunDueAsync());

        Assert.Empty(rig.Sim.Heard.OfType<SimSetSlimField>());
        var pending = await rig.Scheduler.FindAsync(WormholeJobs.SlimStateKind, jobKey);
        Assert.NotNull(pending);
        Assert.Equal(("pending", 1), (pending.State, pending.Attempts));

        rig.Sim.IsConnected = true;
        rig.Now += 5_000;
        Assert.Equal(1, await rig.Scheduler.RunDueAsync());

        Assert.Null(await rig.Scheduler.FindAsync(WormholeJobs.SlimStateKind, jobKey));
        var expectedEnds = await world.World.EndsForConnectionAsync(end.BodyId / 2);
        var expectedUpdates = expectedEnds.SelectMany(wormholeEnd => new[]
        {
            new SimSetSlimField(wormholeEnd.BodyId, "wormholeAge", new SimSlimInt(wormholeEnd.AgeState)),
            new SimSetSlimField(wormholeEnd.BodyId, "wormholeSize", new SimSlimReal(wormholeEnd.Size)),
        });
        Assert.Equal(expectedUpdates, rig.Sim.Heard.OfType<SimSetSlimField>());
    }

    [PgFact]
    public async Task A_pilot_is_polarized_at_the_arrival_end_and_cannot_immediately_jump_back()
    {
        await using var rig = await Rig.CreateAsync();
        await using var world = await JWorld.CreateAsync(rig, Type(1001, 1e9, 1e8));
        var (session, character, oid) = await PilotInJSpaceAsync(rig);
        var source = Assert.Single(await world.World.EndsInSystemAsync(JSystem));
        rig.Sim.JumpAnswer = new CommandReply(true, 0, null, null, KSystem, 0);

        await rig.Space.WormholeJumpAsync(session, source.BodyId, oid, CancellationToken.None);
        rig.Sim.Say(new SimJumped((ulong)session.SessionId, JSystem, source.BodyId, KSystem, source.DestinationEnd));
        await Rig.UntilAsync(() => session.GetInt("solarsystemid") == KSystem);
        var arrival = Assert.Single(await world.World.EndsInSystemAsync(KSystem));
        var jumpsBeforeReturn = rig.Sim.Heard.OfType<SimCommand>().Count(command => command.Code == SimCommands.Jump);

        Assert.NotNull(await rig.Space.PolarizationOfAsync(arrival.BodyId, character.CharacterId));
        var refused = await Assert.ThrowsAsync<MachoWrappedException>(
            () => rig.Space.WormholeJumpAsync(session, arrival.BodyId, oid, CancellationToken.None));

        Assert.Equal("You are polarized to this wormhole: you cannot go into it from this side yet.", NotifyOf(refused));
        Assert.Equal(jumpsBeforeReturn, rig.Sim.Heard.OfType<SimCommand>().Count(command => command.Code == SimCommands.Jump));
    }

    [PgTheory]
    [InlineData(1e9)]
    [InlineData(1e4)]
    public async Task A_wormhole_debit_and_ship_move_survive_or_roll_back_together(double capacity)
    {
        await using var rig = await Rig.CreateAsync();
        var type = Type(1001, capacity, 1e8);
        await using var world = await JWorld.CreateAsync(rig, type);
        var (session, character, oid) = await PilotInJSpaceAsync(rig);
        var end = Assert.Single(await world.World.EndsInSystemAsync(JSystem));
        var ship = session.GetInt("shipid")!.Value;
        var id = end.BodyId / 2;
        var mass = (await rig.Space.ActiveShipMassAsync(session, CancellationToken.None))!.Value;
        var expected = await world.World.PreviewAsync(id, mass);
        Assert.NotNull(expected);
        await using var db = await rig.Source.OpenConnectionAsync();
        var before = await world.World.Store.GetAsync(db, null, id, forUpdate: false);
        Assert.NotNull(before);
        rig.Sim.JumpAnswer = new CommandReply(true, 0, null, null, KSystem, end.DestinationEnd);
        Task<PyValue> Jump() => rig.Space.WormholeJumpAsync(session, end.BodyId, oid, CancellationToken.None);

        await Jump();
        var held = await world.World.Store.GetAsync(db, null, id, forUpdate: false);
        Assert.NotNull(held);
        Assert.Equal(1, held.PendingTransits);
        Assert.Equal(expected.Outcome == TransitOutcome.Passed, held.Active);
        Assert.NotNull(await world.World.PolarizedUntilAsync(end.BodyId, character.CharacterId, rig.Now));
        Assert.Equal(JSystem, (await rig.Items.GetAsync(ship))!.LocationId);

        // No arrival reached the first host. A new scheduler sees only the committed reservation.
        await using var scheduler = new Eve.Scheduler.DurableScheduler(rig.Source, () => rig.Now, null, rig.SchedulerSchema);
        var reopened = world.Reopen(rig, type, scheduler);
        reopened.RegisterJobs();
        rig.Now += SpaceJumpDrive.SpoolGraceMs + 1;
        await scheduler.RunDueAsync();
        await scheduler.RunDueAsync();
        var refunded = await reopened.Store.GetAsync(db, null, id, forUpdate: false);
        Assert.NotNull(refunded);
        Assert.Equal(before.MassKg, refunded.MassKg, 6);
        Assert.Equal(before, refunded with { MassKg = before.MassKg });
        Assert.Null(await reopened.PolarizedUntilAsync(end.BodyId, character.CharacterId, rig.Now));
        Assert.Equal(JSystem, (await rig.Characters.GetAsync(character.CharacterId))!.SolarSystemId);
        Assert.Equal(JSystem, (await rig.Items.GetAsync(ship))!.LocationId);
        Assert.Single(await reopened.EndsInSystemAsync(JSystem));
        Assert.Empty(await scheduler.ListAsync(WormholeJobs.StaticRespawnKind));

        rig.Space.BindWormholes(reopened);
        var moves = 0;
        rig.Ships.TransitionEventWriter = (_, _, _, _) =>
        {
            Interlocked.Increment(ref moves);
            return Task.CompletedTask;
        };
        await Jump();
        var arrival = new SimJumped((ulong)session.SessionId, JSystem, end.BodyId, KSystem, end.DestinationEnd);
        rig.Sim.Say(arrival);
        rig.Sim.Say(arrival);
        await Rig.UntilAsync(() => session.GetInt("solarsystemid") == KSystem);
        await rig.Space.QuiesceAsync();
        Assert.Equal(1, moves);
        Assert.Empty(await scheduler.ListAsync(WormholeJobs.RefundKind));
        rig.Now += SpaceJumpDrive.SpoolGraceMs + 1;
        await scheduler.RunDueAsync();
        var after = await reopened.Store.GetAsync(db, null, id, forUpdate: false);
        Assert.NotNull(after);
        Assert.Equal(0, after.PendingTransits);
        Assert.Equal(expected.MassKg, after.MassKg, 6);
        Assert.Equal(expected.Outcome == TransitOutcome.Passed, after.Active);
        Assert.NotNull(await reopened.PolarizedUntilAsync(end.BodyId, character.CharacterId, rig.Now));
        Assert.Equal(KSystem, (await rig.Characters.GetAsync(character.CharacterId))!.SolarSystemId);
        Assert.Equal(KSystem, (await rig.Items.GetAsync(ship))!.LocationId);
        Assert.Single(await reopened.EndsInSystemAsync(JSystem));
    }

    [PgTheory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public async Task A_wormhole_arrival_charges_once_even_if_the_command_times_out(bool timeout, bool arriveBeforeTimeout, bool closedInFlight)
    {
        await using var rig = await Rig.CreateAsync();
        await using var world = await JWorld.CreateAsync(rig, Type(1001, 1e9, 1e8));
        var (session, character, oid) = await PilotInJSpaceAsync(rig);
        var end = Assert.Single(await world.World.EndsInSystemAsync(JSystem));
        var arrival = new SimJumped((ulong)session.SessionId, JSystem, end.BodyId, KSystem, end.DestinationEnd);
        var mass = (await rig.Space.ActiveShipMassAsync(session, CancellationToken.None))!.Value;
        var expected = await world.World.PreviewAsync(end.BodyId / 2, mass);
        Assert.NotNull(expected);
        var started = rig.Now;
        rig.Sim.JumpHandler = (_, _) =>
        {
            if (arriveBeforeTimeout)
                rig.Sim.Say(arrival);
            if (timeout)
                throw new SimUnavailableException("No answer before deadline");
            return Task.FromResult(new CommandReply(true, 0, null, null, KSystem, end.DestinationEnd));
        };

        Task<PyValue> Jump() => rig.Space.WormholeJumpAsync(session, end.BodyId, oid, CancellationToken.None);
        if (timeout)
            await Assert.ThrowsAsync<MachoWrappedException>(Jump);
        else
            await Jump();
        if (!arriveBeforeTimeout)
        {
            if (timeout)
                Assert.Null(await rig.Space.PolarizationOfAsync(end.BodyId, character.CharacterId));
            if (closedInFlight)
            {
                await using var db = await rig.Source.OpenConnectionAsync();
                await using var transaction = await db.BeginTransactionAsync();
                var row = await world.World.Store.GetAsync(db, transaction, end.BodyId / 2, forUpdate: true);
                Assert.NotNull(row);
                await world.World.Store.UpdateAsync(db, transaction, row with { Active = false });
                await transaction.CommitAsync();
            }
            rig.Now += 4_000;
            rig.Sim.Say(arrival);
        }
        await Rig.UntilAsync(() => session.GetInt("solarsystemid") == KSystem);
        rig.Sim.Say(arrival);
        await rig.Space.QuiesceAsync();

        await using var connection = await rig.Source.OpenConnectionAsync();
        var stored = await world.World.Store.GetAsync(connection, null, end.BodyId / 2, forUpdate: false);
        Assert.NotNull(stored);
        Assert.Equal(!closedInFlight, stored.Active);
        Assert.Equal(expected.MassKg, stored.MassKg);
        Assert.Equal(started + (long)WormholeRules.Polarization.TotalMilliseconds,
            await world.World.PolarizedUntilAsync(end.DestinationEnd, character.CharacterId, rig.Now));
        Assert.Single(rig.Sim.Heard.OfType<SimCommand>(), command => command.Code == SimCommands.Jump);
    }

    [PgTheory]
    [InlineData("DESTINATION_UNAVAILABLE", "The wormhole's destination is unavailable. Please try again.")]
    [InlineData("IN_WARP", "The wormhole jump could not be completed. Please try again.")]
    [InlineData("TOO_FAR_FROM_STARGATE", "You are too far from the wormhole. Move to within 5,000 m to jump.")]
    public async Task A_simulation_refusal_does_not_debit_mass_or_polarize_the_pilot(string reason, string notice)
    {
        await using var rig = await Rig.CreateAsync();
        await using var world = await JWorld.CreateAsync(rig, Type(1001, 1e9, 1e8));
        var (session, character, oid) = await PilotInJSpaceAsync(rig);
        var end = Assert.Single(await world.World.EndsInSystemAsync(JSystem));
        rig.Sim.JumpAnswer = new CommandReply(false, 0, reason);
        await using var connection = await rig.Source.OpenConnectionAsync();
        var before = await world.World.Store.GetAsync(connection, null, end.BodyId / 2, forUpdate: false);
        Assert.NotNull(before);

        AssertWormholeNotice(await Assert.ThrowsAsync<MachoWrappedException>(
            () => rig.Space.WormholeJumpAsync(session, end.BodyId, oid, CancellationToken.None)),
            notice);

        Assert.Equal(JSystem, session.GetInt("solarsystemid"));
        Assert.Null(await rig.Space.PolarizationOfAsync(end.BodyId, character.CharacterId));
        var stored = await world.World.Store.GetAsync(connection, null, end.BodyId / 2, forUpdate: false);
        Assert.NotNull(stored);
        Assert.True(stored.Active);
        Assert.Equal(before.MassKg, stored.MassKg);
    }

    [PgFact]
    public async Task Unbound_wormhole_rpc_returns_the_current_ballpark_moniker_on_each_leg()
    {
        await using var rig = await Rig.CreateAsync();
        await using var world = await JWorld.CreateAsync(rig, Type(1001, 1e9, 1e8));
        var (session, _, _) = await PilotInJSpaceAsync(rig);
        var service = new WormholeMgrService(rig.Space, jump: async (call, endId, token) =>
            await rig.Space.WormholeJumpAsync(call.Session, endId, call.BoundObjectId, token));
        string? previousOid = null;

        foreach (var (from, to) in new[] { (JSystem, KSystem), (KSystem, JSystem) })
        {
            if (previousOid is not null)
                Assert.DoesNotContain(previousOid, session.BoundOids);
            var bind = Assert.IsType<PyTuple>(await rig.BeyonceCallAsync(session, "MachoBindObject", null,
                new PyInt(from), PyNone.Instance));
            var oid = Rig.OidOf(bind.Items[0]);
            rig.Registry.RegisterBoundObjectForSession(oid, rig.Beyonce, session);
            var end = Assert.Single(await world.World.EndsInSystemAsync(from));
            Assert.Equal(end.BodyId, await rig.Space.WormholeEndForGmAsync(session, CancellationToken.None));
            rig.Sim.JumpAnswer = new CommandReply(true, 0, null, null, to, end.DestinationEnd);

            var answer = Assert.IsType<PyList>(await service.CallAsync(new ServiceCall
            {
                Method = "WormholeJump",
                Args = [new PyLong(end.BodyId)],
                Session = session,
            }));
            var decoded = Assert.IsType<PyList>(MarshalCodec.Decode(MarshalCodec.Encode(answer)));
            Assert.Equal(oid, System.Text.Encoding.UTF8.GetString(Assert.IsType<PyBytes>(decoded.Items[0]).Value.Span));
            Assert.IsType<PyLong>(decoded.Items[1]);
            rig.Sim.Say(new SimJumped((ulong)session.SessionId, from, end.BodyId, to, end.DestinationEnd));
            await Rig.UntilAsync(() => session.GetInt("solarsystemid") == to);
            previousOid = oid;
            rig.Now += (long)WormholeRules.Polarization.TotalMilliseconds + 1;
        }
    }

    [PgFact]
    public async Task An_expired_connection_is_collapsed_and_the_registered_rpc_refuses_before_starting_the_jump()
    {
        await using var rig = await Rig.CreateAsync();
        await using var world = await JWorld.CreateAsync(rig, Type(1001, 1e9, 1e8));
        var (session, _, oid) = await PilotInJSpaceAsync(rig);
        var end = Assert.Single(await world.World.EndsInSystemAsync(JSystem));
        rig.Now += (long)TimeSpan.FromMinutes(60).TotalMilliseconds + 1;
        rig.Sim.JumpAnswer = new CommandReply(true, 0, null, null, KSystem, 0);
        var before = rig.Sim.Heard.Count;
        var packets = new PacketSink();
        session.Sink = packets;
        var service = new WormholeMgrService(rig.Space,
            jump: async (call, endId, cancellationToken) =>
                await rig.Space.WormholeJumpAsync(call.Session, endId, call.BoundObjectId, cancellationToken));

        var refusal = await Assert.ThrowsAsync<MachoWrappedException>(() => service.CallAsync(new ServiceCall
        {
            Method = "WormholeJump",
            Args = [new PyLong(end.BodyId)],
            Session = session,
            BoundObjectId = oid,
            Cancellation = CancellationToken.None,
        }).AsTask());

        AssertWormholeNotice(refusal, "This wormhole has collapsed and can no longer be used.");
        Assert.DoesNotContain(rig.Sim.Heard.Skip(before).OfType<SimCommand>(), command => command.Code == SimCommands.Jump);
        Assert.Empty(await world.World.EndsInSystemAsync(JSystem));
        Assert.Equal(2, rig.Sim.Heard.Skip(before).OfType<SimRemoveWormhole>().Count());
        Assert.Empty(packets.Packets);
    }

    [PgFact]
    public async Task Concurrent_jumps_cannot_both_enter_a_connection_that_only_has_mass_for_one_ship()
    {
        await using var rig = await Rig.CreateAsync();
        await using var world = await JWorld.CreateAsync(rig, Type(1001, 1e4, 1e8));
        var (firstSession, _, firstOid) = await PilotInJSpaceAsync(rig, id: 1);
        var (secondSession, _, secondOid) = await PilotInJSpaceAsync(rig, id: 2);
        var secondPackets = new PacketSink();
        secondSession.Sink = secondPackets;
        var end = Assert.Single(await world.World.EndsInSystemAsync(JSystem));
        var firstAtSimulation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSimulation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Sim.JumpHandler = async (_, cancellationToken) =>
        {
            firstAtSimulation.TrySetResult();
            await releaseSimulation.Task.WaitAsync(cancellationToken);
            return new CommandReply(true, 0, null, null, KSystem, 0);
        };

        var firstJump = rig.Space.WormholeJumpAsync(firstSession, end.BodyId, firstOid, CancellationToken.None);
        await firstAtSimulation.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var secondJump = rig.Space.WormholeJumpAsync(secondSession, end.BodyId, secondOid, CancellationToken.None);
        await Task.Delay(50);
        Assert.Single(rig.Sim.Heard.OfType<SimCommand>(), command => command.Code == SimCommands.Jump);

        releaseSimulation.TrySetResult();
        await firstJump;
        AssertWormholeNotice(await Assert.ThrowsAsync<MachoWrappedException>(() => secondJump),
            "This wormhole has collapsed and can no longer be used.");
        Assert.Single(rig.Sim.Heard.OfType<SimCommand>(), command => command.Code == SimCommands.Jump);
        Assert.Empty(await world.World.EndsInSystemAsync(JSystem));
        Assert.Empty(secondPackets.Packets);
    }

    [PgFact]
    public async Task Concurrent_jumps_from_separate_host_instances_are_serialized_before_simulation_acceptance()
    {
        await using var rig = await Rig.CreateAsync();
        await using var world = await JWorld.CreateAsync(rig, Type(1001, 10_000, 1e8));
        var (firstSession, _, firstOid) = await PilotInJSpaceAsync(rig, id: 1);
        var (secondSession, secondCharacter, secondOid) = await PilotInJSpaceAsync(rig, id: 2);
        var end = Assert.Single(await world.World.EndsInSystemAsync(JSystem));
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var stored = await world.World.Store.GetAsync(connection, transaction, end.BodyId / 2, forUpdate: true)
                ?? throw new InvalidOperationException("test wormhole is missing");
            await world.World.Store.UpdateAsync(connection, transaction, stored with { MassKg = 10_000 });
            await transaction.CommitAsync();
        }

        using var secondHostSpace = new SpaceSessions(rig.Sim, rig.Ships, rig.Statics, rig.Stations, rig.Systems, () => rig.Now, rig.Log.Add);
        secondHostSpace.BindWormholes(world.World);
        secondHostSpace.EnterPilotForTest(secondSession, secondCharacter.CharacterId, secondSession.GetInt("shipid")!.Value, 601, JSystem);

        var firstInSimulation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondInSimulation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var simJumpCount = 0;
        rig.Sim.JumpHandler = async (_, cancellationToken) =>
        {
            if (Interlocked.Increment(ref simJumpCount) == 1)
            {
                firstInSimulation.TrySetResult();
                await releaseFirst.Task.WaitAsync(cancellationToken);
            }
            else
            {
                secondInSimulation.TrySetResult();
            }
            return new CommandReply(true, 0, null, null, KSystem, 0);
        };

        var firstJump = rig.Space.WormholeJumpAsync(firstSession, end.BodyId, firstOid, CancellationToken.None);
        await firstInSimulation.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var secondJump = secondHostSpace.WormholeJumpAsync(secondSession, end.BodyId, secondOid, CancellationToken.None);
        var racedIntoSimulation = await Task.WhenAny(secondInSimulation.Task, Task.Delay(TimeSpan.FromMilliseconds(100)));
        var secondWasAcceptedBySimulationBeforeRelease = ReferenceEquals(secondInSimulation.Task, racedIntoSimulation);

        releaseFirst.TrySetResult();
        var firstResult = await firstJump;
        var refusal = await Assert.ThrowsAsync<MachoWrappedException>(() => secondJump);
        Assert.False(secondWasAcceptedBySimulationBeforeRelease);
        Assert.IsType<PyTuple>(firstResult);
        AssertWormholeNotice(refusal, "This wormhole has collapsed and can no longer be used.");
        Assert.Equal(1, rig.Sim.Heard.OfType<SimCommand>().Count(command => command.Code == SimCommands.Jump));
    }

    [PgFact]
    public async Task A_jump_into_a_system_with_an_environment_gives_the_simulation_the_ship_again_with_that_environment()
    {
        await using var rig = await Rig.CreateAsync();
        await using var world = await JWorld.CreateAsync(rig, Type(1001, 1e9, 1e8));
        const int beaconType = 30844;
        await rig.Statics.EnsureTypesAsync([beaconType]);
        var environment = new EffectDef(beaconType, "systemMaxVelocity", EffectDef.System,
            [new Modifier(ModifierFunc.Item, "shipID", Operation.PostMul, 37, 1470, Literal: 1.3)]);
        var origin = new EffectDef(beaconType, "originMaxVelocity", EffectDef.System,
            [new Modifier(ModifierFunc.Item, "shipID", Operation.PostMul, 37, 1470, Literal: 1.1)]);
        rig.Space.SystemEnvironment = id => id == KSystem ? [environment] : id == JSystem ? [origin] : [];
        var (session, _, oid) = await PilotInJSpaceAsync(rig);
        Assert.Contains(Events.Of(session), notice => notice.Name == "OnSystemWideEffectStart");
        string[]? noticesBeforeTale = null;
        rig.Space.NotifyIncursionEntryAsync = (pilot, _, _) =>
        {
            noticesBeforeTale = [.. Events.Of(pilot, clear: false).Select(notice => notice.Name)];
            return Task.CompletedTask;
        };
        var end = Assert.Single(await world.World.EndsInSystemAsync(JSystem));
        var inspections = new List<int>();
        rig.Space.ApplyContrabandPenaltyAsync = (_, _, systemId, _) =>
        {
            inspections.Add(systemId);
            return Task.FromResult<Eve.Services.Space.ContrabandPenalty?>(null);
        };
        rig.Sim.JumpAnswer = new CommandReply(true, 0, null, null, KSystem, 0);
        await rig.Space.WormholeJumpAsync(session, end.BodyId, oid, CancellationToken.None);

        rig.Sim.Say(new SimJumped((ulong)session.SessionId, JSystem, end.BodyId, KSystem, end.BodyId + 1));
        await Rig.UntilAsync(() => session.GetInt("solarsystemid") == KSystem);
        await Rig.UntilAsync(() => Events.Of(session, clear: false).Any(notice => notice.Name == "OnSystemWideEffectStart"));
        Assert.Empty(inspections);
        Assert.NotNull(noticesBeforeTale);
        Assert.Contains("OnSystemWideEffectStop", noticesBeforeTale);
        Assert.DoesNotContain("OnSystemWideEffectStart", noticesBeforeTale);

        // the ship's maximum velocity as the simulation was given it on entering the J-system, and as it is given now
        var entered = rig.Sim.Heard.OfType<SimEnter>().Single().Ship.MaxVelocity;
        var changed = rig.Sim.Heard.OfType<SimShipChanged>().Last();
        Assert.Equal((ulong)session.SessionId, changed.SessionId);
        Assert.Equal(entered / 1.1 * 1.3, changed.Ship.MaxVelocity, 6);
        var notices = Events.Of(session).Where(notice => notice.Name is "OnSystemWideEffectStop" or "OnSystemWideEffectStart").ToArray();
        Assert.NotEmpty(notices);
        var stopCount = notices.TakeWhile(notice => notice.Name == "OnSystemWideEffectStop").Count();
        Assert.InRange(stopCount, 1, notices.Length - 1);
        Assert.All(notices.Take(stopCount), notice => Assert.Equal(((long)JSystem << 32) | beaconType, Events.Number(notice.Args[1])));
        Assert.All(notices.Skip(stopCount), notice =>
        {
            Assert.Equal("OnSystemWideEffectStart", notice.Name);
            Assert.Equal(((long)KSystem << 32) | beaconType, Events.Number(notice.Args[1]));
        });
    }

    [PgFact]
    public async Task The_polarization_lapses_five_minutes_after_the_jump_and_the_service_reports_none_then()
    {
        await using var rig = await Rig.CreateAsync();
        await using var world = await JWorld.CreateAsync(rig, Type(1001, 1e9, 1e8));
        var (session, character, oid) = await PilotInJSpaceAsync(rig);
        var end = Assert.Single(await world.World.EndsInSystemAsync(JSystem));
        rig.Sim.JumpAnswer = new CommandReply(true, 0, null, null, KSystem, 0);
        await rig.Space.WormholeJumpAsync(session, end.BodyId, oid, CancellationToken.None);
        Assert.NotNull(await rig.Space.PolarizationOfAsync(end.BodyId, character.CharacterId));

        // two minutes in, the client's timer still runs over the whole five minutes, ending where the polarization ends
        rig.Now += 120_000;
        var midway = await rig.Space.PolarizationOfAsync(end.BodyId, character.CharacterId);
        Assert.Equal(300, midway?.DurationSeconds);
        Assert.Equal(rig.Now + 180_000, midway?.EndAtUnixMs);

        rig.Now += (long)WormholeRules.Polarization.TotalMilliseconds - 120_000 + 1_000;

        Assert.Null(await rig.Space.PolarizationOfAsync(end.BodyId, character.CharacterId));
    }

    [PgFact]
    public async Task The_wormhole_jump_through_the_rpc_service_is_the_space_jump_and_its_answer_is_the_list_the_client_reads()
    {
        await using var rig = await Rig.CreateAsync();
        await using var world = await JWorld.CreateAsync(rig, Type(1001, 1e9, 1e8));
        var (session, _, oid) = await PilotInJSpaceAsync(rig);
        var end = Assert.Single(await world.World.EndsInSystemAsync(JSystem));
        rig.Sim.JumpAnswer = new CommandReply(true, 0, null, null, KSystem, 0);
        // the service as the composition builds it: the jump and the polarization are the space sessions'
        var service = new WormholeMgrService(
            rig.Space,
            readPolarization: async (endId, characterId, cancellationToken) => await rig.Space.PolarizationOfAsync(endId, characterId, cancellationToken),
            jump: async (call, endId, cancellation) => await rig.Space.WormholeJumpAsync(call.Session, endId, call.BoundObjectId, cancellation));
        var before = rig.Sim.Heard.Count;

        var answer = Assert.IsType<PyList>(await service.CallAsync(new ServiceCall
        {
            Method = "WormholeJump",
            Args = [new PyInt((int)end.BodyId)],
            Session = session,
            BoundObjectId = oid,
            Cancellation = CancellationToken.None,
        }));

        Assert.Equal(oid, ((PyStr)answer.Items[0]).Value);
        Assert.Single(rig.Sim.Heard.Skip(before).OfType<SimCommand>(), command => command.Code == SimCommands.Jump);
        var polarization = Assert.IsType<PyList>(await service.CallAsync(new ServiceCall
        {
            Method = "GetWormholePolarization",
            Args = [new PyInt((int)end.BodyId)],
            Session = session,
            Cancellation = CancellationToken.None,
        }));
        Assert.Equal(300, ((PyInt)polarization.Items[1]).Value);
    }

    [PgFact]
    public async Task An_emptied_connection_collapses_and_both_its_ends_are_taken_out_of_the_simulation()
    {
        await using var rig = await Rig.CreateAsync();
        // a connection of 10 tonnes: the first transit of the ship empties it
        await using var world = await JWorld.CreateAsync(rig, Type(1001, 1e4, 1e8));
        var (session, _, oid) = await PilotInJSpaceAsync(rig);
        var end = Assert.Single(await world.World.EndsInSystemAsync(JSystem));
        rig.Sim.JumpAnswer = new CommandReply(true, 0, null, null, KSystem, 0);
        var before = rig.Sim.Heard.Count;

        await rig.Space.WormholeJumpAsync(session, end.BodyId, oid, CancellationToken.None);

        Assert.Equal(2, rig.Sim.Heard.Skip(before).OfType<SimRemoveWormhole>().Count());
        Assert.DoesNotContain(await world.World.EndsInSystemAsync(JSystem), other => other.BodyId == end.BodyId);
    }
}
