using Eve.Services;
using Eve.Services.Ships;
using Eve.Space;
using Xunit;

namespace Eve.Services.Space.Tests;

public sealed class AutomaticReloadGenerationTests
{
    [Fact]
    public void A_dry_gun_from_an_old_activation_is_not_current_after_restart()
    {
        var sim = new FakeSim();
        using var space = new SpaceSessions(sim, null!, null!, null!, null!, () => 0);
        space.ChargeWriter = (_, _, _) => Task.CompletedTask;
        var session = new ClientSession { SessionId = 1, CharacterId = 2 };
        space.EnterPilotForTest(session, 2, 3, 587, 30000142);
        var turret = new SimTurret(10678, "", [0, 0, 0, 0], 1, 1, 1, 1,
            new SimTurretCharge(222, 28, 0, 1, true));
        var effect = new SimEffect(4, 10678, 1, "", 1000, 0, 1, 0, null, null, [], [], turret);
        space.StartStructureDamageModuleForTest(1, 4, "targetAttack", effect);
        SpentGun? dry = null;
        space.GunRanDry += gun => dry = gun;
        sim.Report(new SimChargeSpent(1, 4, 0, 222));
        Assert.NotNull(dry);
        Assert.True(space.IsCurrent(dry));
        space.StartStructureDamageModuleForTest(1, 4, "targetAttack", effect);
        Assert.False(space.IsCurrent(dry));
    }
}
