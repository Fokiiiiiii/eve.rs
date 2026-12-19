using Eve.Marshal;
using Eve.Services;
using Eve.Space;

namespace Eve.Services.Space.Tests;

public sealed class KillmailDamageTests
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
