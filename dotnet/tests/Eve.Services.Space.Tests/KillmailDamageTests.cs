using Eve.Marshal;
using Eve.Services;
using Eve.Space;

namespace Eve.Services.Space.Tests;

public sealed class KillmailDamageTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private const int SystemId = 30_000_001;
    private const int CorporationId = 98_000_001;
    private const long VictimShip = 100;
    private const long AttackerShip = 200;

    [Fact]
    public void Drone_damage_and_final_blow_use_the_controllers_ship_and_drone_type()
    {
        var sim = new FakeSim();
        using var space = new SpaceSessions(sim, null!, null!, null!, null!, () => 0);
        var victim = Enter(space, 1, VictimShip);
        var controller = Enter(space, 2, AttackerShip);
        const long droneId = 300;
        const int droneType = 2454;
        space.StructureDamageDroneOwnerOf = id => id == droneId
            ? (controller.CharacterId!.Value, droneType, SystemId, CorporationId, 0, 0)
            : null;

        Hit(sim, victim, droneId, controller.CharacterId!.Value, weapon: 1, damage: 24);

        var attacker = Assert.Single(space.TakeKillmailAttackers(VictimShip, AttackerShip, out var total, out _));
        Assert.Equal((controller.CharacterId!.Value, AttackerShip, 587, droneType, 24d),
            (attacker.CharacterId!.Value, attacker.SourceShipId, attacker.ShipTypeId, attacker.WeaponTypeId, total));
        Assert.Equal(total, attacker.DamageDone);
    }

    [Fact]
    public void Sentry_identity_is_retained_after_the_simulation_removes_it()
    {
        var sim = new FakeSim();
        using var space = new SpaceSessions(sim, null!, null!, null!, null!, () => 0);
        var victim = Enter(space, 1, VictimShip);
        const long sentryId = 300;
        const int sentryType = 3739;
        const long sentryOwner = 1_000_001;
        sim.Say(new SimDamageableEntityUpserted(SystemId, sentryId, sentryType, sentryOwner, 0, 0, 0));
        Hit(sim, victim, sentryId, sentryOwner, weapon: 216, damage: 61);
        sim.Say(new SimDamageableEntityRemoved(SystemId, sentryId));

        var attacker = Assert.Single(space.TakeKillmailAttackers(VictimShip, sentryId, out _, out _));
        Assert.Null(attacker.CharacterId);
        Assert.Equal((sentryOwner, sentryType, 61d), (attacker.CorporationId, attacker.ShipTypeId, attacker.DamageDone));
    }

    [Fact]
    public void A_new_pilot_in_the_same_ship_and_corporation_gets_a_separate_damage_entry()
    {
        var sim = new FakeSim();
        using var space = new SpaceSessions(sim, null!, null!, null!, null!, () => 0);
        var victim = Enter(space, 1, VictimShip);
        var first = Enter(space, 2, AttackerShip);
        Hit(sim, victim, AttackerShip, first.CharacterId!.Value, weapon: 216, damage: 70);
        space.EnterPilotForTest(first, first.CharacterId!.Value, 400, 670, SystemId);
        var second = Enter(space, 3, AttackerShip);
        Hit(sim, victim, AttackerShip, second.CharacterId!.Value, weapon: 216, damage: 30);

        var attackers = space.TakeKillmailAttackers(VictimShip, AttackerShip, out var total, out _);
        Assert.Equal(100d, total);
        Assert.Collection(attackers,
            attacker => Assert.Equal((first.CharacterId!.Value, 70d), (attacker.CharacterId!.Value, attacker.DamageDone)),
            attacker => Assert.Equal((second.CharacterId!.Value, 30d), (attacker.CharacterId!.Value, attacker.DamageDone)));
        Assert.Equal(second.CharacterId, attackers.MaxBy(attacker => attacker.LastHitOrder)!.CharacterId);
    }

    [Theory]
    [InlineData("RemoteArmorRepaired")]
    [InlineData("RemoteShieldBoosted")]
    public void Repairs_require_the_same_fleet_and_the_same_room_at_the_time_of_the_effect(string method)
    {
        var sim = new FakeSim();
        using var space = new SpaceSessions(sim, null!, new Eve.Dogma.DogmaStatic([], [], []), null!, null!, () => 123);
        var target = Enter(space, 1, VictimShip);
        var helper = Enter(space, 2, AttackerShip);
        var source = helper.CharacterId!.Value;
        var recipient = target.CharacterId!.Value;
        IncursionRepair? Repair(long pocket, double amount)
        {
            var args = MarshalCodec.Encode(Py.Tuple(new PyInt(SystemId), new PyLong(VictimShip), new PyLong(source),
                new PyReal(amount), new PyLong(123), new PyReal(0), new PyReal(0), new PyReal(0), new PyLong(pocket)));
            return space.RecordProjectRepair(new SimServiceNotify(1, "homefront", method, args));
        }

        var first = SpaceContainers.PocketDeployableId(42);
        var second = SpaceContainers.RoomPocketDeployableId(42, 1);
        Assert.Null(Repair(first, 2));
        helper.Set("fleetid", new PyLong(5));
        target.Set("fleetid", new PyLong(6));
        Assert.Null(Repair(first, 2));
        target.Set("fleetid", new PyLong(5));
        Assert.Null(Repair(first, 0));
        Assert.Null(Repair(0, 2));
        Assert.Equal(new IncursionRepair(42, source, 5, recipient, 0.25), Repair(first, 0.25));
        Assert.Equal(new IncursionRepair(42, source, 5, recipient, 0.75), Repair(second, 0.75));
    }

    [Fact]
    public async Task Project_hits_are_summed_per_pilot_and_flushed_on_removal_and_shutdown()
    {
        var sim = new FakeSim();
        var batches = new System.Collections.Concurrent.ConcurrentQueue<ShipDamageEvent>();
        var tick = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waits = 0;
        using var timers = new Eve.Scheduler.LocalTimers(delay: (after, token) =>
        {
            Assert.Equal(TimeSpan.FromSeconds(2), after);
            return Interlocked.Increment(ref waits) == 1 ? tick.Task : Task.Delay(Timeout.Infinite, token);
        });
        using (var space = new SpaceSessions(sim, null!, null!, null!, null!, () => 123, localTimers: timers))
        {
            space.PublishProjectHitsAsync = hits =>
            {
                foreach (var hit in hits) batches.Enqueue(hit);
                published.TrySetResult();
                return Task.CompletedTask;
            };
            var victim = Enter(space, 1, VictimShip);
            var first = Enter(space, 2, AttackerShip).CharacterId!.Value;
            var second = Enter(space, 3, 300).CharacterId!.Value;
            for (var i = 0; i < 1000; i++)
                Hit(sim, victim, AttackerShip, first, i % 2 + 1, 1.25);
            Hit(sim, victim, 300, second, 1, 16);
            Assert.Empty(batches);
            Assert.Equal(1, waits);
            tick.SetResult();
            await published.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(2, batches.Count);
            Assert.Equal(1250, Assert.Single(batches, h => h.CharacterId == first).Amount);
            Assert.Equal(16, Assert.Single(batches, h => h.CharacterId == second).Amount);
            Hit(sim, victim, AttackerShip, first, 1, 5);
            sim.Say(new SimDamageableEntityRemoved(SystemId, VictimShip));
            await space.QuiesceAsync();
            Assert.Equal(3, batches.Count);
            void Repair(string method, double amount) => sim.Say(new SimServiceNotify(1, "homefront", method,
                MarshalCodec.Encode(Py.Tuple(new PyInt(SystemId), new PyLong(VictimShip), new PyLong(first), new PyReal(amount),
                    new PyLong(123), new PyReal(0), new PyReal(0), new PyReal(0)))));
            Repair("RemoteArmorRepaired", 1.5);
            Repair("RemoteArmorRepaired", 2.5);
            Repair("RemoteShieldBoosted", 8);
        }
        Assert.Equal(5, batches.Count);
        Assert.Equal(5, batches.Where(h => h.Method == 26).Last().Amount);
        Assert.Equal(4, Assert.Single(batches, h => h.Method == 32).Amount);
        Assert.Equal(8, Assert.Single(batches, h => h.Method == 33).Amount);
    }

    [Fact]
    public void Damage_accounting_does_not_allocate_for_each_dictionary_lookup()
    {
        const int hits = 4096;
        var sim = new FakeSim();
        using var space = new SpaceSessions(sim, null!, null!, null!, null!, () => 0);
        var victim = Enter(space, 1, VictimShip);
        var attacker = Enter(space, 2, AttackerShip);
        var payload = new PyDict([
            new(new PyStr("attackType"), new PyBytes("otherPlayerWeapons"u8.ToArray())),
            new(new PyBytes("source"u8.ToArray()), new PyLong(AttackerShip)),
            new(new PyStr("target"), new PyLong(VictimShip)),
            new(new PyStr("weapon"), new PyReal(216)),
            new(new PyBytes("damage"u8.ToArray()), new PyReal(1.25)),
            new(new PyStr("owner"), Py.Tuple(new PyInt(2), new PyLong(attacker.CharacterId!.Value))),
            new(new PyBytes("target"u8.ToArray()), new PyLong(VictimShip + 1)),
        ]);
        var notice = new SimNotify((ulong)victim.SessionId, "OnDamageMessage", "clientID", MarshalCodec.Encode(Py.Tuple(payload)));
        for (var i = 0; i < hits; i++) sim.Say(notice);
        space.TakeKillmailAttackers(VictimShip, AttackerShip, out _, out _);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < hits; i++) sim.Say(notice);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        var entry = Assert.Single(space.TakeKillmailAttackers(VictimShip, AttackerShip, out var total, out _));
        Assert.Equal((attacker.CharacterId, AttackerShip, 216, hits * 1.25), (entry.CharacterId, entry.SourceShipId, entry.WeaponTypeId, entry.DamageDone));
        Assert.Equal(hits * 1.25, total);
        output.WriteLine($"Managed allocation for {hits:N0} damage notices: {allocated:N0} bytes ({allocated / hits:N0} per notice).");
        Assert.True(allocated < hits * 8_000L, $"Allocated {allocated / hits:N0} bytes per damage notice.");
    }

    private static ClientSession Enter(SpaceSessions space, long id, long ship)
    {
        var session = new ClientSession { SessionId = id, CharacterId = id + 10 };
        session.Set("corpid", new PyInt(CorporationId));
        space.EnterPilotForTest(session, id + 10, ship, 587, SystemId);
        return session;
    }

    private static void Hit(FakeSim sim, ClientSession victim, long source, long owner, int weapon, double damage)
    {
        var args = Py.Dict(("attackType", new PyStr("otherPlayerWeapons")),
            ("source", new PyLong(source)), ("target", new PyLong(VictimShip)),
            ("weapon", new PyInt(weapon)), ("damage", new PyReal(damage)),
            ("owner", Py.Tuple(new PyInt(2), new PyLong(owner))));
        sim.Say(new SimNotify((ulong)victim.SessionId, "OnDamageMessage", "clientID", MarshalCodec.Encode(Py.Tuple(args))));
    }
}
